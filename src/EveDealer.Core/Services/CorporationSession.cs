using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

// Detail snapshots are scoped to the same authorized corporation and reader.
public sealed class CorporationSession
{
    readonly DealerDb db;
    readonly CharacterStore chars;
    readonly CharacterSyncService sync;
    readonly EsiClient esi;
    readonly ExtendedServices extended;
    readonly CorporationProjects projects;
    readonly PilotReads api;

    public CorporationSession(DealerDb db,CharacterStore chars,CharacterSyncService sync,EsiClient esi,ExtendedServices extended)
    {
        this.db=db;
        this.chars=chars;
        this.sync=sync;
        this.esi=esi;
        this.extended=extended;
        projects=new(esi);
        api=new(esi);
        db.AuthorizationChanged+=SignOut;
        chars.AffiliationSaved+=(id,corp)=>{
            if(cache.Keys.Any(k=>k.Pilot==id && k.Corp!=corp))SignOut(id);
        };
    }
    public sealed record ContractsData(List<PilotReads.Contract> Items,Dictionary<long,string> Names);
    public sealed class Snapshot
    {
        internal readonly CancellationTokenSource Lifetime=new();
        internal readonly SharedRefresh<bool,CorporationProjects.Item[]> Lists=new();
        internal readonly SharedRefresh<long,ContractsData> ContractReads=new();
        internal readonly SharedRefresh<int,int> WalletReads=new();
        public MiningSessionCache? Mining;
        public IReadOnlyList<CorpWalletBalanceRow>? Balances;
        public string? BalanceError;
        public readonly ConcurrentDictionary<int,string> WalletErrors=new();
        public readonly ConcurrentDictionary<int,WalletDivisionCache> Wallet=new();
        public PilotReads.Divisions? Divisions;
        public ContractsData? Contracts;
        public CorporationProjects.Item[]? Projects,Freelance;
    }
    readonly ConcurrentDictionary<(long Corp,long Pilot),Snapshot> cache=new();
    public void Restore(long corp,long pilot)
    {
        if(cache.ContainsKey((corp,pilot)))return;
        var scopes=chars.GrantedScopes(pilot);
        if(scopes.Count==0 || !chars.ListCharacters(pilot).Any(x=>x.CorporationId==corp))return;
        cache.GetOrAdd((corp,pilot),_=>ReadSaved(corp,pilot,scopes));
    }

    Snapshot ReadSaved(long corp,long pilot,HashSet<string> scopes)
    {
        T? Read<T>(CorporationRead item,string suffix="") where T:class =>
            scopes.Contains(item.Scope)?chars.ReadModule<T>(pilot,corp,item.Scope+suffix):null;
        var snapshot=new Snapshot
        {
            Divisions=Read<PilotReads.Divisions>(CorporationRead.Divisions),
            Contracts=Read<ContractsData>(CorporationRead.Contracts),
            Projects=Read<CorporationProjects.Item[]>(CorporationRead.Projects),
            Freelance=Read<CorporationProjects.Item[]>(CorporationRead.Freelance),
            Mining=Read<MiningSessionCache>(CorporationRead.Mining),
            Balances=Read<List<CorpWalletBalanceRow>>(CorporationRead.Wallet)
        };
        for(int d=1;d<=7;d++)
            if(Read<WalletDivisionCache>(CorporationRead.Wallet,"/"+d) is {} data)snapshot.Wallet[d]=data;
        return snapshot;
    }

    Snapshot Get(long corp,long pilot,CorporationRead? module=null)
    {
        // Capture the lifetime before validation so a concurrent sign-out invalidates this read too.
        var snapshot=cache.GetOrAdd((corp,pilot),_=>ReadSaved(corp,pilot,chars.GrantedScopes(pilot)));
        if(corp<=0 || !chars.ListCharacters(pilot).Any(x=>x.CorporationId==corp))
        {
            if(cache.TryRemove(new KeyValuePair<(long,long),Snapshot>((corp,pilot),snapshot)))snapshot.Lifetime.Cancel();
            throw new InvalidOperationException("读取角色与军团不匹配。");
        }
        if(module!=null && !chars.GrantedScopes(pilot).Contains(module.Scope))
            throw new InvalidOperationException(module.Label+"未授权，请检查读取角色。");
        snapshot.Lifetime.Token.ThrowIfCancellationRequested();
        return snapshot;
    }
    public Snapshot? Find(long? corp,long? pilot)=>cache.GetValueOrDefault((corp??0,pilot??0));
    public event Action<long>? ReaderChanged;
    public void SignOut(long pilot)
    {
        foreach(var key in cache.Keys.Where(x=>x.Pilot==pilot))
            if(cache.TryRemove(key,out var old))old.Lifetime.Cancel();
        ReaderChanged?.Invoke(pilot);
    }
    public void Forget(long corp,long pilot,CorporationRead module)
    {
        chars.ForgetModule(pilot,corp,module.Scope);
        if(Find(corp,pilot) is not {} s)return;
        if(module==CorporationRead.Mining)s.Mining=null;
        if(module==CorporationRead.Wallet){s.Balances=null;s.BalanceError="余额无权读取";s.Wallet.Clear();s.WalletErrors.Clear();}
        if(module==CorporationRead.Contracts)s.Contracts=null;
        if(module==CorporationRead.Divisions)s.Divisions=null;
        if(module==CorporationRead.Projects)s.Projects=null;
        if(module==CorporationRead.Freelance)s.Freelance=null;
    }

    public async Task RefreshSectionAsync(long corp,long pilot,CorporationRead module,string token,int division,
        IProgress<(string Message,double Percent)> progress,CancellationToken ct)
    {
        var snapshot=Get(corp,pilot,module);
        using var read=CancellationTokenSource.CreateLinkedTokenSource(ct,snapshot.Lifetime.Token);
        ct=read.Token;
        try
        {
            if(module==CorporationRead.Jobs)
            {
                var count=await extended.SyncJobsAsync(corp,token,ct);
                progress.Report(($"已读取 {count} 条军团工业任务",100));
            }
            else if(module==CorporationRead.Structures)
            {
                var count=await extended.SyncStructuresAsync(corp,token,ct);
                progress.Report(($"已读取 {count} 条军团建筑记录",100));
            }
            else if(module==CorporationRead.Mining)
            {
                progress.Report(("正在读取月矿提取周期…",20));
                var cycles=await extended.SyncExtractionsAsync(corp,token,ct);
                progress.Report(("正在读取月矿观察者与开采明细…",45));
                var mining=await MiningAsync(corp,pilot,token,cycles,ct);
                if(mining.Errors.Count>0)
                    throw new InvalidDataException($"提取周期和观察者已读取，但有 {mining.Errors.Count} 个观察者的开采明细读取失败，请查看月矿页的明细提示。");
                progress.Report(($"月矿已刷新 · {cycles.Count} 个提取周期、{mining.Observers.Count} 个观察者",100));
            }
            else if(module==CorporationRead.Wallet)
            {
                progress.Report(($"正在读取军团余额和分区 {division} 流水与交易…",25));
                await WalletAsync(corp,pilot,token,division,ct);
                progress.Report(($"军团钱包已刷新 · 分区 {division}",100));
            }
            else throw new ArgumentOutOfRangeException(nameof(module));
        }
        catch(EsiHttpException ex) when((int)ex.StatusCode is 401 or 403)
        {
            Forget(corp,pilot,module);
            throw new InvalidOperationException(module.Failure(ex));
        }
    }

    public async Task<CorpDirectorSyncResult> RefreshAsync(long corp,long viewer,IProgress<(string Message,double Percent)>? progress,
        CancellationToken ct,ISet<string>? completed=null)
    {
        var snapshot=Get(corp,viewer);
        using var read=CancellationTokenSource.CreateLinkedTokenSource(ct,snapshot.Lifetime.Token);
        return await chars.RefreshAsync(corp,"corp.all",()=>extended.SyncCorpDirectorDataAsync(viewer,corp,progress,read.Token,this,completed),read.Token);
    }

    public async Task<string> RefreshAllAsync(IProgress<(string Message,double Percent)> progress,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pilots=db.ListPilots(signedInOnly:true).ToDictionary(p=>p.CharacterId,p=>p.Scopes.Split(' ').ToHashSet());
        var groups=chars.ListCharacters().Where(p=>p.CorporationId>0 && pilots.ContainsKey(p.CharacterId))
            .Select(p=>(p.CorporationId,p.CharacterId,Director:CorporationRead.RoleHint(p.RolesJson)=="总监",
                Scopes:CorporationRead.Full.Select(r=>r.Scope).Where(pilots[p.CharacterId].Contains).ToArray()))
            .Where(x=>x.Scopes.Length>0).GroupBy(x=>x.CorporationId).ToArray();
        if(groups.Length==0)return "";
        int count=0,updated=0,total=0;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await Parallel.ForEachAsync(groups,new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=stop.Token},async (group,token)=>{
                var done=new HashSet<string>();
                Interlocked.Add(ref total,group.SelectMany(x=>x.Scopes).Distinct().Count());
                foreach(var reader in group.OrderByDescending(x=>x.Director).ThenByDescending(x=>x.Scopes.Length))
                {
                    token.ThrowIfCancellationRequested();
                    if(reader.Scopes.All(done.Contains))continue;
                    try
                    {
                        var result=await RefreshAsync(group.Key,reader.CharacterId,null,token,done);
                        Interlocked.Add(ref updated,result.Updated);
                    }
                    catch(EsiHttpException e)when((int)e.StatusCode is 420 or 429){stop.Cancel();break;}
                    catch(Exception e)when(!token.IsCancellationRequested)
                    {System.Diagnostics.Trace.WriteLine("军团读取未完成 "+e.GetType().Name);}
                }
                progress.Report(($"启动同步 · 军团 {Interlocked.Increment(ref count)}/{groups.Length}",98));
            });
        }
        catch(OperationCanceledException)when(!ct.IsCancellationRequested && stop.IsCancellationRequested)
        {return "军团同步遇到 ESI 限流，已停止后续读取";}
        ct.ThrowIfCancellationRequested();
        return $"军团 {groups.Length} 个 · 已授权模块更新 {updated}/{total} 项"+(updated<total?"，部分数据未更新，保留历史":"");
    }

    public async Task<PilotReads.Divisions> DivisionsAsync(long corp,long pilot,string token,CancellationToken ct)
    {
        var snapshot=Get(corp,pilot,CorporationRead.Divisions);
        using var read=CancellationTokenSource.CreateLinkedTokenSource(ct,snapshot.Lifetime.Token);
        var value=await sync.ReadDivisionsAsync(corp,pilot,token,read.Token);
        read.Token.ThrowIfCancellationRequested();
        chars.SaveModule(pilot,corp,CorporationRead.Divisions.Scope,value,read.Token);
        return snapshot.Divisions=value;
    }
    public Task<ContractsData> ContractsAsync(long corp,long pilot,string token,CancellationToken ct)
    {
        var snapshot=Get(corp,pilot,CorporationRead.Contracts);
        return snapshot.ContractReads.RunAsync(corp,async ()=>{
            using var read=CancellationTokenSource.CreateLinkedTokenSource(ct,snapshot.Lifetime.Token);
            var list=await api.Contracts(pilot,corp,token,read.Token);
            var names=await api.ResolveNames(chars,list.SelectMany(x=>new[]{x.issuer_id,x.issuer_corporation_id,x.acceptor_id,x.assignee_id,x.start_location_id,x.end_location_id}),read.Token,
                chars.GrantedScopes(pilot).Contains("esi-universe.read_structures.v1")?token:null);
            read.Token.ThrowIfCancellationRequested();
            var data=new ContractsData(list,names);
            chars.SaveModule(pilot,corp,CorporationRead.Contracts.Scope,data,read.Token);
            return snapshot.Contracts=data;
        },ct);
    }
    public Task<CorporationProjects.Item[]> ProjectsAsync(long corp,long pilot,bool freelance,string token,CancellationToken ct)
    {
        var snapshot=Get(corp,pilot,freelance?CorporationRead.Freelance:CorporationRead.Projects);
        return snapshot.Lists.RunAsync(freelance,async ()=>{
            using var read=CancellationTokenSource.CreateLinkedTokenSource(ct,snapshot.Lifetime.Token);
            var rows=await projects.ListAsync(corp,freelance,token,read.Token);
            read.Token.ThrowIfCancellationRequested();
            return SaveProjects(corp,pilot,freelance,rows,null,read.Token);
        },ct);
    }

    public CorporationProjects.Item[] SaveProjects(long corp,long pilot,bool freelance,CorporationProjects.Item[] rows,
        CorporationProjects.Item[]? expected,CancellationToken ct)
    {
        var module=freelance?CorporationRead.Freelance:CorporationRead.Projects;
        var snapshot=Get(corp,pilot,module);
        lock(snapshot.Lists)
        {
            var current=freelance?snapshot.Freelance:snapshot.Projects;
            // A late detail response must not replace a newer list.
            if(expected!=null && current!=expected)return current??[];
            snapshot.Lifetime.Token.ThrowIfCancellationRequested();
            chars.SaveModule(pilot,corp,module.Scope,rows,ct);
            if(freelance)snapshot.Freelance=rows;
            else snapshot.Projects=rows;
            return rows;
        }
    }

    public Task<int> WalletAsync(long corp,long pilot,string token,int? division,CancellationToken ct)
    {
        if(division is <1 or >7)throw new ArgumentOutOfRangeException(nameof(division));
        var snapshot=Get(corp,pilot,CorporationRead.Wallet);
        return snapshot.WalletReads.RunAsync(division??0,async ()=>{
            using var read=CancellationTokenSource.CreateLinkedTokenSource(ct,snapshot.Lifetime.Token);
            try {return await ReadWalletAsync(snapshot,corp,pilot,token,division,read.Token);}
            catch(EsiHttpException e)when((int)e.StatusCode is 401 or 403)
            {
                if(!read.IsCancellationRequested)Forget(corp,pilot,CorporationRead.Wallet);
                throw;
            }
        },ct);
    }

    async Task<int> ReadWalletAsync(Snapshot snapshot,long corp,long pilot,string token,int? division,CancellationToken ct)
    {
        try
        {
            snapshot.Balances=await extended.ReadBalancesAsync(corp,token,ct);
            if(snapshot.Balances.Count==7)chars.SaveModule(pilot,corp,CorporationRead.Wallet.Scope,snapshot.Balances,ct);
            snapshot.BalanceError=snapshot.Balances.Count==0?"余额未返回":null;
        }
        catch(EsiHttpException e)when((int)e.StatusCode is 401 or 403 or 420 or 429){throw;}
        catch(Exception)when(!ct.IsCancellationRequested){snapshot.Balances=null;snapshot.BalanceError="余额读取失败";}
        var divisions=division.HasValue?[division.Value]:Enumerable.Range(1,7);
        await Parallel.ForEachAsync(divisions,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=2},async (d,c)=>{
            await chars.RefreshAsync(corp,"corp.wallet."+d,async ()=>{
                try
                {
                    var path=$"/corporations/{corp}/wallets/{d}/";
                    var journal=PilotLedger.ReadJournalAsync(esi,path+"journal/",token,c);
                    var trades=PilotLedger.ReadTransactionsAsync<EsiWalletTransactionDto>(esi,path+"transactions/",token,c,
                        t=>DateTimeOffset.TryParse(t.Date,out _) && t.TypeId>0 && t.Quantity>0 && t.UnitPrice>0 ? t.TransactionId : 0);
                    await Task.WhenAll(journal,trades);
                    c.ThrowIfCancellationRequested();
                    var data=new WalletDivisionCache(DateTimeOffset.UtcNow.ToUnixTimeSeconds(),await journal,await trades);
                    chars.SaveModule(pilot,corp,CorporationRead.Wallet.Scope+"/"+d,data,c);
                    snapshot.Wallet[d]=data;
                    snapshot.WalletErrors.TryRemove(d,out _);
                }
                catch(EsiHttpException e)when((int)e.StatusCode is 401 or 420 or 429){throw;}
                catch(EsiHttpException e)when((int)e.StatusCode==403)
                {
                    chars.ForgetModule(pilot,corp,CorporationRead.Wallet.Scope+"/"+d);
                    snapshot.Wallet.TryRemove(d,out _);
                    snapshot.WalletErrors[d]="无权读取";
                }
                catch(Exception)when(!c.IsCancellationRequested){snapshot.WalletErrors[d]="读取失败";}
                return true;
            },c);
        });
        if(snapshot.Balances?.Count!=7 || divisions.Any(snapshot.WalletErrors.ContainsKey))
            throw new InvalidDataException("军团钱包未完整更新，请查看分区状态。");
        return 7;
    }

    public Task<MiningSessionCache> MiningAsync(long corp,long pilot,string token,List<ExtendedServices.EsiMiningExtractionDto> cycles,CancellationToken ct)=>
        chars.RefreshAsync(corp,"corp.observers",async ()=>{
            var snapshot=Get(corp,pilot,CorporationRead.Mining);
            using var read=CancellationTokenSource.CreateLinkedTokenSource(ct,snapshot.Lifetime.Token);
            var sizes=new Dictionary<string,double>();
            foreach(var cycle in cycles)
                if(cycle.ChunkSize is {} size)sizes[$"{cycle.StructureId}/{cycle.ChunkArrivalTime}"]=size;
            var path=$"/corporation/{corp}/mining/observers/";
            var observers=await CharacterSyncService.ReadPagesAsync<EsiObserverDto>(esi,path,token,read.Token,requirePages:true);
            if(observers.Any(o=>o.ObserverId<=0) || observers.DistinctBy(o=>o.ObserverId).Count()!=observers.Count)
                throw new InvalidDataException("月矿观察者编号无效或分页重复");
            var ledger=new Dictionary<long,List<EsiMiningLedgerDto>>();
            var errors=new Dictionary<long,string>();
            await Parallel.ForEachAsync(observers,new ParallelOptions{CancellationToken=read.Token,MaxDegreeOfParallelism=2},async (observer,c)=>{
                var id=observer.ObserverId;
                try
                {
                    var rows=await CharacterSyncService.ReadPagesAsync<EsiMiningLedgerDto>(esi,path+id+"/",token,c,requirePages:true);
                    if(rows.Any(r=>r.CharacterId<=0 || r.TypeId<=0 || r.Quantity<=0 || r.LastUpdated==default) ||
                       rows.DistinctBy(r=>(r.CharacterId,r.TypeId,r.LastUpdated,r.RecordedCorporationId)).Count()!=rows.Count)
                        throw new InvalidDataException("月矿明细不完整或分页重复");
                    lock(ledger)ledger[id]=rows;
                }
                catch(EsiHttpException e)when((int)e.StatusCode is 401 or 403 or 420 or 429){throw;}
                catch(Exception)when(!c.IsCancellationRequested)
                {
                    var old=snapshot.Mining?.Ledger.GetValueOrDefault(id);
                    if(old!=null)lock(ledger)ledger[id]=old;
                    lock(errors)errors[id]=old==null?"未取得数据":"未更新，显示上一次记录";
                }
            });
            read.Token.ThrowIfCancellationRequested();
            var buildings = extended.CachedStructureNames(corp);
            var missing = cycles.Select(c => c.StructureId).Concat(observers.Select(o => o.ObserverId))
                .Where(id => id >= 1_000_000_000_000 && !buildings.ContainsKey(id));
            var miners = ledger.Values.SelectMany(rows => rows).Select(r => r.CharacterId);
            var names = await api.ResolveNames(chars,miners.Concat(missing),read.Token,
                chars.GrantedScopes(pilot).Contains("esi-universe.read_structures.v1") ? token : null);
            if (snapshot.Mining?.Names is {} previous)
                foreach (var id in miners.Concat(missing))
                    if (previous.TryGetValue(id,out var name)) names.TryAdd(id,name);
            read.Token.ThrowIfCancellationRequested();
            var data=new MiningSessionCache(DateTimeOffset.UtcNow.ToUnixTimeSeconds(),observers,ledger,errors,sizes,names);
            if(errors.Count==0)chars.SaveModule(pilot,corp,CorporationRead.Mining.Scope,data,read.Token);
            return snapshot.Mining=data;
        },ct);

    public sealed record MiningSessionCache(
        long FetchedAtUnix,
        List<EsiObserverDto> Observers,
        Dictionary<long, List<EsiMiningLedgerDto>> Ledger,
        Dictionary<long, string> Errors,
        Dictionary<string, double> ChunkSizes,
        Dictionary<long,string>? Names = null);

    public sealed record WalletDivisionCache(
        long FetchedAtUnix,
        List<PilotLedger.Journal> Journal,
        List<EsiWalletTransactionDto> Transactions);

    public sealed class EsiObserverDto
    {
        [JsonPropertyName("observer_id")] public long ObserverId { get; set; }
        [JsonPropertyName("observer_type")] public string? ObserverType { get; set; }
        [JsonPropertyName("last_updated")] public string? LastUpdated { get; set; }
    }

    public sealed class EsiMiningLedgerDto
    {
        [JsonPropertyName("last_updated")] public DateOnly LastUpdated { get; set; }
        [JsonPropertyName("recorded_corporation_id")] public long RecordedCorporationId { get; set; }
        [JsonPropertyName("character_id")] public long CharacterId { get; set; }
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("quantity")] public long Quantity { get; set; }
    }

    public sealed class EsiWalletTransactionDto
    {
        [JsonPropertyName("transaction_id")] public long TransactionId { get; set; }
        [JsonPropertyName("date")] public string? Date { get; set; }
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("quantity")] public long Quantity { get; set; }
        [JsonPropertyName("is_buy"), JsonRequired] public bool IsBuy { get; set; }
        [JsonPropertyName("unit_price")] public double UnitPrice { get; set; }
    }
}
