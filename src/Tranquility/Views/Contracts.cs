namespace Dealer.TQ;
public sealed partial class Contracts
{
    public record QuoteCheck(decimal? Fair, decimal? Cost, decimal? Delta, int Missing, bool Suspect);
    public static QuoteCheck CheckPrice(Contract r, Content[] items, Dictionary<int, decimal?> rate, decimal? bid = null)
    {
        bool Uncertain(Content x) => x.IsBlueprintCopy == true || rate.GetValueOrDefault(x.TypeId)is not > 0;
        int missing = items.Count(Uncertain);
        decimal? Total(bool received) => items.Where(x => x.IsIncluded == received).Aggregate((decimal? )0, (a, x) => Uncertain(x) ? null : a + rate.GetValueOrDefault(x.TypeId) * x.Quantity);
        decimal? get = Total(true);
        decimal? cost = (bid ?? r.Price ?? 0) - (r.Reward ?? 0) + Total(false);
        return new(get, cost, get > 0 ? (cost / get - 1) * 100 : null, missing, missing > 0 || items.Length == 0 || get <= 0);
    }

    public record Listing(Contract Source, Display Where, int First, string Caption, QuoteCheck? Check, bool Detail)
    {
        public long Id => Source.ContractId;
        public decimal? Difference => Check?.Delta;

        public string Left
        {
            get
            {
                var time = Source.DateExpired - DateTimeOffset.UtcNow;
                return time.TotalSeconds <= 0 ? "已到期" : time.TotalDays >= 1 ? $"{time.Days} 天 {time.Hours} 时" : $"{time.Hours} 时 {time.Minutes} 分";
            }
        }
    }

    public override Desk Create(Context c)
    {
        var d = new Desk(c, this, "星域清单按 ESI 分页。物品与估值筛选仅覆盖已核明细。双击一行查看详情。");
        d.Tool("按合同号 / 套装核对", () => Advanced(c));
        var db = c.Db;
        var list = Sheet();
        var types = new[]
        {
            "全部",
            "物品交换",
            "拍卖",
            "快递"
        };
        int kind = 0, offset = 0, page = 0, pages = 0;
        const int take = 30;
        int unavailable = 0;
        var regions = db.Regions.Where(x => x.Key < 11000000).OrderBy(x => x.Value).ToArray();
        var region = Pick(regions, 155, Array.FindIndex(regions, x => x.Key == 10000002));
        region.DisplayMemberPath = "Value";
        d.Commands.Children.Add(d.Do("合同货架",()=>Index(d,c,((KeyValuePair<int,string>)region.SelectedItem).Key)));
        var security = Pick(new[] { "全部安全等级", "高安", "低安", "零安", "位置未知" }, 135);
        var term = SearchBox("搜索包含的物品", 163);
        var title = SearchBox("标题 / 合同号", 136);
        var discount = Pick(new[] { "估值不限", "低于估值", "低于 10% 以上", "高于估值", "估值存疑" }, 129);
        var bpc = Check("排除蓝图拷贝");
        var ask = Check("排除需提供物品");
        var doubt = Check("排除估值存疑");
        var maxVol = SearchBox("体积上限 m³", 113);
        var deposit = SearchBox("抵押上限", 106);
        var reward = SearchBox("最低报酬", 98);
        var basis = Pick(new[] { "吉他最低卖单", "吉他最高买单", "30 天均价", "全服参考均价" }, 158);
        var sort = Pick(new[] { "最新发布", "即将结束", "折价从高到低", "价格从低到高", "每跳报酬最高", "报酬最高" }, 154);
        var watched = c.Watch("contracts");
        var favorite = Check("我关注的");
        var soon = Check("即将截标");
        var safe = Check("全高安快递");
        var summary = Small("");
        var footer = Small("");
        var counters = Bar();
        var data = new Dictionary<long, Contract>();
        var parts = new Dictionary<long, Content[]>();
        var priced = new Dictionary<(long, int), QuoteCheck>();
        var places = new Dictionary<long, Display>();
        var rateCache = new Dictionary<(int, int), decimal?>();
        var bidCache = new Dictionary<long, Bid[]>();
        int mode() => new[]
        {
            1,
            0,
            3,
            4
        }[basis.SelectedIndex];
        Listing[] hits = [];
        DateTimeOffset valid = DateTimeOffset.MaxValue;
        Display Place(Contract x)
        {
            if (!places.TryGetValue(x.ContractId, out var loc))
                places[x.ContractId] = loc = Describe(db, x, false);
            return loc;
        }

        SystemInfo? Origin(Contract x) => db.Systems.GetValueOrDefault(db.Stations.GetValueOrDefault(x.StartLocationId ?? 0));
        void Apply(bool first = true)
        {
            if (first)
                offset = 0;
            decimal Limit(TextBox field, decimal fallback) => field.Text.Trim() == "" ? fallback : Num(field);
            var now = DateTimeOffset.UtcNow;
            var key = term.Text.Trim();
            var query = title.Text.Trim();
            var maximum = Limit(maxVol, decimal.MaxValue);
            var collateral = Limit(deposit, decimal.MaxValue);
            var pay = Limit(reward, 0);
            var found = new List<Listing>();
            int[] counts = new int[4];
            int low = 0;
            foreach (var x in data.Values)
            {
                if (x.DateExpired <= now)
                    continue;
                int cat = x.Type == "courier" ? 3 : x.Type == "auction" ? 2 : 1;
                counts[0]++;
                counts[cat]++;
                if (kind != 0 && kind != cat || favorite.IsChecked == true && !watched.Contains(x.ContractId) || soon.IsChecked == true && x.DateExpired > now.AddHours(24))
                    continue;
                if (query.Length > 0 && x.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) != true && !x.ContractId.ToString().Contains(query))
                    continue;
                var sec = Origin(x)?.Security;
                int area = sec == null ? 4 : sec >= .45 ? 1 : sec > 0 ? 2 : 3;
                if (security.SelectedIndex != 0 && area != security.SelectedIndex)
                    continue;
                if ((x.Volume ?? decimal.MaxValue) > maximum || (x.Collateral ?? decimal.MaxValue) > collateral || (x.Reward ?? 0) < pay)
                    continue;
                if (safe.IsChecked == true && Place(x).路线 != "全高安")
                    continue;
                var a = parts.GetValueOrDefault(x.ContractId);
                if (key != "" && (a == null || !Has(db, a, key, 1)))
                    continue;
                if (cat != 3 && (bpc.IsChecked == true && (a == null || a.Any(i => i.IsBlueprintCopy == true)) || ask.IsChecked == true && (a == null || a.Any(i => !i.IsIncluded))))
                    continue;
                var value = priced.GetValueOrDefault((x.ContractId, mode()));
                if (value?.Delta <= -10)
                    low++;
                if (doubt.IsChecked == true && value?.Suspect != false)
                    continue;
                if (!(discount.SelectedIndex switch
                {
                    1 => value?.Delta < 0,
                    2 => value?.Delta <= -10,
                    3 => value?.Delta > 0,
                    4 => value?.Suspect == true,
                    _ => true
                }))
                    continue;
                var item = a?.FirstOrDefault(x => x.IsIncluded);
                var name = !string.IsNullOrWhiteSpace(x.Title) ? x.Title : item != null ? $"{db.Name(item.TypeId)} × {item.Quantity:N0}  ·  {a!.Length} 项" : cat == 3 ? $"{Place(x).起点} → {Place(x).终点}" : $"{types[cat]}  #{x.ContractId}";
                found.Add(new(x, Place(x), item?.TypeId ?? 0, name, value, a != null));
            }

            hits = (sort.SelectedIndex switch
            {
                1 => found.OrderBy(v => v.Source.DateExpired),
                2 => found.OrderBy(v => v.Difference ?? decimal.MaxValue),
                3 => found.OrderBy(v => v.Source.Price ?? decimal.MaxValue),
                4 => found.OrderByDescending(v => v.Where.每跳),
                5 => found.OrderByDescending(v => v.Source.Reward),
                _ => found.OrderByDescending(v => v.Source.DateIssued)}).ToArray();
            offset = Math.Clamp(offset, 0, Math.Max(0, (hits.Length - 1) / take));
            list.Show(hits.Skip(offset * take).Take(take));
            counters.Children.Clear();
            counters.Children.Add(Chips(types.Select((s, i) => s + " " + counts[i]).ToArray(), i =>
            {
                kind = i;
                Apply();
            }, kind));
            summary.Text = $"{low} 份低于估值 10% 以上";
            footer.Text = $"共 {hits.Length:N0} 份   ·   第 {(hits.Length == 0 ? 0 : offset + 1)} / {(hits.Length + take - 1) / take} 页   ·   ESI {page}/{pages}   ·   已核 {parts.Count} 份   ·   失效 {unavailable} 份";
        }

        void Reset()
        {
            unavailable = page = pages = 0;
            valid = DateTimeOffset.MaxValue;
            data.Clear();
            places.Clear();
            parts.Clear();
            priced.Clear();
            rateCache.Clear();
            bidCache.Clear();
            hits = [];
            list.ItemsSource = null;
            footer.Text = "等待读取";
            summary.Text = "";
            counters.Children.Clear();
        }

        async Task Next(CancellationToken t)
        {
            if (page > 0 && page >= pages)
            {
                d.Say("星域已读完");
                return;
            }

            var id = ((KeyValuePair<int, string>)region.SelectedItem).Key;
            var result = await c.Api.Read<Contract[]>($"contracts/public/{id}?page={page + 1}", t);
            if (page > 0 && (pages != result.Pages || valid <= DateTimeOffset.UtcNow))
                throw new InvalidOperationException("合同列表发生变化，请刷新");
            if (result.Until < valid)
                valid = result.Until;
            pages = result.Pages;
            foreach (var x in result.Data)
                data[x.ContractId] = x;
            page++;
            Apply();
        }

        async Task Refresh(CancellationToken t)
        {
            Reset();
            await Next(t);
        }

        async Task Inspect(Contract item, int source, CancellationToken t, bool fetchPrice = true)
        {
            long id = item.ContractId;
            if(item.DateExpired<=DateTimeOffset.UtcNow || valid<=DateTimeOffset.UtcNow)throw new InvalidOperationException("合同或列表已过期，请刷新");
            if (item.Type == "courier")
                return;
            if (!parts.TryGetValue(id, out var a))
            {
                a = await c.Api.All<Content>($"contracts/public/items/{id}", t);
                if (a.Length == 0 || a.Any(x => x.Quantity <= 0) || a.DistinctBy(x => x.RecordId).Count() != a.Length)
                    throw new InvalidOperationException("合同明细数量或分页异常");
                parts[id] = a;
                Track(c,((KeyValuePair<int,string>)region.SelectedItem).Key,item,a);
            }

            if (!fetchPrice)
                return;
            if (item.Type == "auction" && !bidCache.ContainsKey(id))
                bidCache[id] = await c.Api.All<Bid>($"contracts/public/bids/{id}", t);
            var ids = a.Where(x => x.IsBlueprintCopy != true).Select(x => x.TypeId).Distinct().ToArray();
            var missing = ids.Where(k => !rateCache.ContainsKey((source, k))).ToArray();
            if (missing.Length > 0)
                foreach (var(k, r)in await Rates(c, missing, Hub.All[0], source, t))
                    rateCache[(source, k)] = r;
            priced[(id, source)] = CheckPrice(item, a, ids.ToDictionary(k => k, k => rateCache[(source, k)]), bidCache.GetValueOrDefault(id)?.Max(x => (decimal? )x.Amount));
        }

        async Task Detail(int index, CancellationToken t)
        {
            if (index < 0 || index >= hits.Length)
                throw new ArgumentException("已到列表边界");
            var x = hits[index].Source;
            long id = x.ContractId;
            int source = mode();
            try
            {
                await Inspect(x, source, t);
            }
            catch (System.Net.Http.HttpRequestException ex)when ((int? )ex.StatusCode is 204 or 404)
            {
                RemoveExpired(id);
                Apply(false);
                throw;
            }

            var lines = parts.GetValueOrDefault(id) ?? [];
            var details = Sheet();
            details.Cell<Content>("物品", -1, k => TypeCell(db, k.TypeId));
            details.Cell<Content>("方向", 74, k => Small(k.IsIncluded ? "收到" : "提供"));
            details.TextCol("数量", "Quantity", 75);
            details.Cell<Content>("估值", 155, k => {
                if(k.IsBlueprintCopy!=true)return Label(Compact(rateCache.GetValueOrDefault((source,k.TypeId))*k.Quantity));
                var peers=Comparable(c,k,id);
                return Small(peers.Length==0?"拷贝 · 无同类挂牌":$"挂牌 {Compact(Median(peers)*k.Quantity)} · {peers.Length} 份");
            });
            details.Cell<Content>("ME / TE / 流程", 132, k => Small($"{k.MaterialEfficiency}  /  {k.TimeEfficiency}  /  {k.Runs}"));
            details.Show(lines);
            var match = priced.GetValueOrDefault((id, source));
            var header = Col(Small($"{Place(x).类型}   #{id}    ·    {Place(x).起点}    ·    发布者 {x.IssuerId}    ·    到期 {Utc(x.DateExpired)} UTC"), H(x.Title ?? hits[index].Caption));
            void Back()
            {
                d.CloseSheet();
                Apply(false);
            }

            var nav = Bar(d.Go("上一份", async ct =>
            {
                if (index > 0)
                {
                    d.CloseSheet();
                    await Detail(index - 1, ct);
                }
            }), d.Go("下一份", async ct =>
            {
                if (index < hits.Length - 1)
                {
                    d.CloseSheet();
                    await Detail(index + 1, ct);
                }
            }), d.Do(watched.Contains(id) ? "取消关注" : "☆ 关注", () =>
            {
                if (!watched.Add(id))
                    watched.Remove(id);
                Back();
            }), d.Do("复制编号", () => d.Copy(id.ToString())));
            nav.Children.Add(d.Do("复制官方链接",()=>d.Copy($"https://esi.evetech.net/latest/contracts/public/items/{id}/")));
            if(db.Stations.TryGetValue(x.StartLocationId??0,out var origin)){
                nav.Children.Add(d.Do("起点星图",()=>c.ShowStar?.Invoke(origin)));
                nav.Children.Add(d.Do("复制游戏链接",()=>d.Copy($"contract:{origin}//{id}")));
            }
            nav.Children.Add(d.Go("发布者",async ct=>{
                var profile=await Reports.Character(c,x.IssuerId,ct);
                var offers=Table();var related=Table();var orgOffers=Table();var now=DateTimeOffset.UtcNow;
                var samples=Shelf(c).Where(s=>s.Offer.IssuerId==x.IssuerId).DistinctBy(s=>s.Offer.ContractId).OrderByDescending(s=>s.Seen).ToArray();
                var org=x.IssuerCorporationId;
                var same=Shelf(c).Where(s=>org>0 && s.Offer.ForCorporation==true && s.Offer.IssuerCorporationId==org).DistinctBy(s=>s.Offer.ContractId).ToArray();
                orgOffers.Show(same.OrderByDescending(s=>s.Seen).Select(s=>new{合同=s.Offer.ContractId,军团=org,角色=s.Offer.IssuerId,标题=s.Offer.Title,报价=s.Offer.Price,星域=db.Regions.GetValueOrDefault(s.Region),核对UTC=Utc(s.Seen),状态=s.Gone!=null?"观察到下架":s.Offer.DateExpired<=now?"已到期":s.Seen<now.AddHours(-1)?"待复核":"近期在架"}));
                related.Show(same.GroupBy(s=>s.Offer.IssuerId).Select(g=>new{发布角色=g.Key,代表军团=org,样本=g.Count(),近期在架=g.Count(s=>s.Gone==null && s.Offer.DateExpired>now && s.Seen>now.AddHours(-1)),最近核对=Utc(g.Max(s=>s.Seen))}));
                offers.CanUserSortColumns=false;
                (long Id,int Star) Locate(){
                    if(offers.SelectedIndex<0 || !db.Stations.TryGetValue(samples[offers.SelectedIndex].Offer.StartLocationId??0,out var star))
                        throw new ArgumentException("请选择起点为已知 NPC 站点的记录");
                    return (samples[offers.SelectedIndex].Offer.ContractId,star);
                }
                offers.Show(samples.Select(s=>new{编号=s.Offer.ContractId,代军团=s.Offer.ForCorporation,星域=db.Regions.GetValueOrDefault(s.Region),标题=s.Offer.Title,报价=s.Offer.Price,最近核对=Utc(s.Seen),
                    状态=s.Gone!=null?"观察到下架":s.Offer.DateExpired<=now?"已到期":s.Seen<now.AddHours(-1)?"待复核":"近期在架"}));
                d.Drawer(profile.Name+" · 发布记录",Stack(Tabs(("角色发布",offers),("同军团代发",related),("军团合同明细",orgOffers)),Bar(d.Go("返回合同",async t=>{d.CloseSheet();await Detail(index,t);}),H("创角 "+Utc(profile.Birthday)+" UTC · "+(now-profile.Birthday).Days+" 天")),
                    Bar(d.Do("所选起点星图",()=>{var link=Locate();c.ShowStar?.Invoke(link.Star);}),d.Do("复制所选合同链接",()=>{var link=Locate();d.Copy($"contract:{link.Star}//{link.Id}");})),Small($"个人货架留存 {samples.Length} 份，非完整发布史。下架不代表成交。")),810);
            }));
            if(x.Type=="courier")nav.Children.Add(d.Do("运输核验",()=>Delivery(d,c,x)));
            else nav.Children.Add(d.Do("同品货架",()=>Index(d,c,((KeyValuePair<int,string>)region.SelectedItem).Key,(details.SelectedItem as Content)?.TypeId??lines.FirstOrDefault()?.TypeId??0)));
            header.Children.Add(nav);
            var body = Col();
            DockPanel shell;
            if (x.Type == "courier")
            {
                shell = Stack(body, header);
                var r = Place(x);
                var map = db.Route(db.Stations.GetValueOrDefault(x.StartLocationId ?? 0), db.Stations.GetValueOrDefault(x.EndLocationId ?? 0));
                body.Children.Add(Card(Col(H($"{r.起点} → {r.终点}   {r.路线}"), Label($"体积 {x.Volume} m³   ·   限时 {x.DaysToComplete} 天   ·   {r.跳数} 跳"), Label($"报酬 {Money(x.Reward)}   ·   每跳 {Money(r.每跳)}   ·   抵押 {Money(x.Collateral)}"), Label(map.Length == 0 ? "位置未知，不能推断路线" : string.Join(" → ", map.Select(k => db.Systems[k].Name)))), 14, "#EEF6FF"));
            }
            else
            {
                decimal ceiling = Math.Max(1, Math.Max(match?.Fair ?? 0, match?.Cost ?? 0));
                var priceBlock = Col(Bar(Label(match?.Delta is decimal delta ? $"较估值 {delta:+0.##;-0.##;0}%   差额 {Money(match.Fair - match.Cost)}" : "估值存疑，无法完整计价", 16, match?.Delta <= 0 ? Green : Red, true)), Split(H("合同成本"), Split(Meter(match?.Cost, ceiling, Muted), Label(Compact(match?.Cost)), .7), .2), Split(H("物品估值"), Split(Meter(match?.Fair, ceiling), Label(Compact(match?.Fair)), .7), .2), Small($"报价 {Money(x.Price)}   奖励 {Money(x.Reward)}  ·  缺价或拷贝 {match?.Missing} 项。成本包括需提供的物品。"));
                var sources = Chips(["吉他最低卖单", "吉他最高买单", "30 天均价", "参考均价"], j => d.Run(async ct =>
                {
                    basis.SelectedIndex = j;
                    d.CloseSheet();
                    await Detail(index, ct);
                }), basis.SelectedIndex);
                var history = Table();
                history.Show((bidCache.GetValueOrDefault(id) ?? []).OrderByDescending(b => b.Amount));
                var target = Lines("", 100);
                var gaps = Table();
                var copies=Field("1",60);
                Dictionary<int,long> Missing(){
                    var n=CountOf(copies,1,100000);
                    return Shortage(lines,CheckedList(db,target.Text,true).ToDictionary(k=>k.Key,k=>checked(k.Value*n)));
                }
                target.TextChanged+=(_,_)=>gaps.ItemsSource=null;
                copies.TextChanged+=(_,_)=>gaps.ItemsSource=null;
                var verify=Stack(gaps,target,Bar("套数",copies,d.Do("核对套装",()=>{
                    var need=Missing();
                    gaps.Show(need.Select(p=>new{物品=db.Name(p.Key),缺口=p.Value}));
                    d.Say(need.Count==0?"所需物品齐全":$"缺 {need.Count} 种物品，未计蓝图拷贝及合同索要项");
                }),d.Do("复制缺口多买",()=>{
                    var need=Missing();if(need.Count==0)throw new ArgumentException("无缺口");
                    d.Copy(Manifest.Text(db,need));
                })));
                var risk=Table();
                risk.Show(lines.Where(k=>k.IsBlueprintCopy==true).Select(k=>{
                    var peers=Comparable(c,k,id);var med=Median(peers);
                    var independent=Independent(c,k,id,x.IssuerId,x.ForCorporation==true?x.IssuerCorporationId:null);
                    var reference=Median(independent);
                    var rates=Independent(c,k,id,x.IssuerId,x.ForCorporation==true?x.IssuerCorporationId:null,true);
                    return new{拷贝=db.Name(k.TypeId),ME=k.MaterialEfficiency,TE=k.TimeEfficiency,流程=k.Runs,样本数=peers.Length,
                        最低=peers.Length==0?(decimal?)null:peers.Min(),中位=med,最高=peers.Length==0?(decimal?)null:peers.Max(),
                        每流程中位=k.Runs>0?med/k.Runs:null,独立卖方数=independent.Length,独立中位=reference,本单溢价百分比=Premium(x.Type=="item_exchange" && lines.Length==1 && k.IsIncluded && k.Quantity>0 && !(x.Reward>0)?x.Price/k.Quantity:null,reference),独立每流程=k.Runs>0?reference/k.Runs:null,同效率跨流程卖方=rates.Length,跨流程挂牌中位每流程=Median(rates),提示=Risk(independent)};
                }));
                shell = Stack(Tabs(("物品清单 " + lines.Length, details), ("拍卖出价", history), ("套装核对", verify),("拷贝挂牌风险",risk)), header, sources, Card(priceBlock, 12, match?.Delta <= 0 ? "#E7F8F0" : "#FFF4F0"));
            }

            shell.Unloaded += (_, _) => Apply(false);
            d.Drawer("合同详情", shell, 810);
        }

        list.Cell<Listing>("合同", -2, x => TypeCell(db, x.First, x.Caption));
        list.TextCol("类型", "Where.类型", 84);
        list.Cell<Listing>("地点", 126, x => Label($"{Origin(x.Source)?.Security:0.0} {x.Where.起点}", 13, Origin(x.Source)?.Security >= .45 ? Blue : Muted));
        list.Cell<Listing>("价格 / 报酬", 107, x => Label(Compact(x.Source.Type == "courier" ? x.Source.Reward : x.Source.Price), 13, Dark, true));
        list.Cell<Listing>("估值 / 每跳", 105, x => Small(x.Source.Type == "courier" ? Compact(x.Where.每跳) : x.Check == null ? x.Detail ? "待估值" : "待核" : Compact(x.Check.Fair)));
        list.Cell<Listing>("较估值", 110, x => x.Difference is decimal diff ? Label($"{diff:+0.##;-0.##;0}%", 13, diff <= 0 ? Green : Red, true) : Small(x.Source.Type == "courier" ? x.Where.路线 : "—"), "Difference");
        list.TextCol("剩余", "Left", 105);
        list.TextCol("发布者", "Source.IssuerId", 109);
        list.Cell<Listing>("☆", 48, x => Link(watched.Contains(x.Id) ? "★" : "☆", () =>
        {
            if (!watched.Add(x.Id))
                watched.Remove(x.Id);
            Apply(false);
        }));
        list.MouseDoubleClick += (_, _) =>
        {
            if (list.SelectedItem is Listing x)
                d.Run(t => Detail(Array.IndexOf(hits, x), t));
        };
        var paging = Between(footer, Bar(d.Go("打开详情", ct => Detail(Array.FindIndex(hits, x => x.Id == (list.SelectedItem as Listing)?.Id), ct)), d.Do("上一页", () =>
        {
            offset--;
            Apply(false);
        }), d.Do("下一页", () =>
        {
            offset++;
            Apply(false);
        }), d.Go("追加 ESI 页", Next)));
        void RemoveExpired(long id)
        {
            if (data.Remove(id))
                unavailable++;
            parts.Remove(id);
        }

        async Task Scan(CancellationToken t)
        {
            int count = 0;
            try
            {
                foreach (var v in data.Values.Where(v => v.Type != "courier" && !parts.ContainsKey(v.ContractId) && (kind == 0 || kind == 1 && v.Type == "item_exchange" || kind == 2 && v.Type == "auction")).OrderByDescending(x => x.DateIssued).Take(30).ToArray())
                {
                    try
                    {
                        await Inspect(v, mode(), t, false);
                        d.Say($"已核 {++count} 份明细");
                    }
                    catch (System.Net.Http.HttpRequestException ex)when ((int? )ex.StatusCode is 204 or 404)
                    {
                        RemoveExpired(v.ContractId);
                    }
                }
            }
            finally
            {
                Apply();
            }
        }

        async Task QuotePage(CancellationToken t)
        {
            int n = 0;
            try
            {
                foreach (var v in list.Items.OfType<Listing>().Where(v => v.Source.Type != "courier").ToArray())
                {
                    try
                    {
                        await Inspect(v.Source, mode(), t);
                        d.Say($"已估 {++n} 份");
                    }
                    catch (System.Net.Http.HttpRequestException ex)when ((int? )ex.StatusCode is 204 or 404)
                    {
                        RemoveExpired(v.Id);
                    }
                }
            }
            finally
            {
                Apply(false);
            }
        }

        var controls = Col(Between(Bar(counters, summary), Bar(soon, safe, favorite, d.Go("刷新", Refresh, true))), Bar(region, security, term, discount, bpc, ask, doubt), Bar(basis, sort, title, maxVol, deposit, reward, d.Do("筛选", () => Apply()), d.Go("再核 30 份", Scan), d.Go("估值本页", QuotePage)));
        region.SelectionChanged += (_, _) => d.Run(Refresh);
        foreach (var b in new[]
        {
            security,
            sort,
            discount
        }

        )
            b.SelectionChanged += (_, _) => d.Run(_ =>
            {
                Apply();
                return Task.CompletedTask;
            });
        foreach (var b in new[]
        {
            bpc,
            ask,
            doubt,
            soon,
            safe,
            favorite
        }

        )
            b.Click += (_, _) => d.Run(_ =>
            {
                Apply();
                return Task.CompletedTask;
            });
        basis.SelectionChanged += (_, _) => d.Run(_ =>
        {
            Apply();
            return Task.CompletedTask;
        });
        d.Body(Card(Stack(WithFoot(list, paging), controls)));
        Apply();
        if(c.AutoLoad) d.FirstShown(Refresh);
        return d;
    }
}
