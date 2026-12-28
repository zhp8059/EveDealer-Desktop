using EveDealer.Core.Models;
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
    public double SalesTaxPercent { get; init; } = 7.5;
    public double BrokerFeePercent { get; init; } = 3.0;
    public int Me { get; init; }
    public double InstallationPercent {get;init;}=9.25;
    public bool IndexReliable {get;init;}
    public string IndexSource {get;init;}="示例指数 5%";
    public int Te { get; init; }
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
    double BuyOrderMarginPercent = 0,
    int? MatchedQuantity = null,
    double? MatchedProfit = null)
{
    public string SellText => ProductAnalysisService.FormatCompact(Sell);
    public string BuyText => ProductAnalysisService.FormatCompact(Buy);
    public string AdjustedText => ProductAnalysisService.FormatCompact(Adjusted);
    public string AverageText => ProductAnalysisService.FormatCompact(Average);
    public string SpreadText => $"{SpreadPercent:F2}%";
    public string VolumeText => !ActiveDays.HasValue && Volume==0 ? "—" : ProductAnalysisService.FormatCompact(Volume);
    public string ActiveDaysText => ActiveDays.HasValue ? ActiveDays.Value.ToString("N0") : "-";
    public string SourcePriceText => ProductAnalysisService.FormatCompact(SourcePrice);
    public string DestPriceText => ProductAnalysisService.FormatCompact(DestPrice);
    public string ProfitText => ProductAnalysisService.FormatCompact(Profit);
    public string MarginText => $"{MarginPercent:F2}%";
    public string IdealDailyProfitText => MatchedQuantity.HasValue || (!ActiveDays.HasValue && Volume==0)
        ? "—" : ProductAnalysisService.FormatCompact(IdealDailyProfit);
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
            WHERE t.published = 1 AND t.market_group_id IS NOT NULL AND t.type_id<>29668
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
        if(!MarketFees.Valid(q.SalesTaxPercent,q.BrokerFeePercent) || !double.IsFinite(q.InstallationPercent) ||
           q.InstallationPercent is <0 or >211 || !double.IsFinite(q.MinVolume+q.MaxPrice+q.MinPrice+q.ReprocessYieldPercent) ||
           q.Me is <0 or >10 || q.Te is <0 or >20 || q.ReprocessYieldPercent is <=0 or >100 ||
           q.MinVolume<0 || q.MinPrice<0 || q.MaxPrice<0 || (q.MaxPrice>0 && q.MaxPrice<q.MinPrice))
            return new([], "请核对 ME、TE、产率、筛选范围和税费，销售税和中介费合计须低于 100%。");
        var tax = q.SalesTaxPercent / 100;
        var broker = q.BrokerFeePercent / 100;
        var limit = Math.Clamp(q.Limit <= 0 ? 300 : q.Limit, 1, 2000);

        bool haul=q.Mode==AnalysisMode.Haul;
        bool trade=haul || q.Mode==AnalysisMode.Trade;
        if(trade)
        {
            if(haul && q.SourceRegionId==q.TargetRegionId)return new([], "跑商请选择不同的起点和终点。");
            var sync=_db.GetHubSyncInfos(q.SourceRegionId,haul ? q.TargetRegionId : null);
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool Ready(int id)=>sync.TryGetValue(id,out var hub) && hub.OrderCount>0 && hub.OrderCount==hub.StoredOrderCount &&
                MarketFreshness.Hub(id,hub.StampUnix,now)==QuoteState.Current;
            if(!Ready(q.SourceRegionId) || haul && !Ready(q.TargetRegionId))
                return new([], "盘口缺失、不完整或已过期（吉他 10 分钟，其他星域 30 分钟），请先同步行情。");
        }
        var candidates = LoadCandidates(q, q.Mode==AnalysisMode.Price ? limit*4 : -1);
        if (candidates.Count == 0)
            return new ProductAnalysisResult([], "未找到符合条件的物品（请先在「设置」导入 SDE）。");

        var ids=trade && (q.CategoryId.HasValue || !string.IsNullOrWhiteSpace(q.Search)) ? candidates.Select(c=>c.TypeId).ToArray() : null;
        var srcQuotes = LoadHubQuotes(q.SourceRegionId,ids,q.Mode==AnalysisMode.Manufacture);
        var dstQuotes = haul ? LoadHubQuotes(q.TargetRegionId,ids) : srcQuotes;
        var histStats = Load30DayHistory(q.Mode == AnalysisMode.Haul ? q.TargetRegionId : q.SourceRegionId);
        var customPrices = LoadCustomPricesSafe();
        if(q.Mode==AnalysisMode.Manufacture && !q.IndexReliable)return new([],q.IndexSource+" · 暂停制造排行");
        var refPrices = q.Mode is AnalysisMode.Manufacture or AnalysisMode.Reprocess ? LoadRefPrices() : [];

        if (q.Mode == AnalysisMode.Manufacture)
            return AnalyzeManufacture(q, candidates, srcQuotes, refPrices, customPrices, histStats, tax, broker, limit);

        if (q.Mode == AnalysisMode.Reprocess)
            return AnalyzeReprocess(q, candidates, srcQuotes, refPrices, customPrices, histStats, tax, broker, limit);

        var asks=haul ? _db.LoadOrderBookByType(q.SourceRegionId,false,ids) : null;
        var bids=haul ? _db.LoadOrderBookByType(q.TargetRegionId,true,ids) : null;
        var limits=new TradeParams { Cash=double.PositiveInfinity, Cargo=int.MaxValue, SalesTaxPercent=q.SalesTaxPercent, SlippagePercent=0 };
        var rows = new List<ProductAnalysisRow>();
        foreach (var c in candidates)
        {
            srcQuotes.TryGetValue(c.TypeId, out var sq);
            dstQuotes.TryGetValue(c.TypeId, out var dq);
            histStats.TryGetValue(c.TypeId, out var hs);
            customPrices.TryGetValue(c.TypeId, out var customPrice);

            var sell = customPrice > 0 ? customPrice : sq.MinSell;
            var buy = sq.MaxBuy;
            var vol = hs.HasData ? hs.AvgDailyVolume : trade ? 0 : sq.SellVolume;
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
                    "站内双边挂单估算", buy, sell, profit, margin, ideal));
            }
            else if (q.Mode == AnalysisMode.Haul)
            {
                if (sell<=0)continue;
                // A manual price has no executable quantity. Keep it in the estimate only.
                MatchResult? match=null;
                if(customPrice<=0 && asks!.TryGetValue(c.TypeId,out var source) && bids!.TryGetValue(c.TypeId,out var target))
                    match=TradeEngine.MatchPrefix(source,target,1,limits);
                if(match==null && dq.MinSell<=0)continue;
                var cost=match?.AvgAsk ?? sell;
                var dest=match?.AvgBid ?? dq.MinSell;
                var profit=match!=null ? match.NetProfit/match.Quantity : dest*(1-tax-broker)-cost;
                rows.Add(new ProductAnalysisRow(
                    c.TypeId,c.Name,c.CategoryName,sell,buy,c.Adjusted,c.Average,spreadPct,vol,activeDays,
                    match!=null ? "即时撮合" : customPrice>0 ? "手工价挂单估算" : "挂单估算",
                    cost,dest,profit,profit/cost*100,match==null ? profit*vol : 0,
                    MatchedQuantity:match?.Quantity,MatchedProfit:match?.NetProfit));
            }

            if (!trade && rows.Count >= limit) break;
        }

        if(trade)
            rows=rows.OrderByDescending(x=>x.MatchedProfit).ThenByDescending(x=>x.ActiveDays.HasValue)
                .ThenByDescending(x=>x.IdealDailyProfit).ThenByDescending(x=>x.Profit).ThenBy(x=>x.TypeId).Take(limit).ToList();
        var note=haul ? " · 优先显示盈利撮合，按双边深度加权，未计运费、滑点和舱容。挂单仅估算。" :
            trade ? " · 双边挂单估算，日均量按近 30 日计算。" : "";
        return new ProductAnalysisResult(rows, $"商品分析完成：{rows.Count:N0} 个结果"+note);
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

        var asks=q.MaterialPriceMode=="sell"?_db.LoadCurrentOrders(q.SourceRegionId,false,out _):null;
        var recipes = LoadManufacturingRecipes();
        int missingCosts=0;
        var teFactor = Math.Max(0.0, 1.0 - Math.Clamp(q.Te, 0, 20) / 100.0);

        var rows = new List<ProductAnalysisRow>();
        foreach (var c in candidates)
        {
            if (!recipes.TryGetValue(c.TypeId, out var recipe))
                continue;

            var matCost = 0.0;
            var manual=customPrices.ContainsKey(c.TypeId);
            var missingMat = false;
            foreach (var (mid, baseQty) in recipe.Materials)
            {
                if(baseQty<=0){missingMat=true;break;}
                var req = IndustryEngine.CalcRequiredMaterial(baseQty,1,q.Me,0,false);
                double adjusted=refPrices.GetValueOrDefault(mid).Adjusted;
                if(q.InstallationPercent>0 && !(adjusted>0)){missingMat=true;break;}
                matCost+=adjusted*baseQty*q.InstallationPercent/100;
                var unitPrice=customPrices.GetValueOrDefault(mid);
                if(unitPrice>0)manual=true;
                else
                {
                    unitPrice=q.MaterialPriceMode switch
                    {
                        "buy"=>srcQuotes.GetValueOrDefault(mid).MaxBuy,
                        "adjusted"=>adjusted,
                        "average"=>refPrices.GetValueOrDefault(mid).Average,
                        "sell"=>AppraisalService.BudgetUnitPrice(asks!.GetValueOrDefault(mid)??[],req)??0,
                        _=>0
                    };
                }
                if (!double.IsFinite(unitPrice) || unitPrice <= 0)
                {
                    missingMat = true;
                    break;
                }
                matCost += unitPrice * req * (q.MaterialPriceMode=="buy"?1+broker:1);
            }
            if (missingMat || !double.IsFinite(matCost) || recipe.Materials.Count==0 || recipe.OutputQty <= 0){missingCosts++;continue;}

            var unitCost = matCost / recipe.OutputQty;
            srcQuotes.TryGetValue(c.TypeId, out var sq);
            histStats.TryGetValue(c.TypeId, out var hs);
            var unitPriceOut=customPrices.GetValueOrDefault(c.TypeId,sq.MinSell);
            if (!double.IsFinite(unitPriceOut) || unitPriceOut <= 0){missingCosts++;continue;}
            if (q.MinPrice > 0 && unitPriceOut < q.MinPrice) continue;
            if (q.MaxPrice > 0 && unitPriceOut > q.MaxPrice) continue;

            var vol = hs.HasData ? hs.AvgDailyVolume : sq.SellVolume;
            if (q.MinVolume > 0 && vol < q.MinVolume) continue;

            var netSell = unitPriceOut * (1.0 - tax - broker);
            var profit = netSell - unitCost;
            var margin = unitCost > 0 ? profit / unitCost * 100.0 : 0;
            var ideal = profit * vol;
            if(!double.IsFinite(ideal) || !double.IsFinite(margin)){missingCosts++;continue;}
            var timeText = FormatDuration(recipe.TimeSeconds * teFactor / Math.Max(1, recipe.OutputQty));

            rows.Add(new ProductAnalysisRow(
                c.TypeId, c.Name, c.CategoryName,
                sq.MinSell, sq.MaxBuy, c.Adjusted, c.Average,
                (sq.MinSell > 0 && sq.MaxBuy > 0) ? (sq.MinSell - sq.MaxBuy) / sq.MinSell * 100.0 : 0,
                vol, hs.HasData ? hs.ActiveDays : null,
                !manual && q.MaterialPriceMode=="sell"?"制造":"制造试算", unitCost, unitPriceOut, profit, margin, ideal,
                UnitCost: unitCost, UnitPrice: unitPriceOut, TimeText: timeText));

        }

        rows=rows.OrderByDescending(x=>x.IdealDailyProfit).ThenBy(x=>x.TypeId).Take(limit).ToList();
        return new ProductAnalysisResult(rows, $"制造分析完成：{rows.Count:N0} 个结果（ME {q.Me} / TE {q.Te} · {q.IndexSource} · 安装 {q.InstallationPercent:0.###}% · {(asks==null?"选择价源试算":"材料按本站整单预算")}，手工价优先，跳过缺价、过期或不足 {missingCosts} 项，不含蓝图、发明、物流及角色减时）");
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
        int partial=0;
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
                if(!(mp>0)){partial++;gross=0;break;}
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

        }

        rows=rows.OrderByDescending(x=>x.IdealDailyProfit).ThenBy(x=>x.TypeId).Take(limit).ToList();
        return new ProductAnalysisResult(rows, $"再生分析完成：{rows.Count:N0} 个结果（跳过部分估值 {partial} 项 · 单份估值，气体按 100 份折算 {rates.Gas:F2}% · 矿石 {rates.Ore:F2}% · 装备 {rates.Scrap:F2}%）");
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
                JOIN sde_types bp ON bp.type_id=p.blueprint_type_id AND bp.published=1
                WHERE p.activity = 'manufacturing' AND p.quantity>0 AND a.time_seconds>0
                  AND COALESCE(p.probability,1)=1
                  AND NOT EXISTS (SELECT 1 FROM sde_activity_products other WHERE other.blueprint_type_id=p.blueprint_type_id
                                  AND other.activity=p.activity AND other.product_type_id<>p.product_type_id)
                ORDER BY p.blueprint_type_id;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var bp = r.GetInt32(0);
                var prod = r.GetInt32(1);
                var qty = r.GetInt32(2);
                var t = r.GetInt32(3);
                if(map.ContainsKey(prod))continue;
                bpToProd[bp] = (prod, qty, t);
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
        cmd.CommandText = "SELECT type_id, material_type_id, quantity FROM sde_type_materials m WHERE NOT EXISTS(SELECT 1 FROM sde_random_materials r WHERE r.type_id=m.type_id);";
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
        cmd.CommandText = "SELECT type_id, COALESCE(adjusted_price, 0), COALESCE(average_price, 0) FROM current_market_prices;";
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
        var prices=q.Mode is AnalysisMode.Manufacture or AnalysisMode.Reprocess?"current_market_prices":"market_prices";
        var sql = $"""
            SELECT t.type_id,
                   COALESCE(NULLIF(t.name_zh, ''), NULLIF(t.name_en, ''), 'Type #' || t.type_id) AS tname,
                   COALESCE(c.name_zh, c.name_en, g.name_zh, g.name_en, '-') AS cname,
                   COALESCE(p.adjusted_price, 0),
                   COALESCE(p.average_price, 0),
                   COALESCE(t.portion_size, 1), COALESCE(g.category_id, 0) = 25, t.group_id=4168
            FROM sde_types t
            LEFT JOIN sde_groups g ON g.group_id = t.group_id
            LEFT JOIN sde_categories c ON c.category_id = g.category_id
            LEFT JOIN {prices} p ON p.type_id = t.type_id
            WHERE t.published = 1 AND t.market_group_id IS NOT NULL AND t.type_id<>29668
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

        if(maxRows>0)
        {
            sql += " ORDER BY tname,t.type_id LIMIT $lim;";
            cmd.Parameters.AddWithValue("$lim", maxRows);
        }
        cmd.CommandText = sql;

        using var r = cmd.ExecuteReader();
        var list = new List<CandidateRow>();
        while (r.Read())
            list.Add(new CandidateRow(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetDouble(3), r.GetDouble(4), r.GetInt32(5), r.GetBoolean(6),r.GetBoolean(7)));
        return list;
    }

    private readonly record struct HubQuote(double MaxBuy, double MinSell, double SellVolume);

    private Dictionary<int, HubQuote> LoadHubQuotes(int regionId,int[]? ids,bool currentOnly=false)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        if(currentOnly)cmd.Parameters.AddWithValue("$life",MarketFreshness.CurrentSeconds(regionId));
        cmd.CommandText = (currentOnly?DealerDb.CurrentOrders:"")+$"""
            SELECT type_id,
                   COALESCE(MAX(CASE WHEN is_buy = 1 THEN price END), 0),
                   COALESCE(MIN(CASE WHEN is_buy = 0 THEN price END), 0),
                   COALESCE(SUM(CASE WHEN is_buy = 0 THEN qty ELSE 0 END), 0)
            FROM {(currentOnly?"fresh":"hub_orders")}
            WHERE region_id = $reg AND qty>0 AND price>0
              {(ids==null ? "" : "AND type_id IN (SELECT value FROM json_each($ids))")}
            GROUP BY type_id;
            """;
        if(ids!=null)cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(ids));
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
                   SUM(volume) / 30.0 AS daily_vol,
                   SUM(CASE WHEN volume > 0 THEN 1 ELSE 0 END) AS active_days
            FROM market_history
            WHERE region_id = $reg
              AND date >= date('now', '-30 days') AND date < date('now')
            GROUP BY type_id;
            """;
        cmd.Parameters.AddWithValue("$reg", regionId);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, HistStat>();
        while (r.Read())
        {
            map[r.GetInt32(0)] = new HistStat(true, r.GetDouble(1), r.GetInt32(2));
        }
        return map;
    }
}
