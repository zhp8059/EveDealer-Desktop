namespace Dealer.TQ;
public sealed partial class Appraisal() : Module("appraisal", "快捷估价", "01 市场")
{
    public record Line(int 类型ID, string 物品, long 数量, decimal? 体积, decimal? 最高买单, decimal? 最低卖单, decimal? 即卖合计, decimal? 即买合计, decimal? 整单预算, decimal? 估值, string 状态);
    public static Line[] Evaluate(Catalog db, Dictionary<int, long> items, Dictionary<int, Quote> quotes, int basis, decimal ratio, Dictionary<int, Price>? prices = null)
    {
        return items.Select(p =>
        {
            var t = db.Items[p.Key];
            var q = quotes.GetValueOrDefault(t.Id) ?? new([], []);
            var buy = Quote.Match(q.Bids, p.Value);
            var sell = Quote.Match(q.Asks, p.Value);
            decimal? value = basis == 5 ? prices?.GetValueOrDefault(t.Id)?.AveragePrice * p.Value : Economy.Value(new() { { t.Id, p.Value } }, quotes, basis);
            return new Line(t.Id, t.Name, p.Value, db.Size(t.Id) * p.Value, q.Buy, q.Sell, buy.Complete, sell.Complete, sell.Budget, value * ratio, value == null ? "缺价或深度不足" : basis is 3 or 4 ? "完整深度" : "参考估算");
        }).ToArray();
    }

    internal Desk Advanced(Context c)
    {
        var d = new Desk(c, this, "粘贴机库、合同物品或多买文本。支持中文、英文、类型 ID、Tab 分列和数量后缀。");
        var input = Lines("", 152);
        input.ToolTip = "例如：凡晶石 10000\nTritanium x200";
        var hub = Pick(Hub.All, 148, c.HomeIndex);
        var basis = Pick(Economy.Bases.Append("全服参考均价").ToArray(), 164);
        var fitting = Check("装配文本");
        var ratio = Field("100", 64);
        var rate = Field("80", 65);
        var grid = Table();
        var errors = Table();
        var products = Table();
        var summary = Label("等待输入", 16, "#1556A0", true);
        var tabs = Tabs(("逐项估价", grid), ("未识别 · 双击定位", errors), ("化矿预览", products));
        Line[] last = [];
        Dictionary<int, long> output = [];
        bool full = false;
        void Reset()
        {
            last = [];
            output = [];
            grid.ItemsSource = products.ItemsSource = errors.ItemsSource = null;
            summary.Text = "输入已更改，等待估价";
            full = false;
        }

        fitting.Click += (_, _) => Reset();
        input.TextChanged += (_, _) => Reset();
        ratio.TextChanged += (_, _) => Reset();
        rate.TextChanged += (_, _) => Reset();
        hub.SelectionChanged += (_, _) => Reset();
        basis.SelectionChanged += (_, _) => Reset();
        errors.MouseDoubleClick += (_, _) =>
        {
            if (errors.SelectedItem is InvalidLine issue)
            {
                input.Focus();
                input.Select(input.GetCharacterIndexFromLineIndex(issue.行 - 1), issue.原文.Length);
                input.ScrollToLine(issue.行 - 1);
            }
        };
        async Task Run(bool load, CancellationToken ct)
        {
            Reset();
            var manifest = Manifest.Parse(c.Db, input.Text, fitting.IsChecked == true);
            var items = manifest.Items;
            errors.Show(manifest.Issues);
            full = manifest.Issues.Count == 0 && items.Count > 0;
            tabs.SelectedIndex = manifest.Issues.Count > 0 ? 1 : 0;
            if (items.Count == 0 || items.Count > 500)
                throw new ArgumentException("请输入 1 到 500 种物品，错误行可双击定位。");
            var fraction = Percent(rate);
            decimal factor = Num(ratio, 0, 10000) / 100;
            output = Economy.Merge(items.SelectMany(x => Economy.Refine(c.Db, x.Key, x.Value, fraction).Products));
            last = Evaluate(c.Db, items, new(), basis.SelectedIndex, factor);
            grid.Show(last);
            var books = load && basis.SelectedIndex != 5 ? await c.Books(items.Keys.Concat(output.Keys), (Hub)hub.SelectedItem, ct) : new Dictionary<int, Quote>();
            var refPrices = load && basis.SelectedIndex == 5 ? await c.Prices(ct) : null;
            last = Evaluate(c.Db, items, books, basis.SelectedIndex, factor, refPrices);
            grid.Show(last);
            products.Show(Evaluate(c.Db, output, books, basis.SelectedIndex, factor, refPrices));
            var subtotal = last.Sum(x => x.估值 ?? 0);
            int missing = last.Count(x => x.估值 == null);
            summary.Text = $"{items.Count} 种  ·  {items.Values.Sum():N0} 件  ·  {Money(Economy.Volume(c.Db, items))} m³    {(!load ? "仅解析" : full && missing == 0 ? "总估值 " + Money(subtotal) : "已知小计 " + Money(subtotal))}    未识别 {manifest.Issues.Count} 行";
            d.Say(load ? $"{hub.Text} · {basis.Text} × {ratio.Text}% · {missing} 种缺价或深度不足。化矿预览按手填综合率，仅处理完整份。" : "未请求行情。复制原物品不依赖报价。", !full);
        }

        string Copyable(Dictionary<int, long> items) => full ? Manifest.Text(c.Db, items) : throw new InvalidOperationException("请先解决未识别行并重新解析。");
        var actions = Bar(d.Go("开始估价", t => Run(true, t), true), d.Go("仅解析", t => Run(false, t)), d.Do("粘贴", () => input.Text = Clipboard.GetText()), d.Do("复制多买", () => d.Copy(Copyable(last.ToDictionary(l => l.类型ID, l => l.数量)))), d.Do("复制矿物", () => d.Copy(Copyable(output))), d.Do("复制报价", () => d.Copy(last.Length == 0 ? "" : summary.Text + "\n" + string.Join("\n", last.Select(x => $"{x.物品}\t{x.数量}\t{Money(x.估值)}")))), d.Do("清空", () => input.Clear()));
        d.Body(tabs, Bar("市场", hub, "估价口径", basis, "比例 %", ratio, "化矿综合率 %", rate, fitting), input, actions, summary);
        return d;
    }
}
