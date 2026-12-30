using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「市场贸易 → 合同分析」页面
/// （desktop/dealer_ui/contracts.py + app/dealer/contracts.py）。
/// </summary>
public sealed class ContractsView : UserControl
{
    private const int DefaultScanBatch = 80;
    private const int DefaultSyncMaxPages = 10;
    private const int ContractListLimit = 5000;
    private const int DefaultJitaSystemId = 30000142;

    private const string CategoryAll = "全部";
    private const string CategoryAncient = "挖坟任务";
    private const string CategoryInvented = "发明获得";
    private const string CategoryOriginal = "原本拷贝";
    private const string CategoryUnknown = "未知";
    private const string CategoryMixed = "混合";
    private const string CategoryPending = "待扫描";

    private static readonly string[] BlueprintTitleKeywords =
    [
        "blueprint", "blueprints", "bpc", "blueprint copy", "blueprint copies",
        "copy", "copies", "蓝图", "拷贝", "复制", "图纸"
    ];

    private static readonly IReadOnlyList<RegionOption> Regions =
    [
        new(10000002, "The Forge（吉他 Jita）"),
        new(10000043, "Domain（艾玛 Amarr）"),
        new(10000032, "Sinq Laison（多迪谢 Dodixie）"),
        new(10000030, "Heimatar（伦斯 Rens）"),
        new(10000042, "Metropolis（赫克 Hek）"),
        new(10000003, "Vale of the Silent（欧服工业带）"),
        new(10000016, "Lonetrek（欧服工业带）"),
        new(10000033, "The Citadel（欧服工业带）"),
    ];

    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    private readonly ComboBox _regionCombo = new() { Width = 225, Margin = new Thickness(4, 0, 10, 0) };
    private readonly Button _refreshBtn = new() { Content = "刷新列表并扫描本批", Margin = new Thickness(0, 0, 4, 0) };
    private readonly Button _continueBtn = new() { Content = "继续扫描未处理", Margin = new Thickness(0, 0, 4, 0) };
    private readonly Button _retryBtn = new() { Content = "重试失败", Margin = new Thickness(0, 0, 4, 0) };
    private readonly Button _reanalyzeBtn = new() { Content = "重新分析", Margin = new Thickness(0, 0, 4, 0) };
    private readonly Button _copyIdBtn = new() { Content = "复制合同ID", Margin = new Thickness(0, 0, 4, 0) };
    private readonly Button _helpBtn = new() { Content = "说明" };

    private readonly ComboBox _categoryCombo = new() { Width = 110, Margin = new Thickness(4, 0, 10, 0) };
    private readonly TextBox _searchBox = new() { Width = 260, Margin = new Thickness(4, 0, 4, 0) };
    private readonly Button _filterBtn = new() { Content = "筛选" };

    private readonly TextBlock _scanSummaryText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Text = "正在读取本地缓存..."
    };
    private readonly TextBlock _priceNoteText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Right
    };

    private readonly DataGrid _grid = new() { IsReadOnly=true, CanUserAddRows=false };
    private readonly Button _bidBtn=new(){Content="查最高出价",Visibility=Visibility.Collapsed,VerticalAlignment=VerticalAlignment.Top};
    private readonly Button _fetchItemsBtn = new()
    {
        Content = "拉取物品",
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(8, 0, 0, 0)
    };
    private readonly TextBox _detailText = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Height = 104,
        FontFamily = new FontFamily("Consolas, Microsoft YaHei UI")
    };
    private readonly TextBlock _statusText = new()
    {
        Margin = new Thickness(0, 4, 0, 0),
        TextTrimming = TextTrimming.CharacterEllipsis,
        Text = "就绪"
    };

    private readonly Dictionary<int, HashSet<long>> _failedByRegion = new();
    private readonly Dictionary<int, HashSet<long>> _scannedEmptyByRegion = new();
    private readonly Dictionary<int, DateTimeOffset> _lastListedAt = new();
    private Dictionary<PublicContractRow, ContractAnalysisRow?> _analysisCache = new();

    private List<ContractAnalysisRow> _allRows = [];
    private List<ContractAnalysisRow> _visibleRows = [];
    private bool _hasLoadedOnce;
    private int _refreshVersion;
    private (int,int,int,int,int) _costVersion;
    private long _validThrough;
    private bool QuotesExpired=>DateTimeOffset.UtcNow.ToUnixTimeSeconds()>_validThrough;
    private int FeeKey()
    {
        var p=SettingsView.Calculation(_services,_host.ActiveCharacterId);
        return HashCode.Combine(p.SalesTaxPercent,p.BrokerFeePercent,p.Facility,p.Alpha,p.Scc,p.IncludeJobCost,DateTime.UtcNow.Date);
    }
    private (int,int,int,int,int) CostVersion => (_services.IndustryStore.CostVersion,_services.ExtendedStore.CustomPriceVersion,
        _services.Db.MarketVersion,_services.Config.DefaultOriginRegion,FeeKey());
    private bool _isBusy;
    private bool _suppressSelectionRefresh;

    private sealed record RegionOption(int RegionId, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record CategoryOption(string Label)
    {
        public override string ToString() => Label;
    }

    internal sealed class ContractItemDto
    {
        public int TypeId { get; init; }
        public int Quantity { get; init; }
        public bool IsIncluded { get; init; }
        public bool IsBlueprintCopy { get; init; }
        public int MaterialEfficiency { get; init; }
        public int TimeEfficiency { get; init; }
        public int Runs { get; init; }
    }

    internal sealed class BlueprintDetail
    {
        public int TypeId { get; init; }
        public string Name { get; init; } = "";
        public string Category { get; init; } = CategoryUnknown;
        public int Me { get; init; }
        public int Te { get; init; }
        public int Copies { get; init; }
        public int Runs { get; init; }
        public int TotalRuns { get; init; }
        public double? MaterialCost { get; init; }
        public double? JobCost { get; init; }
        public double? Revenue { get; init; }
        public double TimeSeconds { get; init; }
        public double? InventionCost { get; init; }
        public double? BpoPrice { get; init; }
        public bool HasFormula { get; init; }
    }

    internal sealed class ContractAnalysisRow
    {
        public long ContractId { get; init; }
        public int RegionId { get; init; }
        public string Title { get; init; } = "";
        public string Type { get; init; } = "";
        public double ContractPrice { get; init; }
        public string PriceLabel {get;init;}="";
        public double Volume { get; init; }
        public double Collateral { get; init; }
        public string DateIssued { get; init; } = "";
        public string DateExpired { get; init; } = "";
        public string ItemsJson { get; init; } = "[]";
        public bool IsPending { get; init; }

        public string BlueprintNames { get; init; } = "-";
        public List<BlueprintDetail> Blueprints { get; init; } = [];
        public string Category { get; init; } = CategoryPending;
        public HashSet<string> Categories { get; init; } = [];
        public string MeTe { get; init; } = "-";
        public int BpcCount { get; init; }
        public int Runs { get; init; }
        public int OtherItemCount { get; init; }

        public double? MaterialCost { get; init; }
        public double? JobCost { get; init; }
        public double? TotalCost { get; init; }
        public double? Revenue { get; init; }
        public double? Profit { get; init; }
        public double? ProfitRate { get; init; }
        public double ProfitRateSort => ProfitRate ?? double.NegativeInfinity;
        public string Comment { get; init; } = "";

        public string RunsText => Runs > 0 ? Runs.ToString(CultureInfo.InvariantCulture) : "-";
        public string PriceText => PriceLabel.Length>0?PriceLabel:FormatCompact(ContractPrice);
        public string MaterialsText => MaterialCost.HasValue ? FormatCompact(MaterialCost.Value) : "-";
        public string JobText => JobCost.HasValue ? FormatCompact(JobCost.Value) : "-";
        public string TotalText => TotalCost.HasValue ? FormatCompact(TotalCost.Value) : "-";
        public string RevenueText => Revenue.HasValue ? FormatCompact(Revenue.Value) : "-";
        public string ProfitText => Profit.HasValue ? FormatCompact(Profit.Value) : "-";
        public string MarginText => ProfitRate.HasValue ? FormatPercent(ProfitRate.Value) : "-";
        public string ExpiresText => FormatShortTime(DateExpired);
    }

    private sealed class ScanStats
    {
        public int Total { get; init; }
        public int Candidates { get; init; }
        public int Scanned { get; init; }
        public int Pending { get; init; }
        public int Failed { get; init; }
        public int BpcContracts { get; init; }
        public DateTimeOffset? LastListedAt { get; init; }
    }

    internal sealed class AnalysisContext : IDisposable
    {
        private readonly SqliteConnection? _conn;
        private readonly Dictionary<int, string> _typeNames = new();
        private readonly Dictionary<int,List<OrderLevel>> _asks=[];
        public long ValidThrough {get;}
        private readonly Dictionary<int, double> _adjustedPrices = new();
        private readonly Dictionary<int, double> _averagePrices = new();
        private readonly Dictionary<int, double> _customPrices;
        private readonly DesktopServices _app;
        private readonly double _saleFactor;
        private readonly Dictionary<int, (int BaseTime, List<(int TypeId, long Qty)> Materials, List<(int TypeId, long Qty)> Products)> _mfgCache = new();
        private readonly Dictionary<int, (int BaseTime, List<(int TypeId, long Qty)> Materials, List<(int TypeId, long Qty, double Probability)> Products)> _invActivityCache = new();
        private readonly Dictionary<int, List<(int SourceBpId, long Qty, double Probability)>> _invSourcesByProduct = new();
        private readonly Dictionary<int, double?> _invCostCache = new();
        private readonly HashSet<int> _hasMfgChecked = [];
        private readonly HashSet<int> _hasInvChecked = [];
        private readonly Dictionary<int, int?> _marketGroupCache = new();

        public string CostNote { get; }
        private readonly bool _mfgKnown,_invKnown;
        public double MfgCostIndex { get; }
        private readonly double _alphaTax;
        public double InvCostIndex { get; }
        public double FacilityTax { get; } = 0.0025;
        public double SccTax { get; } = 0.04;
        public bool HasSde { get; }

        public AnalysisContext(DesktopServices services, int priceRegionId,long? pilot=null)
        {
            _app=services;
            var prefs=SettingsView.Calculation(services,pilot);
            _saleFactor=1-(prefs.SalesTaxPercent+prefs.BrokerFeePercent)/100;
            FacilityTax=prefs.Facility/100;
            _alphaTax=prefs.Alpha/100;
            SccTax=prefs.Scc/100;
            _customPrices = services.ExtendedStore.GetCustomPriceMap();
            var mfg=services.IndustryStore.Index(DefaultJitaSystemId,enabled:prefs.IncludeJobCost);
            var inv=services.IndustryStore.Index(DefaultJitaSystemId,"invention",prefs.IncludeJobCost);
            MfgCostIndex=mfg.Rate;
            InvCostIndex=inv.Rate;
            _mfgKnown=mfg.Reliable;
            _invKnown=inv.Reliable;
            CostNote=$"成品挂卖扣费 {1-_saleFactor:P3} · {mfg.Label} · {inv.Label} · {prefs.JobTaxLabel} · 材料按整单预算，手工价优先 · 自研发明按目标图估费，按使用流程摊销，购入拷贝不另扣发明费";

            try
            {
                var cs = new SqliteConnectionStringBuilder
                {
                    DataSource = services.Db.DbPath,
                    Mode = SqliteOpenMode.ReadOnly
                }.ToString();
                _conn = new SqliteConnection(cs);
                _conn.Open();

                HasSde = TableExists("sde_blueprint_activities") && TableExists("sde_types");

                long dailyThrough=long.MaxValue;
                if (TableExists("market_prices"))
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "SELECT type_id, adjusted_price, average_price, updated_at FROM current_market_prices;";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var tid = r.GetInt32(0);
                        dailyThrough=Math.Min(dailyThrough,r.GetInt64(3)+MarketFreshness.DailySeconds);
                        if (!r.IsDBNull(1)) _adjustedPrices[tid] = r.GetDouble(1);
                        if (!r.IsDBNull(2)) _averagePrices[tid] = r.GetDouble(2);
                    }
                }

                _asks=services.Db.LoadCurrentOrders(priceRegionId,false,out long validThrough);
                ValidThrough=Math.Min(validThrough,dailyThrough);

                if (TableExists("sde_activity_products"))
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "SELECT blueprint_type_id, product_type_id, quantity, probability FROM sde_activity_products WHERE activity = 'invention';";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var srcBp = r.GetInt32(0);
                        var prodTid = r.GetInt32(1);
                        var qty = r.GetInt64(2);
                        var prob = r.IsDBNull(3) ? 0 : r.GetDouble(3);
                        if (!_invSourcesByProduct.TryGetValue(prodTid, out var list))
                        {
                            list = [];
                            _invSourcesByProduct[prodTid] = list;
                        }
                        list.Add((srcBp, qty, prob));
                    }
                }
            }
            catch
            {
                // 若只读连接失败则降级为仅显示合同基础信息
                HasSde = false;
            }
        }

        public void Dispose() => _conn?.Dispose();

        private bool TableExists(string name)
        {
            if (_conn is null) return false;
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n LIMIT 1;";
            cmd.Parameters.AddWithValue("$n", name);
            return cmd.ExecuteScalar() is not null;
        }

        public string GetTypeName(int typeId)
        {
            if (typeId <= 0) return "未知物品";
            if (_typeNames.TryGetValue(typeId, out var cached)) return cached;
            var fallback = $"蓝图 {typeId}";
            if (_conn is null || !HasSde)
            {
                _typeNames[typeId] = fallback;
                return fallback;
            }
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT name_zh, name_en, market_group_id FROM sde_types WHERE type_id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", typeId);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                var zh = r.IsDBNull(0) ? "" : r.GetString(0);
                var en = r.IsDBNull(1) ? "" : r.GetString(1);
                var mg = r.IsDBNull(2) ? (int?)null : r.GetInt32(2);
                _marketGroupCache[typeId] = mg;
                var name = !string.IsNullOrWhiteSpace(zh) ? zh : (!string.IsNullOrWhiteSpace(en) ? en : fallback);
                _typeNames[typeId] = name;
                return name;
            }
            _marketGroupCache[typeId] = null;
            _typeNames[typeId] = fallback;
            return fallback;
        }

        public double UnitPrice(int typeId)
        {
            if (typeId <= 0) return 0;
            if (_customPrices.TryGetValue(typeId, out var cp) && cp > 0) return cp;
            if (_asks.TryGetValue(typeId,out var book))return book[0].Price;
            if (_averagePrices.TryGetValue(typeId, out var avg) && avg > 0) return avg;
            if (_adjustedPrices.TryGetValue(typeId, out var adj) && adj > 0) return adj;
            return 0;
        }

        private string ClassifyBlueprint(int bpTypeId)
        {
            if (_invSourcesByProduct.ContainsKey(bpTypeId))
                return CategoryInvented;

            _ = GetTypeName(bpTypeId);
            var hasMarketGroup = _marketGroupCache.TryGetValue(bpTypeId, out var mg) && mg.HasValue && mg.Value > 0;
            var hasMarketPrice = _asks.ContainsKey(bpTypeId)
                                 || (_averagePrices.TryGetValue(bpTypeId, out var avg) && avg > 0)
                                 || (_adjustedPrices.TryGetValue(bpTypeId, out var adj) && adj > 0);
            if (hasMarketGroup || hasMarketPrice)
                return CategoryOriginal;

            return HasSde ? CategoryAncient : CategoryUnknown;
        }

        private bool TryGetManufacturing(int bpTypeId, out (int BaseTime, List<(int TypeId, long Qty)> Materials, List<(int TypeId, long Qty)> Products) mfg)
        {
            if (_mfgCache.TryGetValue(bpTypeId, out mfg))
                return true;
            if (_hasMfgChecked.Contains(bpTypeId) || _conn is null || !HasSde)
            {
                mfg = default;
                return false;
            }
            _hasMfgChecked.Add(bpTypeId);

            int baseTime;
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT time_seconds FROM sde_blueprint_activities WHERE blueprint_type_id = $bp AND activity = 'manufacturing' LIMIT 1;";
                cmd.Parameters.AddWithValue("$bp", bpTypeId);
                var scalar = cmd.ExecuteScalar();
                if (scalar is null || scalar is DBNull)
                {
                    mfg = default;
                    return false;
                }
                baseTime = Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
                if(baseTime<=0)return false;
            }

            var mats = new List<(int TypeId, long Qty)>();
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT material_type_id, quantity FROM sde_activity_materials WHERE blueprint_type_id = $bp AND activity = 'manufacturing';";
                cmd.Parameters.AddWithValue("$bp", bpTypeId);
                using var r = cmd.ExecuteReader();
                while (r.Read()) mats.Add((r.GetInt32(0), r.GetInt64(1)));
            }

            var prods = new List<(int TypeId, long Qty)>();
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT p.product_type_id,p.quantity,COALESCE(p.probability,1),t.published
                    FROM sde_activity_products p LEFT JOIN sde_types t ON p.product_type_id=t.type_id
                    WHERE p.blueprint_type_id=$bp AND p.activity='manufacturing';
                    """;
                cmd.Parameters.AddWithValue("$bp", bpTypeId);
                using var r = cmd.ExecuteReader();
                while(r.Read())
                {
                    if(r.GetDouble(2)!=1 || (!r.IsDBNull(3) && !r.GetBoolean(3)))return false;
                    prods.Add((r.GetInt32(0), r.GetInt64(1)));
                }
            }

            if(mats.Count==0 || mats.Any(x=>x.Qty<=0) || prods.Count!=1 || prods[0].Qty<=0)return false;
            mfg = (baseTime, mats, prods);
            _mfgCache[bpTypeId] = mfg;
            return true;
        }

        private bool TryGetInventionActivity(int sourceBpId, out (int BaseTime, List<(int TypeId, long Qty)> Materials, List<(int TypeId, long Qty, double Probability)> Products) inv)
        {
            if (_invActivityCache.TryGetValue(sourceBpId, out inv))
                return true;
            if (_hasInvChecked.Contains(sourceBpId) || _conn is null || !HasSde)
            {
                inv = default;
                return false;
            }
            _hasInvChecked.Add(sourceBpId);

            int baseTime;
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT time_seconds FROM sde_blueprint_activities WHERE blueprint_type_id = $bp AND activity = 'invention' LIMIT 1;";
                cmd.Parameters.AddWithValue("$bp", sourceBpId);
                var scalar = cmd.ExecuteScalar();
                if (scalar is null || scalar is DBNull)
                {
                    inv = default;
                    return false;
                }
                baseTime = Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
            }

            var mats = new List<(int TypeId, long Qty)>();
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT material_type_id, quantity FROM sde_activity_materials WHERE blueprint_type_id = $bp AND activity = 'invention';";
                cmd.Parameters.AddWithValue("$bp", sourceBpId);
                using var r = cmd.ExecuteReader();
                while (r.Read()) mats.Add((r.GetInt32(0), r.GetInt64(1)));
            }

            var prods = new List<(int TypeId, long Qty, double Probability)>();
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT product_type_id, quantity, probability FROM sde_activity_products WHERE blueprint_type_id = $bp AND activity = 'invention';";
                cmd.Parameters.AddWithValue("$bp", sourceBpId);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    prods.Add((r.GetInt32(0), r.GetInt64(1), r.IsDBNull(2) ? 0 : r.GetDouble(2)));
                }
            }

            inv = (baseTime, mats, prods);
            _invActivityCache[sourceBpId] = inv;
            return true;
        }

        private double? EstimateInventionCost(int bpTypeId, int targetRuns)
        {
            targetRuns = Math.Max(1, targetRuns);
            if (_invCostCache.TryGetValue(bpTypeId, out var cached))
                return cached.HasValue ? cached.Value * targetRuns : null;

            if (!_invSourcesByProduct.TryGetValue(bpTypeId, out var sources) || sources.Count == 0)
            {
                _invCostCache[bpTypeId] = null;
                return null;
            }

            double? bestPerRun = null;
            foreach (var (sourceBpId, srcQty, srcProb) in sources)
            {
                if (!TryGetInventionActivity(sourceBpId, out var inv)) continue;
                var target = inv.Products.FirstOrDefault(p => p.TypeId == bpTypeId);
                if(!double.IsFinite(srcProb) || srcProb is <=0 or >1 || target.Qty is <=0 or >int.MaxValue || _app.IndustryStore.InventionBasis(sourceBpId,bpTypeId) is not double basis)continue;
                var prob=srcProb;
                var runsPerSuccess = Math.Max(1, target.Qty > 0 ? (int)target.Qty : (int)srcQty);

                if(inv.Materials.Count==0 || inv.Materials.Any(x=>UnitPrice(x.Item1)<=0))continue;
                double matCost = 0;
                foreach (var (matId, matQty) in inv.Materials)
                {
                    matCost += UnitPrice(matId) * matQty;
                }
                var jobCost = IndustryEngine.ScienceJobFee(basis,InvCostIndex,SccTax,FacilityTax,_alphaTax);
                var totalAttempt = matCost + jobCost;
                var perRun = totalAttempt / prob / runsPerSuccess;
                if (double.IsFinite(perRun*targetRuns) && (!bestPerRun.HasValue || perRun < bestPerRun.Value))
                    bestPerRun = perRun;
            }

            _invCostCache[bpTypeId] = bestPerRun;
            return bestPerRun.HasValue ? bestPerRun.Value * targetRuns : null;
        }

        public ContractAnalysisRow? Analyze(PublicContractRow contract, IReadOnlyList<ContractItemDto> items)
        {
            var bpcItems = items.Where(i => i.IsIncluded && i.IsBlueprintCopy).ToList();
            if (bpcItems.Count == 0)
                return null;

            bool incomplete=bpcItems.Any(i=>i.Runs<=0 || i.MaterialEfficiency is <0 or >10 || i.TimeEfficiency is <0 or >20 || i.Quantity<=0);
            // Each copy rounds separately. All copies in this contract share the same sell orders.
            var needs=new Dictionary<int,long>();
            if(!incomplete)
                foreach(var copy in bpcItems)
                    if(TryGetManufacturing(copy.TypeId,out var recipe))
                        foreach(var (id,qty) in recipe.Materials)
                            needs[id]=checked(needs.GetValueOrDefault(id)+IndustryEngine.CalcRequiredMaterial(qty,copy.Runs,copy.MaterialEfficiency,0,false)*copy.Quantity);
            var costs=new Dictionary<int,double>();
            foreach(var (id,qty) in needs)
            {
                var manual=_customPrices.GetValueOrDefault(id);
                if(manual>0 && double.IsFinite(manual))costs[id]=manual;
                else if(_asks.TryGetValue(id,out var book) && AppraisalService.BudgetUnitPrice(book,qty) is double price)
                    costs[id]=price;
            }
            bool covered=needs.Count==costs.Count;
            bool saleKnown=true;
            var details = new List<BlueprintDetail>();
            foreach (var item in bpcItems)
            {
                if(item.Runs<=0 || item.MaterialEfficiency is <0 or >10 || item.TimeEfficiency is <0 or >20 || item.Quantity<=0)
                {
                    details.Add(new BlueprintDetail{Name=GetTypeName(item.TypeId),Category="参数待核",Me=-1,Te=-1,Copies=item.Quantity});
                    continue;
                }
                var copies = item.Quantity;
                var runs = item.Runs;
                var totalRuns = checked(runs * copies);
                var me = Math.Clamp(item.MaterialEfficiency, 0, 10);
                var te = Math.Clamp(item.TimeEfficiency, 0, 20);
                var name = GetTypeName(item.TypeId);
                var category = ClassifyBlueprint(item.TypeId);

                if (TryGetManufacturing(item.TypeId, out var mfg))
                {
                    bool priced=mfg.Materials.Count>0 && mfg.Materials.All(x=>UnitPrice(x.Item1)>0);
                    bool hasOutput=mfg.Products.Count>0 && mfg.Products.All(x=>UnitPrice(x.Item1)>0);
                    saleKnown &= mfg.Products.All(x=>_customPrices.GetValueOrDefault(x.Item1)>0 || _asks.ContainsKey(x.Item1));
                    double matCost = 0;
                    var rate=MfgCostIndex+FacilityTax+_alphaTax+SccTax;
                    double? eiv = 0;
                    foreach (var (matId, baseQty) in mfg.Materials)
                    {
                        var reqQty = checked(IndustryEngine.CalcRequiredMaterial(baseQty, runs, me, 0, false)*copies);
                        matCost += costs.GetValueOrDefault(matId,UnitPrice(matId)) * reqQty;
                        if(rate>0)
                        {
                            var adjusted=_adjustedPrices.GetValueOrDefault(matId);
                            eiv=adjusted>0?eiv+adjusted*baseQty*totalRuns:null;
                        }
                    }
                    var jobCost = eiv * rate;
                    double revenue = 0;
                    foreach (var (prodId, prodQty) in mfg.Products)
                        revenue += UnitPrice(prodId) * prodQty * totalRuns;

                    var teFactor = Math.Max(0.0, 1.0 - te / 100.0);
                    var timeSeconds = mfg.BaseTime * (double)totalRuns * teFactor;
                    double? invCost = _invKnown && category == CategoryInvented ? EstimateInventionCost(item.TypeId, totalRuns) : null;
                    double? bpoPrice = category == CategoryOriginal ? UnitPrice(item.TypeId) * copies : null;

                    details.Add(new BlueprintDetail
                    {
                        TypeId = item.TypeId,
                        Name = name,
                        Category = category,
                        Me = me,
                        Te = te,
                        Copies = copies,
                        Runs = runs,
                        TotalRuns = totalRuns,
                        MaterialCost = priced ? matCost : null,
                        JobCost = _mfgKnown && priced ? jobCost : null,
                        Revenue = hasOutput ? revenue*_saleFactor : null,
                        TimeSeconds = timeSeconds,
                        InventionCost = invCost,
                        BpoPrice = bpoPrice,
                        HasFormula = true
                    });
                }
                else
                {
                    details.Add(new BlueprintDetail
                    {
                        TypeId = item.TypeId,
                        Name = name,
                        Category = category,
                        Me = me,
                        Te = te,
                        Copies = copies,
                        Runs = runs,
                        TotalRuns = totalRuns,
                        HasFormula = false
                    });
                }
            }

            if (details.Count == 0)
                return null;

            var categorySet = details.Select(d => d.Category).ToHashSet();
            var categoryLabel = categorySet.Count == 1 ? categorySet.First() : CategoryMixed;
            var meTeSet = details.Select(d => (d.Me, d.Te)).Distinct().ToList();
            var meTeLabel = incomplete?"待核":meTeSet.Count == 1 ? $"{meTeSet[0].Me}/{meTeSet[0].Te}" : "多种";

            var distinctNames = new List<string>();
            foreach (var d in details)
            {
                if (!distinctNames.Contains(d.Name))
                    distinctNames.Add(d.Name);
            }
            var nameSummary = string.Join(" + ", distinctNames.Take(3)) + (distinctNames.Count > 3 ? " 等" : "");
            var otherCount = items.Count(i => !i.IsBlueprintCopy && i.Quantity > 0);
            double? matSum = details.All(d=>d.MaterialCost.HasValue) ? details.Sum(d=>d.MaterialCost) : null;
            double? jobSum = details.All(d=>d.JobCost.HasValue) ? details.Sum(d=>d.JobCost) : null;
            double? revSum = details.All(d=>d.Revenue.HasValue) ? details.Sum(d=>d.Revenue) : null;
            bool requiresItems=items.Any(i=>!i.IsIncluded);
            double? totalCost = requiresItems || incomplete || !covered ? null : contract.Acquisition + matSum + jobSum;
            double? profit = saleKnown ? revSum - totalCost : null;
            if(profit.HasValue && !double.IsFinite(profit.Value))profit=null;
            double? profitRate = totalCost>0 ? profit/totalCost : null;

            var invCostSum = details.All(d=>d.InventionCost>0) ? details.Sum(d=>d.InventionCost!.Value) : 0;
            var bpoPriceSum = details.All(d=>d.BpoPrice>0) ? details.Sum(d=>d.BpoPrice!.Value) : 0;

            string comment;
            if(incomplete)comment="BPC 流程或 ME/TE 待核，暂停估值";
            else if(!contract.Acquisition.HasValue)comment=contract.Auction?"竞拍无买断价，最终成本未知，可查询公开出价":"合同价格未知";
            else if (requiresItems)
                comment="合同要求交付物品，未估算利润";
            else if (details.Any(d=>!d.HasFormula))
                comment="缺少有效的 SDE 制造配方，未估算利润";
            else if (!covered || !saleKnown)
                comment=(!covered?"材料缺价、过期或供给不足。":"")+(!saleKnown?"成品卖价缺失或过期。":"")+"分项仅供参考，暂停利润";
            else if (!profit.HasValue)
                comment=_mfgKnown?"材料、调整价或产品缺价或过期，未估算利润":"制造指数待核，缺价或示例均不计利润";
            else if (categoryLabel == CategoryAncient)
            {
                var ratio = totalCost.HasValue && totalCost.Value > 0 ? contract.Acquisition.GetValueOrDefault() / totalCost.Value * 100.0 : 0.0;
                comment = $"蓝图成本占总成本 {ratio:0.00}%";
            }
            else if (categoryLabel == CategoryInvented)
            {
                comment = invCostSum > 0
                    ? $"发明摊销 {invCostSum:N2} ISK，合同约为 {contract.Acquisition.GetValueOrDefault() / invCostSum * 100.0:0.00}%（未计T1拷贝）"
                    : "发明摊销待核";
            }
            else if (categoryLabel == CategoryOriginal)
            {
                comment = bpoPriceSum > 0
                    ? $"约原图价 {contract.Acquisition.GetValueOrDefault() / bpoPriceSum * 100.0:0.00}%"
                    : "原图价未知";
            }
            else if (categoryLabel == CategoryMixed)
            {
                comment = "混合类别，见明细";
            }
            else
            {
                comment = "类别未知";
            }

            return new ContractAnalysisRow
            {
                ContractId = contract.ContractId,
                RegionId = contract.RegionId,
                Title = contract.Title,
                Type = contract.Type,
                ContractPrice = contract.Acquisition??0, PriceLabel=PriceLabel(contract),
                Volume = contract.Volume,
                Collateral = contract.Collateral,
                DateIssued = contract.DateIssued,
                DateExpired = contract.DateExpired,
                ItemsJson = contract.ItemsJson,
                IsPending = false,
                BlueprintNames = nameSummary,
                Blueprints = details,
                Category = categoryLabel,
                Categories = categorySet,
                MeTe = meTeLabel,
                BpcCount = details.Sum(d => d.Copies),
                Runs = incomplete?0:details.Sum(d => d.TotalRuns),
                OtherItemCount = otherCount,
                MaterialCost = matSum,
                JobCost = jobSum,
                TotalCost = totalCost,
                Revenue = revSum,
                Profit = profit,
                ProfitRate = profitRate,
                Comment = (contract.Auction?"拍卖 · 报价 "+(contract.PriceKnown?FormatIsk(contract.Price):"未知")+"，出价另查 · ":"")+comment
            };
        }

        public string BuildNonBpcItemsDetail(PublicContractRow contract, IReadOnlyList<ContractItemDto> items)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"合同 #{contract.ContractId} ｜ {(string.IsNullOrWhiteSpace(contract.Title) ? "(无标题)" : contract.Title)}");
            sb.AppendLine($"类型：{OrDash(contract.Type)} ｜ 价格：{PriceLabel(contract)} ｜ 到期：{OrDash(contract.DateExpired)} ｜ 内容：0 张 BPC / {items.Count} 行普通物品");
            sb.AppendLine();
            if (items.Count == 0)
            {
                sb.AppendLine("物品明细：ESI 返回为空数组 []（无物品明细）。");
            }
            else
            {
                sb.AppendLine("物品明细：");
                foreach (var item in items.Take(60))
                {
                    var name = GetTypeName(item.TypeId);
                    var flag = item.IsIncluded ? "包含" : "需要";
                    sb.AppendLine($"  • {name}（ID: {item.TypeId}） × {item.Quantity:N0} ｜ {flag}");
                }
                if (items.Count > 60)
                    sb.AppendLine($"  … 其余 {items.Count - 60} 项已省略");
            }
            return sb.ToString().TrimEnd();
        }
    }

    public ContractsView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        InitControls();
        BuildLayout();
        WireEvents();

        Loaded += (_, _) =>
        {
            if ((!_hasLoadedOnce || _costVersion!=CostVersion || QuotesExpired) && !_isBusy)
                RefreshData();
        };
    }

    public void RefreshData()
    {
        _analysisCache.Clear();
        _hasLoadedOnce = true;
        _ = RefreshResultsAsync();
    }

    private void InitControls()
    {
        foreach (var r in Regions)
            _regionCombo.Items.Add(r);

        var defaultRegion = _services.Config.DefaultOriginRegion;
        _regionCombo.SelectedItem = Regions.FirstOrDefault(r => r.RegionId == defaultRegion) ?? Regions[0];

        _categoryCombo.Items.Add(new CategoryOption(CategoryAll));
        _categoryCombo.Items.Add(new CategoryOption(CategoryAncient));
        _categoryCombo.Items.Add(new CategoryOption(CategoryInvented));
        _categoryCombo.Items.Add(new CategoryOption(CategoryOriginal));
        _categoryCombo.SelectedIndex = 0;

        _refreshBtn.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        _priceNoteText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _priceNoteText.Text = $"参考价格星域：{GetPriceRegionName()}（本地物价缓存）";
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        _detailText.Text = "正在读取本地缓存...";
    }

    private void BuildLayout()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: 顶部工具栏（对照 desktop/dealer_ui/contracts.py L74-97）
        var topBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        topBar.Children.Add(MakeLabel("合同星域"));
        topBar.Children.Add(_regionCombo);
        topBar.Children.Add(_refreshBtn);
        topBar.Children.Add(_continueBtn);
        topBar.Children.Add(_retryBtn);
        topBar.Children.Add(_reanalyzeBtn);
        topBar.Children.Add(_copyIdBtn);
        topBar.Children.Add(_helpBtn);
        Grid.SetRow(topBar, 0);
        root.Children.Add(topBar);

        // Row 1: 筛选栏（对照 desktop/dealer_ui/contracts.py L99-115）
        var filterBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        filterBar.Children.Add(MakeLabel("类型过滤"));
        filterBar.Children.Add(_categoryCombo);
        filterBar.Children.Add(MakeLabel("搜索"));
        filterBar.Children.Add(_searchBox);
        filterBar.Children.Add(_filterBtn);
        var hint = new TextBlock
        {
            Text = "（标题 / 蓝图名 / 合同ID）",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        filterBar.Children.Add(hint);
        Grid.SetRow(filterBar, 1);
        root.Children.Add(filterBar);

        // Row 2: 扫描状态 GroupBox（对照 desktop/dealer_ui/contracts.py L117-125）
        var summaryBox = new GroupBox { Header = "扫描状态", Margin = new Thickness(0, 0, 0, 6) };
        var summaryDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_priceNoteText, Dock.Right);
        summaryDock.Children.Add(_priceNoteText);
        summaryDock.Children.Add(_scanSummaryText);
        summaryBox.Content = summaryDock;
        Grid.SetRow(summaryBox, 2);
        root.Children.Add(summaryBox);

        // Row 3: 合同结果表（15 列严格 1:1 对照 desktop/dealer_ui/contracts.py L127-149）
        BuildGridColumns();
        Grid.SetRow(_grid, 3);
        root.Children.Add(_grid);

        // Row 4: 底部「合同详情」GroupBox（对照 desktop/dealer_ui/contracts.py L151-154，支持按钮按需拉取物品）
        var detailBox = new Expander { IsExpanded = false, Header = "合同详情", Margin = new Thickness(0, 6, 0, 0) };
        var detailDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_fetchItemsBtn, Dock.Right);
        detailDock.Children.Add(_fetchItemsBtn);
        DockPanel.SetDock(_bidBtn,Dock.Right);
        detailDock.Children.Add(_bidBtn);
        detailDock.Children.Add(_detailText);
        detailBox.Content = detailDock;
        _grid.MouseDoubleClick += (_, _) =>
        {
            if (_grid.SelectedItem is ContractAnalysisRow) detailBox.IsExpanded = true;
        };
        detailBox.SizeChanged += (_, _) => root.MinHeight = 285 + detailBox.ActualHeight;
        Grid.SetRow(detailBox, 4);
        root.Children.Add(detailBox);

        // Row 5: 状态文本
        Grid.SetRow(_statusText, 5);
        root.Children.Add(_statusText);

        BusinessWorkspace.PairFields(topBar);
        BusinessWorkspace.PairFields(filterBar);
        BusinessWorkspace.Band(root, topBar, filterBar);
        Content = root;
    }

    private void BuildGridColumns()
    {
        var leftStyle = CreateAlignedTextStyle(TextAlignment.Left);
        var centerStyle = CreateAlignedTextStyle(TextAlignment.Center);
        var rightStyle = CreateAlignedTextStyle(TextAlignment.Right);

        _grid.Columns.Clear();
        _grid.Columns.Add(MakeColumn("合同ID", "ContractId", "ContractId", 95, rightStyle));
        _grid.Columns.Add(MakeColumn("合同标题", "Title", "Title", 200, leftStyle));
        _grid.Columns.Add(MakeColumn("蓝图", "BlueprintNames", "BlueprintNames", 220, leftStyle));
        _grid.Columns.Add(MakeColumn("类型", "Category", "Category", 80, leftStyle));
        _grid.Columns.Add(MakeColumn("ME/TE", "MeTe", "MeTe", 65, centerStyle));
        _grid.Columns.Add(MakeColumn("总流程", "RunsText", "Runs", 70, rightStyle));
        _grid.Columns.Add(MakeColumn("取得价", "PriceText", "ContractPrice", 100, rightStyle));
        _grid.Columns.Add(MakeColumn("材料成本", "MaterialsText", "MaterialCost", 105, rightStyle));
        _grid.Columns.Add(MakeColumn("制造费", "JobText", "JobCost", 90, rightStyle));
        _grid.Columns.Add(MakeColumn("总成本", "TotalText", "TotalCost", 105, rightStyle));
        _grid.Columns.Add(MakeColumn("产品价值", "RevenueText", "Revenue", 105, rightStyle));
        _grid.Columns.Add(MakeColumn("利润", "ProfitText", "Profit", 105, rightStyle));
        _grid.Columns.Add(MakeColumn("利润率", "MarginText", "ProfitRateSort", 75, rightStyle));
        _grid.Columns.Add(MakeColumn("评论", "Comment", "Comment", 215, leftStyle));
        _grid.Columns.Add(MakeColumn("到期", "ExpiresText", "DateExpired", 100, centerStyle));
    }

    private void WireEvents()
    {
        _regionCombo.SelectionChanged += (_, _) =>
        {
            if (!_hasLoadedOnce) return;
            _allRows = [];
            _scanSummaryText.Text = "";
            ApplyFilter();
            _ = RefreshResultsAsync();
        };
        _refreshBtn.Click += async (_, _) => await RefreshListAndScanAsync();
        _continueBtn.Click += async (_, _) => await ContinueScanAsync();
        _retryBtn.Click += (_, _) => RetryFailed();
        _reanalyzeBtn.Click += (_, _) => Reanalyze();
        _copyIdBtn.Click += (_, _) => CopySelectedContractId();
        _helpBtn.Click += (_, _) => ShowHelp();

        _categoryCombo.SelectionChanged += (_, _) => ApplyFilter();
        _filterBtn.Click += (_, _) => ApplyFilter();
        BusinessWorkspace.BindSearch(this, _searchBox);
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ApplyFilter();
                e.Handled = true;
            }
        };

        _grid.LoadingRow += OnGridLoadingRow;
        _grid.SelectionChanged += (_, _) =>
        {
            if (!_suppressSelectionRefresh)
                ShowSelectedDetail();
        };
        _grid.MouseDoubleClick += async (_, _) =>
        {
            if (_grid.SelectedItem is ContractAnalysisRow)
                await FetchSelectedContractItemsAsync();
        };

        _bidBtn.Click+=async (_,_)=>{
            if(_grid.SelectedItem is not ContractAnalysisRow {Type:"auction"} row || _isBusy)return;
            SetBusy(true);
            try
            {
                string? result=null;
                await _host.RunReadAsync("查询公开拍卖出价",async (progress,ct)=>{
                    var bid=await _services.Extended.HighestBidAsync(row.ContractId,ct);
                    result=bid.HasValue?$"公开最高出价 {FormatIsk(bid.Value)} ISK":"公开记录暂未见出价";
                },resourceKey:$"bid:{row.ContractId}");
                if(result!=null && ReferenceEquals(row,_grid.SelectedItem))
                {
                    ShowSelectedDetail();
                    _detailText.Text=$"{result} · {DateTime.UtcNow:HH:mm} UTC · 仅供参考，不作为成交价\n"+_detailText.Text;
                }
            }
            finally{SetBusy(false);}
        };
        _fetchItemsBtn.Click += async (_, _) => await FetchSelectedContractItemsAsync();
    }

    private void OnGridLoadingRow(object? sender, DataGridRowEventArgs e)
    {
        if (e.Row.Item is not ContractAnalysisRow row) return;
        if (row.Profit.HasValue)
        {
            e.Row.SetResourceReference(
                Control.ForegroundProperty,
                row.Profit.Value >= 0 ? "PositiveBrush" : "DangerBrush");
        }
        else if (row.IsPending)
        {
            e.Row.SetResourceReference(Control.ForegroundProperty, "TextMutedBrush");
        }
        else
        {
            e.Row.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        }
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        _refreshBtn.IsEnabled = !busy;
        _continueBtn.IsEnabled = !busy;
        _retryBtn.IsEnabled = !busy;
        _reanalyzeBtn.IsEnabled = !busy;
        _fetchItemsBtn.IsEnabled = _bidBtn.IsEnabled = !busy;
        _regionCombo.IsEnabled = !busy;
    }

    private int GetSelectedRegionId() =>
        (_regionCombo.SelectedItem as RegionOption)?.RegionId ?? _services.Config.DefaultOriginRegion;

    private string GetSelectedRegionName() =>
        (_regionCombo.SelectedItem as RegionOption)?.Name ?? GetSelectedRegionId().ToString(CultureInfo.InvariantCulture);

    private string GetPriceRegionName()
    {
        var rid = _services.Config.DefaultOriginRegion;
        return Regions.FirstOrDefault(r => r.RegionId == rid)?.Name ?? rid.ToString(CultureInfo.InvariantCulture);
    }

    private async Task RefreshResultsAsync()
    {
        var regionId = GetSelectedRegionId();
        var priceRegionId = _services.Config.DefaultOriginRegion;
        var failedSet = new HashSet<long>(GetFailedSet(regionId));
        var emptySet = new HashSet<long>(GetScannedEmptySet(regionId));
        var lastListed = _lastListedAt.TryGetValue(regionId, out var ts) ? ts : (DateTimeOffset?)null;
        int request=++_refreshVersion;
        var pilot=_host.ActiveCharacterId;
        var costVersion=CostVersion;
        if(costVersion!=_costVersion || QuotesExpired)_analysisCache.Clear();
        var cacheSnapshot = new Dictionary<PublicContractRow, ContractAnalysisRow?>(_analysisCache);

        _priceNoteText.Text = $"参考价格星域：{GetPriceRegionName()}（本地物价缓存）";

        try
        {
            var (rows, stats, newCacheEntries, validThrough, costNote) = await Task.Run(() =>
            {
                var contracts = _services.ExtendedStore.ListPublicContracts(regionId, null, ContractListLimit);
                var nowUtc = DateTimeOffset.UtcNow;
                var candidates = 0;
                var scanned = 0;
                var pending = 0;
                var failed = 0;
                var bpcCount = 0;
                int unscanned=0;
                var resultRows = new List<ContractAnalysisRow>();
                var pendingRows = new List<ContractAnalysisRow>();
                var computed = new Dictionary<PublicContractRow, ContractAnalysisRow?>();

                using var ctx = new AnalysisContext(_services, priceRegionId,pilot);
                foreach (var c in contracts)
                {
                    if (IsExpired(c.DateExpired, nowUtc))continue;
                    if (!IsCandidateContract(c))
                    {
                        if(c.Type is "auction" or "item_exchange" && !HasItemsJson(c.ItemsJson) && !emptySet.Contains(c.ContractId))unscanned++;
                        continue;
                    }
                    candidates++;
                    var hasItems = HasItemsJson(c.ItemsJson);

                    if (failedSet.Contains(c.ContractId))
                    {
                        failed++;
                        continue;
                    }

                    if (!hasItems && !emptySet.Contains(c.ContractId))
                    {
                        pending++;
                        pendingRows.Add(CreatePendingRow(c));
                        continue;
                    }

                    if (!cacheSnapshot.TryGetValue(c, out var analyzed))
                    {
                        try { analyzed = ctx.Analyze(c, ParseContractItems(c.ItemsJson)); }
                        catch (OverflowException) { failed++; continue; }
                    }
                    scanned++;
                    computed[c] = analyzed;

                    if (analyzed is not null)
                    {
                        bpcCount++;
                        resultRows.Add(analyzed);
                    }
                }

                resultRows.Sort((a, b) =>
                {
                    var aHas = a.ProfitRate.HasValue;
                    var bHas = b.ProfitRate.HasValue;
                    if (aHas != bHas) return bHas.CompareTo(aHas);
                    var cmp = (b.ProfitRate ?? double.NegativeInfinity).CompareTo(a.ProfitRate ?? double.NegativeInfinity);
                    return cmp != 0 ? cmp : b.ContractPrice.CompareTo(a.ContractPrice);
                });

                resultRows.AddRange(pendingRows);

                var st = new ScanStats
                {
                    Total = contracts.Count,
                    Candidates = candidates,
                    Scanned = scanned,
                    Pending = pending,
                    Failed = failed,
                    BpcContracts = bpcCount,
                    LastListedAt = lastListed
                };
                return (resultRows, st, computed, ctx.ValidThrough, CostNote:ctx.CostNote+$" · 标题未命中且尚未查明细 {unscanned:N0} 单（候选查完后按继续，每次补查 20 单）");
            });

            if(request!=_refreshVersion)return;
            if(costVersion!=CostVersion){await RefreshResultsAsync();return;}
            _costVersion=costVersion;
            _validThrough=validThrough;
            _priceNoteText.Text=$"{GetPriceRegionName()} · {costNote}";
            _analysisCache = newCacheEntries;

            _allRows = rows;
            UpdateScanSummary(stats);
            ApplyFilter();

            if (stats.BpcContracts == 0 && stats.Pending == 0)
            {
                _detailText.Text =
                    "还没有可分析的蓝图拷贝合同。\n" +
                    "请先点击上方「刷新列表并扫描本批」。首次使用会先抓取所选星域的公开合同列表，再分批拉取候选合同的物品列表；The Forge 等大星域首次刷新可能需要一些时间。";
                _statusText.Text = "本地缓存中没有已扫描的蓝图合同。";
            }
            else if (stats.BpcContracts == 0 && stats.Pending > 0)
            {
                if (_grid.SelectedItem is null)
                {
                    _detailText.Text =
                        $"本地已有 {stats.Pending} 条待扫描候选合同，尚未拉取物品明细。\n" +
                        "双击任意一行或点击右侧「拉取物品」可按需抓取，或点击上方「继续扫描未处理」批量扫描。";
                }
                _statusText.Text = $"已识别 {stats.Pending} 条候选蓝图合同（待扫描物品）。";
            }
            else
            {
                _statusText.Text = $"已分析 {stats.BpcContracts} 个包含蓝图拷贝的合同（待扫描 {stats.Pending} 条）。";
            }
        }
        catch (Exception ex)
        {
            if(request!=_refreshVersion)return;
            _statusText.Text = $"读取合同失败：{ex.Message}";
            MessageBox.Show(ex.Message, "读取合同失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateScanSummary(ScanStats stats)
    {
        var lastText = stats.LastListedAt.HasValue
            ? $" ｜ 列表更新 {stats.LastListedAt.Value.ToLocalTime():MM-dd HH:mm}"
            : "";
        _scanSummaryText.Text =
            $"候选 {stats.Candidates} ｜ 已扫描 {stats.Scanned} ｜ 未处理 {stats.Pending} ｜ 失败 {stats.Failed} ｜ 蓝图合同 {stats.BpcContracts}{lastText}";
    }

    private void ApplyFilter()
    {
        var category = (_categoryCombo.SelectedItem as CategoryOption)?.Label ?? CategoryAll;
        var query = _searchBox.Text.Trim();
        var selectedId = (_grid.SelectedItem as ContractAnalysisRow)?.ContractId;

        var visible = new List<ContractAnalysisRow>();
        foreach (var row in _allRows)
        {
            if (category != CategoryAll && !row.Categories.Contains(category))
                continue;

            if (!string.IsNullOrEmpty(query))
            {
                var matched = row.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                              || row.BlueprintNames.Contains(query, StringComparison.OrdinalIgnoreCase)
                              || row.ContractId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase)
                              || row.Comment.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (!matched) continue;
            }

            visible.Add(row);
        }

        _visibleRows = visible;
        _suppressSelectionRefresh = true;
        try
        {
            _grid.ItemsSource = _visibleRows;
            if (selectedId.HasValue)
            {
                var target = _visibleRows.FirstOrDefault(r => r.ContractId == selectedId.Value);
                if (target is not null)
                    _grid.SelectedItem = target;
            }
        }
        finally
        {
            _suppressSelectionRefresh = false;
        }

        ShowSelectedDetail();

        var bpcTotal = _allRows.Count(r => !r.IsPending);
        var bpcVisible = _visibleRows.Count(r => !r.IsPending);
        _statusText.Text = $"显示 {_visibleRows.Count} / {_allRows.Count} 条合同（其中已分析蓝图合同 {bpcVisible} / {bpcTotal}）。";
    }

    private void ShowSelectedDetail()
    {
        _bidBtn.Visibility=_grid.SelectedItem is ContractAnalysisRow {Type:"auction"}?Visibility.Visible:Visibility.Collapsed;
        if (_grid.SelectedItem is not ContractAnalysisRow row)
        {
            _detailText.Text = "";
            return;
        }

        if (row.IsPending)
        {
            _detailText.Text = string.Join("\n", new[]
            {
                $"合同 #{row.ContractId} ｜ {(string.IsNullOrWhiteSpace(row.Title) ? "(无标题)" : row.Title)}",
                $"类型：{OrDash(row.Type)} ｜ 取得价：{row.PriceText} ISK ｜ 到期：{OrDash(row.DateExpired)} ｜ 体积：{row.Volume:N2} m³ ｜ 抵押：{FormatIsk(row.Collateral)} ISK",
                "状态：尚未拉取合同物品明细。",
                "",
                "提示：双击该行或点击右侧「拉取物品」按需获取物品列表，也可点击上方「继续扫描未处理」批量扫描。"
            });
            return;
        }

        var lines = new List<string>
        {
            $"合同 #{row.ContractId} ｜ {(string.IsNullOrWhiteSpace(row.Title) ? "(无标题)" : row.Title)}",
            $"类型：{OrDash(row.Type)} ｜ 取得价：{row.PriceText} ISK ｜ 到期：{OrDash(row.DateExpired)} ｜ 内容：{row.BpcCount} 张 BPC / {row.OtherItemCount} 行普通物品",
            $"合计：材料 {FormatNullableIsk(row.MaterialCost)} ｜ 制造费 {FormatNullableIsk(row.JobCost)} ｜ 总成本 {FormatNullableIsk(row.TotalCost)} ｜ 产品价值 {FormatNullableIsk(row.Revenue)} ｜ 利润 {FormatNullableIsk(row.Profit)} ({(row.ProfitRate.HasValue ? FormatPercent(row.ProfitRate.Value) : "-")})",
            $"评论：{OrDash(row.Comment)}",
            "",
            "蓝图明细："
        };

        foreach (var bp in row.Blueprints)
        {
            lines.Add(bp.Me<0?$"  • {bp.Name} ｜ 参数待核":$"  • {bp.Name} ｜ {bp.Category} ｜ ME {bp.Me} / TE {bp.Te} ｜ {bp.Copies} 张 × {bp.Runs} 流程");
            if (bp.HasFormula)
            {
                lines.Add($"      材料 {FormatNullableIsk(bp.MaterialCost)} ｜ 制造费 {FormatNullableIsk(bp.JobCost)} ｜ 产品价值 {FormatNullableIsk(bp.Revenue)} ｜ 耗时 {FormatDuration(bp.TimeSeconds)}");
            }
            else
            {
                lines.Add("      （缺少 SDE 制造配方，暂无法估算成本）");
            }
        }

        if (row.OtherItemCount > 0)
        {
            lines.Add("");
            lines.Add("提示：该合同还包含普通物品；以上估算只计算蓝图部分。");
        }

        _detailText.Text = string.Join("\n", lines);
    }

    private async Task RefreshListAndScanAsync()
    {
        if (_isBusy) return;
        var regionId = GetSelectedRegionId();
        var regionName = GetSelectedRegionName();
        var failedSet = GetFailedSet(regionId);
        var emptySet = GetScannedEmptySet(regionId);

        SetBusy(true);
        var scannedCount = 0;
        var okCount = 0;
        var errCount = 0;
        var pendingRemaining = 0;
        var syncedTotal = 0;
        var completed = false;

        try
        {
            await _host.RunReadAsync($"刷新公开合同：{regionName}", async (progress, ct) =>
            {
                progress.Report(($"正在刷新 {regionName} 的公开合同列表（大星域可能需数十秒）...", 5));
                syncedTotal = await Task.Run(() => _services.Extended.SyncPublicContractsAsync(regionId, DefaultSyncMaxPages, progress, ct), ct);
                _lastListedAt[regionId] = DateTimeOffset.UtcNow;
                failedSet.Clear();
                emptySet.Clear();
                _analysisCache.Clear();

                var pendingIds = await Task.Run(() => GetPendingCandidateIds(regionId, DefaultScanBatch, failedSet, emptySet), ct);
                (scannedCount, okCount, errCount, pendingRemaining) =
                    await ScanContractBatchAsync(regionId, pendingIds, failedSet, emptySet, progress, ct);
                completed = true;
            }, resourceKey: $"contracts:{regionId}");
        }
        finally
        {
            SetBusy(false);
        }

        await RefreshResultsAsync();
        if (completed)
        {
            _statusText.Text = $"扫描完成：同步公开合同 {syncedTotal:N0} 条；本次扫描 {scannedCount} 条，成功 {okCount}，失败 {errCount}；未处理 {pendingRemaining} 条。";
        }
    }

    private async Task ContinueScanAsync()
    {
        if (_isBusy) return;
        var regionId = GetSelectedRegionId();
        var regionName = GetSelectedRegionName();
        var failedSet = GetFailedSet(regionId);
        var emptySet = GetScannedEmptySet(regionId);

        SetBusy(true);
        var scannedCount = 0;
        var okCount = 0;
        var errCount = 0;
        var pendingRemaining = 0;
        var completed = false;

        try
        {
            await _host.RunReadAsync($"继续扫描合同：{regionName}", async (progress, ct) =>
            {
                var pendingIds = await Task.Run(() => GetPendingCandidateIds(regionId, DefaultScanBatch, failedSet, emptySet), ct);
                if(pendingIds.Count==0)
                    pendingIds=await Task.Run(()=>GetPendingCandidateIds(regionId,20,failedSet,emptySet,true),ct);
                if (pendingIds.Count == 0)
                {
                    progress.Report(($"{regionName} 当前没有未处理的候选蓝图合同。", 100));
                    return;
                }
                (scannedCount, okCount, errCount, pendingRemaining) =
                    await ScanContractBatchAsync(regionId, pendingIds, failedSet, emptySet, progress, ct);
                completed = true;
            }, resourceKey: $"contracts:{regionId}");
        }
        finally
        {
            SetBusy(false);
        }

        await RefreshResultsAsync();
        if (completed)
        {
            _statusText.Text = $"扫描完成：本次 {scannedCount} 条，成功 {okCount}，失败 {errCount}；未处理 {pendingRemaining} 条。";
        }
    }

    private async Task<(int Scanned, int Ok, int Errors, int Remaining)> ScanContractBatchAsync(
        int regionId,
        IReadOnlyList<long> ids,
        HashSet<long> failedSet,
        HashSet<long> emptySet,
        IProgress<(string Message, double Percent)> progress,
        CancellationToken ct)
    {
        var total = ids.Count;
        var done = 0;
        var ok = 0;
        var errors = 0;
        var bpc = 0;

        foreach (var batch in ids.Chunk(3))
        {
            ct.ThrowIfCancellationRequested();
            var results = await Task.WhenAll(batch.Select(cid => Task.Run(async () =>
            {
                try
                {
                    var items = ParseContractItems(await _services.Extended.FetchContractItemsAsync(cid, ct));
                    return (cid, failed:false, empty:items.Count==0, copy:items.Any(it=>it.IsBlueprintCopy));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException and not AccessViolationException)
                {
                    return (cid, failed:true, empty:false, copy:false);
                }
            }, ct)));

            // Keep view-owned sets on the dispatcher, even while other screens refresh.
            foreach (var result in results)
            {
                if (result.failed)
                {
                    failedSet.Add(result.cid);
                    errors++;
                }
                else
                {
                    failedSet.Remove(result.cid);
                    if (result.empty) emptySet.Add(result.cid);
                    if (result.copy) bpc++;
                    ok++;
                }
            }
            done+=batch.Length;
            progress.Report(($"扫描合同物品 {done}/{total}（成功 {ok}，失败 {errors}，含蓝图 {bpc}）", 10.0 + 90.0 * done / total));
        }

        var remaining = await Task.Run(() => GetPendingCandidateIds(regionId, int.MaxValue, failedSet, emptySet).Count, ct);
        return (done, ok, errors, remaining);
    }

    private async Task FetchSelectedContractItemsAsync()
    {
        if (_isBusy) return;
        if (_grid.SelectedItem is not ContractAnalysisRow row)
        {
            _statusText.Text = "请先选择一条合同。";
            return;
        }

        var regionId = GetSelectedRegionId();
        var priceRegionId = _services.Config.DefaultOriginRegion;
        var cid = row.ContractId;
        if (regionId!=row.RegionId || IsExpired(row.DateExpired,DateTimeOffset.UtcNow))
        {
            await RefreshResultsAsync();
            return;
        }
        bool StillSelected() => GetSelectedRegionId()==regionId && _grid.SelectedItem==row;
        var failedSet = GetFailedSet(regionId);
        var emptySet = GetScannedEmptySet(regionId);
        string? fetchedJson = null;

        SetBusy(true);
        try
        {
            await _host.RunReadAsync($"拉取合同物品 #{cid}", async (progress, ct) =>
            {
                progress.Report(($"正在拉取合同 #{cid} 物品明细...", 30));
                fetchedJson = await Task.Run(() => _services.Extended.FetchContractItemsAsync(cid, ct), ct);
                failedSet.Remove(cid);
                var parsed = ParseContractItems(fetchedJson);
                if (parsed.Count == 0) emptySet.Add(cid);
                else emptySet.Remove(cid);
                progress.Report(($"已获取合同 #{cid} 物品明细（{parsed.Count} 行）", 100));
            }, resourceKey: $"contracts:{regionId}");
        }
        finally
        {
            SetBusy(false);
        }

        if (fetchedJson is null || !StillSelected())
            return;

        var pilot=_host.ActiveCharacterId;
        var items = ParseContractItems(fetchedJson);
        if (!items.Any(i => i.IsBlueprintCopy))
        {
            var detail = await Task.Run(() =>
            {
                using var ctx = new AnalysisContext(_services, priceRegionId,pilot);
                var contract = new PublicContractRow(
                    row.ContractId, row.RegionId, row.Type, row.Title,
                    0, 0, row.ContractPrice, 0, row.Collateral, row.Volume,
                    row.DateIssued, row.DateExpired, fetchedJson);
                return ctx.BuildNonBpcItemsDetail(contract, items);
            });
            if (!StillSelected()) return;
            var request = _refreshVersion+1;
            await RefreshResultsAsync();
            if (_refreshVersion!=request || GetSelectedRegionId()!=regionId || _grid.SelectedItem!=null) return;
            _detailText.Text = detail;
            _statusText.Text = $"合同 #{cid} 物品已拉取（共 {items.Count} 行，无蓝图拷贝）。";
            return;
        }

        await RefreshResultsAsync();
        if (GetSelectedRegionId()!=regionId || (_grid.SelectedItem as ContractAnalysisRow)?.ContractId!=cid) return;
        _statusText.Text = $"合同 #{cid} 物品已拉取并完成分析（共 {items.Count} 行）。";
    }

    private void RetryFailed()
    {
        var regionId = GetSelectedRegionId();
        var failedSet = GetFailedSet(regionId);
        var count = failedSet.Count;
        failedSet.Clear();
        _ = RefreshResultsAsync();
        _statusText.Text = $"已把 {count} 条失败合同重新加入待处理列表。";
    }

    private void Reanalyze()
    {
        _analysisCache.Clear();
        _ = RefreshResultsAsync();
        _statusText.Text = "已用当前本地物价缓存重新分析。";
    }

    private void CopySelectedContractId()
    {
        if (_grid.SelectedItem is not ContractAnalysisRow row)
        {
            _statusText.Text = "请先选择一条合同。";
            return;
        }
        try
        {
            Clipboard.SetText(row.ContractId.ToString(CultureInfo.InvariantCulture));
            _statusText.Text = $"已复制合同 ID：{row.ContractId}";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"复制失败：{ex.Message}";
        }
    }

    private void ShowHelp()
    {
        var message =
            "本模块主要关注公开合同中的蓝图拷贝（BPC）。\n\n" +
            "公开合同列表一个星域可能有数万条，因此程序只用标题关键词" +
            "（Blueprint、BPC、蓝图、拷贝、复制等）预筛候选合同，再分批拉取" +
            "这些合同的物品列表。标题里没有这些关键词的蓝图合同会被漏掉。\n\n" +
            $"操作：先点「刷新列表并扫描本批」；剩余合同用「继续扫描未处理」分批完成（每批默认 {DefaultScanBatch} 条）。" +
            "选中任意行可查看详情，双击该行或点右侧「拉取物品」可按需重新拉取物品明细。\n\n" +
            "分类：\n" +
            "• 挖坟任务：无公开市场原图的势力/死亡空间等，评论为「蓝图成本占总成本比例」；\n" +
            "• 发明获得：SDE 发明产物 T2/T3 等，评论为「按使用流程摊销的发明成本比例（未计 T1 拷贝，整张期望见发明模拟）」；\n" +
            "• 原本拷贝：市场有原图价格的 T1 拷贝，评论为「约原图价比例」。\n\n" +
            "价格为本地物价缓存（自定义价 → 参考星域卖单 → 平均价 → 调整价），不自动联网刷新；" +
            "本模块使用公开合同接口，不需要新增 ESI scope。";
        MessageBox.Show(message, "合同分析说明", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private List<long> GetPendingCandidateIds(int regionId, int limit, HashSet<long> failedSet, HashSet<long> emptySet,bool includeUntitled=false)
    {
        var contracts = _services.ExtendedStore.ListPublicContracts(regionId, null, ContractListLimit);
        var nowUtc = DateTimeOffset.UtcNow;
        var ids = new List<long>();
        foreach (var c in contracts)
        {
            if (ids.Count >= limit) break;
            if (!IsCandidateContract(c) && !(includeUntitled && c.Type is "auction" or "item_exchange")) continue;
            if (IsExpired(c.DateExpired, nowUtc)) continue;
            if (failedSet.Contains(c.ContractId) || emptySet.Contains(c.ContractId)) continue;
            if (HasItemsJson(c.ItemsJson)) continue;
            ids.Add(c.ContractId);
        }
        return ids;
    }

    private HashSet<long> GetFailedSet(int regionId)
    {
        if (!_failedByRegion.TryGetValue(regionId, out var set))
        {
            set = [];
            _failedByRegion[regionId] = set;
        }
        return set;
    }

    private HashSet<long> GetScannedEmptySet(int regionId)
    {
        if (!_scannedEmptyByRegion.TryGetValue(regionId, out var set))
        {
            set = [];
            _scannedEmptyByRegion[regionId] = set;
        }
        return set;
    }

    private static string PriceLabel(PublicContractRow c)=>c.Acquisition is double n
        ? (c.Auction?"买断 ":"")+FormatCompact(n) : c.Auction?"仅竞拍":"未知";

    private static bool IsCandidateContract(PublicContractRow c) =>
        (string.Equals(c.Type, "item_exchange", StringComparison.OrdinalIgnoreCase)
         || string.Equals(c.Type, "auction", StringComparison.OrdinalIgnoreCase))
        && (IsBlueprintTitle(c.Title) || HasItemsJson(c.ItemsJson) && ParseContractItems(c.ItemsJson).Any(i=>i.IsIncluded && i.IsBlueprintCopy));

    private static bool IsBlueprintTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var lower = title.ToLowerInvariant();
        foreach (var kw in BlueprintTitleKeywords)
        {
            if (lower.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool HasItemsJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        var trimmed = json.Trim();
        return trimmed != "[]" && trimmed != "null";
    }

    private static bool IsExpired(string? dateExpired, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(dateExpired)) return false;
        if (!DateTimeOffset.TryParse(dateExpired, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var exp))
            return false;
        return exp <= nowUtc;
    }

    private static ContractAnalysisRow CreatePendingRow(PublicContractRow c) => new()
    {
        ContractId = c.ContractId,
        RegionId = c.RegionId,
        Title = c.Title,
        Type = c.Type,
        ContractPrice = c.Acquisition??0, PriceLabel=PriceLabel(c),
        Volume = c.Volume,
        Collateral = c.Collateral,
        DateIssued = c.DateIssued,
        DateExpired = c.DateExpired,
        ItemsJson = c.ItemsJson,
        IsPending = true,
        BlueprintNames = "-",
        Category = CategoryPending,
        Categories = [CategoryPending],
        MeTe = "-",
        Comment = "双击或点「拉取物品」扫描"
    };

    private static List<ContractItemDto> ParseContractItems(string? json)
    {
        var list = new List<ContractItemDto>();
        if (!HasItemsJson(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json!);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                list.Add(new ContractItemDto
                {
                    TypeId = ReadInt(el, "type_id"),
                    Quantity = ReadInt(el, "quantity"),
                    IsIncluded = ReadBool(el, "is_included"),
                    IsBlueprintCopy = ReadBool(el, "is_blueprint_copy"),
                    MaterialEfficiency = el.TryGetProperty("material_efficiency",out var me) && me.ValueKind==JsonValueKind.Number && me.TryGetInt32(out var m)?m:-1,
                    TimeEfficiency = el.TryGetProperty("time_efficiency",out var te) && te.ValueKind==JsonValueKind.Number && te.TryGetInt32(out var t)?t:-1,
                    Runs = ReadInt(el, "runs")
                });
            }
        }
        catch
        {
            // 非法 JSON 视为空列表，避免崩溃
        }
        return list;
    }

    private static int ReadInt(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetInt32(out var i) ? i : (v.TryGetDouble(out var d) ? (int)d : 0),
            JsonValueKind.String => int.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var s) ? s : 0,
            _ => 0
        };
    }

    private static bool ReadBool(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => v.TryGetInt32(out var i) && i != 0,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) && b,
            _ => false
        };
    }

    private static TextBlock MakeLabel(string text) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Style CreateAlignedTextStyle(TextAlignment alignment)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, alignment));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        return style;
    }

    private static DataGridTextColumn MakeColumn(string header, string bindingPath, string sortPath, double width, Style elementStyle) =>
        new()
        {
            Header = header,
            Binding = new Binding(bindingPath),
            SortMemberPath = sortPath,
            Width = new DataGridLength(width),
            ElementStyle = elementStyle
        };

    private static string OrDash(string? s) => string.IsNullOrWhiteSpace(s) ? "-" : s;

    private static string FormatIsk(double value) => value.ToString("#,0.00", CultureInfo.InvariantCulture);

    private static string FormatNullableIsk(double? value) => value.HasValue ? FormatIsk(value.Value) : "-";

    private static string FormatCompact(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "-";
        var sign = value < 0 ? "-" : "";
        var abs = Math.Abs(value);
        return $"{sign}{abs.ToString("#,0.00", CultureInfo.InvariantCulture)}";
    }

    private static string FormatPercent(double ratio) =>
        $"{(ratio * 100.0).ToString("0.00", CultureInfo.InvariantCulture)}%";

    private static string FormatDuration(double seconds)
    {
        var s = Math.Max(0, (long)seconds);
        var d = s / 86400;
        s %= 86400;
        var h = s / 3600;
        s %= 3600;
        var m = s / 60;
        var sec = s % 60;
        if (d > 0) return $"{d}天{h}小时";
        if (h > 0) return $"{h}小时{m}分";
        if (m > 0) return $"{m}分{sec}秒";
        return $"{sec}秒";
    }

    private static string FormatShortTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "-";
        if (!DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return iso;
        return dto.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }
}
