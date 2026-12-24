using System.Text.Json;
using System.Text.Json.Serialization;
using EveDealer.Core.Auth;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

/// <summary>
/// 阶段 4 扩展 ESI 服务：公开合同、LP 商店报价、军团总监数据（建筑/任务/钱包/月矿）。
/// 零 WPF 依赖。
/// </summary>
public sealed class ExtendedServices
{
    private readonly IEsiClient _esi;
    private readonly SsoAuthService _sso;
    private readonly ExtendedStore _ext;
    private readonly CharacterStore _chars;

    public ExtendedServices(IEsiClient esi, SsoAuthService sso, ExtendedStore ext, CharacterStore chars)
    {
        _esi = esi;
        _sso = sso;
        _ext = ext;
        _chars = chars;
    }

    public Task<int> SyncJobsAsync(long corporationId,string accessToken,CancellationToken ct)=>
        _chars.RefreshAsync(corporationId,"corp.jobs",()=>LoadJobsAsync(corporationId,accessToken,ct),ct);

    public Task<int> SyncWalletAsync(long corp,string token,CancellationToken ct)=>
        _chars.RefreshAsync(corp,"corp.wallet",async ()=>
        {
            var resp=await _esi.GetAsync($"/corporations/{corp}/wallets/",bearerToken:token,ct:ct).ConfigureAwait(false);
            var dtos=EsiClient.Deserialize<List<EsiCorpWalletDto>>(resp.Body);
            var rows=dtos.Select(w=>new CorpWalletBalanceRow(corp,w.Division,w.Balance)).ToList();
            ct.ThrowIfCancellationRequested();
            _ext.ReplaceCorpWalletBalances(corp,rows);
            return rows.Count;
        },ct);

    public Task<List<EsiMiningExtractionDto>> SyncExtractionsAsync(long corp,string token,CancellationToken ct)=>
        _chars.RefreshAsync(corp,"corp.mining",async ()=>
        {
            var dtos=await CharacterSyncService.ReadPagesAsync<EsiMiningExtractionDto>(_esi,$"/corporation/{corp}/mining/extractions/",token,ct);
            var rows=dtos.Select(m=>new CorpMiningExtractionRow(corp,m.StructureId,m.MoonId,
                m.ExtractionStartTime??"",m.ChunkArrivalTime??"",m.NaturalDecayTime??"")).ToList();
            ct.ThrowIfCancellationRequested();
            _ext.ReplaceCorpMiningExtractions(corp,rows);
            return dtos;
        },ct);

    private async Task<int> LoadJobsAsync(long corporationId,string accessToken,CancellationToken ct)
    {
        var dtos=await CharacterSyncService.ReadPagesAsync<EsiCorpJobDto>(_esi,
            $"/corporations/{corporationId}/industry/jobs/",accessToken,ct,completed:true,requirePages:true);
        if(dtos.Any(j=>j.JobId<=0 || j.ActivityId<=0 || string.IsNullOrWhiteSpace(j.Status)))
            throw new InvalidDataException("工业任务记录不完整");
        var rows = dtos.Select(j => new IndustryJobRow(
            corporationId, "corporation", j.JobId, j.InstallerId, j.FacilityId, j.LocationId,
            j.ActivityId, j.BlueprintId, j.BlueprintTypeId, j.ProductTypeId,
            j.Runs, j.Cost ?? 0, j.Status ?? "unknown", j.Duration, j.StartDate ?? "", j.EndDate ?? "")).ToList();
        ct.ThrowIfCancellationRequested();
        _chars.ReplaceIndustryJobs(corporationId, "corporation", rows,merge:true);
        return rows.Count;
    }

    public async Task<int> SyncPublicContractsAsync(
        int regionId,
        int maxPages = 5,
        IProgress<(string Message, double Percent)>? progress = null,
        CancellationToken ct = default)
    {
        var all = new List<PublicContractRow>();
        progress?.Report(($"正在拉取星域 {regionId} 公开合同第 1 页...", 10));
        var first = await _esi.GetAsync(
            $"/contracts/public/{regionId}/",
            new Dictionary<string, string> { ["page"] = "1" },
            ct: ct);

        var totalPages = Math.Min(Math.Max(1, maxPages), first.XPages ?? 1);
        AppendContracts(all, regionId, EsiClient.Deserialize<List<EsiContractDto>>(first.Body));

        for (var p = 2; p <= totalPages; p++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(($"正在拉取公开合同第 {p}/{totalPages} 页...", 10 + 80.0 * p / totalPages));
            var resp = await _esi.GetAsync(
                $"/contracts/public/{regionId}/",
                new Dictionary<string, string> { ["page"] = p.ToString() },
                ct: ct);
            AppendContracts(all, regionId, EsiClient.Deserialize<List<EsiContractDto>>(resp.Body));
        }

        _ext.ReplacePublicContracts(regionId, all);
        progress?.Report(($"公开合同同步完成：{all.Count:N0} 条（{totalPages} 页）", 100));
        return all.Count;
    }

    public async Task<string> FetchContractItemsAsync(long contractId, CancellationToken ct = default)
    {
        var resp = await _esi.GetAsync($"/contracts/public/items/{contractId}/", ct: ct);
        _ext.UpdateContractItems(contractId, resp.Body);
        return resp.Body;
    }

    public async Task<int> SyncLpOffersAsync(int corporationId, CancellationToken ct = default)
    {
        var resp = await _esi.GetAsync($"/loyalty/stores/{corporationId}/offers/", ct: ct);
        var dtos = EsiClient.Deserialize<List<EsiLpOfferDto>>(resp.Body);
        var rows = dtos.Select(o => new LpOfferRow(
            corporationId,
            o.OfferId,
            o.TypeId,
            o.Quantity,
            o.LpCost,
            o.IskCost,
            o.AkCost ?? 0,
            o.RequiredItems is null ? "[]" : JsonSerializer.Serialize(o.RequiredItems))).ToList();
        _ext.ReplaceLpOffers(corporationId, rows);
        return rows.Count;
    }

    public async Task<CorpDirectorSyncResult> SyncCorpDirectorDataAsync(
        long characterId,
        long corporationId,
        IProgress<(string Message, double Percent)>? progress = null,
        CancellationToken ct = default,
        CorporationSession? session = null, ISet<string>? completed = null)
    {
        ct.ThrowIfCancellationRequested();
        if(corporationId<=0 || !_chars.ListCharacters(characterId).Any(c=>c.CorporationId==corporationId))
            throw new InvalidOperationException("角色与军团不匹配，请先刷新角色");
        var accessToken = await _sso.GetValidAccessTokenAsync(characterId, ct);

        var scopes=_chars.GrantedScopes(characterId);
        var modules=session==null?CorporationRead.All:CorporationRead.Full;
        var succeeded=new System.Collections.Concurrent.ConcurrentBag<string>();
        var failures=new System.Collections.Concurrent.ConcurrentDictionary<CorporationRead,string>();
        var denied=new System.Collections.Concurrent.ConcurrentBag<CorporationRead>();
        int structuresCount=0,jobsCount=0,walletCount=0,miningCount=0,updated=0;
        bool placesChanged=false;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = stop.Token;
        async Task Read(CorporationRead item,Func<Task> action)
        {
            ct.ThrowIfCancellationRequested();
            if(!scopes.Contains(item.Scope) || completed?.Contains(item.Scope)==true)return;
            try {await action();succeeded.Add(item.Scope);Interlocked.Increment(ref updated);}
            catch(EsiHttpException ex) when((int)ex.StatusCode is 420 or 429){stop.Cancel();throw;}
            catch(EsiHttpException ex)
            {
                if((int)ex.StatusCode is 401 or 403)session?.Forget(corporationId,characterId,item);
                if(CorporationRead.IsRoleDenied(ex))denied.Add(item);
                else failures[item]=item.Failure(ex);
            }
            catch(Exception ex) when(!ct.IsCancellationRequested){failures[item]=$"{item.Label}读取失败（{ex.GetType().Name}）";}
        }

        progress?.Report(("正在同步军团建筑与库存...", 15));
        await Task.WhenAll(
            Read(CorporationRead.Structures, async () =>
            {
                var dtos=await CharacterSyncService.ReadPagesAsync<EsiCorpStructureDto>(_esi,
                    $"/corporations/{corporationId}/structures/",accessToken,ct);
                var rows = dtos.Select(s => new CorpStructureRow(
                    s.StructureId,
                    corporationId,
                    s.TypeId,
                    s.SystemId,
                    s.Name ?? $"Structure #{s.StructureId}",
                    s.State ?? "unknown",
                    s.FuelExpires ?? "",
                    s.Services is null ? "[]" : JsonSerializer.Serialize(s.Services))).ToList();
                ct.ThrowIfCancellationRequested();
                _ext.ReplaceCorpStructures(corporationId, rows);
                structuresCount = rows.Count;
            }),
            Read(CorporationRead.Assets,async ()=>
            {
                await CharacterSyncService.SyncCorpAssetsAsync(_esi,_chars,corporationId,accessToken,ct);
                placesChanged=true;
            }));

        progress?.Report(("正在同步军团蓝图与工业任务...", 45));
        await Task.WhenAll(
            Read(CorporationRead.Prints, async () =>
            {
                var prints=await CharacterSyncService.ReadBlueprintsAsync(_esi,corporationId,true,accessToken,ct);
                ct.ThrowIfCancellationRequested();
                _chars.ReplaceBlueprints(corporationId,"corporation",prints);
                placesChanged=true;
            }),
            Read(CorporationRead.Jobs, async () =>
            {
                jobsCount = await SyncJobsAsync(corporationId,accessToken,ct);
            }));

        if (placesChanged && !await CharacterSyncService.ResolvePlacesAsync(_esi,_chars,corporationId,true,accessToken,ct))
            throw new InvalidOperationException("ESI 限流，已停止读取后续军团数据。请稍后重试。");

        progress?.Report(("正在同步军团钱包、月矿和部门…",65));
        await Task.WhenAll(
            Read(CorporationRead.Wallet,async ()=>{
                walletCount=await SyncWalletAsync(corporationId,accessToken,ct);
                if(session!=null)await session.WalletAsync(corporationId,characterId,accessToken,null,ct);
            }),
            Read(CorporationRead.Mining,async ()=>{
                var cycles=await SyncExtractionsAsync(corporationId,accessToken,ct);
                miningCount=cycles.Count;
                if(session!=null && (await session.MiningAsync(corporationId,characterId,accessToken,cycles,ct)).Errors.Count>0)
                    throw new InvalidDataException("部分月矿观察者明细未更新");
            }));

        if(session!=null)
        {
            progress?.Report(("正在同步军团部门、合同、项目与自由职业…",85));
            await Task.WhenAll(
                Read(CorporationRead.Divisions,()=>session.DivisionsAsync(corporationId,characterId,accessToken,ct)),
                Read(CorporationRead.Contracts,()=>session.ContractsAsync(corporationId,characterId,accessToken,ct)),
                Read(CorporationRead.Projects,()=>session.ProjectsAsync(corporationId,characterId,false,accessToken,ct)),
                Read(CorporationRead.Freelance,()=>session.ProjectsAsync(corporationId,characterId,true,accessToken,ct)));
        }
        ct.ThrowIfCancellationRequested();
        completed?.UnionWith(succeeded);
        var warnings=new List<string>();
        foreach(var group in modules.Where(denied.Contains).GroupBy(item=>item.Role))
            warnings.Add($"{string.Join("、",group.Select(item=>item.Label))}需要「{group.Key}」职位。");
        if(!denied.IsEmpty)warnings.Add("请在「读取角色」切换至具备相应职位的成员。重新登录不会授予军团职位。");
        var missing=modules.Where(item=>!scopes.Contains(item.Scope) && completed?.Contains(item.Scope)!=true).Select(item=>item.Label).ToArray();
        if(missing.Length>0)warnings.Add($"未授权，已跳过 {string.Join("、",missing)}。需要时再调整授权并登录。");
        foreach(var item in modules)
            if(failures.TryGetValue(item,out var warning))warnings.Add(warning);
        progress?.Report(($"军团数据已更新 {updated}/{modules.Count} 项",100));
        return new CorpDirectorSyncResult(corporationId,structuresCount,jobsCount,walletCount,miningCount,warnings)
            {Updated=updated};
    }

    private static void AppendContracts(List<PublicContractRow> target, int regionId, List<EsiContractDto> dtos)
    {
        foreach (var c in dtos)
        {
            target.Add(new PublicContractRow(
                c.ContractId,
                regionId,
                c.Type ?? "unknown",
                c.Title ?? "",
                c.IssuerId,
                c.StartLocationId ?? 0,
                c.Price ?? 0,
                c.Reward ?? 0,
                c.Collateral ?? 0,
                c.Volume ?? 0,
                c.DateIssued ?? "",
                c.DateExpired ?? "",
                "[]"));
        }
    }

    private sealed class EsiContractDto
    {
        [JsonPropertyName("contract_id")] public long ContractId { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("issuer_id")] public long IssuerId { get; set; }
        [JsonPropertyName("start_location_id")] public long? StartLocationId { get; set; }
        [JsonPropertyName("price")] public double? Price { get; set; }
        [JsonPropertyName("reward")] public double? Reward { get; set; }
        [JsonPropertyName("collateral")] public double? Collateral { get; set; }
        [JsonPropertyName("volume")] public double? Volume { get; set; }
        [JsonPropertyName("date_issued")] public string? DateIssued { get; set; }
        [JsonPropertyName("date_expired")] public string? DateExpired { get; set; }
    }

    private sealed class EsiLpOfferDto
    {
        [JsonPropertyName("offer_id")] public int OfferId { get; set; }
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("quantity")] public int Quantity { get; set; }
        [JsonPropertyName("lp_cost")] public long LpCost { get; set; }
        [JsonPropertyName("isk_cost")] public double IskCost { get; set; }
        [JsonPropertyName("ak_cost")] public long? AkCost { get; set; }
        [JsonPropertyName("required_items")] public List<EsiLpRequiredItemDto>? RequiredItems { get; set; }
    }

    private sealed class EsiLpRequiredItemDto
    {
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("quantity")] public int Quantity { get; set; }
    }

    private sealed class EsiCorpStructureDto
    {
        [JsonPropertyName("structure_id")] public long StructureId { get; set; }
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("system_id")] public int SystemId { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("state")] public string? State { get; set; }
        [JsonPropertyName("fuel_expires")] public string? FuelExpires { get; set; }
        [JsonPropertyName("services")] public List<object>? Services { get; set; }
    }

    private sealed class EsiCorpJobDto
    {
        [JsonPropertyName("job_id")] public long JobId { get; set; }
        [JsonPropertyName("installer_id")] public long InstallerId { get; set; }
        [JsonPropertyName("facility_id")] public long FacilityId { get; set; }
        [JsonPropertyName("location_id")] public long LocationId { get; set; }
        [JsonPropertyName("activity_id")] public int ActivityId { get; set; }
        [JsonPropertyName("blueprint_id")] public long BlueprintId { get; set; }
        [JsonPropertyName("blueprint_type_id")] public int BlueprintTypeId { get; set; }
        [JsonPropertyName("product_type_id")] public int? ProductTypeId { get; set; }
        [JsonPropertyName("runs")] public int Runs { get; set; }
        [JsonPropertyName("cost")] public double? Cost { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("duration")] public int Duration { get; set; }
        [JsonPropertyName("start_date")] public string? StartDate { get; set; }
        [JsonPropertyName("end_date")] public string? EndDate { get; set; }
    }

    private sealed class EsiCorpWalletDto
    {
        [JsonPropertyName("division")] public int Division { get; set; }
        [JsonPropertyName("balance")] public double Balance { get; set; }
    }

    public sealed class EsiMiningExtractionDto
    {
        [JsonPropertyName("structure_id")] public long StructureId { get; set; }
        [JsonPropertyName("moon_id")] public long MoonId { get; set; }
        [JsonPropertyName("extraction_start_time")] public string? ExtractionStartTime { get; set; }
        [JsonPropertyName("chunk_arrival_time")] public string? ChunkArrivalTime { get; set; }
        [JsonPropertyName("natural_decay_time")] public string? NaturalDecayTime { get; set; }
        [JsonPropertyName("chunk_size")] public double? ChunkSize { get; set; }
    }
}
