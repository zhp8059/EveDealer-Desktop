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

namespace EveDealer.Desktop.Views;

internal sealed class BattleView:UserControl
{
    readonly DesktopServices services;
    readonly string folder;
    readonly ComboBox saved=new(){Width=220,DisplayMemberPath="Label"};
    readonly ComboBox source=new(){ItemsSource=new[]{"本地 KB 文件","ESI 战争 ID","启用 zKillboard"},SelectedIndex=0,Width=146};
    readonly TextBox war=new(){Width=90,Visibility=Visibility.Collapsed};
    readonly TextBox systems=new(){Width=165,Text="吉他",ToolTip="中英文全名或 ID，逗号分隔，最多 16 个"};
    readonly TextBox start=new(){Width=147};
    readonly TextBox end=new(){Width=147};
    readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(3)};
    readonly WrapPanel legend=new();
    readonly TextBlock summary=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(3)};
    readonly ComboBox focus=new(){Width=116,DisplayMemberPath="Label"};
    readonly ComboBox mode=new(){Width=114,ItemsSource=new[]{"单星系 3D","多星系汇总","星图热度"},SelectedIndex=0};
    readonly ComboBox speed=new(){Width=108,ItemsSource=new[]{"适配 20 秒","1 分钟/秒","10 分钟/秒","60 分钟/秒"},SelectedIndex=0};
    readonly TextBox filter=new(){Width=124,ToolTip="按舰船、船型、受害者、军团或联盟筛选"};
    readonly TextBlock stamp=new(){VerticalAlignment=VerticalAlignment.Center,MinWidth=160};
    readonly Slider slider=new(){Minimum=0,Maximum=1,IsMoveToPointEnabled=true,VerticalAlignment=VerticalAlignment.Center};
    readonly TextBlock details=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(4)};
    readonly ListBox list=new(){DisplayMemberPath="Text"};
    readonly TextBlock hint=new(){Text="从上方选择数据源导入，或离线打开已有快照。\n\n单星系 3D  ·  左键旋转，右键平移，滚轮缩放。\n多星系汇总  ·  共用 UTC 时间轴，各星系独立缩放。\n星图热度  ·  选择节点查看星系损失。",TextWrapping=TextWrapping.Wrap,
        VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center,LineHeight=24};
    readonly Button cancel=new(){Content="取消导入",IsEnabled=false};
    readonly Grid body=new();
    readonly DockPanel side=new(){Width=230};
    readonly DispatcherTimer timer=new(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(50)};
    readonly Stopwatch elapsed=new();
    readonly Button play=new(){Content="播放"};
    readonly Expander panel=new(){IsExpanded=true,Header="导入损失记录 · UTC 起止时间，含起点不含终点"};
    record FileRow(string Label,string Path);
    record StarRow(int Id,string Label);
    record EventRow(Loss Kill,string Text);
    record OrgRow(string Key,string Text);
    BattleSnapshot? data;
    BattlePlot? plot;
    Dictionary<int,string> ships=[];
    CancellationTokenSource? running;
    double origin;
    bool updating;
    Window? host;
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
        var root=new DockPanel{Margin=new Thickness(8)};
        void Dock(UIElement e,Dock place=System.Windows.Controls.Dock.Top){DockPanel.SetDock(e,place);root.Children.Add(e);}
        cancel.Click+=(_,_)=>running?.Cancel();
        body.Children.Add(hint);
        list.SetResourceReference(BackgroundProperty,"PanelBgBrush");
        list.SetResourceReference(ForegroundProperty,"TextPrimaryBrush");
        var head=new WrapPanel{Children={new TextBlock{Text="战场复盘  ",FontSize=19,FontWeight=FontWeights.Bold},saved,
            ActionButton("离线打开",async (_,_)=>await Run(false)),ActionButton("删除快照",(_,_)=>Delete()),cancel}};
        Dock(head);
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
        panel.Content=new StackPanel{Children={new WrapPanel{Children={source,war,Label("星系"),systems,Label("从"),start,Label("至"),end,
            ActionButton("近 30 天",(_,_)=>Range(30)),ActionButton("导入",async (_,_)=>await Run(true))}},info}};
        Dock(panel);
        Dock(status);
        var options=new WrapPanel{Children={mode,focus,Label("筛选"),filter,ActionButton("复位",(_,_)=>plot?.Reset()),
            ActionButton("势力划分",(_,_)=>EditSides(false)),ActionButton("改派本条",(_,_)=>EditSides(true))}};
        Dock(options);
        var stats=new WrapPanel{Children={summary,legend}};
        Dock(stats);
        var bar=new DockPanel{Margin=new Thickness(0,5,0,0),Children={play,speed,stamp,slider}};
        Dock(bar,System.Windows.Controls.Dock.Bottom);
        play.Click+=(_,_)=>{
            if(plot==null)return;
            if(timer.IsEnabled){Pause();return;}
            if(slider.Value>=1)slider.Value=0;
            origin=slider.Value;elapsed.Restart();timer.Start();play.Content="暂停";
        };
        speed.SelectionChanged+=(_,_)=>Pause();
        timer.Tick+=(_,_)=>{
            if(plot==null){Pause();return;}
            double duration=(plot.Scope.To-plot.Scope.From).TotalSeconds;
            double rate=speed.SelectedIndex switch{1=>60,2=>600,3=>3600,_=>duration/20};
            updating=true;slider.Value=Math.Min(1,origin+elapsed.Elapsed.TotalSeconds*rate/duration);updating=false;
            if(slider.Value>=1)Pause();
        };
        slider.ValueChanged+=(_,_)=>{if(!updating)Pause();Tick();};
        mode.SelectionChanged+=(_,_)=>Filter();
        focus.SelectionChanged+=(_,_)=>{plot?.Reset();Filter();};
        filter.TextChanged+=(_,_)=>Filter();
        list.SelectionChanged+=(_,_)=>{
            if(plot==null || list.SelectedItem is not EventRow row)return;
            var k=row.Kill;
            if(plot.Selected!=k.Id)Pause();
            if(k.Time>plot.CursorUtc)slider.Value=Math.Min(1,((k.Time-plot.Scope.From).TotalSeconds+.001)/(plot.Scope.To-plot.Scope.From).TotalSeconds);
            plot.Selected=k.Id;details.Text=Description(k);details.ToolTip=$"邮件 #{k.Id} · 承伤 {k.Victim.Damage:N0}\n"+string.Join("\n",k.Attackers.OrderByDescending(p=>p.Damage).Take(12).Select(p=>$"{PilotName(p.Character)}   {p.Damage:N0}"));plot.InvalidateVisual();
        };
        DockPanel.SetDock(details,System.Windows.Controls.Dock.Top);
        side.Children.Add(details);side.Children.Add(list);
        var area=new DockPanel();
        DockPanel.SetDock(side,System.Windows.Controls.Dock.Right);
        area.Children.Add(side);area.Children.Add(body);
        root.Children.Add(area);Content=root;
        SizeChanged+=(_,_)=>side.Width=ActualWidth<880?196:252;
        Loaded+=(_,_)=>{
            host=Window.GetWindow(this);
            if(host!=null)host.Deactivated+=Backgrounded;
            Refresh();
        };
        Unloaded+=(_,_)=>{
            if(host!=null)host.Deactivated-=Backgrounded;
            host=null;Pause();running?.Cancel();
        };
    }

    void Backgrounded(object? sender,EventArgs e)=>Pause();
    void Pause(){timer.Stop();elapsed.Stop();play.Content="播放";}
    void Refresh()
    {
        try
        {
            var items=Directory.Exists(folder)?Directory.EnumerateDirectories(folder)
                .Where(p=>Guid.TryParseExact(Path.GetFileName(p),"N",out _) && File.Exists(Path.Combine(p,"loss.gz")))
                .OrderByDescending(p=>File.GetLastWriteTimeUtc(Path.Combine(p,"loss.gz")))
                .Select(p=>new FileRow($"{File.GetLastWriteTime(Path.Combine(p,"loss.gz")):MM-dd HH:mm} · {Path.GetFileName(p)[..6]} · {Directory.EnumerateFiles(p).Sum(f=>new FileInfo(f).Length)/1024d:N0} KB",p)).ToArray():[];
            saved.ItemsSource=items;
            saved.SelectedIndex=data==null?0:Array.FindIndex(items,i=>i.Path==Current);
            if(items.Length==0)status.Text="暂无本地快照。仅显示受害舰船的损失点，无法还原航迹。";
        }
        catch(Exception e){status.Text=e.Message;}
    }

    static void RemoveFiles(string path)
    {
        if(!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))return;
        foreach(string file in Directory.EnumerateFiles(path))
            if(Path.GetFileName(file) is "loss.gz" or "sides.gz" || Path.GetExtension(file)==".img" && int.TryParse(Path.GetFileNameWithoutExtension(file),out _))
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
                Pause();body.Children.Clear();body.Children.Add(hint);plot=null;data=null;ships.Clear();totals.Clear();
                list.ItemsSource=null;focus.ItemsSource=null;details.Text=summary.Text="";legend.Children.Clear();stamp.Text="";panel.IsExpanded=true;
            }
            status.Text="已清理所选快照";Refresh();
        }
        catch(Exception e){status.Text=e.Message;}
    }

    async Task Run(bool import)
    {
        if(running!=null)return;
        Pause();
        using var cts=new CancellationTokenSource();
        running=cts;
        cancel.IsEnabled=true;
        panel.IsEnabled=false;
        var token=cts.Token;
        string? partial=null;
        try
        {
            var atlas=await services.Portal.Atlas();
            var progress=new Progress<string>(text=>{if(running==cts)status.Text=text;});
            BattleSnapshot snapshot;
            string path;
            if(import)
            {
                DateTimeOffset Utc(string text)=>DateTimeOffset.ParseExact(text.Trim(),["yyyy-MM-dd HH:mm","yyyy-MM-dd HH:mm:ss","yyyy-MM-dd'T'HH:mm:ss'Z'"],
                    CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal);
                var ids=systems.Text.Split([',','，',';','；','\n'],StringSplitOptions.RemoveEmptyEntries)
                    .Select(key=>checked((int)(IndustrySystemPicker.Match(atlas.Map.Systems,key)?.Id??throw new ArgumentException("无法匹配星系 "+key))))
                    .Distinct().Order().ToArray();
                var scope=new BattleScope(ids,Utc(start.Text),Utc(end.Text));
                scope.Check();
                string? input=null;
                int selection=source.SelectedIndex;
                if(selection==0)
                {
                    var open=new Microsoft.Win32.OpenFileDialog{Filter="KB 索引 (*.json)|*.json"};
                    if(open.ShowDialog()!=true)return;
                    input=open.FileName;
                }
                long.TryParse(war.Text,out long warId);
                using var online=selection==2?new KillboardIndex():null;
                status.Text="读取索引…";
                snapshot=await Task.Run(()=>new BattleImport(services.Esi).Import(scope,input,warId,data,progress,token,online),token);
                path=partial=Path.Combine(folder,snapshot.Id.ToString("N"));
                Directory.CreateDirectory(path);
                status.Text="读取公开名称与船型图标…";
                await Task.Run(()=>BattleAssets.Names(services,snapshot,token),token);
            }
            else
            {
                if(saved.SelectedItem is not FileRow row)throw new InvalidOperationException("请先导入损失记录。");
                path=row.Path;
                snapshot=await Task.Run(()=>BattleSnapshot.Read<BattleSnapshot>(Path.Combine(path,"loss.gz")),token);
                if(snapshot.Id.ToString("N")!=Path.GetFileName(path))throw new InvalidDataException("快照编号不匹配");
            }
            var configPath=Path.Combine(path,"sides.gz");
            var sides=await Task.Run(()=>File.Exists(configPath)?BattleSnapshot.Read<BattleSides>(configPath):BattleSides.Infer(snapshot),token);
            sides.Check(snapshot.Id);
            var assets=await Task.Run(()=>BattleAssets.Ships(services,snapshot,path,import,token),token);
            var map=await Task.Run(()=>new StarmapIndex(atlas.Map),token);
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
            data=snapshot;ships=assets.Names;
            var graph=new BattlePlot{Sides=sides,Scope=snapshot.Scope,Description=Description,Pick=Pick};
            foreach(int id in snapshot.Scope.Systems)
            {
                graph.Stars[id]=map.SystemsById[id];
                foreach(long other in map.GetNeighbourIds(id))
                    if(other>id && snapshot.Scope.Systems.Contains((int)other))graph.Gates.Add((id,(int)other));
            }
            foreach(var pair in assets.Icons)graph.Images.Add(pair.Key,pair.Value);
            plot=null;
            focus.ItemsSource=graph.Stars.Select(x=>new StarRow(x.Key,x.Value.Name.Resolve())).ToArray();
            focus.SelectedIndex=0;mode.SelectedIndex=graph.Stars.Count==1?0:1;
            body.Children.Clear();body.Children.Add(graph);plot=graph;
            filter.Text="";panel.IsExpanded=false;slider.Value=1;Refresh();Filter();
            status.Text=$"{snapshot.Source} · 详情 CCP ESI · 已导入 {snapshot.Kills.Length:N0} 条，失败 {snapshot.Failed} · 仅损失点，非航迹。"+
                (snapshot.Failed>0?"数据不完整。":"")+string.Join(" · ",snapshot.Issues);
            status.ToolTip="估值来自索引 totalValue，不含保险或战利品结算。左键旋转，右键平移，滚轮缩放。切到后台自动暂停。";
        }
        catch(OperationCanceledException){status.Text="已取消，保留已有快照。";}
        catch(Exception e){status.Text="复盘未载入 · "+e.Message;}
        finally
        {
            running=null;
            cancel.IsEnabled=false;
            panel.IsEnabled=true;
            if(partial!=null)try{RemoveFiles(partial);}catch(Exception e){status.Text+=" · 临时文件清理失败 "+e.Message;}
        }
    }

    string PilotName(long id)=>id>0?data!.Names.GetValueOrDefault(id,$"#{id}"):"未知";
    string Ship(Loss k)=>ships.TryGetValue(k.Victim.Ship,out var name)?name:$"#{k.Victim.Ship}";
    string Description(Loss k)
    {
        var p=k.Victim;
        var s=plot!.Sides;
        return $"{k.Time:MM-dd HH:mm:ss} UTC · {s.Labels[s.Side(k)]}\n{Ship(k)} · {PilotName(p.Character)}\n"+
            $"{PilotName(p.Corporation)} / {PilotName(p.Alliance)}\n{(k.Value is {} v?$"{v:N2} ISK":"估值未知")} · {k.Attackers.Length} 名攻击者"+
            (k.Position==null?" · 缺坐标":"")+(plot.Images.ContainsKey(p.Ship)?"":" · 图标缺失")+
            (s.Overrides.ContainsKey(k.Id)?" · 本条已改派":"");
    }

    void Pick(int id,Loss? kill)
    {
        focus.SelectedItem=focus.Items.Cast<StarRow>().First(r=>r.Id==id);
        mode.SelectedIndex=0;
        if(kill==null)return;
        list.SelectedItem=list.Items.Cast<EventRow>().FirstOrDefault(r=>r.Kill==kill);
        if(list.SelectedItem!=null)list.ScrollIntoView(list.SelectedItem);
    }

    Dictionary<int,LossTimeline> totals=[];
    void Filter()
    {
        if(plot==null || data==null || focus.SelectedItem is not StarRow star)return;
        plot.Mode=mode.SelectedIndex;
        plot.FocusId=star.Id;
        focus.IsEnabled=plot.Mode==0;
        string key=filter.Text.Trim();
        var filtered=data.Kills.Where(k=>key.Length==0 || Description(k).Contains(key,StringComparison.OrdinalIgnoreCase)).ToArray();
        plot.Set(filtered);
        var series=plot.Mode==0?plot.Systems[star.Id]:plot.Total;
        totals=series.Items.GroupBy(plot.Sides.Side).ToDictionary(g=>g.Key,g=>new LossTimeline(g.ToArray()));
        legend.Children.Clear();
        foreach(var color in totals.Keys.Order())
        {
            var badge=new TextBlock{Text="●■▲◆✦★"[color]+" "+plot.Sides.Labels[color],Foreground=BattlePlot.Palette[color],Background=Brushes.Black,
                Margin=new Thickness(3,1,0,1),Padding=new Thickness(5,1,5,1)};
            legend.Children.Add(badge);
        }
        var items=series.Items.Select(k=>new EventRow(k,$"{k.Time:MM-dd HH:mm:ss}  {Ship(k)}")).ToArray();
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
        stamp.Text=$"  {cursor:MM-dd HH:mm:ss} UTC";
        var series=plot.Mode==0?plot.Systems[plot.FocusId]:plot.Total;
        int count=series.CountAt(cursor);
        bool redraw=series.CountAt(plot.CursorUtc)!=count || (int)(slider.Value*ActualWidth)!=(int)((plot.CursorUtc-scope.From)/(scope.To-scope.From)*ActualWidth);
        plot.CursorUtc=cursor;
        string Amount(LossTimeline t,int n)=>t.Known[n]==0?"未知":t.Values[n].ToString("N0");
        summary.Text=$"{count:N0} 条 · 已知估值 {Amount(series,count)} ISK（覆盖 {series.Known[count]:N0}） · 区间缺坐标 {series.MissingPosition}";
        int index=0;
        for(int color=0;color<=5;color++)
        {
            if(!totals.TryGetValue(color,out var t))continue;
            int n=t.CountAt(cursor);
            ((TextBlock)legend.Children[index++]).Text=$"{"●■▲◆✦★"[color]} {plot.Sides.Labels[color]} {n} / {Amount(t,n)}";
        }
        if(redraw)plot.InvalidateVisual();
    }

    void EditSides(bool single)
    {
        if(data==null || plot==null || running!=null)return;
        Pause();
        var kill=(list.SelectedItem as EventRow)?.Kill;
        if(single && kill==null){details.Text="请先选择损失记录";return;}
        var current=plot.Sides;
        var next=current with {Manual=new(current.Manual),Overrides=new(current.Overrides),Labels=current.Labels.ToArray()};
        var window=new Window{Title="本地分组 · 根据击杀关系推断，可人工修正",Width=560,Height=single?205:485,
            Owner=Window.GetWindow(this),WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var orgs=new ListBox{DisplayMemberPath="Text"};
        orgs.SetResourceReference(BackgroundProperty,"PanelBgBrush");
        orgs.SetResourceReference(ForegroundProperty,"TextPrimaryBrush");
        window.SetResourceReference(BackgroundProperty,"PanelBgBrush");
        window.SetResourceReference(ForegroundProperty,"TextPrimaryBrush");
        var root=new DockPanel{Margin=new Thickness(12)};
        var tools=new WrapPanel();
        var slot=new ComboBox{Width=110,ItemsSource=new[]{"跟随自动","未分类","蓝方","红方","绿方","紫方","橙方"}};
        var name=new TextBox{Width=102,MaxLength=18,ToolTip="修改所选颜色的名称"};
        slot.SelectionChanged+=(_,_)=>{name.Text=slot.SelectedIndex>1?next.Labels[slot.SelectedIndex-1]:"";};
        tools.Children.Add(slot);tools.Children.Add(name);
        void Reload()
        {
            if(single){slot.SelectedIndex=next.Overrides.GetValueOrDefault(kill!.Id,-1)+1;return;}
            var losses=data.Kills.GroupBy(k=>k.Victim.Org).ToDictionary(g=>g.Key,g=>g.Count());
            var rows=data.Kills.SelectMany(k=>k.Attackers.Append(k.Victim)).Where(p=>p.Org!="")
                .DistinctBy(p=>p.Org).OrderBy(p=>p.Org).Select(p=>new OrgRow(p.Org,
                    $"{PilotName(p.Alliance>0?p.Alliance:p.Corporation)} · {p.Org} · 损失 {losses.GetValueOrDefault(p.Org)}   自动 {next.Labels[next.Auto.GetValueOrDefault(p.Org)]} → {next.Labels[next.Side(p.Org)]}"+
                    (next.Manual.ContainsKey(p.Org)?"（已修改）":""))).ToArray();
            orgs.ItemsSource=rows;orgs.SelectedIndex=0;
        }
        orgs.SelectionChanged+=(_,_)=>{if(orgs.SelectedItem is OrgRow org)slot.SelectedIndex=next.Manual.GetValueOrDefault(org.Key,-1)+1;};
        tools.Children.Add(ActionButton("应用并保存",(_,_)=>{
            int selected=slot.SelectedIndex-1;
            if(selected>0 && name.Text.Trim().Length>0)next.Labels[selected]=name.Text.Trim();
            if(single)
            {
                if(selected<0)next.Overrides.Remove(kill!.Id);else next.Overrides[kill!.Id]=selected;
            }
            else if(orgs.SelectedItem is OrgRow org)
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
                plot.Sides=next;Filter();window.Close();
            }
            catch(Exception e){MessageBox.Show(window,e.Message);}
        }
        if(!single)tools.Children.Add(ActionButton("重置全部",(_,_)=>{
            if(MessageBox.Show(window,"清除所有人工改派和名称并重新分组？","重置",MessageBoxButton.YesNo)==MessageBoxResult.Yes)
            {next=BattleSides.Infer(data);Save();}
        }));
        DockPanel.SetDock(tools,Dock.Bottom);root.Children.Add(tools);
        if(single)root.Children.Add(new TextBlock{Text=Description(kill!),TextWrapping=TextWrapping.Wrap});
        else root.Children.Add(orgs);
        Reload();window.Content=root;window.ShowDialog();
    }
}
