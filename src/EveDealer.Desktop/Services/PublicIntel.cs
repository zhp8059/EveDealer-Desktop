using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using MaoshaPort.Common;

namespace EveDealer.Desktop.Services;

internal static class PublicIntel
{
    internal static readonly bool Testing = Environment.GetCommandLineArgs().Contains("--verify-all-views");
    internal static string DisplayError(Exception error) => error switch
    {
        TimeoutException or TaskCanceledException => "CCP 服务请求超时，请稍后重试。",
        EveDealer.Core.Networking.EsiHttpException http => HttpError((int)http.StatusCode),
        HttpRequestException { StatusCode: {} code } => HttpError((int)code),
        Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 } => "本地数据库忙，请稍后重试。",
        Microsoft.Data.Sqlite.SqliteException => "本地数据库操作失败，请在设置与维护中检查数据库。",
        HttpRequestException => "无法连接 CCP 服务，请检查网络。",
        _ => error.Message
    };

    static string HttpError(int code)=>$"HTTP {code} · "+(code switch
    {
        401 => "登录已失效，请重新登录。",
        403 => "访问被拒绝，请检查角色权限。",
        420 or 429 => "服务限流，请稍后重试。",
        >=500 and <600 => "服务暂时不可用，请稍后重试。",
        _ => "服务请求失败，请检查请求条件。"
    });

    static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect=false, UseCookies=false, AutomaticDecompression=DecompressionMethods.All }) { Timeout=TimeSpan.FromSeconds(15) };
    static readonly string DirectoryPath = Path.Combine(AppContext.BaseDirectory,"data","intel","ccp-v1");
    static readonly Dictionary<string,Task> Pending = new();
    static readonly Dictionary<string,object> Memory = new();
    internal record Snapshot<T>(T Value,DateTimeOffset Time,string? Tag,DateTimeOffset Until);
    static string CachePath(string key)=>Path.Combine(DirectoryPath,Uri.EscapeDataString(key)+".json");
    internal static bool Available(string key)=>Memory.ContainsKey(key) || File.Exists(CachePath(key));

    internal static Snapshot<T>? Cached<T>(string key) => Memory.GetValueOrDefault(key) as Snapshot<T>;

    // UI dispatcher owns the in-flight registry. Only public feeds are persisted.
    internal static Task<T> Read<T>(string key,Func<Task<T>>? fetch=null,bool diskOnly=false)
    {
        var requestKey=diskOnly?"disk:"+key:key;
        if(Pending.TryGetValue(requestKey,out var work)) return (Task<T>)work;
        var task=Load(key,fetch,diskOnly);
        Pending[requestKey]=task;
        _=Release();
        async Task Release(){try{await task;}catch{ /* Caller displays the failure. */ }finally{Pending.Remove(requestKey);}}
        return task;
    }

    static async Task<T> Load<T>(string key,Func<Task<T>>? fetch,bool diskOnly)
    {
        var file=CachePath(key);
        var old=Cached<T>(key);
        if(old==null && File.Exists(file))
        {
            try { old=await Task.Run(()=>JsonSerializer.Deserialize<Snapshot<T>>(File.ReadAllText(file),JsonOptions.Default)); }
            catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException){ }
            if(Cached<T>(key) is {} current)old=current;
            else if(old!=null)Memory[key]=old;
        }
        if(old!=null && (diskOnly || old.Until>DateTimeOffset.UtcNow)) return old.Value;
        if(diskOnly) throw new FileNotFoundException();
        var now=DateTimeOffset.UtcNow;
        Snapshot<T> next;
        if(fetch!=null)
        {
            var value = await fetch();
            next = value is MaoshaPort.FactionWarfare.FwInsurgencyResponse campaigns
                ? new(value, campaigns.UpdatedAt, null, campaigns.CacheUntil)
                : new(value, now, null, now.AddMinutes(2));
        }
        else
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,"https://esi.evetech.net/"+(key=="esi_incursions"?"incursions":key));
            request.Headers.Add("X-Compatibility-Date","2026-08-18");
            request.Headers.UserAgent.ParseAdd("EveDealer/3.2.0");
            if(old?.Tag!=null) request.Headers.IfNoneMatch.ParseAdd(old.Tag);
            using var response=await Client.SendAsync(request);
            var until=response.Content.Headers.Expires ?? now.AddMinutes(5);
            if(response.StatusCode==HttpStatusCode.NotModified && old!=null) next=old with {Until=until,Time=now};
            else
            {
                response.EnsureSuccessStatusCode();
                var bytes=await response.Content.ReadAsByteArrayAsync();
                var value=await Task.Run(()=>JsonSerializer.Deserialize<T>(bytes) ?? throw new JsonException());
                next=new(value,now,response.Headers.ETag?.ToString(),until);
            }
        }
        if(next.Value is Map { solar_systems: not { Length: >= 1000 } })throw new InvalidDataException("主权快照不完整");
        Memory[key]=next;
        try
        {
            await Task.Run(()=>{
                Directory.CreateDirectory(DirectoryPath);
                var tmp=file+"."+Environment.ProcessId+".tmp";
                File.WriteAllText(tmp,JsonSerializer.Serialize(next,JsonOptions.Default));
                File.Move(tmp,file,true);
            });
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){System.Diagnostics.Trace.WriteLine(e.Message);}
        return next.Value;
    }

    internal record Occupation(long solar_system_id,long owner_faction_id,long occupier_faction_id,string contested="uncontested",long victory_points=0,long victory_points_threshold=0);
    internal record Faction(long faction_id,string name);
    internal record Map(SystemClaim[] solar_systems);
    internal record SystemClaim(long solar_system_id,Claim? claim);
    internal record Claim(Alliance? alliance,Npc? faction,bool unclaimed);
    internal record Alliance(long alliance_id,DateTimeOffset? claimed_since,bool is_capital_system=false);
    internal record Npc(long faction_id);
    internal record Identity(string name,string ticker);
    internal record Icon(string px64x64);

    internal static string FactionName(long id) => Cached<Faction[]>("universe/factions")?.Value
        .FirstOrDefault(x=>x.faction_id==id)?.name ?? (id>0 ? $"#{id}" : "—");

    internal static MaoshaPort.Incursion.IncursionSovereignty ObservedClaim(Snapshot<Map>? map,long system,DateTimeOffset at)
    {
        var claim=map?.Value.solar_systems.FirstOrDefault(x=>x.solar_system_id==system)?.claim;
        if(claim==null || map!.Time>at || at-map.Time>TimeSpan.FromMinutes(15))return new();
        if(claim.alliance is {alliance_id:>0} a && !(a.claimed_since>at))return new(){AllianceId=a.alliance_id};
        if(claim.faction is {faction_id:>0} f)return new(){FactionId=f.faction_id};
        return new();
    }

    internal static async Task<(string Name,string? Logo)> Sovereignty(long system, DateTimeOffset? at=null)
    {
        var map=Cached<Map>("sovereignty/systems");
        var claim=map?.Value.solar_systems.FirstOrDefault(x=>x.solar_system_id==system)?.claim;
        if(claim?.alliance is {} a && (at==null || (a.claimed_since<=at && at<=map!.Time)))
        {
            var key=$"alliances/{a.alliance_id}";
            var label=$"联盟 #{a.alliance_id}";
            string? url=null;
            try { await Read<Identity>(key); } catch(HttpRequestException){} catch(TaskCanceledException){}
            if(Cached<Identity>(key)?.Value is {} info) label=$"{info.name} [{info.ticker}]";
            if(at==null)
            {
                try { await Read<Icon>(key+"/icons"); } catch(HttpRequestException){} catch(TaskCanceledException){}
                if(Uri.TryCreate(Cached<Icon>(key+"/icons")?.Value.px64x64,UriKind.Absolute,out var uri)
                    && uri.Scheme=="https" && uri.Host=="images.evetech.net") url=uri.AbsoluteUri;
            }
            return(label,url);
        }
        if(at==null && claim?.faction is {} npc) return (FactionName(npc.faction_id),$"https://images.evetech.net/corporations/{npc.faction_id}/logo?size=64");
        return(at==null && claim?.unclaimed==true ? "无主权" : "未知",null);
    }
}

