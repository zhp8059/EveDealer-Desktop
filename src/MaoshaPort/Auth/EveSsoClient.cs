using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MaoshaPort.Common;

namespace MaoshaPort.Auth;

public enum EveLoginStage { Discovery, Waiting, Exchange, Validation }

/// <summary>
/// Native EVE Online OAuth 2.0 client for the registered "EVE工具集" application. Supports
/// authorization-code login with PKCE through the registered loopback HTTPS callback, RS256 /
/// ES256 JWT verification against EVE JWKS, refresh-token renewal and revocation.
/// </summary>
public sealed class EveSsoClient : IDisposable
{
    private readonly EveSsoOptions _options;
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly IReadOnlyList<string> _scopes;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly TimeProvider _time;
    private readonly EveOAuthMetadataProvider _provider;
    private readonly IEveSessionStore _store;
    private bool _disposed;

    public EveSsoClient(EveSsoOptions options, IEveSessionStore? sessionStore = null,
        HttpClient? httpClient = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _clientId = options.ClientId?.Trim() ?? string.Empty;
        if (_clientId.Length == 0 || _clientId.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("A valid EVE SSO ClientId is required.", nameof(options));
        }

        _clientSecret = options.ClientSecret?.Trim() ?? string.Empty;
        if (_clientSecret.Length == 0 && !options.UsePkce)
        {
            throw new ArgumentException("Either ClientSecret or UsePkce is required.", nameof(options));
        }

        ValidateRedirectUri(options.RedirectUri);
        if (!options.MetadataUri.IsAbsoluteUri || options.MetadataUri.Scheme != Uri.UriSchemeHttps ||
            !options.MetadataUri.IsDefaultPort || options.MetadataUri.UserInfo.Length != 0 || options.MetadataUri.IdnHost != "login.eveonline.com")
        {
            throw new ArgumentException("MetadataUri must be an HTTPS URI on login.eveonline.com.", nameof(options));
        }

        ValidatePositive(options.CallbackTimeout, nameof(options.CallbackTimeout));
        ValidatePositive(options.HttpTimeout, nameof(options.HttpTimeout));
        ValidatePositive(options.MetadataCacheDuration, nameof(options.MetadataCacheDuration));
        ValidatePositive(options.JwksCacheDuration, nameof(options.JwksCacheDuration));
        if (options.ClockSkew < TimeSpan.Zero || options.FutureTokenTimeSkew < TimeSpan.Zero ||
            options.RefreshBeforeExpiry < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Clock skew and refresh window cannot be negative.");
        }

        _scopes = NormalizeScopes(options.Scopes);
        _store = sessionStore ?? new InMemoryEveSessionStore();
        _time = timeProvider ?? TimeProvider.System;
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
        }, disposeHandler: true);
        _provider = new EveOAuthMetadataProvider(_http, options, _time);
    }

    public string ClientId => _clientId;
    public Uri RedirectUri => _options.RedirectUri;
    public IReadOnlyList<string> RequestedScopes => _scopes;
    public IEveSessionStore SessionStore => _store;

    public async Task<EveOAuthMetadata> DiscoverAsync(CancellationToken cancellationToken = default)
        => await _provider.GetMetadataAsync(false, cancellationToken).ConfigureAwait(false);

    /// <summary>Creates a state + optional PKCE authorization request. No secret or verifier is placed in the URL.</summary>
    public async Task<EveAuthorizationRequest> CreateAuthorizationRequestAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var metadata = await _provider.GetMetadataAsync(false, cancellationToken).ConfigureAwait(false);
        var state = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        string? verifier = null;
        string? challenge = null;
        if (_options.UsePkce)
        {
            verifier = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
            challenge = Base64Url.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        }

        var query = new List<KeyValuePair<string, string?>>
        {
            new("response_type", "code"),
            new("client_id", _clientId),
            new("redirect_uri", _options.RedirectUri.AbsoluteUri),
            new("scope", string.Join(" ", _scopes)),
            new("state", state),
        };
        if (verifier is not null)
        {
            query.Add(new("code_challenge", challenge));
            query.Add(new("code_challenge_method", "S256"));
        }

        var separator = metadata.AuthorizationEndpoint.Contains('?') ? "&" : "?";
        var builder = new StringBuilder(metadata.AuthorizationEndpoint).Append(separator);
        for (var index = 0; index < query.Count; index++)
        {
            if (index > 0)
            {
                builder.Append('&');
            }

            builder.Append(Uri.EscapeDataString(query[index].Key)).Append('=').Append(Uri.EscapeDataString(query[index].Value ?? string.Empty));
        }

        return new EveAuthorizationRequest
        {
            AuthorizationUri = new Uri(builder.ToString()),
            State = state,
            RedirectUri = _options.RedirectUri,
            Scopes = _scopes,
            CodeVerifier = verifier,
            CodeChallenge = challenge,
        };
    }

    /// <summary>
    /// Full desktop login: starts the loopback listener first, opens EVE's authorization page with
    /// the system browser (or the supplied delegate, e.g. a WebView2 navigator), verifies state,
    /// exchanges the code, cryptographically validates the JWT and stores the session.
    /// </summary>
    public async Task<EveAuthSession> AuthenticateInteractiveAsync(Func<Uri, Task>? openBrowser = null,
        CancellationToken cancellationToken = default, Action<EveLoginStage>? stage = null)
    {
        ThrowIfDisposed();
        await using var listener = new EveSsoCallbackListener(_options.RedirectUri, _options.CallbackCertificate);
        listener.Start();
        var request = await CreateAuthorizationRequestAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var callbackTask = listener.WaitForCallbackAsync(request.State, _options.CallbackTimeout, wait.Token);
        try
        {
            if (openBrowser is null) LaunchSystemBrowser(request.AuthorizationUri);
            else await openBrowser(request.AuthorizationUri).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            wait.Cancel();
            try { await callbackTask.ConfigureAwait(false); }
            catch (Exception e) when (e is OperationCanceledException or EveSsoException) { }
            throw;
        }
        stage?.Invoke(EveLoginStage.Waiting);
        var callback = await callbackTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (callback.IsError)
            throw new EveSsoException(callback.Error!, callback.ErrorDescription);

        stage?.Invoke(EveLoginStage.Exchange);
        return await ExchangeAuthorizationCodeAsync(request, callback.Code!, cancellationToken, stage).ConfigureAwait(false);
    }

    /// <summary>Exchanges a state-verified authorization code and validates the returned access-token JWT.</summary>
    public async Task<EveAuthSession> ExchangeAuthorizationCodeAsync(EveAuthorizationRequest request, string code,
        CancellationToken cancellationToken = default, Action<EveLoginStage>? stage = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("Authorization code is required.", nameof(code));
        }

        if (_options.UsePkce && string.IsNullOrEmpty(request.CodeVerifier))
        {
            throw new ArgumentException("This client requires PKCE but the request has no code verifier.", nameof(request));
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code),
        };
        if (!string.IsNullOrEmpty(request.CodeVerifier))
        {
            form.Add(new("code_verifier", request.CodeVerifier));
        }

        if (_clientSecret.Length == 0)
        {
            form.Add(new("client_id", _clientId));
        }

        var token = await RequestTokenAsync(form, cancellationToken).ConfigureAwait(false);
        stage?.Invoke(EveLoginStage.Validation);
        var session = await BuildSessionAsync(token, fallbackRefreshToken: null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        _store.Save(session);
        return session;
    }

    /// <summary>Uses grant_type=refresh_token. Preserves the old refresh token if EVE does not rotate it.</summary>
    public async Task<EveAuthSession> RefreshAsync(EveAuthSession session, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrEmpty(session.RefreshToken))
        {
            throw new EveSsoException("invalid_grant", "The session has no refresh token.");
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "refresh_token"),
            new("refresh_token", session.RefreshToken),
        };
        if (_clientSecret.Length == 0)
        {
            form.Add(new("client_id", _clientId));
        }

        try
        {
            var token = await RequestTokenAsync(form, cancellationToken).ConfigureAwait(false);
            var refreshed = await BuildSessionAsync(token, session.RefreshToken, cancellationToken).ConfigureAwait(false);
            _store.Save(refreshed);
            return refreshed;
        }
        catch (EveSsoException ex) when (ex.Error == "invalid_grant")
        {
            _store.Clear();
            throw;
        }
    }

    /// <summary>Returns the stored session, refreshing it when it is inside the configured expiry window.</summary>
    public async Task<EveAuthSession> GetValidSessionAsync(bool forceRefresh = false, TimeSpan? refreshBeforeExpiry = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var current = _store.Current ?? throw new EveSsoException("not_authenticated", "No EVE session is stored.");
        var window = refreshBeforeExpiry ?? _options.RefreshBeforeExpiry;
        if (forceRefresh || current.IsExpired(_time.GetUtcNow(), window))
        {
            return await RefreshAsync(current, cancellationToken).ConfigureAwait(false);
        }

        return current;
    }

    /// <summary>Revokes the stored refresh token at EVE's revocation endpoint and clears local state regardless.</summary>
    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var session = _store.Current;
        try
        {
            if (session is not null && !string.IsNullOrEmpty(session.RefreshToken))
            {
                var metadata = await _provider.GetMetadataAsync(false, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(metadata.RevocationEndpoint))
                {
                    throw new EveSsoException("revocation_unavailable", "EVE metadata did not advertise a revocation endpoint.");
                }

                var form = new List<KeyValuePair<string, string>>
                {
                    new("token", session.RefreshToken),
                    new("token_type_hint", "refresh_token"),
                };
                await SendFormAsync(HttpMethod.Post, metadata.RevocationEndpoint, form, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _store.Clear();
        }
    }

    private async Task<EveTokenResponse> RequestTokenAsync(IReadOnlyList<KeyValuePair<string, string>> form,
        CancellationToken cancellationToken)
    {
        var metadata = await _provider.GetMetadataAsync(false, cancellationToken).ConfigureAwait(false);
        var body = await SendFormAsync(HttpMethod.Post, metadata.TokenEndpoint, form, cancellationToken).ConfigureAwait(false);
        try
        {
            var token = JsonSerializer.Deserialize<EveTokenResponse>(body, JsonOptions.Default);
            if (token is null || string.IsNullOrWhiteSpace(token.AccessToken))
            {
                throw new EveSsoException("invalid_token_response", "EVE token response did not contain an access_token.");
            }

            return token;
        }
        catch (JsonException ex)
        {
            throw new EveSsoException("invalid_token_response", "EVE token response was not valid JSON.", innerException: ex);
        }
    }

    private async Task<string> SendFormAsync(HttpMethod method, string endpoint, IReadOnlyList<KeyValuePair<string, string>> form,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        if (_clientSecret.Length > 0)
        {
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(_clientId + ":" + _clientSecret));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }

        request.Content = new FormUrlEncodedContent(form);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.HttpTimeout);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"EVE SSO request exceeded {_options.HttpTimeout}.");
        }

        using (response)
        {
            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"EVE SSO request exceeded {_options.HttpTimeout}.");
            }

            if (response.IsSuccessStatusCode)
            {
                return body;
            }

            var (error, description) = ReadOAuthError(body, response.StatusCode);
            throw new EveSsoException(error, description, response.StatusCode, body);
        }
    }

    private async Task<EveAuthSession> BuildSessionAsync(EveTokenResponse token, string? fallbackRefreshToken,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(token.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            throw new EveSsoException("invalid_token_response", "EVE token response has an unsupported token_type.");
        }

        var refreshToken = !string.IsNullOrEmpty(token.RefreshToken) ? token.RefreshToken : fallbackRefreshToken;
        if (string.IsNullOrEmpty(refreshToken))
        {
            throw new EveSsoException("invalid_token_response", "EVE token response did not contain a refresh_token.");
        }

        var received = _time.GetUtcNow();
        var claims = await EveJwtValidator.ValidateAsync(token.AccessToken, _clientId, _provider, _options, _time, cancellationToken)
            .ConfigureAwait(false);
        // Start the local lifetime before key discovery. A slow clock must not delay refresh past server expiry.
        var expiresAt = claims.ExpiresAt;
        if (claims.IssuedAt is { } issued && issued > received)
            expiresAt -= issued - received;
        if (token.ExpiresIn > 0 && token.ExpiresIn < (expiresAt - received).TotalSeconds)
            expiresAt = received.AddSeconds(token.ExpiresIn);
        if (expiresAt <= _time.GetUtcNow())
            throw new EveSsoException("invalid_token", "No usable lifetime remains.")
                { TimeError = EveTokenTimeError.Expired };

        return new EveAuthSession
        {
            AccessToken = token.AccessToken,
            RefreshToken = refreshToken,
            TokenType = "Bearer",
            ExpiresAt = expiresAt,
            IssuedAt = claims.IssuedAt ?? received,
            CharacterId = claims.CharacterId,
            CharacterName = claims.CharacterName,
            Scopes = claims.Scopes,
            Issuer = claims.Issuer,
        };
    }

    private static (string Error, string? Description) ReadOAuthError(string body, HttpStatusCode status)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var error = document.RootElement.TryGetProperty("error", out var errorElement) && errorElement.ValueKind == JsonValueKind.String
                    ? errorElement.GetString()
                    : null;
                var description = document.RootElement.TryGetProperty("error_description", out var descriptionElement)
                                  && descriptionElement.ValueKind == JsonValueKind.String
                    ? descriptionElement.GetString()
                    : null;
                if (!string.IsNullOrEmpty(error))
                {
                    return (error, description);
                }
            }
        }
        catch (JsonException)
        {
        }

        return ("oauth_error", $"EVE SSO endpoint returned HTTP {(int)status}.");
    }

    private static IReadOnlyList<string> NormalizeScopes(IReadOnlyList<string>? scopes)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string scope)
        {
            if (string.IsNullOrWhiteSpace(scope) || scope.Any(char.IsWhiteSpace))
            {
                throw new ArgumentException($"Invalid EVE scope '{scope}'.", nameof(scopes));
            }

            if (seen.Add(scope))
            {
                result.Add(scope);
            }
        }

        Add(EveSsoDefaults.PublicDataScope);
        if (scopes is not null)
        {
            foreach (var scope in scopes)
            {
                Add(scope.Trim());
            }
        }

        return result.AsReadOnly();
    }

    private static void ValidateRedirectUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps
            || !(uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host is "127.0.0.1" or "::1" or "[::1]")
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo)
            || (uri.Port != -1 && uri.Port is < 0 or > 65535))
        {
            throw new ArgumentException("RedirectUri must be an HTTPS loopback URI without query, fragment or user info.", nameof(uri));
        }
    }

    private static void ValidatePositive(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(name, "Duration must be positive.");
        }
    }

    private static void LaunchSystemBrowser(Uri uri)
    {
        try
        {
            var process = Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
            process?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new EveSsoException("browser_launch_failed", "Could not open the system browser for EVE SSO.", innerException: ex);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}
