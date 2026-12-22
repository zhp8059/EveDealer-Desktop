using System.Net;
using System.Text.Json;

namespace EveDealer.Core.Services;

public sealed class KillboardIndex : IDisposable
{
    readonly HttpClient http;
    readonly TimeSpan spacing;
    public KillboardIndex():this(new SocketsHttpHandler
    {
        UseCookies=false,AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.All
    },TimeSpan.FromSeconds(1)){}
    internal KillboardIndex(HttpMessageHandler handler,TimeSpan spacing)
    {
        http=new(handler){Timeout=TimeSpan.FromSeconds(30),MaxResponseContentBufferSize=32*1024*1024};
        http.DefaultRequestHeaders.UserAgent.ParseAdd("EveDealer/3.6.0 (desktop battle replay)");
        this.spacing=spacing;
    }
    public void Dispose()=>http.Dispose();

    async Task<JsonDocument> Read(int system,DateTime month,int page,CancellationToken ct)
    {
        var uri=FormattableString.Invariant($"https://zkillboard.com/api/solarSystemID/{system}/year/{month.Year}/month/{month.Month}/page/{page}/");
        for(int attempt=0;;attempt++)
        {
            await Task.Delay(spacing,ct);
            using var r=await http.GetAsync(uri,ct);
            if(attempt<2 && ((int)r.StatusCode is 420 or 429 or >=500))
            {
                var wait=r.Headers.RetryAfter?.Delta ?? (r.Headers.RetryAfter?.Date-DateTimeOffset.UtcNow);
                if(wait>TimeSpan.FromMinutes(5))r.EnsureSuccessStatusCode();
                await Task.Delay(wait>TimeSpan.Zero?wait.Value:TimeSpan.FromSeconds(2<<attempt),ct);
                continue;
            }
            r.EnsureSuccessStatusCode();
            using var body=await r.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(body,cancellationToken:ct);
        }
    }

    internal async Task Enumerate(BattleScope scope,Action<JsonElement> accept,Action<string> issue,
        IProgress<string>? progress,CancellationToken ct)
    {
        var from=scope.From.UtcDateTime;
        foreach(var id in scope.Systems.Order())
        for(var month=new DateTime(from.Year,from.Month,1,0,0,0,DateTimeKind.Utc);month<scope.To.UtcDateTime;month=month.AddMonths(1))
        for(int page=1;page<=100;page++)
        {
            progress?.Report($"zKillboard · {id} · {month:yyyy-MM} · 第 {page} 页");
            try
            {
                using var doc=await Read(id,month,page,ct);
                var array=doc.RootElement;
                if(array.ValueKind!=JsonValueKind.Array || array.GetArrayLength()>200)throw new JsonException();
                accept(array);
                if(array.GetArrayLength()<200)break;
                if(page==100){issue($"SourceLimitReached · 来源页数上限 {id} {month:yyyy-MM}，可能不完整");break;}
                if(array.EnumerateArray().All(k=>k.ValueKind==JsonValueKind.Object && k.TryGetProperty("killmail_time",out var v)
                    && v.ValueKind==JsonValueKind.String && v.TryGetDateTimeOffset(out var t) && t<scope.From))break;
            }
            catch(Exception ex) when(!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                issue($"索引失败 {id} {month:yyyy-MM} 第 {page} 页");
                if(ex is HttpRequestException {StatusCode:HttpStatusCode.TooManyRequests})return;
                break;
            }
        }
    }
}
