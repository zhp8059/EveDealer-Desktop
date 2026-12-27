using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using EveDealer.Core.Services;

namespace EveDealer.Desktop.Views;

internal sealed class BattleReportWindow:Window
{
    internal BattleComparison Board {get;}
    readonly TabControl tabs=new();
    readonly TextBox search=new(){Width=185,Margin=new Thickness(5,0,6,0)};
    internal readonly Button LoadPictures=new(){Content="加载图像",Margin=new Thickness(0,0,8,0),Visibility=Visibility.Collapsed,
        ToolTip="当前仅查看本机缓存。点击后在本次窗口中按需从 CCP 图像服务补取缺失的角色头像和舰船图标。"};
    readonly TextBlock count=new(){VerticalAlignment=VerticalAlignment.Center};
    readonly TextBlock note=new(){TextTrimming=TextTrimming.CharacterEllipsis,Margin=new Thickness(2,4,2,2)};
    readonly Dictionary<TabItem,(DataGrid Grid,string Help,Func<Array> Materialize)> pages=[];
    readonly System.Windows.Threading.DispatcherTimer delay=new(){Interval=TimeSpan.FromMilliseconds(180)};

    public BattleReportWindow(Window owner,BattleReports report,BattleSides sides,Dictionary<long,string> names,
        Dictionary<int,string> ships,Dictionary<int,ImageSource> images,string scope,Dictionary<int,string> groups,
        Dictionary<int,MaoshaPort.Starmap.StarSystem> stars,Dictionary<long,ImageSource?> logos)
    {
        Title="战场复盘 · 战斗报表";
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        Width=Math.Min(1250,Math.Max(650,owner.ActualWidth-32));
        Height=Math.Min(780,Math.Max(490,owner.ActualHeight-44));
        MinWidth=560;MinHeight=460;
        SetResourceReference(BackgroundProperty,"PanelBgBrush");
        SetResourceReference(ForegroundProperty,"TextPrimaryBrush");
        var root=new DockPanel();
        var panel=new Border{Padding=new Thickness(12),Child=root};
        panel.SetResourceReference(BackgroundProperty,"PanelBgBrush");
        Content=panel;
        void Top(UIElement e){DockPanel.SetDock(e,Dock.Top);root.Children.Add(e);}
        string Side(int i)=>i<0?"无角色 ID":sides.Labels[i];
        string OwnerName(long id)=>id<=0?"—":names.GetValueOrDefault(id,"#"+id);
        string Ship(int id)=>id>0?ships.GetValueOrDefault(id,"#"+id):"未提供船型";
        static decimal? Known(BattleReports.Totals r)=>r.Losses==0 || r.Priced>0?r.Value:null;
        static int? Finals(BattleReports.Totals r)=>r.UnknownFinals>0?null:r.Finals;
        static decimal? Out(BattleReports.Totals r)=>r.MissingOut>0?null:r.Dealt;
        static decimal? In(BattleReports.Totals r)=>r.MissingIn>0?null:r.Taken;
        var t=report.Total;
        Top(new TextBlock{Text=scope,TextTrimming=TextTrimming.CharacterEllipsis,ToolTip=scope});
        Top(new TextBlock{FontSize=15,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,8),
            Text=$"{report.People.Count:N0} 人    损失 {t.Losses:N0} 条    已知估值 {(Known(t)?.ToString("N2")??"未知")} ISK（{t.Priced:N0}/{t.Losses:N0}）    输出 {BattleComparison.Output(t)}"+
            (report.Teams.TryGetValue(-1,out var anonymous)?$"（含无角色 ID {BattleComparison.Output(anonymous)}）":"")+
            $"    承伤 {BattleComparison.Taken(t)}"+
            (t.MissingIn+t.MissingOut>0?$"    缺失伤害 {t.MissingIn+t.MissingOut:N0} 条":"")});
        System.Windows.Automation.AutomationProperties.SetName(search,"筛选报表");
        Top(new WrapPanel{Margin=new Thickness(0,0,0,5),Children={new TextBlock{Text="表内筛选",VerticalAlignment=VerticalAlignment.Center},search,LoadPictures,count}});
        DockPanel.SetDock(note,Dock.Bottom);
        root.Children.Add(note);
        root.Children.Add(tabs);
        Board=new(report,sides,names,ships,images,groups,stars.ToDictionary(x=>x.Key,x=>x.Value.Name.Resolve()),logos);
        Dealer.SystemSuggestions.Attach(search,()=>Task.FromResult(new Dealer.SystemCatalog(stars.Select(x=>
            new LogisticsRouteSystem(x.Key,x.Value.Name.Resolve(),x.Value.Name.En,x.Value.Security)))),
            enabled:()=>tabs.SelectedIndex==0 && Board.Timeline.IsChecked==true,mixed:true);
        tabs.Items.Add(new TabItem{Header="阵营对照",Content=Board});

        Add("势力总览",report.Teams.OrderBy(x=>x.Key).Select(x=>new{
            势力=Side(x.Key),人数=x.Value.Pilots.Count,损失=x.Value.Losses,已知估值=Known(x.Value),
            已估=x.Value.Priced,输出=Out(x.Value),承伤=In(x.Value),最后一击=Finals(x.Value),参与击毁=x.Value.Participations}),
            "按势力独立去重。同一角色可出现在不同势力，全场人数只计一次。无角色 ID 的伤害单列。");
        Add("伤害统计",report.Damage.OrderByDescending(x=>x.Value.Dealt).Select(x=>new{
            攻击方=Side(x.Key.Source),受损方=Side(x.Key.Target),输出=Out(x.Value),
            输出占比=t.Dealt>0 && t.MissingOut==0?(decimal?)x.Value.Dealt/t.Dealt:null,
            攻击人数=x.Value.Pilots.Count,参与击毁=x.Value.Participations,最后一击=Finals(x.Value),缺伤害=x.Value.MissingOut}),
            "按攻击方与受损方交叉统计，包含同方伤害。输出和承伤分别来自 ESI 报告值。缺数据时显示 —。");
        Add("参战人员",report.People.OrderByDescending(x=>x.Value.Dealt).Select(x=>new{
            角色=OwnerName(x.Key),舰船=string.Join("、",x.Value.Ships.Order().Select(Ship)),
            图标ID=x.Value.Ships.Count>0?x.Value.Ships.Min():0,图标=images.GetValueOrDefault(x.Value.Ships.Count>0?x.Value.Ships.Min():0),
            势力=string.Join(" / ",x.Value.Sides.Order().Select(Side)),
            输出=Out(x.Value),承伤=In(x.Value),参与击毁=x.Value.Participations,最后一击=Finals(x.Value),损失=x.Value.Losses,
            已知估值=Known(x.Value),已估=x.Value.Priced,军团=OwnerName(x.Value.Corporation),
            联盟=OwnerName(x.Value.Alliance),首次=x.Value.First.UtcDateTime,末次=x.Value.Last.UtcDateTime,角色ID=x.Key}),
            "按角色 ID 去重，含受害者及攻击者。参与击毁按不同邮件计。组织取最后一次记录。无角色 ID 的条目不计入人数。");
        var denominators=report.Fleet.GroupBy(x=>x.Key.Side).ToDictionary(g=>g.Key,g=>g.Sum(x=>(long)x.Value.Pilots.Count));
        Add("舰队编成",report.Fleet.OrderBy(x=>x.Key.Side).ThenByDescending(x=>x.Value.Pilots.Count).Select(x=>new{
            势力=Side(x.Key.Side),图标ID=x.Key.Ship,图标=images.GetValueOrDefault(x.Key.Ship),舰船=Ship(x.Key.Ship),人数=x.Value.Pilots.Count,编成占比=denominators[x.Key.Side]>0?(decimal?)x.Value.Pilots.Count/denominators[x.Key.Side]:null,
            损失=x.Value.Losses,输出=Out(x.Value),承伤=In(x.Value),参与击毁=x.Value.Participations,已知估值=Known(x.Value),已估=x.Value.Priced,类型ID=x.Key.Ship}),
            "同方同船型每名角色只计一次，换船会分列。占比按该方的角色与船型组合计算。无角色 ID 的受害舰仅计损失，无法推算全部在场舰船。");
        search.TextChanged+=(_,_)=>{delay.Stop();delay.Start();};
        delay.Tick+=(_,_)=>Refresh();
        tabs.SelectionChanged+=(_,e)=>{if(e.OriginalSource==tabs)Refresh();};
        Closed+=(_,_)=>delay.Stop();
        tabs.SelectedIndex=0;
        Refresh();
    }

    // A WPF owned window stays above its owner even when the user activates the dashboard.
    internal async Task ShowAlongsideAsync(Window dashboard)
    {
        var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDashboardClosed(object? sender,EventArgs e)=>Close();
        Closed+=(_,_)=>closed.TrySetResult();
        dashboard.Closed+=OnDashboardClosed;
        try { Show(); await closed.Task; }
        finally { dashboard.Closed-=OnDashboardClosed; }
    }

    internal void ConfigurePictures(BattleReportImages? local,BattleReportImages network,bool offline=false)
    {
        var onlyLocal=new CheckBox{Content="图像离线",IsChecked=offline && local!=null,IsEnabled=local!=null,
            VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(3,0,8,0),
            ToolTip="仅当前报表。勾选后停止联网补图，只使用已有缓存和本地图标。默认模式可在设置中调整。"};
        if(LoadPictures.Parent is Panel panel)panel.Children.Insert(panel.Children.IndexOf(LoadPictures),onlyLocal);
        LoadPictures.Visibility=Visibility.Visible;
        void Apply()
        {
            bool fromDisk=onlyLocal.IsChecked==true;
            SetValue(BattleThumb.CatalogProperty,fromDisk?local:network);
            LoadPictures.Content=fromDisk?"重读本地图像":"重试缺图";
            LoadPictures.ToolTip=fromDisk?"重新检查本地缓存。取消勾选可从 CCP 补图。":
                "自动补齐可见角色头像和舰图。只向 CCP 图像服务发送公开数字 ID，关闭报表即停止。";
        }
        Closed+=(_,_)=>{
            local?.Dispose();
            network.Dispose();
            ClearValue(BattleThumb.CatalogProperty);
        };
        onlyLocal.Click+=(_,_)=>Apply();
        LoadPictures.Click+=(_,_)=>((BattleReportImages)GetValue(BattleThumb.CatalogProperty)).Retry();
        Apply();
    }

    void Add<T>(string title,IEnumerable<T> rows,string help)
    {
        var grid=new DataGrid{IsReadOnly=true,CanUserAddRows=false,AutoGenerateColumns=false,
            EnableRowVirtualization=true,EnableColumnVirtualization=true,HeadersVisibility=DataGridHeadersVisibility.Column,
            ClipboardCopyMode=DataGridClipboardCopyMode.IncludeHeader};
        VirtualizingPanel.SetVirtualizationMode(grid,VirtualizationMode.Recycling);
        foreach(var p in typeof(T).GetProperties())
        {
            var path=p.Name;
            if(path is "图标" or "图标ID")continue;
            if(path is "舰船" or "角色")
            {
                grid.Columns.Add(new DataGridTemplateColumn{Header=path,SortMemberPath=path,Width=path=="舰船"?235:165,
                    CellTemplate=ShipCell(path,path=="舰船"?"图标ID":"角色ID"),ClipboardContentBinding=new Binding(path)});
                continue;
            }
            string? format=path switch{
                "已知估值"=>"N2","编成占比" or "输出占比"=>"P2","首次" or "末次"=>"MM-dd HH:mm:ss",
                "类型ID" or "角色ID"=>null,_=>p.PropertyType==typeof(string)?null:"N0"};
            var style=new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,TextAlignment.Center));
            style.Setters.Add(new Setter(VerticalAlignmentProperty,VerticalAlignment.Center));
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis));
            style.Setters.Add(new Setter(ToolTipProperty,new Binding("Text"){RelativeSource=RelativeSource.Self}));
            grid.Columns.Add(new DataGridTextColumn{Header=path switch{"已知估值"=>"已知估值 ISK","首次" or "末次"=>path+" UTC",_=>path},
                Binding=new Binding(path){StringFormat=format,TargetNullValue="—"},SortMemberPath=path,ElementStyle=style,
                Width=path switch{"舰船"=>205,"角色" or "军团" or "联盟" or "已知估值"=>151,
                    "首次" or "末次"=>125,"输出" or "承伤" or "角色ID"=>110,"人数" or "已估" or "损失"=>68,_=>91}});
        }
        var tab=new TabItem{Header=title,Content=grid};
        pages.Add(tab,(grid,help,()=>rows.ToArray()));tabs.Items.Add(tab);
    }

    internal static DataTemplate ShipCell(string path,string? idPath=null)
    {
        var panel=new FrameworkElementFactory(typeof(DockPanel));
        var icon=new FrameworkElementFactory(idPath==null?typeof(Image):typeof(BattleThumb));
        icon.SetValue(WidthProperty,20d);
        icon.SetValue(HeightProperty,20d);
        icon.SetValue(MarginProperty,new Thickness(3,0,5,0));
        if(idPath==null)icon.SetBinding(Image.SourceProperty,new Binding("图标"));
        else
        {
            icon.SetBinding(BattleThumb.IdProperty,new Binding(idPath));
            icon.SetValue(BattleThumb.ShipProperty,path=="舰船");
            if(path=="舰船")icon.SetBinding(BattleThumb.PreviewProperty,new Binding("图标"));
        }
        panel.AppendChild(icon);
        var label=new FrameworkElementFactory(typeof(TextBlock));
        label.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
        label.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);
        label.SetBinding(TextBlock.TextProperty,new Binding(path));
        label.SetBinding(ToolTipProperty,new Binding(path));
        panel.AppendChild(label);
        return new DataTemplate{VisualTree=panel};
    }

    void Refresh()
    {
        delay.Stop();
        if(tabs.SelectedItem is not TabItem tab)return;
        var key=search.Text.Trim();
        if(tab.Content==Board)
        {
            Board.Render(key);
            count.Text="筛选仅影响明细 · 时间线仅同秒并排";
            note.ToolTip=note.Text="效率为对方损失占两方总损失的比例。参战人数按角色去重，编成按最后记录的组织归类。无角色 ID 的攻击见伤害统计。";
            return;
        }
        var (grid,help,materialize)=pages[tab];
        grid.ItemsSource??=materialize();
        grid.Items.Filter=key.Length==0?null:row=>row.ToString()!.Contains(key,StringComparison.OrdinalIgnoreCase);
        if(grid.Items.Count>0)grid.ScrollIntoView(grid.Items[0]);
        count.Text=$"{grid.Items.Count:N0} 行 · 可排序，Ctrl+C 复制选中行 · 表内筛选不改变上方总计";
        note.ToolTip=note.Text=help;
    }
}
