using System.IO;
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

internal sealed class PortalView : UserControl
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
    private readonly Image plot = new() { Height = 220, Visibility = Visibility.Collapsed, Stretch = Stretch.Uniform };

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
            case "方向扫描": Dscan(); break;
            case "萨沙入侵": Incursions(); break;
            case "势力战争": Warfare(); break;
            case "星图与跳跃": Starmap(); break;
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

    private TextBox Field(string label, string initial = "", int width = 115)
    {
        bar.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4) });
        var box = new TextBox { Text = initial, Width = width, Margin = new Thickness(3), VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        bar.Children.Add(box);
        return box;
    }

    private void ActionButton(string title, Func<CancellationToken,Task> action)
    {
        var button = new Button { Content = title, Margin = new Thickness(3) };
        button.Click += async (_,_) => await host.RunTaskAsync(title, async (p,ct) =>
        {
            bar.IsEnabled = false;
            try
            {
                await action(ct);
                p.Report((title + "完成", 100));
            }
            catch (MaoshaApiException ex) { throw new InvalidDataException($"公开服务返回 HTTP {(int)ex.StatusCode}，请稍后重试。"); }
            catch (HttpRequestException) { throw new InvalidDataException("无法连接公开服务，请检查网络。"); }
            finally { bar.IsEnabled = true; }
        });
        bar.Children.Add(button);
    }

    private void Rows<T>(IEnumerable<T> rows, string caption)
    {
        var list = rows.ToList();
        grid.ItemsSource = list;
        status.Text = $"{caption}  ·  {list.Count:N0} 条";
    }

    private void Dscan()
    {
        var input = new TextBox { Height = 110, AcceptsReturn = true, AcceptsTab = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0,8,0,0), ToolTip = "粘贴游戏中的方向扫描表格或本地成员名单" };
        System.Windows.Automation.AutomationProperties.SetName(input, "扫描文本");
        Top(input);
        status.Text = "粘贴方向扫描或本地成员名单。分析仅在本机运行，分享会把原文发送到 " + api.Http.BaseUri.Host + "。";
        ActionButton("本地分析", _ => { Analyze(input.Text); return Task.CompletedTask; });
        var id = Field("分享 ID");
        ActionButton("读取分享", async ct => DisplayScan(await api.Dscan.GetAsync(id.Text.Trim(), ct)));
        ActionButton("创建分享…", async ct =>
        {
            var text = input.Text.Trim();
            if (text.Length == 0) throw new InvalidDataException("请先粘贴扫描内容。");
            if (MessageBox.Show(Window.GetWindow(this), $"将扫描原文上传至 {api.Http.BaseUri.Host} 并生成分享 ID。\n其中可能含有角色、舰船或地点信息。确定上传？",
                "分享扫描", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                throw new OperationCanceledException();
            var result = await api.Dscan.CreateAsync(new DscanCreateRequest { Data = text }, ct);
            id.Text = result.Id;
            DisplayScan(result.Scan);
        });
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

    private void DisplayScan(DscanScan scan)
    {
        if (scan.Ship is { } ship)
        {
            var counts = DscanAnalyzer.Aggregate(ship.Items).Totals;
            Rows(ship.Items.OrderByDescending(x => x.Total).Select(x => new { 类型 = x.Name.Resolve(), 分组 = x.GroupName.Resolve(),
                数量 = x.Total, 同网格 = x.OnGrid, 手动 = x.Manual }),
                $"{ship.System?.Name} · 舰船 {counts.Ships} · 旗舰 {counts.Capitals} · 建筑 {counts.Structures}");
        }
        else if (scan.Local is { } local)
            Rows(local.Characters.Select(c => new { 角色 = c.Name, 军团ID = c.CorporationId, 联盟ID = c.AllianceId }), "本地成员");
        else Rows(Array.Empty<string>(), "未返回可用的扫描结果");
    }

    private void Incursions()
    {
        status.Text = "按需查询当前入侵、历史或指定入侵中的星系。";
        ActionButton("当前入侵", async ct => ShowIncursions(await api.Incursions.GetCurrentAsync(ct)));
        ActionButton("最近 20 次", async ct =>
        {
            var history = await api.Incursions.GetHistoryAsync(cancellationToken: ct);
            Rows(history.Items.Select(x => new { 编号 = x.Id, 星域 = x.Region.Name.Resolve(), 集结地 = x.Staging.Name.Resolve(),
                持续 = IncursionInsights.FormatDuration(x), 结束时间 = x.EndedAt.LocalDateTime, 损失 = x.LossesTotal.Count }), "入侵历史");
        });
        var id = Field("入侵编号", width:85);
        ActionButton("星系详情", async ct =>
        {
            if (!long.TryParse(id.Text, out var value) || value < 1) throw new InvalidDataException("请输入正整数编号。");
            var detail = await api.Incursions.GetDetailAsync(value, ct);
            Rows(detail.Systems.Select(x => new { 星系 = x.System.Name.Resolve(), 安全等级 = x.System.Security, 集结地 = x.Staging,
                主权 = IncursionInsights.SovereigntyName(x.Sov), 近24小时损失 = x.Losses24h.Count }), $"入侵 #{value}");
        });
    }

    private void ShowIncursions(IncursionListResponse list) =>
        Rows(list.Items.Select(x => new { 编号 = x.Id, 星域 = x.Region.Name.Resolve(), 星座 = x.Constellation.Name.Resolve(),
            集结地 = x.Staging.Name.Resolve(), 阶段 = IncursionInsights.StateLabel(x.State), 影响力 = IncursionInsights.FormatInfluence(x.Influence),
            母舰 = x.HasBoss, 星系数 = x.InfestedCount }), $"当前入侵 · {list.UpdatedAt.LocalDateTime:g}");

    private void Warfare()
    {
        status.Text = "查看势力控制、前线星系和争夺状态。";
        ActionButton("战区总览", async ct =>
        {
            var data = await api.FactionWarfare.GetOverviewAsync(ct);
            Rows(FactionWarfareInsights.OrderSummaries(data).Select(x => new {
                势力 = FactionWarfareInsights.FactionName(data.Factions,x.FactionId), 控制 = x.Held, 前线 = x.Front,
                争夺中 = x.Contested, 临界 = x.Critical, 近24小时占领 = x.Captured24h, 近24小时丢失 = x.Lost24h, 击毁 = x.Kills24h }),
                $"战区总览 · {data.UpdatedAt.LocalDateTime:g}");
        });
        var search = Field("星系名或 ID", width:155);
        FwSystemsResponse? results = null;
        ActionButton("更新星系", async ct =>
        {
            results = await api.FactionWarfare.GetSystemsAsync(cancellationToken:ct);
            ShowWarzone(results,search.Text.Trim());
        });
        search.TextChanged += (_,_) => { if(results != null) ShowWarzone(results, search.Text.Trim()); };
    }

    private void ShowWarzone(FwSystemsResponse data,string search) =>
        Rows(data.Systems.Where(x => x.System.Id.ToString() == search || x.System.Name.Zh.Contains(search,StringComparison.OrdinalIgnoreCase)
            || x.System.Name.En.Contains(search,StringComparison.OrdinalIgnoreCase)).OrderByDescending(x=>x.Kills24h).Select(x => new {
            星系 = x.System.Name.Resolve(), 编号 = x.System.Id, 占领方 = FactionWarfareInsights.FactionName(data.Factions,x.OccupierFactionId),
            战线 = FactionWarfareInsights.LineLabel(x.Line), 状态 = FactionWarfareInsights.StateLabel(x.Contested),
            胜利点 = x.VictoryPoints, 近24小时击毁 = x.Kills24h }), $"战区星系 · {data.UpdatedAt.LocalDateTime:g}");

    private void Starmap()
    {
        status.Text = "查询星图或路线时将请求公开服务。支持星系 ID、中英文名。跃迁舰船填写类型 ID，技能按 V 级估算。";
        var start = Field("起点", "30000142");
        var end = Field("终点", "30002187");
        ActionButton("刷新星图", async ct => SetMap(await api.Starmap.GetStarmapAsync(ct)));
        async Task<StarmapIndex> GetMap(CancellationToken ct)
        {
            if (map == null) SetMap(await api.Starmap.GetStarmapAsync(ct));
            return map!;
        }
        long Resolve(StarmapIndex stars, TextBox field)
        {
            var text = field.Text.Trim();
            if (long.TryParse(text, out var id) && stars.SystemsById.ContainsKey(id)) return id;
            var found = stars.SearchSystems(text).Where(s => text.Equals(s.Name.Zh, StringComparison.OrdinalIgnoreCase)
                || text.Equals(s.Name.En, StringComparison.OrdinalIgnoreCase)).ToList();
            return found.Count == 1 && text.Length > 0 ? found[0].Id : throw new InvalidDataException("找不到唯一星系，请核对完整名称或 ID。");
        }
        ActionButton("起点邻接", async ct =>
        {
            var stars = await GetMap(ct);
            var id = Resolve(stars,start);
            ShowStars(stars.GetNeighboursBySecurity(id), $"{stars.SystemsById[id].Name} · 邻接星系");
        });
        ActionButton("星门最短路", async ct =>
        {
            var stars = await GetMap(ct);
            var path = await api.Starmap.GetRouteAsync(new MapRouteQuery { From=Resolve(stars,start), To=Resolve(stars,end) },ct);
            ShowPath(path.Systems, $"星门路线 · {path.Jumps} 跳");
        });
        var type = Field("舰船", "23757", 85);
        ActionButton("舰船列表", async ct =>
        {
            var ships = await api.Starmap.GetJumpShipsAsync(ct);
            plot.Visibility = Visibility.Collapsed;
            Rows(ships.Ships.Select(x => new { 编号=x.TypeId, 舰船=x.Name.Resolve(), 舰船组=x.GroupName.Resolve(),
                最大光年=StarmapAnalyzer.GetDisplayedRangeLy(x,5), 燃料=x.FuelName.Resolve() }), "可跳跃舰船 · 跳跃引擎校对理论 V");
        });
        ActionButton("跳跃路线", async ct =>
        {
            if(!long.TryParse(type.Text,out var ship) || ship<=0) throw new InvalidDataException("请输入有效的舰船类型 ID。");
            var stars = await GetMap(ct);
            var path = await api.Starmap.GetJumpRouteAsync(new JumpRouteQuery {From=Resolve(stars,start),To=Resolve(stars,end),Ship=ship},ct);
            var ids = StarmapAnalyzer.GetJumpRouteSystemIds(path);
            Draw(ids);
            Rows(path.Hops.Select(h => new { 出发 = stars.SystemsById[h.From].Name.Resolve(), 抵达 = stars.SystemsById[h.To].Name.Resolve(),
                光年 = h.DistanceLy, 燃料 = h.Fuel, 冷却分钟 = h.CooldownMinutes, 疲劳分钟 = h.FatigueMinutes }),
                $"跳跃路线 · {path.TotalLy:N1} 光年 · {path.FuelName} {path.TotalFuel:N0} · 等待 {StarmapAnalyzer.FormatWait(path.WaitMinutes)}");
        });
        Top(plot);
    }

    private void SetMap(StarmapResponse data)
    {
        map = new StarmapIndex(data);
        ShowStars(data.Systems,"星图 · 按 Ctrl+C 可复制选中行");
    }

    private void ShowStars(IEnumerable<StarSystem> stars, string caption, IReadOnlyList<long>? path = null)
    {
        Draw(path ?? []);
        Rows(stars.Select((s,i) => new { 序号 = i+1, 星系=s.Name.Resolve(), 英文=s.Name.En, ID=s.Id, 安全等级=Math.Round(s.Security,2),
            星域=map!.RegionName(s.RegionId), 相邻星系=map.GetNeighbourIds(s.Id).Count }),caption);
    }

    private void ShowPath(IReadOnlyList<long> ids,string caption)
    {
        if (ids.Count == 0 || ids.Any(id=>!map!.SystemsById.ContainsKey(id)))
            throw new InvalidDataException("没有可显示的路线，请刷新星图或核对起终点。");
        ShowStars(ids.Select(id=>map!.SystemsById[id]),caption,ids);
    }

    private void Draw(IReadOnlyList<long> routeIds)
    {
        var points=map!.SystemsById.Values.Where(s=>s.Position2d is {Length:>=2} && double.IsFinite(s.Position2d[0]) && double.IsFinite(s.Position2d[1]))
            .ToDictionary(s=>s.Id,s=>new Point(s.Position2d[0],s.Position2d[1]));
        plot.Visibility=Visibility.Collapsed;
        if(points.Count==0) return;
        var minX=points.Values.Min(p=>p.X);
        var minY=points.Values.Min(p=>p.Y);
        var scale=Math.Min(940/Math.Max(1,points.Values.Max(p=>p.X)-minX),210/Math.Max(1,points.Values.Max(p=>p.Y)-minY));
        Point Project(Point p)=>new((p.X-minX)*scale+10,(p.Y-minY)*scale+5);
        var scene=new DrawingGroup();
        using(var dc=scene.Open())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(14,23,36)),null,new Rect(0,0,960,220));
            var pen=new Pen(Brushes.Gold,1.3);
            foreach(var pair in points)
            {
                var sec=map.SystemsById[pair.Key].Security;
                dc.DrawEllipse(sec>=0.45?Brushes.Turquoise:sec>0?Brushes.Orange:Brushes.SlateGray,null,Project(pair.Value),0.78,0.78);
            }
            Point? last=null;
            foreach(var id in routeIds)
            {
                if(!points.TryGetValue(id,out var pos)) {last=null;continue;}
                var here=Project(pos);
                if(last.HasValue)dc.DrawLine(pen,last.Value,here);
                dc.DrawEllipse(Brushes.Gold,null,here,2.2,2.2);
                last=here;
            }
        }
        scene.Freeze();
        plot.Source=new DrawingImage(scene);
        plot.ToolTip="青色高安 · 橙色低安 · 灰色零安 · 金色路线";
        plot.Visibility=Visibility.Visible;
    }

    internal void VerifySamples(string directory)
    {
        T Sample<T>(string name) => JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(directory,name+".json")),JsonOptions.Default)
            ?? throw new InvalidDataException(name);
        switch(route)
        {
            case "方向扫描":
                Analyze("34\tname\t三钛\t90 km\n34\tname\t三钛\t-");
                if(grid.Items.Count!=1 || !status.Text.Contains("2 个目标"))throw new InvalidDataException("D-Scan 本地分析");
                DisplayScan(Sample<DscanCreateResponse>("dscan_create").Scan);
                break;
            case "萨沙入侵": ShowIncursions(Sample<IncursionListResponse>("incursions")); break;
            case "势力战争": ShowWarzone(Sample<FwSystemsResponse>("fw_systems"),""); break;
            case "星图与跳跃":
                SetMap(Sample<StarmapResponse>("starmap"));
                if(plot.Source==null)throw new InvalidDataException("星图未绘制");
                var gates=Sample<GateRouteResponse>("route_shortest");
                ShowPath(gates.Systems,"样本路线");
                if(grid.Items.Count!=gates.Systems.Count)throw new InvalidDataException("路线长度不符");
                break;
        }
        if(grid.Items.Count==0)throw new InvalidDataException(route+" 样本为空");
    }
}
