using System.Collections.Concurrent;
using System.IO;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Storage;
using MaoshaPort.Auth;
using System.Security.Cryptography.X509Certificates;

namespace EveDealer.Core.Auth;

// MaoshaPort owns PKCE, the loopback callback, JWT verification and token rotation.
// The desktop keeps a separate Windows-protected session for each character.
public sealed class SsoAuthService(AppConfig config, DealerDb db)
{
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _gates = new();

    public static X509Certificate2? TrustedCallbackCertificate(string host) => LoginCertificate.Find(host);

    public static EveSsoOptions Options(string clientId, string callback, IReadOnlyList<string> scopes, X509Certificate2? certificate=null)
    {
        if (clientId.Length != 32 || !clientId.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Client ID 应为 32 位十六进制。");
        if (!Uri.TryCreate(callback, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host is not ("localhost" or "127.0.0.1") || uri.Port <= 0 || uri.UserInfo != "" ||
            uri.Query != "" || uri.Fragment != "")
            throw new InvalidDataException("请在设置中填写与 EVE 应用一致的 HTTPS 本机回调地址。");
        if (scopes.Count == 0 || AppConfig.AuditScopes(scopes).Count > 0)
            throw new InvalidDataException("仅可申请已选择的读取权限。");
        return new EveSsoOptions { ClientId = clientId, RedirectUri = uri, Scopes = scopes, UsePkce = true, CallbackCertificate=certificate };
    }

    public static async Task<EveAuthSession> AuthorizeOnceAsync(string clientId, string callback,
        IReadOnlyList<string> scopes, CancellationToken ct)
    {
        var settings = Options(clientId, callback, scopes);
        using var cert = await Task.Run(() => TrustedCallbackCertificate(settings.RedirectUri.Host),ct);
        ct.ThrowIfCancellationRequested();
        if(cert==null)throw new InvalidDataException("HTTPS 本机回调证书不受信任。请先到「设置 → 角色授权 → 修复登录证书」完成检查，再登录。");
        using var client = new EveSsoClient(Options(clientId,callback,scopes,cert));
        try
        {
            var session = await client.AuthenticateInteractiveAsync(cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            if (session.ExpiresAt <= DateTimeOffset.UtcNow) throw new InvalidDataException("授权已到期，请重新登录。");
            return session;
        }
        catch (EveSsoException e)
        {
            throw new InvalidDataException(e.Error == "access_denied" ? "已拒绝授权，保留原记录。" : "EVE 身份验证未通过，请检查应用登记后重新登录。");
        }
        catch (System.Net.Sockets.SocketException)
        {
            throw new InvalidDataException("无法监听本机回调，请检查回调端口是否已占用。");
        }
    }

    private AuthTokenRecord Save(EveAuthSession session,AuthTokenRecord? previous=null)
    {
        var record = new AuthTokenRecord(session.CharacterId, session.CharacterName, string.Join(' ', session.Scopes),
            TokenProtector.Protect(session.RefreshToken), TokenProtector.Protect(session.AccessToken),
            session.ExpiresAt.ToUnixTimeSeconds(), false);
        db.SaveToken(record,previous);
        return record;
    }

    public async Task<AuthTokenRecord> LoginInteractiveAsync(IReadOnlyList<string> scopes, CancellationToken ct = default)
    {
        var session = await AuthorizeOnceAsync(config.ResolveClientId(), config.ResolveCallbackUrl(), scopes, ct);
        var gate = _gates.GetOrAdd(session.CharacterId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try { return Save(session); }
        finally { gate.Release(); }
    }

    public async Task<string> GetValidAccessTokenAsync(long characterId, CancellationToken ct = default) =>
        (await GetSessionAsync(characterId,ct)).Access;

    internal async Task<(string Access,AuthTokenRecord Record)> GetSessionAsync(long characterId,CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(characterId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var saved = db.GetToken(characterId);
            if (saved is null || saved.NeedsRelogin)
                throw new InvalidDataException("角色未登录或授权失效，请重新登录。");
            if (saved.AccessToken.StartsWith("dpapi:", StringComparison.Ordinal) &&
                saved.ExpiresAtUnix > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120)
                return (TokenProtector.Unprotect(saved.AccessToken),saved);

            var scopes = saved.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            using var client = new EveSsoClient(Options(config.ResolveClientId(), config.ResolveCallbackUrl(), scopes));
            var refreshed = await client.RefreshAsync(new EveAuthSession
            {
                CharacterId = characterId, RefreshToken = TokenProtector.Unprotect(saved.ProtectedRefreshToken)
            }, ct);
            if (refreshed.CharacterId != characterId || refreshed.ExpiresAt <= DateTimeOffset.UtcNow)
                throw new InvalidDataException("角色不一致或授权已过期，未更新记录。");
            return (refreshed.AccessToken,Save(refreshed,saved));
        }
        catch (EveSsoException e)
        {
            if (e.Error == "invalid_grant")
            {
                db.MarkNeedsRelogin(characterId);
                throw new InvalidDataException("角色授权失效，请重新登录。");
            }
            throw new InvalidDataException("EVE 令牌刷新失败，已保留原记录。");
        }
        finally { gate.Release(); }
    }
}
