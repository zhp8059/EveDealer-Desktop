using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 1:1 复刻老版 desktop/dealer_ui/routes.py（跨星域机会）：
/// 即时成交/挂单估算切换、起终点互换、12 项参数筛选、12 列滚动表格、共享预算装货清单与底部历史明细（不跳转新页）。
/// </summary>
public sealed class TradeView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;
    private RegionalBook? _central;
    private long? _reader;

    private readonly RadioButton _instantRadio = new() { Content = "即时成交", IsChecked = true, GroupName = "TradeMode", Margin = new Thickness(0, 0, 10, 0),
        ToolTip = "按两站买卖盘逐档撮合，自动补齐候选商品的目的星域成交历史。日均量按最近 30 个完整 UTC 日计算，占用天数为数量除以日均量。" };
    private readonly RadioButton _listingRadio = new() { Content = "挂单估算", GroupName = "TradeMode", Margin = new Thickness(0, 0, 10, 0),
        ToolTip = "以目的站最低卖价试算。扫描时自动分批补齐全部候选商品的目的星域成交历史。取消后保留已保存的历史，单件试算不计入装货清单。" };
    private readonly ComboBox _originCombo = new() { Width = 175 };
    private readonly ComboBox _destCombo = new() { Width = 175 };
    private readonly Button _syncRoute = new() { Content="同步整条路线", Margin=new Thickness(8,0,0,0) };
    private readonly TextBlock _syncText = new() { TextWrapping=TextWrapping.Wrap, Visibility=Visibility.Collapsed };
    private readonly TextBlock _historyText = new() { TextWrapping=TextWrapping.Wrap, Visibility=Visibility.Collapsed };
    private readonly Button _scanButton = new() { Content="扫描", Margin=new Thickness(10,0,0,0) };
    private readonly TextBox _queryBox = new() { Width = 140 };
    private readonly TextBox _cashBox = new() { Width = 105, Text = "100,000,000" };
    private readonly TextBox _cargoBox = new() { Width = 72, Text = "10,000" };
    private readonly TextBox _freightBox = new() { Width = 58, Text = "0" };
    private readonly TextBox _slipBox = new() { Width = 48, Text = "1" };
    private readonly TextBox _taxBox = new() { Width = 48, Text = "7.5" };
    private readonly TextBox _brokerBox = new() { Width = 48, Text = "3" };
    private readonly TextBox _minProfitBox = new() { Width = 72, Text = "0" };
    private readonly TextBox _minRoiBox = new() { Width = 48, Text = "0" };
    private readonly TextBox _minDensityBox = new() { Width = 58, Text = "0" };
    private readonly TextBox _minDailyBox = new() { Width = 58, Text = "0" };
    private readonly TextBox _minOrdersBox = new() { Width = 48, Text = "0" };
    private readonly TextBox _maxDaysBox = new() { Width = 48, Text = "0" };
    private readonly CheckBox _legacyListingCheck = new() { Content = "旧工作台挂单口径", Margin = new Thickness(6, 0, 0, 0), ToolTip = "启用后按旧工作台的计划天数×预计占星域成交量份额限制挂单量，并把中介费计入卖出费；默认7天、10%。不启用时保持主程序现有挂单算法。" };
    private readonly TextBox _listingDaysBox = new() { Width = 42, Text = "7", ToolTip = "旧工作台兼容口径的计划销售天数，1至30天。" };
    private readonly TextBox _listingShareBox = new() { Width = 42, Text = "10", ToolTip = "旧工作台兼容口径预计可占目的星域成交量的百分比，大于0且不超过100%。" };
    private readonly CheckBox _abnormalCheck = new() { Content = "异常价", Margin = new Thickness(6, 0, 0, 0) };
    private readonly CheckBox _staleCheck = new() { Content = "允许过期回放", Margin = new Thickness(8, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center, ToolTip = "勾选后点击扫描，可查看过期的本地行情。过期结果不能用于装货或复制多买。" };

    private readonly TextBlock _infoText = new() { TextWrapping=TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
    private readonly DataGrid _grid = new() { IsReadOnly=true, AutoGenerateColumns=false };
    private DataGridColumn? _sortColumn;
    private ListSortDirection _sortDirection;
    private readonly ComboBox _strategyCombo = new() { Width = 105 };
    private readonly TextBlock _detailBar = new() { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Opacity = 0.9, Text = "选中一行后显示该商品在终点的成交历史摘要。" };
    private readonly RadioButton _metricAvgRadio = new() { Content = "均价", IsChecked = true, GroupName = "RouteChartMetric", Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioButton _metricVolRadio = new() { Content = "成交量", GroupName = "RouteChartMetric", Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioButton _days7Radio = new() { Content = "7 天", GroupName = "RouteChartDays", Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioButton _days30Radio = new() { Content = "30 天", IsChecked = true, GroupName = "RouteChartDays", Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioButton _days90Radio = new() { Content = "90 天", GroupName = "RouteChartDays", Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Canvas _chartCanvas = new() { Height = 115, ClipToBounds = true };

    private static readonly Dictionary<int, int> HubSystemIds = new()
    {
        [10000002] = 30000142, // Jita
        [RegionalMarket.Vale] = RegionalMarket.CentralSystem,
        [10000043] = 30002187, // Amarr
        [10000032] = 30002659, // Dodixie
        [10000030] = 30002510, // Rens
        [10000042] = 30002053  // Hek
    };

    private IReadOnlyList<TradeOpportunity> _allRows = [];
    private IReadOnlyList<ManifestItem> _lastManifest = [];
    private readonly List<(DateOnly Date, double Value)> _chartPoints = [];
    private DateOnly _chartStart;
    private int HistoryDays => _days7Radio.IsChecked == true ? 7 : _days90Radio.IsChecked == true ? 90 : 30;
    private readonly string _watchPath;
    private Dictionary<string, double> _watchMap = new(StringComparer.Ordinal);

    internal void RefreshFees()
    {
        if(_reader!=_host.ActiveCharacterId && _reader!=null)ClearReader();
        SettingsView.SetFees(_services,_host,_taxBox,_brokerBox,false);
    }

    public TradeView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        SettingsView.SetFees(services,host,_taxBox,_brokerBox);
        Loaded+=(_,_)=>{
            RefreshFees();
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (_allRows.Any(row => row.ValidUntilUnix > 0 && row.ValidUntilUnix < now) && !_infoText.Text.Contains("已过期"))
                _infoText.Text += " · 存在已过期数据，仅供回放";
        };
        _watchPath = System.IO.Path.Combine(_services.Config.DataDirectory, "route-watch.json");
        _watchMap = LoadWatchMap();

        var hubs = AppConfig.Hubs.Values.Append(TradeEngine.ValeHub);
        foreach (var h in hubs)
        {
            _originCombo.Items.Add(h);
            _destCombo.Items.Add(h);
        }
        _originCombo.SelectedItem = AppConfig.Hubs[RegionalMarket.Forge];
        _destCombo.SelectedItem = TradeEngine.ValeHub;
        _destCombo.ToolTip=_originCombo.ToolTip="静寂谷仅统计当前角色可访问的 "+RegionalMarket.CentralName;

        _strategyCombo.Items.Add("利润优先");
        _strategyCombo.Items.Add("货舱优先");
        _strategyCombo.Items.Add("稳健优先");
        _strategyCombo.Items.Add("回报率优先");
        _strategyCombo.Items.Add("边际净利优先");
        _strategyCombo.SelectedIndex = 0;

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: 模式 + 起终点 + 互换 + 同步整条路线
        var r0 = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        r0.Children.Add(_instantRadio);
        r0.Children.Add(_listingRadio);
        r0.Children.Add(_originCombo);
        var btnSwap = new Button { Content = "⇄", Width = 34, Margin = new Thickness(4, 0, 4, 0) };
        btnSwap.Click += async (_, _) =>
        {
            (_originCombo.SelectedItem, _destCombo.SelectedItem) = (_destCombo.SelectedItem, _originCombo.SelectedItem);
            await RunScanAsync();
        };
        r0.Children.Add(btnSwap);
        r0.Children.Add(_destCombo);
        _syncRoute.Click += async (_, _) => await SyncRouteAsync();
        r0.Children.Add(_syncRoute);
        Grid.SetRow(r0, 0);
        layout.Children.Add(r0);

        // Row 1: 物品/分类/ID + 资金 + 货舱 + 运费 + 滑点
        var r1 = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
        r1.Children.Add(Lbl("物品 / 分类 / ID ")); r1.Children.Add(_queryBox);
        r1.Children.Add(Lbl("  资金 ")); r1.Children.Add(_cashBox);
        r1.Children.Add(Lbl("  货舱 m³ ")); r1.Children.Add(_cargoBox);
        r1.Children.Add(Lbl("  运费/m³ ")); r1.Children.Add(_freightBox);
        var slip = new StackPanel { Orientation = Orientation.Horizontal };
        slip.Children.Add(Lbl("  单侧滑点 % "));
        slip.Children.Add(_slipBox);
        r1.Children.Add(slip);
        BusinessWorkspace.BindSearch(this, _queryBox);
        _queryBox.KeyDown += async (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) await RunScanAsync(); };
        Grid.SetRow(r1, 1);
        layout.Children.Add(r1);

        // Row 2: 税 + 挂单费 + 最低净利 + ROI + 利润/m³
        var r2 = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
        r2.Children.Add(Lbl("税 % ")); r2.Children.Add(_taxBox);
        r2.Children.Add(Lbl("  挂单费 % ")); r2.Children.Add(_brokerBox);
        r2.Children.Add(Lbl("  最低净利 ")); r2.Children.Add(_minProfitBox);
        r2.Children.Add(Lbl("  ROI % ")); r2.Children.Add(_minRoiBox);
        r2.Children.Add(Lbl("  利润/m³ ")); r2.Children.Add(_minDensityBox);
        Grid.SetRow(r2, 2);
        layout.Children.Add(r2);

        // Row 3: 日均量 + 目的订单数 + 最多天数 + 复选框 + 扫描
        var r3 = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        r3.Children.Add(Lbl("日均量 ")); r3.Children.Add(_minDailyBox);
        r3.Children.Add(Lbl("  目的订单数 ")); r3.Children.Add(_minOrdersBox);
        r3.Children.Add(Lbl("  最多天数 ")); r3.Children.Add(_maxDaysBox);
        r3.Children.Add(_legacyListingCheck);
        r3.Children.Add(Lbl(" 计划天 ")); r3.Children.Add(_listingDaysBox);
        r3.Children.Add(Lbl(" 占星域量% ")); r3.Children.Add(_listingShareBox);
        r3.Children.Add(_abnormalCheck);
        _scanButton.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        _scanButton.Click += async (_, _) => await RunScanAsync();
        r0.Children.Add(_scanButton);
        r0.Children.Add(_staleCheck);
        Grid.SetRow(r3, 3);
        layout.Children.Add(r3);

        var status=new StackPanel{Children={_syncText,_historyText,_infoText}};
        Grid.SetRow(status, 4);
        layout.Children.Add(status);

        // 12 列（与 routes.py cols 完全一致）
        _grid.Columns.Add(new DataGridTextColumn { Header = "物品", Binding = new Binding(nameof(TradeOpportunity.Name)), Width = 170 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "采购均价", Binding = new Binding(nameof(TradeOpportunity.AvgAsk)) { StringFormat = "N2" }, Width = 95 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "售出均价", Binding = new Binding(nameof(TradeOpportunity.AvgBid)) { StringFormat = "N2" }, Width = 95 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "数量", Binding = new Binding(nameof(TradeOpportunity.Quantity)) { StringFormat = "N0" }, Width = 72 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "净利润", Binding = new Binding(nameof(TradeOpportunity.NetProfit)) { StringFormat = "N0" }, Width = 110 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "ROI %", Binding = new Binding(nameof(TradeOpportunity.RoiPercent)) { StringFormat = "N2" }, Width = 72 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "利润/m³", Binding = new Binding(nameof(TradeOpportunity.ProfitPerM3)) { StringFormat = "N1" }, Width = 88 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "占用 m³", Binding = new Binding(nameof(TradeOpportunity.TotalVolume)) { StringFormat = "N1" }, Width = 80 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "订单数", Binding = new Binding(nameof(TradeOpportunity.OrderCount)), Width = 62 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "星域日均量", Binding = new Binding(nameof(TradeOpportunity.DailyVolume)) { StringFormat = "N1", TargetNullValue="—" }, Width = 90 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "占用天数", Binding = new Binding(nameof(TradeOpportunity.EstimatedDays)) { StringFormat = "N1", TargetNullValue="—" }, Width = 76 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "提示", Binding = new Binding(nameof(TradeOpportunity.Note)), Width = 140 });
        BusinessWorkspace.FitColumns(_grid);
        _grid.SelectionChanged += (_, _) => UpdateInlineDetail();
        _grid.Sorting += (_,e)=>
        {
            e.Handled=true;
            SortRows(e.Column);
        };
        Grid.SetRow(_grid, 5);
        layout.Children.Add(_grid);

        // 装货 + 更新历史
        var r6 = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        _strategyCombo.Margin = new Thickness(0, 0, 6, 0);
        r6.Children.Add(_strategyCombo);
        var btnManifest = new Button { Content = "生成装货清单", Margin = new Thickness(0, 0, 6, 0) };
        btnManifest.Click += (_, _) => BuildManifestDialog();
        r6.Children.Add(btnManifest);

        var btnCopy = new Button { Content = "复制多买", Margin = new Thickness(0, 0, 6, 0) };
        btnCopy.Click += (_, _) =>
        {
            if (_lastManifest.Count == 0) { MessageBox.Show("请先点击「生成装货清单」。", "提示"); return; }
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var required=_lastManifest.Select(m=>m.TypeId).ToHashSet();
            foreach(var row in _allRows)
                if(row.CanLoad(now))required.Remove(row.TypeId);
            if (required.Count!=0)
            {
                ClearScan();
                _infoText.Text="盘口或成交历史已过期，请同步后重新生成清单。";
                return;
            }
            Clipboard.SetText(TradeEngine.FormatMultibuy(_lastManifest));
            _infoText.Text = $"已复制 {_lastManifest.Count} 项至剪贴板（{(_allRows[0].ListingMode ? "挂单估算" : "即时撮合")} · EVE 多买格式）";
        };
        r6.Children.Add(btnCopy);

        var more = new Button { Content = "分析与路线  ▾", ToolTip = "查看历史、提醒、回测和星门路线" };
        var menu = new ContextMenu { PlacementTarget = more, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void ActionItem(string label, RoutedEventHandler handler)
        {
            var item = new MenuItem { Header = label };
            item.Click += handler;
            menu.Items.Add(item);
        }
        ActionItem("更新所选历史", async (_, _) => await FetchSelectedHistoryAsync());
        ActionItem("目标买单提醒", (_, _) => SetTargetBuyAlert());
        ActionItem("深度与回测", (_, _) => ShowDepthAndBacktestDialog());
        ActionItem("五枢纽历史", (_, _) => ShowRegionalHistoryDialog());
        menu.Items.Add(new Separator());
        ActionItem("星门路线", (_, _) => ShowStargateRouteDialog());
        ActionItem("任意星系路线", (_, _) => ShowLogisticsRouteDialog());
        more.Click += (_, _) => menu.IsOpen = true;
        r6.Children.Add(more);

        Grid.SetRow(r6, 6);
        layout.Children.Add(r6);

        // 历史曲线控制条（对齐 routes.py：均价/成交量 + 7/30/90 天 + 明细提示）
        var r7 = new WrapPanel { Margin = new Thickness(0, 6, 0, 2) };
        _metricAvgRadio.Checked += (_, _) => UpdateInlineDetail();
        _metricVolRadio.Checked += (_, _) => UpdateInlineDetail();
        _days7Radio.Checked += (_, _) => UpdateInlineDetail();
        _days30Radio.Checked += (_, _) => UpdateInlineDetail();
        _days90Radio.Checked += (_, _) => UpdateInlineDetail();
        r7.Children.Add(_metricAvgRadio);
        r7.Children.Add(_metricVolRadio);
        r7.Children.Add(_days7Radio);
        r7.Children.Add(_days30Radio);
        r7.Children.Add(_days90Radio);
        r7.Children.Add(_detailBar);
        Grid.SetRow(r7, 7);
        layout.Children.Add(r7);

        // 底部历史折线图（对齐 routes.py Canvas #122334 + #42d2bc）
        var chartBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x23, 0x34)),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x34, 0x51, 0x6b)),
            Margin = new Thickness(0, 2, 0, 0),
            Child = _chartCanvas
        };
        _chartCanvas.SizeChanged += (_, _) => DrawHistoryChart();
        Grid.SetRow(chartBorder, 8);
        layout.Children.Add(chartBorder);

        DrawHistoryChart();
        BusinessWorkspace.PairFields(r1);
        BusinessWorkspace.PairFields(r2);
        BusinessWorkspace.PairFields(r3);
        BusinessWorkspace.Band(layout, r0, r1);
        Expander GroupRows(string title, FrameworkElement first, FrameworkElement second)
        {
            var stack = new StackPanel();
            layout.Children.Remove(first);
            layout.Children.Remove(second);
            stack.Children.Add(first);
            stack.Children.Add(second);
            var box = new Expander { Header = title, Content = stack, IsExpanded = false };
            Grid.SetRow(box, Grid.GetRow(first));
            layout.Children.Add(box);
            return box;
        }
        var filters = GroupRows("税费、成交量与挂单筛选", r2, r3);
        var history = GroupRows("价格与成交量历史", r7, chartBorder);
        BusinessWorkspace.AlternatePanels(layout, filters, history);
        layout.SizeChanged += (_, e) => _chartCanvas.Height = e.NewSize.Height < 560 ? 92 : 135;
        Content = layout;
        _originCombo.SelectionChanged += InputsChanged;
        _destCombo.SelectionChanged += InputsChanged;
        _instantRadio.Checked += InputsChanged;
        _listingRadio.Checked += InputsChanged;
        foreach(var toggle in new[]{_legacyListingCheck,_abnormalCheck,_staleCheck})
        {
            toggle.Checked+=InputsChanged;
            toggle.Unchecked+=InputsChanged;
        }
        foreach(var box in new[]{_queryBox,_cashBox,_cargoBox,_freightBox,_slipBox,_taxBox,_brokerBox,
            _minProfitBox,_minRoiBox,_minDensityBox,_minDailyBox,_minOrdersBox,_maxDaysBox,_listingDaysBox,_listingShareBox})
            box.TextChanged+=InputsChanged;
        _strategyCombo.SelectionChanged+=(_,_)=>_lastManifest=[];
    }

    private void InputsChanged(object? sender,RoutedEventArgs e)
    {
        if(_syncRoute.IsEnabled && (sender==_originCombo || sender==_destCombo))_syncText.Visibility=Visibility.Collapsed;
        ClearScan();
    }
    private void AuthorizationChanged(long id)=>Dispatcher.InvokeAsync(()=>{if(_reader==id)ClearReader();});

    private void ClearReader()
    {
        ClearScan();
        _syncText.Visibility=Visibility.Collapsed;
        _infoText.Text="角色或授权已变更，请重新扫描。";
    }

    private void ClearScan()
    {
        _services.Db.AuthorizationChanged-=AuthorizationChanged;
        _scan?.Cancel();
        _scanButton.IsEnabled=_syncRoute.IsEnabled;
        _historyText.Visibility=Visibility.Collapsed;
        _central=null;
        _reader=null;
        _allRows=[];
        _lastManifest=[];
        _grid.ItemsSource=null;
        _detailBar.Text="";
        _infoText.Text="路线或参数已变更，请重新扫描。";
    }

    private async Task SyncRouteAsync()
    {
        if (!_syncRoute.IsEnabled) return;
        if (_originCombo.SelectedItem is not HubInfo origin || _destCombo.SelectedItem is not HubInfo dest) return;
        if (origin.RegionId == dest.RegionId) { MessageBox.Show("请选择两个不同的贸易中心。", "提示"); return; }

        var pilot=_host.ActiveCharacterId;
        bool vale=origin.RegionId==RegionalMarket.Vale || dest.RegionId==RegionalMarket.Vale;
        ClearScan();
        _syncText.Visibility=Visibility.Collapsed;
        if(vale && pilot==null){_infoText.Text="请先登录有建筑市场权限的角色。";return;}
        if(!vale)
        {
            _services.Config.DefaultOriginRegion = origin.RegionId;
            _services.Config.DefaultDestinationRegion = dest.RegionId;
        }
        _host.UpdateRouteBadge(origin.RegionId, dest.RegionId);

        var title=$"同步路线 {origin.ShortName} → {dest.ShortName}";
        _syncRoute.IsEnabled=false;
        _scanButton.IsEnabled=false;
        _syncRoute.Content="同步中…";
        _infoText.Text="";
        _syncText.Visibility=Visibility.Visible;
        _syncText.Text="等待开始 · "+title;
        bool completed=false,failed=false;
        try
        {
            await _host.RunReadAsync(title,async (p,ct)=>
            {
                var messages=new[] { origin.ShortName+" 等待中",dest.ShortName+" 等待中" };
                var percent=new double[2];
                bool finished=false;
                MainWindow.TaskProgress ProgressFor(int i)=>new(Dispatcher,x=>{
                    if(finished || ct.IsCancellationRequested)return;
                    messages[i]=x.Message;
                    percent[i]=x.Percent;
                    _syncText.Text=string.Join("  |  ",messages);
                    p.Report((_syncText.Text,(percent[0]+percent[1])/2));
                });
                async Task<int> Sync(HubInfo hub,IProgress<(string Message,double Percent)> progress)
                {
                    string label=hub.RegionId==RegionalMarket.Vale?"静寂谷 4-HWWF":hub.ShortName;
                    progress.Report(($"正在读取{label}订单…",0));
                    try
                    {
                        int count=hub.RegionId==RegionalMarket.Vale
                            ? (await new RegionalMarket(_services).CentralBook(pilot,true,ct))!.Book.Orders.Count
                            : (await _services.MarketSync.SyncHubOrdersAsync(hub.RegionId,vale?6:3,null,progress,ct)).StationOrderCount;
                        progress.Report(($"{label} 已保存 {count:N0} 单",100));
                        return count;
                    }
                    catch(Exception ex) when(!ct.IsCancellationRequested)
                    {
                        progress.Report(($"{label} 同步失败",0));
                        var reason=PublicIntel.DisplayError(ex);
                        throw new InvalidOperationException($"{label} 同步失败，{reason}",ex);
                    }
                }
                var p1=ProgressFor(0);
                var p2=ProgressFor(1);
                int[] results;
                try{results=await Task.WhenAll(Task.Run(()=>Sync(origin,p1),ct),Task.Run(()=>Sync(dest,p2),ct));}
                catch(Exception ex) when(!ct.IsCancellationRequested){failed=true;_syncText.Text=PublicIntel.DisplayError(ex);throw;}
                finally{finished=true;}
                ct.ThrowIfCancellationRequested();
                _syncText.Text=$"路线同步完成 · {origin.ShortName} {results[0]:N0} 单  →  {dest.ShortName} {results[1]:N0} 单";
                p.Report((_syncText.Text,100));
                completed=true;
            },resourceKey:$"route:{origin.RegionId}:{dest.RegionId}:{(vale?pilot:null)}");
        }
        finally
        {
            _syncRoute.IsEnabled=true;
            _scanButton.IsEnabled=true;
            _syncRoute.Content="同步整条路线";
            if(!completed && !failed)_syncText.Text=title+" 未完成，可重新同步。";
        }
        if (completed && (!vale || pilot==_host.ActiveCharacterId) && ReferenceEquals(_originCombo.SelectedItem, origin) && ReferenceEquals(_destCombo.SelectedItem, dest)) await RunScanAsync();
    }

    private TradeParams ReadParams() => new()
    {
        Cash = Number(_cashBox, "资金"),
        Cargo = Number(_cargoBox, "货舱"),
        FreightPerM3 = Number(_freightBox, "运费"),
        SlippagePercent = Number(_slipBox, "滑点"),
        SalesTaxPercent = Number(_taxBox, "税率"),
        BrokerFeePercent = Number(_brokerBox, "挂单费"),
        MinProfit = Number(_minProfitBox, "最低净利"),
        MinRoiPercent = Number(_minRoiBox, "ROI"),
        MinDensity = Number(_minDensityBox, "利润/m³"),
        MinDailyVolume = Number(_minDailyBox, "日均量"),
        MinOrders = (int)Number(_minOrdersBox, "目的订单数", integer:true),
        MaxSellDays = (int)Number(_maxDaysBox, "最多天数", integer:true),
        ListingMode = _listingRadio.IsChecked == true,
        LegacyListingCompatibility = _legacyListingCheck.IsChecked == true,
        ListingPlanDays = _listingRadio.IsChecked==true && _legacyListingCheck.IsChecked==true ? (int)Number(_listingDaysBox, "计划天数", integer:true) : 7,
        ListingVolumeSharePercent = _listingRadio.IsChecked==true && _legacyListingCheck.IsChecked==true ? Number(_listingShareBox, "占星域量") : 10,
        AllowAbnormalPrice = _abnormalCheck.IsChecked == true,
        AllowStale = _staleCheck.IsChecked == true
    };

    private CancellationTokenSource? _scan;
    private Task RunScanAsync() => _scanButton.IsEnabled ? ScanAsync(updateHistory:true) : Task.CompletedTask;

    private async Task ScanAsync(bool updateHistory)
    {
        if (_originCombo.SelectedItem is not HubInfo origin || _destCombo.SelectedItem is not HubInfo dest) return;
        var restore=updateHistory ? null : _grid.SelectedItem as TradeOpportunity;
        ClearScan();
        using var scan = _scan = new CancellationTokenSource();
        _scanButton.IsEnabled=false;
        try
        {
            _host.UpdateRouteBadge(origin.RegionId, dest.RegionId);
            var parameters = ReadParams();
            TradeEngine.Validate(parameters);
            var query = _queryBox.Text;
            _infoText.Text = "正在扫描本地盘口…";
            bool vale=origin.RegionId==RegionalMarket.Vale || dest.RegionId==RegionalMarket.Vale;
            var pilot=_reader=vale?_host.ActiveCharacterId:null;
            // The cached view moves between windows. Keep the reader guard until the results are discarded.
            if(pilot!=null)_services.Db.AuthorizationChanged+=AuthorizationChanged;
            RegionalBook? snapshot=null;
            var res = await Task.Run(async () => {
                if(vale)snapshot=(await new RegionalMarket(_services).CentralBook(pilot,false,scan.Token))?.Book;
                return _services.Trade.Scan(origin.RegionId,dest.RegionId,parameters,query,scan.Token,snapshot);
            }, scan.Token);
            bool Current() => !scan.IsCancellationRequested && (!vale || pilot==_host.ActiveCharacterId)
                && ReferenceEquals(_originCombo.SelectedItem,origin) && ReferenceEquals(_destCombo.SelectedItem,dest);
            void Display()
            {
                var selected=_grid.SelectedItem as TradeOpportunity ?? restore;
                bool follow=restore!=null || (selected!=null && _grid.ItemContainerGenerator.ContainerFromItem(selected)!=null);
                _central=snapshot;
                _allRows = res.ListingPreviews.Count==0 ? ApplyWatchNotes(dest.RegionId,res.Opportunities)
                    : [..res.Opportunities,..res.ListingPreviews];
                _lastManifest = [];
                _infoText.Text = (parameters.ListingMode ? "挂单估算 · " : "即时撮合 · ")+res.SummaryText;
                _grid.ItemsSource=_allRows;
                if(_sortColumn!=null)SortRows(_sortColumn,false);
                if(selected!=null && _allRows.FirstOrDefault(row=>row.TypeId==selected.TypeId) is {} match)
                {
                    _grid.SelectedItem=match;
                    if(follow)_grid.ScrollIntoView(match);
                }
            }
            if(!Current())return;
            Display();
            var pending=res.PendingListingHistory;
            if(!updateHistory || pending.Count==0)return;

            const int batchSize=24;
            int done=0,updated=0,reused=0,shown=0,empty=0,retries=0;
            string? paused=null;
            bool finished=false;
            string Status(string state) => $"{dest.ShortName}成交历史 · {state} {done:N0}/{pending.Count:N0}（{100d*done/pending.Count:0.0}%） · 队列剩余 {pending.Count-done:N0} · 复用 {reused:N0} · 已保存 {updated:N0}（暂无成交记录 {empty:N0}） · 未取得 {done-updated-reused:N0} · 重试 {retries:N0} 次";
            _historyText.Visibility=Visibility.Visible;
            _historyText.Text=Status("等待补齐");
            async Task Recalculate(bool force=false)
            {
                if(!Current() || (!force && updated+reused==shown))return;
                // A long backfill can outlive the quote TTL. Keep historical results visible but never load expired quotes.
                res=await Task.Run(()=>_services.Trade.Scan(origin.RegionId,dest.RegionId,parameters,query,scan.Token,snapshot,replayExpiredOrders:true),scan.Token);
                if(!Current())return;
                shown=updated+reused;
                Display();
            }
            var mode=parameters.ListingMode ? "挂单估算" : "即时成交";
            await _host.RunReadAsync($"{mode} · {dest.ShortName}成交历史",async (progress,ct)=>{
                using var linked=CancellationTokenSource.CreateLinkedTokenSource(scan.Token,ct);
                var options=new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=linked.Token};
                var paint=new MainWindow.TaskProgress(Dispatcher,x=>{
                    if(Current() && !finished)_historyText.Text=x.Message;
                });
                int batch=0;
                bool deferred=false;
                foreach(var ids in pending.Chunk(batchSize))
                {
                    linked.Token.ThrowIfCancellationRequested();
                    batch++;
                    // Another window may have filled these items while this scan was queued.
                    var cached=await Task.Run(()=>_services.Db.LoadMarketHistoryFreshness(dest.RegionId,ids),linked.Token);
                    void Report()
                    {
                        var value=(Status($"第 {batch} 批"),100d*done/pending.Count);
                        paint.Report(value);
                        progress.Report(value);
                    }
                    void Retry()
                    {
                        lock(ids){retries++;Report();}
                    }
                    try
                    {
                        await Parallel.ForEachAsync(ids,options,async (id,token)=>
                        {
                            bool reuse=cached.TryGetValue(id,out var stamp) &&
                                MarketFreshness.HistoryCurrent(stamp.Fetched,stamp.Expires,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                            int? count=null;
                            try
                            {
                                if(!reuse)count=(await _services.MarketSync.SyncHistoryAsync(dest.RegionId,id,token,Retry)).Count;
                            }
                            catch(Exception ex) when(!token.IsCancellationRequested &&
                                (ex is System.Net.Http.HttpRequestException or IOException or InvalidDataException or JsonException or TimeoutException or OperationCanceledException ||
                                 ex is EsiHttpException http && (int)http.StatusCode is not (420 or 429 or 503))) { }
                            lock(ids)
                            {
                                if(reuse)reused++;
                                else if(count.HasValue)updated++;
                                if(count==0)empty++;
                                done++;
                                Report();
                            }
                        });
                    }
                    catch(EsiHttpException ex) when((int)ex.StatusCode is 420 or 429 or 503)
                    {
                        paused=(int)ex.StatusCode==503 ? "服务暂不可用，已暂停" : "接口限流，已暂停";
                        progress.Report((Status(paused),100d*done/pending.Count));
                        break;
                    }
                    if(batch==1 || batch%4==0 || deferred)
                    {
                        // Keep saving and reporting progress while the game has focus. Always show the final result.
                        deferred=!_grid.IsVisible || Window.GetWindow(_grid) is not { IsActive:true, WindowState:not WindowState.Minimized };
                        if(!deferred)await Recalculate();
                    }
                }
            },resourceKey:$"route-history:{dest.RegionId}");
            finished=true;
            bool stopped=done<pending.Count;
            await Recalculate(force:stopped);
            if(!Current())return;
            var remaining=res.PendingListingHistory.Count;
            _historyText.Text=Status(paused ?? (stopped ? "已停止 · 已处理" : remaining==0 ? "已补齐" : "已处理"));
            if(remaining>0)
                _historyText.Text+=$" · 仍需补齐 {remaining:N0} 项，稍后点击「扫描」继续，自动跳过有效历史。";
        }
        catch (Exception ex)
        {
            if (!scan.IsCancellationRequested) _infoText.Text = PublicIntel.DisplayError(ex);
        }
        finally
        {
            if (_scan == scan)
            {
                _scan = null;
                _scanButton.IsEnabled=_syncRoute.IsEnabled;
            }
        }
    }

    internal void SortRows(DataGridColumn column, bool toggle=true)
    {
        if(toggle)
            _sortDirection=column==_sortColumn && _sortDirection==ListSortDirection.Ascending
                ? ListSortDirection.Descending : ListSortDirection.Ascending;
        _sortColumn=column;
        var view=_grid.Items;
        using(view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(new(nameof(TradeOpportunity.IsListingPreview),ListSortDirection.Ascending));
            view.SortDescriptions.Add(new(column.SortMemberPath,_sortDirection));
            view.SortDescriptions.Add(new(nameof(TradeOpportunity.TypeId),ListSortDirection.Ascending));
        }
        foreach(var c in _grid.Columns)c.SortDirection=c==_sortColumn?_sortDirection:null;
    }

    private void UpdateInlineDetail()
    {
        _chartPoints.Clear();
        if (_grid.SelectedItem is not TradeOpportunity opp || _destCombo.SelectedItem is not HubInfo dest)
        {
            _detailBar.Text="";
            DrawHistoryChart();
            return;
        }
        var hist = _services.Db.GetTypeHistory(dest.RegionId, opp.TypeId,out _,out var current);
        if (hist.Count == 0)
        {
            DrawHistoryChart();
            _detailBar.Text = $"{opp.Name}（ID {opp.TypeId}） · {dest.ShortName}星域 · " +
                (current?"已核对，暂无成交记录":"暂无有效成交历史，可点「更新所选历史」获取。");
            return;
        }
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        _chartStart = today.AddDays(-HistoryDays);
        var useVol = _metricVolRadio.IsChecked == true;
        foreach (var row in hist)
            if (DateOnly.TryParse(row.Date, out var day) && day >= _chartStart && day < today)
                _chartPoints.Add((day, useVol ? row.Volume : row.Average));
        _chartPoints.Sort((a,b) => a.Date.CompareTo(b.Date));
        DrawHistoryChart();

        var sums = TradeEngine.SummarizeHistory(hist);
        var stamp = opp.SnapshotStampUnix > 0
            ? DateTimeOffset.FromUnixTimeSeconds(opp.SnapshotStampUnix).ToLocalTime().ToString("MM-dd HH:mm")
            : "未知";
        _detailBar.Text = (current?"":"历史已过期或时间异常，仅供参考 · ")+$"{opp.Name} · 较早报价 {stamp} · {dest.ShortName}星域 · " + string.Join("  |  ",
            sums.Select(s => $"近 {s.Days} 天（记录 {s.RecordedDays} 天）有成交日均量 {s.DailyAverageVolume:N0} / 均价 {s.WeightedAveragePrice:N2} ISK"));
    }

    private void DrawHistoryChart()
    {
        _chartCanvas.Children.Clear();
        var w = _chartCanvas.ActualWidth > 0 ? _chartCanvas.ActualWidth : 640;
        var h = _chartCanvas.ActualHeight > 0 ? _chartCanvas.ActualHeight : _chartCanvas.Height;
        var muted = new SolidColorBrush(Color.FromRgb(0xab, 0xc5, 0xdf));
        var teal = new SolidColorBrush(Color.FromRgb(0x42, 0xd2, 0xbc));
        void Line(double x1, double y1, double x2, double y2, bool axis = false) =>
            _chartCanvas.Children.Add(new Line { X1=x1, Y1=y1, X2=x2, Y2=y2, Stroke=muted, Opacity=axis ? 0.7 : 0.19 });
        TextBlock Label(string text, double x, double y)
        {
            var label = new TextBlock { Text=text, Foreground=muted, FontSize=11 };
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(label,x);
            Canvas.SetTop(label,y);
            _chartCanvas.Children.Add(label);
            return label;
        }
        if (_chartPoints.Count == 0)
        {
            Label("当前周期暂无数据",18,24);
            return;
        }

        var volume = _metricVolRadio.IsChecked == true;
        var unit = volume ? "件" : "ISK";
        string Format(double n) => n.ToString(volume ? "N0" : "N2");
        var hi = _chartPoints.Max(p => p.Value);
        var lo = _chartPoints.Min(p => p.Value);
        var summary = Label($"{unit}    最新 {Format(_chartPoints[^1].Value)}    最低 {Format(lo)}    最高 {Format(hi)}    {_chartPoints.Count} 个记录日",10,3);
        summary.Foreground = Brushes.White;
        summary.MaxWidth = Math.Max(0,w-20);
        summary.TextTrimming = TextTrimming.CharacterEllipsis;
        summary.ToolTip = summary.Text;

        const double top=28;
        double bottom=h-24, right=w-28;
        double Y(double v) => hi==lo ? (top+bottom)/2 : bottom-(bottom-top)*((v-lo)/(hi-lo));
        var middle = volume ? Math.Round(lo+(hi-lo)/2) : lo+(hi-lo)/2;
        double[] ticks = bottom-top>=42 ? [lo,middle,hi] : [lo,hi];
        var labels = ticks.DistinctBy(Format).Select(v => Label(Format(v),0,Y(v)-8)).ToArray();
        double left=labels.Max(label => label.DesiredSize.Width)+16;
        if (right-left<60) return;
        foreach (var label in labels)
        {
            Canvas.SetLeft(label,left-label.DesiredSize.Width-8);
            var y=Canvas.GetTop(label)+8;
            Line(left-4,y,right,y);
        }
        Line(left,top,left,bottom,true);
        Line(left,bottom,right,bottom,true);

        // Position points by UTC day so missing days still occupy time on the axis.
        var lastDay = HistoryDays-1;
        double X(int day) => left+(right-left)*day/lastDay;
        var intervals = Math.Clamp((int)((right-left)/86),1,Math.Min(8,lastDay));
        for (int i=0;i<=intervals;i++)
        {
            int day=(int)Math.Round((double)i*lastDay/intervals);
            double x=X(day);
            Line(x,i==0 ? bottom : top,x,bottom+4);
            var date=_chartStart.AddDays(day);
            var label=Label(date.ToString("MM-dd"),x,bottom+5);
            label.ToolTip=date.ToString("yyyy-MM-dd");
            Canvas.SetLeft(label,x-label.DesiredSize.Width/2);
        }
        var points = new PointCollection(_chartPoints.Select(p => new Point(X(p.Date.DayNumber-_chartStart.DayNumber),Y(p.Value))));
        if (points.Count>1)
            _chartCanvas.Children.Add(new Polyline { Points=points, Stroke=teal, StrokeThickness=2 });
        for (int i=0;i<points.Count;i++)
        {
            var point=_chartPoints[i];
            double size=i==points.Count-1 ? 7 : 4;
            var dot=new Ellipse { Width=size,Height=size,Fill=teal,ToolTip=$"{point.Date:yyyy-MM-dd} · {Format(point.Value)} {unit}" };
            Canvas.SetLeft(dot,points[i].X-size/2);
            Canvas.SetTop(dot,points[i].Y-size/2);
            _chartCanvas.Children.Add(dot);
        }
    }

    private Dictionary<string, double> LoadWatchMap()
    {
        try
        {
            if (File.Exists(_watchPath))
                return JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(_watchPath))
                       ?? new Dictionary<string, double>(StringComparer.Ordinal);
        }
        catch { }
        return new Dictionary<string, double>(StringComparer.Ordinal);
    }

    private void SaveWatchMap()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_watchPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_watchPath, JsonSerializer.Serialize(_watchMap, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private IReadOnlyList<TradeOpportunity> ApplyWatchNotes(int destRegion, IReadOnlyList<TradeOpportunity> rows)
    {
        if (_watchMap.Count == 0 || _listingRadio.IsChecked==true) return rows;
        return rows.Select(r =>
        {
            var key = $"{destRegion}/{r.TypeId}";
            if (_watchMap.TryGetValue(key, out var target) && target > 0)
            {
                var bestBid = r.Bids.Count > 0 ? r.Bids[0].Price : r.AvgBid;
                if (bestBid >= target)
                {
                    var note = string.IsNullOrEmpty(r.Note) ? "已达目标" : $"{r.Note} · 已达目标";
                    return r with { Note = note };
                }
            }
            return r;
        }).ToList();
    }

    private void SetTargetBuyAlert()
    {
        if (_grid.SelectedItem is not TradeOpportunity opp || _destCombo.SelectedItem is not HubInfo dest)
        {
            MessageBox.Show("请先在表格中选中一项商品。", "提示");
            return;
        }
        var key = $"{dest.RegionId}/{opp.TypeId}";
        var existing = _watchMap.TryGetValue(key, out var v) ? v.ToString("0.##") : "";

        var dlg = new Window
        {
            Title = $"目标价 · {opp.Name}",
            Width = 360,
            Height = 165,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = "目的星域买单达到此价时标记「已达目标」，填 0 删除：", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        var box = new TextBox { Text = existing, Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(box);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "确定", Width = 72, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "取消", Width = 72, IsCancel = true };
        ok.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        panel.Children.Add(btns);
        dlg.Content = panel;

        if (dlg.ShowDialog() != true) return;
        if (!double.TryParse(box.Text.Replace(",", "").Trim(), out var target) || !double.IsFinite(target) || target < 0)
        {
            MessageBox.Show("请输入有效的非负数值。", "提示");
            return;
        }
        if (target == 0) _watchMap.Remove(key);
        else _watchMap[key] = target;
        SaveWatchMap();
        if(_scan==null)_ = ScanAsync(updateHistory:false);
    }

    private void ShowDepthAndBacktestDialog()
    {
        if (_grid.SelectedItem is not TradeOpportunity opp || _originCombo.SelectedItem is not HubInfo origin || _destCombo.SelectedItem is not HubInfo dest)
        {
            MessageBox.Show("请先在表格中选中一项商品。", "提示");
            return;
        }

        var win = new Window
        {
            Title = $"深度与回测 · {opp.Name}（{origin.ShortName} → {dest.ShortName}）",
            Width = 960,
            Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this)
        };
        var grid = new Grid { Margin = new Thickness(10) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var hist = _services.Db.GetTypeHistory(dest.RegionId, opp.TypeId);
        var depthSnapshot = _services.Trade.ReadMarketDepth(opp.TypeId, origin.RegionId, dest.RegionId,central:_central);
        var histText = hist.Count > 0
            ? string.Join(" | ", TradeEngine.SummarizeHistory(hist).Select(s => $"{s.Days}天（记录 {s.RecordedDays} 天）日均 {s.DailyAverageVolume:N0} / 均价 {s.WeightedAveragePrice:N2}"))
            : "暂无目的星域历史";
        string StationText(MarketDepthStation station)
        {
            var time = station.StampUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(station.StampUnix).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "暂无完整快照";
            var state = station.Status switch
            {
                MarketDepthStatus.Expired => " · 已过期",
                MarketDepthStatus.InvalidTime => " · 快照时间异常，请检查系统时钟并重新同步",
                MarketDepthStatus.Missing => " · 快照缺失或订单数不符，请同步",
                _ => ""
            };
            return $"{station.Name} · {time}{state}";
        }
        string Spread(double? value) => value.HasValue ? value.Value.ToString("N2") : "—";
        var header = new TextBlock
        {
            Text = $"采购均价 {opp.AvgAsk:N2} | 售出均价 {opp.AvgBid:N2} | 数量 {opp.Quantity:N0} | 净利 {opp.NetProfit:N0} ISK | ROI {opp.RoiPercent:N2}% | {histText}\n" +
                   $"{StationText(depthSnapshot.Origin)}\n{StationText(depthSnapshot.Destination)}\n" +
                   $"去程单件毛价差 {Spread(depthSnapshot.OutboundSpread)} ISK · 返程 {Spread(depthSnapshot.ReturnSpread)} ISK {(string.IsNullOrEmpty(depthSnapshot.Risk) ? "" : "· " + depthSnapshot.Risk)}\n" +
                   "四侧盘口为所选两站可见买卖档。累计金额与加权均价按最优价向外逐档计算，未扣费用，不表示起订约束下的可成交利润。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(header, 0);
        Grid.SetColumnSpan(header, 2);
        grid.Children.Add(header);

        DataGrid MakeDepthGrid(IReadOnlyList<OrderDepthRow> rows)
        {
            var dg = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, ItemsSource = rows };
            dg.Columns.Add(new DataGridTextColumn { Header = "单价 (ISK)", Binding = new Binding(nameof(OrderDepthRow.Price)) { StringFormat = "N2" }, Width = 100 });
            dg.Columns.Add(new DataGridTextColumn { Header = "档位量", Binding = new Binding(nameof(OrderDepthRow.Quantity)) { StringFormat = "N0" }, Width = 72 });
            dg.Columns.Add(new DataGridTextColumn { Header = "订单数", Binding = new Binding(nameof(OrderDepthRow.OrderCount)), Width = 58 });
            dg.Columns.Add(new DataGridTextColumn { Header = "最低起订", Binding = new Binding(nameof(OrderDepthRow.MinVolume)), Width = 72 });
            dg.Columns.Add(new DataGridTextColumn { Header = "累计量", Binding = new Binding(nameof(OrderDepthRow.CumulativeQty)) { StringFormat = "N0" }, Width = 76 });
            dg.Columns.Add(new DataGridTextColumn { Header = "累计金额", Binding = new Binding(nameof(OrderDepthRow.CumulativeValue)) { StringFormat = "N0" }, Width = 102 });
            dg.Columns.Add(new DataGridTextColumn { Header = "加权均价", Binding = new Binding(nameof(OrderDepthRow.WeightedAveragePrice)) { StringFormat = "N2" }, Width = 92 });
            return dg;
        }

        IReadOnlyList<OrderDepthRow>[] books =
        [
            depthSnapshot.Origin.Asks, depthSnapshot.Origin.Bids,
            depthSnapshot.Destination.Asks, depthSnapshot.Destination.Bids
        ];
        var sidePicker = new ComboBox
        {
            ItemsSource = new[]
            {
                $"{depthSnapshot.Origin.Name} · 卖单", $"{depthSnapshot.Origin.Name} · 买单",
                $"{depthSnapshot.Destination.Name} · 卖单", $"{depthSnapshot.Destination.Name} · 买单"
            },
            Margin = new Thickness(0, 0, 0, 6)
        };
        var depthGrid = MakeDepthGrid(books[0]);
        sidePicker.SelectionChanged += (_, _) =>
        {
            if (sidePicker.SelectedIndex >= 0) depthGrid.ItemsSource = books[sidePicker.SelectedIndex];
        };
        sidePicker.SelectedIndex = Math.Max(0, Array.FindIndex(books, b => b.Count > 0));
        var bookPanel = new DockPanel();
        DockPanel.SetDock(sidePicker, Dock.Top);
        bookPanel.Children.Add(sidePicker);
        bookPanel.Children.Add(depthGrid);
        Grid.SetRow(bookPanel, 1); Grid.SetColumnSpan(bookPanel, 2);
        grid.Children.Add(bookPanel);
        win.Content = grid;
        win.ShowDialog();
    }

    private void ShowRegionalHistoryDialog()
    {
        if (_grid.SelectedItem is not TradeOpportunity opp)
        {
            MessageBox.Show("请先在表格中选中一项商品。", "提示");
            return;
        }
        var dialog = CreateRegionalHistoryWindow(_services, opp.TypeId, opp.Name, owner =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择旧工作台公开行情库 stations.db（只读）",
                Filter = "SQLite 行情缓存|*.db;*.sqlite;*.sqlite3"
            };
            return picker.ShowDialog(owner) == true ? picker.FileName : null;
        }, _host);
        dialog.Owner = Window.GetWindow(this);
        dialog.Show();
    }

    internal static Window CreateRegionalHistoryWindow(DesktopServices services, int typeId, string name, Func<Window,string?> pickFile, IHostNavigator? host = null)
    {
        var win = new Window
        {
            Title = $"五枢纽历史 · {name}",
            Width = 900, MinWidth = 480, MinHeight = 360,
            Height = 500,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        var panel = new DockPanel { Margin = new Thickness(12) };
        var controls = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        controls.Children.Add(Lbl("统计天数 "));
        var period = new ComboBox { Width = 70, ItemsSource = new[] { 7, 30, 90 }, SelectedIndex = 1 };
        controls.Children.Add(period);
        var refresh = new Button { Content = "补齐主库历史", Margin = new Thickness(10, 0, 0, 0) };
        controls.Children.Add(refresh);
        var legacyButton = new Button { Content = "对照旧库…", Margin = new Thickness(8, 0, 0, 0) };
        controls.Children.Add(legacyButton);
        DockPanel.SetDock(controls, Dock.Top);
        panel.Children.Add(controls);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,6) };
        DockPanel.SetDock(status, Dock.Top);
        panel.Children.Add(status);
        var note = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,8),
            Text = "选择旧工作台 stations.db 可只读对照成交量和加权均价。补齐只更新主库。"
        };
        DockPanel.SetDock(note, Dock.Top);
        panel.Children.Add(note);
        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true };
        grid.Columns.Add(new DataGridTextColumn { Header = "来源", Binding = new Binding("Source"), Width = 78 });
        grid.Columns.Add(new DataGridTextColumn { Header = "中心所在星域", Binding = new Binding("Hub"), Width = 100 });
        grid.Columns.Add(new DataGridTextColumn { Header = "成交数量", Binding = new Binding("Volume") { StringFormat = "N0", TargetNullValue = "—" }, Width = 130 });
        grid.Columns.Add(new DataGridTextColumn { Header = "加权均价 ISK", Binding = new Binding("Price") { StringFormat = "N2", TargetNullValue = "—" }, Width = 145 });
        grid.Columns.Add(new DataGridTextColumn { Header = "采集时间（本地）", Binding = new Binding("Fetched"), Width = 165 });
        grid.Columns.Add(new DataGridTextColumn { Header = "缓存状态", Binding = new Binding("State"), Width = 100 });
        panel.Children.Add(grid);
        win.Content = panel;
        var pending = default(CancellationTokenSource);
        win.Closed += (_, _) => pending?.Cancel();
        LegacyRegionalHistory? legacy = null;
        void Render()
        {
            int days = period.SelectedItem is int value ? value : 30;
            var now = DateTimeOffset.UtcNow;
            var rows = services.Trade.CompareRegionalHistory(typeId, days, now);
            Dictionary<int, RegionalHistoryRow>? old = null;
            try { old = legacy?.Compare(days, now).ToDictionary(r => r.RegionId); }
            catch (Exception ex) when (ex is OverflowException or InvalidDataException)
            {
                legacy = null;
                legacyButton.Content = "对照旧库…";
                note.Text = "旧历史数据超出统计范围，已移除对照。";
            }
            static object Display(RegionalHistoryRow r, string source) => new
            {
                Source = source, r.Hub, r.Volume,
                Price = r.WeightedAveragePrice,
                Fetched = r.FetchedUnix.HasValue ? DateTimeOffset.FromUnixTimeSeconds(r.FetchedUnix.Value).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "—",
                State = r.StateLabel
            };
            var display = new List<object>();
            foreach (var row in rows)
            {
                display.Add(Display(row, "主库"));
                if (old != null) display.Add(Display(old[row.RegionId], "旧库"));
            }
            grid.ItemsSource = display;
            status.Text = $"主库 · 有效 {rows.Count(r => r.State == RegionalHistoryState.Available)} · 无成交 {rows.Count(r => r.State == RegionalHistoryState.NoTrades)} · 待补齐 {rows.Count(r => r.State is RegionalHistoryState.NotCached or RegionalHistoryState.Expired or RegionalHistoryState.InvalidTime)}";
        }
        period.SelectionChanged += (_, _) => Render();
        string defaultNote = note.Text;
        legacyButton.Click += async (_, _) =>
        {
            if (legacy != null)
            {
                legacy = null;
                note.Text = defaultNote;
                legacyButton.Content = "对照旧库…";
                Render();
                return;
            }
            var file = pickFile(win);
            if (file == null || !win.IsVisible) return;
            using var stop = new CancellationTokenSource();
            pending = stop;
            legacyButton.IsEnabled = refresh.IsEnabled = false;
            note.Text = "正在只读检查旧库和所选商品的历史…";
            try
            {
                var snapshot = await Task.Run(() => LegacyRegionalHistory.Load(file, typeId, stop.Token), stop.Token);
                if (!win.IsVisible) return;
                legacy = snapshot;
                Render();
                if (legacy == null) return;
                legacyButton.Content = "移除对照";
                note.Text = $"旧库 · {System.IO.Path.GetFileName(file)} · 只读快照，未写入主库或参与交易计算。时间未核验表示缺少采集记录。补齐只更新主库。";
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                legacy = null;
                if (win.IsVisible) note.Text = "旧库对照失败，未写入数据。"+PublicIntel.DisplayError(ex);
            }
            finally
            {
                pending = null;
                legacyButton.IsEnabled = refresh.IsEnabled = true;
            }
        };
        refresh.Click += async (_, _) =>
        {
            if (pending is not null) { pending.Cancel(); return; }
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            pending = timeout;
            legacyButton.IsEnabled = false;
            refresh.Content = "取消补齐";
            string? outcome = null;
            try
            {
                IProgress<string> progress = new Progress<string>(text => { if (pending == timeout) status.Text = text; });
                async Task Sync(CancellationToken ct)
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                    var result = await Task.Run(() => services.MarketSync.SyncRegionalHistoriesAsync(typeId, progress.Report, linked.Token), linked.Token);
                    outcome = $"五枢纽检查完成：共 {result.Requested} · 更新 {result.Updated} · 复用有效缓存 {result.Skipped}";
                }
                if (host == null) await Sync(timeout.Token);
                else
                {
                    await host.RunReadAsync($"补齐 {name} 五枢纽历史", (_, ct) => Sync(ct), resourceKey: $"regional-history:{typeId}");
                    outcome ??= "补齐未完成，已完成的记录已保存。";
                }
            }
            catch (OperationCanceledException) { outcome = "补齐已取消或超时；已完成的记录已保存。"; }
            catch (Exception ex) { outcome = "补齐中断，已完成的记录已保存。" + PublicIntel.DisplayError(ex); }
            finally
            {
                pending = null;
                legacyButton.IsEnabled = true;
                refresh.Content = "补齐主库历史";
                if (win.IsVisible) { Render(); status.Text = outcome ?? status.Text; }
            }
        };
        Render();
        return win;
    }

    private void ShowLogisticsRouteDialog()
    {
        LogisticsRouteGraph graph;
        try { graph = LogisticsRouteGraph.Load(_services.Db); }
        catch (Exception ex) { MessageBox.Show("无法读取主库星图：" + PublicIntel.DisplayError(ex), "任意星系路线"); return; }
        if (graph.SystemCount == 0)
        {
            MessageBox.Show("主库尚无星系与星门数据：请先在「设置与维护 → 设置」导入官方 SDE。", "任意星系路线");
            return;
        }
        var win = new Window
        {
            Title = "任意星系路线 · 主库SDE离线规划", Width = 820, Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this)
        };
        var panel = new DockPanel { Margin = new Thickness(12) };
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        TextBox Field(string label, string value, double width)
        {
            bar.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) });
            var box = new TextBox { Text = value, Width = width, VerticalAlignment = VerticalAlignment.Center }; bar.Children.Add(box); return box;
        }
        var origin = Field("起点", "", 130); var destination = Field("终点", "", 130);
        var avoid = Field("避让", "", 150); avoid.ToolTip = "星系全名或 ID，支持中英文逗号、顿号、分号分隔。";
        Dealer.SystemSuggestions.Route(origin,destination,avoid,graph.Systems);
        var fee = Field("每跳 ISK", "0", 80);
        var strategy = new ComboBox { ItemsSource = new[] { "最少跳数", "高安优先" }, SelectedIndex = 0, Width = 110, Margin = new Thickness(6, 0, 6, 0) };
        strategy.ToolTip = "高安优先先减少经过的非高安/未知星系，再比较跳数；高安按静态安全等级 0.45–1 判断。";
        bar.Children.Add(strategy);
        var calculate = new Button { Content = "计算路线", Margin = new Thickness(6, 0, 0, 0) };
        calculate.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle"); bar.Children.Add(calculate);
        DockPanel.SetDock(bar, Dock.Top); panel.Children.Add(bar);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) }; DockPanel.SetDock(status, Dock.Bottom); panel.Children.Add(status);
        string presetPath = System.IO.Path.Combine(_services.Config.DataDirectory, "logistics-routes.json");
        var savedBox = new ComboBox { Width = 390, Margin = new Thickness(0, 0, 6, 0), DisplayMemberPath = null };
        var savePreset = new Button { Content = "保存常用路线", Margin = new Thickness(0, 0, 6, 0) };
        var deletePreset = new Button { Content = "删除所选常用路线" };
        var presetBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        presetBar.Children.Add(new TextBlock { Text = "常用路线", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        presetBar.Children.Add(savedBox); presetBar.Children.Add(savePreset); presetBar.Children.Add(deletePreset);
        DockPanel.SetDock(presetBar, Dock.Top); panel.Children.Add(presetBar);
        List<LogisticsRoutePreset> presetRows = [];
        bool bindingPreset = false;
        string? presetError = null;
        void BindPresets()
        {
            bindingPreset = true;
            savedBox.ItemsSource = presetRows.ToList();
            savedBox.SelectedIndex = -1;
            bindingPreset = false;
        }
        try { presetRows = LogisticsRoutePreset.Read(presetPath); }
        catch (Exception ex) { presetError = PublicIntel.DisplayError(ex); }
        BindPresets();
        string lastSaveNote = "";
        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false };
        foreach (var (header, binding, format, width) in new[]
        {
            ("跳（起点0）", nameof(LogisticsHop.Step), "", 90), ("星系", nameof(LogisticsHop.Name), "", 220), ("星系 ID", nameof(LogisticsHop.SystemId), "", 110),
            ("安全区", nameof(LogisticsHop.Zone), "", 90), ("安全等级原值", nameof(LogisticsHop.Security), "0.00", 120)
        })
            grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(binding) { StringFormat = format }, Width = width });
        panel.Children.Add(grid); win.Content = panel;
        void Run()
        {
            try
            {
                if (!decimal.TryParse(fee.Text.Trim(), out decimal perHop) || perHop < 0) throw new ArgumentException("请输入非负每跳费用。");
                var excluded = graph.ParseAvoided(avoid.Text);
                bool preferHigh = strategy.SelectedIndex == 1;
                var shortest = graph.Route(origin.Text, destination.Text, false, excluded);
                var hops = preferHigh ? graph.Route(origin.Text, destination.Text, true, excluded) : shortest;
                if (hops.Count == 0)
                {
                    grid.ItemsSource = null; status.Text = "未找到可行路线：请检查起终点名称/ID，或避让星系是否切断了全部通路。";
                    return;
                }
                grid.ItemsSource = hops;
                int jumps = Math.Max(0, hops.Count - 1);
                string comparison = preferHigh ? $" · 较高安策略相比最少跳数多 {Math.Max(0, hops.Count - shortest.Count)} 跳" : "";
                status.Text = $"{jumps} 跳{comparison} · 单程运输费用 {perHop * jumps:N2} ISK · 含起终点：高安 {hops.Count(h => h.Zone == "高安")}，低安 {hops.Count(h => h.Zone == "低安")}，零安 {hops.Count(h => h.Zone == "零安")}，未知 {hops.Count(h => h.Zone == "未知")}。\n仅按主库静态安全等级与星门规划，不保证实时安全、建筑可达性或燃料。常用路线保存在主程序本地数据目录。";
                if (lastSaveNote.Length > 0) status.Text += "\n" + lastSaveNote;
                lastSaveNote = "";
            }
            catch (Exception ex) { grid.ItemsSource = null; status.Text = "无法计算：" + PublicIntel.DisplayError(ex); }
        }
        calculate.Click += (_, _) => { lastSaveNote = ""; Run(); };
        savedBox.SelectionChanged += (_, _) =>
        {
            if (bindingPreset || savedBox.SelectedItem is not LogisticsRoutePreset preset) return;
            origin.Text = preset.Origin; destination.Text = preset.Destination; avoid.Text = preset.Avoid; fee.Text = preset.Fee.ToString();
            strategy.SelectedIndex = preset.High ? 1 : 0;
            lastSaveNote = "已载入常用路线：" + preset;
            Run();
        };
        savePreset.Click += (_, _) =>
        {
            try
            {
                if (!decimal.TryParse(fee.Text.Trim(), out decimal perHop) || perHop < 0) throw new ArgumentException("请输入非负每跳费用。");
                if (string.IsNullOrWhiteSpace(origin.Text) || string.IsNullOrWhiteSpace(destination.Text)) throw new ArgumentException("保存前请填写起点与终点。");
                var excluded = graph.ParseAvoided(avoid.Text);
                var preset = new LogisticsRoutePreset(origin.Text.Trim(), destination.Text.Trim(), string.Join(", ", excluded.Order()), strategy.SelectedIndex == 1, perHop);
                presetRows = LogisticsRoutePreset.Update(presetPath, preset, false);
                BindPresets(); lastSaveNote = "已保存常用路线：" + preset; status.Text = lastSaveNote;
            }
            catch (Exception ex) { status.Text = "无法保存常用路线：" + PublicIntel.DisplayError(ex); }
        };
        deletePreset.Click += (_, _) =>
        {
            if (savedBox.SelectedItem is not LogisticsRoutePreset preset) { status.Text = "请先在下拉框选择要删除的常用路线；当前输入保留。"; return; }
            try
            {
                presetRows = LogisticsRoutePreset.Update(presetPath, preset, true);
                BindPresets(); lastSaveNote = ""; status.Text = "已删除常用路线：" + preset + "；当前输入保留。";
            }
            catch (Exception ex) { status.Text = "无法删除常用路线：" + PublicIntel.DisplayError(ex); }
        };
        status.Text = presetError is null ? "填写起终点后计算；可从常用路线载入，或把当前条件保存到主程序本地数据目录。" : "常用路线文件无法读取：" + presetError;
        win.ShowDialog();
    }

    private void ShowStargateRouteDialog()
    {
        if (_originCombo.SelectedItem is not HubInfo origin || _destCombo.SelectedItem is not HubInfo dest) return;
        if (!HubSystemIds.TryGetValue(origin.RegionId, out var fromSys) || !HubSystemIds.TryGetValue(dest.RegionId, out var toSys))
        {
            MessageBox.Show("当前起终点暂未映射中心星系 ID。", "提示");
            return;
        }

        var path = _services.Db.FindShortestStargateRoute(fromSys, toSys);
        if (path.Count == 0)
        {
            MessageBox.Show("未能计算星门路线：请先在「设置」页导入官方 SDE（含星系与星门数据）。", "星门路线");
            return;
        }

        var hops = Math.Max(0, path.Count - 1);
        var high = path.Count(s => s.Security >= 0.45);
        var low = path.Count(s => s.Security >= 0.05 && s.Security < 0.45);
        var nul = path.Count(s => s.Security < 0.05);

        var win = new Window
        {
            Title = $"星门路线 · {origin.ShortName} → {dest.ShortName}（{hops} 跳）",
            Width = 560,
            Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this)
        };
        var grid = new Grid { Margin = new Thickness(10) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var summary = new TextBlock
        {
            Text = $"共 {hops} 跳（含起终点 {path.Count} 星系） · 高安 {high} · 低安 {low} · 0.0 {nul}",
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(summary, 0);
        grid.Children.Add(summary);

        var dg = new DataGrid
        {
            AutoGenerateColumns = false,
            IsReadOnly = true,
            ItemsSource = path.Select((s, idx) => new { Index = idx, s.Name, Security = s.Security.ToString("F2"), s.SystemId }).ToList()
        };
        dg.Columns.Add(new DataGridTextColumn { Header = "跳数", Binding = new Binding("Index"), Width = 54 });
        dg.Columns.Add(new DataGridTextColumn { Header = "星系", Binding = new Binding("Name"), Width = 220 });
        dg.Columns.Add(new DataGridTextColumn { Header = "安全等级", Binding = new Binding("Security"), Width = 90 });
        dg.Columns.Add(new DataGridTextColumn { Header = "星系 ID", Binding = new Binding("SystemId"), Width = 110 });
        Grid.SetRow(dg, 1);
        grid.Children.Add(dg);
        win.Content = grid;
        win.ShowDialog();
    }

    private async Task FetchSelectedHistoryAsync()
    {
        if (_grid.SelectedItem is not TradeOpportunity opp || _destCombo.SelectedItem is not HubInfo dest)
        {
            MessageBox.Show("请先在表格中选中一项商品。", "提示");
            return;
        }
        bool updated=false;
        await _host.RunReadAsync($"更新 {opp.Name} 历史", async (p, ct) =>
        {
            p.Report(($"正在拉取 {dest.ShortName} 历史成交...", 40));
            var rows = await Task.Run(() => _services.MarketSync.SyncHistoryAsync(dest.RegionId, opp.TypeId, ct), ct);
            updated=true;
            p.Report(($"已更新 {rows.Count} 天历史", 100));
        }, resourceKey: $"history:{dest.RegionId}:{opp.TypeId}");
        if(updated && _scan == null && ReferenceEquals(_grid.SelectedItem,opp) && ReferenceEquals(_destCombo.SelectedItem,dest))
            await ScanAsync(updateHistory:false);
        else UpdateInlineDetail();
    }

    private void BuildManifestDialog()
    {
        if (_allRows.Count == 0) { MessageBox.Show("请先点击「扫描」。", "提示"); return; }
        if (_allRows.All(x=>x.IsListingPreview)) { MessageBox.Show("单件试算没有可核验的成交量。请先补齐成交历史。", "挂单估算"); return; }
        var strategy = _strategyCombo.SelectedIndex switch
        {
            1 => ManifestStrategy.CargoDensityFirst,
            2 => ManifestStrategy.SafeLiquidityFirst,
            3 => ManifestStrategy.RoiFirst,
            4 => ManifestStrategy.MarginalDensityFirst,
            _ => ManifestStrategy.ProfitFirst
        };
        var mode = _allRows[0].ListingMode ? "挂单估算，未确认成交" : "即时撮合";
        _lastManifest = TradeEngine.BuildManifest(_allRows, ReadParams(), strategy);
        var preview = string.Join("\n", _lastManifest.Select(m =>
            $"{m.Name} x{m.Quantity:N0} | 成本 {m.TotalCost:N0} | 净利 {m.NetProfit:N0} ISK | {m.TotalVolume:N1} m³"));
        MessageBox.Show(
            string.IsNullOrEmpty(preview) ? "没有可装货商品，请检查成交历史、报价时效、两站同步、预算和货舱限制。" : preview,
            $"{mode} · 装货清单（{_strategyCombo.SelectedItem} · {_lastManifest.Count} 项）");
    }

    private static double Number(TextBox box,string field,bool integer=false)
    {
        var text=box.Text.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(text,@"\A(?:[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+)?(?:\.[0-9]+)?\z") ||
            !decimal.TryParse(text,System.Globalization.NumberStyles.Number,System.Globalization.CultureInfo.InvariantCulture,out var value) ||
            integer && (value>int.MaxValue || value!=decimal.Truncate(value)))
            throw new ArgumentException(field+(integer?"请输入非负整数。":"请输入非负数，千位用逗号分隔。"));
        return (double)value;
    }

    private static TextBlock Lbl(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center };
}
