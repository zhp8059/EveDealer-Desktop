using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

// Session-only detail is scoped to the same authorized corporation and reader.
public sealed class CorporationSession(DealerDb db,CharacterStore chars,CharacterSyncService sync,EsiClient esi,ExtendedServices extended)
{
    public sealed record ContractsData(List<PilotReads.Contract> Items,Dictionary<long,string> Names);
    public sealed class Snapshot
    {
        public MiningSessionCache? Mining;
        public readonly ConcurrentDictionary<int,WalletDivisionCache> Wallet=new();
        public PilotReads.Divisions? Divisions;
        public ContractsData? Contracts;
        public CorporationProjects.Item[]? Projects,Freelance;
    }
    readonly ConcurrentDictionary<(long Corp,long Pilot),Snapshot> cache=new();
    readonly CorporationProjects projects=new(esi);
    readonly PilotReads api=new(esi);
    Snapshot Get(long corp,long pilot)=>cache.GetOrAdd((corp,pilot),_=>new());
    public Snapshot? Find(long? corp,long? pilot)=>cache.GetValueOrDefault((corp??0,pilot??0));
    public void SignOut(long pilot)
    {
        foreach(var key in cache.Keys.Where(x=>x.Pilot==pilot))cache.TryRemove(key,out _);
    }
    public void Forget(long corp,long pilot,CorporationRead module)
    {
        if(Find(corp,pilot) is not {} s)return;
        if(module==CorporationRead.Mining)s.Mining=null;
        if(module==CorporationRead.Wallet)s.Wallet.Clear();
        if(module==CorporationRead.Contracts)s.Contracts=null;
        if(module==CorporationRead.Divisions)s.Divisions=null;
        if(module==CorporationRead.Projects)s.Projects=null;
        if(module==CorporationRead.Freelance)s.Freelance=null;
    }

    public Task<CorpDirectorSyncResult> RefreshAsync(long corp,long viewer,IProgress<(string Message,double Percent)>? progress,
        CancellationToken ct,ISet<string>? completed=null)=>
        chars.RefreshAsync(corp,"corp.all",()=>extended.SyncCorpDirectorDataAsync(viewer,corp,progress,ct,this,completed),ct);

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
                    try {await RefreshAsync(group.Key,reader.CharacterId,null,token,done);}
                    catch(EsiHttpException e)when((int)e.StatusCode is 420 or 429){stop.Cancel();break;}
                    catch(Exception e)when(!token.IsCancellationRequested)
                    {System.Diagnostics.Trace.WriteLine("军团读取未完成 "+e.GetType().Name);}
                }
                Interlocked.Add(ref updated,done.Count);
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
        var value=await sync.ReadDivisionsAsync(corp,pilot,token,ct);
        ct.ThrowIfCancellationRequested();
        return Get(corp,pilot).Divisions=value;
    }
    public Task<ContractsData> ContractsAsync(long corp,long pilot,string token,CancellationToken ct)=>
        chars.RefreshAsync(corp,"corp.contracts",async ()=>{
            var list=await api.Contracts(pilot,corp,token,ct);
            var names=await api.ResolveNames(chars,list.SelectMany(x=>new[]{x.issuer_id,x.issuer_corporation_id,x.acceptor_id,x.assignee_id,x.start_location_id,x.end_location_id}),ct,
                chars.GrantedScopes(pilot).Contains("esi-universe.read_structures.v1")?token:null);
            ct.ThrowIfCancellationRequested();
            return Get(corp,pilot).Contracts=new ContractsData(list,names);
        },ct);
    public Task<CorporationProjects.Item[]> ProjectsAsync(long corp,long pilot,bool freelance,string token,CancellationToken ct)=>
        chars.RefreshAsync(corp,freelance?"corp.freelance":"corp.projects",async ()=>{
            var rows=await projects.ListAsync(corp,freelance,token,ct);
            ct.ThrowIfCancellationRequested();
            var snapshot=Get(corp,pilot);
            if(freelance)snapshot.Freelance=rows;
            else snapshot.Projects=rows;
            return rows;
        },ct);

    public async Task WalletAsync(long corp,long pilot,string token,int? division,CancellationToken ct)
    {
        var divisions=division.HasValue?[division.Value]:Enumerable.Range(1,7);
        int failures=0;
        await Parallel.ForEachAsync(divisions,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=2},async (d,c)=>{
            try
            {
                await chars.RefreshAsync(corp,"corp.wallet."+d,async ()=>{
                    var path=$"/corporations/{corp}/wallets/{d}/";
                    var journal=CharacterSyncService.ReadPagesAsync<EsiWalletJournalDto>(esi,path+"journal/",token,c);
                    var trades=PilotLedger.ReadTransactionsAsync<EsiWalletTransactionDto>(esi,path+"transactions/",token,c,
                        t=>DateTimeOffset.TryParse(t.Date,out _) && t.TypeId>0 && t.Quantity>0 && t.UnitPrice>0 ? t.TransactionId : 0);
                    await Task.WhenAll(journal,trades);
                    c.ThrowIfCancellationRequested();
                    return Get(corp,pilot).Wallet[d]=new WalletDivisionCache(DateTimeOffset.UtcNow.ToUnixTimeSeconds(),await journal,await trades);
                },c);
            }
            catch(EsiHttpException e)when((int)e.StatusCode is 401 or 403 or 420 or 429){throw;}
            catch(Exception)when(!division.HasValue && !c.IsCancellationRequested){Interlocked.Increment(ref failures);}
        });
        if(failures>0)throw new InvalidDataException("部分钱包分区未更新");
    }

    public Task<MiningSessionCache> MiningAsync(long corp,long pilot,string token,List<ExtendedServices.EsiMiningExtractionDto> cycles,CancellationToken ct)=>
        chars.RefreshAsync(corp,"corp.observers",async ()=>{
            var sizes=new Dictionary<(long,string),double>();
            foreach(var cycle in cycles)
                if(cycle.ChunkSize is {} size)sizes[(cycle.StructureId,cycle.ChunkArrivalTime??"")]=size;
            var path=$"/corporation/{corp}/mining/observers/";
            var observers=await CharacterSyncService.ReadPagesAsync<EsiObserverDto>(esi,path,token,ct);
            var ledger=new Dictionary<long,List<EsiMiningLedgerDto>>();
            var errors=new Dictionary<long,string>();
            var snapshot=Get(corp,pilot);
            await Parallel.ForEachAsync(observers,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=2},async (observer,c)=>{
                var id=observer.ObserverId;
                try
                {
                    var rows=await CharacterSyncService.ReadPagesAsync<EsiMiningLedgerDto>(esi,path+id+"/",token,c);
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
            ct.ThrowIfCancellationRequested();
            return snapshot.Mining=new MiningSessionCache(DateTimeOffset.UtcNow.ToUnixTimeSeconds(),observers,ledger,errors,sizes);
        },ct);

    public sealed record MiningSessionCache(
        long FetchedAtUnix,
        List<EsiObserverDto> Observers,
        Dictionary<long, List<EsiMiningLedgerDto>> Ledger,
        Dictionary<long, string> Errors,
        Dictionary<(long StructureId, string ChunkArrivalTime), double> ChunkSizes);

    public sealed record WalletDivisionCache(
        long FetchedAtUnix,
        List<EsiWalletJournalDto> Journal,
        List<EsiWalletTransactionDto> Transactions);

    public sealed class EsiObserverDto
    {
        [JsonPropertyName("observer_id")] public long ObserverId { get; set; }
        [JsonPropertyName("observer_type")] public string? ObserverType { get; set; }
        [JsonPropertyName("last_updated")] public string? LastUpdated { get; set; }
    }

    public sealed class EsiMiningLedgerDto
    {
        [JsonPropertyName("character_id")] public long CharacterId { get; set; }
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("quantity")] public long Quantity { get; set; }
    }

    public sealed class EsiWalletJournalDto
    {
        [JsonPropertyName("date")] public string? Date { get; set; }
        [JsonPropertyName("ref_type")] public string? RefType { get; set; }
        [JsonPropertyName("amount")] public double Amount { get; set; }
        [JsonPropertyName("balance")] public double Balance { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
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
