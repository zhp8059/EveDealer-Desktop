using Dealer.TQ;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Net.Http;
using System.Net;

internal static partial class Program
{
    static partial void Extra(Context c)
    {
        var db = c.Db;
        Assert(Module.Discover().Length == 9, "R2 modules");
        var high = db.PI.First(x => Planetary.Tier(db, x.Key) == 4);
        var plan = Planetary.Calculate(db, high.Key, 40, 24, 0, .10m);
        var split = Planetary.Distribute(plan, 5, 6);
        Assert(plan.Steps.All(x => split.Where(a => a.ID == x.ID).Sum(a => a.工厂) == x.工厂 && split.Where(a => a.ID == x.ID).Sum(a => a.总周期) == x.周期数) && split.All(x => x.剩余CPU >= 0 && x.剩余电网 >= 0), "PI capacity allocation preserves all cycles");
        Assert(Planetary.Distribute(plan, 0, 1).All(x => x.行星序号 == 0), "PI insufficient power or CPU stays unassigned");
        var snapshot = new Planetary.Layout([new(1, 2470, 0, 0, 65, null, null, [new(2389, 80)], null, null)], [], []);
        var supply = Planetary.StockPlan(db, new(1, 1, 30000142, "ice", 3, DateTimeOffset.UtcNow, 1), snapshot, 3, 1000, DateTimeOffset.UtcNow);
        Assert(supply.Any(x => x.当前数量 == 80 && x.待补充 == 40 && x.可调出 == 0), "PI retains local input and shows resupply");
        Assert(Refining.Overrides(db, "1230 74.5%\n34 0")[1230] == .745m, "per-type yield");
        try
        {
            Refining.Overrides(db, "1230 76\nVeldspar 80");
            throw new Exception("duplicate");
        }
        catch (ArgumentException)
        {
            Assert(true, "duplicate rate is rejected");
        }

        Assert(Contracts.Has(db, [new(1, 34, 7, true, null, null, null, null), new(2, 34, 3, true, null, null, null, null)], "Tritanium", 10) && !Contracts.Has(db, [new(1, 34, 7, true, null, null, null, null), new(2, 34, 3, false, null, null, null, null)], "34", 10), "public contract filtering by supplied quantity");
        var rifter = db.Find("Rifter")!.Id;
        var fit = Organization.Fit(db, "[Rifter, test]\n[Empty High slot]\nTritanium x5");
        Assert(fit[34] == 5 && fit[rifter] == 1, "EFT import");
        Assert(db.Find("三钛合金")!.Id == db.Search("Tritanium").First().Id, "search prioritizes exact name");
        var today = new DateOnly(2026, 12, 29);
        Assert(Picker.Demand([new(today, 1, 1, 1, 10, 2), new(today.AddDays(-30), 1, 1, 1, 40, 1), new(today.AddDays(-31), 1, 1, 1, 100, 1)], today, 20) == (1, 15m), "30 full UTC days");
        Assert(Picker.Demand([], today, 10).Days == null, "no volume is unknown");
        var mini = new Catalog();
        mini.Manufacturing[5] = new(91, 5, 1, 3600, new() { { 4, 2 } }, []);
        mini.Manufacturing[4] = new(92, 4, 3, 600, new() { { 3, 2 } }, []);
        IndustryPlan.Project batch = new(1, 5, "A", 5, 1, 2, 0, 0, true, []);
        var second = batch with
        {
            Id = 2,
            计划量 = 1,
            已开工 = 0,
            已交付 = 0
        };
        var result = IndustryPlan.Allocate(mini, [batch, second], new() { { 4, 2 }, { 3, 1 } }, 1, false);
        Assert(result.Materials.Where(m => m.批次 == 1).Select(m => m.层级).SequenceEqual([0, 1]), "R2 production component tree hierarchy");
        Assert(result.Buy[3] == 3 && result.Materials.Single(x => x.批次 == 2 && x.ID == 4).计划产出抵扣 == 1 && result.Jobs.Where(j => j.产物ID == 5).Sum(j => j.产出) == 3, "batch allocation with WIP and shared surplus");
        Assert(IndustryPlan.Allocate(mini, [batch with { 外购 = [4] }], [], 3, true).Buy[4] == 4, "locked purchase stops recursion");
        Assert(IndustryPlan.Allocate(mini, [batch with { 已交付 = 4 }], [], 1, false).Jobs.Count == 0, "completed batch");
        mini.Manufacturing[3] = new(93, 3, 1, 1, new() { { 5, 1 } }, []);
        try
        {
            IndustryPlan.Allocate(mini, [batch], [], 1, false);
            throw new Exception("cycle");
        }
        catch (ArgumentException)
        {
            Assert(true, "reject production cycle");
        }

        var site = new FactoryProfile("Test", 1, "A", "manufacturing", 10, 10, 0, 2);
        Assert(site.Need(10, 10, 10) == 81 && site.Need(1, 10, 10) == 10, "factory/ME and per-run floor");
        using var other = new Esi();
        var privateCtx = new Context(db, other, new(2, 0, (_, _) => Task.FromResult("test")));
        privateCtx.Watch("market").Add(34);
        Assert(!c.Watch("market").Contains(34), "session isolation");
        try
        {
            other.Read<int[]>("status?datasource=serenity", default).GetAwaiter().GetResult();
            throw new Exception("non-TQ");
        }
        catch (ArgumentException)
        {
            Assert(true, "reject datasource override");
        }

        SyntheticUi(db);
    }

    // Exercise the same click handlers and bindings as the preview, without desktop automation.
    static IEnumerable<T> Children<T>(DependencyObject obj)
    {
        foreach (var x in LogicalTreeHelper.GetChildren(obj).OfType<DependencyObject>())
        {
            if (x is T match)
                yield return match;
            foreach (var child in Children<T>(x))
                yield return child;
        }
    }

    static void Layout(Desk d)
    {
        var size = new Size(1200, 814);
        d.Measure(size);
        d.Arrange(new Rect(size));
        d.UpdateLayout();
    }

    static void Click(Desk d, string title)
    {
        var button = Children<Button>(d).First(b => (string)b.Content == title);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var end = DateTime.UtcNow.AddSeconds(70);
        while (!button.IsEnabled && DateTime.UtcNow < end)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }

        Layout(d);
        if (!button.IsEnabled)
            throw new TimeoutException(title);
    }

    sealed class Synthetic(bool expired = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var u = req.RequestUri!;
            if (expired && u.AbsolutePath == "/contracts/public/items/124")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            var content = u.AbsolutePath switch
            {
                "/markets/10000002/history" => System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(1, 3).Select(i => new { date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-i), average = 100 + i, volume = 45 })),
                "/markets/prices" => "[{\"type_id\":1230,\"average_price\":4},{\"type_id\":34,\"average_price\":5}]",
                "/characters/93/assets" => System.Text.Json.JsonSerializer.Serialize(HangarRows(),new System.Text.Json.JsonSerializerOptions{PropertyNamingPolicy=System.Text.Json.JsonNamingPolicy.SnakeCaseLower}),
                "/corporations/20/structures"=>"""[{"structure_id":901,"system_id":30000142,"type_id":35826,"name":"模拟工程站","state":"shield_vulnerable","services":[{"name":"Manufacturing","state":"online"},{"name":"Other","state":"offline"}]}]""",
                "/characters/93/industry/jobs" when u.Query.Contains("include_completed=true") => System.Text.Json.JsonSerializer.Serialize(new[]{1,2}.Select(n=>new{job_id=n,installer_id=93,blueprint_type_id=691,product_type_id=587,blueprint_id=101,runs=n,status="delivered",activity_id=1,end_date="2026-01-05T03:10:00Z"})),
                "/characters/93/blueprints" => """[{"item_id":109,"type_id":691,"quantity":-1,"runs":-1,"material_efficiency":8,"time_efficiency":14,"location_id":60003760}]""",
                "/characters/93/industry/jobs" => "[]",
                "/characters/93/implants" => "[27174]",
                "/characters/93/skills" => """{"skills":[{"skill_id":3380,"active_skill_level":5},{"skill_id":2495,"active_skill_level":4},{"skill_id":2505,"active_skill_level":5}]}""",
                "/characters/93/planets" => "[{\"planet_id\":4,\"owner_id\":93,\"solar_system_id\":30000142}]",
                "/characters/93/planets/4" => "{\"pins\":[{\"pin_id\":1,\"type_id\":2470,\"schematic_id\":65,\"contents\":[{\"type_id\":2389,\"amount\":80}]}],\"routes\":[],\"links\":[]}",
                "/contracts/public/10000002" when expired => """[{"contract_id":124,"type":"item_exchange","date_expired":"2099-12-01T00:00:00Z"},{"contract_id":123,"type":"item_exchange","price":10,"date_expired":"2099-12-01T00:00:00Z"}]""",
                "/contracts/public/10000002" => "[{\"contract_id\":123,\"type\":\"item_exchange\",\"price\":10,\"date_expired\":\"2099-12-01T00:00:00Z\"}]",
                "/contracts/public/items/123" => "[{\"record_id\":1,\"type_id\":34,\"is_included\":true,\"quantity\":2}]",
                _ when u.AbsolutePath.EndsWith("/orders") && u.Query.Contains("type_id=35") => """[{"order_id":12,"type_id":35,"location_id":60003760,"price":8,"volume_remain":10000,"min_volume":1}]""",
                _ when u.AbsolutePath.EndsWith("/orders") => "[{\"order_id\":11,\"type_id\":34,\"location_id\":60003760,\"price\":7,\"volume_remain\":10000,\"min_volume\":1}]",
                _ => throw new Exception(u.AbsolutePath)};
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        }
    }

    static void LiveUi(Context c, string? folder)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        LiveRevision(c, folder);
        var page = new Market().Advanced(c);
        Layout(page);
        Click(page, "读取行情");
        Assert(Children<DataGrid>(page).Count(g => g.Items.Count > 0) >= 4, "live WPF market orders and history");
        var contracts = new Contracts().Advanced(c);
        Layout(contracts);
        Click(contracts, "刷新首页");
        Assert(Children<DataGrid>(contracts).Any(g => g.Items.OfType<Contracts.Display>().Any()), "live WPF public contract list");
        var appraisal = new Appraisal().Advanced(c);
        Layout(appraisal);
        Children<TextBox>(appraisal).First(x => x.AcceptsReturn).Text = "Tritanium 100";
        Click(appraisal, "开始估价");
        Assert(Children<DataGrid>(appraisal).First().Items.OfType<Appraisal.Line>().Any(x => x.估值 > 0), "live WPF appraisal");
        var pi = new Planetary().Advanced(c);
        Layout(pi);
        Click(pi, "核算行情");
        Assert(Children<TextBlock>(pi).Any(x => x.Text.Contains("整单预算")), "live WPF PI budget");
        var refine = new Refining().Advanced(c);
        Layout(refine);
        Children<TextBox>(refine).First(x => x.AcceptsReturn).Text = "1230 500";
        Click(refine, "精炼与比价");
        Assert(Children<DataGrid>(refine).Any(g => g.Items.OfType<Refining.Option>().Any(x => x.精炼卖 > 0)), "live WPF refined payout estimate");
        var wh = new Wormholes().Advanced(c);
        Layout(wh);
        Click(wh, "星系活动");
        Assert(Children<TextBlock>(wh).Any(x => x.Text.Contains("ESI 上一小时") || x.Text.Contains("ESI 未列出")), "live WPF wormhole activity");
    }

    static void SyntheticUi(Catalog db)
    {
        using var api = new Esi(new Synthetic());
        var c = new Context(db, api, new(93, 20, (_, _) => Task.FromResult("fake")));
        var a = new Appraisal().Advanced(c);
        Layout(a);
        Children<TextBox>(a).First(x => x.AcceptsReturn).Text = "Veldspar 300";
        Click(a, "仅解析");
        Assert(Children<DataGrid>(a).First().Items.Cast<Appraisal.Line>().Single().数量 == 300, "WPF appraisal paste and parse");
        var refine = new Refining().Advanced(c);
        Layout(refine);
        var text = Children<TextBox>(refine).First(x => x.AcceptsReturn);
        text.Text = "1230 200";
        Click(refine, "离线精炼");
        Assert(Children<DataGrid>(refine).First().Items.Count == 1, "WPF offline refining");
        text.Clear();
        Assert(Children<DataGrid>(refine).All(g => g.Items.Count == 0), "changing material invalidates old result");
        var m = new Market().Advanced(c);
        Layout(m);
        Click(m, "五地比价");
        Assert(Children<DataGrid>(m).Any(g => g.Items.Count == 5 && g.Columns.Count == 6), "WPF five hub data binding");
        var p = new Planetary().Advanced(c);
        Layout(p);
        Click(p, "读取殖民地");
        Assert(Children<DataGrid>(p).Any(g => g.Items.OfType<Planetary.AlertRow>().Any(x => x.断料小时 == 2)), "WPF synthetic colony detail and alert");
        var contract = new Contracts().Advanced(c);
        Layout(contract);
        Click(contract, "刷新首页");
        Click(contract, "再核 20 份");
        Assert(Children<DataGrid>(contract).Any(g => g.Items.OfType<Contracts.Display>().Any(x => x.明细 == "已读取")), "WPF synthetic contract scan");
        var wh = new Wormholes().Advanced(c);
        Layout(wh);
        Click(wh, "全部洞口");
        Assert(Children<DataGrid>(wh).Any(g => g.Items.Count == db.Holes.Count), "WPF wormhole catalogue");
    }
}
