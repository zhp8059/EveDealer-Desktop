using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using MaoshaPort.Starmap;
using OrgRow=EveDealer.Desktop.Services.BattleAssets.Organization;

namespace EveDealer.Desktop.Views;

internal sealed class BattleView:UserControl
{
    readonly DesktopServices services;
    readonly string folder;
    readonly TextBox reportLink=new(){Width=348,ToolTip="支持 br.evetools.org/br/…、br.scers.cn/s/…、warbeacon.net/br/report/…"};
    readonly Button reports=new(){Content="战斗报表",IsEnabled=false,ToolTip="按当前星系、筛选和游标统计伤害、人员和编成"};
    readonly CheckBox plane=new(){Content="XZ 网格",IsChecked=BattlePlot.DefaultShowPlane,VerticalAlignment=VerticalAlignment.Center,
        ToolTip="XZ 参考面与 XYZ 三轴使用同一动态间距，右上角显示实际格距。聚焦后以选中损失点为原点。"};
    readonly WrapPanel battlefields=new();
    readonly ComboBox battlefield=new(){Width=192,ToolTip=$"按 {BattleClusters.RangeKm:N0} km 连通范围划分，切换取景保留星系统计与时间游标"};
    readonly ComboBox minimum=new(){Width=118,ItemsSource=new[]{"全部估值","≥ 1000 万","≥ 1 亿","≥ 10 亿","≥ 100 亿"},SelectedIndex=0,ToolTip="最低损失 ISK。选择门槛后排除未知估值。"};
    readonly ComboBox landmarksMenu=new(){Width=152,ToolTip="查看本星系全部星门和 NPC 空间站，选择后聚焦位置"};
    readonly ComboBox scenery=new(){Width=108,Visibility=Visibility.Collapsed,
        ItemsSource=new[]{"战场参照","星系全景","仅战损"},SelectedIndex=0,
        ToolTip="战场参照保留局部比例，距离相对战场中心或聚焦位置。星系全景显示恒星、行星、卫星、星门与 NPC 空间站。悬停查看名称，滚轮缩放。"};
    readonly ComboBox heat=new(){ItemsSource=new[]{"损失数量","损失估值"},SelectedIndex=0,Width=100,Visibility=Visibility.Collapsed};
    readonly ComboBox faction=new(){Width=108,Visibility=Visibility.Collapsed,ToolTip="按受损方筛选"};
    readonly ComboBox saved=new(){Width=372,DisplayMemberPath="Label"};
    readonly ComboBox source=new(){ItemsSource=new[]{"本地 KB 文件","ESI 战争 ID","启用 zKillboard"},SelectedIndex=0,Width=146};
    readonly TextBox war=new(){Width=90,Visibility=Visibility.Collapsed};
    readonly TextBox systems=new(){Width=165,Text="吉他",ToolTip="中英文全名或 ID，逗号分隔，最多 16 个"};
    readonly TextBox start=new(){Width=147};
    readonly TextBox end=new(){Width=147};
    readonly TextBlock status=new(){TextTrimming=TextTrimming.CharacterEllipsis,Margin=new Thickness(3)};
    readonly TextBlock coverage=Label("");
    readonly ProgressBar progressBar=new(){Height=3,Visibility=Visibility.Collapsed};
    readonly WrapPanel legend=new();
    readonly TextBlock summary=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(3)};
    readonly ComboBox focus=new(){Width=116,DisplayMemberPath="Label"};
    readonly ComboBox mode=new(){Width=114,ItemsSource=new[]{"单星系 3D","多星系汇总","星图热度"},SelectedIndex=0};
    readonly ComboBox segment=new(){Width=200,DisplayMemberPath="Label",Visibility=Visibility.Collapsed,
        ToolTip="3D 每段最长 48 小时（UTC）。多星系汇总和星图热度可查看全部日期。"};
    readonly WrapPanel speeds=new(){HorizontalAlignment=HorizontalAlignment.Center};
    readonly TextBox filter=new(){Width=124,ToolTip="按舰船、船型、受害者、军团或联盟筛选"};
    readonly TextBlock stamp=new(){VerticalAlignment=VerticalAlignment.Center,MinWidth=160};
    readonly Slider slider=new(){Minimum=0,Maximum=1,IsMoveToPointEnabled=true,VerticalAlignment=VerticalAlignment.Center};
    readonly TextBlock details=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(4)};
    readonly ListBox list=new(){ItemTemplate=BattleReportWindow.ShipCell("Text")};
    readonly TextBlock hint=new(){Text="从上方选择数据源导入，或离线打开已有快照。\n\n单星系 3D  ·  吨位图标，左键旋转，Shift + 左键绕 Z 轴旋转，右键平移，滚轮缩放。\n多星系汇总  ·  共用 UTC 时间轴，各星系独立缩放。\n星图热度  ·  选择节点查看星系损失。",TextWrapping=TextWrapping.Wrap,
        VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center,LineHeight=24};
    readonly Button cancel=new(){Content="取消导入",IsEnabled=false};
    readonly Grid body=new();
    readonly CheckBox chartOptions=new(){Content="筛选与缩放",Margin=new Thickness(20,0,0,0),VerticalAlignment=VerticalAlignment.Center};
    readonly Expander timeline=new(){Padding=new Thickness(1),Visibility=Visibility.Collapsed};
    readonly TextBlock timelineProgress=Label("");
    Action? syncTimeline;
    void RefreshTimeline()
    {
        timeline.Visibility=plot?.Mode==0?Visibility.Visible:Visibility.Collapsed;
        syncTimeline=null;
        timeline.Content=timeline.IsExpanded && plot?.Mode==0 ?
            BattleTimeline.Panel(plot,VisibleSeries().Items,Seek,k=>Pick(k.SystemId,k),chartOptions,timelineProgress,out syncTimeline) : null;
        timelineProgress.Visibility=syncTimeline==null?Visibility.Collapsed:Visibility.Visible;
    }
    readonly DockPanel side=new(){Width=230};
    readonly DispatcherTimer timer=new(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(50)};
    readonly DispatcherTimer searchDelay=new(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(180)};
    readonly Stopwatch elapsed=new();
    readonly Button play=new(){Content="播放"};
    readonly Expander panel=new(){IsExpanded=true,Header="导入战报链接 / KB / ESI · UTC 起止时间，含起点不含终点"};
    record FileRow(string Label,string Path);
    internal record ReplaySegment(BattleScope Scope)
    {
        public string Label=>$"{Scope.From:MM-dd HH:mm} – {Scope.To:MM-dd HH:mm}";
    }

    internal static IEnumerable<ReplaySegment> Segments(BattleScope scope)
    {
        var limit=TimeSpan.FromHours(48);
        for(var from=scope.From;from<scope.To;from+=limit)
        {
            if(scope.To-from<=limit){yield return new(scope with{From=from});yield break;}
            yield return new(scope with{From=from,To=from+limit});
        }
    }

    record StarRow(int Id,string Label);
    record EventRow(Loss Kill,string Text,ImageSource? 图标);
    OrgRow[] organizations=[];
    BattleSnapshot? data;
    BattlePlot? plot;
    Dictionary<int,string> ships=[];
    CancellationTokenSource? running;
    double origin;
    bool updating;
    DateTimeOffset? pickTime;
    BattleScope? trimmed;
    internal static DateTimeOffset ParseUtc(string text)=>DateTimeOffset.ParseExact(text.Trim(),
        ["yyyy-MM-dd HH:mm","yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm zzz","yyyy-MM-dd HH:mm:ss zzz",
         "yyyy-MM-dd'T'HH:mmK","yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
        CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal);
    Window? host;
    BattleReportWindow? reportWindow;
    internal void CloseReport()=>reportWindow?.Close();
    string Current=>Path.Combine(folder,data!.Id.ToString("N"));
    static Button ActionButton(string label,RoutedEventHandler handler)
    {
        var button=new Button{Content=label,Margin=new Thickness(2,0,2,0)};
        button.Click+=handler;
        return button;
    }
    static TextBlock Label(string text)=>new(){Text=text,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(4,0,4,0)};
    public BattleView(DesktopServices services)
    {
        this.services=services;
        folder=Path.Combine(services.Config.DataDirectory,"battles");
        Dealer.SystemSuggestions.Attach(systems,services.Portal.Systems,multiple:true);
        var root=new DockPanel{Margin=new Thickness(8)};
        void Dock(UIElement e,Dock place=System.Windows.Controls.Dock.Top){DockPanel.SetDock(e,place);root.Children.Add(e);}
        cancel.Click+=(_,_)=>running?.Cancel();
        body.Children.Add(hint);
        list.SetResourceReference(BackgroundProperty,"PanelBgBrush");
        list.SetResourceReference(ForegroundProperty,"TextPrimaryBrush");
        var head=new WrapPanel{Children={new TextBlock{Text="战场复盘  ",FontSize=19,FontWeight=FontWeights.Bold},saved,
            ActionButton("打开快照",async (_,_)=>await Run(false)),ActionButton("删除快照",(_,_)=>Delete()),cancel}};
        System.Windows.Automation.AutomationProperties.SetName(saved,"离线战报，战斗时间、星系与文件大小");
        saved.SelectionChanged+=(_,_)=>saved.ToolTip=(saved.SelectedItem as FileRow)?.Label;
        head.Children.Add(reports);
        reports.Click+=async (_,_)=>await OpenReports();
        Dock(head);
        System.Windows.Automation.AutomationProperties.SetName(reportLink,"EVE Tools、SCERS 或 WarBeacon 公开战报链接");
        System.Windows.Automation.AutomationProperties.SetName(slider,"UTC 时间轴");
        var links=new WrapPanel{Margin=new Thickness(0,3,0,3),Children={
            Label("战报链接"),reportLink,ActionButton("从链接导入",async (_,_)=>await RunCore(true,reportLink.Text)),
            Label("EVE Tools / SCERS / WarBeacon · 导入时对应站点可见公开编号和 IP。")}};
        void Range(int days)
        {
            var to=DateTime.UtcNow;
            end.Text=to.ToString("yyyy-MM-dd HH:mm");
            start.Text=(days==0?to.AddHours(-1):to.AddDays(-days)).ToString("yyyy-MM-dd HH:mm");
        }
        Range(0);
        var info=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new Thickness(3)};
        void Explain()
        {
            war.Visibility=source.SelectedIndex==1?Visibility.Visible:Visibility.Collapsed;
            info.Text=source.SelectedIndex switch{
                2=>"手动导入会将星系 ID、年月和页码发送给 zKillboard，该网站可见 IP。详情来自 CCP ESI。最近约 5 分钟可能未收录。",
                1=>"输入战争 ID。只读取该战争的公开 ESI 邮件，无市场估值。最多 10,000 条候选。",
                _=>"选择本地 KB JSON 数组，含 killmail_id、killmail_time、solar_system_id 和 zkb.hash。仅向 CCP 核对详情。"};
        }
        source.SelectionChanged+=(_,_)=>Explain();Explain();
        panel.Content=new StackPanel{Children={links,new WrapPanel{Children={source,war,Label("星系"),systems,Label("从"),start,Label("至"),end,
            ActionButton("近 48 小时",(_,_)=>Range(2)),ActionButton("近 30 天",(_,_)=>Range(30)),ActionButton("导入",async (_,_)=>await Run(true))}},info}};
        Dock(panel);
        start.ToolTip=end.ToolTip="默认 UTC，也可输入 2026-12-21 18:30 +08:00 或 ISO 8601 时间";
        Dock(progressBar);
        var infoLine=new DockPanel();
        infoLine.Children.Add(coverage);infoLine.Children.Add(status);
        Dock(infoLine);
        var options=new WrapPanel{Children={mode,focus,segment,Label("筛选"),filter,ActionButton("复位",(_,_)=>plot?.Reset()),
            ActionButton("势力划分",(_,_)=>EditSides(false)),ActionButton("改派本条",(_,_)=>EditSides(true))}};
        plane.Click+=(_,_)=>{if(plot!=null){plot.ShowPlane=plane.IsChecked==true;plot.Redraw();}};
        options.Children.Add(plane);
        options.Children.Add(scenery);
        options.Children.Add(landmarksMenu);
        System.Windows.Automation.AutomationProperties.SetName(landmarksMenu,"星门与空间站");
        landmarksMenu.SelectionChanged+=(_,_)=>
        {
            if(plot==null || landmarksMenu.SelectedItem is not ComboBoxItem{Tag:BattleLandmark mark})return;
            if(plot.Clusters.Length>1)battlefield.SelectedIndex=plot.Clusters.Length;
            plot.FocusPosition(mark.Position);
            landmarksMenu.SelectedIndex=0;
        };
        options.Children.Add(minimum);
        minimum.SelectionChanged+=(_,_)=>Filter();
        System.Windows.Automation.AutomationProperties.SetName(minimum,"最低损失 ISK");
        System.Windows.Automation.AutomationProperties.SetName(battlefield,"切换战场");
        battlefield.SelectionChanged+=(_,_)=>
        {
            if(plot==null || battlefield.SelectedIndex<0)return;
            int index=battlefield.SelectedIndex;
            plot.ShowCluster(index==plot.Clusters.Length?-1:index);
            for(int i=0;i<battlefields.Children.Count-1;i++)
                battlefields.Children[i].IsEnabled=i!=index;
        };
        System.Windows.Automation.AutomationProperties.SetName(scenery,"3D 位置参照");
        scenery.SelectionChanged+=(_,_)=>{plot?.Reset();Filter();};
        options.Children.Add(heat);
        options.Children.Add(faction);
        heat.SelectionChanged+=(_,_)=>{if(plot!=null){plot.HeatValue=heat.SelectedIndex==1;plot.Redraw();}};
        faction.SelectionChanged+=(_,_)=>{if(faction.SelectedItem!=null)Filter();};
        Dock(options);
        Dock(battlefields);
        var stats=new WrapPanel{Children={summary,legend}};
        Dock(stats);
        int rate=1;
        System.Windows.Automation.AutomationProperties.SetName(speeds,"播放倍速");
        foreach(int choice in new[]{1,10,60,120,240})
        {
            var button=new RadioButton{Content=$"{choice}X",IsChecked=choice==rate,
                ToolTip=$"每秒推进 {choice} 秒",Margin=new Thickness(2,0,2,0)};
            button.SetResourceReference(StyleProperty,"ResultMode");
            button.Checked+=(_,_)=>
            {
                // Account for the time since the last timer tick at the previous speed.
                if(timer.IsEnabled)Advance();
                rate=choice;
                if(timer.IsEnabled)StartPlayback();
            };
            speeds.Children.Add(button);
        }
        DockPanel.SetDock(stamp,System.Windows.Controls.Dock.Right);
        var bar=new DockPanel{Margin=new Thickness(0,5,0,0),Children={play,stamp,slider}};
        Dock(speeds,System.Windows.Controls.Dock.Bottom);
        Dock(bar,System.Windows.Controls.Dock.Bottom);
        var trim=new WrapPanel{Children={
            ActionButton("聚焦选中",(_,_)=>{if(list.SelectedItem is EventRow row){Pick(row.Kill.SystemId,row.Kill);plot?.FocusLoss();}}),
            ActionButton("上一条",(_,_)=>StepEvent(false)),ActionButton("下一条",(_,_)=>StepEvent(true)),
            ActionButton("设为起点",(_,_)=>SetRange(1)),ActionButton("设为终点",(_,_)=>SetRange(2)),
            ActionButton("完整区间",(_,_)=>SetRange(0)),Label("点击时间线定位 · 报表统计至游标")}};
        Dock(trim,System.Windows.Controls.Dock.Bottom);
        play.Click+=(_,_)=>{
            if(plot==null)return;
            if(timer.IsEnabled){Advance();Pause();return;}
            if(slider.Value>=1)slider.Value=0;
            StartPlayback();
        };
        void StartPlayback()
        {
            if(plot==null)return;
            double seconds=(plot.Scope.To-plot.Scope.From).TotalSeconds;
            double pixelTime=seconds/rate/Math.Max(1,plot.ActualWidth);
            timer.Interval=TimeSpan.FromSeconds(Math.Clamp(pixelTime,VisibleSeries().Items.Length>=2000 ? .08 : .05,.25));
            origin=slider.Value;elapsed.Restart();timer.Start();play.Content="暂停";
        }
        void Advance()
        {
            if(plot==null){Pause();return;}
            double duration=(plot.Scope.To-plot.Scope.From).TotalSeconds;
            updating=true;
            try {slider.Value=Math.Min(1,origin+elapsed.Elapsed.TotalSeconds*rate/duration);}
            finally {updating=false;}
            if(slider.Value>=1)Pause();
        }
        timer.Tick+=(_,_)=>Advance();
        slider.ValueChanged+=(_,_)=>{if(!updating)Pause();Tick();};
        System.Windows.Automation.AutomationProperties.SetName(segment,"3D 演示时段（UTC，每段最多 48 小时）");
        mode.SelectionChanged+=(_,_)=>{
            if(plot==null)return;
            if(segment.Items.Count>1 && (plot.Mode==0 || mode.SelectedIndex==0))
            {
                var at=pickTime??plot.CursorUtc;
                if(mode.SelectedIndex==0)
                    segment.SelectedItem=segment.Items.Cast<ReplaySegment>().Last(s=>s.Scope.From<=at);
                SetRange(3);
            }
            else {plot.Reset();Filter();}
        };
        segment.SelectionChanged+=(_,_)=>{if(plot?.Mode==0 && mode.SelectedIndex==0 && segment.SelectedIndex>=0)SetRange(0);};
        focus.SelectionChanged+=(_,_)=>{plot?.Reset();Filter();};
        searchDelay.Tick+=(_,_)=>Filter();
        filter.TextChanged+=(_,_)=>{
            searchDelay.Stop();
            if(plot==null)return;
            Pause();
            if(filter.Text.Length==0)Filter();
            else searchDelay.Start();
        };
        list.SelectionChanged+=(_,_)=>{
            if(plot==null || list.SelectedItem is not EventRow row)return;
            var k=row.Kill;
            if(plot.Selected!=k.Id)Pause();
            if(k.Time>plot.CursorUtc)slider.Value=Math.Min(1,((k.Time-plot.Scope.From).TotalSeconds+.001)/(plot.Scope.To-plot.Scope.From).TotalSeconds);
            int field=plot.ClusterOf(k.Id);
            if(plot.Cluster>=0 && field>=0 && field!=plot.Cluster)
                battlefield.SelectedIndex=field;
            plot.Selected=k.Id;details.Text=Description(k);details.ToolTip=details.Text+$"\n邮件 #{k.Id} · 承伤 {k.Victim.Damage:N0}\n{k.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz} · 本地时间\n"+string.Join("\n",k.Attackers.OrderByDescending(p=>p.Damage).Take(12).Select(p=>$"{PilotName(p.Character)}   {p.Damage:N0}"));plot.Redraw();
        };
        details.MaxHeight=68;
        details.TextTrimming=TextTrimming.CharacterEllipsis;
        DockPanel.SetDock(details,System.Windows.Controls.Dock.Top);
        // The theme's six-pixel overlay thumb collapses to a dot on long kill lists.
        var barType=typeof(System.Windows.Controls.Primitives.ScrollBar);
        list.Resources[barType]=new Style(barType){Setters={new Setter(MinWidthProperty,16d)}};
        ScrollViewer.SetVerticalScrollBarVisibility(list,ScrollBarVisibility.Visible);
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        ScrollViewer.SetCanContentScroll(list,true);
        VirtualizingPanel.SetVirtualizationMode(list,VirtualizationMode.Recycling);
        System.Windows.Automation.AutomationProperties.SetName(list,"KB 战损列表");
        side.Children.Add(details);side.Children.Add(list);
        var area=new DockPanel();
        DockPanel.SetDock(side,System.Windows.Controls.Dock.Right);
        area.Children.Add(side);area.Children.Add(body);
        // A finite viewport is required for the KB list's own scrolling and virtualization.
        var playback=new Grid();
        var mapRow=new RowDefinition();
        var chartRow=new RowDefinition{Height=GridLength.Auto};
        playback.RowDefinitions.Add(mapRow);
        playback.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        playback.RowDefinitions.Add(chartRow);
        var splitter=new GridSplitter{Height=5,HorizontalAlignment=HorizontalAlignment.Stretch,ShowsPreview=true,
            ResizeDirection=GridResizeDirection.Rows,Visibility=Visibility.Collapsed,ToolTip="上下拖动调整演示和时间线高度"};
        splitter.SetResourceReference(BackgroundProperty,"BorderBrushMain");
        Grid.SetRow(splitter,1);Grid.SetRow(timeline,2);
        playback.Children.Add(area);playback.Children.Add(splitter);playback.Children.Add(timeline);
        void SizeLanes()
        {
            bool opened=timeline.IsExpanded && timeline.Visibility==Visibility.Visible;
            splitter.Visibility=opened?Visibility.Visible:Visibility.Collapsed;
            mapRow.Height=new GridLength(3,GridUnitType.Star);
            chartRow.Height=opened?new GridLength(2,GridUnitType.Star):GridLength.Auto;
            mapRow.MinHeight=opened?Math.Min(136,playback.ActualHeight*.54):0;
            chartRow.MinHeight=opened?Math.Min(88,playback.ActualHeight*.36):0;
        }
        timelineProgress.SetResourceReference(TextBlock.ForegroundProperty,"SignalBrush");
        timelineProgress.Margin=new Thickness(16,0,0,0);
        timelineProgress.ToolTip="当前 3D 演示时段的播放进度。金色竖线标记同一 UTC 时刻。";
        timeline.Header=new StackPanel{Orientation=Orientation.Horizontal,Children={Label("阵营时间线 · 累计损失与击杀"),chartOptions,timelineProgress}};
        chartOptions.Click+=(_,_)=>timeline.IsExpanded=true;
        timeline.Expanded+=(_,_)=>{SizeLanes();RefreshTimeline();};
        timeline.Collapsed+=(_,_)=>{RefreshTimeline();SizeLanes();};
        timeline.IsVisibleChanged+=(_,_)=>SizeLanes();
        root.Children.Add(playback);
        Content=root;
        SizeChanged+=(_,_)=>side.Width=ActualWidth<880?196:252;
        Loaded+=(_,_)=>{
            host=Window.GetWindow(this);
            if(host!=null){host.Deactivated+=Backgrounded;host.Activated+=Foregrounded;}
            if(plot!=null && filter.Text.Length>0)Filter();
            Refresh();
        };
        Unloaded+=(_,_)=>{
            if(host!=null){host.Deactivated-=Backgrounded;host.Activated-=Foregrounded;}
            host=null;Pause();searchDelay.Stop();running?.Cancel();Interlocked.Increment(ref listVersion);
        };
    }

    void Backgrounded(object? sender,EventArgs e){Pause();progressBar.IsIndeterminate=false;}
    void Foregrounded(object? sender,EventArgs e)=>progressBar.IsIndeterminate=running!=null;
    void Pause(){timer.Stop();elapsed.Stop();play.Content="播放";}
    int listVersion;
    internal static string OfflineLabel(BattleScope scope,Func<int,string> name,long bytes)
    {
        var start=scope.From.UtcDateTime;
        var end=scope.To.UtcDateTime;
        var until=end.ToString(start.Date==end.Date?"HH:mm":"yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture);
        var size=bytes>=1048576?$"{bytes/1048576d:N2} MB":$"{bytes/1024d:N1} KB";
        return $"{start:yyyy-MM-dd HH:mm}–{until} UTC · {string.Join("、",scope.Systems.Select(name))} · {size}";
    }

    FileRow[] LocalReports(int version)
    {
        if(!Directory.Exists(folder))return [];
        var names=new Dictionary<int,string>();
        string Name(int id)=>names.TryGetValue(id,out var value)?value:names[id]=services.Characters.GetSystemName(id);
        var reports=new List<(DateTimeOffset Date,FileRow Row)>();
        foreach(var path in Directory.EnumerateDirectories(folder))
        {
            if(version!=Volatile.Read(ref listVersion))return [];
            if(!Guid.TryParseExact(Path.GetFileName(path),"N",out _))continue;
            try
            {
                var file=Path.Combine(path,"loss.gz");
                if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) || !File.Exists(file))continue;
                var scope=BattleSnapshot.ReadScope(file);
                long bytes=new DirectoryInfo(path).EnumerateFiles().Where(f=>f.Name is "loss.gz" or "sides.gz" || f.Extension==".img").Sum(f=>f.Length);
                reports.Add((scope.From,new(OfflineLabel(scope,Name,bytes),path)));
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException or
                System.Text.Json.JsonException or ArgumentException)
            {
                reports.Add((DateTimeOffset.MinValue,new($"快照信息不可用 · {Path.GetFileName(path)[..6]}",path)));
            }
        }
        return reports.OrderByDescending(x=>x.Date).Select(x=>x.Row).ToArray();
    }

    async void Refresh()
    {
        int version=Interlocked.Increment(ref listVersion);
        try
        {
            var items=await Task.Run(()=>LocalReports(version));
            if(version!=listVersion)return;
            saved.ItemsSource=items;
            saved.SelectedIndex=data==null?(items.Length>0?0:-1):Array.FindIndex(items,i=>i.Path==Current);
            if(items.Length==0 && running==null)status.Text="暂无本地快照。仅显示受害舰船的损失点，无法还原航迹。";
        }
        catch(Exception e){if(version==listVersion)status.Text=e.Message;}
    }

    static void RemoveFiles(string path)
    {
        if(!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))return;
        foreach(string file in Directory.EnumerateFiles(path))
            if(Path.GetFileName(file) is "loss.gz" or "sides.gz" || Path.GetExtension(file)==".img" && long.TryParse(Path.GetFileNameWithoutExtension(file),out _))
                File.Delete(file);
        if(!Directory.EnumerateFileSystemEntries(path).Any())Directory.Delete(path);
    }

    void Delete()
    {
        if(running!=null || saved.SelectedItem is not FileRow row ||
            MessageBox.Show($"删除 {row.Label} 的损失记录、图标和分组？","清理战场快照",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        try
        {
            RemoveFiles(row.Path);
            if(data!=null && Current==row.Path)
            {
                CloseReport();
                Pause();body.Children.Clear();body.Children.Add(hint);plot=null;RefreshTimeline();data=null;ships.Clear();organizations=[];totals.Clear();
                list.ItemsSource=null;focus.ItemsSource=null;details.Text=summary.Text="";legend.Children.Clear();stamp.Text=coverage.Text="";coverage.ToolTip=null;panel.IsExpanded=true;reports.IsEnabled=false;
            }
            status.Text="已清理所选快照";Refresh();
        }
        catch(Exception e){status.Text=e.Message;}
    }

    Task Run(bool import)=>RunCore(import,null);

    async Task RunCore(bool import,string? link)
    {
        if(running!=null)return;
        Pause();
        using var cts=new CancellationTokenSource();
        running=cts;
        cancel.IsEnabled=true;
        progressBar.Visibility=Visibility.Visible;
        progressBar.IsIndeterminate=host?.IsActive==true;
        panel.IsEnabled=false;
        reports.IsEnabled=false;
        var token=cts.Token;
        string? partial=null;
        try
        {
            var atlas=await services.Portal.Atlas();
            var progress=new Progress<string>(text=>{if(running==cts)status.Text=text;});
            BattleSnapshot snapshot;
            string path;
            EveToolsReport? report=null;
            if(import)
            {
                if(link!=null)
                {
                    status.Text="读取公开战报…";
                    report=await Task.Run(()=>EveToolsReport.Fetch(link,token,progress,data),token);
                    if(report.Scope.Systems.Any(id=>!atlas.Map.Systems.Any(s=>s.Id==id)))
                        throw new InvalidDataException("战报星系在本地星图中不存在，请先更新 SDE。");
                }
                var ids=report?.Scope.Systems??systems.Text.Split(Dealer.SystemSuggestions.Separators.ToCharArray(),StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
                    .Select(key=>checked((int)(IndustrySystemPicker.Match(atlas.Map.Systems,key)?.Id??throw new ArgumentException("无法匹配星系 "+key))))
                    .Distinct().Order().ToArray();
                var scope=report?.Scope??new BattleScope(ids,ParseUtc(start.Text),ParseUtc(end.Text));
                scope.Check();
                string? input=null;
                int selection=report==null?source.SelectedIndex:3;
                if(selection==0)
                {
                    var open=new Microsoft.Win32.OpenFileDialog{Filter="KB 索引 (*.json)|*.json"};
                    if(open.ShowDialog()!=true)return;
                    input=open.FileName;
                }
                long.TryParse(war.Text,out long warId);
                using var online=selection==2?new KillboardIndex():null;
                status.Text="读取索引…";
                snapshot=await Task.Run(()=>new BattleImport(services.Esi).Import(scope,input,warId,data,progress,token,online,report),token);
                path=partial=Path.Combine(folder,snapshot.Id.ToString("N"));
                Directory.CreateDirectory(path);
                status.Text="读取公开名称与船型图标…";
            }
            else
            {
                if(saved.SelectedItem is not FileRow row)throw new InvalidOperationException("请先导入损失记录。");
                path=row.Path;
                snapshot=await Task.Run(()=>BattleSnapshot.Read<BattleSnapshot>(Path.Combine(path,"loss.gz"),token),token);
                if(snapshot.Id.ToString("N")!=Path.GetFileName(path))throw new InvalidDataException("快照编号不匹配");
            }
            var configPath=Path.Combine(path,"sides.gz");
            var sides=await Task.Run(()=>File.Exists(configPath)?BattleSnapshot.Read<BattleSides>(configPath,token):report?.Group(snapshot)??BattleSides.Infer(snapshot),token);
            sides.Check(snapshot.Id);
            var loading=Task.Run(()=>BattleAssets.Ships(services,snapshot,path,import,token),token);
            var geography=Task.Run(()=>(new StarmapIndex(atlas.Map),
                snapshot.Scope.Systems.ToDictionary(id=>id,services.Sde.Landmarks)),token);
            await Task.WhenAll(loading,geography);
            var assets=await loading;
            var (map,landmarks)=await geography;
            if(snapshot.Scope.Systems.Any(i=>!map.SystemsById.ContainsKey(i)))throw new InvalidDataException("当前 SDE 缺少该星系。");
            token.ThrowIfCancellationRequested();
            if(import)
            {
                status.Text="压缩保存快照…";
                await Task.Run(()=>{
                    snapshot.Validate();
                    BattleSnapshot.Write(configPath,sides,token);
                    BattleSnapshot.Write(Path.Combine(path,"loss.gz"),snapshot,token);
                },token);
                partial=null;
            }
            if(!IsLoaded)return;
            Pause();
            CloseReport();
            data=snapshot;ships=assets.Names;organizations=assets.Organizations;
            var graph=new BattlePlot{Landmarks=landmarks,ChooseCluster=i=>battlefield.SelectedIndex=i,Sides=sides,Scope=snapshot.Scope,Description=Description,Pick=Pick,Seek=Seek,HeatValue=heat.SelectedIndex==1};
            foreach(int id in snapshot.Scope.Systems)
            {
                graph.Stars[id]=map.SystemsById[id];
                foreach(long other in map.GetNeighbourIds(id))
                    if(other>id && snapshot.Scope.Systems.Contains((int)other))graph.Gates.Add((id,(int)other));
            }
            graph.ShowPlane=plane.IsChecked==true;
            foreach(var pair in assets.Groups)graph.Groups.Add(pair.Key,pair.Value);
            foreach(var pair in assets.Icons)graph.Images.Add(pair.Key,pair.Value);
            plot=null;trimmed=null;
            segment.ItemsSource=Segments(snapshot.Scope).ToArray();
            segment.SelectedIndex=0;
            faction.ItemsSource=new[]{"全部受损方"}.Concat(sides.Labels).ToArray();faction.SelectedIndex=0;
            focus.ItemsSource=graph.Stars.Select(x=>new StarRow(x.Key,x.Value.Name.Resolve())).ToArray();
            focus.SelectedIndex=0;mode.SelectedIndex=graph.Stars.Count==1?0:1;
            if(mode.SelectedIndex==0)graph.Scope=((ReplaySegment)segment.SelectedItem).Scope;
            filter.Text="";
            body.Children.Clear();body.Children.Add(graph);plot=graph;
            panel.IsExpanded=false;slider.Value=1;Refresh();Filter();
            var flags=new List<string>();
            if(snapshot.Failed>0)flags.Add("不完整");
            if(snapshot.Kills.Any(k=>k.Value==null))flags.Add("缺估值");
            if(snapshot.Kills.Any(k=>k.Position==null))flags.Add("缺坐标");
            coverage.Text=string.Join(" · ",flags);
            coverage.FontWeight=FontWeights.Bold;
            coverage.ToolTip=string.Join("\n",snapshot.Issues);
            status.Text=$"{snapshot.Source} · 详情 CCP ESI · {snapshot.Kills.Length:N0} 条，失败 {snapshot.Failed} · 缺价 {snapshot.Kills.Count(k=>!k.Value.HasValue):N0} · 缺坐标 {snapshot.Kills.Count(k=>k.Position==null):N0} · 仅损失点，非航迹。"+
                string.Join(" · ",snapshot.Issues);
            status.ToolTip=status.Text+"\n估值来自索引 totalValue，不含保险或战利品结算。左键旋转，Shift + 左键绕 Z 轴旋转，右键平移，滚轮缩放。切到后台自动暂停。";
        }
        catch(OperationCanceledException){status.Text="已取消，保留已有快照。";}
        catch(Exception e){status.Text="复盘未载入 · "+e.Message;}
        finally
        {
            running=null;
            cancel.IsEnabled=false;
            progressBar.IsIndeterminate=false;progressBar.Visibility=Visibility.Collapsed;
            panel.IsEnabled=true;
            reports.IsEnabled=plot!=null;
            if(partial!=null)try{RemoveFiles(partial);}catch(Exception e){status.Text+=" · 临时文件清理失败 "+e.Message;}
        }
    }

    string PilotName(long id)=>id>0?data!.Names.GetValueOrDefault(id,$"#{id}"):"未知";
    string Ship(Loss k)=>ships.TryGetValue(k.Victim.Ship,out var name)?name:$"#{k.Victim.Ship}";
    string Description(Loss k)
    {
        var p=k.Victim;
        var s=plot!.Sides;
        return $"{plot.Stars[k.SystemId].Name.Resolve()} · {k.Time:MM-dd HH:mm:ss} UTC · {s.Labels[s.Side(k)]}\n{Ship(k)} (#{p.Ship}) · {PilotName(p.Character)}\n"+
            $"{PilotName(p.Corporation)} / {PilotName(p.Alliance)}\n{(k.Value is {} v?$"{v:N2} ISK":"估值未知")} · {k.Attackers.Length} 名攻击者"+
            (k.Position==null?" · 缺坐标":"")+(plot.Mode==0?$" · 吨位 {plot.Marker(p.Ship).Name}":plot.Images.ContainsKey(p.Ship)?"":" · 图标缺失")+
            (s.Overrides.ContainsKey(k.Id)?" · 本条已改派":"");
    }

    void Pick(int id,Loss? kill)
    {
        focus.SelectedItem=focus.Items.Cast<StarRow>().First(r=>r.Id==id);
        pickTime=kill?.Time;
        try{mode.SelectedIndex=0;}finally{pickTime=null;}
        if(kill==null)return;
        list.SelectedItem=list.Items.Cast<EventRow>().FirstOrDefault(r=>r.Kill==kill);
        if(list.SelectedItem!=null)list.ScrollIntoView(list.SelectedItem);
    }

    Dictionary<int,LossTimeline> totals=[];
    void Filter()
    {
        searchDelay.Stop();
        if(plot==null || data==null || focus.SelectedItem is not StarRow star)return;
        plot.Mode=mode.SelectedIndex;
        plot.FocusId=star.Id;
        focus.IsEnabled=plot.Mode==0;
        string key=filter.Text.Trim();
        segment.Visibility=plot.Mode==0 && segment.Items.Count>1?Visibility.Visible:Visibility.Collapsed;
        plot.Scenery=scenery.SelectedIndex;
        scenery.Visibility=plot.Mode==0?Visibility.Visible:Visibility.Collapsed;
        landmarksMenu.Items.Clear();
        landmarksMenu.Items.Add("星门与空间站");
        if(plot.Mode==0 && plot.Scenery!=2 && plot.Landmarks.TryGetValue(star.Id,out var landmarks))
            foreach(var mark in landmarks.Where(m=>m.Kind is "stargate" or "station"))
                landmarksMenu.Items.Add(new ComboBoxItem{Content=mark.Label,ToolTip=$"{mark.Label}  #{mark.Id}",Tag=mark});
        landmarksMenu.SelectedIndex=0;
        landmarksMenu.Visibility=landmarksMenu.Items.Count>1?Visibility.Visible:Visibility.Collapsed;
        plane.Visibility=plot.Mode==0?Visibility.Visible:Visibility.Collapsed;
        heat.Visibility=plot.Mode==2?Visibility.Visible:Visibility.Collapsed;
        faction.Visibility=Visibility.Visible;
        plot.HeatSide=faction.SelectedIndex-1;
        decimal threshold=minimum.SelectedIndex switch{1=>10_000_000,2=>100_000_000,3=>1_000_000_000,4=>10_000_000_000,_=>0};
        var filtered=data.Kills.Where(k=>k.Time>=plot.Scope.From && k.Time<plot.Scope.To &&
            (threshold==0 || k.Value>=threshold) &&
            (plot.HeatSide<0 || plot.Sides.Side(k)==plot.HeatSide) &&
            (key.Length==0 || Description(k).Contains(key,StringComparison.OrdinalIgnoreCase))).ToArray();
        plot.Set(filtered);
        battlefields.Children.Clear();
        battlefield.ItemsSource=null;
        int count=plot.Clusters.Length;
        if(count>1)
        {
            for(int i=0;i<Math.Min(5,count);i++)
            {
                int index=i;
                var button=ActionButton($"战场 {index+1} · {plot.Clusters[index].Length}",(_,_)=>battlefield.SelectedIndex=index);
                button.ToolTip=plot.AreaLabel(index);
                battlefields.Children.Add(button);
            }
            battlefields.Children.Add(battlefield);
            battlefield.ItemsSource=Enumerable.Range(0,count).Select(plot.AreaLabel).Append(plot.AreaLabel(-1)).ToArray();
            battlefield.SelectedIndex=0;
        }
        var series=VisibleSeries();
        RefreshTimeline();
        totals=series.Items.GroupBy(plot.Sides.Side).ToDictionary(g=>g.Key,g=>new LossTimeline(g.ToArray()));
        legend.Children.Clear();
        foreach(var color in totals.Keys.Order())
        {
            var badge=new TextBlock{Text="●■▲◆✦★"[color]+" "+plot.Sides.Labels[color],Foreground=BattlePlot.Palette[color],Background=Brushes.Black,
                Margin=new Thickness(3,1,0,1),Padding=new Thickness(5,1,5,1)};
            legend.Children.Add(badge);
        }
        var items=series.Items.Select(k=>new EventRow(k,$"{k.Time:MM-dd HH:mm:ss}  {Ship(k)}",plot.Images.GetValueOrDefault(k.Victim.Ship))).ToArray();
        list.ItemsSource=items;
        details.ToolTip=null;
        details.Text="选择损失查看详情 · 列表含整个区间";
        list.SelectedItem=items.FirstOrDefault(r=>r.Kill.Id==plot.Selected && r.Kill.Time<=plot.CursorUtc);
        Tick();
    }

    void Tick()
    {
        if(plot==null || data==null || plot.Systems.Count==0)return;
        var scope=plot.Scope;
        var cursor=slider.Value==1?scope.To:scope.From+(scope.To-scope.From)*slider.Value;
        if(!updating || cursor.ToUnixTimeSeconds()!=plot.CursorUtc.ToUnixTimeSeconds())stamp.Text=$"  {cursor:MM-dd HH:mm:ss} UTC";
        var series=VisibleSeries();
        int count=series.CountAt(cursor);
        bool changed=series.CountAt(plot.CursorUtc)!=count;
        bool redraw=changed || (int)(slider.Value*plot.ActualWidth)!=(int)((plot.CursorUtc-scope.From)/(scope.To-scope.From)*plot.ActualWidth);
        plot.CursorUtc=cursor;
        syncTimeline?.Invoke();
        if(redraw)plot.InvalidateVisual();
        if(changed && list.SelectedItem is EventRow picked && picked.Kill.Time>cursor)
        {
            list.SelectedItem=null;details.ToolTip=null;details.Text="选择损失查看详情 · 列表含整个区间";
            plot.Selected=0;plot.Redraw();
        }
        if(updating && !changed)return;
        string Amount(LossTimeline t,int n)=>t.Known[n]==0?"未知":t.Values[n].ToString("N0");
        summary.Text=$"{count:N0} 条 · 已知估值 {Amount(series,count)} ISK（覆盖 {series.Known[count]:N0}） · 区间缺坐标 {series.MissingPosition}";
        int index=0;
        for(int color=0;color<=5;color++)
        {
            if(!totals.TryGetValue(color,out var t))continue;
            int n=t.CountAt(cursor);
            ((TextBlock)legend.Children[index++]).Text=$"{"●■▲◆✦★"[color]} {plot.Sides.Labels[color]} {n} / {Amount(t,n)}";
        }
    }

    LossTimeline VisibleSeries()=>plot!.Mode==0?plot.Systems[plot.FocusId]:plot.Total;
    void Seek(double value)
    {
        Pause();
        slider.Value=Math.Clamp(value,0,1);
    }

    void StepEvent(bool forward)
    {
        if(plot==null)return;
        var series=VisibleSeries();
        int index=series.CountAt(plot.CursorUtc);
        if(!forward)
        {
            while(index>0 && series.Items[index-1].Time>=plot.CursorUtc)index--;
            index--;
        }
        if(index<0 || index>=series.Items.Length)return;
        var at=series.Items[index].Time;
        Seek((at-plot.Scope.From).Ticks/(double)(plot.Scope.To-plot.Scope.From).Ticks);
        if(plot.CursorUtc<at)Seek(Math.BitIncrement(slider.Value));
    }

    void SetRange(int action)
    {
        if(plot==null || data==null)return;
        Pause();
        var scope=action switch{
            1=>plot.Scope with{From=plot.CursorUtc},
            2=>plot.Scope with{To=plot.CursorUtc},
            _=>mode.SelectedIndex==0 && segment.SelectedItem is ReplaySegment s?s.Scope:data.Scope};
        if(action is 1 or 2 && scope.To-scope.From<TimeSpan.FromSeconds(1))
        {
            MessageBox.Show("请先将游标移动到区间内，至少保留 1 秒。","选择复盘时间");return;
        }
        if(action is 1 or 2)trimmed=scope;
        else if(action==0)trimmed=null;
        else if(trimmed!=null)
        {
            var start=scope.From>trimmed.From?scope.From:trimmed.From;
            var end=scope.To<trimmed.To?scope.To:trimmed.To;
            if(start<end)scope=scope with{From=start,To=end};
        }
        plot.Scope=scope;
        plot.Reset();
        slider.Value=action==3?Math.Clamp(((pickTime??plot.CursorUtc)-scope.From)/(scope.To-scope.From),0,1):action==1?0:1;
        Filter();
    }

    async Task OpenReports()
    {
        if(plot==null || data==null || host==null || running!=null)return;
        if(reportWindow is {IsVisible:true} existing)
        {
            if(existing.WindowState==WindowState.Minimized)existing.WindowState=WindowState.Normal;
            existing.Activate();
            return;
        }
        Pause();
        if(searchDelay.IsEnabled)Filter();
        var graph=plot;
        var snapshot=data;
        var series=VisibleSeries();
        int n=series.CountAt(graph.CursorUtc);
        var where=graph.Mode==0?graph.Stars[graph.FocusId].Name.Resolve():$"{graph.Stars.Count} 个星系";
        var scope=$"{where} · {graph.Scope.From:yyyy-MM-dd HH:mm:ss} 至 {graph.CursorUtc:yyyy-MM-dd HH:mm:ss} UTC · {faction.Text}"+
            (filter.Text.Length==0?"":" · "+filter.Text)+(snapshot.Failed>0?" · 数据不完整":"");
        var slice=new ArraySegment<Loss>(series.Items,0,n);
        var sides=graph.Sides;
        reports.IsEnabled=false;
        try
        {
            var (result,groups)=await Task.Run(()=>{
                var info=BattleReports.GroupInfo(services.Db,graph.Groups.Values);
                return (new BattleReports(slice,sides,shipGroups:graph.Groups,categories:info.Categories),info.Names);
            });
            if(host==null || host is MainWindow {IntelVisible:false} || !IsLoaded || plot!=graph || running!=null || graph.Sides!=sides)return;
            var window=new BattleReportWindow(host,result,sides,snapshot.Names,ships,graph.Images,scope,groups,
                graph.Stars,
                organizations.DistinctBy(o=>o.Id).ToDictionary(o=>o.Id,o=>o.Logo));
            var directory=Current;
            BattleReportImages Pictures(bool online)=>BattleReportImages.Create(services.Config.DataDirectory,online,
                async (type,download,ct)=>(download?null:services.GetIconImage(type))??await BattleAssets.ShipRender(directory,type,download,ct));
            using(var local=Pictures(false))
            using(var network=Pictures(true))
            {
                window.ConfigurePictures(local,network,services.Config.OfflineImages);
                reportWindow=window;
                reports.IsEnabled=true;
                var dashboard=host;
                try { await window.ShowAlongsideAsync(dashboard); }
                finally { if(reportWindow==window)reportWindow=null; }
                if(window.Board.Target==null && window.Board.MoveOrganization==null)return;
                if(!dashboard.IsLoaded || graph!=plot || running!=null)return;
                if(!IsLoaded && dashboard is MainWindow main)
                {
                    main.NavigateToImmediate("战场复盘");
                    await Dispatcher.Yield(DispatcherPriority.Loaded);
                }
                if(!IsVisible || graph!=plot || running!=null)return;
                Pause();
                Window.GetWindow(this)?.Activate();
            }
            if(window.Board.Target is {} loss)
            {
                Seek((loss.Time-graph.Scope.From).Ticks/(double)(graph.Scope.To-graph.Scope.From).Ticks);
                if(graph.CursorUtc<loss.Time)Seek(Math.BitIncrement(slider.Value));
                Pick(loss.SystemId,loss);
                graph.FocusLoss();
            }
            else if(window.Board.MoveOrganization is {} key)EditSides(false,key);
        }
        catch(Exception ex){MessageBox.Show("无法打开报表 · "+ex.Message);}
        finally{reports.IsEnabled=plot!=null && running==null;}
    }

    void EditSides(bool single,string? orgKey=null)
    {
        if(data==null || plot==null || running!=null)return;
        Pause();
        var kill=(list.SelectedItem as EventRow)?.Kill;
        if(single && kill==null){details.Text="请先选择损失记录";return;}
        var current=plot.Sides;
        var next=current with {Manual=new(current.Manual),Overrides=new(current.Overrides),Labels=current.Labels.ToArray()};
        var window=new Window{Title="本地分组 · 根据击杀关系推断，可人工修正",Width=single?560:Math.Min(1050,SystemParameters.WorkArea.Width*.94),Height=single?205:485,
            Owner=Window.GetWindow(this),WindowStartupLocation=WindowStartupLocation.CenterOwner};
        window.SetResourceReference(BackgroundProperty,"PanelBgBrush");
        window.SetResourceReference(ForegroundProperty,"TextPrimaryBrush");
        var root=new DockPanel();
        var tools=new WrapPanel();
        var slot=new ComboBox{Width=110,ItemsSource=new[]{"跟随自动","未分类","蓝方","红方","绿方","紫方","橙方"}};
        var name=new TextBox{Width=102,MaxLength=18,ToolTip="修改所选颜色的名称"};
        slot.SelectionChanged+=(_,_)=>{name.Text=slot.SelectedIndex>1?next.Labels[slot.SelectedIndex-1]:"";};
        tools.Children.Add(slot);tools.Children.Add(name);
        var columns=new StackPanel{Orientation=Orientation.Horizontal};
        var groups=new ListBox[6];
        var headers=new TextBlock[6];
        var assignment=Label("");
        OrgRow? selectedOrg=null;
        if(single)slot.SelectedIndex=next.Overrides.GetValueOrDefault(kill!.Id,-1)+1;
        else
        {
            var losses=data.Kills.GroupBy(k=>k.Victim.Org).ToDictionary(g=>g.Key,g=>g.Count());
            var rows=organizations;
            var row=new FrameworkElementFactory(typeof(DockPanel));
            void Arrow(int delta)
            {
                var arrow=new FrameworkElementFactory(typeof(Button));
                arrow.SetValue(ContentControl.ContentProperty,delta<0?"«":"»");
                arrow.SetValue(DockPanel.DockProperty,delta<0?Dock.Left:Dock.Right);
                arrow.SetValue(ToolTipProperty,delta<0?"移至左侧阵营":"移至右侧阵营");
                arrow.SetValue(MinWidthProperty,26d);
                arrow.AddHandler(Button.ClickEvent,new RoutedEventHandler((sender,_)=>{
                    if(((Button)sender).DataContext is not OrgRow item)return;
                    int target=(next.Side(item.Key)+delta+6)%6;
                    next.Manual[item.Key]=target;
                    Reload(item);
                    groups[target].ScrollIntoView(item);
                    groups[target].BringIntoView();
                }));
                row.AppendChild(arrow);
            }
            Arrow(-1);Arrow(1);
            var icon=new FrameworkElementFactory(typeof(Image));
            icon.SetValue(WidthProperty,30d);icon.SetValue(HeightProperty,30d);
            icon.SetValue(MarginProperty,new Thickness(4,0,4,0));
            icon.SetBinding(Image.SourceProperty,new System.Windows.Data.Binding("Logo"));
            var plate=new FrameworkElementFactory(typeof(Border));
            plate.SetValue(Border.BackgroundProperty,Brushes.LightGray);
            plate.SetValue(Border.CornerRadiusProperty,new CornerRadius(3));
            plate.SetValue(MarginProperty,new Thickness(3,2,3,2));
            var badge=new FrameworkElementFactory(typeof(Grid));
            var fallback=new FrameworkElementFactory(typeof(TextBlock));
            fallback.SetBinding(TextBlock.TextProperty,new System.Windows.Data.Binding("Initial"));
            fallback.SetValue(TextBlock.ForegroundProperty,Brushes.DarkSlateGray);
            fallback.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
            fallback.SetValue(HorizontalAlignmentProperty,HorizontalAlignment.Center);
            badge.AppendChild(fallback);
            badge.AppendChild(icon);
            plate.AppendChild(badge);
            row.AppendChild(plate);
            var text=new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty,new System.Windows.Data.Binding("Text"));
            text.SetBinding(ToolTipProperty,new System.Windows.Data.Binding("Text"));
            text.SetValue(TextBlock.ForegroundProperty,Brushes.White);
            text.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
            text.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);
            row.AppendChild(text);
            var template=new DataTemplate{VisualTree=row};
            var itemStyle=new Style(typeof(ListBoxItem));
            itemStyle.Setters.Add(new Setter(HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch));
            var itemBody=new FrameworkElementFactory(typeof(Border));
            itemBody.SetValue(Border.BackgroundProperty,new System.Windows.Data.Binding("Background"){RelativeSource=System.Windows.Data.RelativeSource.TemplatedParent});
            itemBody.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            itemStyle.Setters.Add(new Setter(TemplateProperty,new ControlTemplate(typeof(ListBoxItem)){VisualTree=itemBody}));
            itemStyle.Triggers.Add(new Trigger{Property=ListBoxItem.IsSelectedProperty,Value=true,Setters={new Setter(BackgroundProperty,Brushes.DarkSlateBlue)}});
            foreach(int i in new[]{1,2,3,4,5,0})
            {
                var pane=new DockPanel{Width=308,Margin=new Thickness(3)};
                var title=headers[i]=new TextBlock{Background=Brushes.Black,Foreground=BattlePlot.Palette[i],Padding=new Thickness(6)};
                DockPanel.SetDock(title,Dock.Top);pane.Children.Add(title);
                var box=groups[i]=new ListBox{ItemTemplate=template,HorizontalContentAlignment=HorizontalAlignment.Stretch,
                    Background=new SolidColorBrush(Color.FromRgb(14,24,36)),Foreground=Brushes.White,ItemContainerStyle=itemStyle};
                ScrollViewer.SetHorizontalScrollBarVisibility(box,ScrollBarVisibility.Disabled);
                box.SelectionChanged+=(_,_)=>{
                    if(box.SelectedItem is not OrgRow org)return;
                    selectedOrg=org;
                    assignment.Text=$"自动  {next.Labels[next.Auto.GetValueOrDefault(org.Key)]}     当前  {next.Labels[next.Side(org.Key)]}"+
                        (next.Manual.ContainsKey(org.Key)?"  ·  已修改":"");
                    foreach(var other in groups)if(other!=box)other.SelectedItem=null;
                    slot.SelectedIndex=next.Manual.GetValueOrDefault(org.Key,-1)+1;
                    box.ToolTip=$"{org.Key} · 损失 {losses.GetValueOrDefault(org.Key)} · 自动归入 {next.Labels[next.Auto.GetValueOrDefault(org.Key)]}";
                };
                pane.Children.Add(box);columns.Children.Add(pane);
            }
            void Reload(OrgRow? selected)
            {
                for(int i=0;i<6;i++)
                {
                    var group=rows.Where(o=>next.Side(o.Key)==i).ToArray();
                    headers[i].Text=$"{next.Labels[i]}  ·  {group.Length:N0} 组织  /  {group.Sum(o=>o.Count):N0} 人";
                    groups[i].ItemsSource=group;
                }
                if(selected!=null)groups[next.Side(selected.Key)].SelectedItem=selected;
            }
            var chosen=rows.FirstOrDefault(o=>o.Key==orgKey)??rows.FirstOrDefault();
            Reload(chosen);
            if(chosen!=null && orgKey!=null)window.ContentRendered+=(_,_)=>{
                var box=groups[next.Side(chosen.Key)];
                box.ScrollIntoView(chosen);
                box.BringIntoView();
            };
            var pending=new Queue<OrgRow>(rows.Where(o=>o.Logo==null));
            if(pending.Count>0 && !services.Config.OfflineImages)
            {
                var directory=Current;
                var stop=new CancellationTokenSource();
                window.Closed+=(_,_)=>{stop.Cancel();stop.Dispose();};
                var repair=new Button{Margin=new Thickness(2),ToolTip="从 CCP 图像服务补取缺失的联盟和军团图标，保存到本次快照。每批最多 32 个，关闭窗口即停止。"};
                void Caption()
                {
                    repair.IsEnabled=pending.Count>0;
                    repair.Content=pending.Count==0?"图标已补齐":$"补齐图标（缺 {pending.Count}）";
                }
                Caption();
                async Task FillMissing()
                {
                    if(!repair.IsEnabled || stop.IsCancellationRequested)return;
                    repair.IsEnabled=false;
                    var token=stop.Token;
                    try
                    {
                        // One pass per open or retry, so offline failures never spin.
                        for(int left=pending.Count;left>0;left-=32)
                        {
                            repair.Content=$"读取图标… 剩余 {left}";
                            var batch=pending.Take(Math.Min(32,left)).ToArray();
                            await BattleAssets.LoadLogos(batch,directory,true,token);
                            if(token.IsCancellationRequested)return;
                            foreach(var org in batch)
                            {
                                pending.Dequeue();
                                if(org.Logo==null)pending.Enqueue(org);
                            }
                            foreach(var box in groups)box.Items.Refresh();
                        }
                        Caption();
                        if(pending.Count>0)repair.Content=$"重试图标（缺 {pending.Count}）";
                    }
                    catch(OperationCanceledException) when(token.IsCancellationRequested){}
                    catch(Exception e){Caption();repair.ToolTip=e.Message;}
                }
                window.ContentRendered+=async (_,_)=>await FillMissing();
                repair.Click+=async (_,_)=>await FillMissing();
                tools.Children.Add(repair);
            }
            var help=Label((services.Config.OfflineImages?"图像离线模式。":"打开时从 CCP 自动补齐图标。")+"联盟优先，未加入联盟的按军团归类。括号内为参战人数。左右移动后点击保存，单条改派优先。");
            DockPanel.SetDock(help,Dock.Top);root.Children.Add(help);
        }
        if(!single){DockPanel.SetDock(assignment,Dock.Top);root.Children.Add(assignment);}
        tools.Children.Add(ActionButton("应用并保存",(_,_)=>{
            int selected=slot.SelectedIndex-1;
            if(selected>0 && name.Text.Trim().Length>0)next.Labels[selected]=name.Text.Trim();
            if(single)
            {
                if(selected<0)next.Overrides.Remove(kill!.Id);else next.Overrides[kill!.Id]=selected;
            }
            else if(selectedOrg is {} org)
            {
                if(selected<0)next.Manual.Remove(org.Key);else next.Manual[org.Key]=selected;
            }
            Save();
        }));
        void Save()
        {
            try
            {
                next.Check(data.Id);
                BattleSnapshot.Write(Path.Combine(Current,"sides.gz"),next);
                var selectedSide=faction.SelectedIndex;
                plot.Sides=next;faction.ItemsSource=new[]{"全部受损方"}.Concat(next.Labels).ToArray();
                faction.SelectedIndex=selectedSide;Filter();window.Close();
            }
            catch(Exception e){MessageBox.Show(window,e.Message);}
        }
        if(!single)tools.Children.Add(ActionButton("重置全部",(_,_)=>{
            if(MessageBox.Show(window,"清除所有人工改派和名称并重新分组？","重置",MessageBoxButton.YesNo)==MessageBoxResult.Yes)
            {next=BattleSides.Infer(data);Save();}
        }));
        DockPanel.SetDock(tools,Dock.Bottom);root.Children.Add(tools);
        if(single)root.Children.Add(new TextBlock{Text=Description(kill!),TextWrapping=TextWrapping.Wrap});
        else root.Children.Add(new ScrollViewer{Content=columns,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Disabled});
        var frame=new Border{Padding=new Thickness(10),Child=root};
        frame.SetResourceReference(Border.BackgroundProperty,"PanelBgBrush");
        window.Content=frame;window.ShowDialog();
    }
}
