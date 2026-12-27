using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MaoshaPort.Auth;

internal static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Decode(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length % 4 == 1)
        {
            throw new FormatException("Invalid base64url value.");
        }

        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Convert.FromBase64String(padded);
    }
}

/// <summary>
/// Validates EVE SSO access-token JWTs without third-party JWT packages: ASN.1-free RSA/ECDSA
/// primitives are in the BCL; claims follow developers.eveonline.com/docs/services/sso.
/// </summary>
internal static class EveJwtValidator
{
    private const string CharacterPrefix = "CHARACTER:EVE:";
    private const int MaxTokenLength = 65536;
    private static readonly HashSet<string> AcceptedIssuers = new(StringComparer.Ordinal)
    {
        "login.eveonline.com",
        "https://login.eveonline.com",
        "https://login.eveonline.com/",
    };

    public static async Task<EveJwtClaims> ValidateAsync(string? token, string clientId,
        EveOAuthMetadataProvider provider, EveSsoOptions options, TimeProvider time, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength)
        {
            throw Invalid("The access token is empty or too large.");
        }

        var parts = token.Split('.');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0 || parts[2].Length == 0)
        {
            throw Invalid("The access token is not a compact JWS.");
        }

        byte[] headerBytes;
        byte[] payloadBytes;
        byte[] signature;
        try
        {
            headerBytes = Base64Url.Decode(parts[0]);
            payloadBytes = Base64Url.Decode(parts[1]);
            signature = Base64Url.Decode(parts[2]);
        }
        catch (FormatException ex)
        {
            throw Invalid("The access token contains invalid base64url data.", ex);
        }

        string alg;
        string kid;
        try
        {
            using var header = JsonDocument.Parse(headerBytes);
            if (header.RootElement.ValueKind != JsonValueKind.Object
                || !TryGetString(header.RootElement, "alg", out alg)
                || !TryGetString(header.RootElement, "kid", out kid))
            {
                throw Invalid("The access token header is missing alg or kid.");
            }
        }
        catch (JsonException ex)
        {
            throw Invalid("The access token header is not valid JSON.", ex);
        }

        if (alg is not ("RS256" or "ES256"))
        {
            throw Invalid($"Unsupported access token algorithm '{alg}'.");
        }

        EveJwk? key = null;
        var refreshed = false;
        while (true)
        {
            var jwks = await provider.GetJwksAsync(refreshed, cancellationToken).ConfigureAwait(false);
            key = jwks.Keys.FirstOrDefault(candidate =>
                string.Equals(candidate.Kid, kid, StringComparison.Ordinal)
                && string.Equals(candidate.Alg, alg, StringComparison.Ordinal)
                && (candidate.Use is null || candidate.Use == "sig")
                && (alg == "RS256" ? candidate.Kty == "RSA" : candidate.Kty == "EC"));
            if (key is not null)
            {
                break;
            }

            if (refreshed)
            {
                throw Invalid("No matching EVE SSO signing key was found for this token.");
            }

            refreshed = true;
        }

        var signingInput = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        bool verified;
        try
        {
            verified = alg == "RS256"
                ? VerifyRsa(key!, signingInput, signature)
                : VerifyEcdsa(key!, signingInput, signature);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            throw Invalid("The access token signature could not be verified.", ex);
        }

        if (!verified)
        {
            throw Invalid("The access token signature is invalid.");
        }

        try
        {
            using var payload = JsonDocument.Parse(payloadBytes);
            return ValidateClaims(payload.RootElement, clientId, alg, kid, options, time);
        }
        catch (JsonException ex)
        {
            throw Invalid("The access token payload is not valid JSON.", ex);
        }
        catch (FormatException ex)
        {
            throw Invalid("The access token contains an invalid claim.", ex);
        }
    }

    private static EveJwtClaims ValidateClaims(JsonElement root, string clientId, string alg, string kid,
        EveSsoOptions options, TimeProvider time)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("The access token payload is not an object.");
        }

        if (!TryGetString(root, "iss", out var issuer) || !AcceptedIssuers.Contains(issuer))
        {
            throw Invalid("The access token issuer is not EVE SSO.");
        }

        var nowSeconds = time.GetUtcNow().ToUnixTimeSeconds();
        var expirySkew = (long)Math.Ceiling(options.ClockSkew.TotalSeconds);
        var futureSkew = (long)Math.Ceiling(options.FutureTokenTimeSkew.TotalSeconds);

        long ReadTime(string name)
        {
            if (!TryGetInt64(root, name, out var value) ||
                value < DateTimeOffset.MinValue.ToUnixTimeSeconds() || value > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                throw new EveSsoException("invalid_token", $"Missing or malformed {name} claim.")
                    { TimeError = EveTokenTimeError.InvalidClaim };
            return value;
        }

        var exp = ReadTime("exp");
        if (exp <= nowSeconds - expirySkew)
            throw new EveSsoException("invalid_token", "The access token has expired.")
                { TimeError = EveTokenTimeError.Expired };

        DateTimeOffset? issuedAt = null;
        if (root.TryGetProperty("iat", out _))
        {
            var iat = ReadTime("iat");
            if (iat > nowSeconds + futureSkew)
                throw new EveSsoException("invalid_token", "The access token was issued in the future.")
                    { TimeError = EveTokenTimeError.IssuedInFuture, ClockLeadSeconds = iat - nowSeconds };
            issuedAt = DateTimeOffset.FromUnixTimeSeconds(iat);
        }

        if (root.TryGetProperty("nbf", out _))
        {
            var nbf = ReadTime("nbf");
            if (nbf > nowSeconds + futureSkew)
                throw new EveSsoException("invalid_token", "The access token is not valid yet.")
                    { TimeError = EveTokenTimeError.NotYetValid, ClockLeadSeconds = nbf - nowSeconds };
            if (nbf >= exp)
                throw new EveSsoException("invalid_token", "Inconsistent validity interval.")
                    { TimeError = EveTokenTimeError.InvalidClaim };
        }

        var audience = new List<string>();
        if (!root.TryGetProperty("aud", out var aud) || aud.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("The access token audience must be an array.");
        }

        foreach (var item in aud.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw Invalid("The access token audience contains a non-string value.");
            }

            audience.Add(item.GetString()!);
        }

        if (!audience.Contains(clientId, StringComparer.Ordinal) || !audience.Contains("EVE Online", StringComparer.Ordinal))
        {
            throw Invalid("The access token audience does not belong to this application.");
        }

        string? azp = null;
        if (root.TryGetProperty("azp", out var azpElement))
        {
            if (azpElement.ValueKind != JsonValueKind.String || azpElement.GetString() != clientId)
            {
                throw Invalid("The access token authorized party does not match the client.");
            }

            azp = azpElement.GetString();
        }

        if (!TryGetString(root, "sub", out var subject) || !subject.StartsWith(CharacterPrefix, StringComparison.Ordinal)
            || !long.TryParse(subject.AsSpan(CharacterPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var characterId)
            || characterId <= 0)
        {
            throw Invalid("The access token subject is not an EVE character.");
        }

        if (!TryGetString(root, "name", out var name))
        {
            throw Invalid("The access token has no character name.");
        }

        var scopes = new List<string>();
        if (root.TryGetProperty("scp", out var scp))
        {
            if (scp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in scp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        throw Invalid("The access token scp claim is invalid.");
                    }

                    scopes.Add(item.GetString()!);
                }
            }
            else if (scp.ValueKind == JsonValueKind.String)
            {
                scopes.AddRange(scp.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            }
            else
            {
                throw Invalid("The access token scp claim is invalid.");
            }
        }

        string? jti = TryGetString(root, "jti", out var value) ? value : null;
        return new EveJwtClaims
        {
            CharacterId = characterId,
            CharacterName = name,
            Scopes = scopes.AsReadOnly(),
            Issuer = issuer,
            ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(exp),
            IssuedAt = issuedAt,
            JwtId = jti,
            AuthorizedParty = azp,
            Audience = audience.AsReadOnly(),
            KeyId = kid,
            Algorithm = alg,
            Subject = subject,
        };
    }

    private static bool VerifyRsa(EveJwk key, byte[] input, byte[] signature)
    {
        if (string.IsNullOrEmpty(key.N) || string.IsNullOrEmpty(key.E))
        {
            throw new FormatException("RSA JWK is incomplete.");
        }

        var parameters = new RSAParameters
        {
            Modulus = Base64Url.Decode(key.N),
            Exponent = Base64Url.Decode(key.E),
        };
        using var rsa = RSA.Create();
        rsa.ImportParameters(parameters);
        return rsa.VerifyData(input, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static bool VerifyEcdsa(EveJwk key, byte[] input, byte[] signature)
    {
        if (key.Crv != "P-256" || string.IsNullOrEmpty(key.X) || string.IsNullOrEmpty(key.Y) || signature.Length != 64)
        {
            throw new FormatException("EC JWK or ES256 signature is malformed.");
        }

        var x = Base64Url.Decode(key.X);
        var y = Base64Url.Decode(key.Y);
        if (x.Length != 32 || y.Length != 32)
        {
            throw new FormatException("P-256 coordinates must be 32 bytes.");
        }

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportParameters(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = x, Y = y },
        });
        return ecdsa.VerifyData(input, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static bool TryGetString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString() ?? string.Empty;
        return value.Length > 0;
    }

    private static bool TryGetInt64(JsonElement element, string name, out long value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property)
               && property.ValueKind == JsonValueKind.Number
               && property.TryGetInt64(out value);
    }

    private static EveSsoException Invalid(string description, Exception? inner = null)
        => new("invalid_token", description, innerException: inner);
}
