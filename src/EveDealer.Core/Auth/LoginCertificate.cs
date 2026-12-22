using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MaoshaPort.Auth;

namespace EveDealer.Core.Auth;

public static class LoginCertificate
{
    const string Subject = "CN=localhost, O=EVE Dealer";
    const string KeyPrefix = "EveDealer-SSO-";
    static readonly X500DistinguishedName Name = new(Subject);
    static readonly object Gate = new();

    public static bool IsDealerCertificate(X509Certificate2 cert) =>
        cert.SubjectName.RawData.AsSpan().SequenceEqual(Name.RawData) &&
        cert.IssuerName.RawData.AsSpan().SequenceEqual(Name.RawData) &&
        cert.Extensions.OfType<X509BasicConstraintsExtension>().Any(x => !x.CertificateAuthority) &&
        cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(x =>
            x.EnhancedKeyUsages.Count == 1 && x.EnhancedKeyUsages[0].Value == "1.3.6.1.5.5.7.3.1");

    internal static X509Certificate2? Find(string host, bool allowLegacy = true)
    {
        if (host is not ("localhost" or "127.0.0.1")) return null;
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        X509Certificate2? selected = null;
        foreach (var cert in store.Certificates)
        {
            using (cert)
            {
                try
                {
                    bool dealer = IsDealerCertificate(cert);
                    if (!dealer && (!allowLegacy || selected != null ||
                        cert.Extensions["1.3.6.1.4.1.311.84.1.1"] == null)) continue;
                    if (!cert.HasPrivateKey || !cert.MatchesHostname(host, false, false) || !cert.Verify()) continue;
                    if (dealer)
                    {
                        using var key = cert.GetRSAPrivateKey();
                        if (key is not RSACng cng || cng.Key.KeyName?.StartsWith(KeyPrefix, StringComparison.Ordinal) != true ||
                            cng.Key.IsMachineKey || cng.Key.ExportPolicy != CngExportPolicies.None) continue;
                        if (selected != null && IsDealerCertificate(selected) && selected.NotAfter >= cert.NotAfter) continue;
                    }
                    selected?.Dispose();
                    selected = new X509Certificate2(cert);
                }
                catch (CryptographicException) { /* A removed or inaccessible key must not block repair. */ }
            }
        }
        return selected;
    }

    // Only the explicit Yes in the login dialog calls this. Never install imported certificates.
    public static void InstallAfterConfirmation(string host)
    {
        if (host is not ("localhost" or "127.0.0.1")) throw new ArgumentException("仅支持本机回调地址。");
        lock (Gate)
        {
            using var existing = Find(host, allowLegacy: false);
            if (existing != null) return;
            CreateAndSave((personal, publicOnly) =>
            {
                using var my = new X509Store(StoreName.My, StoreLocation.CurrentUser);
                using var root = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                my.Open(OpenFlags.ReadWrite);
                root.Open(OpenFlags.ReadWrite);
                my.Add(personal);
                bool added = false;
                try
                {
                    root.Add(publicOnly);
                    added = true;
                    using var verified = Find(host, allowLegacy: false);
                    if (verified?.Thumbprint != personal.Thumbprint)
                        throw new CryptographicException("Windows 未确认此证书的信任或私钥不可用。");
                }
                catch
                {
                    try { if (added) root.Remove(publicOnly); }
                    finally { my.Remove(personal); }
                    throw;
                }
            });
        }
    }

    internal static void CreateAndSave(Action<X509Certificate2, X509Certificate2> save)
    {
        using var key = CngKey.Create(CngAlgorithm.Rsa, KeyPrefix + Guid.NewGuid().ToString("N"),
            new CngKeyCreationParameters
            {
                Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
                ExportPolicy = CngExportPolicies.None,
                Parameters = { new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None) }
            });
        try
        {
            using var rsa = new RSACng(key);
            using var personal = EveLocalhostCertificate.CreateServerCertificate(rsa, Subject, 365);
            personal.FriendlyName = "EVE Dealer · 本机登录";
            using var publicOnly = X509CertificateLoader.LoadCertificate(personal.RawData);
            save(personal, publicOnly);
        }
        catch
        {
            key.Delete();
            throw;
        }
    }
}
