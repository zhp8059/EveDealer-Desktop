using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 工业制造 → 行星开发
/// （desktop/dealer_ui/planets.py + app/dealer/planets.py）。
/// </summary>
public sealed class PlanetsView : UserControl
{
    private readonly IHostNavigator _feeHost;
    private readonly DesktopServices _services;
    private readonly PilotDataView _colonies;
    internal bool ShowingColonies => _colonies.Parent is TabItem { IsSelected: true };
    internal void SelectActive()
    {
        _colonies.EnsurePilot();
        RefreshData();
    }

    private void RefreshFees()
    {
        _suppressEvents=true;
        try{SettingsView.SetFees(_services,_feeHost,_salesTaxBox,_brokerFeeBox,false);}
        finally{_suppressEvents=false;}
    }
    private readonly string _settingsPath;

    // 设施规格：PG（能量栅格）、CPU（与 app/dealer/planets.py FACILITY_SPECS 一致）
    private static readonly IReadOnlyDictionary<string, FacilitySpec> FacilitySpecs =
        new Dictionary<string, FacilitySpec>(StringComparer.Ordinal)
        {
            ["basic"] = new("basic", "基础工业设施", 800, 200),
            ["advanced"] = new("advanced", "高级工业设施", 700, 500),
            ["high_tech"] = new("high_tech", "高科技工厂", 400, 1100),
            ["launchpad"] = new("launchpad", "发射台", 700, 3600),
        };

    private static readonly IReadOnlyDictionary<string, string> FacilityShort =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["basic"] = "基础",
            ["advanced"] = "高级",
            ["high_tech"] = "高科",
            ["launchpad"] = "发射",
        };

    private static readonly string[] FacilityOrder = ["basic", "advanced", "high_tech", "launchpad"];

    // 指挥中心升级理论等级 -> (CPU, PG)（与 app/dealer/planets.py CC_CAPACITY 一致）
    private static readonly IReadOnlyDictionary<int, (double Cpu, double Pg)> CcCapacity =
        new Dictionary<int, (double Cpu, double Pg)>
        {
            [0] = (1675, 6000),
            [1] = (7057, 9000),
            [2] = (12136, 12000),
            [3] = (17215, 15000),
            [4] = (21315, 17000),
            [5] = (25415, 19000),
        };

    private static readonly IReadOnlyDictionary<int, string> TierFacility =
        new Dictionary<int, string>
        {
            [1] = "basic",
            [2] = "advanced",
            [3] = "advanced",
            [4] = "high_tech",
        };

    private static readonly IReadOnlyDictionary<string, string> PriceModeLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sell"] = "卖单",
            ["buy"] = "买单",
            ["average"] = "平均价",
            ["adjusted"] = "调整价",
        };

    private static readonly IReadOnlyDictionary<string, string> PriceAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["jita_sell"] = "sell",
            ["jita_buy"] = "buy",
            ["sell"] = "sell",
            ["buy"] = "buy",
            ["average"] = "average",
            ["adjusted"] = "adjusted",
        };

    private static readonly PriceModeOption[] PriceModeOptions =
    [
        new("sell", "卖单"),
        new("buy", "买单"),
        new("average", "平均价"),
        new("adjusted", "调整价"),
    ];

    private static readonly TierOption[] ChainTierOptions =
    [
        new(null, "全部"),
        new(1, "P1"),
        new(2, "P2"),
        new(3, "P3"),
        new(4, "P4"),
    ];

    private static readonly TierOption[] PlanTierOptions =
    [
        new(1, "P1"),
        new(2, "P2"),
        new(3, "P3"),
        new(4, "P4"),
    ];

    private static readonly IntOption[] CcSkillOptions =
    [
        new(0), new(1), new(2), new(3), new(4), new(5),
    ];

    // 行星数据状态
    private readonly Dictionary<int, PlanetSchematic> _byOutput = new();
    private readonly List<PlanetSchematic> _recipes = [];
    private readonly Dictionary<int, HashSet<int>> _usedBy = new();
    private Dictionary<int,(string Name,double Average,double Adjusted)> _items = new();
    private List<PlanetPlan> _plans = [];
    private (PlanRowVm? Row, string Text) _lastDetail;
    private (int Version, int Region, int From, int To, PlanetSettings Settings)? _planKey;
    private (int Id, string Name, double Input, double Output)[] _planData = [];
    private bool _hasData;
    private int _recipeVersion=-1;
    private bool _suppressEvents;


    // Tab 1: 加工链控件
    private readonly TextBox _chainSearchBox = new() { Width = 180 };
    private readonly ComboBox _chainTierBox = new() { Width = 72 };
    private readonly TextBlock _chainCountText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(12, 0, 0, 0),
        FontSize = 12
    };
    private readonly PlanetGrid _chainListGrid = new() { RowHeight = 26 };
    private readonly TextBlock _chainTitleText = new()
    {
        Text = "请选择产物查看加工链",
        Margin = new Thickness(0, 4, 0, 2),
        FontWeight = FontWeights.SemiBold,
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock _chainUsageText = new()
    {
        Text = "",
        Margin = new Thickness(0, 0, 0, 4),
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TreeView _chainTree = new() { BorderThickness = new Thickness(1) };

    // Tab 2: 加工方案控件
    private readonly ComboBox _inputModeBox = new() { Width = 78 };
    private readonly ComboBox _outputModeBox = new() { Width = 78 };
    private readonly TextBox _salesTaxBox = new() { Width = 60 };
    private readonly TextBox _brokerFeeBox = new() { Width = 60 };
    private readonly TextBox _importTaxBox = new() { Width = 60 };
    private readonly TextBox _exportTaxBox = new() { Width = 60 };
    private readonly ComboBox _ccSkillBox = new() { Width = 52 };
    private readonly ComboBox _minTierBox = new() { Width = 58 };
    private readonly TextBox _hoursBox = new() { Width = 52 };
    private readonly CheckBox _optimizeCheck = new()
    {
        Content = "优化",
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(4, 0, 8, 0)
    };
    private readonly Button _recalcBtn = new() { Content = "重新计算" };
    private readonly TextBlock _regionHintText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(12, 0, 0, 0),
        FontSize = 12
    };
    private readonly ComboBox _tierFromBox = new() { Width = 58 };
    private readonly ComboBox _tierToBox = new() { Width = 58 };
    private readonly TextBox _planSearchBox = new() { Width = 180 };
    private readonly TextBlock _planCountText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(10, 0, 0, 0),
        FontSize = 12
    };
    private readonly PlanetGrid _planGrid = new() { RowHeight = 26 };
    private readonly TextBox _planDetailBox = new()
    {
        IsReadOnly = true,
        IsUndoEnabled = false,
        TextWrapping = TextWrapping.Wrap,
        AcceptsReturn = true,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalContentAlignment = VerticalAlignment.Top,
        Height = 190,
        FontSize = 12
    };

    // 页底状态栏
    private readonly TextBlock _statusText = new()
    {
        Margin = new Thickness(2, 4, 2, 0),
        FontSize = 12,
        Text = "行星开发：就绪"
    };

    public PlanetsView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _feeHost=host;
        _colonies = new(services, Core.Services.PilotReads.Resource.Colony, () => host.ActiveCharacterId);

        var cfgDir = Path.GetDirectoryName(_services.ConfigPath);
        _settingsPath = Path.Combine(string.IsNullOrEmpty(cfgDir) ? AppContext.BaseDirectory : cfgDir, "planet-settings.json");

        _chainCountText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _chainUsageText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _regionHintText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _planCountText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _chainTree.SetResourceReference(Control.BackgroundProperty, "PanelBgBrush");
        _chainTree.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        _chainTree.SetResourceReference(Control.BorderBrushProperty, "BorderBrushMain");
        _recalcBtn.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");

        InitComboBoxes();
        BuildChainGridColumns();
        BuildPlanGridColumns();
        BusinessWorkspace.UseFlatRows(_chainListGrid);
        VirtualizingPanel.SetCacheLength(_chainListGrid, new VirtualizationCacheLength(0, 0.25));
        BusinessWorkspace.UseFlatRows(_planGrid);
        VirtualizingPanel.SetCacheLength(_planGrid, new VirtualizationCacheLength(0, 0.25));
        ConfigurePlanRowStyle();
        // Switching tabs unloads the grid even though the page still owns its rows.
        Unloaded += (_, _) =>
        {
            _chainListGrid.ClearSpareRows();
            _planGrid.ClearSpareRows();
        };
        ApplySettingsToUi(LoadSettings());

        var root = new Grid { Margin = new Thickness(4) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "加工链", Content = BuildChainTab() });
        tabs.Items.Add(new TabItem { Header = "加工方案", Content = BuildPlanTab() });
        tabs.Items.Add(new TabItem { Header = "角色殖民地", Content = _colonies });
        Grid.SetRow(tabs, 0);
        root.Children.Add(tabs);

        Grid.SetRow(_statusText, 1);
        root.Children.Add(_statusText);

        Content = root;
    }

    public void RefreshData()
    {
        try
        {
            RefreshFees();
            UpdateRegionHint();
            var version=_services.Db.SdeVersion;
            if(_hasData && version==_recipeVersion)
            {
                // The chain contains only SDE data. Keep the user's selection and expanded nodes.
                _items=_services.ExtendedStore.PlanetItems(_byOutput.Keys.Concat(_usedBy.Keys));
                Recalculate(save:false,showValidationDialog:false);
                return;
            }
            var rows = _services.ExtendedStore.ListPlanetSchematics();
            if (rows.Count == 0)
            {
                _hasData = false;
                _items.Clear();
                _byOutput.Clear();
                _recipes.Clear();
                _usedBy.Clear();
                ClearPlans();
                _chainListGrid.ItemsSource = null;
                _chainTree.Items.Clear();
                _chainCountText.Text = "共 0 个产物";
                _planCountText.Text = "共 0 个方案";
                _chainTitleText.Text = "未导入行星配方数据";
                _chainUsageText.Text = "请先在「设置」页下载并导入 SDE 数据（planetSchematics.jsonl）。";
                _planDetailBox.Text = "未导入行星配方数据（planetSchematics.jsonl）。\n请前往「设置」页下载并导入 SDE 数据后返回本页。";
                _statusText.Text = "无法加载行星配方：尚未导入 planetSchematics.jsonl。";
                return;
            }

            LoadSchematics(rows);
            _recipeVersion=version;
            _hasData = true;
            RefreshChainList(reload: true);
            Recalculate(save: false, showValidationDialog: false);
        }
        catch (Exception ex)
        {
            _hasData = false;
            ClearPlans();
            _chainListGrid.ItemsSource = null;
            _chainTree.Items.Clear();
            _chainCountText.Text = _planCountText.Text = "—";
            _chainTitleText.Text = "无法加载行星配方";
            _chainUsageText.Text = ex.Message;
            _planDetailBox.Text = $"加载行星配方失败：{ex.Message}";
            _statusText.Text = $"无法加载行星配方：{ex.Message}";
        }
    }

    private void InitComboBoxes()
    {
        foreach (var opt in ChainTierOptions)
            _chainTierBox.Items.Add(opt);
        _chainTierBox.SelectedIndex = 0;
        _chainTierBox.SelectionChanged += (_, _) =>
        {
            if (!_suppressEvents) RefreshChainList();
        };

        foreach (var opt in PriceModeOptions)
        {
            _inputModeBox.Items.Add(opt);
            _outputModeBox.Items.Add(opt);
        }

        foreach (var opt in CcSkillOptions)
            _ccSkillBox.Items.Add(opt);

        foreach (var opt in PlanTierOptions)
        {
            _minTierBox.Items.Add(opt);
            _tierFromBox.Items.Add(opt);
            _tierToBox.Items.Add(opt);
        }

        _suppressEvents = true;
        _tierFromBox.SelectedIndex = 0; // P1
        _tierToBox.SelectedIndex = 3;   // P4
        _suppressEvents = false;
    }

    private void BindProductSearch(TextBox input, Action filter, Action apply)
    {
        bool composing = false, pending = false;
        void FinishComposition()
        {
            composing = false;
            if (!pending) return;
            pending = false;
            filter();
        }

        // Don't drop a selected product while the IME is still composing its name.
        TextCompositionManager.AddPreviewTextInputStartHandler(input, (_, e) =>
        {
            if (e.TextComposition.AutoComplete == TextCompositionAutoComplete.Off) composing = true;
        });
        input.AddHandler(TextCompositionManager.TextInputEvent,
            new TextCompositionEventHandler((_, _) => FinishComposition()), handledEventsToo: true);
        input.LostKeyboardFocus += (_, _) => FinishComposition();
        input.TextChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            if (composing) pending = true;
            else filter();
        };
        input.KeyDown += (_, e) =>
        {
            if (composing) return;
            if (e.Key == Key.Enter) apply();
            else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && input.Text.Length > 0)
                input.Clear();
            else return;
            e.Handled = true;
        };
    }

    private UIElement BuildChainTab()
    {
        var grid = new Grid { Margin = new Thickness(6) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        top.Children.Add(Lbl("搜索物品 "));
        BindProductSearch(_chainSearchBox,
            () => { if (_hasData) RefreshChainList(); },
            () => RefreshChainList());
        top.Children.Add(_chainSearchBox);

        top.Children.Add(Lbl("  层级 "));
        top.Children.Add(_chainTierBox);

        var btnFilter = new Button { Content = "筛选", Margin = new Thickness(6, 0, 0, 0) };
        btnFilter.Click += (_, _) => RefreshChainList();
        top.Children.Add(btnFilter);
        top.Children.Add(_chainCountText);

        Grid.SetRow(top, 0);
        grid.Children.Add(top);

        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 300 });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 360 });

        Grid.SetColumn(_chainListGrid, 0);
        split.Children.Add(_chainListGrid);

        var splitter = new GridSplitter
        {
            Width = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Transparent
        };
        Grid.SetColumn(splitter, 1);
        split.Children.Add(splitter);

        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid.SetRow(_chainTitleText, 0);
        right.Children.Add(_chainTitleText);
        Grid.SetRow(_chainUsageText, 1);
        right.Children.Add(_chainUsageText);

        var treeHeader = BuildChainTreeHeader();
        Grid.SetRow(treeHeader, 2);
        right.Children.Add(treeHeader);

        ScrollViewer.SetHorizontalScrollBarVisibility(_chainTree, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_chainTree, ScrollBarVisibility.Auto);
        Grid.SetRow(_chainTree, 3);
        right.Children.Add(_chainTree);

        Grid.SetColumn(right, 2);
        split.Children.Add(right);

        Grid.SetRow(split, 1);
        grid.Children.Add(split);

        _chainListGrid.SelectionChanged += (_, _) =>
        {
            if (!_suppressEvents) ShowChainRecipe();
        };

        return grid;
    }

    private Border BuildChainTreeHeader()
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1, 1, 1, 0),
            Padding = new Thickness(8, 5, 8, 5)
        };
        border.SetResourceReference(Border.BackgroundProperty, "PanelBgBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(65) });

        var c0 = new TextBlock { Text = "产物", FontWeight = FontWeights.SemiBold };
        var c1 = new TextBlock { Text = "数量/周期", FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Right };
        var c2 = new TextBlock { Text = "层级", FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center };
        Grid.SetColumn(c0, 0);
        Grid.SetColumn(c1, 1);
        Grid.SetColumn(c2, 2);
        headerGrid.Children.Add(c0);
        headerGrid.Children.Add(c1);
        headerGrid.Children.Add(c2);

        border.Child = headerGrid;
        return border;
    }

    private UIElement BuildPlanTab()
    {
        var grid = new Grid { Margin = new Thickness(6) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var settingsBox = new Expander
        {
            Header = "方案设置",
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(6, 4, 6, 4)
        };
        var settingsStack = new StackPanel();

        // 第一行：进口/出口价格与税费
        var row1 = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        row1.Children.Add(Lbl("进口价格 "));
        row1.Children.Add(_inputModeBox);
        row1.Children.Add(Lbl("  出口价格 "));
        row1.Children.Add(_outputModeBox);
        row1.Children.Add(Lbl("  销售税 % "));
        row1.Children.Add(_salesTaxBox);
        row1.Children.Add(Lbl("  中介费 % "));
        row1.Children.Add(_brokerFeeBox);
        row1.Children.Add(Lbl("  进口有效税率 % "));
        row1.Children.Add(_importTaxBox);
        row1.Children.Add(Lbl("  出口有效税率 % "));
        row1.Children.Add(_exportTaxBox);
        settingsStack.Children.Add(row1);

        // 第二行：指挥中心技能、最低生产、小时数、优化、重新计算、说明、参考价
        var row2 = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        row2.Children.Add(Lbl("指挥中心技能 "));
        row2.Children.Add(_ccSkillBox);
        row2.Children.Add(Lbl("  最低生产 "));
        row2.Children.Add(_minTierBox);
        row2.Children.Add(Lbl("  小时数 "));
        row2.Children.Add(_hoursBox);
        row2.Children.Add(_optimizeCheck);

        void InvalidatePlans(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _planGrid.ItemsSource == null) return;
            ClearPlans();
            _planCountText.Text = "参数已修改";
            _planDetailBox.Text = "请重新计算加工方案。";
        }
        foreach (var box in new[] { _salesTaxBox, _brokerFeeBox, _importTaxBox, _exportTaxBox, _hoursBox })
            box.TextChanged += InvalidatePlans;
        foreach (var choice in new[] { _inputModeBox, _outputModeBox, _ccSkillBox, _minTierBox, _tierFromBox, _tierToBox })
            choice.SelectionChanged += InvalidatePlans;
        _optimizeCheck.Checked += InvalidatePlans;
        _optimizeCheck.Unchecked += InvalidatePlans;
        _recalcBtn.Click += (_, _) => Recalculate(save: true, showValidationDialog: true);
        row2.Children.Add(_recalcBtn);

        var btnHelp = new Button { Content = "说明", Margin = new Thickness(6, 0, 0, 0) };
        btnHelp.Click += (_, _) => ShowHelp();
        row2.Children.Add(btnHelp);

        row2.Children.Add(_regionHintText);
        settingsStack.Children.Add(row2);

        // 第三行：目标层级起止 + 搜索物品 + 筛选
        var row3 = new WrapPanel();
        row3.Children.Add(Lbl("目标层级  从 "));
        row3.Children.Add(_tierFromBox);
        row3.Children.Add(Lbl("  到 "));
        row3.Children.Add(_tierToBox);
        row3.Children.Add(Lbl("  搜索物品 "));
        BindProductSearch(_planSearchBox,
            () => { if (_planGrid.ItemsSource != null) FilterPlans(); },
            () => Recalculate(save: false, showValidationDialog: true));
        row3.Children.Add(_planSearchBox);

        var btnPlanFilter = new Button { Content = "筛选", Margin = new Thickness(6, 0, 0, 0) };
        btnPlanFilter.Click += (_, _) => Recalculate(save: false, showValidationDialog: true);
        row3.Children.Add(btnPlanFilter);
        row3.Children.Add(_planCountText);
        settingsStack.Children.Add(row3);

        settingsBox.Content = settingsStack;
        Grid.SetRow(settingsBox, 0);
        grid.Children.Add(settingsBox);

        // 方案结果表
        _planGrid.SelectionChanged += (_, _) =>
        {
            if (!_suppressEvents) ShowPlanDetail();
        };
        Grid.SetRow(_planGrid, 1);
        grid.Children.Add(_planGrid);

        // 方案详情
        var detailBox = new GroupBox
        {
            Header = "方案详情",
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(6, 4, 6, 4)
        };
        var detailStack = new StackPanel();
        detailStack.Children.Add(_planDetailBox);

        var btnCopy = new Button
        {
            Content = "复制进口/采集清单",
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 4, 0, 0)
        };
        btnCopy.Click += (_, _) => CopyImports();
        detailStack.Children.Add(btnCopy);

        detailBox.Content = detailStack;
        Grid.SetRow(detailBox, 2);
        grid.Children.Add(detailBox);

        return grid;
    }

    private void BuildChainGridColumns()
    {
        _chainListGrid.Columns.Clear();
        _chainListGrid.Columns.Add(MakeTextColumn("层级", nameof(ChainRowVm.TierText), 55));
        _chainListGrid.Columns.Add(MakeTextColumn("产物", nameof(ChainRowVm.Name), 190));
        _chainListGrid.Columns.Add(MakeTextColumn("周期", nameof(ChainRowVm.CycleTimeText), 70));
        _chainListGrid.Columns.Add(MakeTextColumn("每周期产量", nameof(ChainRowVm.OutputQtyText), 90));
    }

    private void BuildPlanGridColumns()
    {
        _planGrid.Columns.Clear();
        _planGrid.Columns.Add(MakeTextColumn("层级", nameof(PlanRowVm.TierText), 50));
        _planGrid.Columns.Add(MakeTextColumn("产物", nameof(PlanRowVm.TargetName), 165));
        _planGrid.Columns.Add(MakeTextColumn("评价", nameof(PlanRowVm.RatingText), 70));
        _planGrid.Columns.Add(MakeTextColumn("产量/时", nameof(PlanRowVm.OutPerHourText), 75));
        _planGrid.Columns.Add(MakeTextColumn("需要的设施", nameof(PlanRowVm.FacilitiesText), 170));
        _planGrid.Columns.Add(MakeTextColumn("进口成本", nameof(PlanRowVm.ImportCostText), 95));
        _planGrid.Columns.Add(MakeTextColumn("出口收入", nameof(PlanRowVm.RevenueText), 95));
        _planGrid.Columns.Add(MakeTextColumn("利润/时", nameof(PlanRowVm.ProfitHourText), 95));
        _planGrid.Columns.Add(MakeTextColumn("利润/天", nameof(PlanRowVm.ProfitDayText), 100));
        _planGrid.Columns.Add(MakeTextColumn("利润率", nameof(PlanRowVm.MarginText), 70));
        _planGrid.Columns.Add(MakeTextColumn("单星", nameof(PlanRowVm.FitText), 65));
    }

    private void ConfigurePlanRowStyle()
    {
        var rowStyle = new Style(typeof(DataGridRow));
        var lossTrigger = new MultiDataTrigger();
        lossTrigger.Conditions.Add(new Condition
        {
            Binding = new Binding(nameof(PlanRowVm.IsLoss)) { Mode = BindingMode.OneTime },
            Value = true
        });
        lossTrigger.Conditions.Add(new Condition
        {
            Binding = new Binding(nameof(DataGridRow.IsSelected))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.Self)
            },
            Value = false
        });
        lossTrigger.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("DangerBrush")));
        rowStyle.Triggers.Add(lossTrigger);
        _planGrid.RowStyle = rowStyle;
    }

    private readonly Style _cell = PilotHubView.CenteredCell();

    private DataGridTextColumn MakeTextColumn(string header, string bindingPath, double width) => new()
    {
        // Rows are immutable. Rebinding a recycled cell reads the new row once.
        Header = header, Width = width, Binding = new Binding(bindingPath) { Mode = BindingMode.OneTime }, ElementStyle = _cell
    };

    private static TextBlock Lbl(string text) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center
    };

    // ------------------------------------------------------------------
    // 设置读写（默认参数与 app/config.py 一致）
    // ------------------------------------------------------------------
    private PlanetSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var loaded = JsonSerializer.Deserialize<PlanetSettings>(
                    File.ReadAllText(_settingsPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (loaded is not null)
                    return NormalizeSettings(loaded);
            }
        }
        catch
        {
            // 使用默认值
        }
        var fees=SettingsView.Calculation(_services,_feeHost.ActiveCharacterId);
        return new PlanetSettings{FollowGlobalFees=true,SalesTax=fees.SalesTaxPercent/100,BrokerFee=fees.BrokerFeePercent/100};
    }

    private static PlanetSettings NormalizeSettings(PlanetSettings s)
    {
        var inMode = NormalizeMode(s.InputMode, "buy");
        var outMode = NormalizeMode(s.OutputMode, "sell");
        return new PlanetSettings
        {
            FollowGlobalFees=s.FollowGlobalFees,
            InputMode = inMode,
            OutputMode = outMode,
            SalesTax = Math.Clamp(s.SalesTax, 0.0, 1.0),
            BrokerFee = Math.Clamp(s.BrokerFee, 0.0, 1.0),
            ImportTax = Math.Clamp(s.ImportTax, 0.0, 1.0),
            ExportTax = Math.Clamp(s.ExportTax, 0.0, 1.0),
            CcSkill = Math.Clamp(s.CcSkill, 0, 5),
            MinTier = Math.Clamp(s.MinTier, 1, 4),
            Optimize = s.Optimize,
            Hours = Math.Clamp(s.Hours, 1, 720)
        };
    }

    private static string NormalizeMode(string? mode, string fallback)
    {
        var key = (mode ?? "").Trim();
        if (PriceAliases.TryGetValue(key, out var mapped))
            return mapped;
        return fallback;
    }

    private void ApplySettingsToUi(PlanetSettings s)
    {
        _suppressEvents = true;
        try
        {
            SelectPriceMode(_inputModeBox, s.InputMode);
            SelectPriceMode(_outputModeBox, s.OutputMode);
            _salesTaxBox.Text = (s.SalesTax * 100.0).ToString("0.000", CultureInfo.InvariantCulture);
            _brokerFeeBox.Text = (s.BrokerFee * 100.0).ToString("0.000", CultureInfo.InvariantCulture);
            if(s.FollowGlobalFees)SettingsView.SetFees(_services,_feeHost,_salesTaxBox,_brokerFeeBox);
            _importTaxBox.Text = (s.ImportTax * 100.0).ToString("0.000", CultureInfo.InvariantCulture);
            _exportTaxBox.Text = (s.ExportTax * 100.0).ToString("0.000", CultureInfo.InvariantCulture);
            _ccSkillBox.SelectedIndex = Math.Clamp(s.CcSkill, 0, 5);
            _minTierBox.SelectedIndex = Math.Clamp(s.MinTier - 1, 0, 3);
            _hoursBox.Text = s.Hours.ToString(CultureInfo.InvariantCulture);
            _optimizeCheck.IsChecked = s.Optimize;
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private static void SelectPriceMode(ComboBox combo, string mode)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is PriceModeOption opt && string.Equals(opt.Key, mode, StringComparison.Ordinal))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private bool TryReadSettings(out PlanetSettings settings, out string error)
    {
        settings = new PlanetSettings();
        error = "";

        if (_inputModeBox.SelectedItem is not PriceModeOption inOpt ||
            _outputModeBox.SelectedItem is not PriceModeOption outOpt)
        {
            error = "价格口径无效。";
            return false;
        }

        if (!TryParsePercent(_salesTaxBox.Text, "销售税", out var salesTax, out error) ||
            !TryParsePercent(_brokerFeeBox.Text, "中介费", out var brokerFee, out error) ||
            !TryParsePercent(_importTaxBox.Text, "进口关税", out var importTax, out error) ||
            !TryParsePercent(_exportTaxBox.Text, "出口关税", out var exportTax, out error))
        {
            return false;
        }

        if(salesTax+brokerFee>=1){error="销售税和中介费合计必须小于 100%";return false;}
        var ccSkill = _ccSkillBox.SelectedItem is IntOption skillOpt ? skillOpt.Value : 4;
        if (ccSkill < 0 || ccSkill > 5)
        {
            error = "指挥中心技能应在 0 到 5 之间。";
            return false;
        }

        var minTier = _minTierBox.SelectedItem is TierOption minOpt && minOpt.Tier.HasValue ? minOpt.Tier.Value : 2;
        if (minTier < 1 || minTier > 4)
        {
            error = "最低生产层级无效。";
            return false;
        }

        if (!int.TryParse(_hoursBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours) || hours < 1 || hours > 720)
        {
            error = "小时数应为 1 到 720 之间的整数。";
            return false;
        }

        settings = new PlanetSettings
        {
            InputMode = inOpt.Key,
            OutputMode = outOpt.Key,
            FollowGlobalFees=_salesTaxBox.Tag as string==_salesTaxBox.Text && _brokerFeeBox.Tag as string==_brokerFeeBox.Text,
            SalesTax = salesTax,
            BrokerFee = brokerFee,
            ImportTax = importTax,
            ExportTax = exportTax,
            CcSkill = ccSkill,
            MinTier = minTier,
            Optimize = _optimizeCheck.IsChecked == true,
            Hours = hours
        };
        return true;
    }

    private static bool TryParsePercent(string? raw, string label, out double ratio, out string error)
    {
        ratio = 0.0;
        error = "";
        var text = (raw ?? "").Replace(",", "").Trim();
        if (string.IsNullOrEmpty(text))
            return true;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            error = $"{label}必须是数字（百分数）。";
            return false;
        }
        if (!double.IsFinite(value) || value < 0 || value > 100)
        {
            error = $"{label}应在 0 到 100 之间。";
            return false;
        }
        ratio = value / 100.0;
        return true;
    }

    private void SaveSettings(PlanetSettings settings)
    {
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
    }

    private int GetCurrentRegionId() =>
        _services.Config.DefaultOriginRegion > 0 ? _services.Config.DefaultOriginRegion : 10000002;

    private string GetPriceRegionName()
    {
        var rid = GetCurrentRegionId();
        return AppConfig.Hubs.TryGetValue(rid, out var hub) ? hub.Name : rid.ToString(CultureInfo.InvariantCulture);
    }

    private void UpdateRegionHint()
    {
        _regionHintText.Text = $"参考价：{GetPriceRegionName()}（本地缓存）";
    }

    // ------------------------------------------------------------------
    // 行星配方加载与层级推导（1:1 复刻 PlanetPlanner）
    // ------------------------------------------------------------------
    private void LoadSchematics(IReadOnlyList<SdePlanetSchematicRow> rows)
    {
        _byOutput.Clear();
        _recipes.Clear();
        _usedBy.Clear();
        _items.Clear();

        var allIds = new HashSet<int>();
        foreach (var row in rows)
        {
            var inputs = ParseInputsJson(row.InputsJson);
            if (row.CycleTime <= 0 || row.OutputTypeId <= 0 || row.OutputQuantity <= 0 || inputs.Count == 0)
                throw new InvalidDataException($"行星配方 #{row.SchematicId} 缺少有效周期、产出或投入。");
            var rec = new PlanetSchematic
            {
                SchematicId = row.SchematicId,
                Name = !string.IsNullOrWhiteSpace(row.NameZh) ? row.NameZh
                    : !string.IsNullOrWhiteSpace(row.NameEn) ? row.NameEn
                    : $"配方 {row.SchematicId}",
                NameEn = row.NameEn,
                CycleTime = row.CycleTime,
                OutputTypeId = row.OutputTypeId,
                OutputQuantity = row.OutputQuantity,
                Inputs = inputs
            };

            if (!_byOutput.TryAdd(rec.OutputTypeId, rec))
                throw new InvalidDataException($"产物 #{rec.OutputTypeId} 存在多份配方。");
            _recipes.Add(rec);

            allIds.Add(rec.OutputTypeId);
            foreach (var inp in rec.Inputs)
                allIds.Add(inp.TypeId);
        }

        foreach (var rec in _recipes)
        {
            foreach (var inp in rec.Inputs)
            {
                if (!_usedBy.TryGetValue(inp.TypeId, out var set))
                {
                    set = [];
                    _usedBy[inp.TypeId] = set;
                }
                set.Add(rec.OutputTypeId);
            }
        }

        _items = _services.ExtendedStore.PlanetItems(allIds);
        ComputeTiers();
    }

    private static List<SchematicInput> ParseInputsJson(string json)
    {
        var list = new List<SchematicInput>();
        using var doc = JsonDocument.Parse(json);
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if ((!TryReadInt(el, "type_id", out var tid) && !TryReadInt(el, "typeID", out tid) &&
                 !TryReadInt(el, "_key", out tid)) || tid <= 0 || !TryReadInt(el, "quantity", out int qty) || qty <= 0)
                throw new InvalidDataException("行星配方含无效投入，无法核算。");
            list.Add(new SchematicInput(tid, qty));
        }
        return list;
    }

    private static bool TryReadInt(JsonElement obj, string propName, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(propName, out var el))
            return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
            return true;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d))
        {
            value = (int)d;
            return true;
        }
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out value))
            return true;
        return false;
    }

    private string ResolveName(int typeId, string? fallback = null)
    {
        if (_items.TryGetValue(typeId, out var item) && !string.IsNullOrWhiteSpace(item.Name))
            return item.Name;
        if (!string.IsNullOrWhiteSpace(fallback))
            return fallback;
        return $"物品 {typeId}";
    }

    private void ComputeTiers()
    {
        foreach (var rec in _recipes)
            rec.Tier = 0;

        var cache = new Dictionary<int, int>();

        int TierOf(int typeId, HashSet<int> stack)
        {
            if (cache.TryGetValue(typeId, out var cached))
                return cached;
            if (!_byOutput.TryGetValue(typeId, out var rec)) return 0;
            if (!stack.Add(typeId)) throw new InvalidDataException($"行星配方 #{typeId} 出现循环。");

            var maxIn = 0;
            foreach (var inp in rec.Inputs)
            {
                var t = TierOf(inp.TypeId, stack);
                if (t > maxIn) maxIn = t;
            }
            stack.Remove(typeId);
            var tier = 1 + maxIn;
            if (tier > 4) throw new InvalidDataException($"行星配方 #{typeId} 超出 P4 层级。");
            cache[typeId] = tier;
            return tier;
        }

        var visiting = new HashSet<int>();
        foreach (var rec in _recipes)
            rec.Tier = TierOf(rec.OutputTypeId, visiting);
    }

    private IOrderedEnumerable<PlanetSchematic> OrderedSchematics() =>
        _recipes.OrderBy(rec => rec.Tier)
            .ThenBy(rec => ResolveName(rec.OutputTypeId, rec.Name), StringComparer.CurrentCulture);

    private void RefreshChainList(bool reload = false)
    {
        if (!_hasData) return;
        var tier = (_chainTierBox.SelectedItem as TierOption)?.Tier;
        var query = _chainSearchBox.Text.Trim();
        var previous = _chainListGrid.SelectedItem;
        var rows = reload ? OrderedSchematics().Select(rec => new ChainRowVm(
            rec.OutputTypeId,
            $"P{rec.Tier}",
            ResolveName(rec.OutputTypeId, rec.Name),
            rec.CycleTime.ToString(CultureInfo.InvariantCulture),
            rec.OutputQuantity.ToString(CultureInfo.InvariantCulture),
            $"{ResolveName(rec.OutputTypeId)} {rec.Name} {rec.NameEn}")).ToList() : null;

        bool Matches(object item)
        {
            var row = (ChainRowVm)item;
            return (!tier.HasValue || _byOutput[row.TypeId].Tier == tier) &&
                row.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        FilterRows(_chainListGrid, rows, tier == null && query.Length == 0 ? null : Matches, row => row.TypeId);
        _chainCountText.Text = $"共 {_chainListGrid.Items.Count} 个产物";
        if (reload || previous == null || !ReferenceEquals(previous, _chainListGrid.SelectedItem))
            ShowChainRecipe();
    }

    private void ShowChainRecipe()
    {
        _chainTree.Items.Clear();
        if (!_hasData || _chainListGrid.SelectedItem is not ChainRowVm selected)
        {
            _chainTitleText.Text = _chainListGrid.Items.Count == 0 ? "没有匹配的产物" : "请选择产物查看加工链";
            _chainUsageText.Text = "";
            return;
        }

        var node = BuildRecipeTree(selected.TypeId, 0, new HashSet<int>());
        var label = node.IsRecipe ? $"P{node.Tier}" : "P0";
        _chainTitleText.Text = node.IsRecipe
            ? $"{node.Name}（{label}）｜ 每周期 {(node.CycleTime > 0 ? node.CycleTime.ToString(CultureInfo.InvariantCulture) : "-")} 秒，产出 {FmtQty(node.OutputQuantity)}"
            : node.Name;

        if (_usedBy.TryGetValue(selected.TypeId, out var userIds) && userIds.Count > 0)
        {
            var users = userIds
                .Where(id => _byOutput.ContainsKey(id))
                .Select(id => _byOutput[id])
                .OrderBy(r => r.Tier)
                .ThenBy(r => ResolveName(r.OutputTypeId, r.Name), StringComparer.CurrentCulture)
                .Select(r => ResolveName(r.OutputTypeId, r.Name))
                .ToList();
            _chainUsageText.Text = users.Count > 0
                ? "可用于继续加工：" + string.Join("、", users)
                : "没有其它行星配方使用该产物（终端产物或 P0 原料）。";
        }
        else
        {
            _chainUsageText.Text = "没有其它行星配方使用该产物（终端产物或 P0 原料）。";
        }

        _chainTree.Items.Add(CreateTreeItem(node, isRoot: true));
    }

    private RecipeTreeNode BuildRecipeTree(int typeId, int depth, HashSet<int> seen, int maxDepth = 4)
    {
        var hasRec = _byOutput.TryGetValue(typeId, out var rec);
        var node = new RecipeTreeNode
        {
            TypeId = typeId,
            Name = ResolveName(typeId, rec?.Name),
            Tier = hasRec && rec is not null ? rec.Tier : 0,
            IsRecipe = hasRec,
            CycleTime = hasRec && rec is not null ? rec.CycleTime : 0,
            OutputQuantity = hasRec && rec is not null ? rec.OutputQuantity : 0
        };

        if (hasRec && rec is not null && depth < maxDepth && !seen.Contains(typeId))
        {
            var nextSeen = new HashSet<int>(seen) { typeId };
            foreach (var inp in rec.Inputs)
            {
                var child = BuildRecipeTree(inp.TypeId, depth + 1, nextSeen, maxDepth);
                child.Quantity = inp.Quantity;
                node.Inputs.Add(child);
            }
        }
        else if (hasRec && seen.Contains(typeId))
        {
            node.IsCycle = true;
        }
        return node;
    }

    private static TreeViewItem CreateTreeItem(RecipeTreeNode data, bool isRoot)
    {
        var tierText = data.Tier > 0 ? $"P{data.Tier}" : "P0";
        var qty = isRoot ? data.OutputQuantity : data.Quantity;
        var qtyText = qty > 0 ? FmtQty(qty) : "-";

        var row = new Grid { Margin = new Thickness(0, 1, 6, 1) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(65) });

        var nameBlock = new TextBlock
        {
            Text = (isRoot ? "◆ " : "• ") + data.Name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        var qtyBlock = new TextBlock
        {
            Text = qtyText,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var tierBlock = new TextBlock
        {
            Text = tierText,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var fgKey = data.IsRecipe ? "TextPrimaryBrush" : "TextMutedBrush";
        nameBlock.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        qtyBlock.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        tierBlock.SetResourceReference(TextBlock.ForegroundProperty, fgKey);

        Grid.SetColumn(nameBlock, 0);
        Grid.SetColumn(qtyBlock, 1);
        Grid.SetColumn(tierBlock, 2);
        row.Children.Add(nameBlock);
        row.Children.Add(qtyBlock);
        row.Children.Add(tierBlock);

        var tvi = new TreeViewItem
        {
            Header = row,
            IsExpanded = true,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        foreach (var child in data.Inputs)
            tvi.Items.Add(CreateTreeItem(child, isRoot: false));
        return tvi;
    }

    // ------------------------------------------------------------------
    // 优先使用有效自定义价，否则只读选定来源的有效报价。
    // ------------------------------------------------------------------
    internal static double Customs(int tier,double quantity,double effectiveRate)
    {
        if(!double.IsFinite(quantity) || quantity<0 || !double.IsFinite(effectiveRate) || effectiveRate is <0 or >1)
            throw new ArgumentOutOfRangeException(nameof(effectiveRate));
        var basis=tier switch {0=>5,1=>400,2=>7200,3=>60000,4=>1200000,_=>throw new ArgumentOutOfRangeException(nameof(tier))};
        return basis*quantity*effectiveRate;
    }

    private static double InputPrice(double rawPrice, string mode, double brokerFee)
    {
        if (mode == "buy")
            return rawPrice * (1.0 + Math.Clamp(brokerFee, 0.0, 1.0));
        return rawPrice;
    }

    private static double OutputPrice(double rawPrice, string mode, double salesTax, double brokerFee)
    {
        return rawPrice * Math.Max(0,1-salesTax-(mode=="sell"?brokerFee:0));
    }

    // ------------------------------------------------------------------
    // Tab 2: 加工方案计算
    // ------------------------------------------------------------------
    private void Recalculate(bool save, bool showValidationDialog)
    {
        if (!_hasData) return;

        if (!TryReadSettings(out var settings, out var error))
        {
            if (showValidationDialog)
                MessageBox.Show(error, "行星方案设置", MessageBoxButton.OK, MessageBoxImage.Error);
            _statusText.Text = error;
            return;
        }

        if (_tierFromBox.SelectedItem is not TierOption fromOpt || !fromOpt.Tier.HasValue ||
            _tierToBox.SelectedItem is not TierOption toOpt || !toOpt.Tier.HasValue)
        {
            if (showValidationDialog)
                MessageBox.Show("目标层级无效。", "目标层级", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var tierFrom = fromOpt.Tier.Value;
        var tierTo = toOpt.Tier.Value;
        if (tierFrom > tierTo)
        {
            const string msg = "“从”层级不能高于“到”层级。";
            if (showValidationDialog)
                MessageBox.Show(msg, "目标层级", MessageBoxButton.OK, MessageBoxImage.Error);
            _statusText.Text = msg;
            return;
        }

        if (save)
        {
            try
            {
                SaveSettings(settings);
            }
            catch (Exception ex)
            {
                if (showValidationDialog)
                    MessageBox.Show(ex.Message, "保存设置失败", MessageBoxButton.OK, MessageBoxImage.Error);
                _statusText.Text = $"保存设置失败：{ex.Message}";
                return;
            }
        }

        if (save || showValidationDialog)
            _items = _services.ExtendedStore.PlanetItems(_byOutput.Keys.Concat(_usedBy.Keys));
        var custom = _services.ExtendedStore.GetCustomPriceMap();
        int region = GetCurrentRegionId();
        var ids = _byOutput.Keys.Where(id => custom.GetValueOrDefault(id) <= 0).ToArray();
        var needsOrders = settings.InputMode is "buy" or "sell" || settings.OutputMode is "buy" or "sell";
        var quotes = _services.Db.LoadHubQuotes(needsOrders ? ids : [], [region]);
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var needsDaily=settings.InputMode is "average" or "adjusted" || settings.OutputMode is "average" or "adjusted";
        var daily=needsDaily && MarketFreshness.Daily(_services.Db.GetGlobalPricesUpdatedAt()??0,now)==QuoteState.Current;
        double Price(int id, string mode)
        {
            if (custom.TryGetValue(id, out var price) && price > 0 && double.IsFinite(price)) return price;
            var quote = quotes.GetValueOrDefault(id)?.GetValueOrDefault(region) ?? default;
            var item = _items.GetValueOrDefault(id);
            var current=MarketFreshness.Hub(region,quote.Stamp,now)==QuoteState.Current;
            var value = mode switch
            {
                "buy" when current => quote.Buy,
                "sell" when current => quote.Sell,
                "adjusted" when daily => item.Adjusted,
                "average" when daily => item.Average,
                _ => 0
            };
            return value>0 && double.IsFinite(value) ? value : 0;
        }

        // One common price snapshot and one margin per recipe for all targets.
        var inputs = _byOutput.Keys.ToDictionary(id => id, id => InputPrice(Price(id, settings.InputMode), settings.InputMode, settings.BrokerFee));
        var outputs = _byOutput.Keys.ToDictionary(id => id, id => OutputPrice(Price(id, settings.OutputMode), settings.OutputMode, settings.SalesTax, settings.BrokerFee));
        // Compare effective prices after freshness checks, including names of raw materials.
        var key = (_recipeVersion, region, tierFrom, tierTo, settings);
        var data = _byOutput.Keys.Union(_usedBy.Keys)
            .Select(id => (id, _items.GetValueOrDefault(id).Name, inputs.GetValueOrDefault(id), outputs.GetValueOrDefault(id))).ToArray();
        if (_planGrid.ItemsSource == null || _planKey != key || !_planData.SequenceEqual(data))
        {
            var margins = new Dictionary<int,double?>();
            foreach (var item in _recipes)
            {
                double income = outputs[item.OutputTypeId] * item.OutputQuantity - Customs(item.Tier,item.OutputQuantity,settings.ExportTax);
                double cost = item.Inputs.Sum(x => _byOutput.TryGetValue(x.TypeId,out var input)
                        ? inputs[x.TypeId]*x.Quantity+Customs(input.Tier,x.Quantity,settings.ImportTax) : 0);
                bool known = outputs[item.OutputTypeId]>0 && item.Inputs.All(x => !inputs.TryGetValue(x.TypeId, out var price) || price > 0);
                margins[item.OutputTypeId] = known && cost > 0 ? (income - cost) / cost : null;
            }
            _plans = OrderedSchematics().Where(rec => rec.Tier >= tierFrom && rec.Tier <= tierTo)
                .Select(rec => BuildPlan(rec, settings, inputs, outputs, margins))
                .OrderByDescending(p => p.Priced).ThenByDescending(p => p.ProfitDay).ToList();
            RenderPlans();
            _planKey = key;
            _planData = data;
        }
        _statusText.Text = $"已核算 {_plans.Count} 个加工方案，缺价 {_plans.Count(x => !x.Priced)} 个。";
    }

    private PlanetPlan BuildPlan(PlanetSchematic rec, PlanetSettings settings, Dictionary<int,double> inputs,
        Dictionary<int,double> outputs, Dictionary<int,double?> margins)
    {
        int targetTypeId = rec.OutputTypeId;
        bool Produce(int id) => id == targetTypeId ||
            (_byOutput[id].Tier >= settings.MinTier && !(settings.Optimize && margins[id] is < 0));

        // 自顶向下展开物料流
        var demand = new Dictionary<int, double>
        {
            [targetTypeId] = rec.OutputQuantity * 3600.0 / rec.CycleTime
        };
        var imports = new Dictionary<int, double>();
        var rawRates = new Dictionary<int, double>();
        var produced = new List<PlanProducedRow>();

        for (var tier = rec.Tier; tier >= 1; tier--)
        {
            foreach (var item in _recipes)
            {
                if (item.Tier != tier) continue;
                var tid = item.OutputTypeId;
                if (!demand.TryGetValue(tid, out var rate) || rate <= 0) continue;
                if (!Produce(tid)) continue;

                var prodRate = item.OutputQuantity * 3600.0 / item.CycleTime;
                var count = rate / prodRate;
                var kind = TierFacility.TryGetValue(item.Tier, out var k) ? k : "advanced";
                produced.Add(new PlanProducedRow(
                    tid,
                    ResolveName(tid, item.Name),
                    item.Tier,
                    count,
                    kind,
                    margins[tid]));

                foreach (var inp in item.Inputs)
                {
                    var qtyRate = count * inp.Quantity * 3600.0 / item.CycleTime;
                    if (_byOutput.ContainsKey(inp.TypeId))
                    {
                        if (Produce(inp.TypeId))
                            demand[inp.TypeId] = demand.GetValueOrDefault(inp.TypeId) + qtyRate;
                        else
                            imports[inp.TypeId] = imports.GetValueOrDefault(inp.TypeId) + qtyRate;
                    }
                    else
                    {
                        rawRates[inp.TypeId] = rawRates.GetValueOrDefault(inp.TypeId) + qtyRate;
                    }
                }
            }
        }

        var outputRate = rec.OutputQuantity * 3600.0 / rec.CycleTime;

        // 设施统计（固定预留 1 座发射台）
        var facilityCounts = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var p in produced)
            facilityCounts[p.FacilityKind] = facilityCounts.GetValueOrDefault(p.FacilityKind) + Math.Ceiling(p.Factories);
        facilityCounts["launchpad"] = 1.0;

        // 进口估值与税费
        var importRows = new List<PlanImportRow>();
        var importCost = 0.0;
        foreach (var (tid, qty) in imports)
        {
            var unitPrice = inputs[tid];
            var costBeforeTax = qty * unitPrice;
            var taxCost = Customs(_byOutput[tid].Tier,qty,settings.ImportTax);
            var totalCost = costBeforeTax + taxCost;
            importCost += totalCost;
            var tier = _byOutput.TryGetValue(tid, out var ir) ? ir.Tier : 0;
            importRows.Add(new PlanImportRow(
                tid,
                ResolveName(tid),
                tier,
                qty,
                qty * settings.Hours,
                unitPrice,
                taxCost * settings.Hours,
                totalCost * settings.Hours,
                totalCost));
        }
        importRows.Sort((a, b) =>
        {
            var c = b.TotalCostPerHour.CompareTo(a.TotalCostPerHour);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
        });

        var rawRows = rawRates
            .Select(kv => new PlanRawRow(kv.Key, ResolveName(kv.Key), kv.Value, kv.Value * settings.Hours))
            .OrderBy(r => r.Name, StringComparer.CurrentCulture)
            .ToList();

        var outputUnitPrice = outputs[targetTypeId];
        bool priced = outputUnitPrice > 0 && importRows.All(row => row.UnitPrice > 0);
        var outputBeforeTax = outputRate * outputUnitPrice;
        var exportTaxCost = Customs(rec.Tier,outputRate,settings.ExportTax);
        var revenue = outputBeforeTax - exportTaxCost;
        var profitHour = revenue - importCost;
        var profitDay = profitHour * 24.0;
        double? margin = revenue > 0 ? profitHour / revenue : null;

        var pgNeed = 0.0;
        var cpuNeed = 0.0;
        var facilityRows = new List<PlanFacilityRow>();
        foreach (var (kind, count) in facilityCounts)
        {
            if (count <= 0) continue;
            var spec = FacilitySpecs[kind];
            var pg = count * spec.Pg;
            var cpu = count * spec.Cpu;
            pgNeed += pg;
            cpuNeed += cpu;
            facilityRows.Add(new PlanFacilityRow(kind, spec.Name, count, pg, cpu));
        }
        facilityRows.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCulture));

        var (cpuCap, pgCap) = CcCapacity.TryGetValue(settings.CcSkill, out var cap) ? cap : CcCapacity[0];
        var fits = pgNeed <= pgCap + 1e-6 && cpuNeed <= cpuCap + 1e-6;
        int? minCc = null;
        for (var level = 0; level <= 5; level++)
        {
            var (lcpu, lpg) = CcCapacity[level];
            if (pgNeed <= lpg + 1e-6 && cpuNeed <= lcpu + 1e-6)
            {
                minCc = level;
                break;
            }
        }

        var notes = new List<string>{"按分级固定基数和有效进出口税率计算，进口不再减半。P0 自采，税后逐层比较。容量下界按一个发射台，未含线路、仓储和采集。"};
        if (!minCc.HasValue)
            notes.Add("单座指挥中心无法容纳该方案，需要拆分到多个行星或提高相关技能/设施。");
        else if (!fits)
            notes.Add($"当前指挥中心技能 {settings.CcSkill} 放不下；至少需要技能 {minCc.Value}。");
        if (produced.Any(d => d.Tier >= 4))
            notes.Add("P4 需要高科技工厂（通常在贫瘠/温和行星上）。");
        if (settings.ImportTax == 0 || settings.ExportTax == 0)
            notes.Add("当前有海关税率为 0，请按游戏内海关实际情况设置。");

        var targetName = ResolveName(targetTypeId, rec.Name);
        var targetFacilityKind = TierFacility.TryGetValue(rec.Tier, out var tf) ? tf : "advanced";

        return new PlanetPlan(
            targetTypeId,
            targetName,
            rec.Tier,
            targetFacilityKind,
            rec.CycleTime,
            outputRate,
            1,
            margins[targetTypeId],
            settings.InputMode,
            settings.OutputMode,
            settings.SalesTax,
            settings.BrokerFee,
            settings.ImportTax,
            settings.ExportTax,
            settings.CcSkill,
            settings.MinTier,
            settings.Optimize,
            settings.Hours,
            facilityRows,
            importRows,
            rawRows,
            importCost,
            revenue,
            profitHour,
            profitDay,
            profitHour * settings.Hours,
            margin,
            pgNeed,
            cpuNeed,
            pgCap,
            cpuCap,
            fits,
            minCc,
            notes,
            priced,
            new PlanOutputSummary(
                targetName,
                outputRate,
                outputRate * settings.Hours,
                outputUnitPrice,
                exportTaxCost * settings.Hours,
                revenue * settings.Hours));
    }

    private void ClearPlans()
    {
        _plans.Clear();
        _planData = [];
        _lastDetail = default;
        _planGrid.ItemsSource = null;
    }

    private void RenderPlans()
    {
        _lastDetail = default;
        var vms = _plans.Select(plan =>
        {
            var fit = !plan.MinCcSkill.HasValue
                ? "多星"
                : plan.Fits
                    ? "可"
                    : $"需L{plan.MinCcSkill.Value}";
            return new PlanRowVm(
                plan.TargetTypeId,
                $"P{plan.TargetTier}",
                plan.TargetName,
                plan.StepRate.HasValue ? FmtPct(plan.StepRate.Value) : "-",
                FmtQty(plan.OutputPerHour),
                FormatFacilitySummary(plan),
                plan.Imports.Any(i => i.UnitPrice <= 0) ? "缺价" : FmtCompact(plan.ImportCost),
                plan.Output.UnitPrice <= 0 ? "缺价" : FmtCompact(plan.Revenue),
                plan.Priced ? FmtCompact(plan.ProfitHour) : "—",
                plan.Priced ? FmtCompact(plan.ProfitDay) : "—",
                plan.Priced && plan.Margin.HasValue ? FmtPct(plan.Margin.Value) : "-",
                fit,
                plan.Priced && plan.ProfitDay < 0,
                plan);
        }).ToList();

        FilterPlans(vms);
    }

    private void FilterPlans(List<PlanRowVm>? rows = null)
    {
        var previous = _planGrid.SelectedItem;
        var query = _planSearchBox.Text.Trim();
        bool Matches(object item)
        {
            var row = (PlanRowVm)item;
            return row.TargetName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                _byOutput[row.TypeId].Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                _byOutput[row.TypeId].NameEn.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        FilterRows(_planGrid, rows, query.Length == 0 ? null : Matches, row => row.TypeId);
        _planCountText.Text = $"共 {_planGrid.Items.Count} 个方案";
        if (rows != null || !ReferenceEquals(previous, _planGrid.SelectedItem))
            ShowPlanDetail();
    }

    private sealed class PlanetRows<T>(List<T> all) : ObservableCollection<T> where T : class
    {
        public bool Filter(Predicate<object>? matches, T? selected = null, bool sorted = false)
        {
            var next = matches == null ? all : all.FindAll(matches);
            if (this.SequenceEqual(next, ReferenceEqualityComparer.Instance)) return false;

            // One change can be reported without resetting the sorted collection view.
            if (Count == 1 && next.Count == 0) { RemoveAt(0); return true; }
            if (Count == 0 && next.Count == 1) { Add(next[0]); return true; }
            if (next.Count == 0) { Clear(); return true; }

            // Keep visible rows in the default order. Sorting makes large per-row updates expensive.
            const int maxEdits = 16;
            var keep = selected != null && next.Count > 0 && (!sorted || Math.Abs(Count - next.Count) <= maxEdits)
                ? new HashSet<T>(next, ReferenceEqualityComparer.Instance) : null;
            // A retained selection already accounts for one common row in both lists.
            if (selected != null && keep != null && keep.Contains(selected) &&
                (!sorted || Count + next.Count - 2 <= maxEdits ||
                 Count + next.Count - 2 * this.Count(keep.Contains) <= maxEdits))
            {
                for (int i = Count - 1; i >= 0; i--)
                    if (!keep.Contains(this[i])) RemoveAt(i);
                for (int i = 0; i < next.Count; i++)
                    if (i == Count || !ReferenceEquals(this[i], next[i])) Insert(i, next[i]);
            }
            else
            {
                Items.Clear();
                foreach (var row in next) Items.Add(row);
                OnPropertyChanged(new(nameof(Count)));
                OnPropertyChanged(new("Item[]"));
                OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
            }
            return true;
        }
    }

    // A filter reset discards even the visible rows. Leave scrolling to WPF's own recycler.
    private sealed class PlanetGrid : DataGrid
    {
        private readonly Stack<DataGridRow> _spare = new();
        private bool _filtering;
        private object? _selectionBeforeFilter;

        public PlanetGrid()
        {
            SetResourceReference(StyleProperty, typeof(DataGrid));
            AutoGenerateColumns = false;
            IsReadOnly = true;
        }

        public void ClearSpareRows() => _spare.Clear();

        public bool ApplyFilter<T>(List<T>? rows, Predicate<object>? matches) where T : class
        {
            if (rows != null)
            {
                var source = new PlanetRows<T>(rows);
                source.Filter(matches);
                BusinessWorkspace.SetSortedSource(this, new ListCollectionView(source));
                return true;
            }
            _filtering = true;
            _selectionBeforeFilter = SelectedItem;
            var view = (ListCollectionView)ItemsSource;
            try { return ((PlanetRows<T>)view.SourceCollection).Filter(matches, SelectedItem as T, view.SortDescriptions.Count > 0); }
            finally { _filtering = false; _selectionBeforeFilter = null; }
        }

        protected override void OnSelectedCellsChanged(SelectedCellsChangedEventArgs e)
        {
            // Reset can report the same selected row as removed and added at different indices.
            if (_selectionBeforeFilter != null && ReferenceEquals(_selectionBeforeFilter, SelectedItem) &&
                SelectionMode == DataGridSelectionMode.Single && SelectionUnit == DataGridSelectionUnit.FullRow &&
                e.AddedCells.Count == Columns.Count && e.RemovedCells.Count == Columns.Count) return;
            base.OnSelectedCellsChanged(e);
        }

        protected override void OnItemsSourceChanged(System.Collections.IEnumerable oldValue, System.Collections.IEnumerable newValue)
        {
            ClearSpareRows();
            base.OnItemsSourceChanged(oldValue, newValue);
        }

        protected override void ClearContainerForItemOverride(DependencyObject element, object item)
        {
            base.ClearContainerForItemOverride(element, item);
            if (_filtering && _spare.Count < 32 && element is DataGridRow { IsKeyboardFocusWithin: false } row)
                _spare.Push(row);
        }

        protected override DependencyObject GetContainerForItemOverride()
        {
            while (_spare.TryPop(out var row))
                if (row.Parent == null && VisualTreeHelper.GetParent(row) == null) return row;
            return base.GetContainerForItemOverride();
        }
    }

    private void FilterRows<T>(PlanetGrid grid, List<T>? rows, Predicate<object>? matches, Func<T, int> typeId) where T : class
    {
        var previous = grid.SelectedItem as T;
        _suppressEvents = true;
        try
        {
            if (!grid.ApplyFilter(rows, matches)) return;
            if (rows == null && previous != null && ReferenceEquals(previous, grid.SelectedItem)) return;
            if (grid.Items.Count == 0) { grid.SelectedItem = null; return; }
            var match = previous == null ? null : grid.Items.Cast<T>().FirstOrDefault(row => typeId(row) == typeId(previous));
            grid.SelectedItem = match ?? grid.Items[0];
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void ShowPlanDetail()
    {
        if (_planGrid.SelectedItem is not PlanRowVm row)
        {
            _planDetailBox.Text = string.Empty;
            return;
        }
        // A filter can hide and restore the same row. Repricing creates a new one.
        if (!ReferenceEquals(row, _lastDetail.Row))
            _lastDetail = (row, FormatPlanDetail(row.Plan, row.FacilitiesText));
        _planDetailBox.Text = _lastDetail.Text;
    }

    private static string FormatPlanDetail(PlanetPlan plan, string facilities)
    {
        var o = plan.Output;
        var targetFacName = FacilitySpecs.TryGetValue(plan.TargetFacilityKind, out var spec)
            ? spec.Name
            : FacilitySpecs["advanced"].Name;
        var fitText = plan.Fits
            ? "可"
            : plan.MinCcSkill.HasValue
                ? $"需 L{plan.MinCcSkill.Value}"
                : "需多星";

        var sb = new StringBuilder(576);
        sb.AppendLine($"目标：{plan.TargetName}（P{plan.TargetTier}） ｜ 目标工厂：{targetFacName}×{FmtQty(plan.TargetFactories)} ｜ 周期 {plan.CycleTime} 秒 ｜ 产出 {FmtQty(plan.OutputPerHour)}/小时");
        sb.AppendLine($"价格：进口={ModeLabel(plan.InputMode)}，出口={ModeLabel(plan.OutputMode)} ｜ 销售税 {plan.SalesTax * 100:0.000}% ｜ 中介费 {plan.BrokerFee * 100:0.000}% ｜ 进口关税 {plan.ImportTax * 100:0.000}% ｜ 出口关税 {plan.ExportTax * 100:0.000}%");
        sb.AppendLine($"指挥中心技能 {plan.CcSkill} ｜ 最低生产层级 P{plan.MinTier} ｜ 优化：{(plan.Optimize ? "是" : "否")} ｜ 小时数 {plan.Hours}");
        if (!plan.Priced) sb.AppendLine("所选进口或成品价格缺失或已过期，暂不计算利润。");
        else
        {
            sb.AppendLine($"财务：进口成本 {FmtIsk(plan.ImportCost)} ｜ 出口收入 {FmtIsk(plan.Revenue)} ｜ 利润/小时 {FmtIsk(plan.ProfitHour)} ｜ 利润/天 {FmtIsk(plan.ProfitDay)} ｜ 利润率 {(plan.Margin.HasValue ? FmtPct(plan.Margin.Value) : "-")}");
            sb.AppendLine($"按 {plan.Hours} 小时：进口成本 {FmtIsk(plan.ImportCost * plan.Hours)} ｜ 出口收入 {FmtIsk(plan.Revenue * plan.Hours)} ｜ 利润 {FmtIsk(plan.ProfitPeriod)}");
        }
        sb.AppendLine($"设施：{facilities} ｜ PG {FmtQty(plan.PgNeed)}/{FmtQty(plan.PgCap)}，CPU {FmtQty(plan.CpuNeed)}/{FmtQty(plan.CpuCap)} ｜ 单星：{fitText}");

        foreach (var note in plan.Notes)
            sb.AppendLine($"提示：{note}");

        if (plan.Imports.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"进口材料（{plan.Hours} 小时）：");
            foreach (var item in plan.Imports)
                sb.AppendLine(item.UnitPrice <= 0 ? $"  • {item.Name} ×{FmtQty(item.QuantityPeriod)} ｜ 缺价" :
                    $"  • {item.Name} ×{FmtQty(item.QuantityPeriod)}（{FmtQty(item.QuantityPerHour)}/小时） ｜ 单价 {FmtIsk(item.UnitPrice)} ｜ 进口税 {FmtIsk(item.ImportTaxPeriod)} ｜ 合计 {FmtIsk(item.TotalCostPeriod)}");
        }

        if (plan.RawMaterials.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"本星采集原料（{plan.Hours} 小时）：");
            foreach (var item in plan.RawMaterials)
                sb.AppendLine($"  • {item.Name} ×{FmtQty(item.QuantityPeriod)}（{FmtQty(item.QuantityPerHour)}/小时）");
        }

        sb.AppendLine();
        sb.Append($"出口成品（{plan.Hours} 小时）：{o.Name} ×{FmtQty(o.QuantityPeriod)}（{FmtQty(o.QuantityPerHour)}/小时）");
        sb.Append(o.UnitPrice <= 0 ? " ｜ 缺价" : $" ｜ 扣市场税费后单价 {FmtIsk(o.UnitPrice)} ｜ 出口税 {FmtIsk(o.ExportTaxPeriod)} ｜ 净收入 {FmtIsk(o.RevenuePeriod)}");

        return sb.ToString();
    }

    private void CopyImports()
    {
        if (_planGrid.SelectedItem is not PlanRowVm row)
        {
            _statusText.Text = "请先选择一个方案。";
            return;
        }
        var plan = row.Plan;
        var lines = new List<string>();
        foreach (var item in plan.Imports)
            lines.Add($"{item.Name}\t{FmtQty(item.QuantityPeriod)}");
        foreach (var item in plan.RawMaterials)
            lines.Add($"{item.Name}\t{FmtQty(item.QuantityPeriod)}");
        if (lines.Count == 0)
        {
            _statusText.Text = "该方案没有进口/采集材料。";
            return;
        }

        try
        {
            Clipboard.SetText(string.Join("\n", lines));
            _statusText.Text = $"已复制 {lines.Count} 条进口/采集清单到剪贴板。";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"复制失败：{ex.Message}";
        }
    }

    private static void ShowHelp()
    {
        MessageBox.Show(
            "本模块是一个本地行星加工计算器；不读取/修改角色实际殖民地，也不需要额外 ESI scope。\n\n" +
            "数据来自本地 SDE 的 planetSchematics.jsonl；若尚未导入，请先在「设置」页下载并导入 SDE 数据。\n\n" +
            "加工方案以 1 座目标工厂为基准，按每小时物料流计算：\n" +
            "• P1 使用基础工业设施，P2/P3 使用高级工业设施，P4 使用高科技工厂；\n" +
            "• 固定预留 1 座发射台；\n" +
            "• 默认最低生产层级 P2，即 P1 作为来料采购，自己生产 P2-P4；\n" +
            "• “优化”会在某个中间环节的直接投入市值高于该产物市值时，改为采购该中间产物；\n" +
            "• 进口/出口价格、销售税、中介费、海关税、指挥中心技能和小时数均可调整；\n" +
            "• 价格优先采用自定义价格，其次使用本地缓存的当前星域盘口或均价；P0 原始资源按本星采集处理，不计采购价。\n\n" +
            "设施容量按指挥中心升级理论 0-5 级对应的 CPU/能量栅格计算；" +
            "“单星”列显示当前技能下是否可容纳，若需多星或更高技能会提示。\n" +
            "当前尚未迁移原版的殖民地列表、设施布局/编辑、储藏库、启动材料、" +
            "把工厂加入其它制造规划和按方案添加所有工厂等操作。",
            "行星开发说明",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private static string FormatFacilitySummary(PlanetPlan plan)
    {
        var byKind = plan.Facilities.ToDictionary(f => f.Kind, f => f.Count, StringComparer.Ordinal);
        var parts = new List<string>();
        foreach (var kind in FacilityOrder)
        {
            if (byKind.TryGetValue(kind, out var count) && count > 0)
            {
                var shortName = FacilityShort.TryGetValue(kind, out var sn) ? sn : kind;
                parts.Add($"{shortName}×{FmtQty(count)}");
            }
        }
        return string.Join(" ", parts);
    }

    private static string ModeLabel(string mode) =>
        PriceModeLabels.TryGetValue(mode, out var label) ? label : mode;

    // ------------------------------------------------------------------
    // 数值格式化（与 app/utils.py / desktop/dealer_ui/planets.py 一致）
    // ------------------------------------------------------------------
    private static string FmtQty(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "-";
        var rounded = Math.Round(value);
        if (Math.Abs(value - rounded) < 1e-6)
            return ((long)rounded).ToString("#,0", CultureInfo.InvariantCulture);
        return value.ToString("#,0.00", CultureInfo.InvariantCulture);
    }

    private static string FmtIsk(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "-";
        return value.ToString("#,0.00", CultureInfo.InvariantCulture);
    }

    private static string FmtCompact(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "-";
        var sign = value < 0 ? "-" : "";
        var a = Math.Abs(value);
        return $"{sign}{a.ToString("#,0.00", CultureInfo.InvariantCulture)}";
    }

    private static string FmtPct(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "-";
        return $"{(value * 100.0).ToString("0.00", CultureInfo.InvariantCulture)}%";
    }

    // ------------------------------------------------------------------
    // 内部模型 / ViewModel
    // ------------------------------------------------------------------
    private sealed record FacilitySpec(string Kind, string Name, double Pg, double Cpu);

    private sealed record PriceModeOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record TierOption(int? Tier, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record IntOption(int Value)
    {
        public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
    }

    private sealed record SchematicInput(int TypeId, int Quantity);

    private sealed class PlanetSchematic
    {
        public int SchematicId { get; init; }
        public string Name { get; init; } = "";
        public string NameEn { get; init; } = "";
        public int CycleTime { get; init; }
        public int OutputTypeId { get; init; }
        public int OutputQuantity { get; init; }
        public List<SchematicInput> Inputs { get; init; } = [];
        public int Tier { get; set; }
    }

    private sealed class RecipeTreeNode
    {
        public int TypeId { get; init; }
        public string Name { get; init; } = "";
        public int Tier { get; init; }
        public bool IsRecipe { get; init; }
        public int CycleTime { get; init; }
        public int OutputQuantity { get; init; }
        public int Quantity { get; set; }
        public bool IsCycle { get; set; }
        public List<RecipeTreeNode> Inputs { get; } = [];
    }

    private sealed record PlanetSettings
    {
        public string InputMode { get; set; } = "buy";
        public string OutputMode { get; set; } = "sell";
        public bool FollowGlobalFees {get;set;}
        public double SalesTax { get; set; } = 0.075;
        public double BrokerFee { get; set; } = 0.03;
        public double ImportTax { get; set; } = 0.05;
        public double ExportTax { get; set; } = 0.10;
        public int CcSkill { get; set; } = 4;
        public int MinTier { get; set; } = 2;
        public bool Optimize { get; set; }
        public int Hours { get; set; } = 25;
    }

    private sealed record PlanProducedRow(int TypeId, string Name, int Tier, double Factories, string FacilityKind, double? ProfitRate);
    private sealed record PlanFacilityRow(string Kind, string Name, double Count, double PgTotal, double CpuTotal);
    private sealed record PlanImportRow(int TypeId, string Name, int Tier, double QuantityPerHour, double QuantityPeriod, double UnitPrice, double ImportTaxPeriod, double TotalCostPeriod, double TotalCostPerHour);
    private sealed record PlanRawRow(int TypeId, string Name, double QuantityPerHour, double QuantityPeriod);
    private sealed record PlanOutputSummary(string Name, double QuantityPerHour, double QuantityPeriod, double UnitPrice, double ExportTaxPeriod, double RevenuePeriod);

    private sealed record PlanetPlan(
        int TargetTypeId,
        string TargetName,
        int TargetTier,
        string TargetFacilityKind,
        int CycleTime,
        double OutputPerHour,
        int TargetFactories,
        double? StepRate,
        string InputMode,
        string OutputMode,
        double SalesTax,
        double BrokerFee,
        double ImportTax,
        double ExportTax,
        int CcSkill,
        int MinTier,
        bool Optimize,
        int Hours,
        IReadOnlyList<PlanFacilityRow> Facilities,
        IReadOnlyList<PlanImportRow> Imports,
        IReadOnlyList<PlanRawRow> RawMaterials,
        double ImportCost,
        double Revenue,
        double ProfitHour,
        double ProfitDay,
        double ProfitPeriod,
        double? Margin,
        double PgNeed,
        double CpuNeed,
        double PgCap,
        double CpuCap,
        bool Fits,
        int? MinCcSkill,
        IReadOnlyList<string> Notes,
        bool Priced,
        PlanOutputSummary Output);

    private sealed record ChainRowVm(
        int TypeId,
        string TierText,
        string Name,
        string CycleTimeText,
        string OutputQtyText,
        string SearchText)
    {
        public override string ToString() => Name;
    }

    private sealed record PlanRowVm(
        int TypeId,
        string TierText,
        string TargetName,
        string RatingText,
        string OutPerHourText,
        string FacilitiesText,
        string ImportCostText,
        string RevenueText,
        string ProfitHourText,
        string ProfitDayText,
        string MarginText,
        string FitText,
        bool IsLoss,
        PlanetPlan Plan)
    {
        public override string ToString() => TargetName;
    }
}
