using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using Dealer.TQ;
using EveDealer.Core.Services;
using MaoshaPort.Starmap;
using static EveDealer.Core.Services.Ansiblex;

namespace EveDealer.Desktop.Services;

internal static class AllianceBridges
{
    internal const string SearchScope="esi-search.search_structures.v1", DetailScope="esi-universe.read_structures.v1";
    internal const string CorpScope="esi-corporations.read_structures.v1";
    internal static string? Unavailable(Structure row,DateTimeOffset now)
    {
        string timer=row.StateTimerEnd is {} t && t>now?$" · 计时至 {t.UtcDateTime:MM-dd HH:mm} UTC":"";
        return row.State switch {
            "unanchored"=>"已拆除 · 移除配对",
            "armor_reinforce" or "hull_reinforce"=>"增强中 · 暂停算路"+timer,
            "anchoring" or "anchor_vulnerable" or "deploy_vulnerable" or "fitting_invulnerable" or "onlining_vulnerable"=>"部署中 · 暂停算路"+timer,
            _ when row.UnanchorsAt<=now=>"拆除时间已到 · 待核实",
            _ when row.FuelExpires<=now=>"燃料到期 · 待核实",
            _ when row.Services is {Length:>0} && row.Services.All(s=>s.State is "offline" or "cleanup")=>"服务离线 · 暂停算路",
            _=>null
        };
    }

    record Hits(long[]? Structure);
    record Facility(string? Name,long SolarSystemId,int? TypeId);
    internal record Origin(long Pilot,long Alliance,string Character);
    internal record Check(string 星系,string 名称,string 对端,string 核对);
    internal record Result(long Alliance,long? Capital,Link[] Pairs,int Systems,int Unresolved,int Denied,DateTimeOffset Until,
        string Label,int Reused,int Searches,int Details,Check[] Checks,string Stage="",double Seconds=0)
    {
        internal Dictionary<long,string> Unavailable {get;init;}=[];
        internal string Health {get;init;}="";
    }
    // This cache lives in the pilot's encrypted snapshot. Never persist credentials or unrelated structure names.
    record Search(long[] Ids, DateTimeOffset Until);
    record Node(long System,string? Gate,DateTimeOffset Until);
    record History(long Pilot,long Alliance,Dictionary<long,Search> Hits,Dictionary<long,Node> Nodes);

    static readonly Regex Name=new(@"^\s*([A-Z0-9-]{3,16})\s*(?:»|«|>>|<<|→|↔|⇄|⇔|⇒|⟷|->|<->|=>|➜|<=>|⟺)\s*([A-Z0-9-]{3,16})(?=\s|$)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    internal static (string A,string B)? Parse(string? name)
    {
        if(name==null||name.Length>512)return null;
        var m=Name.Match(name);
        return m.Success?(m.Groups[1].Value,m.Groups[2].Value):null;
    }

    internal static Origin Resolve(long pilot,string name,MainWindow.Affiliation[] records)
    {
        if(pilot<=0 || records.Length!=1 || records[0].character_id!=pilot)
            throw new InvalidDataException("角色归属记录不匹配，已停止读取");
        if(records[0].alliance_id<=0)throw new InvalidDataException("当前角色无联盟，可按起终点查桥。");
        return new(pilot,records[0].alliance_id,name);
    }

    internal static async Task<Result> Read(Context c,StarmapIndex index,PublicIntel.Map? map,long? start,long? end,
        Action<string> progress,CancellationToken ct,Action<Result>? preview=null,Origin? origin=null,bool cross=false,bool fast=false,bool corp=false)
    {
        ct.ThrowIfCancellationRequested();
        var pilot=c.Active;
        var targeted=map==null;
        if(!targeted && (origin==null || origin.Pilot!=pilot.Id || origin.Alliance<=0))
            throw new InvalidDataException("请核对当前角色及联盟归属");
        long id=targeted?0:origin!.Alliance;
        string label="起终点";
        if(!targeted){
            try{
                var info=(await c.Api.Read<PublicIntel.Identity>($"alliances/{id}",ct)).Data;
                label=$"{info.name} [{info.ticker}]";
            }
            catch(HttpRequestException ex) when(ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable){
                label="名称暂缺";
            }
            label=$"{origin!.Character} · {label} #{id}";
        }
        var now=DateTimeOffset.UtcNow;
        var claims=map?.solar_systems.Where(x=>x.claim?.alliance is {} a && a.alliance_id==id && !(a.claimed_since>now)).ToArray()??[];
        var capital=claims.SingleOrDefault(x=>x.claim!.alliance!.is_capital_system)?.solar_system_id;
        var near=new[]{start,end}.OfType<long>().Distinct().Where(index.SystemsById.ContainsKey).Select(x=>index.SystemsById[x]).ToArray();
        var systems=index.SystemsById.Values.Where(s=>s.Security<=0 && s.RegionId is not (10000070 or >=11000000)
            && Regex.IsMatch(s.Name.En,@"\A[A-Za-z0-9-]{3,16}\z")).ToDictionary(s=>s.Name.En,s=>s.Id,StringComparer.OrdinalIgnoreCase);
        var scope=(targeted?near.Select(x=>x.Id):claims.Select(x=>x.solar_system_id))
            .Where(s=>index.SystemsById.TryGetValue(s,out var item) && systems.ContainsKey(item.Name.En)).ToHashSet();
        if(scope.Count==0)throw new InvalidDataException(targeted?"请填写至少一个零安起点或终点":label+" · 未查到主权星系，可按起终点查桥");
        var order=scope.OrderByDescending(s=>s==start||s==end||s==capital)
            .ThenBy(s=>near.Length==0?0:near.Min(x=>LocalNavigation.Distance(x,index.SystemsById[s])));
        var queue=new Queue<long>(order);
        var queued=scope.ToHashSet();
        var seen=new HashSet<long>();
        var gates=new List<(Node Gate,long Other,string? Error)>();
        var targets=new Dictionary<long,long>();
        var saved=c.List<History>("ansiblex-cache");
        saved.RemoveAll(x=>x.Pilot!=pilot.Id || x.Alliance!=0 && id!=0 && x.Alliance!=id);
        var cache=saved.FirstOrDefault(x=>x.Alliance==id);
        if(cache==null){cache=new(pilot.Id,id,[],[]);saved.Add(cache);}
        foreach(var k in cache.Hits.Where(x=>x.Value.Until<=now).Select(x=>x.Key).ToArray())cache.Hits.Remove(k);
        // Retain expired IDs only as discovery hints. Detail() must revalidate both ends.
        var previous=cache.Nodes.Where(x=>x.Value.Gate!=null && scope.Contains(x.Value.System) && x.Value.Until>now.AddDays(-1))
            .Select(x=>x.Key).ToArray();
        foreach(var k in cache.Nodes.Where(x=>x.Value.Until<=now).Select(x=>x.Key).ToArray())cache.Nodes.Remove(k);
        var until=now.AddMinutes(20);
        int scanned=0,denied=0,reused=0,searches=0,details=0;
        var latest=Array.Empty<Link>();
        var clock=System.Diagnostics.Stopwatch.StartNew();
        long reported=-500;
        string Star(long system)=>index.SystemsById.GetValueOrDefault(system)?.Name.En??system.ToString();
        bool grouped=fast&&!targeted;
        string mode=grouped?"分组快查":targeted?"起终点":"逐星深查";
        int done=0,total=0;
        string Stage()=>mode+" "+done+"/"+total;
        var unavailable=new Dictionary<long,string>();
        var owner=new Dictionary<long,Structure>();
        var ownerNodes=new Dictionary<long,Node>();
        var excluded=new List<Check>();
        string status="增强状态未知";
        if(corp && pilot.Corp>0){
            try{
                progress(label+"\n核对当前军团的建筑状态…");
                var page=await c.Api.AllPages<Structure>($"corporations/{pilot.Corp}/structures",ct,pilot,CorpScope);
                if(page.Until<until)until=page.Until;
                foreach(var entry in page.Data.Where(x=>x.TypeId==35841 && x.StructureId>0 && x.SystemId>0)){
                    owner[entry.StructureId]=entry;
                    if(entry.FuelExpires is {} fuel && fuel>now && fuel<until)until=fuel;
                    if(entry.UnanchorsAt is {} endTime && endTime>now && endTime<until)until=endTime;
                    if(entry.StateTimerEnd is {} timer && timer>now && timer<until)until=timer;
                    // The authorized owner page already contains type, name and system. Keep it scoped to this scan.
                    if(page.Until>now && Parse(entry.Name) is {} names &&
                        systems.TryGetValue(names.A,out var left) && systems.TryGetValue(names.B,out var right) &&
                        (entry.SystemId==left || entry.SystemId==right)){
                        cache.Nodes.Remove(entry.StructureId);
                        ownerNodes[entry.StructureId]=new(entry.SystemId,entry.Name,page.Until);
                    }
                    if(entry.State=="unanchored"){
                        cache.Nodes.Remove(entry.StructureId);
                        foreach(var k in cache.Hits.Where(x=>x.Value.Ids.Contains(entry.StructureId)).Select(x=>x.Key).ToArray())cache.Hits.Remove(k);
                    }
                }
                status=$"本军团 {owner.Count} 端 · 其他军团状态未知";
            }
            catch(HttpRequestException e) when(e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound){
                status="无本军团建筑列表权限 · 增强状态未知";
            }
        }
        foreach(var (key,row) in owner){
            if(Unavailable(row,now) is not {} error)continue;
            seen.Add(key);
            if(!scope.Contains(row.SystemId) && !cross && !targeted)continue;
            unavailable[row.SystemId]=error;
            excluded.Add(new(Star(row.SystemId),row.Name??key.ToString(),"—",error));
        }

        void Report(){
            reported=clock.ElapsedMilliseconds;
            progress($"{label}\n{Stage()} · {clock.Elapsed.TotalSeconds:N1} 秒\n搜索 {searches} · 详情 {details} · 复用 {reused}\n跳桥 {gates.Count} 端 · 配对 {latest.Length} · 受限 {denied}\n停用 {unavailable.Count} 端 · {status}");
        }

        Task<Search> Find(long system)=>SearchFor(system,ct);
        async Task<Search> SearchFor(long system,CancellationToken token){
            if(cache.Hits.TryGetValue(system,out var hit)&&hit.Until>DateTimeOffset.UtcNow){reused++;return hit;}
            searches++;
            string query=system==-1?"%20%C2%BB%20":system<0?Uri.EscapeDataString("» "+(char)(-system)):Star(system).ToLowerInvariant();
            var page=await c.Api.Read<Hits>("characters/"+pilot.Id+"/search?categories=structure&search="+query+"&strict=false",token,pilot,SearchScope);
            return new(page.Data.Structure??[],page.Until);
        }
        async Task<Node?> Detail(long key,CancellationToken token){
            if(ownerNodes.TryGetValue(key,out var corporate))return corporate;
            if(cache.Nodes.TryGetValue(key,out var known)&&known.Until>DateTimeOffset.UtcNow)return known;
            details++;
            try{
                var page=await c.Api.Read<Facility>($"universe/structures/{key}",token,pilot,DetailScope);
                var f=page.Data;
                return new(f.SolarSystemId,f.TypeId==35841?f.Name??"":null,page.Until);
            }catch(HttpRequestException e) when(e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound){return null;}
        }
        async Task ResolveNodes(IEnumerable<long> keys,Queue<long>? prefixes=null){
            // Refill completed slots without waiting on an unrelated slow structure.
            using var group=CancellationTokenSource.CreateLinkedTokenSource(ct);
            var ready=new Queue<long>(keys);
            var queries=new Dictionary<long,Task<Search>>();
            int matches=0;
            var pending=new Dictionary<long,Task<Node?>>();
            try{
                while(true){
                    ct.ThrowIfCancellationRequested();
                    // Prefix searches and structure details share the same six slots. Prefer details for early previews.
                    while(pending.Count+queries.Count<Esi.StructureParallelism){
                        if(ready.TryDequeue(out long key)){
                            if(key>0 && seen.Add(key))pending.Add(key,Detail(key,group.Token));
                        }else if(prefixes!=null && prefixes.TryDequeue(out long prefix)){
                            queries.Add(prefix,SearchFor(prefix,group.Token));
                        }else break;
                    }
                    if(pending.Count+queries.Count==0)break;
                    if(queries.Count==0)await Task.WhenAny(pending.Values);
                    else await Task.WhenAny(pending.Values.Cast<Task>().Concat(queries.Values));
                    ct.ThrowIfCancellationRequested();
                    foreach(var (prefix,request) in queries.Where(x=>x.Value.IsCompleted).ToArray()){
                        queries.Remove(prefix);
                        Search hit;
                        try{hit=await request;}
                        catch(HttpRequestException e) when(e.StatusCode==HttpStatusCode.BadRequest){grouped=false;return;}
                        // Do not accept a broad match if the index has ignored punctuation.
                        matches+=hit.Ids.Length;
                        if(hit.Ids.Length>=500 || matches>Math.Max(100,scope.Count*2)){grouped=false;return;}
                        done++;
                        if(hit.Until>DateTimeOffset.UtcNow)cache.Hits[prefix]=hit;
                        foreach(long id in hit.Ids)ready.Enqueue(id);
                    }
                    var before=gates.Count;
                    foreach(var (key,request) in pending.Where(x=>x.Value.IsCompleted).ToArray()){
                        pending.Remove(key);
                        var node=await request;
                        if(node==null){
                            if(++denied>=25)throw new InvalidDataException("受限建筑较多，已停止。请核对角色权限。");
                            continue;
                        }
                        if(!ownerNodes.ContainsKey(key) && node.Until>DateTimeOffset.UtcNow)cache.Nodes[key]=node;
                        if(node.Gate==null)continue;
                        if(node.Until<=DateTimeOffset.UtcNow)throw new InvalidDataException("跳桥详情已过期，请继续读取");
                        if(Parse(node.Gate) is not {} p || !systems.TryGetValue(p.A,out var a) || !systems.TryGetValue(p.B,out var b) ||
                            (node.System!=a && node.System!=b) || a==b){
                            gates.Add((node,0,"名称与所在星系不匹配"));continue;
                        }
                        if(!scope.Contains(a)&&!scope.Contains(b))continue;
                        if(unavailable.TryGetValue((node.System==a?b:a),out var reason)){
                            excluded.Add(new(Star(node.System),node.Gate,Star((node.System==a?b:a)),"对端"+reason));continue;
                        }
                        long other=node.System==a?b:a;
                        if(!targeted&&!cross&&(!scope.Contains(a)||!scope.Contains(b))){
                            gates.Add((node,other,"跨主权，未启用"));continue;
                        }
                        if(node.Until<until)until=node.Until;
                        if(!targets.TryAdd(node.System,other))targets[node.System]=0;
                        gates.Add((node,other,null));
                        if(scope.Contains(node.System) && queued.Count<scope.Count+(targeted?4:scope.Count) && queued.Add(other))queue.Enqueue(other);
                    }
                    if(before!=gates.Count){
                        var pairs=new List<Link>();
                        foreach(var (a,b) in targets){
                            if(a>=b||targets.GetValueOrDefault(b)!=a)continue;
                            try{var link=new Link(a,b);Validate(index,link);pairs.Add(link);}
                            catch(InvalidDataException){ }
                        }
                        pairs.Sort((left,right)=>left.A.CompareTo(right.A));
                        // Text progress must never throttle map updates, including multi-pair batches.
                        if(!latest.SequenceEqual(pairs)){
                            latest=pairs.ToArray();
                            preview?.Invoke(Collect());
                            Report();
                        }
                    }
                    if(clock.ElapsedMilliseconds-reported>=250)Report();
                }
            }finally{
                if(pending.Count+queries.Count>0){
                    group.Cancel();
                    // Observe remaining requests while preserving the original cancellation or failure.
                    await Task.WhenAll(pending.Values.Cast<Task>().Concat(queries.Values)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing|ConfigureAwaitOptions.ContinueOnCapturedContext);
                }
            }
        }
        // A fresh reciprocal pair can be shown immediately, even after an interrupted deep scan.
        if(excluded.Count>0)preview?.Invoke(Collect());
        if(!targeted){
            var known=cache.Nodes.Where(x=>x.Value.Gate!=null).Select(x=>x.Key).ToArray();
            // Prefer fresh local evidence before issuing network requests.
            if(fast)await ResolveNodes(ownerNodes.Keys);
            await ResolveNodes(known);
            if(fast)await ResolveNodes(owner.Values.Where(x=>scope.Contains(x.SystemId)).Select(x=>x.StructureId).Concat(previous));
        }
        Node? Verified(long key)=>ownerNodes.GetValueOrDefault(key)??cache.Nodes.GetValueOrDefault(key);
        var initials=order.Select(s=>char.ToLowerInvariant(Star(s)[0]));
        if(cross)initials=initials.Concat("abcdefghijklmnopqrstuvwxyz0123456789");
        if(grouped){
            // Exact three-character separator first. Some ESI indexes trim whitespace or cap results.
            mode="桥名快查";total=1;
            Report();
            Search? all=null;
            try{all=await Find(-1);}
            catch(HttpRequestException e) when(e.StatusCode==HttpStatusCode.BadRequest){ }
            ct.ThrowIfCancellationRequested();
            done=1;
            var matchedBridge=false;
            if(all is {} response && response.Ids.Length<500 && response.Ids.Length<=Math.Max(100,scope.Count*2)){
                if(response.Until>DateTimeOffset.UtcNow)cache.Hits[-1]=response;
                await ResolveNodes(response.Ids);
                matchedBridge=response.Ids.Any(k=>Verified(k) is {Gate:not null} n && scope.Contains(n.System));
            }
            if(!matchedBridge || latest.Length==0){
                mode="分组快查";done=0;
                var prefixes=initials.Where(char.IsAsciiLetterOrDigit).Distinct().Select(ch=>-(long)ch).ToArray();
                total=prefixes.Length;
                Report();
                await ResolveNodes([],new Queue<long>(prefixes));
                matchedBridge=prefixes.Any(k=>cache.Hits.TryGetValue(k,out var h) &&
                    h.Ids.Any(id=>Verified(id) is {Gate:not null} n && scope.Contains(n.System)));
                Report();
            }
            if(grouped && latest.Length>0 && matchedBridge){
                // For a one-sided hit, intersect the two names instead of rescanning all systems.
                var missing=targets.Where(x=>x.Value>0 && !targets.ContainsKey(x.Value)).ToArray();
                if(missing.Length>0){
                    mode="补查对端";done=0;total=missing.Length;
                    foreach(var set in missing.Chunk(Esi.StructureParallelism/2)){
                        ct.ThrowIfCancellationRequested();
                        var ids=set.SelectMany(v=>new[]{v.Key,v.Value}).Distinct().ToArray();
                        var pages=await Task.WhenAll(ids.Select(Find));
                        var results=ids.Zip(pages).ToDictionary();
                        foreach(var (key,hit) in results)
                            if(hit.Until>DateTimeOffset.UtcNow)cache.Hits[key]=hit;
                        await ResolveNodes(set.SelectMany(v=>results[v.Key].Ids.Intersect(results[v.Value].Ids)));
                        done+=set.Length;Report();
                    }
                }
                Report();
                ct.ThrowIfCancellationRequested();
                return Collect();
            }
            mode=cross?"跨区逐星":"双名筛查";
        }
        var singles=new HashSet<long>();
        bool intersect=fast&&!targeted&&!cross;
        done=0;total=queued.Count;
        Report();
        while(queue.Count>0){
            ct.ThrowIfCancellationRequested();
            var batch=Enumerable.Range(0,Math.Min(Esi.StructureParallelism,queue.Count)).Select(_=>queue.Dequeue()).ToArray();
            var hits=await Task.WhenAll(batch.Select(Find));
            ct.ThrowIfCancellationRequested();
            foreach(var (system,hit) in batch.Zip(hits))
                if(hit.Until>DateTimeOffset.UtcNow)cache.Hits[system]=hit;
            scanned+=batch.Length;done=scanned;
            var candidates=hits.SelectMany(x=>x.Ids.Distinct());
            if(intersect)candidates=candidates.Where(k=>!singles.Add(k));
            await ResolveNodes(candidates);
            total=queued.Count;
            if(clock.ElapsedMilliseconds-reported>=250||scanned==batch.Length)Report();
            if(scanned%60==0)await Task.Yield();
        }
        Report();
        ct.ThrowIfCancellationRequested();
        return Collect();

        Result Collect(){
            if(until<=DateTimeOffset.UtcNow)throw new InvalidDataException("部分建筑数据已过期，请继续读取");
            var paired=latest.SelectMany(p=>new[]{p.A,p.B}).ToHashSet();
            Check[] checks=gates.Select(g=>new Check(Star(g.Gate.System),g.Gate.Gate!,g.Other>0?Star(g.Other):"—",g.Error??
                (targets[g.Gate.System]==0?"同星系多端冲突":paired.Contains(g.Gate.System)?"双端匹配 · 通行待核实":
                targets.GetValueOrDefault(g.Other)==g.Gate.System?"范围不符":"缺反向确认"))).Concat(excluded).ToArray();
            return new(id,capital,latest,scanned,gates.Count-2*latest.Length,denied,until,label,reused,searches,details,checks,Stage(),clock.Elapsed.TotalSeconds){Unavailable=unavailable,Health=status};
        }
    }
}
