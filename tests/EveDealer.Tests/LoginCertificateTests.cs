using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EveDealer.Core.Auth;
using MaoshaPort.Auth;
using Xunit;

namespace EveDealer.Tests;

public class LoginCertificateTests
{
    [Fact]
    public void RejectedTrustDeletesOnlyTheNewKey()
    {
        string? first = null;
        for (int i = 0; i < 2; i++)
        {
            string? name = null;
            Assert.Throws<OperationCanceledException>(() => LoginCertificate.CreateAndSave((cert, leaf) =>
            {
                using var rsa = cert.GetRSAPrivateKey();
                var cng = Assert.IsType<RSACng>(rsa);
                name = cng.Key.KeyName;
                Assert.False(cng.Key.IsMachineKey);
                Assert.Equal(CngExportPolicies.None, cng.Key.ExportPolicy);
                Assert.False(leaf.HasPrivateKey);
                Assert.True(LoginCertificate.IsDealerCertificate(leaf));
                Assert.True(leaf.MatchesHostname("localhost", false, false));
                Assert.True(leaf.MatchesHostname("127.0.0.1", false, false));
                Assert.False(leaf.MatchesHostname("login.eveonline.com", false, false));
                Assert.NotEqual(first, cert.Thumbprint);
                first = cert.Thumbprint;
                throw new OperationCanceledException();
            }));
            Assert.NotNull(name);
            Assert.False(CngKey.Exists(name));
        }
        Assert.Throws<ArgumentException>(() => LoginCertificate.InstallAfterConfirmation("example.com"));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    public async Task CallbackWorksWithLocalTrustOnlyAndPersistedKey(string host)
    {
        X509Certificate2? server = null;
        string? name = null;
        try
        {
            LoginCertificate.CreateAndSave((cert, _) =>
            {
                using var rsa = cert.GetRSAPrivateKey();
                name = Assert.IsType<RSACng>(rsa).Key.KeyName;
                server = new X509Certificate2(cert);
            });
            Assert.NotNull(server);
            using var leaf = X509CertificateLoader.LoadCertificate(server.RawData);
            await using var listener = new EveSsoCallbackListener(new Uri($"https://{host}:0/sso/callback/"), server);
            listener.Start();
            var callback = listener.WaitForCallbackAsync("test-state", TimeSpan.FromSeconds(10));
            using var handler = new SocketsHttpHandler { UseProxy = false };
            handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { leaf },
                RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true
            };
            using var http = new HttpClient(handler);
            using var response = await http.GetAsync($"https://{host}:{listener.BoundPort}/sso/callback/?code=test&state=test-state");
            response.EnsureSuccessStatusCode();
            Assert.Equal("test", (await callback).Code);
        }
        finally
        {
            server?.Dispose();
            if (name != null && CngKey.Exists(name))
            {
                using var key = CngKey.Open(name);
                key.Delete();
            }
        }
    }
}
