using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MaoshaPort.Auth;

public static class EveLocalhostCertificate
{
    /// <summary>Creates an ephemeral self-signed TLS certificate for localhost. Browsers will warn until it is trusted.</summary>
    public static X509Certificate2 CreateSelfSigned(string host = "localhost", int validDays = 30)
    {
        using var rsa = RSA.Create(2048);
        using var generated = CreateServerCertificate(rsa, $"CN={host}", validDays);
        // Schannel needs a user-profile key container for a TLS server credential.
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), (string?)null,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }

    public static X509Certificate2 CreateServerCertificate(RSA rsa, string subject, int validDays)
    {
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(san.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(validDays));
    }
}

/// <summary>
/// Minimal loopback HTTPS server for the registered https://localhost:8001/sso/callback/ URI.
/// It only accepts GET on the exact callback path, checks the OAuth state before exposing any
/// result, and serves a static no-store HTML page. No admin URL ACL is needed because it uses
/// TcpListener + SslStream rather than http.sys.
/// </summary>
public sealed class EveSsoCallbackListener : IAsyncDisposable
{
    private const int MaxRequestHeaderBytes = 16 * 1024;
    private readonly string _callbackPath;
    private readonly X509Certificate2 _certificate;
    private readonly bool _ownsCertificate;
    private readonly int _configuredPort;
    private TcpListener? _listener;
    private TcpListener? _ipv6;
    private int _waitStarted;

    public EveSsoCallbackListener(Uri redirectUri, X509Certificate2? certificate = null)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        if (!redirectUri.IsAbsoluteUri || redirectUri.Scheme != Uri.UriSchemeHttps || !IsLoopbackHost(redirectUri.Host))
        {
            throw new ArgumentException("The local callback must be an absolute https://localhost, https://127.0.0.1 or https://[::1] URI.", nameof(redirectUri));
        }

        if (!string.IsNullOrEmpty(redirectUri.Query) || !string.IsNullOrEmpty(redirectUri.Fragment) || !string.IsNullOrEmpty(redirectUri.UserInfo))
        {
            throw new ArgumentException("The callback URI must not contain user info, a query or a fragment.", nameof(redirectUri));
        }

        var port = redirectUri.Port;
        if (port < 0 || port > 65535)
        {
            throw new ArgumentException("The callback port is invalid.", nameof(redirectUri));
        }

        if (certificate is not null && !certificate.HasPrivateKey)
        {
            throw new ArgumentException("The callback certificate must include its private key.", nameof(certificate));
        }

        RedirectUri = redirectUri;
        _callbackPath = redirectUri.AbsolutePath;
        _configuredPort = port == -1 ? 443 : port;
        _ownsCertificate = certificate is null;
        _certificate = certificate ?? EveLocalhostCertificate.CreateSelfSigned(redirectUri.Host);
    }

    public Uri RedirectUri { get; }

    /// <summary>Actual bound loopback port (useful with port 0 in tests).</summary>
    public int BoundPort { get; private set; }

    public void Start()
    {
        if (_listener is not null)
        {
            throw new InvalidOperationException("The callback listener is already started.");
        }

        var address = RedirectUri.Host is "[::1]" or "::1" ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        var listener = new TcpListener(address, _configuredPort);
        listener.Start();
        _listener = listener;
        BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        if (RedirectUri.Host == "localhost" && Socket.OSSupportsIPv6)
        {
            _ipv6 = new TcpListener(IPAddress.IPv6Loopback, BoundPort);
            try { _ipv6.Start(); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressNotAvailable)
            {
                _ipv6 = null;
            }
            catch { listener.Stop(); throw; }
        }
    }

    public async Task<EveSsoCallbackResult> WaitForCallbackAsync(string expectedState, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(expectedState))
        {
            throw new ArgumentException("Expected state is required.", nameof(expectedState));
        }

        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        var listener = _listener ?? throw new InvalidOperationException("Call Start before waiting for the callback.");
        if (Interlocked.Exchange(ref _waitStarted, 1) != 0)
        {
            throw new InvalidOperationException("This callback listener has already been awaited.");
        }

        var completion = new TaskCompletionSource<EveSsoCallbackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        using var registration = timeoutCts.Token.Register(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            else
            {
                completion.TrySetException(new EveSsoException("callback_timeout",
                    $"No valid EVE SSO callback arrived within {timeout}."));
            }
        });
        using var accepting = new CancellationTokenSource();
        async Task AcceptAsync(TcpListener socket)
        {
            try
            {
                while (!completion.Task.IsCompleted)
                {
                    var client = await socket.AcceptTcpClientAsync(accepting.Token).ConfigureAwait(false);
                    _ = HandleClientAsync(client, expectedState, completion, timeoutCts.Token);
                }
            }
            catch (OperationCanceledException) when (accepting.IsCancellationRequested) { }
            catch (Exception ex) { completion.TrySetException(ex); }
        }

        var primary = AcceptAsync(listener);
        var secondary = _ipv6 == null ? Task.CompletedTask : AcceptAsync(_ipv6);
        try { return await completion.Task.ConfigureAwait(false); }
        finally
        {
            accepting.Cancel();
            await Task.WhenAll(primary, secondary).ConfigureAwait(false);
            listener.Stop();
            _ipv6?.Stop();
        }
    }

    private async Task HandleClientAsync(TcpClient client, string expectedState,
        TaskCompletionSource<EveSsoCallbackResult> completion, CancellationToken timeoutToken)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutToken);
                connectionCts.CancelAfter(TimeSpan.FromSeconds(8));
                var token = connectionCts.Token;
                using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, token).ConfigureAwait(false);

                var request = await ReadRequestLineAsync(ssl, token).ConfigureAwait(false);
                if (request is null)
                {
                    await WriteResponseAsync(ssl, 400, "Bad Request", Page("请求无效", "没有收到有效的 HTTP 请求。"), token).ConfigureAwait(false);
                    return;
                }

                var (method, target) = request.Value;
                if (method != "GET")
                {
                    await WriteResponseAsync(ssl, 405, "Method Not Allowed", Page("请求无效", "回调只接受 GET。"), token).ConfigureAwait(false);
                    return;
                }

                if (!TryParseTarget(target, out var path, out var query))
                {
                    await WriteResponseAsync(ssl, 400, "Bad Request", Page("请求无效", "回调参数格式不正确。"), token).ConfigureAwait(false);
                    return;
                }

                if (!string.Equals(path, _callbackPath, StringComparison.Ordinal))
                {
                    await WriteResponseAsync(ssl, 404, "Not Found", Page("未找到", "这里不是 EVE SSO 回调地址。"), token).ConfigureAwait(false);
                    return;
                }

                if (!query.TryGetValue("state", out var state) || !FixedTimeEquals(state, expectedState))
                {
                    // A wrong state is rejected but does not abort the pending login: the real
                    // browser redirect may still be on its way.
                    await WriteResponseAsync(ssl, 400, "Bad Request", Page("登录校验失败", "state 不匹配或已失效，请回到应用重新开始登录。"), token).ConfigureAwait(false);
                    return;
                }

                if (query.TryGetValue("error", out var error) && !string.IsNullOrEmpty(error))
                {
                    query.TryGetValue("error_description", out var description);
                    var result = new EveSsoCallbackResult
                    {
                        State = state,
                        Error = error,
                        ErrorDescription = description,
                    };
                    if (completion.TrySetResult(result))
                        await WriteResponseAsync(ssl, 200, "OK", Page("EVE 授权未完成", "请返回应用查看授权结果。"), token).ConfigureAwait(false);
                    return;
                }

                if (!query.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
                {
                    await WriteResponseAsync(ssl, 400, "Bad Request", Page("请求无效", "回调缺少授权码。"), token).ConfigureAwait(false);
                    return;
                }

                var success = new EveSsoCallbackResult { State = state, Code = code };
                if (completion.TrySetResult(success))
                    await WriteResponseAsync(ssl, 200, "OK", Page("已收到 EVE 授权回调", "应用还需验证身份，请返回 EVE Dealer 查看登录结果。"), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException
                                       or ObjectDisposedException or SocketException or NotSupportedException)
            {
                // Browser TLS warnings, speculative preconnects, favicon probes and closing tabs
                // are normal while waiting for the real redirect.
            }
        }
    }

    private static async Task<(string Method, string Target)?> ReadRequestLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        using var collected = new MemoryStream();
        while (collected.Length < MaxRequestHeaderBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaxRequestHeaderBytes - (int)collected.Length)), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            collected.Write(buffer, 0, read);
            var bytes = collected.GetBuffer();
            var length = (int)collected.Length;
            var end = -1;
            for (var index = 0; index <= length - 4; index++)
            {
                if (bytes[index] == '\r' && bytes[index + 1] == '\n' && bytes[index + 2] == '\r' && bytes[index + 3] == '\n')
                {
                    end = index;
                    break;
                }
            }

            if (end < 0)
            {
                continue;
            }

            var firstLineEnd = end;
            for (var index = 0; index <= end - 2; index++)
            {
                if (bytes[index] == '\r' && bytes[index + 1] == '\n')
                {
                    firstLineEnd = index;
                    break;
                }
            }

            var firstLine = Encoding.ASCII.GetString(bytes, 0, firstLineEnd);
            var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 ? (parts[0], parts[1]) : null;
        }

        return null;
    }

    private static bool TryParseTarget(string target, out string path, out Dictionary<string, string> query)
    {
        path = string.Empty;
        query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!target.StartsWith('/'))
        {
            return false;
        }

        try
        {
            var uri = new Uri(new Uri("https://localhost/"), target);
            path = uri.AbsolutePath;
            var raw = uri.Query;
            if (raw.StartsWith('?'))
            {
                raw = raw[1..];
            }

            if (raw.Length == 0)
            {
                return true;
            }

            foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                var encodedKey = separator < 0 ? pair : pair[..separator];
                var encodedValue = separator < 0 ? string.Empty : pair[(separator + 1)..];
                var key = Uri.UnescapeDataString(encodedKey.Replace('+', ' '));
                var value = Uri.UnescapeDataString(encodedValue.Replace('+', ' '));
                if (key.Length == 0 || !query.TryAdd(key, value))
                {
                    return false;
                }
            }

            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static async Task WriteResponseAsync(Stream stream, int status, string reason, string html, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(html);
        var headers = $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nPragma: no-cache\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: default-src 'none'; style-src 'unsafe-inline'\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Page(string title, string message)
        => "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>"
           + WebUtility.HtmlEncode(title)
           + "</title><style>body{background:#0a0e15;color:#e8edf2;font:16px system-ui;display:grid;place-items:center;min-height:100vh;margin:0}main{max-width:32rem;padding:2rem;border:1px solid #36525e;border-radius:8px;background:#131c1f}h1{font-size:1.35rem;color:#71bed3}p{line-height:1.7;color:#b9c4cc}</style></head><body><main><h1>"
           + WebUtility.HtmlEncode(title)
           + "</h1><p>"
           + message
           + "</p></main></body></html>";

    private static bool IsLoopbackHost(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
           || host == "127.0.0.1" || host == "::1" || host == "[::1]";

    public ValueTask DisposeAsync()
    {
        _listener?.Stop();
        _ipv6?.Stop();
        _listener = null;
        if (_ownsCertificate)
        {
            _certificate.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
