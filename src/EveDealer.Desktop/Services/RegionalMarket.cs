using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using MaoshaPort.Starmap;

namespace EveDealer.Desktop.Services;

// Public regional orders and private structure books have different visibility and cache keys.
internal sealed class RegionalMarket(DesktopServices s)
{
    internal const int Forge=10000002, Vale=TradeEngine.Vale;
    internal const long CentralStation=TradeEngine.CentralStation;
    internal sealed record Result(RegionalOrder[] Rows,Dictionary<long,string> Names,string Status,HashSet<long> ReadableStructures);
    internal sealed record StructureBook(string Name,int System,RegionalBook Book)
    {
        internal bool Unsaved {get;init;}
    }
    sealed record Place(string name,int solar_system_id);
    readonly PilotReads api=new(s.Esi);
    static bool Recent(RegionalBook? book)
    {
        if(book==null)return false;
        var age=DateTimeOffset.UtcNow-book.Fetched;
        return age>=TimeSpan.Zero && age<TimeSpan.FromMinutes(5);
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<(long Pilot,long Location),DateTimeOffset> deniedUntil=new();
    internal static string Key(long location)=>"vale-market/"+location;
    internal const int CentralSystem=30000240;
    internal const string CentralName="4-HWWF - WinterCo. Central Station";

    string[] Scopes(long id)=>s.Db.GetToken(id) is {NeedsRelogin:false} auth?auth.Scopes.Split(' '):[];

    internal async Task<StructureBook?> CentralBook(long? pilot,bool refresh,CancellationToken ct)
    {
        if(pilot is not long id || !Scopes(id).Contains(PilotReads.Required(PilotReads.Resource.Market)))
            throw new InvalidOperationException("请先登录有建筑市场权限的角色，再读取静寂谷 4-HWWF 行情。");
        if(!refresh)return s.Characters.ReadModule<StructureBook>(id,0,Key(CentralStation));
        var current=await Fetch(id,CentralStation,CentralSystem,CentralName,null,false,ct);
        if(current.Unsaved)throw new System.IO.IOException("4-HWWF 行情未能保存，请检查本地数据目录后重新同步。");
        return current;
    }

    async Task<Place> ReadPlace(long location,string token,CancellationToken ct)
    {
        var response=await s.Esi.GetAsync($"/universe/structures/{location}/",bearerToken:token,maxRetries:0,ct:ct);
        return EsiClient.Deserialize<Place>(response.Body);
    }

    async Task<StructureBook> Fetch(long id,long location,int system,string? name,StarmapIndex? map,bool resolve,CancellationToken ct)
    {
        var token=await s.Sso.GetValidAccessTokenAsync(id,ct);
        List<RegionalOrder> orders;
        try
        {
            try{orders=await api.StructureOrders(location,token,ct);}
            catch(System.IO.InvalidDataException) when(!ct.IsCancellationRequested)
            {
                // A changing order book can move the same order across two pages.
                orders=await api.StructureOrders(location,token,ct);
            }
        }
        catch(EsiHttpException e) when((int)e.StatusCode is 401 or 403 or 404)
        {
            ct.ThrowIfCancellationRequested();
            s.Characters.ForgetModule(id,0,Key(location));
            if((int)e.StatusCode!=401)deniedUntil[(id,location)]=DateTimeOffset.UtcNow.AddMinutes(5);
            throw;
        }
        if(resolve && (name==null || name==$"建筑 #{location}" || system==0))
        {
            try
            {
                var place=await ReadPlace(location,token,ct);
                if(!string.IsNullOrWhiteSpace(place.name))name=place.name;
                if(place.solar_system_id>0)system=place.solar_system_id;
            }
            catch(Exception) when(!ct.IsCancellationRequested){ /* Market access can differ from docking access. */ }
        }
        if(map!=null && system!=0 && map.SystemsById.GetValueOrDefault(system)?.RegionId!=Vale)
            throw new System.IO.InvalidDataException("建筑不在静寂谷");
        var book=new StructureBook(name??$"建筑 #{location}",system,new(DateTimeOffset.UtcNow,orders));
        try{s.Characters.SaveModule(id,0,Key(location),book,ct);}
        catch(Exception ex) when(ex is Microsoft.Data.Sqlite.SqliteException or System.Security.Cryptography.CryptographicException)
        {
            ct.ThrowIfCancellationRequested();
            if(!Scopes(id).Contains(PilotReads.Required(PilotReads.Resource.Market)))throw;
            book=book with{Unsaved=true};
        }
        deniedUntil.TryRemove((id,location),out _);
        return book;
    }

    internal async Task<Result> Read(int region,int type,long? pilot,StarmapIndex map,bool local,bool force,CancellationToken ct,
        IProgress<Result> preview)
    {
        region=MarketSyncService.HistoryRegion(region,type);
        int key=region==Vale?0:type;
        var book=s.Db.GetRegionalBook(region,key);
        long id=pilot??0;
        string[] scopes=id>0?Scopes(id):[];
        bool authorized=region==Vale && scopes.Contains(PilotReads.Required(PilotReads.Resource.Market));
        var candidates=new Dictionary<long,int>();
        var saved=new Dictionary<long,StructureBook>();
        var queue=new Queue<long>();
        int denied=0,failed=0,old=0;
        string centralError="";
        bool stale=false;
        void Discover(long location,int system)
        {
            if(!authorized || location<1_000_000_000_000 || !candidates.TryAdd(location,system))return;
            ct.ThrowIfCancellationRequested();
            var prior=s.Characters.ReadModule<StructureBook>(id,0,Key(location));
            if(prior!=null)saved[location]=prior;
            if(local || (!force && Recent(prior?.Book)))return;
            if(!force && deniedUntil.GetValueOrDefault((id,location))>DateTimeOffset.UtcNow)
            {
                if(location==CentralStation)centralError="无访问权限或已关闭";
                denied++;
                return;
            }
            queue.Enqueue(location);
        }
        void DiscoverPublic()
        {
            if(authorized && book!=null)
                foreach(var order in book.Orders)Discover(order.location_id,order.system_id);
        }
        if(authorized)
        {
            Discover(CentralStation,CentralSystem);
            var profile=s.Characters.ListCharacters(id).SingleOrDefault();
            if(profile!=null)
            {
                bool InVale(long system)=>map.SystemsById.GetValueOrDefault(system)?.RegionId==Vale;
                if(InVale(profile.SolarSystemId))Discover(profile.StationId,(int)profile.SolarSystemId);
                if(profile.CorporationId>0 && scopes.Contains("esi-corporations.read_structures.v1"))
                    foreach(var item in s.ExtendedStore.ListCorpStructures(profile.CorporationId))
                        if(InVale(item.SystemId) && item.ServicesJson.Contains("market",StringComparison.OrdinalIgnoreCase))
                            Discover(item.StructureId,item.SystemId);
            }
            DiscoverPublic();
            foreach(var order in s.Characters.GetCharacterOrders(id))
                if(order.RegionId==Vale)Discover(order.LocationId,0);
        }

        Result Snapshot(string status)
        {
            ct.ThrowIfCancellationRequested();
            var rows=(book?.Orders??[]).Where(x=>x.type_id==type &&
                (!saved.TryGetValue(x.location_id,out var place) || place.Book.Fetched<book!.Fetched)).ToDictionary(x=>x.order_id);
            var names=s.Characters.GetUniverseNames(rows.Values.Select(x=>x.location_id).Distinct());
            foreach(var (location,place) in saved)
            {
                names[location]=place.Name;
                foreach(var order in place.Book.Orders.Where(x=>x.type_id==type))
                    rows.TryAdd(order.order_id,order with{system_id=place.System>0?place.System:order.system_id});
            }
            return new(rows.Values.ToArray(),names,status,saved.Keys.ToHashSet());
        }

        bool refreshPublic=!local && (force || !Recent(book));
        if((refreshPublic || queue.Count>0) && (book!=null || saved.Count>0))
            preview.Report(Snapshot("本地快照 · 正在更新行情…"));
        // The central station can finish before public discovery. Publish each complete book independently.
        Task<RegionalBook>? regional=refreshPublic?s.MarketSync.SyncRegionalBookAsync(region,key,ct):null;
        var active=new Dictionary<long,Task<StructureBook>>();
        bool resolve=scopes.Contains("esi-universe.read_structures.v1");
        while(regional!=null || queue.Count>0 || active.Count>0)
        {
            ct.ThrowIfCancellationRequested();
            while(active.Count<2 && queue.TryDequeue(out var location))
            {
                var prior=saved.GetValueOrDefault(location);
                active[location]=Fetch(id,location,candidates[location],prior?.Name??(location==CentralStation?CentralName:null),map,resolve,ct);
            }
            var pending=active.Values.Cast<Task>().ToList();
            if(regional!=null)pending.Add(regional);
            var done=await Task.WhenAny(pending);
            ct.ThrowIfCancellationRequested();
            if(done==regional)
            {
                try{book=await regional!;}
                catch(Exception) when(!ct.IsCancellationRequested){stale=true;}
                regional=null;
                DiscoverPublic();
            }
            else
            {
                var entry=active.First(p=>p.Value==done);
                active.Remove(entry.Key);
                try{saved[entry.Key]=await entry.Value;}
                catch(EsiHttpException e) when((int)e.StatusCode is 401 or 403 or 404)
                {
                    if(entry.Key==CentralStation)centralError=$"无法访问 (HTTP {(int)e.StatusCode})";
                    saved.Remove(entry.Key);denied++;
                }
                catch(Exception e) when(!ct.IsCancellationRequested)
                {
                    if(entry.Key==CentralStation)centralError=e switch
                    {
                        System.IO.InvalidDataException=>"分页或订单校验失败",
                        EsiHttpException http=>$"请求失败 (HTTP {(int)http.StatusCode})",
                        OperationCanceledException=>"请求超时",
                        _=>"读取失败"
                    };
                    failed++;if(saved.ContainsKey(entry.Key))old++;
                }
            }
            int remaining=queue.Count+active.Count;
            if(regional!=null || remaining>0)
                preview.Report(Snapshot($"更新中 · 建筑 {candidates.Count-remaining}/{candidates.Count}"+(regional!=null?" · 读取公开行情…":"")));
        }
        string status=book==null?(stale?"公开行情读取失败":"暂无本地行情，点击刷新市场"):
            (stale?"公开行情更新失败，保留 ":"公开行情 ")+book.Fetched.LocalDateTime.ToString("MM-dd HH:mm");
        if(region==Vale)
            status+=!authorized?"  ·  仅公开订单，登录具备建筑市场权限的角色后刷新":
                $"  ·  已发现的玩家市场 {saved.Count}/{candidates.Count}"+(denied>0?$"，无权或已关闭 {denied}":"")+
                (failed>0?$"，更新失败 {failed}（沿用旧记录 {old}）":"");
        if(centralError!="")status+=$" · 4-HWWF {centralError}，"+(saved.ContainsKey(CentralStation)?"显示旧快照":"站内订单可能缺失");
        if((book!=null && !Recent(book)) || saved.Values.Any(x=>!Recent(x.Book)))
            status+=" · 含过期或时间异常的行情，请刷新市场";
        if(saved.Values.Any(x=>x.Unsaved))status+=" · 部分建筑行情仅本次可见，本地保存失败";
        var result=Snapshot(status);
        if(!local)
        {
            var missing=result.Rows.Select(x=>x.location_id).Distinct().Where(x=>x<=int.MaxValue && !result.Names.ContainsKey(x)).ToArray();
            if(missing.Length>0)
            {
                preview.Report(result with{Names=new(result.Names),Status="正在补全地点名称…"});
                var resolved=await api.ResolveNames(s.Characters,missing,ct);
                s.Characters.UpsertUniverseNames(resolved.Select(x=>(x.Key,x.Value,"station")).ToList());
                foreach(var pair in resolved)result.Names[pair.Key]=pair.Value;
            }
        }
        // A regional buy order can point to a player structure even without access to its order book.
        if(resolve)
        {
            string? token=null;
            foreach(var order in result.Rows.Where(o=>o.location_id>=1_000_000_000_000 && !result.Names.ContainsKey(o.location_id))
                .DistinctBy(o=>o.location_id))
            {
                ct.ThrowIfCancellationRequested();
                var location=order.location_id;
                var placeKey="market-place/"+location;
                var cached=s.Characters.ReadModule<Place>(id,0,placeKey);
                if(cached!=null)result.Names[location]=cached.name;
                if(local || (!force && cached!=null))continue;
                if(token==null)preview.Report(result with{Names=new(result.Names),Status="正在补全玩家建筑名称…"});
                try
                {
                    token??=await s.Sso.GetValidAccessTokenAsync(id,ct);
                    var place=await ReadPlace(location,token,ct);
                    if(string.IsNullOrWhiteSpace(place.name) || place.solar_system_id<=0 ||
                        order.system_id>0 && place.solar_system_id!=order.system_id)continue;
                    result.Names[location]=place.name;
                    s.Characters.SaveModule(id,0,placeKey,place,ct);
                }
                catch(EsiHttpException ex) when(!ct.IsCancellationRequested && (int)ex.StatusCode is 401 or 403 or 404)
                {
                    if(result.Names.Remove(location))s.Characters.ForgetModule(id,0,placeKey);
                    if((int)ex.StatusCode==401)break;
                }
                catch(Exception) when(!ct.IsCancellationRequested){break;}
            }
        }
        return result;
    }
}
