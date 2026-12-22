using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using EveDealer.Core.Configuration;

namespace EveDealer.Core.Networking;

public sealed record EsiResponse(
    HttpStatusCode StatusCode,
    string Body,
    int? XPages,
    int? ErrorLimitRemain,
    int? ErrorLimitReset,
    DateTimeOffset? Expires,
    string? ETag);

public sealed class EsiHttpException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string ResponseBody { get; }

    public EsiHttpException(HttpStatusCode statusCode, string message, string responseBody = "")
        : base(message)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }
}

public interface IEsiClient : IDisposable
{
    HttpClient RawHttpClient { get; }
    Task<EsiResponse> GetAsync(
        string path,
        Dictionary<string, string>? query = null,
        string? bearerToken = null,
        int maxRetries = 2,
        CancellationToken ct = default);

    Task<EsiResponse> PostAsync(
        string path,
        object payload,
        Dictionary<string, string>? query = null,
        string? bearerToken = null,
        int maxRetries = 2,
        CancellationToken ct = default);
}

public sealed class EsiClient : IEsiClient
{
    private readonly HttpClient _http;
    private long maintenanceUntil;

    internal void CheckMaintenance(HttpStatusCode status, string body)
    {
        if (status!=HttpStatusCode.ServiceUnavailable ||
            !body.Contains("maintenance mode",StringComparison.OrdinalIgnoreCase)) return;
        Interlocked.Exchange(ref maintenanceUntil, Environment.TickCount64 + 30000);
        throw Maintenance();
    }

    private static EsiHttpException Maintenance() => new(HttpStatusCode.ServiceUnavailable,
        "ESI 正在维护（503），本次请求未完成。请在维护结束后重试，程序将暂停请求 30 秒。");
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public EsiClient(string userAgent)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 12
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public HttpClient RawHttpClient => _http;

    public async Task<EsiResponse> GetAsync(
        string path,
        Dictionary<string, string>? query = null,
        string? bearerToken = null,
        int maxRetries = 2,
        CancellationToken ct = default)
    {
        var url = BuildUrl(path, query);
        Exception? lastError = null;

        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (Environment.TickCount64 < Interlocked.Read(ref maintenanceUntil)) throw Maintenance();
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(bearerToken))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);

                CheckMaintenance(resp.StatusCode,body);
                var xPages = TryGetIntHeader(resp, "X-Pages");
                var remain = TryGetIntHeader(resp, "X-Esi-Error-Limit-Remain");
                var reset = TryGetIntHeader(resp, "X-Esi-Error-Limit-Reset");
                var expires = resp.Content.Headers.Expires;
                var etag = resp.Headers.ETag?.Tag;

                if (remain.HasValue && remain.Value < 15)
                {
                    var waitSec = Math.Clamp(reset ?? 5, 1, 30);
                    await Task.Delay(TimeSpan.FromSeconds(waitSec), ct);
                }

                if (resp.IsSuccessStatusCode)
                    return new EsiResponse(resp.StatusCode, body, xPages, remain, reset, expires, etag);

                var code = (int)resp.StatusCode;
                if ((code == 420 || code == 429 || code >= 500) && attempt < maxRetries)
                {
                    var backoffMs = (int)(800 * Math.Pow(2, attempt)) + Random.Shared.Next(100, 400);
                    var retry = resp.Headers.RetryAfter;
                    var wait = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
                    if (wait > TimeSpan.FromMinutes(5))
                        throw new EsiHttpException(resp.StatusCode, "ESI 请求过于频繁，请稍后重试。");
                    await Task.Delay(Math.Max(backoffMs, (int)(wait?.TotalMilliseconds ?? 0)), ct);
                    continue;
                }

                throw new EsiHttpException(resp.StatusCode, $"ESI GET {path} HTTP {code}: {Truncate(body, 200)}", body);
            }
            catch (EsiHttpException) { throw; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (attempt < maxRetries)
            {
                lastError = ex;
                var backoffMs = (int)(800 * Math.Pow(2, attempt)) + Random.Shared.Next(100, 400);
                await Task.Delay(backoffMs, ct);
            }
        }

        throw new HttpRequestException($"ESI GET {path} failed after retries.", lastError);
    }

    public async Task<EsiResponse> PostAsync(
        string path,
        object payload,
        Dictionary<string, string>? query = null,
        string? bearerToken = null,
        int maxRetries = 2,
        CancellationToken ct = default)
    {
        var url = BuildUrl(path, query);
        var json = JsonSerializer.Serialize(payload);
        Exception? lastError = null;

        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (Environment.TickCount64 < Interlocked.Read(ref maintenanceUntil)) throw Maintenance();
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
                if (!string.IsNullOrWhiteSpace(bearerToken))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);

                CheckMaintenance(resp.StatusCode,body);
                var xPages = TryGetIntHeader(resp, "X-Pages");
                var remain = TryGetIntHeader(resp, "X-Esi-Error-Limit-Remain");
                var reset = TryGetIntHeader(resp, "X-Esi-Error-Limit-Reset");
                var expires = resp.Content.Headers.Expires;
                var etag = resp.Headers.ETag?.Tag;

                if (resp.IsSuccessStatusCode)
                    return new EsiResponse(resp.StatusCode, body, xPages, remain, reset, expires, etag);

                var code = (int)resp.StatusCode;
                if ((code == 420 || code == 429 || code >= 500) && attempt < maxRetries)
                {
                    await Task.Delay((int)(800 * Math.Pow(2, attempt)) + Random.Shared.Next(100, 400), ct);
                    continue;
                }

                throw new EsiHttpException(resp.StatusCode, $"ESI POST {path} HTTP {code}: {Truncate(body, 200)}", body);
            }
            catch (EsiHttpException) { throw; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (attempt < maxRetries)
            {
                lastError = ex;
                await Task.Delay((int)(800 * Math.Pow(2, attempt)) + Random.Shared.Next(100, 400), ct);
            }
        }

        throw new HttpRequestException($"ESI POST {path} failed after retries.", lastError);
    }

    public static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, JsonOpts)
        ?? throw new InvalidDataException($"Unable to deserialize JSON into {typeof(T).Name}.");

    private static string BuildUrl(string path, Dictionary<string, string>? query)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith("//") || path.Contains('\\') ||
            path.Contains(':') || path.Contains('#') || path.Any(char.IsControl))
            throw new ArgumentException("ESI 仅接受站内路径。", nameof(path));
        var basePath = $"{AppConfig.EsiBaseUrl}/{path.TrimStart('/')}";

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["datasource"] = AppConfig.Datasource
        };
        if (query is not null)
        {
            foreach (var kv in query) merged[kv.Key] = kv.Value;
        }

        var qs = string.Join("&", merged.Select(kv =>
            $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return basePath.Contains('?') ? $"{basePath}&{qs}" : $"{basePath}?{qs}";
    }

    private static int? TryGetIntHeader(HttpResponseMessage resp, string name) =>
        resp.Headers.TryGetValues(name, out var values) && int.TryParse(values.FirstOrDefault(), out var v) ? v : null;

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..maxLen] + "...";

    public void Dispose() => _http.Dispose();
}
