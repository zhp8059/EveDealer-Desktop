namespace Dealer.TQ;
public sealed partial class IndustryPlan() : Module("industry_plan", "生产规划", "02 工业")
{
    public record Project(int Id, int Product, string 名称, long 计划量, long 已开工, long 已交付, int ME, int TE, bool 自产, HashSet<int> 外购)
    {
        public Assignment? Assigned { get; init; }
        public long? Claim {get;init;}
        public long 外派中=>Sent==null?0:Sent.Quantity-Sent.Done;
        public long 待开工=>计划量-已开工-已交付-外派中;
        public Movement[]? Movements {get;init;}
        public Ticket[]? Closed {get;init;}
        public Ticket? Sent {get;init;}
        public Guid? ReplyTo {get;init;}
        public bool MissingPrint { get; init; }
        public Dictionary<int,Efficiency> Components {get;init;}=[];
    }
    public record Efficiency(int ME,int TE,Assignment? Assigned=null);
    public static IEnumerable<Assignment> Owners(Project p)=>p.Components.Values.Select(x=>x.Assigned).Append(p.Assigned).OfType<Assignment>();
    public record TaskLine(int 批次, string 产物, int 产物ID, int 蓝图, long 流程, long 产出, int 产线, decimal 开始小时, decimal 结束小时) { public string 工序 {get;init;}="制造"; public long? 角色 {get;init;} public long? 实物 {get;init;} }
    public record Demand(int 批次, int ID, string 材料, long 需求, long 库存抵扣, long 计划产出抵扣, long 自产, long 缺口)
    {
        public int 层级 { get; init; }
        public int 用于 {get;init;}
    }

    public record Result(List<TaskLine> Jobs, List<Demand> Materials, Dictionary<int, long> Buy);
    public static Result Allocate(Catalog db, IEnumerable<Project> projects, Dictionary<int, long> stock, int slots, bool split, FactoryProfile? factory = null, FactoryProfile? reaction=null, Dictionary<int,decimal>? release=null)
    {
        var site = factory ?? FactoryProfile.Default;
        if (slots is < 1 or > 256 || stock.Values.Any(n => n < 0))
            throw new ArgumentException("无效产线或库存");
        var balances = stock.ToDictionary();
        var surplus = new Dictionary<int, long>();
        var surplusReady = new Dictionary<int,decimal>();
        var jobs = new List<TaskLine>();
        var demands = new List<Demand>();
        var available = new decimal[slots];
        var active = new HashSet<int>();
        var assigned=new HashSet<long>();
        var ready=new Dictionary<long,decimal>();
        var reactors=new decimal[reaction?.产线??0];
        var pilots=new Dictionary<long,decimal[]>();
        var batch=projects.ToArray();
        var bindings=batch.SelectMany(Owners).ToArray();
        if(bindings.Any(x=>x.BlueprintId<=0 || x.TimeFactor is <=0 or >1) ||
            bindings.GroupBy(x=>x.BlueprintId).Any(g=>g.Select(x=>x.PilotId).Distinct().Count()>1))
            throw new ArgumentException("请核对蓝图实物、技能与角色指派");
        foreach(var owner in bindings.GroupBy(x=>x.PilotId))
        {
            var free=owner.Min(x=>x.Free);
            if(free is <1 or >256 || owner.Key<=0)throw new ArgumentException("角色空闲产线无效");
            pilots[owner.Key]=new decimal[free];
        }
        foreach (var p in batch)
        {
            if (p.计划量 < 1 || p.已开工 < 0 || p.已交付 < 0 || p.已开工 + p.已交付 + p.外派中 > p.计划量 || p.外派中<0 || p.ME is < 0 or > 10 || p.TE is < 0 or > 20)
                throw new ArgumentException("请检查批次数量与 ME、TE");
            var remaining = p.待开工;
            if (remaining == 0)
                continue;
            if(p.MissingPrint)throw new ArgumentException(p.名称+" 尚待补蓝图，请匹配实物、采用发明方案或确认自备。");
            if (!db.Manufacturing.ContainsKey(p.Product))
                throw new ArgumentException("缺少制造配方 " + p.名称);
            decimal Make(int id, long amount, int depth)
            {
                if (depth > 12 || !active.Add(id))
                    throw new ArgumentException("配方存在循环依赖或层级过深");
                bool reacts=depth>0 && reaction!=null && !db.Manufacturing.ContainsKey(id);
                var facility=reacts?reaction!:site;
                var lanes=reacts?reactors:available;
                var r=reacts?db.Reactions[id]:db.Manufacturing[id];
                var efficiency=depth==0?new Efficiency(p.ME,p.TE):reacts?null:p.Components.GetValueOrDefault(id);
                var owner=depth==0?p.Assigned:efficiency?.Assigned;
                if(owner!=null && depth>0 && owner.Remaining!=-1)throw new ArgumentException("子件锁定仅支持原图");
                if(efficiency is { ME:<0 or >10 } or { TE:<0 or >20 })throw new ArgumentException("子件 ME / TE 超出范围");
                long runs = (amount + r.Amount - 1) / r.Amount;
                if(depth==0 && p.Assigned is {} a && (!assigned.Add(a.BlueprintId) || a.Remaining>=0 && a.Remaining<runs))throw new ArgumentException("蓝图重复或剩余流程不足");
                int count = split && owner==null ? (int)Math.Min(lanes.Length, runs) : 1;
                var parts = Enumerable.Range(0, count).Select(i => runs / count + (i < runs % count ? 1 : 0)).ToArray();
                decimal begin=depth==0?release?.GetValueOrDefault(p.Id)??0:0;
                foreach (var(input, q)in r.Inputs)
                {
                    long n = parts.Sum(k => facility.Need(q, k, efficiency?.ME??0));
                    long used = Math.Min(n, balances.GetValueOrDefault(input));
                    balances[input] = balances.GetValueOrDefault(input) - used;
                    long extra = Math.Min(n - used, surplus.GetValueOrDefault(input));
                    surplus[input] = surplus.GetValueOrDefault(input) - extra;
                    if(extra>0)begin=Math.Max(begin,surplusReady[input]);
                    long left = n - used - extra;
                    long make = p.自产 && !p.外购.Contains(input) && (db.Manufacturing.ContainsKey(input)||reaction!=null&&db.Reactions.ContainsKey(input)) ? left : 0;
                    demands.Add(new(p.Id, input, db.Name(input), n, used, extra, make, left - make) { 层级 = depth,用于=id });
                    if (make > 0)
                        begin=Math.Max(begin,Make(input, make, depth + 1));
                }

                decimal finish=begin;
                foreach (long part in parts)
                {
                    int slot=Array.IndexOf(lanes,lanes.Min());
                    var start=Math.Max(lanes[slot],begin);
                    var personal=owner==null?null:pilots[owner.PilotId];
                    if(personal!=null)start=Math.Max(start,Math.Max(personal.Min(),ready.GetValueOrDefault(owner!.BlueprintId)));
                    var end = start + (decimal)part * r.Seconds * (owner?.TimeFactor??1m) * (1 - (efficiency?.TE??0) / 100m) * (1 - facility.时间减免百分比 / 100) / 3600;
                    lanes[slot]=end;
                    if(personal!=null){personal[Array.IndexOf(personal,personal.Min())]=end;ready[owner!.BlueprintId]=end;}
                    finish=Math.Max(finish,end);
                    jobs.Add(new(p.Id, db.Name(id), id, r.Id, part, part * r.Amount, slot + 1, start, end){工序=reacts?"反应":"制造",角色=owner?.PilotId,实物=owner?.BlueprintId});
                }

                if(depth>0 && runs*r.Amount>amount)
                {
                    surplus[id]=surplus.GetValueOrDefault(id)+runs*r.Amount-amount;
                    surplusReady[id]=Math.Max(surplusReady.GetValueOrDefault(id),finish);
                }
                active.Remove(id);
                return finish;
            }

            Make(p.Product, remaining, 0);
        }

        return new(jobs, demands, demands.Where(x => x.缺口 > 0).GroupBy(x => x.ID).ToDictionary(g => g.Key, g => g.Sum(x => x.缺口)));
    }

    internal Desk Advanced(Context c)
    {
        var d = new Desk(c, this, "顺序决定材料分配。已开工填写仍在生产的数量，与已交付分开。仅试排，未预定蓝图或实际槽位。");
        var db = c.Db;
        var product = Field("裂谷级", 156);
        var target = Field("10", 62);
        var running = Field("0", 63);
        var done = Field("0", 63);
        var me = Field("0", 45);
        var te = Field("0", 45);
        var internalParts = Check("展开自产");
        var locked = Field("", 177);
        var stock = Lines("", 110);
        var station = Pick(Hub.All, 144, c.HomeIndex);
        var lines = Field("1", 47);
        var split = Check("多线拆分");
        var factory = Pick(FactoryProfile.Manufacturing(c).ToArray(), 126);
        var projects = c.List<Project>("production");
        var grid = Table();
        var jobs = Table();
        var needs = Table();
        var actual = Table();
        var buy = Table();
        var diffs = Table();
        var tabs = Tabs(("生产项目", grid), ("库存", Stack(Table(), Label("仅计入下列可用库存，同批清单只抵扣一次。读取机库后替换文本。"), stock)), ("排程", jobs), ("库存分配", needs), ("采购", buy), ("变化", diffs), ("游戏内作业", actual));
        var info = Label("尚未计算", 15, "#1055A4", true);
        Dictionary<int, long>? last = null;
        Dictionary<int, long> prior = [];
        void Reset()
        {
            if (last != null)
                prior = last;
            last = null;
            jobs.ItemsSource = needs.ItemsSource = buy.ItemsSource = diffs.ItemsSource = null;
            info.Text = "请重新试排";
            grid.Show(projects);
        }

        void Change(int action)
        {
            int i = grid.SelectedItem is Project v ? projects.IndexOf(v) : -1;
            if (action != 0 && i < 0)
                throw new ArgumentException("请先选中批次");
            if (action is -1 or 1)
            {
                int j = Math.Clamp(i + action, 0, projects.Count - 1);
                (projects[i], projects[j]) = (projects[j], projects[i]);
                Reset();
                grid.SelectedItem = projects[j];
                return;
            }

            if (action == 3)
            {
                c.List<KeyValuePair<int,Invent>>("industry-decryptors").RemoveAll(x=>x.Key==projects[i].Id);
                projects.RemoveAt(i);
                Reset();
                return;
            }

            var item = Resolve(db, product);
            if (!db.Manufacturing.ContainsKey(item.Id))
                throw new ArgumentException("没有该物品的单一产物制造配方");
            var ids = locked.Text.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries).Select(x => db.Find(x)?.Id ?? throw new ArgumentException("无法识别外购物品 " + x)).ToHashSet();
            var row = new Project(action == 2 ? projects[i].Id : projects.Select(x => x.Id).DefaultIfEmpty().Max() + 1, item.Id, item.Name, CountOf(target), CountOf(running, 0), CountOf(done, 0), (int)CountOf(me, 0, 10), (int)CountOf(te, 0, 20), internalParts.IsChecked == true, ids);
            if (row.已开工 + row.已交付 > row.计划量)
                throw new ArgumentException("已开工和已交付之和超过目标");
            if (action == 2)
            {
                var prev=projects[i];
                if(prev.Sent!=null || prev.Closed is {Length:>0} || prev.Movements is {Length:>0} || prev.ReplyTo!=null)throw new ArgumentException("派工批次请在生产规划内编辑");
                if(prev.Product==row.Product)row=row with {MissingPrint=prev.MissingPrint,Components=prev.Components,Claim=prev.Claim};
                if(row.MissingPrint && row.已开工+row.已交付!=0)throw new ArgumentException("请先处理待补蓝图");
                if(prev.Product==row.Product && prev.ME==row.ME && prev.TE==row.TE)
                    row=row with {Assigned=prev.Assigned};
                else c.List<KeyValuePair<int,Invent>>("industry-decryptors").RemoveAll(x=>x.Key==prev.Id);
                projects[i] = row;
            }
            else
                projects.Add(row);
            Reset();
            tabs.SelectedIndex = 0;
        }

        grid.SelectionChanged += (_, _) =>
        {
            if (grid.SelectedItem is Project x)
            {
                product.Text = x.名称;
                target.Text = x.计划量.ToString();
                running.Text = x.已开工.ToString();
                done.Text = x.已交付.ToString();
                me.Text = x.ME.ToString();
                te.Text = x.TE.ToString();
                internalParts.IsChecked = x.自产;
                locked.Text = string.Join(",", x.外购);
            }
        };
        async Task Recalc(bool market, CancellationToken ct)
        {
            if (projects.Count == 0)
                throw new ArgumentException("请添加批次");
            var m = Manifest.Parse(db, stock.Text);
            if (m.Issues.Count > 0)
                throw new ArgumentException("库存中有未识别行");
            var result = Allocate(db, projects, m.Items, (int)CountOf(lines, 1, 256), split.IsChecked == true, (FactoryProfile)factory.SelectedItem);
            if (last != null)
                prior = last;
            last = result.Buy;
            jobs.Show(result.Jobs);
            needs.Show(result.Materials);
            diffs.Show(prior.Keys.Union(last.Keys).Where(k => prior.GetValueOrDefault(k) != last.GetValueOrDefault(k)).Select(k => new { 材料 = db.Name(k), 上次缺口 = prior.GetValueOrDefault(k), 本次缺口 = last.GetValueOrDefault(k) }));
            var books = market ? await c.Books(last.Keys, (Hub)station.SelectedItem, ct) : new Dictionary<int, Quote>();
            var rows = last.Select(x =>
            {
                var b = books.GetValueOrDefault(x.Key);
                var f = b == null ? null : Quote.Match(b.Asks, x.Value);
                return new
                {
                    物品 = db.Name(x.Key),
                    净缺口 = x.Value,
                    卖一 = b?.Sell * x.Value,
                    逐档 = f?.Complete,
                    整单预算 = f?.Budget
                };
            }).ToArray();
            buy.Show(rows);
            tabs.SelectedIndex = market ? 4 : 3;
            info.Text = $"{result.Jobs.Count} 工单 · 预计 {result.Jobs.Select(x => x.结束小时).DefaultIfEmpty().Max():N2} 小时 · {last.Count} 种待采购 · 整单 {Money(Manifest.Total(rows.Select(x => x.整单预算)))}";
            d.Say("保守串行安排工序，勾选多线时假设有足够蓝图。子件 ME/TE 取 0，工厂减免统一作用于制造工序，未计人物、安装费和运输。缺报价仍保留全部采购量。");
        }

        factory.SelectionChanged += (_, _) =>
        {
            lines.Text = ((FactoryProfile)factory.SelectedItem).产线.ToString();
            Reset();
        };
        stock.TextChanged += (_, _) => Reset();
        lines.TextChanged += (_, _) => Reset();
        split.Click += (_, _) => Reset();
        station.SelectionChanged += (_, _) => Reset();
        d.Body(tabs, Bar("产品", product, "目标", target, "已开工", running, "已交付", done, "ME", me, "TE", te, internalParts), Bar("固定外购", locked, d.Do("加入", () => Change(0), true), d.Do("更新所选", () => Change(2)), d.Do("上移", () => Change(-1)), d.Do("下移", () => Change(1)), d.Do("移出", () => Change(3)), station, d.Go("读取机库", async t =>
        {
            stock.Text = await c.Hangar((Hub)station.SelectedItem, false, t);
            tabs.SelectedIndex = 1;
        })), Bar("制造方案", factory, "可用产线", lines, split, d.Go("重新试排", t => Recalc(false, t), true), d.Go("采购核算", t => Recalc(true, t)), d.Do("复制缺口", () => d.Copy(Manifest.Text(db, last ?? throw new ArgumentException("请重新计算")))), d.Go("核对已开工", async t =>
        {
            actual.Show(await Reports.Self<Job[]>(c, "industry/jobs", "esi-industry.read_character_jobs.v1", t));
            tabs.SelectedIndex = 6;
            d.Say("核对工单后手动更新批次，避免把同一作业重复归属。");
        })), info);
        Reset();
        return d;
    }
}
