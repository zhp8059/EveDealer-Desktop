using System.Net;
using System.Text.Json;
using MaoshaPort.Common;

namespace MaoshaPort.Auth;

internal sealed class EveOAuthMetadataProvider
{
    private readonly HttpClient _http;
    private readonly EveSsoOptions _options;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _metadataGate = new(1, 1);
    private readonly SemaphoreSlim _jwksGate = new(1, 1);
    private EveOAuthMetadata? _metadata;
    private DateTimeOffset _metadataAt;
    private EveJwksDocument? _jwks;
    private DateTimeOffset _jwksAt;

    public EveOAuthMetadataProvider(HttpClient http, EveSsoOptions options, TimeProvider time)
    {
        _http = http;
        _options = options;
        _time = time;
    }

    public async Task<EveOAuthMetadata> GetMetadataAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && IsCached(_metadata, _metadataAt, _options.MetadataCacheDuration))
        {
            return _metadata!;
        }

        await _metadataGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && IsCached(_metadata, _metadataAt, _options.MetadataCacheDuration))
            {
                return _metadata!;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, _options.MetadataUri);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new EveSsoException("metadata_unavailable",
                    $"EVE SSO metadata request failed with HTTP {(int)response.StatusCode}.", response.StatusCode);
            }

            EveOAuthMetadata? metadata;
            try
            {
                metadata = JsonSerializer.Deserialize<EveOAuthMetadata>(body, JsonOptions.Default);
            }
            catch (JsonException ex)
            {
                throw new EveSsoException("invalid_metadata", "EVE SSO metadata is not valid JSON.", response.StatusCode, innerException: ex);
            }

            if (metadata is null)
            {
                throw new EveSsoException("invalid_metadata", "EVE SSO metadata was empty.", response.StatusCode);
            }

            RequireHttps(metadata.AuthorizationEndpoint, "authorization_endpoint");
            RequireHttps(metadata.TokenEndpoint, "token_endpoint");
            RequireHttps(metadata.JwksUri, "jwks_uri");
            if (!string.IsNullOrEmpty(metadata.RevocationEndpoint))
            {
                RequireHttps(metadata.RevocationEndpoint, "revocation_endpoint");
            }

            _metadata = metadata;
            _metadataAt = _time.GetUtcNow();
            return metadata;
        }
        finally
        {
            _metadataGate.Release();
        }
    }

    public async Task<EveJwksDocument> GetJwksAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && IsCached(_jwks, _jwksAt, _options.JwksCacheDuration))
        {
            return _jwks!;
        }

        await _jwksGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && IsCached(_jwks, _jwksAt, _options.JwksCacheDuration))
            {
                return _jwks!;
            }

            var metadata = await GetMetadataAsync(forceRefresh, cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, metadata.JwksUri);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new EveSsoException("jwks_unavailable",
                    $"EVE SSO signing-key request failed with HTTP {(int)response.StatusCode}.", response.StatusCode);
            }

            EveJwksDocument? jwks;
            try
            {
                jwks = JsonSerializer.Deserialize<EveJwksDocument>(body, JsonOptions.Default);
            }
            catch (JsonException ex)
            {
                throw new EveSsoException("invalid_jwks", "EVE SSO signing keys are not valid JSON.", response.StatusCode, innerException: ex);
            }

            if (jwks is null || jwks.Keys.Count == 0)
            {
                throw new EveSsoException("invalid_jwks", "EVE SSO signing-key set is empty.", response.StatusCode);
            }

            _jwks = jwks;
            _jwksAt = _time.GetUtcNow();
            return jwks;
        }
        finally
        {
            _jwksGate.Release();
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.HttpTimeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"EVE SSO request to {request.RequestUri} exceeded {_options.HttpTimeout}.");
        }
    }

    private bool IsCached<T>(T? value, DateTimeOffset fetchedAt, TimeSpan duration)
        where T : class
        => value is not null && _time.GetUtcNow() - fetchedAt < duration;

    private static void RequireHttps(string value, string field)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.IdnHost != "login.eveonline.com")
        {
            throw new EveSsoException("invalid_metadata", $"EVE SSO metadata field '{field}' must use HTTPS on login.eveonline.com.");
        }
    }

}
