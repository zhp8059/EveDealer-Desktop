using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MaoshaPort.Auth;

/// <summary>Public registration values for the "EVE工具集" application. The client secret is never stored here.</summary>
public static class EveSsoDefaults
{
    public const string PublicDataScope = "publicData";
    public const string ClientId = "974ee42083934a099d9d11bc720a24cb";
    public const string RedirectUri = "https://localhost:8001/sso/callback/";
    public const string MetadataUri = "https://login.eveonline.com/.well-known/oauth-authorization-server";
    public const string ClientSecretEnvironmentVariable = "EVE_SSO_CLIENT_SECRET";

    public static IReadOnlyList<string> EnabledScopes { get; } = Array.AsReadOnly(new[]
    {
        "publicData",
        "esi-location.read_location.v1",
        "esi-skills.read_skills.v1",
        "esi-wallet.read_character_wallet.v1",
        "esi-universe.read_structures.v1",
        "esi-search.search_structures.v1",
        "esi-killmails.read_killmails.v1",
        "esi-assets.read_assets.v1",
        "esi-planets.manage_planets.v1",
        "esi-markets.structure_markets.v1",
        "esi-corporations.read_structures.v1",
        "esi-characters.read_standings.v1",
        "esi-industry.read_character_jobs.v1",
        "esi-markets.read_character_orders.v1",
        "esi-characters.read_blueprints.v1",
        "esi-characters.read_corporation_roles.v1",
        "esi-contracts.read_character_contracts.v1",
        "esi-wallet.read_corporation_wallets.v1",
        "esi-corporations.read_divisions.v1",
        "esi-assets.read_corporation_assets.v1",
        "esi-corporations.read_blueprints.v1",
        "esi-contracts.read_corporation_contracts.v1",
        "esi-industry.read_corporation_jobs.v1",
        "esi-industry.read_corporation_mining.v1",
    });
}

public sealed class EveSsoOptions
{
    public string ClientId { get; init; } = EveSsoDefaults.ClientId;

    /// <summary>Keep out of source control. Supply through an environment variable or the host's secret store.</summary>
    public string ClientSecret { get; init; } = string.Empty;

    public Uri RedirectUri { get; init; } = new(EveSsoDefaults.RedirectUri);

    public IReadOnlyList<string> Scopes { get; init; } = EveSsoDefaults.EnabledScopes;

    public Uri MetadataUri { get; init; } = new(EveSsoDefaults.MetadataUri);

    public TimeSpan CallbackTimeout { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan MetadataCacheDuration { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan JwksCacheDuration { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Expiry grace only. Never added to the cached session lifetime.</summary>
    public TimeSpan ClockSkew { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Maximum lead of signed iat and nbf timestamps over a slow local clock.</summary>
    public TimeSpan FutureTokenTimeSkew { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>A cached access token this close to expiry is refreshed proactively.</summary>
    public TimeSpan RefreshBeforeExpiry { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan HttpTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Sends an S256 code challenge and code_verifier in addition to client authentication.</summary>
    public bool UsePkce { get; init; } = true;

    /// <summary>Optional existing HTTPS certificate for localhost; defaults to an ephemeral self-signed certificate.</summary>
    public X509Certificate2? CallbackCertificate { get; init; }

    public static EveSsoOptions FromEnvironment(string secretEnvironmentVariable = EveSsoDefaults.ClientSecretEnvironmentVariable)
    {
        var secret = Environment.GetEnvironmentVariable(secretEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException(
                $"EVE SSO client secret is missing. Set the {secretEnvironmentVariable} environment variable for this process.");
        }

        return new EveSsoOptions { ClientSecret = secret };
    }
}

public enum EveTokenTimeError { None, Expired, IssuedInFuture, NotYetValid, InvalidClaim }

public sealed class EveSsoException : Exception
{
    public EveSsoException(string error, string? errorDescription = null, HttpStatusCode? statusCode = null,
        string? responseBody = null, Exception? innerException = null)
        : base(string.IsNullOrWhiteSpace(errorDescription) ? error : $"{error}: {errorDescription}", innerException)
    {
        Error = error;
        ErrorDescription = errorDescription;
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    public EveTokenTimeError TimeError { get; init; }
    public long ClockLeadSeconds { get; init; }
    public string Error { get; }
    public string? ErrorDescription { get; }
    public HttpStatusCode? StatusCode { get; }
    public string? ResponseBody { get; }
}

public sealed class EveOAuthMetadata
{
    [JsonPropertyName("issuer")]
    public string Issuer { get; set; } = string.Empty;

    [JsonPropertyName("authorization_endpoint")]
    public string AuthorizationEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("token_endpoint")]
    public string TokenEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("userinfo_endpoint")]
    public string UserInfoEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("revocation_endpoint")]
    public string RevocationEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("jwks_uri")]
    public string JwksUri { get; set; } = string.Empty;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class EveAuthorizationRequest
{
    public Uri AuthorizationUri { get; init; } = null!;
    public string State { get; init; } = string.Empty;
    public Uri RedirectUri { get; init; } = null!;
    public IReadOnlyList<string> Scopes { get; init; } = Array.Empty<string>();
    public string? CodeVerifier { get; init; }
    public string? CodeChallenge { get; init; }

    public override string ToString() => $"EveAuthorizationRequest {{ State = {State}, Scopes = {Scopes.Count} }}";
}

public sealed class EveSsoCallbackResult
{
    public string State { get; init; } = string.Empty;
    public string? Code { get; init; }
    public string? Error { get; init; }
    public string? ErrorDescription { get; init; }
    public bool IsError => !string.IsNullOrEmpty(Error);
}

public sealed class EveJwtClaims
{
    public long CharacterId { get; init; }
    public string CharacterName { get; init; } = string.Empty;
    public IReadOnlyList<string> Scopes { get; init; } = Array.Empty<string>();
    public string Issuer { get; init; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? IssuedAt { get; init; }
    public string? JwtId { get; init; }
    public string? AuthorizedParty { get; init; }
    public IReadOnlyList<string> Audience { get; init; } = Array.Empty<string>();
    public string? KeyId { get; init; }
    public string? Algorithm { get; init; }
    public string Subject { get; init; } = string.Empty;
}

public sealed class EveAuthSession
{
    public string AccessToken { get; init; } = string.Empty;
    public string RefreshToken { get; init; } = string.Empty;
    public string TokenType { get; init; } = "Bearer";
    /// <summary>Local refresh deadline before applying RefreshBeforeExpiry, capped by signed exp.</summary>
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset IssuedAt { get; init; }
    public long CharacterId { get; init; }
    public string CharacterName { get; init; } = string.Empty;
    public IReadOnlyList<string> Scopes { get; init; } = Array.Empty<string>();
    public string Issuer { get; init; } = string.Empty;

    public bool IsExpired(DateTimeOffset now, TimeSpan clockSkew = default)
        => ExpiresAt <= now + clockSkew;

    /// <summary>Never includes either bearer token.</summary>
    public override string ToString()
        => $"EveAuthSession {{ CharacterId = {CharacterId}, CharacterName = {CharacterName}, ExpiresAt = {ExpiresAt:O}, Scopes = {Scopes.Count} }}";
}

public sealed class EveTokenResponse
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = string.Empty;

    [JsonPropertyName("expires_in")]
    public long ExpiresIn { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("token_type")]
    public string TokenType { get; set; } = string.Empty;

    [JsonPropertyName("scope")]
    public string? Scope { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

internal sealed class EveJwksDocument
{
    [JsonPropertyName("keys")]
    public List<EveJwk> Keys { get; set; } = new();
}

internal sealed class EveJwk
{
    [JsonPropertyName("kid")]
    public string? Kid { get; set; }

    [JsonPropertyName("kty")]
    public string? Kty { get; set; }

    [JsonPropertyName("alg")]
    public string? Alg { get; set; }

    [JsonPropertyName("use")]
    public string? Use { get; set; }

    [JsonPropertyName("n")]
    public string? N { get; set; }

    [JsonPropertyName("e")]
    public string? E { get; set; }

    [JsonPropertyName("crv")]
    public string? Crv { get; set; }

    [JsonPropertyName("x")]
    public string? X { get; set; }

    [JsonPropertyName("y")]
    public string? Y { get; set; }
}
