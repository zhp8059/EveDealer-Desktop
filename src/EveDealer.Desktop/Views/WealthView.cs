using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using EveDealer.Core.Models;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「资产管理 → 资产财富」页面（desktop/dealer_ui/wealth.py）：
/// 顶部双行操作栏（人物选择、刷新资产/当前订单、刷新订单历史、设置现金、估值价、折扣、重新估值、历史窗口），
/// 页面状态栏，以及 6 大标签页：资产分布、历史记录（含折线图）、钱与订单、订单详情、供销历史、有效成交。
/// </summary>
public sealed class WealthView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;
    private readonly string _prefsPath;

    // 顶部操作区控件
    private readonly ComboBox _charCombo = new() { Width = 220, Margin = new Thickness(4, 0, 10, 0) };
    private readonly Button _refreshAssetsBtn = new() { Content = "刷新资产/当前订单", Margin = new Thickness(2, 0, 2, 0) };
    private readonly Button _refreshHistoryBtn = new() { Content = "刷新订单历史", Margin = new Thickness(2, 0, 2, 0) };
    private readonly Button _cashBtn = new() { Content = "设置现金", Margin = new Thickness(2, 0, 2, 0) };

    private readonly ComboBox _priceModeCombo = new() { Width = 96, Margin = new Thickness(4, 0, 10, 0) };
    private readonly TextBox _discountBox = new() { Text = "1.0", Width = 64, Margin = new Thickness(4, 0, 10, 0) };
    private readonly Button _revalueBtn = new() { Content = "重新估值", Margin = new Thickness(2, 0, 2, 0) };
    private readonly ComboBox _daysCombo = new() { Width = 78, Margin = new Thickness(4, 0, 10, 0) };

    // 页面内状态提示行
    private readonly TextBlock _statusText = new()
    {
        Margin = new Thickness(8, 2, 8, 4),
        VerticalAlignment = VerticalAlignment.Center
    };

    // Tab 1: 资产分布
    private readonly Dictionary<string, TextBlock> _assetSummaryTexts = new();
    private readonly TextBlock _assetNoteText = new() { Margin = new Thickness(8, 2, 8, 4), TextWrapping = TextWrapping.Wrap };
    private readonly DataGrid _assetGrid = new();

    // Tab 2: 历史记录
    private readonly Button _deleteSnapshotBtn = new() { Content = "删除选中日期" };
    private readonly TextBlock _historyInfoText = new() { Text = "每天保留最新一次资产快照。", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly Canvas _historyCanvas = new() { Height = 180, ClipToBounds = true };
    private readonly DataGrid _historyGrid = new();

    // Tab 3: 钱与订单
    private readonly Dictionary<string, TextBlock> _moneySummaryTexts = new();
    private readonly TextBlock _moneyNoteText = new() { Margin = new Thickness(8, 2, 8, 4), TextWrapping = TextWrapping.Wrap };
    private readonly DataGrid _moneyGrid = new();

    // Tab 4: 订单详情
    private readonly Button _setOrderCostBtn = new() { Content = "设置选中订单成本" };
    private readonly TextBlock _ordersInfoText = new() { Text = "成本按订单号保存；刷新订单不会丢失。", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly DataGrid _orderGrid = new();

    // Tab 5: 供销历史
    private readonly TextBlock _salesNoteText = new() { Margin = new Thickness(8, 6, 8, 4), TextWrapping = TextWrapping.Wrap };
    private readonly DataGrid _salesGrid = new();

    // Tab 6: 有效成交
    private readonly TextBlock _fillsNoteText = new() { Text = "按订单历史的 volume_total-volume_remain 估算卖出数量。", Margin = new Thickness(8, 6, 8, 4), TextWrapping = TextWrapping.Wrap };
    private readonly DataGrid _fillsGrid = new();

    // 状态与缓存
    private WealthPrefs _prefs = new();
    private bool _suppressSelectionEvents;
    private bool _isBusy;
    private List<SnapshotViewRow> _historySnapshots = [];

    private static readonly PriceModeOption[] PriceModes =
    [
        new("平均价", "average"),
        new("调整价", "adjusted"),
        new("卖单", "sell"),
        new("买单", "buy")
    ];

    private sealed class CharacterOption(long? characterId, string label)
    {
        public long? CharacterId { get; } = characterId;
        public string Label { get; } = label;
        public override string ToString() => Label;
    }

    private sealed class PriceModeOption(string label, string key)
    {
        public string Label { get; } = label;
        public string Key { get; } = key;
        public override string ToString() => Label;
    }

    private sealed class WealthPrefs
    {
        public Dictionary<long, double> ManualCash { get; set; } = new();
        public Dictionary<long, double> OrderCosts { get; set; } = new();
        public Dictionary<string, SnapshotBreakdown> SnapshotBreakdowns { get; set; } = new();
    }

    private sealed class SnapshotBreakdown
    {
        public double Inventory { get; set; }
        public double Production { get; set; }
        public double Orders { get; set; }
        public double Cash { get; set; }
        public double Plex { get; set; }
        public double Blueprint { get; set; }
        public double Total { get; set; }
    }

    private sealed record TypeMeta(int TypeId, string Name, string NameEn, string GroupName, string CategoryName, int CategoryId);

    // 6 张表格的数据行模型
    public sealed record AssetDistributionRow(
        int TypeId,
        string Name,
        string QuantityText,
        string UnitPriceText,
        string ValueText,
        string BucketLabel,
        string GroupName,
        string CategoryName, long Quantity, double UnitPrice, double Value);

    public sealed record SnapshotViewRow(
        string SnapshotDate,
        double TotalValue,
        string TotalText,
        string InventoryText,
        string ProductionText,
        string OrdersText,
        string CashText,
        string PlexText,
        string BlueprintText);

    public sealed record MoneyOrderSummaryRow(
        int TypeId,
        string Name,
        string SellQtyText,
        string SellValueText,
        string BuyQtyText,
        string BuyValueText,
        string CountText);

    public sealed record OrderDetailRow(
        long OrderId,
        int TypeId,
        string Name,
        string SideText,
        string PriceText,
        string TotalText,
        string RemainText,
        string LocationText,
        string ExpiresText,
        string CostText,
        string MarginText,
        string StateText,
        double? CostValue,
        int ProfitSign);

    public sealed record SalesHistoryRow(
        int TypeId,
        string Name,
        string QuantityText,
        string RevenueText,
        string CostText,
        string ProfitText,
        string OrderCountText);

    public sealed record EffectiveFillRow(
        long OrderId,
        string Name,
        string StateText,
        string TotalText,
        string RemainText,
        string SoldText,
        string PriceText,
        string AmountText,
        string IssuedText,
        string CostText);

    public WealthView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        _prefsPath = System.IO.Path.Combine(_services.Config.DataDirectory, "wealth-prefs.json");
        LoadPrefs();

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 顶部双行工具栏
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 状态栏
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 6 标签页 Notebook

        // 1. 顶部双行工具栏（对照 wealth.py L85-127）
        var topPanel = new StackPanel { Margin = new Thickness(8, 6, 8, 4) };

        var row1 = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row1.Children.Add(MakeLabel("人物"));
        _charCombo.SelectionChanged += (_, _) =>
        {
            if (!_suppressSelectionEvents) LoadLocal();
        };
        row1.Children.Add(_charCombo);

        _refreshAssetsBtn.Click += async (_, _) => await RefreshAssetsAsync();
        row1.Children.Add(_refreshAssetsBtn);

        _refreshHistoryBtn.Click += async (_, _) => await RefreshOrderHistoryAsync();
        row1.Children.Add(_refreshHistoryBtn);

        _cashBtn.Click += (_, _) => PromptSetCash();
        row1.Children.Add(_cashBtn);
        topPanel.Children.Add(row1);

        var row2 = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0)
        };
        row2.Children.Add(MakeLabel("估值价"));
        foreach (var pm in PriceModes) _priceModeCombo.Items.Add(pm);
        _priceModeCombo.SelectedIndex = 0;
        row2.Children.Add(_priceModeCombo);

        row2.Children.Add(MakeLabel("折扣"));
        row2.Children.Add(_discountBox);

        _revalueBtn.Click += (_, _) => Revalue();
        row2.Children.Add(_revalueBtn);
        var vault = new Button { Content = "核对伊甸币金库", Margin = new Thickness(5,0,5,0) };
        vault.Click += (_,_) => EditVault();
        row2.Children.Add(vault);

        var daysLbl = MakeLabel("历史窗口");
        daysLbl.Margin = new Thickness(14, 0, 0, 0);
        row2.Children.Add(daysLbl);

        foreach (var d in new[] { "7", "30", "90", "全部" }) _daysCombo.Items.Add(d);
        _daysCombo.SelectedIndex = 0;
        _daysCombo.SelectionChanged += (_, _) =>
        {
            if (!_suppressSelectionEvents) LoadLocal();
        };
        row2.Children.Add(_daysCombo);
        topPanel.Children.Add(row2);

        Grid.SetRow(topPanel, 0);
        root.Children.Add(topPanel);

        // 2. 页面内状态提示行
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_statusText, 1);
        root.Children.Add(_statusText);

        // 3. 6 标签页 TabControl（对照 wealth.py L129-137）
        var tabs = new TabControl { Margin = new Thickness(8, 0, 8, 6) };
        tabs.Items.Add(BuildAssetsTab());
        tabs.Items.Add(BuildHistoryTab());
        tabs.Items.Add(BuildMoneyTab());
        tabs.Items.Add(BuildOrdersTab());
        tabs.Items.Add(BuildSalesTab());
        tabs.Items.Add(BuildFillsTab());

        Grid.SetRow(tabs, 2);
        root.Children.Add(tabs);

        BusinessWorkspace.Band(root, topPanel, _statusText);
        Content = root;
        SelectActive();
    }

    /// <summary>
    /// 外部切页或角色登录后调用：刷新人物下拉框并重新加载本地资产与订单数据。
    /// </summary>
    internal void SelectActive()
    {
        PopulateCharacters(_host.ActiveCharacterId);
        LoadLocal();
    }
    public void RefreshData()
    {
        PopulateCharacters();
        LoadLocal();
    }

    // ------------------------------------------------------------------
    // 构建 6 个标签页
    // ------------------------------------------------------------------
    private TabItem BuildAssetsTab()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var cards = BuildSummaryCards(_assetSummaryTexts,
        [
            ("cash", "钱包 ISK", false),
            ("inventory", "库存物资", false),
            ("orders", "订单（卖单价值）", false),
            ("production", "生产物资", false),
            ("plex", "实物伊甸币", false),
            ("blueprint", "蓝图", false),
            ("total", "已知估值 ISK", true)
        ]);
        Grid.SetRow(cards, 0);
        grid.Children.Add(cards);

        _assetNoteText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_assetNoteText, 1);
        grid.Children.Add(_assetNoteText);

        ConfigureGrid(_assetGrid,
        [
            ("物品", nameof(AssetDistributionRow.Name), 180, false),
            ("数量", nameof(AssetDistributionRow.QuantityText), 80, true),
            ("单价", nameof(AssetDistributionRow.UnitPriceText), 125, true),
            ("估值", nameof(AssetDistributionRow.ValueText), 150, true),
            ("分类", nameof(AssetDistributionRow.BucketLabel), 110, false),
            ("市场分组", nameof(AssetDistributionRow.GroupName), 110, false),
            ("类别", nameof(AssetDistributionRow.CategoryName), 95, false)
        ]);
        _assetGrid.Margin = new Thickness(8, 2, 8, 8);
        _assetGrid.MouseDoubleClick += (_, _) =>
        {
            if (_assetGrid.SelectedItem is AssetDistributionRow r) CopyText(r.Name);
        };
        Grid.SetRow(_assetGrid, 2);
        grid.Children.Add(_assetGrid);

        return new TabItem { Header = "资产分布", Content = grid };
    }

    private TabItem BuildHistoryTab()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new DockPanel { Margin = new Thickness(8, 6, 8, 4), LastChildFill = false };
        _deleteSnapshotBtn.Click += (_, _) => DeleteSelectedSnapshot();
        DockPanel.SetDock(_deleteSnapshotBtn, Dock.Left);
        bar.Children.Add(_deleteSnapshotBtn);

        _historyInfoText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        DockPanel.SetDock(_historyInfoText, Dock.Left);
        bar.Children.Add(_historyInfoText);
        Grid.SetRow(bar, 0);
        grid.Children.Add(bar);

        var canvasBorder = new Border
        {
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8, 2, 8, 6),
            Child = _historyCanvas
        };
        canvasBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");
        canvasBorder.SetResourceReference(Border.BackgroundProperty, "AppBgBrush");
        _historyCanvas.SetResourceReference(Panel.BackgroundProperty, "AppBgBrush");
        _historyCanvas.SizeChanged += (_, _) => DrawHistoryChart();
        Grid.SetRow(canvasBorder, 1);
        grid.Children.Add(canvasBorder);

        ConfigureGrid(_historyGrid,
        [
            ("日期", nameof(SnapshotViewRow.SnapshotDate), 100, false),
            ("总资产", nameof(SnapshotViewRow.TotalText), 120, true),
            ("库存", nameof(SnapshotViewRow.InventoryText), 110, true),
            ("生产", nameof(SnapshotViewRow.ProductionText), 110, true),
            ("订单", nameof(SnapshotViewRow.OrdersText), 110, true),
            ("现金", nameof(SnapshotViewRow.CashText), 110, true),
            ("PLEX", nameof(SnapshotViewRow.PlexText), 110, true),
            ("蓝图", nameof(SnapshotViewRow.BlueprintText), 110, true)
        ]);
        _historyGrid.Margin = new Thickness(8, 0, 8, 8);
        Grid.SetRow(_historyGrid, 2);
        grid.Children.Add(_historyGrid);

        return new TabItem { Header = "历史记录", Content = grid };
    }

    private TabItem BuildMoneyTab()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var cards = BuildSummaryCards(_moneySummaryTexts,
        [
            ("cash", "现金", false),
            ("sell", "当前卖单价值", false),
            ("buy", "当前买单占用", false),
            ("count", "当前订单数", false)
        ]);
        Grid.SetRow(cards, 0);
        grid.Children.Add(cards);

        _moneyNoteText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_moneyNoteText, 1);
        grid.Children.Add(_moneyNoteText);

        ConfigureGrid(_moneyGrid,
        [
            ("物品", nameof(MoneyOrderSummaryRow.Name), 270, false),
            ("卖单数量", nameof(MoneyOrderSummaryRow.SellQtyText), 100, true),
            ("卖单价值", nameof(MoneyOrderSummaryRow.SellValueText), 140, true),
            ("买单数量", nameof(MoneyOrderSummaryRow.BuyQtyText), 100, true),
            ("买单价值", nameof(MoneyOrderSummaryRow.BuyValueText), 140, true),
            ("订单数", nameof(MoneyOrderSummaryRow.CountText), 80, true)
        ]);
        _moneyGrid.Margin = new Thickness(8, 2, 8, 8);
        _moneyGrid.MouseDoubleClick += (_, _) =>
        {
            if (_moneyGrid.SelectedItem is MoneyOrderSummaryRow r) CopyText(r.Name);
        };
        Grid.SetRow(_moneyGrid, 2);
        grid.Children.Add(_moneyGrid);

        return new TabItem { Header = "钱与订单", Content = grid };
    }

    private TabItem BuildOrdersTab()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new DockPanel { Margin = new Thickness(8, 6, 8, 4), LastChildFill = false };
        _setOrderCostBtn.Click += (_, _) => PromptSetSelectedOrderCost();
        DockPanel.SetDock(_setOrderCostBtn, Dock.Left);
        bar.Children.Add(_setOrderCostBtn);

        _ordersInfoText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        DockPanel.SetDock(_ordersInfoText, Dock.Left);
        bar.Children.Add(_ordersInfoText);
        Grid.SetRow(bar, 0);
        grid.Children.Add(bar);

        ConfigureGrid(_orderGrid,
        [
            ("物品", nameof(OrderDetailRow.Name), 240, false),
            ("方向", nameof(OrderDetailRow.SideText), 60, false),
            ("价格", nameof(OrderDetailRow.PriceText), 90, true),
            ("总量", nameof(OrderDetailRow.TotalText), 70, true),
            ("剩余", nameof(OrderDetailRow.RemainText), 70, true),
            ("地点", nameof(OrderDetailRow.LocationText), 200, false),
            ("到期", nameof(OrderDetailRow.ExpiresText), 130, false),
            ("成本", nameof(OrderDetailRow.CostText), 90, true),
            ("利润率", nameof(OrderDetailRow.MarginText), 80, true),
            ("状态", nameof(OrderDetailRow.StateText), 70, false)
        ]);
        _orderGrid.Margin = new Thickness(8, 2, 8, 8);
        _orderGrid.LoadingRow += (_, e) =>
        {
            if (e.Row.Item is OrderDetailRow row)
            {
                if (row.ProfitSign > 0)
                    e.Row.SetResourceReference(Control.ForegroundProperty, "PositiveBrush");
                else if (row.ProfitSign < 0)
                    e.Row.SetResourceReference(Control.ForegroundProperty, "DangerBrush");
                else
                    e.Row.ClearValue(Control.ForegroundProperty);
            }
        };
        _orderGrid.MouseDoubleClick += (_, _) =>
        {
            if (_orderGrid.SelectedItem is OrderDetailRow r) CopyText(r.Name);
        };
        Grid.SetRow(_orderGrid, 1);
        grid.Children.Add(_orderGrid);

        return new TabItem { Header = "订单详情", Content = grid };
    }

    private TabItem BuildSalesTab()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _salesNoteText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_salesNoteText, 0);
        grid.Children.Add(_salesNoteText);

        ConfigureGrid(_salesGrid,
        [
            ("物品", nameof(SalesHistoryRow.Name), 280, false),
            ("估算成交数量", nameof(SalesHistoryRow.QuantityText), 120, true),
            ("成交额", nameof(SalesHistoryRow.RevenueText), 130, true),
            ("成本", nameof(SalesHistoryRow.CostText), 130, true),
            ("利润", nameof(SalesHistoryRow.ProfitText), 130, true),
            ("订单数", nameof(SalesHistoryRow.OrderCountText), 80, true)
        ]);
        _salesGrid.Margin = new Thickness(8, 2, 8, 8);
        _salesGrid.MouseDoubleClick += (_, _) =>
        {
            if (_salesGrid.SelectedItem is SalesHistoryRow r) CopyText(r.Name);
        };
        Grid.SetRow(_salesGrid, 1);
        grid.Children.Add(_salesGrid);

        return new TabItem { Header = "供销历史", Content = grid };
    }

    private TabItem BuildFillsTab()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _fillsNoteText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_fillsNoteText, 0);
        grid.Children.Add(_fillsNoteText);

        ConfigureGrid(_fillsGrid,
        [
            ("物品", nameof(EffectiveFillRow.Name), 240, false),
            ("状态", nameof(EffectiveFillRow.StateText), 70, false),
            ("总量", nameof(EffectiveFillRow.TotalText), 70, true),
            ("剩余", nameof(EffectiveFillRow.RemainText), 70, true),
            ("估算成交", nameof(EffectiveFillRow.SoldText), 80, true),
            ("价格", nameof(EffectiveFillRow.PriceText), 90, true),
            ("金额", nameof(EffectiveFillRow.AmountText), 120, true),
            ("发出时间", nameof(EffectiveFillRow.IssuedText), 130, false),
            ("成本", nameof(EffectiveFillRow.CostText), 90, true)
        ]);
        _fillsGrid.Margin = new Thickness(8, 2, 8, 8);
        _fillsGrid.MouseDoubleClick += (_, _) =>
        {
            if (_fillsGrid.SelectedItem is EffectiveFillRow r) CopyText(r.Name);
        };
        Grid.SetRow(_fillsGrid, 1);
        grid.Children.Add(_fillsGrid);

        return new TabItem { Header = "有效成交", Content = grid };
    }

    private UIElement BuildSummaryCards(
        Dictionary<string, TextBlock> targetMap,
        (string Key, string Label, bool Bold)[] items)
    {
        var grid = new UniformGrid
        {
            Columns = 4,
            Margin = new Thickness(6, 4, 6, 4)
        };
        foreach (var (key, label, bold) in items)
        {
            var card = new Border
            {
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(4, 3, 4, 3)
            };
            card.SetResourceReference(Border.BackgroundProperty, "CardBgBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");

            var stack = new StackPanel();
            var lbl = new TextBlock { Text = label, FontSize = 12 };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            stack.Children.Add(lbl);

            var val = new TextBlock
            {
                Text = "-",
                FontSize = 14,
                FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
                Margin = new Thickness(0, 2, 0, 0)
            };
            val.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            stack.Children.Add(new Viewbox { Child = val, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left });

            card.Child = stack;
            grid.Children.Add(card);
            targetMap[key] = val;
        }
        return grid;
    }

    private void ConfigureGrid(DataGrid grid, (string Header, string Path, double Width, bool AlignRight)[] columns)
    {
        var rightStyle = new Style(typeof(TextBlock));
        rightStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0,0,8,0)));
        rightStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        rightStyle.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch));

        foreach (var (header, path, width, alignRight) in columns)
        {
            var col = new DataGridTextColumn
            {
                Header = header,
                Binding = new Binding(path),
                Width = width
            };
            if (grid == _assetGrid && alignRight) col.SortMemberPath = path.Replace("Text","");
            if (grid == _historyGrid && path == nameof(SnapshotViewRow.TotalText)) col.SortMemberPath = nameof(SnapshotViewRow.TotalValue);
            if (alignRight) col.ElementStyle = rightStyle;
            grid.Columns.Add(col);
        }
    }

    private static TextBlock MakeLabel(string text) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center
    };

    // ------------------------------------------------------------------
    // 人物列表与选择状态
    // ------------------------------------------------------------------
    private void PopulateCharacters(long? preferred=null)
    {
        var previousId = preferred??SelectedCharacterId();
        var profiles = _services.Characters.ListCharacters();
        var tokens = _services.Db.GetStats().Tokens;

        var merged = new Dictionary<long, string>();
        foreach (var p in profiles)
            merged[p.CharacterId] = string.IsNullOrWhiteSpace(p.Name) ? $"角色 {p.CharacterId}" : p.Name;
        foreach (var t in tokens)
        {
            if (!merged.ContainsKey(t.CharacterId))
                merged[t.CharacterId] = string.IsNullOrWhiteSpace(t.CharacterName) ? $"角色 {t.CharacterId}" : t.CharacterName;
        }

        _suppressSelectionEvents = true;
        _charCombo.Items.Clear();

        if (merged.Count == 0)
        {
            _charCombo.Items.Add(new CharacterOption(null, "（未登录）"));
            _charCombo.SelectedIndex = 0;
            _statusText.Text = "请先在主窗口「登录 EVE」授权角色，再回到这里刷新资产。";
            SetActionButtonsEnabled(false);
        }
        else
        {
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var selectedIdx = 0;
            var idx = 0;
            foreach (var (cid, rawName) in merged.OrderBy(kv => kv.Key))
            {
                var label = seenNames.Add(rawName) ? rawName : $"{rawName} [{cid}]";
                _charCombo.Items.Add(new CharacterOption(cid, label));
                if (previousId.HasValue && previousId.Value == cid)
                    selectedIdx = idx;
                idx++;
            }
            _charCombo.SelectedIndex = selectedIdx;
            SetActionButtonsEnabled(true);
        }
        _suppressSelectionEvents = false;
    }

    private long? SelectedCharacterId() =>
        _charCombo.SelectedItem is CharacterOption opt ? opt.CharacterId : null;

    private string SelectedPriceModeKey() =>
        _priceModeCombo.SelectedItem is PriceModeOption opt ? opt.Key : "average";

    private string SelectedPriceModeLabel() =>
        _priceModeCombo.SelectedItem is PriceModeOption opt ? opt.Label : "平均价";

    private double ParseDiscount()
    {
        var raw = _discountBox.Text.Trim();
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            val = 1.0;
        return Math.Clamp(val, 0.0, 10.0);
    }

    private int? SelectedHistoryDays()
    {
        var raw = _daysCombo.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(raw) || raw == "全部") return null;
        return int.TryParse(raw, out var d) ? d : 7;
    }

    private void SetActionButtonsEnabled(bool enabled)
    {
        var allow = enabled && !_isBusy;
        _refreshAssetsBtn.IsEnabled = allow;
        _refreshHistoryBtn.IsEnabled = allow;
        _cashBtn.IsEnabled = allow;
        _revalueBtn.IsEnabled = allow;
    }

    // ------------------------------------------------------------------
    // 读取本地 SQLite 数据并刷新 6 个标签页
    // ------------------------------------------------------------------
    private void LoadLocal()
    {
        var cid = SelectedCharacterId();
        if (!cid.HasValue)
        {
            ClearViews();
            return;
        }

        try
        {
            var charId = cid.Value;
            var modeKey = SelectedPriceModeKey();
            var discount = ParseDiscount();

            var profile = _services.Characters.ListCharacters().FirstOrDefault(c => c.CharacterId == charId);
            var assets = _services.Characters.GetAssets(charId, "character");
            var blueprints = _services.Characters.GetBlueprints(charId, "character");
            var jobs = _services.Characters.GetIndustryJobs(charId, "character");
            var activeOrders = _services.Characters.GetCharacterOrders(charId, activeOnly: true).Where(o=>!o.IsCorporation).ToList();
            var historyOrders = _services.Characters.GetCharacterOrders(charId, activeOnly: false).Where(o=>!o.IsCorporation).ToList();

            var allTypeIds = assets.Select(a => a.TypeId)
                .Concat(activeOrders.Select(o => o.TypeId))
                .Concat(historyOrders.Select(o => o.TypeId))
                .Distinct()
                .ToList();

            var metaMap = LoadTypeMeta(allTypeIds);
            var unitPrices = LoadUnitPrices(allTypeIds, modeKey);

            // 现金：手动设置优先，否则取 ESI 钱包余额
            double cash;
            string? cashSource;
            if (_prefs.ManualCash.TryGetValue(charId, out var manualCash))
            {
                cash = manualCash;
                cashSource = "手动设置";
            }
            else if (profile is not null && (profile.WalletBalance != 0 ||
                     _services.Characters.SnapshotTimes().ContainsKey((charId, "wallet"))))
            {
                cash = profile.WalletBalance;
                cashSource = "ESI " + LocalTime(_services.Characters.SnapshotTimes().GetValueOrDefault((charId,"wallet")));
            }
            else
            {
                cash = 0;
                cashSource = null;
            }

            // 1. 资产分布
            var breakdown = RefreshAssetsTab(charId, assets, blueprints, jobs, activeOrders, metaMap, unitPrices, cash, cashSource, discount);

            // 2. 历史记录
            RefreshHistoryTab(charId, breakdown);

            // 3. 钱与订单
            RefreshMoneyTab(activeOrders, metaMap, cash, cashSource);

            // 4. 订单详情
            RefreshOrdersTab(activeOrders, metaMap);

            // 5. 供销历史
            RefreshSalesTab(historyOrders, metaMap);

            // 6. 有效成交
            RefreshFillsTab(historyOrders, metaMap);
        }
        catch (Exception ex)
        {
            _statusText.Text = $"重算资产失败：{ex.Message}";
        }
    }

    private void ClearViews()
    {
        _assetGrid.ItemsSource = Array.Empty<AssetDistributionRow>();
        _historyGrid.ItemsSource = Array.Empty<SnapshotViewRow>();
        _moneyGrid.ItemsSource = Array.Empty<MoneyOrderSummaryRow>();
        _orderGrid.ItemsSource = Array.Empty<OrderDetailRow>();
        _salesGrid.ItemsSource = Array.Empty<SalesHistoryRow>();
        _fillsGrid.ItemsSource = Array.Empty<EffectiveFillRow>();

        foreach (var tb in _assetSummaryTexts.Values) tb.Text = "-";
        foreach (var tb in _moneySummaryTexts.Values) tb.Text = "-";

        _assetNoteText.Text = "";
        _moneyNoteText.Text = "";
        _salesNoteText.Text = "";
        _fillsNoteText.Text = "";
        _historyInfoText.Text = "";
        _ordersInfoText.Text = "";
        _historySnapshots = [];
        DrawHistoryChart();
    }

    // ------------------------------------------------------------------
    // Tab 1: 资产分布
    // ------------------------------------------------------------------
    private SnapshotBreakdown RefreshAssetsTab(long charId,
        IReadOnlyList<AssetRow> assets,
        IReadOnlyList<BlueprintInstanceRow> blueprints,
        IReadOnlyList<IndustryJobRow> jobs,
        IReadOnlyList<CharacterOrderRow> activeOrders,
        Dictionary<int, TypeMeta> metaMap,
        Dictionary<int, double> unitPrices,
        double cash,
        string? cashSource,
        double discount)
    {
        var productionLocs = new HashSet<long>();
        foreach (var j in jobs)
        {
            if (j.Status is "active" or "ready" or "paused")
            {
                if (j.FacilityId > 0) productionLocs.Add(j.FacilityId);
                if (j.StationId > 0) productionLocs.Add(j.StationId);
            }
        }
        var blueprintTypeIds = new HashSet<int>(blueprints.Select(b => b.TypeId));

        var grouped = new Dictionary<(int TypeId, string Bucket), (long Qty, double UnitPrice, double Value, TypeMeta? Meta)>();
        foreach (var a in assets)
        {
            if (a.TypeId <= 0 || a.Quantity <= 0) continue;
            metaMap.TryGetValue(a.TypeId, out var meta);

            string bucket;
            if (a.IsBlueprintCopy) bucket = "copy";
            else if (a.TypeId == 44992)
                bucket = "plex";
            else if (a.HasBlueprintDetails) bucket = "original";
            else if (blueprintTypeIds.Contains(a.TypeId) || (meta?.CategoryId == 9))
                bucket = "blueprint";
            else if (productionLocs.Contains(a.LocationId))
                bucket = "production";
            else
                bucket = "inventory";

            var unit = !a.IsBlueprintCopy && unitPrices.TryGetValue(a.TypeId, out var p) ? p : 0.0;
            var val = a.Quantity * unit * discount;
            var key = (a.TypeId, bucket);
            if (grouped.TryGetValue(key, out var prev))
                grouped[key] = (prev.Qty + a.Quantity, unit, prev.Value + val, meta);
            else
                grouped[key] = (a.Quantity, unit, val, meta);
        }

        double invVal = 0, prodVal = 0, plexVal = 0, bpVal = 0;
        var ordered = grouped
            .OrderByDescending(kv => kv.Value.Value)
            .ThenBy(kv => kv.Value.Meta?.Name ?? $"物品 {kv.Key.TypeId}", StringComparer.Ordinal)
            .ToList();

        var rows = new List<AssetDistributionRow>(Math.Min(ordered.Count, 2000));
        foreach (var ((typeId, bucket), data) in ordered)
        {
            switch (bucket)
            {
                case "inventory": invVal += data.Value; break;
                case "production": prodVal += data.Value; break;
                case "plex": plexVal += data.Value; break;
                case "original": case "blueprint": bpVal += data.Value; break;
            }
            if (rows.Count < 2000)
            {
                rows.Add(new AssetDistributionRow(
                    typeId,
                    data.Meta?.Name ?? $"物品 {typeId}",
                    FormatQty(data.Qty),
                    bucket == "copy" ? "—" : data.UnitPrice > 0 ? FormatIsk(data.UnitPrice) : "缺价",
                    bucket == "copy" ? "不估值" : data.UnitPrice > 0 ? FormatIsk(data.Value) : "—",
                    BucketLabel(bucket),
                    data.Meta?.GroupName ?? "",
                    data.Meta?.CategoryName ?? "", data.Qty, data.UnitPrice, data.Value));
            }
        }

        var ordersSellVal = activeOrders.Where(o => !o.IsBuyOrder).Sum(o => o.Price * o.VolumeRemain);
        var totalVal = invVal + prodVal + plexVal + bpVal + ordersSellVal + cash;

        _assetSummaryTexts["cash"].Text = cashSource is null ? "—" : FormatIsk(cash);
        _assetSummaryTexts["inventory"].Text = CompactIsk(invVal);
        _assetSummaryTexts["orders"].Text = CompactIsk(ordersSellVal);
        _assetSummaryTexts["production"].Text = CompactIsk(prodVal);
        var plexQty = assets.Where(a => a.TypeId == 44992 && a.Quantity > 0).Sum(a => a.Quantity);
        var times = _services.Characters.SnapshotTimes();
        var plexKnown = times.TryGetValue((charId,"assets"),out var stamp);
        var source = times.ContainsKey((charId,"assets.failed")) ? "同步失败，旧缓存" : "ESI 资产缓存";
        _assetSummaryTexts["plex"].Text = !plexKnown ? "未知" :
            $"{plexQty:N0} 枚 / {(plexQty > 0 && unitPrices.GetValueOrDefault(44992) <= 0 ? "缺价" : CompactIsk(plexVal)+" ISK")}";
        _assetSummaryTexts["blueprint"].Text = CompactIsk(bpVal);
        if (!plexKnown)
            foreach (var key in new[] { "inventory", "production", "blueprint" }) _assetSummaryTexts[key].Text = "—";
        bool ordersKnown = activeOrders.Count > 0 || times.ContainsKey((charId,"orders"));
        if (!ordersKnown) _assetSummaryTexts["orders"].Text = "—";
        _assetSummaryTexts["total"].Text = !plexKnown && !ordersKnown && cashSource == null ? "未知" : FormatIsk(totalVal);

        var note = $"{source} {LocalTime(stamp)} · 折扣 {discount:F2} · 伊甸币全球最低卖价 {LocalTime(_services.Db.PlexQuoteTime())} · 金库 API 不可用。";
        note += cashSource == null ? "  钱包尚未同步，合计未含现金。" : $"  钱包来源：{cashSource}";
        _assetNoteText.Text = note;

        _assetGrid.ItemsSource = rows;

        return new SnapshotBreakdown
        {
            Inventory = invVal,
            Production = prodVal,
            Orders = ordersSellVal,
            Cash = cash,
            Plex = plexVal,
            Blueprint = bpVal,
            Total = totalVal
        };
    }

    // ------------------------------------------------------------------
    // Tab 2: 历史记录与折线图
    // ------------------------------------------------------------------
    private void RefreshHistoryTab(long charId, SnapshotBreakdown currentBreakdown)
    {
        var days = SelectedHistoryDays() ?? 0; // 0 = 全部
        var snaps = _services.Characters.GetWealthSnapshots(charId, days);
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");

        var viewRows = new List<SnapshotViewRow>(snaps.Count);
        foreach (var s in snaps)
        {
            var key = $"{charId}:{s.DateUtc}";
            if (_prefs.SnapshotBreakdowns.TryGetValue(key, out var bd))
            {
                viewRows.Add(new SnapshotViewRow(
                    s.DateUtc,
                    bd.Total,
                    CompactIsk(bd.Total),
                    CompactIsk(bd.Inventory),
                    CompactIsk(bd.Production),
                    CompactIsk(bd.Orders),
                    CompactIsk(bd.Cash),
                    CompactIsk(bd.Plex),
                    CompactIsk(bd.Blueprint)));
            }
            else if (s.DateUtc == today && currentBreakdown.Total > 0 &&
                     Math.Abs(currentBreakdown.Total - s.TotalWealth) < 0.01 &&
                     Math.Abs(currentBreakdown.Cash - s.Wallet) < 0.01 &&
                     Math.Abs(currentBreakdown.Orders - s.OrdersSell) < 0.01)
            {
                viewRows.Add(new SnapshotViewRow(
                    s.DateUtc,
                    s.TotalWealth,
                    CompactIsk(s.TotalWealth),
                    CompactIsk(currentBreakdown.Inventory),
                    CompactIsk(currentBreakdown.Production),
                    CompactIsk(s.OrdersSell),
                    CompactIsk(s.Wallet),
                    CompactIsk(currentBreakdown.Plex),
                    CompactIsk(currentBreakdown.Blueprint)));
            }
            else
            {
                viewRows.Add(new SnapshotViewRow(
                    s.DateUtc,
                    s.TotalWealth,
                    CompactIsk(s.TotalWealth),
                    CompactIsk(s.AssetsValue),
                    "—",
                    CompactIsk(s.OrdersSell),
                    CompactIsk(s.Wallet),
                    "—",
                    "—"));
            }
        }

        _historySnapshots = viewRows;
        _historyGrid.ItemsSource = viewRows;
        _historyInfoText.Text = $"共 {viewRows.Count} 天 · 未记录分类时，库存列显示资产合计。";
        DrawHistoryChart();
    }

    private void DrawHistoryChart()
    {
        _historyCanvas.Children.Clear();
        var w = Math.Max(_historyCanvas.ActualWidth, 600);
        var h = Math.Max(_historyCanvas.ActualHeight, 160);

        var mutedBrush = TryFindBrush("TextMutedBrush", Brushes.Gray);
        var borderBrush = TryFindBrush("BorderBrushMain", Brushes.Gray);
        var lineBrush = TryFindBrush("ProgressBrush", new SolidColorBrush(Color.FromRgb(0x2f, 0x7e, 0xd8)));

        if (_historySnapshots.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "暂无历史快照",
                Foreground = mutedBrush,
                FontSize = 13
            };
            empty.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(empty, Math.Max(10, (w - empty.DesiredSize.Width) / 2));
            Canvas.SetTop(empty, Math.Max(10, (h - empty.DesiredSize.Height) / 2));
            _historyCanvas.Children.Add(empty);
            return;
        }

        var values = _historySnapshots.Select(s => s.TotalValue).ToList();
        var labels = _historySnapshots.Select(s => s.SnapshotDate).ToList();
        var lo = values.Min();
        var hi = values.Max();
        if (Math.Abs(hi - lo) < 1e-9) hi = lo + 1.0;

        const double left = 72;
        const double right = 20;
        const double top = 14;
        const double bottom = 26;
        var plotW = Math.Max(10, w - left - right);
        var plotH = Math.Max(10, h - top - bottom);

        Point GetPoint(int i, double v)
        {
            var x = values.Count == 1 ? left : left + plotW * i / (values.Count - 1);
            var y = top + plotH * (1.0 - (v - lo) / (hi - lo));
            return new Point(x, y);
        }

        // 底轴线
        _historyCanvas.Children.Add(new Line
        {
            X1 = left,
            Y1 = top + plotH,
            X2 = left + plotW,
            Y2 = top + plotH,
            Stroke = borderBrush,
            StrokeThickness = 1
        });

        // 折线与节点
        var polyPoints = new PointCollection();
        for (var i = 0; i < values.Count; i++)
        {
            var pt = GetPoint(i, values[i]);
            polyPoints.Add(pt);
        }

        if (values.Count > 1)
        {
            _historyCanvas.Children.Add(new Polyline
            {
                Points = polyPoints,
                Stroke = lineBrush,
                StrokeThickness = 2
            });
        }

        for (var i = 0; i < polyPoints.Count; i++)
        {
            var pt = polyPoints[i];
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = lineBrush,
                ToolTip = $"{labels[i]}：{CompactIsk(values[i])}"
            };
            Canvas.SetLeft(dot, pt.X - 3);
            Canvas.SetTop(dot, pt.Y - 3);
            _historyCanvas.Children.Add(dot);
        }

        // Y 轴高低标签
        var hiLbl = new TextBlock { Text = CompactIsk(hi), Foreground = mutedBrush, FontSize = 11 };
        hiLbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(hiLbl, Math.Max(4, left - 6 - hiLbl.DesiredSize.Width));
        Canvas.SetTop(hiLbl, top - 6);
        _historyCanvas.Children.Add(hiLbl);

        var loLbl = new TextBlock { Text = CompactIsk(lo), Foreground = mutedBrush, FontSize = 11 };
        loLbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(loLbl, Math.Max(4, left - 6 - loLbl.DesiredSize.Width));
        Canvas.SetTop(loLbl, top + plotH - 10);
        _historyCanvas.Children.Add(loLbl);

        // X 轴起止日期
        if (labels.Count > 0)
        {
            var firstLbl = new TextBlock { Text = labels[0], Foreground = mutedBrush, FontSize = 11 };
            Canvas.SetLeft(firstLbl, left);
            Canvas.SetTop(firstLbl, h - 20);
            _historyCanvas.Children.Add(firstLbl);

            if (labels.Count > 1)
            {
                var lastLbl = new TextBlock { Text = labels[^1], Foreground = mutedBrush, FontSize = 11 };
                lastLbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(lastLbl, Math.Max(left, left + plotW - lastLbl.DesiredSize.Width));
                Canvas.SetTop(lastLbl, h - 20);
                _historyCanvas.Children.Add(lastLbl);
            }
        }
    }

    private void DeleteSelectedSnapshot()
    {
        var cid = SelectedCharacterId();
        if (!cid.HasValue) return;
        if (_historyGrid.SelectedItem is not SnapshotViewRow snap)
        {
            MessageBox.Show("请先在历史记录表里选择日期。", "删除历史", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var confirm = MessageBox.Show(
            $"删除 {snap.SnapshotDate} 的资产快照？",
            "删除历史",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            using var conn = OpenReadWriteDb();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM wealth_snapshots WHERE character_id = $cid AND date_utc = $d;";
            cmd.Parameters.AddWithValue("$cid", cid.Value);
            cmd.Parameters.AddWithValue("$d", snap.SnapshotDate);
            cmd.ExecuteNonQuery();

            _prefs.SnapshotBreakdowns.Remove($"{cid.Value}:{snap.SnapshotDate}");
            SavePrefs();
            LoadLocal();
            _statusText.Text = $"已删除 {snap.SnapshotDate} 的资产快照。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除快照失败：{ex.Message}", "删除历史", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ------------------------------------------------------------------
    // Tab 3: 钱与订单
    // ------------------------------------------------------------------
    private void RefreshMoneyTab(
        IReadOnlyList<CharacterOrderRow> activeOrders,
        Dictionary<int, TypeMeta> metaMap,
        double cash,
        string? cashSource)
    {
        double sellTotal = 0, buyTotal = 0;
        var grouped = new Dictionary<int, (long SellQty, double SellVal, long BuyQty, double BuyVal, int Count)>();

        foreach (var o in activeOrders)
        {
            var val = o.Price * o.VolumeRemain;
            grouped.TryGetValue(o.TypeId, out var cur);
            if (o.IsBuyOrder)
            {
                buyTotal += val;
                cur.BuyQty += o.VolumeRemain;
                cur.BuyVal += val;
            }
            else
            {
                sellTotal += val;
                cur.SellQty += o.VolumeRemain;
                cur.SellVal += val;
            }
            cur.Count++;
            grouped[o.TypeId] = cur;
        }

        _moneySummaryTexts["cash"].Text = cashSource is null ? "—" : FormatIsk(cash);
        _moneySummaryTexts["sell"].Text = CompactIsk(sellTotal);
        _moneySummaryTexts["buy"].Text = CompactIsk(buyTotal);
        _moneySummaryTexts["count"].Text = activeOrders.Count.ToString(CultureInfo.InvariantCulture);

        _moneyNoteText.Text = $"现金来源：{(string.IsNullOrWhiteSpace(cashSource) ? "未设置" : cashSource)}；订单统计来自 ESI 当前订单。";

        var rows = grouped
            .OrderByDescending(kv => kv.Value.SellVal + kv.Value.BuyVal)
            .Select(kv => new MoneyOrderSummaryRow(
                kv.Key,
                metaMap.TryGetValue(kv.Key, out var m) ? m.Name : $"物品 {kv.Key}",
                FormatQty(kv.Value.SellQty),
                FormatIsk(kv.Value.SellVal),
                FormatQty(kv.Value.BuyQty),
                FormatIsk(kv.Value.BuyVal),
                kv.Value.Count.ToString(CultureInfo.InvariantCulture)))
            .ToList();

        _moneyGrid.ItemsSource = rows;
    }

    // ------------------------------------------------------------------
    // Tab 4: 订单详情
    // ------------------------------------------------------------------
    private void RefreshOrdersTab(IReadOnlyList<CharacterOrderRow> activeOrders, Dictionary<int, TypeMeta> metaMap)
    {
        var locNames = _services.Characters.GetUniverseNames(activeOrders.Select(o => o.LocationId).Where(id => id > 0));
        var rows = new List<OrderDetailRow>(activeOrders.Count);

        foreach (var o in activeOrders)
        {
            double? cost = _prefs.OrderCosts.TryGetValue(o.OrderId, out var c) ? c : null;
            double? margin = null;
            var sign = 0;
            if (cost.HasValue && cost.Value > 0)
            {
                margin = (o.Price - cost.Value) / cost.Value;
                sign = margin.Value >= 0 ? 1 : -1;
            }

            var locName = locNames.TryGetValue(o.LocationId, out var ln) && !string.IsNullOrWhiteSpace(ln)
                ? ln
                : $"地点 {o.LocationId}";

            var expiresText = FormatExpires(o.Issued, o.Duration);

            rows.Add(new OrderDetailRow(
                o.OrderId,
                o.TypeId,
                metaMap.TryGetValue(o.TypeId, out var m) ? m.Name : $"物品 {o.TypeId}",
                o.IsBuyOrder ? "买单" : "卖单",
                FormatIsk(o.Price),
                FormatQty(o.VolumeTotal),
                FormatQty(o.VolumeRemain),
                locName,
                expiresText,
                cost.HasValue ? FormatIsk(cost.Value) : "",
                margin.HasValue ? $"{margin.Value * 100:F1}%" : "",
                StateLabel(o.State),
                cost,
                sign));
        }

        _orderGrid.ItemsSource = rows;
        _ordersInfoText.Text = $"当前订单 {rows.Count} 条。成本按订单号保存；刷新订单不会丢失。";
    }

    // ------------------------------------------------------------------
    // Tab 5: 供销历史
    // ------------------------------------------------------------------
    private void RefreshSalesTab(IReadOnlyList<CharacterOrderRow> historyOrders, Dictionary<int, TypeMeta> metaMap)
    {
        var days = SelectedHistoryDays();
        var cutoff = days.HasValue ? DateTimeOffset.UtcNow.AddDays(-days.Value) : (DateTimeOffset?)null;
        var windowText = days.HasValue ? $"{days.Value} 天" : "全部";

        _salesNoteText.Text = $"历史窗口：{windowText}。按订单创建日期与 volume_total-volume_remain 估算，不含钱包流水。";

        var grouped = new Dictionary<int, (long Qty, double Revenue, double Cost, bool CostKnown, int Count)>();
        foreach (var o in historyOrders)
        {
            if (o.IsBuyOrder) continue;
            if (cutoff.HasValue && TryParseIssued(o.Issued, out var issuedAt) && issuedAt < cutoff.Value)
                continue;

            var sold = Math.Max(0, o.VolumeTotal - o.VolumeRemain);
            if (sold <= 0) continue;

            if (!grouped.TryGetValue(o.TypeId, out var g))
                g = (0, 0.0, 0.0, true, 0);

            g.Qty += sold;
            g.Revenue += sold * o.Price;
            g.Count++;
            if (_prefs.OrderCosts.TryGetValue(o.OrderId, out var unitCost))
                g.Cost += sold * unitCost;
            else
                g.CostKnown = false;

            grouped[o.TypeId] = g;
        }

        var rows = grouped
            .OrderByDescending(kv => kv.Value.Revenue)
            .Select(kv =>
            {
                var g = kv.Value;
                var profit = g.CostKnown ? g.Revenue - g.Cost : (double?)null;
                return new SalesHistoryRow(
                    kv.Key,
                    metaMap.TryGetValue(kv.Key, out var m) ? m.Name : $"物品 {kv.Key}",
                    FormatQty(g.Qty),
                    FormatIsk(g.Revenue),
                    g.CostKnown ? FormatIsk(g.Cost) : "-",
                    profit.HasValue ? FormatIsk(profit.Value) : "-",
                    g.Count.ToString(CultureInfo.InvariantCulture));
            })
            .ToList();

        _salesGrid.ItemsSource = rows;
    }

    // ------------------------------------------------------------------
    // Tab 6: 有效成交
    // ------------------------------------------------------------------
    private void RefreshFillsTab(IReadOnlyList<CharacterOrderRow> historyOrders, Dictionary<int, TypeMeta> metaMap)
    {
        var days = SelectedHistoryDays();
        var cutoff = days.HasValue ? DateTimeOffset.UtcNow.AddDays(-days.Value) : (DateTimeOffset?)null;
        var windowText = days.HasValue ? $"{days.Value} 天" : "全部";

        _fillsNoteText.Text = $"历史窗口：{windowText}；只显示卖单，估算成交 = volume_total - volume_remain。";

        var rows = new List<EffectiveFillRow>();
        foreach (var o in historyOrders)
        {
            if (o.IsBuyOrder) continue;
            if (cutoff.HasValue && TryParseIssued(o.Issued, out var issuedAt) && issuedAt < cutoff.Value)
                continue;

            var sold = Math.Max(0, o.VolumeTotal - o.VolumeRemain);
            if (sold <= 0) continue;

            var hasCost = _prefs.OrderCosts.TryGetValue(o.OrderId, out var unitCost);
            rows.Add(new EffectiveFillRow(
                o.OrderId,
                metaMap.TryGetValue(o.TypeId, out var m) ? m.Name : $"物品 {o.TypeId}",
                StateLabel(o.State),
                FormatQty(o.VolumeTotal),
                FormatQty(o.VolumeRemain),
                FormatQty(sold),
                FormatIsk(o.Price),
                FormatIsk(o.Price * sold),
                FormatIssued(o.Issued),
                hasCost ? FormatIsk(unitCost) : ""));

            if (rows.Count >= 2000) break;
        }

        _fillsGrid.ItemsSource = rows;
    }

    // ------------------------------------------------------------------
    // 按钮交互：刷新资产/当前订单、刷新订单历史、重新估值、设置现金、设置订单成本
    // ------------------------------------------------------------------
    private async Task RefreshAssetsAsync()
    {
        var cid = SelectedCharacterId();
        if (!cid.HasValue)
        {
            MessageBox.Show("请先在主窗口登录 EVE。", "未登录", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _isBusy = true;
        SetActionButtonsEnabled(true);
        try
        {
            CharacterSyncSummary? syncSummary = null;
            var warnings = new List<string>();

            await _host.RunTaskAsync("刷新资产、当前订单与物价", async (progress, ct) =>
            {
                try
                {
                    progress.Report(("正在更新全服物价缓存...", 15));
                    await _services.MarketSync.SyncGlobalPricesAsync(ct);
                }
                catch (Exception ex)
                {
                    warnings.Add($"物价更新：{ex.Message}");
                }

                try { await _services.MarketSync.SyncPlexAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { warnings.Add($"伊甸币报价：{ex.Message}"); }

                syncSummary = await _services.CharacterSync.SyncCharacterAsync(cid.Value, progress, ct);
                if (syncSummary.Warnings.Count > 0)
                    warnings.AddRange(syncSummary.Warnings);
            }, refreshSnapshots: true);

            if(SelectedCharacterId()!=cid)return;
            LoadLocal();

            // 同步后把当前细分估值写入今日快照元数据，供历史记录 8 列完整展示
            if (syncSummary?.SnapshotNotice is string notice)
                _statusText.Text = notice;
            else if (syncSummary is { Warnings.Count: 0 })
            {
                SaveTodayBreakdown(cid.Value);
                _statusText.Text = $"刷新完成。资产 {syncSummary.AssetsCount} 件；当前订单 {syncSummary.ActiveOrdersCount} 条；已记录今日资产快照。";
            }

            if (warnings.Count > 0)
            {
                MessageBox.Show(
                    string.Join(Environment.NewLine, warnings),
                    "部分数据未刷新",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        finally
        {
            _isBusy = false;
            SetActionButtonsEnabled(SelectedCharacterId().HasValue);
        }
    }

    private async Task RefreshOrderHistoryAsync()
    {
        var cid = SelectedCharacterId();
        if (!cid.HasValue)
        {
            MessageBox.Show("请先在主窗口登录 EVE。", "未登录", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _isBusy = true;
        SetActionButtonsEnabled(true);
        try
        {
            await _host.RunTaskAsync("刷新订单历史", async (progress, ct) =>
            {
                await _services.CharacterSync.SyncCharacterAsync(cid.Value, progress, ct);
            }, refreshSnapshots: true);

            if(SelectedCharacterId()!=cid)return;
            var histCount = _services.Characters.GetCharacterOrders(cid.Value, activeOnly: false).Count;
            _statusText.Text = $"订单历史刷新完成：{histCount} 条。";
        }
        finally
        {
            _isBusy = false;
            SetActionButtonsEnabled(SelectedCharacterId().HasValue);
        }
    }

    private void Revalue()
    {
        LoadLocal();
        _statusText.Text = "已按当前估值模式重新计算。";
    }

    private void PromptSetCash()
    {
        var cid = SelectedCharacterId();
        if (!cid.HasValue) return;

        var current = _prefs.ManualCash.TryGetValue(cid.Value, out var manual)
            ? manual
            : (_services.Characters.ListCharacters().FirstOrDefault(c => c.CharacterId == cid.Value)?.WalletBalance ?? 0);

        var initial = current > 0 ? Math.Round(current).ToString("F0", CultureInfo.InvariantCulture) : "";
        var raw = ShowInputDialog("设置现金", "输入当前现金（ISK），留空清除：", initial);
        if (raw is null) return;

        raw = raw.Trim();
        if (raw.Length == 0)
        {
            _prefs.ManualCash.Remove(cid.Value);
            SavePrefs();
            LoadLocal();
            _statusText.Text = "已清除手动现金设置，恢复使用 ESI 钱包余额。";
            return;
        }

        if (!double.TryParse(raw.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            MessageBox.Show("请输入数字。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        _prefs.ManualCash[cid.Value] = value;
        SavePrefs();
        LoadLocal();
        _statusText.Text = $"已设置现金：{FormatIsk(value)}";
    }

    private void PromptSetSelectedOrderCost()
    {
        if (_orderGrid.SelectedItem is not OrderDetailRow row)
        {
            MessageBox.Show("请先选择一条当前订单。", "订单成本", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var initial = row.CostValue.HasValue
            ? Math.Round(row.CostValue.Value).ToString("F0", CultureInfo.InvariantCulture)
            : "";

        var raw = ShowInputDialog(
            "订单成本",
            $"物品：{row.Name}\n输入每单位成本（ISK），留空清除：",
            initial);
        if (raw is null) return;

        raw = raw.Trim();
        if (raw.Length == 0)
        {
            _prefs.OrderCosts.Remove(row.OrderId);
        }
        else
        {
            if (!double.TryParse(raw.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var cost))
            {
                MessageBox.Show("请输入数字。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            _prefs.OrderCosts[row.OrderId] = cost;
        }

        SavePrefs();
        LoadLocal();
        _statusText.Text = "订单成本已更新。";
    }

    private void SaveTodayBreakdown(long charId)
    {
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var assets = _services.Characters.GetAssets(charId, "character");
        var blueprints = _services.Characters.GetBlueprints(charId, "character");
        var jobs = _services.Characters.GetIndustryJobs(charId, "character");
        var activeOrders = _services.Characters.GetCharacterOrders(charId, activeOnly: true).Where(o=>!o.IsCorporation).ToList();
        var profile = _services.Characters.ListCharacters().FirstOrDefault(c => c.CharacterId == charId);

        var typeIds = assets.Select(a => a.TypeId).Distinct().ToList();
        var metaMap = LoadTypeMeta(typeIds);
        var prices = LoadUnitPrices(typeIds, SelectedPriceModeKey());
        var discount = ParseDiscount();

        var prodLocs = new HashSet<long>();
        foreach (var j in jobs)
        {
            if (j.Status is "active" or "ready" or "paused")
            {
                if (j.FacilityId > 0) prodLocs.Add(j.FacilityId);
                if (j.StationId > 0) prodLocs.Add(j.StationId);
            }
        }
        var bpIds = new HashSet<int>(blueprints.Select(b => b.TypeId));

        double inv = 0, prod = 0, plex = 0, bp = 0;
        foreach (var a in assets)
        {
            if (a.TypeId <= 0 || a.Quantity <= 0) continue;
            metaMap.TryGetValue(a.TypeId, out var meta);
            var unit = !a.IsBlueprintCopy && prices.TryGetValue(a.TypeId, out var p) ? p : 0.0;
            var val = a.Quantity * unit * discount;

            if (a.TypeId == 44992) plex += val;
            else if (a.HasBlueprintDetails || bpIds.Contains(a.TypeId) || (meta?.CategoryId == 9)) bp += val;
            else if (prodLocs.Contains(a.LocationId)) prod += val;
            else inv += val;
        }

        var ordersSell = activeOrders.Where(o => !o.IsBuyOrder).Sum(o => o.Price * o.VolumeRemain);
        var cash = _prefs.ManualCash.TryGetValue(charId, out var mc) ? mc : (profile?.WalletBalance ?? 0);
        var total = inv + prod + plex + bp + ordersSell + cash;

        _prefs.SnapshotBreakdowns[$"{charId}:{today}"] = new SnapshotBreakdown
        {
            Inventory = inv,
            Production = prod,
            Orders = ordersSell,
            Cash = cash,
            Plex = plex,
            Blueprint = bp,
            Total = total
        };
        SavePrefs();
    }

    // ------------------------------------------------------------------
    // 本地 SQLite 辅助查询（SDE 元数据 & 市场价格）
    // ------------------------------------------------------------------
    private SqliteConnection OpenReadWriteDb()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = _services.Db.DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            DefaultTimeout = 10
        }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        return conn;
    }

    private Dictionary<int, TypeMeta> LoadTypeMeta(List<int> typeIds)
    {
        var map = new Dictionary<int, TypeMeta>();
        if (typeIds.Count == 0) return map;

        using var conn = OpenReadWriteDb();
        foreach (var chunk in typeIds.Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
            cmd.CommandText = $"""
                SELECT t.type_id,
                       COALESCE(NULLIF(t.name_zh, ''), t.name_en, ''),
                       COALESCE(t.name_en, ''),
                       COALESCE(NULLIF(g.name_zh, ''), g.name_en, ''),
                       COALESCE(NULLIF(c.name_zh, ''), c.name_en, ''),
                       COALESCE(g.category_id, 0)
                FROM sde_types t
                LEFT JOIN sde_groups g ON g.group_id = t.group_id
                LEFT JOIN sde_categories c ON c.category_id = g.category_id
                WHERE t.type_id IN ({marks});
                """;
            for (var i = 0; i < chunk.Length; i++)
                cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var tid = r.GetInt32(0);
                var name = r.GetString(1);
                if (string.IsNullOrWhiteSpace(name)) name = $"物品 {tid}";
                map[tid] = new TypeMeta(tid, name, r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5));
            }
        }
        return map;
    }

    private Dictionary<int, double> LoadUnitPrices(List<int> typeIds, string modeKey)
    {
        var result = new Dictionary<int, double>();
        if (typeIds.Count == 0) return result;

        var globalPrices = new Dictionary<int, (double? Avg, double? Adj)>();
        var hubBookPrice = new Dictionary<int, double>();

        using var conn = OpenReadWriteDb();
        foreach (var chunk in typeIds.Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
            cmd.CommandText = $"SELECT type_id, average_price, adjusted_price FROM asset_prices WHERE type_id IN ({marks});";
            for (var i = 0; i < chunk.Length; i++)
                cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                globalPrices[r.GetInt32(0)] = (
                    r.IsDBNull(1) ? null : r.GetDouble(1),
                    r.IsDBNull(2) ? null : r.GetDouble(2));
            }
        }

        if (modeKey is "sell" or "buy")
        {
            var regionId = _services.Config.DefaultOriginRegion;
            var isBuy = modeKey == "buy" ? 1 : 0;
            var agg = modeKey == "buy" ? "MAX(price)" : "MIN(price)";

            foreach (var chunk in typeIds.Chunk(500))
            {
                using var cmd = conn.CreateCommand();
                var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
                cmd.CommandText = $"""
                    SELECT type_id, {agg}
                    FROM hub_orders
                    WHERE region_id = $reg AND is_buy = $buy AND type_id IN ({marks})
                    GROUP BY type_id;
                    """;
                cmd.Parameters.AddWithValue("$reg", regionId);
                cmd.Parameters.AddWithValue("$buy", isBuy);
                for (var i = 0; i < chunk.Length; i++)
                    cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(1))
                        hubBookPrice[r.GetInt32(0)] = r.GetDouble(1);
                }
            }
        }

        foreach (var tid in typeIds)
        {
            globalPrices.TryGetValue(tid, out var gp);
            double? unit = tid == 44992 ? gp.Avg : modeKey switch
            {
                "sell" => hubBookPrice.TryGetValue(tid, out var sp) ? sp : gp.Avg,
                "buy" => hubBookPrice.TryGetValue(tid, out var bp) ? bp : gp.Avg,
                "adjusted" => gp.Adj,
                _ => gp.Avg
            };
            if (!unit.HasValue || unit.Value <= 0)
                unit = gp.Avg ?? gp.Adj ?? 0.0;
            result[tid] = unit.Value;
        }
        return result;
    }

    // ------------------------------------------------------------------
    // 主题感知输入弹窗与剪贴板/持久化工具
    // ------------------------------------------------------------------
    private string? ShowInputDialog(string title, string prompt, string initialValue)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this)
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "AppBgBrush");

        var stack = new StackPanel { Margin = new Thickness(14) };
        var promptText = new TextBlock
        {
            Text = prompt,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        stack.Children.Add(promptText);

        var input = new TextBox
        {
            Text = initialValue,
            Margin = new Thickness(0, 0, 0, 12)
        };
        stack.Children.Add(input);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var okBtn = new Button
        {
            Content = "确定",
            IsDefault = true,
            MinWidth = 72,
            Margin = new Thickness(0, 0, 8, 0)
        };
        okBtn.Click += (_, _) => dialog.DialogResult = true;
        var cancelBtn = new Button
        {
            Content = "取消",
            IsCancel = true,
            MinWidth = 72
        };
        btnPanel.Children.Add(okBtn);
        btnPanel.Children.Add(cancelBtn);
        stack.Children.Add(btnPanel);

        dialog.Content = stack;
        dialog.Loaded += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };

        return dialog.ShowDialog() == true ? input.Text : null;
    }

    private Brush TryFindBrush(string key, Brush fallback) =>
        TryFindResource(key) as Brush ?? fallback;

    private void CopyText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            Clipboard.SetText(text);
            _statusText.Text = $"已复制：{text}";
        }
        catch { }
    }

    private void LoadPrefs()
    {
        if (!System.IO.File.Exists(_prefsPath)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<WealthPrefs>(System.IO.File.ReadAllText(_prefsPath));
            if (loaded is not null)
            {
                loaded.ManualCash ??= new();
                loaded.OrderCosts ??= new();
                loaded.SnapshotBreakdowns ??= new();
                _prefs = loaded;
            }
        }
        catch { }
    }

    private void SavePrefs()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_prefsPath);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(_prefsPath, JsonSerializer.Serialize(_prefs, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    // ------------------------------------------------------------------
    // 格式化与分类辅助函数
    // ------------------------------------------------------------------
    private static string LocalTime(long stamp) => stamp <= 0 ? "未同步" :
        DateTimeOffset.FromUnixTimeSeconds(stamp).ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private void EditVault()
    {
        try
        {
            var store = _services.Characters;
            var rows = store.Vaults();
            var price = LoadUnitPrices([44992],"average").GetValueOrDefault(44992);
            var summary = rows.Count == 0 ? "未填写" : string.Join("\n",rows.Select(r =>
                $"{r.Label} · {r.Qty:N0} 枚 · {(price > 0 ? FormatIsk(price*r.Qty)+" ISK" : "缺价")} · {LocalTime(r.Stamp)}"));
            var label = ShowInputDialog("手动金库 · 不计入角色或合计",
                summary+"\n输入账号标签，同账号共用一个标签。请勿输入登录凭据。","")?.Trim();
            if (string.IsNullOrEmpty(label)) return;
            var old = rows.FirstOrDefault(r=>string.Equals(r.Label,label,StringComparison.OrdinalIgnoreCase));
            label = old.Label ?? label;
            var input = ShowInputDialog(label,"金库枚数（留空清除，0 表示确认无余额）",
                old.Label == null ? "" : old.Qty.ToString())?.Trim();
            if (input == null) return;
            if (input == "") store.SaveVault(label,null);
            else if (long.TryParse(input,NumberStyles.None,CultureInfo.InvariantCulture,out var qty))
                store.SaveVault(label,qty);
            else throw new ArgumentException("请输入非负整数。");
            _statusText.Text = input == "" ? "已清除金库记录" : "已保存手动金库记录，点击核对查看估值。";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private static string BucketLabel(string bucket) => bucket switch
    {
        "inventory" => "库存物资",
        "production" => "生产物资",
        "plex" => "实物伊甸币",
        "copy" => "拷贝图（不估值）",
        "original" => "原图",
        "blueprint" => "蓝图（未确认）",
        _ => bucket
    };

    private static string StateLabel(string? state) => state switch
    {
        "active" => "当前",
        "expired" => "过期",
        "cancelled" => "撤销",
        "completed" => "完成",
        "failed" => "失败",
        null or "" => "-",
        _ => state
    };

    private static string FormatQty(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string FormatIsk(double value) => value.ToString("N2", CultureInfo.InvariantCulture);

    private static string CompactIsk(double value)
    {
        var abs = Math.Abs(value);
        return value.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static bool TryParseIssued(string? issued, out DateTimeOffset dt)
    {
        if (!string.IsNullOrWhiteSpace(issued)
            && DateTimeOffset.TryParse(issued, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dt))
            return true;
        dt = default;
        return false;
    }

    private static string FormatIssued(string? issued) =>
        TryParseIssued(issued, out var dt) ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "-";

    private static string FormatExpires(string? issued, int durationDays) =>
        TryParseIssued(issued, out var dt) && durationDays > 0
            ? dt.AddDays(durationDays).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : "-";
}
