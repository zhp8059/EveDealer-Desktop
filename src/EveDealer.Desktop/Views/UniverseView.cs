using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using EveDealer.Desktop.Services;
using MaoshaPort.Starmap;

namespace EveDealer.Desktop.Views;

internal sealed class UniverseView : UserControl
{
    readonly DesktopServices services;
    readonly IHostNavigator? host;
    readonly bool sovereignty;
    readonly DataGrid table = new() { IsReadOnly=true,AutoGenerateColumns=false,CanUserAddRows=false,
        EnableRowVirtualization=true,SelectionMode=DataGridSelectionMode.Single };
    readonly TextBox search = new(){Width=175,Margin=new Thickness(5,0,8,0)};
    readonly ComboBox filter = new(){MinWidth=108,SelectedIndex=0};
    readonly ComboBox party = new(){MinWidth=112,Margin=new Thickness(6,0,0,0),ItemsSource=new[]{"全部归属","主权所有者","失去者"},SelectedIndex=0};
    readonly Button scan = new(){Margin=new Thickness(6,0,0,0)};
    readonly TextBlock status = new(){Margin=new Thickness(0,6,0,8),TextWrapping=TextWrapping.Wrap};
    readonly Canvas chart = new(){Height=128,ClipToBounds=true};
    readonly TextBlock caption = new(){Margin=new Thickness(0,4,0,3)};
    readonly DispatcherTimer timer = new(){Interval=TimeSpan.FromSeconds(1)};
    readonly List<CheckBox> series=[];
    readonly string[] labels=["制造","材料效率研究","时间效率研究","拷贝","发明","反应"];
    readonly Brush[] colors=[Brushes.DarkCyan,Brushes.DodgerBlue,Brushes.DarkOrange,Brushes.MediumPurple,Brushes.IndianRed,Brushes.SeaGreen];
    List<(int SystemId,long Stamp,double?[] Values)> samples=[];
    StarmapIndex? map;
    bool busy;
    record SystemRow(long Id,string Region,string Constellation,string System,string Zone);
    string costReport="";
    record Cost(SystemRow Place,double?[] Values);
    internal record Campaign(long solar_system_id,long defender_id,DateTimeOffset start_time,string event_type);
    record Owner(long id,string name);
    internal static string RemainingTime(TimeSpan t) => t<=TimeSpan.Zero?"已到时":
        (t.Days>0?$"{t.Days}天":"")+$"{t.Hours:D2}小时{t.Minutes:D2}分{t.Seconds:D2}秒";

    record ClaimRow(SystemRow Place,string Kind,string From,string To,CombatLogo? OldLogo,CombatLogo? NewLogo,DateTimeOffset When)
    {
        public string Beijing=>When.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss");
        public string Remaining=>Kind=="变更"?"—":RemainingTime(When-DateTimeOffset.UtcNow);
        public string Eve=>When.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss");
    }

    public UniverseView(DesktopServices services,bool sovereignty,IHostNavigator? host=null)
    {
        this.services=services;
        this.host=host;
        this.sovereignty=sovereignty;
        var root=new DockPanel{Margin=new Thickness(12)};
        void Top(UIElement item){DockPanel.SetDock(item,Dock.Top);root.Children.Add(item);}
        var bar=new WrapPanel();
        Top(bar);
        bar.Children.Add(new TextBlock{Text=sovereignty?"主权":"工业系数",FontSize=20,FontWeight=FontWeights.Bold,Margin=new Thickness(0,0,16,0)});
        var label=sovereignty?"星系 / 联盟":"星系 / 星域";
        bar.Children.Add(new TextBlock{Text=label,VerticalAlignment=VerticalAlignment.Center});
        System.Windows.Automation.AutomationProperties.SetName(search,"搜索"+label);
        bar.Children.Add(search);
        if(sovereignty)
            Dealer.SystemSuggestions.Attach(search,services.Portal.Systems,enabled:()=>party.SelectedIndex<=0,mixed:true);
        else
        {
            search.Width=225;
            search.ToolTip="输入星系或星域的中文名、英文名或 ID，可按方向键选择联想项，回车确认。";
            suggestions=new Dealer.SystemSuggestions(search,services.Portal.Systems,false,null,null,mixed:true,
                items:RegionCandidates,listName:"星系和星域候选");
        }
        filter.ItemsSource=sovereignty?new[]{"全部","增强","变更"}:new[]{"全部","00","低安","高安"};
        filter.SelectedIndex=0;
        filter.ToolTip=sovereignty?"主权状态":"安全等级 · 00 为零安，低安大于 0 且小于 0.45，高安从 0.45 起";
        System.Windows.Automation.AutomationProperties.SetName(filter,sovereignty?"主权状态":"安全等级");
        bar.Children.Add(filter);
        if(sovereignty)
        {
            party.ToolTip="按主权所有者或失去者搜索联盟，失去者只适用于变更";
            bar.Children.Add(party);
            party.SelectionChanged+=(_,_)=>{
                if(party.SelectedIndex==2)filter.SelectedIndex=2;
                Filter();
            };
        }
        scan.Content=sovereignty?"刷新主权":"扫描全宇宙";
        bar.Children.Add(scan);
        Top(status);
        void Col(string title,string path,int width,string? format=null)
        {
            table.Columns.Add(new DataGridTextColumn{Header=title,
                Width=new DataGridLength(width,DataGridLengthUnitType.Star),
                MinWidth=title switch { "北京时间"=>138, "材料效率研究" or "时间效率研究"=>99,
                    "EVE 时间（UTC）"=>138,"剩余时间"=>139,"主权所有者" or "失去者"=>83,"星系" or "星座" or "星域"=>sovereignty?61:77,_=>51 },
                SortMemberPath=path,
                Binding=new Binding(path){StringFormat=format,TargetNullValue="—"}});
        }
        Col("星域","Place.Region",sovereignty?90:115);
        Col("星座","Place.Constellation",sovereignty?86:110);
        Col("星系","Place.System",sovereignty?86:110);
        if(sovereignty)
        {
            void Icon(string path)
            {
                var plate=new FrameworkElementFactory(typeof(Border));
                plate.SetValue(Border.BackgroundProperty,Brushes.LightGray);
                plate.SetValue(Border.CornerRadiusProperty,new CornerRadius(3));
                plate.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
                plate.SetValue(HorizontalAlignmentProperty,HorizontalAlignment.Center);
                var image=new FrameworkElementFactory(typeof(Image));
                image.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
                image.SetValue(HorizontalAlignmentProperty,HorizontalAlignment.Center);
                image.SetValue(HeightProperty,22d);
                image.SetValue(WidthProperty,22d);
                image.SetBinding(DataContextProperty,new Binding(path));
                image.AddHandler(LoadedEvent,new RoutedEventHandler((sender,_)=>{
                    var icon=(Image)sender;
                    icon.DataContextChanged+=ChangeLogo;
                    ShowLogo(icon);
                }));
                image.AddHandler(UnloadedEvent,new RoutedEventHandler((sender,_)=>{
                    var icon=(Image)sender;
                    icon.DataContextChanged-=ChangeLogo;
                    icon.Source=null;
                }));
                plate.AppendChild(image);
                var template=new DataTemplate{VisualTree=plate};
                var empty=new DataTrigger{Binding=new Binding(path),Value=null};
                empty.Setters.Add(new Setter(VisibilityProperty,Visibility.Collapsed));
                template.Triggers.Add(empty);
                table.Columns.Add(new DataGridTemplateColumn{Width=26,CellTemplate=template});
            }
            Col("状态","Kind",65);
            Icon("OldLogo");Col("失去者","From",120);
            Icon("NewLogo");Col("主权所有者","To",135);
            Col("剩余时间","Remaining",154);
            table.Columns.Last().SortMemberPath="When";
            Col("北京时间","Beijing",163);
            var remaining=table.Columns.Single(c=>c.SortMemberPath=="When");
            Col("EVE 时间（UTC）","Eve",163);
            var visible=new HashSet<DataGridRow>();
            table.LoadingRow+=(_,e)=>visible.Add(e.Row);
            table.UnloadingRow+=(_,e)=>visible.Remove(e.Row);
            timer.Tick+=(_,_)=>{
                foreach(var row in visible)
                    if(row.Item is ClaimRow { Kind:"增强" } && remaining.GetCellContent(row) is TextBlock text)
                        text.GetBindingExpression(TextBlock.TextProperty)?.UpdateTarget();
            };
        }
        else
        {
            var choices=new WrapPanel();
            for(int i=0;i<labels.Length;i++)
            {
                Col(labels[i],$"Values[{i}]",i is 1 or 2?130:95,"P2");
                var option=new CheckBox{Content=labels[i],IsChecked=true,Foreground=colors[i],Margin=new Thickness(5,3,10,2)};
                option.Click+=(_,_)=>Chart();
                series.Add(option);choices.Children.Add(option);
            }
            var bottom=new StackPanel{Children={caption,choices,chart}};
            DockPanel.SetDock(bottom,Dock.Bottom);
            root.Children.Add(bottom);
            chart.SizeChanged+=(_,_)=>Chart();
            table.SelectionChanged+=(_,_)=>{
                samples=table.SelectedItem is Cost row?services.IndustryStore.CostSamples((int)row.Place.Id):[];
                Chart();
            };
        }
        root.Children.Add(table);
        Content=root;
        scan.Click+=async (_,_)=>await Load(true);
        search.TextChanged+=(_,_)=>Filter();
        filter.SelectionChanged+=(_,_)=>{
            if(filter.SelectedIndex==1 && party.SelectedIndex==2)party.SelectedIndex=0;
            Filter();
        };
        Window? owner=null;
        void UpdateTimer(object? sender,EventArgs e)
        {
            timer.IsEnabled=sovereignty && owner is { IsActive:true, WindowState:not WindowState.Minimized } && IsVisible;
        }
        IsVisibleChanged+=(_,_)=>UpdateTimer(null,EventArgs.Empty);
        Loaded+=async (_,_)=>{
            if(sovereignty && Window.GetWindow(this) is Window host)
            {
                owner=host;
                host.StateChanged+=UpdateTimer;
                host.Activated+=UpdateTimer;
                host.Deactivated+=UpdateTimer;
                UpdateTimer(null,EventArgs.Empty);
            }
            if(!PublicIntel.Testing)await Load(sovereignty);
        };
        Unloaded+=(_,_)=>{
            if(owner!=null)
            {
                owner.StateChanged-=UpdateTimer;
                owner.Activated-=UpdateTimer;
                owner.Deactivated-=UpdateTimer;
            }
            owner=null;
            timer.Stop();
        };
    }

    void ChangeLogo(object sender,DependencyPropertyChangedEventArgs e)=>ShowLogo((Image)sender);

    async void ShowLogo(Image icon)
    {
        icon.Source=null;
        if(icon.DataContext is not CombatLogo logo)return;
        try
        {
            var image=await CombatEmblems.Shared.Load(logo,!services.Config.OfflineImages && !PublicIntel.Testing);
            if(icon.IsLoaded && Equals(icon.DataContext,logo))icon.Source=image;
        }
        catch(Exception ex){System.Diagnostics.Trace.WriteLine(ex.Message);}
    }

    SystemRow Place(long id)
    {
        var name=map!.SystemsById.TryGetValue(id,out var star)?star.Name.Resolve():$"#{id}";
        return new(id,star==null?"—":map.RegionName(star.RegionId),map.ConstellationName(id),name,LogisticsHop.SecurityZone(star?.Security));
    }

    readonly Dealer.SystemSuggestions? suggestions;

    IEnumerable<StarRegion> MatchingRegions(string query)
    {
        if(map==null || query.Length==0)return [];
        return map.RegionsById.Values.Where(r=>r.Name.Resolve().Contains(query,StringComparison.OrdinalIgnoreCase) ||
            r.Name.En?.Contains(query,StringComparison.OrdinalIgnoreCase)==true || r.Id.ToString().StartsWith(query,StringComparison.Ordinal));
    }

    static bool ExactRegion(StarRegion r,string query)=>r.Name.Resolve().Equals(query,StringComparison.OrdinalIgnoreCase) ||
        string.Equals(r.Name.En,query,StringComparison.OrdinalIgnoreCase) || r.Id.ToString()==query;

    Dealer.SystemSuggestions.Candidate[] RegionCandidates(string query)
    {
        const StringComparison cmp=StringComparison.OrdinalIgnoreCase;
        return MatchingRegions(query)
            .OrderByDescending(r=>ExactRegion(r,query))
            .ThenByDescending(r=>r.Name.Resolve().StartsWith(query,cmp) || r.Name.En?.StartsWith(query,cmp)==true)
            .ThenBy(r=>r.Id).Take(8).Select(r=>{
                var name=r.Name.Resolve();
                if(name.Length==0)name=r.Id.ToString();
                var caption=string.IsNullOrEmpty(r.Name.En)||r.Name.En==name?name:$"{name}   {r.Name.En}";
                return new Dealer.SystemSuggestions.Candidate(caption,$"星域 · {r.Id}",name);
            }).ToArray();
    }

    void Filter()
    {
        if(table.ItemsSource==null)return;
        string query=search.Text.Trim();
        string? selected=filter.SelectedIndex<=0?null:(string)filter.SelectedItem;
        if(selected=="00")selected="零安";
        // Resolve the region only once per keystroke, before filtering thousands of systems.
        var regions=sovereignty ? Array.Empty<StarRegion>() : MatchingRegions(query).ToArray();
        var exact=regions.FirstOrDefault(r=>ExactRegion(r,query));
        var regionIds=regions.Select(r=>r.Id).ToHashSet();
        table.Items.Filter=item=>{
            var claim=item as ClaimRow;
            var p=claim?.Place??((Cost)item).Place;
            if(claim!=null && party.SelectedIndex>0)
            {
                if(party.SelectedIndex==2 && claim.Kind!="变更")return false;
                return (selected==null || selected==claim.Kind) &&
                    (party.SelectedIndex==1?claim.To:claim.From).Contains(query,StringComparison.OrdinalIgnoreCase);
            }
            if(selected!=null && (sovereignty?claim?.Kind:p.Zone)!=selected)return false;
            if(query.Length==0)return true;
            var star=map!.SystemsById.GetValueOrDefault(p.Id);
            if(exact!=null)return star?.RegionId==exact.Id;
            if(star!=null && regionIds.Contains(star.RegionId))return true;
            return $"{p.System} {p.Constellation} {p.Region} {p.Id} {claim?.From} {claim?.To}".Contains(query,StringComparison.OrdinalIgnoreCase)
                || star?.Name.En?.Contains(query,StringComparison.OrdinalIgnoreCase)==true;
        };
        if(!sovereignty)
        {
            status.Text=(query.Length>0 || selected!=null?$"匹配 {table.Items.Count:N0} / ":"")+costReport;
            if(table.SelectedItem==null && table.Items.Count>0)table.SelectedIndex=0;
        }
    }

    internal string Report => status.Text;
    internal async Task Load(bool refresh)
    {
        if(busy)return;
        busy=true;
        scan.IsEnabled=false;
        status.Text="正在读取 CCP 数据…";
        try
        {
            map=new StarmapIndex((await services.Portal.Atlas()).Map);
            if(sovereignty)
            {
                if(host is MainWindow { StartupSovereignty:{IsCompleted:false} startup })await startup;
                bool HasData()=>PublicIntel.Available("sovereignty/campaigns") && PublicIntel.Available("sovereignty/systems");
                if(!refresh && !HasData())
                {
                    status.Text="本机暂无主权快照。联网后点击「刷新主权」建立基线。";
                    return;
                }
                try { await Claims(refresh); }
                catch(FileNotFoundException) when(!refresh)
                {
                    status.Text="本机暂无主权快照。联网后点击「刷新主权」建立基线。";
                }
                catch(Exception ex) when(refresh)
                {
                    if(!HasData())
                    {
                        status.Text="刷新失败 · "+PublicIntel.DisplayError(ex)+" · 本机暂无主权快照。";
                        return;
                    }
                    try { await Claims(false); }
                    catch(FileNotFoundException)
                    {
                        status.Text="刷新失败 · "+PublicIntel.DisplayError(ex)+" · 本机暂无主权快照。";
                        return;
                    }
                    status.Text="刷新失败，显示缓存 · "+PublicIntel.DisplayError(ex)+" · "+status.Text;
                }
            }
            else
            {
                var data=await Task.Run(()=>services.IndustryStore.CostSamples());
                string warning="";
                if(refresh || (!PublicIntel.Testing && (data.Count==0 || DateTimeOffset.FromUnixTimeSeconds(data[0].Stamp).UtcDateTime.Date<DateTime.UtcNow.Date)))
                {
                    try
                    {
                        if(host==null) await Task.Run(()=>services.Industry.SyncCostIndicesAsync());
                        else
                        {
                            bool updated=false;
                            await host.RunReadAsync("刷新系统成本指数", async (progress,ct)=>
                            {
                                var count=await Task.Run(()=>services.Industry.SyncCostIndicesAsync(ct),ct);
                                updated=true;
                                progress.Report(($"已更新 {count:N0} 个星系",100));
                            }, resourceKey:"cost-indices");
                            if(!updated)warning="更新未完成，显示缓存 · ";
                        }
                        data=await Task.Run(()=>services.IndustryStore.CostSamples());
                    }
                    catch(Exception ex) when(data.Count>0) { warning="更新失败，显示缓存 · "+PublicIntel.DisplayError(ex)+" · "; }
                }
                var rows=data.Select(r=>new Cost(Place(r.SystemId),r.Values)).ToList();
                table.ItemsSource=rows;
                costReport=data.Count==0?"请点击扫描全宇宙。每个 UTC 日期保留最后一次扫描，最长 365 天。":
                    warning+$"{data.Count:N0} 个星系 · 本机时间 {DateTimeOffset.FromUnixTimeSeconds(data[0].Stamp).LocalDateTime:g} · 点击星系查看每日趋势";
            }
            Filter();
        }
        catch(Exception ex){status.Text="刷新失败 · "+PublicIntel.DisplayError(ex);}
        finally{scan.IsEnabled=true;busy=false;}
    }

    internal static async Task RefreshSovereignty(DesktopServices services)
    {
        try { await ReadClaims(services,true); }
        catch(Exception ex){System.Diagnostics.Trace.WriteLine("主权启动刷新失败 · "+PublicIntel.DisplayError(ex));}
    }

    static async Task<(Campaign[] Campaigns,List<IntelHistory.Change> Changes,DateTimeOffset Stamp)> ReadClaims(DesktopServices services,bool refresh)
    {
        var campaignsTask=PublicIntel.Read<Campaign[]>("sovereignty/campaigns",diskOnly:!refresh);
        var mapTask=PublicIntel.Read<PublicIntel.Map>("sovereignty/systems",diskOnly:!refresh);
        await Task.WhenAll(campaignsTask,mapTask);
        var snapshot=PublicIntel.Cached<PublicIntel.Map>("sovereignty/systems")!;
        var changes=await Task.Run(()=>RecordClaims(services.Db,snapshot));
        return (await campaignsTask,changes,snapshot.Time);
    }

    internal static List<IntelHistory.Change> RecordClaims(DealerDb db,PublicIntel.Snapshot<PublicIntel.Map> snapshot)
    {
        if(snapshot.Value.solar_systems is not {Length:>=1000} systems)throw new InvalidDataException("主权快照不完整");
        var states=new Dictionary<long,long>(systems.Length);
        foreach(var s in systems)
        {
            if(s.claim?.alliance is {alliance_id:>0} a) states.Add(s.solar_system_id,a.alliance_id);
            else if(s.claim?.unclaimed==true) states.Add(s.solar_system_id,0);
            else if(s.claim?.faction is {faction_id:>0} npc) states.Add(s.solar_system_id,-npc.faction_id);
        }
        return new IntelHistory(db).SovereigntyChanges(states,snapshot.Time.ToUnixTimeSeconds());
    }

    async Task Claims(bool refresh)
    {
        var (campaigns,changes,stamp)=await ReadClaims(services,refresh);
        var owners=campaigns.Select(x=>x.defender_id).Where(id=>id>0)
            .Concat(changes.SelectMany(x=>new[]{x.Previous,x.Current})).Where(id=>id!=0).Distinct().ToArray();
        var ids=owners.Select(Math.Abs).Distinct().ToArray();
        var names=await Task.Run(()=>services.Characters.GetUniverseNames(ids));
        foreach(var batch in ids.Where(id=>!names.ContainsKey(id) && refresh).Chunk(500))
        {
            try
            {
                var res=await services.Esi.PostAsync("/universe/names/",batch);
                var resolved=EsiClient.Deserialize<Owner[]>(res.Body)
                    .Where(x=>batch.Contains(x.id) && !string.IsNullOrWhiteSpace(x.name)).ToArray();
                services.Characters.UpsertUniverseNames(resolved.Select(x=>(x.id,x.name,"owner")).ToList());
                foreach(var entry in resolved)names[entry.id]=entry.name;
            }
            catch(Exception ex){System.Diagnostics.Trace.WriteLine(ex.Message);}
        }
        foreach(var id in owners.Where(id=>id>0 && !names.ContainsKey(id) && refresh).Take(8))
        {
            try
            {
                var identity=await PublicIntel.Read<PublicIntel.Identity>($"alliances/{id}");
                if(string.IsNullOrWhiteSpace(identity.name))continue;
                names[id]=identity.name;
                services.Characters.UpsertUniverseNames([(id,identity.name,"alliance")]);
            }
            catch(Exception ex){System.Diagnostics.Trace.WriteLine(ex.Message);}
        }
        string Name(long id)=>id==0?"无主权":names.GetValueOrDefault(Math.Abs(id),$"#{Math.Abs(id)}");
        static CombatLogo? Logo(long id)=>id==0?null:new(Math.Abs(id),id>0);
        var rows=campaigns.Where(x=>x.event_type is "ihub_defense" or "tcu_defense")
            .OrderBy(x=>x.start_time).Select(x=>new ClaimRow(Place(x.solar_system_id),"增强","—",x.defender_id>0?Name(x.defender_id):"未知",null,x.defender_id>0?Logo(x.defender_id):null,x.start_time)).ToList();
        int count=rows.Count;
        rows.AddRange(changes.Select(x=>new ClaimRow(Place(x.SystemId),"变更",Name(x.Previous),Name(x.Current),Logo(x.Previous),Logo(x.Current),DateTimeOffset.FromUnixTimeSeconds(x.Time))));
        table.ItemsSource=rows;
        status.Text=$"增强 {count} · 变更 {changes.Count} · 首次扫描建立基线，时间列为出增强 / 本机观测变更。快照 {stamp.LocalDateTime:g}";
    }

    void Chart()
    {
        chart.Children.Clear();
        if(table.SelectedItem is not Cost row){caption.Text="选择星系查看成本指数";return;}
        var active=Enumerable.Range(0,6).Where(i=>series[i].IsChecked==true).ToArray();
        caption.Text=$"{row.Place.System} · {samples.Count} 天记录 · 最近 365 天";
        if(samples.Count==0 || active.Length==0 || chart.ActualWidth<120)return;
        var max=Math.Max(0.001,samples.Max(s=>active.Select(i=>s.Values[i]??0).Max()));
        void Label(double x,double y,string text)
        {
            var label=new TextBlock{Text=text,FontSize=11};
            Canvas.SetLeft(label,x);Canvas.SetTop(label,y);chart.Children.Add(label);
        }
        DateTime Date(long stamp)=>DateTimeOffset.FromUnixTimeSeconds(stamp).UtcDateTime.Date;
        var first=Date(samples[0].Stamp);
        var last=Date(samples[^1].Stamp);
        Label(0,0,max.ToString("P2"));Label(0,92,"0%");Label(53,109,first.ToString("yyyy-MM-dd"));
        if(first!=last)Label(chart.ActualWidth-85,109,last.ToString("yyyy-MM-dd"));
        foreach(int i in active)
        {
            var path=new Polyline{Stroke=colors[i],StrokeThickness=2};
            chart.Children.Add(path);
            foreach(var sample in samples)
            {
                if(sample.Values[i] is not double value)continue;
                var x=58+(chart.ActualWidth-78)*(Date(sample.Stamp)-first).Days/Math.Max(1,(last-first).Days);
                var y=99-90*value/max;
                path.Points.Add(new Point(x,y));
                var dot=new Ellipse{Fill=colors[i],Width=6,Height=6,ToolTip=$"{Date(sample.Stamp):yyyy-MM-dd} · {labels[i]} {value:P3}"};
                Canvas.SetLeft(dot,x-3);Canvas.SetTop(dot,y-3);chart.Children.Add(dot);
            }
        }
    }
}
