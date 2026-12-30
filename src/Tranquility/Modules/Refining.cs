namespace Dealer.TQ;
public sealed partial class Refining() : Module("refining", "精炼", "02 工业")
{
    public record Option(int Id, string 物品, long 数量, long 余料, decimal 产率百分比, decimal? 直接卖, decimal? 精炼卖, decimal? 压缩卖, decimal? 军团收购, string 建议, string 产出);
    public static decimal Yield(decimal facility, int rig, decimal security, decimal bonus, int basic, int efficiency, int specific, decimal implant, decimal tax)
    {
        if (new[]
        {
            basic,
            efficiency,
            specific
        }.Any(x => x is < 0 or > 5) || tax < 0 || tax > 1 || rig is < 0 or > 2)
            throw new ArgumentOutOfRangeException();
        var b = rig == 0 ? facility : (rig == 1 ? .51m : .53m) * security;
        return Math.Min(1, b * (1 + bonus) * (1 + basic * .03m) * (1 + efficiency * .02m) * (1 + specific * .02m) * (1 + implant)) * (1 - tax);
    }

    public static Dictionary<int, decimal> Overrides(Catalog db, string text)
    {
        var rates = new Dictionary<int, decimal>();
        foreach (string v in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var s = v.Trim();
            if (s.Length == 0)
                continue;
            var p = s.LastIndexOfAny([' ', '\t']);
            if (p < 1 || db.Find(s[..p])is not Item t || !decimal.TryParse(s[(p + 1)..].TrimEnd('%'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate) || rate < 0 || rate > 100 || !rates.TryAdd(t.Id, rate / 100))
                throw new ArgumentException("检查覆盖率，物品不可重复，数值为 0 至 100。问题行 " + s);
        }

        return rates;
    }

    internal Desk Advanced(Context c)
    {
        var d = new Desk(c, this, "逐种合并完整份后向下取整。直接卖和压缩卖按整批，精炼余料保留。");
        var input = Lines("", 92);
        var hub = Pick(Hub.All, 148, c.HomeIndex);
        var mode = Pick(new[] { "手填综合率", "按建筑与技能", "NPC 空间站" }, 142);
        var ore = Field("80", 56);
        var scrap = Field("50", 56);
        var gas = Field("95", 56);
        var facility = Field("50", 56);
        var tax = Field("0", 52);
        var bonus = Field("0", 53);
        var implant = Pick(new[] { "无植入", "1%", "2%", "4%" }, 88);
        var security = Pick(new[] { "高安", "低安", "零安／虫洞" }, 110);
        var rig = Pick(new[] { "无改装", "T1", "T2" }, 86);
        var skill = Field("5", 42);
        var eff = Field("5", 42);
        var spec = Field("5", 42);
        var scrapLevel = Field("5", 42);
        var fees = Field("0", 56);
        var freight = Field("0", 64);
        var corp = Field("0", 54);
        var basis = Pick(new[] { "立即卖出", "最低挂卖估算" }, 132);
        var grid = Table();
        var product = Table();
        var errors = Table();
        var oreGrid = Table();
        var selected = Check("仅矿石");
        var custom = Lines("", 115);
        var impact = Table();
        var steps = Tabs(("精炼产物", product), ("出售方案", grid), ("矿石价值", oreGrid), ("未识别", errors), ("逐项覆盖", Stack(impact, Label("每行一条含税综合产率，优先于全局参数。例如「凡晶石 76.5」。"), custom)));
        var summary = Label("输入矿石、冰矿、气云或装备清单", 15, "#12559E", true);
        var advanced = Bar("设施 %", facility, "建筑加成 %", bonus, security, rig, implant, "基础", skill, "效率", eff, "专项", spec, "废料", scrapLevel);
        Dictionary<int, int>? levels = null;
        Dictionary<int, long> all = [];
        Dictionary<int, long> raw = [];
        var hints = Label("当前为手填综合率，精炼税已含在内。");
        void Toggle()
        {
            advanced.Visibility = mode.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
            hints.Text = mode.SelectedIndex == 0 ? "手填综合率已含精炼税。" : "统一改装件假设，仅用于对应矿种。优先采用已读取的有效技能。";
        }

        mode.SelectionChanged += (_, _) => Toggle();
        Toggle();
        Dictionary<int, decimal> rates = [];
        decimal Rate(Item t)
        {
            if (rates.TryGetValue(t.Id, out var value))
                return value;
            int L(int id, TextBox box) => levels?.GetValueOrDefault(id) ?? (int)CountOf(box, 0, 5);
            if (t.Group == 4168)
                return Percent(gas);
            if (mode.SelectedIndex == 0)
                return Percent(t.Category == 25 ? ore : scrap);
            var f = Percent(facility);
            int id = (int)(c.Db.Attributes.GetValueOrDefault(t.Id)?.GetValueOrDefault(790) ?? 0);
            if (t.Category != 25)
                return Math.Min(.5m, f) * (1 + .02m * L(12196, scrapLevel)) * (1 - Percent(tax));
            bool npc = mode.SelectedIndex == 2;
            return Yield(f, npc ? 0 : rig.SelectedIndex, new[] { 1m, 1.06m, 1.12m }[security.SelectedIndex], npc ? 0 : Percent(bonus), L(3385, skill), L(3389, eff), id == 0 ? (int)CountOf(spec, 0, 5) : L(id, spec), new[] { 0m, .01m, .02m, .04m }[implant.SelectedIndex], Percent(tax));
        }

        void Reset()
        {
            grid.ItemsSource = product.ItemsSource = oreGrid.ItemsSource = impact.ItemsSource = errors.ItemsSource = null;
            all = [];
            raw = [];
            summary.Text = "条件已修改，请重新计算";
        }

        foreach (var field in new[]
        {
            input,
            custom,
            ore,
            scrap,
            gas,
            facility,
            tax,
            bonus,
            skill,
            eff,
            spec,
            scrapLevel,
            fees,
            freight,
            corp
        }

        )
            field.TextChanged += (_, _) => Reset();
        foreach (var box in new[]
        {
            mode,
            hub,
            security,
            rig,
            implant,
            basis
        }

        )
            box.SelectionChanged += (_, _) => Reset();
        selected.Click += (_, _) => Reset();
        async Task Calc(bool online, CancellationToken ct)
        {
            grid.ItemsSource = product.ItemsSource = oreGrid.ItemsSource = null;
            all = [];
            raw = [];
            summary.Text = "正在计算";
            rates = Overrides(c.Db, custom.Text);
            var data = Manifest.Parse(c.Db, input.Text);
            errors.Show(data.Issues);
            if (data.Issues.Count > 0)
            {
                steps.SelectedIndex = 3;
                throw new ArgumentException("有未识别行，请修改后再计算。");
            }

            var list = data.Items.Where(x => selected.IsChecked != true || c.Db.Items[x.Key].Category == 25).Select(x => Economy.Refine(c.Db, x.Key, x.Value, Rate(c.Db.Items[x.Key]))).ToArray();
            if (list.Length is 0 or > 500)
                throw new ArgumentException("请输入 1 到 500 种有效物品。");
            var net = Percent(fees);
            var cost = Num(freight);
            var buyback = Percent(corp);
            int side = basis.SelectedIndex == 0 ? 3 : 1;
            var totals = Economy.Merge(list.SelectMany(t => t.Products));
            var ids = list.Select(x => x.Type).ToArray();
            var books = online ? await c.Books(ids.Concat(totals.Keys).Concat(ids.Where(c.Db.Compressed.ContainsKey).Select(id => c.Db.Compressed[id])), (Hub)hub.SelectedItem, ct) : new Dictionary<int, Quote>();
            decimal? Cash(Dictionary<int, long> x) => Economy.Net(c.Db, x, books, side, net, cost);
            var rows = list.Select(x =>
            {
                int id = x.Type;
                var t = c.Db.Items[id];
                var stack = new Dictionary<int, long>
                {
                    {
                        id,
                        x.Units
                    }
                };
                decimal? direct = Cash(stack), refined = Cash(x.Products), compressed = null, transfer = buyback > 0 ? books.GetValueOrDefault(id)?.Buy * x.Units * buyback : null;
                if (c.Db.Compressed.TryGetValue(id, out var target) && t.Group != 4168 && t.Group != 711 && c.Db.Items[target].Portion == t.Portion)
                    compressed = Cash(new() { { target, x.Units } });
                var options = new[]
                {
                    ("直接卖", direct),
                    ("精炼卖", refined),
                    ("压缩卖", compressed),
                    ("军团收购", transfer)
                };
                string suggestion = options.Where(m => m.Item2.HasValue).OrderByDescending(m => m.Item2).Select(m => m.Item1).FirstOrDefault() ?? "无完整报价";
                return new Option(id, t.Name, x.Units, x.Remainder, x.Rate * 100, direct, refined, compressed, transfer, suggestion, Manifest.Text(c.Db, x.Products).Replace("\r\n", " · "));
            }).ToArray();
            impact.Show(rates.Select(x => new { 物品 = c.Db.Name(x.Key), 综合百分比 = x.Value * 100, 本批包含 = ids.Contains(x.Key) }));
            raw = list.ToDictionary(x => x.Type, x => x.Units);
            all = totals;
            product.Show(all.Select(x => new { 产物 = c.Db.Name(x.Key), 数量 = x.Value, 体积 = c.Db.Items[x.Key].Volume * x.Value, 买单 = books.GetValueOrDefault(x.Key)?.Buy, 卖单 = books.GetValueOrDefault(x.Key)?.Sell, 单项净额 = Cash(new() { { x.Key, x.Value } }) }));
            grid.Show(rows);
            oreGrid.Show(rows.Select(x => new { x.物品, x.数量, x.产率百分比, 每件精炼估值 = x.数量 > x.余料 ? x.精炼卖 / (x.数量 - x.余料) : null, x.余料, 明细 = x.产出.Length > 0 ? x.产出 : "不足一份或无配方" }));
            steps.SelectedIndex = all.Count > 0 ? 0 : 1;
            summary.Text = $"{list.Length} 种输入   ·   {all.Count} 种产物   ·   {Money(Economy.Volume(c.Db, all))} m³   ·   合并精炼净额 {Money(Cash(all))}    原样净额 {Money(Cash(raw))}";
            d.Say("逐项比较只取有报价的方案，多个矿种的产物可能竞争同一买单，整批看合并结果。军团比例为手填假设，压缩按 1:1 适用矿种估算，余料不计收益。");
        }

        var imported = new HashSet<long>();
        d.Body(steps, Bar("交易站", hub, mode, "矿石 %", ore, "废料 %", scrap, "气云 %", gas, "精炼税 %", tax), advanced, Bar(basis, "销售及中介 %", fees, "运费 / m³", freight, "军团买一 %", corp, selected), input, Bar(d.Go("精炼与比价", t => Calc(true, t), true), d.Go("离线精炼", t => Calc(false, t)), d.Do("粘贴", () => input.Text = Clipboard.GetText()), d.Go("从机库选择", async t =>
        {
            var station=(Hub)hub.SelectedItem;
            if (input.Text.Length==0) imported.Clear();
            if(imported.Contains(station.Station)) throw new ArgumentException("此站已加入，请先清空或使用主页面分项选择");
            var text = await c.Hangar(station, selected.IsChecked == true, t,true);
            if (text.Length > 0)
                { input.AppendText("\n" + text); imported.Add(station.Station); }
            else
                d.Say("当前站无满足一份的可精炼堆叠。");
        }), d.Go("角色技能", async t =>
        {
            levels = await Training.Levels(c, t);
            Reset();
            mode.SelectedIndex = 1;
            d.Say("已载入角色有效技能，请重新计算。");
        }), d.Do("手动技能", () =>
        {
            levels = null;
            Reset();
        }), d.Do("复制产物", () => d.Copy(Manifest.Text(c.Db, all))), d.Do("复制原料", () => d.Copy(Manifest.Text(c.Db, raw)))), hints, summary);
        return d;
    }
}
