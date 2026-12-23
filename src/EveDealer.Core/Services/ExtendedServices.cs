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

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long,SemaphoreSlim> _jobLocks = new();

    public async Task<int> SyncJobsAsync(long corporationId,string accessToken,CancellationToken ct)
    {
        // Startup and the director view can refresh the same corporation at once.
        var gate = _jobLocks.GetOrAdd(corporationId, _ => new SemaphoreSlim(1,1));
        await gate.WaitAsync(ct);
        try { return await LoadJobsAsync(corporationId,accessToken,ct); }
        finally { gate.Release(); }
    }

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
        CancellationToken ct = default)
    {
        var warnings = new List<string>();
        if(corporationId<=0 || !_chars.ListCharacters(characterId).Any(c=>c.CorporationId==corporationId))
            throw new InvalidOperationException("角色与军团不匹配，请先刷新角色");
        var accessToken = await _sso.GetValidAccessTokenAsync(characterId, ct);

        int structuresCount = 0, jobsCount = 0, walletCount = 0, miningCount = 0;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = stop.Token;
        async Task Read(string label, Func<Task> action)
        {
            ct.ThrowIfCancellationRequested();
            try { await action(); }
            catch (EsiHttpException ex) when ((int)ex.StatusCode is 420 or 429) { stop.Cancel(); throw; }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lock (warnings) warnings.Add($"{label}：{ex.Message}");
            }
        }

        progress?.Report(("正在同步军团建筑与库存...", 15));
        await Task.WhenAll(
            Read("军团建筑", async () =>
            {
                var resp = await _esi.GetAsync($"/corporations/{corporationId}/structures/", bearerToken: accessToken, ct: ct);
                var dtos = EsiClient.Deserialize<List<EsiCorpStructureDto>>(resp.Body);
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
            Read("军团库存", async () =>
            {
                var assets=await CharacterSyncService.ReadAssetsAsync(_esi,corporationId,true,accessToken,ct);
                ct.ThrowIfCancellationRequested();
                _chars.ReplaceAssets(corporationId,"corporation",assets);
            }));

        progress?.Report(("正在同步军团蓝图与工业任务...", 45));
        await Task.WhenAll(
            Read("军团蓝图", async () =>
            {
                var prints=await CharacterSyncService.ReadBlueprintsAsync(_esi,corporationId,true,accessToken,ct);
                ct.ThrowIfCancellationRequested();
                _chars.ReplaceBlueprints(corporationId,"corporation",prints);
            }),
            Read("军团工业任务", async () =>
            {
                jobsCount = await SyncJobsAsync(corporationId,accessToken,ct);
            }));

        if (!await CharacterSyncService.ResolvePlacesAsync(_esi,_chars,corporationId,true,accessToken,ct))
            throw new InvalidOperationException("ESI 限流，已停止读取后续军团数据。请稍后重试。");

        progress?.Report(("正在同步军团钱包余额与月矿...", 75));
        await Task.WhenAll(
            Read("军团钱包（需扩展 scope）", async () =>
            {
                var resp = await _esi.GetAsync($"/corporations/{corporationId}/wallets/", bearerToken: accessToken, ct: ct);
                var dtos = EsiClient.Deserialize<List<EsiCorpWalletDto>>(resp.Body);
                var rows = dtos.Select(w => new CorpWalletBalanceRow(corporationId, w.Division, w.Balance)).ToList();
                ct.ThrowIfCancellationRequested();
                _ext.ReplaceCorpWalletBalances(corporationId, rows);
                walletCount = rows.Count;
            }),
            Read("军团月矿（需扩展 scope）", async () =>
            {
                var resp = await _esi.GetAsync($"/corporation/{corporationId}/mining/extractions/", bearerToken: accessToken, ct: ct);
                var dtos = EsiClient.Deserialize<List<EsiMiningExtractionDto>>(resp.Body);
                var rows = dtos.Select(m => new CorpMiningExtractionRow(
                    corporationId, m.StructureId, m.MoonId,
                    m.ExtractionStartTime ?? "", m.ChunkArrivalTime ?? "", m.NaturalDecayTime ?? "")).ToList();
                ct.ThrowIfCancellationRequested();
                _ext.ReplaceCorpMiningExtractions(corporationId, rows);
                miningCount = rows.Count;
            }));

        ct.ThrowIfCancellationRequested();
        progress?.Report(("军团总监数据同步完成", 100));
        return new CorpDirectorSyncResult(corporationId, structuresCount, jobsCount, walletCount, miningCount, warnings);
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

    private sealed class EsiMiningExtractionDto
    {
        [JsonPropertyName("structure_id")] public long StructureId { get; set; }
        [JsonPropertyName("moon_id")] public long MoonId { get; set; }
        [JsonPropertyName("extraction_start_time")] public string? ExtractionStartTime { get; set; }
        [JsonPropertyName("chunk_arrival_time")] public string? ChunkArrivalTime { get; set; }
        [JsonPropertyName("natural_decay_time")] public string? NaturalDecayTime { get; set; }
    }
}
