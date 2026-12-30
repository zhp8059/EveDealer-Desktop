using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using EveDealer.Core.Configuration;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 1:1 复刻老版 desktop/dealer_ui/product_analysis.py：
/// 顶部「模式与市场」三行控件 + 5 模式动态列结果表 + 底部内嵌「商品详情」文本框与「查询 30 天历史」按钮（不跳转新页）。
/// </summary>
public sealed class ProductAnalysisView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    private readonly ComboBox _modeCombo = new() { Width = 78 };
    private readonly ComboBox _srcRegionCombo = new() { Width = 175 };
    private readonly ComboBox _dstRegionCombo = new() { Width = 175 };
    private readonly TextBox _taxBox = new() { Width = 52, Text = "7.5" };
    private readonly TextBox _brokerBox = new() { Width = 52, Text = "3" };
    private readonly TextBox _meBox = new() { Width = 42, Text = "0" };
    private readonly TextBox _teBox = new() { Width = 42, Text = "0" };
    private readonly ComboBox _yieldCombo = new() { Width = 68 };

    private readonly TextBox _searchBox = new() { Width = 150 };
    private readonly ComboBox _categoryCombo = new() { Width = 135 };
    private readonly TextBox _minVolBox = new() { Width = 62 };
    private readonly TextBox _minPriceBox = new() { Width = 62 };
    private readonly TextBox _maxPriceBox = new() { Width = 62 };
    private readonly TextBox _limitBox = new() { Width = 52, Text = "300" };
    private readonly CheckBox _onlyDataCheck = new() { Content = "只显示有数据", IsChecked = true, Margin = new Thickness(8, 0, 0, 0) };
    private readonly CheckBox _excludeBpCheck = new() { Content = "排除蓝图/技能", IsChecked = true, Margin = new Thickness(8, 0, 0, 0) };

    private readonly TextBlock _hintText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), Opacity = 0.75 };
    private readonly DataGrid _grid = new();
    private readonly TextBox _detailText = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Height = 130,
        FontFamily = new System.Windows.Media.FontFamily("Consolas, Microsoft YaHei UI")
    };
    private readonly TextBlock _footerText = new() { Margin = new Thickness(0, 4, 0, 0), Opacity = 0.85, Text = "商品分析：就绪" };
    private int _calcVersion;

    private sealed record ModeOption(AnalysisMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    internal void RefreshFees()=>SettingsView.SetFees(_services,_host,_taxBox,_brokerBox,false);

    public ProductAnalysisView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        SettingsView.SetFees(services,host,_taxBox,_brokerBox);
        Loaded+=(_,_)=>RefreshFees();

        _modeCombo.Items.Add(new ModeOption(AnalysisMode.Price, "价格"));
        _modeCombo.Items.Add(new ModeOption(AnalysisMode.Trade, "倒卖"));
        _modeCombo.Items.Add(new ModeOption(AnalysisMode.Haul, "跑商"));
        _modeCombo.Items.Add(new ModeOption(AnalysisMode.Manufacture, "制造"));
        _modeCombo.Items.Add(new ModeOption(AnalysisMode.Reprocess, "再生"));
        _modeCombo.SelectedIndex = 0;
        _modeCombo.SelectionChanged += (_, _) => { RebuildColumns(); _ = CalculateAsync(); };

        var hubs = AppConfig.Hubs.Values.ToList();
        foreach (var h in hubs)
        {
            _srcRegionCombo.Items.Add(h);
            _dstRegionCombo.Items.Add(h);
        }
        _srcRegionCombo.SelectedIndex = 0;
        _dstRegionCombo.SelectedIndex = hubs.Count > 1 ? 1 : 0;
        _srcRegionCombo.SelectionChanged+=(_,_)=>_ = CalculateAsync();
        _dstRegionCombo.SelectionChanged+=(_,_)=>_ = CalculateAsync();

        _yieldCombo.Items.Add("卖单");
        _yieldCombo.Items.Add("买单");
        _yieldCombo.Items.Add("平均价");
        _yieldCombo.Items.Add("调整价");
        _yieldCombo.SelectedIndex = 0;

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶部「模式与市场」GroupBox（严格 3 行）
        var topBox = new Expander { Header = "模式与市场", Margin = new Thickness(0, 0, 0, 6) };
        var topStack = new StackPanel();

        var r1 = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        r1.Children.Add(Lbl("模式 ")); r1.Children.Add(_modeCombo);
        r1.Children.Add(Lbl("  星域 ")); r1.Children.Add(_srcRegionCombo);
        r1.Children.Add(Lbl("  目标星域 ")); r1.Children.Add(_dstRegionCombo);
        r1.Children.Add(Lbl("  销售税 % ")); r1.Children.Add(_taxBox);
        r1.Children.Add(Lbl("  中介费 % ")); r1.Children.Add(_brokerBox);
        r1.Children.Add(Lbl("  ME ")); r1.Children.Add(_meBox);
        r1.Children.Add(Lbl("  TE ")); r1.Children.Add(_teBox);
        r1.Children.Add(Lbl("  材料价源 ")); r1.Children.Add(_yieldCombo);
        BusinessWorkspace.PairFields(r1);
        topStack.Children.Add(r1);

        var r2 = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        r2.Children.Add(Lbl("搜索物品 ")); r2.Children.Add(_searchBox);
        r2.Children.Add(Lbl("  分类 ")); r2.Children.Add(_categoryCombo);
        r2.Children.Add(Lbl("  最低量 ")); r2.Children.Add(_minVolBox);
        r2.Children.Add(Lbl("  最低价 ")); r2.Children.Add(_minPriceBox);
        r2.Children.Add(Lbl("  最高价 ")); r2.Children.Add(_maxPriceBox);
        r2.Children.Add(Lbl("  上限 ")); r2.Children.Add(_limitBox);
        r2.Children.Add(_onlyDataCheck);
        r2.Children.Add(_excludeBpCheck);
        BusinessWorkspace.BindSearch(this, _searchBox);
        _searchBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) _ = CalculateAsync(); };
        BusinessWorkspace.PairFields(r2);
        topStack.Children.Add(r2);

        var r3 = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        var btnCalc = new Button { Content = "全部计算", Margin = new Thickness(0, 0, 6, 0) };
        btnCalc.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        btnCalc.Click += (_, _) => _ = CalculateAsync();
        r3.Children.Add(btnCalc);

        var btnRefreshBook = new Button { Content = "刷新盘口并计算", Margin = new Thickness(0, 0, 6, 0) };
        btnRefreshBook.Click += async (_, _) => await RefreshBookAndCalculateAsync();
        r3.Children.Add(btnRefreshBook);

        var btnRefreshRef = new Button { Content = "刷新参考价并计算", Margin = new Thickness(0, 0, 6, 0) };
        btnRefreshRef.Click += async (_, _) => await RefreshRefAndCalculateAsync();
        r3.Children.Add(btnRefreshRef);

        var btnClear = new Button { Content = "清除", Margin = new Thickness(0, 0, 6, 0) };
        btnClear.Click += (_, _) =>
        {
            _searchBox.Clear();
            _minVolBox.Clear();
            _minPriceBox.Clear();
            _maxPriceBox.Clear();
            _categoryCombo.SelectedIndex = 0;
            _ = CalculateAsync();
        };
        r3.Children.Add(btnClear);
        _hintText.Text = "本地价格与盘口：即点即算";
        r3.Children.Add(_hintText);
        BusinessWorkspace.PairFields(r3);
        topStack.Children.Add(r3);

        topBox.Content = topStack;
        Grid.SetRow(topBox, 0);
        layout.Children.Add(topBox);

        // 中间结果表格（选中行更新下方「商品详情」，不跳转新页）
        _grid.SelectionChanged += (_, _) => ShowSelectedDetail();
        Grid.SetRow(_grid, 1);
        layout.Children.Add(_grid);

        // 底部内嵌「商品详情」+「查询 30 天历史」（严格对齐 product_analysis.py L205-214）
        var detailBox = new Expander { IsExpanded = false, Header = "商品详情", Margin = new Thickness(0, 6, 0, 0) };
        var detailDock = new DockPanel { LastChildFill = true };
        var btnHistory = new Button { Content = "查询 30 天历史", VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 0, 0) };
        btnHistory.Click += async (_, _) => await Query30DayHistoryAsync();
        DockPanel.SetDock(btnHistory, Dock.Right);
        detailDock.Children.Add(btnHistory);
        detailDock.Children.Add(_detailText);
        detailBox.Content = detailDock;
        _grid.MouseDoubleClick += (_, _) => { if (_grid.SelectedItem != null) detailBox.IsExpanded = true; };
        BusinessWorkspace.AlternatePanels(layout, topBox, detailBox);
        Grid.SetRow(detailBox, 2);
        layout.Children.Add(detailBox);

        Grid.SetRow(_footerText, 3);
        layout.Children.Add(_footerText);

        Content = layout;
        _detailText.Text = "选择模式与过滤器后点击“全部计算”。";
        RebuildColumns();
    }

    public void RefreshCategories()
    {
        var prev = (_categoryCombo.SelectedItem as CategoryOption)?.CategoryId;
        _categoryCombo.Items.Clear();
        var options = _services.ProductAnalysis.GetCategoryOptions();
        foreach (var opt in options) _categoryCombo.Items.Add(opt);
        _categoryCombo.SelectedItem = options.FirstOrDefault(o => o.CategoryId == prev) ?? options.FirstOrDefault();
    }

    private ProductAnalysisQuery BuildQuery()
    {
        var mode = (_modeCombo.SelectedItem as ModeOption)?.Mode ?? AnalysisMode.Price;
        var src = (_srcRegionCombo.SelectedItem as HubInfo)?.RegionId ?? 10000002;
        var dst = (_dstRegionCombo.SelectedItem as HubInfo)?.RegionId ?? 10000043;
        var cat = (_categoryCombo.SelectedItem as CategoryOption)?.CategoryId;

        var fees=SettingsView.Calculation(_services,_host.ActiveCharacterId);
        bool withIndex=fees.IncludeJobCost && mode==AnalysisMode.Manufacture;
        var index=_services.IndustryStore.Index(enabled:withIndex);
        return new ProductAnalysisQuery
        {
            Mode = mode,
            SourceRegionId = src,
            TargetRegionId = dst,
            SalesTaxPercent = ParseDouble(_taxBox.Text, double.NaN),
            BrokerFeePercent = ParseDouble(_brokerBox.Text, double.NaN),
            InstallationPercent=index.Rate*100+fees.Scc+fees.Facility+fees.Alpha,
            IndexSource=index.Label, IndexReliable=index.Reliable,
            Me = int.TryParse(_meBox.Text,out var me)?me:-1,
            Te = int.TryParse(_teBox.Text,out var te)?te:-1,
            Refining = mode == AnalysisMode.Reprocess ? AppraisalView.SavedRates(_services.Config) : null,
            MaterialPriceMode = _yieldCombo.SelectedIndex switch
            {
                1 => "buy",
                2 => "average",
                3 => "adjusted",
                _ => "sell"
            },
            Search = _searchBox.Text,
            CategoryId = cat,
            MinVolume = ParseDouble(_minVolBox.Text, 0),
            MinPrice = ParseDouble(_minPriceBox.Text, 0),
            MaxPrice = ParseDouble(_maxPriceBox.Text, 0),
            Limit = (int)ParseDouble(_limitBox.Text, 300),
            OnlyWithData = _onlyDataCheck.IsChecked == true,
            ExcludeBlueprintsAndSkills = _excludeBpCheck.IsChecked == true
        };
    }

    public void Calculate()
    {
        var version = ++_calcVersion;
        var result = _services.ProductAnalysis.Analyze(BuildQuery());
        if (version != _calcVersion) return;
        ApplyResult(result);
    }

    public async Task CalculateAsync()
    {
        var version = ++_calcVersion;
        var query = BuildQuery();
        _grid.ItemsSource=null;
        _detailText.Text="";
        _footerText.Text = "商品分析：正在计算...";
        try
        {
            var result = await Task.Run(() => _services.ProductAnalysis.Analyze(query));
            if (version != _calcVersion) return;
            ApplyResult(result);
        }
        catch (Exception ex)
        {
            if (version != _calcVersion) return;
            _grid.ItemsSource=null;
            _detailText.Text="";
            _footerText.Text = $"商品分析失败：{ex.Message}";
        }
    }

    private void ApplyResult(ProductAnalysisResult result)
    {
        _grid.ItemsSource = result.Rows;
        _footerText.Text = result.StatusText;

        if (result.Rows.Count > 0)
        {
            _grid.SelectedIndex = 0;
            ShowSelectedDetail();
        }
        else
        {
            _detailText.Text = "没有匹配结果。请检查是否已到「设置」导入 SDE、刷新参考价或同步星域盘口。";
        }
    }

    private void ShowSelectedDetail()
    {
        if (_grid.SelectedItem is not ProductAnalysisRow row) return;
        var srcName = (_srcRegionCombo.SelectedItem as HubInfo)?.Name ?? "";
        var sb = new StringBuilder();
        sb.AppendLine($"物品：{row.Name}（Type ID: {row.TypeId}）  |  分类：{row.CategoryName}");
        var haul=(_modeCombo.SelectedItem as ModeOption)?.Mode==AnalysisMode.Haul;
        sb.AppendLine(haul ? $"路线：{srcName} → {(_dstRegionCombo.SelectedItem as HubInfo)?.Name} · 成交历史取目的星域" : $"星域：{srcName}");
        sb.AppendLine($"卖单：{row.SellText}   买单：{row.BuyText}   调整价：{row.AdjustedText}   平均价：{row.AverageText}   价差：{row.SpreadText}");
        sb.AppendLine($"交易量：{row.VolumeText}   活跃成交天数：{row.ActiveDaysText}");
        if (!string.IsNullOrEmpty(row.Method))
        {
            if(row.MatchedQuantity.HasValue)
                sb.AppendLine($"双边撮合 {row.MatchedQuantity:N0} 件，运前净利 {row.MatchedProfit:N2} ISK。运费、滑点及货舱限制请在跨星域交易页核算。");
            sb.AppendLine($"模式明细：{row.Method}  |  源价：{row.SourcePriceText}  目标价：{row.DestPriceText}  每件利润：{row.ProfitText} ({row.MarginText})  理想日利润：{row.IdealDailyProfitText}");
        }
        _detailText.Text = sb.ToString().TrimEnd();
    }

    private async Task Query30DayHistoryAsync()
    {
        if (_grid.SelectedItem is not ProductAnalysisRow row)
        {
            MessageBox.Show("请先在表格中选中一个商品。", "提示");
            return;
        }
        var region=(_modeCombo.SelectedItem as ModeOption)?.Mode==AnalysisMode.Haul ? _dstRegionCombo : _srcRegionCombo;
        if (region.SelectedItem is not HubInfo hub) return;

        await _host.RunReadAsync($"查询 30 天历史：{row.Name}", async (p, ct) =>
        {
            p.Report(($"正在从 ESI 拉取 {hub.ShortName} 历史成交...", 35));
            var rows = await Task.Run(() => _services.MarketSync.SyncHistoryAsync(hub.RegionId, row.TypeId, ct), ct);
            p.Report(($"历史拉取完成：{rows.Count} 天", 100));

            if (!ReferenceEquals(_grid.SelectedItem, row) || !ReferenceEquals(region.SelectedItem, hub)) return;
            var summaries = TradeEngine.SummarizeHistory(rows);
            var sb = new StringBuilder(_detailText.Text);
            sb.AppendLine();
            sb.AppendLine($"--- {hub.ShortName} 成交历史（共 {rows.Count} 天）---");
            foreach (var s in summaries)
                sb.AppendLine($"近 {s.Days,2} 天（记录 {s.RecordedDays} 天）：总量 {ProductAnalysisService.FormatCompact(s.TotalVolume)}  日均 {ProductAnalysisService.FormatCompact(s.DailyAverageVolume)}  加权均价 {ProductAnalysisService.FormatCompact(s.WeightedAveragePrice)} ISK");

            foreach (var day in rows.OrderByDescending(r => r.Date).Take(5))
                sb.AppendLine($"  {day.Date}  均价 {day.Average:N2}  最高 {day.Highest:N2}  最低 {day.Lowest:N2}  量 {day.Volume:N0}");

            _detailText.Text = sb.ToString();
        }, resourceKey: $"history:{hub.RegionId}:{row.TypeId}");
    }

    private void RebuildColumns()
    {
        var mode = (_modeCombo.SelectedItem as ModeOption)?.Mode ?? AnalysisMode.Price;
        _grid.Columns.Clear();

        switch (mode)
        {
            case AnalysisMode.Price:
                AddCol("物品", nameof(ProductAnalysisRow.Name), 210);
                AddCol("分类", nameof(ProductAnalysisRow.CategoryName), 90);
                AddCol("卖单", nameof(ProductAnalysisRow.SellText), 95, nameof(ProductAnalysisRow.Sell));
                AddCol("买单", nameof(ProductAnalysisRow.BuyText), 95, nameof(ProductAnalysisRow.Buy));
                AddCol("调整价", nameof(ProductAnalysisRow.AdjustedText), 95, nameof(ProductAnalysisRow.Adjusted));
                AddCol("平均价", nameof(ProductAnalysisRow.AverageText), 95, nameof(ProductAnalysisRow.Average));
                AddCol("价差%", nameof(ProductAnalysisRow.SpreadText), 80, nameof(ProductAnalysisRow.SpreadPercent));
                AddCol("交易量", nameof(ProductAnalysisRow.VolumeText), 95, nameof(ProductAnalysisRow.Volume));
                AddCol("成交天数", nameof(ProductAnalysisRow.ActiveDaysText), 80, nameof(ProductAnalysisRow.ActiveDays));
                break;

            case AnalysisMode.Trade:
                AddCol("物品", nameof(ProductAnalysisRow.Name), 210);
                AddCol("买单", nameof(ProductAnalysisRow.BuyText), 95, nameof(ProductAnalysisRow.Buy));
                AddCol("卖单", nameof(ProductAnalysisRow.SellText), 95, nameof(ProductAnalysisRow.Sell));
                AddCol("每件利润", nameof(ProductAnalysisRow.ProfitText), 100, nameof(ProductAnalysisRow.Profit));
                AddCol("利润率", nameof(ProductAnalysisRow.MarginText), 85, nameof(ProductAnalysisRow.MarginPercent));
                AddCol("交易量", nameof(ProductAnalysisRow.VolumeText), 95, nameof(ProductAnalysisRow.Volume));
                AddCol("理想日利润", nameof(ProductAnalysisRow.IdealDailyProfitText), 115, nameof(ProductAnalysisRow.IdealDailyProfit));
                break;

            case AnalysisMode.Haul:
                AddCol("物品", nameof(ProductAnalysisRow.Name), 200);
                AddCol("方式", nameof(ProductAnalysisRow.Method), 125);
                AddCol("撮合件数", nameof(ProductAnalysisRow.MatchedQuantity), 85, nameof(ProductAnalysisRow.MatchedQuantity));
                AddCol("撮合净利（运前）", nameof(ProductAnalysisRow.MatchedProfit), 135, nameof(ProductAnalysisRow.MatchedProfit));
                AddCol("源价", nameof(ProductAnalysisRow.SourcePriceText), 95, nameof(ProductAnalysisRow.SourcePrice));
                AddCol("目标价", nameof(ProductAnalysisRow.DestPriceText), 95, nameof(ProductAnalysisRow.DestPrice));
                AddCol("每件利润", nameof(ProductAnalysisRow.ProfitText), 100, nameof(ProductAnalysisRow.Profit));
                AddCol("利润率", nameof(ProductAnalysisRow.MarginText), 85, nameof(ProductAnalysisRow.MarginPercent));
                AddCol("交易量", nameof(ProductAnalysisRow.VolumeText), 95, nameof(ProductAnalysisRow.Volume));
                AddCol("理想日利润", nameof(ProductAnalysisRow.IdealDailyProfitText), 115, nameof(ProductAnalysisRow.IdealDailyProfit));
                break;

            case AnalysisMode.Manufacture:
                AddCol("物品", nameof(ProductAnalysisRow.Name), 210);
                AddCol("制造成本", nameof(ProductAnalysisRow.UnitCostText), 100, nameof(ProductAnalysisRow.UnitCost));
                AddCol("成品价", nameof(ProductAnalysisRow.UnitPriceText), 100, nameof(ProductAnalysisRow.UnitPrice));
                AddCol("每件利润", nameof(ProductAnalysisRow.ProfitText), 100, nameof(ProductAnalysisRow.Profit));
                AddCol("利润率", nameof(ProductAnalysisRow.MarginText), 85, nameof(ProductAnalysisRow.MarginPercent));
                AddCol("制造时间", nameof(ProductAnalysisRow.TimeText), 90);
                AddCol("交易量", nameof(ProductAnalysisRow.VolumeText), 95, nameof(ProductAnalysisRow.Volume));
                AddCol("日销量上限利润", nameof(ProductAnalysisRow.IdealDailyProfitText), 120, nameof(ProductAnalysisRow.IdealDailyProfit));
                break;

            case AnalysisMode.Reprocess:
                AddCol("物品", nameof(ProductAnalysisRow.Name), 200);
                AddCol("化矿毛值", nameof(ProductAnalysisRow.ReprocessValueText), 95, nameof(ProductAnalysisRow.ReprocessValue));
                AddCol("化矿净值", nameof(ProductAnalysisRow.ReprocessNetValueText), 95, nameof(ProductAnalysisRow.ReprocessNetValue));
                AddCol("直买利润", nameof(ProductAnalysisRow.DirectProfitText), 95, nameof(ProductAnalysisRow.DirectProfit));
                AddCol("收购利润", nameof(ProductAnalysisRow.BuyOrderProfitText), 95, nameof(ProductAnalysisRow.BuyOrderProfit));
                AddCol("收购利润率", nameof(ProductAnalysisRow.BuyOrderMarginText), 90, nameof(ProductAnalysisRow.BuyOrderMarginPercent));
                AddCol("交易量", nameof(ProductAnalysisRow.VolumeText), 95, nameof(ProductAnalysisRow.Volume));
                AddCol("收购理想利润", nameof(ProductAnalysisRow.IdealDailyProfitText), 115, nameof(ProductAnalysisRow.IdealDailyProfit));
                break;
        }
    }

    private async Task RefreshBookAndCalculateAsync()
    {
        if (_srcRegionCombo.SelectedItem is not HubInfo src) return;
        var dst=(_modeCombo.SelectedItem as ModeOption)?.Mode==AnalysisMode.Haul ? _dstRegionCombo.SelectedItem as HubInfo : null;
        if(dst?.RegionId==src.RegionId){_footerText.Text="跑商请选择不同的起点和终点。";return;}
        var version=++_calcVersion;
        _grid.ItemsSource=null;
        _detailText.Text="";
        foreach(var hub in new[]{src,dst}.OfType<HubInfo>())
        {
            var completed=false;
            await _host.RunReadAsync($"刷新 {hub.ShortName} 盘口", async (p, ct) =>
            {
                var res = await Task.Run(() => _services.MarketSync.SyncHubOrdersAsync(hub.RegionId, 3, null, p, ct), ct);
                p.Report(($"{hub.ShortName} 盘口已更新：{res.StationOrderCount:N0} 条", 100));
                completed=true;
            }, resourceKey: $"hub:{hub.RegionId}");
            if(version!=_calcVersion)return;
            if(!completed){_footerText.Text=$"{hub.ShortName} 行情未更新，请重试。";return;}
        }
        await CalculateAsync();
    }

    private async Task RefreshRefAndCalculateAsync()
    {
        await _host.RunReadAsync("刷新参考价", async (p, ct) =>
        {
            p.Report(("拉取全服参考价 /markets/prices/ ...", 25));
            var cnt = await Task.Run(() => _services.MarketSync.SyncGlobalPricesAsync(ct), ct);
            p.Report(($"参考价已刷新：{cnt:N0} 条", 100));
        }, resourceKey: "global-prices");
        await CalculateAsync();
    }

    private void AddCol(string header, string bindingPath, double width, string? sortMember = null)
    {
        var col = new DataGridTextColumn { Header = header, Binding = new Binding(bindingPath) { TargetNullValue="—", StringFormat=bindingPath==nameof(ProductAnalysisRow.MatchedProfit) ? "N2" : null }, Width = width };
        if (!string.IsNullOrEmpty(sortMember)) col.SortMemberPath = sortMember;
        _grid.Columns.Add(col);
    }

    private static double ParseDouble(string text, double fallback) =>
        double.TryParse((text ?? "").Replace(",", "").Trim(), out var v) ? v : fallback;

    private static TextBlock Lbl(string text) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center };
}
