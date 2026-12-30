namespace Dealer.TQ;
public sealed partial class Contracts() : Module("contracts", "公开合同", "01 市场")
{
    public record Contract(long ContractId, string Type, string? Title, DateTimeOffset DateIssued, DateTimeOffset DateExpired, long IssuerId, long? StartLocationId, long? EndLocationId, decimal? Price, decimal? Reward, decimal? Collateral, decimal? Buyout, decimal? Volume, int? DaysToComplete)
    {
        public long? IssuerCorporationId {get;init;}
        public bool? ForCorporation {get;init;}
    }
    public record Content(long RecordId, int TypeId, long Quantity, bool IsIncluded, bool? IsBlueprintCopy, int? MaterialEfficiency, int? TimeEfficiency, int? Runs);
    public record Bid(long BidId, decimal Amount, DateTimeOffset DateBid);
    public record Display(long 合同ID, string 类型, string 标题, string 起点, string 终点, int? 跳数, string 路线, decimal? 报价, decimal? 奖励, decimal? 每跳, decimal? 抵押, decimal? 体积, string 截止UTC, long 发布者, string 明细);
    public static Dictionary<int, long> Shortage(IEnumerable<Content> contents, Dictionary<int, long> want)
    {
        var have = contents.Where(x => x.IsIncluded && x.IsBlueprintCopy != true).GroupBy(x => x.TypeId).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
        return want.ToDictionary(x => x.Key, x => Math.Max(0, x.Value - have.GetValueOrDefault(x.Key))).Where(x => x.Value > 0).ToDictionary();
    }

    public static bool Has(Catalog db, IEnumerable<Content> parts, string term, long minimum,bool included=true)
        =>Match(db,term,minimum,included)(parts);
    internal static Func<IEnumerable<Content>,bool> Match(Catalog db,string term,long minimum,bool included)
    {
        var exact = db.Find(term)?.Id;
        return parts=>parts.Where(x => x.IsIncluded==included && (term.Length == 0 || (exact != null ? x.TypeId == exact : db.Name(x.TypeId).Contains(term, StringComparison.OrdinalIgnoreCase) || x.TypeId.ToString() == term || db.Items.GetValueOrDefault(x.TypeId)?.En.Contains(term, StringComparison.OrdinalIgnoreCase) == true))).GroupBy(x => x.TypeId).Any(g => g.Sum(x => x.Quantity) >= minimum);
    }

    public static Display Describe(Catalog db, Contract row, bool loaded)
    {
        int from = db.Stations.GetValueOrDefault(row.StartLocationId ?? 0), to = db.Stations.GetValueOrDefault(row.EndLocationId ?? 0);
        var path = row.Type == "courier" ? db.Route(from, to) : [];
        var jumps = path.Length == 0 ? (int? )null : path.Length - 1;
        string Place(int id, long? station) => db.Systems.GetValueOrDefault(id)?.Name ?? station?.ToString() ?? "—";
        return new(row.ContractId, row.Type switch
        {
            "auction" => "拍卖",
            "item_exchange" => "物品交换",
            "courier" => "快递",
            _ => row.Type
        }, row.Title ?? "", Place(from, row.StartLocationId), Place(to, row.EndLocationId), jumps, path.Length == 0 ? "—" : path.All(id => db.Systems[id].Security >= .45) ? "全高安" : "经低安或零安", row.Price, row.Reward, jumps > 0 ? row.Reward / jumps : null, row.Collateral, row.Volume, Utc(row.DateExpired), row.IssuerId, loaded ? "已读取" : "待核");
    }

    internal Desk Advanced(Context c)
    {
        var d = new Desk(c, this, "先读取星域合同。搜索物品及排除条件只对已读取物品明细的合同生效。双击合同打开详情。");
        var db = c.Db;
        var list = Table();
        var items = Table();
        var bids = Table();
        var gaps = Table();
        var wish = Lines("", 100);
        var pages = Label("未加载");
        var note = Label("选择合同以查看详情", 14, "#214DA3", true);
        var regions = db.Regions.Where(x => x.Key < 11000000).OrderBy(x => x.Value).ToArray();
        var reg = Pick(regions, 154, Array.FindIndex(regions, x => x.Key == 10000002));
        reg.DisplayMemberPath = "Value";
        var kind = Pick(new[] { "全部类型", "物品交换", "拍卖", "快递" }, 112);
        var keyword = Field("", 160, "标题或合同号");
        var item = Field("", 125);
        var watch = Check("已关注");
        var soon = Check("24h 内到期");
        var safe = Check("最短路全高安");
        var noCopy = Check("排除 BPC");
        var noRequest = Check("排除索取");
        var minimum = Field("1", 62);
        var maxPrice = Field("", 100);
        var maxVol = Field("", 79);
        var maxColl = Field("", 103);
        var basis = Pick(new[] { "吉他最高买单", "吉他最低卖单", "30 日加权均价" }, 153, 1);
        var idField = Field("", 110);
        var tabs = Tabs(("物品", items), ("拍卖出价", bids), ("套装缺件核对", Stack(gaps, wish)));
        var descriptions = new Dictionary<long, Display>();
        var cache = new Dictionary<long, Content[]>();
        var data = new Dictionary<long, Contract>();
        DateTimeOffset valid = DateTimeOffset.MaxValue;
        int page = 0, total = 0;
        var watched = c.Watch("contracts");
        long current = 0;
        int Region() => ((KeyValuePair<int, string>)reg.SelectedItem).Key;
        void Clear()
        {
            current = 0;
            items.ItemsSource = bids.ItemsSource = gaps.ItemsSource = null;
            note.Text = "选择合同以查看详情";
        }

        Display[] Rows()
        {
            decimal vol = maxVol.Text.Trim() == "" ? decimal.MaxValue : Num(maxVol), coll = maxColl.Text.Trim() == "" ? decimal.MaxValue : Num(maxColl);
            var price = maxPrice.Text.Trim() == "" ? decimal.MaxValue : Num(maxPrice);
            var count = CountOf(minimum);
            var now = DateTimeOffset.UtcNow;
            string text = keyword.Text.Trim();
            string search = item.Text.Trim();
            bool Match(Contract x)
            {
                if (x.DateExpired <= now || watch.IsChecked == true && !watched.Contains(x.ContractId) || soon.IsChecked == true && x.DateExpired > now.AddHours(24))
                    return false;
                if (text != "" && !(x.Title ?? "").Contains(text, StringComparison.OrdinalIgnoreCase) && !x.ContractId.ToString().Contains(text))
                    return false;
                if ((maxVol.Text.Trim() != "" && (x.Volume == null || x.Volume > vol)) || (maxColl.Text.Trim() != "" && (x.Collateral == null || x.Collateral > coll)))
                    return false;
                if (maxPrice.Text.Trim() != "" && (x.Price == null || x.Price > price))
                    return false;
                if (noCopy.IsChecked != true && noRequest.IsChecked != true && search == "" && count == 1)
                    return true;
                if (!cache.TryGetValue(x.ContractId, out var a))
                    return false;
                if (noCopy.IsChecked == true && a.Any(v => v.IsBlueprintCopy == true) || noRequest.IsChecked == true && a.Any(v => !v.IsIncluded))
                    return false;
                return (search == "" && count == 1) || Has(db, a, search, count);
            }

            Display DescribeOnce(Contract x)
            {
                if (!descriptions.TryGetValue(x.ContractId, out var r))
                    descriptions[x.ContractId] = r = Describe(db, x, false);
                return cache.ContainsKey(x.ContractId) ? r with
                {
                    明细 = "已读取"
                }

                : r;
            }

            return data.Values.Where(Match).Select(DescribeOnce).Where(x => (kind.SelectedIndex == 0 || x.类型 == kind.Text) && (safe.IsChecked != true || x.路线 == "全高安")).OrderBy(x => x.截止UTC).ToArray();
        }

        void Apply()
        {
            var rows = Rows();
            list.Show(rows);
            pages.Text = $"{rows.Length} 份匹配   ·   已载入 {page}/{total} 页，共 {data.Count} 份   ·   已核物品 {cache.Count} 份";
        }

        void Reset()
        {
            valid = DateTimeOffset.MaxValue;
            descriptions.Clear();
            data.Clear();
            cache.Clear();
            page = total = 0;
            Clear();
            list.ItemsSource = null;
            pages.Text = "未加载";
        }

        reg.SelectionChanged += (_, _) => Reset();
        async Task Next(CancellationToken ct, bool update = true)
        {
            if (page >= total && page > 0)
            {
                d.Say("当前星域已读完");
                return;
            }

            var r = await c.Api.Read<Contract[]>($"contracts/public/{Region()}?page={page + 1}", ct);
            if (page > 0 && (valid <= DateTimeOffset.UtcNow || r.Until <= DateTimeOffset.UtcNow))
                throw new InvalidOperationException("跨过合同缓存周期，请刷新首页。");
            if (valid > r.Until)
                valid = r.Until;
            if (total != 0 && r.Pages != total)
                throw new InvalidOperationException("合同分页发生变化，请刷新。");
            total = r.Pages;
            foreach (var x in r.Data)
                data[x.ContractId] = x;
            page++;
            if (update)
                Apply();
            else
                pages.Text = $"已读取 {page}/{total} 页";
        }

        async Task<Content[]> Get(long id, CancellationToken ct)
        {
            if (!cache.TryGetValue(id, out var a))
            {
                a = await c.Api.All<Content>($"contracts/public/items/{id}", ct);
                if (a.Any(x => x.Quantity <= 0) || a.Select(x => x.RecordId).Distinct().Count() != a.Length)
                    throw new InvalidOperationException("合同物品数量或分页异常");
                cache[id] = a;
            }

            return a;
        }

        long Selected() => list.SelectedItem is Display r ? r.合同ID : idField.Text.Length > 0 ? CountOf(idField) : throw new ArgumentException("请选中合同或填写合同号。");
        async Task Detail(long id, CancellationToken ct)
        {
            Clear();
            idField.Text = id.ToString();
            var row = data.GetValueOrDefault(id);
            if (row?.Type == "courier")
            {
                var path = db.Route(db.Stations.GetValueOrDefault(row.StartLocationId ?? 0), db.Stations.GetValueOrDefault(row.EndLocationId ?? 0));
                note.Text = $"快递 #{id}  限时 {row.DaysToComplete} 天   报酬 {Money(row.Reward)}   抵押 {Money(row.Collateral)}  ·  " + (path.Length == 0 ? "结构位置未知" : string.Join(" → ", path.Select(x => db.Systems[x].Name)));
                return;
            }

            var a = await Get(id, ct);
            current = id;
            items.Show(a.Select(x => new { 方向 = x.IsIncluded ? "提供" : "索取", 物品 = db.Name(x.TypeId), 数量 = x.Quantity, 类型ID = x.TypeId, 拷贝 = x.IsBlueprintCopy == true ? "是" : "—", ME = x.MaterialEfficiency, TE = x.TimeEfficiency, 流程 = x.Runs }));
            note.Text = $"#{id}    提供 {a.Count(x => x.IsIncluded)} 行  ·  索取 {a.Count(x => !x.IsIncluded)} 行    报价 {Money(row?.Price)}    一口价 {Money(row?.Buyout)}";
            tabs.SelectedIndex = 0;
            if (row?.Type == "auction")
                bids.Show((await c.Api.All<Bid>($"contracts/public/bids/{id}", ct)).OrderByDescending(x => x.Amount).Select(x => new { 出价 = x.Amount, 时间UTC = Utc(x.DateBid), 出价ID = x.BidId }));
        }

        list.MouseDoubleClick += (_, _) => d.Run(t => Detail(Selected(), t));
        async Task Value(CancellationToken ct)
        {
            if (current == 0 || !cache.TryGetValue(current, out var a) || a.Length == 0)
                throw new ArgumentException("请先打开物品合同");
            if (a.Any(x => x.IsBlueprintCopy == true))
                throw new ArgumentException("含蓝图拷贝，不以原图价格代替。");
            var ids = a.Select(x => x.TypeId).Distinct().ToArray();
            Dictionary<int, decimal?> prices = [];
            if (basis.SelectedIndex != 2)
            {
                var quotes = await c.Books(ids, Hub.All[0], ct);
                foreach (var(id, q)in quotes)
                    prices[id] = basis.SelectedIndex == 0 ? q.Buy : q.Sell;
            }
            else
                foreach (var id in ids)
                {
                    var today = DateOnly.FromDateTime(DateTime.UtcNow);
                    var past = (await c.History(id, 10000002, ct)).Where(x => x.Date < today && x.Date >= today.AddDays(-30)).ToArray();
                    decimal v = past.Sum(x => (decimal)x.Volume);
                    prices[id] = v > 0 ? past.Sum(x => x.Average * x.Volume) / v : null;
                }

            decimal? Sum(bool included) => a.Where(x => x.IsIncluded == included).Aggregate((decimal? )0, (v, x) => v + prices[x.TypeId] * x.Quantity);
            var row = data.GetValueOrDefault(current);
            var give = Sum(false);
            var get = Sum(true);
            decimal? diff = row?.Type == "item_exchange" ? get - give - (row.Price ?? 0) + (row.Reward ?? 0) : null;
            note.Text = $"#{current}   {basis.Text}    收到 {Money(get)}   索取 {Money(give)}   交换差额 {Money(diff)} · 参考估值，未扣费或运费";
        }

        wish.TextChanged += (_, _) => gaps.ItemsSource = null;
        var tools = Bar("合同 ID", idField, d.Go("打开", ct => Detail(CountOf(idField), ct)), d.Do("关注 / 取消", () =>
        {
            var id = Selected();
            if (!watched.Add(id))
                watched.Remove(id);
            Apply();
        }), d.Do("复制编号", () => d.Copy(Selected().ToString())), basis, d.Go("估值", Value), d.Do("核对套装", () =>
        {
            tabs.SelectedIndex = 2;
            if (current == 0 || !cache.TryGetValue(current, out var a))
                throw new ArgumentException("请先打开合同");
            var target = Manifest.Parse(db, wish.Text, true);
            if (target.Items.Count == 0 || target.Issues.Count > 0)
                throw new ArgumentException("请粘贴完整的装配或物品清单");
            var missing = Shortage(a, target.Items);
            gaps.Show(missing.Select(x => new { 物品 = db.Name(x.Key), 缺少 = x.Value }));
            d.Say($"按提供明细核对，缺 {missing.Count} 种。");
        }));
        d.Body(Split(list, Stack(tabs, tools, note), .50, true), Bar(reg, kind, "标题", keyword, d.Go("刷新首页", async ct =>
        {
            Reset();
            await Next(ct);
        }, true), d.Go("下一页", ct => Next(ct)), d.Go("读取余页", async ct =>
        {
            try
            {
                while (page == 0 || page < total)
                {
                    await Next(ct, false);
                    ct.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                Apply();
            }
        }), d.Go("再核 20 份", async ct =>
        {
            int n = 0;
            string term = keyword.Text.Trim();
            foreach (var x in data.Values.Where(x => !cache.ContainsKey(x.ContractId) && x.Type != "courier" && (kind.SelectedIndex == 0 || kind.SelectedIndex == 1 && x.Type == "item_exchange" || kind.SelectedIndex == 2 && x.Type == "auction") && (x.Title?.Contains(term, StringComparison.OrdinalIgnoreCase) == true || x.ContractId.ToString().Contains(term))).Take(20).ToArray())
            {
                try
                {
                    await Get(x.ContractId, ct);
                    n++;
                }
                catch (System.Net.Http.HttpRequestException ex)when ((int? )ex.StatusCode is 204 or 404)
                {
                    data.Remove(x.ContractId);
                }
            }

            Apply();
            d.Say($"新核对 {n} 份。仅覆盖已载入页，未核不算匹配。");
        })), Bar("含物品", item, "最少", minimum, "最高价", maxPrice, noCopy, noRequest, watch, soon, safe, d.Do("应用筛选", Apply)), Bar("最大体积", maxVol, "最高抵押", maxColl, pages));
        return d;
    }
}
