using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using EveDealer.Core.Configuration;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「市场贸易 → 宏观经济」页面
/// （desktop/dealer_ui/macro.py + app/dealer/macro.py）：
/// 顶部三按钮工具栏 + 双标签页（制造市场环境 / 采购价格指数）+
/// 制造环境指标卡/分类与科技等级左右分栏/口径说明 +
/// 采购价格指数指标卡/分组下拉与样本明细表/30 天历史走势 Canvas 折线图。
/// </summary>
public sealed class MacroView : UserControl
{
    private const int MacroRegionId = 10000002; // 吉他（The Forge）
    private long? _pilot;
    private double SalesTax;
    private double BrokerFee;
    private const double TargetMargin = 0.05;
    private double SystemCostIndex;
    private double SccSurcharge;
    private double JobTaxRate;
    private const int ProductMe = 2;
    private const double ProductTe = 4.0;
    private const int ScanLimit = 6000;
    private const string IndexHistoryKvKey = "macro_price_index_history";

    private static readonly IndexGroupSpec[] PriceIndexGroups =
    [
        new("minerals", "矿物",
            [34, 35, 36, 37, 38, 39, 40, 11399],
            new Dictionary<int, double>()),
        new("planetary", "行星产物",
            [2870, 2875, 2869, 2872, 2871, 2867, 2868, 2876, 9848],
            new Dictionary<int, double>()),
        new("moon", "月矿产物",
            [16670, 16671, 16672, 16673, 16678, 16679, 16680, 16681, 16682, 16683, 17317],
            new Dictionary<int, double>()),
        new("fuel", "燃料块",
            [4051, 4246, 4247, 4312],
            new Dictionary<int, double>
            {
                [4051] = 1000.0,
                [4246] = 1000.0,
                [4247] = 1000.0,
                [4312] = 1000.0
            })
    ];

    // 当 sde_types 表不含 base_price 列时使用的官方 CCP SDE basePrice 兜底表（行星 P4 在官方 SDE 中本身为 null）
    private static readonly Dictionary<int, double> SdeFallbackBasePrices = new()
    {
        [34] = 2.0,
        [35] = 8.0,
        [36] = 32.0,
        [37] = 128.0,
        [38] = 512.0,
        [39] = 2048.0,
        [40] = 8192.0,
        [11399] = 32768.0,
        [9848] = 6500.0,
        [16670] = 10.0,
        [16671] = 10.0,
        [16672] = 10.0,
        [16673] = 10.0,
        [16678] = 20.0,
        [16679] = 230.0,
        [16680] = 600.0,
        [16681] = 700.0,
        [16682] = 2560.0,
        [16683] = 5500.0,
        [17317] = 12000.0
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    private readonly Button _recalcBtn = new() { Content = "重新计算", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _priceBtn = new() { Content = "刷新参考价并计算", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _sampleBtn = new() { Content = "刷新指数样本并计算", Margin = new Thickness(0, 0, 10, 0) };
    private readonly Button[] _busyButtons;

    // 制造市场环境指标卡
    private readonly TextBlock _prosperityVal = new() { Text = "—", FontSize = 18, FontWeight = FontWeights.Bold };
    private readonly TextBlock _prosperitySub = new() { Text = "", FontSize = 11.5 };
    private readonly TextBlock _profitSpaceVal = new() { Text = "—", FontSize = 18, FontWeight = FontWeights.Bold };
    private readonly TextBlock _profitSpaceSub = new() { Text = "", FontSize = 11.5 };
    private readonly TextBlock _lineDemandVal = new() { Text = "—", FontSize = 18, FontWeight = FontWeights.Bold };
    private readonly TextBlock _lineDemandSub = new() { Text = "", FontSize = 11.5 };
    private readonly TextBlock _avgProfitVal = new() { Text = "—", FontSize = 18, FontWeight = FontWeights.Bold };
    private readonly TextBlock _avgProfitSub = new() { Text = "", FontSize = 11.5 };
    private readonly TextBlock _envDataText = new() { Text = "", Margin = new Thickness(2, 2, 2, 4) };

    private readonly DataGrid _categoryGrid = CreateStandardGrid();
    private readonly DataGrid _techGrid = CreateStandardGrid();
    private readonly TextBox _envNotesBox = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Height = 64
    };

    // 采购价格指数控件
    private readonly Dictionary<string, (TextBlock Value, TextBlock Sub)> _indexCards = new();
    private readonly ComboBox _indexGroupCombo = new() { Width = 128 };
    private readonly TextBlock _indexNoteText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly DataGrid _indexSampleGrid = CreateStandardGrid();
    private readonly Canvas _indexCanvas = new() { Height = 185, ClipToBounds = true };

    private readonly TextBlock _footerText = new() { Margin = new Thickness(2, 6, 0, 0), Text = "宏观经济：就绪" };

    private MacroReport? _lastReport;
    private List<IndexHistoryPoint> _currentChartSeries = [];
    private bool _hasLoadedOnce;
    private bool _isBusy;
    private bool _suppressComboEvent;

    public MacroView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        _pilot=host?.ActiveCharacterId;
        _busyButtons = [_recalcBtn, _priceBtn, _sampleBtn];

        _recalcBtn.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        _recalcBtn.Click += (_, _) => _ = RunAnalysisAsync(refreshPrices: false, refreshSamples: false);
        _priceBtn.Click += (_, _) => _ = RunAnalysisAsync(refreshPrices: true, refreshSamples: false);
        _sampleBtn.Click += (_, _) => ConfirmAndRefreshSamples();

        _envDataText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _indexNoteText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _footerText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var root = new Grid { Margin = new Thickness(4) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶部工具栏
        var topBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        topBar.Children.Add(_recalcBtn);
        topBar.Children.Add(_priceBtn);
        topBar.Children.Add(_sampleBtn);

        var hintLabel = new TextBlock
        {
            Text = "报告星域：吉他（The Forge） ｜ 使用本地缓存；制造环境按原版“一般人标准”的主要参数，组件暂不递归拆解。",
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        hintLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        topBar.Children.Add(hintLabel);

        Grid.SetRow(topBar, 0);
        root.Children.Add(topBar);

        // 双标签页
        var tabs = new TabControl();
        tabs.Items.Add(BuildEnvironmentTab());
        tabs.Items.Add(BuildIndicesTab());
        Grid.SetRow(tabs, 1);
        root.Children.Add(tabs);

        Grid.SetRow(_footerText, 2);
        root.Children.Add(_footerText);

        BusinessWorkspace.Band(root, topBar);
        Content = root;
    }

    public void RefreshData()
    {
        if (_isBusy) return;
        if (!_hasLoadedOnce)
        {
            _hasLoadedOnce = true;
            _ = RunAnalysisAsync(refreshPrices: false, refreshSamples: false);
            return;
        }
        _ = RunAnalysisAsync(refreshPrices: false, refreshSamples: false);
    }

    // ------------------------------------------------------------------
    // UI 构建
    // ------------------------------------------------------------------

    private TabItem BuildEnvironmentTab()
    {
        var tab = new TabItem { Header = "制造市场环境" };
        var grid = new Grid { Margin = new Thickness(6) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 指标卡
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 汇总行
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 左右分栏表
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 口径与数据说明

        var cardsGrid = new Grid { Margin = new Thickness(0, 2, 0, 4) };
        for (var i = 0; i < 4; i++)
            cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddMetricCard(cardsGrid, 0, "景气度", _prosperityVal, _prosperitySub, new Thickness(0, 0, 6, 0));
        AddMetricCard(cardsGrid, 1, "本日利润空间", _profitSpaceVal, _profitSpaceSub, new Thickness(0, 0, 6, 0));
        AddMetricCard(cardsGrid, 2, "本日产线需求", _lineDemandVal, _lineDemandSub, new Thickness(0, 0, 6, 0));
        AddMetricCard(cardsGrid, 3, "平均单线日利润", _avgProfitVal, _avgProfitSub, new Thickness(0));
        Grid.SetRow(cardsGrid, 0);
        grid.Children.Add(cardsGrid);

        Grid.SetRow(_envDataText, 1);
        grid.Children.Add(_envDataText);

        ConfigureEnvMetricColumns(_categoryGrid, "分类");
        ConfigureEnvMetricColumns(_techGrid, "科技等级");
        var splitGrid = new ResultPair("按产品类别", _categoryGrid, "按科技等级", _techGrid, sideBySide: true,
            firstWeight: 1, splitWidth: 1310);
        Grid.SetRow(splitGrid, 2);
        grid.Children.Add(splitGrid);

        // 口径与数据说明
        var notesBox = new Expander { Header = "口径与数据说明", IsExpanded = false };
        notesBox.Content = _envNotesBox;
        Grid.SetRow(notesBox, 3);
        grid.Children.Add(notesBox);

        tab.Content = grid;
        return tab;
    }

    private TabItem BuildIndicesTab()
    {
        var tab = new TabItem { Header = "采购价格指数" };
        var grid = new Grid { Margin = new Thickness(6) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 指标卡
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 样本筛选栏
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 样本明细表
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 历史走势图
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 公式说明

        var cardsGrid = new Grid { Margin = new Thickness(0, 2, 0, 6) };
        for (var i = 0; i < PriceIndexGroups.Length; i++)
        {
            cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var spec = PriceIndexGroups[i];
            var valBlock = new TextBlock { Text = "—", FontSize = 18, FontWeight = FontWeights.Bold };
            var subBlock = new TextBlock { Text = "上次快照：—", FontSize = 11.5 };
            var margin = i < PriceIndexGroups.Length - 1 ? new Thickness(0, 0, 6, 0) : new Thickness(0);
            AddMetricCard(cardsGrid, i, spec.Name, valBlock, subBlock, margin);
            _indexCards[spec.Key] = (valBlock, subBlock);
        }
        Grid.SetRow(cardsGrid, 0);
        grid.Children.Add(cardsGrid);

        // 样本明细工具条
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        bar.Children.Add(new TextBlock
        {
            Text = "样本明细",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 6, 0)
        });

        foreach (var spec in PriceIndexGroups)
            _indexGroupCombo.Items.Add(new IndexGroupOption(spec.Key, spec.Name));
        _indexGroupCombo.SelectedIndex = 0;
        _indexGroupCombo.SelectionChanged += (_, _) =>
        {
            if (!_suppressComboEvent) RenderSelectedIndexGroup();
        };
        bar.Children.Add(_indexGroupCombo);
        bar.Children.Add(_indexNoteText);

        Grid.SetRow(bar, 1);
        grid.Children.Add(bar);

        // 指数样本表
        ConfigureIndexSampleColumns(_indexSampleGrid);
        Grid.SetRow(_indexSampleGrid, 2);
        grid.Children.Add(_indexSampleGrid);

        // 历史走势图
        var chartGroup = new Expander
        {
            Header = "历史走势（30 天日均价/成交量估算）", IsExpanded = false,
            Margin = new Thickness(0, 6, 0, 4)
        };
        var chartBorder = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2)
        };
        chartBorder.SetResourceReference(Border.BackgroundProperty, "PanelBgBrush");
        chartBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");
        _indexCanvas.SizeChanged += (_, _) => DrawIndexChart(_currentChartSeries);
        _indexCanvas.Loaded += (_, _) => DrawIndexChart(_currentChartSeries);
        chartBorder.Child = _indexCanvas;
        chartGroup.Content = chartBorder;
        grid.SizeChanged += (_, e) => _indexCanvas.Height = e.NewSize.Height < 490 ? 94 : 185;
        Grid.SetRow(chartGroup, 3);
        grid.Children.Add(chartGroup);

        // 底部口径说明
        var footnote = new TextBlock
        {
            Text = "指数 = Σ(样本成交额权重 × 样本指数)，样本指数 = 当前买卖中间价 / 基础价 × 100。"
                   + "当前快照与本地历史快照用于计算涨跌幅；历史走势图优先使用本地 30 天成交历史。"
                   + "燃料块基础价按 1000 计；缺盘口时退回调整价/平均价。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 2, 2, 0),
            FontSize = 11.5
        };
        footnote.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(footnote, 4);
        grid.Children.Add(footnote);

        tab.Content = grid;
        return tab;
    }

    private static void AddMetricCard(
        Grid parent,
        int column,
        string title,
        TextBlock valueBlock,
        TextBlock subBlock,
        Thickness margin)
    {
        var box = new GroupBox { Header = title, Margin = margin };
        var stack = new StackPanel { Margin = new Thickness(4, 2, 4, 2) };
        valueBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        subBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        subBlock.Margin = new Thickness(0, 2, 0, 0);
        stack.Children.Add(valueBlock);
        stack.Children.Add(subBlock);
        box.Content = stack;
        Grid.SetColumn(box, column);
        parent.Children.Add(box);
    }

    private static DataGrid CreateStandardGrid() => new()
    {
        IsReadOnly = true,
        AutoGenerateColumns = false,
        CanUserAddRows = false,
        CanUserSortColumns = true
    };

    private static void ConfigureEnvMetricColumns(DataGrid grid, string firstHeader)
    {
        var right = BuildRightAlignStyle();
        AddColumn(grid, firstHeader, nameof(MacroGroupRow.Name), 150, nameof(MacroGroupRow.Name), null);
        AddColumn(grid, "产品", nameof(MacroGroupRow.ProductsText), 60, nameof(MacroGroupRow.Products), right);
        AddColumn(grid, "有利润", nameof(MacroGroupRow.ProfitableText), 65, nameof(MacroGroupRow.Profitable), right);
        AddColumn(grid, "景气度", nameof(MacroGroupRow.ProsperityText), 75, nameof(MacroGroupRow.Prosperity), right);
        AddColumn(grid, "利润空间/天", nameof(MacroGroupRow.ProfitSpaceText), 105, nameof(MacroGroupRow.ProfitSpace), right);
        AddColumn(grid, "产线需求", nameof(MacroGroupRow.LineDemandText), 80, nameof(MacroGroupRow.LineDemand), right);
        AddColumn(grid, "平均单线利润", nameof(MacroGroupRow.AverageProfitText), 105, nameof(MacroGroupRow.AverageProfit), right);
    }

    private static void ConfigureIndexSampleColumns(DataGrid grid)
    {
        var right = BuildRightAlignStyle();
        AddColumn(grid, "物品", nameof(PriceIndexSampleRow.Name), 170, nameof(PriceIndexSampleRow.Name), null);
        AddColumn(grid, "基础价", nameof(PriceIndexSampleRow.BasePriceText), 90, nameof(PriceIndexSampleRow.BasePrice), right);
        AddColumn(grid, "买单", nameof(PriceIndexSampleRow.BuyText), 95, nameof(PriceIndexSampleRow.Buy), right);
        AddColumn(grid, "卖单", nameof(PriceIndexSampleRow.SellText), 95, nameof(PriceIndexSampleRow.Sell), right);
        AddColumn(grid, "中间价", nameof(PriceIndexSampleRow.MidPriceText), 95, nameof(PriceIndexSampleRow.MidPrice), right);
        AddColumn(grid, "30日日均量", nameof(PriceIndexSampleRow.VolumeText), 110, nameof(PriceIndexSampleRow.Volume), right);
        AddColumn(grid, "权重", nameof(PriceIndexSampleRow.WeightText), 76, nameof(PriceIndexSampleRow.Weight), right);
        AddColumn(grid, "样本指数", nameof(PriceIndexSampleRow.SampleIndexText), 90, nameof(PriceIndexSampleRow.SampleIndex), right);
    }

    private static void AddColumn(
        DataGrid grid,
        string header,
        string bindingPath,
        double width,
        string sortMemberPath,
        Style? elementStyle)
    {
        var col = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(bindingPath),
            Width = width,
            SortMemberPath = sortMemberPath
        };
        if (elementStyle is not null) col.ElementStyle = elementStyle;
        grid.Columns.Add(col);
    }

    private static Style BuildRightAlignStyle()
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        return style;
    }

    // ------------------------------------------------------------------
    // 操作与异步任务
    // ------------------------------------------------------------------

    private void ConfirmAndRefreshSamples()
    {
        var ids = GetAllSampleTypeIds();
        var confirm = MessageBox.Show(
            $"将先按吉他整枢纽同步公开盘口（保持订单与同步头计数一致），再查询 {ids.Length} 个样本的 30 天成交历史，请求可能较多，是否继续？",
            "刷新指数样本",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        _ = RunAnalysisAsync(refreshPrices: false, refreshSamples: true);
    }

    private async Task RunAnalysisAsync(bool refreshPrices, bool refreshSamples)
    {
        if (_isBusy) return;
        SetBusy(true);
        _footerText.Text = "正在计算宏观经济报告…";

        try
        {
            MacroReport? report = null;
            var taskTitle = refreshSamples
                ? "刷新指数样本并计算宏观经济"
                : refreshPrices
                    ? "刷新参考价并计算宏观经济"
                    : "计算宏观经济报告";

            await _host.RunReadAsync(taskTitle, async (progress, ct) =>
            {
                if (refreshPrices)
                {
                    progress.Report(("正在刷新全服参考价…", 10));
                    await Task.Run(() => _services.MarketSync.SyncGlobalPricesAsync(ct), ct);
                }

                if (refreshSamples)
                {
                    var sampleIds = GetAllSampleTypeIds();
                    progress.Report(("正在同步吉他公开盘口…", 10));
                    await Task.Run(() => _services.MarketSync.SyncHubOrdersAsync(MacroRegionId, 6, null, progress, ct), ct);

                    var cache=_services.Db.LoadMarketHistoryFreshness(MacroRegionId);
                    var now=DateTimeOffset.UtcNow;
                    sampleIds=sampleIds.Where(t=>!cache.TryGetValue(t,out var entry) ||
                        !MarketFreshness.CanReuseHistory(entry.Fetched,entry.Expires,now)).ToArray();
                    int done=0;
                    await Parallel.ForEachAsync(sampleIds, new ParallelOptions { MaxDegreeOfParallelism=2, CancellationToken=ct }, async (tid,token) =>
                    {
                        try { await _services.MarketSync.SyncHistoryAsync(MacroRegionId, tid, token); }
                        catch (Exception) when (!token.IsCancellationRequested) { /* 单样本失败仍使用本地历史。 */ }
                        int count=Interlocked.Increment(ref done);
                        progress.Report(($"刷新样本历史 {count}/{sampleIds.Length}（type_id={tid}）…", 35.0 + 45.0 * count / sampleIds.Length));
                    });
                }

                progress.Report(("正在计算采购价格指数与制造市场环境…", 88));
                report = await Task.Run(() => ComputeMacroReport(MacroRegionId), ct);
                progress.Report(("宏观经济报告已更新。", 100));
            }, resourceKey: refreshPrices ? "global-prices" : $"macro:{MacroRegionId}");

            if (report is not null)
            {
                _lastReport = report;
                RenderEnvironment(report.Environment);
                RenderIndices(report.Indices);
                _footerText.Text = "宏观经济报告已更新。";
            }
        }
        catch (OperationCanceledException)
        {
            _footerText.Text = "宏观经济计算已取消。";
        }
        catch (Exception ex)
        {
            var shortMsg = ex.Message.Length > 120 ? ex.Message[..120] : ex.Message;
            _footerText.Text = $"宏观经济计算失败：{shortMsg}";
            MessageBox.Show(ex.Message, "宏观经济计算失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        foreach (var btn in _busyButtons)
            btn.IsEnabled = !busy;
    }

    // ------------------------------------------------------------------
    // 渲染
    // ------------------------------------------------------------------

    private void RenderEnvironment(ManufacturingEnvReport env)
    {
        var m = env.Metrics;
        _prosperityVal.Text = m.Products==0 ? "—" : FormatPct(m.Prosperity);
        _prosperitySub.Text = $"有利润 {m.Profitable} / 计算 {m.Products}";

        _profitSpaceVal.Text = m.Products==0 ? "—" : FormatCompact(m.ProfitSpace) + " ISK/天";
        _profitSpaceSub.Text = "有利润产品合计";

        _lineDemandVal.Text = m.Products==0 ? "—" : $"{m.LineDemand.ToString("F1", CultureInfo.InvariantCulture)} 条";
        _lineDemandSub.Text = "单条产线满产";

        _avgProfitVal.Text = m.Products==0 ? "—" : FormatCompact(m.AverageProfit) + " ISK/天";
        _avgProfitSub.Text = "有利润产品平均";

        _envDataText.Text =
            $"候选 {env.CandidateCount} ｜ 可计算 {env.ComputedCount} ｜ 数据或供给不足 {env.Missing} ｜ 目标利润率 > {(TargetMargin * 100.0).ToString("F0", CultureInfo.InvariantCulture)}%";

        _categoryGrid.ItemsSource = env.ByCategory;
        _techGrid.ItemsSource = env.ByTech;
        _envNotesBox.Text = string.Join(Environment.NewLine, env.Notes);
    }

    private void RenderIndices(PriceIndicesReport indices)
    {
        foreach (var group in indices.Groups)
        {
            if (!_indexCards.TryGetValue(group.Key, out var card)) continue;
            var turnover=group.Samples.Sum(s=>s.Value);
            var covered=group.Samples.Where(s=>s.SampleIndex.HasValue && s.Value>0).ToList();
            card.Value.ToolTip=$"有效样本 {covered.Count}/{group.Samples.Count}，成交额覆盖 {(turnover>0?covered.Sum(s=>s.Value)/turnover:0):P2}。缺基础价或成交额的样本不参与加权。";
            card.Value.Text = group.Index.HasValue
                ? group.Index.Value.ToString("F2", CultureInfo.InvariantCulture)
                : "—";
            card.Sub.Text = group.ChangePct.HasValue
                ? $"上次快照：{group.ChangePct.Value.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture)}%"
                : "上次快照：—";
        }

        _suppressComboEvent = true;
        try
        {
            if (_indexGroupCombo.SelectedItem is not IndexGroupOption)
                _indexGroupCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressComboEvent = false;
        }

        RenderSelectedIndexGroup();
    }

    private void RenderSelectedIndexGroup()
    {
        var key = (_indexGroupCombo.SelectedItem as IndexGroupOption)?.Key;
        var group = _lastReport?.Indices.Groups.FirstOrDefault(g => g.Key == key);
        if (group is null)
        {
            _indexSampleGrid.ItemsSource = null;
            _indexNoteText.Text = "";
            _currentChartSeries = [];
            DrawIndexChart(_currentChartSeries);
            return;
        }

        _indexSampleGrid.ItemsSource = group.Samples;
        var idxText = group.Index.HasValue
            ? group.Index.Value.ToString("F2", CultureInfo.InvariantCulture)
            : "—";
        _indexNoteText.Text = $"指数 {idxText} ｜ 近30日估算日均成交额 {FormatCompact(group.TotalValue)} ｜ 历史 见下方";

        _currentChartSeries = group.HistorySeries.ToList();
        DrawIndexChart(_currentChartSeries);
    }

    private void DrawIndexChart(IReadOnlyList<IndexHistoryPoint> series)
    {
        _indexCanvas.Children.Clear();
        var w = _indexCanvas.ActualWidth > 20 ? _indexCanvas.ActualWidth : 960.0;
        var h = _indexCanvas.ActualHeight > 20 ? _indexCanvas.ActualHeight : 185.0;

        if (series.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "本地没有该指数的 30 天历史成交数据",
                FontSize = 12.5
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            empty.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(empty, Math.Max(8, (w - empty.DesiredSize.Width) / 2.0));
            Canvas.SetTop(empty, Math.Max(8, (h - empty.DesiredSize.Height) / 2.0));
            _indexCanvas.Children.Add(empty);
            return;
        }

        const double left = 62.0;
        const double right = 24.0;
        const double top = 28.0;
        const double bottom = 28.0;

        var minVal = series.Min(p => p.Index);
        var maxVal = series.Max(p => p.Index);
        if (Math.Abs(maxVal - minVal) < 1e-9)
            maxVal = minVal + 1.0;

        var span = maxVal - minVal;
        var low = minVal - span * 0.08;
        var high = maxVal + span * 0.08;
        if (high <= low) high = low + 1.0;

        var plotW = Math.Max(1.0, w - left - right);
        var plotH = Math.Max(1.0, h - top - bottom);

        // 水平参考线与 Y 轴刻度（使用 DynamicResource，深浅主题切换自动变色）
        for (var i = 0; i < 5; i++)
        {
            var y = top + plotH * i / 4.0;
            var val = high - (high - low) * i / 4.0;

            var gridLine = new Line
            {
                X1 = left,
                Y1 = y,
                X2 = w - right,
                Y2 = y,
                StrokeThickness = 1,
                Opacity = 0.35
            };
            gridLine.SetResourceReference(Shape.StrokeProperty, "BorderBrushMain");
            _indexCanvas.Children.Add(gridLine);

            var tick = new TextBlock
            {
                Text = val.ToString("F1", CultureInfo.InvariantCulture),
                FontSize = 10.5
            };
            tick.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            tick.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(tick, Math.Max(2, left - 8 - tick.DesiredSize.Width));
            Canvas.SetTop(tick, y - tick.DesiredSize.Height / 2.0);
            _indexCanvas.Children.Add(tick);
        }

        // 折线
        var points = new PointCollection();
        var denom = Math.Max(1, series.Count - 1);
        for (var i = 0; i < series.Count; i++)
        {
            var x = left + plotW * i / denom;
            var y = top + (high - series[i].Index) / (high - low) * plotH;
            points.Add(new Point(x, y));
        }

        if (points.Count >= 2)
        {
            var line = new Polyline
            {
                Points = points,
                StrokeThickness = 2,
                StrokeLineJoin = PenLineJoin.Round
            };
            line.SetResourceReference(Shape.StrokeProperty, "PositiveBrush");
            _indexCanvas.Children.Add(line);
        }

        // 数据点圆点（<= 40 天）
        if (series.Count <= 40)
        {
            foreach (var pt in points)
            {
                var dot = new Ellipse { Width = 5, Height = 5 };
                dot.SetResourceReference(Shape.FillProperty, "PositiveBrush");
                Canvas.SetLeft(dot, pt.X - 2.5);
                Canvas.SetTop(dot, pt.Y - 2.5);
                _indexCanvas.Children.Add(dot);
            }
        }

        // 居中标题
        var title = new TextBlock
        {
            Text = $"近 {series.Count} 天指数（本地成交历史估算）",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        title.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(title, Math.Max(8, (w - title.DesiredSize.Width) / 2.0));
        Canvas.SetTop(title, 5);
        _indexCanvas.Children.Add(title);

        // 起止日期
        var startLbl = new TextBlock { Text = series[0].Date, FontSize = 10.5 };
        startLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Canvas.SetLeft(startLbl, left);
        Canvas.SetTop(startLbl, h - 20);
        _indexCanvas.Children.Add(startLbl);

        var endLbl = new TextBlock { Text = series[^1].Date, FontSize = 10.5 };
        endLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        endLbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(endLbl, Math.Max(left, w - right - endLbl.DesiredSize.Width));
        Canvas.SetTop(endLbl, h - 20);
        _indexCanvas.Children.Add(endLbl);
    }

    // ------------------------------------------------------------------
    // 宏观经济核心计算（1:1 对齐 app/dealer/macro.py）
    // ------------------------------------------------------------------

    private MacroReport ComputeMacroReport(int regionId)
    {
        using var conn = OpenDbConnection();
        EnsureMacroKvTable(conn);

        var typeColumns = GetTableColumns(conn, "sde_types");
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var indices = ComputePriceIndices(conn, typeColumns, regionId, now);
        var env = ComputeManufacturingEnvironment(conn, typeColumns, regionId, now);
        return new MacroReport(indices, env);
    }

    private PriceIndicesReport ComputePriceIndices(
        SqliteConnection conn,
        HashSet<string> typeColumns,
        int regionId,
        long now)
    {
        var allIds = GetAllSampleTypeIds();
        var prices = LoadGlobalPrices(conn, allIds,now);
        var stats = LoadMarketStats(regionId,allIds,now);
        var avgDailyVol = LoadHistoryAvgDailyVolume(conn, regionId, allIds, now);
        var hasBasePriceCol = typeColumns.Contains("base_price");
        var typeInfo = LoadSampleTypeInfo(conn, allIds, hasBasePriceCol);

        var historyMap = LoadIndexSnapshotHistory(conn,regionId);
        var today = DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var cutoff = DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var groups = new List<PriceIndexGroupReport>();
        foreach (var spec in PriceIndexGroups)
        {
            var samples = new List<PriceIndexSampleRow>();
            var totalValue = 0.0;
            var weighted = 0.0;

            foreach (var tid in spec.Ids)
            {
                typeInfo.TryGetValue(tid, out var info);
                prices.TryGetValue(tid, out var price);
                stats.TryGetValue(tid, out var mstat);

                var buy = mstat.Buy;
                var sell = mstat.Sell;
                var adjusted = price.Adjusted;
                var average = price.Average;

                double mid;
                string priceSource;
                if (buy > 0 && sell > 0) { mid = (buy + sell) / 2.0; priceSource = "盘口中间价"; }
                else if (buy > 0) { mid = buy; priceSource = "买单"; }
                else if (sell > 0) { mid = sell; priceSource = "卖单"; }
                else if (adjusted > 0) { mid = adjusted; priceSource = "调整价"; }
                else if (average > 0) { mid = average; priceSource = "平均价"; }
                else { mid = 0.0; priceSource = "无价格"; }

                var basePrice = ResolveBasePrice(spec, tid, info.BasePrice);
                double? sampleIndex = (mid > 0 && basePrice > 0) ? (mid * 100.0 / basePrice) : null;

                var volumeSource=avgDailyVol.TryGetValue(tid,out var volume) ? "30日记录日均" : "历史缺失或过期";

                var value = (volume > 0 && mid > 0) ? volume * mid : 0.0;
                if (sampleIndex.HasValue)
                {
                    totalValue += value;
                    weighted += value * sampleIndex.Value;
                }

                samples.Add(new PriceIndexSampleRow(
                    tid,
                    string.IsNullOrWhiteSpace(info.Name) ? $"物品 {tid}" : info.Name,
                    basePrice,
                    buy,
                    sell,
                    mid,
                    priceSource,
                    volume,
                    volumeSource,
                    value,
                    sampleIndex,
                    0.0));
            }

            double? groupIndex = totalValue > 0 ? weighted / totalValue : null;
            for (var i = 0; i < samples.Count; i++)
            {
                var s = samples[i];
                var weight = s.SampleIndex.HasValue && totalValue > 0 ? s.Value / totalValue * 100.0 : 0.0;
                samples[i] = s with { Weight = weight };
            }

            if (!historyMap.TryGetValue(spec.Key, out var histList))
                histList = [];

            var previous = GetPreviousSnapshotValue(histList, today);
            double? changePct = (groupIndex.HasValue && previous is > 0)
                ? (groupIndex.Value - previous.Value) / previous.Value * 100.0
                : null;

            var chartSeries = ComputeIndexHistorySeries(conn, spec, typeInfo, regionId, cutoff,today);

            groups.Add(new PriceIndexGroupReport(
                spec.Key,
                spec.Name,
                groupIndex,
                previous,
                changePct,
                totalValue,
                samples,
                chartSeries));

            if (groupIndex.HasValue)
            {
                histList = histList
                    .Where(e => !string.Equals(e.Date, today, StringComparison.Ordinal))
                    .ToList();
                histList.Add(new SnapshotEntry(today, Math.Round(groupIndex.Value, 4)));
                histList.Sort((a, b) => string.CompareOrdinal(a.Date, b.Date));
                if (histList.Count > 180)
                    histList = histList.Skip(histList.Count - 180).ToList();
                historyMap[spec.Key] = histList;
            }
        }

        if(historyMap.Count>0)SaveIndexSnapshotHistory(conn,regionId,historyMap);

        return new PriceIndicesReport(regionId, today, groups);
    }

    private static List<IndexHistoryPoint> ComputeIndexHistorySeries(
        SqliteConnection conn,
        IndexGroupSpec spec,
        Dictionary<int, SampleTypeInfo> typeInfo,
        int regionId,
        string cutoff,string today)
    {
        var byDate = new SortedDictionary<string, Dictionary<int, (double Mid, long Volume)>>(StringComparer.Ordinal);
        if (spec.Ids.Length > 0)
        {
            using var cmd = conn.CreateCommand();
            var placeholders = new List<string>(spec.Ids.Length);
            cmd.Parameters.AddWithValue("$reg", regionId);
            cmd.Parameters.AddWithValue("$cut", cutoff);
            cmd.Parameters.AddWithValue("$today",today);
            for (var i = 0; i < spec.Ids.Length; i++)
            {
                var pName = $"$t{i}";
                placeholders.Add(pName);
                cmd.Parameters.AddWithValue(pName, spec.Ids[i]);
            }

            cmd.CommandText = $"""
                SELECT type_id, date, average, volume
                FROM market_history
                WHERE region_id = $reg
                  AND type_id IN ({string.Join(",", placeholders)})
                  AND date >= $cut AND date < $today
                ORDER BY date ASC;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var tid = r.GetInt32(0);
                var date = r.GetString(1);
                var avg = r.GetDouble(2);
                var vol = r.GetInt64(3);
                if (avg <= 0 || vol <= 0) continue;
                if (!byDate.TryGetValue(date, out var daily))
                {
                    daily = new Dictionary<int, (double, long)>();
                    byDate[date] = daily;
                }
                daily[tid] = (avg, vol);
            }
        }

        var result = new List<IndexHistoryPoint>();
        foreach (var (date, daily) in byDate)
        {
            var totalValue = 0.0;
            var weighted = 0.0;
            var count = 0;

            foreach (var tid in spec.Ids)
            {
                if (!daily.TryGetValue(tid, out var data)) continue;
                typeInfo.TryGetValue(tid, out var info);
                var basePrice = ResolveBasePrice(spec, tid, info.BasePrice);
                if (basePrice <= 0) continue;
                var value = data.Volume * data.Mid;
                totalValue += value;
                weighted += value * (data.Mid * 100.0 / basePrice);
                count++;
            }

            if (totalValue > 0 && count > 0)
                result.Add(new IndexHistoryPoint(date, weighted / totalValue, count));
        }
        return result;
    }

    private ManufacturingEnvReport ComputeManufacturingEnvironment(
        SqliteConnection conn,
        HashSet<string> typeColumns,
        int regionId,long now)
    {
        var custom=_services.ExtendedStore.GetCustomPriceMap();
        var fees=SettingsView.Calculation(_services,_pilot);
        var index=_services.IndustryStore.Index(enabled:fees.IncludeJobCost);
        SystemCostIndex=index.Rate;
        JobTaxRate=(fees.Facility+fees.Alpha)/100;
        SccSurcharge=fees.Scc/100;
        SalesTax=fees.SalesTaxPercent/100;
        BrokerFee=fees.BrokerFeePercent/100;
        var hasMetaGroup = typeColumns.Contains("meta_group_id");
        using var techCheck=conn.CreateCommand();
        techCheck.CommandText="SELECT 1 FROM sde_industry_attributes WHERE tech_level IS NOT NULL LIMIT 1";
        var hasTechLevel = techCheck.ExecuteScalar()!=null;
        var hasBasePrice = typeColumns.Contains("base_price");

        var notes = new List<string>
        {
             $"参数：产品蓝图 ME2/TE4；NPC 空间站无建筑/改装件加成；系统成本指数 {SystemCostIndex:P2}（{index.Label}），设施与 Alpha {JobTaxRate:P2}，SCC {SccSurcharge:P2}；成品销售扣销售税 {SalesTax:0.###%} + 中介费 {BrokerFee:0.###%}；利润率 >5% 记为有利润产品。",
            "利润空间 = Σ(有利润产品 × 日均交易量 × 单件利润)；产线需求 = Σ(日均交易量 / 单条产线日产量)；平均单线日利润 = 有利润产品的平均日利润（单线满产）。",
            "按单流程直接采购组件，不递归拆解。材料按覆盖全部需求的最高卖价预算，成品按卖一挂单，手动价优先。",
            "作业估值只用调整价。缺有效报价、供给、计费依据或成交历史时跳过。无可计算产品时显示 —。"
        };

        if (!hasMetaGroup || !hasTechLevel || !hasBasePrice)
        {
            var missingCols = new List<string>();
            if (!hasMetaGroup) missingCols.Add("meta_group_id（势力物品过滤）");
            if (!hasTechLevel) missingCols.Add("tech_level（科技等级分组暂归入“未知”）");
            if (!hasBasePrice) missingCols.Add("base_price（指数基础价使用官方 SDE 兜底）");
            notes.Add($"提示：当前 dealer.db 的 sde_types 表暂未包含 {string.Join("、", missingCols)}。");
        }

        if (!TableExists(conn, "sde_activity_products") || !TableExists(conn, "sde_activity_materials"))
        {
            return new ManufacturingEnvReport(
                new AggregateMetrics(0, 0, 0, 0, 0, 0),
                [], [], 0, 0, 0,
                ["尚未导入 SDE 蓝图配方数据，请先到「设置」下载并导入 SDE。"]);
        }

        var (candidates, totalCandidates) = LoadCandidateProducts(conn, hasMetaGroup, hasTechLevel, ScanLimit);
        if (candidates.Count == 0)
        {
            return new ManufacturingEnvReport(
                new AggregateMetrics(0, 0, 0, 0, 0, 0),
                [], [], totalCandidates, 0, totalCandidates,
                ["没有可制造的产品候选。请确认已导入 SDE 与市场参考价。"]);
        }

        var blueprintIds = candidates.Select(c => c.BlueprintTypeId).Distinct().ToList();
        var matsByBp = LoadManufacturingMaterials(conn, blueprintIds);
        var materialIds = matsByBp.Values.SelectMany(list => list).Select(m => m.MaterialTypeId);
        var productIds = candidates.Select(c => c.TypeId).ToList();
        var allIds = productIds.Concat(materialIds).Distinct().ToArray();

        var prices = LoadGlobalPrices(conn, allIds,now);
        var asks = _services.Db.LoadCurrentOrders(regionId,false,out _,allIds);
        var rate = SystemCostIndex + SccSurcharge + JobTaxRate;
        var volumeHistory = LoadHistoryAvgDailyVolume(conn, regionId, productIds, now);

        var rows = new List<EnvProductRow>();
        var missing = 0;

        foreach (var cand in candidates)
        {
            if (cand.BlueprintTypeId <= 0 || !matsByBp.TryGetValue(cand.BlueprintTypeId, out var mats) || mats.Count == 0)
            {
                missing++;
                continue;
            }

            var units = cand.ProductQty;
            bool complete=index.Reliable;
            var materialCost = 0.0;
            var eiv = 0.0;

            foreach (var m in mats)
            {
                var qty = IndustryEngine.CalcRequiredMaterial(m.Quantity,1,ProductMe,0,false);
                var adjusted = prices.GetValueOrDefault(m.MaterialTypeId).Adjusted;
                var price = custom.GetValueOrDefault(m.MaterialTypeId);
                if(price<=0)price=AppraisalService.BudgetUnitPrice(asks.GetValueOrDefault(m.MaterialTypeId)??[],qty)??0;
                if(qty<=0 || price<=0 || (rate>0 && adjusted<=0)){complete=false;break;}
                materialCost += price * qty;
                if(rate>0)eiv += adjusted * m.Quantity;
            }

            var jobCost = eiv * rate;
            var totalCost = materialCost + jobCost;
            var unitCost = totalCost / units;

            var unitPrice = custom.GetValueOrDefault(cand.TypeId);
            if(unitPrice<=0)unitPrice=asks.GetValueOrDefault(cand.TypeId)?[0].Price??0;

            if (!complete || !double.IsFinite(unitCost) || !double.IsFinite(unitPrice) ||
                unitCost <= 0 || unitPrice <= 0 || !volumeHistory.TryGetValue(cand.TypeId,out var dailyVol))
            {
                missing++;
                continue;
            }

            var netPrice = unitPrice * (1.0 - SalesTax - BrokerFee);
            var profit = netPrice - unitCost;
            var margin = profit / unitCost;

            var timeSeconds = Math.Max(0.0, cand.TimeSeconds * (1.0 - ProductTe / 100.0));
            var dailyOutput = timeSeconds > 0 ? units * 86400.0 / timeSeconds : 0.0;
            var dailyProfitPerLine = profit * dailyOutput;

            rows.Add(new EnvProductRow(
                cand.CategoryId,
                string.IsNullOrWhiteSpace(cand.CategoryName) ? "未知" : cand.CategoryName,
                cand.TechLevel,
                profit,
                margin,
                dailyVol,
                dailyOutput,
                dailyProfitPerLine));
        }

        var metrics = Aggregate(rows);
        var byCategory = rows
            .GroupBy(r => r.CategoryId)
            .Select(g =>
            {
                var agg = Aggregate(g);
                var name = g.First().CategoryName;
                return new MacroGroupRow(name, agg.Products, agg.Profitable, agg.Prosperity,
                    agg.ProfitSpace, agg.LineDemand, agg.AverageProfit);
            })
            .OrderByDescending(x => x.ProfitSpace)
            .ThenByDescending(x => x.Products)
            .ToList();

        var byTech = rows
            .GroupBy(r => r.TechLevel)
            .Select(g =>
            {
                var agg = Aggregate(g);
                var name = g.Key is > 0 ? $"T{g.Key}" : "未知";
                return new MacroGroupRow(name, agg.Products, agg.Profitable, agg.Prosperity,
                    agg.ProfitSpace, agg.LineDemand, agg.AverageProfit);
            })
            .OrderByDescending(x => x.ProfitSpace)
            .ThenByDescending(x => x.Products)
            .ToList();

        return new ManufacturingEnvReport(metrics, byCategory, byTech, totalCandidates, rows.Count, missing, notes);
    }

    private static AggregateMetrics Aggregate(IEnumerable<EnvProductRow> source)
    {
        var list = source as IList<EnvProductRow> ?? source.ToList();
        var total = list.Count;
        var profitable = list.Where(r => r.Margin > TargetMargin).ToList();
        var profitSpace = profitable.Sum(r => r.Profit * r.DailyVolume);
        var lineDemand = profitable.Where(r => r.DailyOutput > 0).Sum(r => r.DailyVolume / r.DailyOutput);
        var avgProfit = profitable.Count > 0 ? profitable.Average(r => r.DailyProfitPerLine) : 0.0;
        var prosperity = total > 0 ? (double)profitable.Count / total : 0.0;
        return new AggregateMetrics(total, profitable.Count, prosperity, profitSpace, lineDemand, avgProfit);
    }

    private static double ResolveBasePrice(IndexGroupSpec spec, int typeId, double dbBasePrice)
    {
        if (spec.BaseOverride.TryGetValue(typeId, out var ov) && ov > 0)
            return ov;
        if (dbBasePrice > 0)
            return dbBasePrice;
        if (SdeFallbackBasePrices.TryGetValue(typeId, out var fb) && fb > 0)
            return fb;
        return 0.0;
    }

    private static int[] GetAllSampleTypeIds() =>
        PriceIndexGroups.SelectMany(g => g.Ids).Distinct().OrderBy(id => id).ToArray();

    private static double? GetPreviousSnapshotValue(List<SnapshotEntry> history, string today)
    {
        var prior = history
            .Where(e => !string.IsNullOrEmpty(e.Date) && string.CompareOrdinal(e.Date, today) < 0)
            .OrderBy(e => e.Date, StringComparer.Ordinal)
            .LastOrDefault();
        return prior?.Value;
    }

    // ------------------------------------------------------------------
    // SQLite 数据访问（独立只读/写辅助，零修改共享 DealerDb）
    // ------------------------------------------------------------------

    private SqliteConnection OpenDbConnection()
    {
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = _services.Db.DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            DefaultTimeout = 10
        }.ToString();
        var conn = new SqliteConnection(connStr);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=10000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static void EnsureMacroKvTable(SqliteConnection conn)
    {
        if (TableExists(conn, "macro_kv")) return;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS macro_kv (key TEXT PRIMARY KEY, value TEXT NOT NULL);";
        cmd.ExecuteNonQuery();
    }

    private static Dictionary<string, List<SnapshotEntry>> LoadIndexSnapshotHistory(SqliteConnection conn,int regionId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM macro_kv WHERE key = $k LIMIT 1;";
        cmd.Parameters.AddWithValue("$k", IndexHistoryKvKey+"_"+regionId);
        var raw = cmd.ExecuteScalar()?.ToString();
        if (string.IsNullOrWhiteSpace(raw))
            return new Dictionary<string, List<SnapshotEntry>>(StringComparer.Ordinal);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, List<SnapshotEntry>>>(raw, JsonOpts)
                   ?? new Dictionary<string, List<SnapshotEntry>>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, List<SnapshotEntry>>(StringComparer.Ordinal);
        }
    }

    private static void SaveIndexSnapshotHistory(SqliteConnection conn,int regionId, Dictionary<string, List<SnapshotEntry>> map)
    {
        var json = JsonSerializer.Serialize(map);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO macro_kv (key, value) VALUES ($k, $v)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value WHERE value<>excluded.value;
            """;
        cmd.Parameters.AddWithValue("$k", IndexHistoryKvKey+"_"+regionId);
        cmd.Parameters.AddWithValue("$v", json);
        cmd.ExecuteNonQuery();
    }

    private static HashSet<string> GetTableColumns(SqliteConnection conn, string tableName)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            set.Add(r.GetString(1));
        return set;
    }

    private static bool TableExists(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n LIMIT 1;";
        cmd.Parameters.AddWithValue("$n", tableName);
        return cmd.ExecuteScalar() is not null;
    }

    private static (List<CandidateProduct> Candidates, int TotalCount) LoadCandidateProducts(
        SqliteConnection conn,
        bool hasMetaGroup,
        bool hasTechLevel,
        int limit)
    {
        var metaClause = hasMetaGroup ? " AND COALESCE(t.meta_group_id, 0) != 4" : "";
        var techSelect = hasTechLevel ? "COALESCE((SELECT tech_level FROM sde_industry_attributes a WHERE a.type_id=t.type_id), 0)" : "0";

        var fromWhere = $"""
            FROM sde_types t
            JOIN sde_groups g ON g.group_id = t.group_id
            JOIN sde_activity_products b ON b.product_type_id = t.type_id
            JOIN sde_blueprint_activities a
                   ON a.blueprint_type_id = b.blueprint_type_id AND a.activity = 'manufacturing'
            LEFT JOIN sde_categories c ON c.category_id = g.category_id
            WHERE b.activity = 'manufacturing' AND EXISTS (SELECT 1 FROM sde_types bp WHERE bp.type_id=b.blueprint_type_id AND bp.published=1)
              AND a.time_seconds>0 AND b.quantity>0 AND COALESCE(b.probability,1)=1
              AND NOT EXISTS (SELECT 1 FROM sde_activity_products other WHERE other.blueprint_type_id=b.blueprint_type_id
                              AND other.activity=b.activity AND other.product_type_id<>b.product_type_id)
              AND EXISTS (SELECT 1 FROM sde_activity_materials m WHERE m.blueprint_type_id=b.blueprint_type_id AND m.activity=b.activity)
              AND t.published = 1
              AND t.market_group_id IS NOT NULL
              AND COALESCE(g.category_id, 0) NOT IN (9, 16){metaClause}
            """;

        int total;
        using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = $"SELECT COUNT(DISTINCT t.type_id) {fromWhere};";
            total = Convert.ToInt32(countCmd.ExecuteScalar() ?? 0);
        }

        var unique = new List<CandidateProduct>();
        var seen = new HashSet<int>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT DISTINCT t.type_id,
                       COALESCE(g.category_id, 0) AS category_id,
                       COALESCE(NULLIF(c.name_zh, ''), NULLIF(c.name_en, ''), '未知') AS category_name,
                       {techSelect} AS tech_level,
                       b.blueprint_type_id,
                       b.quantity, a.time_seconds
                {fromWhere}
                ORDER BY t.type_id,b.blueprint_type_id
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$lim", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var tid = r.GetInt32(0);
                if (!seen.Add(tid)) continue;
                unique.Add(new CandidateProduct(
                    tid,
                    r.GetInt32(1),
                    r.GetString(2),
                    r.GetInt32(3),
                    r.GetInt32(4),
                    r.GetInt32(5),
                    r.GetInt32(6)));
            }
        }
        return (unique, total);
    }

    private static Dictionary<int, List<MaterialQty>> LoadManufacturingMaterials(
        SqliteConnection conn,
        IReadOnlyList<int> blueprintIds)
    {
        var map = new Dictionary<int, List<MaterialQty>>();
        foreach (var chunk in blueprintIds.Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var ph = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                ph[i] = $"$b{i}";
                cmd.Parameters.AddWithValue(ph[i], chunk[i]);
            }
            cmd.CommandText = $"""
                SELECT blueprint_type_id, material_type_id, quantity
                FROM sde_activity_materials
                WHERE activity = 'manufacturing' AND blueprint_type_id IN ({string.Join(",", ph)});
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var bp = r.GetInt32(0);
                if (!map.TryGetValue(bp, out var list))
                {
                    list = [];
                    map[bp] = list;
                }
                list.Add(new MaterialQty(r.GetInt32(1), r.GetInt64(2)));
            }
        }
        return map;
    }

    private static Dictionary<int, SampleTypeInfo> LoadSampleTypeInfo(
        SqliteConnection conn,
        IReadOnlyList<int> typeIds,
        bool hasBasePriceCol)
    {
        var map = new Dictionary<int, SampleTypeInfo>();
        if (typeIds.Count == 0) return map;

        var baseExpr = hasBasePriceCol ? "COALESCE(base_price, 0)" : "0";
        using var cmd = conn.CreateCommand();
        var ph = new string[typeIds.Count];
        for (var i = 0; i < typeIds.Count; i++)
        {
            ph[i] = $"$t{i}";
            cmd.Parameters.AddWithValue(ph[i], typeIds[i]);
        }
        cmd.CommandText = $"""
            SELECT type_id,
                   COALESCE(NULLIF(name_zh, ''), NULLIF(name_en, ''), '物品 ' || type_id),
                   {baseExpr}
            FROM sde_types
            WHERE type_id IN ({string.Join(",", ph)});
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            map[r.GetInt32(0)] = new SampleTypeInfo(r.GetString(1), r.GetDouble(2));
        return map;
    }

    private static Dictionary<int, GlobalPrice> LoadGlobalPrices(
        SqliteConnection conn,
        IReadOnlyList<int> typeIds,long now)
    {
        var map = new Dictionary<int, GlobalPrice>();
        foreach (var chunk in typeIds.Chunk(700))
        {
            using var cmd = conn.CreateCommand();
            var ph = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                ph[i] = $"$p{i}";
                cmd.Parameters.AddWithValue(ph[i], chunk[i]);
            }
            cmd.CommandText = $"""
                SELECT type_id, COALESCE(adjusted_price, 0), COALESCE(average_price, 0),updated_at
                FROM market_prices
                WHERE type_id IN ({string.Join(",", ph)});
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if(MarketFreshness.Daily(r.GetInt64(3),now)==QuoteState.Current)map[r.GetInt32(0)] = new GlobalPrice(r.GetDouble(1), r.GetDouble(2));
        }
        return map;
    }

    private Dictionary<int,MarketStat> LoadMarketStats(int regionId,IReadOnlyList<int> types,long now)
    {
        var map=new Dictionary<int,MarketStat>();
        foreach(var (id,hubs) in _services.Db.LoadHubQuotes(types,[regionId]))
        {
            var q=hubs[regionId];
            if(MarketFreshness.Hub(regionId,q.Stamp,now)==QuoteState.Current)
                map[id]=new(q.Buy,q.Sell);
        }
        return map;
    }

    private static Dictionary<int, double> LoadHistoryAvgDailyVolume(
        SqliteConnection conn,
        int regionId,
        IReadOnlyList<int> typeIds,
        long now)
    {
        var map = new Dictionary<int, double>();
        var day=DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime;
        var today=day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        var cutoff = day.AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var chunk in typeIds.Chunk(700))
        {
            using var cmd = conn.CreateCommand();
            cmd.Parameters.AddWithValue("$reg", regionId);
            cmd.Parameters.AddWithValue("$cut", cutoff);
            cmd.Parameters.AddWithValue("$today",today);
            var ph = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                ph[i] = $"$h{i}";
                cmd.Parameters.AddWithValue(ph[i], chunk[i]);
            }
            cmd.CommandText = $"""
                SELECT type_id, COUNT(*) AS cnt, SUM(volume) AS total_vol,fetched,expires
                FROM market_history JOIN market_history_sync USING(region_id,type_id)
                WHERE region_id = $reg
                  AND type_id IN ({string.Join(",", ph)})
                  AND date >= $cut AND date < $today
                GROUP BY type_id;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if(!MarketFreshness.CanReuseHistory(r.GetInt64(3),r.GetInt64(4),DateTimeOffset.FromUnixTimeSeconds(now)))continue;
                var cnt = Math.Max(1, r.GetInt32(1));
                var totalVol = r.IsDBNull(2) ? 0.0 : r.GetDouble(2);
                map[r.GetInt32(0)] = totalVol / cnt;
            }
        }
        return map;
    }

    // ------------------------------------------------------------------
    // 格式化工具（1:1 对齐 app/utils.py）
    // ------------------------------------------------------------------

    private static string FormatCompact(double value)
    {
        if (!double.IsFinite(value)) return "—";
        var sign = value < 0 ? "-" : "";
        var abs = Math.Abs(value);
        return $"{sign}{abs.ToString("N2", CultureInfo.InvariantCulture)}";
    }

    private static string FormatIsk(double value, int digits = 2) =>
        double.IsFinite(value)
            ? value.ToString($"N{digits}", CultureInfo.InvariantCulture)
            : "—";

    private static string FormatPct(double value, int digits = 2) =>
        double.IsFinite(value)
            ? $"{(value * 100.0).ToString($"F{digits}", CultureInfo.InvariantCulture)}%"
            : "—";

    // ------------------------------------------------------------------
    // 内部数据模型
    // ------------------------------------------------------------------

    private sealed record IndexGroupOption(string Key, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record IndexGroupSpec(
        string Key,
        string Name,
        int[] Ids,
        Dictionary<int, double> BaseOverride);

    private readonly record struct SampleTypeInfo(string Name, double BasePrice);
    private readonly record struct GlobalPrice(double Adjusted, double Average);
    private readonly record struct MarketStat(double Buy, double Sell);
    private readonly record struct MaterialQty(int MaterialTypeId, long Quantity);

    private sealed record CandidateProduct(
        int TypeId,
        int CategoryId,
        string CategoryName,
        int TechLevel,
        int BlueprintTypeId,
        int ProductQty,
        int TimeSeconds);

    private sealed record EnvProductRow(
        int CategoryId,
        string CategoryName,
        int TechLevel,
        double Profit,
        double Margin,
        double DailyVolume,
        double DailyOutput,
        double DailyProfitPerLine);

    private sealed record AggregateMetrics(
        int Products,
        int Profitable,
        double Prosperity,
        double ProfitSpace,
        double LineDemand,
        double AverageProfit);

    private sealed record MacroGroupRow(
        string Name,
        int Products,
        int Profitable,
        double Prosperity,
        double ProfitSpace,
        double LineDemand,
        double AverageProfit)
    {
        public string ProductsText => Products.ToString(CultureInfo.InvariantCulture);
        public string ProfitableText => Profitable.ToString(CultureInfo.InvariantCulture);
        public string ProsperityText => FormatPct(Prosperity);
        public string ProfitSpaceText => FormatCompact(ProfitSpace);
        public string LineDemandText => LineDemand.ToString("F1", CultureInfo.InvariantCulture);
        public string AverageProfitText => FormatCompact(AverageProfit);
    }

    private sealed record ManufacturingEnvReport(
        AggregateMetrics Metrics,
        List<MacroGroupRow> ByCategory,
        List<MacroGroupRow> ByTech,
        int CandidateCount,
        int ComputedCount,
        int Missing,
        List<string> Notes);

    private sealed record PriceIndexSampleRow(
        int TypeId,
        string Name,
        double BasePrice,
        double Buy,
        double Sell,
        double MidPrice,
        string PriceSource,
        double Volume,
        string VolumeSource,
        double Value,
        double? SampleIndex,
        double Weight)
    {
        public string BasePriceText => FormatIsk(BasePrice);
        public string BuyText => FormatIsk(Buy);
        public string SellText => FormatIsk(Sell);
        public string MidPriceText => FormatIsk(MidPrice);
        public string VolumeText => VolumeSource=="历史缺失或过期" ? "—" : FormatCompact(Volume);
        public string WeightText => $"{Weight.ToString("F2", CultureInfo.InvariantCulture)}%";
        public string SampleIndexText => SampleIndex.HasValue
            ? SampleIndex.Value.ToString("F2", CultureInfo.InvariantCulture)
            : "—";
    }

    private sealed record IndexHistoryPoint(string Date, double Index, int Samples);

    private sealed record PriceIndexGroupReport(
        string Key,
        string Name,
        double? Index,
        double? Previous,
        double? ChangePct,
        double TotalValue,
        List<PriceIndexSampleRow> Samples,
        List<IndexHistoryPoint> HistorySeries);

    private sealed record PriceIndicesReport(
        int RegionId,
        string Date,
        List<PriceIndexGroupReport> Groups);

    private sealed record MacroReport(
        PriceIndicesReport Indices,
        ManufacturingEnvReport Environment);

    private sealed record SnapshotEntry(
        [property: JsonPropertyName("date")] string Date,
        [property: JsonPropertyName("value")] double Value);
}
