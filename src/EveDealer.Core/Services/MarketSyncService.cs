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

    public MarketSyncService(IEsiClient esi, DealerDb db)
    {
        _esi = esi;
        _db = db;
    }

    public async Task SyncPlexAsync(CancellationToken ct)
    {
        if (StartupMarketSync.Fresh(_db.PlexQuoteTime())) return;
        double lowest = double.PositiveInfinity;
        int pages = 1;
        for (int page = 1; page <= pages; page++)
        {
            var response = await _esi.GetAsync("/markets/19000001/orders/",
                new() { ["order_type"]="sell", ["type_id"]="44992", ["page"]=page.ToString() }, ct:ct);
            if (page == 1) pages = response.XPages ?? throw new InvalidDataException("伊甸币分页数缺失");
            var orders = EsiClient.Deserialize<List<EsiOrderDto>>(response.Body);
            if (pages is < 1 or > 10000 || pages != response.XPages || orders.Count == 0)
                throw new InvalidDataException("伊甸币卖单分页不完整");
            foreach (var order in orders)
                if (order.TypeId == 44992 && !order.IsBuyOrder && order.VolumeRemain > 0 && order.Price > 0)
                    lowest = Math.Min(lowest, order.Price);
        }
        if (!double.IsFinite(lowest)) throw new InvalidDataException("缺少伊甸币卖单");
        ct.ThrowIfCancellationRequested();
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO plex_quote VALUES(44992,$price,unixepoch())";
        cmd.Parameters.AddWithValue("$price", lowest);
        cmd.ExecuteNonQuery();
    }

    public async Task<int> SyncGlobalPricesAsync(CancellationToken ct = default)
    {
        using var lease = MarketWriterLease.Acquire();
        var resp = await _esi.GetAsync("/markets/prices/", ct: ct);
        var dto = EsiClient.Deserialize<List<EsiPriceDto>>(resp.Body);
        var rows = dto.Where(p => p.TypeId > 0)
            .Select(p => new GlobalPriceRow(p.TypeId, p.AdjustedPrice, p.AveragePrice))
            .ToList();

        if (rows.Count < 1000)
            throw new InvalidDataException($"全服均价条数异常偏少：{rows.Count}");

        _db.ReplaceGlobalPrices(rows);
        return rows.Count;
    }

    public async Task<HubSyncResult> SyncHubOrdersAsync(
        int regionId,
        int maxConcurrency = 6,
        int? pageLimit = null,
        IProgress<(string Message, double Percent)>? progress = null,
        CancellationToken ct = default)
    {
        if (!AppConfig.Hubs.TryGetValue(regionId, out var hub))
            throw new ArgumentException($"未知贸易中心星域：{regionId}", nameof(regionId));
        using var lease = MarketWriterLease.Acquire();

        var sw = Stopwatch.StartNew();
        var stationRows = new Dictionary<long, HubOrderRow>();
        var seenPageOrders = new HashSet<long>();
        var rawOrderCount = 0;
        var serverPages = 0;

        async Task<(int TotalPages, List<EsiOrderDto> Orders)> FetchPageAsync(int page)
        {
            var resp = await _esi.GetAsync(
                $"/markets/{regionId}/orders/",
                new Dictionary<string, string> { ["order_type"] = "all", ["page"] = page.ToString() },
                ct: ct);
            var totalPages = resp.XPages ?? 1;
            var orders = EsiClient.Deserialize<List<EsiOrderDto>>(resp.Body);
            if (totalPages < page || orders.Count == 0)
                throw new InvalidDataException($"第 {page} 页不完整或总页数变化 (X-Pages={totalPages})");
            return (totalPages, orders);
        }

        void MergePage(int page, int reportedPages, List<EsiOrderDto> orders)
        {
            if (serverPages > 0 && Math.Abs(reportedPages - serverPages) > Math.Max(2, serverPages / 50))
                throw new InvalidOperationException($"市场分页变化过大 ({serverPages} -> {reportedPages})，请稍后重试");
            serverPages = reportedPages;

            var pageIds = new HashSet<long>(orders.Count);
            foreach (var o in orders) pageIds.Add(o.OrderId);
            if (!pageIds.Except(seenPageOrders).Any())
                throw new InvalidDataException($"第 {page} 页完全重复");
            seenPageOrders.UnionWith(pageIds);
            rawOrderCount += orders.Count;

            foreach (var o in orders)
            {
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
        }

        progress?.Report(($"正在同步 {hub.ShortName} 第 1 页...", 1));
        var (firstPages, firstOrders) = await FetchPageAsync(1);
        MergePage(1, firstPages, firstOrders);

        var targetPages = pageLimit.HasValue ? Math.Min(serverPages, Math.Max(1, pageLimit.Value)) : serverPages;
        var fetched = 1;
        progress?.Report(($"同步 {hub.ShortName}：{fetched}/{targetPages} 页", 100.0 * fetched / targetPages));

        using var gate = new SemaphoreSlim(Math.Max(1, maxConcurrency));
        var start = 2;
        while (start <= targetPages)
        {
            ct.ThrowIfCancellationRequested();
            var batchEnd = Math.Min(start + 23, targetPages);
            var tasks = new List<(int Page, Task<(int, List<EsiOrderDto>)> Task)>();
            for (var p = start; p <= batchEnd; p++)
            {
                var pageNum = p;
                tasks.Add((pageNum, Task.Run(async () =>
                {
                    await gate.WaitAsync(ct);
                    try { return await FetchPageAsync(pageNum); }
                    finally { gate.Release(); }
                }, ct)));
            }

            foreach (var (pageNum, task) in tasks)
            {
                ct.ThrowIfCancellationRequested();
                if (pageNum > targetPages) break;
                var (rp, orders) = await task;
                MergePage(pageNum, rp, orders);
                fetched++;
                targetPages = pageLimit.HasValue ? Math.Min(serverPages, Math.Max(1, pageLimit.Value)) : serverPages;
                progress?.Report(($"同步 {hub.ShortName}：{fetched}/{targetPages} 页", 100.0 * fetched / targetPages));
            }
            start = batchEnd + 1;
        }

        if (stationRows.Count == 0 && !pageLimit.HasValue)
            throw new InvalidDataException($"目标站 {hub.Name} 未获取到有效订单");

        _db.ReplaceHubOrders(regionId, fetched, stationRows.Values);
        sw.Stop();
        return new HubSyncResult(regionId, hub.Name, serverPages, fetched, stationRows.Count, rawOrderCount, sw.ElapsedMilliseconds);
    }

    public async Task<IReadOnlyList<MarketHistoryRow>> SyncHistoryAsync(int regionId, int typeId, CancellationToken ct = default)
    {
        using var lease = MarketWriterLease.Acquire();
        return await FetchHistoryAsync(regionId, typeId, ct);
    }

    private async Task<IReadOnlyList<MarketHistoryRow>> FetchHistoryAsync(int regionId, int typeId, CancellationToken ct)
    {
        var resp = await _esi.GetAsync(
            $"/markets/{regionId}/history/",
            new Dictionary<string, string> { ["type_id"] = typeId.ToString() },
            ct: ct);
        var dto = EsiClient.Deserialize<List<EsiHistoryDto>>(resp.Body);
        var rows = dto.Select(h => new MarketHistoryRow(
            regionId, typeId, h.Date, h.Average, h.Highest, h.Lowest, h.OrderCount, h.Volume)).ToList();
        var now = DateTimeOffset.UtcNow;
        var nextUtcDay = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var expires = resp.Expires.HasValue && resp.Expires.Value > nextUtcDay ? resp.Expires.Value : nextUtcDay;
        _db.UpsertMarketHistory(regionId, typeId, rows, now.ToUnixTimeSeconds(), expires.ToUnixTimeSeconds());
        return rows;
    }

    public async Task<RegionalHistoryRefreshResult> SyncRegionalHistoriesAsync(int typeId, Action<string>? progress = null, CancellationToken ct = default)
    {
        using var lease = MarketWriterLease.Acquire();
        var hubs = AppConfig.Hubs.Values.ToList();
        var states = new TradeEngine(_db).CompareRegionalHistory(typeId, 7);
        int updated = 0, skipped = 0, index = 0;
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
            await FetchHistoryAsync(hub.RegionId, typeId, ct);
            updated++;
        }
        return new(hubs.Count, updated, skipped);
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
        [JsonPropertyName("volume_remain")] public int VolumeRemain { get; set; }
        [JsonPropertyName("min_volume")] public int MinVolume { get; set; }
    }

    private sealed class EsiHistoryDto
    {
        [JsonPropertyName("date")] public string Date { get; set; } = "";
        [JsonPropertyName("average")] public double Average { get; set; }
        [JsonPropertyName("highest")] public double Highest { get; set; }
        [JsonPropertyName("lowest")] public double Lowest { get; set; }
        [JsonPropertyName("order_count")] public long OrderCount { get; set; }
        [JsonPropertyName("volume")] public long Volume { get; set; }
    }
}
