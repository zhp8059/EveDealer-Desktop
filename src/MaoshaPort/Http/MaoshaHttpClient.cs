using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MaoshaPort.Common;

namespace MaoshaPort.Http;

public sealed class MaoshaClientOptions
{
    public Uri BaseUri { get; init; } = new("https://maosha.dpdns.org/");

    /// <summary>The public web client uses a 10 second request timeout.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>GET requests are retried once on transport errors and 502/503/504.</summary>
    public int GetRetries { get; init; } = 1;

    public TimeSpan GetRetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    public string UserAgent { get; init; } = "MaoshaPort/2.0";

    /// <summary>Optional handler for tests or a host-owned proxy. When omitted an autonomous handler is created.</summary>
    public HttpMessageHandler? HttpMessageHandler { get; init; }
}

public sealed class MaoshaApiException : Exception
{
    public MaoshaApiException(HttpStatusCode statusCode, string? code, string message, string? responseBody = null)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }
    public string? Code { get; }
    public string? ResponseBody { get; }
    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;
}

/// <summary>Anonymous JSON client for the public maomao modules. It performs no login and handles no account tokens.</summary>
public sealed class MaoshaHttpClient : IDisposable
{
    private readonly MaoshaClientOptions _options;
    private readonly HttpClient _http;
    private bool _disposed;

    public MaoshaHttpClient(MaoshaClientOptions? options = null)
    {
        _options = options ?? new MaoshaClientOptions();
        if (!_options.BaseUri.IsAbsoluteUri || _options.BaseUri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("BaseUri must be an absolute HTTP(S) URI.", nameof(options));
        }

        if (_options.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Timeout must be positive.");
        }

        if (_options.HttpMessageHandler is null)
        {
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.All,
            };
            _http = new HttpClient(handler, disposeHandler: true);
        }
        else
        {
            _http = new HttpClient(_options.HttpMessageHandler, disposeHandler: false);
        }

        _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(_options.UserAgent);
    }

    public Uri BaseUri => _options.BaseUri;

    public async Task<T> GetAsync<T>(string path, IEnumerable<KeyValuePair<string, string?>>? query = null,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<T>(HttpMethod.Get, path, query, body: null, headers: null, allowRetry: true, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<T> PostAsync<T>(string path, object? body = null,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellationToken = default)
    {
        return await SendAsync<T>(HttpMethod.Post, path, query: null, body, headers, allowRetry: false, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string?>>? query,
        object? body, IReadOnlyDictionary<string, string>? headers, bool allowRetry, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var uri = BuildUri(path, query);
        var attempts = allowRetry && method == HttpMethod.Get ? Math.Max(0, _options.GetRetries) + 1 : 1;

        for (var attempt = 1; ; attempt++)
        {
            var shouldRetry = false;
            try
            {
                using var request = new HttpRequestMessage(method, uri);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (headers is not null)
                {
                    foreach (var (name, value) in headers)
                    {
                        request.Headers.TryAddWithoutValidation(name, value);
                    }
                }

                if (body is not null)
                {
                    var json = JsonSerializer.Serialize(body, body.GetType(), JsonOptions.Default);
                    request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(_options.Timeout);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);
                var responseText = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    if (string.IsNullOrWhiteSpace(responseText))
                    {
                        return default!;
                    }

                    try
                    {
                        var result = JsonSerializer.Deserialize<T>(responseText, JsonOptions.Default);
                        if (result is null)
                        {
                            throw new JsonException("The API returned a null JSON payload.");
                        }

                        return result;
                    }
                    catch (JsonException ex)
                    {
                        throw new MaoshaApiException(response.StatusCode, "invalid_response",
                            $"The API returned an unexpected response: {ex.Message}", responseText);
                    }
                }

                var (code, message) = ParseError(responseText, response.StatusCode);
                var retryStatus = response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout;
                if (allowRetry && method == HttpMethod.Get && retryStatus && attempt < attempts)
                {
                    shouldRetry = true;
                }
                else
                {
                    throw new MaoshaApiException(response.StatusCode, code, message, responseText);
                }
            }
            catch (MaoshaApiException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                if (allowRetry && method == HttpMethod.Get && attempt < attempts)
                {
                    shouldRetry = true;
                }
                else if (ex is TaskCanceledException)
                {
                    throw new TimeoutException($"The request to {uri} exceeded {_options.Timeout}.", ex);
                }
                else
                {
                    throw;
                }
            }

            if (shouldRetry && _options.GetRetryDelay > TimeSpan.Zero)
            {
                await Task.Delay(_options.GetRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private Uri BuildUri(string path, IEnumerable<KeyValuePair<string, string?>>? query)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path is required.", nameof(path));
        }

        var baseString = _options.BaseUri.ToString();
        if (!baseString.EndsWith('/'))
        {
            baseString += "/";
        }

        var builder = new StringBuilder(new Uri(new Uri(baseString), path.TrimStart('/')).ToString());
        var first = true;
        if (query is not null)
        {
            foreach (var (key, value) in query)
            {
                if (value is null)
                {
                    continue;
                }

                builder.Append(first ? '?' : '&');
                first = false;
                builder.Append(Uri.EscapeDataString(key));
                builder.Append('=');
                builder.Append(Uri.EscapeDataString(value));
            }
        }

        return new Uri(builder.ToString());
    }

    private static (string? Code, string Message) ParseError(string responseText, HttpStatusCode statusCode)
    {
        string? code = null;
        string? message = null;
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String)
                {
                    code = codeElement.GetString();
                }

                if (doc.RootElement.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String)
                {
                    message = messageElement.GetString();
                }
            }
        }
        catch (JsonException)
        {
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"Request failed ({(int)statusCode} {statusCode})";
        }

        return (code, message);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _http.Dispose();
    }
}
