using System.IO;
using System.Windows.Input;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MaoshaPort;
using MaoshaPort.Common;
using MaoshaPort.Dscan;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Http;
using MaoshaPort.Incursion;
using MaoshaPort.Starmap;

namespace EveDealer.Desktop.Views;

internal sealed partial class PortalView : UserControl
{
    private readonly MaoshaClient api;
    private readonly IHostNavigator host;
    private readonly DockPanel body = new() { Margin = new Thickness(16) };
    private readonly WrapPanel bar = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2,8,2,10) };
    private readonly DataGrid grid = new() { IsReadOnly = true, AutoGenerateColumns = true,
        CanUserAddRows = false, EnableRowVirtualization = true };
    private readonly string route;
    private StarmapIndex? map;
    private StarLayer? layer;

    internal PortalView(MaoshaClient client, IHostNavigator navigator, string routeKey)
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
        var values = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (info.IsShipScan)
        {
            var ships = values.Select(x => x.Split('\t')).Where(p => p.Length == 4 && long.TryParse(p[0], out var id) && id > 0 && p[2].Trim().Length != 0).ToList();
            Rows(ships.GroupBy(p => p[2].Trim()).OrderByDescending(g => g.Count()).Select(g => new { 类型 = g.Key, 数量 = g.Count() }),
                $"本地扫描 · {ships.Count} 个目标 · 可见距离 {info.OnGridCount} · 跳过 {info.LineCount - ships.Count} 行");
        }
        else Rows(values.Distinct(StringComparer.OrdinalIgnoreCase).Select(x => new { 名称 = x }), $"本地名单 · 输入 {info.LineCount} 行，已去重");
    }

    private IReadOnlyList<long> currentPath = [];
    private StarSystem? selected;
    private FwSystemsResponse? warData;
    private IncursionSystemsResponse? raidData;
    private double tilt = 0.55;
    private bool online;

    private static T Snapshot<T>(string name) where T : class
    {
        using var stream = typeof(PortalView).Assembly.GetManifestResourceStream(name + ".json");
        return JsonSerializer.Deserialize<T>(stream!,JsonOptions.Default) ?? throw new InvalidDataException(name);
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
        LoadShips(Snapshot<JumpShipsResponse>("jump_ships"));
        RefreshShips.Click += async (_,_) => await Request("刷新舰船",async ct => LoadShips(await api.Starmap.GetJumpShipsAsync(ct)));
        ShowRange.Click += (_,_) => UpdateRange();
        Start.TextChanged += (_,_) => UpdateRange();
        Killboard.Click += (_,_) =>
        {
            if(selected == null || selected.Id <= 0) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"https://zkillboard.com/system/{selected.Id}/") { UseShellExecute=true }); }
            catch(System.ComponentModel.Win32Exception) { status.Text = "无法启动默认浏览器。"; }
        };
        Ships.SelectionChanged += (_,_) => UpdateRange();
        Jdc.SelectionChanged += (_,_) => UpdateRange();
        UpdateRange();
        Modes.SelectionChanged += (_,_) =>
        {
            UpdateRange();
            Browse.Visibility = Modes.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            Planner.Visibility = Modes.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
            JumpOptions.Visibility = Modes.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            Prefer.Visibility = Modes.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        };
        Swap.Click += (_,_) => (Start.Text,End.Text) = (End.Text,Start.Text);
        SetStart.Click += (_,_) => Start.Text = selected!.Id.ToString();
        SetEnd.Click += (_,_) => End.Text = selected!.Id.ToString();
        CloseInfo.Click += (_,_) => ClearSelection();
        FindStar.Click += (_,_) => Search();
        Query.KeyDown += (_,e) => { if(e.Key == Key.Enter) Search(); };
        ResetMap.Click += (_,_) => { Camera.RenderTransform = Transform.Identity; ClearSelection(); Draw([]); Results.Visibility = Visibility.Collapsed; status.Text = ""; };
        RefreshMap.Click += async (_,_) => await Request("刷新星图", async ct =>
        {
            SetMap(await api.Starmap.GetStarmapAsync(ct));
            online = true;
            Origin.Text = "在线底图";
        });
        Plan.Click += async (_,_) => await Request("计算路线", Calculate);
        foreach(var option in new[]{Spatial,Flat,Security,Region})
            option.Checked += (_,_) => Rebuild();
        foreach(var option in new[]{War,Raid})
        {
            option.Click += async (_,_) =>
            {
                if (option.IsChecked != true) { Rebuild(); return; }
                bool ok = false;
                await Request("加载战况图层", async ct =>
                {
                    if(option == War) warData = await api.FactionWarfare.GetSystemsAsync(cancellationToken:ct);
                    else raidData = await api.Incursions.GetSystemsAsync(ct);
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
        Loaded += async (_,_) =>
        {
            if (map != null || Services.PublicIntel.Testing) return;
            try
            {
                var snapshot = await Task.Run(()=>Snapshot<StarmapResponse>("starmap"));
                if (map == null) { SetMap(snapshot); Origin.Text = "内置快照"; }
            }
            catch(Exception ex) { Origin.Text = "快照不可用"; status.Text = ex.Message; }
        };
    }

    private void LoadShips(JumpShipsResponse response)
    {
        if(response.Ships.Count == 0) throw new InvalidDataException("舰船列表为空。");
        var id = (Ships.SelectedValue as JumpShip)?.TypeId ?? 23757;
        Ships.ItemsSource = response.Ships.Select(x=>new { Label=x.Name.Resolve(), Ship=x }).ToList();
        Ships.SelectedIndex = Math.Max(0,response.Ships.FindIndex(x=>x.TypeId==id));
        UpdateRange();
    }

    private void UpdateRange()
    {
        Reach.Source = null;
        if(Ships.SelectedValue is not JumpShip ship) return;
        var range = StarmapAnalyzer.GetDisplayedRangeLy(ship,Jdc.SelectedIndex);
        RangeText.Text = $"射程 {range:F2} ly  ·  {ship.FuelName.Resolve()}";
        if(Modes.SelectedIndex != 2 || ShowRange.IsChecked != true || layer == null || map == null) return;
        long start;
        try { start = Resolve(Start.Text); }
        catch(InvalidDataException) { RangeText.Text += " · 请核对起点"; return; }
        if(map.SystemsById[start].Position is not { Length: >=3 } origin) return;
        var scene = new DrawingGroup();
        var pen = new Pen(Brushes.Aqua,0.85);
        int count = 0;
        using(var dc = scene.Open())
        {
            dc.DrawRectangle(Brushes.Transparent,null,new Rect(0,0,800,800));
            foreach(var (id,p) in layer.Points)
            {
                if(id==start || map.SystemsById[id].Position is not { Length: >=3 } v) continue;
                var x=v[0]-origin[0]; var y=v[1]-origin[1]; var z=v[2]-origin[2];
                if(x*x+y*y+z*z <= range*range) { dc.DrawEllipse(null,pen,p,2.4,2.4); count++; }
            }
        }
        scene.Freeze();
        Reach.Source = new DrawingImage(scene);
        RangeText.Text += $" · 范围内 {count} 个星系（仅距离）";
    }

    private Task Request(string title, Func<CancellationToken,Task> action) =>
        host.RunTaskAsync(title, async (p,ct) =>
        {
            Controls.IsEnabled = Inspector.IsEnabled = false;
            try { await action(ct); p.Report((title + "完成",100)); }
            catch (MaoshaApiException ex) { throw new InvalidDataException($"公开服务返回 HTTP {(int)ex.StatusCode}，请稍后重试。"); }
            catch (HttpRequestException) { throw new InvalidDataException("无法连接公开服务，请检查网络。"); }
            finally { Controls.IsEnabled = Inspector.IsEnabled = true; }
        });

    private void Search()
    {
        if(map == null) return;
        var text = Query.Text.Trim();
        var stars = long.TryParse(text,out var id)
            ? map.Data.Systems.Where(x=>x.Id==id).ToList() : map.SearchSystems(text);
        ClearSelection();
        ShowStars(stars,"搜索结果");
        if(stars.Count == 1) grid.SelectedIndex = 0;
    }

    private long Resolve(string value)
    {
        string text = value.Trim();
        if(long.TryParse(text,out var id) && map!.SystemsById.ContainsKey(id)) return id;
        var matches = map!.SearchSystems(text).Where(s=>text.Equals(s.Name.Zh,StringComparison.OrdinalIgnoreCase)
            || text.Equals(s.Name.En,StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 && text.Length != 0 ? matches[0].Id : throw new InvalidDataException($"请核对星系全名或 ID「{text}」。");
    }

    private async Task Calculate(CancellationToken ct)
    {
        if (!online)
        {
            SetMap(await api.Starmap.GetStarmapAsync(ct));
            Origin.Text = "在线底图";
            online = true;
        }
        long[] ListIds(TextBox box) => box.Text.Split([',','，','、'],StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Resolve).ToArray();
        var from = Resolve(Start.Text);
        var to = Resolve(End.Text);
        var via = ListIds(Waypoints);
        var avoid = ListIds(Avoid);
        if (Modes.SelectedIndex == 1)
        {
            var gates = await api.Starmap.GetRouteAsync(new MapRouteQuery { From=from, To=to, Waypoints=via, Avoid=avoid,
                Prefer=(string)((ComboBoxItem)Prefer.SelectedItem).Tag },ct);
            ShowPath(gates.Systems,$"星门路线 · {gates.Jumps} 跳");
            return;
        }
        var path = await api.Starmap.GetJumpRouteAsync(new JumpRouteQuery { From=from, To=to, Waypoints=via, Avoid=avoid,
            Ship=((JumpShip)Ships.SelectedValue).TypeId, Jdc=Jdc.SelectedIndex, Jfc=Jfc.SelectedIndex },ct);
        var ids = StarmapAnalyzer.GetJumpRouteSystemIds(path);
        if(ids.Count == 0 || ids.Any(id => !map!.SystemsById.ContainsKey(id))) throw new InvalidDataException("跳跃路线不可用，请刷新星图。");
        Camera.RenderTransform = Transform.Identity;
        Draw(ids);
        Rows(path.Hops.Select(h => new { 出发 = map!.SystemsById[h.From].Name.Resolve(), 抵达 = map.SystemsById[h.To].Name.Resolve(),
            光年 = h.DistanceLy, 燃料 = h.Fuel, 冷却分钟 = h.CooldownMinutes, 疲劳分钟 = h.FatigueMinutes, ID=h.To }),
            $"旗舰跳跃 · {path.TotalLy:N1} 光年 · {path.FuelName} {path.TotalFuel:N0} · 等待 {StarmapAnalyzer.FormatWait(path.WaitMinutes)}");
    }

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
        Inspector.Visibility = Visibility.Visible;
        if (Inspector.Parent == Controls) Inspector.BringIntoView();
        Neighbours.Children.Clear();
        foreach (var next in map.GetNeighboursBySecurity(star.Id))
        {
            var b = new Button { Content=$"{next.Security:F1}  {next.Name.Resolve()}", Padding=new Thickness(4), Margin=new Thickness(1) };
            b.Click += (_,_) => Inspect(next,true);
            Neighbours.Children.Add(b);
        }
        Marker.Visibility = Visibility.Collapsed;
        if(layer == null || !layer.Points.TryGetValue(star.Id,out var p)) return;
        Canvas.SetLeft(Marker,p.X-8);
        Canvas.SetTop(Marker,p.Y-8);
        Marker.Visibility = Visibility.Visible;
        if(!focus) return;
        Camera.RenderTransform = Transform.Identity;
        if (Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0) return;
        var pt = plot.TranslatePoint(p,Viewport);
        var m = Matrix.Identity;
        m.Translate(Viewport.ActualWidth/2-pt.X,Viewport.ActualHeight/2-pt.Y);
        Camera.RenderTransform = new MatrixTransform(m);
    }

    private void BindCamera()
    {
        Viewport.MouseWheel += (_,e) =>
        {
            var m = Camera.RenderTransform.Value;
            var at = e.GetPosition(Viewport);
            var factor = Math.Clamp(m.M11*(e.Delta>0?1.25:0.8),0.5,18)/m.M11;
            m.ScaleAt(factor,factor,at.X,at.Y);
            Camera.RenderTransform = new MatrixTransform(m);
            e.Handled = true;
        };
        Point down = default, last = default;
        Viewport.MouseLeftButtonDown += (_,e) => { down = last = e.GetPosition(Viewport); Viewport.CaptureMouse(); };
        Viewport.MouseMove += (_,e) =>
        {
            if (!Viewport.IsMouseCaptured) return;
            var now = e.GetPosition(Viewport);
            var m = Camera.RenderTransform.Value;
            m.Translate(now.X-last.X,now.Y-last.Y);
            Camera.RenderTransform = new MatrixTransform(m);
            last = now;
        };
        Viewport.MouseLeftButtonUp += (_,e) =>
        {
            Viewport.ReleaseMouseCapture();
            if(layer == null || (e.GetPosition(Viewport)-down).Length>4) return;
            var pt = e.GetPosition(plot);
            var hit = layer.Points.MinBy(pair=>(pt-pair.Value).LengthSquared);
            if((plot.TranslatePoint(hit.Value,Viewport)-down).Length<12) Inspect(map!.SystemsById[hit.Key],false);
            else ClearSelection();
        };
        Viewport.MouseRightButtonUp += (_,_) =>
        {
            if (Spatial.IsChecked == true) { tilt = (tilt + Math.PI/6) % (2*Math.PI); Rebuild(); }
        };
    }

    private void SetMap(StarmapResponse data, Action<string>? step = null)
    {
        step?.Invoke("星图 · 构建索引");
        var next = new StarmapIndex(data);
        step?.Invoke("星图 · 绘制底图");
        ClearSelection();
        Camera.RenderTransform = Transform.Identity;
        layer = BuildLayer(next);
        map = next;
        UpdateRange();
        step?.Invoke("星图 · 绑定表格");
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
    }

    private void ShowPath(IReadOnlyList<long> ids,string caption)
    {
        if (ids.Count == 0 || ids.Any(id=>!map!.SystemsById.ContainsKey(id)))
            throw new InvalidDataException("没有可显示的路线，请刷新星图或核对起终点。");
        Camera.RenderTransform = Transform.Identity;
        ShowStars(ids.Select(id=>map!.SystemsById[id]),caption,ids);
    }

    private sealed record StarLayer(DrawingImage Image, Dictionary<long, Point> Points);

    private void Rebuild()
    {
        if(map == null) return;
        layer = BuildLayer(map);
        Draw(currentPath);
        UpdateRange();
        if(selected != null) Inspect(selected,false);
    }

    private StarLayer? BuildLayer(StarmapIndex stars)
    {
        bool flat = Flat.IsChecked == true;
        var points = new Dictionary<long,Point>();
        foreach(var s in stars.SystemsById.Values)
        {
            if(flat ? s.Position2d is not { Length: >= 2 } : s.Position is not { Length: >= 3 }) continue;
            var v = StarmapIndex.ToScenePosition(s,flat);
            var p = new Point(v.X,flat ? v.Z : v.Z*Math.Cos(tilt)-v.Y*Math.Sin(tilt));
            if(double.IsFinite(p.X) && double.IsFinite(p.Y)) points.Add(s.Id,p);
        }
        if(points.Count == 0) return null;
        var bounds = Rect.Empty;
        foreach(var p in points.Values) bounds.Union(p);
        var scale = 742/Math.Max(1,Math.Max(bounds.Width,bounds.Height));
        var center = new Point(bounds.Left+bounds.Width/2,bounds.Top+bounds.Height/2);
        foreach(var (id,p) in points) points[id] = new Point(400,400)+(p-center)*scale;
        var gates = new StreamGeometry();
        using(var edges = gates.Open())
            foreach(var pair in stars.Data.Jumps)
                if(pair.Count>=2 && points.TryGetValue(pair[0],out var a) && points.TryGetValue(pair[1],out var b))
                {
                    edges.BeginFigure(a,false,false);
                    edges.LineTo(b,true,false);
                }
        var fw = War.IsChecked == true && warData != null ? StarmapAnalyzer.BuildFwOverlay(stars,warData) : null;
        var raid = Raid.IsChecked == true && raidData != null ? StarmapAnalyzer.BuildIncursionOverlay(stars,raidData) : null;
        var mode = Region.IsChecked == true ? MapColorMode.Region : MapColorMode.Security;
        var scene = new DrawingGroup();
        using (var dc = scene.Open())
        {
            dc.DrawRectangle(Brushes.Transparent,null,new Rect(0,0,800,800));
            dc.DrawGeometry(null,new Pen(new SolidColorBrush(Color.FromRgb(52,69,89)),0.65),gates);
            var palette = new Dictionary<string,Brush>();
            foreach(var (id,p) in points)
            {
                var star = stars.SystemsById[id];
                var hex = StarmapAnalyzer.GetPointColor(star,mode,fw,incursionOverlay:raid);
                if(!palette.TryGetValue(hex,out var brush))
                    palette[hex] = brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                dc.DrawEllipse(brush,null,p,1.32,1.32);
                if(fw?.Systems.ContainsKey(id)==true) dc.DrawEllipse(null,new Pen(Brushes.DeepSkyBlue,0.7),p,2.6,2.6);
            }
            var labels = new List<Rect>();
            var backdrop = new SolidColorBrush(Color.FromArgb(170,9,14,22));
            var type = new Typeface("Microsoft YaHei UI");
            foreach(var group in points.GroupBy(x=>stars.SystemsById[x.Key].RegionId).OrderByDescending(g=>g.Count()))
            {
                var name = stars.RegionName(group.Key);
                if(name.Length==0) continue;
                var label = new FormattedText(name,System.Globalization.CultureInfo.CurrentCulture,FlowDirection.LeftToRight,
                    type,14,Brushes.LightSteelBlue,1);
                var area = new Rect(group.Average(x=>x.Value.X)-label.Width/2,group.Average(x=>x.Value.Y)-10,label.Width+4,19);
                if(labels.Any(area.IntersectsWith) || area.Left<0 || area.Right>800) continue;
                labels.Add(area);
                dc.DrawRectangle(backdrop,null,area);
                dc.DrawText(label,area.TopLeft);
            }
        }
        var image = new DrawingImage(scene);
        image.Freeze();
        return new StarLayer(image, points);
    }

    private void Draw(IReadOnlyList<long> routeIds)
    {
        currentPath = routeIds;
        if (layer == null)
        {
            plot.Source = null;
            plot.Visibility = Visibility.Collapsed;
            return;
        }
        if (routeIds.Count == 0)
        {
            plot.Source = layer.Image;
        }
        else
        {
            var scene = new DrawingGroup();
            using (var dc = scene.Open())
            {
                dc.DrawDrawing(layer.Image.Drawing);
                var pen = new Pen(Brushes.Gold, 1.3);
                Point? last = null;
                foreach (var id in routeIds)
                {
                    if (!layer.Points.TryGetValue(id, out var here)) { last = null; continue; }
                    if (last.HasValue) dc.DrawLine(pen, last.Value, here);
                    dc.DrawEllipse(Brushes.Gold, null, here, 2.2, 2.2);
                    last = here;
                }
            }
            var image = new DrawingImage(scene);
            image.Freeze();
            plot.Source = image;
        }
        plot.ToolTip = "金色路线 · 3D 模式右键旋转视角";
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
                SetMap(new StarmapResponse { Systems = [new StarSystem { Id = 2, Position2d = [double.NaN,0] }] });
                if (plot.Source != null || layer != null) throw new InvalidDataException("刷新后残留旧星图");
                step("星图 · 解析样本");
                var data = Snapshot<StarmapResponse>("starmap");
                SetMap(data, step);
                var original = layer ?? throw new InvalidDataException("星图未绘制");
                if (plot.Source != original.Image || !original.Image.IsFrozen)
                    throw new InvalidDataException("星图底图错误");
                step("星图 · 解析路线");
                var gates=Sample<GateRouteResponse>("route_shortest");
                step("星图 · 叠加路线");
                ShowPath(gates.Systems,"样本路线");
                if(grid.Items.Count!=gates.Systems.Count)throw new InvalidDataException("路线长度不符");
                if (plot.Source is not DrawingImage { Drawing: DrawingGroup overlay } ||
                    overlay.Children.Count < 2 || overlay.Children[0] != original.Image.Drawing)
                    throw new InvalidDataException("未复用底图或路线缺失");
                Draw([]);
                if (plot.Source != original.Image) throw new InvalidDataException("路线未清除");
                Draw(gates.Systems);
                Origin.Text = "测试快照";
                warData = Sample<FwSystemsResponse>("fw_systems");
                raidData = Sample<IncursionSystemsResponse>("incursion_systems");
                War.IsChecked = Raid.IsChecked = true;
                Spatial.IsChecked = Region.IsChecked = true;
                if(layer == null || currentPath.Count!=gates.Systems.Count) throw new InvalidDataException("图层切换失败");
                War.IsChecked = Raid.IsChecked = false;
                Flat.IsChecked = Security.IsChecked = true;
                Query.Text = "Jita";
                Search();
                if(Resolve("吉他") != 30000142 || grid.Items.Count == 0) throw new InvalidDataException("星系搜索失败");
                ShowPath(gates.Systems,"样本路线");
                Inspect(map!.SystemsById[gates.Systems[0]],false);
                ShowRange.IsChecked = true;
                Modes.SelectedIndex = 2;
                if(Reach.Source == null || !RangeText.Text.Contains("范围内")) throw new InvalidDataException("跳跃射程未绘制");
                Modes.SelectedIndex = 1;
                if(Reach.Source != null || Planner.Visibility != Visibility.Visible || currentPath.Count != gates.Systems.Count || Marker.Visibility != Visibility.Visible)
                    throw new InvalidDataException("路线面板或标记异常");
                break;
        }
        if(grid.Items.Count==0)throw new InvalidDataException(route+" 样本为空");
    }
}

