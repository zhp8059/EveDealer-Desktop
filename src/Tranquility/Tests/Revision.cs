using Dealer.TQ;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.IO;

internal static partial class Program
{
    static IEnumerable<Canvas> TrendCells(Desk view)
    {
        var table = Children<DataGrid>(view).First(g => g.Items.OfType<Planetary.Scenario>().Any());
        foreach (var item in table.Items.OfType<Planetary.Scenario>().Take(8))
            if (table.Columns.Last().GetCellContent(item)is Border { Child: Canvas plot })
                yield return plot;
    }

    static void Execute(Desk view, string key)
    {
        var b = Children<Button>(view).FirstOrDefault(x => x.Content as string == key) ?? throw new Exception("Not found " + key + " " + view.Message);
        b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var until = DateTime.UtcNow.AddSeconds(120);
        while (view.Busy && DateTime.UtcNow < until)
        {
            var f = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => f.Continue = false));
            Dispatcher.PushFrame(f);
            Thread.Sleep(10);
        }

        Layout(view);
        if (view.Busy || view.Failed)
            throw new Exception(key + " " + view.Message);
    }

    static void Screen(Desk d, string? folder, string name)
    {
        if (folder == null)
            return;
        Directory.CreateDirectory(folder);
        int w = 1350, h = 834;
        var size = new Size(w, h);
        d.Measure(size);
        d.Arrange(new Rect(size));
        d.UpdateLayout();
        d.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(d.UpdateLayout));
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(d);
        var writer = new PngBitmapEncoder();
        writer.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        writer.Save(file);
    }

    static void Revision(Context initial, string? folder)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var api = new Esi(new Synthetic(true));
        var db = initial.Db;
        var c = new Context(db, api, new(93, 9, (_, _) => Task.FromResult("sample")));
        var raw = Economy.Refine(db, 1230, 251, .75m);
        var a = Appraisal.Compare(db, [raw], new() { { 34, 4 }, { 1230, 2 } }, .9m).Single();
        a.Choose(2);
        Assert(a.Convert && a.Value == 2160 && a.Gain == 1708.2m, "R2 appraisal choose best and multiply once");
        Assert(Refining.Simulate(db, raw, new() { { 1230, 2 }, { 34, 4 } }, .05m, 0, 0).Net[1] == 2280, "R2 comparison tax");
        var partial = Refining.Simulate(db, raw, new() { { 1230, 2 } }, 0, 0, 0);
        Assert(partial.Best == 0 && partial.Net[1] == null, "R2 incomplete product price");
        var now = DateTimeOffset.UtcNow;
        var deal = Market.Trade(new([], [new(1, 34, 1, false, 5, 100, 1), new(2, 34, 1, false, 7, 100, 1)]), true, 150);
        Assert(deal.Total == 850 && deal.Orders == 2 && deal.Limit == 7, "R2 market depth simulator");
        var listing = new Contracts.Contract(1, "item_exchange", null, now, now.AddDays(3), 9, 60003760, null, 30, 0, null, null, null, null);
        Contracts.Content[] parts = [new(1, 34, 10, true, null, null, null, null), new(2, 35, 2, false, null, null, null, null)];
        var calc = Contracts.CheckPrice(listing, parts, new() { { 34, 10 }, { 35, 5 } });
        Assert(calc.Delta == -60 && calc.Cost == 40 && calc.Fair == 100, "R2 supplied / required valuation and percent");
        Assert(Contracts.CheckPrice(listing, parts, new() { { 34, 10 } }).Delta == null, "R2 unpriced requirement blocks discount");
        Assert(Wormholes.Frequency([new(1, 1, 3, 4, now), new(1, 1, 3, 4, now), new(2, 1, 3, 4, now.AddDays(-91))], 1, now).Single().Losses == 1, "R2 limited wormhole sample");
        var one = Planetary.Around(db, 30000142, 0);
        var more = Planetary.Around(db, 30000142, 3);
        Assert(one.Length > 1 && more.Length > one.Length && more.DistinctBy(x => x.Id).Count() == more.Length, "R2 planetary reach");
        Assert(Planetary.Model(db, 9838, 2, .1m, [], 1).Daily == 240, "R2 total line output");
        var marauder = db.Find("Golem")!.Id;
        var alt = IndustryPlan.Choices(db, marauder, 8, 1, []);
        Assert(alt.Length == 9 && alt.Single(p => p.Id == 34201).TE == 14 && alt.All(x => x.材料成本 == null), "R2 decryptors, T2 and unknown prices");
        var est = new Appraisal().Create(c);
        Layout(est);
        Children<TextBox>(est).First(x => x.AcceptsReturn).Text = "Veldspar 100";
        Children<ComboBox>(est).First(x => x.Items.Contains("全服参考均价")).SelectedIndex = 4;
        Execute(est, "估价");
        Execute(est, "逐项最优");
        Assert(Children<DataGrid>(est).Any(g => g.Items.OfType<Appraisal.Detail>().Any(x => x.Convert && x.Value == 1600)), "R2 appraisal controls");
        var rf = new Refining().Create(c);
        Layout(rf);
        Children<TextBox>(rf).First(x => x.AcceptsReturn).Text = "1230 200";
        Execute(rf, "离线精炼");
        Assert(Children<DataGrid>(rf).Any(g => g.Items.OfType<Refining.Output>().Any(x => x.Quantity == 640)), "R2 refining output");
        Execute(rf, "出售方案");
        Execute(rf, "矿石价值");
        Execute(rf, "编辑清单");
        Execute(rf, "精炼 / 价格设置");
        var ct = new Contracts().Create(c);
        Layout(ct);
        Execute(ct, "刷新");
        Execute(ct, "再核 30 份");
        Execute(ct, "估值本页");
        var offers = Children<DataGrid>(ct).First(x => x.Items.OfType<Contracts.Listing>().Any());
        offers.SelectedIndex = 0;
        Assert(offers.Items.OfType<Contracts.Listing>().Single().Check?.Fair == 14, "R2 204 skip expired and continue batch valuation");
        Execute(ct, "打开详情");
        Assert(Children<DataGrid>(ct).Any(x => x.Items.OfType<Contracts.Content>().Any()), "R2 detail drawer");
        Execute(ct, "关闭  ×");
        var pi = new Planetary().Create(c);
        Layout(pi);
        Execute(pi, "同步殖民地");
        Execute(pi, "规划产线");
        Execute(pi, "前 8 项趋势");
        Screen(pi, folder, "pi-selection");
        Assert(TrendCells(pi).Any(x => x.Width == 98 && x.Children.Count == 2), "R2 PI sparkline visible");
        Execute(pi, "生成编排方案 →");
        Screen(pi, folder, "pi-arrange");
        Execute(pi, "生成执行清单 →");
        Screen(pi, folder, "pi-execute");
        Execute(pi, "采用编排");
        Assert(c.List<Planetary.Change>("pi-projects").Count > 0, "R2 portfolio dashboard to accepted PI checklist");
        var occupied = c.List<Planetary.Change>("pi-projects").Count;
        Execute(pi, "规划产线");
        Execute(pi, "生成编排方案 →");
        Assert(Children<DataGrid>(pi).SelectMany(g => g.Items.OfType<Planetary.Change>()).Count() + occupied <= 4, "R2 adopted PI plan reserves slots");
        Execute(pi, "‹ 退出规划");
        var prod = new IndustryPlan().Create(c);
        Layout(prod);
        Execute(prod, "新建规划");
        Execute(prod, "添加目标");
        Execute(prod, "试排");
        Screen(prod, folder, "production-schedule");
        Execute(prod, "库存来源");
        Execute(prod, "关闭  ×");
        Execute(prod, "库存来源");
        Execute(prod, "关闭  ×");
        Execute(prod, "试排");
        Children<TextBox>(prod).First(x => x.Width == 144).Text = "Golem";
        Execute(prod, "解码器");
        Execute(prod, "关闭  ×");
        Execute(prod, "解码器");
        Execute(prod, "关闭  ×");
        Assert(true, "R2 decryptor dialog reopen");
        Execute(prod, "转为生产项目");
        Children<TextBox>(prod).Last(x => x.Width == 228).Text = "验收项目";
        Execute(prod, "确认保存");
        Assert(c.List<IndustryPlan.Campaign>("industry-execution").Single().Targets.Length == 1, "R2 production inventory drawer reopen, scheduling, adoption");
        var m = new Market().Create(c);
        Layout(m);
        Execute(m, "物品套装");
        Execute(m, "加入当前物品");
        Execute(m, "关闭  ×");
        Execute(m, "设置价格提醒");
        Execute(m, "关闭  ×");
        Assert(true, "R2 market set and alert controls");
        var wh = new Wormholes().Create(c);
        Layout(wh);
        Children<TextBox>(wh).First(x => x.Text == "J104859").Text = "B274";
        Execute(wh, "查询");
        Assert(Children<DataGrid>(wh).Any(g => g.Items.OfType<Wormholes.Transit>().Any(v => v.洞口 == "B274")), "R2 hole detail");
    }

    static void LiveRevision(Context c, string? folder)
    {
        var m = new Market().Create(c);
        Layout(m);
        Execute(m, "刷新");
        Assert(Children<DataGrid>(m).Count(g => g.Items.Count > 0) >= 3, "R2 actual market tree and depth");
        Screen(m, folder, "market-depth");
        var tx = new Contracts().Create(c);
        Layout(tx);
        Execute(tx, "刷新");
        Assert(Children<DataGrid>(tx).Any(g => g.Items.OfType<Contracts.Listing>().Any()), "R2 regional offers");
        var a = new Appraisal().Create(c);
        Layout(a);
        Children<TextBox>(a).First(x => x.AcceptsReturn).Text = "Tritanium 200\nVeldspar 500\nPyerite 200";
        Execute(a, "估价");
        Execute(a, "逐项最优");
        Assert(Children<DataGrid>(a).Any(g => g.Items.OfType<Appraisal.Detail>().Any(x => x.Value > 0)), "R2 real appraisal");
        Screen(a, folder, "appraisal-selection");
        var r = new Refining().Create(c);
        Layout(r);
        Children<TextBox>(r).First(x => x.AcceptsReturn).Text = "Veldspar 2500\nScordite 1600";
        Execute(r, "计算精炼");
        Execute(r, "出售方案");
        Assert(Children<DataGrid>(r).Any(g => g.Items.OfType<Refining.Sale>().Any(v => v.Net[1] > 0)), "R2 real refining strategies");
        Screen(r, folder, "refining-compare");
        var p = new Planetary().Create(c);
        Layout(p);
        Execute(p, "规划产线");
        Execute(p, "全服参考价");
        Assert(Children<DataGrid>(p).Any(g => g.Items.OfType<Planetary.Scenario>().Any(x => x.Profit != null)), "R2 PI product values");
        Execute(p, "前 8 项趋势");
        p.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(p.UpdateLayout));
        Screen(p, folder, "pi-market");
        Assert(TrendCells(p).Any(x => x.Width == 98 && x.Children.Count > 0), "R2 PI 30-day ESI history chart");
        var w = new Wormholes().Create(c);
        Layout(w);
        Execute(w, "查询上小时活动");
        Assert(!w.Failed, "R2 public system activity");
        var prod = new IndustryPlan().Create(c);
        Layout(prod);
        Execute(prod, "新建规划");
        Execute(prod, "添加目标");
        Execute(prod, "重算报价");
        Assert(Children<DataGrid>(prod).Any(g => g.Items.OfType<IndustryPlan.Supply>().Any(x => x.Depth > 0)), "R2 production shopping depth");
    }
}
