using System.IO;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using System.IO.Compression;
using System.Text.Json;
using MaoshaPort.Starmap;
using System.Net.Http;
using static EveDealer.Desktop.Services.PublicIntel;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Incursion;

namespace EveDealer.Desktop.Services;

// Narrow data boundary for the battle-status views. Tests supply deterministic cache/clock/source behavior without network.
internal interface ICombatGateway
{
    T? Cached<T>(string key) where T:class;
    Task Prime<T>(string key) where T:class;
    Task<T> Read<T>(string key,Func<Task<T>>? fetch=null) where T:class;
    Task<T> ReadDefault<T>(string key) where T:class;
    Task<FwOverview> FetchOverviewAsync();
    Task<FwSystemsResponse> FetchSystemsAsync();
    Task<FwFlipsResponse> FetchFlipsAsync(string range);
    Task<FwInsurgencyResponse> FetchInsurgencyAsync();
    Task<IncursionListResponse> FetchIncursionsAsync();
    Task<IncursionHistoryResponse> FetchHistoryAsync(string? before);
    Task<IncursionDetail> FetchDetailAsync(long id);
}

internal sealed class CcpCombatGateway(DealerDb db) : ICombatGateway
{
    readonly IntelHistory history=new(db);
    internal Task<(CombatLossIndex.Breakdown Data,int Skipped)> ReadIncursionLosses(IncursionDetail item,DateTimeOffset until,CancellationToken ct)
        =>Task.Run(()=>
        {
            var detail=new CombatLossIndex.Breakdown(item.EndedAt==null?until.AddDays(-1):null);
            CombatLossIndex.Period window=new(item.Id,item.Systems.Select(s=>s.System.Id).ToArray(),item.FirstSeenAt,item.EndedAt??until);
            var result=CombatLossIndex.Read(Path.Combine(Path.GetDirectoryName(db.DbPath)!,"battles"),[window],ct,detail);
            return (detail,result.Skipped);
        },ct);

    internal Task<CombatLossIndex.Result> ReadLocalLosses(long[] systems,long[] invasions,DateTimeOffset until,CancellationToken ct)
        =>Task.Run(()=>
        {
            var from=until.AddDays(-1);
            var periods=systems.Select(id=>new CombatLossIndex.Period(id,[id],from,until)).ToList();
            int missing=0;
            foreach(var id in invasions.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var item=history.Detail(id);
                    var first=item.EndedAt==null && item.FirstSeenAt<from?from:item.FirstSeenAt;
                    periods.Add(new(id,item.Systems.Select(s=>s.System.Id).ToArray(),first,item.EndedAt??until));
                }
                catch(InvalidDataException){missing++;}
            }
            var result=CombatLossIndex.Read(Path.Combine(Path.GetDirectoryName(db.DbPath)!,"battles"),periods,ct);
            return result with {Skipped=result.Skipped+missing};
        },ct);

    Task<SdeAtlas>? atlas;
    Task<Dealer.SystemCatalog>? catalogue;
    internal void InvalidateAtlas() { atlas=null; catalogue=null; }
    internal Task<Dealer.SystemCatalog> Systems()
    {
        var current=Atlas();
        if(catalogue==null || catalogue.IsFaulted)
            catalogue=Task.Run(async ()=>
            {
                var data=(await current).Map;
                var regions=data.Regions.ToDictionary(r=>r.Id,r=>r.Name.Resolve());
                return new Dealer.SystemCatalog(data.Systems.Select(s=>
                    new EveDealer.Core.Services.LogisticsRouteSystem(checked((int)s.Id),s.Name.Resolve(),s.Name.En,s.Security)
                    { Region=regions.GetValueOrDefault(s.RegionId,"") }));
            });
        return catalogue;
    }
    internal Task<SdeAtlas> Atlas(bool reload=false)
    {
        if(reload)InvalidateAtlas();
        if(atlas==null || atlas.IsFaulted)
            atlas=Task.Run(()=>
            {
                var json=db.GetSdeMeta("ccp_atlas");
                if(json.Length>0)return JsonSerializer.Deserialize<SdeAtlas>(json)??throw new InvalidDataException("本地星图无效。");
                using var input=typeof(CcpCombatGateway).Assembly.GetManifestResourceStream("ccp-atlas.json.gz");
                using var gzip=new GZipStream(input!,CompressionMode.Decompress);
                return JsonSerializer.Deserialize<SdeAtlas>(gzip)??throw new InvalidDataException("内置 SDE 无效。");
            });
        return atlas;
    }

    public T? Cached<T>(string key) where T:class=>PublicIntel.Cached<T>(key)?.Value;
    public async Task Prime<T>(string key) where T:class
    {
        if(Cached<T>(key)!=null || !PublicIntel.Available(key))return;
        try{await PublicIntel.Read<T>(key,diskOnly:true);}catch(FileNotFoundException){}
    }
    public Task<T> Read<T>(string key,Func<Task<T>>? fetch=null) where T:class=>PublicIntel.Read(key,fetch);
    public Task<T> ReadDefault<T>(string key) where T:class=>PublicIntel.Read<T>(key);
    internal record Invasion(long constellation_id,long faction_id,bool has_boss,long[] infested_solar_systems,
        double influence,long staging_solar_system_id,string state,string type);
    internal record WarFeed(FwSystemsResponse Systems,List<FwSystemFlip> Flips);

    async Task<WarFeed> War()=>await PublicIntel.Read("ccp_war",async ()=>
    {
        var rows=await PublicIntel.Read<Occupation[]>("fw/systems");
        var time=PublicIntel.Cached<Occupation[]>("fw/systems")!.Time;
        var data=await Atlas();
        await Prime<FwSystemsResponse>("fw_systems");
        var previous=Cached<FwSystemsResponse>("fw_systems")??Cached<WarFeed>("ccp_war")?.Systems;
        return await Task.Run(()=>
        {
            var feed=BuildWar(data.Map,rows,time);
            UsePrevious(feed.Systems,previous);
            return feed;
        });
    });

    // A retained public cache can survive a database rebuild. Never use a different occupier or campaign.
    static bool Yesterday(DateTimeOffset now,DateTimeOffset previous)=>
        Math.Abs((now-previous).TotalMinutes-1440)<=15;

    internal static void UsePrevious(FwSystemsResponse current,FwSystemsResponse? old)
    {
        if(old==null || !Yesterday(current.UpdatedAt,old.UpdatedAt))return;
        var prior=old.Systems.Where(x=>x.VictoryPointsThreshold>0 && x.OccupierFactionId>0)
            .ToLookup(x=>(x.System.Id,x.OccupierFactionId));
        foreach(var x in current.Systems.Where(s=>!s.HasBaseline && s.VictoryPointsThreshold>0))
        {
            var points=prior[(x.System.Id,x.OccupierFactionId)];
            if(points.Count()!=1)continue;
            x.Progress24h=Math.Round(x.Progress-points.First().Progress,2);
            x.HasBaseline=true;
        }
    }

    internal static void UsePrevious(FwInsurgencyResponse current,FwInsurgencyResponse? old)
    {
        if(old==null || !Yesterday(current.UpdatedAt,old.UpdatedAt))return;
        foreach(var campaign in current.Campaigns)
        {
            var prior=old.Campaigns.Where(c=>c.CampaignId==campaign.CampaignId).SelectMany(c=>c.Systems).ToLookup(x=>x.System.Id);
            foreach(var x in campaign.Systems.Where(s=>!s.HasBaseline))
            {
                var points=prior[x.System.Id];
                if(points.Count()!=1)continue;
                var then=points.First();
                x.Corruption24h=Math.Round(x.CorruptionPct-then.CorruptionPct,2);
                x.Suppression24h=Math.Round(x.SuppressionPct-then.SuppressionPct,2);
                x.HasBaseline=true;
            }
        }
    }

    internal WarFeed BuildWar(StarmapResponse data,Occupation[] rows,DateTimeOffset time)
    {
        if(rows.Length==0)throw new InvalidDataException("ESI 未返回战区星系。");
        var index=new StarmapIndex(data);
        var owner=rows.ToDictionary(r=>r.solar_system_id,r=>r.occupier_faction_id);
        var result=new FwSystemsResponse{UpdatedAt=time};
        foreach(var r in rows)
        {
            var id=r.solar_system_id;
            var s=index.SystemsById.GetValueOrDefault(id)??throw new InvalidDataException($"SDE 缺少星系 {id}，请更新静态数据。");
            var enemies=index.GetNeighbourIds(id).Where(n=>owner.TryGetValue(n,out var faction)&&faction!=r.occupier_faction_id).ToList();
            result.Systems.Add(new(){System=new(){Id=id,Name=s.Name,Security=s.Security,RegionId=s.RegionId,
                Region=index.RegionsById.GetValueOrDefault(s.RegionId)?.Name??new(),ConstellationId=s.ConstellationId,
                Constellation=index.ConstellationsById.GetValueOrDefault(s.ConstellationId)?.Name??new()},
                OwnerFactionId=r.owner_faction_id,OccupierFactionId=r.occupier_faction_id,Contested=r.contested,
                VictoryPoints=r.victory_points,VictoryPointsThreshold=r.victory_points_threshold,
                Progress=r.victory_points_threshold>0?Math.Round(100d*r.victory_points/r.victory_points_threshold,2):0,
                EnemyNeighbours=enemies});
        }
        var front=result.Systems.Where(x=>x.EnemyNeighbours.Count>0).Select(x=>x.System.Id).ToHashSet();
        foreach(var x in result.Systems)
            x.Line=front.Contains(x.System.Id)?"front":index.GetNeighbourIds(x.System.Id).Any(front.Contains)?"command":"rear";
        return new(result,history.ObserveWar(result));
    }

    public async Task<FwOverview> FetchOverviewAsync()
    {
        var feed=await War();
        var result=new FwOverview{UpdatedAt=feed.Systems.UpdatedAt};
        foreach(var g in feed.Systems.Systems.GroupBy(s=>s.OccupierFactionId))
        {
            result.Summary.Add(new(){FactionId=g.Key,Held=g.Count(),Front=g.Count(x=>x.Line=="front"),
                Command=g.Count(x=>x.Line=="command"),Rear=g.Count(x=>x.Line=="rear"),Critical=g.Count(x=>x.Progress>=80),
                Contested=g.Count(x=>x.Contested=="contested"),Captured24h=feed.Flips.Count(x=>x.ToFactionId==g.Key && x.ObservedAt>=result.UpdatedAt.AddDays(-1))});
        }
        PopulateFronts(result);
        return result;
    }

    internal static void PopulateFronts(FwOverview overview)
    {
        if(overview.Fronts.Count!=0)return;
        var byId=overview.Summary.ToDictionary(s=>s.FactionId);
        foreach(var (left,right) in new[]{(500001L,500004L),(500002L,500003L)})
        {
            if(!byId.TryGetValue(left,out var a) || !byId.TryGetValue(right,out var b))continue;
            overview.Fronts.Add(new()
            {
                AFactionId=left, BFactionId=right, AHeld=a.Held, BHeld=b.Held,
                AContested=a.Contested, BContested=b.Contested, Flips24h=a.Captured24h+b.Captured24h
            });
        }
    }

    public async Task<FwSystemsResponse> FetchSystemsAsync()=>(await War()).Systems;
    public async Task<FwFlipsResponse> FetchFlipsAsync(string range)
    {
        var feed=await War();
        var since=feed.Systems.UpdatedAt.AddDays(range=="7d"?-7:-1);
        return new(){Flips=feed.Flips.Where(x=>x.ObservedAt>=since).ToList()};
    }
    static readonly HttpClient Frontlines = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(15) };
    DateTimeOffset retryAfter;
    int failures;

    public async Task<FwInsurgencyResponse> FetchInsurgencyAsync()
    {
        if (DateTimeOffset.UtcNow < retryAfter)
            throw new InvalidOperationException($"请求已暂停，请在 {retryAfter.LocalDateTime:T} 后重试。");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.eveonline.com/api/warzone/insurgency");
            request.Headers.UserAgent.ParseAdd("EveDealer/3.6.0");
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await Frontlines.SendAsync(request);
            var fetched = DateTimeOffset.UtcNow;
            if (response.Headers.RetryAfter is {} retry)
                retryAfter = retry.Date ?? fetched + retry.Delta.GetValueOrDefault();
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType != "application/json")
                throw new InvalidDataException("CCP 战区服务未返回 JSON。");
            var raw = await response.Content.ReadAsStringAsync();
            StarmapResponse? map = null;
            try { map = (await Atlas()).Map; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
            {
                System.Diagnostics.Trace.WriteLine(ex.Message);
            }
            var result = await Task.Run(() => WarzoneInsurgency.Observe(history, raw, fetched, map));
            UsePrevious(result,Cached<FwInsurgencyResponse>("fw_insurgency"));
            var ttl = response.Headers.CacheControl?.MaxAge ?? TimeSpan.FromMinutes(3);
            result.CacheUntil = fetched + (ttl > TimeSpan.FromMinutes(1) ? ttl : TimeSpan.FromMinutes(1));
            failures = 0;
            return result;
        }
        catch
        {
            var backoff = DateTimeOffset.UtcNow.AddSeconds(30 << Math.Min(failures++, 4));
            if (backoff > retryAfter) retryAfter = backoff;
            throw;
        }
    }

    async Task<IncursionListResponse> Current()=>await PublicIntel.Read("ccp_active",async ()=>
    {
        var rows=await PublicIntel.Read<Invasion[]>("esi_incursions");
        var time=PublicIntel.Cached<Invasion[]>("esi_incursions")!.Time;
        var data=await Atlas();
        var claims=PublicIntel.Cached<Map>("sovereignty/systems");
        return await Task.Run(()=>BuildIncursions(data.Map,rows,time,claims));
    });
    internal IncursionListResponse BuildIncursions(StarmapResponse data,Invasion[] rows,DateTimeOffset time,PublicIntel.Snapshot<Map>? claims=null)
    {
        var index=new StarmapIndex(data);
        StarSystem Star(long id)=>index.SystemsById.GetValueOrDefault(id)??throw new InvalidDataException($"SDE 缺少星系 {id}，请更新静态数据。");
        var items=new List<IncursionDetail>();
        foreach(var r in rows.Where(r=>r.faction_id==500019))
        {
            var s=Star(r.staging_solar_system_id);
            var item=new IncursionDetail{Faction=new(){Id=r.faction_id},HasBoss=r.has_boss,State=r.state,Influence=r.influence,Type=r.type,
                Staging=new(){Id=s.Id,Name=s.Name,Security=s.Security,ConstellationId=s.ConstellationId,RegionId=s.RegionId},
                Constellation=new(){Id=s.ConstellationId,Name=index.ConstellationsById.GetValueOrDefault(s.ConstellationId)?.Name??new()},
                Region=new(){Id=s.RegionId,Name=index.RegionsById.GetValueOrDefault(s.RegionId)?.Name??new()}};
            foreach(var n in r.infested_solar_systems.Append(s.Id).Distinct().Select(Star))
                item.Systems.Add(new(){System=new(){Id=n.Id,Name=n.Name,Security=n.Security,ConstellationId=n.ConstellationId,RegionId=n.RegionId},Staging=n.Id==s.Id,Sov=ObservedClaim(claims,n.Id,time)});
            item.Sov=ObservedClaim(claims,s.Id,time);
            item.InfestedCount=item.Systems.Count;
            items.Add(item);
        }
        return history.ObserveIncursions(time,items);
    }
    public Task<IncursionListResponse> FetchIncursionsAsync()=>Current();
    public async Task<IncursionHistoryResponse> FetchHistoryAsync(string? before)
    {
        try { await Current(); } catch(HttpRequestException){} catch(TaskCanceledException){}
        return await Task.Run(()=>history.History(before));
    }
    public Task<IncursionDetail> FetchDetailAsync(long id)=>Task.Run(()=>history.Detail(id));
    public async Task<IncursionSystemsResponse> Overlay()
    {
        var list=await Current();
        var result=new IncursionSystemsResponse{UpdatedAt=list.UpdatedAt};
        foreach(var item in list.Items)
            foreach(var system in (await FetchDetailAsync(item.Id)).Systems)
                result.Items.Add(new(){SolarSystemId=system.System.Id,IncursionId=item.Id,Role=system.Staging?"staging":"infested",
                    HasBoss=item.HasBoss,State=item.State,Influence=item.Influence});
        return result;
    }
}

internal sealed record CombatRuntime(Func<DateTimeOffset> Clock,Func<bool>? AutoVisible=null,bool AutomaticTimers=true,bool LoadLogos=true)
{
    internal static CombatRuntime Production()=>new(()=>DateTimeOffset.UtcNow,null,!PublicIntel.Testing,!PublicIntel.Testing);
    internal DateTime UtcNow()=>Clock().UtcDateTime;
}
