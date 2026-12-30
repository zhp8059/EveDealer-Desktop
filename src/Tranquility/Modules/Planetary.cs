namespace Dealer.TQ;
public sealed partial class Planetary() : Module("planetary", "行星规划", "02 工业")
{
    public record Colony(long PlanetId, long OwnerId, int SolarSystemId, string PlanetType, int UpgradeLevel, DateTimeOffset LastUpdate, int NumPins);
    public record Good(int TypeId, long Amount);
    public record Extractor(int? ProductTypeId, int? CycleTime, long? QtyPerCycle);
    public record Factory(int? SchematicId);
    public record Pin(long PinId, int TypeId, double Latitude, double Longitude, int? SchematicId, Factory? FactoryDetails, Extractor? ExtractorDetails, Good[]? Contents, DateTimeOffset? ExpiryTime, DateTimeOffset? LastCycleStart);
    public record Link(long SourcePinId, long DestinationPinId,int LinkLevel=0);
    public record Flow(long SourcePinId, long DestinationPinId, int ContentTypeId, decimal Quantity,long[]? Waypoints=null);
    public record Layout(Pin[] Pins, Link[] Links, Flow[] Routes);
    public record Step(int ID, string 物品, int 等级, long 需求, long 产出, long 富余, long 工厂, long 周期数, decimal 总工时, decimal CPU, decimal 电网, string 适用设施);
    public record Plan(Step[] Steps, Dictionary<int, long> Inputs, long Output, decimal Imports, decimal Exports);
    public static int Tier(Catalog db, int id) => db.PI.TryGetValue(id, out var r) ? 1 + r.Inputs.Keys.Max(k => Tier(db, k)) : 0;
    public static decimal Tariff(int tier) => tier switch
    {
        0 => 5,
        1 => 400,
        2 => 7200,
        3 => 60000,
        4 => 1200000,
        _ => throw new ArgumentException("未知产物等级")};
    public static Plan Calculate(Catalog db, int product, long target, int hours, int stopAt, decimal tax)
    {
        if (!db.PI.ContainsKey(product) || target <= 0 || hours < 1 || tax < 0 || tax > 1)
            throw new ArgumentException("请检查目标、周期与税率");
        var steps = new List<Step>();
        var needs = new Dictionary<int, long>
        {
            {
                product,
                target
            }
        };
        long produced = 0;
        for (int level = Tier(db, product); level > 0; level--)
        {
            foreach (var(id, n)in needs.Where(p => Tier(db, p.Key) == level && (level > stopAt || p.Key == product)).ToArray())
            {
                var r = db.PI[id];
                long runs = (n + r.Amount - 1) / r.Amount;
                long output = runs * r.Amount;
                long perMachine = hours * 3600L / r.Seconds;
                if (perMachine == 0)
                    throw new ArgumentException("计划时间不足一个生产周期");
                long machines = (runs + perMachine - 1) / perMachine;
                if (id == product)
                    produced = output;
                needs.Remove(id);
                var stats = db.Attributes.GetValueOrDefault(r.Machines.FirstOrDefault()) ?? [];
                steps.Add(new(id, db.Name(id), level, n, output, output - n, machines, runs, runs * r.Seconds / 3600m, stats.GetValueOrDefault(49) * machines, stats.GetValueOrDefault(15) * machines, string.Join("、", r.Machines.Select(db.Name))));
                foreach (var(k, amount)in r.Inputs)
                    needs[k] = needs.GetValueOrDefault(k) + amount * runs;
            }
        }

        return new(steps.AsEnumerable().Reverse().ToArray(), needs, produced, needs.Sum(k => Tariff(Tier(db, k.Key)) * k.Value * tax / 2), Tariff(Tier(db, product)) * produced * tax);
    }

    static readonly int[] Cpus = [1675, 7057, 12136, 17215, 21315, 25415], Grids = [6000, 9000, 12000, 15000, 17000, 19000];
    public record Assignment(int 行星序号, int ID, string 产品, long 工厂, long 总周期, decimal 剩余CPU, decimal 剩余电网, string 操作);
    public static Assignment[] Distribute(Plan plan, int level, int planets)
    {
        if (level is < 0 or > 5 || planets is < 1 or > 6)
            throw new ArgumentOutOfRangeException();
        var free = Enumerable.Repeat(((decimal)Cpus[level] - 3600, (decimal)Grids[level] - 700), planets).ToArray();
        var result = new List<Assignment>();
        foreach (var step in plan.Steps.OrderByDescending(x => x.电网 / x.工厂))
        {
            var cpu = step.CPU / step.工厂;
            var grid = step.电网 / step.工厂;
            long left = step.工厂;
            long cycles = step.周期数;
            if (cpu > 0 && grid > 0)
                for (int i = 0; i < planets && left > 0; i++)
                {
                    var(a, b) = free[i];
                    var n = (long)Math.Min(left, Math.Min(a / cpu, b / grid));
                    if (n < 1)
                        continue;
                    var runs = cycles / left * n + Math.Min(n, cycles % left);
                    free[i] = (a - cpu * n, b - grid * n);
                    left -= n;
                    cycles -= runs;
                    result.Add(new(i + 1, step.ID, step.物品, n, runs, free[i].Item1, free[i].Item2, "核对行星类型与线路"));
                }

            if (left > 0)
                result.Add(new(0, step.ID, step.物品, left, cycles, 0, 0, cpu <= 0 || grid <= 0 ? "缺设施数据" : "待分配"));
        }

        return result.ToArray();
    }

    public record AlertRow(long 行星, long 编号, string 设施, string 物品, decimal 库存, decimal 每小时净流量, decimal? 断料小时, decimal? 满仓小时, string 状态);
    public record Balance(string 设施, long 编号, string 物品, decimal 库存, decimal 每小时净流量, decimal? 断料小时, decimal? 满仓小时, string 状态);
    // shortcut: constant-rate projection between ESI snapshots, replace with per-cycle simulation when a reliable extraction curve is available.
    public static List<Balance> Forecast(Catalog db, Layout layout, DateTimeOffset now)
    {
        var result = new List<Balance>();
        var rate = new Dictionary<(long, int), decimal>();
        var recipes = db.PI.Values.ToDictionary(r => r.Id);
        void Add(long pin, int type, decimal delta) => rate[(pin, type)] = rate.GetValueOrDefault((pin, type)) + delta;
        var changes=new Dictionary<long,List<(int Type,decimal Hour,decimal Change)>>();
        void Until(long pin,int type,decimal delta,DateTimeOffset? end)
        {
            if(end<=now)return;
            Add(pin,type,delta);
            if(end==null)return;
            if(!changes.TryGetValue(pin,out var rows))changes[pin]=rows=[];
            rows.Add((type,(decimal)(end.Value-now).TotalHours,-delta));
        }
        decimal? Threshold(long pin,int? material,decimal? amount,decimal? flow)
        {
            if(amount==null || flow==null)return null;
            decimal from=0;
            if(changes.TryGetValue(pin,out var list))
                foreach(var e in list.OrderBy(x=>x.Hour))
                {
                    if(material!=null && material!=e.Type)continue;
                    var next=amount+(e.Hour-from)*flow;
                    if(flow<0 && next<=0)return from-amount/flow;
                    from=e.Hour;amount=next;
                    flow+=material==null?-e.Change*db.Items.GetValueOrDefault(e.Type)?.Volume:e.Change;
                }
            return flow<0?from-amount/flow:null;
        }
        var cycles = new Dictionary<long, decimal>();
        foreach (var p in layout.Pins)
        {
            if (recipes.TryGetValue(p.SchematicId ?? p.FactoryDetails?.SchematicId ?? 0, out var r))
            {
                var per = 3600m / r.Seconds;
                cycles[p.PinId] = per;
                foreach (var x in r.Inputs)
                    Add(p.PinId, x.Key, -per * x.Value);
                Add(p.PinId, r.Product, per * r.Amount);
            }
            else if (p.ExtractorDetails is { CycleTime: > 0, ProductTypeId: > 0, QtyPerCycle: > 0 } e)
            {
                decimal per = p.ExpiryTime <= now ? 0 : 3600m / e.CycleTime.Value;
                cycles[p.PinId] = per;
                Until(p.PinId, e.ProductTypeId.Value, per * e.QtyPerCycle.Value,p.ExpiryTime);
            }
        }

        foreach (var x in layout.Routes)
        {
            decimal per = cycles.GetValueOrDefault(x.SourcePinId, cycles.GetValueOrDefault(x.DestinationPinId));
            if (per == 0)
                continue;
            var end=layout.Pins.FirstOrDefault(p=>p.PinId==x.SourcePinId && p.ExtractorDetails!=null)?.ExpiryTime;
            Until(x.SourcePinId, x.ContentTypeId, -per * x.Quantity,end);
            Until(x.DestinationPinId, x.ContentTypeId, per * x.Quantity,end);
        }

        foreach (var p in layout.Pins)
        {
            var contents = (p.Contents ?? []).GroupBy(x => x.TypeId).ToDictionary(g => g.Key, g => g.Sum(y => y.Amount));
            var ids = contents.Keys.Union(rate.Keys.Where(x => x.Item1 == p.PinId).Select(x => x.Item2)).ToArray();
            decimal? cap = db.Items.GetValueOrDefault(p.TypeId)?.Capacity;
            decimal? used = 0, net = 0;
            foreach (int id in ids)
            {
                var vol = db.Items.GetValueOrDefault(id)?.Volume;
                used += contents.GetValueOrDefault(id) * vol;
                net += rate.GetValueOrDefault((p.PinId, id)) * vol;
            }

            decimal? full = cap > 0 && used >= cap ? 0 : cap > 0 ? Threshold(p.PinId,null,cap-used,-net) : null;
            foreach (int id in ids.DefaultIfEmpty())
            {
                decimal n = contents.GetValueOrDefault(id), flow = rate.GetValueOrDefault((p.PinId, id));
                decimal? empty = Threshold(p.PinId,id,n,flow);
                string status = p.ExpiryTime <= now ? "采集器已到期" : full <= 0 ? "已满仓" : empty <= 0 ? "缺料" : empty <= 168 ? "7 日内断料" : full <= 168 ? "7 日内满仓" : p.ExpiryTime.HasValue ? "到期 " + Utc(p.ExpiryTime.Value) : "需结合实际路由核对";
                result.Add(new(db.Name(p.TypeId), p.PinId, id > 0 ? db.Name(id) : "—", n, flow, empty, full, status));
            }
        }

        return result;
    }

    public record Shipment(string 星系, long 行星, string 物品, long 当前数量, decimal 每小时产量, decimal 每小时消耗, long 待补充, long 可调出, decimal? 补货体积, decimal? 取货体积, decimal? 补货趟数, decimal? 取货趟数){public int TypeId {get;init;} }
    public static Shipment[] StockPlan(Catalog db, Colony colony, Layout layout, int hours, decimal hold, DateTimeOffset now)
    {
        if (hours < 1 || hours > 720 || hold <= 0)
            throw new ArgumentException("检查计划时间与货舱");
        var factory = db.PI.Values.ToDictionary(x => x.Id);
        var stock = Economy.Merge(layout.Pins.SelectMany(p => p.Contents ?? []).Select(k => new KeyValuePair<int, long>(k.TypeId, k.Amount)));
        var use = new Dictionary<int, decimal>();
        var made = new Dictionary<int, decimal>();
        foreach (var p in layout.Pins)
        {
            if (factory.TryGetValue(p.SchematicId ?? p.FactoryDetails?.SchematicId ?? 0, out var r))
            {
                var cycles = 3600m * hours / r.Seconds;
                foreach (var k in r.Inputs)
                    use[k.Key] = use.GetValueOrDefault(k.Key) + cycles * k.Value;
                made[r.Product] = made.GetValueOrDefault(r.Product) + cycles * r.Amount;
            }

            if (p.ExtractorDetails is { CycleTime: > 0, ProductTypeId: > 0, QtyPerCycle: > 0 } e && p.ExpiryTime > now)
            {
                var seconds = Math.Min(hours * 3600m, (decimal)(p.ExpiryTime.Value - now).TotalSeconds);
                var id = e.ProductTypeId.Value;
                made[id] = made.GetValueOrDefault(id) + Math.Floor(seconds / e.CycleTime.Value) * e.QtyPerCycle.Value;
            }
        }

        decimal? Trips(decimal? volume) => volume.HasValue ? Math.Ceiling(volume.Value / hold) : null;
        return use.Keys.Union(stock.Keys).Union(made.Keys).Select(id =>
        {
            var n = stock.GetValueOrDefault(id);
            var demand = use.GetValueOrDefault(id);
            var output = made.GetValueOrDefault(id);
            var deficit = (long)Math.Ceiling(Math.Max(0, demand - n - output));
            // Reserve local consumption before proposing pickups. Never ship future output.
            var extra = (long)Math.Floor(Math.Max(0, n - demand));
            var volume = db.Items.GetValueOrDefault(id)?.Volume;
            return new Shipment(db.Systems.GetValueOrDefault(colony.SolarSystemId)?.Name ?? colony.SolarSystemId.ToString(), colony.PlanetId, db.Name(id), n, output / hours, demand / hours, deficit, extra, volume * deficit, volume * extra, Trips(volume * deficit), Trips(volume * extra)){TypeId=id};
        }).ToArray();
    }

    internal Desk Advanced(Context c)
    {
        var db = c.Db;
        var d = new Desk(c, this, "选择产物后可离线编排。读取真实殖民地需要角色授权；预测使用快照，所有时间为 UTC。");
        var options = db.PI.Keys.Select(x => db.Items[x]).OrderBy(t => t.Name).ToArray();
        var product = Pick(options, 196, Array.FindIndex(options, t => t.Id == 9838));
        var need = Field("120", 72);
        var hours = Field("24", 54);
        var tier = Pick(new[] { "从原料开始", "进口 P1", "进口 P2", "只做末级" }, 142);
        var tax = Field("10", 56);
        var cc = Pick(new[] { "0", "1", "2", "3", "4", "5" }, 62, 5);
        var capacity = Field("10000", 76);
        var hub = Pick(Hub.All, 148, c.HomeIndex);
        var steps = Table();
        var materials = Table();
        var assignments = Table();
        var planetCount = Field("1", 45);
        var todo = Lines("", 148);
        todo.IsReadOnly = true;
        var supplies = Table();
        var colonies = Table();
        var flow = Table();
        var routes = Table();
        var summary = Label("", 15, "#145397", true);
        var fact = Label("尚未读取角色数据");
        var canvas = Chart(190);
        var plot = Chart(197);
        var timeline = Table();
        var colonyTab = Tabs(("概览", colonies), ("设施和路线", Stack(routes, canvas)), ("7 日预警", flow), ("库存时间轴", timeline), ("跨星补给", Stack(supplies, Label("以顶部计划小时和货舱核算，修改后重新读取。待补假设本地满产，可调出先预留本地全期消耗。逐项趟数不合单，未验证设施间路由和发射台可达性。"))));
        var graph = new ScrollViewer
        {
            MaxHeight = 210,
            Content = plot,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var tabs = Tabs(("产能编排", Stack(steps, graph)), ("进出口与搬运", materials), ("执行清单", todo), ("角色殖民地", Stack(colonyTab, fact)), ("分星建议", Stack(assignments, Label("每颗预留一座发射台，按单厂电网需求从高到低分配。未计连接、采集、行星类型和跨星搬运，序号 0 表示尚未分配。"))));
        var planText = "";
        Dictionary<long, Layout> details = [];
        double angle = 0;
        Layout? layout = null;
        void Projection()
        {
            if (layout == null)
                return;
            canvas.Children.Clear();
            double w = Math.Max(280, canvas.ActualWidth), h = canvas.Height;
            var pins = layout.Pins.ToDictionary(x => x.PinId, x => (x: w * .5 + h * .42 * Math.Sin(x.Latitude) * Math.Sin(x.Longitude + angle), y: h * .5 - h * .42 * Math.Cos(x.Latitude)));
            foreach (var link in layout.Links)
                if (pins.TryGetValue(link.SourcePinId, out var a) && pins.TryGetValue(link.DestinationPinId, out var b))
                    Line(canvas, a.x, a.y, b.x, b.y, "#8AABC8", 2);
            foreach (var p in layout.Pins)
            {
                var point = pins[p.PinId];
                Dot(canvas, point.x, point.y, p.ExtractorDetails != null ? "#1B957B" : "#1C65CC", $"{db.Name(p.TypeId)} · {p.PinId}", 11);
            }

            Caption(canvas, 9, 6, "设施球面投影  ·  绿色为采集器");
        }

        Plan? latest = null;
        void Diagram()
        {
            if (latest == null)
                return;
            plot.Children.Clear();
            plot.Height = Math.Max(170, 32 * (latest.Steps.GroupBy(x => x.等级).Max(g => g.Count()) + 1));
            double w = Math.Max(520, plot.ActualWidth), h = plot.Height;
            var max = latest.Steps.Max(x => x.等级);
            var points = new Dictionary<int, (double X, double Y)>();
            foreach (var group in latest.Steps.GroupBy(x => x.等级))
            {
                int i = 0;
                foreach (var s in group)
                    points[s.ID] = (20 + (w - 150) * (group.Key - 1) / Math.Max(1, max - 1), (++i) * h / (group.Count() + 1));
            }

            foreach (var x in latest.Steps)
            {
                var pos = points[x.ID];
                foreach (var parent in db.PI[x.ID].Inputs.Keys)
                    if (points.TryGetValue(parent, out var a))
                        Line(plot, a.X + 132, a.Y, pos.X, pos.Y, "#A9CCE7", 1.5);
            }

            foreach (var x in latest.Steps)
            {
                var pos = points[x.ID];
                Dot(plot, pos.X, pos.Y, "#1760CA", x.物品);
                Caption(plot, pos.X + 6, pos.Y - 15, $"{x.物品} ×{x.工厂}");
            }
        }

        plot.SizeChanged += (_, _) => Diagram();
        canvas.SizeChanged += (_, _) => Projection();
        async Task PlanNow(bool prices, CancellationToken ct)
        {
            var t = (Item)product.SelectedItem;
            long qty = CountOf(need);
            int horizon = (int)CountOf(hours, 1, 720);
            decimal hold = Num(capacity, 1);
            var p = Calculate(db, t.Id, qty, horizon, tier.SelectedIndex, Percent(tax));
            latest = p;
            Diagram();
            steps.Show(p.Steps);
            var allocation = Distribute(p, cc.SelectedIndex, (int)CountOf(planetCount, 1, 6));
            assignments.Show(allocation);
            var cpu = p.Steps.Sum(x => x.CPU) + 3600;
            var pg = p.Steps.Sum(x => x.电网) + 700;
            int level = cc.SelectedIndex;
            var inVol = Economy.Volume(db, p.Inputs);
            var outVol = t.Volume * p.Output;
            string trips(decimal? v) => v.HasValue ? decimal.Ceiling(v.Value / hold).ToString() : "未知";
            summary.Text = $"产出 {p.Output:N0} 件 · 工厂 {p.Steps.Sum(x => x.工厂)} 座 · 单星 CPU {cpu}/{Cpus[level]} · 电网 {pg}/{Grids[level]} · 分星后待分配 {allocation.Where(x => x.行星序号 == 0).Sum(x => x.工厂)} 座";
            planText = Manifest.Text(db, p.Inputs);
            todo.Text = $"1. 运入 {trips(inVol)} 趟（进口税 {Money(p.Imports)}）\r\n{planText}\r\n\r\n2. 按顺序部署并设置输入和输出路线\r\n" + string.Join("\r\n", p.Steps.Select(x => $"{x.物品} · {x.工厂} 座 · 共 {x.周期数} 周期")) + $"\r\n\r\n3. 运出 {t.Name} × {p.Output} · {trips(outVol)} 趟 · 出口税 {Money(p.Exports)}";
            materials.Show(p.Inputs.Select(x => new { 物品 = db.Name(x.Key), 数量 = x.Value, 体积 = db.Items[x.Key].Volume * x.Value, 进口税 = Tariff(Tier(db, x.Key)) * x.Value * Percent(tax) / 2 }));
            d.Say("工厂数是给定时长内的吞吐下限，未计首批等待。按原料全部进口、成品一次出口和一座发射台估算。");
            if (prices)
            {
                var books = await c.Books(p.Inputs.Keys.Append(t.Id), (Hub)hub.SelectedItem, ct);
                var budget = Manifest.Total(p.Inputs.Select(x => Quote.Match(books[x.Key].Asks, x.Value).Budget));
                var proceeds = Quote.Match(books[t.Id].Bids, p.Output).Complete;
                d.Say($"整单预算 {Money(budget)}   即售 {Money(proceeds)}   关税 {Money(p.Imports + p.Exports)}   差额 {Money(proceeds - budget - p.Imports - p.Exports)} · 未计交易税、运输与额外转星。");
            }
        }

        async Task Load(CancellationToken ct)
        {
            int span = (int)CountOf(hours, 1, 720);
            var hold = Num(capacity, 1);
            var who = c.Active;
            const string scope = "esi-planets.manage_planets.v1";
            var now = DateTimeOffset.UtcNow;
            var list = (await c.Api.Read<Colony[]>($"characters/{who.Id}/planets", ct, who, scope)).Data;
            if (list.Any(x => x.OwnerId != who.Id))
                throw new InvalidOperationException("殖民地归属不符");
            var snapshots = new Dictionary<long, Layout>();
            var alerts = new List<AlertRow>();
            foreach (var x in list)
            {
                var v = (await c.Api.Read<Layout>($"characters/{who.Id}/planets/{x.PlanetId}", ct, who, scope)).Data;
                snapshots[x.PlanetId] = v;
                alerts.AddRange(Forecast(db, v, now).Select(y => new AlertRow(x.PlanetId, y.编号, y.设施, y.物品, y.库存, y.每小时净流量, y.断料小时, y.满仓小时, y.状态)));
            }

            supplies.Show(list.SelectMany(x => StockPlan(db, x, snapshots[x.PlanetId], span, hold, now)).OrderBy(x => x.星系).ThenBy(x => x.行星));
            colonies.Show(list);
            flow.ItemsSource = alerts.ToArray();
            tabs.SelectedIndex = 3;
            colonyTab.SelectedIndex = 0;
            fact.Text = $"{list.Length} 颗殖民地  ·  双击打开设施与路线  ·  恒定产率估算，采集衰减及下游停机可能提前改变结果。";
            details = snapshots;
            layout = null;
            canvas.Children.Clear();
            routes.ItemsSource = timeline.ItemsSource = null;
        }

        void ClearPlan()
        {
            latest = null;
            plot.Children.Clear();
            steps.ItemsSource = materials.ItemsSource = assignments.ItemsSource = null;
            planText = todo.Text = "";
            summary.Text = "参数已修改，请重新预览。";
        }

        hours.TextChanged += (_, _) => supplies.ItemsSource = null;
        capacity.TextChanged += (_, _) => supplies.ItemsSource = null;
        foreach (var field in new[]
        {
            need,
            hours,
            capacity,
            tax,
            planetCount
        }

        )
            field.TextChanged += (_, _) => ClearPlan();
        foreach (var box in new[]
        {
            hub,
            cc,
            tier,
            product
        }

        )
            box.SelectionChanged += (_, _) => ClearPlan();
        d.Body(tabs, Bar("产物", product, "目标", need, "小时", hours, tier, "关税 %", tax, "中心等级", cc), Bar("行星数", planetCount, "货舱 m³", capacity, hub, d.Go("预览产线", t => PlanNow(false, t), true), d.Go("核算行情", t => PlanNow(true, t)), d.Do("复制进口", () => d.Copy(planText)), d.Go("读取殖民地", Load), d.Do("旋转设施", () =>
        {
            angle += Math.PI / 6;
            Projection();
        })), summary);
        colonies.MouseDoubleClick += (_, _) => d.Run(_ =>
        {
            if (colonies.SelectedItem is not Colony x)
                return Task.CompletedTask;
            layout = details[x.PlanetId];
            Projection();
            colonyTab.SelectedIndex = 1;
            fact.Text = $"{db.Systems.GetValueOrDefault(x.SolarSystemId)?.Name} · {x.PlanetType} · {x.NumPins} 设施 · 游戏快照 {Utc(x.LastUpdate)} UTC";
            routes.Show(layout.Routes.Select(f => new { 物品 = db.Name(f.ContentTypeId), 每周期 = f.Quantity, 起点 = f.SourcePinId, 终点 = f.DestinationPinId }));
            timeline.Show(Forecast(db, layout, DateTimeOffset.UtcNow).Select(y => new { y.设施, y.物品, y.库存, 六小时 = Math.Max(0, y.库存 + 6 * y.每小时净流量), 一天 = Math.Max(0, y.库存 + 24 * y.每小时净流量), 七天 = Math.Max(0, y.库存 + 168 * y.每小时净流量), y.状态 }));
            d.Say("时间轴为未限制仓容的线性需求预测，实际产出受容量、到期和原料限制。");
            return Task.CompletedTask;
        });
        d.Run(t => PlanNow(false, t));
        return d;
    }
}
