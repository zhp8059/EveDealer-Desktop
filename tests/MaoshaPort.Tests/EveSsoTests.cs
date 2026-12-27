using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using MaoshaPort.Auth;
using MaoshaPort.Http;

namespace MaoshaPort.Tests;

internal static class EveSsoTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("eve-sso: registered application defaults, scopes and environment secret loading", Defaults);
        runner.Add("eve-sso: authorization URL contains state, exact callback, scopes and S256 PKCE", AuthorizationRequest);
        runner.Add("eve-sso: code exchange uses Basic auth plus PKCE and validates RS256 JWT", ExchangeRsa);
        runner.Add("eve-sso: ES256 JWT verification and public PKCE client (no secret)", ExchangeEs256AndPublicClient);
        runner.Add("eve-sso: JWT issuer, audience, expiry, azp, subject, tamper and alg checks", JwtRejections);
        runner.Add("eve-sso: independent future and expiration limits for signed timestamps", TimeBounds);
        runner.Add("eve-sso: a two-minute slow clock still refreshes before server expiry", SlowClockRefresh);
        runner.Add("eve-sso: unknown signing kid triggers a metadata/JWKS refresh once", KeyRotation);
        runner.Add("eve-sso: refresh grant, refresh-token retention and invalid_grant clearing", RefreshFlow);
        runner.Add("eve-sso: GetValidSession returns fresh session or refreshes an expired one", ValidSession);
        runner.Add("eve-sso: logout revokes refresh token then clears local session even on failure", Logout);
        runner.Add("eve-sso: OAuth token errors are surfaced without echoing credentials", OAuthErrors);
        runner.Add("eve-sso: loopback HTTPS callback verifies state/path, handles retries and errors", CallbackListener);
        runner.Add("eve-sso: callback timeout and caller cancellation", CallbackTimeoutAndCancellation);
        runner.Add("eve-sso: interactive flow orchestrates listener, browser delegate, exchange and validation", InteractiveFlow);
    }

    private static void Defaults()
    {
        AssertEx.Equal("974ee42083934a099d9d11bc720a24cb", EveSsoDefaults.ClientId);
        AssertEx.Equal("https://localhost:8001/sso/callback/", EveSsoDefaults.RedirectUri);
        AssertEx.Equal(22, EveSsoDefaults.EnabledScopes.Count);
        AssertEx.Equal(22, EveSsoDefaults.EnabledScopes.Distinct().Count());
        AssertEx.Equal("publicData", EveSsoDefaults.EnabledScopes[0]);
        AssertEx.Equal("esi-industry.read_corporation_mining.v1", EveSsoDefaults.EnabledScopes[^1]);
        AssertEx.True(EveSsoDefaults.EnabledScopes.Contains("esi-markets.structure_markets.v1"));
        AssertEx.True(EveSsoDefaults.EnabledScopes.Contains("esi-wallet.read_corporation_wallets.v1"));
        var variable = "MAOSHA_TEST_EVE_SECRET_" + Guid.NewGuid().ToString("N");
        try
        {
            Environment.SetEnvironmentVariable(variable, "unit-test-secret");
            var options = EveSsoOptions.FromEnvironment(variable);
            AssertEx.Equal(EveSsoDefaults.ClientId, options.ClientId);
            AssertEx.Equal(EveSsoDefaults.RedirectUri, options.RedirectUri.AbsoluteUri);
            AssertEx.Equal("unit-test-secret", options.ClientSecret);
            AssertEx.Equal(22, options.Scopes.Count);
            Environment.SetEnvironmentVariable(variable, null);
            AssertEx.Throws<InvalidOperationException>(() => EveSsoOptions.FromEnvironment(variable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }

        using var http = new HttpClient(new MockHandler());
        AssertEx.Throws<ArgumentException>(() => new EveSsoClient(new EveSsoOptions { ClientId = "", ClientSecret = "x" }, httpClient: http));
        AssertEx.Throws<ArgumentException>(() => new EveSsoClient(new EveSsoOptions { ClientSecret = "", UsePkce = false }, httpClient: http));
        AssertEx.Throws<ArgumentException>(() => new EveSsoClient(new EveSsoOptions { ClientSecret = "x", RedirectUri = new Uri("http://localhost:8001/sso/callback/") }, httpClient: http));
        AssertEx.Throws<ArgumentException>(() => new EveSsoClient(new EveSsoOptions { ClientSecret = "x", RedirectUri = new Uri("https://example.com/sso/callback/") }, httpClient: http));
        AssertEx.Throws<ArgumentException>(() => new EveSsoClient(new EveSsoOptions { ClientSecret = "x", RedirectUri = new Uri("https://localhost:8001/sso/callback/?x=1") }, httpClient: http));
        AssertEx.Throws<ArgumentException>(() => new EveSsoClient(new EveSsoOptions { ClientSecret = "x", MetadataUri = new Uri("http://login.eveonline.com/meta") }, httpClient: http));
        AssertEx.Throws<ArgumentException>(() => new EveSsoClient(new EveSsoOptions { ClientSecret = "x", Scopes = new[] { "publicData", "bad scope" } }, httpClient: http));
        using var sso = new EveSsoClient(new EveSsoOptions { ClientSecret = "x", Scopes = new[] { "esi-skills.read_skills.v1", "publicData", "esi-skills.read_skills.v1" } }, httpClient: http);
        AssertEx.SequenceEqual(new[] { "publicData", "esi-skills.read_skills.v1" }, sso.RequestedScopes);
        AssertEx.False(sso.ToString()!.Contains("unit-test-secret", StringComparison.Ordinal));
    }

    private static async Task AuthorizationRequest()
    {
        var handler = new MockHandler().Json(Metadata());
        using var http = new HttpClient(handler);
        using var sso = NewClient(http, secret: "unit-test-secret");
        var first = await sso.CreateAuthorizationRequestAsync();
        var second = await sso.CreateAuthorizationRequestAsync();
        AssertEx.Equal(1, handler.Requests.Count);
        AssertEx.Equal("GET", handler.Requests[0].Method);
        AssertEx.Equal(EveSsoDefaults.MetadataUri, handler.Requests[0].Url);
        AssertEx.Equal("https", first.AuthorizationUri.Scheme);
        AssertEx.Equal("login.eveonline.com", first.AuthorizationUri.Host);
        AssertEx.Equal("/v2/oauth/authorize", first.AuthorizationUri.AbsolutePath);
        var query = ParseForm(first.AuthorizationUri.Query.TrimStart('?'));
        AssertEx.Equal("code", query["response_type"]);
        AssertEx.Equal(EveSsoDefaults.ClientId, query["client_id"]);
        AssertEx.Equal(EveSsoDefaults.RedirectUri, query["redirect_uri"]);
        AssertEx.Equal(string.Join(" ", EveSsoDefaults.EnabledScopes), query["scope"]);
        AssertEx.Equal("S256", query["code_challenge_method"]);
        AssertEx.True(query["state"].Length >= 43);
        AssertEx.True(query["code_challenge"].Length == 43);
        AssertEx.Equal(query["code_challenge"], B64(SHA256.HashData(Encoding.ASCII.GetBytes(first.CodeVerifier!))));
        AssertEx.False(first.AuthorizationUri.AbsoluteUri.Contains("unit-test-secret", StringComparison.Ordinal));
        AssertEx.False(first.AuthorizationUri.AbsoluteUri.Contains(first.CodeVerifier!, StringComparison.Ordinal));
        AssertEx.False(first.AuthorizationUri.AbsoluteUri.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(EveSsoDefaults.ClientId + ":unit-test-secret")), StringComparison.Ordinal));
        AssertEx.True(first.State != second.State && first.CodeVerifier != second.CodeVerifier);
        AssertEx.False(first.ToString().Contains(first.CodeVerifier!, StringComparison.Ordinal));

        handler.Json(Metadata()); // a new client has its own metadata cache
        using var noPkce = new EveSsoClient(new EveSsoOptions { ClientSecret = "x", UsePkce = false }, httpClient: http);
        var plain = await noPkce.CreateAuthorizationRequestAsync();
        var plainQuery = ParseForm(plain.AuthorizationUri.Query.TrimStart('?'));
        AssertEx.False(plainQuery.ContainsKey("code_challenge"));
        AssertEx.False(plainQuery.ContainsKey("code_challenge_method"));
        AssertEx.True(plain.CodeVerifier is null);
    }

    private static async Task ExchangeRsa()
    {
        var now = DateTimeOffset.UtcNow;
        var jwt = SignRsa(Claims(EveSsoDefaults.ClientId, now));
        var handler = new MockHandler()
            .Json(Metadata())
            .Json(TokenJson(jwt, expiresIn: 1200))
            .Raw(Jwks());
        using var http = new HttpClient(handler);
        using var sso = NewClient(http, "unit-test-secret");
        var request = await sso.CreateAuthorizationRequestAsync();
        var session = await sso.ExchangeAuthorizationCodeAsync(request, "auth-code-123");
        AssertEx.Equal(3, handler.Requests.Count);
        AssertEx.Equal("GET", handler.Requests[0].Method);
        var tokenRequest = handler.Requests[1];
        AssertEx.Equal("POST", tokenRequest.Method);
        AssertEx.Equal("https://login.eveonline.com/v2/oauth/token", tokenRequest.Url);
        var expectedBasic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(EveSsoDefaults.ClientId + ":unit-test-secret"));
        AssertEx.Equal(expectedBasic, tokenRequest.Authorization);
        var form = ParseForm(tokenRequest.Body);
        AssertEx.Equal("authorization_code", form["grant_type"]);
        AssertEx.Equal("auth-code-123", form["code"]);
        AssertEx.Equal(request.CodeVerifier!, form["code_verifier"]);
        AssertEx.False(form.ContainsKey("client_id"), "confidential client authenticates with Basic, not a body client_id");
        AssertEx.Equal("GET", handler.Requests[2].Method);
        AssertEx.Equal("https://login.eveonline.com/oauth/jwks", handler.Requests[2].Url);

        AssertEx.Equal(jwt, session.AccessToken);
        AssertEx.Equal("refresh-token-1", session.RefreshToken);
        AssertEx.Equal("Bearer", session.TokenType);
        AssertEx.Equal(42424242L, session.CharacterId);
        AssertEx.Equal("Test Capsuleer", session.CharacterName);
        AssertEx.Equal("login.eveonline.com", session.Issuer);
        AssertEx.Equal(now.AddSeconds(1200).ToUnixTimeSeconds(), session.ExpiresAt.ToUnixTimeSeconds());
        AssertEx.SequenceEqual(new[] { "publicData", "esi-skills.read_skills.v1" }, session.Scopes);
        AssertEx.True(ReferenceEquals(session, sso.SessionStore.Current));
        AssertEx.False(session.ToString().Contains(jwt, StringComparison.Ordinal));
        AssertEx.False(session.ToString().Contains("refresh-token-1", StringComparison.Ordinal));
    }

    private static async Task ExchangeEs256AndPublicClient()
    {
        var now = DateTimeOffset.UtcNow;
        var jwt = SignEc(Claims(EveSsoDefaults.ClientId, now));
        var handler = new MockHandler().Json(Metadata()).Json(TokenJson(jwt, "public-refresh")).Raw(Jwks());
        using var http = new HttpClient(handler);
        using var publicClient = new EveSsoClient(new EveSsoOptions { ClientSecret = string.Empty, UsePkce = true }, httpClient: http);
        var request = await publicClient.CreateAuthorizationRequestAsync();
        var session = await publicClient.ExchangeAuthorizationCodeAsync(request, "public-code");
        var tokenRequest = handler.Requests[1];
        AssertEx.True(tokenRequest.Authorization is null);
        var form = ParseForm(tokenRequest.Body);
        AssertEx.Equal(EveSsoDefaults.ClientId, form["client_id"]);
        AssertEx.Equal(request.CodeVerifier!, form["code_verifier"]);
        AssertEx.Equal("public-refresh", session.RefreshToken);
        AssertEx.Equal("Test Capsuleer", session.CharacterName);
        AssertEx.Equal(42424242L, session.CharacterId);
        AssertEx.True(session.Scopes.Contains("publicData"));
    }

    private static async Task JwtRejections()
    {
        var now = DateTimeOffset.UtcNow;
        var cases = new List<(string Name, string Jwt)>();
        var valid = SignRsa(Claims(EveSsoDefaults.ClientId, now));
        var parts = valid.Split('.');
        var changedClaims = Claims(EveSsoDefaults.ClientId, now);
        changedClaims["name"] = "Tampered";
        cases.Add(("tampered payload", parts[0] + "." + B64(JsonSerializer.SerializeToUtf8Bytes(changedClaims)) + "." + parts[2]));
        cases.Add(("wrong audience", SignRsa(With(now, ("aud", new[] { "another-client", "EVE Online" })))));
        cases.Add(("missing EVE Online audience", SignRsa(With(now, ("aud", new[] { EveSsoDefaults.ClientId })))));
        cases.Add(("issuer", SignRsa(With(now, ("iss", "https://evil.example")))));
        cases.Add(("expired", SignRsa(With(now, ("exp", now.AddHours(-1).ToUnixTimeSeconds())))));
        cases.Add(("not before", SignRsa(With(now, ("nbf", now.AddHours(1).ToUnixTimeSeconds())))));
        cases.Add(("authorized party", SignRsa(With(now, ("azp", "another-client")))));
        cases.Add(("subject", SignRsa(With(now, ("sub", "CORPORATION:EVE:1")))));
        cases.Add(("name", SignRsa(With(now, ("name", 42)))));
        cases.Add(("alg none", SignRsaHeader(With(now), "none", "test-rsa")));
        cases.Add(("alg HS256", SignHmac(With(now), "HS256", "test-rsa")));
        cases.Add(("malformed compact", "not-a-jwt"));

        foreach (var (name, jwt) in cases)
        {
            var handler = new MockHandler().Json(Metadata()).Json(TokenJson(jwt)).Raw(Jwks());
            using var http = new HttpClient(handler);
            using var sso = NewClient(http);
            var request = await sso.CreateAuthorizationRequestAsync();
            var error = await AssertEx.ThrowsAsync<EveSsoException>(() => sso.ExchangeAuthorizationCodeAsync(request, "code"));
            AssertEx.Equal("invalid_token", error.Error, name);
            AssertEx.True(sso.SessionStore.Current is null, name);
            AssertEx.False(error.Message.Contains(jwt, StringComparison.Ordinal), name + " must not echo token");
        }
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task TimeBounds()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        var clock = new TestClock(now);
        var options = new EveSsoOptions { UsePkce = true };
        AssertEx.Equal(TimeSpan.FromSeconds(30), options.ClockSkew);
        AssertEx.Equal(TimeSpan.FromSeconds(180), options.FutureTokenTimeSkew);
        AssertEx.Throws<ArgumentOutOfRangeException>(() => new EveSsoClient(new EveSsoOptions
            { UsePkce = true, FutureTokenTimeSkew = TimeSpan.FromSeconds(-1) }));

        async Task<EveAuthSession> Exchange(Dictionary<string, object?> claims, long lifetime = 1200)
        {
            var handler = new MockHandler().Json(Metadata()).Json(TokenJson(SignRsa(claims), expiresIn: lifetime)).Raw(Jwks());
            using var http = new HttpClient(handler);
            using var sso = new EveSsoClient(options, httpClient: http, timeProvider: clock);
            return await sso.ExchangeAuthorizationCodeAsync(await sso.CreateAuthorizationRequestAsync(), "test");
        }

        foreach (var field in new[] { "iat", "nbf" })
        {
            await Exchange(With(now, (field, now.AddSeconds(180).ToUnixTimeSeconds())));
            var error = await AssertEx.ThrowsAsync<EveSsoException>(() =>
                Exchange(With(now, (field, now.AddSeconds(181).ToUnixTimeSeconds()))));
            AssertEx.Equal(field == "iat" ? EveTokenTimeError.IssuedInFuture : EveTokenTimeError.NotYetValid, error.TimeError);
            AssertEx.Equal(181L, error.ClockLeadSeconds);
        }
        foreach (var offset in new[] { -31, -30, 0 })
        {
            var error = await AssertEx.ThrowsAsync<EveSsoException>(() =>
                Exchange(With(now, ("exp", now.AddSeconds(offset).ToUnixTimeSeconds()))));
            AssertEx.Equal(EveTokenTimeError.Expired, error.TimeError);
        }
        foreach (var field in new[] { "iat", "nbf", "exp" })
        {
            var malformed = await AssertEx.ThrowsAsync<EveSsoException>(() => Exchange(With(now, (field, long.MinValue))));
            AssertEx.Equal(EveTokenTimeError.InvalidClaim, malformed.TimeError);
        }
        var noIssueTime = With(now);
        noIssueTime.Remove("iat");
        AssertEx.Equal(now.AddSeconds(600), (await Exchange(noIssueTime, 600)).ExpiresAt);
        AssertEx.Equal(now.AddSeconds(1200), (await Exchange(noIssueTime, long.MaxValue)).ExpiresAt);
        var future = now.AddMinutes(2);
        AssertEx.Equal(now.AddMinutes(20), (await Exchange(With(future, ("iat", future.ToUnixTimeSeconds())), 0)).ExpiresAt);
    }

    private static async Task SlowClockRefresh()
    {
        var local = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        var clock = new TestClock(local);
        static string Mint(DateTimeOffset server) => SignRsa(With(server, ("iat", server.ToUnixTimeSeconds())));
        var jwt = Mint(local.AddMinutes(2));
        var handler = new MockHandler().Json(Metadata()).Json(TokenJson(jwt, expiresIn: 1200)).Raw(Jwks());
        using var http = new HttpClient(handler);
        using var sso = new EveSsoClient(new EveSsoOptions { UsePkce = true }, httpClient: http, timeProvider: clock);
        var first = await sso.ExchangeAuthorizationCodeAsync(await sso.CreateAuthorizationRequestAsync(), "test");
        AssertEx.Equal(local.AddMinutes(20), first.ExpiresAt);
        AssertEx.Equal(local.AddMinutes(2), first.IssuedAt);
        clock.Now = local.AddSeconds(1079);
        AssertEx.Equal(jwt, (await sso.GetValidSessionAsync()).AccessToken);
        AssertEx.Equal(3, handler.Requests.Count);

        clock.Now = local.AddSeconds(1080);
        var next = Mint(clock.Now.AddMinutes(2));
        handler.Json(Metadata()).Json(TokenJson(next, refresh: null, expiresIn: 1199)).Raw(Jwks());
        var refreshed = await sso.GetValidSessionAsync();
        AssertEx.Equal(next, refreshed.AccessToken);
        AssertEx.Equal(first.RefreshToken, refreshed.RefreshToken);
        AssertEx.Equal(clock.Now.AddSeconds(1199), refreshed.ExpiresAt);
        clock.Now = clock.Now.AddMinutes(2);
        AssertEx.Equal(next, (await sso.GetValidSessionAsync()).AccessToken);
    }

    private static async Task KeyRotation()
    {
        var now = DateTimeOffset.UtcNow;
        var newKey = RSA.Create(2048);
        try
        {
            var jwt = SignRsa(Claims(EveSsoDefaults.ClientId, now), newKey, "rotated-rsa");
            var handler = new MockHandler()
                .Json(Metadata())
                .Json(TokenJson(jwt))
                .Raw(Jwks())
                .Json(Metadata())
                .Raw(Jwks((newKey, "rotated-rsa")));
            using var http = new HttpClient(handler);
            using var sso = NewClient(http);
            var request = await sso.CreateAuthorizationRequestAsync();
            var session = await sso.ExchangeAuthorizationCodeAsync(request, "code");
            AssertEx.Equal("Test Capsuleer", session.CharacterName);
            AssertEx.Equal(5, handler.Requests.Count);
            AssertEx.Equal("https://login.eveonline.com/.well-known/oauth-authorization-server", handler.Requests[3].Url);
            AssertEx.Equal("https://login.eveonline.com/oauth/jwks", handler.Requests[4].Url);
        }
        finally
        {
            newKey.Dispose();
        }
    }

    private static async Task RefreshFlow()
    {
        var now = DateTimeOffset.UtcNow;
        var firstJwt = SignRsa(Claims(EveSsoDefaults.ClientId, now));
        var secondJwt = SignRsa(Claims(EveSsoDefaults.ClientId, now.AddSeconds(10), expiresIn: 2400));
        var handler = new MockHandler()
            .Json(Metadata()).Json(TokenJson(firstJwt)).Raw(Jwks())
            .Json(TokenJson(secondJwt, refresh: null, expiresIn: 2400));
        using var http = new HttpClient(handler);
        using var sso = NewClient(http);
        var request = await sso.CreateAuthorizationRequestAsync();
        var first = await sso.ExchangeAuthorizationCodeAsync(request, "code");
        var refreshed = await sso.RefreshAsync(first);
        AssertEx.Equal(4, handler.Requests.Count);
        var refreshRequest = handler.Requests[3];
        AssertEx.Equal("POST", refreshRequest.Method);
        AssertEx.Equal("https://login.eveonline.com/v2/oauth/token", refreshRequest.Url);
        AssertEx.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(EveSsoDefaults.ClientId + ":unit-test-secret")), refreshRequest.Authorization);
        var form = ParseForm(refreshRequest.Body);
        AssertEx.Equal("refresh_token", form["grant_type"]);
        AssertEx.Equal("refresh-token-1", form["refresh_token"]);
        AssertEx.False(form.ContainsKey("code"));
        AssertEx.Equal(secondJwt, refreshed.AccessToken);
        AssertEx.Equal("refresh-token-1", refreshed.RefreshToken, "old refresh token is retained when server does not rotate it");
        AssertEx.True(refreshed.ExpiresAt > first.ExpiresAt);
        AssertEx.True(ReferenceEquals(refreshed, sso.SessionStore.Current));

        var rotatedJwt = SignRsa(Claims(EveSsoDefaults.ClientId, now));
        handler.Json(TokenJson(rotatedJwt, refresh: "refresh-token-2"));
        var rotated = await sso.RefreshAsync(refreshed);
        AssertEx.Equal("refresh-token-2", rotated.RefreshToken);
        AssertEx.Equal("refresh-token-2", sso.SessionStore.Current!.RefreshToken);

        handler.Raw("""{"error":"invalid_grant","error_description":"refresh token revoked"}""", HttpStatusCode.BadRequest);
        var error = await AssertEx.ThrowsAsync<EveSsoException>(() => sso.RefreshAsync(rotated));
        AssertEx.Equal("invalid_grant", error.Error);
        AssertEx.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        AssertEx.True(sso.SessionStore.Current is null);
    }

    private static async Task ValidSession()
    {
        var now = DateTimeOffset.UtcNow;
        var handler = new MockHandler().Json(Metadata()).Json(TokenJson(SignRsa(Claims(EveSsoDefaults.ClientId, now, expiresIn: 1200)))).Raw(Jwks());
        var store = new InMemoryEveSessionStore();
        using var http = new HttpClient(handler);
        using var sso = NewClient(http, store: store);
        var missing = await AssertEx.ThrowsAsync<EveSsoException>(() => sso.GetValidSessionAsync());
        AssertEx.Equal("not_authenticated", missing.Error);
        var fresh = new EveAuthSession
        {
            AccessToken = "fresh-access", RefreshToken = "fresh-refresh", ExpiresAt = now.AddMinutes(10), CharacterId = 1, CharacterName = "Cached",
        };
        store.Save(fresh);
        AssertEx.True(ReferenceEquals(fresh, await sso.GetValidSessionAsync()));
        AssertEx.Equal(0, handler.Requests.Count);
        var expiring = new EveAuthSession
        {
            AccessToken = "old-access", RefreshToken = "old-refresh", ExpiresAt = now.AddSeconds(30), CharacterId = 1, CharacterName = "Expiring",
        };
        store.Save(expiring);
        var renewed = await sso.GetValidSessionAsync();
        AssertEx.Equal("refresh-token-1", renewed.RefreshToken);
        AssertEx.Equal("old-refresh", ParseForm(handler.Requests[1].Body)["refresh_token"]);
        AssertEx.Equal(42424242L, renewed.CharacterId);
        AssertEx.Equal(3, handler.Requests.Count);
    }

    private static async Task Logout()
    {
        var handler = new MockHandler().Json(Metadata()).Raw("{}");
        var store = new InMemoryEveSessionStore();
        store.Save(new EveAuthSession { AccessToken = "a", RefreshToken = "refresh-to-revoke", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) });
        using var http = new HttpClient(handler);
        using var sso = NewClient(http, store: store);
        await sso.LogoutAsync();
        AssertEx.Equal(2, handler.Requests.Count);
        var revoke = handler.Requests[1];
        AssertEx.Equal("POST", revoke.Method);
        AssertEx.Equal("https://login.eveonline.com/v2/oauth/revoke", revoke.Url);
        AssertEx.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(EveSsoDefaults.ClientId + ":unit-test-secret")), revoke.Authorization);
        var form = ParseForm(revoke.Body);
        AssertEx.Equal("refresh-to-revoke", form["token"]);
        AssertEx.Equal("refresh_token", form["token_type_hint"]);
        AssertEx.True(store.Current is null);

        var failing = new MockHandler().Json(Metadata()).Raw("""{"error":"server_error","error_description":"try later"}""", HttpStatusCode.ServiceUnavailable);
        using var failingHttp = new HttpClient(failing);
        store.Save(new EveAuthSession { AccessToken = "a", RefreshToken = "r", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) });
        using var failingClient = NewClient(failingHttp, store: store);
        var error = await AssertEx.ThrowsAsync<EveSsoException>(() => failingClient.LogoutAsync());
        AssertEx.Equal("server_error", error.Error);
        AssertEx.True(store.Current is null, "local logout must clear even if revocation fails");
    }

    private static async Task OAuthErrors()
    {
        var handler = new MockHandler().Json(Metadata())
            .Raw("""{"error":"invalid_grant","error_description":"Malformed auth code."}""", HttpStatusCode.BadRequest)
            .Raw("""{"error":"invalid_client","error_description":"Client authentication failed."}""", HttpStatusCode.Unauthorized);
        using var http = new HttpClient(handler);
        using var sso = NewClient(http, secret: "top-secret-value");
        var request = await sso.CreateAuthorizationRequestAsync();
        var invalidGrant = await AssertEx.ThrowsAsync<EveSsoException>(() => sso.ExchangeAuthorizationCodeAsync(request, "bad-code"));
        AssertEx.Equal("invalid_grant", invalidGrant.Error);
        AssertEx.Equal("Malformed auth code.", invalidGrant.ErrorDescription);
        AssertEx.Equal(HttpStatusCode.BadRequest, invalidGrant.StatusCode);
        AssertEx.False(invalidGrant.Message.Contains("top-secret-value", StringComparison.Ordinal));
        var invalidClient = await AssertEx.ThrowsAsync<EveSsoException>(() => sso.ExchangeAuthorizationCodeAsync(request, "bad-code-2"));
        AssertEx.Equal("invalid_client", invalidClient.Error);
        AssertEx.Equal(HttpStatusCode.Unauthorized, invalidClient.StatusCode);

        var badMeta = new MockHandler().Json(new Dictionary<string, object?>
        {
            ["issuer"] = "https://login.eveonline.com",
            ["authorization_endpoint"] = "https://login.eveonline.com/v2/oauth/authorize",
            ["token_endpoint"] = "https://evil.example/token",
            ["jwks_uri"] = "https://evil.example/jwks",
        });
        using var badHttp = new HttpClient(badMeta);
        using var badClient = NewClient(badHttp);
        var metadataError = await AssertEx.ThrowsAsync<EveSsoException>(() => badClient.DiscoverAsync());
        AssertEx.Equal("invalid_metadata", metadataError.Error);
    }

    private static async Task CallbackListener()
    {
        using var certificateProbe = EveLocalhostCertificate.CreateSelfSigned();
        AssertEx.True(certificateProbe.HasPrivateKey);
        await using var listener = new EveSsoCallbackListener(new Uri("https://localhost:0/sso/callback/"));
        listener.Start();
        AssertEx.True(listener.BoundPort > 0);
        var waiting = listener.WaitForCallbackAsync("good-state", TimeSpan.FromSeconds(8));

        var wrongState = await SendHttpsAsync(listener.BoundPort, "/sso/callback/?code=evil&state=bad-state");
        AssertEx.Equal(400, wrongState.Status);
        AssertEx.True(wrongState.Body.Contains("登录校验失败", StringComparison.Ordinal));
        AssertEx.False(waiting.IsCompleted, "wrong state must not complete the flow");

        var favicon = await SendHttpsAsync(listener.BoundPort, "/favicon.ico");
        AssertEx.Equal(404, favicon.Status);
        var wrongMethod = await SendHttpsAsync(listener.BoundPort, "/sso/callback/?code=x&state=good-state", "POST");
        AssertEx.Equal(405, wrongMethod.Status);
        var missingCode = await SendHttpsAsync(listener.BoundPort, "/sso/callback/?state=good-state");
        AssertEx.Equal(400, missingCode.Status);
        AssertEx.False(waiting.IsCompleted);

        var valid = await SendHttpsAsync(listener.BoundPort, "/sso/callback/?code=abc%2B123%2Fxyz&state=good-state");
        AssertEx.Equal(200, valid.Status);
        AssertEx.True(valid.Body.Contains("已收到 EVE 授权回调", StringComparison.Ordinal));
        AssertEx.False(valid.Body.Contains("登录成功"));
        AssertEx.False(valid.Body.Contains("abc+123", StringComparison.Ordinal));
        var result = await waiting;
        AssertEx.False(result.IsError);
        AssertEx.Equal("abc+123/xyz", result.Code);
        AssertEx.Equal("good-state", result.State);
        AssertEx.True(valid.Headers.Contains("Cache-Control: no-store", StringComparison.OrdinalIgnoreCase));

        await using var errorListener = new EveSsoCallbackListener(new Uri("https://localhost:0/other/path/"));
        errorListener.Start();
        var errorWaiting = errorListener.WaitForCallbackAsync("s2", TimeSpan.FromSeconds(5));
        var denied = await SendHttpsAsync(errorListener.BoundPort, "/other/path/?error=access_denied&error_description=User%20denied%20<script>&state=s2");
        AssertEx.Equal(200, denied.Status);
        AssertEx.True(denied.Body.Contains("EVE 授权未完成", StringComparison.Ordinal));
        AssertEx.False(denied.Body.Contains("<script>", StringComparison.Ordinal));
        var errorResult = await errorWaiting;
        AssertEx.True(errorResult.IsError);
        AssertEx.Equal("access_denied", errorResult.Error);
        AssertEx.Equal("User denied <script>", errorResult.ErrorDescription);
    }

    private static async Task CallbackTimeoutAndCancellation()
    {
        await using (var timeoutListener = new EveSsoCallbackListener(new Uri("https://localhost:0/sso/callback/")))
        {
            timeoutListener.Start();
            var error = await AssertEx.ThrowsAsync<EveSsoException>(() => timeoutListener.WaitForCallbackAsync("s", TimeSpan.FromMilliseconds(120)));
            AssertEx.Equal("callback_timeout", error.Error);
        }

        await using (var cancelListener = new EveSsoCallbackListener(new Uri("https://localhost:0/sso/callback/")))
        {
            cancelListener.Start();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
            await AssertEx.ThrowsAsync<OperationCanceledException>(() => cancelListener.WaitForCallbackAsync("s", TimeSpan.FromSeconds(5), cts.Token));
            await using var retry = new EveSsoCallbackListener(new Uri($"https://localhost:{cancelListener.BoundPort}/sso/callback/"));
            retry.Start();
            var waiting = retry.WaitForCallbackAsync("new", TimeSpan.FromSeconds(5));
            var late = await SendHttpsAsync(retry.BoundPort, "/sso/callback/?code=old&state=s");
            AssertEx.Equal(400, late.Status);
            AssertEx.False(waiting.IsCompleted);
            await SendHttpsAsync(retry.BoundPort, "/sso/callback/?code=second&state=new",
                address:Socket.OSSupportsIPv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback);
            AssertEx.Equal("second",(await waiting).Code);
        }

        AssertEx.Throws<ArgumentException>(() => new EveSsoCallbackListener(new Uri("http://localhost:8001/sso/callback/")));
        AssertEx.Throws<ArgumentException>(() => new EveSsoCallbackListener(new Uri("https://example.com/sso/callback/")));
    }

    private static async Task InteractiveFlow()
    {
        var port = FreePort();
        var redirect = new Uri($"https://localhost:{port}/sso/callback/");
        var jwt = SignRsa(Claims(EveSsoDefaults.ClientId, DateTimeOffset.UtcNow));
        var handler = new MockHandler().Json(Metadata()).Json(TokenJson(jwt)).Raw(Jwks());
        using var http = new HttpClient(handler);
        var stages = new List<EveLoginStage>();
        using var sso = NewClient(http, secret:"", redirect: redirect);
        EveAuthorizationRequest? launched = null;
        Task? callbackTask = null;
        var session = await sso.AuthenticateInteractiveAsync(uri =>
        {
            launched = ParseAuthorization(uri);
            callbackTask = Task.Run(async () =>
            {
                await Task.Delay(80);
                var query = ParseForm(uri.Query.TrimStart('?'));
                var target = redirect.PathAndQuery + "?code=desktop-code&state=" + Uri.EscapeDataString(query["state"]);
                var response = await SendHttpsAsync(port, target);
                AssertEx.Equal(200, response.Status);
            });
            return Task.CompletedTask;
        },stage:stages.Add);
        await callbackTask!;
        AssertEx.True(launched is not null);
        AssertEx.Equal("Test Capsuleer", session.CharacterName);
        AssertEx.Equal(42424242L, session.CharacterId);
        AssertEx.Equal("desktop-code", ParseForm(handler.Requests[1].Body)["code"]);
        AssertEx.Equal(3, handler.Requests.Count);
        AssertEx.True(sso.SessionStore.Current is not null);
        AssertEx.True(handler.Requests[1].Authorization is null);
        var form = ParseForm(handler.Requests[1].Body);
        AssertEx.Equal(EveSsoDefaults.ClientId, form["client_id"]);
        AssertEx.True(form["code_verifier"].Length > 40);
        AssertEx.True(stages.SequenceEqual(new[] { EveLoginStage.Waiting, EveLoginStage.Exchange, EveLoginStage.Validation }));

        var rejected = new MockHandler().Json(Metadata()).Raw("""{"error":"invalid_grant"}""",HttpStatusCode.BadRequest);
        using var offline = new HttpClient(rejected);
        using var retry = NewClient(offline, secret:"",redirect:redirect,store:sso.SessionStore);
        stages.Clear();
        var failed = await AssertEx.ThrowsAsync<EveSsoException>(() => retry.AuthenticateInteractiveAsync(async uri =>
        {
            var state = ParseForm(uri.Query.TrimStart('?'))["state"];
            var response = await SendHttpsAsync(port, "/sso/callback/?code=test&state="+Uri.EscapeDataString(state));
            AssertEx.False(response.Body.Contains("登录成功"));
        },stage:stages.Add));
        AssertEx.Equal("invalid_grant",failed.Error);
        AssertEx.Equal(EveLoginStage.Exchange,stages.Last());
        AssertEx.True(ReferenceEquals(session,sso.SessionStore.Current));
    }

    private static EveSsoClient NewClient(HttpClient http, string secret = "unit-test-secret", bool pkce = true,
        IEveSessionStore? store = null, Uri? redirect = null)
        => new(new EveSsoOptions
        {
            ClientSecret = secret,
            UsePkce = pkce,
            RedirectUri = redirect ?? new Uri(EveSsoDefaults.RedirectUri),
        }, store, http);

    private static readonly RSA RsaKey = RSA.Create(2048);
    private static readonly ECDsa EcKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private const string RsaKid = "test-rsa";
    private const string EcKid = "test-ec";

    private static Dictionary<string, object?> Metadata()
        => new()
        {
            ["issuer"] = "https://login.eveonline.com",
            ["authorization_endpoint"] = "https://login.eveonline.com/v2/oauth/authorize",
            ["token_endpoint"] = "https://login.eveonline.com/v2/oauth/token",
            ["userinfo_endpoint"] = "https://login.eveonline.com/v2/oauth/verify",
            ["revocation_endpoint"] = "https://login.eveonline.com/v2/oauth/revoke",
            ["jwks_uri"] = "https://login.eveonline.com/oauth/jwks",
            ["response_types_supported"] = new[] { "code", "token" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
        };

    private static Dictionary<string, object?> TokenJson(string accessToken, string? refresh = "refresh-token-1", long expiresIn = 1199)
    {
        var result = new Dictionary<string, object?>
        {
            ["access_token"] = accessToken,
            ["token_type"] = "Bearer",
            ["expires_in"] = expiresIn,
        };
        if (refresh is not null)
        {
            result["refresh_token"] = refresh;
        }

        return result;
    }

    private static Dictionary<string, object?> Claims(string clientId, DateTimeOffset now, long expiresIn = 1200)
        => new()
        {
            ["scp"] = new[] { "publicData", "esi-skills.read_skills.v1" },
            ["jti"] = "jwt-id-1",
            ["sub"] = "CHARACTER:EVE:42424242",
            ["azp"] = clientId,
            ["tenant"] = "tranquility",
            ["tier"] = "live",
            ["region"] = "world",
            ["aud"] = new[] { clientId, "EVE Online" },
            ["name"] = "Test Capsuleer",
            ["owner"] = "owner-hash",
            ["exp"] = now.AddSeconds(expiresIn).ToUnixTimeSeconds(),
            ["iat"] = now.AddSeconds(-10).ToUnixTimeSeconds(),
            ["iss"] = "login.eveonline.com",
        };

    private static Dictionary<string, object?> With(DateTimeOffset now, params (string Key, object? Value)[] changes)
    {
        var claims = Claims(EveSsoDefaults.ClientId, now);
        foreach (var (key, value) in changes)
        {
            claims[key] = value;
        }

        return claims;
    }

    private static string SignRsa(Dictionary<string, object?> claims, RSA? key = null, string kid = RsaKid)
        => SignRsaHeader(claims, "RS256", kid, key ?? RsaKey);

    private static string SignRsaHeader(Dictionary<string, object?> claims, string alg, string kid, RSA? key = null)
    {
        var header = B64(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["alg"] = alg, ["typ"] = "JWT", ["kid"] = kid }));
        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(claims));
        var input = Encoding.ASCII.GetBytes(header + "." + payload);
        var signature = (key ?? RsaKey).SignData(input, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return header + "." + payload + "." + B64(signature);
    }

    private static string SignHmac(Dictionary<string, object?> claims, string alg, string kid)
    {
        var header = B64(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["alg"] = alg, ["typ"] = "JWT", ["kid"] = kid }));
        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(claims));
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret"), Encoding.ASCII.GetBytes(header + "." + payload));
        return header + "." + payload + "." + B64(signature);
    }

    private static string SignEc(Dictionary<string, object?> claims)
    {
        var header = B64(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["alg"] = "ES256", ["typ"] = "JWT", ["kid"] = EcKid }));
        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(claims));
        var signature = EcKey.SignData(Encoding.ASCII.GetBytes(header + "." + payload), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return header + "." + payload + "." + B64(signature);
    }

    private static string Jwks(params (RSA Key, string Kid)[] extra)
    {
        var keys = new List<object?>
        {
            RsaJwk(RsaKey, RsaKid),
            EcJwk(),
        };
        keys.AddRange(extra.Select(item => RsaJwk(item.Key, item.Kid)));
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["keys"] = keys });
    }

    private static object RsaJwk(RSA rsa, string kid)
    {
        var p = rsa.ExportParameters(false);
        return new Dictionary<string, object?>
        {
            ["kty"] = "RSA", ["alg"] = "RS256", ["use"] = "sig", ["kid"] = kid,
            ["n"] = B64(p.Modulus!), ["e"] = B64(p.Exponent!),
        };
    }

    private static object EcJwk()
    {
        var p = EcKey.ExportParameters(false);
        return new Dictionary<string, object?>
        {
            ["kty"] = "EC", ["alg"] = "ES256", ["use"] = "sig", ["kid"] = EcKid, ["crv"] = "P-256",
            ["x"] = B64(p.Q.X!), ["y"] = B64(p.Q.Y!),
        };
    }

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Dictionary<string, string> ParseForm(string input)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in input.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((index < 0 ? pair : pair[..index]).Replace('+', ' '));
            var value = Uri.UnescapeDataString((index < 0 ? string.Empty : pair[(index + 1)..]).Replace('+', ' '));
            result.Add(key, value);
        }

        return result;
    }

    private static EveAuthorizationRequest ParseAuthorization(Uri uri)
        => new() { AuthorizationUri = uri, State = ParseForm(uri.Query.TrimStart('?'))["state"] };

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private sealed record HttpsResponse(int Status, string Headers, string Body);

    private static async Task<HttpsResponse> SendHttpsAsync(int port, string target, string method = "GET", IPAddress? address = null)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(address ?? IPAddress.Loopback, port);
        using var ssl = new SslStream(tcp.GetStream(), false);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        });
        var request = $"{method} {target} HTTP/1.1\r\nHost: localhost:{port}\r\nConnection: close\r\n\r\n";
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(request));
        await ssl.FlushAsync();
        using var reader = new StreamReader(ssl, Encoding.UTF8, false, 1024, leaveOpen: true);
        var response = await reader.ReadToEndAsync();
        var split = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headers = split >= 0 ? response[..split] : response;
        var body = split >= 0 ? response[(split + 4)..] : string.Empty;
        var statusLine = headers.Split("\r\n")[0].Split(' ');
        var status = statusLine.Length >= 2 && int.TryParse(statusLine[1], out var parsed) ? parsed : 0;
        return new HttpsResponse(status, headers, body);
    }
}
