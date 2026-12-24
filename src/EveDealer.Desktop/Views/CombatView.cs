using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Threading;
using System.Text.Json;
using System.Text.Json.Nodes;
using MaoshaPort.Common;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Incursion;
using EveDealer.Desktop.Services;
using static EveDealer.Desktop.Services.PublicIntel;
using static MaoshaPort.FactionWarfare.FactionWarfareInsights;
using static MaoshaPort.Incursion.IncursionInsights;

namespace EveDealer.Desktop.Views;

internal sealed partial class CombatView : UserControl
{
    readonly ICombatGateway gateway;
    readonly CombatRuntime runtime;
    readonly string route;
    readonly TextBlock status=new(){Margin=new(8),TextWrapping=TextWrapping.Wrap};
    readonly WrapPanel cards=new(), filters=new();
    readonly TextBlock noFlips = new() { Margin=new(8,0,0,0), VerticalAlignment=VerticalAlignment.Center, Visibility=Visibility.Collapsed };
    readonly TextBox search=new(){Width=150,ToolTip="中文、英文或星系 ID    Ctrl+F 搜索，Esc 清空"};
    readonly TextBlock matches = new() { Margin=new(6,0,6,0), VerticalAlignment=VerticalAlignment.Center };
    readonly CheckBox allColumns = new() { Content="全部列", Margin=new(6,0,0,0), VerticalAlignment=VerticalAlignment.Center };
    readonly Button reset = new() { Content="清除筛选", Margin=new(4,0,4,0), ToolTip="清空星系、战线和状态筛选，保留当前战役" };
    readonly ComboBox line=new(){ItemsSource=new[]{"全部战线","前线","指挥","后方"},SelectedIndex=0};
    readonly ComboBox state=new(){ItemsSource=new[]{"全部状态","争夺中","未争夺","可夺取","已夺取"},SelectedIndex=0};
    readonly ComboBox campaign=new(){MaxWidth=340};
    readonly DataGrid grid=Table(),extra=Table();
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(30)};
    FwSystemsResponse? war;
    FwInsurgencyResponse? rebellion;
    Dictionary<long,FwSystem> campaignLines = new();
    string range="24h";
    string? before;
    IncursionHistoryResponse? history;
    bool busy,refreshAgain;
    DateTime next;
    int detailVersion;
    Window? observedWindow;
    string? overviewSignature,campaignSignature,incursionSignature,flipsSignature;
    readonly Dictionary<long,Action> incursionClockRefreshers=new();
    internal int OverviewRenderCount {get;private set;}
    internal int CampaignRenderCount {get;private set;}
    internal int IncursionRenderCount {get;private set;}
    internal int FlipsRenderCount {get;private set;}
    internal int RowsRebindCount {get;private set;}
    internal bool IsBusy=>busy;
    internal string StatusText=>status.Text;
    internal string FilterQuery {get=>search.Text;set=>search.Text=value;}
    internal int VisibleRowCount=>grid.Items.Count;
    internal int DetailRowCount=>extra.Items.Count;
    internal string FirstIncursionCardText=>cards.Children.Count>0 && cards.Children[0] is Button {Content:StackPanel panel} && panel.Children.Count>1 && panel.Children[1] is TextBlock text?text.Text:"";
    internal long? SelectedRowId
    {
        get
        {
            if(grid.SelectedItem is not {} item)return null;
            var property=item.GetType().GetProperty("ID");
            return property?.GetValue(item) is long id?id:null;
        }
    }
    internal void SelectFirstVisibleRow()=>grid.SelectedIndex=0;
    internal void SortRows(string property,System.ComponentModel.ListSortDirection direction)=>grid.Items.SortDescriptions.Add(new System.ComponentModel.SortDescription(property,direction));
    internal (string Property,System.ComponentModel.ListSortDirection Direction)[] RowSorts=>grid.Items.SortDescriptions.Select(x=>(x.PropertyName,x.Direction)).ToArray();
    static string ContentSignature<T>(T data)
    {
        var node=JsonSerializer.SerializeToNode(data,JsonOptions.Default);
        if(node is JsonObject obj)obj.Remove("updated_at");
        return node?.ToJsonString()??"";
    }
    static DataGrid Table()=>new(){AutoGenerateColumns=true,IsReadOnly=true,CanUserAddRows=false,
        EnableRowVirtualization=true,EnableColumnVirtualization=true,RowHeight=30,Margin=new(0,5,0,0),SelectionMode=DataGridSelectionMode.Single};
    static Button Btn(string label,Action action)
    {
        var b=new Button{Content=label,Margin=new(3),Padding=new(10,5,10,5)};
        b.Click+=(_,_)=>action();
        return b;
    }
    internal CombatView(CcpCombatGateway api,IHostNavigator host,string route):this(api,host,route,CombatRuntime.Production()){}
    internal CombatView(ICombatGateway gateway,IHostNavigator host,string route,CombatRuntime runtime)
    {
        this.gateway=gateway;
        this.runtime=runtime;
        this.route=route;
        var root=new DockPanel{Margin=new(10)};
        Content=root;
        void Top(UIElement element){DockPanel.SetDock(element,Dock.Top);root.Children.Add(element);}
        var nav=new WrapPanel();
        foreach(var key in new[]{"势力战争","叛乱","萨沙入侵"})
        {
            var b=Btn(key=="势力战争"?"势力战争  /  战区":key,()=>host.NavigateTo(key));
            if(route==key){b.BorderBrush=Brushes.Turquoise;b.BorderThickness=new(0,0,0,3);b.FontWeight=FontWeights.Bold;}
            nav.Children.Add(b);
        }
        nav.Children.Add(Btn("刷新",()=>_=Refresh()));
        if(route!="叛乱" && gateway is CcpCombatGateway ccp)
        {
            var reports=Btn("统计本机战报",()=>_=ReadReports(ccp));
            reports.ToolTip="仅统计已导入的本地战报，按击杀编号去重。战区与当前入侵为近 24 小时，已结束入侵为本机观测区间。再次点击取消。";
            nav.Children.Add(reports);
            nav.Children.Add(reportStatus);
            Unloaded+=(_,_)=>reportRead?.Cancel();
        }
        var summaries=new StackPanel();
        summaries.Children.Add(comparisons);
        summaries.Children.Add(route=="势力战争" ? factions : cards);
        var cardScroll=new ScrollViewer{Content=summaries,MaxHeight=232,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        var overview = new Button { Margin = new(3) };
        void ShowOverview(bool show)
        {
            cardScroll.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            overview.Content = show ? "收起概览" : "展开概览";
        }
        overview.Click += (_,_) => ShowOverview(cardScroll.Visibility != Visibility.Visible);
        ShowOverview(true);
        nav.Children.Add(overview);
        status.VerticalAlignment = VerticalAlignment.Center;
        status.Margin = new(8,4,4,4);
        nav.Children.Add(status);
        Top(nav);
        Top(cardScroll);
        SizeChanged+=(_,e)=>{
            bool CompactHeight(Size size)=>size.Height<420 || (route=="势力战争" && size.Width<1000 && size.Height<680);
            if(e.PreviousSize.Height==0 || CompactHeight(e.PreviousSize)!=CompactHeight(e.NewSize))
                ShowOverview(!CompactHeight(e.NewSize));
            cardScroll.MaxHeight=Math.Clamp(ActualHeight*.42,105,route=="势力战争"?285:230);
            var available=Math.Max(180,Math.Floor(ActualWidth)-40);
            int across=route switch
            {
                "势力战争"=>available>=940?4:available>=454?2:1,
                "叛乱"=>available>=720?2:1,
                _=>Math.Clamp((int)(available/310),1,3)
            };
            if(route=="势力战争")
            {
                // Both grids stretch to the same scroll viewport, even at non-integer DPI.
                comparisons.Columns=available>=730?2:1;
                factions.Columns=across;
            }
            else
            {
                cards.ItemWidth=Math.Floor(available/across);
                foreach(var b in cards.Children.OfType<Button>())StretchCard(b);
            }
            if(route=="萨沙入侵")UpdateColumns();
            DockDetails();
            if (route!="萨沙入侵")
            {
                search.Width = ActualWidth < 700 ? 110 : 150;
                campaign.MinWidth = ActualWidth < 700 ? 170 : 220;
                UpdateColumns();
            }

        };
        filters.Margin = new(0,4,0,0);
        Top(filters);
        if(route!="萨沙入侵")
        {
            if(route=="叛乱")
            {
                campaign.MinWidth=220;
                campaign.Margin=new(0,0,8,0);
                filters.Children.Add(campaign);
                line.ToolTip="按 ESI 常规战区和本地星门推算，外围星系不分线";
            }
            filters.Children.Add(Choices(line));
            if(route=="势力战争") filters.Children.Add(Choices(state));
            filters.Children.Add(SortChoices());
            filters.Children.Add(new TextBlock{Text="  星系  ",VerticalAlignment=VerticalAlignment.Center});
            filters.Children.Add(search);
            filters.Children.Add(matches);
            filters.Children.Add(reset);
            reset.Click += (_,_) => { line.SelectedIndex=0; state.SelectedIndex=0; search.Clear(); };
            reset.Visibility = Visibility.Collapsed;
            matches.SetResourceReference(TextBlock.ForegroundProperty,"SignalBrush");
            System.Windows.Automation.AutomationProperties.SetName(search,"筛选星系");
            Dealer.SystemSuggestions.Attach(search,()=>
            {
                var selected=rebellion?.Campaigns.ElementAtOrDefault(campaign.SelectedIndex);
                var systems=war!=null?war.Systems.Select(x=>x.System):
                    (rebellion?.Campaigns??[]).Where(c=>selected==null || c==selected).SelectMany(c=>c.Systems).Select(x=>x.System);
                return Task.FromResult(new Dealer.SystemCatalog(systems.Select(s=>
                    new EveDealer.Core.Services.LogisticsRouteSystem(checked((int)s.Id),s.Name.Resolve(),s.Name.En,s.Security))));
            });
            PreviewKeyDown += (_,e) =>
            {
                if (e.Key==Key.F && Keyboard.Modifiers==ModifierKeys.Control)
                {
                    search.Focus();
                    search.SelectAll();
                    e.Handled=true;
                }
            };
            search.KeyDown+=(_,e)=>{
                if(e.Key==Key.Escape && search.Text.Length>0){search.Clear();e.Handled=true;}
            };
            search.TextChanged+=(_,_)=>Filter();
            line.SelectionChanged+=(_,_)=>Filter();
            state.SelectionChanged+=(_,_)=>Filter();
            campaign.SelectionChanged+=(_,_)=>{
                if (campaign.SelectedIndex < 0) return;
                MarkCampaign();
                Filter();
            };
            filters.Children.Add(allColumns);
            allColumns.Click += (_,_)=>{UpdateColumns();DockDetails();};
            grid.AutoGeneratedColumns += (_,_)=>UpdateColumns();
            if(route=="势力战争")
            {
                var span=new ComboBox{ItemsSource=new[]{"夺取 24h","夺取 7d"},SelectedIndex=0};
                span.SelectionChanged+=(_,_)=>{
                    range=span.SelectedIndex==1?"7d":"24h";
                    extra.Visibility=Visibility.Collapsed;
                    noFlips.Visibility=Visibility.Collapsed;
                    flipsSignature=null;
                    _=Refresh();
                };
                filters.Children.Add(Choices(span));
                noFlips.SetResourceReference(TextBlock.ForegroundProperty,"TextMutedBrush");
                filters.Children.Add(noFlips);
            }
        }
        else
        {
            filters.Children.Add(new TextBlock{Text="当前 24h / 历史观测期 · 双击详情   ",VerticalAlignment=VerticalAlignment.Center});
            filters.Children.Add(Btn("首页",()=>_=Page(null)));
            filters.Children.Add(Btn("下一页",()=>{if(before!=null)_=Page(before);}));
            search.ToolTip="入侵编号";
            filters.Children.Add(search);
            filters.Children.Add(Btn("查询编号",()=>{if(long.TryParse(search.Text,out var id)&&id>0)_=Detail(id);else status.Text="请输入正整数编号";}));
            filters.Children.Add(allColumns);
            allColumns.Click+=(_,_)=>UpdateColumns();
            grid.AutoGeneratedColumns+=(_,_)=>UpdateColumns();
            grid.MouseDoubleClick+=(_,_)=>{if(grid.SelectedItem is HistoryRow h)_=Detail(h.编号);};
        }
        if(route!="叛乱")
        {
            extra.Height=155;
            extra.Visibility=Visibility.Collapsed;
            DockPanel.SetDock(extra,Dock.Bottom);
            root.Children.Add(extra);
        }
        grid.RowHeight=44;
        grid.SizeChanged+=(_,e)=>{if(e.WidthChanged)FillColumns();};
        grid.AutoGeneratingColumn+=(_,e)=>{
            if(VisualColumn(e))return;
            if(e.Column is not DataGridTextColumn column)return;
            if(route=="萨沙入侵" && column.Binding is Binding historyField)
            {
                column.MinWidth=e.PropertyName switch
                {
                    "集结星系"=>110,"星域" or "星座"=>90,"状态"=>126,"主权"=>130,
                    "首次观测" or "发现结束"=>135,"观测间隔"=>96,"编号"=>62,_=>49
                };
                historyField.TargetNullValue="—";
                if(e.PropertyName is "首次观测" or "发现结束")historyField.StringFormat="yyyy-MM-dd HH:mm";
                var historyStyle=new Style(typeof(TextBlock),column.ElementStyle);
                historyStyle.Setters.Add(new Setter(VerticalAlignmentProperty,VerticalAlignment.Center));
                historyStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis));
                historyStyle.Setters.Add(new Setter(ToolTipProperty,new Binding("Text"){RelativeSource=RelativeSource.Self}));
                column.ElementStyle=historyStyle;
            }
            if (route=="叛乱" && column.Binding is System.Windows.Data.Binding progress)
            {
                column.Width = new DataGridLength(e.PropertyName switch
                {
                    "星系" => 85, "安等" => 44, "占领者" => 130, "ID" => 76,
                    "战线" => 46, "英文" => 94, "腐蚀等级" or "镇压等级" => 68,
                    _ => e.PropertyName.EndsWith("24h") ? 91 : 80
                }, DataGridLengthUnitType.Star);
                if (e.PropertyName.EndsWith("24h"))
                {
                    progress.TargetNullValue = "—";
                    progress.StringFormat = "{0:0.0#;-0.0#;0.0}";
                }
                if (e.PropertyName.Contains("百分比")) progress.StringFormat="{0:0.##}%";
                if(e.PropertyName.EndsWith("时间")){progress.StringFormat="MM-dd HH:mm";progress.TargetNullValue="—";}
            }
            if (route=="势力战争")
            {
                column.Width = new DataGridLength(e.PropertyName switch
                {
                    "星系" => 83, "安等" => 44, "占领者" or "拥有者" => 126, "进度百分比" => 92,
                    "战线" => 44, "状态" => 64, "星座" or "星域" => 78, "ID" => 76, _ => 95
                }, DataGridLengthUnitType.Star);
            }
            if (route!="萨沙入侵")
            {
                column.MinWidth = e.PropertyName switch
                {
                    "星系" => 74, "安等" or "战线" => 43, "占领者" or "拥有者" => 108,
                    "腐蚀时间" or "镇压时间"=>140, "ID" => 74, "状态" => 60, _ => e.PropertyName.EndsWith("24h") ? 89 : 65
                };
                var text = new Style(typeof(TextBlock), column.ElementStyle);
                text.Setters.Add(new Setter(VerticalAlignmentProperty,VerticalAlignment.Center));
                text.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(4,3,4,3)));
                text.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
                text.Setters.Add(new Setter(ToolTipProperty,new Binding("Text"){RelativeSource=RelativeSource.Self}));
                column.ElementStyle = text;
            }
            if(e.PropertyType==typeof(double)||e.PropertyType==typeof(int)||e.PropertyType==typeof(double?))
            {
                var style=new Style(typeof(TextBlock), column.ElementStyle);
                style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,TextAlignment.Right));
                style.Setters.Add(new Setter(TextBlock.PaddingProperty,new Thickness(6,3,6,3)));
                if(e.PropertyName=="安等")
                {
                    style.Setters.Add(new Setter(TextBlock.BackgroundProperty,new SolidColorBrush(Color.FromRgb(30,76,85))));
                    style.Setters.Add(new Setter(TextBlock.ForegroundProperty,Brushes.White));
                }
                column.ElementStyle=style;
                if(column.Binding is System.Windows.Data.Binding binding && e.PropertyType==typeof(double) && binding.StringFormat==null)
                    binding.StringFormat=e.PropertyName.Contains("百分比")?"{0:0.0}%":e.PropertyName.Contains("ISK")?"{0:N0}":"{0:0.0}";
            }
        };
        root.Children.Add(grid);
        timer.Tick+=(_,_)=>Tick();
        if(runtime.AutomaticTimers)
        {
            Loaded+=(_,_)=>{AttachWindow();WindowStateChanged(null,EventArgs.Empty);};
            Unloaded+=(_,_)=>{timer.Stop();DetachWindow();};
        }
    }
    void UpdateColumns()
    {
        bool compact = ActualWidth < 910;
        bool full=allColumns.IsChecked==true;
        grid.FrozenColumnCount = compact && full && grid.Columns.Count>0 ? 1 : 0;
        foreach(var column in grid.Columns.OfType<DataGridTextColumn>())
        {
            if(column.Binding is not Binding binding)continue;
            var name=binding.Path.Path;
            bool show=full || name switch
            {
                "星域" or "星座" when route=="萨沙入侵"=>ActualWidth>=1170,
                "首次观测" or "发现结束"=>ActualWidth>=1040,
                "编号"=>ActualWidth>=1300,
                "主权"=>ActualWidth>=780,
                "母舰"=>ActualWidth>=660,
                "ID" or "英文" or "星域" or "星座" or "腐蚀时间" or "镇压时间" or "战役编号" or
                    "腐蚀等级" or "镇压等级" or "战役" => false,
                "拥有者"=>route=="势力战争" && !compact,
                "状态" when route=="叛乱"=>false,
                "腐蚀变化24h" or "镇压变化24h" or "变化24h" or "击杀24h"=>ActualWidth>=700,
                "占领者"=>ActualWidth>=565,
                _=>true
            };
            column.Visibility=show?Visibility.Visible:Visibility.Collapsed;
            column.Header=name.Replace("百分比","").Replace("等级","级");
        }
        FillColumns();
    }

    void MarkCampaign()
    {
        foreach (Button card in cards.Children)
        {
            bool selected = card.Tag is int index && index == campaign.SelectedIndex;
            card.SetResourceReference(BorderBrushProperty,selected ? "SignalBrush" : "BorderBrushMain");
            card.SetResourceReference(BackgroundProperty,selected ? "CardBgBrush" : "PanelBgBrush");
        }
    }

    bool CanAutoRefresh()=>runtime.AutoVisible?.Invoke()??(IsVisible && Window.GetWindow(this)?.WindowState!=WindowState.Minimized);
    internal void Tick()
    {
        if(runtime.AutomaticTimers && CanAutoRefresh() && runtime.UtcNow()>=next) _=Refresh();
    }
    void AttachWindow()
    {
        var window=Window.GetWindow(this);
        if(ReferenceEquals(window,observedWindow))return;
        DetachWindow();
        observedWindow=window;
        if(window!=null)
        {
            window.StateChanged+=WindowStateChanged;
            window.Activated+=WindowStateChanged;
            window.Deactivated+=StopWhileInactive;
        }
    }
    void StopWhileInactive(object? sender,EventArgs e)=>timer.Stop();
    void DetachWindow()
    {
        if(observedWindow!=null)
        {
            observedWindow.StateChanged-=WindowStateChanged;
            observedWindow.Activated-=WindowStateChanged;
            observedWindow.Deactivated-=StopWhileInactive;
        }
        observedWindow=null;
    }
    void WindowStateChanged(object? sender,EventArgs e)
    {
        timer.IsEnabled=observedWindow is { IsActive:true, WindowState:not WindowState.Minimized } && IsVisible;
        if(!busy)Tick(); // Initial load and restore still refresh once, even before activation.
    }
    void ReleaseBusy(bool completedRefresh=true)
    {
        busy=false;
        if(completedRefresh) next=runtime.UtcNow().AddMinutes(2);
        if(completedRefresh && route=="叛乱" && rebellion?.CacheUntil > runtime.Clock())
            next=rebellion.CacheUntil.UtcDateTime;
        if(!refreshAgain)return;
        refreshAgain=false;
        next=DateTime.MinValue;
        if(CanAutoRefresh())_=Refresh();
    }
    static string F(long id)=>id switch
    {
        500001=>"加达里合众国", 500002=>"米玛塔尔共和国", 500003=>"艾玛帝国",
        500004=>"盖伦特联邦", 500010=>"古斯塔斯海盗", 500011=>"天使企业联合体", 500019=>"萨沙共和国",
        <=0=>"—", _=>Services.PublicIntel.FactionName(id)
    };
    static string English(long id)=>id switch
    {
        500001 => "Caldari State", 500002 => "Minmatar Republic", 500003 => "Amarr Empire",
        500004 => "Gallente Federation", 500010 => "Guristas Pirates", 500011 => "Angel Cartel", 500019 => "Sansha’s Nation",
        _ => Services.PublicIntel.FactionName(id)
    };
    static CombatLogo Logo(long id)=>new(id);
    StackPanel Card(string title,string text,CombatLogo logo)
    {
        var box=new StackPanel{Margin=new(7)};
        var head=new StackPanel{Orientation=Orientation.Horizontal};
        var badge=new Border{Width=30,Height=30,Background=BadgeInk,CornerRadius=new(4),Margin=new(0,0,6,0),
            Child=new TextBlock{Text=logo.Alliance?"盟":"势",HorizontalAlignment=HorizontalAlignment.Center,
                VerticalAlignment=VerticalAlignment.Center,Foreground=Brushes.White,FontWeight=FontWeights.Bold}};
        var hint=logo.Alliance?$"联盟 #{logo.Id}":F(logo.Id);
        badge.ToolTip=hint;
        head.Children.Add(badge);
        async Task LoadBadge()
        {
            if(badge.Child is Image)return;
            System.Windows.Media.Imaging.BitmapSource? image;
            try{image=await CombatEmblems.Shared.Load(logo,runtime.LoadLogos && !PublicIntel.Testing);}
            catch(Exception ex){System.Diagnostics.Trace.WriteLine(ex.Message);image=null;}
            if(image==null){badge.ToolTip=hint+" · 暂未获取徽标";return;}
            var visual=new Image{Source=image,Width=28,Height=28};
            System.Windows.Automation.AutomationProperties.SetName(visual,hint);
            badge.Child=visual;
            badge.ToolTip=hint;
        }
        _=LoadBadge();
        if(badge.Child is not Image)box.Tag=(Action)(()=>_=LoadBadge());
        head.Children.Add(new TextBlock{Text=title,FontWeight=FontWeights.Bold,FontSize=15,VerticalAlignment=VerticalAlignment.Center});
        box.Children.Add(head);
        box.Children.Add(new TextBlock{Text=text,Margin=new(0,4,0,4),TextWrapping=TextWrapping.Wrap});
        return box;
    }
    static readonly Brush BadgeInk=Paint("#132331");
    internal async Task<string> VerifyPublicAsync()
    {
        await Refresh();
        await Task.Delay(1400);
        if (route=="叛乱" && (rebellion==null || status.Text.Contains("刷新失败") ||
            cards.Children.Count!=rebellion.Campaigns.Count || grid.Items.Count!=(rebellion.Campaigns.ElementAtOrDefault(campaign.SelectedIndex)?.Systems.Count ?? rebellion.Campaigns.Sum(c=>c.Systems.Count))))
            throw new InvalidDataException(status.Text);
        return $"{route} {status.Text} cards={cards.Children.Count+factions.Children.Count} rows={grid.Items.Count} extra={extra.Items.Count} lines={campaignLines.Count}";
    }
    async Task Refresh()
    {
        if(busy){refreshAgain=true;return;}
        busy=true;
        var errors=new List<string>();
        status.Text="正在更新…";
        async Task Try(string label,Func<Task> action)
        {
            try{await action();}catch(Exception e){errors.Add(label+" · "+(e is JsonException ? "战区响应格式异常，未写入快照。" : DisplayError(e)));}
        }
        try
        {
            var tasks=new List<Task>();
            void Add<T>(string key,Func<Task<T>> fetch,Action<T> render) where T:class
            {
                tasks.Add(Try(key,async ()=>{
                    await gateway.Prime<T>(key);
                    var previous=gateway.Cached<T>(key);
                    if(previous!=null)render(previous);
                    var fresh=await gateway.Read(key,fetch);
                    if(!ReferenceEquals(fresh,previous))render(fresh);
                }));

            }
            if(route!="叛乱") tasks.Add(Try("ESI 势力",async()=>await gateway.ReadDefault<Faction[]>("universe/factions")));
            if(route=="萨沙入侵")
            {
                tasks.Add(Try("ESI 主权",async()=>await gateway.ReadDefault<Map>("sovereignty/systems")));
                // Resolve the public map before binding cards, including warm cache reads.
                await Task.WhenAll(tasks);
                Add("incursions",()=>gateway.FetchIncursionsAsync(),x=>ShowIncursions(x));
                if(history==null || historyStart==null)Add("incursion_history",()=>gateway.FetchHistoryAsync(null),x=>ShowHistory(x,null));
            }
            else if(route=="势力战争")
            {
                tasks.Add(Try("ESI 战区",async()=>await gateway.ReadDefault<Occupation[]>("fw/systems")));
                Add("fw_overview",()=>gateway.FetchOverviewAsync(),Overview);
                Add("fw_systems",()=>gateway.FetchSystemsAsync(),ShowWar);
                var requested=range;
                Add("flips"+requested,()=>gateway.FetchFlipsAsync(requested),x=>{if(range==requested)Flips(x);});
            }
            else
            {
                Add("fw_insurgency",gateway.FetchInsurgencyAsync,Campaigns);
                if (gateway is CcpCombatGateway)tasks.Add(LoadCampaignLines());
            }
            await Task.WhenAll(tasks);
            if(route!="萨沙入侵")Filter();
            if (route == "叛乱")
            {
                var stamp = rebellion == null ? "暂无快照" : $"快照  {rebellion.UpdatedAt.LocalDateTime:g}";
                var result = errors.Count > 0 ? "刷新失败 · " + errors[0].Replace("fw_insurgency · ", "") +
                    (rebellion == null ? "" : " · 保留上次快照") :
                    rebellion?.Campaigns.Count == 0 ? "当前没有战役" : "24h 变化按本机记录计算，— 表示缺少基线";
                var total=rebellion?.Campaigns.Sum(c=>c.Systems.Count)??0;
                var baseline=rebellion?.Campaigns.Sum(c=>c.Systems.Count(x=>x.HasBaseline))??0;
                status.Text = errors.Count==0 && rebellion?.Campaigns.Count>0 ?
                    $"{stamp} · {rebellion.Campaigns.Count} 场 / {total} 星系 · 24h 基线 {baseline}/{total}"+(baseline<total?"（缺失显示 —）":"")
                    : $"{stamp}  ·  {result}";
                status.ToolTip = $"CCP 战区  ·  {stamp}  ·  {result}";
                grid.ToolTip = "24h 变化单位为百分点。仅比较同一战役、同一星系在 24 小时前 ±15 分钟的本机快照，缺失显示 —。";
                return;
            }
            if(route=="势力战争")grid.ToolTip="24h 变化为同占领方的进度差（百分点），本机缺基线显示 —。击杀仅计已导入的本机战报。";
            else grid.ToolTip="损失与已知 ISK 仅计已导入的本机战报，缺少记录或估值时显示 —。";
            var time=route=="势力战争" ? war?.UpdatedAt : gateway.Cached<IncursionListResponse>("incursions")?.UpdatedAt;
            status.ToolTip=string.Join(Environment.NewLine,errors);
            status.Text=(route=="势力战争"?"ESI · 战线按星门邻接推算 · ":"ESI · 入侵历史仅含本机观测 · ")+(time==null?"暂无快照":$"快照  {time.Value.LocalDateTime:g}")+(errors.Count>0?$"    {errors.Count} 项更新失败 · 悬停查看详情":"");
        }
        catch(Exception e){status.Text=DisplayError(e);}
        finally{ReleaseBusy();}
    }
    void Overview(FwOverview data)
    {
        currentOverview=data;
        CcpCombatGateway.PopulateFronts(data);
        var signature=ContentSignature(data);
        if(signature==overviewSignature)return;
        overviewSignature=signature;
        OverviewRenderCount++;
        factions.Children.Clear();
        comparisons.Children.Clear();
        foreach(var x in data.Fronts)comparisons.Children.Add(Comparison(x));
        foreach(var x in OrderSummaries(data))
            factions.Children.Add(WarFrame(FactionSummary(x),"前线按本地星门邻接推算，24h 夺取只包含本机观测到的变更。"));
    }
    void Flips(FwFlipsResponse data)
    {
        var signature=range+"|"+ContentSignature(data);
        if(signature==flipsSignature)return;
        flipsSignature=signature;
        FlipsRenderCount++;
        noFlips.Text = $"本机近 {range} 无夺取记录";
        noFlips.Visibility = data.Flips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        extra.Visibility = data.Flips.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        extra.ItemsSource=data.Flips.Select(x=>new
        {
            本机观测=x.ObservedAt.LocalDateTime.ToString("MM-dd HH:mm"),
            夺取星系=$"{(x.System==null?"—":GameFormat.FormatSecurity(x.System.Security))}  {x.System?.Name.Resolve()}\n{x.System?.Region.Resolve()}",
            占领变更=$"{F(x.FromFactionId)}\n→ {F(x.ToFactionId)}"
        }).ToList();
        extra.RowHeight=46;
        DockDetails();
    }

    internal static string CampaignLine(string? observed,bool hasWarMap)
        =>!string.IsNullOrEmpty(observed)?LineLabel(observed):hasWarMap?"战区外":"—";

    async Task LoadCampaignLines()
    {
        try
        {
            var systems = await gateway.Read("fw_systems", gateway.FetchSystemsAsync);
            if(systems.Systems.Count==0)throw new InvalidDataException("ESI 未返回战区星系。");
            campaignLines = systems.Systems.ToDictionary(s => s.System.Id);
            line.IsEnabled = true;
            line.ToolTip = "按 ESI 常规战区和本地星门推算，外围星系不分线";
            Filter();
        }
        catch (Exception ex)
        {
            line.ToolTip = (campaignLines.Count==0?"战线暂不可用 · ":"战线沿用上次快照 · ") + DisplayError(ex);
            if (campaignLines.Count == 0) { line.SelectedIndex = 0; line.IsEnabled = false; }
        }
    }

    static string CampaignState(string state)=>state.ToUpperInvariant() switch
    {
        "ACTIVE"=>"进行中","FORECAST"=>"预告","FINISHED" or "ENDED"=>"已结束",_=>state
    };

    internal static (string Target,string Peak) CampaignProgress(string name,int completed,int goal,double? peak)
    {
        string target=goal>0?$"{completed}/{goal}（{ThresholdPercent(completed,goal):0.#}%）":"目标未公布";
        return ($"{name} 5 级 {target}",peak.HasValue?$"单星系最高 {peak:0.##}%":"暂无星系数据");
    }

    void Campaigns(FwInsurgencyResponse data)
    {
        var signature=ContentSignature(data);
        if(signature==campaignSignature){rebellion=data;return;}
        campaignSignature=signature;
        CampaignRenderCount++;
        var index=campaign.SelectedIndex;
        var selected=rebellion?.Campaigns.ElementAtOrDefault(index)?.CampaignId;
        rebellion=data;
        cards.Children.Clear();
        campaign.ItemsSource=data.Campaigns.Select(x=>F(x.PirateFactionId)+"  /  "+x.Origin.Name.Resolve())
            .Append($"全部战役（{data.Campaigns.Count}）").ToArray();
        int keep=data.Campaigns.FindIndex(x=>x.CampaignId==selected);
        campaign.SelectedIndex=keep<0?data.Campaigns.Count:keep;
        foreach(var group in data.Campaigns.GroupBy(x=>x.PirateFactionId))
        {
            var ids=group.SelectMany(x=>x.Systems).Select(x=>x.System.Id).Distinct().Count();
            foreach(var c in group)
            {
                var o=c.Origin;
                var panel=Card($"{F(group.Key)}   {English(group.Key)}",
                    $"{CampaignState(c.State)}    ·    {c.StartAt.LocalDateTime:MM-dd HH:mm} 开始    ·    {c.Systems.Count} 星系\n"+
                    $"起源  {Security(o.Security):0.0}   {o.Name.Resolve()}  ·  {o.Region.Resolve()}",Logo(group.Key));
                panel.Margin=new Thickness(3);
                void Meter(string label,int completed,int target,Func<FwCampaignSystem,double> get,Brush color)
                {
                    var top=c.Systems.MaxBy(get);
                    double? peak=top==null?null:get(top);
                    var (goal,highest)=CampaignProgress(label,completed,target,peak);
                    var row=new System.Windows.Controls.Primitives.UniformGrid{Columns=2,Margin=new(0,2,0,2)};
                    void Add(string text,double? value,string hint)
                    {
                        var cell=new StackPanel{ToolTip=hint,Margin=new(0,0,8,0)};
                        cell.Children.Add(new TextBlock{Text=text,Margin=new(0,0,0,2),TextWrapping=TextWrapping.Wrap});
                        if(value.HasValue)
                        {
                            var bar=new ProgressBar{Value=value.Value,Height=6,Foreground=color};
                            System.Windows.Automation.AutomationProperties.SetName(bar,label+" · "+text);
                            cell.Children.Add(bar);
                        }
                        row.Children.Add(cell);
                    }
                    Add(goal,target>0?ThresholdPercent(completed,target):null,"达到第 5 级的星系数 / 战役目标");
                    var peakText=top==null?highest:$"{label}最高 {peak:0.##}% · {top.System.Name.Resolve()}";
                    Add(peakText,peak,top==null?highest:$"{top.System.Name.En} · {highest}");
                    panel.Children.Add(row);
                }
                Meter("腐蚀",c.Corrupted,c.CorruptionThreshold,x=>x.CorruptionPct,Brushes.MediumSeaGreen);
                Meter("镇压",c.Suppressed,c.SuppressionThreshold,x=>x.SuppressionPct,Brushes.DeepSkyBlue);
                var position = data.Campaigns.IndexOf(c);
                var b=Btn("",()=>campaign.SelectedIndex=position);
                b.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                b.BorderThickness=new(2);
                b.Tag=position;
                b.Content=panel;
                StretchCard(b);
                b.ToolTip=$"战役 #{c.CampaignId}   {c.State}   {o.Name.En}\n本势力共 {group.Count()} 场战役 / {ids} 星系，左侧为 5 级星系数与目标，右侧为本场最高进度。";
                cards.Children.Add(b);
            }
        }
        MarkCampaign();
        Filter();
    }
    record WarRow(string 星系,double 安等,string 战线,string 拥有者,string 占领者,double 进度百分比,string 状态,double? 变化24h,int? 击杀24h,string 星座,string 星域,long ID,string 英文);
    void ShowWar(FwSystemsResponse data)
    {
        war = data;
        SetRows(data.Systems.OrderByDescending(x=>x.Progress).Select(x=>new WarRow(
            x.System.Name.Resolve(),Security(x.System.Security),LineLabel(x.Line),F(x.OwnerFactionId),F(x.OccupierFactionId),
            x.Progress,MaoshaPort.FactionWarfare.FactionWarfareInsights.StateLabel(x.Contested),
            x.HasBaseline || x.Progress24h!=0?x.Progress24h:null, KillCount(x.System.Id,x.Kills24h),
            x.System.Constellation.Resolve(),x.System.Region.Resolve(),x.System.Id,x.System.Name.En)).ToList());
        Filter();
    }
    HashSet<long> visibleIds=[];
    void Filter()
    {
        string[] lines={"all","front","command","rear"}, states={"all","contested","uncontested","vulnerable","captured"};
        var q=search.Text.Trim();
        bool filtered = q.Length != 0 || line.SelectedIndex>0 || state.SelectedIndex>0;
        reset.Visibility = filtered ? Visibility.Visible : Visibility.Collapsed;
        void Count(int total) => matches.Text = filtered && grid.Items.Count==0 ? "无匹配" :
            filtered ? $"{grid.Items.Count} / {total} 星系" : $"{total} 星系";
        bool Match(FwSystemInfo s,string l)=>(line.SelectedIndex==0 || lines[line.SelectedIndex]==l) &&
            (s.Id.ToString()==q || s.Name.Zh.Contains(q,StringComparison.OrdinalIgnoreCase)||s.Name.En.Contains(q,StringComparison.OrdinalIgnoreCase));

        if(war!=null)
        {
            var ids=war.Systems.Where(x=>Match(x.System,x.Line)&&(state.SelectedIndex==0||states[state.SelectedIndex]==x.Contested))
                .Select(x=>x.System.Id).ToHashSet();
            if(!visibleIds.SetEquals(ids) || grid.Items.Filter==null)
            {
                visibleIds=ids;
                grid.Items.Filter=item=>ids.Contains(((WarRow)item).ID);
            }
            Count(war.Systems.Count);
        }
        if (rebellion == null) return;
        FwSystem? Warzone(FwCampaignSystem x)=>campaignLines.GetValueOrDefault(x.System.Id);
        string Line(FwCampaignSystem x) => Warzone(x)?.Line ?? x.Line;
        string Occupier(FwCampaignSystem x)
        {
            if(x.OccupierFactionId>0)return F(x.OccupierFactionId);
            if(Warzone(x) is {OccupierFactionId:>0} w)return F(w.OccupierFactionId)+"（ESI）";
            return campaignLines.Count>0 && Warzone(x)==null?"无战区占领":"未提供";
        }
        static string Level(int stage) => stage.ToString();
        var selected=rebellion.Campaigns.ElementAtOrDefault(campaign.SelectedIndex);
        var systems=rebellion.Campaigns.Where(c=>selected==null || c==selected)
            .SelectMany(c=>c.Systems.Select(x=>(c,x))).ToArray();
        SetRows(systems
            .Where(pair=>Match(pair.x.System,Line(pair.x))).OrderByDescending(pair=>pair.x.CorruptionPct).Select(pair=>{
                var (c,x)=pair;
                return new
            {
                星系 = x.System.Name.Resolve(), 安等 = Security(x.System.Security),
                战线 = CampaignLine(Line(x),campaignLines.Count>0),
                战役 = c.Origin.Name.Resolve(), 状态=CampaignState(c.State), 占领者=Occupier(x), 腐蚀百分比 = x.CorruptionPct, 镇压百分比 = x.SuppressionPct,
                腐蚀等级 = Level(x.CorruptionState), 镇压等级 = Level(x.SuppressionState),
                腐蚀变化24h = x.HasBaseline ? x.Corruption24h : (double?)null,
                镇压变化24h = x.HasBaseline ? x.Suppression24h : (double?)null,
                拥有者=F(x.OwnerFactionId>0?x.OwnerFactionId:Warzone(x)?.OwnerFactionId??0),
                星座=x.System.Constellation.Resolve(),星域=x.System.Region.Resolve(),
                腐蚀时间=x.CorruptionDate?.LocalDateTime,镇压时间=x.SuppressionDate?.LocalDateTime,
                ID=x.System.Id,英文=x.System.Name.En,战役编号=c.CampaignId
            };}).ToList());
        Count(systems.Length);
    }
    void SetRows<T>(List<T> rows)
    {
        if(grid.ItemsSource is List<T> old && old.SequenceEqual(rows))return;
        RowsRebindCount++;
        var sorts=grid.Items.SortDescriptions.ToArray();
        var selected=grid.SelectedItem;
        var key=typeof(T).GetProperty("ID")??typeof(T).GetProperty("编号");
        var scroll=FindScroll(grid);
        var offset=scroll?.VerticalOffset??0;
        if(grid.Items.Filter!=null)grid.Items.Filter=null;
        grid.ItemsSource=rows;
        foreach(var sort in sorts)grid.Items.SortDescriptions.Add(sort);
        if(selected is T item && key!=null)grid.SelectedItem=rows.FirstOrDefault(x=>Equals(key.GetValue(x),key.GetValue(item)));
        scroll?.ScrollToVerticalOffset(offset);
    }
    static ScrollViewer? FindScroll(DependencyObject parent)
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child=VisualTreeHelper.GetChild(parent,i);
            if(child is ScrollViewer scroll)return scroll;
            if(FindScroll(child) is {} found)return found;
        }
        return null;
    }
    private IncursionListResponse? liveInvasions;
    int cardVersion,historyVersion;
    string? historyStart;
    void ShowIncursions(IncursionListResponse data)
    {
        liveInvasions=data;
        var signature=ContentSignature(data)+PublicIntel.Cached<Map>("sovereignty/systems")?.Time.UtcTicks;
        if(signature==incursionSignature)
        {
            foreach(var refresh in incursionClockRefreshers.Values)refresh();
            return;
        }
        incursionSignature=signature;
        if (historyStart==null) ShowHistory(history??new IncursionHistoryResponse(),null);
        IncursionRenderCount++;
        incursionClockRefreshers.Clear();
        var version=++cardVersion;
        cards.Children.Clear();
        foreach(var x in data.Items)
        {
            var button=Btn("",()=>_=Detail(x.Id));
            button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            cards.Children.Add(button);
            var current=PublicIntel.Cached<Map>("sovereignty/systems")?.Value.solar_systems
                .FirstOrDefault(s=>s.solar_system_id==x.Staging.Id)?.claim;
            var owner=current?.alliance is {} alliance?new IncursionSovereignty{AllianceId=alliance.alliance_id}:
                current?.faction is {} npc?new IncursionSovereignty{FactionId=npc.faction_id}:
                current?.unclaimed==true?new IncursionSovereignty():x.Sov;
            string name=ObservedName(owner)??(current?.unclaimed==true?"无主权":"暂无主权快照");
            var emblem=owner.AllianceId>0?new CombatLogo(owner.AllianceId,true):Logo(owner.FactionId>0?owner.FactionId:500019);
            string Body()=>$"{x.Constellation.Name.Resolve()} / {x.Region.Name.Resolve()}    ·    {name}\n"+
                $"{x.InfestedCount} 星系  ·  持续 {FormatDuration(x,runtime.Clock())}  {(x.HasBoss?"◆ 母舰":"")}";
            var box=InvasionPanel(x,Body(),emblem);
            button.Content=box;
            StretchCard(button);
            var body=(TextBlock)box.Children[1];
            incursionClockRefreshers[x.Id]=()=>
            {
                body.Text=Body();
                if(box.Tag is Action retry)retry();
            };
            if(owner.AllianceId>0 && runtime.LoadLogos && !PublicIntel.Testing)_=Resolve();
            async Task Resolve()
            {
                try
                {
                    var identity=await gateway.ReadDefault<Identity>($"alliances/{owner.AllianceId}");
                    if(version!=cardVersion)return;
                    name=$"{identity.name} [{identity.ticker}]";
                    body.Text=Body();
                }
                catch(Exception e){button.ToolTip=DisplayError(e);}
            }
        }
    }
    static string? ObservedName(IncursionSovereignty sov)
    {
        if(sov.FactionId>0)return F(sov.FactionId);
        if(sov.AllianceId<=0)return null;
        if(!string.IsNullOrWhiteSpace(sov.AllianceName))return sov.AllianceName;
        return PublicIntel.Cached<Identity>($"alliances/{sov.AllianceId}")?.Value.name??$"联盟 #{sov.AllianceId}";
    }

    async Task<string> OwnerLabel(long system,IncursionSovereignty recorded,DateTimeOffset? at)
    {
        var observed=ObservedName(recorded);
        if(at!=null && observed!=null)return "观测 · "+observed;
        if(runtime.LoadLogos && !PublicIntel.Testing)
        {
            if(at==null)
            {
                var claim=PublicIntel.Cached<Map>("sovereignty/systems")?.Value.solar_systems
                    .FirstOrDefault(s=>s.solar_system_id==system)?.claim;
                if(claim?.alliance is {} alliance)
                {
                    try
                    {
                        var identity=await gateway.ReadDefault<Identity>($"alliances/{alliance.alliance_id}");
                        return $"{identity.name} [{identity.ticker}]";
                    }
                    catch(Exception e) when(e is HttpRequestException or OperationCanceledException or JsonException or IOException)
                    {return $"联盟 #{alliance.alliance_id}";}
                }
                if(claim?.faction is {} npc)return F(npc.faction_id);
                if(claim?.unclaimed==true)return "无主权";
            }
            else
            {
                var (name,_)=await Sovereignty(system,at);
                if(name!="未知")return name;
            }
        }
        return observed==null?(at!=null?"未留主权记录":"暂无主权快照"):"观测 · "+observed;
    }
    record HistoryRow(string 集结星系,double 安等,string 星座,string 星域,string 状态,string 主权,DateTime 首次观测,DateTime? 发现结束,string 观测间隔,string 母舰,int? 损失,double? ISK,long 编号);
    async void ShowHistory(IncursionHistoryResponse data,string? start)
    {
        var version=++historyVersion;
        history=data;
        historyStart=start;
        before=data.NextBefore;
        try
        {
            var rows=await Task.WhenAll(data.Items.Select(async x=>new HistoryRow(x.Staging.Name.Resolve(),Security(x.Staging.Security),x.Constellation.Name.Resolve(),x.Region.Name.Resolve(),
                "已结束",await OwnerLabel(x.Staging.Id,x.Sov,x.FirstSeenAt),x.FirstSeenAt.LocalDateTime,x.EndedAt.LocalDateTime,MaoshaPort.Common.GameFormat.FormatDuration((x.EndedAt-x.FirstSeenAt).TotalSeconds),x.BossSeenAt==null?"—":"◆",
                KillCount(x.Id,x.LossesTotal.Count),KnownValue(x.Id,x.LossesTotal.Value),x.Id)));
            if(version!=historyVersion) return;
            var list = rows.ToList();
            if(start==null && liveInvasions!=null)
                list.InsertRange(0,await Task.WhenAll(liveInvasions.Items.Where(x=>!rows.Any(r=>r.编号==x.Id)).Select(async x=>
                    new HistoryRow(x.Staging.Name.Resolve(),Security(x.Staging.Security),x.Constellation.Name.Resolve(),x.Region.Name.Resolve(),
                        "进行中 · "+MaoshaPort.Incursion.IncursionInsights.StateLabel(x.State),await OwnerLabel(x.Staging.Id,x.Sov,null),x.FirstSeenAt.LocalDateTime,null,FormatDuration(x,runtime.Clock()),x.HasBoss?"◆":"—",
                        KillCount(x.Id,x.Losses24h.Count),KnownValue(x.Id,x.Losses24h.Value),x.Id))));
            if(version!=historyVersion)return;
            SetRows(list);
        }catch(Exception e){if(version==historyVersion)status.Text=DisplayError(e);}
    }
    internal async Task Page(string? start)
    {
        if(busy)return;
        busy=true;
        try
        {
            string key=start==null?"incursion_history":"incursion_history:"+start;
            ShowHistory(await gateway.Read(key,()=>gateway.FetchHistoryAsync(start)),start);
        }
        catch(Exception e){status.Text=DisplayError(e);}
        finally{ReleaseBusy(false);}
    }
    internal async Task Detail(long id)
    {
        var version=++detailVersion;
        try
        {
            var data=await gateway.Read("incursion_detail:"+id,()=>gateway.FetchDetailAsync(id));
            var rows=await Task.WhenAll(data.Systems.Select(async x=>new{编号=id,星系=x.System.Name.Resolve(),安等=x.System.Security,集结=x.Staging,当前主权=await OwnerLabel(x.System.Id,new(),null)}));
            if(version==detailVersion)
            {
                extra.ItemsSource=rows;
                extra.Visibility=rows.Length>0?Visibility.Visible:Visibility.Collapsed;
            }
        }
        catch(Exception e){if(version==detailVersion)status.Text=DisplayError(e);}
    }

    double savedOffset;
    internal void VerifySamples(string directory)
    {
        T Sample<T>(string name)=>JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(directory,name+".json")),JsonOptions.Default)!;
        if(route=="势力战争")
        {
            Overview(Sample<FwOverview>("fw_overview"));
            if (cards.Children.Count == 0 || cards.Children.Cast<UIElement>().Any(x => x is not Border { BorderThickness.Left: > 0, BorderBrush: not null }))
                throw new InvalidDataException("势力卡片缺少边框");
            Flips(new());
            if (extra.Visibility != Visibility.Collapsed || noFlips.Visibility != Visibility.Visible)
                throw new InvalidDataException("空夺取记录未收起");
            ShowWar(Sample<FwSystemsResponse>("fw_systems"));
            Flips(Sample<FwFlipsResponse>("fw_flips"));
            if (extra.Items.Count != 0 && extra.Visibility != Visibility.Visible)
                throw new InvalidDataException("夺取记录未恢复");
            line.SelectedIndex=1;
            state.SelectedIndex=1;
            if(grid.Items.Count!=33)throw new InvalidDataException("前线+争夺筛选失败");
            var system=war!.Systems.First(x=>x.Line=="front"&&x.Contested=="contested").System;
            foreach(var q in new[]{system.Name.Zh,system.Name.En,system.Id.ToString()})
            {
                search.Text=q;
                if(grid.Items.Count!=1)throw new InvalidDataException("星系检索失败 "+q);
            }
            search.Text="无匹配星系测试";
            if(grid.Items.Count!=0 || matches.Text!="无匹配")throw new InvalidDataException("无匹配提示异常");
            reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(grid.Items.Count!=war.Systems.Count || reset.Visibility!=Visibility.Collapsed)
                throw new InvalidDataException("清除筛选失败");
            line.SelectedIndex=1;
            state.SelectedIndex=1;
            grid.Items.SortDescriptions.Add(new("进度百分比",System.ComponentModel.ListSortDirection.Descending));
            grid.SelectedIndex=25;
            grid.UpdateLayout();
            var scroll=FindScroll(grid)??throw new InvalidDataException("缺少滚动容器");
            scroll.ScrollToVerticalOffset(12);
            grid.UpdateLayout();
            savedOffset=scroll.VerticalOffset;
            if(savedOffset<=0)throw new InvalidDataException("未滚动");
        }
        else if(route=="叛乱")
        {
            var sample=Sample<FwInsurgencyResponse>("fw_insurgency");
            Campaigns(sample);
            for(int i=sample.Campaigns.Count-1;i>=0;i--)
            {
                var card = cards.Children.OfType<Button>().Single(b=>Equals(b.Tag,i));
                card.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if(campaign.SelectedIndex!=i || grid.Items.Count!=sample.Campaigns[i].Systems.Count)
                    throw new InvalidDataException("叛乱战役筛选失败");
            }
        }
        else{ShowIncursions(Sample<IncursionListResponse>("incursions"));ShowHistory(Sample<IncursionHistoryResponse>("incursion_history"),null);}
        if(grid.Items.Count==0)throw new InvalidDataException(route+" 无样本");
    }
    internal void CheckState()
    {
        if(FindScroll(grid)?.VerticalOffset!=savedOffset || grid.SelectedIndex!=25 || grid.Items.Count!=33 || grid.Items.SortDescriptions.Count!=1 || state.SelectedIndex!=1 || line.SelectedIndex!=1)
            throw new InvalidDataException("拆合丢失状态");
    }
}






