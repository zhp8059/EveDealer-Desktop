using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

public enum AnalysisMode
{
    Price,
    Trade,
    Haul,
    Manufacture,
    Reprocess
}

public sealed record CategoryOption(int? CategoryId, string Name, int Count)
{
    public override string ToString() => CategoryId.HasValue ? $"{Name} ({Count})" : Name;
}

public sealed record ProductAnalysisQuery
{
    public AnalysisMode Mode { get; init; } = AnalysisMode.Price;
    public int SourceRegionId { get; init; } = 10000002;
    public int TargetRegionId { get; init; } = 10000043;
    public double SalesTaxPercent { get; init; } = 1.5;
    public double BrokerFeePercent { get; init; } = 1.0;
    public int Me { get; init; } = 10;
    public int Te { get; init; } = 20;
    public double ReprocessYieldPercent { get; init; } = 50.0;
    public RefiningRates? Refining { get; init; }
    public string MaterialPriceMode { get; init; } = "sell";
    public string Search { get; init; } = "";
    public int? CategoryId { get; init; }
    public double MinVolume { get; init; } = 0;
    public double MinPrice { get; init; } = 0;
    public double MaxPrice { get; init; } = 0;
    public int Limit { get; init; } = 300;
    public bool OnlyWithData { get; init; } = true;
    public bool ExcludeBlueprintsAndSkills { get; init; } = true;
}

public sealed record ProductAnalysisRow(
    int TypeId,
    string Name,
    string CategoryName,
    double Sell,
    double Buy,
    double Adjusted,
    double Average,
    double SpreadPercent,
    double Volume,
    int? ActiveDays,
    string Method,
    double SourcePrice,
    double DestPrice,
    double Profit,
    double MarginPercent,
    double IdealDailyProfit,
    double UnitCost = 0,
    double UnitPrice = 0,
    string TimeText = "-",
    double ReprocessValue = 0,
    double ReprocessNetValue = 0,
    double DirectProfit = 0,
    double BuyOrderProfit = 0,
    double BuyOrderMarginPercent = 0)
{
    public string SellText => ProductAnalysisService.FormatCompact(Sell);
    public string BuyText => ProductAnalysisService.FormatCompact(Buy);
    public string AdjustedText => ProductAnalysisService.FormatCompact(Adjusted);
    public string AverageText => ProductAnalysisService.FormatCompact(Average);
    public string SpreadText => $"{SpreadPercent:F2}%";
    public string VolumeText => ProductAnalysisService.FormatCompact(Volume);
    public string ActiveDaysText => ActiveDays.HasValue ? ActiveDays.Value.ToString("N0") : "-";
    public string SourcePriceText => ProductAnalysisService.FormatCompact(SourcePrice);
    public string DestPriceText => ProductAnalysisService.FormatCompact(DestPrice);
    public string ProfitText => ProductAnalysisService.FormatCompact(Profit);
    public string MarginText => $"{MarginPercent:F2}%";
    public string IdealDailyProfitText => ProductAnalysisService.FormatCompact(IdealDailyProfit);
    public string UnitCostText => ProductAnalysisService.FormatCompact(UnitCost);
    public string UnitPriceText => ProductAnalysisService.FormatCompact(UnitPrice);
    public string ReprocessValueText => ProductAnalysisService.FormatCompact(ReprocessValue);
    public string ReprocessNetValueText => ProductAnalysisService.FormatCompact(ReprocessNetValue);
    public string DirectProfitText => ProductAnalysisService.FormatCompact(DirectProfit);
    public string BuyOrderProfitText => ProductAnalysisService.FormatCompact(BuyOrderProfit);
    public string BuyOrderMarginText => $"{BuyOrderMarginPercent:F2}%";
}

public sealed record ProductAnalysisResult(
    IReadOnlyList<ProductAnalysisRow> Rows,
    string StatusText);

public sealed class ProductAnalysisService
{
    private readonly DealerDb _db;

    public ProductAnalysisService(DealerDb db) => _db = db;

    public static string FormatCompact(double value)
    {
        if (!double.IsFinite(value)) return "-";
        var abs = Math.Abs(value);
        if (abs >= 1_0000_0000.0) return $"{value / 1_0000_0000.0:F2} 亿";
        if (abs >= 1_0000.0) return $"{value / 1_0000.0:F2} 万";
        return $"{value:F2}";
    }

    public static string FormatDuration(double seconds)
    {
        if (seconds <= 0 || !double.IsFinite(seconds)) return "-";
        var ts = TimeSpan.FromSeconds(seconds);
        if (ts.TotalDays >= 1) return $"{(int)ts.TotalDays}天{ts.Hours}时";
        if (ts.TotalHours >= 1) return $"{ts.Hours}时{ts.Minutes}分";
        return $"{Math.Max(1, (int)Math.Round(ts.TotalMinutes))}分";
    }

    public IReadOnlyList<CategoryOption> GetCategoryOptions()
    {
        var list = new List<CategoryOption> { new(null, "全部分类", 0) };
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT g.category_id,
                   COALESCE(c.name_zh, c.name_en, '分类 ' || g.category_id) AS cname,
                   COUNT(t.type_id) AS cnt
            FROM sde_types t
            JOIN sde_groups g ON g.group_id = t.group_id
            LEFT JOIN sde_categories c ON c.category_id = g.category_id
            WHERE t.published = 1 AND t.market_group_id IS NOT NULL
            GROUP BY g.category_id, cname
            ORDER BY cname;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new CategoryOption(r.GetInt32(0), r.GetString(1), r.GetInt32(2)));
        return list;
    }

    public ProductAnalysisResult Analyze(ProductAnalysisQuery q)
    {
        var tax = Math.Clamp(q.SalesTaxPercent / 100.0, 0, 0.99);
        var broker = Math.Clamp(q.BrokerFeePercent / 100.0, 0, 0.99);
        var limit = Math.Clamp(q.Limit <= 0 ? 300 : q.Limit, 1, 2000);

        var candidates = LoadCandidates(q, limit * 4);
        if (candidates.Count == 0)
            return new ProductAnalysisResult([], "未找到符合条件的物品（请先在「设置」导入 SDE）。");

        var srcQuotes = LoadHubQuotes(q.SourceRegionId);
        var dstQuotes = q.Mode == AnalysisMode.Haul ? LoadHubQuotes(q.TargetRegionId) : srcQuotes;
        var histStats = Load30DayHistory(q.Mode == AnalysisMode.Haul ? q.TargetRegionId : q.SourceRegionId);
        var customPrices = LoadCustomPricesSafe();
        var refPrices = LoadRefPrices();

        if (q.Mode == AnalysisMode.Manufacture)
            return AnalyzeManufacture(q, candidates, srcQuotes, refPrices, customPrices, histStats, tax, broker, limit);

        if (q.Mode == AnalysisMode.Reprocess)
            return AnalyzeReprocess(q, candidates, srcQuotes, refPrices, customPrices, histStats, tax, broker, limit);

        var rows = new List<ProductAnalysisRow>();
        foreach (var c in candidates)
        {
            srcQuotes.TryGetValue(c.TypeId, out var sq);
            dstQuotes.TryGetValue(c.TypeId, out var dq);
            histStats.TryGetValue(c.TypeId, out var hs);
            customPrices.TryGetValue(c.TypeId, out var customPrice);

            var sell = customPrice > 0 ? customPrice : sq.MinSell;
            var buy = sq.MaxBuy;
            var vol = hs.HasData ? hs.AvgDailyVolume : sq.SellVolume;
            int? activeDays = hs.HasData ? hs.ActiveDays : null;

            var refPrice = sell > 0 ? sell : (c.Average > 0 ? c.Average : c.Adjusted);
            if (q.OnlyWithData && sell <= 0 && buy <= 0 && c.Average <= 0 && c.Adjusted <= 0)
                continue;
            if (q.MinVolume > 0 && vol < q.MinVolume)
                continue;
            if (q.MinPrice > 0 && refPrice < q.MinPrice)
                continue;
            if (q.MaxPrice > 0 && refPrice > q.MaxPrice)
                continue;

            var spreadPct = (sell > 0 && buy > 0) ? (sell - buy) / sell * 100.0 : 0.0;

            if (q.Mode == AnalysisMode.Price)
            {
                rows.Add(new ProductAnalysisRow(
                    c.TypeId, c.Name, c.CategoryName,
                    sell, buy, c.Adjusted, c.Average, spreadPct, vol, activeDays,
                    "", 0, 0, 0, 0, 0));
            }
            else if (q.Mode == AnalysisMode.Trade)
            {
                if (buy <= 0 || sell <= 0) continue;
                var buyCost = buy * (1.0 + broker);
                var sellNet = sell * (1.0 - tax - broker);
                var profit = sellNet - buyCost;
                var margin = buyCost > 0 ? profit / buyCost * 100.0 : 0;
                var ideal = profit * vol;
                rows.Add(new ProductAnalysisRow(
                    c.TypeId, c.Name, c.CategoryName,
                    sell, buy, c.Adjusted, c.Average, spreadPct, vol, activeDays,
                    "站内倒卖", buy, sell, profit, margin, ideal));
            }
            else if (q.Mode == AnalysisMode.Haul)
            {
                var srcSell = customPrice > 0 ? customPrice : sq.MinSell;
                var dstBuy = dq.MaxBuy;
                var dstSell = dq.MinSell;
                if (srcSell <= 0 || (dstBuy <= 0 && dstSell <= 0)) continue;

                var pInstant = dstBuy > 0 ? dstBuy * (1.0 - tax) - srcSell : double.NegativeInfinity;
                var pList = dstSell > 0 ? dstSell * (1.0 - tax - broker) - srcSell : double.NegativeInfinity;
                var useInstant = pInstant >= pList;
                var destPrice = useInstant ? dstBuy : dstSell;
                var profit = useInstant ? pInstant : pList;
                var margin = srcSell > 0 ? profit / srcSell * 100.0 : 0;
                var ideal = profit * vol;

                rows.Add(new ProductAnalysisRow(
                    c.TypeId, c.Name, c.CategoryName,
                    sell, buy, c.Adjusted, c.Average, spreadPct, vol, activeDays,
                    useInstant ? "直卖买单" : "挂卖单", srcSell, destPrice, profit, margin, ideal));
            }

            if (rows.Count >= limit) break;
        }

        if (q.Mode is AnalysisMode.Trade or AnalysisMode.Haul)
            rows.Sort((a, b) => b.IdealDailyProfit.CompareTo(a.IdealDailyProfit));

        return new ProductAnalysisResult(rows, $"商品分析完成：{rows.Count:N0} 个结果");
    }

    private ProductAnalysisResult AnalyzeManufacture(
        ProductAnalysisQuery q,
        List<CandidateRow> candidates,
        Dictionary<int, HubQuote> srcQuotes,
        Dictionary<int, (double Adjusted, double Average)> refPrices,
        Dictionary<int, double> customPrices,
        Dictionary<int, HistStat> histStats,
        double tax,
        double broker,
        int limit)
    {
        if (!TableExists("sde_blueprint_activities"))
            return new ProductAnalysisResult([], "本地尚未导入 SDE 蓝图配方，请先到「设置」重新导入 SDE。");

        var candidateSet = candidates.Select(c => c.TypeId).ToHashSet();
        var recipes = LoadManufacturingRecipes();
        var meFactor = Math.Max(0.0, 1.0 - Math.Clamp(q.Me, 0, 10) / 100.0);
        var teFactor = Math.Max(0.0, 1.0 - Math.Clamp(q.Te, 0, 20) / 100.0);

        var rows = new List<ProductAnalysisRow>();
        foreach (var c in candidates)
        {
            if (!candidateSet.Contains(c.TypeId) || !recipes.TryGetValue(c.TypeId, out var recipe))
                continue;

            var matCost = 0.0;
            var missingMat = false;
            foreach (var (mid, baseQty) in recipe.Materials)
            {
                var req = Math.Max(1L, (long)Math.Ceiling(baseQty * meFactor - 1e-9));
                var unitPrice = PickPrice(mid, q.MaterialPriceMode, srcQuotes, refPrices, customPrices);
                if (unitPrice <= 0)
                {
                    missingMat = true;
                    break;
                }
                matCost += unitPrice * req;
            }
            if (missingMat || recipe.OutputQty <= 0) continue;

            var unitCost = matCost / recipe.OutputQty;
            srcQuotes.TryGetValue(c.TypeId, out var sq);
            histStats.TryGetValue(c.TypeId, out var hs);
            var unitPriceOut = PickPrice(c.TypeId, "sell", srcQuotes, refPrices, customPrices);
            if (q.OnlyWithData && unitPriceOut <= 0) continue;
            if (q.MinPrice > 0 && unitPriceOut < q.MinPrice) continue;
            if (q.MaxPrice > 0 && unitPriceOut > q.MaxPrice) continue;

            var vol = hs.HasData ? hs.AvgDailyVolume : sq.SellVolume;
            if (q.MinVolume > 0 && vol < q.MinVolume) continue;

            var netSell = unitPriceOut * (1.0 - tax - broker);
            var profit = netSell - unitCost;
            var margin = unitCost > 0 ? profit / unitCost * 100.0 : 0;
            var ideal = profit * vol;
            var timeText = FormatDuration(recipe.TimeSeconds * teFactor / Math.Max(1, recipe.OutputQty));

            rows.Add(new ProductAnalysisRow(
                c.TypeId, c.Name, c.CategoryName,
                sq.MinSell, sq.MaxBuy, c.Adjusted, c.Average,
                (sq.MinSell > 0 && sq.MaxBuy > 0) ? (sq.MinSell - sq.MaxBuy) / sq.MinSell * 100.0 : 0,
                vol, hs.HasData ? hs.ActiveDays : null,
                "制造", unitCost, unitPriceOut, profit, margin, ideal,
                UnitCost: unitCost, UnitPrice: unitPriceOut, TimeText: timeText));

            if (rows.Count >= limit * 2) break;
        }

        rows.Sort((a, b) => b.IdealDailyProfit.CompareTo(a.IdealDailyProfit));
        if (rows.Count > limit) rows = rows.Take(limit).ToList();
        return new ProductAnalysisResult(rows, $"制造分析完成：{rows.Count:N0} 个结果（ME {q.Me} / TE {q.Te}）");
    }

    private ProductAnalysisResult AnalyzeReprocess(
        ProductAnalysisQuery q,
        List<CandidateRow> candidates,
        Dictionary<int, HubQuote> srcQuotes,
        Dictionary<int, (double Adjusted, double Average)> refPrices,
        Dictionary<int, double> customPrices,
        Dictionary<int, HistStat> histStats,
        double tax,
        double broker,
        int limit)
    {
        if (!TableExists("sde_type_materials"))
            return new ProductAnalysisResult([], "本地尚未导入 SDE 精炼配方，请先到「设置」重新导入 SDE。");

        var typeMats = LoadTypeMaterials();
        var manual = (decimal)Math.Clamp(q.ReprocessYieldPercent, 1.0, 100.0);
        var rates = q.Refining ?? new RefiningRates(manual, manual, manual);
        var rows = new List<ProductAnalysisRow>();

        foreach (var c in candidates)
        {
            if (!typeMats.TryGetValue(c.TypeId, out var mats) || mats.Count == 0)
                continue;

            var portion = Math.Max(1, c.PortionSize);
            var gross = 0.0;
            foreach (var (mid, qty) in mats)
            {
                var outQty = RefiningRates.Output(qty, c.IsGas?100:1, c.IsGas?rates.Gas:c.IsOre ? rates.Ore : rates.Scrap);
                if (outQty <= 0) continue;
                var mp = PickPrice(mid, q.MaterialPriceMode, srcQuotes, refPrices, customPrices);
                gross += outQty * mp;
            }
            if (gross <= 0) continue;

            var grossPerUnit = gross / portion / (c.IsGas?100:1);
            var netPerUnit = grossPerUnit * (1.0 - tax - broker);

            srcQuotes.TryGetValue(c.TypeId, out var sq);
            histStats.TryGetValue(c.TypeId, out var hs);
            var vol = hs.HasData ? hs.AvgDailyVolume : sq.SellVolume;
            if (q.MinVolume > 0 && vol < q.MinVolume) continue;

            var sell = sq.MinSell > 0 ? sq.MinSell : PickPrice(c.TypeId, "sell", srcQuotes, refPrices, customPrices);
            var buy = sq.MaxBuy;
            if (q.OnlyWithData && sell <= 0 && buy <= 0) continue;
            if (q.MinPrice > 0 && sell < q.MinPrice) continue;
            if (q.MaxPrice > 0 && sell > q.MaxPrice) continue;

            var directProfit = sell > 0 ? netPerUnit - sell : 0;
            var buyCost = buy > 0 ? buy * (1.0 + broker) : 0;
            var buyOrderProfit = buyCost > 0 ? netPerUnit - buyCost : 0;
            var buyOrderMargin = buyCost > 0 ? buyOrderProfit / buyCost * 100.0 : 0;
            var ideal = buyOrderProfit * vol;

            rows.Add(new ProductAnalysisRow(
                c.TypeId, c.Name, c.CategoryName,
                sell, buy, c.Adjusted, c.Average,
                (sell > 0 && buy > 0) ? (sell - buy) / sell * 100.0 : 0,
                vol, hs.HasData ? hs.ActiveDays : null,
                "再生", buy, netPerUnit, buyOrderProfit, buyOrderMargin, ideal,
                ReprocessValue: grossPerUnit, ReprocessNetValue: netPerUnit,
                DirectProfit: directProfit, BuyOrderProfit: buyOrderProfit, BuyOrderMarginPercent: buyOrderMargin));

            if (rows.Count >= limit * 2) break;
        }

        rows.Sort((a, b) => b.IdealDailyProfit.CompareTo(a.IdealDailyProfit));
        if (rows.Count > limit) rows = rows.Take(limit).ToList();
        return new ProductAnalysisResult(rows, $"再生分析完成：{rows.Count:N0} 个结果（气体按 100 份折算 {rates.Gas:F2}% · 矿石 {rates.Ore:F2}% · 装备 {rates.Scrap:F2}%）");
    }

    private static double PickPrice(
        int typeId,
        string mode,
        Dictionary<int, HubQuote> quotes,
        Dictionary<int, (double Adjusted, double Average)> refPrices,
        Dictionary<int, double> customPrices)
    {
        if (customPrices.TryGetValue(typeId, out var cp) && cp > 0) return cp;
        quotes.TryGetValue(typeId, out var q);
        refPrices.TryGetValue(typeId, out var rp);

        return mode switch
        {
            "buy" => q.MaxBuy > 0 ? q.MaxBuy : (rp.Average > 0 ? rp.Average : rp.Adjusted),
            "average" => rp.Average > 0 ? rp.Average : (q.MinSell > 0 ? q.MinSell : rp.Adjusted),
            "adjusted" => rp.Adjusted > 0 ? rp.Adjusted : (rp.Average > 0 ? rp.Average : q.MinSell),
            _ => q.MinSell > 0 ? q.MinSell : (rp.Average > 0 ? rp.Average : rp.Adjusted)
        };
    }

    private sealed record CandidateRow(int TypeId, string Name, string CategoryName, double Adjusted, double Average, int PortionSize, bool IsOre, bool IsGas);
    private sealed class MfgRecipe
    {
        public int TimeSeconds { get; set; }
        public int OutputQty { get; set; } = 1;
        public List<(int MaterialId, int Qty)> Materials { get; } = [];
    }

    private bool TableExists(string tableName)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$n;";
        cmd.Parameters.AddWithValue("$n", tableName);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    private Dictionary<int, MfgRecipe> LoadManufacturingRecipes()
    {
        var map = new Dictionary<int, MfgRecipe>();
        using var conn = _db.OpenConnection();
        var bpToProd = new Dictionary<int, (int ProductId, int Qty, int Time)>();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT p.blueprint_type_id, p.product_type_id, p.quantity, a.time_seconds
                FROM sde_activity_products p
                JOIN sde_blueprint_activities a
                  ON a.blueprint_type_id = p.blueprint_type_id AND a.activity = p.activity
                WHERE p.activity = 'manufacturing';
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var bp = r.GetInt32(0);
                var prod = r.GetInt32(1);
                var qty = r.GetInt32(2);
                var t = r.GetInt32(3);
                bpToProd[bp] = (prod, Math.Max(1, qty), t);
                if (!map.ContainsKey(prod))
                    map[prod] = new MfgRecipe { OutputQty = Math.Max(1, qty), TimeSeconds = t };
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT blueprint_type_id, material_type_id, quantity FROM sde_activity_materials WHERE activity = 'manufacturing';";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (bpToProd.TryGetValue(r.GetInt32(0), out var info) && map.TryGetValue(info.ProductId, out var rec))
                    rec.Materials.Add((r.GetInt32(1), r.GetInt32(2)));
            }
        }
        return map;
    }

    private Dictionary<int, List<(int MaterialId, int Qty)>> LoadTypeMaterials()
    {
        var map = new Dictionary<int, List<(int, int)>>();
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT type_id, material_type_id, quantity FROM sde_type_materials;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var tid = r.GetInt32(0);
            if (!map.TryGetValue(tid, out var list))
            {
                list = [];
                map[tid] = list;
            }
            list.Add((r.GetInt32(1), r.GetInt32(2)));
        }
        return map;
    }

    private Dictionary<int, (double Adjusted, double Average)> LoadRefPrices()
    {
        var map = new Dictionary<int, (double, double)>();
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT type_id, COALESCE(adjusted_price, 0), COALESCE(average_price, 0) FROM market_prices;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            map[r.GetInt32(0)] = (r.GetDouble(1), r.GetDouble(2));
        return map;
    }

    private Dictionary<int, double> LoadCustomPricesSafe()
    {
        var map = new Dictionary<int, double>();
        if (!TableExists("custom_prices")) return map;
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT type_id, price FROM custom_prices WHERE price > 0;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetInt32(0)] = r.GetDouble(1);
        return map;
    }

    private List<CandidateRow> LoadCandidates(ProductAnalysisQuery q, int maxRows)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = """
            SELECT t.type_id,
                   COALESCE(NULLIF(t.name_zh, ''), NULLIF(t.name_en, ''), 'Type #' || t.type_id) AS tname,
                   COALESCE(c.name_zh, c.name_en, g.name_zh, g.name_en, '-') AS cname,
                   COALESCE(p.adjusted_price, 0),
                   COALESCE(p.average_price, 0),
                   COALESCE(t.portion_size, 1), COALESCE(g.category_id, 0) = 25, t.group_id=4168
            FROM sde_types t
            LEFT JOIN sde_groups g ON g.group_id = t.group_id
            LEFT JOIN sde_categories c ON c.category_id = g.category_id
            LEFT JOIN market_prices p ON p.type_id = t.type_id
            WHERE t.published = 1 AND t.market_group_id IS NOT NULL
            """;

        if (q.CategoryId.HasValue)
        {
            sql += " AND g.category_id = $cat";
            cmd.Parameters.AddWithValue("$cat", q.CategoryId.Value);
        }
        if (q.ExcludeBlueprintsAndSkills)
        {
            sql += " AND COALESCE(g.category_id, 0) NOT IN (9, 16)";
        }
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            sql += " AND (t.name_zh LIKE $like OR t.name_en LIKE $like)";
            cmd.Parameters.AddWithValue("$like", $"%{q.Search.Trim()}%");
        }

        sql += " ORDER BY tname LIMIT $lim;";
        cmd.Parameters.AddWithValue("$lim", maxRows);
        cmd.CommandText = sql;

        using var r = cmd.ExecuteReader();
        var list = new List<CandidateRow>();
        while (r.Read())
            list.Add(new CandidateRow(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetDouble(3), r.GetDouble(4), r.GetInt32(5), r.GetBoolean(6),r.GetBoolean(7)));
        return list;
    }

    private readonly record struct HubQuote(double MaxBuy, double MinSell, double SellVolume);

    private Dictionary<int, HubQuote> LoadHubQuotes(int regionId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT type_id,
                   COALESCE(MAX(CASE WHEN is_buy = 1 THEN price END), 0),
                   COALESCE(MIN(CASE WHEN is_buy = 0 THEN price END), 0),
                   COALESCE(SUM(CASE WHEN is_buy = 0 THEN qty ELSE 0 END), 0)
            FROM hub_orders
            WHERE region_id = $reg
            GROUP BY type_id;
            """;
        cmd.Parameters.AddWithValue("$reg", regionId);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, HubQuote>();
        while (r.Read())
            map[r.GetInt32(0)] = new HubQuote(r.GetDouble(1), r.GetDouble(2), r.GetDouble(3));
        return map;
    }

    private readonly record struct HistStat(bool HasData, double AvgDailyVolume, int ActiveDays);

    private Dictionary<int, HistStat> Load30DayHistory(int regionId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT type_id,
                   COUNT(*) AS days,
                   SUM(volume) AS total_vol,
                   SUM(CASE WHEN volume > 0 THEN 1 ELSE 0 END) AS active_days
            FROM market_history
            WHERE region_id = $reg
              AND date >= date('now', '-30 days')
            GROUP BY type_id;
            """;
        cmd.Parameters.AddWithValue("$reg", regionId);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, HistStat>();
        while (r.Read())
        {
            var days = Math.Max(1, r.GetInt32(1));
            map[r.GetInt32(0)] = new HistStat(true, r.GetDouble(2) / days, r.GetInt32(3));
        }
        return map;
    }
}
