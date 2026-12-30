namespace Dealer.TQ;
public sealed class Picker() : Module("industry_picker", "制造选品", "02 工业")
{
    public Action<Candidate[],FactoryProfile,int,Hub>? Adopt {get;init;}
    public record Candidate(int ID, string 产品, long 产量, long 流程, int 活跃日, decimal? 消化天数, decimal? 原料整单, decimal? 即售, decimal? 预计安装费, decimal? 预计差额, string 状态);
    public static (int Active, decimal? Days) Demand(IEnumerable<Day> history, DateOnly today, long count)
    {
        var active = history.Where(x => x.Date >= today.AddDays(-30) && x.Date < today && x.Volume > 0).ToArray();
        var volume = active.Sum(x => (decimal)x.Volume);
        return (active.Length, volume > 0 ? 30m * count / volume : null);
    }

    public static Dictionary<int,long> NetMaterials(IEnumerable<Dictionary<int,long>> components,Dictionary<int,long> stock)=>
        Economy.Merge(components.SelectMany(x=>x)).Where(x=>x.Value>stock.GetValueOrDefault(x.Key)).ToDictionary(x=>x.Key,x=>x.Value-stock.GetValueOrDefault(x.Key));

    public override Desk Create(Context c)
    {
        var d = new Desk(c, this, "每行一项成品与目标量，最多 20 项。活跃天数按星域过去 30 个完整 UTC 日。按 Ctrl 多选后用“合并核算”抵扣共享库存并合并盘口。");
        var text = Lines("裂谷级 10", 85);
        var grid = Table();
        var details = Table(); 
        var pick = Pick(FactoryProfile.Manufacturing(c).ToArray(), 146);
        var me = Field("0", 55);
        var hub = Pick(Hub.All, 145, c.HomeIndex);
        var fee = Field("0", 60);
        var freight=Field("0",65);
        var overrides=new Dictionary<int,(decimal? Unit,decimal Print)>();
        var needs = new Dictionary<int, Dictionary<int, long>>();
        d.Commands.Children.Add(d.Do("合并核算",()=>{
            var items=grid.SelectedItems.OfType<Candidate>().ToArray();
            if(items.Length==0)throw new ArgumentException("请先比较，再选中成品");
            var stock=Lines(c.List<IndustryPlan.Draft>("industry-draft").FirstOrDefault()?.Stock??"",76);
            var table=Table();var total=Small("库存默认带入生产草稿，可在此修改。差额按净采购支出估算，未计现有库存的价值。");
            var mats=items.Select(x=>needs[x.ID]).ToArray();var market=(Hub)hub.SelectedItem;
            var products=items.ToDictionary(x=>x.ID,x=>x.产量);var tax=Percent(fee);var rate=Num(freight);
            var all=Economy.Merge(mats.SelectMany(x=>x));
            d.Drawer($"合并核算 · {items.Length} 种成品",Stack(table,stock,Bar(d.Go("按净量询价",async t=>{
                var net=NetMaterials(mats,stock.Text.Trim()==""?[]:CheckedList(c.Db,stock.Text));
                var quotes=await c.Books(net.Keys.Concat(products.Keys),market,t);
                decimal? Budget(int id)=>net.TryGetValue(id,out var n)?Quote.Match(quotes[id].Asks,n).Budget:0;
                table.Show(all.Select(x=>new{物品=c.Db.Name(x.Key),总量=x.Value,库存抵扣=x.Value-net.GetValueOrDefault(x.Key),净需求=net.GetValueOrDefault(x.Key),整单预算=Budget(x.Key)}));
                var pay=Manifest.Total(all.Keys.Select(Budget));
                var sale=Manifest.Total(items.Select(x=>overrides.GetValueOrDefault(x.ID).Unit*x.产量??Quote.Match(quotes[x.ID].Bids,x.产量).Complete));
                var ship=rate==0?0:rate*((net.Count==0?0:Economy.Volume(c.Db,net))+Economy.Volume(c.Db,products));
                var delta=sale*(1-tax)-pay-Manifest.Total(items.Select(x=>x.预计安装费))-ship-items.Sum(x=>overrides.GetValueOrDefault(x.ID).Print);
                total.Text=$"整单 {Money(pay)} · 即售 {Money(sale)} · 现金差额 {Money(delta)}（库存成本未计，沿用比较时安装费和手动改价）";
            },true),d.Do("复制净需求",()=>d.Copy(Manifest.Text(c.Db,NetMaterials(mats,stock.Text.Trim()==""?[]:CheckedList(c.Db,stock.Text)))))),total),870);
            stock.TextChanged+=(_,_)=>{table.ItemsSource=null;total.Text="库存变更，请重新询价";};
        }));
        if(Adopt!=null)d.Commands.Children.Add(d.Do("选中加入规划",()=>{
            var selected=grid.SelectedItems.OfType<Candidate>().ToArray();
            if(selected.Length==0)throw new ArgumentException("请先比较并选中一种或多种成品");
            Adopt(selected,(FactoryProfile)pick.SelectedItem,(int)CountOf(me,0,10),(Hub)hub.SelectedItem);
        },true));
        d.Commands.Children.Add(d.Do("蓝图合同",()=>{
            var row=grid.SelectedItem as Candidate??throw new ArgumentException("请选择产品");
            Contracts.Index(d,c,((Hub)hub.SelectedItem).Region,c.Db.Manufacturing[row.ID].Id);
        }));
        d.Commands.Children.Add(d.Do("改价与蓝图",()=>{
            var row=grid.SelectedItem as Candidate??throw new ArgumentException("请选择产品");
            var unit=Field("",112);var print=Field("0",115);
            d.Drawer(row.产品+" · 情景改价",Col(Bar("产品单价",unit,"整批蓝图费",print),Small("单价留空取逐档买单。手工价格仅用于本次比较。"),
                d.Do("采用参数",()=>{overrides[row.ID]=(unit.Text.Trim()==""?null:Num(unit),Num(print));d.CloseSheet();Reset();d.Say("请点比较，按新参数重新取价。");})),600,true);
        }));
        void Reset()
        {
            grid.ItemsSource = details.ItemsSource = null;
            needs.Clear();
        }

        grid.SelectionChanged += (_, _) =>
        {
            if (grid.SelectedItem is Candidate row)
                details.Show(needs[row.ID].Select(x => new { 物品 = c.Db.Name(x.Key), 数量 = x.Value }));
        };
        async Task Compute(CancellationToken t)
        {
            Reset();
            var m = Manifest.Parse(c.Db, text.Text);
            int level = (int)CountOf(me, 0, 10);
            var tax = Percent(fee);
            var h = (Hub)hub.SelectedItem;
            var site = (FactoryProfile)pick.SelectedItem;
            if (m.Issues.Count > 0 || m.Items.Count is 0 or > 20)
                throw new ArgumentException("检查清单名称及数量，须为 1 至 20 个成品");
            foreach (var(id, q)in m.Items)
            {
                if (!c.Db.Manufacturing.TryGetValue(id, out var r))
                    throw new ArgumentException("没有单产物制造配方 " + c.Db.Name(id));
                var runs = (q + r.Amount - 1) / r.Amount;
                needs[id] = r.Inputs.ToDictionary(k => k.Key, k => site.Need(k.Value, runs, level));
            }

            var idx = site.星系ID == 0 ? null : (await IndustryIndex.Read(c, t)).SingleOrDefault(x => x.SolarSystemId == site.星系ID)?.Rate("manufacturing");
            var prices = idx != null ? await c.Prices(t) : new Dictionary<int, Price>();
            var books = await c.Books(needs.Values.SelectMany(x => x.Keys).Concat(m.Items.Keys), h, t);
            var rows = new List<Candidate>();
            foreach (var(id, q)in m.Items)
            {
                var r = c.Db.Manufacturing[id];
                var runs = (q + r.Amount - 1) / r.Amount;
                var n = runs * r.Amount;
                var(active, days) = Demand(await c.History(id, h.Region, t), DateOnly.FromDateTime(DateTime.UtcNow), n);
                var input = Manifest.Total(needs[id].Select(x => Quote.Match(books[x.Key].Asks, x.Value).Budget));
                var value = Manifest.Total(r.Inputs.Select(k => prices.GetValueOrDefault(k.Key)?.AdjustedPrice * k.Value * runs));
                var setup = value * site.InstallationRate(c.Db,idx);
                var custom=overrides.GetValueOrDefault(id);
                var sale = custom.Unit*n ?? Quote.Match(books[id].Bids,n).Complete;
                var delivery=Num(freight)==0?0:Num(freight)*(Economy.Volume(c.Db,needs[id])+c.Db.Size(id)*n);
                var margin = sale * (1 - tax) - input - setup - custom.Print - delivery;
                rows.Add(new(id, c.Db.Name(id), n, runs, active, days, input, sale, setup, margin, input == null || sale == null ? "深度不足" : idx == null ? "未指定工厂或缺指数" : setup == null ? "缺调整价" : overrides.ContainsKey(id)?"手工改价":"情景估算"));
            }

            grid.Show(rows.OrderByDescending(x => x.预计差额));
            d.Say("安装费按未减免材料调整价 ×（星系指数 + 手填附加费率）估算，含所填蓝图与运输开销。消化天数假设占全星域成交量 100%。不作为正式利润排名。");
        }

        text.TextChanged += (_, _) => Reset();
        me.TextChanged += (_, _) => Reset();
        freight.TextChanged += (_,_)=>Reset();
        fee.TextChanged += (_, _) => Reset();
        hub.SelectionChanged += (_, _) => Reset();
        pick.SelectionChanged += (_, _) => Reset();
        d.Body(Split(grid, Stack(details, Label("所选产品的原料", 15, "#114E9B", true)), .68, true), Bar("制造方案", pick, hub, "ME", me, "销售税费 %", fee,"运费/m³",freight, d.Go("比较", Compute, true), d.Do("复制材料", () => d.Copy(Manifest.Text(c.Db, needs[((Candidate? )grid.SelectedItem ?? throw new ArgumentException("请先选择成品")).ID])))), text);
        return d;
    }
}
