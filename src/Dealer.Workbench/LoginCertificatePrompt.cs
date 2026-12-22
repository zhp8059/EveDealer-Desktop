using System.IO;
using System.Windows;
using EveDealer.Core.Auth;
using EveDealer.Core.Configuration;

namespace Dealer;

internal static class LoginCertificatePrompt
{
    static string Host(AppConfig config)
    {
        if (!Uri.TryCreate(config.ResolveCallbackUrl(), UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.Host is not ("localhost" or "127.0.0.1") || uri.Port <= 0 ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            throw new InvalidDataException("请检查设置中的 HTTPS 本机回调地址。");
        return uri.Host;
    }

    internal static async Task CheckAsync(AppConfig config, Window? owner)
    {
        try
        {
            var host = Host(config);
            using var cert = await Task.Run(() => SsoAuthService.TrustedCallbackCertificate(host));
            var origin = cert != null && LoginCertificate.IsDealerCertificate(cert) ? "EVE Dealer 专用证书" : "已有的开发证书";
            MessageBox.Show(owner, cert == null ? "没有可用的本机证书，请点击「修复登录证书」。" :
                $"{host} · {origin}已受信任\n有效期至 {cert.NotAfter:g}\n证书指纹 {cert.Thumbprint}", "检查登录证书");
        }
        catch (Exception ex) { MessageBox.Show(owner, ex.Message, "检查登录证书"); }
    }

    internal static async Task<bool> EnsureAsync(AppConfig config, Window? owner, bool repair = false, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return false;
        try
        {
            var host = Host(config);
            using var cert = await Task.Run(() => SsoAuthService.TrustedCallbackCertificate(host),ct);
            if (ct.IsCancellationRequested || owner is { IsLoaded: false }) return false;
            if (cert != null && (!repair || LoginCertificate.IsDealerCertificate(cert)))
            {
                if (repair) MessageBox.Show(owner, $"本机登录证书已受信任，有效期至 {cert.NotAfter:g}。", "登录证书");
                return true;
            }
            const string prompt = "是否在本机创建并信任 EVE Dealer 的登录证书？\n\n" +
                "用于浏览器完成 EVE 授权后返回 localhost 或 127.0.0.1。证书有效期一年，仅用于本机 HTTPS，不能签发其他证书。\n\n" +
                "私钥保存在当前 Windows 用户的个人证书存储中，不可导出。公钥证书会加入该用户的「受信任的根证书颁发机构」，影响使用此证书的本机服务。\n\n" +
                "请核对 Windows 弹窗中的 localhost 和 EVE Dealer。选择「否」将取消本次操作。";
            if (MessageBox.Show(owner, prompt, "确认信任本机登录证书", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
            if (ct.IsCancellationRequested || owner is { IsLoaded: false }) return false;
            await Task.Run(() => LoginCertificate.InstallAfterConfirmation(host),ct);
            if (ct.IsCancellationRequested || owner is { IsLoaded: false }) return false;
            if (repair) MessageBox.Show(owner, "证书已通过检查，可以登录。", "登录证书");
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            MessageBox.Show(owner, $"未完成登录证书检查，已停止打开浏览器。\n{ex.Message}\n请在「角色授权」中重试，勿跳过浏览器的安全警告。",
                "本机 HTTPS 回调", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }
}
