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
        if (!double.IsFinite(facilityMaterialBonusPercent) || facilityMaterialBonusPercent is < -900 or >=100)
            throw new ArgumentOutOfRangeException(nameof(facilityMaterialBonusPercent));
        return ManufacturingScheduler.MaterialQuantity(baseQtyPerRun,runs,isReaction?0:Math.Clamp(me,0,10),
            1m-(decimal)facilityMaterialBonusPercent/100m);
    }

    public enum Pricing { Auto,Sell,Midpoint,Buy,Average,Adjusted,Custom }

    public BlueprintCalcResult? CalculateBlueprint(
        int blueprintTypeId,
        string activity = "manufacturing",
        int runs = 1,
        int me = 0,
        int te = 0,
        double facilityMaterialBonusPercent = 0,
        double facilityTimeBonusPercent = 0,
        double? systemCostIndexPercent = null,
        double facilityTaxPercent = 0.25,
        double sccTaxPercent = 4.0,
        double salesTaxPercent = 7.5,
        double brokerFeePercent = 3.0,
        int priceRegionId = 10000002, Pricing materials=Pricing.Auto, Pricing product=Pricing.Auto,
        double materialPercent=100,double productPercent=100,double systemFeeBonusPercent=0,IReadOnlyDictionary<int,int>? activeSkills=null,double alphaPercent=0,IndustryIndex? index=null)
    {
        if(activity is not ("manufacturing" or "reaction"))return null;
        if(runs<=0 || !double.IsFinite(facilityTimeBonusPercent) || facilityTimeBonusPercent is < -900 or >=100)
            throw new ArgumentException("流程数或工时加成无效");
        index??=systemCostIndexPercent is double manualIndex
            ? new IndustryIndex(0,activity,manualIndex/100,null,"手工指数",true)
            : _industry.Index(activity:activity);
        if(index.Activity!=activity)throw new ArgumentException("活动与指数不匹配");
        var sci=index.Rate*100;
        if(!MarketFees.Valid(salesTaxPercent,brokerFeePercent) || !double.IsFinite(facilityTaxPercent+sccTaxPercent+sci+alphaPercent) ||
           facilityTaxPercent+sccTaxPercent+alphaPercent>=100 || facilityTaxPercent is <0 or >10 || sccTaxPercent is <0 or >=100 || alphaPercent is <0 or >.25 || sci is <0 or >100)
            throw new ArgumentException("税费或指数超出范围");
        if(!double.IsFinite(systemFeeBonusPercent) || systemFeeBonusPercent is <0 or >100)
            throw new ArgumentOutOfRangeException(nameof(systemFeeBonusPercent));
        if(!double.IsFinite(materialPercent) || !double.IsFinite(productPercent) ||
            materialPercent is <=0 or >1000 || productPercent is <=0 or >1000)
            throw new ArgumentOutOfRangeException(nameof(materialPercent));
        using var conn = _db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT 1 FROM sqlite_master WHERE type='table' AND name='custom_prices'";
        string custom=cmd.ExecuteScalar()==null?"NULL":"(SELECT price FROM custom_prices WHERE type_id=i.id AND price>0)";
        // A production tree may call this for every component. Only the ranking needs full market maps.
        cmd.CommandText=DealerDb.CurrentOrders+$"""
            , ids(id) AS (
                SELECT material_type_id FROM sde_activity_materials WHERE blueprint_type_id=$bp AND activity=$act
                UNION SELECT product_type_id FROM sde_activity_products WHERE blueprint_type_id=$bp AND activity=$act
            )
            SELECT i.id, p.average_price, p.adjusted_price,
              (SELECT min(price) FROM fresh WHERE type_id=i.id AND is_buy=0),
              (SELECT max(price) FROM fresh WHERE type_id=i.id AND is_buy=1),
              {custom}, EXISTS(SELECT 1 FROM sde_activity_products WHERE product_type_id=i.id AND activity IN ('manufacturing','reaction'))
            FROM ids i LEFT JOIN current_market_prices p ON p.type_id=i.id
            """;
        cmd.Parameters.AddWithValue("$reg",priceRegionId);
        cmd.Parameters.AddWithValue("$life",MarketFreshness.CurrentSeconds(priceRegionId));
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
            var fallback=manual>0?manual:sell>0?sell:Value(1)>0?Value(1):Value(2);
            double Price(Pricing mode)=>manual>0?manual:mode switch
            {
                Pricing.Average=>Value(1),Pricing.Adjusted=>Value(2),Pricing.Custom=>0,Pricing.Sell=>sell,Pricing.Buy=>buy,Pricing.Midpoint=>buy>0 && sell>0?(sell+buy)/2:0,_=>fallback
            };
            inputs[id]=Price(materials)*(materialPercent/100)*(materials==Pricing.Buy?1+brokerFeePercent/100:1);
            outputs[id]=product==Pricing.Buy?manual:Price(product);
            adjusted[id]=Value(2);
            if(r.GetBoolean(6))craftable.Add(id);
        }
        var result=CalculateBlueprint(conn, inputs, adjusted, craftable,
            blueprintTypeId, activity, runs, me, te, facilityMaterialBonusPercent, facilityTimeBonusPercent,
            sci*(1-systemFeeBonusPercent/100), facilityTaxPercent+alphaPercent, sccTaxPercent, salesTaxPercent, product==Pricing.Buy?0:brokerFeePercent,outputs,activeSkills,
            bids:product==Pricing.Buy?id=>_db.LoadCurrentOrders(priceRegionId,true,out _,[id]).GetValueOrDefault(id)??[]:null,
            productPercent:productPercent);
        return result is null ? null : result with {Index=index};
    }

    private static BlueprintCalcResult? CalculateBlueprint(Microsoft.Data.Sqlite.SqliteConnection conn,
        Dictionary<int,double> priceMap, Dictionary<int,double> adjMap, HashSet<int> craftable,
        int blueprintTypeId, string activity, int runs, int me, int te, double facilityMaterialBonusPercent,
        double facilityTimeBonusPercent, double systemCostIndexPercent, double facilityTaxPercent,
        double sccTaxPercent, double salesTaxPercent, double brokerFeePercent,Dictionary<int,double>? productPrices=null,IReadOnlyDictionary<int,int>? activeSkills=null,
        Dictionary<int,List<OrderLevel>>? asks=null,Func<int,IReadOnlyList<OrderLevel>>? bids=null,double productPercent=100)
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
            cmd.CommandText = "SELECT product_type_id, quantity, COALESCE(probability,1) FROM sde_activity_products WHERE blueprint_type_id = $bp AND activity = $act LIMIT 2;";
            cmd.Parameters.AddWithValue("$bp", blueprintTypeId);
            cmd.Parameters.AddWithValue("$act", activity);
            using var r = cmd.ExecuteReader();
            if(!r.Read() || r.GetDouble(2)!=1)return null;
            prodTypeId = r.GetInt32(0);
            prodQtyPerRun = r.GetInt64(1);
            if(r.Read())return null;
        }
        var prodName = prodTypeId > 0 ? GetTypeName(conn, prodTypeId) : "-";
        if(prodTypeId<=0 || prodQtyPerRun<=0 || baseTime<=0)return null;
        var totalProdQty = checked(prodQtyPerRun * runs);

        var materials = new List<BlueprintMaterialLine>();
        double eiv = 0;
        bool adjustedComplete=true;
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
                if(baseQty<=0)return null;
                if(asks!=null)
                {
                    if(AppraisalService.BudgetUnitPrice(asks.GetValueOrDefault(mid)??[],reqQty) is not double price)return null;
                    unitPrice=price;
                }
                if(!adjMap.TryGetValue(mid,out var adj) || adj<=0)
                {
                    adjustedComplete=false;
                    adj=unitPrice;
                }
                eiv += adj * baseQty * runs;
                var lineCost = unitPrice * reqQty;
                matCost += lineCost;
                materials.Add(new BlueprintMaterialLine(mid, mName, baseQty, reqQty, unitPrice, lineCost, vol, vol * reqQty, craftable.Contains(mid)));
            }
        }

        if(materials.Count==0)return null;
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
        var skillFactor=activeSkills==null?1.0:isReaction?1-.04*activeSkills.GetValueOrDefault(45746):
            (double)ManufacturingScheduler.SkillTime(activeSkills,skills.Select(s=>s.Item1));
        var totalSeconds = (double)baseTime * runs * teFactor * timeBonusFactor*skillFactor;

        var installationRate = (systemCostIndexPercent + facilityTaxPercent + sccTaxPercent) / 100.0;
        var installFee = installationRate==0 ? 0 : eiv * installationRate;
        var totalCost = matCost + installFee;

        var unitProdPrice = prodTypeId > 0 && (productPrices??priceMap).TryGetValue(prodTypeId, out var pp) ? pp : 0;
        var grossRev = unitProdPrice * totalProdQty;
        // 即时出售只允许手工价覆盖盘口，买一不能代表整批收入。
        if(bids!=null && unitProdPrice<=0)
        {
            try{grossRev=AppraisalService.WalkDepth(bids(prodTypeId),totalProdQty)??0;}
            catch(OverflowException){grossRev=0;}
            unitProdPrice=grossRev/totalProdQty;
        }
        grossRev*=productPercent/100;
        unitProdPrice*=productPercent/100;
        var netRev = grossRev * (1.0 - (salesTaxPercent + brokerFeePercent) / 100.0);
        var profit = netRev - totalCost;
        var roi = totalCost > 0 ? profit / totalCost * 100.0 : 0;
        var iskPerHour = totalSeconds > 0 ? profit / (totalSeconds / 3600.0) : 0;

        return new BlueprintCalcResult(
            blueprintTypeId, bpName, activity, prodTypeId, prodName, totalProdQty,
            runs, isReaction?0:Math.Clamp(me,0,10), isReaction?0:Math.Clamp(te,0,20), totalSeconds, eiv, matCost, installFee, totalCost,
            unitProdPrice, grossRev, netRev, profit, roi, iskPerHour, materials, skills){HasAdjustedPrices=adjustedComplete,RequiresAdjustedPrices=installationRate>0};
    }

    public (List<(int Depth,BlueprintCalcResult Job)> Jobs,Dictionary<int,long> Purchases,List<string> Notes)
        ExpandProduction(BlueprintCalcResult root,int depthLimit,int region,double materialBonus,double timeBonus,
            Func<int,string,int,BlueprintCalcResult?>? childQuote=null)
    {
        if(depthLimit is <1 or >10)throw new ArgumentOutOfRangeException(nameof(depthLimit));
        var jobs=new List<(int,BlueprintCalcResult)>{(0,root)};
        var purchases=new Dictionary<int,long>();
        var surplus=new Dictionary<int,long>();
        var names=new Dictionary<int,string>();
        var frontier=new List<(BlueprintCalcResult Job,HashSet<int> Path)>{(root,[root.ProductTypeId])};
        using var conn=_db.OpenConnection();
        using var find=conn.CreateCommand();
        find.CommandText="""
            SELECT p.blueprint_type_id,p.activity,p.quantity
            FROM sde_activity_products p
            WHERE p.product_type_id=$id AND p.activity IN ('manufacturing','reaction')
              AND coalesce(p.probability,1)=1 AND p.quantity>0
              AND NOT EXISTS (SELECT 1 FROM sde_activity_products q WHERE q.blueprint_type_id=p.blueprint_type_id
                              AND q.activity=p.activity AND q.product_type_id<>p.product_type_id)
            LIMIT 2
            """;
        var id=find.Parameters.Add("$id",Microsoft.Data.Sqlite.SqliteType.Integer);
        // Round once per shared component at this level. A deeper branch may consume the surplus.
        for(int depth=1;frontier.Count>0;depth++)
        {
            var demand=frontier.SelectMany(x=>x.Job.Materials.Select(m=>(Material:m,x.Path)))
                .GroupBy(x=>x.Material.TypeId).ToList();
            frontier.Clear();
            foreach(var group in demand)
            {
                int type=group.Key;
                var material=group.First().Material;
                long needed=group.Sum(x=>x.Material.RequiredQty);
                long held=Math.Min(needed,surplus.GetValueOrDefault(type));
                if(held>0)surplus[type]-=held;
                needed-=held;
                if(needed==0)continue;
                if(depth<depthLimit && material.HasBlueprint)
                {
                    var path=group.SelectMany(x=>x.Path).ToHashSet();
                    if(!path.Add(type))throw new InvalidOperationException($"{material.Name} 配方循环，请改为外购或降低层数。");
                    id.Value=type;
                    using var r=find.ExecuteReader();
                    if(r.Read())
                    {
                        int bp=r.GetInt32(0);
                        string activity=r.GetString(1);
                        int runs=checked((int)(1+(needed-1)/r.GetInt64(2)));
                        if(!r.Read() && (childQuote==null?CalculateBlueprint(bp,activity,runs,priceRegionId:region):childQuote(bp,activity,runs)) is {} child)
                        {
                            jobs.Add((depth,child));
                            frontier.Add((child,path));
                            surplus[type]=child.ProductQuantity-needed;
                            names[type]=child.ProductName;
                            continue;
                        }
                    }
                }
                purchases[type]=checked(purchases.GetValueOrDefault(type)+needed);
            }
        }
        return (jobs,purchases,surplus.Where(kv=>kv.Value>0).Take(4)
            .Select(kv=>$"中间产物 {names[kv.Key]} 盈余 {kv.Value:N0}").ToList());
    }

    public static decimal ResearchBaseSeconds(long firstLevel,int level)
    {
        if(firstLevel<=0 || level is <1 or >10)throw new ArgumentOutOfRangeException();
        return (decimal)firstLevel*(ResearchSeconds[level]-ResearchSeconds[level-1])/105;
    }

    public readonly record struct ScienceFees(double SystemFee, double Scc, double Facility, double Alpha)
    {
        public double Total => SystemFee + Scc + Facility + Alpha;
    }

    // Match preview line items before summing. Keep the PTV/JCB and the discounted index unrounded.
    public static ScienceFees ScienceJobFees(double basis, double index, double scc, double facility, double alpha) =>
        new(Math.Round(basis * index), Math.Round(basis * scc), Math.Round(basis * facility), Math.Round(basis * alpha));

    public static double ScienceJobFee(double basis, double index, double scc, double facility, double alpha = 0) =>
        ScienceJobFees(basis, index, scc, facility, alpha).Total;

    public ResearchSimResult? SimulateResearch(
        int blueprintTypeId,
        bool isTimeEfficiency,
        int startLevel,
        int targetLevel,
        double timeMultiplier = 1.0,
        double eiv = 0,
        double systemIndexPercent = 5.0,
        double sccTaxPercent = 2.0,
        double facilityTaxPercent = 0.25,
        double alphaTaxPercent = 0)
    {
        if(!double.IsFinite(timeMultiplier+eiv+systemIndexPercent+sccTaxPercent+facilityTaxPercent+alphaTaxPercent) ||
           timeMultiplier<=0 || eiv<0 || systemIndexPercent is <0 or >100 || sccTaxPercent<0 ||
           facilityTaxPercent is <0 or >10 || alphaTaxPercent is <0 or >.25 || facilityTaxPercent+sccTaxPercent+alphaTaxPercent>=100)
            throw new ArgumentException("研究工时、费用或指数无效");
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

        if(baseTime<=0)return null;
        var bpName = GetTypeName(conn, blueprintTypeId);
        var steps = new List<ResearchStepRow>();
        double totalSec = 0, totalCost = 0;

        for (var lvl = startLevel; lvl < targetLevel; lvl++)
        {
            var deltaBase = (double)ResearchBaseSeconds(baseTime,lvl+1);
            var effSec = deltaBase * timeMultiplier;
            var ptv = eiv * .02 * (deltaBase / baseTime);
            var stepCost = ScienceJobFee(ptv, systemIndexPercent / 100, sccTaxPercent / 100, facilityTaxPercent / 100, alphaTaxPercent / 100);
            totalSec += effSec;
            totalCost += stepCost;
            steps.Add(new ResearchStepRow(lvl, lvl + 1, deltaBase, effSec, stepCost) { Ptv = ptv });
        }

        return new ResearchSimResult(blueprintTypeId, bpName, isTimeEfficiency ? "TE 研究" : "ME 研究", startLevel, targetLevel, totalSec, totalCost, steps){FirstLevelSeconds=baseTime};
    }

    public static IReadOnlyList<InventionOptionRow> SimulateInvention(
        double baseProbability,
        int baseOutputRuns,
        double datacoreAndInstallCost,
        double skillMultiplier,
        int targetManufacturingRuns,
        IReadOnlyDictionary<int, double>? decryptorPrices = null)
    {
        if(!double.IsFinite(baseProbability*skillMultiplier) || baseProbability is <=0 or >1 || skillMultiplier<=0 ||
           !double.IsFinite(datacoreAndInstallCost) || datacoreAndInstallCost<0 || baseOutputRuns<=0 || targetManufacturingRuns<=0)
            throw new ArgumentException("发明概率、成本或流程未知或无效");
        var list = new List<InventionOptionRow>(Decryptors.Count);
        foreach (var d in Decryptors)
        {
            var prob = Math.Min(baseProbability * skillMultiplier * d.ProbMultiplier, 1.0);
            var outRuns = checked(baseOutputRuns + d.RunsMod);
            var outMe = 2 + d.MeMod;
            var outTe = 4 + d.TeMod;
            var decPrice = decryptorPrices?.GetValueOrDefault(d.TypeId) ?? 0;
            bool priced = d.TypeId==0 || (decPrice>0 && double.IsFinite(decPrice));
            var attemptCost = datacoreAndInstallCost + decPrice;
            var expectedPerBpc = attemptCost / prob;
            var neededBpcs = (int)Math.Ceiling(Math.Max(1, targetManufacturingRuns) / (double)outRuns);
            var expectedAttempts = neededBpcs / prob;

            // 达到 >= 95% 成功取得 neededBpcs 张 BPC 所需最少尝试次数（二项分布累求）
            priced &= prob>0 && double.IsFinite(expectedPerBpc*neededBpcs) && double.IsFinite(attemptCost*10000);
            var n95 = FindAttemptsForConfidence(prob, neededBpcs, 0.95, 10000);
            var budget95 = n95 > 0 ? n95 * attemptCost : 0;

            list.Add(new InventionOptionRow(d.Name, d.TypeId, prob * 100.0, outRuns, outMe, outTe, attemptCost, expectedPerBpc, expectedAttempts, n95, budget95){HasPrice=priced});
        }
        return list.OrderByDescending(x=>x.HasPrice).ThenBy(x => x.ExpectedCostPerBpc).ToList();
    }

    private static int FindAttemptsForConfidence(double p, int k, double target, int maxN)
    {
        if (k>maxN) return -1;
        if (p >= 1.0) return k;
        // P(the kth success occurs on trial n). Log space avoids p^k underflow for large orders.
        double logMass=k*Math.Log(p), cumulative=0;
        for(int n=k;n<=maxN;n++)
        {
            cumulative+=Math.Exp(logMass);
            if(cumulative>=target)return n;
            logMass+=Math.Log(n*(1-p)/(n-k+1));
        }
        return -1;
    }

    public IReadOnlyList<ProfitRankRow> ComputeProfitRanking(
        string query = "",
        int me = 0,
        int te = 0,
        double salesTaxPercent = 7.5,
        double brokerFeePercent = 3.0,
        int priceRegionId = 10000002,
        int limit = 200, CancellationToken ct = default,IReadOnlyDictionary<int,int>? activeSkills=null,
        double facilityPercent=.25,double sccPercent=4,bool includeIndex=true,int systemId=30000142,
        Pricing materialMode=Pricing.Auto,Pricing productMode=Pricing.Auto)
    {
        ct.ThrowIfCancellationRequested();
        using var conn = _db.OpenConnection();
        if(!MarketFees.Valid(salesTaxPercent,brokerFeePercent) || !double.IsFinite(facilityPercent+sccPercent) ||
           facilityPercent is <0 or >10.25 || sccPercent<0 || facilityPercent+sccPercent>=100)
            throw new ArgumentException("销售税、经纪费或安装费率无效");
        var index=_industry.Index(systemId,enabled:includeIndex);
        if(!index.Reliable)return [];
        Dictionary<int,List<OrderLevel>>? asks=materialMode is Pricing.Sell or Pricing.Auto?new():null;
        var priceMap = LoadPriceMap(conn,priceRegionId,materialMode,brokerFeePercent,asks);
        var bids=productMode==Pricing.Buy?_db.LoadCurrentOrders(priceRegionId,true,out _):null;
        var outputMap = bids!=null?LoadPriceMap(conn,priceRegionId,Pricing.Custom,0)
            :productMode==materialMode?priceMap:LoadPriceMap(conn,priceRegionId,productMode,0);
        if (priceMap.Count == 0) return [];
        var adjMap = LoadAdjustedPriceMap(conn);
        var craftable = LoadCraftableProducts(conn);

        Func<int,IReadOnlyList<OrderLevel>>? readBids=bids==null?null:id=>bids.GetValueOrDefault(id)??[];
        var bps = _industry.SearchBlueprints(query, int.MaxValue,true);
        var sci=100*index.Rate;
        var rows = new List<ProfitRankRow>();
        foreach (var (bpId, _, act) in bps)
        {
            if (!act.Equals("manufacturing", StringComparison.OrdinalIgnoreCase)) continue;
            ct.ThrowIfCancellationRequested();
            var res = CalculateBlueprint(conn, priceMap, adjMap, craftable, bpId, act, 1, me, te, 0, 0, sci, facilityPercent, sccPercent, salesTaxPercent, productMode==Pricing.Buy?0:brokerFeePercent,outputMap,activeSkills,asks,readBids);
            if (res is null || !res.CanEstimateProfit || res.TotalCost <= 0) continue;
            rows.Add(new ProfitRankRow(
                bpId, res.ProductTypeId, res.ProductName, "",
                res.ProductQuantity, res.MaterialCost, res.TotalCost,
                res.UnitProductPrice, res.NetRevenue, res.Profit, res.RoiPercent, res.IskPerHour));
        }

        return rows.OrderByDescending(r => r.Profit).ThenBy(r=>r.BlueprintTypeId).Take(limit).ToList();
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

    private static Dictionary<int, double> LoadPriceMap(Microsoft.Data.Sqlite.SqliteConnection conn, int regionId,Pricing mode,double procurementFee,Dictionary<int,List<OrderLevel>>? asks=null)
    {
        var map = new Dictionary<int, double>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = mode switch
            {
                Pricing.Adjusted=>"SELECT type_id, adjusted_price FROM current_market_prices WHERE adjusted_price>0",
                Pricing.Average=>"SELECT type_id, average_price FROM current_market_prices WHERE average_price>0",
                _=>"SELECT 0,0 WHERE 0"
            };
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var p = r.GetDouble(1);
                if (p > 0) map[r.GetInt32(0)] = p;
            }
        }
        using (var cmd = conn.CreateCommand())
        {
            var sql=mode switch
            {
                Pricing.Sell or Pricing.Auto when asks!=null=>"SELECT type_id,price,qty,min_volume FROM fresh WHERE is_buy=0 ORDER BY type_id,price,min_volume,order_id",
                Pricing.Sell or Pricing.Auto=>"SELECT type_id,MIN(price) FROM fresh WHERE is_buy=0 GROUP BY type_id",
                Pricing.Buy=>"SELECT type_id,MAX(price) FROM fresh WHERE is_buy=1 GROUP BY type_id",
                Pricing.Midpoint=>"SELECT type_id,(MIN(price) FILTER(WHERE is_buy=0)+MAX(price) FILTER(WHERE is_buy=1))/2.0 FROM fresh GROUP BY type_id HAVING COUNT(DISTINCT is_buy)=2",
                _=>"SELECT 0,0 WHERE 0"
            };
            cmd.CommandText=DealerDb.CurrentOrders+sql;
            cmd.Parameters.AddWithValue("$reg",regionId);
            cmd.Parameters.AddWithValue("$life",MarketFreshness.CurrentSeconds(regionId));
            using var r=cmd.ExecuteReader();
            while(r.Read())
            {
                var id=r.GetInt32(0);
                double p=r.GetDouble(1);
                if(!double.IsFinite(p) || p<=0)continue;
                map.TryAdd(id,p);
                if(asks==null)continue;
                if(!asks.TryGetValue(id,out var book))asks[id]=book=[];
                book.Add(new(p,r.GetInt64(2),r.GetInt64(3)));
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
        if(mode==Pricing.Buy && procurementFee!=0)
            foreach(int id in map.Keys)map[id]*=1+procurementFee/100;
        return map;
    }

    private static Dictionary<int, double> LoadAdjustedPriceMap(Microsoft.Data.Sqlite.SqliteConnection conn)
    {
        var map = new Dictionary<int, double>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT type_id, COALESCE(adjusted_price, 0) FROM current_market_prices;";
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
