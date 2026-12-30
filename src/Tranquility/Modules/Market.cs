namespace Dealer.TQ;
public sealed partial class Market() : Module("market", "行情", "01 市场")
{
    public record Row(int ID, string 名称, string 英文, string 分类);
    public record Ping(int 类型, int 星域, long 站点, string 物品, decimal? 买单到达, decimal? 卖单低于,bool 暂停=false,int 间隔分钟=60);
    public static void Curve(Canvas plot, Day[] data)
    {
        plot.Children.Clear();
        double w = Math.Max(plot.ActualWidth, 260) - 30, h = plot.Height - 42;
        if (data.Length == 0)
        {
            Caption(plot, 10, 10, "暂无历史数据");
            return;
        }

        decimal lo = data.Min(x => x.Lowest), hi = data.Max(x => x.Highest);
        long volume = Math.Max(1, data.Max(x => x.Volume));
        double Y(decimal p) => 13 + h * .68 * (1 - (double)((p - lo) / Math.Max(.0001m, hi - lo)));
        for (int i = 0; i < data.Length; i++)
        {
            double x = 15 + w * i / Math.Max(1, data.Length - 1);
            var row = data[i];
            Line(plot, x, h + 15, x, 15 + h * (1 - .27 * row.Volume / volume), "#BCD9F3", Math.Max(1, Math.Min(14, w / data.Length * .65)));
            Line(plot, x, Y(row.Lowest), x, Y(row.Highest), "#92BDFF", 1.4);
            if (i > 0)
                Line(plot, 15 + w * (i - 1) / (data.Length - 1), Y(data[i - 1].Average), x, Y(row.Average), "#1265D9", 2);
            Dot(plot, x, Y(row.Average), "#1265D9", $"{row.Date}  均价 {row.Average:N2} · {row.Volume:N0} 件", 5);
        }

        Caption(plot, 10, h + 13, $"{data.First().Date:MM-dd} 至 {data.Last().Date:MM-dd}   均价折线 / 最高最低区间 / 成交量柱   {Money(lo)} – {Money(hi)}");
    }

    public record HubComparison(string 交易站, string 物品, decimal? 买一, decimal? 卖一, decimal? 即卖, decimal? 即买);
    internal Desk Advanced(Context c)
    {
        var d = new Desk(c, this, "搜索中文、英文或物品 ID，双击物品查看交易站盘口。历史按星域统计。");
        var q = Field("三钛合金", 216);
        var hub = Pick(Hub.All, 148, c.HomeIndex);
        var region = Check("全星域");
        var regions = Pick(c.Db.Regions.Where(x => x.Key < 11000000).OrderBy(x => x.Value).Select(x => new Hub(x.Value, x.Key, 0)).ToArray(), 144);
        regions.Visibility = Visibility.Collapsed;
        var units = Field("1000", 94);
        var list = Table();
        var buy = Table();
        var sell = Table();
        var hist = Table();
        var cmp = Table();
        var fav = Table();
        var plot = Chart(219);
        var days = Pick(new[] { "7 天", "30 天", "90 天", "365 天" }, 89, 1);
        var bid = Field("", 98);
        var ask = Field("", 98);
        var summary = Label("选择物品以加载订单", 16, "#164D92", true);
        var history = Label("星域历史");
        var boxes = Lines("", 110);
        var setGrid = Table();
        var amount = Field("1", 66);
        var stars = c.Watch("market");
        var alarms = c.List<Ping>("market-alarm");
        Day[] series = [];
        int? chosen = null;
        void Search(bool watched = false)
        {
            var results = watched ? stars.Where(id => c.Db.Items.ContainsKey((int)id)).Select(id => c.Db.Items[(int)id]) : c.Db.Search(q.Text).Take(160);
            list.Show(results.Select(x => new Row(x.Id, x.Name, x.En, c.Db.Groups.GetValueOrDefault(x.Group, ""))));
        }

        void Clear()
        {
            buy.ItemsSource = sell.ItemsSource = cmp.ItemsSource = null;
            series = [];
            summary.Text = "选择物品以加载订单";
            Draw();
        }

        void Location()
        {
            var selected = (Hub)hub.SelectedItem;
            regions.SelectedItem = regions.Items.Cast<Hub>().FirstOrDefault(x => x.Region == selected.Region);
            regions.Visibility = region.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            hub.Visibility = region.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
            setGrid.ItemsSource = null;
            Clear();
        }

        region.Click += (_, _) => Location();
        hub.SelectionChanged += (_, _) => Location();
        regions.SelectionChanged += (_, _) =>
        {
            setGrid.ItemsSource = null;
            Clear();
        };
        units.TextChanged += (_, _) => Clear();
        boxes.TextChanged += (_, _) => setGrid.ItemsSource = null;
        amount.TextChanged += (_, _) => setGrid.ItemsSource = null;
        Search();
        q.TextChanged += (_, _) =>
        {
            chosen = null;
            Clear();
            Search();
        };
        int Id() => chosen ?? Resolve(c.Db, q).Id;
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is Row r)
            {
                chosen = r.ID;
                Clear();
            }
        };
        void Draw()
        {
            var cut = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-new[] { 7, 30, 90, 365 }[days.SelectedIndex]);
            var rows = series.Where(x => x.Date >= cut && x.Date < DateOnly.FromDateTime(DateTime.UtcNow)).ToArray();
            Curve(plot, rows);
            hist.Show(rows.Reverse().Select(x => new { 日期 = x.Date.ToString("yyyy-MM-dd"), 均价 = x.Average, 最高 = x.Highest, 最低 = x.Lowest, 成交量 = x.Volume, 订单数 = x.OrderCount }));
            decimal volume = rows.Sum(x => (decimal)x.Volume);
            history.Text = $"星域成交 {volume:N0} 件   ·   有记录 {rows.Length} 天   ·   加权均价 {Money(volume > 0 ? rows.Sum(x => x.Average * x.Volume) / volume : null)}";
        }

        days.SelectionChanged += (_, _) => Draw();
        plot.SizeChanged += (_, _) => Draw();
        void Orders(DataGrid g, Order[] entries)
        {
            long n = 0;
            g.Show(entries.Select(x => new { 单价 = x.Price, 余量 = x.VolumeRemain, 累计 = n += x.VolumeRemain, 起订 = x.MinVolume, 星系 = c.Db.Systems.GetValueOrDefault(x.SystemId)?.Name, 位置ID = x.LocationId, 范围 = x.Range, 到期UTC = Utc(x.Issued.AddDays(x.Duration)) }));
        }

        var tabs = Tabs(("订单簿", Split(Stack(sell, Label("卖单 · 由低到高", 14, "#B34432", true)), Stack(buy, Label("买单 · 由高到低", 14, "#007868", true)), .5)), ("成交历史", Stack(hist, Bar(days, history), plot)), ("五地比价", cmp), ("关注与提醒", Stack(fav, Bar("买一 ≥", bid, "卖一 ≤", ask))), ("物品套装", Stack(setGrid, boxes)));
        Hub Place() => region.IsChecked == true ? (Hub)regions.SelectedItem : (Hub)hub.SelectedItem;
        async Task Read(CancellationToken ct)
        {
            int id = Id();
            var station = Place();
            long n = CountOf(units);
            buy.ItemsSource = sell.ItemsSource = null;
            series = [];
            Draw();
            summary.Text = "加载 " + c.Db.Name(id);
            var quote = await c.Book(id, station, ct);
            Orders(buy, quote.Bids);
            Orders(sell, quote.Asks);
            var take = Quote.Match(quote.Asks, n);
            var give = Quote.Match(quote.Bids, n);
            summary.Text = $"{c.Db.Name(id)}   买 {Money(quote.Buy)}   卖 {Money(quote.Sell)}    × {n:N0}    即卖 {Money(give.Complete)}    即买 {Money(take.Complete)}    整单预算 {Money(take.Budget)}";
            d.Say(station.Station == 0 ? "全星域跨站汇总仅用于参考，不保证同站成交。" : "仅统计本交易站挂单。区间买单、跨站订单和税费未纳入。");
            series = await c.History(id, station.Region, ct);
            Draw();
        }

        list.MouseDoubleClick += (_, _) => d.Run(Read);
        void ShowAlarms() => fav.Show(alarms);
        ShowAlarms();
        var watchTools = Bar(d.Do("关注 / 取消", () =>
        {
            var id = Id();
            if (!stars.Add(id))
                stars.Remove(id);
            d.Say($"当前关注 {stars.Count} 种 · 集成版本地保留");
        }), d.Do("仅关注", () => Search(true)), d.Do("保存阈值", () =>
        {
            var h = Place();
            int id = Id();
            decimal? low = bid.Text.Trim() == "" ? null : Num(bid), high = ask.Text.Trim() == "" ? null : Num(ask);
            var prior=alarms.Find(x => x.类型 == id && x.站点 == h.Station && x.星域 == h.Region);
            if(prior!=null)alarms.Remove(prior);
            if (low != null || high != null)
                alarms.Add(new(id, h.Region, h.Station, c.Db.Name(id), low, high, prior?.暂停??false,prior?.间隔分钟??60));
            ShowAlarms();
            tabs.SelectedIndex = 3;
            d.Say("清空两项后保存即可移除。集成版每 5 分钟检查。");
        }), d.Go("检查提醒", async ct =>
        {
            var notices = new List<string>();
            foreach (var a in alarms.Where(x=>!x.暂停).ToArray())
            {
                var book = await c.Book(a.类型, new("", a.星域, a.站点), ct);
                if (book.Buy >= a.买单到达 || book.Sell <= a.卖单低于)
                    notices.Add(a.物品);
            }

            d.Say(notices.Count == 0 ? "没有触发提醒。缺价项不触发。" : "触发提醒 · " + string.Join("、", notices));
        }), d.Go("五地比价", async ct =>
        {
            int id = Id();
            long n = CountOf(units);
            var rows = new List<HubComparison>();
            foreach (var h in Hub.All)
            {
                var b = await c.Book(id, h, ct);
                rows.Add(new(h.Name, c.Db.Name(id), b.Buy, b.Sell, Quote.Match(b.Bids, n).Complete, Quote.Match(b.Asks, n).Complete));
            }

            cmp.ItemsSource = rows.ToArray();
            tabs.SelectedIndex = 2;
        }));
        Dictionary<int, long> Bundle()
        {
            var m = Manifest.Parse(c.Db, boxes.Text, true);
            long times = CountOf(amount);
            if (m.Issues.Count != 0 || m.Items.Count is 0 or > 200)
                throw new ArgumentException("套装为空、超过 200 种或含有未识别的行。");
            return m.Items.ToDictionary(x => x.Key, x => x.Value * times);
        }

        ((DockPanel)((TabItem)tabs.Items[4]).Content).Children.Insert(0, Top(Bar("套数", amount, d.Go("套装估价", async ct =>
        {
            var items = Bundle();
            var quotes = await c.Books(items.Keys, Place(), ct);
            setGrid.Show(items.Select(x => new { 物品 = c.Db.Name(x.Key), 数量 = x.Value, 散买 = Quote.Match(quotes[x.Key].Asks, x.Value).Complete }));
            d.Say($"逐档散买合计 {Money(Economy.Value(items, quotes, 4))} · 可复制到合同模块核对整套。");
        }), d.Do("复制多买", () => d.Copy(Manifest.Text(c.Db, Bundle()))))));
        d.Body(Split(list, tabs, .255), Bar(q, d.Do("搜索", () => Search()), hub, regions, region, "数量", units, d.Go("读取行情", Read, true)), summary, watchTools);
        return d;
    }
}
