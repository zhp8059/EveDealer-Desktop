using MaoshaPort.Auth;

namespace MaoshaPort.Tests;

/// <summary>
/// Opt-in non-interactive checks with the registered EVE application. The secret is read only
/// from EVE_SSO_CLIENT_SECRET. No browser login is possible in automated tests, so it verifies
/// discovery, authorization URL construction and that EVE accepts client authentication for
/// both token grants by expecting invalid_grant (not invalid_client) for deliberately fake codes.
/// </summary>
internal static class EveSsoLiveTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("LIVE EVE: discovery, authorization URL and OAuth client authentication", Run);
    }

    private static async Task Run()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EveSsoDefaults.ClientSecretEnvironmentVariable)))
        {
            Console.WriteLine($"      EVE live check skipped: set {EveSsoDefaults.ClientSecretEnvironmentVariable} for this process");
            return;
        }

        var options = EveSsoOptions.FromEnvironment();
        using var sso = new EveSsoClient(options);
        var metadata = await sso.DiscoverAsync();
        AssertEx.Equal("https://login.eveonline.com/v2/oauth/authorize", metadata.AuthorizationEndpoint);
        AssertEx.Equal("https://login.eveonline.com/v2/oauth/token", metadata.TokenEndpoint);
        AssertEx.Equal("https://login.eveonline.com/oauth/jwks", metadata.JwksUri);
        AssertEx.True(metadata.RevocationEndpoint.StartsWith("https://", StringComparison.Ordinal));

        var request = await sso.CreateAuthorizationRequestAsync();
        AssertEx.Equal("login.eveonline.com", request.AuthorizationUri.Host);
        var query = Parse(request.AuthorizationUri.Query);
        AssertEx.Equal("code", query["response_type"]);
        AssertEx.Equal(EveSsoDefaults.ClientId, query["client_id"]);
        AssertEx.Equal(EveSsoDefaults.RedirectUri, query["redirect_uri"]);
        AssertEx.Equal(string.Join(" ", sso.RequestedScopes), query["scope"]);
        AssertEx.Equal("S256", query["code_challenge_method"]);
        AssertEx.Equal(query["code_challenge"], Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(request.CodeVerifier!))).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        AssertEx.False(request.AuthorizationUri.AbsoluteUri.Contains(options.ClientSecret, StringComparison.Ordinal));

        // A deliberately fake refresh token distinguishes client authentication failure
        // (invalid_client, HTTP 401) from a valid client whose grant is simply invalid (invalid_grant, HTTP 400).
        var fakeSession = new EveAuthSession
        {
            AccessToken = "not-used",
            RefreshToken = "maosha-port-not-a-real-refresh-token",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        };
        try
        {
            await sso.RefreshAsync(fakeSession);
            throw new Exception("EVE unexpectedly accepted a fake refresh token.");
        }
        catch (EveSsoException ex) when (ex.Error == "invalid_grant")
        {
            Console.WriteLine("      EVE accepted Basic client authentication on the refresh_token grant (fake token rejected as invalid_grant)");
        }
        catch (EveSsoException ex) when (ex.Error == "invalid_client")
        {
            Console.WriteLine($"      EVE rejected client authentication ({ex.ErrorDescription ?? "invalid_client"}); check the local secret and app registration");
            throw;
        }

        // EVE currently renders an opaque HTML HTTP 500 for a fabricated authorization code
        // (also for the plain official code-only request). That path is therefore reported as
        // inconclusive here; client authentication is already proven by the refresh grant above.
        try
        {
            await sso.ExchangeAuthorizationCodeAsync(request, "maosha-port-not-a-real-code");
            throw new Exception("EVE unexpectedly accepted a fake authorization code.");
        }
        catch (EveSsoException ex) when (ex.Error == "invalid_grant")
        {
            Console.WriteLine("      EVE also rejected the fabricated authorization code with invalid_grant");
        }
        catch (EveSsoException ex) when (ex.Error == "invalid_client")
        {
            Console.WriteLine($"      EVE rejected authorization-code client authentication ({ex.ErrorDescription ?? "invalid_client"}); check the local secret and app registration");
            throw;
        }
        catch (EveSsoException ex) when (ex.StatusCode == System.Net.HttpStatusCode.InternalServerError && ex.ResponseBody?.Contains("<html", StringComparison.OrdinalIgnoreCase) == true)
        {
            Console.WriteLine("      Fabricated authorization code produced EVE's opaque HTML HTTP 500 (inconclusive); a real user consent code is required for that final step");
        }
        catch (EveSsoException ex)
        {
            Console.WriteLine($"      EVE returned HTTP {(int?)ex.StatusCode}: {ex.Error}: {ex.ErrorDescription}");
            throw;
        }
    }

    private static Dictionary<string, string> Parse(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((index < 0 ? pair : pair[..index]).Replace('+', ' '));
            var value = Uri.UnescapeDataString((index < 0 ? string.Empty : pair[(index + 1)..]).Replace('+', ' '));
            result[key] = value;
        }

        return result;
    }
}
