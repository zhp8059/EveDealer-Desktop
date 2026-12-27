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
        CancellationToken ct, Action<EveLoginStage>? progress = null)
    {
        var scopes = AppConfig.LoginScopes;
        var settings = Options(clientId, callback, scopes);
        using var cert = await Task.Run(() => TrustedCallbackCertificate(settings.RedirectUri.Host),ct);
        ct.ThrowIfCancellationRequested();
        if(cert==null)throw new InvalidDataException("HTTPS 本机回调证书不受信任。请先到「设置 → 角色授权 → 修复登录证书」完成检查，再登录。");
        using var client = new EveSsoClient(Options(clientId,callback,scopes,cert));
        var stage = EveLoginStage.Discovery;
        try
        {
            var session = await client.AuthenticateInteractiveAsync(cancellationToken: ct, stage: value =>
            {
                stage = value;
                progress?.Invoke(value);
            });
            ct.ThrowIfCancellationRequested();
            if (session.ExpiresAt <= DateTimeOffset.UtcNow) throw new InvalidDataException("授权已到期，请重新登录。");
            return session;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is EveSsoException or System.Net.Sockets.SocketException or
            HttpRequestException or TimeoutException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidDataException(LoginError(stage, e));
        }
    }

    // Only show local labels. OAuth responses may contain credentials or untrusted text.
    internal static string LoginError(EveLoginStage stage, Exception error)
    {
        string phase = stage switch
        {
            EveLoginStage.Waiting => "浏览器授权",
            EveLoginStage.Exchange => "已收到回调，换取令牌",
            EveLoginStage.Validation => "已收到回调，验证身份",
            _ => "获取 EVE 登录配置"
        };
        if (error is System.Net.Sockets.SocketException) return "无法监听本机回调，请检查回调端口是否已占用。";
        if (error is TimeoutException or OperationCanceledException) return phase + "超时，请检查网络后重试。";
        if (error is not EveSsoException e) return phase + "时连接失败，请检查网络后重试。";
        if (e.TimeError != EveTokenTimeError.None) return "已收到回调，" + TokenTimeMessage(e);
        return e.Error switch
        {
            "callback_timeout" when stage == EveLoginStage.Waiting => "等待浏览器授权超时，未收到有效回调。请重新登录并检查本机回调地址与证书。",
            "access_denied" => "已拒绝授权，保留原记录。",
            "browser_launch_failed" => "无法打开系统浏览器，请检查默认浏览器设置。",
            "invalid_grant" when stage == EveLoginStage.Exchange => "已收到回调，但授权码无效或已过期，请重新登录。",
            "invalid_client" or "unauthorized_client" => phase + "失败，EVE 未接受客户端登记，请核对 Client ID 和应用类型。",
            "invalid_scope" => "EVE 未接受请求的授权范围，请核对应用登记的权限清单。",
            "invalid_token_response" => "已收到回调，但 EVE 返回的令牌数据不完整或格式无效。",
            "invalid_token" => "已收到回调，但身份令牌未通过签名或身份信息校验，保留原记录。",
            "invalid_jwks" or "jwks_unavailable" => "身份验证所需的 EVE 签名密钥不可用，请稍后重试。",
            "invalid_metadata" or "metadata_unavailable" => "EVE 登录配置不可用，请稍后重试。",
            _ => phase + "失败" + (e.StatusCode is {} status ? $"（HTTP {(int)status}）" : "") + "，保留原记录。"
        };
    }

    private static string TokenTimeMessage(EveSsoException e) => e.TimeError switch
    {
        EveTokenTimeError.IssuedInFuture => $"令牌签发时间比本机快 {e.ClockLeadSeconds} 秒，请检查系统时间后重试。",
        EveTokenTimeError.NotYetValid => $"令牌尚未生效，生效时间比本机快 {e.ClockLeadSeconds} 秒，请检查系统时间后重试。",
        EveTokenTimeError.Expired => "身份令牌已过期，请确认本机时间后重试。",
        _ => "身份令牌的时间字段缺失或格式不正确，请重新登录。"
    };

    private AuthTokenRecord Save(EveAuthSession session,AuthTokenRecord? previous=null)
    {
        var record = new AuthTokenRecord(session.CharacterId, session.CharacterName, string.Join(' ', session.Scopes),
            TokenProtector.Protect(session.RefreshToken), TokenProtector.Protect(session.AccessToken),
            session.ExpiresAt.ToUnixTimeSeconds(), false);
        db.SaveToken(record,previous);
        return record;
    }

    public async Task<AuthTokenRecord> LoginInteractiveAsync(CancellationToken ct, Action<EveLoginStage>? progress = null)
    {
        var session = await AuthorizeOnceAsync(config.ResolveClientId(), config.ResolveCallbackUrl(), ct, progress);
        var gate = _gates.GetOrAdd(session.CharacterId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            return Save(session);
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or System.Security.Cryptography.CryptographicException or IOException)
        {
            throw new InvalidDataException("身份已验证，但在本机加密或保存授权失败，请检查 Windows 用户环境与数据目录。");
        }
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
            if (e.TimeError != EveTokenTimeError.None)
                throw new InvalidDataException("刷新失败，已保留原记录。" + TokenTimeMessage(e));
            throw new InvalidDataException("EVE 令牌刷新失败，已保留原记录。");
        }
        finally { gate.Release(); }
    }
}
