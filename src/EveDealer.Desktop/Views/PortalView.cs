using System.IO;
using System.Windows.Input;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using MaoshaPort.Common;
using MaoshaPort.Dscan;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Incursion;
using MaoshaPort.Starmap;

namespace EveDealer.Desktop.Views;

internal sealed partial class PortalView : UserControl
{
    private readonly CcpCombatGateway api;
    private readonly IHostNavigator host;
    private readonly DockPanel body = new() { Margin = new Thickness(16) };
    private readonly WrapPanel bar = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2,8,2,10) };
    private readonly DataGrid grid = new() { IsReadOnly = true, AutoGenerateColumns = true,
        CanUserAddRows = false, EnableRowVirtualization = true };
    private readonly string route;
    private StarmapIndex? map;
    private StarLayer? layer;

    internal PortalView(CcpCombatGateway client, IHostNavigator navigator, string routeKey)
    {
        api = client;
        host = navigator;
        route = routeKey;
        Content = body;
        Top(new TextBlock { Text = route, FontSize = 23, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,6) });
        Top(bar);
        switch (route)
        {
            case "定向扫描": Dscan(); break;
            case "星图与跳跃": Starmap(); return;
            default: throw new ArgumentOutOfRangeException(nameof(routeKey));
        }
        Top(status);
        body.Children.Add(grid);
        grid.ColumnWidth = new DataGridLength(1, DataGridLengthUnitType.Star);
        grid.MinColumnWidth = 105;
    }

    private void Top(UIElement element)
    {
        DockPanel.SetDock(element, Dock.Top);
        body.Children.Add(element);
    }

    private void Rows<T>(IEnumerable<T> rows, string caption)
    {
        var list = rows.ToList();
        if (route == "星图与跳跃") Results.Visibility = Visibility.Visible;
        grid.ItemsSource = list;
        status.Text = $"{caption}  ·  {list.Count:N0} 条";
    }

    private void Dscan()
    {
        var input = new TextBox { Height = 160, VerticalContentAlignment = VerticalAlignment.Top, AcceptsReturn = true, AcceptsTab = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0,8,0,0), ToolTip = "粘贴游戏中的定向扫描表格或本地成员名单" };
        System.Windows.Automation.AutomationProperties.SetName(input, "扫描文本");
        Top(input);
        var analyze = new Button { Content = "本地分析", ToolTip = "Ctrl + Enter", IsEnabled = false };
        analyze.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        var clear = new Button { Content = "清空", Margin = new Thickness(8,0,12,0) };
        var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Text = "Ctrl + V   粘贴游戏文本" };
        count.SetResourceReference(ForegroundProperty, "TextMutedBrush");
        bar.Children.Add(analyze);
        bar.Children.Add(clear);
        bar.Children.Add(count);
        input.TextChanged += (_,_) =>
        {
            analyze.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
            count.Text = analyze.IsEnabled ? $"{input.LineCount:N0} 行    ·    Ctrl + Enter 分析" : "Ctrl + V   粘贴游戏文本";
            grid.ItemsSource = null;
            status.Text = "";
        };
        input.PreviewKeyDown += (_,e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
            e.Handled = true;
            if (analyze.IsEnabled) Analyze(input.Text);
        };
        analyze.Click += (_,_) => Analyze(input.Text);
        clear.Click += (_,_) => { input.Clear(); input.Focus(); };
    }

    private void Analyze(string text)
    {
        var info = DscanAnalyzer.AnalyzeInput(text);
        var values = info.Entries;
        if (info.IsShipScan)
            Rows(values.GroupBy(x => x, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count())
                .Select(g => new { 类型 = g.Key, 数量 = g.Count() }),
                $"本地扫描 · {values.Count} 个目标 · 可见距离 {info.OnGridCount} · 跳过 {info.LineCount - values.Count} 行");
        else Rows(values.Select(x => new { 名称 = x }), $"本地名单 · 输入 {info.LineCount} 行，已去重");
    }

    private IReadOnlyList<long> currentPath = [];
    private IReadOnlyList<long> gatePath = [];
    private string gateCaption = "";
    private IReadOnlyList<long> jumpPath = [];
    private StarSystem? selected;
    private const long DefaultJumpShipId = 23757;
    private FwSystemsResponse? warData;
    private IncursionSystemsResponse? raidData;
    private double tilt = 0.55, yaw;
    private void ApplyAtlas(SdeAtlas atlas)
    {
        LoadShips(atlas.Ships);
        SetMap(atlas.Map);
        Origin.Text = $"CCP SDE · {atlas.Map.BuildNumber}";
    }

    private void Starmap()
    {
        InitializeComponent();
        Caption.Content = status;
        Results.Content = grid;
        grid.MinColumnWidth = 56;
        grid.AutoGeneratingColumn += (_,e) =>
        {
            e.Column.Width = new DataGridLength(e.PropertyName is "ID" or "星系" or "英文" ? 84 : 66);
        };
        grid.ColumnWidth = DataGridLength.SizeToCells;
        grid.SelectedValuePath = "ID";
        grid.SelectionChanged += (_,_) =>
        {
            if (grid.SelectedValue is long id && map!.SystemsById.TryGetValue(id,out var star)) Inspect(star,true);
        };
        Jdc.ItemsSource = Jfc.ItemsSource = Enumerable.Range(0,6);
        Jdc.SelectedIndex = Jfc.SelectedIndex = 5;
        ShowRange.Click += (_,_) => UpdateRange();
        Start.TextChanged += (_,_) => UpdateRange();
        foreach(var box in new[]{Start,End,Waypoints,Avoid})box.TextChanged+=(_,_)=>{ ClearGatePath(); RefreshJump(); };
        Prefer.SelectionChanged+=(_,_)=>ClearGatePath();
        ShipGroups.SelectionChanged += (_,_) =>
        {
            if (ShipGroups.SelectedValue is not JumpShip[] hulls) return;
            var id = (Ships.SelectedValue as JumpShip)?.TypeId ?? DefaultJumpShipId;
            Ships.ItemsSource = hulls;
            Ships.SelectedItem = hulls.FirstOrDefault(ship => ship.TypeId == id) ?? hulls[0];
        };
        Ships.SelectionChanged += (_,_) => { UpdateRange(); RefreshJump(); };
        Jdc.SelectionChanged += (_,_) => { UpdateRange(); RefreshJump(); };
        Jfc.SelectionChanged += (_,_) => { UpdateRange(); RefreshJump(); };
        JumpOptions.IsVisibleChanged+=(_,_)=>RefreshJump(reuse:true);
        Hops.SelectionChanged+=(_,_)=>{
            if(Hops.SelectedValue is long id && map!.SystemsById.TryGetValue(id,out var star))Inspect(star,true);
        };
        UpdateRange();
        Modes.SelectionChanged += (_,e) =>
        {
            GateOptions.Visibility=Modes.SelectedIndex==1?Visibility.Visible:Visibility.Collapsed;
            BridgeLayer.IsEnabled=Modes.SelectedIndex!=2;
            if(Modes.SelectedIndex==2 && UseBridges.IsChecked==true){UseBridges.IsChecked=false;Changed();}
            Course.Visibility=Visibility.Collapsed;
            ++change;
            UpdateRange();
            Browse.Visibility = Modes.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            Planner.Visibility = Modes.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
            JumpOptions.Visibility = ShowRange.Visibility = Modes.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            Prefer.Visibility = Plan.Visibility = Modes.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            if (Modes.SelectedIndex == 1 && gatePath.Count > 0)
            {
                ShowPath(gatePath, gateCaption);
                if(legs.Count==gatePath.Count-1)DirectionsFor(gatePath,gateCaption,i=>legs[i].Zone==0?"星门":$"跳桥 {legs[i].Cost:0.##} TJ");
            }
            else
            {
                Results.Visibility = Visibility.Collapsed;
                grid.ItemsSource = null;
                status.Text = "";
                if (Modes.SelectedIndex != 2 || jumpPath.Count == 0) Draw([]);
            }
        };
        Swap.Click += (_,_) => (Start.Text,End.Text) = (End.Text,Start.Text);
        SetStart.Click += (_,_) => Start.Text = SystemLabel(map!,selected!);
        SetEnd.Click += (_,_) => End.Text = SystemLabel(map!,selected!);
        CloseInfo.Click += (_,_) => ClearSelection();
        Dealer.SystemSuggestions.Attach(Query,api.Systems,accepted:Search,includeRegion:true);
        foreach(var box in new[]{Start,End,Waypoints,Avoid})
            Dealer.SystemSuggestions.Attach(box,api.Systems,multiple:box==Waypoints || box==Avoid,includeRegion:true);
        FindStar.Click += (_,_) => Search();
        Query.KeyDown += (_,e) => { if(e.Key == Key.Enter) Search(); };
        ResetMap.Click += (_,_) => { Camera.RenderTransform = Transform.Identity; ClearSelection(); gatePath=[]; legs=[]; Course.Visibility=Visibility.Collapsed; Draw([]); Results.Visibility = Visibility.Collapsed; status.Text = ""; RefreshJump(); };
        RefreshMap.Click += async (_,_) => await Request(RefreshMap, "重读 SDE",async ct=>ApplyAtlas(await api.Atlas(true).WaitAsync(ct)));
        Plan.Click += async (_,_) => await Request(Plan, "计算路线", Calculate);
        foreach(var option in new[]{Spatial,Flat,Security,Region})
            option.Checked += (_,_) => Rebuild();
        foreach(var option in new[]{War,Raid})
        {
            option.Click += async (_,_) =>
            {
                if (option.IsChecked != true) { Rebuild(); return; }
                bool ok = false;
                await Request(option, option == War ? "加载势力战争图层" : "加载萨沙入侵图层", async ct =>
                {
                    if(option == War) warData = await api.FetchSystemsAsync().WaitAsync(ct);
                    else raidData = await api.Overlay().WaitAsync(ct);
                    ok = true;
                });
                if (!ok) option.IsChecked = false;
                Rebuild();
            };
        }
        MapArea.SizeChanged += (_,e) =>
        {
            bool narrow = e.NewSize.Width < 640;
            if (narrow == (Inspector.Parent == Controls)) return;
            ((Panel)Inspector.Parent).Children.Remove(Inspector);
            if (narrow) Controls.Children.Insert(1,Inspector);
            else MapArea.Children.Add(Inspector);
        };
        BindCamera();
        RouteControls();
        Loaded += async (_,_) =>
        {
            if (Services.PublicIntel.Testing) return;
            try
            {
                var previous = map;
                var atlas = await api.Atlas();
                if (map == previous && map?.Data != atlas.Map) ApplyAtlas(atlas);
                if(pendingStar is long id)FocusStar(id);
            }
            catch(Exception ex) { Origin.Text = "快照不可用"; status.Text = ex.Message; }
        };
    }

    private void LoadShips(JumpShipsResponse response)
    {
        if(response.Ships.Count == 0) throw new InvalidDataException("舰船列表为空。");
        var previous = Ships.SelectedValue as JumpShip;
        var groups = response.Ships.GroupBy(ship => ship.GroupId)
            .Select(group => new { Label = group.First().GroupName.Resolve(),
                Hulls = group.OrderBy(ship => ship.Name.Resolve()).ToArray() })
            .OrderBy(group => group.Label).ToList();
        ShipGroups.ItemsSource = groups;
        ShipGroups.SelectedItem = groups.FirstOrDefault(g => g.Hulls[0].GroupId == previous?.GroupId)
            ?? groups.FirstOrDefault(g => g.Hulls.Any(ship => ship.TypeId == DefaultJumpShipId)) ?? groups[0];
    }

    private static void Circle(StreamGeometryContext path, Point p, double radius)
    {
        var size = new Size(radius,radius);
        var left = new Point(p.X-radius,p.Y);
        path.BeginFigure(left,true,true);
        path.ArcTo(new Point(p.X+radius,p.Y),size,0,false,SweepDirection.Clockwise,true,true);
        path.ArcTo(left,size,0,false,SweepDirection.Clockwise,true,true);
    }

    private void UpdateRange()
    {
        PaintLayers();
        Reach.Source = null;
        FreighterSkill.Visibility=Ships.SelectedValue is JumpShip hull && StarmapAnalyzer.IsJumpFreighter(hull)?Visibility.Visible:Visibility.Collapsed;
        if(Ships.SelectedValue is not JumpShip ship){RangeText.Text="";return;}
        var range = StarmapAnalyzer.GetDisplayedRangeLy(ship,Jdc.SelectedIndex);
        RangeText.Text = $"射程 {range:F2} ly · {LocalNavigation.FuelForDistance(ship,1,Math.Max(0,Jfc.SelectedIndex),Math.Max(0,Jf.SelectedIndex)):0.##} {ship.FuelName.Resolve()}/ly";
        if(Modes.SelectedIndex != 2 || ShowRange.IsChecked != true || layer == null || map == null) return;
        long start;
        try { start = Resolve(Start.Text); }
        catch(InvalidDataException) { RangeText.Text += " · 请核对起点"; return; }
        var origin=map.SystemsById[start];
        var scene = new DrawingGroup();
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(110,112,221,212)),0.52/RouteScale);
        int count = 0;
        using(var dc = scene.Open())
        {
            dc.DrawRectangle(Brushes.Transparent,null,new Rect(0,0,800,800));
            var rings = new StreamGeometry();
            using (var path = rings.Open())
                foreach(var (id,p) in layer.Points)
                {
                    if(id!=start && LocalNavigation.Distance(origin,map.SystemsById[id])<=range)
                    {
                        Circle(path,p,Math.Clamp(1.45*RouteScale,2.2,3.1)/RouteScale);
                        count++;
                    }
                }
            dc.DrawGeometry(null,pen,rings);
        }
        scene.Freeze();
        Reach.Source = new DrawingImage(scene);
        ShowRange.ToolTip=$"范围内 {count} 个星系（仅距离，不代表允许跳入）";
    }

    private async Task Request(Control trigger, string title, Func<CancellationToken,Task> action)
    {
        trigger.IsEnabled = false;
        try
        {
            await host.RunReadAsync(title, async (p,ct) =>
            {
                try { await action(ct); p.Report((title + "完成",100)); }
                catch (HttpRequestException) { throw new InvalidDataException("无法连接公开服务，请检查网络。"); }
            }, resourceKey: $"portal:{route}:{title}");
        }
        finally { trigger.IsEnabled = true; }
    }

    long? pendingStar;
    internal void FocusStar(long id)
    {
        if(map==null){pendingStar=id;return;}
        pendingStar=null;
        Modes.SelectedIndex=0;
        Query.Text=map.SystemsById.TryGetValue(id,out var star)?SystemLabel(map,star):id.ToString();
        Search();
    }
    private void Search()
    {
        if(map == null) return;
        var text = Query.Text.Trim();
        IReadOnlyList<StarSystem> stars = text.Contains('·') || long.TryParse(text,out _)
            ? MatchSystem(map,text) is {} match ? [match] : []
            : map.SearchSystems(text);
        ClearSelection();
        ShowStars(stars,"搜索结果");
        if(stars.Count == 1) grid.SelectedIndex = 0;
    }

    internal static StarSystem? MatchSystem(StarmapIndex index,string value)
    {
        var parts=value.Split('·',2,StringSplitOptions.TrimEntries);
        var name=parts[0];
        if(name.Length==0 || (parts.Length==2 && parts[1].Length==0))return null;
        bool InRegion(StarSystem s)=>parts.Length==1 || parts[1].Equals(index.RegionName(s.RegionId),StringComparison.OrdinalIgnoreCase);
        if(long.TryParse(name,out var id))
            return index.SystemsById.TryGetValue(id,out var star) && InRegion(star)?star:null;
        StarSystem? match=null;
        foreach(var s in index.Data.Systems)
        {
            if(!name.Equals(s.Name.Zh,StringComparison.OrdinalIgnoreCase) && !name.Equals(s.Name.En,StringComparison.OrdinalIgnoreCase))continue;
            if(!InRegion(s))continue;
            if(match!=null)return null;
            match=s;
        }
        return match;
    }

    private static string SystemLabel(StarmapIndex index,StarSystem star)
    {
        string region=index.RegionName(star.RegionId);
        var label=Dealer.SystemCatalog.Label(star.Name.Resolve(),region);
        return MatchSystem(index,label)==star?label:Dealer.SystemCatalog.Label(star.Id.ToString(),region);
    }

    private long Resolve(string value)=>MatchSystem(map!,value)?.Id
        ?? throw new InvalidDataException($"请核对星系全名、星域或 ID「{value}」。");

    private void ClearGatePath()
    {
        ++change;
        if(Modes.SelectedIndex==1) Course.Visibility=Visibility.Collapsed;
        legs=[];
        if(gatePath.Count==0)return;
        gatePath=[];
        if(Modes.SelectedIndex!=1)return;
        grid.ItemsSource=null;
        Results.Visibility=Visibility.Collapsed;
        status.Text="";
        Draw([]);
    }

    private async Task Calculate(CancellationToken ct)
    {
        if(map==null) ApplyAtlas(await api.Atlas().WaitAsync(ct));
        var index=map!;
        var from=Resolve(Start.Text);
        var to=Resolve(End.Text);
        var via=ListIds(Waypoints);
        var avoid=ListIds(Avoid);
        var prefer=(string)((ComboBoxItem)Prefer.SelectedItem).Tag;
        if(AvoidHot.IsChecked==true)
        {
            if(!Fresh)throw new InvalidDataException("请先刷新击毁数据，再计算避开路线。");
            int limit=(int)Dealer.TQ.Ui.CountOf(KillLimit,1,int.MaxValue);
            avoid=avoid.Concat(kills.Where(x=>x.Value>=limit).Select(x=>x.Key)).Distinct().ToArray();
        }
        if(Modes.SelectedIndex!=1)return;
        var enabled=UseBridges.IsChecked==true && UseBridges.IsEnabled;
        var links=enabled?Links():[];
        var hub=Capital.Text.Trim()==""?(long?)null:Resolve(Capital.Text);
        var cost=1m;
        if(links.Length>0){
            if(GateHull.SelectedItem is not Hull h)throw new InvalidDataException("请选择有过桥耗电值的船型。");
            cost=h.Cost;
        }
        var count=(int)Dealer.TQ.Ui.CountOf(ShipCount,1,10000);
        var power=PercentNow;
        var wait=CanWait.IsChecked==true;
        var stamp=++change;
        var path=await Task.Run(()=>Ansiblex.Route(index,from,to,via,avoid,prefer,links,hub,cost,count,power,wait,ct),ct);
        if(change!=stamp || index!=map || Modes.SelectedIndex!=1)return;
        legs=path;
        long[] ids=[from,..path.Select(x=>x.To)];
        var used=path.Count(x=>x.Zone>0);
        var caption=$"{path.Count} 跳 · 跳桥 {used} · {path.Sum(x=>x.Cost):0.##} TJ · 等 {path.Sum(x=>x.Wait):0.##} 分";
        if(enabled && links.Length==0)caption+="\n暂无可用跳桥，仅走星门，请检查授权或读取联盟跳桥";
        if(used>0 && path.Any(x=>x.Zone>0 && !bridges.Any(b=>b.A==x.From||b.B==x.From)))caption+="\n含 ESI 推断跳桥，通行状态待核对";
        if(links.Length>0 && hub==null)caption+="\n首都未知，按 5 区估计";
        ShowPath(ids,caption+"\n权限、燃料和实际电量请在游戏内核对");
        DirectionsFor(ids,caption+$"\n低安 / 零安 {ids.Skip(1).Count(x=>map!.SystemsById[x].Security<.45)} · 上小时已知舰损 "+(Fresh?ids.Where(kills.ContainsKey).Sum(x=>kills[x]).ToString():"—"),i=>{
            var leg=path[i];return leg.Zone==0?"星门":$"桥 {leg.Zone} 区 {leg.Cost:0.##} TJ 等 {leg.Wait:0.#} 分";
        });
    }

    private long[] ListIds(TextBox box)=>box.Text.Split(Dealer.SystemSuggestions.Separators.ToCharArray(),
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Resolve).ToArray();

    private CancellationTokenSource? pendingJump;
    private async void RefreshJump(bool reuse=false)
    {
        pendingJump?.Cancel();
        if(Modes.SelectedIndex==2)Course.Visibility=Visibility.Collapsed;
        JumpReport.Visibility=Visibility.Collapsed;
        if (!reuse)
        {
            jumpPath=[];plannedHops=[];
            Hops.ItemsSource=null;
        }
        if (Modes.SelectedIndex!=2) return;
        if (jumpPath.Count==0 && currentPath.Count>0) Draw([]);
        if (!JumpOptions.IsVisible) return;
        if (jumpPath.Count>0)
        {
            Draw(jumpPath);
            JumpReport.Visibility=Visibility.Visible;
            ShowJumpSummary();
            return;
        }
        if(map is not {} index || Ships.SelectedValue is not JumpShip ship)return;
        using var work=new CancellationTokenSource();
        pendingJump=work;
        try
        {
            await Task.Delay(300,work.Token);
            if(string.IsNullOrWhiteSpace(Start.Text) || string.IsNullOrWhiteSpace(End.Text))return;
            var query=new JumpRouteQuery {From=Resolve(Start.Text),To=Resolve(End.Text),Waypoints=ListIds(Waypoints),
                Avoid=ListIds(Avoid),Ship=ship.TypeId,Jdc=Jdc.SelectedIndex,Jfc=Jfc.SelectedIndex,Jf=StarmapAnalyzer.IsJumpFreighter(ship)?Jf.SelectedIndex:0,UseGates=MixGates.IsChecked==true,
                Fatigue=TimerValue(Fatigue,300),Cooldown=TimerValue(Cooldown,30)};
            var path=await Task.Run(()=>LocalNavigation.Jump(index,ship,query,work.Token),work.Token);
            if(work.IsCancellationRequested || index!=map)return;
            Camera.RenderTransform=Transform.Identity;
            jumpPath=StarmapAnalyzer.GetJumpRouteSystemIds(path);
            plannedHops=path.Hops.ToArray();
            Draw(jumpPath);
            HopCount.Text=$"{path.Hops.Count} 跳";
            HopCost.Text=$"{path.TotalLy:F2} ly · {path.TotalFuel:N0} {ship.FuelName.Resolve()}";
            var skill=StarmapAnalyzer.IsJumpFreighter(ship)?$" · 战略货舰操作 {query.Jf} 级":"";
            HopTime.Text=$"星门 {path.Hops.Count(h=>h.Gate)} 次{skill}，燃料逐跳向上取整，诱导及通行条件未验证\n抵达 {path.WaitMinutes:F1} 分 · 可再跳 {path.WaitMinutes+path.Hops[^1].CooldownMinutes:F1} 分";
            JumpInfo.ToolTip=$"起始冷却 {query.Cooldown} 分、疲劳 {query.Fatigue} 分，疲劳距离系数 {ship.FatigueMultiplier:P0}。每跳冷却结束后立即出发。抵达和可再跳均从首跳计时，后者包含末跳冷却。\n悬停逐跳明细可查看起跳前剩余疲劳。\n燃料按每跳实际距离向上取整{skill}。未验证诱导与通行条件。";
            Hops.ItemsSource=path.Hops.Select(h=>
            {
                var star=index.SystemsById[h.To];
                return new { h.To, Security=star.Security.ToString("F1"), Name=star.Name.Resolve(),
                    Ly=h.DistanceLy.ToString("F2"),Fuel=h.Gate?"星门":h.Fuel.ToString("N0"),Cooldown=h.CooldownMinutes.ToString("F1"),
                    Fatigue=StarmapAnalyzer.FormatFatigue(h.FatigueMinutes),
                    Detail=$"{index.SystemsById[h.From].Name.Resolve()} → {star.Name.Resolve()} · {index.RegionName(star.RegionId)}\n"+
                        $"累计抵达 {h.ArrivalMinutes:F2} 分 · 本跳冷却 {h.CooldownMinutes:F2} 分\n"+
                        $"起跳前剩余疲劳 {h.FatigueBeforeMinutes:F2} 分 → 跳后 {h.FatigueMinutes:F2} 分" };
            }).ToArray();
            ShowJumpSummary();
            HopCount.Visibility=HopCost.Visibility=JumpInfo.Visibility=Hops.Visibility=HopHeaders.Visibility=Visibility.Visible;
            JumpReport.Visibility=Visibility.Visible;
        }
        catch(OperationCanceledException) when(work.IsCancellationRequested){}
        catch(InvalidDataException ex)
        {
            if(work.IsCancellationRequested || map!=index)return;
            HopCount.Visibility=HopCost.Visibility=JumpInfo.Visibility=Hops.Visibility=HopHeaders.Visibility=Visibility.Collapsed;
            HopTime.Text=ex.Message;
            JumpReport.Visibility=Visibility.Visible;
        }
        finally { if(pendingJump==work)pendingJump=null; }
    }

    void ShowJumpSummary()
    {
        if(map==null || plannedHops.Length==0)return;
        var end=plannedHops[^1];
        var direct=LocalNavigation.Distance(map.SystemsById[plannedHops[0].From],map.SystemsById[end.To]);
        var summary=$"直线 {direct:0.##} ly · {HopCost.Text}\n途中等待 {end.ArrivalMinutes:F1} 分 · 抵达疲劳 {end.FatigueMinutes:F1} 分\n抵达后冷却 {end.CooldownMinutes:F1} 分";
        DirectionsFor(jumpPath,summary,i=>{
            var hop=plannedHops[i];
            return hop.Gate?"星门":$"跳跃 {hop.DistanceLy:F2} ly · {hop.Fuel:N0}\n冷却 {hop.CooldownMinutes:F1} 分 · 疲劳 {hop.FatigueMinutes:F1} 分";
        });
    }
    static int TimerValue(TextBox box,int max)=>int.TryParse(box.Text,out var value)&&value>=0&&value<=max?value:throw new InvalidDataException($"请输入 0 到 {max} 的整分钟");
    private JumpHop[] plannedHops=[];
    private void ClearSelection()
    {
        selected = null;
        Marker.Visibility = Inspector.Visibility = Visibility.Collapsed;
        grid.SelectedIndex = -1;
    }

    private void Inspect(StarSystem star, bool focus)
    {
        selected = star;
        StarTitle.Text = star.Name.Resolve();
        StarInfo.Text = $"{star.Name.En}  ·  {star.Id}\n安等   {star.Security:F3}\n星座   {map!.ConstellationName(star.Id)}\n星域   {map.RegionName(star.RegionId)}";
        if(Fresh)StarInfo.Text+="\n上小时舰损   "+(kills.TryGetValue(star.Id,out var k)?k.ToString():"未知");
        if(CapitalId is long cap)StarInfo.Text+=$"\n首都 {LocalNavigation.Distance(map!.SystemsById[cap],star):F2} ly · {TargetZone(star.Id)} 区";
        Inspector.Visibility = Visibility.Visible;
        if (Inspector.Parent == Controls) Inspector.BringIntoView();
        Neighbours.Children.Clear();
        foreach (var next in map.GetNeighboursBySecurity(star.Id))
        {
            var b = new Button { Content=$"{next.Security:F1}  {next.Name.Resolve()}", Padding=new Thickness(4), Margin=new Thickness(1) };
            b.Click += (_,_) => Inspect(next,true);
            Neighbours.Children.Add(b);
        }
        PositionMarker(star,focus);
    }

    private void SizeMarker()
    {
        var unit=1/RouteScale;
        Marker.RenderTransform=new ScaleTransform(unit,unit);
    }

    private void PositionMarker(StarSystem star,bool focus)
    {
        Marker.Visibility = Visibility.Collapsed;
        if(layer == null || !layer.Points.TryGetValue(star.Id,out var p)) return;
        Canvas.SetLeft(Marker,p.X-Marker.Width/2);
        Canvas.SetTop(Marker,p.Y-Marker.Height/2);
        SizeMarker();
        Marker.Visibility = Visibility.Visible;
        if(!focus) return;
        Camera.RenderTransform = Transform.Identity;
        if (Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0) return;
        var pt = plot.TranslatePoint(p,Camera)+VisualTreeHelper.GetOffset(Camera);
        var m = Matrix.Identity;
        m.Translate(Viewport.ActualWidth/2-pt.X,Viewport.ActualHeight/2-pt.Y);
        Camera.RenderTransform = new MatrixTransform(m);
        Draw(currentPath);
    }

    private bool framePending, showingPreview;
    private int rotationVersion;
    private int[]? pixels;
    private readonly System.Windows.Threading.DispatcherTimer releaseBuffers = new(){Interval=TimeSpan.FromSeconds(5)};

    private void ReleasePreview()
    {
        releaseBuffers.Stop();
        if (showingPreview || framePending || plot.Source == preview && preview != null) return;
        pixels = null;
        preview = null;
        previousPixels = Rect.Empty;
    }
    private Rect previousPixels = Rect.Empty;
    private System.Windows.Media.Imaging.WriteableBitmap? preview;

    private void QueueRotation()
    {
        if (framePending) return;
        rotationVersion++;
        framePending = true;
        CompositionTarget.Rendering += RotationFrame;
    }

    private void StopRotation()
    {
        rotationVersion++;
        showingPreview = false;
        if (framePending) CompositionTarget.Rendering -= RotationFrame;
        framePending = false;
        Reach.Visibility = Visibility.Visible;
    }

    private long lastFrame;
    private void RotationFrame(object? sender, EventArgs e)
    {
        // High-refresh monitors must not drive a full atlas redraw on every mouse sample.
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (System.Diagnostics.Stopwatch.GetElapsedTime(lastFrame, now).TotalMilliseconds < 15) return;
        lastFrame = now;
        CompositionTarget.Rendering -= RotationFrame;
        framePending = false;
        PreviewRotation();
    }

    private async void FinishRotation()
    {
        StopRotation();
        if (map == null || layer == null || Spatial.IsChecked != true) return;
        PreviewRotation();
        var version = rotationVersion;
        // Collapse repeated clicks before rebuilding labels and the high-resolution vector layer.
        await Task.Delay(65);
        if (version != rotationVersion || !IsLoaded) return;
        try
        {
            var detail = await Task.Run(LayerSnapshot(map,true));
            if (version != rotationVersion) return;
            showingPreview = false;
            layer = detail;
            Draw(currentPath);
            Reach.Visibility = Visibility.Visible;
            UpdateRange();
        }
        catch (Exception ex)
        {
            if (version != rotationVersion) return;
            status.Text = $"星图细节加载失败：{ex.Message}";
            Reach.Visibility = Visibility.Visible;
            UpdateRange();
        }
    }

    private void PreviewRotation()
    {
        if (map == null || layer == null || Spatial.IsChecked != true) return;
        // Only the live drag bitmap is smaller. Marker positions and the final vector layer use the 800-unit canvas.
        int size = Camera.RenderTransform.Value.M11 > 1.3 ? 512 : 448;
        if (preview!=null && preview.PixelWidth!=size)
        {
            preview=null;
            pixels=null;
            previousPixels=Rect.Empty;
            showingPreview=false;
        }
        double scale = size / 800d;
        preview ??= new(size,size,96,96,PixelFormats.Pbgra32,null);
        pixels ??= new int[size*size];
        if (!previousPixels.IsEmpty)
            Array.Clear(pixels,(int)previousPixels.Top*size,(int)previousPixels.Height*size);
        var points = layer.Points;
        Project(layer.Scene,points,tilt,yaw);
        if (rotationAnchor is long anchorId && points.TryGetValue(anchorId,out var point))
        {
            // Never feed a pending WPF layout transform back into the next frame.
            var delta = (anchorPoint-point)*anchorScale;
            var m = anchorCamera;
            m.Translate(delta.X,delta.Y);
            if (Camera.RenderTransform is MatrixTransform { IsFrozen:false } transform) transform.Matrix=m;
            else Camera.RenderTransform = new MatrixTransform(m);
        }
        // Projection keeps a 29-unit margin, including for the 3x3 point sprites.
        void Line(Point a, Point b, int color)
        {
            a = new Point(a.X*scale,a.Y*scale);
            b = new Point(b.X*scale,b.Y*scale);
            var delta = b-a;
            int steps = (int)Math.Ceiling(Math.Max(Math.Abs(delta.X),Math.Abs(delta.Y)));
            if (steps == 0) return;
            var step = delta/steps;
            for (int i=0;i<=steps;i++,a+=step) pixels[(int)a.Y*size+(int)a.X] = color;
        }
        foreach (var pair in map.Data.Jumps)
            if (pair.Count>=2 && points.TryGetValue(pair[0],out var a) && points.TryGetValue(pair[1],out var b))
                Line(a,b,unchecked((int)0xff324860));
        int left=size,top=size,right=0,bottom=0;
        foreach (var (id,p) in points)
        {
            int x=(int)(p.X*scale), y=(int)(p.Y*scale);
            left=Math.Min(left,x); right=Math.Max(right,x);
            top=Math.Min(top,y); bottom=Math.Max(bottom,y);
            int offset = y*size+x;
            int color = layer.Colors[id];
            pixels[offset] = pixels[offset-1] = pixels[offset+1] = pixels[offset-size] = pixels[offset+size] = color;
        }
        for (int i=1;i<currentPath.Count;i++)
            if (points.TryGetValue(currentPath[i-1],out var from) && points.TryGetValue(currentPath[i],out var to))
            {
                if(!IsJump(i) && !IsBridge(i)){Line(from,to,unchecked((int)0xff87cefa));continue;}
                var prev=from;
                for(int k=1;k<=12;k++){
                    var p=ArcPoint(from,to,k/12d);
                    Line(prev,p,IsBridge(i)?unchecked((int)0xff00ff7f):unchecked((int)0xffffd700));
                    prev=p;
                }
            }
        // An arc rises at most 11 canvas units above the segment. The projection leaves 29 units at all edges.
        var current = new Rect(left-9,top-9,right-left+19,bottom-top+19);
        var area = Rect.Union(previousPixels,current);
        var dirty = new Int32Rect((int)area.X,(int)area.Y,(int)area.Width,(int)area.Height);
        preview.WritePixels(dirty,pixels,size*4,dirty.X,dirty.Y);
        previousPixels = current;
        if (!showingPreview)
        {
            RenderOptions.SetBitmapScalingMode(plot,BitmapScalingMode.LowQuality);
            plot.Source = preview;
        }
        if(!showingPreview){showingPreview=true;AnimateRoute();}
        if (releaseBuffers.IsEnabled) releaseBuffers.Stop();
        MapInk.Visibility=Visibility.Hidden;
        Reach.Visibility = Visibility.Hidden;
        if (selected != null) PositionMarker(selected,false);
    }

    private long? rotationAnchor;
    private Point anchorPoint;
    private Matrix anchorCamera;
    private double anchorScale;
    private void BindCamera()
    {
        releaseBuffers.Tick += (_,_) => ReleasePreview();
        Viewport.SizeChanged+=(_,_)=>{if(layer!=null && !showingPreview){Draw(currentPath);if(Reach.Source!=null)UpdateRange();}};
        IsVisibleChanged+=(_,_)=>AnimateRoute();
        Viewport.MouseWheel += (_,e) =>
        {
            if (Viewport.IsMouseCaptured) { e.Handled = true; return; }
            var m = Camera.RenderTransform.Value;
            var at = e.GetPosition(Viewport)-VisualTreeHelper.GetOffset(Camera);
            var factor = Math.Clamp(m.M11*(e.Delta>0?1.25:0.8),0.5,18)/m.M11;
            m.ScaleAt(factor,factor,at.X,at.Y);
            Camera.RenderTransform = new MatrixTransform(m);
            Draw(currentPath);
            if(Reach.Source!=null)UpdateRange();
            e.Handled = true;
        };
        Point down = default;
        Matrix startCamera = Matrix.Identity;
        MouseButton? gesture = null;
        bool dragged = false;
        double startTilt = 0, startYaw = 0;
        void Begin(MouseButton button, MouseButtonEventArgs e)
        {
            if (gesture != null || Viewport.IsMouseCaptured || layer == null ||
                button == MouseButton.Right && Spatial.IsChecked != true) return;
            // Capture can synchronously dispatch MouseMove. Initialise the gesture first.
            down = e.GetPosition(Viewport);
            startCamera = Camera.RenderTransform.Value;
            startTilt = tilt;
            startYaw = yaw;
            dragged = false;
            if (button == MouseButton.Right && startCamera.M11 > 1)
            {
                var center = Viewport.TranslatePoint(new Point(Viewport.ActualWidth/2,Viewport.ActualHeight/2),plot);
                var focus = layer.Points.MinBy(p => (p.Value-center).LengthSquared);
                rotationAnchor = focus.Key;
                anchorPoint = focus.Value;
                anchorCamera = startCamera;
                anchorScale = (plot.TranslatePoint(new Point(800,0),Camera)-plot.TranslatePoint(new Point(),Camera)).X * startCamera.M11/800;
            }
            gesture = button;
            if (!Viewport.CaptureMouse()) { gesture = null; rotationAnchor = null; }
            else e.Handled = true;
        }
        void Move(Point now)
        {
            var delta = now-down;
            if (!dragged && delta.LengthSquared <= 16) return;
            dragged = true;
            if (gesture == MouseButton.Right)
            {
                yaw = startYaw + delta.X * Math.PI / Math.Max(200,Viewport.ActualWidth);
                tilt = startTilt - delta.Y * Math.PI / Math.Max(200,Viewport.ActualHeight);
                QueueRotation();
            }
            else if (gesture == MouseButton.Left)
            {
                var m = startCamera;
                m.Translate(delta.X,delta.Y);
                Camera.RenderTransform = new MatrixTransform(m);
            }
        }
        Viewport.MouseRightButtonDown += (_,e) => Begin(MouseButton.Right,e);
        Viewport.MouseLeftButtonDown += (_,e) => Begin(MouseButton.Left,e);
        Viewport.MouseMove += (_,e) =>
        {
            if (!Viewport.IsMouseCaptured || gesture == null) return;
            if (gesture == MouseButton.Right ? e.RightButton != MouseButtonState.Pressed : e.LeftButton != MouseButtonState.Pressed)
                Viewport.ReleaseMouseCapture();
            else Move(e.GetPosition(Viewport));
        };
        Viewport.LostMouseCapture += (_,_) =>
        {
            var rotate = gesture == MouseButton.Right && dragged;
            gesture = null;
            if (rotate) FinishRotation();
            rotationAnchor = null;
        };
        Viewport.MouseUp += (_,e) =>
        {
            if (gesture != e.ChangedButton || !Viewport.IsMouseCaptured) return;
            Move(e.GetPosition(Viewport));
            Viewport.ReleaseMouseCapture();
            e.Handled = true;
            if (dragged || e.ChangedButton != MouseButton.Left || layer == null) return;
            var pt = e.GetPosition(plot);
            var hit = layer.Points.MinBy(pair=>(pt-pair.Value).LengthSquared);
            if ((plot.TranslatePoint(hit.Value,Viewport)-down).Length<12) Inspect(map!.SystemsById[hit.Key],false);
            else ClearSelection();
        };
        Unloaded += (_,_) =>
        {
            if(routeWindow!=null)routeWindow.StateChanged-=AnimateRoute;
            routeWindow=null;
            RouteLight.Data=RouteWake.Data=null;AnimateRoute();
            gesture = null;
            rotationAnchor = null;
            if (Viewport.IsMouseCaptured) Viewport.ReleaseMouseCapture();
            bool restore = showingPreview || framePending;
            StopRotation();
            if (restore) plot.Source = null;
            ReleasePreview();
        };
        Loaded += (_,_) =>
        {
            routeWindow=Window.GetWindow(this);
            if(routeWindow!=null)routeWindow.StateChanged+=AnimateRoute;
            if (plot.Source == null && layer != null && Spatial.IsChecked == true) FinishRotation();
            else if(layer!=null && currentPath.Count>0)Draw(currentPath);
        };
    }

    private void SetMap(StarmapResponse data, Action<string>? step = null)
    {
        step?.Invoke("星图 · 构建索引");
        var next = new StarmapIndex(data);
        step?.Invoke("星图 · 绘制底图");
        ClearSelection();
        Camera.RenderTransform = Transform.Identity;
        StopRotation();
        layer = LayerSnapshot(next)();
        map = next;
        if(IsLoaded)BindPilot();
        foreach(var box in new[]{Start,End})
            if(!box.IsKeyboardFocusWithin && MatchSystem(next,box.Text) is {} star)
                box.Text=SystemLabel(next,star);
        UpdateRange();
        RefreshJump();
        step?.Invoke("星图 · 绑定表格");
        gatePath=[];
        Draw([]);
        grid.ItemsSource = null;
        Results.Visibility = Visibility.Collapsed;
        status.Text = $"{next.SystemsById.Count:N0} 个星系  ·  {next.RegionsById.Count} 个星域";
    }

    private void ShowStars(IEnumerable<StarSystem> stars, string caption, IReadOnlyList<long>? path = null)
    {
        Draw(path ?? []);
        Rows(stars.Select((s,i) => new { 星系=s.Name.Resolve(), 安等=Math.Round(s.Security,2), 英文=s.Name.En, ID=s.Id, 序号 = i+1,
            星域=map!.RegionName(s.RegionId), 相邻星系=map.GetNeighbourIds(s.Id).Count }),caption);
        if (path != null)
        {
            gatePath=path;
            gateCaption=caption;
        }
    }

    private void ShowPath(IReadOnlyList<long> ids,string caption)
    {
        if (ids.Count == 0 || ids.Any(id=>!map!.SystemsById.ContainsKey(id)))
            throw new InvalidDataException("没有可显示的路线，请刷新星图或核对起终点。");
        Camera.RenderTransform = Transform.Identity;
        ShowStars(ids.Select(id=>map!.SystemsById[id]),caption,ids);
    }

    private sealed record StarLayer(DrawingImage Image, Dictionary<long, Point> Points, Dictionary<long,int> Colors,
        (long Id, MapPosition V)[] Scene, bool Flat, IGrouping<string,long>[] Tints, IGrouping<long,long>[] Regions, long[]? WarSystems, StreamGeometry Edges);

    private void Rebuild()
    {
        if(map == null) return;
        StopRotation();
        layer = LayerSnapshot(map)();
        Draw(currentPath);
        UpdateRange();
        if(selected != null) PositionMarker(selected,false);
    }

    // Fit the entire rotation sphere once. Refitting projected bounds on each move shifts the pivot.
    private static (long Id, MapPosition V)[] PrepareScene(StarmapIndex stars, bool flat)
    {
        var scene = new List<(long Id, MapPosition V)>(stars.SystemsById.Count);
        var bounds = Rect.Empty;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        foreach (var s in stars.SystemsById.Values)
        {
            if (flat ? s.Position2d is not { Length: >= 2 } : s.Position is not { Length: >= 3 }) continue;
            var v = StarmapIndex.ToScenePosition(s,flat && s.Position.Length<3);
            if (!double.IsFinite(v.X) || !double.IsFinite(v.Y) || !double.IsFinite(v.Z)) continue;
            bounds.Union(new Point(v.X,v.Z));
            minY = Math.Min(minY,v.Y);
            maxY = Math.Max(maxY,v.Y);
            scene.Add((s.Id,v));
        }
        if (scene.Count == 0) return [];
        var cx = bounds.Left + bounds.Width/2;
        var cy = (minY+maxY)/2;
        var cz = bounds.Top + bounds.Height/2;
        double radius = Math.Max(bounds.Width,bounds.Height)/2;
        for (int i=0; i<scene.Count; i++)
        {
            var (id,v) = scene[i];
            v = new(v.X-cx,v.Y-cy,v.Z-cz);
            scene[i] = (id,v);
            if (!flat) radius = Math.Max(radius,Math.Sqrt(v.X*v.X+v.Y*v.Y+v.Z*v.Z));
        }
        var scale = 371/Math.Max(0.5,radius);
        if (!double.IsFinite(radius)) return [];
        return scene.Select(s => (s.Id, new MapPosition(s.V.X*scale,s.V.Y*scale,s.V.Z*scale))).ToArray();
    }

    private static void Project((long Id, MapPosition V)[] scene, Dictionary<long,Point> points, double tilt, double yaw)
    {
        var (sin,cos) = Math.SinCos(tilt);
        var (sy,cy) = Math.SinCos(yaw);
        foreach (var (id,v) in scene)
            points[id] = new Point(400+v.X*cy+v.Z*sy,400+(v.Z*cy-v.X*sy)*cos-v.Y*sin);
    }

    private Func<StarLayer?> LayerSnapshot(StarmapIndex stars,bool rotating=false)
    {
        bool flat = Flat.IsChecked == true;
        var war = War.IsChecked == true ? warData : null;
        var raid = Raid.IsChecked == true ? raidData : null;
        var mode = Region.IsChecked == true ? MapColorMode.Region : MapColorMode.Security;
        double pitch = tilt, heading = yaw;
        var cached = map == stars && layer?.Flat == flat ? layer.Scene : null;
        // Membership and color stay fixed during camera motion. Only read the immutable lookup tables.
        var style=rotating && cached!=null ? layer : null;
        return () => BuildLayer(stars,flat,pitch,heading,mode,war,raid,cached ?? PrepareScene(stars,flat),style);
    }

    private static StarLayer? BuildLayer(StarmapIndex stars, bool flat, double tilt, double yaw,
        MapColorMode mode, FwSystemsResponse? warData, IncursionSystemsResponse? raidData, (long Id, MapPosition V)[] positions, StarLayer? style)
    {
        var points = new Dictionary<long,Point>(stars.SystemsById.Count);
        Project(positions,points,flat ? 0 : tilt,flat ? 0 : yaw);
        if (points.Count == 0) return null;
        var colors = style?.Colors ?? new Dictionary<long,int>(points.Count);
        var gates = new StreamGeometry();
        using(var edges = gates.Open())
            foreach(var pair in stars.Data.Jumps)
                if(pair.Count>=2 && points.TryGetValue(pair[0],out var a) && points.TryGetValue(pair[1],out var b))
                {
                    edges.BeginFigure(a,false,false);
                    edges.LineTo(b,true,false);
                }
        var fw = style == null && warData != null ? StarmapAnalyzer.BuildFwOverlay(stars,warData) : null;
        var raid = style == null && raidData != null ? StarmapAnalyzer.BuildIncursionOverlay(stars,raidData) : null;
        var warSystems = style?.WarSystems ?? fw?.Systems.Keys.ToArray();
        var tints=style?.Tints ?? points.Keys.GroupBy(id=>StarmapAnalyzer.GetPointColor(
            stars.SystemsById[id],mode,fw,incursionOverlay:raid)).ToArray();
        var regions=style?.Regions ?? points.Keys.GroupBy(id=>stars.SystemsById[id].RegionId)
            .OrderByDescending(g=>g.Count()).ToArray();
        var image=StarImage(gates,points,tints,warSystems,style==null?colors:null,1);
        return new StarLayer(image, points, colors, positions, flat,tints,regions,warSystems,gates);
    }

    StarLayer? scaledLayer;
    double scaledZoom;
    DrawingImage? scaledStars;
    DrawingImage BackgroundStars(StarLayer stars)
    {
        double zoom=RouteScale;
        if(zoom<=1.05){scaledLayer=null;scaledStars=null;return stars.Image;}
        if(scaledLayer!=stars || scaledStars==null || Math.Abs(zoom-scaledZoom)>.001){
            scaledLayer=stars;scaledZoom=zoom;
            scaledStars=StarImage(stars.Edges,stars.Points,stars.Tints,stars.WarSystems,null,zoom);
        }
        return scaledStars;
    }

    static DrawingImage StarImage(StreamGeometry gates, Dictionary<long,Point> points,IGrouping<string,long>[] tints,
        long[]? warSystems,Dictionary<long,int>? colors,double zoom)
    {
        double radius=Math.Min(2.15,1.16+.30*Math.Log2(zoom))/zoom;
        var scene = new DrawingGroup();
        using (var dc = scene.Open())
        {
            dc.DrawRectangle(Brushes.Transparent,null,new Rect(0,0,800,800));
            dc.DrawGeometry(null,new Pen(new SolidColorBrush(Color.FromRgb(48,69,89)),.58/zoom),gates);
            // One WPF drawing per color. Nonzero winding keeps overlapping stars filled.
            foreach(var group in tints)
            {
                var c = (Color)ColorConverter.ConvertFromString(group.Key);
                var argb = unchecked((int)0xff000000) | c.R << 16 | c.G << 8 | c.B;
                var dots = new StreamGeometry { FillRule=FillRule.Nonzero };
                using(var path=dots.Open())
                    foreach(var id in group)
                    {
                        if(colors!=null)colors[id]=argb;
                        var p=points[id];
                        if(zoom<3)Circle(path,p,radius);
                        else{
                            path.BeginFigure(new(p.X,p.Y-radius),true,true);
                            path.LineTo(new(p.X+radius,p.Y),true,false);
                            path.LineTo(new(p.X,p.Y+radius),true,false);
                            path.LineTo(new(p.X-radius,p.Y),true,false);
                        }
                    }
                dc.DrawGeometry(new SolidColorBrush(c),null,dots);
            }
            if(warSystems != null)
            {
                var rings = new StreamGeometry();
                using(var path=rings.Open())
                    foreach(var id in warSystems)
                        if(points.TryGetValue(id,out var p)) Circle(path,p,2.6*radius);
                dc.DrawGeometry(null,new Pen(Brushes.DeepSkyBlue,0.7/zoom),rings);
            }
        }
        var image = new DrawingImage(scene);
        image.Freeze();
        return image;
    }

    private void Draw(IReadOnlyList<long> routeIds)
    {
        currentPath = routeIds;
        if(Marker.Visibility==Visibility.Visible)SizeMarker();
        if(layer==null || routeIds.Count<2){RouteLight.Data=RouteWake.Data=null;AnimateRoute();}
        PaintLayers();
        if (layer == null)
        {
            plot.Source = null;
            plot.Visibility = Visibility.Collapsed;
            return;
        }
        if (!showingPreview && pixels != null) releaseBuffers.Start();
        // Points already belong to the rotating preview. Never overlay them on the older vector image.
        if (showingPreview)
        {
            PreviewRotation();
            return;
        }
        var backdrop=BackgroundStars(layer);
        if (routeIds.Count == 0)
        {
            plot.Source = backdrop;
        }
        else
        {
            var scene = new DrawingGroup();
            using (var dc = scene.Open())
            {
                dc.DrawDrawing(backdrop.Drawing);
                PlotCourse(dc,routeIds);
            }
            var image = new DrawingImage(scene);
            image.Freeze();
            plot.Source = image;
        }
        plot.ToolTip = "金色弧线为跳跃，绿色弧线为跳桥，浅蓝直线为星门，亮点沿航向移动 · 3D 模式右键拖动旋转，单击右键转动 30°";
        plot.Visibility = Visibility.Visible;
    }


    internal void VerifySamples(string directory, Action<string> step)
    {
        T Sample<T>(string name) => JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(directory,name+".json")),JsonOptions.Default)
            ?? throw new InvalidDataException(name);
        switch(route)
        {
            case "定向扫描":
                Analyze("34\tname\t三钛\t90 km\n34\tname\t三钛\t-");
                if(grid.Items.Count!=1 || !status.Text.Contains("2 个目标"))throw new InvalidDataException("D-Scan 本地分析");
                var editor = body.Children.OfType<TextBox>().Single();
                editor.Text = "Pilot\npilot\nScout";
                ((Button)bar.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (grid.Items.Count != 2 || bar.Children.Count != 3) throw new InvalidDataException("本地名单去重或工具栏错误");
                break;
            case "星图与跳跃":
                step("星图 · 检查缺失坐标");
                SetMap(new StarmapResponse { Systems = [new StarSystem { Id = 1, Position2d = [1,2] }] });
                if (plot.Source == null) throw new InvalidDataException("单星系绘制失败");
                SetMap(new StarmapResponse { Systems = [new StarSystem { Id = 2, Position2d = [double.NaN,0], Position = [double.NaN,0,0] }] });
                if (plot.Source != null || layer != null) throw new InvalidDataException("刷新后残留旧星图");
                step("星图 · 解析样本");
                var atlas = api.Atlas().GetAwaiter().GetResult();
                LoadShips(atlas.Ships);
                var data = atlas.Map;
                SetMap(data, step);
                var original = layer ?? throw new InvalidDataException("星图未绘制");
                if (original.Colors.Count!=original.Points.Count || original.Image.Drawing is not DrawingGroup scene ||
                    !scene.Children.OfType<GeometryDrawing>().Any(g=>g is { Brush:SolidColorBrush, Geometry:StreamGeometry { FillRule:FillRule.Nonzero } dots } && !dots.IsEmpty()))
                    throw new InvalidDataException("星点图层不完整");
                if (plot.Source != original.Image || !original.Image.IsFrozen)
                    throw new InvalidDataException("星图底图错误");
                step("星图 · 解析路线");
                var gates=new GateRouteResponse { Systems=LocalNavigation.Gates(map!,30000142,30002187,[],[],"shortest",default) };
                step("星图 · 叠加路线");
                ShowPath(gates.Systems,"样本路线");
                if(grid.Items.Count!=gates.Systems.Count)throw new InvalidDataException("路线长度不符");
                if (plot.Source is not DrawingImage { Drawing: DrawingGroup overlay } ||
                    overlay.Children.Count < 2 || overlay.Children[0] != original.Image.Drawing)
                    throw new InvalidDataException("未复用底图或路线缺失");
                step("星图 · 清除与恢复路线");
                Draw([]);
                if (plot.Source != original.Image) throw new InvalidDataException("路线未清除");
                Draw(gates.Systems);
                Origin.Text = $"CCP SDE · {data.BuildNumber}";
                step("星图 · 读取战况样本");
                warData = Sample<FwSystemsResponse>("fw_systems");
                raidData = Sample<IncursionSystemsResponse>("incursion_systems");
                War.IsChecked = Raid.IsChecked = true;
                step("星图 · 切换着色与投影");
                Spatial.IsChecked = Region.IsChecked = true;
                if(layer == null || currentPath.Count!=gates.Systems.Count) throw new InvalidDataException("图层切换失败");
                step("星图 · 旋转预览");
                Inspect(map!.SystemsById[30000142],false);
                var oldPoint = layer.Points[30000142];
                yaw += 0.4;
                PreviewRotation();
                var rotated = layer.Points[30000142];
                if (!Camera.RenderTransform.Value.IsIdentity || layer.Points.Values.Any(p => (p-new Point(400,400)).Length>371.001) ||
                    oldPoint == rotated || plot.Source != preview || Math.Abs(Canvas.GetLeft(Marker)+Marker.Width/2-rotated.X)>0.01)
                    throw new InvalidDataException("旋转预览或标记异常");
                Draw(gates.Systems);
                if(plot.Source!=preview) throw new InvalidDataException("旋转中切换路线回退旧底图");
                step("星图 · 旋转后重绘");
                var detail = Task.Run(LayerSnapshot(map,true)).GetAwaiter().GetResult();
                if (layer.WarSystems is not { Length: > 0 } || detail?.WarSystems != layer.WarSystems || detail.Tints != layer.Tints)
                    throw new InvalidDataException("旋转后未复用战况与着色");
                if (detail?.Points[30000142] != rotated || !detail.Image.IsFrozen)
                    throw new InvalidDataException("旋转后底图投影不一致");
                step("星图 · 恢复默认图层");
                yaw = 0;
                War.IsChecked = Raid.IsChecked = false;
                Flat.IsChecked = Security.IsChecked = true;
                if (layer?.WarSystems != null) throw new InvalidDataException("关闭势力战争后仍保留旧标记");
                step("星图 · 搜索与跳跃范围");
                Query.Text = "Jita";
                Search();
                if(Resolve("吉他") != 30000142 || grid.Items.Count == 0) throw new InvalidDataException("星系搜索失败");
                ShowPath(gates.Systems,"样本路线");
                Inspect(map!.SystemsById[gates.Systems[0]],false);
                ShowRange.IsChecked = true;
                Modes.SelectedIndex = 2;
                if(Reach.Source is not DrawingImage { Drawing: DrawingGroup reach } ||
                    !reach.Children.OfType<GeometryDrawing>().Any(g=>g.Geometry is StreamGeometry rings && !rings.IsEmpty()) ||
                    ShowRange.ToolTip is not string hint || !hint.StartsWith("范围内 "))
                    throw new InvalidDataException("跳跃射程未绘制");
                Modes.SelectedIndex = 1;
                if(Reach.Source != null || Planner.Visibility != Visibility.Visible || !currentPath.SequenceEqual(gates.Systems) ||
                    Marker.Visibility != Visibility.Visible || !Results.IsVisible || !status.Text.Contains("样本路线"))
                    throw new InvalidDataException("路线面板或标记异常");
                Modes.SelectedIndex=2;
                Avoid.Text="吉他";
                Modes.SelectedIndex=1;
                if(currentPath.Count!=0 || Results.IsVisible)throw new InvalidDataException("改动避开列表后仍显示旧星门路线");
                Avoid.Clear();
                Modes.SelectedIndex=0;
                Search();
                break;
        }
        if(grid.Items.Count==0)throw new InvalidDataException(route+" 样本为空");
    }
}

