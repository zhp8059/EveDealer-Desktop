namespace Dealer.TQ;
public sealed partial class Planetary
{
    public record Scenario(int Product, long Daily, int Sites, decimal? Income, decimal? Outlay, decimal? Freight, decimal? Profit, Plan Recipe)
    {
        public decimal? PerSite => Sites == 0 ? null : Profit / Sites;
    }

    public static Scenario Model(Catalog db, int id, int sites, decimal tax, Dictionary<int, decimal?> price, int plants = 1)
    {
        if (sites is < 1 or > 6 || plants < 1 || plants > 100)
            throw new ArgumentException("请检查行星及工厂数");
        var r = db.PI[id];
        long n = r.Amount * (86400 / r.Seconds) * sites * plants;
        var plan = Calculate(db, id, n, 24, 3, tax);
        decimal? cost = Processing.Sum(plan.Inputs, price);
        decimal? income = price.GetValueOrDefault(id) * plan.Output;
        decimal? haul = Economy.Volume(db, plan.Inputs) + db.Size(id) * plan.Output;
        return new(id, plan.Output, sites, income, cost, haul, income - cost - plan.Imports - plan.Exports, plan);
    }

    public static Planet[] Around(Catalog db, int start, int hops)
    {
        if (hops < 0 || hops > 6 || !db.Systems.ContainsKey(start))
            throw new ArgumentException("未知范围");
        var found = new HashSet<int>
        {
            start
        };
        int[] border = [start];
        for (int i = 0; i < hops; i++)
            border = border.SelectMany(x => db.Gates.GetValueOrDefault(x) ?? []).Where(found.Add).ToArray();
        return found.SelectMany(x => db.Planets.GetValueOrDefault(x) ?? []).Where(x => db.Items.ContainsKey(x.Type)).ToArray();
    }

    public static bool Supports(Catalog db, Planet p, int id)
    {
        var name = db.Items[p.Type].En.Replace("Planet (", "").TrimEnd(')');
        return db.PI[id].Machines.Any(k => db.Items[k].En.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase));
    }

    public record Change(Planet Site, string Name, int Product, int Interval, int Plants, bool Replace, long Daily)
    {
        public bool Include { get; set; } = true;
        public bool Done { get; set; }
        public string Action => Replace ? "转产" : "新建";
    }

    static string PlanetName(Catalog db, Planet p)
    {
        string[] numerals = ["", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X", "XI", "XII", "XIII", "XIV", "XV", "XVI", "XVII", "XVIII", "XIX", "XX"];
        return db.Systems[p.System].Name + " " + (p.Index < numerals.Length ? numerals[p.Index] : p.Index.ToString());
    }

    public override Desk Create(Context c)
    {
        var db = c.Db;
        var d = new Desk(c, this, "先选择开发范围和产品，再生成编排。只读宁静数据，采用编排只会记录本地待办。");
        d.Tool("多级生产 / 设施投影", () => Advanced(c));
        var sys = Field("吉他", 107);
        int jumps = 0, tier = 0, priority = 0;
        var slots = Field("5", 42);
        var tax = Field("10", 51);
        var plants = Field("1", 46);
        var level = Pick(new[] { "0", "1", "2", "3", "4", "5" }, 59, 4);
        var market = Pick(Hub.All, 137, c.HomeIndex);
        var blank = Check("只用空槽位", true);
        var hold = Field("10000", 77);
        var warning = Field("24", 55);
        var workspace = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var top = Bar();
        var actions = Bar();
        var allPlans = c.List<Change>("pi-projects");
        var locked = c.Watch("pi-locks");
        var colonies = Table();
        var events = Table();
        var shipments = Table();
        var ranking = Sheet();
        var cards = Col();
        var planList = Sheet();
        var current = Col();
        var flow = Chart(218);
        var explanation = Col();
        var counter = Small("");
        Colony[] known = [];
        Dictionary<long, Layout> layouts = [];
        var prices = new Dictionary<int, decimal?>();
        Planet[] area = [];
        int id = 9838;
        Change[] draft = [];
        var siteList = Sheet();
        var details = Col();
        var execute = Sheet();
        var stats = Col();
        var comparison = Col();
        var full = Check("全部可用槽位");
        var mode = 1;
        bool computing = false;
        var trends = new Dictionary<int, Day[]>();
        decimal largestProfit = 1;
        FrameworkElement Spark(Scenario r)
        {
            if (!trends.TryGetValue(r.Product, out var values))
                return Link("读取趋势", () => d.Run(t => FetchTrend([r.Product], t)));
            if (values.Length < 2)
                return Small("成交日不足");
            var first = values[0];
            var last = values[^1];
            var ink = last.Average >= first.Average ? Green : Red;
            var pl = Chart(24);
            pl.Width = 98;
            pl.ToolTip = $"{market.Text} 所在星域   {first.Date:MM-dd} 至 {last.Date:MM-dd}\n{values.Length} 个成交日   {Money(first.Average)} → {Money(last.Average)}";
            var min = values.Min(x => x.Average);
            var span = values.Max(x => x.Average) - min;
            double X(Day x) => 3 + 92d * (x.Date.DayNumber - first.Date.DayNumber) / Math.Max(1, last.Date.DayNumber - first.Date.DayNumber);
            double Y(Day x) => span <= 0 ? 12 : 21 - 18 * (double)((x.Average - min) / span);
            for (int i = 1; i < values.Length; i++)
                Line(pl, X(values[i - 1]), Y(values[i - 1]), X(values[i]), Y(values[i]), ink, 1.6);
            return pl;
        }

        async Task FetchTrend(IEnumerable<int> ids, CancellationToken t)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var keys = ids.Where(k => !trends.ContainsKey(k)).ToArray();
            try
            {
                foreach (int k in keys)
                {
                    try
                    {
                        trends[k] = (await c.History(k, ((Hub)market.SelectedItem).Region, t)).Where(x => x.Date >= today.AddDays(-30) && x.Date < today && x.Volume > 0).ToArray();
                    }
                    catch (System.Net.Http.HttpRequestException ex)when ((int? )ex.StatusCode == 404)
                    {
                        trends[k] = [];
                    }
                }
            }
            finally
            {
                var rows = ranking.Items.OfType<Scenario>().ToArray();
                computing = true;
                ranking.ItemsSource = null;
                ranking.Show(rows);
                ranking.SelectedItem = rows.FirstOrDefault(x => x.Product == id);
                computing = false;
                if (keys.Length > 0 && rows.FirstOrDefault(x => x.Product == keys[0])is Scenario row)
                    ranking.ScrollIntoView(row, ranking.Columns.Last());
            }
        }

        var sourceNote = Small("尚未读取行情。静态配方可离线编排。");
        var cutoff = Small("尚未同步");
        HashSet<long> Occupied() => known.Select(x => x.PlanetId).Concat(c.List<Run>("pi-joint").Where(x=>x.角色==c.User?.Id).Select(x=>(long)x.行星)).Concat(allPlans.Select(x => (long)x.Site.Id)).ToHashSet();
        IEnumerable<Planet> Free(int product)
        {
            var occupied = Occupied();
            int limit = (int)CountOf(slots, 1, 6);
            var homeSystem = db.SystemOf(sys.Text)?.Id;
            var options = area.Where(p => !locked.Contains(p.Id) && !c.List<Run>("pi-joint").Any(x=>x.行星==p.Id) && Supports(db, p, product)).OrderBy(p => p.System == homeSystem ? 0 : 1).ThenBy(p => p.Index).ToArray();
            var reuse = blank.IsChecked == true ? Enumerable.Empty<Planet>() : options.Where(p => occupied.Contains(p.Id));
            return reuse.Concat(options.Where(p => !occupied.Contains(p.Id)).Take(Math.Max(0, limit - occupied.Count))).Take(limit);
        }

        int Available(int product) => Free(product).Count();
        Scenario ForecastFor(int product, int count = 1) => Model(db, product, count, Percent(tax), prices, (int)CountOf(plants, 1, 100));
        var investment=Field("0",108);
        var taxes=c.List<SiteTax>("pi-tax");
        decimal Rate(int key)=>taxes.FirstOrDefault(x=>x.Id==key)?.Rate??Percent(tax);
        var lockedOwners=c.Watch("pi-owners");
        var joint=c.List<Run>("pi-joint");
        void Team()
        {
            var roles=Sheet();var proposed=Table();var saved=Table();saved.Show(joint);
            var loaded=new List<Duty>();var available=new List<Run>();
            var occupied=new HashSet<long>();
            roles.Toggle<Duty>("锁定",x=>lockedOwners.Contains(x.角色),(x,v)=>{if(v)lockedOwners.Add(x.角色);else lockedOwners.Remove(x.角色);available.Clear();proposed.ItemsSource=null;});
            foreach(var label in new[]{"角色","上限","已用","中心等级","空位"})roles.TextCol(label,label,125);
            var days=Field("2",58);
            var note=Small("以当前产物、中心等级和范围安排空槽。锁定角色保留原状。");
            d.Drawer("联合编排 · "+db.Name(id),Stack(Split(roles,Tabs(("待采用",proposed),("已预留",saved)),.45,true),
                Bar(d.Go("读取绑定角色",async t=>{
                    if(c.Members.Length==0)throw new ArgumentException("需要已绑定的角色");
                    loaded.Clear();available.Clear();occupied.Clear();roles.ItemsSource=proposed.ItemsSource=null;
                    var pending=new List<Duty>();
                    foreach(var pilot in c.Members)
                    {
                        var user=new Context(db,c.Api,pilot);
                        var colonies=await Reports.Self<Colony[]>(user,"planets","esi-planets.manage_planets.v1",t);
                        if(colonies.Any(x=>x.OwnerId!=pilot.Id))throw new ArgumentException("殖民地角色不符");
                        var levels=await Training.Levels(user,t);
                        var max=1+levels.GetValueOrDefault(2495);
                        var used=colonies.Select(x=>x.PlanetId).Concat(joint.Where(x=>x.角色==pilot.Id).Select(x=>(long)x.行星)).ToHashSet();
                        if(c.User?.Id==pilot.Id)used.UnionWith(allPlans.Select(x=>(long)x.Site.Id));
                        occupied.UnionWith(used);
                        pending.Add(new(pilot.Id,max,used.Count,levels.GetValueOrDefault(2505),Math.Max(0,max-used.Count)));
                    }
                    loaded.AddRange(pending);roles.Show(loaded);
                }),"维护天数",days,d.Do("分配空槽",()=>{
                    var interval=(int)CountOf(days,1,14);
                    var pool=new Queue<Planet>(Around(db,(db.SystemOf(sys.Text)??throw new ArgumentException("请核对星系")).Id,jumps).Where(p=>Supports(db,p,id)&&!locked.Contains(p.Id)&&!occupied.Contains(p.Id)));
                    var step=ForecastFor(id).Recipe.Steps.Single();
                    available.Clear();
                    foreach(var x in loaded.Where(x=>!lockedOwners.Contains(x.角色)&&x.中心等级>=level.SelectedIndex))
                        for(int i=0;i<x.空位&&pool.Count>0 && step.CPU+3600<=Cpus[level.SelectedIndex] && step.电网+700<=Grids[level.SelectedIndex];i++)
                        {var p=pool.Dequeue();available.Add(new(x.角色,p.Id,PlanetName(db,p),id,interval));}
                    proposed.Show(available);
                    note.Text=$"拟分配 {available.Count} 颗 · 已排除技能不足、角色锁定与已预留位置";
                }),d.Do("采用分配",()=>{joint.AddRange(available);available.Clear();loaded.Clear();roles.ItemsSource=proposed.ItemsSource=null;saved.Show(joint);}),
                d.Do("释放所选预留",()=>{if(saved.SelectedItem is Run x)joint.Remove(x);saved.Show(joint);})),note),960);
        }
        d.Commands.Children.Add(d.Do("联合编排",Team));
        d.Commands.Children.Add(d.Do("编辑布局",()=>Editor(d,c,layouts)));
        d.Commands.Children.Add(d.Do("维护核对",()=>{
            if(known.Length==0)throw new ArgumentException("请先同步殖民地");
            var traffic=Table();var limit=Field("0",62);
            var limits=c.List<BandLimit>("pi-band-limit");
            var custom=Field("0",64);var moves=Table();var loads=Table();var pickup=Table();var tripFee=Field("0",75);
            var period=Pick(Enumerable.Range(1,30).Select(i=>i+" 天").ToArray(),86);
            var lead=Field("2",54);var net=Table();var agenda=Table();var comparison=Table();Restock[] remaining=[];
            var list=Table();var tabs=Tabs(("维护与收支",list),("逐段管线",traffic),("同星系调拨",moves),("合并装运",loads),("同源分送",pickup),("调拨后补货",net),("维护日程",agenda),("周期优选",comparison));
            var fees=Field("0",65);var freight=Field("0",75);
            var quotes=prices;
            void Show(){
                var time=DateTimeOffset.UtcNow;
                var bands=known.ToDictionary(x=>x.PlanetId,x=>Traffic(db,x.PlanetId,layouts[x.PlanetId],Num(limit),limits).ToArray());
                traffic.Show(bands.Values.SelectMany(x=>x).OrderByDescending(x=>x.负载百分比));
                int interval=1+Math.Max(0,period.SelectedIndex);
                int notice=(int)CountOf(lead,0,168);
                var reviews=known.SelectMany(x=>new[]{1,2,7,interval}.Distinct().Select(days=>Review(db,x,layouts[x.PlanetId],days,Num(hold,1),Rate((int)x.PlanetId),Percent(fees),Num(freight),quotes,time,bands[x.PlanetId]))).Select(x=>ChargeTrips(x,Num(tripFee)) with {提前提醒UTC=Alert(x,time,notice)}).ToList();
                agenda.Show(reviews.Where(x=>x.维护天数==interval).OrderBy(x=>x.建议维护UTC??DateTime.MaxValue)
                    .Select(x=>new{x.行星,状态=Urgency(x,time.UtcDateTime),最早事件=FirstEvent(x),x.建议,x.提前提醒UTC,x.建议维护UTC,x.到期采集器,x.最早断料小时,x.最早满仓小时}));
                comparison.Show(reviews.GroupBy(x=>x.行星).Select(g=>{
                    var best=Preferred(g);
                    var current=g.Single(x=>x.维护天数==interval);
                    return new{行星=g.Key,优选天数=best?.维护天数,优选日净值=best?.每日净值,所选天数=interval,所选日净值=current.每日净值,
                        每日差额=best?.每日净值-current.每日净值,说明=best==null?"无可比方案，请核对周期、价格与管线":"按可维持周期日净值排序"};
                }));
                list.Show(reviews.OrderBy(x=>x.建议维护UTC??DateTime.MaxValue).ThenBy(x=>x.行星));

                var ok=reviews.Where(x=>x.维护天数==interval && x.风险管线+x.未接发射台设施+x.缺料路由+x.产出无去向==0).Select(x=>x.行星).ToHashSet();
                var pending=known.Where(x=>ok.Contains(x.PlanetId)).SelectMany(x=>StockPlan(db,x,layouts[x.PlanetId],interval*24,Num(hold,1),time).Select(row=>(x,row))).ToArray();
                var trips=Transfers(db,pending).ToArray();
                remaining=Remaining(pending.Select(x=>x.row),trips);
                net.Show(remaining.Select(x=>new{x.行星,x.物品,x.调拨前,x.调入,x.仍需采购,采购参考=x.仍需采购==0?0:x.仍需采购*quotes.GetValueOrDefault(x.类型),补货运费=CargoCost(db,x,Num(freight))}));
                moves.Show(trips);loads.Show(Loads(trips,Num(hold,1)));pickup.Show(Pickups(trips,Num(hold,1)));
            }
            Show();
            period.SelectionChanged+=(_,_)=>{remaining=[];list.ItemsSource=pickup.ItemsSource=agenda.ItemsSource=comparison.ItemsSource=net.ItemsSource=moves.ItemsSource=loads.ItemsSource=null;};
            d.Drawer("维护核对 · 1 / 2 / 7 天与自选周期",Stack(tabs,Bar("提前小时",lead,"参考上限 m³/h",limit,"成交税费 %",fees,"运费/m³",freight,"每趟另付",tripFee,d.Do("重新比较",Show),d.Go("带入官方均价",async t=>{quotes=(await c.Prices(t)).ToDictionary(k=>k.Key,k=>k.Value.AveragePrice);Show();})),Bar("单段 m³/h",custom,d.Do("设置所选管线",()=>{
                if(traffic.SelectedItem is not Band b || b.级别<0)throw new ArgumentException("请选择实际管线");
                var value=Num(custom,0);var a=Math.Min(b.起点,b.终点);var z=Math.Max(b.起点,b.终点);
                limits.RemoveAll(x=>x.Planet==b.行星 && x.A==a && x.B==z);
                if(value>0)limits.Add(new(b.行星,a,z,value));Show();
            }),"调拨周期",period,d.Do("刷新调拨",Show),d.Do("复制调拨单",()=>d.Copy(Reports.SerializeRows(moves.Items))),d.Do("复制装运单",()=>d.Copy(Reports.SerializeRows(loads.Items)))),
            Bar(d.Do("复制调拨后采购",()=>d.Copy(Manifest.Text(db,remaining.Where(x=>x.仍需采购>0).GroupBy(x=>x.类型).ToDictionary(g=>g.Key,g=>g.Sum(x=>x.仍需采购))))),d.Do("复制维护日程",()=>d.Copy(Reports.SerializeRows(agenda.Items))),d.Do("复制同源分送",()=>d.Copy(Reports.SerializeRows(pickup.Items))),Small("同角色同星系按源行星合并，趟数下限只按体积。每趟另付按各星补货与取货独立计费。"))),1120);
        }));
        d.Commands.Children.Add(d.Do("物流合单",()=>{
            var grid=Table();var cargo=Num(hold,1);
            var batch=known.GroupBy(x=>x.OwnerId).SelectMany(owner=>owner.SelectMany(x=>StockPlan(db,x,layouts[x.PlanetId],24,cargo,DateTimeOffset.UtcNow)).GroupBy(x=>(角色:owner.Key,x.星系,x.物品)));
            grid.Show(batch.Select(g=>new{g.Key.角色,g.Key.星系,g.Key.物品,可调拨=Math.Min(g.Sum(x=>x.可调出),g.Sum(x=>x.待补充)),净补充=Math.Max(0,g.Sum(x=>x.待补充-x.可调出)),净调出=Math.Max(0,g.Sum(x=>x.可调出-x.待补充)),未合单补货趟数=g.Sum(x=>x.补货趟数)}));
            d.Drawer("同星系调拨 · 24 小时",Stack(grid,Small("按现货余量抵扣其他行星缺口。需自行核验发射台和仓容。")),840);
        }));
        d.Commands.Children.Add(d.Do("税率与回本",()=>{
            var planets=Pick(Free(id).Concat(draft.Select(x=>x.Site)).DistinctBy(x=>x.Id).Select(p=>new KeyValuePair<int,string>(p.Id,PlanetName(db,p))).ToArray(),178);
            planets.DisplayMemberPath="Value";
            var percent=Field(tax.Text,77);
            var amounts=Table();
            void Recalc()
            {
                amounts.Show(planets.Items.OfType<KeyValuePair<int,string>>().Select(p=>{var model=Model(db,id,1,Rate(p.Key),prices,(int)CountOf(plants,1,100));return new{行星=p.Value,关税=Rate(p.Key)*100,日收益=model.Profit,回本天数=Liquidity(model,[],Num(investment)).Payback};}));
            }
            Recalc();
            d.Drawer("逐星税率 · "+db.Name(id),Stack(amounts,Bar(planets,"税率 %",percent,"单星改造费",investment,d.Do("应用到此星",()=>{
                if(planets.SelectedItem is not KeyValuePair<int,string> p)throw new ArgumentException("请先更新规划范围");
                var value=Percent(percent);taxes.RemoveAll(x=>x.Id==p.Key);taxes.Add(new(p.Key,value));Recalc();Stats();ranking.Items.Refresh();
            })),Small("逐星税用于编排合计。选品表以统一税率预览，读取趋势后显示成交占比。")),820);
        }));
        void DrawChain()
        {
            flow.Children.Clear();
            var tree = Calculate(db, id, db.PI[id].Amount, 24, 0, 0);
            var levels = tree.Steps.ToDictionary(x => x.ID, x => x.等级);
            foreach (var key in tree.Inputs.Keys)
                levels[key] = 0;
            int last = levels.Values.Max();
            var width = Math.Max(835, flow.ActualWidth);
            flow.Height = Math.Max(158, levels.GroupBy(x => x.Value).Max(g => g.Count() + 1) * 37);
            var pos = new Dictionary<int, Point>();
            foreach (var group in levels.GroupBy(x => x.Value))
            {
                int j = 0;
                foreach (var item in group)
                    pos[item.Key] = new(12 + (width - 158) * group.Key / last, (++j) * flow.Height / (group.Count() + 1));
            }

            foreach (var s in tree.Steps)
                foreach (int k in db.PI[s.ID].Inputs.Keys)
                {
                    var start = pos[k];
                    var end = pos[s.ID];
                    Line(flow, start.X + 139, start.Y, end.X, end.Y, "#92B6D7", 1.4);
                }

            foreach (var(k, p)in pos)
            {
                var node = Card(TypeCell(db, k), 1, k == id ? "#E2EFFF" : "#FFFFFF");
                node.Width = 138;
                node.Height = 34;
                Canvas.SetLeft(node, p.X);
                Canvas.SetTop(node, p.Y - 19);
                flow.Children.Add(node);
            }
        }

        flow.SizeChanged += (_, _) => DrawChain();
        void DetailProduct()
        {
            var est = ForecastFor(id, full.IsChecked == true ? Math.Max(1, Available(id)) : 1);
            explanation.Children.Clear();
            explanation.Children.Add(Bar(TypeImage(id, 31), H(db.Name(id)), "日生产量", H($"{est.Daily:N0}"), "适配行星", H(Available(id).ToString()), "日收益", H(Compact(est.Profit))));
            explanation.Children.Add(Small("下图展开全部配方。收益按进口末级所需材料、成品出口估算，不含交易费、额外搬运与采集收益。"));
            DrawChain();
        }

        ranking.Cell<Scenario>("产物", -1, r => TypeCell(db, r.Product, db.Name(r.Product) + "  P" + Tier(db, r.Product)));
        ranking.Cell<Scenario>("原料与适用行星", 224, r =>
        {
            var row = Bar();
            foreach (var k in db.PI[r.Product].Inputs.Keys)
            {
                var icon = TypeImage(k);
                icon.ToolTip = db.Name(k);
                row.Children.Add(icon);
            }

            row.Children.Add(Small($"{Available(r.Product)} 颗可用"));
            return row;
        });
        ranking.Cell<Scenario>("生产方式", 127, r => Small("进口原料 · 加工"));
        ranking.Cell<Scenario>("日收益", 188, r => Split(Meter(r.Profit == null ? null : Math.Abs(r.Profit.Value), largestProfit, r.Profit < 0 ? Red : Blue), Label(Compact(r.Profit), 13, r.Profit < 0 ? Red : Green, true), .46), "Profit");
        ranking.Cell<Scenario>("单星日收益", 115, r => Small(Compact(r.PerSite)), "PerSite");
        ranking.TextCol("日运量 m³", "Freight", 107, "#,##0.##");
        ranking.TextCol("日产量", "Daily", 88);
        ranking.Cell<Scenario>("占星域日均量",145,r=>{
            if(!trends.TryGetValue(r.Product,out var data))return Small("请读取趋势");
            var value=Liquidity(r,data,0).Share;
            return Small(value==null?"未知":$"{value:0.##}% · "+(value>20?"高占比":value>5?"中占比":"低占比"));
        });
        ranking.Cell<Scenario>("回本天数",100,r=>Small(decimal.TryParse(investment.Text,out var cost)&&cost>0?Compact(Liquidity(r,[],cost*r.Sites).Payback):"未填投入"));
        ranking.Cell<Scenario>("30 天均价走势", 128, Spark);
        ranking.SelectionChanged += (_, _) =>
        {
            if (!computing && ranking.SelectedItem is Scenario x)
                d.Run(_ =>
                {
                    id = x.Product;
                    DetailProduct();
                    return Task.CompletedTask;
                });
        };
        void Rank()
        {
            var s = db.SystemOf(sys.Text) ?? throw new ArgumentException("找不到基准星系");
            area = Around(db, s.Id, jumps);
            var options = db.PI.Keys.Where(k => tier == 0 || Tier(db, k) == tier).Select(k => ForecastFor(k, full.IsChecked == true ? Math.Max(1, Available(k)) : 1));
            var rows = (priority == 1 ? options.OrderBy(x => x.Freight) : priority == 2 ? options.OrderByDescending(x => x.PerSite) : options.OrderByDescending(x => x.Profit)).ToArray();
            if (rows.All(x => x.Product != id))
                id = rows[0].Product;
            largestProfit = rows.Select(x => Math.Abs(x.Profit ?? 0)).DefaultIfEmpty().Max();
            computing = true;
            ranking.Show(rows);
            ranking.SelectedItem = rows.First(x => x.Product == id);
            computing = false;
            counter.Text = $"{area.Length} 颗行星  ·  {Occupied().Count} 个已用或预留槽  ·  {rows.Length} 种产物";
            DetailProduct();
        }

        var select = Stack(Split(Card(ranking), Card(Scroll(Col(explanation, flow))), .54, true), Card(Bar(H("开发条件"), "基准星系", sys, Chips(["本星系", "3 跳内", "6 跳内"], n =>
        {
            jumps = n*3;
            d.Run(_ =>
            {
                Rank();
                return Task.CompletedTask;
            });
        }), "槽位", slots, "每星工厂", plants, "关税 %", tax, "中心等级", level, d.Do("更新范围", Rank))), Card(Col(Bar(H("产物收益排行"), Chips(["全部", "P1", "P2", "P3", "P4"], n =>
        {
            tier = n;
            d.Run(_ =>
            {
                Rank();
                return Task.CompletedTask;
            });
        }), Chips(["收益优先", "低频维护", "单星效率"], n =>
        {
            priority = n;
            d.Run(_ =>
            {
                Rank();
                return Task.CompletedTask;
            });
        }), full, counter), Bar(market, d.Go("全服参考价", async t =>
        {
            prices = (await c.Prices(t)).ToDictionary(k => k.Key, k => k.Value.AveragePrice);
            sourceNote.Text = "宁静 ESI 参考均价 · " + Utc(DateTimeOffset.UtcNow);
            Rank();
        }), d.Go("选中品交易站价", async t =>
        {
            var demand = db.PI[id].Inputs.Keys;
            var books = await c.Books(demand.Append(id), (Hub)market.SelectedItem, t);
            prices = demand.ToDictionary(k => k, k => books[k].Sell);
            prices[id] = books[id].Buy;
            sourceNote.Text = market.Text + " · 卖一采购 / 买一出售 · 仅所选品及其原料";
            Rank();
        }), d.Go("前 8 项趋势", t => FetchTrend(ranking.Items.OfType<Scenario>().Take(8).Select(r => r.Product), t)), sourceNote))));
        full.Click += (_, _) => d.Run(_ =>
        {
            Rank();
            return Task.CompletedTask;
        });
        market.SelectionChanged += (_, _) =>
        {
            prices.Clear();
            trends.Clear();
            sourceNote.Text = "已切换市场，请重新取价";
            d.Run(_ =>
            {
                Rank();
                return Task.CompletedTask;
            });
        };
        void Stats()
        {
            int count = draft.Count(x => x.Include);
            Scenario? est = count > 0 ? ForecastFor(id, count) : null;
            if(est!=null)est=est with {Profit=Manifest.Total(draft.Where(x=>x.Include).Select(x=>Model(db,x.Product,1,Rate(x.Site.Id),prices,x.Plants).Profit))};
            int interval = new[]
            {
                1,
                2,
                7
            }[mode];
            stats.Children.Clear();
            stats.Children.Add(Strip(Metric("日收益", Big(Compact(est?.Profit)), "税后估算 · ISK"), Metric("维护", Big($"每 {interval} 天"), $"每周约 {Math.Ceiling(7m / interval)} 次"), Metric("运输 / 次", Big(Compact(est?.Freight * interval)), "m³"), Metric("变动行星", Big($"{count} / {draft.Length}"), "锁定 " + locked.Count + " 颗"), Metric("起步投入", Big(Compact((est?.Outlay + est?.Recipe.Imports) * interval)), "首批物料及进口税")));
            comparison.Children.Clear();
            comparison.Children.Add(Strip(Metric("日收益", Big(Compact(est?.Profit)), "ISK"), Metric("每周上线", Big(count == 0 ? "0" : Math.Ceiling(7m / interval).ToString()), "次"), Metric("每周运量", Big(Compact(est?.Freight * 7)), "m³"), Metric("执行改动", Big(count.ToString()), "颗行星")));
        }

        void Inspect(Change x)
        {
            details.Children.Clear();
            details.Children.Add(H(x.Name + " · " + db.Name(x.Site.Type)));
            var unit = ForecastFor(x.Product);
            var step = unit.Recipe.Steps.Single();
            int lv = level.SelectedIndex;
            details.Children.Add(Label($"{db.Name(x.Product)} · {x.Daily} 件 / 日"));
            details.Children.Add(Label($"CPU    {step.CPU + 3600} / {Cpus[lv]}"));
            details.Children.Add(Meter(step.CPU + 3600, Cpus[lv]));
            details.Children.Add(Label($"电网   {step.电网 + 700} / {Grids[lv]}"));
            details.Children.Add(Meter(step.电网 + 700, Grids[lv]));
            details.Children.Add(H("每次补料"));
            details.Children.Add(Label(Manifest.Text(db, unit.Recipe.Inputs.Select(k => new KeyValuePair<int, long>(k.Key, k.Value * x.Interval)))));
            details.Children.Add(d.Do("锁定此星并重排", () =>
            {
                locked.Add(x.Site.Id);
                Arrange();
            }));
        }

        void Arrange()
        {
            int every = new[]
            {
                1,
                2,
                7
            }[mode];
            int count = Available(id);
            var plan = ForecastFor(id);
            int lv = level.SelectedIndex;
            var step = plan.Recipe.Steps.Single();
            bool ok = step.CPU + 3600 <= Cpus[lv] && step.电网 + 700 <= Grids[lv];
            var candidates = Free(id);
            var occupied = Occupied();
            draft = ok ? candidates.Take(count).Select(p => new Change(p, PlanetName(db, p), id, every, (int)CountOf(plants), occupied.Contains(p.Id), plan.Daily)).ToArray() : [];
            details.Children.Clear();
            siteList.Show(draft);
            siteList.SelectedIndex = draft.Length == 0 ? -1 : 0;
            Stats();
            d.Say(!ok ? "CPU 或电网不足，请调整中心等级和每星工厂。" : draft.Length == 0 ? "没有合适的行星或槽位。请放宽范围或检查锁定。" : "按 SDE 工厂类型匹配行星，未计管线与采集器。维护频率决定备货周期，需在游戏核实实际仓容和资源。");
        }

        siteList.Cell<Change>("角色殖民地分配", -1, x => TypeCell(db, x.Site.Type, x.Name));
        siteList.Cell<Change>("产品", 154, x => TypeCell(db, id));
        siteList.TextCol("改动", "Action", 85);
        siteList.TextCol("日产", "Daily", 82);
        siteList.Toggle<Change>("采用", x => x.Include, (x, v) =>
        {
            x.Include = v;
            Stats();
        });
        siteList.SelectionChanged += (_, _) =>
        {
            if (siteList.SelectedItem is Change x)
                Inspect(x);
        };
        blank.Click += (_, _) => d.Run(_ =>
        {
            Arrange();
            return Task.CompletedTask;
        });
        var arrange = Stack(Sidebar(Card(siteList), Card(Scroll(details)), 334), Card(Bar(H("现有殖民地"), blank, d.Do("解除全部锁定", () =>
        {
            locked.Clear();
            Arrange();
        }), Small("锁定时保留现状。仅计算能安装对应设施的星球。"))), Card(Chips(["收益优先 · 每天维护", "均衡配置 · 每 2 天收货", "低频维护 · 每 7 天收货"], n =>
        {
            mode = n;
            d.Run(_ =>
            {
                Arrange();
                return Task.CompletedTask;
            });
        }, 1)), stats);
        execute.Toggle<Change>("采用", x => x.Include, (x, v) =>
        {
            x.Include = v;
            Stats();
        });
        execute.Cell<Change>("行星", -1, x => TypeCell(db, x.Site.Type, x.Name));
        execute.TextCol("改动", "Action", 95);
        execute.Cell<Change>("执行内容", 290, x => Small($"建设 {x.Plants} 座工厂，每 {x.Interval} 天补料"));
        execute.TextCol("日产量", "Daily", 90);
        execute.Cell<Change>("方案", 110, x => Link("查看", () =>
        {
            Inspect(x);
            d.Drawer(x.Name, Col(H(db.Name(x.Product)), Label(Manifest.Text(db, ForecastFor(x.Product).Recipe.Inputs)), Small("以上为每日投入。每次备货乘以 " + x.Interval + " 天。")));
        }));
        void CopySteps() => d.Copy(string.Join("\n", draft.Where(x => x.Include).Select(x => $"{x.Name} · {x.Action} · {db.Name(x.Product)} {x.Plants} 座 · 日产 {x.Daily} · 每 {x.Interval} 天补料\n" + Manifest.Text(db, ForecastFor(id).Recipe.Inputs.Select(k => new KeyValuePair<int, long>(k.Key, k.Value * x.Interval))))));
        var action = Stack(Card(execute), comparison, Bar(H("执行清单"), d.Do("复制步骤", CopySteps)));
        planList.Toggle<Change>("完成", x => x.Done, (x, v) =>
        {
            x.Done = v;
            Dashboard();
        });
        planList.TextCol("行星", "Name", -1);
        planList.Cell<Change>("产物", 152, x => TypeCell(db, x.Product));
        planList.TextCol("间隔天", "Interval", 90);
        planList.TextCol("工厂", "Plants", 79);
        planList.TextCol("日产", "Daily", 86);
        planList.Cell<Change>("操作", 82, x => Link("移除", () =>
        {
            allPlans.Remove(x);
            Dashboard();
        }));
        void Dashboard()
        {
            int expiring = layouts.Values.SelectMany(x => x.Pins).Count(p => p.ExpiryTime != null && p.ExpiryTime <= DateTimeOffset.UtcNow.AddHours((int)CountOf(warning, 0, 168)));
            cards.Children.Clear();
            cards.Children.Add(Strip(Metric("殖民地", Big(c.User == null ? "未授权" : layouts.Count == 0 ? "未同步" : known.Length.ToString()), "当前角色"), Metric("待处理", Big(allPlans.Count(x => !x.Done).ToString()), "计划改动"), Metric("采集器到期预警", Big(layouts.Count == 0 ? "—" : expiring.ToString()), "已到期或即将到期"), Metric("每日计划产量", Big(Compact(allPlans.Where(x => !x.Done).Sum(x => (decimal)x.Daily))), "各产品件数合计")));
            planList.Show(allPlans);
        }

        async Task Read(CancellationToken ct)
        {
            var pilot = c.Active;
            const string scope = "esi-planets.manage_planets.v1";
            var data = await Reports.Self<Colony[]>(c, "planets", scope, ct);
            if (data.Any(x => x.OwnerId != pilot.Id))
                throw new InvalidOperationException("殖民地归属异常");
            var snapshots = new Dictionary<long, Layout>();
            foreach (var x in data)
                snapshots[x.PlanetId] = (await c.Api.Read<Layout>($"characters/{pilot.Id}/planets/{x.PlanetId}", ct, pilot, scope)).Data;
            known = data;
            layouts = snapshots;
            colonies.Show(data.Select(x => new { 星系 = db.Systems.GetValueOrDefault(x.SolarSystemId)?.Name, 行星 = x.PlanetId, 类型 = x.PlanetType, 等级 = x.UpgradeLevel, 设施 = x.NumPins, 更新时间 = Utc(x.LastUpdate) }));
            events.Show(data.SelectMany(x => Forecast(db, snapshots[x.PlanetId], DateTimeOffset.UtcNow).Select(y => new { 行星 = x.PlanetId, y.编号, y.设施, y.物品, y.断料小时, y.满仓小时, y.状态 })));
            shipments.Show(data.SelectMany(x => StockPlan(db, x, snapshots[x.PlanetId], 24, Num(hold, 1), DateTimeOffset.UtcNow)));
            cutoff.Text = "读取于 " + Utc(DateTimeOffset.UtcNow) + " UTC";
            Dashboard();
        }

        var home = Stack(Split(Card(Stack(planList, H("计划改动"))), Card(Tabs(("殖民地一览", colonies), ("预警情况", events), ("供应链", shipments))), .42, true), cards);
        WrapPanel homeBar = null!;
        homeBar = Bar(H("总览"), "预警提前小时", warning, "货舱 m³", hold, d.Go("同步殖民地", Read), cutoff, d.Do("规划产线", () => StepView(1), true));
        void StepView(int n)
        {
            top.Children.Clear();
            actions.Children.Clear();
            workspace.Content = null;
            if (n == 0)
            {
                Dashboard();
                top.Children.Add(homeBar);
                workspace.Content = home;
                return;
            }

            top.Children.Add(Bar(d.Do("‹ 退出规划", () => StepView(0)), Label("规划", 13, Blue, true), Label("① 选品评估", 14, n == 1 ? Blue : Muted, true), "──", Label("② 产能编排", 14, n == 2 ? Blue : Muted, true), "──", Label("③ 执行清单", 14, n == 3 ? Blue : Muted, true)));
            if (n > 1)
                actions.Children.Add(d.Do("返回上一步", () => StepView(n - 1)));
            if (n == 1)
            {
                workspace.Content = select;
                Rank();
                actions.Children.Add(d.Do("生成编排方案 →", () =>
                {
                    Rank();
                    StepView(2);
                }, true));
            }
            else if (n == 2)
            {
                workspace.Content = arrange;
                Arrange();
                actions.Children.Add(d.Do("生成执行清单 →", () =>
                {
                    if (!draft.Any(x => x.Include))
                        throw new ArgumentException("没有勾选可用行星");
                    StepView(3);
                }, true));
            }
            else
            {
                workspace.Content = action;
                execute.Show(draft);
                Stats();
                actions.Children.Add(d.Do("采用编排", () =>
                {
                    if (!draft.Any(x => x.Include))
                        throw new ArgumentException("请先勾选需要的改动");
                    foreach (var x in draft.Where(x => x.Include))
                    {
                        allPlans.RemoveAll(p => p.Site.Id == x.Site.Id);
                        allPlans.Add(x);
                    }

                    StepView(0);
                    d.Say("已加入本地计划。没有修改游戏。");
                }, true));
            }
        }

        d.Body(WithFoot(workspace, actions), Card(top, 4));
        StepView(0);
        return d;
    }
}
