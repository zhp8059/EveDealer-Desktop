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

    const int ConcurrentRequests=8;
    readonly SemaphoreSlim slots=new(ConcurrentRequests,ConcurrentRequests);
    // Reserve only free permits. Requests already in flight finish normally when the game takes focus.
    const int BackgroundRequests=3;
    int reserved, reserveTarget;
    public void SetBackground(bool background)
    {
        lock(slots)
        {
            reserveTarget=background ? ConcurrentRequests-BackgroundRequests : 0;
            if(reserved>reserveTarget)
            {
                slots.Release(reserved-reserveTarget);
                reserved=reserveTarget;
            }
            while(reserved<reserveTarget && slots.Wait(0))reserved++;
        }
    }

    void ReleaseSlot()
    {
        lock(slots)
        {
            if(reserved<reserveTarget)reserved++;
            else slots.Release();
        }
    }

    readonly Dictionary<string,long> paused=new();
    long errorReset;
    long nextMarketHistory;

    public EsiClient(string userAgent) : this(userAgent,new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 12
    }) { }

    internal EsiClient(string userAgent,HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public HttpClient RawHttpClient => _http;

    public Task<EsiResponse> GetAsync(string path,Dictionary<string,string>? query=null,
        string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        => SendAsync(path,query,null,bearerToken,maxRetries,ct);

    internal Task<EsiResponse> GetWithRetryProgressAsync(string path, Dictionary<string,string> query, Action onRetry, CancellationToken ct)
        => SendAsync(path,query,null,null,2,ct,onRetry:onRetry);

    public async Task<EsiResponse> PostAsync(string path,object payload,Dictionary<string,string>? query=null,
        string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        => await SendAsync(path,query,JsonSerializer.Serialize(payload),bearerToken,maxRetries,ct);

    async Task EnterAsync(string path,CancellationToken ct)
    {
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            await slots.WaitAsync(ct).ConfigureAwait(false);
            var now=Environment.TickCount64;
            if(now<Interlocked.Read(ref maintenanceUntil))
            {
                ReleaseSlot();
                throw Maintenance();
            }
            long delay;
            lock(paused)
            {
                delay=Math.Max(errorReset,paused.GetValueOrDefault(path))-now;
                // Share the history allowance across regions, views and retries, leaving headroom for other clients.
                if(path.StartsWith("markets/",StringComparison.Ordinal) && path.EndsWith("/history",StringComparison.Ordinal))
                {
                    delay=Math.Max(delay,nextMarketHistory-now);
                    if(delay<=0)nextMarketHistory=now+750;
                }
            }
            if(delay<=0)return;
            ReleaseSlot();
            if(delay>300000)throw new EsiHttpException(HttpStatusCode.TooManyRequests,"ESI 请求过于频繁，请稍后重试。");
            await Task.Delay((int)delay,ct).ConfigureAwait(false);
        }
    }

    // A low legacy error budget applies across routes. A 429 only pauses requests for this path, including other pages.
    void ObserveLimits(string path,int code,int? remain,int? reset,TimeSpan? retry)
    {
        if(code is not (420 or 429) && remain is not <15)return;
        long now=Environment.TickCount64;
        long retryMs=(long)Math.Clamp(retry?.TotalMilliseconds??0,0,TimeSpan.FromDays(1).TotalMilliseconds);
        lock(paused)
        {
            if(code==420 || remain<15)
                errorReset=Math.Max(errorReset,now+Math.Max(code==420?retryMs:0,1000L*Math.Clamp(reset??(code==420?60:5),1,300)));
            if(code==429)
            {
                foreach(var old in paused.Where(p=>p.Value<=now).Select(p=>p.Key).ToArray())paused.Remove(old);
                paused[path]=Math.Max(paused.GetValueOrDefault(path),now+Math.Max(1000,retryMs));
            }
        }
    }

    internal Task<EsiResponse> GetDatedAsync(string path,Dictionary<string,string>? query,string? token,CancellationToken ct)
        =>SendAsync(path,query,null,token,2,ct,dated:true);

    async Task<EsiResponse> SendAsync(string path,Dictionary<string,string>? query,string? json,
        string? bearerToken,int maxRetries,CancellationToken ct,bool dated=false,Action? onRetry=null)
    {
        var url=BuildUrl(path,query,dated);
        path=path.Trim('/');
        var method=json==null?HttpMethod.Get:HttpMethod.Post;
        for(int attempt=0;;attempt++)
        {
            TimeSpan? retry=null;
            await EnterAsync(path,ct).ConfigureAwait(false);
            try
            {
                using var req=new HttpRequestMessage(method,url);
                if(dated)req.Headers.Add("X-Compatibility-Date","2026-08-18");
                if(json!=null)req.Content=new StringContent(json,System.Text.Encoding.UTF8,"application/json");
                if(!string.IsNullOrWhiteSpace(bearerToken))
                    req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",bearerToken);
                if(attempt>0)onRetry?.Invoke();
                using var resp=await _http.SendAsync(req,HttpCompletionOption.ResponseContentRead,ct).ConfigureAwait(false);
                var body=await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                CheckMaintenance(resp.StatusCode,body);
                var code=(int)resp.StatusCode;
                var remain=TryGetIntHeader(resp,"X-Esi-Error-Limit-Remain");
                var reset=TryGetIntHeader(resp,"X-Esi-Error-Limit-Reset");
                retry=resp.Headers.RetryAfter?.Delta??(resp.Headers.RetryAfter?.Date-DateTimeOffset.UtcNow);
                ObserveLimits(path,code,remain,reset,retry);
                if(resp.StatusCode==HttpStatusCode.PartialContent)
                    throw new InvalidDataException("ESI 仅返回部分数据，保留上次快照。");
                if(resp.IsSuccessStatusCode)
                    return new(resp.StatusCode,body,TryGetIntHeader(resp,"X-Pages"),remain,reset,resp.Content.Headers.Expires,resp.Headers.ETag?.Tag);
                if(attempt>=maxRetries || code is not (420 or 429 or >=500))
                    throw new EsiHttpException(resp.StatusCode,$"ESI {method} /{path} HTTP {code}: {Truncate(body,200)}",body);
                if(retry>TimeSpan.FromMinutes(5))
                    throw new EsiHttpException(resp.StatusCode,"ESI 请求过于频繁，请稍后重试。");
            }
            catch(Exception e) when(attempt<maxRetries && !ct.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException) { }
            finally { ReleaseSlot(); }
            int backoff=(800<<Math.Min(attempt,6))+Random.Shared.Next(100,400);
            await Task.Delay(Math.Max(backoff,(int)(retry?.TotalMilliseconds??0)),ct).ConfigureAwait(false);
        }
    }

    public static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, JsonOpts)
        ?? throw new InvalidDataException($"Unable to deserialize JSON into {typeof(T).Name}.");

    private static string BuildUrl(string path, Dictionary<string, string>? query,bool dated)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith("//") || path.Contains('\\') ||
            path.Contains(':') || path.Contains('#') || path.Any(char.IsControl))
            throw new ArgumentException("ESI 仅接受站内路径。", nameof(path));
        var root=dated?"https://esi.evetech.net":AppConfig.EsiBaseUrl;
        var basePath = $"{root}/{path.TrimStart('/')}";

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if(!dated)merged["datasource"]=AppConfig.Datasource;
        if (query is not null)
        {
            foreach (var kv in query) merged[kv.Key] = kv.Value;
        }

        if(merged.Count==0)return basePath;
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
