using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Dealer;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;
using static Dealer.Workbench.Tests.TradeParityReport;

namespace Dealer.Workbench.Tests;

internal sealed record SyntheticItem(int Id, string Name, string English, string Group, decimal Size);
internal sealed record SyntheticOrder(long Id, int Type, bool Buy, double Price, int Quantity, int Minimum);
internal sealed record SyntheticHistory(int Type, double Average, long Volume, int DaysAgo = 1);
internal sealed record SyntheticMarketCase(string Name, IReadOnlyList<SyntheticItem> Items, IReadOnlyList<SyntheticOrder> Origin,
    IReadOnlyList<SyntheticOrder> Destination, IReadOnlyList<SyntheticHistory> History);

// Isolated seed shared by both engines. A synthetic sentinel type absent from both catalogs keeps both books two-sided.
internal sealed class SyntheticMarket : IDisposable
{
    internal const int Jita = 10000002, Amarr = 10000043;
    const int Sentinel = 999999999;
    readonly string folder;
    readonly DealerDb main;
    readonly string workbench;
    readonly Item[] items;

    internal SyntheticMarket(SyntheticMarketCase scenario)
    {
        folder = Directory.CreateTempSubdirectory("dealer-trade-parity-").FullName;
        main = new DealerDb(Path.Combine(folder, "dealer.db"));
        workbench = Path.Combine(folder, "stations.db");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        items = scenario.Items.Select(i => new Item(i.Id, i.Name, i.English, i.Group, i.Size)).ToArray();
        main.ReplaceSdeData("synthetic-handoff", [new SdeGroupRecord(1, 1, "合成", "Synthetic")],
            scenario.Items.Select(i => new SdeTypeRecord(i.Id, 1, i.Name, i.English, (double)i.Size, (double)i.Size, true, null)).ToArray(), [], []);
        var origin = WithSentinel(scenario.Origin, 9_100_000_000L);
        var destination = WithSentinel(scenario.Destination, 9_200_000_000L);
        main.ReplaceHubOrders(Jita, 1, origin.Select(o => new HubOrderRow(Jita, o.Id, o.Type, o.Buy, o.Price, o.Quantity, o.Minimum)).ToArray());
        main.ReplaceHubOrders(Amarr, 1, destination.Select(o => new HubOrderRow(Amarr, o.Id, o.Type, o.Buy, o.Price, o.Quantity, o.Minimum)).ToArray());
        var sync = new Sync(_ => { }, CancellationToken.None);
        sync.Save(workbench, Jita, now, 1, origin.ToDictionary(o => o.Id, o => new Sync.Row(o.Type, o.Buy, o.Price, o.Quantity, o.Minimum)));
        sync.Save(workbench, Amarr, now, 1, destination.ToDictionary(o => o.Id, o => new Sync.Row(o.Type, o.Buy, o.Price, o.Quantity, o.Minimum)));
        foreach (var group in scenario.History.GroupBy(h => h.Type))
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var rows = group.Select(h => new MarketHistoryRow(Amarr, h.Type, today.AddDays(-h.DaysAgo).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), h.Average, h.Average, h.Average, 1, h.Volume)).ToArray();
            long nextUtcDay = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(1), TimeSpan.Zero).ToUnixTimeSeconds();
            main.UpsertMarketHistory(Amarr, group.Key, rows, now, nextUtcDay);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(group.Select(h => new { date = today.AddDays(-h.DaysAgo).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), average = h.Average, volume = h.Volume })));
            sync.SaveHistory(workbench, Amarr, group.Key, json.RootElement, null);
        }
    }

    static List<SyntheticOrder> WithSentinel(IReadOnlyList<SyntheticOrder> orders, long baseId)
    {
        List<SyntheticOrder> rows = [.. orders];
        rows.Add(new(baseId + 1, Sentinel, false, 1, 100, 1));
        rows.Add(new(baseId + 2, Sentinel, true, 1, 100, 1));
        return rows;
    }

    internal TradeScanResult MainScan(TradeParams parameters, string query = "") => new TradeEngine(main).Scan(Jita, Amarr, parameters, query);
    internal RouteAppraisalSummary MainRouteAppraisal(string text) => new AppraisalService(main).EvaluateRoute(text,Jita,Amarr);
    internal Appraisal WorkbenchAppraisal(string text) => Appraisal.Calculate(items,text,workbench,Jita,Amarr,default);

    internal Snapshot WorkbenchScan(Limits limits, bool replay = false, int strategy = 0, ListingPlan? listing = null) =>
        Data.Scan(workbench, items, Jita, Amarr, limits, replay, default, strategy, listing);

    internal Depth WorkbenchDepth(int type) => Depth.Read(workbench, type, "吉他", Jita, "艾玛", Amarr);

    internal IReadOnlyList<OrderDepthRow> MainDepth(int type) => TradeEngine.BuildOrderDepth(main.GetTypeOrders(Jita, type, false));
    internal MarketDepthSnapshot MainDepthSnapshot(int type) => new TradeEngine(main).ReadMarketDepth(type,Jita,Amarr);

    internal void ExpireWorkbenchHistory(int type)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = workbench, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        cmd.CommandText = $"UPDATE history_sync SET fetched={now - 3600},expires={now - 1} WHERE region={Amarr} AND type_id={type}";
        cmd.ExecuteNonQuery();
    }

    internal void SetMainHistoryMetadata(int type,long? fetched,long? expires)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = main.DbPath, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$t", type);
        if (fetched.HasValue && expires.HasValue)
        {
            cmd.CommandText = $"INSERT INTO market_history_sync(region_id,type_id,fetched,expires) VALUES({Amarr},$t,$f,$e) ON CONFLICT(region_id,type_id) DO UPDATE SET fetched=excluded.fetched,expires=excluded.expires";
            cmd.Parameters.AddWithValue("$f", fetched.Value);
            cmd.Parameters.AddWithValue("$e", expires.Value);
        }
        else
        {
            cmd.CommandText = $"DELETE FROM market_history_sync WHERE region_id={Amarr} AND type_id=$t";
        }
        cmd.ExecuteNonQuery();
    }

    internal void ExpireMainHistory(int type)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        SetMainHistoryMetadata(type, now - 3600, now - 1);
    }

    internal void MakeQuotesStaleForReplay()
    {
        long old = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600;
        using (var wb = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = workbench, Pooling = false }.ToString()))
        {
            wb.Open();
            using var cmd = wb.CreateCommand();
            cmd.CommandText = $"UPDATE hub_sync SET stamp={old}";
            cmd.ExecuteNonQuery();
        }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = main.DbPath, Pooling = false }.ToString());
        db.Open();
        using var age = db.CreateCommand();
        age.CommandText = $"UPDATE hub_sync SET stamp={old}";
        age.ExecuteNonQuery();
    }

    public void Dispose()
    {
        main.Dispose();
        Directory.Delete(folder, true);
    }
}

internal sealed record ParityLine(string Area, string Scenario, string Main, string Workbench, string Finding);

internal sealed class TradeParityReport
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static string F(double? value, string format = "F4") => value?.ToString(format, Inv) ?? "null";
    static string F(decimal? value, string format = "F4") => value?.ToString(format, Inv) ?? "null";
    static string Clean(string value) => value.Replace("\r", "").Replace("\n", " ").Replace("|", "\\|");

    static string RenderMain(TradeOpportunity o) =>
        $"qty={o.Quantity} avgAsk={o.AvgAsk:F6} avgBid={o.AvgBid:F6} cost={o.TotalCost:F4} net={o.NetProfit:F4} roi%={o.RoiPercent:F6} density={o.ProfitPerM3:F6} space={o.TotalVolume:F4} daily={F(o.DailyVolume)} days={F(o.EstimatedDays)} orders={o.OrderCount} note=[{o.Note}]";
    static string RenderWorkbench(Deal d) =>
        $"qty={d.Qty} avgAsk={F(d.Ask)} avgBid={F(d.Bid)} cost={d.Cost} net={d.Net} roi%={F(d.Roi * 100, "F6")} density={F(d.Density)} space={F(d.Space)} daily={F(d.Daily)} days={F(d.SellDays)} note=[{d.Note}]";

    static string MainResult(TradeScanResult result) => result.Opportunities.Count == 0
        ? $"no opportunity; summary=[{result.SummaryText}]"
        : string.Join(" ; ", result.Opportunities.Select(o => $"#{o.TypeId} {RenderMain(o)}"));

    static string WorkbenchResult(Snapshot snapshot) => snapshot.Deals.Count == 0
        ? $"no deal; status=[{snapshot.Status}]"
        : string.Join(" ; ", snapshot.Deals.Select(d => $"#{d.Item.Id} {RenderWorkbench(d)}"));

    internal static TradeParams MainParams(decimal cash, decimal cargo, decimal tax, decimal slip, decimal freight, bool listing = false,
        bool allowStale = false, bool allowAbnormal = false, int maxSellDays = 0, double minProfit = 0, double minRoi = 0, double minDensity = 0, double minDaily = 0, int minOrders = 0) => new()
    {
        Cash = (double)cash, Cargo = (double)cargo, SalesTaxPercent = (double)tax, SlippagePercent = (double)slip, FreightPerM3 = (double)freight,
        BrokerFeePercent = listing ? 1 : 0, ListingMode = listing, AllowStale = allowStale, AllowAbnormalPrice = allowAbnormal, MaxSellDays = maxSellDays,
        MinProfit = minProfit, MinRoiPercent = minRoi, MinDensity = minDensity, MinDailyVolume = minDaily, MinOrders = minOrders
    };

    internal static void Near(double expected, double actual, string label)
    {
        if (Math.Abs(expected - actual) > 1e-6) throw new InvalidOperationException($"{label}: expected {expected}, got {actual}");
    }

    internal static void Same(Deal deal, int quantity, double cost, double net, double roiPercent, double density, double space, string label)
    {
        if (deal.Qty != quantity) throw new InvalidOperationException($"{label}: quantity {deal.Qty}");
        Near(cost, (double)deal.Cost, label + " cost");
        Near(net, (double)deal.Net, label + " net");
        Near(roiPercent, (double)deal.Roi * 100, label + " ROI");
        Near(density, (double)deal.Density, label + " density");
        Near(space, (double)deal.Space, label + " space");
    }

    internal static IReadOnlyList<ParityLine> InstantScenarios()
    {
        List<ParityLine> lines = [];
        var ordinary = new SyntheticItem(1001, "合成货 A", "Synthetic A", "测试", 2);

        var fees = new SyntheticMarketCase("费用、滑点、运费", [ordinary],
            [new(1101, 1001, false, 100, 10, 1)], [new(2101, 1001, true, 150, 10, 1)], [new(1001, 150, 3000)]);
        using (var m = new SyntheticMarket(fees))
        {
            var p = MainParams(10000, 20, 2, 1, 3);
            var main = m.MainScan(p);
            var wb = m.WorkbenchScan(new Limits(10000, 20, 2, 1, 3));
            var a = Assert.Single(main.Opportunities);
            var b = Assert.Single(wb.Deals);
            Near(10, a.Quantity, "fees main qty"); Near(1070, a.TotalCost, "fees main cost"); Near(385.3, a.NetProfit, "fees main net");
            Near(100.0 * 385.3 / 1070, a.RoiPercent, "fees main ROI"); Near(385.3 / 20, a.ProfitPerM3, "fees main density"); Near(20, a.TotalVolume, "fees main space");
            Near(100, a.DailyVolume!.Value, "fees main daily"); Near(0.1, a.EstimatedDays!.Value, "fees main days");
            Same(b, 10, 1070, 385.3, 100.0 * 385.3 / 1070, 385.3 / 20, 20, "fees workbench");
            Assert.Equal("", a.Note); Assert.Equal("", b.Note); Assert.Equal(100m, b.Daily); Assert.Null(b.SellDays);
            lines.Add(new("即时成交", "正常盈利 + 税费/双边滑点/运费：数量2，买100×10，卖150×10，现金10000，货舱20，税2%，滑点1%，运费3 ISK/m³", MainResult(main), WorkbenchResult(wb), "同口径一致；主程序额外给出即时预计天数0.1，工作台即时SellDays为空"));
        }

        var budget = new SyntheticMarketCase("预算不足", [new(1002, "合成货 B", "Synthetic B", "测试", 1)],
            [new(1201, 1002, false, 10, 10, 1)], [new(2201, 1002, true, 20, 10, 1)], []);
        using (var m = new SyntheticMarket(budget))
        {
            var main = m.MainScan(MainParams(35, 10, 0, 0, 0));
            var wb = m.WorkbenchScan(new Limits(35, 10, 0, 0, 0));
            var a = Assert.Single(main.Opportunities); var b = Assert.Single(wb.Deals);
            Near(3, a.Quantity, "budget main qty"); Near(30, a.TotalCost, "budget main cost"); Near(30, a.NetProfit, "budget main net"); Near(100, a.RoiPercent, "budget main ROI"); Near(10, a.ProfitPerM3, "budget main density"); Near(3, a.TotalVolume, "budget main space");
            Same(b, 3, 30, 30, 100, 10, 3, "budget workbench");
            Assert.Null(a.DailyVolume); Assert.Null(a.EstimatedDays); Assert.Equal("缺历史·不装货", a.Note); Assert.False(a.CanLoad(DateTimeOffset.UtcNow.ToUnixTimeSeconds())); Assert.Null(b.Daily); Assert.Null(b.SellDays); Assert.Equal("缺成交历史", b.Note);
            lines.Add(new("即时成交", "预算不足且无历史：买10×10，卖20×10，现金35，货舱10，体积1，税费0", MainResult(main), WorkbenchResult(wb), "两端均可按预算撮合 3 件，预计天数未知。主程序会将缺历史商品排除在装货清单外。"));
        }

        var cargo = new SyntheticMarketCase("货舱不足", [ordinary],
            [new(1301, 1001, false, 10, 10, 1)], [new(2301, 1001, true, 20, 10, 1)], []);
        using (var m = new SyntheticMarket(cargo))
        {
            var main = m.MainScan(MainParams(1000, 5, 0, 0, 0)); var wb = m.WorkbenchScan(new Limits(1000, 5, 0, 0, 0));
            var a = Assert.Single(main.Opportunities); var b = Assert.Single(wb.Deals);
            Near(2, a.Quantity, "cargo main qty"); Near(20, a.TotalCost, "cargo cost"); Near(20, a.NetProfit, "cargo net"); Near(4, a.TotalVolume, "cargo main space"); Near(5, a.ProfitPerM3, "cargo density");
            Same(b, 2, 20, 20, 100, 5, 4, "cargo workbench");
            lines.Add(new("即时成交", "货舱不足：体积2，现金1000，货舱5 m³，买10×10，卖20×10，无税费", MainResult(main), WorkbenchResult(wb), "同为2件/4 m³，按体积向下取整一致；两边都标记缺成交历史"));
        }

        var depth = new SyntheticMarketCase("深度不足", [new(1003, "合成货 C", "Synthetic C", "测试", 1)],
            [new(1401, 1003, false, 10, 2, 1), new(1402, 1003, false, 12, 5, 1)], [new(2401, 1003, true, 20, 10, 1)], []);
        using (var m = new SyntheticMarket(depth))
        {
            var p = MainParams(1000, 10, 0, 0, 0);
            var main = m.MainScan(p); var wb = m.WorkbenchScan(new Limits(1000, 10, 0, 0, 0));
            var a = Assert.Single(main.Opportunities); var b = Assert.Single(wb.Deals);
            Near(7, a.Quantity, "depth main qty"); Near(80, a.TotalCost, "depth cost"); Near(60, a.NetProfit, "depth net"); Near(80.0 / 7, a.AvgAsk, "depth avg ask"); Near(60.0 / 80 * 100, a.RoiPercent, "depth ROI"); Near(60.0 / 7, a.ProfitPerM3, "depth density");
            Same(b, 7, 80, 60, 60.0 / 80 * 100, 60.0 / 7, 7, "depth workbench");
            lines.Add(new("即时成交", "深度不足跨档：起点卖单10×2、12×5；终点买单20×10；现金1000，货舱10，无税费", MainResult(main), WorkbenchResult(wb), "同为7件，成本80、净利60、均价80/7；逐档吃单与预算/深度上限一致"));
        }

        using (var m = new SyntheticMarket(new SyntheticMarketCase("买单起订量", [ordinary],
            [new(1501, 1001, false, 10, 3, 1)], [new(2501, 1001, true, 20, 10, 5)], [])))
        {
            var main = m.MainScan(MainParams(1000, 10, 0, 0, 0)); var wb = m.WorkbenchScan(new Limits(1000, 10, 0, 0, 0));
            Assert.Empty(main.Opportunities); Assert.Empty(wb.Deals);
            lines.Add(new("即时成交", "最小成交量未满足：起点可卖3，终点订单qty10、min_volume5，体积2，现金1000，货舱10", MainResult(main), WorkbenchResult(wb), "两边都整笔回滚该买单，不产生虚假成交；主程序汇总=费用或数量限制，工作台只保留快照时间，无逐项原因"));
        }

        using (var m = new SyntheticMarket(new SyntheticMarketCase("卖单起订量", [ordinary],
            [new(1601, 1001, false, 10, 10, 5)], [new(2601, 1001, true, 20, 10, 1)], [])))
        {
            var tight = MainParams(40, 10, 0, 0, 0); var tightWb = new Limits(40, 10, 0, 0, 0);
            Assert.Empty(m.MainScan(tight).Opportunities); Assert.Empty(m.WorkbenchScan(tightWb).Deals);
            var main = m.MainScan(MainParams(50, 10, 0, 0, 0)); var wb = m.WorkbenchScan(new Limits(50, 10, 0, 0, 0));
            var a = Assert.Single(main.Opportunities); var b = Assert.Single(wb.Deals); Near(5, a.Quantity, "ask min main qty"); Same(b, 5, 50, 50, 100, 5, 10, "ask min wb");
            lines.Add(new("即时成交", "卖单起订量边界：起点qty10、min_volume5、价10；终点买20×10；体积2，货舱10。预算40→50", $"现金40: {MainScanReason(tight, m)}；现金50: qty={a.Quantity}, cost={a.TotalCost}, net={a.NetProfit}", $"现金40: no deal；现金50: {WorkbenchResult(wb)}", "起订门槛一致：预算只能买4件时两边拒绝，能买5件时两边成交5件；预算不足不是把未达起订量的小单成交"));
        }

        var noSpread = new SyntheticMarketCase("无有效报价", [ordinary],
            [new(1701, 1001, false, 100, 10, 1)], [new(2701, 1001, true, 90, 10, 1)], [new(1001, 95, 3000)]);
        using (var m = new SyntheticMarket(noSpread))
        {
            var p = MainParams(10000, 20, 2, 1, 3); var wb = m.WorkbenchScan(new Limits(10000, 20, 2, 1, 3));
            Assert.Empty(m.MainScan(p).Opportunities); Assert.Empty(wb.Deals);
            lines.Add(new("即时成交", "无有效报价（负价差）：起点卖100×10，终点买90×10，历史均价95，体积2，税2%/滑点1%/运费3", MainResult(m.MainScan(p)), WorkbenchResult(wb), "两边均不报错、不出机会；主程序给出统计原因=价差不足，工作台只保留快照时间，无逐项拒绝原因"));
        }

        using (var m = new SyntheticMarket(new SyntheticMarketCase("缺起点报价", [ordinary],
            [], [new(2801, 1001, true, 20, 10, 1)], [])))
        {
            var main = m.MainScan(MainParams(1000, 10, 0, 0, 0)); var wb = m.WorkbenchScan(new Limits(1000, 10, 0, 0, 0));
            Assert.Empty(main.Opportunities); Assert.Empty(wb.Deals);
            lines.Add(new("即时成交", "缺价/单边报价：仅有终点买单20×10，起点无卖单", ResultWithoutRows(main), WorkbenchResult(wb), "两边均无结果；主程序汇总=缺起点卖单，工作台无逐项原因，只报告双站有报价且日均量达标数量"));
        }

        var abnormal = new SyntheticMarketCase("异常价与历史", [new(1004, "合成货 D", "Synthetic D", "测试", 1)],
            [new(1801, 1004, false, 30, 10, 1)], [new(2801, 1004, true, 40, 10, 1)], [new(1004, 100, 3000)]);
        using (var m = new SyntheticMarket(abnormal))
        {
            var normal = MainParams(10000, 10, 0, 0, 0); var allowed = normal with { AllowAbnormalPrice = true };
            var main = m.MainScan(normal); var mainAllowed = m.MainScan(allowed); var wb = m.WorkbenchScan(new Limits(10000, 10, 0, 0, 0));
            Assert.Empty(main.Opportunities); var a = Assert.Single(mainAllowed.Opportunities); Assert.Empty(wb.Deals);
            Near(100, a.NetProfit, "abnormal allowed net"); Assert.Equal("异常价", a.Note);
            lines.Add(new("即时成交", "历史异常价：买30×10、卖40×10，终点历史均价100（卖出均价/历史=0.4），无税费", $"默认: {ResultWithoutRows(main)}；允许异常价: {MainResult(mainAllowed)}", WorkbenchResult(wb), "默认两边都排除；主程序可显式允许异常价并标记，工作台无此开关/标记，始终拒绝"));
        }

        using (var m = new SyntheticMarket(new SyntheticMarketCase("报价过期与回放", [new(1005, "合成货 E", "Synthetic E", "测试", 1)],
            [new(1901, 1005, false, 10, 10, 1)], [new(2901, 1005, true, 20, 10, 1)], [new(1005, 20, 3000)])))
        {
            m.MakeQuotesStaleForReplay();
            var p = MainParams(1000, 10, 0, 0, 0); var wbLimits = new Limits(1000, 10, 0, 0, 0);
            var mainFresh = m.MainScan(p); var mainReplay = m.MainScan(p with { AllowStale = true });
            var wbFresh = m.WorkbenchScan(wbLimits); var wbReplay = m.WorkbenchScan(wbLimits, replay: true);
            var mainManifest = TradeEngine.BuildManifest(mainReplay.Opportunities, p with { AllowStale = true }, ManifestStrategy.ProfitFirst);
            var wbManifest = m.WorkbenchScan(wbLimits, replay: true, strategy: 1);
            Assert.Empty(mainFresh.Opportunities); Assert.True(mainFresh.IsStale); var a = Assert.Single(mainReplay.Opportunities); Assert.Equal("过期", a.Note);
            Assert.Empty(wbFresh.Deals); var b = Assert.Single(wbReplay.Deals); Assert.Equal(10, b.Qty); Assert.Contains("已过期", wbReplay.Status); Assert.Equal("", b.Note);
            Assert.Empty(mainManifest); Assert.Empty(wbManifest.Deals); Assert.Contains("装货", wbManifest.Status);
            lines.Add(new("即时成交", "报价过期与回放：同一订单买10×10、卖20×10，历史均价20、月量3000，体积1，现金1000，货舱10，税费0；把双方快照时间改为当前时间前3600秒", $"默认: {ResultWithoutRows(mainFresh)}；允许旧报价单品: {MainResult(mainReplay)}；允许旧报价后主程序ProfitFirst装货: {ManifestResult(mainManifest)}", $"默认: {WorkbenchResult(wbFresh)}；历史回放单品: {WorkbenchResult(wbReplay)}；历史回放后策略1装货: {WorkbenchResult(wbManifest)}", "两端均允许显式回放，过期报价不生成装货清单。"));
        }
        using (var m = new SyntheticMarket(new SyntheticMarketCase("浮点边界起订量", [new(1006, "合成精度 A", "Synthetic Precision A", "测试", 0.1m)],
            [new(1951, 1006, false, 131.3, 7, 2)], [new(2951, 1006, true, 178.79, 100, 1)], [])))
        {
            var p = MainParams(262.65m, 1, 3m, 0, 0.25m); var main = m.MainScan(p); var wb = m.WorkbenchScan(new Limits(262.65m, 1, 3m, 0, 0.25m));
            var exact=Assert.Single(main.Opportunities);
            Assert.Equal(2,exact.Quantity); Near(262.65,exact.TotalCost,"minimum cost"); Near(84.2026,exact.NetProfit,"minimum net");
            var deal = Assert.Single(wb.Deals); Assert.Equal(2, deal.Qty); Assert.Equal(262.650m, deal.Cost); Assert.Equal(84.2026m, deal.Net); Assert.Equal("缺成交历史", deal.Note);
            lines.Add(new("即时成交", "数值精度边界·起订量放大：物品体积0.1，起点卖131.3×7、min_volume2；终点买178.79×100；现金262.65，货舱1 m³，税3%，滑点0，运费0.25 ISK/m³，无历史", MainResult(main), WorkbenchResult(wb), "精确预算 262.65 可买 2 件，主程序与工作台都满足起订量。"));
        }
        using (var m = new SyntheticMarket(new SyntheticMarketCase("浮点边界差一件", [new(1007, "合成精度 B", "Synthetic Precision B", "测试", 4m)],
            [new(1961, 1007, false, 536.36, 50, 4)], [new(2961, 1007, true, 573.99, 100, 1)], [])))
        {
            var p = MainParams(8105.40m, 100, 0.5m, 0, 1m); var main = m.MainScan(p); var wb = m.WorkbenchScan(new Limits(8105.40m, 100, 0.5m, 0, 1m));
            var a = Assert.Single(main.Opportunities); var b = Assert.Single(wb.Deals);
            Assert.Equal(15, a.Quantity); Near(8105.40, a.TotalCost, "precision main cost"); Near(461.40075, a.NetProfit, "precision main net"); Assert.Equal("缺历史·不装货", a.Note); Assert.False(a.CanLoad(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            Same(b, 15, 8105.40, 461.40075, 461.40075 / 8105.40 * 100, 461.40075 / 60, 60, "precision workbench"); Assert.Equal("缺成交历史", b.Note);
            lines.Add(new("即时成交", "数值精度边界·少装一件：物品体积4，起点卖536.36×50、min_volume4；终点买573.99×100；现金8105.40，货舱100 m³，税0.5%，滑点0，运费1 ISK/m³，无历史", MainResult(main), WorkbenchResult(wb), "每件含运费 540.36，预算 8105.40，两端均成交 15 件。"));
        }
        return lines;
    }

    static string MainScanReason(TradeParams p, SyntheticMarket m) => ResultWithoutRows(m.MainScan(p));
    static string ResultWithoutRows(TradeScanResult result) => $"no opportunity; summary=[{result.SummaryText}]";

    internal static IReadOnlyList<ParityLine> ListingScenarios()
    {
        List<ParityLine> lines = [];
        var item = new SyntheticItem(2001, "合成挂单货", "Synthetic Listing", "测试", 1);
        SyntheticMarketCase Market(string name, long monthly, double average = 118, bool history = true) => new(name, [item],
            [new(3001, 2001, false, 90, 1000, 1)], [new(4001, 2001, false, 120, 1000, 1), new(4002, 2001, true, 110, 1000, 1)],
            history ? [new(2001, average, monthly)] : []);
        var economics = MainParams(100000, 1000, 1.5m, 1, 0, listing: true);

        using (var m = new SyntheticMarket(Market("挂单口径一致", 3000)))
        {
            var main = m.MainScan(economics); var wb = m.WorkbenchScan(new Limits(100000, 1000, 1.5m, 1, 0), listing: new ListingPlan(1, 30, 100));
            var a = Assert.Single(main.Opportunities); var b = Assert.Single(wb.Deals);
            Near(1000, a.Quantity, "listing aligned main qty"); Near(90900, a.TotalCost, "listing aligned cost"); Near(24930, a.NetProfit, "listing aligned net"); Near(100.0 * 24930 / 90900, a.RoiPercent, "listing aligned ROI"); Near(24.93, a.ProfitPerM3, "listing aligned density"); Near(1000, a.TotalVolume, "listing aligned space"); Near(100, a.DailyVolume!.Value, "listing daily"); Near(10, a.EstimatedDays!.Value, "listing days"); Assert.Equal("挂单估算", a.Note);
            Same(b, 1000, 90900, 24930, 100.0 * 24930 / 90900, 24.93, 1000, "listing aligned workbench");
            Near(100, (double)b.Daily!.Value, "wb daily"); Near(10, (double)b.SellDays!.Value, "wb days"); Assert.Equal("挂单估算", b.Note);
            lines.Add(new("挂单估算", "同口径正常盈利：起点卖90×1000；终点最低卖120×1000；月量3000、均价118；税1.5%，中介1%，滑点1%，现金100000，货舱1000，主程序MaxSellDays=0，工作台Days=30/Share=100", MainResult(main), WorkbenchResult(wb), "同口径一致：数量1000、成本90900、净利24930、预计天数10；两者均按终点最低卖价挂出而非卖给买单"));
        }

        using (var m = new SyntheticMarket(Market("默认参数差异", 3000)))
        {
            var main = m.MainScan(economics); var wb = m.WorkbenchScan(new Limits(100000, 1000, 1.5m, 1, 0), listing: new ListingPlan(1, 7, 10));
            var a = Assert.Single(main.Opportunities); var b = Assert.Single(wb.Deals);
            Near(1000, a.Quantity, "listing default main qty"); Near(10, a.EstimatedDays!.Value, "listing default main days"); Near(24930, a.NetProfit, "listing default main net");
            Same(b, 70, 6363, 1745.1, 100.0 * 1745.1 / 6363, 24.93, 70, "listing defaults wb"); Near(7, (double)b.SellDays!.Value, "listing default wb days"); Near(100, (double)b.Daily!.Value, "listing default wb daily");
            lines.Add(new("挂单估算", "默认容量差异：与上行同一合成市场、同费率和预算；主程序挂单MaxSellDays默认0，工作台默认Broker=1、Days=7、Share=10%", MainResult(main), WorkbenchResult(wb), "参数/算法口径差异，非数据源差异：主程序容量=floor(日均100×30)=3000，实际被卖单深度限到1000；工作台容量=floor(月量3000×7×10%/30)=70，预计7天。工作台需显式Days=30、Share=100才与主程序默认数量/天数对齐"));
        }

        using (var m = new SyntheticMarket(Market("挂单无历史", 0, 0, false)))
        {
            var main = m.MainScan(economics); var wb = m.WorkbenchScan(new Limits(100000, 1000, 1.5m, 1, 0), listing: new ListingPlan(1, 30, 100));
            Assert.Empty(main.Opportunities); Assert.Empty(wb.Deals);
            lines.Add(new("挂单估算", "缺历史：同一挂单报价与费用，无任何终点历史记录", ResultWithoutRows(main), WorkbenchResult(wb), "两边都不估算挂单；主程序统计=缺日均成交，工作台只显示达标0种/要求更新历史"));
        }

        using (var m = new SyntheticMarket(Market("薄历史29", 29)))
        {
            var main = m.MainScan(economics); var wb = m.WorkbenchScan(new Limits(100000, 1000, 1.5m, 1, 0), listing: new ListingPlan(1, 30, 100));
            Assert.Empty(main.Opportunities); Assert.Empty(wb.Deals);
            lines.Add(new("挂单估算", "历史深度不足：终点月成交量29、均价118，其余同上；主程序日均=29/30≈0.967<1，工作台月量29<30", ResultWithoutRows(main), WorkbenchResult(wb), "最低历史门槛实际同为月量30/日约1，两者均拒绝；主程序统计缺日均成交，工作台只报告达标数量"));
        }

        using (var m = new SyntheticMarket(Market("历史时效元数据", 3000)))
        {
            m.ExpireWorkbenchHistory(2001);
            var normal = m.MainScan(economics); var replay = m.MainScan(economics with { AllowStale = true });
            var wb = m.WorkbenchScan(new Limits(100000, 1000, 1.5m, 1, 0), replay: false, listing: new ListingPlan(1, 30, 100));
            var wbReplay = m.WorkbenchScan(new Limits(100000, 1000, 1.5m, 1, 0), replay: true, listing: new ListingPlan(1, 30, 100));
            var a = Assert.Single(normal.Opportunities); var b = Assert.Single(wbReplay.Deals); Assert.Empty(wb.Deals); Same(b, 1000, 90900, 24930, 100.0 * 24930 / 90900, 24.93, 1000, "expired listing replay"); Assert.Equal(a.Quantity, (int)b.Qty); Assert.Contains(a.Note, "挂单估算"); Assert.Contains(b.Note, "挂单估算");
            lines.Add(new("挂单估算", "过期成交历史：同一报价及月量3000，仅将工作台history_sync置为已过期/已抓取；主程序库仍是同一批历史行", $"主程序普通/AllowStale: {MainResult(normal)}；不阻断挂单", $"工作台正常: {WorkbenchResult(wb)}；历史回放: qty={b.Qty}, net={b.Net}, days={b.SellDays}", "历史时效治理差异：主程序不保存/校验历史抓取时效，仍可估算；工作台过期历史默认整项排除，只有勾选历史回放才纳入。工作台旧库无history_sync时会警告未核验，主程序无对应机制"));
        }
        return lines;
    }

    internal static IReadOnlyList<ParityLine> ManifestScenarios()
    {
        List<ParityLine> lines = [];
        // Three synthetic items, no fees/slip/freight, shared cash1000 and cargo20 m³.
        var a = new SyntheticItem(3001, "合成装货 A", "Synthetic A", "测试", 1);
        var b = new SyntheticItem(3002, "合成装货 B", "Synthetic B", "测试", 10);
        var c = new SyntheticItem(3003, "合成装货 C", "Synthetic C", "测试", 0.1m);
        var fixture = new SyntheticMarketCase("装货策略", [a, b, c],
            [new(5101, 3001, false, 10, 20, 1), new(5201, 3002, false, 100, 2, 1), new(5301, 3003, false, 1, 100, 1)],
            [new(6101, 3001, true, 310, 10, 1), new(6102, 3001, true, 310, 10, 1),
             new(6201, 3002, true, 4010, 1, 1), new(6202, 3002, true, 4010, 1, 1),
             new(6301, 3003, true, 5.5, 50, 1), new(6302, 3003, true, 5.5, 50, 1)],
            [new(3001, 310, 3000), new(3002, 4010, 9000), new(3003, 5.5, 1500)]);
        using var m = new SyntheticMarket(fixture);
        var p = MainParams(1000, 20, 0, 0, 0);
        var limits = new Limits(1000, 20, 0, 0, 0);
        var scan = m.MainScan(p);
        Assert.Equal(3, scan.Opportunities.Count);
        var wbIndependent = m.WorkbenchScan(limits);
        Assert.Equal(3, wbIndependent.Deals.Count);
        // Both independent lists must agree item-by-item before any shared-resource allocation.
        foreach (var o in scan.Opportunities)
        {
            var d = wbIndependent.Deals.Single(x => x.Item.Id == o.TypeId);
            Same(d, o.Quantity, o.TotalCost, o.NetProfit, o.RoiPercent, o.ProfitPerM3, o.TotalVolume, $"independent {o.TypeId}");
        }
        lines.Add(new("装货清单/多买", "单品机会独立计价（装货前）：A体积1、卖10×20买310×10×2；B体积10、卖100×2买4010×1×2；C体积0.1、卖1×100买5.5×50×2；现金1000、货舱20，税费滑点运费0，历史均价=买价、月量A3000/B9000/C1500", MainResult(scan), WorkbenchResult(wbIndependent), "单品独立撮合一致；B为目标买价4010、数量2，而不是只看首档或平均价"));

        var mainProfit = TradeEngine.BuildManifest(scan.Opportunities, p, ManifestStrategy.ProfitFirst);
        var wbProfit = m.WorkbenchScan(limits, strategy: 1);
        var mainDensity = TradeEngine.BuildManifest(scan.Opportunities, p, ManifestStrategy.CargoDensityFirst);
        var wbDensity = m.WorkbenchScan(limits, strategy: 2);
        Assert.Equal(mainProfit.Select(x => (x.TypeId, x.Quantity)), wbProfit.Deals.Select(x => (x.Item.Id, (int)x.Qty)));
        Assert.Equal(mainDensity.Select(x => (x.TypeId, x.Quantity)), wbDensity.Deals.Select(x => (x.Item.Id, (int)x.Qty)));
        lines.Add(new("装货清单/多买", "共享预算货舱装货·净利润优先：上一行三物品，主程序ProfitFirst vs 工作台策略1", ManifestResult(mainProfit), WorkbenchResult(wbProfit), "实际分配结果见两侧；两种实现都按单品净利降序、共享预算/货舱逐项重算，但排序与重报价的实现分离，需以输出为准"));
        lines.Add(new("装货清单/多买", "共享预算货舱装货·单位体积优先：上一行三物品，主程序CargoDensityFirst vs 工作台策略2", ManifestResult(mainDensity), WorkbenchResult(wbDensity), "实际分配结果见两侧；工作台净利优先/体积优先为整项重报价的贪心装货，主程序清单是另一步可选动作且只处理已通过阈值的候选"));

        var wbRoi = m.WorkbenchScan(limits, strategy: 3);
        var mainRoi = TradeEngine.BuildManifest(scan.Opportunities, p, ManifestStrategy.RoiFirst);
        Assert.Equal(wbRoi.Deals.Select(d => (d.Item.Id, (int)d.Qty)), mainRoi.Select(i => (i.TypeId, i.Quantity)));
        Assert.Equal(wbRoi.Deals.Sum(d => (double)d.Cost), mainRoi.Sum(i => i.TotalCost), 8);
        Assert.Equal(wbRoi.Deals.Sum(d => (double)d.Net), mainRoi.Sum(i => i.NetProfit), 8);
        lines.Add(new("装货清单/多买", "回报率优先装货：上一行三物品，主程序ManifestStrategy.RoiFirst vs 工作台策略3", ManifestResult(mainRoi), WorkbenchResult(wbRoi), "已对齐：两者按单品ROI降序、同ROI按物品ID，再共享预算/货舱整项重报价；输出与旧工作台策略3一致"));

        var wbSafe = m.WorkbenchScan(limits, strategy: 4);
        var mainSafe = TradeEngine.BuildManifest(scan.Opportunities, p, ManifestStrategy.SafeLiquidityFirst);
        lines.Add(new("装货清单/多买", "工作台独有·边际净利/m³装货：上一行三物品，工作台策略4（并非主程序稳健优先）", $"主程序无边际策略；其稳健优先输出: {ManifestResult(mainSafe)}", WorkbenchResult(wbSafe), "算法差异：工作台按下一档新增净利润/新增体积做优先队列重报价，UI明示不保证全局最优；主程序稳健优先按日均量及订单数筛选后共享资源装货，两者不可互相替代；本行情B单品同时占优，ROI/边际/稳健输出恰好相同，需下两组反例区分"));

        var x = new SyntheticItem(3101, "合成边际 X", "Synthetic Marginal X", "测试", 1);
        var y = new SyntheticItem(3102, "合成边际 Y", "Synthetic Marginal Y", "测试", 1);
        using (var marginalMarket = new SyntheticMarket(new SyntheticMarketCase("边际与密度反例", [x, y],
            [new(7101, 3101, false, 10, 1, 1), new(7102, 3101, false, 290, 20, 1), new(7201, 3102, false, 100, 10, 1)],
            [new(8101, 3101, true, 300, 11, 1), new(8201, 3102, true, 200, 10, 1)],
            [new(3101, 300, 3000), new(3102, 200, 3000)])))
        {
            var pm = MainParams(1000, 100, 0, 0, 0);
            var candidates = marginalMarket.MainScan(pm);
            var independent = marginalMarket.WorkbenchScan(limits);
            Assert.Equal(2, candidates.Opportunities.Count); Assert.Equal(2, independent.Deals.Count);
            var mx = candidates.Opportunities.Single(o => o.TypeId == 3101); var my = candidates.Opportunities.Single(o => o.TypeId == 3102);
            Near(4, mx.Quantity, "marginal X independent qty"); Near(880, mx.TotalCost, "marginal X independent cost"); Near(320, mx.NetProfit, "marginal X independent net"); Near(10, my.Quantity, "marginal Y independent qty"); Near(1000, my.NetProfit, "marginal Y independent net");
            var mainDensityMarg = TradeEngine.BuildManifest(candidates.Opportunities, pm, ManifestStrategy.CargoDensityFirst);
            var wbDensityMarg = marginalMarket.WorkbenchScan(limits, strategy: 2);
            var wbMarginal = marginalMarket.WorkbenchScan(limits, strategy: 4);
            var mainMarginal = TradeEngine.BuildManifest(candidates.Opportunities, pm, ManifestStrategy.MarginalDensityFirst);
            var mainSafeMarg = TradeEngine.BuildManifest(candidates.Opportunities, pm, ManifestStrategy.SafeLiquidityFirst);
            Assert.Equal([(3102, 10)], mainDensityMarg.Select(i => (i.TypeId, i.Quantity)));
            Assert.Equal([(3102, 10)], wbDensityMarg.Deals.Select(d => (d.Item.Id, (int)d.Qty)));
            var takenX = wbMarginal.Deals.Single(d => d.Item.Id == 3101); var takenY = wbMarginal.Deals.Single(d => d.Item.Id == 3102);
            Assert.Equal(1, takenX.Qty); Assert.Equal(10, takenX.Cost); Assert.Equal(290, takenX.Net); Assert.Equal(9, takenY.Qty); Assert.Equal(900, takenY.Cost); Assert.Equal(900, takenY.Net);
            Assert.Equal(910, wbMarginal.Deals.Sum(d => d.Cost)); Assert.Equal(1190, wbMarginal.Deals.Sum(d => d.Net));
            Assert.Equal(wbMarginal.Deals.Select(d => (d.Item.Id, (int)d.Qty)), mainMarginal.Select(i => (i.TypeId, i.Quantity)));
            Assert.Equal(910, mainMarginal.Sum(i => i.TotalCost), 8); Assert.Equal(1190, mainMarginal.Sum(i => i.NetProfit), 8);
            Assert.Empty(mainSafeMarg);
            lines.Add(new("装货清单/多买", "反例·边际优先 vs 整项密度贪心：X体积1，起点卖10×1再290×20，终点买300×11；Y体积1，起点卖100×10，终点买200×10；历史均价=买价、月量均3000；现金1000、货舱100 m³，税费滑点运费0", $"单品独立: {MainResult(candidates)}；主程序CargoDensityFirst: {ManifestResult(mainDensityMarg)}；MarginalDensityFirst: {ManifestResult(mainMarginal)}；SafeLiquidityFirst: {ManifestResult(mainSafeMarg)}（终点仅1张买单，稳健优先要求至少2张而全部跳过）", $"单品独立一致。策略2密度优先: {WorkbenchResult(wbDensityMarg)}；策略4边际: {WorkbenchResult(wbMarginal)}", "已对齐旧边际策略并保留策略差异：整项密度优先两边均只装Y10（成本1000、净利1000、10 m³）；主程序显式选择MarginalDensityFirst与旧工作台策略4均先装X1再追加Y9，总成本910、净利1190、10 m³。原因是逐档新增净利/m³：先拿X低价1件，再用剩余预算装Y9。默认利润优先未改，主程序稳健优先仍为独有；边际为显式可选策略，不宣称为全局最优"));
        }

        var r = new SyntheticItem(3105, "合成回报 R", "Synthetic Return R", "测试", 10);
        var densityItem = new SyntheticItem(3106, "合成密度 D", "Synthetic Density D", "测试", 1);
        using (var roiMarket = new SyntheticMarket(new SyntheticMarketCase("回报率优先反例", [r, densityItem],
            [new(7301, 3105, false, 100, 1, 1), new(7401, 3106, false, 100, 5, 1)],
            [new(8301, 3105, true, 200, 1, 1), new(8401, 3106, true, 130, 5, 1)],
            [new(3105, 200, 3000), new(3106, 130, 1500)])))
        {
            var pr = MainParams(550, 50, 0, 0, 0); var limitsR = new Limits(550, 50, 0, 0, 0);
            var scanR = roiMarket.MainScan(pr);
            Assert.Equal(2, scanR.Opportunities.Count);
            var mr = scanR.Opportunities.Single(o => o.TypeId == 3105); var md = scanR.Opportunities.Single(o => o.TypeId == 3106);
            Near(100, mr.NetProfit, "ROI R independent net"); Near(100, mr.RoiPercent, "ROI R independent ROI"); Near(10, mr.ProfitPerM3, "ROI R density"); Near(150, md.NetProfit, "ROI D independent net"); Near(30, md.RoiPercent, "ROI D independent ROI"); Near(30, md.ProfitPerM3, "ROI D density");
            var mainProfitR = TradeEngine.BuildManifest(scanR.Opportunities, pr, ManifestStrategy.ProfitFirst);
            var mainDensityR = TradeEngine.BuildManifest(scanR.Opportunities, pr, ManifestStrategy.CargoDensityFirst);
            var mainSafeR = TradeEngine.BuildManifest(scanR.Opportunities, pr, ManifestStrategy.SafeLiquidityFirst);
            var mainRoiR = TradeEngine.BuildManifest(scanR.Opportunities, pr, ManifestStrategy.RoiFirst);
            var wbProfitR = roiMarket.WorkbenchScan(limitsR, strategy: 1); var wbDensityR = roiMarket.WorkbenchScan(limitsR, strategy: 2); var wbRoiR = roiMarket.WorkbenchScan(limitsR, strategy: 3);
            Assert.Equal([(3106, 5)], mainProfitR.Select(i => (i.TypeId, i.Quantity))); Assert.Equal([(3106, 5)], mainDensityR.Select(i => (i.TypeId, i.Quantity)));
            Assert.Empty(mainSafeR);
            Assert.Equal(wbRoiR.Deals.Select(d => (d.Item.Id, (int)d.Qty)), mainRoiR.Select(i => (i.TypeId, i.Quantity)));
            Assert.Equal(500, mainRoiR.Sum(i => i.TotalCost), 8); Assert.Equal(220, mainRoiR.Sum(i => i.NetProfit), 8);
            Assert.Equal([(3106, 5)], wbProfitR.Deals.Select(d => (d.Item.Id, (int)d.Qty))); Assert.Equal([(3106, 5)], wbDensityR.Deals.Select(d => (d.Item.Id, (int)d.Qty)));
            Assert.Equal([(3105, 1), (3106, 4)], wbRoiR.Deals.Select(d => (d.Item.Id, (int)d.Qty)));
            Assert.Equal(500, wbRoiR.Deals.Sum(d => d.Cost)); Assert.Equal(220, wbRoiR.Deals.Sum(d => d.Net));
            lines.Add(new("装货清单/多买", "反例·回报率优先：R体积10，卖单100×1、买单200×1，历史均价200、月量3000；D体积1，卖单100×5、买单130×5，历史均价130、月量1500；现金550、货舱50 m³，税费滑点运费0", $"单品独立: R ROI=100%,净利100,密度10；D ROI=30%,净利150,密度30。ProfitFirst: {ManifestResult(mainProfitR)}；CargoDensityFirst: {ManifestResult(mainDensityR)}；SafeLiquidityFirst: {ManifestResult(mainSafeR)}（终点各仅1张买单，稳健优先要求至少2张而全部跳过）；主程序RoiFirst: {ManifestResult(mainRoiR)}", $"策略1净利优先: {WorkbenchResult(wbProfitR)}；策略2密度优先: {WorkbenchResult(wbDensityR)}；策略3 ROI优先: {WorkbenchResult(wbRoiR)}", "策略差异仍保留：利润优先与密度优先均只装D5，成本500、净利150；稳健优先因订单数不足为空。主程序RoiFirst与旧工作台策略3均先装R1（100成本/100净利/100%回报），再用余下450预算装D4，共成本500、净利220；默认策略未改，稳健优先仍是主程序独有，旧边际策略另见下一反例"));
        }
        return lines;
    }

    static string ManifestResult(IReadOnlyList<ManifestItem> rows) => rows.Count == 0 ? "empty manifest" :
        string.Join(" ; ", rows.Select(x => $"#{x.TypeId} qty={x.Quantity} cost={x.TotalCost:F4} net={x.NetProfit:F4} density={x.ProfitPerM3:F6} space={x.TotalVolume:F4}"));
    internal static IReadOnlyList<ParityLine> DepthScenarios()
    {
        List<ParityLine> lines = [];
        using var m = new SyntheticMarket(new SyntheticMarketCase("盘口深度", [new(4001, "合成深度", "Synthetic Depth", "测试", 1)],
            [new(7001, 4001, false, 2, 3, 5), new(7002, 4001, false, 2, 4, 6), new(7003, 4001, false, 3, 10, 1)], [], []));
        var main = m.MainDepth(4001);
        var wb = m.WorkbenchDepth(4001);
        var snapshot = m.MainDepthSnapshot(4001);
        var a = main[0]; var b = wb.Origin.Asks[0];
        Assert.Equal(MarketDepthStatus.Available, snapshot.Origin.Status);
        Assert.Equal(MarketDepthStatus.Available, snapshot.Destination.Status);
        Assert.Equal("", snapshot.Risk);
        Assert.Equal(wb.Origin.Asks.Count, snapshot.Origin.Asks.Count);
        Assert.Equal(wb.Origin.Bids.Count, snapshot.Origin.Bids.Count);
        Assert.Equal(wb.Destination.Asks.Count, snapshot.Destination.Asks.Count);
        Assert.Equal(wb.Destination.Bids.Count, snapshot.Destination.Bids.Count);
        foreach (var pair in wb.Origin.Asks.Zip(snapshot.Origin.Asks))
        {
            Assert.Equal((double)pair.First.Price, pair.Second.Price, 8);
            Assert.Equal(pair.First.Quantity, pair.Second.Quantity);
            Assert.Equal(pair.First.Cumulative, pair.Second.CumulativeQty);
            Assert.Equal(pair.First.Orders, pair.Second.OrderCount);
            Assert.Equal(pair.First.Minimum, pair.Second.MinVolume);
            Assert.Equal((double)pair.First.Amount, pair.Second.CumulativeValue, 8);
        }
        Assert.Null(snapshot.OutboundSpread); Assert.Null(snapshot.ReturnSpread);
        Assert.Equal(2, a.Price); Assert.Equal(7, a.Quantity); Assert.Equal(3, a.MinVolume); Assert.Equal(2, a.OrderCount); Assert.Equal(7, a.CumulativeQty); Near(14, a.CumulativeValue, "main depth cumulative value");
        Assert.Equal(2m, b.Price); Assert.Equal(7, b.Quantity); Assert.Equal(2, b.Orders); Assert.Equal(3, b.Minimum); Assert.Equal(7, b.Cumulative); Assert.Equal(14m, b.Amount);
        lines.Add(new("盘口深度（商品分析）", "同价位合并：起点吉他卖单(价2,qty3,min5)、(价2,qty4,min6)、(价3,qty10,min1)，终点仅有合成哨兵单边不参与该商品；无网络深度请求", $"首档价{a.Price}, 合并qty={a.Quantity}, min_volume={a.MinVolume}, 累计qty={a.CumulativeQty}, 累计额={a.CumulativeValue}", $"首档价{b.Price}, 合并qty={b.Quantity}, 订单数={b.Orders}, 最低起订={b.Minimum}, 累计qty={b.Cumulative}, 累计额={b.Amount}", "同档聚合已对齐：两侧均按价位合并数量、订单数与累计金额，最低有效起订取min(每单qty,min_volume)再取最小=3；单侧BuildOrderDepth与旧Level一致，四侧与按站时效由主程序ReadMarketDepth另行对照。本构造仅用于静态盘口展示，不能当作可成交利润"));
        return lines;
    }

    internal static string Markdown(IEnumerable<ParityLine> lines)
    {
        var text = new StringBuilder();
        text.AppendLine("| 领域 | 场景及固定输入 | 主程序实际输出 | 工作台实际输出 | 归类/结论 |");
        text.AppendLine("| --- | --- | --- | --- | --- |");
        foreach (var line in lines)
            text.AppendLine($"| {Clean(line.Area)} | {Clean(line.Scenario)} | {Clean(line.Main)} | {Clean(line.Workbench)} | {Clean(line.Finding)} |");
        return text.ToString();
    }

    internal static string Build()
    {
        var lines = InstantScenarios().Concat(ListingScenarios()).Concat(ManifestScenarios()).Concat(DepthScenarios()).ToArray();
        return "# 同一合成行情｜主程序 vs 独立工作台实跑记录\n\n" +
               $"生成时间（UTC）：{DateTime.UtcNow:O}。数据全部为临时目录内的合成订单/历史；未发起网络请求，未读取任何真实数据库。\n\n" +
               Markdown(lines) + $"\n共 {lines.Length} 条对照记录。\n";
    }
}

public sealed class TradeParityTests(ITestOutputHelper output)
{
    [Fact]
    public void PartialDepthPaysFreightTaxAndSlippageOnceInBothEngines()
    {
        using var market=new SyntheticMarket(new("tiered",[new(34,"Ore","Ore","G",2)],
            [new(1,34,false,110,2,1),new(2,34,false,100,3,1)],
            [new(3,34,true,140,2,1),new(4,34,true,150,4,1)],[]));
        var p=MainParams(10000,12,2,1,3) with {BrokerFeePercent=4};
        var row=Assert.Single(market.MainScan(p,"Ore").Opportunities);
        var wb=Assert.Single(market.WorkbenchScan(new Limits(10000,12,2,1,3)).Deals);
        // 6 wanted, only 5 available. 740 x .99 x .98 - (520 x 1.01 + 10 x 3).
        Assert.Equal(5,row.Quantity);
        Assert.Equal(104,row.AvgAsk);
        Assert.Equal(148,row.AvgBid);
        Assert.Equal(10,row.TotalVolume);
        Assert.Equal(555.2,row.TotalCost,6);
        Assert.Equal(162.748,row.NetProfit,6);
        Same(wb,5,555.2,162.748,162.748/555.2*100,16.2748,10,"partial");
        var haul=HaulEstimator.Estimate([new("A","Ore",34,"a",123,row.Quantity)],
            new Dictionary<int,decimal>{{34,2}},new(4,3,7,2));
        Assert.Equal(3,haul.TotalTrips);
        Assert.Equal(2,haul.TotalReturns);
        Assert.Equal(55,haul.TotalCost);
    }

    [Fact]
    public void Synthetic_market_instant_comparison()
    {
        var lines = TradeParityReport.InstantScenarios();
        foreach (var line in lines) output.WriteLine($"[{line.Area}] {line.Scenario}\n  主程序: {line.Main}\n  工作台: {line.Workbench}\n  结论: {line.Finding}");
        Assert.True(lines.Count >= 8);
    }

    [Fact]
    public void Synthetic_market_listing_comparison()
    {
        var lines = TradeParityReport.ListingScenarios();
        foreach (var line in lines) output.WriteLine($"[{line.Area}] {line.Scenario}\n  主程序: {line.Main}\n  工作台: {line.Workbench}\n  结论: {line.Finding}");
        Assert.True(lines.Count >= 5);
    }

    [Fact]
    public void Synthetic_market_manifest_and_depth_comparison()
    {
        var lines = TradeParityReport.ManifestScenarios().Concat(TradeParityReport.DepthScenarios()).ToArray();
        foreach (var line in lines) output.WriteLine($"[{line.Area}] {line.Scenario}\n  主程序: {line.Main}\n  工作台: {line.Workbench}\n  结论: {line.Finding}");
        Assert.True(lines.Length >= 6);
    }

    [Fact]
    public void Random_integer_order_books_have_same_instant_fill_economics_in_both_engines()
    {
        var random = new Random(0x34D7A11);
        int filled = 0, rejected = 0;
        for (int sample = 0; sample < 2000; sample++)
        {
            int volume = random.Next(1, 11);
            var limits = new Limits(random.Next(60, 2500), random.Next(1, 121), random.Next(0, 12), random.Next(0, 9), random.Next(0, 6));
            var mainParams = MainParams(limits.Cash, limits.Cargo, limits.Tax, limits.Slip, limits.Freight);
            var item = new Item(5000 + sample, "Synthetic fuzz", "Synthetic fuzz", "Test", volume);
            List<Order> asks = []; List<OrderLevel> mainAsks = [];
            int askPrice = random.Next(5, 60);
            for (int level = random.Next(1, 6); level > 0; level--)
            {
                int qty = random.Next(1, 31), minimum = random.Next(1, 16);
                asks.Add(new(askPrice, qty, minimum)); mainAsks.Add(new(askPrice, qty, minimum));
                askPrice += random.Next(1, 25);
            }
            List<Order> bids = []; List<OrderLevel> mainBids = [];
            int bidPrice = random.Next(20, 260);
            for (int level = random.Next(1, 6); level > 0; level--)
            {
                int qty = random.Next(1, 31), minimum = random.Next(1, 16);
                bids.Add(new(bidPrice, qty, minimum)); mainBids.Add(new(bidPrice, qty, minimum));
                bidPrice -= random.Next(1, 25);
            }
            var left = Trade.Match(item, asks, bids, limits, 0);
            var right = TradeEngine.Match(mainAsks, mainBids, volume, mainParams);
            Assert.True((left is null) == (right is null), $"sample {sample}: one engine matched and the other rejected. asks=[{string.Join(",", asks)}], bids=[{string.Join(",", bids)}], limits={limits}");
            if (left is null) { rejected++; continue; }
            filled++;
            Assert.Equal(left.Qty, right!.Quantity);
            Assert.Equal((long)right.Quantity, left.Qty);
            Same(left, right.Quantity, right.TotalCost, right.NetProfit, right.RoiPercent, right.ProfitPerM3, right.TotalVolume, $"sample {sample}");
            Near(right.AvgAsk, (double)left.Ask, $"sample {sample} avg ask");
            Near(right.AvgBid, (double)left.Bid, $"sample {sample} avg bid");
            Assert.True(right.TotalCost <= (double)limits.Cash + 1e-6, $"sample {sample} cash limit");
            Assert.True(right.TotalVolume <= (double)limits.Cargo + 1e-6, $"sample {sample} cargo limit");
            Assert.True(right.NetProfit > 0, $"sample {sample} positive net");
        }
        Assert.True(filled > 500 && rejected > 500, $"fixture should cover both fills and rejections: filled={filled}, rejected={rejected}");
        output.WriteLine($"integer differential: samples=2000 filled={filled} rejected={rejected} mismatches=0");
    }

    [Fact]
    public void Currency_boundary_matches_workbench_for_all_decimal_samples()
    {
        decimal[] sizes = [0.1m, 0.5m, 1m, 1.5m, 2m, 2.5m, 3m, 4m, 5m, 8m, 10m, 20m, 50m, 100m];
        decimal[] taxes = [0.5m, 1m, 1.5m, 2m, 2.5m, 3m, 4.5m, 5m, 7m];
        decimal[] slips = [0m, 0.25m, 0.5m, 0.75m, 1m, 1.5m, 2m, 2.5m, 3m, 4m];
        decimal[] freights = [0m, 0.25m, 0.5m, 1m, 1.25m, 2m, 2.5m, 3m, 5m];
        var random = new Random(0xDEC134);
        int mismatches = 0, filled = 0, rejected = 0, mainUnderfilled = 0, mainOverfilled = 0, sameQuantityValueDiff = 0;
        List<string> examples = [];
        for (int sample = 0; sample < 30000; sample++)
        {
            decimal size = sizes[random.Next(sizes.Length)], tax = taxes[random.Next(taxes.Length)], slip = slips[random.Next(slips.Length)], freight = freights[random.Next(freights.Length)];
            decimal askPrice = random.Next(1, 2000000) / 100m;
            int wanted = random.Next(1, 21), askQty = random.Next(wanted + 1, wanted + 81), min = random.Next(1, 8);
            decimal unit = askPrice * (1 + slip / 100) + size * freight;
            decimal cash = decimal.Round(unit * wanted, 2, MidpointRounding.AwayFromZero);
            decimal bidPrice = askPrice + random.Next(500, 5000) / 100m;
            var limits = new Limits(cash, 100000m, tax, slip, freight);
            var p = MainParams(cash, 100000m, tax, slip, freight);
            var item = new Item(5200 + sample, "Synthetic decimal fuzz", "Synthetic decimal fuzz", "Test", size);
            var left = Trade.Match(item, [new(askPrice, askQty, min)], [new(bidPrice, 100, 1)], limits, 0);
            var right = TradeEngine.Match([new OrderLevel((double)askPrice, askQty, min)], [new OrderLevel((double)bidPrice, 100, 1)], (double)size, p);
            if (left is null && right is null) { rejected++; continue; }
            bool differs = left is null || right is null || left.Qty != right.Quantity;
            if (left is not null && right is not null && !differs)
            {
                filled++;
                differs = Math.Abs((double)left.Cost - right.TotalCost) > 1e-6 || Math.Abs((double)left.Net - right.NetProfit) > 1e-6;
            }
            if (differs)
            {
                mismatches++;
                if (left is not null && (right is null || left.Qty > right.Quantity)) mainUnderfilled++;
                else if (right is not null && (left is null || right.Quantity > left.Qty)) mainOverfilled++;
                else sameQuantityValueDiff++;
                if (examples.Count < 8) examples.Add($"sample={sample} size={size} ask={askPrice} bid={bidPrice} qty={askQty} min={min} wanted={wanted} cash={cash} tax={tax} slip={slip} freight={freight} wb={(left is null ? "null" : $"qty={left.Qty} cost={left.Cost} net={left.Net}")} main={(right is null ? "null" : $"qty={right.Quantity} cost={right.TotalCost:R} net={right.NetProfit:R}")}");
            }
        }
        output.WriteLine($"decimal differential: samples=30000 filled={filled} rejected={rejected} mismatches={mismatches} mainUnderfilled={mainUnderfilled} mainOverfilled={mainOverfilled} sameQuantityValueDiff={sameQuantityValueDiff}");
        foreach (var example in examples) output.WriteLine(example);
        Assert.Equal(0, mismatches);
        Assert.Equal(601, filled);
        Assert.Equal(29399, rejected);
        Assert.Equal(0, mainUnderfilled);
        Assert.Equal(0, mainOverfilled);
        Assert.Equal(0, sameQuantityValueDiff);
        Assert.Empty(examples);
    }

    [Fact]
    public void Synthetic_market_full_comparison_report()
    {
        string report = TradeParityReport.Build();
        string? target = Environment.GetEnvironmentVariable("EVE_TRADE_PARITY_REPORT");
        if (!string.IsNullOrWhiteSpace(target)) File.WriteAllText(target, report, new UTF8Encoding(false));
        output.WriteLine(report);
        Assert.Contains("共 ", report);
        Assert.Contains("挂单估算", report);
        Assert.Contains("装货清单/多买", report);
    }
}
