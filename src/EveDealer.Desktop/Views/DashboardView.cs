using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0 首页概览（desktop/dealer_ui/dashboard.py）：
/// 顶部工作台工具条、可自定义布局的 5 张指标卡、个人资产趋势画布（7/30/90 天）、
/// 6 项快捷入口栏与底部 8 标签页数据明细。
/// </summary>
public sealed class DashboardView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;
    private readonly string _prefsPath;

    // 顶部栏控件
    private readonly TextBlock _infoText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(15, 0, 0, 0)
    };
    private readonly CheckBox _hiddenCheck = new()
    {
        Content = "隐藏金额",
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(8, 0, 4, 0)
    };
    private readonly CheckBox _historyVisibleCheck = new()
    {
        Content = "显示趋势",
        IsChecked = true,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(8, 0, 4, 0)
    };

    // 指标卡片区
    private readonly UniformGrid _cardsGrid = new()
    {
        Rows = 1,
        Margin = new Thickness(0, 4, 0, 4)
    };
    private readonly List<MetricCardSlot> _cards = [];

    // 个人资产趋势区
    private readonly Border _trendSection = new()
    {
        Padding = new Thickness(4, 4, 4, 4)
    };
    private readonly RadioButton _days7Radio = new() { Content = "7 天", GroupName = "DashTrendDays", Margin = new Thickness(8, 0, 0, 0) };
    private readonly RadioButton _days30Radio = new() { Content = "30 天", GroupName = "DashTrendDays", IsChecked = true, Margin = new Thickness(8, 0, 0, 0) };
    private readonly RadioButton _days90Radio = new() { Content = "90 天", GroupName = "DashTrendDays", Margin = new Thickness(8, 0, 0, 0) };
    private readonly Canvas _trendCanvas = new()
    {
        Height = 120,

        ClipToBounds = true,
        Margin = new Thickness(0, 4, 0, 0)
    };

    // 8 个标签页提示与表格
    private readonly Dictionary<string, TextBlock> _hints = new();
    private readonly Dictionary<string, DataGrid> _tables = new();

    // 持久化偏好与缓存数据
    private DashboardPrefs _prefs = new();
    private bool _suppressPrefEvents;
    private IReadOnlyList<(string Date, double Value)> _trendSeries = [];
    private readonly List<Button> restrictedFeeds=[],intelShortcuts=[];
    internal void ShowIntel(bool visible)
    {
        foreach(var button in intelShortcuts)button.Visibility=_host is MainWindow {IntelBlocked:true}?Visibility.Collapsed:Visibility.Visible;
        foreach(var button in restrictedFeeds)button.Visibility=visible?Visibility.Visible:Visibility.Collapsed;
        if(visible && IsVisible)foreach(var update in _feedUpdates)_=update();
    }
    private readonly List<Func<Task>> _feedUpdates = [];
    private Window? _observedWindow;
    private CancellationTokenSource? _refreshCts;
    private bool _refreshInterrupted;
    private bool _hasRendered;
    private readonly StackPanel _notes=new();
    private List<TodoRow> _rawTodos=[];
    private OwnerDashboardData? _lastOwners;
    private bool _marketLoaded;
    private List<TradeOpportunity> _lastMarketRows=[];
    private static readonly TradeParams DefaultTrade = new();
    private (int Origin, int Destination, long Stamp) _marketRoute;
    private string _lastMarketSuffix="";
    private bool _lastMarketStale;
    private string? _marketError;
    private readonly ControlTemplate _cardTemplate = BuildMetricCardTemplate();
    internal int OwnerLoadCount {get;private set;}
    internal int MarketScanCount {get;private set;}
    internal int OwnerRenderCount {get;private set;}
    internal string FirstCardText=>_cards.Count>0?_cards[0].ValueText.Text:"";
    internal bool TrendVisible=>_trendSection.Visibility==Visibility.Visible;
    internal string InfoText=>_infoText.Text;
    internal bool HasRendered=>_hasRendered;
    internal void CancelPendingRefresh()=>CancelRefresh(markInterrupted:false);
    private sealed record OwnerDashboardData(IReadOnlyDictionary<(long,string),long> Times,IReadOnlyList<OverviewView.OverviewRow> Rows,
        int HandoverChecks,IReadOnlyList<IndustryJobRow> Jobs,IReadOnlyList<WealthSnapshotRow> Trend);

    private sealed class DashboardPrefs
    {
        public bool HideMoney { get; set; }
        public int TrendDays { get; set; } = 30;
        public bool ShowChart { get; set; } = true;
        public List<int> CardOrder { get; set; } = [0, 1, 2, 3, 4];
        public List<int> HiddenCards { get; set; } = [];
    }

    private sealed class MetricCardSlot
    {
        public required int Index { get; init; }
        public required string Label { get; init; }
        public required string RouteKey { get; init; }
        public required Button Button { get; init; }
        public required TextBlock ValueText { get; init; }
    }

    // 8 张表格的行数据模型
    public sealed record TodoRow(string Owner, string Action, string Target, string Time, string? RouteKey);
    public sealed record ProductionCandidateRow(string Product, string Cost, string NetRevenue, string Profit, string Roi);
    public sealed record MarketCandidateRow(int TypeId, string Name, string Ask, string Bid, string Qty, string NetProfit);
    public sealed record OwnerAssetRow(string Owner, string Wallet, string InventoryValue, string OrdersValue, string OpenOrders, string RunningJobs, string FreeBlueprints, string CapitalRatio);
    public sealed record StagnantRow(string Owner, string Item, string Qty, string UnchangedDays);
    public sealed record TransportPlanRow(string SavedAt, string Route, string Mode, string ItemCount, string Capital, string VolumeM3, string ExpectedProfit);
    public sealed record TypeRefRow(int TypeId, string Name, string NameEn);

    public DashboardView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        _prefsPath = System.IO.Path.Combine(_services.Config.DataDirectory, "dashboard-prefs.json");
        LoadPrefs();

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 顶部工具条
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 指标卡片区
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 个人资产趋势区
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 快捷入口栏
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 8 标签页 TabControl

        // 1. 顶部工具条（对照 desktop/dealer_ui/dashboard.py L21-28, L41）
        var topBar = new DockPanel
        {
            LastChildFill = true,
            Margin = new Thickness(4, 2, 4, 6)
        };
        var titleText = new TextBlock
        {
            Text = "综合驾驶舱",
            FontSize = 21,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(titleText, Dock.Left);
        topBar.Children.Add(titleText);

        _infoText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        DockPanel.SetDock(_infoText, Dock.Left);
        _infoText.TextTrimming = TextTrimming.CharacterEllipsis;

        var refreshBtn = new Button { Content = "重读缓存", Margin = new Thickness(6, 0, 0, 0) };
        refreshBtn.Click += (_, _) => RefreshStats();
        DockPanel.SetDock(refreshBtn, Dock.Right);
        topBar.Children.Add(refreshBtn);

        _hiddenCheck.Checked += OnPreferenceChanged;
        _hiddenCheck.Unchecked += OnPreferenceChanged;
        DockPanel.SetDock(_hiddenCheck, Dock.Right);
        topBar.Children.Add(_hiddenCheck);

        _historyVisibleCheck.Checked += OnPreferenceChanged;
        _historyVisibleCheck.Unchecked += OnPreferenceChanged;
        DockPanel.SetDock(_historyVisibleCheck, Dock.Right);
        topBar.Children.Add(_historyVisibleCheck);

        var layoutBtn = new Button { Content = "卡片布局", Margin = new Thickness(6, 0, 0, 0) };
        layoutBtn.Click += (_, _) => OpenLayoutDialog();
        DockPanel.SetDock(layoutBtn, Dock.Right);
        topBar.Children.Add(layoutBtn);
        topBar.Children.Add(_infoText);

        var header = new Border {Child=topBar,CornerRadius=new(6),BorderThickness=new(1,1,1,2),
            Padding=new(9,5,9,2),Margin=new(4,3,4,10),Background=new LinearGradientBrush(Color.FromRgb(230,241,255),Colors.White,0)};
        header.SetResourceReference(Border.BorderBrushProperty,"BorderBrushMain");
        Grid.SetRow(header,0);
        root.Children.Add(header);

        // 2. 指标卡片区（对照 desktop/dealer_ui/dashboard.py L29-40）
        (string Label, string RouteKey, Color Accent)[] cardDefs =
        [
            ("个人已知估值 · ISK", "overview", Color.FromRgb(0x38, 0xc5, 0xb1)),
            ("已知钱包 · ISK", "asset-wealth", Color.FromRgb(0x6d, 0xb6, 0xfa)),
            ("活跃个人订单", "routes", Color.FromRgb(0xde, 0xae, 0xff)),
            ("个人工业项目", "工业项目", Color.FromRgb(0xb3, 0xa1, 0xff)),
            ("待办与提醒", "overview", Color.FromRgb(0xec, 0xac, 0x53))
        ];

        for (var i = 0; i < cardDefs.Length; i++)
        {
            var def = cardDefs[i];
            var (btn, valText) = CreateMetricCardButton(def.Label, def.RouteKey, def.Accent);
            _cards.Add(new MetricCardSlot
            {
                Index = i,
                Label = def.Label,
                RouteKey = def.RouteKey,
                Button = btn,
                ValueText = valText
            });
        }
        ArrangeCards();
        Grid.SetRow(_cardsGrid, 1);
        root.Children.Add(_cardsGrid);

        // 3. 个人资产趋势区（对照 desktop/dealer_ui/dashboard.py L42-50）
        var trendStack = new StackPanel();
        var trendHeader = new DockPanel { LastChildFill = false };
        var trendTitle = new TextBlock
        {
            Text = "个人资产趋势  ·  仅统计所有角色估值完整的日期",
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(trendTitle, Dock.Left);
        trendHeader.Children.Add(trendTitle);

        _days90Radio.Checked += OnPreferenceChanged;
        _days30Radio.Checked += OnPreferenceChanged;
        _days7Radio.Checked += OnPreferenceChanged;
        DockPanel.SetDock(_days90Radio, Dock.Right);
        DockPanel.SetDock(_days30Radio, Dock.Right);
        DockPanel.SetDock(_days7Radio, Dock.Right);
        trendHeader.Children.Add(_days90Radio);
        trendHeader.Children.Add(_days30Radio);
        trendHeader.Children.Add(_days7Radio);

        trendStack.Children.Add(trendHeader);
        _trendCanvas.SetResourceReference(Panel.BackgroundProperty,"CardBgBrush");
        SizeChanged += (_,e) => _trendCanvas.Height = e.NewSize.Height < 560 ? 90 : 120;
        _trendCanvas.SizeChanged += (_, _) => RedrawTrendChart();
        trendStack.Children.Add(_trendCanvas);
        _trendSection.Child = trendStack;

        Grid.SetRow(_trendSection, 2);
        root.Children.Add(_trendSection);

        // 4. 快捷入口栏（对照 desktop/dealer_ui/dashboard.py L51-54）
        var linksBar = new WrapPanel { Margin = new Thickness(2, 4, 2, 6) };
        (string Text, string RouteKey)[] quickLinks =
        [
            ("导入 SDE", "设置"),
            ("蓝图实物", "instances"),
            ("生产规划", "tq/industry_plan"), ("精炼","tq/refining"), ("快捷估价","tq/appraisal"), ("行情","tq/market"),
            ("批量采购", "batch"),
            ("跨星域交易", "routes"),
            ("资产定位", "locations"), ("技能与槽位", "overview")
        ];
        foreach (var (text, routeKey) in quickLinks)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 5, 2) };
            b.Click += (_, _) => _host.NavigateTo(routeKey);
            linksBar.Children.Add(b);
        }
        var feeds = new WrapPanel { Margin = new Thickness(2,0,2,0) };
        foreach(var (text,key) in new[] { ("星图与跳跃","星图与跳跃"), ("定向扫描","定向扫描"), ("叛乱战役","叛乱") })
        {
            var shortcut = new Button { Content = text, Margin = new Thickness(2) };
            shortcut.Click += (_,_) => host.NavigateTo(key);
            feeds.Children.Add(shortcut);
            if(MainWindow.Restricted(key))restrictedFeeds.Add(shortcut);else intelShortcuts.Add(shortcut);
        }
        var api=services.Portal;
        void Feed<T>(string key,string label,string target,Func<Task<T>> load,Func<T,string> describe) where T:class
        {
            var button=new Button{Content=label+"  —",Margin=new(2)};
            button.Click+=(_,_)=>host.NavigateTo(target);
            feeds.Children.Add(button);
            restrictedFeeds.Add(button);
            async Task Update()
            {
                if(!button.IsVisible || Window.GetWindow(this)?.WindowState==WindowState.Minimized || PublicIntel.Testing)return;
                try
                {
                    if(PublicIntel.Cached<T>(key)==null)
                        try{await PublicIntel.Read<T>(key,diskOnly:true);}catch(FileNotFoundException){}
                    if(PublicIntel.Cached<T>(key) is {} cache)button.Content=label+"  "+describe(cache.Value);
                    if(!IsVisible)return;
                    var data=await PublicIntel.Read(key,load);
                    button.Content=label+"  "+describe(data);
                    button.ToolTip="打开"+target;
                }
                catch(Exception e){button.ToolTip=PublicIntel.DisplayError(e);button.Content=label+"  "+(PublicIntel.Cached<T>(key) is {} old?describe(old.Value)+" · 缓存":"暂不可用");}
            }
            _feedUpdates.Add(Update);
            Loaded+=(_,_)=>_=Update();
            refreshBtn.Click+=(_,_)=>_=Update();
        }
        Feed("fw_overview","本机 24h 易手","势力战争",api.FetchOverviewAsync,x=>$"{x.Summary.Sum(f=>f.Captured24h)}  ·  {x.UpdatedAt.LocalDateTime:HH:mm}");
        Feed("incursions","入侵","萨沙入侵",api.FetchIncursionsAsync,x=>$"{x.Items.Count}  ·  {x.UpdatedAt.LocalDateTime:HH:mm}");
        Loaded+=(_,_)=>{
            AttachObservedWindow();pulse.IsEnabled=_observedWindow is { IsActive:true, WindowState:not WindowState.Minimized };ExpireSlots();
            if(_refreshInterrupted){_refreshInterrupted=false;_=RefreshStatsAsync();}
        };
        ShowIntel(host is MainWindow {IntelVisible:true});
        pulse.Tick+=(_,_)=>{nextFeedResume=DateTime.UtcNow.AddMinutes(2);foreach(var update in _feedUpdates.ToArray())_=update();ExpireSlots();};
        Unloaded+=(_,_)=>{pulse.Stop();CancelRefresh(markInterrupted:true);DetachObservedWindow();};
        var shortcuts = new StackPanel();
        shortcuts.Children.Add(linksBar);
        shortcuts.Children.Add(feeds);
        summary.SetResourceReference(ForegroundProperty,"TextMutedBrush");
        shortcuts.Children.Add(summary);
        Grid.SetRow(shortcuts, 3);
        root.Children.Add(shortcuts);

        // 5. 底部 8 标签页 TabControl（对照 desktop/dealer_ui/dashboard.py L55-75）
        var tabs = new TabControl { Margin = new Thickness(2, 0, 2, 2) };
        var noteHint=new TextBlock{Margin=new Thickness(6,5,6,5),TextWrapping=TextWrapping.Wrap};
        noteHint.SetResourceReference(TextBlock.ForegroundProperty,"TextMutedBrush");
        _hints["notes"]=noteHint;
        tabs.Items.Add(new TabItem{Header="待办",Content=new ScrollViewer{
            Content=new StackPanel{Children={noteHint,_notes}},VerticalScrollBarVisibility=ScrollBarVisibility.Auto}});
        AddTab(tabs, "rank", "生产候选",
        [
            ("产品", nameof(ProductionCandidateRow.Product), 220),
            ("成本", nameof(ProductionCandidateRow.Cost), 130),
            ("税费后收入", nameof(ProductionCandidateRow.NetRevenue), 130),
            ("预计利润", nameof(ProductionCandidateRow.Profit), 130),
            ("回报率", nameof(ProductionCandidateRow.Roi), 100)
        ], "请在利润排行中扫描产品，按预计利润展示正收益候选");
        AddTab(tabs, "market", "贸易候选",
        [
            ("商品", nameof(MarketCandidateRow.Name), 240),
            ("采购价", nameof(MarketCandidateRow.Ask), 130),
            ("卖出价", nameof(MarketCandidateRow.Bid), 130),
            ("数量上限", nameof(MarketCandidateRow.Qty), 110),
            ("预计净利", nameof(MarketCandidateRow.NetProfit), 140)
        ]);
        AddTab(tabs, "owners", "资产与资金",
        [
            ("角色或军团", nameof(OwnerAssetRow.Owner), 160),
            ("钱包", nameof(OwnerAssetRow.Wallet), 125),
            ("库存估值", nameof(OwnerAssetRow.InventoryValue), 125),
            ("在售估值", nameof(OwnerAssetRow.OrdersValue), 125),
            ("订单", nameof(OwnerAssetRow.OpenOrders), 75),
            ("工业项目", nameof(OwnerAssetRow.RunningJobs), 85),
            ("未见占用蓝图", nameof(OwnerAssetRow.FreeBlueprints), 110),
            ("资金占用率", nameof(OwnerAssetRow.CapitalRatio), 100)
        ]);
        AddTab(tabs, "stagnant", "积压观察",
        [
            ("所属", nameof(StagnantRow.Owner), 140),
            ("物品", nameof(StagnantRow.Item), 240),
            ("数量", nameof(StagnantRow.Qty), 110),
            ("未变天数", nameof(StagnantRow.UnchangedDays), 110)
        ], "自本版首次同步起，比较各次同步的库存总量。列出连续 30 天以上数量未变的前 500 项，期间交易可能未被观测。");
        AddTab(tabs, "plans", "运输计划",
        [
            ("保存时间", nameof(TransportPlanRow.SavedAt), 120),
            ("路线", nameof(TransportPlanRow.Route), 200),
            ("模式", nameof(TransportPlanRow.Mode), 100),
            ("物品种类", nameof(TransportPlanRow.ItemCount), 90),
            ("资金", nameof(TransportPlanRow.Capital), 130),
            ("体积 m³", nameof(TransportPlanRow.VolumeM3), 110),
            ("预计利润", nameof(TransportPlanRow.ExpectedProfit), 130)
        ], "最近 50 份装货方案 · 双击查看历史清单，出发前请刷新行情");
        AddTab(tabs, "favorites", "我的收藏",
        [
            ("类型 ID", nameof(TypeRefRow.TypeId), 110),
            ("名称", nameof(TypeRefRow.Name), 240),
            ("英文名", nameof(TypeRefRow.NameEn), 260)
        ], "在物品页收藏商品或打开蓝图计算，双击此处记录返回物品页");
        AddTab(tabs, "recent", "最近查看",
        [
            ("类型 ID", nameof(TypeRefRow.TypeId), 110),
            ("名称", nameof(TypeRefRow.Name), 240),
            ("英文名", nameof(TypeRefRow.NameEn), 260)
        ], "在物品页收藏商品或打开蓝图计算，双击此处记录返回物品页");

        Grid.SetRow(tabs, 4);
        root.Children.Add(tabs);

        ApplyPrefsToControls();
        noteHint.Text="正在读取本地待办…";
        Content = root;
    }

    readonly System.Windows.Threading.DispatcherTimer pulse=new(){Interval=TimeSpan.FromMinutes(2)};
    readonly TextBlock summary=new(){Margin=new(4),TextWrapping=TextWrapping.Wrap};
    void AttachObservedWindow()
    {
        var window=Window.GetWindow(this);
        if(ReferenceEquals(window,_observedWindow))return;
        DetachObservedWindow();
        _observedWindow=window;
        if(window!=null)
        {
            window.StateChanged+=ObservedWindowStateChanged;
            window.Activated+=ObservedWindowStateChanged;
            window.Deactivated+=ObservedWindowStateChanged;
        }
    }
    void DetachObservedWindow()
    {
        if(_observedWindow!=null)
        {
            _observedWindow.StateChanged-=ObservedWindowStateChanged;
            _observedWindow.Activated-=ObservedWindowStateChanged;
            _observedWindow.Deactivated-=ObservedWindowStateChanged;
        }
        _observedWindow=null;
    }
    DateTime nextFeedResume=DateTime.UtcNow.AddMinutes(2);
    void ObservedWindowStateChanged(object? sender,EventArgs e)
    {
        bool wasRunning=pulse.IsEnabled;
        pulse.IsEnabled=_observedWindow is { IsActive:true, WindowState:not WindowState.Minimized };
        if (pulse.IsEnabled && _refreshInterrupted) RefreshStats();
        if(pulse.IsEnabled)ExpireSlots();
        if(wasRunning || DateTime.UtcNow<nextFeedResume)return;
        if(PublicIntel.Testing || !pulse.IsEnabled || !IsVisible)return;
        nextFeedResume=DateTime.UtcNow.AddMinutes(2);
        foreach(var update in _feedUpdates.ToArray())_=update();
    }
    void CancelRefresh(bool markInterrupted)
    {
        version++;
        var previous=_refreshCts;
        _refreshCts=null;
        if(previous!=null && markInterrupted)_refreshInterrupted=true;
        try{previous?.Cancel();}catch(ObjectDisposedException){}
    }
    long expiry,marketUntil;
    string staleSummary="";
    void ExpireSlots()
    {
        if(!_lastMarketStale && marketUntil>0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds()>marketUntil)
        {
            _lastMarketStale=true;
            _lastMarketRows=[];
            _lastMarketSuffix=" · 暂停推荐";
            RenderMarket(_prefs.HideMoney);
        }
        if(expiry>0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds()>=expiry)
        {
            summary.Text=staleSummary;
            expiry=0;
        }
    }
    int version;
    internal void RefreshAfterSync()
    {
        if (!IsLoaded || _observedWindow is { IsActive:false } or { WindowState:WindowState.Minimized })
        {
            _refreshInterrupted=true;
            return;
        }
        RefreshStats();
    }
    public async void RefreshStats()=>await RefreshStatsAsync();
    internal async Task RefreshStatsAsync(Func<CancellationToken,Task>? beforeOwnerLoad=null)
    {
        var previous=_refreshCts;
        try{previous?.Cancel();}catch(ObjectDisposedException){}
        using var source=new CancellationTokenSource();
        _refreshCts=source;
        _refreshInterrupted=false;
        try{
        var cancel=source.Token;
        var generation=++version;
        expiry=0;
        if(!_hasRendered)summary.Text="正在读取本地快照…";
        var originId = _services.Config.DefaultOriginRegion;
        var destId = _services.Config.DefaultDestinationRegion;
        var (originStamp,destStamp,marketStaleOrMissing)=UpdateNotes(originId,destId);
        var pairStamp=Math.Min(originStamp,destStamp);

        // Tab 3: 贸易候选（实时扫描本地已同步双站快照）
        bool marketSucceeded=false;
        List<TradeOpportunity> rawMarket=[];
        string suffix="";
        string? marketError=null;
        try
        {
            MarketScanCount++;
            if(!marketStaleOrMissing)
            {
                var scan = await Task.Run(()=>_services.Trade.Scan(originId,destId,DefaultTrade,"",cancel),cancel);
                if(generation!=version||cancel.IsCancellationRequested)return;
                if(scan.Opportunities.Count>0){rawMarket=scan.Opportunities.Take(5).ToList();suffix=" · 即时成交估算";}
                else suffix=" · "+scan.SummaryText;
            }
            else suffix=" · 暂停推荐";
            marketSucceeded=true;
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){return;}
        catch(Exception ex){marketError=ex.Message;}
        if(generation!=version||cancel.IsCancellationRequested)return;
        _marketRoute=(originId,destId,marketStaleOrMissing ? 0 : pairStamp);
        if(marketSucceeded)
        {
            marketUntil=Math.Min(originStamp+MarketFreshness.CurrentSeconds(originId),destStamp+MarketFreshness.CurrentSeconds(destId));
            if(DateTimeOffset.UtcNow.ToUnixTimeSeconds()>marketUntil){marketStaleOrMissing=true;rawMarket=[];suffix=" · 暂停推荐";}
            _marketLoaded=true;_lastMarketRows=rawMarket;_lastMarketSuffix=suffix;_lastMarketStale=marketStaleOrMissing;
        }
        else {_lastMarketRows=[];_lastMarketSuffix="";_lastMarketStale=true;}
        _marketError=marketError;
        RenderMarket(_prefs.HideMoney);

        // Tab 4: 资产与资金
        _hints["owners"].Text = "资金占用率 =（库存估值 + 在售估值）÷（库存估值 + 在售估值 + 钱包）。个人估值不完整或总额不为正时不计算。军团只统计库存。";
        try
        {
            if(beforeOwnerLoad!=null)await beforeOwnerLoad(cancel);
            var store=_services.Characters;
            OwnerLoadCount++;
            var owners=await Task.Run(()=>{
                cancel.ThrowIfCancellationRequested();
                var pilots=_services.Db.ListPilots();
                var times=store.SnapshotTimes();
                cancel.ThrowIfCancellationRequested();
                var jobs=store.GetIndustryJobs();
                var snapshot=OverviewView.BuildOverviewSnapshot(_services,pilots,times,jobs);
                cancel.ThrowIfCancellationRequested();
                var trend=store.GetWealthSnapshots(days:90);
                cancel.ThrowIfCancellationRequested();
                return new OwnerDashboardData(times,snapshot.Rows,snapshot.Notes.Count(x=>x.Event=="待核对交付"),
                    jobs.Where(j=>j.OwnerType=="character" && j.Status is "active" or "ready" or "paused").ToArray(),trend);
            },cancel);
            if(version!=generation||cancel.IsCancellationRequested)return;
            _lastOwners=owners;
            _infoText.ToolTip=null;
            RenderOwnerData();
            _hasRendered=true;
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){return;}
        catch(Exception e)
        {
            if(version!=generation||cancel.IsCancellationRequested)return;
            var failure="汇总刷新失败 · "+e.Message;
            if(!_hasRendered)summary.Text=failure;
            else{_infoText.Text="上次有效数据 · "+failure;_infoText.ToolTip=e.ToString();}
        }
        }finally{if(ReferenceEquals(_refreshCts,source))_refreshCts=null;}
    }

    private void SetRows<T>(string key,List<T> rows)
    {
        var table=_tables[key];
        if(table.ItemsSource is not List<T> previous || !previous.SequenceEqual(rows))
            table.ItemsSource=rows;
    }

    private (long Origin,long Destination,bool Stale) UpdateNotes(int originId,int destId)
    {
        var hide = _prefs.HideMoney;

        var (sdeBuild,hasTypes,originStamp,destStamp,personalCount)=_services.Db.DashboardStatus(originId,destId);
        _infoText.Text = $"SDE {sdeBuild}  ·  已登录 {personalCount}";
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var marketStaleOrMissing = MarketFreshness.Hub(originId,originStamp,nowUnix)!=QuoteState.Current
            || MarketFreshness.Hub(destId,destStamp,nowUnix)!=QuoteState.Current;

        var rawTodos = new List<TodoRow>();
        if (!hasTypes)
            rawTodos.Add(new TodoRow("设置与维护", "请先导入 SDE", "设置", "", "设置"));
        if (personalCount == 0)
            rawTodos.Add(new TodoRow("角色", "登录后请在角色中心手动刷新数据", "可先使用离线工具", "", "overview"));
        if (marketStaleOrMissing)
            rawTodos.Add(new TodoRow("设置与维护", "路线行情待刷新", "跨星域交易", "—", "routes"));
        _rawTodos=rawTodos;

        // 首次进入先显示占位；后续刷新保留上次成功指标，直到新结果就绪。
        if(_cards.Count>4)_cards[4].ValueText.Text=rawTodos.Count.ToString();
        // Tab 1: 待办
        _hints["notes"].Text = rawTodos.Count > 0
            ? "本地缓存 · 可在角色与军团总览记录资产快照"
            : "暂无待办事项";
        RenderNotes(hide);

        return (originStamp,destStamp,marketStaleOrMissing);
    }

    private void RenderNotes(bool hide)
    {
        // At most three local reminders. Keep keyboard navigation without loading a data grid at startup.
        var rows=hide?_rawTodos.Select(r=>new TodoRow("—",r.Action,"—","—",r.RouteKey)).ToList():_rawTodos;
        if(_notes.Tag is List<TodoRow> old && old.SequenceEqual(rows))return;
        _notes.Children.Clear();
        foreach(var row in rows)
        {
            var button=new Button{Content=hide?row.Action:$"{row.Owner}　·　{row.Action}　　{row.Target}",
                Margin=new Thickness(4,2,4,2),HorizontalContentAlignment=HorizontalAlignment.Left};
            button.Click+=(_,_)=>_host.NavigateTo(row.RouteKey??"overview");
            _notes.Children.Add(button);
        }
        _notes.Tag=rows;
    }

    private string DescribeRoute()
    {
        var (origin, destination, stamp) = _marketRoute;
        static string Name(int id) => AppConfig.Hubs.TryGetValue(id, out var hub) ? hub.Name : id.ToString();
        var text = $"{Name(origin)} → {Name(destination)} · {DefaultTrade.Cash:N0} ISK / {DefaultTrade.Cargo:N0} m³ · 运费 {DefaultTrade.FreightPerM3:G}/m³ · 滑点 {DefaultTrade.SlippagePercent:G}%";
        return stamp > 0 ? text + $" · ESI {DateTimeOffset.FromUnixTimeSeconds(stamp).ToLocalTime():MM-dd HH:mm}" : text;
    }

    private void RenderMarket(bool hide)
    {
        if(!_tables.ContainsKey("market") || _marketRoute == default)return;
        var error=_marketError;
        string Money(double value)=>hide?"••••":value.ToString("N0");
        if(_marketLoaded)SetRows("market",_lastMarketRows.Select(o=>new MarketCandidateRow(
            o.TypeId,o.Name,Money(o.AvgAsk),Money(o.AvgBid),o.Quantity.ToString("N0"),Money(o.NetProfit))).ToList());
        _hints["market"].Text=(_lastMarketStale?"行情待刷新 · ":"")+(hide?"当前路线":DescribeRoute())+_lastMarketSuffix+
            (error==null?"":" · 刷新失败："+error);
    }

    // Pure display changes reuse the last successful raw snapshot; no trade scan or owner aggregation runs here.
    private void RenderOwnerData()
    {
        if(_lastOwners is not {} data)return;
        OwnerRenderCount++;
        var hide=_prefs.HideMoney;
        string Money(double? value)=>hide?"••••":(value.HasValue?value.Value.ToString("N0"):"—");
        var rows=data.Rows;
        var people=rows.Where(x=>!x.IsCorporation).ToList();
        var inventories=people.Where(x=>x.HasAssetValue).ToList();
        var wallets=people.Where(x=>x.KnownCash).ToList();
        var orders=people.Where(x=>x.KnownOrders).ToList();
        var jobs=people.Where(x=>x.KnownJobs).ToList();
        _cards[0].ValueText.Text=Money(inventories.Count+wallets.Count+orders.Count==0?null:people.Sum(x=>x.TotalValue));
        _cards[1].ValueText.Text=Money(wallets.Count==0?null:wallets.Sum(x=>x.Cash));
        _cards[2].ValueText.Text=orders.Count==0?"—":orders.Sum(x=>x.Orders).ToString();
        _cards[3].ValueText.Text=jobs.Count==0?"—":jobs.Sum(x=>x.RunningJobs).ToString();
        SetRows("owners",rows.Select(x=>new OwnerAssetRow(
            x.ScopeLabel+" · "+x.Name,Money(x.KnownCash?x.Cash:null),
            Money(x.HasAssetValue?x.AssetsValue:null),Money(x.KnownOrders?x.OrdersValue:null),
            x.KnownOrders?x.Orders.ToString():"—",x.RunningText,x.FreeText,
            hide?"••••":x.CapitalRatioText)).ToList());
        var active=people.Find(x=>x.OwnerId==_host.ActiveCharacterId);
        var slots="技能与槽位未同步";
        if(active!=null && active.Skills.Count>0)
        {
            var stamp=data.Times.GetValueOrDefault((active.OwnerId,"jobs"));
            var used=data.Jobs.Where(x=>x.OwnerId==active.OwnerId).DistinctBy(x=>x.JobId).ToList();
            bool fresh=DateTimeOffset.UtcNow.ToUnixTimeSeconds()-stamp is >=0 and <300 && used.All(x=>x.ActivityId is 1 or 3 or 4 or 5 or 7 or 8 or 9 or 11);
            expiry=0;
            if(fresh)expiry=stamp+300;
            string Free(int a,int b,params int[] types)
            {
                var total=1+active.Skills.GetValueOrDefault(a)+active.Skills.GetValueOrDefault(b);
                return (fresh?Math.Max(0,total-used.Count(x=>types.Contains(x.ActivityId))).ToString():"?")+"/"+total;
            }
            slots=$"{active.Name}  工业 {active.IndustrySkillText}  ·  制造 {Free(3387,24625,1)}  科研 {Free(3406,24624,3,4,5,7,8)}  反应 {Free(45748,45749,9,11)}"+(fresh?"":"  ·  任务过期或未确认");
        }
        else expiry=0;
        var latest=data.Times.Where(x=>x.Key.Item2=="assets").Select(x=>x.Value).DefaultIfEmpty().Max();
        var stampText=latest>0?DateTimeOffset.FromUnixTimeSeconds(latest).LocalDateTime.ToString("MM-dd HH:mm"):"时间未知";
        var missing=people.Sum(x=>x.MissingPrices);
        var gap=missing>0?$" · {missing} 条缺价":"";
        summary.Text=$"库存 {Money(inventories.Count==0?null:inventories.Sum(x=>x.AssetsValue))} ISK · {inventories.Count}/{people.Count} 角色{gap} · {stampText}   |   待核对交付 {data.HandoverChecks}   |   {slots}";
        staleSummary=summary.Text.Replace(slots,"任务已过期 · 可用槽位未知");
        var showTrend=_prefs.ShowChart&&!hide;
        _trendSection.Visibility=showTrend?Visibility.Visible:Visibility.Collapsed;
        if(showTrend)
        {
            if(people.Count>0)
            {
                var ids=people.Select(x=>x.OwnerId).ToHashSet();
                _trendSeries=data.Trend.Where(x=>!x.Partial && ids.Contains(x.CharacterId)).GroupBy(x=>x.DateUtc).Where(g=>g.Count()==ids.Count).OrderBy(g=>g.Key)
                    .Select(g=>(g.Key,g.Sum(x=>x.TotalWealth))).ToList();
            }
            else _trendSeries=[];
            RedrawTrendChart();
        }
        else
        {
            _trendSeries=[];
            _trendCanvas.Children.Clear();
        }
    }

    private void ApplyDisplayPreferences()
    {
        var hide=_prefs.HideMoney;
        RenderNotes(hide);
        RenderMarket(hide);
        RenderOwnerData();
    }

    private (Button Button, TextBlock ValueText) CreateMetricCardButton(string label, string routeKey, Color accentColor)
    {
        var fgBrush = new SolidColorBrush(accentColor);
        var titleBlock = new TextBlock { Text = label, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        titleBlock.SetResourceReference(ForegroundProperty,"TextMutedBrush");
        var valueBlock = new TextBlock { Text = "—", FontSize = 21, FontWeight = FontWeights.SemiBold };
        var contentPanel = new StackPanel();
        contentPanel.Children.Add(new Border { Background = fgBrush, Height = 3, Width = 30,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,0,0,8) });
        contentPanel.Children.Add(titleBlock);
        contentPanel.Children.Add(new Viewbox { Child = valueBlock, StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left, Height = 32 });
        var btn = new Button
        {
            Content = contentPanel,
            Margin = new Thickness(4, 0, 4, 0),
            Padding = new Thickness(8, 10, 8, 10),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            Template = _cardTemplate
        };
        btn.Click += (_, _) => _host.NavigateTo(routeKey);
        return (btn, valueBlock);
    }

    private static ControlTemplate BuildMetricCardTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var borderFactory = new FrameworkElementFactory(typeof(Border), "CardBd");
        borderFactory.SetResourceReference(Border.BackgroundProperty, "PanelBgBrush");
        borderFactory.SetResourceReference(Border.BorderBrushProperty,"BorderBrushMain");
        borderFactory.SetValue(Border.BorderThicknessProperty,new Thickness(1));
        borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));

        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        presenterFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        presenterFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenterFactory);

        template.VisualTree = borderFactory;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("CardBgBrush"), "CardBd"));
        template.Triggers.Add(hoverTrigger);

        return template;
    }

    private void ArrangeCards()
    {
        var expected = Enumerable.Range(0, _cards.Count).ToList();
        if (_prefs.CardOrder.Count != _cards.Count || !_prefs.CardOrder.OrderBy(x => x).SequenceEqual(expected))
            _prefs.CardOrder = expected;

        var hiddenSet = new HashSet<int>(_prefs.HiddenCards);
        var visibleIndices = _prefs.CardOrder.Where(i => !hiddenSet.Contains(i)).ToList();

        _cardsGrid.Children.Clear();
        _cardsGrid.Columns = Math.Max(1, visibleIndices.Count);
        _cardsGrid.Visibility = visibleIndices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var i in visibleIndices)
            _cardsGrid.Children.Add(_cards[i].Button);
    }

    private void OpenLayoutDialog()
    {
        var dialog = new Window
        {
            Title = "工作台卡片",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this)
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "AppBgBrush");

        var container = new StackPanel { Margin = new Thickness(12) };
        dialog.Content = container;

        void RenderRows()
        {
            container.Children.Clear();
            var hiddenSet = new HashSet<int>(_prefs.HiddenCards);
            foreach (var cardIndex in _prefs.CardOrder.ToList())
            {
                var rowGrid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var lbl = new TextBlock
                {
                    Text = _cards[cardIndex].Label,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                };
                Grid.SetColumn(lbl, 0);
                rowGrid.Children.Add(lbl);

                var upBtn = new Button { Content = "上移", Margin = new Thickness(2, 0, 2, 0), Padding = new Thickness(8, 3, 8, 3) };
                upBtn.Click += (_, _) =>
                {
                    MoveCard(cardIndex, -1);
                    RenderRows();
                };
                Grid.SetColumn(upBtn, 1);
                rowGrid.Children.Add(upBtn);

                var downBtn = new Button { Content = "下移", Margin = new Thickness(2, 0, 2, 0), Padding = new Thickness(8, 3, 8, 3) };
                downBtn.Click += (_, _) =>
                {
                    MoveCard(cardIndex, 1);
                    RenderRows();
                };
                Grid.SetColumn(downBtn, 2);
                rowGrid.Children.Add(downBtn);

                var isHidden = hiddenSet.Contains(cardIndex);
                var toggleBtn = new Button
                {
                    Content = isHidden ? "显示" : "隐藏",
                    Margin = new Thickness(2, 0, 0, 0),
                    Padding = new Thickness(8, 3, 8, 3)
                };
                toggleBtn.Click += (_, _) =>
                {
                    ToggleCardHidden(cardIndex);
                    RenderRows();
                };
                Grid.SetColumn(toggleBtn, 3);
                rowGrid.Children.Add(toggleBtn);

                container.Children.Add(rowGrid);
            }
        }

        RenderRows();
        dialog.ShowDialog();
    }

    private void MoveCard(int cardIndex, int delta)
    {
        var idx = _prefs.CardOrder.IndexOf(cardIndex);
        if (idx < 0) return;
        var target = Math.Clamp(idx + delta, 0, _prefs.CardOrder.Count - 1);
        if (target == idx) return;
        _prefs.CardOrder.RemoveAt(idx);
        _prefs.CardOrder.Insert(target, cardIndex);
        SavePrefs();
        ArrangeCards();
    }

    private void ToggleCardHidden(int cardIndex)
    {
        if (!_prefs.HiddenCards.Remove(cardIndex))
            _prefs.HiddenCards.Add(cardIndex);
        _prefs.HiddenCards.Sort();
        SavePrefs();
        ArrangeCards();
    }

    private void AddTab(TabControl tabs, string key, string title, (string Header, string BindingPath, double Width)[] columns, string? description=null)
    {
        var tab = new TabItem { Header = title };
        if(key=="owners")tab.Content=BuildTable(key,columns);
        else tab.AddHandler(Selector.SelectedEvent,new RoutedEventHandler((_,_)=>
        {
            if(tab.Content!=null)return;
            tab.Content=BuildTable(key,columns,description);
            if(key=="market")RenderMarket(_prefs.HideMoney);
        }));
        tabs.Items.Add(tab);
    }

    private Grid BuildTable(string key, (string Header, string BindingPath, double Width)[] columns, string? description=null)
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var hint = new TextBlock
        {
            Margin = new Thickness(6, 5, 6, 5),
            TextWrapping = TextWrapping.Wrap
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(hint, 0);
        grid.Children.Add(hint);
        if(description!=null)hint.Text=description;
        _hints[key] = hint;

        var table = new DataGrid { AutoGenerateColumns=false, IsReadOnly=true };
        foreach (var (header, bindingPath, width) in columns)
        {
            table.Columns.Add(new DataGridTextColumn
            {
                Header = header,
                Binding = new Binding(bindingPath){Mode=BindingMode.OneWay},
                Width = width
            });
        }
        table.MouseDoubleClick += (_, _) => ActivateTableRow(key);
        Grid.SetRow(table, 1);
        grid.Children.Add(table);
        _tables[key] = table;

        return grid;
    }

    private void ActivateTableRow(string key)
    {
        var selected = _tables[key].SelectedItem;
        if (selected is null) return;

        switch (key)
        {
            case "rank":
                _host.NavigateTo("利润排行");
                break;
            case "market":
                _host.NavigateTo("routes");
                break;
            case "favorites":
            case "recent":
                _host.NavigateTo("物品");
                break;
        }
    }

    private void RedrawTrendChart()
    {
        var w = Math.Max(300.0, _trendCanvas.ActualWidth);
        var h = Math.Max(90.0, _trendCanvas.ActualHeight);

        var cutoff = DateOnly.FromDateTime(DateTime.UtcNow.Date.AddDays(-(_prefs.TrendDays - 1))).ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
        var points = _prefs.HideMoney
            ? []
            : _trendSeries.Where(p => string.CompareOrdinal(p.Date, cutoff) >= 0).ToList();

        if(points.Count==0 && _trendCanvas.Children.Count==1 && _trendCanvas.Children[0] is TextBlock)return;
        _trendCanvas.Children.Clear();
        if (points.Count == 0)
        {
            var emptyText = new TextBlock
            {
                Text = "当前周期暂无全员完整估值",
                FontSize = 12
            };
            Canvas.SetLeft(emptyText, 18);
            Canvas.SetTop(emptyText, 24);
            _trendCanvas.Children.Add(emptyText);
            return;
        }

        var values = points.Select(p => p.Value).ToList();
        var hi = values.Max();
        var lo = values.Min();
        var span = Math.Abs(hi - lo) < 1e-9 ? 1.0 : hi - lo;

        var lineBrush = new SolidColorBrush(Color.FromRgb(0x42, 0xd2, 0xbc));
        var polyPoints = new PointCollection();
        Point lastPoint = default;
        for (var i = 0; i < points.Count; i++)
        {
            var x = 18.0 + (w - 36.0) * i / Math.Max(1, points.Count - 1);
            var y = h - 28.0 - (h - 60.0) * (values[i] - lo) / span;
            lastPoint = new Point(x, y);
            polyPoints.Add(lastPoint);
        }

        if (points.Count > 1)
        {
            _trendCanvas.Children.Add(new Polyline
            {
                Points = polyPoints,
                Stroke = lineBrush,
                StrokeThickness = 2
            });
        }

        var dot = new Ellipse { Width = 6, Height = 6, Fill = lineBrush };
        Canvas.SetLeft(dot, lastPoint.X - 3);
        Canvas.SetTop(dot, lastPoint.Y - 3);
        _trendCanvas.Children.Add(dot);

        var summary = new TextBlock
        {
            Text = $"ISK    最新 {values[^1]:N2}     最低 {lo:N2}     最高 {hi:N2}     {points.Count} 个全员完整估值日",
            FontSize = 12
        };
        Canvas.SetLeft(summary, 18);
        Canvas.SetTop(summary, 6);
        _trendCanvas.Children.Add(summary);

        var startDate = new TextBlock { Text = points[0].Date, FontSize = 11 };
        Canvas.SetLeft(startDate, 18);
        Canvas.SetTop(startDate, h - 20);
        _trendCanvas.Children.Add(startDate);

        var endDate = new TextBlock { Text = points[^1].Date, FontSize = 11 };
        Canvas.SetRight(endDate, 18);
        Canvas.SetTop(endDate, h - 20);
        _trendCanvas.Children.Add(endDate);
    }

    private void OnPreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressPrefEvents) return;
        _prefs.HideMoney = _hiddenCheck.IsChecked == true;
        _prefs.ShowChart = _historyVisibleCheck.IsChecked == true;
        _prefs.TrendDays = _days90Radio.IsChecked == true ? 90 : (_days7Radio.IsChecked == true ? 7 : 30);
        SavePrefs();
        if(_hasRendered)ApplyDisplayPreferences();
        else RefreshStats();
    }

    private void ApplyPrefsToControls()
    {
        _suppressPrefEvents = true;
        _hiddenCheck.IsChecked = _prefs.HideMoney;
        _historyVisibleCheck.IsChecked = _prefs.ShowChart;
        _days7Radio.IsChecked = _prefs.TrendDays == 7;
        _days30Radio.IsChecked = _prefs.TrendDays != 7 && _prefs.TrendDays != 90;
        _days90Radio.IsChecked = _prefs.TrendDays == 90;
        _suppressPrefEvents = false;
    }

    private void LoadPrefs()
    {
        if (!File.Exists(_prefsPath)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<DashboardPrefs>(File.ReadAllText(_prefsPath));
            if (loaded is not null)
            {
                _prefs = loaded;
                if (_prefs.TrendDays is not (7 or 30 or 90))
                    _prefs.TrendDays = 30;
                _prefs.CardOrder ??= [0, 1, 2, 3, 4];
                _prefs.HiddenCards ??= [];
            }
        }
        catch
        {
            _prefs = new DashboardPrefs();
        }
    }

    private void SavePrefs()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_prefsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(_prefsPath, JsonSerializer.Serialize(_prefs, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 忽略本地偏好写入失败，不影响主界面渲染
        }
    }
}
