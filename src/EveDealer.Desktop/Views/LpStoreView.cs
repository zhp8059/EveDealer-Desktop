using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「市场贸易 → 忠诚点价值」页面
/// （desktop/dealer_ui/lp_store.py + app/dealer/lp.py）。
/// </summary>
public sealed class LpStoreView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    // 价格设置控件
    private readonly ComboBox _outputModeCombo = new() { Width = 86 };
    private readonly ComboBox _requiredModeCombo = new() { Width = 86 };
    private readonly TextBox _salesTaxBox = new() { Width = 62, Text = "1.500" };
    private readonly TextBox _brokerFeeBox = new() { Width = 62, Text = "1.000" };
    private readonly Button _recalcBtn = new() { Content = "重新计算", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _helpBtn = new() { Content = "说明" };
    private readonly TextBlock _priceRegionText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(12, 0, 0, 0)
    };

    // 左侧军团面板
    private readonly ComboBox _factionCombo = new() { Width = 148 };
    private readonly TextBox _corpSearchBox = new();
    private readonly Button _corpFilterBtn = new() { Content = "筛选", Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(10, 3, 10, 3) };
    private readonly DataGrid _corpGrid = new() { CanUserAddRows = false };
    private readonly TextBlock _corpCountText = new() { Margin = new Thickness(0, 3, 0, 0), FontSize = 12 };

    // 右侧报价面板
    private readonly Button _refreshStoreBtn = new() { Content = "刷新商店" };
    private readonly TextBlock _currentCorpText = new()
    {
        Text = "请选择左侧军团",
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(10, 0, 10, 0)
    };
    private readonly CheckBox _lpCapCheck = new() { Content = "LP上限", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _lpCapBox = new() { Width = 88, Text = "100000", Margin = new Thickness(4, 0, 10, 0) };
    private readonly TextBox _offerSearchBox = new() { Width = 165, Margin = new Thickness(4, 0, 4, 0) };
    private readonly Button _offerFilterBtn = new() { Content = "筛选" };
    private readonly TextBlock _offerStateText = new()
    {
        Text = "尚未选择军团。",
        Margin = new Thickness(0, 4, 0, 3),
        FontSize = 12
    };
    private readonly DataGrid _offerGrid = new() { CanUserAddRows = false };
    private readonly ComboBox _offerLayout = new()
    {
        Width = 104, ItemsSource = new[] { "收益概览", "成本明细", "全部列" },
        ToolTip = "切换报价列，保留排序和选中的商品。可用列设置继续调整。"
    };

    // 底部兑换详情
    private readonly TextBlock _selectedItemText = new() { Text = "选择的兑换商品：-" };
    private readonly TextBlock _rateText = new() { Text = "兑换比率：-" };
    private readonly TextBox _detailText = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Height = 100,
        Margin = new Thickness(0, 4, 0, 4),
        FontFamily = new FontFamily("Consolas, Microsoft YaHei UI")
    };
    private readonly Button _copyReqBtn = new()
    {
        Content = "复制所需至剪贴板",
        HorizontalAlignment = HorizontalAlignment.Right
    };
    private readonly TextBlock _footerText = new()
    {
        Margin = new Thickness(0, 4, 0, 0),
        FontSize = 12,
        Text = "忠诚点价值：就绪"
    };

    // 状态
    private LpSettings _settings = new();
    private bool _suppressEvents;
    private bool _isRefreshing;
    private int? _currentCorpId;
    private int? _selectedOfferId;
    private readonly Dictionary<int, string> _factionNameById = new();
    private readonly Dictionary<int, LpCorpGridRow> _corpRowMap = new();
    private readonly Dictionary<int, DateTime> _refreshedAt = new();
    private List<LpOfferRow> _offers = [];
    private List<LpOfferComputedRow> _computedRows = [];
    private List<LpOfferComputedRow> _visibleRows = [];

    private static readonly PriceModeOption[] PriceModeOptions =
    [
        new("sell", "卖单"),
        new("buy", "买单"),
        new("average", "平均价"),
        new("adjusted", "调整价")
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public LpStoreView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        _settings = LoadSettings();
        BuildUi();
        ApplySettingsToControls();
        UpdatePriceRegionLabel();
        WireEvents();
        RefreshData();
    }

    public void RefreshData()
    {
        UpdatePriceRegionLabel();
        LoadNpcData();
        if (_currentCorpId.HasValue)
        {
            _offers = _services.ExtendedStore.ListLpOffers(_currentCorpId.Value).ToList();
            if (_offers.Count > 0)
            {
                UpdateOfferStateLabel(_currentCorpId.Value, _offers.Count);
                ComputeOffers();
            }
        }
    }

    // ------------------------------------------------------------------
    // 界面构建（严格对照 desktop/dealer_ui/lp_store.py）
    // ------------------------------------------------------------------
    private void BuildUi()
    {
        var root = new Grid { Margin = new Thickness(4) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 价格设置
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 左右分栏
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 状态提示

        // 1. 顶部「价格设置」GroupBox
        var settingsBox = new Expander { Header = "价格设置", Margin = new Thickness(0, 0, 0, 6) };
        var settingsRow = new WrapPanel { Margin = new Thickness(2, 2, 2, 2) };

        foreach (var opt in PriceModeOptions)
        {
            _outputModeCombo.Items.Add(opt);
            _requiredModeCombo.Items.Add(opt);
        }

        _recalcBtn.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        _priceRegionText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        settingsRow.Children.Add(Lbl("获得商品", new Thickness(0, 0, 4, 0)));
        settingsRow.Children.Add(_outputModeCombo);
        settingsRow.Children.Add(Lbl("所需物品", new Thickness(10, 0, 4, 0)));
        settingsRow.Children.Add(_requiredModeCombo);
        settingsRow.Children.Add(Lbl("销售税 %", new Thickness(10, 0, 4, 0)));
        settingsRow.Children.Add(_salesTaxBox);
        settingsRow.Children.Add(Lbl("中介费 %", new Thickness(10, 0, 4, 0)));
        settingsRow.Children.Add(_brokerFeeBox);
        settingsRow.Children.Add(Spacer(10));
        settingsRow.Children.Add(_recalcBtn);
        settingsRow.Children.Add(_helpBtn);
        settingsRow.Children.Add(_priceRegionText);

        BusinessWorkspace.PairFields(settingsRow);
        settingsBox.Content = settingsRow;
        Grid.SetRow(settingsBox, 0);
        root.Children.Add(settingsBox);

        // 2. 左右分栏（GridSplitter，1 : 3）
        var splitGrid = new Grid();
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 216 });
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star), MinWidth = 430 });

        var leftGroup = BuildLeftPanel();
        Grid.SetColumn(leftGroup, 0);
        splitGrid.Children.Add(leftGroup);

        var splitter = new GridSplitter
        {
            Width = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext
        };
        splitter.SetResourceReference(Control.BackgroundProperty, "BorderBrushMain");
        Grid.SetColumn(splitter, 1);
        splitGrid.Children.Add(splitter);

        var rightPanel = BuildRightPanel(root, settingsBox);
        Grid.SetColumn(rightPanel, 2);
        splitGrid.Children.Add(rightPanel);

        Grid.SetRow(splitGrid, 1);
        root.Children.Add(splitGrid);

        // 3. 页面底栏状态文本
        _footerText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_footerText, 2);
        root.Children.Add(_footerText);

        System.Windows.Automation.AutomationProperties.SetName(_corpGrid, "军团");
        System.Windows.Automation.AutomationProperties.SetName(_offerGrid, "兑换方案");
        Content = root;
    }

    private GroupBox BuildLeftPanel()
    {
        var corpBox = new GroupBox { Header = "军团（有 LP 商店）" };
        var grid = new Grid { Margin = new Thickness(2) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 势力
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 搜索
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 军团表
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 计数

        var factionRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 4) };
        var factionLbl = Lbl("势力", new Thickness(0, 0, 6, 0));
        DockPanel.SetDock(factionLbl, Dock.Left);
        factionRow.Children.Add(factionLbl);
        _factionCombo.Width = double.NaN;
        _factionCombo.HorizontalAlignment = HorizontalAlignment.Stretch;
        factionRow.Children.Add(_factionCombo);
        Grid.SetRow(factionRow, 0);
        grid.Children.Add(factionRow);

        var searchRow = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_corpSearchBox, 0);
        Grid.SetColumn(_corpFilterBtn, 1);
        searchRow.Children.Add(_corpSearchBox);
        searchRow.Children.Add(_corpFilterBtn);
        Grid.SetRow(searchRow, 1);
        grid.Children.Add(searchRow);

        // 军团表（3 列：军团、势力、代码）
        _corpGrid.Columns.Add(CreateTextColumn("军团", nameof(LpCorpGridRow.Name), 144, false, nameof(LpCorpGridRow.Name)));
        _corpGrid.Columns.Add(CreateTextColumn("势力", nameof(LpCorpGridRow.FactionName), 88, false, nameof(LpCorpGridRow.FactionName)));
        _corpGrid.Columns.Add(CreateTextColumn("代码", nameof(LpCorpGridRow.Ticker), 52, false, nameof(LpCorpGridRow.Ticker)));
        BusinessWorkspace.FitColumns(_corpGrid);
        Grid.SetRow(_corpGrid, 2);
        grid.Children.Add(_corpGrid);

        _corpCountText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_corpCountText, 3);
        grid.Children.Add(_corpCountText);

        corpBox.Content = grid;
        return corpBox;
    }

    private Grid BuildRightPanel(Grid root, Expander settingsBox)
    {
        var right = new Grid { Margin = new Thickness(4, 0, 0, 0) };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 顶部工具栏
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 商店状态
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 兑换结果表
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 兑换详情

        // 工具栏
        var topBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        topBar.Children.Add(_refreshStoreBtn);
        topBar.Children.Add(_currentCorpText);
        topBar.Children.Add(_lpCapCheck);
        topBar.Children.Add(_lpCapBox);
        topBar.Children.Add(Lbl("搜索物品名", new Thickness(0, 0, 4, 0)));
        topBar.Children.Add(_offerSearchBox);
        topBar.Children.Add(_offerFilterBtn);
        Grid.SetRow(topBar, 0);
        BusinessWorkspace.PairFields(topBar);
        right.Children.Add(topBar);

        // 商店状态行
        _offerStateText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        var stateBar = new DockPanel { Margin = new Thickness(0, 1, 0, 4) };
        System.Windows.Automation.AutomationProperties.SetName(_offerLayout, "报价列");
        DockPanel.SetDock(_offerLayout, Dock.Right);
        stateBar.Children.Add(_offerLayout);
        _offerStateText.TextTrimming = TextTrimming.CharacterEllipsis;
        _offerStateText.SetBinding(ToolTipProperty, new Binding("Text") { Source = _offerStateText });
        stateBar.Children.Add(_offerStateText);
        Grid.SetRow(stateBar, 1);
        right.Children.Add(stateBar);

        // 兑换结果表（严格 12 列顺序对照 lp_store.py）
        _offerGrid.RowStyle = BuildOfferRowStyle();
        _offerGrid.Columns.Add(CreateTextColumn("物品", nameof(LpOfferComputedRow.Name), 220, false, nameof(LpOfferComputedRow.Name)));
        _offerGrid.Columns.Add(CreateTextColumn("类型", nameof(LpOfferComputedRow.Kind), 80, false, nameof(LpOfferComputedRow.Kind)));
        _offerGrid.Columns.Add(CreateTextColumn("数量/流程", nameof(LpOfferComputedRow.QuantityLabel), 80, true, nameof(LpOfferComputedRow.Quantity)));
        _offerGrid.Columns.Add(CreateTextColumn("LP", nameof(LpOfferComputedRow.LpCostText), 80, true, nameof(LpOfferComputedRow.LpCost)));
        _offerGrid.Columns.Add(CreateTextColumn("ISK", nameof(LpOfferComputedRow.IskCostText), 95, true, nameof(LpOfferComputedRow.IskCost)));
        _offerGrid.Columns.Add(CreateTextColumn("需求成本", nameof(LpOfferComputedRow.RequiredCostText), 95, true, nameof(LpOfferComputedRow.RequiredCost)));
        _offerGrid.Columns.Add(CreateTextColumn("制造成本", nameof(LpOfferComputedRow.ManufacturingCostText), 95, true, nameof(LpOfferComputedRow.ManufacturingCost)));
        _offerGrid.Columns.Add(CreateTextColumn("收入", nameof(LpOfferComputedRow.IncomeText), 100, true, nameof(LpOfferComputedRow.Income)));
        _offerGrid.Columns.Add(CreateTextColumn("利润", nameof(LpOfferComputedRow.ProfitText), 105, true, nameof(LpOfferComputedRow.Profit)));
        _offerGrid.Columns.Add(CreateTextColumn("ISK/LP", nameof(LpOfferComputedRow.RatioText), 85, true, nameof(LpOfferComputedRow.RatioSortKey)));
        _offerGrid.Columns.Add(CreateTextColumn("AK", nameof(LpOfferComputedRow.AkCostText), 45, true, nameof(LpOfferComputedRow.AkCost)));
        _offerGrid.Columns.Add(CreateTextColumn("所需物品", nameof(LpOfferComputedRow.RequiredSummary), 200, false, nameof(LpOfferComputedRow.RequiredSummary)));
        BusinessWorkspace.FitColumns(_offerGrid);
        _offerLayout.SelectionChanged += (_, _) =>
        {
            _offerGrid.FrozenColumnCount = _offerLayout.SelectedIndex == 2 ? 1 : 0;
            if (_offerLayout.SelectedIndex == 0)
                BusinessWorkspace.ShowColumns(_offerGrid, "物品", "数量/流程", "LP", "收入", "利润", "ISK/LP");
            else if (_offerLayout.SelectedIndex == 1)
                BusinessWorkspace.ShowColumns(_offerGrid, "物品", "LP", "ISK", "需求成本", "制造成本", "AK", "所需物品");
            else
                BusinessWorkspace.ShowColumns(_offerGrid);
        };
        _offerLayout.SelectedIndex = 0;
        _offerGrid.Margin = new Thickness(0, 0, 0, 6);
        Grid.SetRow(_offerGrid, 2);
        right.Children.Add(_offerGrid);

        // 兑换详情 GroupBox
        var detailBox = new Expander { Header = "兑换详情与材料复制", IsExpanded = false };
        var detailStack = new StackPanel { Margin = new Thickness(2) };

        var detailHead = new DockPanel();
        DockPanel.SetDock(_rateText, Dock.Right);
        detailHead.Children.Add(_rateText);
        _selectedItemText.TextTrimming = TextTrimming.CharacterEllipsis;
        _selectedItemText.SetBinding(ToolTipProperty, new Binding("Text") { Source = _selectedItemText });
        detailHead.Children.Add(_selectedItemText);
        detailStack.Children.Add(detailHead);

        detailStack.Children.Add(_detailText);
        detailStack.Children.Add(_copyReqBtn);

        detailBox.Content = detailStack;
        BusinessWorkspace.AlternatePanels(root, settingsBox, detailBox);
        root.SizeChanged += (_, e) => _detailText.Height = e.NewSize.Height < 540 ? 72 : 100;
        _offerGrid.MouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(_offerGrid, source) is DataGridRow)
                detailBox.IsExpanded = !detailBox.IsExpanded;
        };
        Grid.SetRow(detailBox, 3);
        right.Children.Add(detailBox);

        return right;
    }

    private static Style BuildOfferRowStyle()
    {
        var style = new Style(typeof(DataGridRow));

        var profitTrigger = new MultiDataTrigger();
        profitTrigger.Conditions.Add(new Condition { Binding = new Binding(nameof(LpOfferComputedRow.IsProfit)), Value = true });
        profitTrigger.Conditions.Add(new Condition { Binding = new Binding("IsSelected") { RelativeSource = new RelativeSource(RelativeSourceMode.Self) }, Value = false });
        profitTrigger.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("PositiveBrush")));
        style.Triggers.Add(profitTrigger);

        var lossTrigger = new MultiDataTrigger();
        lossTrigger.Conditions.Add(new Condition { Binding = new Binding(nameof(LpOfferComputedRow.IsProfit)), Value = false });
        lossTrigger.Conditions.Add(new Condition { Binding = new Binding("IsSelected") { RelativeSource = new RelativeSource(RelativeSourceMode.Self) }, Value = false });
        lossTrigger.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("DangerBrush")));
        style.Triggers.Add(lossTrigger);

        var selectedTrigger = new Trigger { Property = DataGridRow.IsSelectedProperty, Value = true };
        selectedTrigger.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
        style.Triggers.Add(selectedTrigger);

        return style;
    }

    private static DataGridTextColumn CreateTextColumn(string header, string bindingPath, double width, bool rightAlign, string sortMember)
    {
        var col = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(bindingPath),
            Width = width,
            SortMemberPath = sortMember
        };
        if (rightAlign)
        {
            var elemStyle = new Style(typeof(TextBlock));
            elemStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
            elemStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 4, 0)));
            col.ElementStyle = elemStyle;
        }
        return col;
    }

    private void WireEvents()
    {
        _recalcBtn.Click += (_, _) => Recalculate();
        _helpBtn.Click += (_, _) => ShowHelp();

        _factionCombo.SelectionChanged += (_, _) =>
        {
            if (!_suppressEvents) LoadCorps();
        };
        _corpSearchBox.TextChanged += (_, _) =>
        {
            if (!_suppressEvents) LoadCorps();
        };
        _corpSearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) LoadCorps();
        };
        _corpFilterBtn.Click += (_, _) => LoadCorps();
        _corpGrid.SelectionChanged += (_, _) =>
        {
            if (!_suppressEvents) OnCorpSelected();
        };

        _refreshStoreBtn.Click += async (_, _) => await RefreshStoreAsync(auto: false);
        _lpCapCheck.Click += (_, _) => ApplyFilters();
        _lpCapBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) ApplyFilters();
        };
        _offerSearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) ApplyFilters();
        };
        _offerFilterBtn.Click += (_, _) => ApplyFilters();
        _offerGrid.SelectionChanged += (_, _) => ShowSelectedDetail();
        _copyReqBtn.Click += (_, _) => CopyRequirements();
    }

    // ------------------------------------------------------------------
    // 价格设置读写
    // ------------------------------------------------------------------
    private string SettingsFilePath => Path.Combine(_services.Config.DataDirectory, "lp-settings.json");

    private LpSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var loaded = JsonSerializer.Deserialize<LpSettings>(File.ReadAllText(SettingsFilePath), JsonOptions);
                if (loaded is not null)
                {
                    loaded.OutputPriceMode = NormalizeMode(loaded.OutputPriceMode, "buy");
                    loaded.RequiredPriceMode = NormalizeMode(loaded.RequiredPriceMode, "sell");
                    loaded.SalesTax = Math.Clamp(loaded.SalesTax, 0.0, 1.0);
                    loaded.BrokerFee = Math.Clamp(loaded.BrokerFee, 0.0, 1.0);
                    return loaded;
                }
            }
        }
        catch
        {
            // 忽略读取失败，使用原版默认设置
        }
        return new LpSettings();
    }

    private void SaveSettings(LpSettings settings)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(SettingsFilePath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(SettingsFilePath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
    }

    private void ApplySettingsToControls()
    {
        _suppressEvents = true;
        try
        {
            _outputModeCombo.SelectedItem = FindModeOption(_settings.OutputPriceMode, "buy");
            _requiredModeCombo.SelectedItem = FindModeOption(_settings.RequiredPriceMode, "sell");
            _salesTaxBox.Text = (_settings.SalesTax * 100.0).ToString("0.000", CultureInfo.InvariantCulture);
            _brokerFeeBox.Text = (_settings.BrokerFee * 100.0).ToString("0.000", CultureInfo.InvariantCulture);
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private bool TryReadSettingsFromControls(out LpSettings result, out string error)
    {
        result = new LpSettings();
        error = "";

        if (_outputModeCombo.SelectedItem is not PriceModeOption outOpt)
        {
            error = "获得商品价格口径无效。";
            return false;
        }
        if (_requiredModeCombo.SelectedItem is not PriceModeOption reqOpt)
        {
            error = "所需物品价格口径无效。";
            return false;
        }

        var salesRaw = (_salesTaxBox.Text ?? "").Replace(",", "").Trim();
        var brokerRaw = (_brokerFeeBox.Text ?? "").Replace(",", "").Trim();
        if (salesRaw.Length == 0) salesRaw = "0";
        if (brokerRaw.Length == 0) brokerRaw = "0";

        if (!double.TryParse(salesRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var salesPct) ||
            !double.TryParse(brokerRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var brokerPct))
        {
            error = "销售税和中介费必须是数字（百分数）。";
            return false;
        }

        if (salesPct < 0 || salesPct > 100 || brokerPct < 0 || brokerPct > 100)
        {
            error = "销售税/中介费应在 0 到 100 之间。";
            return false;
        }

        result = new LpSettings
        {
            OutputPriceMode = outOpt.Mode,
            RequiredPriceMode = reqOpt.Mode,
            SalesTax = salesPct / 100.0,
            BrokerFee = brokerPct / 100.0
        };
        return true;
    }

    private void Recalculate()
    {
        if (!TryReadSettingsFromControls(out var parsed, out var error))
        {
            MessageBox.Show(error, "价格设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _settings = parsed;
        try
        {
            SaveSettings(_settings);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "保存设置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ComputeOffers();
        SetStatus("价格设置已保存并使用当前报价重新计算。");
    }

    private int GetPriceRegionId() =>
        _services.Config.DefaultOriginRegion > 0 ? _services.Config.DefaultOriginRegion : 10000002;

    private void UpdatePriceRegionLabel()
    {
        var rid = GetPriceRegionId();
        var regionName = AppConfig.Hubs.TryGetValue(rid, out var hub) ? hub.Name : rid.ToString(CultureInfo.InvariantCulture);
        _priceRegionText.Text = $"参考价格星域：{regionName}（本地缓存）";
    }

    // ------------------------------------------------------------------
    // 军团与势力加载
    // ------------------------------------------------------------------
    private void LoadNpcData()
    {
        IReadOnlyList<SdeNpcCorpRow> allCorps;
        IReadOnlyList<SdeNpcFactionRow> allFactions;
        try
        {
            allCorps = _services.ExtendedStore.ListLpCorporations();
            allFactions = _services.ExtendedStore.ListNpcFactions();
        }
        catch (Exception ex)
        {
            SetStatus($"无法加载 NPC 军团/势力数据：{ex.Message}");
            return;
        }

        _factionNameById.Clear();
        foreach (var f in allFactions)
        {
            var fname = PreferName(f.NameZh, f.NameEn, $"势力 {f.FactionId}");
            _factionNameById[f.FactionId] = fname;
        }

        var presentFactionIds = allCorps
            .Where(c => c.FactionId.HasValue)
            .Select(c => c.FactionId!.Value)
            .ToHashSet();

        var previousKey = (_factionCombo.SelectedItem as FactionOption)?.Key;

        var options = new List<FactionOption> { new(null, false, "全部势力") };
        var usedLabels = new HashSet<string>(StringComparer.Ordinal) { "全部势力" };

        foreach (var f in allFactions)
        {
            if (!presentFactionIds.Contains(f.FactionId)) continue;
            var label = _factionNameById[f.FactionId];
            if (!usedLabels.Add(label))
                label = $"{label} ({f.FactionId})";
            options.Add(new FactionOption(f.FactionId, false, label));
        }

        if (allCorps.Any(c => !c.FactionId.HasValue))
            options.Add(new FactionOption(0, true, "无势力"));

        _suppressEvents = true;
        try
        {
            _factionCombo.Items.Clear();
            FactionOption? toSelect = null;
            foreach (var opt in options)
            {
                _factionCombo.Items.Add(opt);
                if (previousKey is not null && opt.Key == previousKey)
                    toSelect = opt;
            }
            _factionCombo.SelectedItem = toSelect ?? options[0];
        }
        finally
        {
            _suppressEvents = false;
        }

        LoadCorps();

        if (allCorps.Count == 0)
            SetStatus("未找到 NPC 军团数据；请先在「设置」中更新/导入 SDE。");
        else if (!_currentCorpId.HasValue)
            SetStatus("请选择左侧军团；首次选择会自动从 ESI 拉取该军团的 LP 商店。");
    }

    private void LoadCorps()
    {
        var selectedCorpId = _currentCorpId;
        var factionOpt = _factionCombo.SelectedItem as FactionOption;
        var query = (_corpSearchBox.Text ?? "").Trim();

        IReadOnlyList<SdeNpcCorpRow> rawRows;
        try
        {
            int? queryFactionId = factionOpt is null || factionOpt.IsNoFaction ? null : factionOpt.FactionId;
            rawRows = _services.ExtendedStore.ListLpCorporations(queryFactionId, query);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "军团列表", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (factionOpt is { IsNoFaction: true })
            rawRows = rawRows.Where(c => !c.FactionId.HasValue).ToList();

        var gridRows = rawRows
            .Select(c =>
            {
                var fName = c.FactionId.HasValue && _factionNameById.TryGetValue(c.FactionId.Value, out var fn) ? fn : "";
                return new LpCorpGridRow(
                    c.CorporationId,
                    PreferName(c.NameZh, c.NameEn, $"军团 {c.CorporationId}"),
                    fName,
                    c.Ticker ?? "");
            })
            .OrderBy(r => r.FactionName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _corpRowMap.Clear();
        foreach (var r in gridRows)
            _corpRowMap[r.CorporationId] = r;

        _suppressEvents = true;
        try
        {
            _corpGrid.ItemsSource = gridRows;
            if (selectedCorpId.HasValue && _corpRowMap.TryGetValue(selectedCorpId.Value, out var existing))
            {
                _corpGrid.SelectedItem = existing;
            }
            else if (selectedCorpId.HasValue && !_corpRowMap.ContainsKey(selectedCorpId.Value))
            {
                _currentCorpId = null;
                _currentCorpText.Text = "请选择左侧军团";
                _offers = [];
                _computedRows = [];
                _visibleRows = [];
                _selectedOfferId = null;
                RenderOffers();
                _offerStateText.Text = "尚未选择军团。";
            }
        }
        finally
        {
            _suppressEvents = false;
        }

        _corpCountText.Text = $"共 {_corpRowMap.Count} 个军团";
    }

    // ------------------------------------------------------------------
    // 军团选择 / 商店同步
    // ------------------------------------------------------------------
    private void OnCorpSelected()
    {
        if (_corpGrid.SelectedItem is not LpCorpGridRow row) return;
        if (row.CorporationId == _currentCorpId) return;

        _currentCorpId = row.CorporationId;
        _selectedOfferId = null;
        _currentCorpText.Text = string.IsNullOrEmpty(row.FactionName)
            ? $"当前军团：{row.Name}"
            : $"当前军团：{row.Name}（{row.FactionName}）";

        try
        {
            _offers = _services.ExtendedStore.ListLpOffers(row.CorporationId).ToList();
        }
        catch (Exception ex)
        {
            _offers = [];
            SetStatus($"读取本地 LP 报价失败：{ex.Message}");
        }

        if (_offers.Count > 0)
        {
            UpdateOfferStateLabel(row.CorporationId, _offers.Count);
            ComputeOffers();
        }
        else
        {
            _computedRows = [];
            _visibleRows = [];
            RenderOffers();
            _offerStateText.Text = "该军团尚未缓存 LP 商店，正在从 ESI 获取...";
            _ = RefreshStoreAsync(auto: true);
        }
    }

    private void UpdateOfferStateLabel(int corporationId, int offerCount)
    {
        if (_refreshedAt.TryGetValue(corporationId, out var ts))
            _offerStateText.Text = $"报价 {offerCount} 条 ｜ 商店更新于 {ts:yyyy-MM-dd HH:mm}";
        else
            _offerStateText.Text = $"报价 {offerCount} 条 ｜ 本地已缓存报价（来源：ESI LP 商店）";
    }

    private async Task RefreshStoreAsync(bool auto)
    {
        if (!_currentCorpId.HasValue)
        {
            SetStatus("请先选择一个军团。");
            return;
        }

        if (_isRefreshing)
        {
            if (!auto)
                MessageBox.Show("上一个操作还在进行中。", "请稍候", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var cid = _currentCorpId.Value;
        _isRefreshing = true;
        SetBusy(true);
        try
        {
            bool succeeded = false;
            await _host.RunReadAsync("正在读取 LP 商店报价...", async (progress, ct) =>
            {
                progress.Report(("正在从 ESI 获取 LP 商店报价...", 30));
                var syncedCount = await Task.Run(() => _services.Extended.SyncLpOffersAsync(cid, ct), ct);
                progress.Report(($"已同步 {syncedCount} 条 LP 报价", 100));
                succeeded = true;
            }, resourceKey: $"lp:{cid}");

            if (succeeded)
            {
                _refreshedAt[cid] = DateTime.Now;
                if (_currentCorpId == cid)
                {
                    _offers = _services.ExtendedStore.ListLpOffers(cid).ToList();
                    _offerStateText.Text = $"报价 {_offers.Count} 条 ｜ 刚刚刷新";
                    ComputeOffers();
                    SetStatus($"已刷新 LP 商店：{_offers.Count} 条报价。");
                }
            }
            else if (_currentCorpId == cid)
            {
                _offerStateText.Text = "刷新未完成或失败，请查看底栏提示。";
            }
        }
        catch (Exception ex)
        {
            if (_currentCorpId == cid)
                _offerStateText.Text = $"刷新失败：{ex.Message}";
            SetStatus($"刷新 LP 商店失败：{ex.Message}");
        }
        finally
        {
            _isRefreshing = false;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _refreshStoreBtn.IsEnabled = !busy;
        _recalcBtn.IsEnabled = !busy;
    }

    // ------------------------------------------------------------------
    // 估值计算（1:1 复刻 app/dealer/lp.py + 自定义价格优先）
    // ------------------------------------------------------------------
    private void ComputeOffers()
    {
        if (_offers.Count == 0)
        {
            _computedRows = [];
            _visibleRows = [];
            RenderOffers();
            return;
        }

        if (!TryReadSettingsFromControls(out var settings, out var error))
        {
            MessageBox.Show(error, "价格设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            _computedRows = EvaluateOffers(_services, _offers, settings, GetPriceRegionId());
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "LP 估值失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ApplyFilters();
    }

    internal static (double? Rate,string Item) BestRate(DesktopServices services, int corp, long balance, string output, string materials)
    {
        var offers = services.ExtendedStore.ListLpOffers(corp)
            .Where(o=>o.LpCost>0 && o.LpCost<=balance && o.AkCost==0).ToList();
        if(offers.Count==0) return (null,"缺商店缓存或余额不足");
        var row=EvaluateOffers(services,offers,new LpSettings{OutputPriceMode=output,RequiredPriceMode=materials},10000002)
            .FirstOrDefault(x=>x.MissingPrices.Count==0 && x.ProfitPerLp is >0);
        return row==null ? (null,"缺价或无正收益") : (row.ProfitPerLp,row.Name);
    }

    private static List<LpOfferComputedRow> EvaluateOffers(DesktopServices _services, List<LpOfferRow> offers, LpSettings settings,int regionId)
    {
        var outputMode = NormalizeMode(settings.OutputPriceMode, "buy");
        var requiredMode = NormalizeMode(settings.RequiredPriceMode, "sell");
        var salesTax = Math.Clamp(settings.SalesTax, 0.0, 1.0);
        var brokerFee = Math.Clamp(settings.BrokerFee, 0.0, 1.0);

        // 自定义价格优先
        var customPrices = _services.ExtendedStore.GetCustomPriceMap();

        // 收集所有涉及的 type_id
        var offerTypeIds = offers.Where(o => o.TypeId > 0).Select(o => o.TypeId).Distinct().ToList();
        var reqByOffer = new Dictionary<int, List<LpRequiredItemDto>>();
        var allIds = new HashSet<int>(offerTypeIds);

        foreach (var offer in offers)
        {
            var reqs = ParseRequiredItems(offer.RequiredItemsJson);
            reqByOffer[offer.OfferId] = reqs;
            foreach (var r in reqs)
            {
                if (r.TypeId > 0) allIds.Add(r.TypeId);
            }
        }

        // 从本地 SQLite 读取类型信息、蓝图制造配方与市场价格
        var typeMeta = new Dictionary<int, TypeMeta>();
        var bpMaterialsMap = new Dictionary<int, List<BlueprintItemQty>>();
        var bpProductsMap = new Dictionary<int, List<BlueprintItemQty>>();
        var marketPrices = new Dictionary<int, (double? Avg, double? Adj)>();
        var hubSellMap = new Dictionary<int, double>();
        var hubBuyMap = new Dictionary<int, double>();

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _services.Config.DbPath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        conn.Open();

        LoadTypeMeta(conn, allIds, typeMeta);

        // 找出蓝图类 (category_id == 9) 的制造配方
        var bpTypeIds = typeMeta.Values.Where(t => t.CategoryId == 9).Select(t => t.TypeId).ToList();
        if (bpTypeIds.Count > 0)
        {
            LoadBlueprintManufacturing(conn, bpTypeIds, bpMaterialsMap, bpProductsMap);
            foreach (var list in bpMaterialsMap.Values)
            {
                foreach (var item in list) allIds.Add(item.TypeId);
            }
            foreach (var list in bpProductsMap.Values)
            {
                foreach (var item in list) allIds.Add(item.TypeId);
            }
            LoadTypeMeta(conn, allIds.Where(id => !typeMeta.ContainsKey(id)), typeMeta);
        }

        LoadMarketPrices(conn, allIds, marketPrices);
        if (outputMode is "sell" or "buy" || requiredMode is "sell" or "buy")
            LoadHubBestPrices(conn, regionId, allIds, hubSellMap, hubBuyMap);

        (double UnitPrice, bool IsCustom) GetBasePrice(int typeId, string mode)
        {
            if (customPrices.TryGetValue(typeId, out var cp) && cp > 0)
                return (cp, true);

            marketPrices.TryGetValue(typeId, out var mp);
            double? unit = mode switch
            {
                "sell" => PositiveOrNull(hubSellMap.GetValueOrDefault(typeId)) ?? PositiveOrNull(mp.Avg) ?? PositiveOrNull(mp.Adj),
                "buy" => PositiveOrNull(hubBuyMap.GetValueOrDefault(typeId)) ?? PositiveOrNull(mp.Avg) ?? PositiveOrNull(mp.Adj),
                "adjusted" => PositiveOrNull(mp.Adj) ?? PositiveOrNull(mp.Avg),
                _ => PositiveOrNull(mp.Avg) ?? PositiveOrNull(mp.Adj)
            };
            return (unit ?? 0.0, false);
        }

        (double Price, bool IsCustom) BuyPrice(int typeId)
        {
            var (basePrice, isCustom) = GetBasePrice(typeId, requiredMode);
            if (requiredMode == "buy")
                basePrice *= 1.0 + brokerFee;
            return (basePrice, isCustom);
        }

        (double Price, bool IsCustom) SellPrice(int typeId)
        {
            var (basePrice, isCustom) = GetBasePrice(typeId, outputMode);
            if (outputMode == "sell")
                basePrice *= Math.Max(0.0, 1.0 - salesTax - brokerFee);
            return (basePrice, isCustom);
        }

        string TypeName(int typeId) =>
            typeMeta.TryGetValue(typeId, out var meta) && !string.IsNullOrWhiteSpace(meta.Name)
                ? meta.Name
                : $"物品 {typeId}";

        var rows = new List<LpOfferComputedRow>(offers.Count);
        foreach (var offer in offers)
        {
            if (offer.TypeId <= 0) continue;

            var quantity = Math.Max(0, offer.Quantity);
            var lpCost = Math.Max(0L, offer.LpCost);
            var iskCost = offer.IskCost;
            var akCost = Math.Max(0L, offer.AkCost);

            var missing = new HashSet<string>(StringComparer.Ordinal);
            var reqLines = new List<LpDetailLine>();
            double requiredCost = 0.0;

            if (reqByOffer.TryGetValue(offer.OfferId, out var reqs))
            {
                foreach (var req in reqs)
                {
                    if (req.TypeId <= 0 || req.Quantity <= 0) continue;
                    var (unitPrice, isCustom) = BuyPrice(req.TypeId);
                    var cost = unitPrice * req.Quantity;
                    requiredCost += cost;
                    var name = TypeName(req.TypeId);
                    reqLines.Add(new LpDetailLine(req.TypeId, name, req.Quantity, unitPrice, cost, isCustom));
                    if (unitPrice <= 0) missing.Add(name);
                }
            }

            var isBlueprint = typeMeta.TryGetValue(offer.TypeId, out var offerMeta) && offerMeta.CategoryId == 9;
            bpMaterialsMap.TryGetValue(offer.TypeId, out var bpMats);
            bpProductsMap.TryGetValue(offer.TypeId, out var bpProds);
            var hasManufacturing = isBlueprint && ((bpMats?.Count ?? 0) > 0 || (bpProds?.Count ?? 0) > 0);

            double income = 0.0;
            double manufacturingCost = 0.0;
            var matLines = new List<LpDetailLine>();
            var prodLines = new List<LpDetailLine>();
            string kind;
            string quantityLabel;
            string valuationNote = "";
            bool offerUsedCustomPrice = false;

            if (hasManufacturing)
            {
                var runs = Math.Max(1, quantity);
                if (bpMats is not null)
                {
                    foreach (var mat in bpMats)
                    {
                        var qty = Math.Max(0L, mat.Quantity) * runs;
                        var (unitPrice, isCustom) = BuyPrice(mat.TypeId);
                        var cost = unitPrice * qty;
                        manufacturingCost += cost;
                        var name = TypeName(mat.TypeId);
                        matLines.Add(new LpDetailLine(mat.TypeId, name, qty, unitPrice, cost, isCustom));
                        if (unitPrice <= 0) missing.Add(name);
                    }
                }
                if (bpProds is not null)
                {
                    foreach (var prod in bpProds)
                    {
                        var qty = Math.Max(0L, prod.Quantity) * runs;
                        var (unitPrice, isCustom) = SellPrice(prod.TypeId);
                        var val = unitPrice * qty;
                        income += val;
                        var name = TypeName(prod.TypeId);
                        prodLines.Add(new LpDetailLine(prod.TypeId, name, qty, unitPrice, val, isCustom));
                        if (unitPrice <= 0) missing.Add(name);
                    }
                }
                kind = "蓝图";
                quantityLabel = $"{runs} 流程";
                valuationNote = "蓝图按制造后产品价值和直接材料成本估值";
            }
            else if (isBlueprint)
            {
                var (unitPrice, isCustom) = SellPrice(offer.TypeId);
                offerUsedCustomPrice = isCustom;
                income = unitPrice * quantity;
                kind = "蓝图(无配方)";
                quantityLabel = $"{quantity} 件";
                valuationNote = "蓝图没有制造配方，按蓝图自身市场价估值";
                if (unitPrice <= 0) missing.Add(TypeName(offer.TypeId));
            }
            else
            {
                var (unitPrice, isCustom) = SellPrice(offer.TypeId);
                offerUsedCustomPrice = isCustom;
                income = unitPrice * quantity;
                kind = "物品";
                quantityLabel = $"{quantity} 件";
                if (unitPrice <= 0) missing.Add(TypeName(offer.TypeId));
            }

            var profit = income - manufacturingCost - requiredCost - iskCost;
            double? profitPerLp = lpCost > 0 && akCost == 0 ? profit / lpCost : null;
            var ratioText = profitPerLp.HasValue
                ? FormatIsk(profitPerLp.Value)
                : (akCost > 0 ? "AK" : "无LP");

            var reqSummary = string.Join("，", reqLines.Select(x => $"{x.Name}×{x.Quantity}"));

            rows.Add(new LpOfferComputedRow
            {
                CorporationId = offer.CorporationId,
                OfferId = offer.OfferId,
                TypeId = offer.TypeId,
                Name = TypeName(offer.TypeId),
                Kind = kind,
                Quantity = quantity,
                QuantityLabel = quantityLabel,
                LpCost = lpCost,
                LpCostText = lpCost.ToString("N0", CultureInfo.InvariantCulture),
                IskCost = iskCost,
                IskCostText = FormatCompact(iskCost),
                AkCost = akCost,
                AkCostText = akCost > 0 ? akCost.ToString(CultureInfo.InvariantCulture) : "",
                RequiredCost = requiredCost,
                RequiredCostText = FormatCompact(requiredCost),
                ManufacturingCost = manufacturingCost,
                ManufacturingCostText = FormatCompact(manufacturingCost),
                Income = income,
                IncomeText = FormatCompact(income),
                Profit = profit,
                ProfitText = FormatCompact(profit),
                IsProfit = profit >= 0,
                ProfitPerLp = profitPerLp,
                RatioText = ratioText,
                RatioSortKey = profitPerLp ?? double.NegativeInfinity,
                RequiredSummary = reqSummary,
                RequiredItems = reqLines,
                BlueprintMaterials = matLines,
                BlueprintProducts = prodLines,
                ValuationNote = valuationNote,
                UsedCustomPrice = offerUsedCustomPrice || reqLines.Any(x => x.IsCustomPrice) || matLines.Any(x => x.IsCustomPrice) || prodLines.Any(x => x.IsCustomPrice),
                MissingPrices = missing.OrderBy(x => x, StringComparer.Ordinal).ToList(),
                OutputMode = outputMode,
                RequiredMode = requiredMode,
                SalesTax = salesTax,
                BrokerFee = brokerFee
            });
        }

        // 排序规则对齐 lp.py：有 ISK/LP 比率者在前按降序，无比率者在后按利润降序
        rows.Sort((a, b) =>
        {
            var aHas = a.ProfitPerLp.HasValue;
            var bHas = b.ProfitPerLp.HasValue;
            if (aHas && bHas) return b.ProfitPerLp!.Value.CompareTo(a.ProfitPerLp!.Value);
            if (aHas != bHas) return aHas ? -1 : 1;
            return b.Profit.CompareTo(a.Profit);
        });

        return rows;
    }

    private static void LoadTypeMeta(SqliteConnection conn, IEnumerable<int> ids, Dictionary<int, TypeMeta> target)
    {
        var list = ids.Where(id => id > 0).Distinct().ToList();
        foreach (var chunk in list.Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var names = new List<string>(chunk.Length);
            for (var i = 0; i < chunk.Length; i++)
            {
                var pName = $"$p{i}";
                names.Add(pName);
                cmd.Parameters.AddWithValue(pName, chunk[i]);
            }
            cmd.CommandText = $"""
                SELECT t.type_id,
                       COALESCE(NULLIF(t.name_zh, ''), NULLIF(t.name_en, ''), '物品 ' || t.type_id),
                       COALESCE(g.category_id, 0)
                FROM sde_types t
                LEFT JOIN sde_groups g ON g.group_id = t.group_id
                WHERE t.type_id IN ({string.Join(",", names)});
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                target[r.GetInt32(0)] = new TypeMeta(r.GetInt32(0), r.GetString(1), r.GetInt32(2));
        }
    }

    private static void LoadBlueprintManufacturing(
        SqliteConnection conn,
        List<int> bpIds,
        Dictionary<int, List<BlueprintItemQty>> materials,
        Dictionary<int, List<BlueprintItemQty>> products)
    {
        foreach (var chunk in bpIds.Chunk(500))
        {
            using (var cmd = conn.CreateCommand())
            {
                var names = BuildInParams(cmd, chunk);
                cmd.CommandText = $"""
                    SELECT blueprint_type_id, material_type_id, quantity
                    FROM sde_activity_materials
                    WHERE activity = 'manufacturing' AND blueprint_type_id IN ({names});
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var bpId = r.GetInt32(0);
                    if (!materials.TryGetValue(bpId, out var list))
                    {
                        list = [];
                        materials[bpId] = list;
                    }
                    list.Add(new BlueprintItemQty(r.GetInt32(1), r.GetInt64(2)));
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                var names = BuildInParams(cmd, chunk);
                cmd.CommandText = $"""
                    SELECT blueprint_type_id, product_type_id, quantity
                    FROM sde_activity_products
                    WHERE activity = 'manufacturing' AND blueprint_type_id IN ({names});
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var bpId = r.GetInt32(0);
                    if (!products.TryGetValue(bpId, out var list))
                    {
                        list = [];
                        products[bpId] = list;
                    }
                    list.Add(new BlueprintItemQty(r.GetInt32(1), r.GetInt64(2)));
                }
            }
        }
    }

    private static void LoadMarketPrices(SqliteConnection conn, IEnumerable<int> ids, Dictionary<int, (double? Avg, double? Adj)> target)
    {
        foreach (var chunk in ids.Where(id => id > 0).Distinct().Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var names = BuildInParams(cmd, chunk);
            cmd.CommandText = $"SELECT type_id, average_price, adjusted_price FROM market_prices WHERE type_id IN ({names});";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                target[r.GetInt32(0)] = (
                    r.IsDBNull(1) ? null : r.GetDouble(1),
                    r.IsDBNull(2) ? null : r.GetDouble(2));
            }
        }
    }

    private static void LoadHubBestPrices(
        SqliteConnection conn,
        int regionId,
        IEnumerable<int> ids,
        Dictionary<int, double> sellMap,
        Dictionary<int, double> buyMap)
    {
        foreach (var chunk in ids.Where(id => id > 0).Distinct().Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            cmd.Parameters.AddWithValue("$reg", regionId);
            var names = BuildInParams(cmd, chunk);
            cmd.CommandText = $"""
                SELECT type_id,
                       MIN(CASE WHEN is_buy = 0 AND price > 0 THEN price END) AS sell_min,
                       MAX(CASE WHEN is_buy = 1 AND price > 0 THEN price END) AS buy_max
                FROM hub_orders
                WHERE region_id = $reg AND type_id IN ({names})
                GROUP BY type_id;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var tid = r.GetInt32(0);
                if (!r.IsDBNull(1)) sellMap[tid] = r.GetDouble(1);
                if (!r.IsDBNull(2)) buyMap[tid] = r.GetDouble(2);
            }
        }
    }

    private static string BuildInParams(SqliteCommand cmd, int[] chunk)
    {
        var names = new List<string>(chunk.Length);
        for (var i = 0; i < chunk.Length; i++)
        {
            var pName = $"$p{i}";
            names.Add(pName);
            cmd.Parameters.AddWithValue(pName, chunk[i]);
        }
        return string.Join(",", names);
    }

    // ------------------------------------------------------------------
    // 筛选、渲染与详情
    // ------------------------------------------------------------------
    private void ApplyFilters()
    {
        long? lpCap = null;
        if (_lpCapCheck.IsChecked == true)
        {
            var raw = (_lpCapBox.Text ?? "").Replace(",", "").Trim();
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedCap))
            {
                SetStatus("LP 上限必须是数字。");
                return;
            }
            lpCap = Math.Max(0L, (long)Math.Floor(parsedCap));
        }

        var query = (_offerSearchBox.Text ?? "").Trim();
        var filtered = new List<LpOfferComputedRow>(_computedRows.Count);
        foreach (var row in _computedRows)
        {
            if (lpCap.HasValue && row.LpCost > lpCap.Value)
                continue;

            if (query.Length > 0)
            {
                var matched =
                    row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    row.Kind.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    row.RequiredItems.Any(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    row.BlueprintMaterials.Any(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    row.BlueprintProducts.Any(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
                if (!matched) continue;
            }

            filtered.Add(row);
        }

        _visibleRows = filtered;
        RenderOffers();
    }

    private void RenderOffers()
    {
        var selectedId = _selectedOfferId;
        _suppressEvents = true;
        try
        {
            _offerGrid.ItemsSource = _visibleRows;
            var toSelect = selectedId.HasValue
                ? _visibleRows.FirstOrDefault(r => r.OfferId == selectedId.Value)
                : null;
            if (toSelect is not null)
            {
                _offerGrid.SelectedItem = toSelect;
            }
            else
            {
                _selectedOfferId = null;
                _selectedItemText.Text = "选择的兑换商品：-";
                _rateText.Text = "兑换比率：-";
                _detailText.Text = "";
            }
        }
        finally
        {
            _suppressEvents = false;
        }

        if (_offerGrid.SelectedItem is not null)
            ShowSelectedDetail();

        if (_computedRows.Count > 0)
            SetStatus($"显示 {_visibleRows.Count} / {_computedRows.Count} 条 LP 报价。");
    }

    private void ShowSelectedDetail()
    {
        if (_offerGrid.SelectedItem is not LpOfferComputedRow row) return;

        _selectedOfferId = row.OfferId;
        _selectedItemText.Text = $"选择的兑换商品：{row.Name}";
        if (row.ProfitPerLp.HasValue)
            _rateText.Text = $"兑换比率：{FormatIsk(row.ProfitPerLp.Value)} ISK/LP";
        else if (row.AkCost > 0)
            _rateText.Text = "兑换比率：需要 AK，未计算";
        else
            _rateText.Text = "兑换比率：无 LP";

        var sb = new StringBuilder();
        sb.AppendLine($"合同 #{row.OfferId} ｜ {row.Name} ｜ {row.Kind}");
        var akSuffix = row.AkCost > 0 ? $" ｜ AK {row.AkCost}" : "";
        sb.AppendLine($"获得：{row.QuantityLabel} ｜ LP {FormatIsk(row.LpCost)} ｜ ISK {FormatIsk(row.IskCost)}{akSuffix}");
        sb.AppendLine($"收入 {FormatIsk(row.Income)} ｜ 制造成本 {FormatIsk(row.ManufacturingCost)} ｜ 需求成本 {FormatIsk(row.RequiredCost)} ｜ 利润 {FormatIsk(row.Profit)}");

        if (!string.IsNullOrEmpty(row.ValuationNote))
            sb.AppendLine($"估值说明：{row.ValuationNote}");
        if (row.UsedCustomPrice)
            sb.AppendLine("价格来源说明：包含自定义价格（已优先覆盖本地市场价）。");
        if (row.MissingPrices.Count > 0)
            sb.AppendLine($"缺少价格：{string.Join("、", row.MissingPrices.Take(12))}");

        if (row.BlueprintProducts.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("制造产出：");
            foreach (var item in row.BlueprintProducts)
            {
                var customTag = item.IsCustomPrice ? " [自定义价]" : "";
                sb.AppendLine($"  • {item.Name} ×{item.Quantity} ｜ 单价 {FormatIsk(item.UnitPrice)}{customTag} ｜ 价值 {FormatIsk(item.Total)}");
            }
        }

        if (row.BlueprintMaterials.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("制造所需：");
            foreach (var item in row.BlueprintMaterials)
            {
                var customTag = item.IsCustomPrice ? " [自定义价]" : "";
                sb.AppendLine($"  • {item.Name} ×{item.Quantity} ｜ 单价 {FormatIsk(item.UnitPrice)}{customTag} ｜ 成本 {FormatIsk(item.Total)}");
            }
        }

        if (row.RequiredItems.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("所需物品：");
            foreach (var item in row.RequiredItems)
            {
                var customTag = item.IsCustomPrice ? " [自定义价]" : "";
                sb.AppendLine($"  • {item.Name} ×{item.Quantity} ｜ 单价 {FormatIsk(item.UnitPrice)}{customTag} ｜ 成本 {FormatIsk(item.Total)}");
            }
        }

        sb.AppendLine();
        sb.AppendLine($"价格口径：获得商品={row.OutputMode}，所需物品={row.RequiredMode}，销售税={row.SalesTax * 100.0:0.000}%，中介费={row.BrokerFee * 100.0:0.000}%");

        _detailText.Text = sb.ToString().TrimEnd();
    }

    private void CopyRequirements()
    {
        if (_offerGrid.SelectedItem is not LpOfferComputedRow row)
        {
            SetStatus("请先选择一条 LP 报价。");
            return;
        }

        var lines = new List<string>();
        foreach (var item in row.RequiredItems)
            lines.Add($"{item.Name}\t{item.Quantity}");
        foreach (var item in row.BlueprintMaterials)
            lines.Add($"{item.Name}\t{item.Quantity}");

        if (lines.Count == 0)
        {
            SetStatus("该报价没有所需物品或制造材料。");
            return;
        }

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, lines));
            SetStatus($"已复制 {lines.Count} 条所需物品/材料到剪贴板。");
        }
        catch (Exception ex)
        {
            SetStatus($"复制失败：{ex.Message}");
        }
    }

    private void ShowHelp()
    {
        MessageBox.Show(
            "本模块使用 ESI 公开 LP 商店接口，不需要额外登录 scope。\n\n" +
            "1. 左侧选择军团；首次选择会从 ESI 拉取该军团的 LP 商店报价并缓存。\n" +
            "2. 价格设置可分别选择“获得商品”和“所需物品”的价格口径，以及销售税、中介费。\n" +
            "3. 蓝图类报价按原版约定把报价中的 quantity 当作流程数：用制造产出的市场价值减去直接制造材料成本，而不是买蓝图本身。\n" +
            "4. 所需物品按“所需物品”价格口径计算；获得商品按“获得商品”口径计算。按买单买入时加中介费，按卖单出售时扣销售税和中介费。\n" +
            "5. 默认口径沿用原版：获得商品按买单、所需物品按卖单；可在价格设置中修改。自定义价格会优先于本地市场价参与计算。\n" +
            "6. 原版中的 LP 余额/军团战斗类型等过滤目前未实现；这里可用 LP 上限过滤报价。\n" +
            "7. 本地报价会缓存；点“刷新商店”可强制从 ESI 更新。价格来自本地缓存，不自动联网刷新。\n\n" +
            "原版“所有军团的可兑换物品”和军团搜索/列表汇总尚未完整迁移。",
            "忠诚点价值说明",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void SetStatus(string message) => _footerText.Text = message;

    // ------------------------------------------------------------------
    // 辅助函数
    // ------------------------------------------------------------------
    private static List<LpRequiredItemDto> ParseRequiredItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<LpRequiredItemDto>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static string NormalizeMode(string? raw, string fallback)
    {
        var key = (raw ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            "jita_sell" or "sell" => "sell",
            "jita_buy" or "buy" => "buy",
            "average" => "average",
            "adjusted" => "adjusted",
            _ => fallback
        };
    }

    private static PriceModeOption FindModeOption(string? mode, string fallback)
    {
        var normalized = NormalizeMode(mode, fallback);
        return PriceModeOptions.FirstOrDefault(o => o.Mode == normalized) ?? PriceModeOptions[0];
    }

    private static double? PositiveOrNull(double? value) =>
        value.HasValue && value.Value > 0 ? value.Value : null;

    private static string PreferName(string? zh, string? en, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(zh)) return zh;
        if (!string.IsNullOrWhiteSpace(en)) return en;
        return fallback;
    }

    private static string FormatIsk(double value) =>
        value.ToString("#,0.00", CultureInfo.InvariantCulture);

    private static string FormatCompact(double value)
    {
        var sign = value < 0 ? "-" : "";
        var abs = Math.Abs(value);
        return $"{sign}{abs.ToString("#,0.00", CultureInfo.InvariantCulture)}";
    }

    private static TextBlock Lbl(string text, Thickness margin) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = margin };

    private static Border Spacer(double width) =>
        new() { Width = width, Height = 1 };

    // ------------------------------------------------------------------
    // 内部模型（所有 ComboBox 选项均重写 ToString()）
    // ------------------------------------------------------------------
    private sealed class LpSettings
    {
        public string OutputPriceMode { get; set; } = "buy";
        public string RequiredPriceMode { get; set; } = "sell";
        public double SalesTax { get; set; } = 0.015;
        public double BrokerFee { get; set; } = 0.01;
    }

    private sealed class LpRequiredItemDto
    {
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("quantity")] public int Quantity { get; set; }
    }

    private sealed record PriceModeOption(string Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record FactionOption(int? FactionId, bool IsNoFaction, string Label)
    {
        public string Key => IsNoFaction ? "none" : (FactionId?.ToString(CultureInfo.InvariantCulture) ?? "all");
        public override string ToString() => Label;
    }

    private sealed record TypeMeta(int TypeId, string Name, int CategoryId);
    private sealed record BlueprintItemQty(int TypeId, long Quantity);
    private sealed record LpDetailLine(int TypeId, string Name, long Quantity, double UnitPrice, double Total, bool IsCustomPrice);
    private sealed record LpCorpGridRow(int CorporationId, string Name, string FactionName, string Ticker);

    private sealed class LpOfferComputedRow
    {
        public int CorporationId { get; init; }
        public int OfferId { get; init; }
        public int TypeId { get; init; }
        public string Name { get; init; } = "";
        public string Kind { get; init; } = "";
        public int Quantity { get; init; }
        public string QuantityLabel { get; init; } = "";
        public long LpCost { get; init; }
        public string LpCostText { get; init; } = "";
        public double IskCost { get; init; }
        public string IskCostText { get; init; } = "";
        public long AkCost { get; init; }
        public string AkCostText { get; init; } = "";
        public double RequiredCost { get; init; }
        public string RequiredCostText { get; init; } = "";
        public double ManufacturingCost { get; init; }
        public string ManufacturingCostText { get; init; } = "";
        public double Income { get; init; }
        public string IncomeText { get; init; } = "";
        public double Profit { get; init; }
        public string ProfitText { get; init; } = "";
        public bool IsProfit { get; init; }
        public double? ProfitPerLp { get; init; }
        public string RatioText { get; init; } = "";
        public double RatioSortKey { get; init; }
        public string RequiredSummary { get; init; } = "";
        public List<LpDetailLine> RequiredItems { get; init; } = [];
        public List<LpDetailLine> BlueprintMaterials { get; init; } = [];
        public List<LpDetailLine> BlueprintProducts { get; init; } = [];
        public string ValuationNote { get; init; } = "";
        public bool UsedCustomPrice { get; init; }
        public List<string> MissingPrices { get; init; } = [];
        public string OutputMode { get; init; } = "buy";
        public string RequiredMode { get; init; } = "sell";
        public double SalesTax { get; init; }
        public double BrokerFee { get; init; }
    }
}
