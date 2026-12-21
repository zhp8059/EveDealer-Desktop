using System.Text.Json.Serialization;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

/// <summary>
/// 阶段 3 工业核心计算引擎（对齐 app/industry.py, app/research.py, app/dealer/invention.py）。
/// 零 WPF 依赖，可供桌面端与未来 Web 版直接共用。
/// </summary>
public sealed class IndustryEngine
{
    private readonly DealerDb _db;
    private readonly IndustryStore _industry;
    private readonly IEsiClient _esi;

    // CCP Researching, the Future. Rank 1 cumulative seconds, SDE time is level one.
    private static readonly int[] ResearchSeconds = [0,105,250,595,1414,3360,8000,19000,45255,107700,256000];

    public static readonly IReadOnlyList<DecryptorSpec> Decryptors =
    [
        new(0, "不使用解码器", 1.0, 0, 0, 0),
        new(34201, "加速解码器 (Accelerant)", 1.2, 2, 10, 1),
        new(34202, "达成解码器 (Attainment)", 1.8, -1, 4, 4),
        new(34203, "增效解码器 (Augmentation)", 0.6, -2, 2, 9),
        new(34204, "均势解码器 (Parity)", 1.5, 1, -2, 3),
        new(34205, "处理解码器 (Process)", 1.1, 3, 6, 0),
        new(34206, "对称解码器 (Symmetry)", 1.0, 1, 8, 2),
        new(34207, "优化达成解码器 (Optimized Attainment)", 1.9, 1, -2, 2),
        new(34208, "优化增效解码器 (Optimized Augmentation)", 0.9, 2, 0, 7)
    ];

    public IndustryEngine(DealerDb db, IndustryStore industry, IEsiClient esi)
    {
        _db = db;
        _industry = industry;
        _esi = esi;
    }

    public static long CalcRequiredMaterial(long baseQtyPerRun, int runs, int me, double facilityMaterialBonusPercent, bool isReaction)
    {
        if (baseQtyPerRun <= 0 || runs <= 0) return 0;
        var meFactor = isReaction ? 1.0 : Math.Max(0.0, 1.0 - Math.Clamp(me, 0, 10) / 100.0);
        var facFactor = Math.Max(0.0, 1.0 - facilityMaterialBonusPercent / 100.0);
        var raw = runs * baseQtyPerRun * meFactor * facFactor;
        return Math.Max(runs, (long)Math.Ceiling(raw - 1e-9));
    }

    public enum Pricing { Auto,Sell,Midpoint,Buy }

    public BlueprintCalcResult? CalculateBlueprint(
        int blueprintTypeId,
        string activity = "manufacturing",
        int runs = 1,
        int me = 0,
        int te = 0,
        double facilityMaterialBonusPercent = 0,
        double facilityTimeBonusPercent = 0,
        double systemCostIndexPercent = 5.0,
        double facilityTaxPercent = 0.25,
        double sccTaxPercent = 4.0,
        double salesTaxPercent = 1.5,
        double brokerFeePercent = 1.0,
        int priceRegionId = 10000002, Pricing materials=Pricing.Auto, Pricing product=Pricing.Auto,
        double materialPercent=100,double productPercent=100)
    {
        if(!double.IsFinite(materialPercent) || !double.IsFinite(productPercent) ||
            materialPercent is <=0 or >1000 || productPercent is <=0 or >1000)
            throw new ArgumentOutOfRangeException(nameof(materialPercent));
        using var conn = _db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT 1 FROM sqlite_master WHERE type='table' AND name='custom_prices'";
        string custom=cmd.ExecuteScalar()==null?"NULL":"(SELECT price FROM custom_prices WHERE type_id=i.id AND price>0)";
        // A production tree may call this for every component. Only the ranking needs full market maps.
        cmd.CommandText=$"""
            WITH ids(id) AS (
                SELECT material_type_id FROM sde_activity_materials WHERE blueprint_type_id=$bp AND activity=$act
                UNION SELECT product_type_id FROM sde_activity_products WHERE blueprint_type_id=$bp AND activity=$act
            )
            SELECT i.id, COALESCE(p.average_price,p.adjusted_price,0), COALESCE(p.adjusted_price,p.average_price),
              (SELECT min(price) FROM hub_orders WHERE region_id=$reg AND type_id=i.id AND is_buy=0),
              (SELECT max(price) FROM hub_orders WHERE region_id=$reg AND type_id=i.id AND is_buy=1),
              {custom}, EXISTS(SELECT 1 FROM sde_activity_products WHERE product_type_id=i.id AND activity IN ('manufacturing','reaction'))
            FROM ids i LEFT JOIN market_prices p ON p.type_id=i.id
            """;
        cmd.Parameters.AddWithValue("$reg",priceRegionId);
        cmd.Parameters.AddWithValue("$bp",blueprintTypeId);
        cmd.Parameters.AddWithValue("$act",activity);
        Dictionary<int,double> inputs=[],outputs=[],adjusted=[];
        HashSet<int> craftable=[];
        using(var r=cmd.ExecuteReader())
        while(r.Read())
        {
            int id=r.GetInt32(0);
            double Value(int i)=>r.IsDBNull(i)?0:Math.Max(0,r.GetDouble(i));
            double sell=Value(3),buy=Value(4),manual=Value(5);
            var fallback=manual>0?manual:sell>0?sell:Value(1);
            double Price(Pricing mode)=>manual>0?manual:mode switch
            {
                Pricing.Sell=>sell,Pricing.Buy=>buy,Pricing.Midpoint=>buy>0 && sell>0?(sell+buy)/2:0,_=>fallback
            };
            inputs[id]=Price(materials)*(materialPercent/100);
            outputs[id]=Price(product)*(productPercent/100);
            adjusted[id]=r.IsDBNull(2)?fallback:r.GetDouble(2);
            if(r.GetBoolean(6))craftable.Add(id);
        }
        return CalculateBlueprint(conn, inputs, adjusted, craftable,
            blueprintTypeId, activity, runs, me, te, facilityMaterialBonusPercent, facilityTimeBonusPercent,
            systemCostIndexPercent, facilityTaxPercent, sccTaxPercent, salesTaxPercent, brokerFeePercent,outputs);
    }

    private static BlueprintCalcResult? CalculateBlueprint(Microsoft.Data.Sqlite.SqliteConnection conn,
        Dictionary<int,double> priceMap, Dictionary<int,double> adjMap, HashSet<int> craftable,
        int blueprintTypeId, string activity, int runs, int me, int te, double facilityMaterialBonusPercent,
        double facilityTimeBonusPercent, double systemCostIndexPercent, double facilityTaxPercent,
        double sccTaxPercent, double salesTaxPercent, double brokerFeePercent,Dictionary<int,double>? productPrices=null)
    {
        runs = Math.Max(1, runs);
        var isReaction = activity.Equals("reaction", StringComparison.OrdinalIgnoreCase);
        int baseTime = 0;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT time_seconds FROM sde_blueprint_activities WHERE blueprint_type_id = $bp AND activity = $act;";
            cmd.Parameters.AddWithValue("$bp", blueprintTypeId);
            cmd.Parameters.AddWithValue("$act", activity);
            var v = cmd.ExecuteScalar();
            if (v is null || v is DBNull) return null;
            baseTime = Convert.ToInt32(v);
        }

        var bpName = GetTypeName(conn, blueprintTypeId);

        int prodTypeId = 0;
        long prodQtyPerRun = 1;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT product_type_id, quantity FROM sde_activity_products WHERE blueprint_type_id = $bp AND activity = $act LIMIT 1;";
            cmd.Parameters.AddWithValue("$bp", blueprintTypeId);
            cmd.Parameters.AddWithValue("$act", activity);
            using var r = cmd.ExecuteReader();
            if (r.Read()) { prodTypeId = r.GetInt32(0); prodQtyPerRun = r.GetInt64(1); }
        }
        var prodName = prodTypeId > 0 ? GetTypeName(conn, prodTypeId) : "-";
        var totalProdQty = prodQtyPerRun * runs;

        var materials = new List<BlueprintMaterialLine>();
        double eiv = 0;
        double matCost = 0;

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT m.material_type_id, m.quantity,
                       COALESCE(NULLIF(t.name_zh, ''), NULLIF(t.name_en, ''), 'Type #' || m.material_type_id),
                       CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE COALESCE(t.volume, 0) END
                FROM sde_activity_materials m
                LEFT JOIN sde_types t ON t.type_id = m.material_type_id
                WHERE m.blueprint_type_id = $bp AND m.activity = $act
                ORDER BY m.quantity DESC;
                """;
            cmd.Parameters.AddWithValue("$bp", blueprintTypeId);
            cmd.Parameters.AddWithValue("$act", activity);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var mid = r.GetInt32(0);
                var baseQty = r.GetInt64(1);
                var mName = r.GetString(2);
                var vol = r.GetDouble(3);
                var reqQty = CalcRequiredMaterial(baseQty, runs, me, facilityMaterialBonusPercent, isReaction);
                var unitPrice = priceMap.TryGetValue(mid, out var p) ? p : 0;
                var adj = adjMap.TryGetValue(mid, out var a) ? a : unitPrice;
                eiv += adj * baseQty * runs;
                var lineCost = unitPrice * reqQty;
                matCost += lineCost;
                materials.Add(new BlueprintMaterialLine(mid, mName, baseQty, reqQty, unitPrice, lineCost, vol, vol * reqQty, craftable.Contains(mid)));
            }
        }

        var skills = new List<(int, string, int)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT s.skill_type_id, COALESCE(NULLIF(t.name_zh, ''), NULLIF(t.name_en, ''), 'Skill #' || s.skill_type_id), s.level
                FROM sde_activity_skills s
                LEFT JOIN sde_types t ON t.type_id = s.skill_type_id
                WHERE s.blueprint_type_id = $bp AND s.activity = $act;
                """;
            cmd.Parameters.AddWithValue("$bp", blueprintTypeId);
            cmd.Parameters.AddWithValue("$act", activity);
            using var r = cmd.ExecuteReader();
            while (r.Read()) skills.Add((r.GetInt32(0), r.GetString(1), r.GetInt32(2)));
        }

        var teFactor = isReaction ? 1.0 : Math.Max(0.0, 1.0 - Math.Clamp(te, 0, 20) / 100.0);
        var timeBonusFactor = Math.Max(0.0, 1.0 - facilityTimeBonusPercent / 100.0);
        var totalSeconds = baseTime * runs * teFactor * timeBonusFactor;

        var installFee = eiv * ((systemCostIndexPercent + facilityTaxPercent + sccTaxPercent) / 100.0);
        var totalCost = matCost + installFee;

        var unitProdPrice = prodTypeId > 0 && (productPrices??priceMap).TryGetValue(prodTypeId, out var pp) ? pp : 0;
        var grossRev = unitProdPrice * totalProdQty;
        var netRev = grossRev * (1.0 - (salesTaxPercent + brokerFeePercent) / 100.0);
        var profit = netRev - totalCost;
        var roi = totalCost > 0 ? profit / totalCost * 100.0 : 0;
        var iskPerHour = totalSeconds > 0 ? profit / (totalSeconds / 3600.0) : 0;

        return new BlueprintCalcResult(
            blueprintTypeId, bpName, activity, prodTypeId, prodName, totalProdQty,
            runs, me, te, totalSeconds, eiv, matCost, installFee, totalCost,
            unitProdPrice, grossRev, netRev, profit, roi, iskPerHour, materials, skills);
    }

    public ResearchSimResult? SimulateResearch(
        int blueprintTypeId,
        bool isTimeEfficiency,
        int startLevel,
        int targetLevel,
        double timeMultiplier = 1.0,
        double eiv = 0,
        double systemIndexPercent = 5.0,
        double sccTaxPercent = 4.0,
        double facilityTaxPercent = 0.25)
    {
        var activity = isTimeEfficiency ? "research_time" : "research_material";
        startLevel = Math.Clamp(startLevel, 0, 9);
        targetLevel = Math.Clamp(targetLevel, startLevel + 1, 10);

        using var conn = _db.OpenConnection();
        int baseTime = 0;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT time_seconds FROM sde_blueprint_activities WHERE blueprint_type_id = $bp AND activity = $act;";
            cmd.Parameters.AddWithValue("$bp", blueprintTypeId);
            cmd.Parameters.AddWithValue("$act", activity);
            var v = cmd.ExecuteScalar();
            if (v is null || v is DBNull) return null;
            baseTime = Convert.ToInt32(v);
        }

        var bpName = GetTypeName(conn, blueprintTypeId);
        var feeRate = (systemIndexPercent + sccTaxPercent + facilityTaxPercent) / 100.0;
        var steps = new List<ResearchStepRow>();
        double totalSec = 0, totalCost = 0;

        for (var lvl = startLevel; lvl < targetLevel; lvl++)
        {
            var deltaBase = baseTime * (double)(ResearchSeconds[lvl + 1] - ResearchSeconds[lvl]) / ResearchSeconds[1];
            var effSec = deltaBase * Math.Max(0.01, timeMultiplier);
            // EVE 官方研究费用公式：EIV * 2% * 该级基础秒数 / 105 * (系统指数 + SCC + 设施税)
            var stepCost = eiv * 0.02 * (deltaBase / 105.0) * feeRate;
            totalSec += effSec;
            totalCost += stepCost;
            steps.Add(new ResearchStepRow(lvl, lvl + 1, deltaBase, effSec, stepCost));
        }

        return new ResearchSimResult(blueprintTypeId, bpName, isTimeEfficiency ? "TE 研究" : "ME 研究", startLevel, targetLevel, totalSec, totalCost, steps);
    }

    public static IReadOnlyList<InventionOptionRow> SimulateInvention(
        double baseProbability,
        int baseOutputRuns,
        double datacoreAndInstallCost,
        double skillMultiplier,
        int targetManufacturingRuns,
        IReadOnlyDictionary<int, double>? decryptorPrices = null)
    {
        var list = new List<InventionOptionRow>(Decryptors.Count);
        foreach (var d in Decryptors)
        {
            var prob = Math.Clamp(baseProbability * skillMultiplier * d.ProbMultiplier, 0.0001, 1.0);
            var outRuns = Math.Max(1, baseOutputRuns + d.RunsMod);
            var outMe = 2 + d.MeMod;
            var outTe = 4 + d.TeMod;
            var decPrice = d.TypeId > 0 && decryptorPrices is not null && decryptorPrices.TryGetValue(d.TypeId, out var dp) ? dp : 0;
            var attemptCost = datacoreAndInstallCost + decPrice;
            var expectedPerBpc = attemptCost / prob;
            var neededBpcs = (int)Math.Ceiling(Math.Max(1, targetManufacturingRuns) / (double)outRuns);
            var expectedAttempts = neededBpcs / prob;

            // 达到 >= 95% 成功取得 neededBpcs 张 BPC 所需最少尝试次数（二项分布累求）
            var n95 = FindAttemptsForConfidence(prob, neededBpcs, 0.95, 10000);
            var budget95 = n95 > 0 ? n95 * attemptCost : 0;

            list.Add(new InventionOptionRow(d.Name, d.TypeId, prob * 100.0, outRuns, outMe, outTe, attemptCost, expectedPerBpc, expectedAttempts, n95, budget95));
        }
        return list.OrderBy(x => x.ExpectedCostPerBpc).ToList();
    }

    private static int FindAttemptsForConfidence(double p, int k, double target, int maxN)
    {
        if (p >= 1.0) return k;
        // 递推二项分布尾概率: dp[j] = P(X == j) (j < k), dp[k] = P(X >= k)（吸收态）
        var dp = new double[k + 1];
        dp[0] = 1.0;
        for (var n = 1; n <= maxN; n++)
        {
            dp[k] += dp[k - 1] * p;
            for (var j = Math.Min(n, k - 1); j >= 1; j--)
                dp[j] = dp[j] * (1.0 - p) + dp[j - 1] * p;
            dp[0] *= (1.0 - p);
            if (dp[k] >= target) return n;
        }
        return -1;
    }

    public IReadOnlyList<ProfitRankRow> ComputeProfitRanking(
        string query = "",
        int me = 10,
        int te = 20,
        double salesTaxPercent = 1.5,
        double brokerFeePercent = 1.0,
        int priceRegionId = 10000002,
        int limit = 200, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var conn = _db.OpenConnection();
        var priceMap = LoadPriceMap(conn, priceRegionId);
        if (priceMap.Count == 0) return [];
        var adjMap = LoadAdjustedPriceMap(conn);
        var craftable = LoadCraftableProducts(conn);

        var bps = _industry.SearchBlueprints(query, Math.Max(limit * 3, 500));
        var rows = new List<ProfitRankRow>();
        foreach (var (bpId, _, act) in bps)
        {
            if (!act.Equals("manufacturing", StringComparison.OrdinalIgnoreCase)) continue;
            ct.ThrowIfCancellationRequested();
            var res = CalculateBlueprint(conn, priceMap, adjMap, craftable, bpId, act, 1, me, te, 0, 0, 5.0, 0.25, 4.0, salesTaxPercent, brokerFeePercent);
            if (res is null || !res.CanEstimateProfit || res.TotalCost <= 0) continue;
            rows.Add(new ProfitRankRow(
                bpId, res.ProductTypeId, res.ProductName, "",
                res.ProductQuantity, res.MaterialCost, res.TotalCost,
                res.UnitProductPrice, res.NetRevenue, res.Profit, res.RoiPercent, res.IskPerHour));
        }

        return rows.OrderByDescending(r => r.Profit).Take(limit).ToList();
    }

    public async Task<int> SyncCostIndicesAsync(CancellationToken ct = default)
    {
        var resp = await _esi.GetAsync("/industry/systems/", ct: ct);
        var dtos = EsiClient.Deserialize<List<EsiSystemIndexDto>>(resp.Body);
        var rows = new List<SystemCostIndexRow>(dtos.Count * 6);
        foreach (var s in dtos)
        {
            foreach (var ci in s.CostIndices ?? [])
                rows.Add(new SystemCostIndexRow(s.SolarSystemId, ci.Activity ?? "", ci.CostIndex));
        }
        ct.ThrowIfCancellationRequested();
        if(dtos.Count<1000 || dtos.Select(s=>s.SolarSystemId).Distinct().Count()!=dtos.Count ||
            dtos.Any(s=>s.CostIndices is not { Count: > 0 } || s.CostIndices.DistinctBy(x=>x.Activity).Count()!=s.CostIndices.Count))
            throw new InvalidDataException("CCP 工业系数响应不完整，未覆盖缓存。");
        _industry.ReplaceCostIndices(rows,ct);
        return dtos.Count;
    }

    private static string GetTypeName(Microsoft.Data.Sqlite.SqliteConnection conn, int typeId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(NULLIF(name_zh, ''), NULLIF(name_en, ''), 'Type #' || type_id) FROM sde_types WHERE type_id = $id;";
        cmd.Parameters.AddWithValue("$id", typeId);
        return cmd.ExecuteScalar()?.ToString() ?? $"Type #{typeId}";
    }

    private static Dictionary<int, double> LoadPriceMap(Microsoft.Data.Sqlite.SqliteConnection conn, int regionId)
    {
        var map = new Dictionary<int, double>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT type_id, COALESCE(average_price, adjusted_price, 0) FROM market_prices;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var p = r.GetDouble(1);
                if (p > 0) map[r.GetInt32(0)] = p;
            }
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT type_id, MIN(price) FROM hub_orders WHERE region_id = $reg AND is_buy = 0 GROUP BY type_id;";
            cmd.Parameters.AddWithValue("$reg", regionId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var p = r.GetDouble(1);
                if (p > 0) map[r.GetInt32(0)] = p;
            }
        }
        // 自定义价格始终最高优先级（对齐原版口径）
        using (var chk = conn.CreateCommand())
        {
            chk.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='custom_prices';";
            if (Convert.ToInt64(chk.ExecuteScalar()) > 0)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT type_id, price FROM custom_prices WHERE price > 0;";
                using var r = cmd.ExecuteReader();
                while (r.Read()) map[r.GetInt32(0)] = r.GetDouble(1);
            }
        }
        return map;
    }

    private static Dictionary<int, double> LoadAdjustedPriceMap(Microsoft.Data.Sqlite.SqliteConnection conn)
    {
        var map = new Dictionary<int, double>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT type_id, COALESCE(adjusted_price, average_price, 0) FROM market_prices;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetInt32(0)] = r.GetDouble(1);
        return map;
    }

    private static HashSet<int> LoadCraftableProducts(Microsoft.Data.Sqlite.SqliteConnection conn)
    {
        var set = new HashSet<int>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT product_type_id FROM sde_activity_products WHERE activity IN ('manufacturing', 'reaction');";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetInt32(0));
        return set;
    }

    private sealed class EsiSystemIndexDto
    {
        [JsonPropertyName("solar_system_id")] public int SolarSystemId { get; set; }
        [JsonPropertyName("cost_indices")] public List<EsiCostIndexItemDto>? CostIndices { get; set; }
    }
    private sealed class EsiCostIndexItemDto
    {
        [JsonPropertyName("activity")] public string? Activity { get; set; }
        [JsonPropertyName("cost_index")] public double CostIndex { get; set; } = double.NaN;
    }
}
