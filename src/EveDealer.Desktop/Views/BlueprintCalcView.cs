using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「工业制造 → 蓝图计算」页面（desktop/main.py 蓝图计算标签页）：
/// 支持搜索/选择蓝图、活动类型（制造/反应）、流程数、ME/TE、价格星域、设施材料/时间加成、星系成本指数、
/// 设施税/SCC/销售税/中介费计算，展示费用构成、总成本/安装费/利润/ROI/时薪、材料清单表、所需技能，
/// 以及复制 EVE 多买材料清单与「加入生产规划」。
/// </summary>
public sealed class BlueprintCalcView : UserControl
{
    private const int SearchLimit = 200;

    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    // 标题与状态
    private readonly TextBlock _calcTitle = new()
    {
        Text = "搜索并选择蓝图后点击「计算」",
        FontSize = 14,
        FontWeight = FontWeights.Bold,
        Margin = new Thickness(0, 0, 0, 6),
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    // 蓝图与基础参数控件
    private readonly TextBox _searchBox = new() { Width = 180 };
    private readonly ComboBox _blueprintCombo = new() { Width = 290 };
    static ComboBox PriceBasis()=>new(){Width=99,ItemsSource=new[]{"自动","最低卖价","中间价","最高买价","平均价","调整价","仅自定义"},SelectedIndex=0,
        ToolTip="最高买价按挂买单采购或即时卖出。最低卖价按即时采购或挂单出售。参考价按挂卖估算。手工价优先。"};
    readonly ComboBox materials=PriceBasis(),product=PriceBasis();
    readonly TextBox materialPercent=new(){Width=50,Text="100"},productPercent=new(){Width=50,Text="100"};
    private readonly ComboBox _activityCombo = new() { Width = 78 };
    private readonly ComboBox _regionCombo = new() { Width = 175 };

    private readonly TextBox _runsBox = new() { Width = 56, Text = "1" };
    private readonly TextBox _meBox = new() { Width = 46, Text = "0" };
    private readonly TextBox _teBox = new() { Width = 46, Text = "0" };

    private readonly Button _btnCopyMultibuy = new()
    {
        Content = "复制全部材料", ToolTip = "复制当前配方的 EVE 多买清单，不抵扣库存",
        IsEnabled = false,
        Margin = new Thickness(6, 0, 0, 0)
    };
    readonly ComboBox stockOwner = new(){Width=178,SelectedValuePath=nameof(ScopeOption.Key),ToolTip="选择角色、军团或全部归属"};
    readonly ComboBox stockSite = new(){Width=204,DisplayMemberPath="Value",SelectedValuePath="Key",Margin=new(6,0,6,0),ToolTip="库存地点"};
    readonly Button copyNet = new(){Content="扣除库存后复制",IsEnabled=false,ToolTip="仅扣机库及未锁容器，保留完整生产配方"};
    readonly TextBlock stockStatus = new(){VerticalAlignment=VerticalAlignment.Center,Margin=new(8,0,0,0)};
    bool bindingStock;
    int stockRequest;
    long? stockPilot;

    private readonly Button _btnAddPlan = new()
    {
        Content = "加入生产规划",
        IsEnabled = false,
        Margin = new Thickness(6, 0, 0, 0)
    };
    private readonly TextBlock _actionHint = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(10, 0, 0, 0),
        FontSize = 12
    };

    // 设施加成与任务计费参数控件
    private readonly TextBox _matBonusBox = new() { Width = 54, Text = "0" };
    private readonly TextBox _timeBonusBox = new() { Width = 54, Text = "0" };
    private string _parameterSource="手工";
    private int? _copyRuns;
    private readonly TextBox _systemBonusBox = new() { Width=54, Text="0" };
    private readonly TextBox _costIndexBox = new() { Width = 54, Text = "5.0" };
    private readonly TextBox _facilityTaxBox = new() { Width = 54, Text = "0.25" };
    private readonly TextBox _sccTaxBox = new() { Width = 50, Text = "4.0" };
    private readonly TextBox _salesTaxBox = new() { Width = 50, Text = "7.5" };
    private readonly TextBox _brokerFeeBox = new() { Width = 50, Text = "3" };

    private readonly TextBlock _feeInfoText = new()
    {
        Text = "费用构成：等待计算",
        Margin = new Thickness(0, 4, 0, 0),
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12
    };

    // 汇总 KPI 数值
    private readonly TextBlock _valMatCost = CreateKpiValue();
    private readonly TextBlock _valInstallFee = CreateKpiValue();
    private readonly TextBlock _valTotalCost = CreateKpiValue();
    private readonly TextBlock _valUnitCost = CreateKpiValue();
    private readonly TextBlock _valUnitPrice = CreateKpiValue();
    private readonly TextBlock _valGrossRev = CreateKpiValue();
    private readonly TextBlock _valNetRev = CreateKpiValue();
    private readonly TextBlock _valProfit = CreateKpiValue();
    private readonly TextBlock _valRoi = CreateKpiValue();
    private readonly TextBlock _valIskPerHour = CreateKpiValue();
    private readonly TextBlock _valTime = CreateKpiValue();
    private readonly TextBlock _valVolume = CreateKpiValue();

    // 材料清单表与所需技能表
    private readonly DataGrid _materialsGrid = new() { RowHeight = 28 };
    private readonly DataGrid _skillsGrid = new() { RowHeight = 26 };

    private readonly TextBlock _footerText = new()
    {
        Margin = new Thickness(0, 6, 0, 0),
        FontSize = 12,
        Text = "蓝图计算：就绪"
    };

    private BlueprintCalcResult? _lastResult;
    private int _lastSdeVersion = -1;
    private bool _suppressSelectionEvents;

    private sealed record BlueprintOption(int BlueprintTypeId, string Name, string Activity)
    {
        public override string ToString()
        {
            var actLabel = Activity.Equals("reaction", StringComparison.OrdinalIgnoreCase) ? "反应" : "制造";
            return $"{Name} [{actLabel}] (#{BlueprintTypeId})";
        }
    }

    private sealed record ActivityOption(string Activity, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record MaterialRowVm(
        int TypeId,
        string Name,
        long BaseQtyPerRun,
        long RequiredQty,
        double? UnitPrice,
        double? TotalCost,
        double TotalVolume,
        string SourceLabel)
    {
        internal Func<int,BitmapImage?>? IconLoader {get;init;}
        public BitmapImage? Icon=>IconLoader?.Invoke(TypeId);
        // UI Automation requests the row name. The generated record text would also evaluate Icon.
        public override string ToString() => $"{Name}，需求 {RequiredQty:N0}，{SourceLabel}";
    }

    private sealed record SkillRowVm(
        int SkillId,
        string SkillName,
        string LevelText)
    {
        public override string ToString() => LevelText == "-" ? SkillName : $"{SkillName} {LevelText}";
    }

    internal void RefreshFees()=>SettingsView.SetFees(_services,_host,_salesTaxBox,_brokerFeeBox,false);

    public BlueprintCalcView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        Loaded+=(_,_)=>RefreshFees();

        _actionHint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _feeInfoText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _footerText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        InitComboBoxes();
        ApplyDefaults();
        BuildMaterialsGridColumns();
        BuildSkillsGridColumns();
        BusinessWorkspace.UseFlatRows(_materialsGrid);
        // Each realized material row can load an icon. Limit off-screen work on long bills.
        VirtualizingPanel.SetCacheLength(_materialsGrid, new VirtualizationCacheLength(0, 0.25));
        BusinessWorkspace.UseFlatRows(_skillsGrid);
        var cell = PilotHubView.CenteredCell();
        foreach (var column in _materialsGrid.Columns.Concat(_skillsGrid.Columns).OfType<DataGridTextColumn>())
            column.ElementStyle = cell;

        var root = new Grid { Margin = new Thickness(4) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 标题
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 蓝图与基础参数
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 设施与计费参数
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 汇总面板
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 材料 + 技能
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 底部状态

        Grid.SetRow(_calcTitle, 0);
        root.Children.Add(_calcTitle);

        var topBox = BuildBlueprintParamsBox();
        Grid.SetRow(topBox, 1);
        root.Children.Add(topBox);

        var feeBox = BuildFacilityFeeBox();
        Grid.SetRow(feeBox, 2);
        root.Children.Add(feeBox);
        BusinessWorkspace.AlternatePanels(root, topBox, feeBox);

        var summaryPanel = BuildSummaryPanel();
        Grid.SetRow(summaryPanel, 3);
        root.Children.Add(summaryPanel);

        var bodyGrid = BuildTablesPanel();
        Grid.SetRow(bodyGrid, 4);
        root.Children.Add(bodyGrid);

        Grid.SetRow(_footerText, 5);
        root.Children.Add(_footerText);

        Content = root;
        foreach(var box in new[]{_meBox,_teBox,_runsBox,_matBonusBox,_timeBonusBox,_costIndexBox,_systemBonusBox,
            _facilityTaxBox,_sccTaxBox,_salesTaxBox,_brokerFeeBox,materialPercent,productPercent})
            box.TextChanged+=(_,_)=>{
                if(box==_meBox || box==_teBox) _parameterSource="手工";
                if(_lastResult!=null) ClearResult();
            };
        materials.SelectionChanged+=(_,_)=>ClearResult();
        product.SelectionChanged+=(_,_)=>ClearResult();
    }

    private void ClearResult(string title = "参数已更改，请重新计算", string fees = "", string footer = "")
    {
        _lastResult=null;
        if (_materialsGrid.Items.Count != 0) BusinessWorkspace.RefreshRows<MaterialRowVm>(_materialsGrid, [], row => row.TypeId);
        if (_skillsGrid.Items.Count != 0) BusinessWorkspace.RefreshRows<SkillRowVm>(_skillsGrid, [], row => row.SkillId);
        copyNet.IsEnabled=_btnCopyMultibuy.IsEnabled=_btnAddPlan.IsEnabled=false;
        ResetSummaryDisplay();
        _calcTitle.Text=title;
        _feeInfoText.Text=fees;
        _footerText.Text=footer;
    }

    internal void UseBlueprint(int typeId,string source,int me,int te,int? copyRuns)
    {
        _searchBox.Text=typeId.ToString(CultureInfo.InvariantCulture);
        _blueprintCombo.SelectedIndex=-1;
        SearchBlueprints(_searchBox.Text,false);
        if(_blueprintCombo.SelectedItem is not BlueprintOption bp || bp.BlueprintTypeId!=typeId)
        {
            _blueprintCombo.SelectedIndex=-1;
            ClearResult($"#{typeId} 缺少制造或反应配方");
            return;
        }
        _meBox.Text=me.ToString();
        _teBox.Text=te.ToString();
        _runsBox.Text=(copyRuns??1).ToString();
        _parameterSource=source;
        _copyRuns=copyRuns;
        Calculate();
    }

    public void RefreshData()
    {
        RefreshStock();
        var version = _services.Db.SdeVersion;
        var reload = version != _lastSdeVersion || _blueprintCombo.Items.Count == 0;
        if (reload && _services.IndustryStore.CountBlueprints() == 0)
        {
            _blueprintCombo.ItemsSource = null;
            ClearResult("本地尚无蓝图 SDE 数据，请先在「设置」页导入 SDE 数据",
                "费用构成：缺少蓝图配方数据", "蓝图计算：未检测到 SDE 蓝图数据");
            return;
        }

        if (reload)
        {
            SearchBlueprints(_searchBox.Text.Trim(), autoCalculate: false);
            _lastSdeVersion = version;
        }

        if (_blueprintCombo.SelectedItem is BlueprintOption)
        {
            Calculate();
        }
    }

    private void InitComboBoxes()
    {
        _activityCombo.Items.Add(new ActivityOption("manufacturing", "制造"));
        _activityCombo.Items.Add(new ActivityOption("reaction", "反应"));
        _activityCombo.SelectedIndex = 0;
        _activityCombo.SelectionChanged += (_, _) =>
        {
            if(_costIndexBox.Tag is IndustryIndex {SystemId:30000142})
                DefaultIndex(SettingsView.Calculation(_services,_host.ActiveCharacterId));
            if (!_suppressSelectionEvents && _blueprintCombo.SelectedItem is BlueprintOption)
                Calculate();
        };

        var hubs = AppConfig.Hubs.Values.ToList();
        foreach (var h in hubs)
            _regionCombo.Items.Add(h);
        var defaultIdx = hubs.FindIndex(h => h.RegionId == _services.Config.DefaultOriginRegion);
        _regionCombo.SelectedIndex = defaultIdx >= 0 ? defaultIdx : 0;
        _regionCombo.SelectionChanged += (_, _) =>
        {
            if (!_suppressSelectionEvents && _blueprintCombo.SelectedItem is BlueprintOption)
                Calculate();
        };

        _blueprintCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressSelectionEvents) return;
            if (_blueprintCombo.SelectedItem is BlueprintOption bp)
            {
                _parameterSource="手工";
                _copyRuns=null;
                SelectActivityByKey(bp.Activity);
                Calculate();
            }
        };
    }

    private Expander BuildBlueprintParamsBox()
    {
        var box = new Expander
        {
            Header = "蓝图与基础参数",
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(8, 6, 8, 6)
        };

        var stack = new StackPanel();

        // 第一行：蓝图搜索、下拉选择、活动类型、价格星域
        var row1 = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        row1.Children.Add(Lbl("搜索蓝图 "));
        BusinessWorkspace.BindSearch(this, _searchBox);
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                SearchBlueprints(_searchBox.Text.Trim(), autoCalculate: true);
                e.Handled = true;
            }
        };
        row1.Children.Add(_searchBox);

        var btnSearch = new Button { Content = "搜索", Margin = new Thickness(6, 0, 12, 0) };
        btnSearch.Click += (_, _) => SearchBlueprints(_searchBox.Text.Trim(), autoCalculate: true);
        row1.Children.Add(btnSearch);

        row1.Children.Add(Lbl("蓝图 "));
        row1.Children.Add(_blueprintCombo);

        row1.Children.Add(Lbl("  活动 "));
        row1.Children.Add(_activityCombo);

        row1.Children.Add(Lbl("  价格星域 "));
        row1.Children.Add(_regionCombo);
        BusinessWorkspace.PairFields(row1);
        stack.Children.Add(row1);

        // 第二行：流程数、ME、TE、操作按钮
        var row2 = new WrapPanel();
        row2.Children.Add(Lbl("流程数 "));
        _runsBox.KeyDown += OnParamEnterKeyDown;
        row2.Children.Add(_runsBox);

        row2.Children.Add(Lbl("  ME "));
        _meBox.KeyDown += OnParamEnterKeyDown;
        row2.Children.Add(_meBox);

        row2.Children.Add(Lbl("  TE "));
        _teBox.KeyDown += OnParamEnterKeyDown;
        row2.Children.Add(_teBox);

        var btnCalc = new Button { Content = "计算", Margin = new Thickness(12, 0, 0, 0) };
        btnCalc.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        btnCalc.Click += (_, _) => Calculate();
        row2.Children.Add(btnCalc);

        _btnCopyMultibuy.Click += (_, _) => CopyMultibuyToClipboard();
        row2.Children.Add(_btnCopyMultibuy);

        _btnAddPlan.Click += (_, _) => AddCurrentToProductionPlan();
        row2.Children.Add(_btnAddPlan);

        row2.Children.Add(_actionHint);
        stack.Children.Add(row2);
        var checkStock = new Button { Content="核对库存",Margin=new(6,0,0,0),ToolTip="重新读取本机同步结果" };
        checkStock.Click+=(_,_)=>RefreshStock();
        copyNet.Click+=async (_,_)=>await ReadStockAsync(copy:true);
        stockOwner.SelectionChanged+=async (_,_)=>{
            if(!bindingStock) await ReadStockAsync(resetSite:true);
        };
        stockSite.SelectionChanged+=async (_,_)=>{
            if(!bindingStock) await ReadStockAsync();
        };
        stack.Children.Add(new WrapPanel{Margin=new(0,5,0,0),Children={
            Lbl("库存抵扣 "),stockOwner,stockSite,copyNet,checkStock,stockStatus}});

        box.Content = stack;
        return box;
    }

    private Expander BuildFacilityFeeBox()
    {
        var box = new Expander
        {
            IsExpanded = false,
            Header = "设施加成与任务计费参数（只影响本机计算，不改动游戏内数值）",
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(8, 6, 8, 6)
        };

        var stack = new StackPanel();
        var row = new WrapPanel();

        stack.Children.Add(new WrapPanel{Children={Lbl("原料定价 "),materials,materialPercent,Lbl("%   产品定价 "),product,productPercent,Lbl("%   自定义单价优先")}});
        stack.Children.Add(new IndustrySystemPicker(_services,_costIndexBox,activity:_activityCombo));
        row.Children.Add(Lbl("设施材料加成 % "));
        _matBonusBox.KeyDown += OnParamEnterKeyDown;
        row.Children.Add(_matBonusBox);

        row.Children.Add(Lbl("  设施时间加成 % "));
        _timeBonusBox.KeyDown += OnParamEnterKeyDown;
        row.Children.Add(_timeBonusBox);

        row.Children.Add(Lbl("  星系成本指数 % "));
        _costIndexBox.KeyDown += OnParamEnterKeyDown;
        row.Children.Add(_costIndexBox);
        row.Children.Add(Lbl("  系统费用减免 % "));
        _systemBonusBox.KeyDown+=OnParamEnterKeyDown;
        row.Children.Add(_systemBonusBox);

        row.Children.Add(Lbl("  设施税 % "));
        _facilityTaxBox.KeyDown += OnParamEnterKeyDown;
        row.Children.Add(_facilityTaxBox);

        row.Children.Add(Lbl("  SCC 税 % "));
        _sccTaxBox.KeyDown += OnParamEnterKeyDown;
        row.Children.Add(_sccTaxBox);

        row.Children.Add(Lbl("  销售税 % "));
        _salesTaxBox.KeyDown += OnParamEnterKeyDown;
        row.Children.Add(_salesTaxBox);

        row.Children.Add(Lbl("  中介费 % "));
        _brokerFeeBox.KeyDown += OnParamEnterKeyDown;
        row.Children.Add(_brokerFeeBox);
        var broker = new Button { Content = "吉他声望费率", ToolTip = "用当前角色的 ESI 声望及本地技能快照计算吉他 4-4 中介费" };
        broker.Click += async (_, _) =>
        {
            broker.IsEnabled = false;
            try
            {
                var id = _host.ActiveCharacterId ?? throw new InvalidOperationException("请先选择角色。");
                var skills = _services.Characters.GetSkills(id);
                if (skills.Count == 0) throw new InvalidOperationException("请先刷新角色技能。");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var token = await PilotDataView.Token(_services, id, PilotReads.Resource.Standings, timeout.Token);
                var standings = await new PilotReads(_services.Esi).Standings(id, token, timeout.Token);
                if (_host.ActiveCharacterId != id || !IsVisible) return;
                var level = skills.FirstOrDefault(x => x.SkillId == 3446)?.ActiveLevel ?? 0;
                _salesTaxBox.Text=MarketFees.Npc(skills.FirstOrDefault(x=>x.SkillId==16622)?.ActiveLevel??0,level).Sales.ToString("G",CultureInfo.InvariantCulture);
                _brokerFeeBox.Text = PilotReads.JitaRate(standings, level).ToString("0.####", CultureInfo.InvariantCulture);
                Calculate();
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "吉他中介费"); }
            finally { broker.IsEnabled = true; }
        };
        row.Children.Add(broker);
        row.Children.Add(_tatara);
        _tatara.Click+=(_,_)=>ClearResult();

        var btnApply = new Button { Content = "应用并重算", Margin = new Thickness(10, 0, 0, 0) };
        btnApply.Click += (_, _) => Calculate();
        row.Children.Add(btnApply);

        var btnReset = new Button { Content = "恢复默认", Margin = new Thickness(6, 0, 0, 0) };
        btnReset.Click += (_, _) => ResetFeeParams();
        row.Children.Add(btnReset);

        BusinessWorkspace.PairFields(row);
        stack.Children.Add(row);
        stack.Children.Add(_feeInfoText);

        box.Content = stack;
        return box;
    }

    private Border BuildSummaryPanel()
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 6)
        };
        border.SetResourceReference(Border.BackgroundProperty, "CardBgBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");

        var grid = new Grid();
        for (var c = 0; c < 6; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        AddKpiCell(grid, 0, 0, "材料成本", _valMatCost);
        AddKpiCell(grid, 0, 1, "安装费", _valInstallFee);
        AddKpiCell(grid, 0, 2, "总成本", _valTotalCost);
        AddKpiCell(grid, 0, 3, "产出单价", _valUnitPrice);
        AddKpiCell(grid, 0, 4, "税后净收入", _valNetRev);
        AddKpiCell(grid, 0, 5, "净利润", _valProfit);

        AddKpiCell(grid, 1, 0, "单件成本", _valUnitCost, topMargin: 6);
        AddKpiCell(grid, 1, 1, "生产时间", _valTime, topMargin: 6);
        AddKpiCell(grid, 1, 2, "总材料体积", _valVolume, topMargin: 6);
        AddKpiCell(grid, 1, 3, "毛收入", _valGrossRev, topMargin: 6);
        AddKpiCell(grid, 1, 4, "ROI", _valRoi, topMargin: 6);
        AddKpiCell(grid, 1, 5, "时薪 (ISK/h)", _valIskPerHour, topMargin: 6);

        border.Child = grid;
        return border;
    }

    private ResultPair BuildTablesPanel() =>
        new("材料清单", _materialsGrid, "所需技能", _skillsGrid, sideBySide: true);

    private void BuildMaterialsGridColumns()
    {
        var iconCol = new DataGridTemplateColumn { Header = "", Width = 34, CanUserSort = false };
        var imgFactory = new FrameworkElementFactory(typeof(Image));
        imgFactory.SetBinding(Image.SourceProperty, new Binding(nameof(MaterialRowVm.Icon)) { Mode = BindingMode.OneTime });
        imgFactory.SetValue(FrameworkElement.WidthProperty, 22.0);
        imgFactory.SetValue(FrameworkElement.HeightProperty, 22.0);
        imgFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        imgFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        imgFactory.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.HighQuality);
        iconCol.CellTemplate = new DataTemplate { VisualTree = imgFactory };
        _materialsGrid.Columns.Add(iconCol);

        _materialsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "材料",
            Binding = new Binding(nameof(MaterialRowVm.Name)) { Mode = BindingMode.OneTime },
            Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            MinWidth = 170
        });
        _materialsGrid.Columns.Add(MakeNumberColumn("单次基础", nameof(MaterialRowVm.BaseQtyPerRun), "N0", 86));
        _materialsGrid.Columns.Add(MakeNumberColumn("需求数量", nameof(MaterialRowVm.RequiredQty), "N0", 96));
        _materialsGrid.Columns.Add(MakeNumberColumn("单价 (ISK)", nameof(MaterialRowVm.UnitPrice), "N2", 115));
        _materialsGrid.Columns.Add(MakeNumberColumn("小计 (ISK)", nameof(MaterialRowVm.TotalCost), "N2", 130));
        _materialsGrid.Columns.Add(MakeNumberColumn("体积 (m³)", nameof(MaterialRowVm.TotalVolume), "N2", 95));
        _materialsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "来源",
            Binding = new Binding(nameof(MaterialRowVm.SourceLabel)) { Mode = BindingMode.OneTime },
            Width = 68
        });
    }

    private void BuildSkillsGridColumns()
    {
        _skillsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "技能", MinWidth = 105,
            Binding = new Binding(nameof(SkillRowVm.SkillName)) { Mode = BindingMode.OneTime },
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });
        _skillsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "要求 / 当前角色",
            Binding = new Binding(nameof(SkillRowVm.LevelText)) { Mode = BindingMode.OneTime },
            Width = 156
        });
    }

    private void SearchBlueprints(string query, bool autoCalculate)
    {
        var results = _services.IndustryStore.SearchBlueprints(query, SearchLimit);
        var prevId = (_blueprintCombo.SelectedItem as BlueprintOption)?.BlueprintTypeId;
        var prevAct = (_blueprintCombo.SelectedItem as BlueprintOption)?.Activity;

        _suppressSelectionEvents = true;
        try
        {
            var options = results.Select(r => new BlueprintOption(r.BlueprintTypeId, r.Name, r.Activity)).ToList();
            var restoreIndex = options.FindIndex(o => o.BlueprintTypeId == prevId &&
                string.Equals(o.Activity, prevAct, StringComparison.OrdinalIgnoreCase));
            _blueprintCombo.ItemsSource = options;

            if (_blueprintCombo.Items.Count > 0)
            {
                _blueprintCombo.SelectedIndex = restoreIndex >= 0 ? restoreIndex : 0;
                if (_blueprintCombo.SelectedItem is BlueprintOption selected)
                    SelectActivityByKey(selected.Activity);
            }
        }
        finally
        {
            _suppressSelectionEvents = false;
        }

        if((_blueprintCombo.SelectedItem as BlueprintOption)?.BlueprintTypeId!=prevId)
        {
            _parameterSource="手工";
            _copyRuns=null;
        }
        if (results.Count == 0)
        {
            _actionHint.Text = string.IsNullOrEmpty(query) ? "未找到蓝图" : $"未找到匹配「{query}」的蓝图";
            ClearResult(_actionHint.Text, footer: $"蓝图计算：搜索「{query}」无结果");
            return;
        }

        _actionHint.Text = string.IsNullOrEmpty(query)
            ? $"已加载 {results.Count} 条蓝图"
            : $"匹配 {results.Count} 条蓝图";

        if (autoCalculate)
            Calculate();
    }

    private void Calculate()
    {
        // Don't tear down the grids before we know whether their rows changed.
        bool success = false;
        try { success = TryCalculate(); }
        finally { if (!success && _lastResult != null) ClearResult(); }
    }

    private bool TryCalculate()
    {
        if (_blueprintCombo.SelectedItem is not BlueprintOption bp)
        {
            _actionHint.Text = "请先搜索并选择一张蓝图";
            return false;
        }

        if (!TryParseInt(_runsBox.Text, out var runs) || runs < 1)
        {
            _actionHint.Text = "流程数必须为大于 0 的整数";
            return false;
        }
        if(_copyRuns is int available && runs>available)
        {
            _actionHint.Text=$"所选拷贝仅剩 {available} 流程";
            return false;
        }
        if (!TryParseInt(_meBox.Text, out var me) || me < 0 || me > 10)
        {
            _actionHint.Text = "ME 必须在 0 ~ 10 之间";
            return false;
        }
        if (!TryParseInt(_teBox.Text, out var te) || te < 0 || te > 20)
        {
            _actionHint.Text = "TE 必须在 0 ~ 20 之间";
            return false;
        }

        static double Percent(TextBox box)=>ParseDoubleOrDefault(box.Text,double.NaN);
        var matBonus=Percent(_matBonusBox);
        var timeBonus=Percent(_timeBonusBox);
        var costIndex=Percent(_costIndexBox);
        var bonus=Percent(_systemBonusBox);
        var pilot=_host.ActiveCharacterId;
        var prefs=SettingsView.Calculation(_services,pilot);
        SettingsView.SetJobRate(_facilityTaxBox,prefs.Facility);
        SettingsView.SetJobRate(_sccTaxBox,prefs.Scc);
        var facilityTax=Percent(_facilityTaxBox);
        var sccTax=Percent(_sccTaxBox);
        var salesTax=Percent(_salesTaxBox);
        var alpha=prefs.Alpha;
        var brokerFee=Percent(_brokerFeeBox);
        if(new[]{matBonus,timeBonus,costIndex,bonus,facilityTax,sccTax,salesTax,brokerFee}.Any(v=>!double.IsFinite(v)||v<0||v>100)
            || matBonus>=100 || timeBonus>=100 || salesTax+brokerFee>=100 || facilityTax>10 || facilityTax+sccTax+alpha>=100)
        {
            _actionHint.Text="设施税最高 10%，设施税、SCC 和 Alpha 合计须低于 100%，请核对销售费率及材料、时间加成。";
            return false;
        }

        var activity = (_activityCombo.SelectedItem as ActivityOption)?.Activity ?? bp.Activity;
        var regionId = (_regionCombo.SelectedItem as HubInfo)?.RegionId ?? 10000002;

        if(!double.TryParse(materialPercent.Text,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var mp) ||
           !double.TryParse(productPercent.Text,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var pp) ||
           !double.IsFinite(mp) || !double.IsFinite(pp) || mp is <=0 or >1000 || pp is <=0 or >1000)
        {
            _actionHint.Text="原料和产品价格比例应大于 0 且不超过 1,000%。";return false;
        }
        var permitted=pilot.HasValue && _services.Db.ListPilots(true).Any(p=>p.CharacterId==pilot &&
            p.Scopes.Split(' ').Contains("esi-skills.read_skills.v1"));
        var levels=permitted?_services.Characters.GetSkills(pilot).ToDictionary(x=>x.SkillId,x=>x.ActiveLevel):null;
        if (levels is { Count: 0 } && !_services.Characters.SnapshotTimes().ContainsKey((pilot!.Value, "skills")))
            levels = null;
        if(activity=="reaction" && _tatara.IsChecked==true)timeBonus=100-(100-timeBonus)*.75;
        var index=_costIndexBox.Tag as IndustryIndex;
        if(index!=null)
        {
            if(index.Activity!=activity){_actionHint.Text="请更新活动指数";return false;}
            index=_services.IndustryStore.Index(index.SystemId,activity,prefs.IncludeJobCost);
            costIndex=100*index.Rate;
            IndustrySystemPicker.ShowIndex(_costIndexBox,index);
        }
        var res = _services.Industry.CalculateBlueprint(
            blueprintTypeId: bp.BlueprintTypeId,
            activity: activity,
            runs: runs,
            me: me,
            te: te,
            facilityMaterialBonusPercent: matBonus,
            facilityTimeBonusPercent: timeBonus,
            systemCostIndexPercent: costIndex,
            facilityTaxPercent: facilityTax,
            sccTaxPercent: sccTax,
            salesTaxPercent: salesTax,
            brokerFeePercent: brokerFee,
            priceRegionId: regionId,materials:(IndustryEngine.Pricing)materials.SelectedIndex,
            product:(IndustryEngine.Pricing)product.SelectedIndex,materialPercent:mp,productPercent:pp,systemFeeBonusPercent:bonus,activeSkills:levels,alphaPercent:alpha,index:index);

        if (res is null)
        {
            var actText = activity.Equals("reaction", StringComparison.OrdinalIgnoreCase) ? "反应" : "制造";
            ClearResult($"「{bp.Name}」不支持「{actText}」活动，请切换活动类型",
                "费用构成：无可用配方", $"蓝图计算：{bp.Name} 在当前活动下无配方");
            return false;
        }

        _lastResult = res;
        _btnCopyMultibuy.IsEnabled = res.Materials.Count > 0;
        copyNet.IsEnabled = _btnCopyMultibuy.IsEnabled && stockSite.SelectedIndex >= 0 && stockSite.IsEnabled;
        _btnAddPlan.IsEnabled = true;

        var actLabel = res.Activity.Equals("reaction", StringComparison.OrdinalIgnoreCase) ? "反应" : "制造";
        _calcTitle.Text = $"{res.ProductName} ×{res.ProductQuantity:N0}  ←  {res.BlueprintName}（{actLabel} · ME {res.Me} / TE {res.Te} / {res.Runs} 流程）";

        var unitCost = res.ProductQuantity > 0 ? res.TotalCost / res.ProductQuantity : 0;
        var feeText=(index?.Label??"手工指数")+" · "+
            (res.HasAdjustedPrices?$"未减免材料 EIV {FormatIsk(res.Eiv)}":"调整价缺失或过期");
        if(res.InstallationKnown)
        {
            var sysFee=res.Eiv*(costIndex/100)*(1-bonus/100);
            feeText+=$" · 星系费 {costIndex:0.########}%（减免 {bonus:G}%）{sysFee:N2}"+
                $" · 设施税 {facilityTax:G}% {res.Eiv*(facilityTax/100):N2} · SCC {sccTax:G}% {res.Eiv*(sccTax/100):N2}"+
                $" · Alpha {alpha:G}% {res.Eiv*(alpha/100):N2} · 安装费合计 {FormatIsk(res.InstallFee)}";
            if(res.MaterialsPriced)
                feeText+=$"\n单价试算（ISK）　材料 {res.MaterialCost:N2} + 安装费 {res.InstallFee:N2} = {res.TotalCost:N2} · 单件成本 {res.TotalCost:N2}"+
                    $" ÷ {res.ProductQuantity:N0} 件 = {unitCost:N2} / 件 · 采购预算见生产规划";
        }
        else feeText+=" · 安装费待核，请核对星系指数和调整价";

        var totalVol = res.Materials.Sum(m => m.TotalVolume);

        var missingCost = !res.MaterialsPriced ? "缺价" : !res.InstallationKnown ? "待核" : null;
        _valMatCost.Text = res.MaterialsPriced ? FormatIskShort(res.MaterialCost) : "缺价";
        _valInstallFee.Text = res.InstallationKnown ? FormatIskShort(res.InstallFee) : "待核";
        _valTotalCost.Text = missingCost ?? FormatIskShort(res.TotalCost);
        _valUnitCost.Text = missingCost ?? FormatIskShort(unitCost);
        _valUnitPrice.Text = res.UnitProductPrice > 0 ? FormatIskShort(res.UnitProductPrice) : "无行情";
        _valGrossRev.Text = res.UnitProductPrice > 0 ? FormatIskShort(res.GrossRevenue) : "—";
        _valNetRev.Text = res.UnitProductPrice > 0 ? FormatIskShort(res.NetRevenue) : "—";
        _valProfit.Text = res.CanEstimateProfit ? FormatSignedIskShort(res.Profit) : "—";
        _valRoi.Text = res.CanEstimateProfit ? $"{res.RoiPercent:+0.00;-0.00;0.00}%" : "—";
        _valIskPerHour.Text = res.CanEstimateProfit ? FormatSignedIskShort(res.IskPerHour) : "—";
        _valTime.Text = FormatDuration(res.TimeSeconds);
        _valVolume.Text = $"{totalVol:N2} m³";

        if (!res.MaterialsPriced)
            feeText+=" · 缺价材料 · "+string.Join("、",res.Materials.Where(m=>m.UnitPrice<=0).Select(m=>m.Name));
        if((IndustryEngine.Pricing)product.SelectedIndex==IndustryEngine.Pricing.Buy)
            feeText+=res.UnitProductPrice>0?" · 成品即时出售按逐档均价，手工价优先":" · 成品买盘不足或报价无效";
        _feeInfoText.Text = feeText;

        var profitBrushKey = res.Profit >= 0 ? "PositiveBrush" : "DangerBrush";
        _valProfit.SetResourceReference(TextBlock.ForegroundProperty, profitBrushKey);
        _valRoi.SetResourceReference(TextBlock.ForegroundProperty, profitBrushKey);
        _valIskPerHour.SetResourceReference(TextBlock.ForegroundProperty, profitBrushKey);

        // 材料清单
        Func<int, BitmapImage?> loadIcon = _services.GetIconImage;
        var matRows = res.Materials.Select(m => new MaterialRowVm(
            m.TypeId,
            m.Name,
            m.BaseQtyPerRun,
            m.RequiredQty,
            m.UnitPrice>0?m.UnitPrice:null,
            m.UnitPrice>0?m.TotalCost:null,
            m.TotalVolume,
            m.HasBlueprint ? "可自制" : "原料") { IconLoader = loadIcon }).ToList();
        BusinessWorkspace.RefreshRows(_materialsGrid, matRows, row => row.TypeId);

        // 所需技能
        string Active(int id)=>pilot==null?"未选角色":!permitted?"无技能权限":levels==null?"技能未同步":
            levels.TryGetValue(id,out var level)?$"缓存 Lv.{level}":"无记录";
        var skillRows = res.Skills.Count > 0
            ? res.Skills.Select(s => new SkillRowVm(s.SkillId, s.SkillName, $"Lv.{s.RequiredLevel} / {Active(s.SkillId)}")).ToList()
            : [new SkillRowVm(0, "SDE 未列技能要求", "-")];
        BusinessWorkspace.RefreshRows(_skillsGrid, skillRows, row => row.SkillId);

        var hubName = (_regionCombo.SelectedItem as HubInfo)?.ShortName ?? "吉他";
        _actionHint.Text = "";
        _footerText.Text = $"{(activity=="reaction"?"反应仅报价，需低安、零安或虫洞的在线反应设施 · ":"")}{(levels==null?"未计角色技能":"按缓存技能计算")} · 参数来自{_parameterSource} · {(_copyRuns.HasValue?$"拷贝上限 {_copyRuns} · ":"")}SDE {_services.Db.GetSdeMeta("build_number","未知")} · {res.ProductName}（{res.Materials.Count} 种材料，{res.Skills.Count} 项技能，计价星域：{hubName}）";
        return true;
    }

    private void RefreshStock()
    {
        ++stockRequest;
        bindingStock=true;
        copyNet.IsEnabled=stockSite.IsEnabled=false;
        stockSite.ItemsSource=null;
        stockPilot=_host.ActiveCharacterId;
        try
        {
            stockOwner.ItemsSource=ScopeOption.List(_services.Characters).Where(x=>x.Key!="none").ToList();
            stockOwner.IsEnabled=stockPilot.HasValue;
            stockOwner.SelectedIndex=-1;
            if(stockPilot is not long pilot){stockStatus.Text="请选择已登录角色";return;}
            var saved=_services.Characters.BlueprintScope(pilot);
            stockOwner.SelectedValue=saved.Scope;
            if(stockOwner.SelectedIndex<0){stockStatus.Text="库存归属失效，请重选";return;}
            _=ReadStockAsync(restore:true,savedSite:saved.Site);
        }
        catch(Exception){stockStatus.Text="库存范围无法读取，请重新核对";}
        finally{bindingStock=false;}
    }

    private async Task ReadStockAsync(bool restore=false,long? savedSite=null,bool resetSite=false,bool copy=false)
    {
        if(stockPilot is not long pilot || pilot!=_host.ActiveCharacterId || stockOwner.SelectedItem is not ScopeOption owner) return;
        int request=++stockRequest;
        var recipe=_lastResult;
        long? site=restore?savedSite:resetSite?null:stockSite.SelectedValue as long?;
        if(site==0)site=null;
        copyNet.IsEnabled=stockSite.IsEnabled=false;
        stockStatus.Text="正在核对库存…";
        _actionHint.Text="";
        try
        {
            var (balance,labels)=await Task.Run(()=>
            {
                var data=_services.Characters.ProcurementStock(owner.Key,site,pilot);
                return (data,MainScheduleSnapshotLoader.LoadLocationLabels(_services.Db,data.Sites));
            });
            if(request!=stockRequest || pilot!=_host.ActiveCharacterId)return;
            bindingStock=true;
            var locations=new List<KeyValuePair<long,string>>{new(0,"全部地点")};
            foreach(long id in balance.Sites.Order())
                locations.Add(new(id,labels.TryGetValue(id,out var name)?$"{name} (#{id})":$"地点 #{id}"));
            stockSite.ItemsSource=locations;
            stockSite.SelectedValue=site??0;
            stockSite.IsEnabled=true;
            if(stockSite.SelectedIndex<0){stockStatus.Text="原地点已失效，请重选";return;}
            if(!restore && !copy)_services.Characters.SaveBlueprintScope(pilot,owner.Key,site);
            stockStatus.Text=balance.Status;
            copyNet.IsEnabled=_btnCopyMultibuy.IsEnabled;
            if(copy && recipe!=null && ReferenceEquals(recipe,_lastResult))
                CopyMultibuyToClipboard(balance.Quantities);
        }
        catch(Exception ex)
        {
            if(request!=stockRequest || pilot!=_host.ActiveCharacterId)return;
            stockSite.ItemsSource=null;
            stockSite.IsEnabled=false;
            stockStatus.Text=ex is System.IO.InvalidDataException?ex.Message:"库存核对失败，请检查数据后重试";
        }
        finally { if(request==stockRequest)bindingStock=false; }
    }

    internal static string[] ShoppingLines(IEnumerable<BlueprintMaterialLine> materials,IReadOnlyDictionary<int,long>? stock)
    {
        var lines=new List<string>();
        foreach(var group in materials.GroupBy(x=>x.TypeId))
        {
            long need=group.Sum(x=>x.RequiredQty)-(stock?.GetValueOrDefault(group.Key)??0);
            if(need>0)lines.Add($"{group.First().Name}\t{need}");
        }
        return lines.ToArray();
    }

    private void CopyMultibuyToClipboard(IReadOnlyDictionary<int,long>? stock=null)
    {
        if (_lastResult is null || _lastResult.Materials.Count == 0)
        {
            _actionHint.Text = "当前无材料可复制";
            return;
        }
        try
        {
            var lines=ShoppingLines(_lastResult.Materials,stock);
            if(lines.Length==0){_actionHint.Text="库存充足，无需采购，剪贴板未修改";return;}
            Clipboard.SetText(string.Join(Environment.NewLine,lines));
            _actionHint.Text = $"已复制 {lines.Length} 项{(stock==null?"全部材料":"待购缺口")}（EVE 多买格式）";
        }
        catch (Exception ex){_actionHint.Text = $"复制失败：{ex.Message}";}
    }

    private void AddCurrentToProductionPlan()
    {
        if (_lastResult is null)
        {
            _actionHint.Text = "请先完成蓝图计算";
            return;
        }

        var matBonus = ParseDoubleOrDefault(_matBonusBox.Text, 0);
        var timeBonus = ParseDoubleOrDefault(_timeBonusBox.Text, 0);

        var item = new ProductionPlanItem(
            Id: 0,
            BlueprintTypeId: _lastResult.BlueprintTypeId,
            BlueprintName: _lastResult.BlueprintName,
            Runs: _lastResult.Runs,
            Me: _lastResult.Me,
            Te: _lastResult.Te,
            MaterialBonusPercent: matBonus,
            TimeBonusPercent: timeBonus,
            Activity: _lastResult.Activity,
            Note: $"产物：{_lastResult.ProductName} ×{_lastResult.ProductQuantity:N0}");

        var id = _services.IndustryStore.AddProductionPlan(item);
        _actionHint.Text = $"已加入生产规划（#{id} · {_lastResult.BlueprintName} ×{_lastResult.Runs} 流程）。规划按设置重新计费，启用星系费用时使用吉他指数。";
    }

    private readonly CheckBox _tatara=new(){Content="反应·Tatara 工时 ×0.75",ToolTip="手动时间加成请勿重复计入此建筑加成"};
    private void ApplyDefaults()
    {
        var p=SettingsView.Calculation(_services,_host.ActiveCharacterId);
        SettingsView.SetFees(_services,_host,_salesTaxBox,_brokerFeeBox);
        materials.SelectedIndex=p.PriceIndex(p.MaterialPriceSource);
        product.SelectedIndex=p.PriceIndex(p.ProductPriceSource);
        SettingsView.SetJobRate(_facilityTaxBox,p.Facility,reset:true);
        SettingsView.SetJobRate(_sccTaxBox,p.Scc,reset:true);
        DefaultIndex(p);
    }

    private void DefaultIndex(SettingsView.ExtendedSettings p)
    {
        string activity=_activityCombo.SelectedIndex==1?"reaction":"manufacturing";
        var index=_services.IndustryStore.Index(30000142,activity,p.IncludeJobCost);
        IndustrySystemPicker.ShowIndex(_costIndexBox,index);
    }

    private void ResetFeeParams()
    {
        materials.SelectedIndex=product.SelectedIndex=0;
        materialPercent.Text=productPercent.Text="100";
        _matBonusBox.Text = "0";
        _timeBonusBox.Text = "0";
        _systemBonusBox.Text="0";
        _tatara.IsChecked=false;
        ApplyDefaults();
        _actionHint.Text = "已恢复默认设施与计费参数";
        if (_blueprintCombo.SelectedItem is BlueprintOption)
            Calculate();
    }

    private void SelectActivityByKey(string activity)
    {
        _suppressSelectionEvents = true;
        try
        {
            for (var i = 0; i < _activityCombo.Items.Count; i++)
            {
                if (_activityCombo.Items[i] is ActivityOption opt &&
                    opt.Activity.Equals(activity, StringComparison.OrdinalIgnoreCase))
                {
                    _activityCombo.SelectedIndex = i;
                    return;
                }
            }
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    private void ResetSummaryDisplay()
    {
        _valMatCost.Text = "—";
        _valInstallFee.Text = "—";
        _valTotalCost.Text = "—";
        _valUnitCost.Text = "—";
        _valUnitPrice.Text = "—";
        _valGrossRev.Text = "—";
        _valNetRev.Text = "—";
        _valProfit.Text = "—";
        _valRoi.Text = "—";
        _valIskPerHour.Text = "—";
        _valTime.Text = "—";
        _valVolume.Text = "—";
        _valProfit.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        _valRoi.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        _valIskPerHour.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
    }

    private void OnParamEnterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Calculate();
            e.Handled = true;
        }
    }

    private static TextBlock Lbl(string text) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static TextBlock CreateKpiValue() => new()
    {
        Text = "—",
        FontSize = 13,
        FontWeight = FontWeights.SemiBold,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static void AddKpiCell(Grid grid, int row, int col, string label, TextBlock valueBlock, double topMargin = 0)
    {
        var sp = new StackPanel { Margin = new Thickness(0, topMargin, 10, 0) };
        var lbl = new TextBlock { Text = label, FontSize = 11 };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        sp.Children.Add(lbl);
        sp.Children.Add(valueBlock);
        Grid.SetRow(sp, row);
        Grid.SetColumn(sp, col);
        grid.Children.Add(sp);
    }

    private static DataGridTextColumn MakeNumberColumn(string header, string bindingPath, string format, double width)
    {
        return new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(bindingPath) { Mode = BindingMode.OneTime, StringFormat = format },
            Width = width
        };
    }

    private static bool TryParseInt(string text, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static double ParseDoubleOrDefault(string text, double fallback) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static string FormatIsk(double value) => $"{value:N2} ISK";

    private static string FormatIskShort(double value)
    {
        var abs = Math.Abs(value);
        return $"{value:N2}";
    }

    private static string FormatSignedIskShort(double value)
    {
        var sign = value > 0 ? "+" : (value < 0 ? "-" : "");
        var abs = Math.Abs(value);
        return $"{sign}{abs:N2}";
    }

    private static string FormatDuration(double totalSeconds)
    {
        if (totalSeconds <= 0) return "0 秒";
        if(totalSeconds>=TimeSpan.MaxValue.TotalSeconds-1)return $"{totalSeconds:N0} 秒";
        var ts = TimeSpan.FromSeconds(Math.Ceiling(totalSeconds));
        if (ts.Days > 0) return $"{ts.Days}天 {ts.Hours}小时 {ts.Minutes}分";
        if (ts.Hours > 0) return $"{ts.Hours}小时 {ts.Minutes}分 {ts.Seconds}秒";
        if (ts.Minutes > 0) return $"{ts.Minutes}分 {ts.Seconds}秒";
        return $"{ts.Seconds}秒";
    }
}
