using System.Diagnostics;
using System.Text.Json.Serialization;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

public sealed record HubSyncResult(
    int RegionId,
    string HubName,
    int TotalPagesOnServer,
    int FetchedPages,
    int StationOrderCount,
    int RawRegionOrderCount,
    long ElapsedMs);

public sealed class MarketSyncService
{
    private readonly IEsiClient _esi;
    private readonly DealerDb _db;
    private readonly SharedRefresh<int,bool> plex=new();
    private readonly SharedRefresh<int,int> prices=new();
    private readonly SharedRefresh<(int Region,int? Type,int? Pages),HubSyncResult> hubs=new(
        (a,b)=>a.Region==b.Region && (a.Type==null || b.Type==null));
    private readonly SharedRefresh<(int Region,int Type),IReadOnlyList<MarketHistoryRow>> histories=new();
    private static readonly SemaphoreSlim writer=new(1,1);

    private static async Task SaveAsync(Action commit,CancellationToken ct)
    {
        // Never hold the cross-process lease while waiting for ESI or another data source.
        await writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(()=>{
                using var lease=MarketWriterLease.Acquire();
                ct.ThrowIfCancellationRequested();
                commit();
            },ct).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    public MarketSyncService(IEsiClient esi, DealerDb db)
    {
        _esi = esi;
        _db = db;
    }

    public async Task SyncPlexAsync(CancellationToken ct,bool force=false)
    {
        if (!force && StartupMarketSync.Fresh(_db.PlexQuoteTime())) return;
        await plex.RunAsync(44992,()=>FetchPlexAsync(ct),ct);
    }

    private async Task<bool> FetchPlexAsync(CancellationToken ct)
    {
        double lowest = double.PositiveInfinity, highest = 0;
        int pages = 1;
        for (int page = 1; page <= pages; page++)
        {
            var response = await _esi.GetAsync("/markets/19000001/orders/",
                new() { ["order_type"]="all", ["type_id"]="44992", ["page"]=page.ToString() }, ct:ct);
            if (page == 1) pages = response.XPages ?? throw new InvalidDataException("伊甸币分页数缺失");
            var orders = EsiClient.Deserialize<List<EsiOrderDto>>(response.Body);
            if (pages is < 1 or > 10000 || pages != response.XPages || orders.Count == 0)
                throw new InvalidDataException("伊甸币订单分页不完整");
            foreach (var order in orders)
                if (order.TypeId == 44992 && order.VolumeRemain > 0 && double.IsFinite(order.Price) && order.Price > 0)
                {
                    if(order.IsBuyOrder)highest=Math.Max(highest,order.Price);
                    else lowest=Math.Min(lowest,order.Price);
                }
        }
        if (!double.IsFinite(lowest)) throw new InvalidDataException("缺少伊甸币卖单");
        await SaveAsync(()=>SavePlex(lowest,highest),ct);
        return true;
    }

    private void SavePlex(double lowest,double highest)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        using var tx=conn.BeginTransaction();
        cmd.Transaction=tx;
        cmd.CommandText = "INSERT OR REPLACE INTO plex_quote VALUES(44992,$price,$ts); INSERT OR REPLACE INTO plex_bid VALUES(44992,$buy,$ts)";
        cmd.Parameters.AddWithValue("$price", lowest);
        cmd.Parameters.AddWithValue("$buy", highest>0 ? highest : DBNull.Value);
        cmd.Parameters.AddWithValue("$ts",DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public Task<int> SyncGlobalPricesAsync(CancellationToken ct = default)
        =>prices.RunAsync(0,()=>FetchGlobalPricesAsync(ct),ct);

    private async Task<int> FetchGlobalPricesAsync(CancellationToken ct)
    {
        var resp = await _esi.GetAsync("/markets/prices/", ct: ct);
        var dto = EsiClient.Deserialize<List<EsiPriceDto>>(resp.Body);
        var rows = dto.Where(p => p.TypeId > 0)
            .Select(p => new GlobalPriceRow(p.TypeId, p.AdjustedPrice, p.AveragePrice))
            .ToList();

        if (rows.Count < 1000)
            throw new InvalidDataException($"全服均价条数异常偏少：{rows.Count}");

        await SaveAsync(()=>_db.ReplaceGlobalPrices(rows),ct);
        return rows.Count;
    }

    public Task<HubSyncResult> SyncHubOrdersAsync(
        int regionId,
        int maxConcurrency = 6,
        int? pageLimit = null,
        IProgress<(string Message, double Percent)>? progress = null,
        CancellationToken ct = default,
        int? typeId = null)
        =>hubs.RunAsync((regionId,typeId,pageLimit),()=>FetchHubAsync(regionId,maxConcurrency,pageLimit,progress,ct,typeId),ct);

    private async Task<HubSyncResult> FetchHubAsync(int regionId,int maxConcurrency,int? pageLimit,
        IProgress<(string Message, double Percent)>? progress,CancellationToken ct,int? typeId)
    {
        if(typeId is <=0 || typeId!=null && pageLimit!=null)throw new ArgumentException("单品刷新需要有效的物品 ID 和完整分页。");
        if (!AppConfig.Hubs.TryGetValue(regionId, out var hub))
            throw new ArgumentException($"未知贸易中心星域：{regionId}", nameof(regionId));
        var sw = Stopwatch.StartNew();
        var stationRows = new Dictionary<long, HubOrderRow>();
        var seenPageOrders = new HashSet<long>();
        var rawOrderCount = 0;
        var serverPages = 0;
        using var requests = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task<(int TotalPages, List<EsiOrderDto> Orders)> FetchPageAsync(int page)
        {
            var query=new Dictionary<string,string>{["order_type"]="all",["page"]=page.ToString()};
            if(typeId is int selected)query["type_id"]=selected.ToString();
            var resp = await _esi.GetAsync($"/markets/{regionId}/orders/",query,ct:requests.Token);
            if (resp.XPages is not (>= 1 and <= 10000))
                throw new InvalidDataException("订单分页信息缺失或异常，保留原报价。");
            var totalPages = resp.XPages.Value;
            var orders = EsiClient.Deserialize<List<EsiOrderDto>>(resp.Body);
            if(typeId.HasValue && orders.Any(o=>o.TypeId!=typeId))
                throw new InvalidDataException("物品订单类型或页数不匹配，保留原报价。");
            if (totalPages < page || orders.Count == 0 && !(typeId.HasValue && totalPages==1))
                throw new InvalidDataException($"第 {page} 页不完整或总页数变化 (X-Pages={totalPages})");
            return (totalPages, orders);
        }

        void MergePage(int page, int reportedPages, List<EsiOrderDto> orders)
        {
            if(typeId.HasValue && serverPages>0 && serverPages!=reportedPages)
                throw new InvalidDataException("单品订单页数变化，保留原报价。");
            if (serverPages > 0 && Math.Abs(reportedPages - serverPages) > Math.Max(2, serverPages / 50))
                throw new InvalidOperationException($"市场分页变化过大 ({serverPages} -> {reportedPages})，请稍后重试");
            serverPages = reportedPages;

            bool anyNew = false;
            rawOrderCount += orders.Count;

            foreach (var o in orders)
            {
                anyNew |= seenPageOrders.Add(o.OrderId);
                if (o.LocationId != hub.StationId) continue;
                if (o.VolumeRemain < 0 || o.Price <= 0 || !double.IsFinite(o.Price))
                    throw new InvalidDataException($"第 {page} 页订单价格或数量无效");

                var qty = o.VolumeRemain;
                var price = o.Price;
                if (stationRows.TryGetValue(o.OrderId, out var prev))
                {
                    if (prev.TypeId != o.TypeId || prev.IsBuyOrder != o.IsBuyOrder)
                        throw new InvalidDataException($"订单标识冲突 (order_id={o.OrderId})");
                    qty = Math.Min(qty, prev.VolumeRemain);
                    price = o.IsBuyOrder ? Math.Min(price, prev.Price) : Math.Max(price, prev.Price);
                }
                if (qty == 0) { stationRows.Remove(o.OrderId); continue; }

                stationRows[o.OrderId] = new HubOrderRow(
                    regionId, o.OrderId, o.TypeId, o.IsBuyOrder, price, qty, Math.Max(1, o.MinVolume));
            }
            if (!anyNew && orders.Count>0) throw new InvalidDataException($"第 {page} 页完全重复");
        }

        progress?.Report(($"正在同步 {hub.ShortName} 第 1 页...", 1));
        var (firstPages, firstOrders) = await FetchPageAsync(1);
        MergePage(1, firstPages, firstOrders);

        var targetPages = pageLimit.HasValue ? Math.Min(serverPages, Math.Max(1, pageLimit.Value)) : serverPages;
        var fetched = 1;
        progress?.Report(($"同步 {hub.ShortName}：{fetched}/{targetPages} 页", 92.0 * fetched / targetPages));

        // Refill each released slot immediately, but merge in page order even when responses race.
        int window = Math.Clamp(maxConcurrency, 1, 24), next = 2;
        var pending = new Dictionary<int,Task<(int TotalPages, List<EsiOrderDto> Orders)>>();
        var ready = new Dictionary<int,(int TotalPages, List<EsiOrderDto> Orders)>();
        try
        {
            while (fetched < targetPages)
            {
                ct.ThrowIfCancellationRequested();
                // Bound early responses to a second window if a single page stalls.
                while (next <= targetPages && pending.Count < window && next <= fetched + 2 * window)
                {
                    pending.Add(next, FetchPageAsync(next));
                    next++;
                }
                var completed = await Task.WhenAny(pending.Values).ConfigureAwait(false);
                int number = pending.First(pair => pair.Value == completed).Key;
                pending.Remove(number);
                ready.Add(number, await completed.ConfigureAwait(false));
                while (fetched < targetPages && ready.Remove(fetched+1, out var page))
                {
                    ct.ThrowIfCancellationRequested();
                    MergePage(++fetched, page.TotalPages, page.Orders);
                    targetPages = pageLimit.HasValue ? Math.Min(serverPages, Math.Max(1, pageLimit.Value)) : serverPages;
                    progress?.Report(($"同步 {hub.ShortName}：{fetched}/{targetPages} 页", 92.0 * fetched / targetPages));
                }
            }
        }
        finally
        {
            if (pending.Count != 0)
            {
                requests.Cancel();
                // Observe all in-flight tasks without replacing the triggering failure.
                try { await Task.WhenAll(pending.Values).ConfigureAwait(false); }
                catch (Exception) when (requests.IsCancellationRequested) { }
            }
        }

        if(fetched<serverPages)throw new InvalidDataException("分页不完整，保留原盘口。");
        if (stationRows.Count == 0 && !typeId.HasValue)
            throw new InvalidDataException($"目标站 {hub.Name} 未获取到有效订单");

        ct.ThrowIfCancellationRequested();
        progress?.Report(($"保存 {hub.ShortName} {stationRows.Count:N0} 条订单", 95));
        await SaveAsync(()=>_db.ReplaceHubOrders(regionId, fetched, stationRows.Values, typeId, ct),ct);
        progress?.Report(($"{hub.ShortName} 订单已保存", 100));
        sw.Stop();
        return new HubSyncResult(regionId, hub.Name, serverPages, fetched, stationRows.Count, rawOrderCount, sw.ElapsedMilliseconds);
    }

    readonly SharedRefresh<(int,int),RegionalBook> regional=new();

    public Task<RegionalBook> SyncRegionalBookAsync(int region,int type,CancellationToken ct)
    {
        if(region<=0 || type<0)throw new ArgumentOutOfRangeException();
        region=HistoryRegion(region,type);
        return regional.RunAsync((region,type),async ()=>
        {
            var rows=await CharacterSyncService.ReadPagesAsync<RegionalOrder>(_esi,$"/markets/{region}/orders/",null,ct,
                requirePages:true,marketType:type);
            var ids=new HashSet<long>();
            if(rows.Any(o=>o.type_id<=0 || (type!=0 && o.type_id!=type) || o.order_id<=0 || !ids.Add(o.order_id) || o.price<=0 || o.volume_remain<=0 ||
                o.location_id<=0 || o.min_volume<0 || o.issued==default || o.duration<=0 || o.duration>3650))
                throw new InvalidDataException("星域订单数据不完整或重复，已保留原记录。");
            var book=new RegionalBook(DateTimeOffset.UtcNow,rows);
            await SaveAsync(()=>_db.ReplaceRegionalBook(region,type,book),ct);
            return book;
        },ct);
    }

    public static int HistoryRegion(int region,int type)=>type==44992 ? 19000001 : region;
    internal static IEnumerable<HubInfo> HistoryHubs(int type)=>type==44992
        ? [new HubInfo(19000001,0,"伊甸币全球市场","全球")] : AppConfig.Hubs.Values;

    public Task<IReadOnlyList<MarketHistoryRow>> SyncHistoryAsync(int regionId, int typeId, CancellationToken ct = default)
        => SyncHistoryAsync(regionId,typeId,ct,null);

    public Task<IReadOnlyList<MarketHistoryRow>> SyncHistoryAsync(int regionId, int typeId, CancellationToken ct, Action? onRetry)
    {
        regionId=HistoryRegion(regionId,typeId);
        return histories.RunAsync((regionId,typeId),()=>FetchHistoryAsync(regionId,typeId,ct,onRetry),ct);
    }

    private async Task<IReadOnlyList<MarketHistoryRow>> FetchHistoryAsync(int regionId, int typeId, CancellationToken ct, Action? onRetry)
    {
        var path = $"/markets/{regionId}/history/";
        var query = new Dictionary<string, string> { ["type_id"] = typeId.ToString() };
        var resp = onRetry != null && _esi is EsiClient client
            ? await client.GetWithRetryProgressAsync(path,query,onRetry,ct)
            : await _esi.GetAsync(path,query,ct:ct);
        if(resp.StatusCode!=System.Net.HttpStatusCode.OK)
            throw new InvalidDataException("成交历史响应不完整，保留原有记录。");
        var dto = EsiClient.Deserialize<List<EsiHistoryDto>>(resp.Body);
        var days=new HashSet<string>();
        if(dto.Any(h=>h==null || !days.Add(h.Date) || h.Volume<0 || h.OrderCount<0 ||
            !double.IsFinite(h.Average) || h.Average<=0 || !double.IsFinite(h.Highest) ||
            !double.IsFinite(h.Lowest) || h.Lowest<0 || h.Highest<0))
            throw new InvalidDataException("成交历史日期重复或数据无效，保留原有记录。");
        var rows = dto.Select(h => new MarketHistoryRow(
            regionId, typeId, h.Date, h.Average, h.Highest, h.Lowest, h.OrderCount, h.Volume)).ToList();
        var now = DateTimeOffset.UtcNow;
        var nextUtcDay = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var expires = resp.Expires.HasValue && resp.Expires.Value > nextUtcDay ? resp.Expires.Value : nextUtcDay;
        await SaveAsync(()=>_db.UpsertMarketHistory(regionId, typeId, rows, now.ToUnixTimeSeconds(), expires.ToUnixTimeSeconds(),
            confirmedEmpty:dto.Count==0),ct);
        return rows;
    }

    public async Task<RegionalHistoryRefreshResult> SyncRegionalHistoriesAsync(int typeId, Action<string>? progress = null, CancellationToken ct = default)
    {
        var hubs = HistoryHubs(typeId).ToList();
        var states = new TradeEngine(_db).CompareRegionalHistory(typeId, 7);
        var pending=new List<int>();
        int skipped = 0, index = 0;
        foreach (var hub in hubs)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke($"正在检查 {hub.ShortName} · {++index}/{hubs.Count}");
            var state = states.First(row => row.RegionId == hub.RegionId).State;
            if (state is RegionalHistoryState.Available or RegionalHistoryState.NoTrades)
            {
                skipped++;
                continue;
            }
            pending.Add(hub.RegionId);
        }
        await Task.WhenAll(pending.Select(region=>SyncHistoryAsync(region,typeId,ct)));
        return new(hubs.Count, pending.Count, skipped);
    }

    private sealed class EsiPriceDto
    {
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("adjusted_price")] public double? AdjustedPrice { get; set; }
        [JsonPropertyName("average_price")] public double? AveragePrice { get; set; }
    }

    private sealed class EsiOrderDto
    {
        [JsonPropertyName("order_id")] public long OrderId { get; set; }
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("location_id")] public long LocationId { get; set; }
        [JsonPropertyName("is_buy_order")] public bool IsBuyOrder { get; set; }
        [JsonPropertyName("price")] public double Price { get; set; }
        [JsonPropertyName("volume_remain")] public long VolumeRemain { get; set; }
        [JsonPropertyName("min_volume")] public long MinVolume { get; set; }
    }

    private sealed class EsiHistoryDto
    {
        [JsonPropertyName("date")] public string Date { get; set; } = "";
        [JsonPropertyName("average")] public double Average { get; set; }
        [JsonPropertyName("highest")] public double Highest { get; set; }
        [JsonPropertyName("lowest")] public double Lowest { get; set; }
        [JsonPropertyName("order_count")] public long OrderCount { get; set; }
        [JsonPropertyName("volume")] public long Volume { get; set; } = -1;
    }
}
