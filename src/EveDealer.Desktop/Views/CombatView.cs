using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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

internal sealed class CombatView : UserControl
{
    readonly ICombatGateway gateway;
    readonly CombatRuntime runtime;
    readonly string route;
    readonly TextBlock status=new(){Margin=new(8),TextWrapping=TextWrapping.Wrap};
    readonly WrapPanel cards=new(), filters=new();
    readonly TextBox search=new(){Width=150,ToolTip="中文、英文或星系 ID"};
    readonly ComboBox line=new(){ItemsSource=new[]{"全部战线","前线","指挥","后方"},SelectedIndex=0};
    readonly ComboBox state=new(){ItemsSource=new[]{"全部状态","争夺中","未争夺","易受攻击","已夺取"},SelectedIndex=0};
    readonly ComboBox campaign=new(){MaxWidth=340};
    readonly DataGrid grid=Table(),extra=Table();
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(30)};
    FwSystemsResponse? war;
    FwInsurgencyResponse? rebellion;
    Dictionary<long,Occupation> owners=new();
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
        Top(nav);
        Top(status);
        var cardScroll=new ScrollViewer{Content=cards,MaxHeight=232,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        Top(cardScroll);
        SizeChanged+=(_,_)=>{
            cardScroll.MaxHeight=Math.Clamp(ActualHeight*.32,72,232);
            extra.Height=Math.Clamp(ActualHeight*.21,64,155);
        };
        Top(filters);
        if(route!="萨沙入侵")
        {
            if(route=="叛乱" && gateway is not CcpCombatGateway) filters.Children.Add(campaign);
            filters.Children.Add(line);
            if(route=="势力战争") filters.Children.Add(state);
            filters.Children.Add(new TextBlock{Text="  星系  ",VerticalAlignment=VerticalAlignment.Center});
            filters.Children.Add(search);
            search.TextChanged+=(_,_)=>Filter();
            line.SelectionChanged+=(_,_)=>Filter();
            state.SelectionChanged+=(_,_)=>Filter();
            campaign.SelectionChanged+=(_,_)=>Filter();
            if(route=="势力战争")
                foreach(var r in new[]{"24h","7d"}) filters.Children.Add(Btn("夺取 "+r,()=>{range=r;_=Refresh();}));
        }
        else
        {
            filters.Children.Add(new TextBlock{Text="本机记录  ·  双击查看详情   ",VerticalAlignment=VerticalAlignment.Center});
            filters.Children.Add(Btn("首页",()=>_=Page(null)));
            filters.Children.Add(Btn("下一页",()=>{if(before!=null)_=Page(before);}));
            search.ToolTip="入侵编号";
            filters.Children.Add(search);
            filters.Children.Add(Btn("查询编号",()=>{if(long.TryParse(search.Text,out var id)&&id>0)_=Detail(id);else status.Text="请输入正整数编号";}));
            grid.MouseDoubleClick+=(_,_)=>{if(grid.SelectedItem is HistoryRow h)_=Detail(h.编号);};
        }
        if(route!="叛乱")
        {
            extra.Height=155;
            DockPanel.SetDock(extra,Dock.Bottom);
            root.Children.Add(extra);
        }
        grid.AutoGeneratingColumn+=(_,e)=>{
            if(e.Column is not DataGridTextColumn column)return;
            if(e.PropertyType==typeof(double)||e.PropertyType==typeof(int))
            {
                var style=new Style(typeof(TextBlock));
                style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,TextAlignment.Right));
                style.Setters.Add(new Setter(TextBlock.PaddingProperty,new Thickness(6,3,6,3)));
                if(e.PropertyName=="安等")
                {
                    style.Setters.Add(new Setter(TextBlock.BackgroundProperty,new SolidColorBrush(Color.FromRgb(30,76,85))));
                    style.Setters.Add(new Setter(TextBlock.ForegroundProperty,Brushes.White));
                }
                column.ElementStyle=style;
                if(column.Binding is System.Windows.Data.Binding binding && e.PropertyType==typeof(double))
                    binding.StringFormat=e.PropertyName.Contains("百分比")?"{0:0.0}%":e.PropertyName.Contains("ISK")?"{0:N0}":"{0:0.0}";
            }
        };
        root.Children.Add(grid);
        timer.Tick+=(_,_)=>Tick();
        if(runtime.AutomaticTimers)
        {
            Loaded+=(_,_)=>{AttachWindow();timer.Start();Tick();};
            Unloaded+=(_,_)=>{timer.Stop();DetachWindow();};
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
        if(window!=null)window.StateChanged+=WindowStateChanged;
    }
    void DetachWindow()
    {
        if(observedWindow!=null)observedWindow.StateChanged-=WindowStateChanged;
        observedWindow=null;
    }
    void WindowStateChanged(object? sender,EventArgs e)
    {
        if(observedWindow?.WindowState!=WindowState.Minimized) Tick();
    }
    void ReleaseBusy(bool completedRefresh=true)
    {
        busy=false;
        if(completedRefresh)next=runtime.UtcNow().AddMinutes(2);
        if(!refreshAgain)return;
        refreshAgain=false;
        next=DateTime.MinValue;
        if(CanAutoRefresh())_=Refresh();
    }
    static string F(long id)=>Services.PublicIntel.FactionName(id);
    static string Logo(long id)=>$"https://images.evetech.net/corporations/{id}/logo?size=64";
    StackPanel Card(string title,string text,double? pct=null,string? logo=null)
    {
        var box=new StackPanel{MinWidth=188,Margin=new(7)};
        var head=new StackPanel{Orientation=Orientation.Horizontal};
        if(runtime.LoadLogos && logo!=null)
        {
            var image=new Image{Width=28,Height=28,Margin=new(0,0,6,0)};
            image.ImageFailed+=(_,e)=>{e.Handled=true;image.Source=null;};
            image.Source=new BitmapImage(new Uri(logo));
            head.Children.Add(image);
        }
        head.Children.Add(new TextBlock{Text=title,FontWeight=FontWeights.Bold,FontSize=15,VerticalAlignment=VerticalAlignment.Center});
        box.Children.Add(head);
        box.Children.Add(new TextBlock{Text=text,Margin=new(0,4,0,4),TextWrapping=TextWrapping.Wrap});
        if(pct!=null) Bar(box,pct.Value);
        return box;
    }
    static void Bar(StackPanel box,double pct)=>box.Children.Add(new ProgressBar{Value=Math.Clamp(pct,0,100),Height=5,Foreground=Brushes.Turquoise});
    internal async Task<string> VerifyPublicAsync()
    {
        await Refresh();
        await Task.Delay(1400);
        return $"{route} {status.Text} cards={cards.Children.Count} rows={grid.Items.Count} extra={extra.Items.Count} ESI={owners.Count}";
    }
    async Task Refresh()
    {
        if(busy){refreshAgain=true;return;}
        busy=true;
        var errors=new List<string>();
        status.Text="正在更新…";
        async Task Try(string label,Func<Task> action)
        {
            try{await action();}catch(Exception e){errors.Add(label+" · "+DisplayError(e));}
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
            tasks.Add(Try("ESI 势力",async()=>await gateway.ReadDefault<Faction[]>("universe/factions")));
            if(route=="萨沙入侵")
            {
                tasks.Add(Try("ESI 主权",async()=>await gateway.ReadDefault<Map>("sovereignty/systems")));
                Add("incursions",()=>gateway.FetchIncursionsAsync(),x=>ShowIncursions(x));
                if(history==null || historyStart==null)Add("incursion_history",()=>gateway.FetchHistoryAsync(null),x=>ShowHistory(x,null));
            }
            else
            {
                tasks.Add(Try("ESI 战区",async()=>await gateway.ReadDefault<Occupation[]>("fw/systems")));
                if(route=="势力战争")
                {
                    Add("fw_overview",()=>gateway.FetchOverviewAsync(),Overview);
                    Add("fw_systems",()=>gateway.FetchSystemsAsync(),x=>{war=x;Filter();});
                    var requested=range;
                    Add("flips"+requested,()=>gateway.FetchFlipsAsync(requested),x=>{if(range==requested)Flips(x);});
                }
                else if(gateway is CcpCombatGateway)
                    Add("fw_systems",()=>gateway.FetchSystemsAsync(),x=>{
                        war=new FwSystemsResponse{UpdatedAt=x.UpdatedAt,Systems=x.Systems.Where(s=>s.OccupierFactionId is 500010 or 500011).ToList()};
                        Filter();
                    });
                else Add("fw_insurgency",()=>gateway.FetchInsurgencyAsync(),Campaigns);
            }
            await Task.WhenAll(tasks);
            owners=gateway.Cached<Occupation[]>("fw/systems")?.ToDictionary(x=>x.solar_system_id)??new();
            // Each feed rendered its cached/fresh value once when it arrived. Reapply owner labels/filter after the shared owner lookup is ready.
            if(route!="萨沙入侵")Filter();
            var time=war?.UpdatedAt??rebellion?.UpdatedAt??gateway.Cached<IncursionListResponse>("incursions")?.UpdatedAt;
            status.ToolTip=string.Join(Environment.NewLine,errors);
            status.Text=(route=="叛乱"?"ESI · 仅列古斯塔斯或天使占领的战区星系，未公开战役腐蚀与镇压进度 · ":route=="势力战争"?"ESI · 战线按星门邻接推算 · ":"ESI · 入侵历史仅含本机观测 · ")+(time==null?"暂无快照":$"快照  {time.Value.LocalDateTime:g}")+(errors.Count>0?$"    {errors.Count} 项更新失败 · 悬停查看详情":"");
        }
        catch(Exception e){status.Text=DisplayError(e);}
        finally{ReleaseBusy();}
    }
    void Overview(FwOverview data)
    {
        var signature=ContentSignature(data);
        if(signature==overviewSignature)return;
        overviewSignature=signature;
        OverviewRenderCount++;
        cards.Children.Clear();
        foreach(var x in data.Fronts)
            cards.Children.Add(Card($"{F(x.AFactionId)}   {x.AHeld} : {x.BHeld}   {F(x.BFactionId)}",$"争夺  {x.AContested} : {x.BContested}    24h 易手 {x.Flips24h}",100d*x.AHeld/Math.Max(1,x.AHeld+x.BHeld)));
        foreach(var x in data.Summary)
        {
            cards.Children.Add(Card($"{F(x.FactionId)}",$"控制 {x.Held}    前线 {x.Front} / 指挥 {x.Command} / 后方 {x.Rear}\n争夺 {x.Contested}    ≥80%  {x.Critical}    本机 24h 夺取 {x.Captured24h}",logo:Logo(x.FactionId)));
        }
    }
    void Flips(FwFlipsResponse data)
    {
        var signature=range+"|"+ContentSignature(data);
        if(signature==flipsSignature)return;
        flipsSignature=signature;
        FlipsRenderCount++;
        extra.ItemsSource=data.Flips.Select(x=>new{时段=range,本机观测时间=x.ObservedAt.LocalDateTime,星系=x.System?.Name.Resolve(),原占领=F(x.FromFactionId),新占领=F(x.ToFactionId)}).ToList();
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
        campaign.ItemsSource=data.Campaigns.Select(x=>F(x.PirateFactionId)+"  /  "+x.Origin.Name.Resolve()).ToArray();
        campaign.SelectedIndex=Math.Max(0,data.Campaigns.FindIndex(x=>x.CampaignId==selected));
        foreach(var group in data.Campaigns.GroupBy(x=>x.PirateFactionId))
        {
            var ids=group.SelectMany(x=>x.Systems).Select(x=>x.System.Id).Distinct().Count();
            foreach(var c in group)
            {
                var o=c.Origin;
                var panel=Card($"{F(group.Key)}  ·  {group.Count()} 战役 / {ids} 星系",
                    $"{o.Security:F1}   {o.Name}   {o.Constellation} / {o.Region}\n{c.State}  {c.StartAt.LocalDateTime:g}  ·  {c.Systems.Count} 星系\n腐蚀 {c.Corrupted}/{c.CorruptionThreshold}",ThresholdPercent(c.Corrupted,c.CorruptionThreshold),Logo(group.Key));
                panel.Children.Add(new TextBlock{Text=$"镇压 {c.Suppressed}/{c.SuppressionThreshold}"});
                Bar(panel,ThresholdPercent(c.Suppressed,c.SuppressionThreshold));
                var b=Btn("",()=>campaign.SelectedIndex=data.Campaigns.IndexOf(c));
                b.Content=panel;
                cards.Children.Add(b);
            }
        }
        Filter();
    }
    record WarRow(string 星系,double 安等,string 占领者,double 进度百分比,string 战线,string 状态,string 拥有者,string 星座,string 星域,long ID,string 英文);
    HashSet<long> visibleIds=[];
    void Filter()
    {
        string[] lines={"all","front","command","rear"}, states={"all","contested","uncontested","vulnerable","captured"};
        var q=search.Text.Trim();
        bool Match(FwSystemInfo s,string l)=>(line.SelectedIndex==0 || lines[line.SelectedIndex]==l) &&
            (s.Id.ToString()==q || s.Name.Zh.Contains(q,StringComparison.OrdinalIgnoreCase)||s.Name.En.Contains(q,StringComparison.OrdinalIgnoreCase));
        string Owner(long id,bool original=false)=>owners.TryGetValue(id,out var o)?F(original?o.owner_faction_id:o.occupier_faction_id):"未知";
        if(war!=null)
        {
            var rows=war.Systems.Select(x=>new WarRow(x.System.Name.Resolve(),Math.Round(x.System.Security,1),F(x.OccupierFactionId),x.Progress,
                LineLabel(x.Line),MaoshaPort.FactionWarfare.FactionWarfareInsights.StateLabel(x.Contested),F(x.OwnerFactionId),
                x.System.Constellation.Resolve(),x.System.Region.Resolve(),x.System.Id,x.System.Name.En)).ToList();
            SetRows(rows);
            var ids=war.Systems.Where(x=>Match(x.System,x.Line)&&(state.SelectedIndex==0||states[state.SelectedIndex]==x.Contested))
                .Select(x=>x.System.Id).ToHashSet();
            if(!visibleIds.SetEquals(ids) || grid.Items.Filter==null)
            {
                visibleIds=ids;
                grid.Items.Filter=item=>ids.Contains(((WarRow)item).ID);
            }
        }
        static string Level(int x)=>x is >=0 and <=5?"⓪①②③④⑤"[x].ToString():x.ToString();
        if(rebellion!=null) SetRows((rebellion.Campaigns.ElementAtOrDefault(campaign.SelectedIndex)?.Systems??[]).Where(x=>Match(x.System,x.Line))
            .Select(x=>new{星系=x.System.Name.Resolve(),安等=Math.Round(x.System.Security,1),占领者=Owner(x.System.Id),腐蚀百分比=x.CorruptionPct,镇压百分比=x.SuppressionPct,
                腐蚀等级=Level(x.CorruptionState),镇压等级=Level(x.SuppressionState),腐蚀变化24h=x.Corruption24h,镇压变化24h=x.Suppression24h,战线=LineLabel(x.Line),ID=x.System.Id,英文=x.System.Name.En}).ToList());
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
    int cardVersion,historyVersion;
    string? historyStart;
    void ShowIncursions(IncursionListResponse data)
    {
        var signature=ContentSignature(data);
        if(signature==incursionSignature)
        {
            foreach(var refresh in incursionClockRefreshers.Values)refresh();
            return;
        }
        incursionSignature=signature;
        IncursionRenderCount++;
        incursionClockRefreshers.Clear();
        var version=++cardVersion;
        cards.Children.Clear();
        foreach(var x in data.Items)
        {
            var button=Btn("",()=>_=Detail(x.Id));
            button.Width=302;
            cards.Children.Add(button);
            void Render(string name,string? logo)
            {
                string Body()=>$"{x.Constellation.Name} / {x.Region.Name}\n{name}\n{MaoshaPort.Incursion.IncursionInsights.StateLabel(x.State)}   {(x.HasBoss?"◆ 母舰":"")}   {x.InfestedCount} 星系   {FormatDuration(x,runtime.Clock())}\n本机首次观测 {x.FirstSeenAt.LocalDateTime:g}";
                var box=Card($"{x.Staging.Security:F1}   {x.Staging.Name}   {FormatInfluence(x.Influence)}",Body(),x.Influence*100,logo);
                button.Content=box;
                if(box.Children.Count>1 && box.Children[1] is TextBlock body)incursionClockRefreshers[x.Id]=()=>body.Text=Body();
            }
            Render("未知",null);
            if(!PublicIntel.Testing)_=Resolve();
            async Task Resolve()
            {
                try{var s=await Sovereignty(x.Staging.Id);if(version==cardVersion)Render(s.Name,s.Logo);}
                catch(Exception e){button.ToolTip=DisplayError(e);}
            }
        }

    }
    record HistoryRow(long 编号,string 集结星系,string 星座,string 星域,string 历史主权,string 首次观测,DateTime 发现结束,string 观测间隔,string 母舰);
    async void ShowHistory(IncursionHistoryResponse data,string? start)
    {
        var version=++historyVersion;
        history=data;
        historyStart=start;
        before=data.NextBefore;
        try
        {
            var rows=await Task.WhenAll(data.Items.Select(async x=>new HistoryRow(x.Id,x.Staging.Name.Resolve(),x.Constellation.Name.Resolve(),x.Region.Name.Resolve(),
                x.SpawnObserved && !PublicIntel.Testing?(await Sovereignty(x.Staging.Id,x.FirstSeenAt)).Name:"未知",x.FirstSeenAt.LocalDateTime.ToString("g"),x.EndedAt.LocalDateTime,MaoshaPort.Common.GameFormat.FormatDuration((x.EndedAt-x.FirstSeenAt).TotalSeconds),x.BossSeenAt==null?"—":"◆")));
            if(version==historyVersion) SetRows(rows.ToList());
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
            var rows=await Task.WhenAll(data.Systems.Select(async x=>new{编号=id,星系=x.System.Name.Resolve(),安等=x.System.Security,集结=x.Staging,当前主权=(await Sovereignty(x.System.Id)).Name}));
            if(version==detailVersion)extra.ItemsSource=rows;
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
            war=Sample<FwSystemsResponse>("fw_systems");
            Flips(Sample<FwFlipsResponse>("fw_flips"));
            line.SelectedIndex=1;
            state.SelectedIndex=1;
            if(grid.Items.Count!=33)throw new InvalidDataException("前线+争夺筛选失败");
            var system=war.Systems.First(x=>x.Line=="front"&&x.Contested=="contested").System;
            foreach(var q in new[]{system.Name.Zh,system.Name.En,system.Id.ToString()})
            {
                search.Text=q;
                if(grid.Items.Count!=1)throw new InvalidDataException("星系检索失败 "+q);
            }
            search.Text="";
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
            var example=Sample<FwSystemsResponse>("fw_systems");
            example.Systems=example.Systems.Take(1).ToList();
            example.Systems[0].OccupierFactionId=500010;
            war=example;
            Filter();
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






