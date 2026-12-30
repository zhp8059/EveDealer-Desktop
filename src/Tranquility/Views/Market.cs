namespace Dealer.TQ;
public sealed partial class Market
{
    public record Deal(decimal? Total, decimal? Mean, long Filled, int Orders, decimal? Slippage, decimal? Limit);
    public static Deal Trade(Quote quote, bool buy, long units)
    {
        var book = buy ? quote.Asks : quote.Bids;
        var result = Quote.Match(book, units);
        decimal? top = buy ? quote.Sell : quote.Buy;
        int used = 0;
        long left = units;
        foreach (var entry in book)
        {
            var n = Math.Min(left, entry.VolumeRemain);
            if (n < Math.Min(entry.VolumeRemain, entry.MinVolume) || entry.Price <= 0 || n <= 0)
                continue;
            left -= n;
            used++;
            if (left == 0)
                break;
        }

        var avg = result.Complete / units;
        return new(result.Complete, avg, result.Filled, used, top > 0 ? (buy ? 1 : -1) * (avg / top - 1) * 100 : null, result.Limit);
    }

    public record RatesAt(int Region,long Station,decimal Sales,decimal Broker,decimal Minimum=0);
    internal static decimal? BreakEven(decimal? cost,long quantity,decimal sales,decimal broker,decimal minimum=0,decimal changes=0)
    {
        if(cost==null || quantity<=0 || sales<0 || broker<0 || sales+broker>=1 || minimum<0 || changes<0)return null;
        var target=cost.Value+changes;
        var unit=Math.Max(target/(1-sales-broker),(target+minimum)/(1-sales))/quantity;
        return Math.Ceiling(unit*100)/100;
    }
    internal static decimal? MarginAt(decimal? ask,long units,decimal? cost,decimal sales,decimal broker,decimal minimum,decimal changes)
        =>cost>0 && units>0 && ask>0 ? ListingNet(ask*units,sales,broker,minimum,changes)-cost:null;
    internal static decimal? ListingNet(decimal? revenue,decimal sales,decimal broker,decimal minimum,decimal changes)=>
        revenue is decimal total?total*(1-sales)-Math.Max(total*broker,minimum)-changes:null;
    internal static string[] Candidates(Catalog db,string json,List<string> pending)
    {
        var sets=JsonSerializer.Deserialize<Set[]>(json);
        if(sets==null||sets.Length is <1 or >50)throw new ArgumentException("请选择含 1 至 50 个套装的文件");
        var result=new HashSet<string>();
        foreach(var entry in sets){
            if(entry?.Name==null || entry.Content==null || entry.Name.Trim().Length is 0 or >80 ||
                entry.Name.Any(char.IsControl) || entry.Content.Length>30000)throw new ArgumentException("名称或套装内容无效");
            var items=CheckedList(db,entry.Content,true,200);
            var raw="# "+entry.Name.Trim()+"\n"+string.Join("\n",items.OrderBy(k=>k.Key).Select(x=>$"{x.Key}\t{x.Value}"));
            if(!pending.Contains(raw))result.Add(raw);
        }
        if(result.Count+pending.Count>50)throw new ArgumentException("请先处理候选，队列最多 50 份");
        return result.ToArray();
    }
    public record AlertHit(DateTimeOffset 时间UTC,int 类型,string 物品,int 星域,long 站点,decimal? 买一,decimal? 卖一,string 条件,bool 已读=false,bool 已回落=false,decimal? 买入阈值=null,decimal? 卖出阈值=null)
    {
        public bool 买价回落 {get;init;}
        public bool 卖价回落 {get;init;}
    }
    internal static void MarkRead(List<AlertHit> history,IEnumerable<AlertHit> selected)
    {
        var rows=selected.ToHashSet();
        for(int i=0;i<history.Count;i++)if(rows.Contains(history[i]))history[i]=history[i] with {已读=true};
    }
    public static bool CheckAlert(List<AlertHit> hits,Ping a,Quote q,DateTimeOffset now)
    {
        if(a.暂停)return false;
        bool buy=q.Buy>=a.买单到达,sell=q.Sell<=a.卖单低于;
        bool Trigger(bool bid,bool reached,decimal? current){
            int idx=hits.FindLastIndex(x=>x.类型==a.类型 && x.星域==a.星域 && x.站点==a.站点 &&
                x.买入阈值==a.买单到达 && x.卖出阈值==a.卖单低于 && (x.条件=="买卖均命中" || x.条件==(bid?"买单到达":"卖单低于")));
            if(idx<0 || current==null)return reached;
            var last=hits[idx];
            if(!reached && now>last.时间UTC){
                var changed=bid?last with {买价回落=true}:last with {卖价回落=true};
                hits[idx]=changed with {已回落=changed.条件!="买卖均命中" || changed.买价回落 && changed.卖价回落};
                return false;
            }
            return reached && (last.已回落 || (bid?last.买价回落:last.卖价回落) || (bid?last.买一:last.卖一)!=current ||
                now-last.时间UTC>=TimeSpan.FromMinutes(Math.Clamp(a.间隔分钟,5,1440)));
        }
        buy=Trigger(true,buy,q.Buy);sell=Trigger(false,sell,q.Sell);
        if(!buy&&!sell)return false;
        string why=buy&&sell?"买卖均命中":buy?"买单到达":"卖单低于";
        hits.Add(new(now,a.类型,a.物品,a.星域,a.站点,q.Buy,q.Sell,why,买入阈值:a.买单到达,卖出阈值:a.卖单低于));
        if(hits.Count>300)hits.RemoveRange(0,hits.Count-300);
        return true;
    }
    record Standing(int FromId,string FromType,[property:System.Text.Json.Serialization.JsonPropertyName("standing")]decimal Value);
    public static Dictionary<int,long> SetDelta(Catalog db,string before,string after)
    {
        var saved=CheckedList(db,before,true,200);var next=CheckedList(db,after,true,200);
        return saved.Keys.Union(next.Keys).Where(id=>saved.GetValueOrDefault(id)!=next.GetValueOrDefault(id))
            .ToDictionary(id=>id,id=>next.GetValueOrDefault(id)-saved.GetValueOrDefault(id));
    }
    internal static Dictionary<int,long> MissingSet(Catalog db,string baseline,string candidate)
    {
        var extra=SetDelta(db,baseline,candidate).Where(x=>x.Value>0).ToDictionary();
        if(extra.Count==0)throw new ArgumentException("候选用料已满足，无需补齐");
        return extra;
    }
    internal static Dictionary<int,long> Supplement(Catalog db,string baseline,string candidate)
    {
        var merged=CheckedList(db,baseline,true,200);
        foreach(var (id,n) in CheckedList(db,candidate,true,200))merged[id]=Math.Max(n,merged.GetValueOrDefault(id));
        if(merged.Count>200)throw new ArgumentException("合并后超过 200 种物品");
        return merged;
    }
    internal static string Fingerprint(Catalog db,string raw)=>string.Join(";",CheckedList(db,raw,true,200).OrderBy(x=>x.Key).Select(x=>$"{x.Key}={x.Value}"));
    internal static (string Name,string Content)[] Batch(Catalog db,IEnumerable<string> candidates,IEnumerable<string> names)
    {
        var taken=new HashSet<string>(names,StringComparer.OrdinalIgnoreCase);
        var add=new List<(string,string)>();
        foreach(var raw in candidates){
            if(!raw.StartsWith("# ",StringComparison.Ordinal))continue;
            var name=raw.Split('\n')[0][2..].Trim();
            if(name.Length is 0 or >80 || name.Any(char.IsControl) || !taken.Add(name))continue;
            _=CheckedList(db,raw,true,200);add.Add((name,raw));
        }
        return add.ToArray();
    }
    internal static (decimal Sale,decimal Broker) Npc(int accounting,int relations,decimal faction,decimal corp)
    {
        if(accounting is <0 or >5 || relations is <0 or >5 || faction is <-10 or >10 || corp is <-10 or >10)throw new ArgumentException("请检查角色技能与声望");
        return (7.5m*(1-.11m*accounting),3-.3m*relations-.03m*faction-.02m*corp);
    }
    internal record Set(string Name, string Content)
    {
        public string Alias {get;init;}="";
        public bool Matches(string key)=>Name.Contains(key,StringComparison.OrdinalIgnoreCase)||Alias.Contains(key,StringComparison.OrdinalIgnoreCase);
        public override string ToString() => string.IsNullOrEmpty(Alias)?Name:Name+" · "+Alias;
    }

    record RegionalQuote(string 星域,int ID,decimal? 买一,decimal? 卖一,int? 订单,DateTimeOffset 读取UTC);
    record Personal(long 角色,string 方向,decimal 价格,long 数量,long 位置,string 竞争);
    record Revision(int Id,long 版本,decimal? 体积,decimal? 质量,decimal? 容量,int 每份);
    public record Position(int SolarSystemId,long? StationId,long? StructureId);
    public static string Reach(Order x,Position here,int? jumps,int region,Catalog db)
    {
        if(!db.Systems.TryGetValue(here.SolarSystemId,out var s))return "未知";
        if(s.Region!=region)return "跨星域";
        if(x.Range=="station")return (here.StationId??here.StructureId)==x.LocationId?"同站":"非同站";
        if(x.Range=="region")return "范围内";
        if(jumps==null)return "未知";
        int max=x.Range=="solarsystem"?0:int.TryParse(x.Range,out var n)?n:-1;
        return max<0?"未知":jumps<=max?"范围内":"范围外";
    }
    record Related(long ContractId, string? Title, string Type, decimal? Price, DateTimeOffset DateExpired);
    record Provide(int TypeId, long Quantity, bool IsIncluded);
    public override Desk Create(Context c)
    {
        var db = c.Db;
        var d = new Desk(c, this, "按中英文名、分组或 Type ID 筛选，双击物品查询。全部收起可返回目录。订单按位置统计，历史为所选星域最近完整 UTC 日。");
        d.Tool("五地比价 / 提醒管理", () => Advanced(c));
        int id = 34;
        var stars = c.Watch("market");
        var alarms = c.List<Ping>("market-alarm");
        var sets = c.List<Set>("sets");
        var mainOnly = Check("仅看主站订单", true);
        var regionList = db.Regions.Where(x => x.Key < 11000000).OrderBy(x => x.Value).ToArray();
        var region = Pick(regionList, 137, Array.FindIndex(regionList, x => x.Key == 10000002));
        region.DisplayMemberPath = "Value";
        region.Visibility = Visibility.Collapsed;
        int hub = c.HomeIndex;
        Hub Place() => hub >= 5 ? new(region.Text, ((KeyValuePair<int, string>)region.SelectedItem).Key, 0) : mainOnly.IsChecked == true ? Hub.All[hub] : Hub.All[hub] with
        {
            Station = 0
        };
        var favorites = new StackPanel();
        var buy = Sheet();
        var sell = Sheet();
        var own = Table();
        var history = Table();
        var heading = Col();
        var plot = Chart(232);
        var tick = Small("");
        var status = Small("");
        var quoteSummary = Col();
        var trade = Col();
        var details = Col();
        var notices = Col();
        var amount = Field("1", 91);
        bool buying = true;
        var presets=c.List<RatesAt>("market-rates");
        var broker = Field("0", 53);
        var minimum=Field("0",73);var changes=Field("0",73);
        var fee = Field("0", 53);
        Button watch = null!;
        var range = 365;
        Quote? book = null;
        Day[] series = [];
        var active = Place();
        var name = db.Name(id);
        void Plot()
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var shown = series.Where(x => x.Date >= today.AddDays(-range) && x.Date < today).ToArray();
            Curve(plot, shown);
            tick.Text = $"成交 {shown.Sum(x => (decimal)x.Volume):N0}    加权均价 {Money(Weighted(shown, range))}   ·   {shown.Length} 个成交日";
            history.Show(shown.Reverse().Select(x => new { 日期 = x.Date, 均价 = x.Average, 最低 = x.Lowest, 最高 = x.Highest, 成交量 = x.Volume, 订单 = x.OrderCount }));
        }

        plot.SizeChanged += (_, _) => Plot();
        void Recalc()
        {
            trade.Children.Clear();
            if (book == null)
            {
                trade.Children.Add(Small("读取挂牌后试算"));
                return;
            }

            try
            {
                var units = CountOf(amount);
                var x = Trade(book, buying, units);
                var tax = Percent(fee);
                var b = Percent(broker);
                void FieldLine(string text, string n) => trade.Children.Add(Between(Label(text, 13), Label(n, 13, Dark, true)));
                FieldLine("成交均价", Money(x.Mean));
                FieldLine("消耗挂单", x.Orders + " 笔");
                FieldLine("可成交数量", $"{x.Filled:N0} / {units:N0}");
                FieldLine(buying ? "高于最低卖价" : "低于最高买价", x.Slippage?.ToString("0.##") + " %");
                FieldLine(buying ? "买入花费" : "卖出收入", Money(x.Total));
                FieldLine(buying ? "整单预算" : "扣销售税后", Money(buying && x.Total != null ? units * x.Limit : x.Total * (1 - tax)));
                if(tax+b>=1)throw new ArgumentException("销售税和中介费合计须低于 100%");
                var floor=Num(minimum,0,1000000000000);var extra=Num(changes,0,1000000000000);
                FieldLine("按卖一挂单净额", Money(ListingNet(book.Sell*units,tax,b,floor,extra)));
                if(buying){
                    FieldLine("卖一挂单利润 · 逐档",Money(MarginAt(book.Sell,units,x.Total,tax,b,floor,extra)));
                    FieldLine("卖一挂单利润 · 整单",Money(MarginAt(book.Sell,units,x.Total==null?null:units*x.Limit,tax,b,floor,extra)));
                    FieldLine("逐档保本单价下限",Money(BreakEven(x.Total,units,tax,b,floor,extra)));
                    FieldLine("整单预算保本单价下限",Money(BreakEven(x.Total==null?null:units*x.Limit,units,tax,b,floor,extra)));
                }
                if (x.Total == null)
                    trade.Children.Add(Label("可用深度不足，不显示完整成交额。", 12, Red));
            }
            catch (ArgumentException ex)
            {
                trade.Children.Add(Small(ex.Message));
            }
        }

        foreach (var f in new[]
        {
            amount,minimum,changes,
            broker,
            fee
        }

        )
            f.TextChanged += (_, _) => Recalc();
        void Orders(DataGrid grid, Order[] entries)
        {
            long sum = 0;
            grid.Show(entries.Select(x => new { 单价 = x.Price, 数量 = x.VolumeRemain, 星系 = db.Systems.GetValueOrDefault(x.SystemId)?.Name, 位置 = x.LocationId, 累计 = sum += x.VolumeRemain, 起订 = x.MinVolume, 范围 = x.Range, 到期 = Utc(x.Issued.AddDays(x.Duration)) }));
        }

        buy.AutoGenerateColumns = sell.AutoGenerateColumns = true;
        void Watch()
        {
            watch.Content = stars.Contains(id) ? "★ 已关注" : "☆ 加入关注";
            favorites.Children.Clear();
            foreach (long k in stars)
                favorites.Children.Add(Link(db.Name((int)k), () => d.Run(t => Load((int)k, t))));
        }

        void Toggle()
        {
            if (!stars.Add(id))
                stars.Remove(id);
            Watch();
        }

        void Header()
        {
            var x = db.Items[id];
            heading.Children.Clear();
            heading.Children.Add(Bar(TypeImage(id, 44), Col(Label(name, 19, Dark, true), Small(x.En))));
            heading.Children.Add(Small($"{active.Name}   ·   {db.Regions.GetValueOrDefault(active.Region)}   ·   " + (active.Station == 0 ? "全星域" : "主站")));
            details.Children.Clear();
            details.Children.Add(H("物品资料"));
            details.Children.Add(Label($"{db.Groups.GetValueOrDefault(x.Group)}   ·   ID {id}\n包装体积 {Money(db.Size(id))} m³\n每份 {x.Portion} 件"));
            if (db.Materials.TryGetValue(id, out var mats))
                details.Children.Add(Small("基础回收   " + string.Join("  ", mats.Select(p => db.Name(p.Key) + " × " + p.Value))));
            Watch();
        }

        async Task Load(int item, CancellationToken t)
        {
            if(id!=item)changes.Text="0";
            id = item;
            var previous=active;
            active = id==44992?new("全球 PLEX",19000001,0):Place();
            if(previous.Region!=active.Region||previous.Station!=active.Station||book==null){
                var rates=presets.FirstOrDefault(x=>x.Region==active.Region && x.Station==active.Station);
                minimum.Text=(rates?.Minimum??0).ToString(CultureInfo.InvariantCulture);
                changes.Text="0";
                fee.Text=(rates?.Sales??0).ToString(CultureInfo.InvariantCulture);
                broker.Text=(rates?.Broker??0).ToString(CultureInfo.InvariantCulture);
            }
            name = db.Name(item);
            book = null;
            series = [];
            Plot();
            Header();
            buy.ItemsSource = sell.ItemsSource = own.ItemsSource = null;
            trade.Children.Clear();
            notices.Children.Clear();
            quoteSummary.Children.Clear();
            status.Text = "读取宁静行情…";
            try
            {
                book = await c.Book(id, active, t);
                Orders(sell, book.Asks);
                Orders(buy, book.Bids);
                Recalc();
                foreach (var a in alarms.Where(a => a.类型 == id && a.星域 == active.Region && a.站点 == active.Station))
                    notices.Children.Add(Label(a.暂停?"已暂停":book.Buy >= a.买单到达 || book.Sell <= a.卖单低于 ? "已触发提醒" : $"买 ≥ {Money(a.买单到达)}  卖 ≤ {Money(a.卖单低于)}", 13, Blue));
                series = await c.History(id, active.Region, t);
                Plot();
            }
            finally
            {
                var now = DateOnly.FromDateTime(DateTime.UtcNow);
                var last = series.LastOrDefault(v => v.Date < now);
                var before = series.LastOrDefault(v => v.Date == last?.Date.AddDays(-30));
                decimal? spread = book?.Sell > 0 ? (book.Sell - book.Buy) / book.Sell * 100 : null;
                decimal? change = before?.Average > 0 ? (last?.Average / before.Average - 1) * 100 : null;
                StackPanel Cell(string head, string value, string color = Dark) => Col(Small(head), Label(value, 16, color, true));
                quoteSummary.Children.Add(Strip(Cell("最低卖价", Compact(book?.Sell), Red), Cell("最高买价", Compact(book?.Buy), Green), Cell("价差", spread?.ToString("0.#'%'") ?? "—"), Cell("最新日成交", Compact(last?.Volume)), Cell("30 日涨跌", change?.ToString("0.#'%'") ?? "—")));
                status.Text = book == null ? "订单读取失败" : $"订单 {book.Asks.Length + book.Bids.Length:N0} 笔   ·   查询于 {Utc(DateTimeOffset.UtcNow)} UTC";
            }
        }

        d.Commands.Children.Add(d.Do("命中记录",()=>{
            var list=c.List<AlertHit>("market-hits");var g=Table();
            var unread=Check("只看未读");var here=Check("仅当前物品");var local=Check("仅当前地点");var count=Small("");
            void ShowHits(){
                g.Show(list.Where(x=>(unread.IsChecked!=true||!x.已读) && (here.IsChecked!=true||x.类型==id) && (local.IsChecked!=true || x.星域==Place().Region && x.站点==Place().Station)).Reverse());
                count.Text=$"未读 {list.Count(x=>!x.已读)} / {list.Count}";
            }
            local.Click+=(_,_)=>ShowHits();unread.Click+=(_,_)=>ShowHits();here.Click+=(_,_)=>ShowHits();ShowHits();
            d.Drawer("行情提醒 · 最近 300 条",Stack(g,Bar(count,unread,here,local,d.Do("标记所选已读",()=>{MarkRead(list,g.SelectedItems.OfType<AlertHit>());ShowHits();}),
                d.Do("当前结果已读",()=>{MarkRead(list,g.Items.OfType<AlertHit>());ShowHits();}),d.Do("刷新记录",ShowHits)),Small("监控期间每五分钟检查。同一地点、相同触发价格与方向按各条间隔去重。买卖两侧独立判断，任一侧回落后再命中可立即提醒，缺价不重置。")),890);
        }));
        void Alarm()
        {
            var a = alarms.Find(x => x.类型 == id && x.站点 == active.Station && x.星域 == active.Region);
            var lo = Field(a?.买单到达?.ToString(CultureInfo.InvariantCulture) ?? "");
            var hi = Field(a?.卖单低于?.ToString(CultureInfo.InvariantCulture) ?? "");
            var muted=Check("暂停此提醒",a?.暂停==true);var cooldown=Field((a?.间隔分钟??60).ToString(),64);
            d.Drawer("价格提醒", Col(H(name), Bar("买一 ≥", lo, "卖一 ≤", hi),Bar("重复提醒间隔 5 至 1440 分钟",cooldown,muted), Small("程序启动后恢复当前角色提醒，每 5 分钟检查。触发时显示在主窗底部。清空后保存可移除。"), d.Do("保存提醒", () =>
            {
                decimal? buyAt = lo.Text.Trim() == "" ? null : Num(lo);
                decimal? sellAt = hi.Text.Trim() == "" ? null : Num(hi);
                var minutes=(int)CountOf(cooldown,5,1440);
                if (a != null)
                    alarms.Remove(a);
                if (buyAt != null || sellAt != null)
                    alarms.Add(new(id, active.Region, active.Station, name, buyAt, sellAt,muted.IsChecked==true,minutes));
                d.CloseSheet();
                notices.Children.Clear();
                c.Save?.Invoke(c);
                notices.Children.Add(Small(buyAt == null && sellAt == null ? "已移除" : "已保存，刷新后检查"));
            }, true)), 540, true);
        }

        void Sets()
        {
            var menu = new ListBox
            {
                Margin = new(5)
            };
            var title = Field("", 140);
            var text = Lines("", 150);
            var qty = Field("1", 58);
            var parts = Table();
            var total = Big();
            var alias=Field("",116,"本机别名");var filter=SearchBox("套装名或别名",180);
            void Refresh() => menu.ItemsSource = sets.Where(x=>x.Matches(filter.Text.Trim())).ToArray();
            filter.TextChanged+=(_,_)=>Refresh();
            Refresh();
            menu.SelectionChanged += (_, _) =>
            {
                if (menu.SelectedItem is Set s)
                {
                    alias.Text=s.Alias;
                    title.Text = s.Name;
                    text.Text = s.Content;
                }
            };
            void Reset()
            {
                total.Text = "—";
                parts.ItemsSource = null;
            }

            text.TextChanged += (_, _) => Reset();
            qty.TextChanged += (_, _) => Reset();
            Dictionary<int, long> Want()
            {
                var n = CountOf(qty);
                return CheckedList(db, text.Text, true, 200).ToDictionary(x => x.Key, x => checked(x.Value * n));
            }

            var incoming=c.List<string>("market-review");
            var pending=Pick(incoming.Select((x,i)=>$"候选 {i+1} · "+x.Split('\n')[0].Trim()).ToArray(),174);
            void SyncQueue(){
                pending.ItemsSource=incoming.Select((x,i)=>$"候选 {i+1} · "+x.Split('\n')[0].Trim()).ToArray();
                pending.SelectedIndex=incoming.Count-1;
            }
            pending.SelectionChanged+=(_,_)=>{if(pending.SelectedIndex>=0){alias.Clear();text.Text=incoming[pending.SelectedIndex];
                title.Text=text.Text.StartsWith("# ")?text.Text.Split('\n')[0][2..].Trim():"";}};
            if(incoming.Count>0)text.Text=incoming[0];
            void Adopt(){
                var known=sets.Select(x=>Fingerprint(db,x.Content)).ToHashSet();
                var batch=Batch(db,incoming,sets.Select(x=>x.Name)).Where(x=>known.Add(Fingerprint(db,x.Content))).ToArray();
                if(batch.Length==0)throw new ArgumentException("没有可新增的具名套装，重名、相同用料或未命名的候选已保留");
                foreach(var entry in batch){sets.Add(new(entry.Name,entry.Content));incoming.Remove(entry.Content);}
                title.Clear();text.Clear();SyncQueue();Refresh();d.Say($"新增 {batch.Length} 套，保留 {incoming.Count} 个候选");
            }
            d.Drawer("物品套装", Split(Stack(menu, Bar(H("我的套装"),filter),d.Do("复制套装原文",()=>{_=Want();d.Copy(text.Text);}),d.Do("导出已存套装",()=>{
                if(sets.Count==0)throw new ArgumentException("请先保存套装");
                var json=JsonSerializer.Serialize(sets.Select(v=>new Set(v.Name,string.Join("\n",CheckedList(db,v.Content,true,200).Select(x=>$"{x.Key}\t{x.Value}")))));
                _=Candidates(db,json,[]);ExchangeFile.Save("行情套装",json);
            }),d.Do("从文件加入候选",()=>{
                if(ExchangeFile.Open(1500000) is not {} data)return;
                var added=Candidates(db,data,incoming);incoming.AddRange(added);SyncQueue();
                d.Say($"校验通过，加入 {added.Length} 个候选，逐份确认后保存。");
            }),d.Do("检查剪贴板候选",()=>{var raw=Clipboard.GetText();_=CheckedList(db,raw,true,200);
                if(raw.Length>30000||incoming.Count>=50)throw new ArgumentException("每份最多 3 万字，候选最多 50 份");
                if(!incoming.Contains(raw))incoming.Add(raw);SyncQueue();pending.SelectedIndex=incoming.IndexOf(raw);text.Text=raw;title.Clear();d.Say("请核对内容，命名保存后从候选移除。");
            }),pending,d.Do("采纳无重名或重复用料的套装",Adopt),d.Do("与所选套装比较",()=>{
                if(menu.SelectedItem is not Set existing || pending.SelectedIndex<0)throw new ArgumentException("请选本地套装和候选");
                var raw=incoming[pending.SelectedIndex];var delta=SetDelta(db,existing.Content,raw);
                parts.Show(delta.Select(x=>new{物品=db.Name(x.Key),新增=Math.Max(0,x.Value),减少=Math.Max(0,-x.Value)}));
                total.Text=existing.Name+" → 所选候选 · 差异 "+delta.Count+" 种";
            }),d.Do("复制待补物料",()=>{
                if(menu.SelectedItem is not Set existing || pending.SelectedIndex<0)throw new ArgumentException("请选本地套装和候选");
                d.Copy(Manifest.Text(db,MissingSet(db,existing.Content,incoming[pending.SelectedIndex])));
            }),d.Do("按较大数量合并到草稿",()=>{
                if(menu.SelectedItem is not Set existing || pending.SelectedIndex<0)throw new ArgumentException("请选本地套装和候选");
                var merged=Supplement(db,existing.Content,incoming[pending.SelectedIndex]);
                text.Text=Manifest.Text(db,merged);title.Clear();
                total.Text="已逐项取两份中较大数量，请另填名称再保存。原套装和候选均保留。";
            }),d.Do("驳回所选候选",()=>{if(pending.SelectedIndex>=0){incoming.RemoveAt(pending.SelectedIndex);text.Clear();SyncQueue();}})), Stack(parts, Bar("套装名", title, alias, d.Do("保存同名套装", () =>
            {
                var k = title.Text.Trim();
                if (k == "")
                    throw new ArgumentException("请输入名称");
                _ = Want();
                if(alias.Text.Trim().Length>60)throw new ArgumentException("别名最多 60 字");
                sets.RemoveAll(x => x.Name == k);
                sets.Add(new(k, text.Text){Alias=alias.Text.Trim()});
                if(incoming.Remove(text.Text))SyncQueue();
                Refresh();
            }), d.Do("加入当前物品", () => text.AppendText("\n" + name + " 1"))), text, Bar("套数", qty, d.Go("散买估值", async ct =>
            {
                var all = Want();
                var prices = await c.Books(all.Keys, active, ct);
                total.Text = "散买 " + Compact(Economy.Value(all, prices, 4)) + "  ·  即售 " + Compact(Economy.Value(all, prices, 3));
                parts.Show(all.Select(p => new { 物品 = db.Name(p.Key), 单套 = p.Value / CountOf(qty), 总数量 = p.Value, 散买 = Quote.Match(prices[p.Key].Asks, p.Value).Complete }));
            }, true), d.Do("复制多买", () => d.Copy(Manifest.Text(db, Want())))), total), .26), 970, true);
        }

        void Regions()
        {
            var grid=Table();
            var info=Small("只比较各地，不把分散订单合成可成交深度。可随时停止。");
            var quotes=new List<RegionalQuote>();
            d.Drawer("跨星域行情 · "+name,Stack(grid,Bar(d.Go("汇总全部星域",async t=>{
                quotes.Clear();grid.ItemsSource=null;
                foreach(var area in id==44992 ? new[]{KeyValuePair.Create(19000001,"全球 PLEX")} : regionList)
                {
                    info.Text=$"正在读取 {area.Value} · 完成 {quotes.Count}";
                    try
                    {
                        var q=await c.Book(id,new(area.Value,area.Key,0),t);
                        quotes.Add(new(area.Value,area.Key,q.Buy,q.Sell,q.Bids.Length+q.Asks.Length,DateTimeOffset.UtcNow));
                    }
                    catch(System.Net.Http.HttpRequestException ex)when((int?)ex.StatusCode==404)
                    { quotes.Add(new(area.Value,area.Key,null,null,null,DateTimeOffset.UtcNow)); }
                    grid.Show(quotes.OrderBy(x=>x.卖一??decimal.MaxValue));
                }
                info.Text=$"已读 {quotes.Count} 个星域 · 最高买 {Money(quotes.Max(x=>x.买一))} · 最低卖 {Money(quotes.Min(x=>x.卖一))} · 各区时间不同步";
            },true),info)),905);
        }
        void Structure()
        {
            var field=Field("",166);
            var grid=Table();
            var note=Small("仅查询授权角色有权访问的建筑。");
            d.Drawer("私有建筑订单",Stack(grid,Bar("建筑 ID",field,d.Go("读取盘口",async t=>{
                var site=CountOf(field,1,long.MaxValue);
                var orders=await c.Api.All<Order>($"markets/structures/{site}",t,c.Active,"esi-markets.structure_markets.v1");
                var subset=orders.Where(x=>x.TypeId==id && x.LocationId==site).ToArray();
                if(subset.DistinctBy(x=>x.OrderId).Count()!=subset.Length)throw new ArgumentException("订单分页变化，请重试");
                var q=Quote.From(subset,site);
                var qty=CountOf(amount);
                note.Text=$"{name} × {qty} · 即买预算 {Money(Quote.Match(q.Asks,qty).Budget)} · 即卖 {Money(Quote.Match(q.Bids,qty).Complete)}";
                grid.Show(q.Asks.Concat(q.Bids).Select(x=>new{方向=x.IsBuyOrder?"买":"卖",单价=x.Price,数量=x.VolumeRemain,起订=x.MinVolume,订单=x.OrderId,范围=x.Range}));
            })),note),795);
        }
        async Task Own(CancellationToken t)
        {
            var result=new List<Personal>();
            foreach(var member in c.Members.Length==0 ? new[]{c.Active}:c.Members)
            {
                var mine=await c.Api.All<Order>($"characters/{member.Id}/orders",t,member,"esi-markets.read_character_orders.v1");
                foreach(var x in mine.Where(x=>x.TypeId==id))
                {
                    var same=(x.IsBuyOrder?book?.Bids:book?.Asks)?.Where(o=>o.LocationId==x.LocationId).ToArray();
                    var best=same?.FirstOrDefault();
                    result.Add(new(member.Id,x.IsBuyOrder?"买":"卖",x.Price,x.VolumeRemain,x.LocationId,
                        best==null?"站点未核":(x.IsBuyOrder?x.Price<best.Price:x.Price>best.Price)?"已被压价":"同站领先或并列"));
                }
            }
            own.Show(result);
        }
        void More()
        {
            var grid=Table();
            var note=Small("跳数按最短星门路线，仅校验收购范围。实际交付需要核对站点权限。");
            var faction=Field("",60);var corp=Field("",60);var at=active.Station;
            async Task SetRates(CancellationToken t)
            {
                if(!db.Stations.ContainsKey(at) || active.Station!=at)throw new ArgumentException("请重新选定 NPC 空间站");
                var skill=await Training.Levels(c,t);
                if(active.Station!=at)throw new ArgumentException("站点已变化，请重新读取");
                var a=skill.GetValueOrDefault(16622);var b=skill.GetValueOrDefault(3446);
                if(string.IsNullOrWhiteSpace(faction.Text)||string.IsNullOrWhiteSpace(corp.Text))throw new ArgumentException("请先核对两项声望");
                var rates=Npc(a,b,Num(faction,-10,10),Num(corp,-10,10));
                fee.Text=rates.Sale.ToString(CultureInfo.InvariantCulture);broker.Text=rates.Broker.ToString(CultureInfo.InvariantCulture);
                note.Text=$"会计学 {a} / 经纪人关系 {b} · NPC 销售税 {fee.Text}% · 中介 {broker.Text}%，建筑费率须手填。";
            }
            d.Drawer("订单可达性与税率",Stack(grid,Bar(d.Go("从角色位置核对",async t=>{
                var here=await Reports.Self<Position>(c,"location","esi-location.read_location.v1",t);
                var q=await c.Book(id,active with {Station=0},t);
                var distance=new Dictionary<int,int?>();
                grid.Show(q.Bids.Select(x=>{
                    if(!distance.TryGetValue(x.SystemId,out var jumps))
                    {
                        var path=db.Route(here.SolarSystemId,x.SystemId);
                        distance[x.SystemId]=jumps=path.Length==0?null:path.Length-1;
                    }
                    return new{收购价=x.Price,地点=x.LocationId,星系=db.Systems.GetValueOrDefault(x.SystemId)?.Name,跳数=jumps,范围=x.Range,当前位置=Reach(x,here,jumps,active.Region,db)};
                }));
            }),d.Go("读取声望并计算税率",async t=>{
                corp.Clear();faction.Clear();
                if(!db.Stations.ContainsKey(active.Station))throw new ArgumentException("请先选定 NPC 空间站");
                var station=(await c.Api.Read<JsonElement>($"universe/stations/{active.Station}",t)).Data;
                if(!station.TryGetProperty("owner",out var owner))throw new ArgumentException("空间站未返回所有者，请手填");
                var company=(await c.Api.Read<JsonElement>($"corporations/{owner.GetInt32()}",t)).Data;
                var rows=await Reports.Self<Standing[]>(c,"standings","esi-characters.read_standings.v1",t);
                string Lookup(string kind,int key)=>rows.FirstOrDefault(x=>x.FromType==kind && x.FromId==key && x.Value is >=-10 and <=10)?.Value.ToString(CultureInfo.InvariantCulture)??"";
                corp.Text=Lookup("npc_corp",owner.GetInt32());
                faction.Text=company.TryGetProperty("faction_id",out var f)?Lookup("faction",f.GetInt32()):"";
                if(corp.Text==""||faction.Text==""){note.Text="未返回的声望已留空，请核对后手填。";return;}
                await SetRates(t);
            }),"势力声望",faction,"军团声望",corp,d.Go("带入 NPC 技能税率",SetRates)),note),940);
        }
        var versions=c.List<Revision>("sde-changes");
        void Compare()
        {
            var item=db.Items[id];
            if(!versions.Any(x=>x.Id==id && x.版本==db.Build))
                versions.Add(new(id,db.Build,item.Volume,item.Mass,item.Capacity,item.Portion));
            var table=Table();table.Show(versions.Where(x=>x.Id==id).OrderByDescending(x=>x.版本));
            d.Drawer("已查版本 · "+name,Stack(table,Small("首次查看建立基线。不同欧服 SDE 版本在本机分别记录。")),750);
        }
        d.Commands.Children.Add(d.Do("全部星域",Regions));
        d.Commands.Children.Add(d.Do("建筑盘口",Structure));
        d.Commands.Children.Add(d.Do("范围与税率",More));
        d.Commands.Children.Add(d.Do("属性版本",Compare));
        void RelatedList()
        {
            var grid = Table();
            var page = Field("1", 65);
            var n = Small("每次核对 20 份，每页为按合同号排序的一批。覆盖所选星域所有 ESI 页。");
            d.Drawer("相关公开合同 · " + name, Stack(grid, Bar("批次", page, d.Go("核对明细", async t =>
            {
                var offers = (await c.Api.All<Related>($"contracts/public/{Place().Region}",t)).Where(x => x.Type != "courier" && x.DateExpired > DateTimeOffset.UtcNow).OrderBy(x => x.ContractId).ToArray();
                var batch = offers.Skip(((int)CountOf(page, 1, 5000) - 1) * 20).Take(20);
                var rows = new List<Related>();
                int i = 0, expired = 0;
                foreach (var offer in batch)
                {
                    try
                    {
                        var contents = await c.Api.All<Provide>($"contracts/public/items/{offer.ContractId}", t);
                        if (contents.Any(x => x.IsIncluded && x.TypeId == id))
                            rows.Add(offer);
                        i++;
                    }
                    catch (System.Net.Http.HttpRequestException ex)when ((int? )ex.StatusCode is 204 or 404)
                    {
                        expired++;
                    }
                }

                grid.Show(rows);
                n.Text = $"本批核对 {i} 份，失效 {expired} 份，匹配 {rows.Count} 份，共 {offers.Length} 份可核。";
            }, true)), n), 740);
        }

        watch = d.Do("☆ 加入关注", () => Toggle());
        var controls = Bar(Chips(["吉他", "艾玛", "多迪谢", "伦斯", "赫克", "指定星域"], j =>
        {
            hub = j;
            region.Visibility = j == 5 ? Visibility.Visible : Visibility.Collapsed;
            mainOnly.IsEnabled = j != 5;
            d.Run(t => Load(id, t));
        }, hub), mainOnly, region, watch, d.Do("设置价格提醒", Alarm), d.Do("物品套装", Sets), d.Do("相关公开合同", RelatedList), d.Do("跨区货架",()=>Contracts.Index(d,c,Place().Region,id)), d.Go("刷新", t => Load(id, t)));
        region.SelectionChanged += (_, _) => d.Run(t => Load(id, t));
        mainOnly.Click += (_, _) => d.Run(t => Load(id, t));
        var chart = Col(Between(H("价格历史"), Chips(["7 天", "30 天", "90 天", "1 年"], n =>
        {
            range = new[]
            {
                7,
                30,
                90,
                365
            }[n];
            Plot();
        }, 3)), tick, plot);
        var orders = Split(Stack(sell, Label("卖单 · 低 → 高", 14, Red, true)), Stack(buy, Label("买单 · 高 → 低", 14, Green, true)), .5);
        orders.Height = 362;
        history.Height = 320;
        own.Height = 140;
        var mid = Scroll(Col(heading, status, quoteSummary, chart, orders, H("每日成交"), history));
        var side = Scroll(Col(H("即时成交试算"), Bar(Chips(["立即买入", "立即卖出"], i =>
        {
            buying = i == 0;
            Recalc();
        }), amount), trade, H("税费"), Bar("销售税 %", fee, "中介费 %", broker),Bar("最低中介费",minimum,"改价累计",changes), d.Do("记住当前位置税率",()=>{
            var saleRate=Num(fee,0,100);var commission=Num(broker,0,100);
            if(saleRate+commission>=100)throw new ArgumentException("合计税费应低于 100%");
            var floor=Num(minimum,0,1000000000000);
            presets.RemoveAll(x=>x.Region==active.Region&&x.Station==active.Station);
            presets.Add(new(active.Region,active.Station,saleRate,commission,floor));if(c.Save?.Invoke(c)==false)throw new ArgumentException("税率只在本次运行有效，未能写入本机存档");
            d.Say($"已保存星域 {active.Region} · "+(active.Station==0?"全区":$"站点 {active.Station}")+" 的试算费率。");
        }),Small("两项固定金额单位为 ISK。最低费随地点保存。改价费填本笔累计实际费用，切换物品清零。即卖只扣销售税。"), Between(H("我的订单"), d.Go("全部角色",Own)), own, Between(H("价格提醒"), Link("新建", Alarm)), notices, details));
        var cols = Strip(new Border(), Card(mid), Card(side));
        cols.ColumnDefinitions[0].Width = new(292);
        cols.ColumnDefinitions[2].Width = new(320);
        var watches = Scroll(favorites);
        watches.MaxHeight = 108;
        var directory=MarketDirectory.Quotes(c,key=>d.Run(t=>Load(key,t)));
        var browse=WithFoot(directory,Col(Small("我的关注"),watches));
        var left=Card(browse,6,"#EFF5FB");
        cols.Children.RemoveAt(0);
        cols.Children.Add(left);
        var toggle=new Button{Content="‹",ToolTip="收起市场目录",Padding=new(6,2,6,2),Margin=new(3,4,3,4),
            Background=Ink("#F0F5FD"),BorderBrush=Ink("#D3DFEE"),Foreground=Ink("#164882")};
        toggle.Click+=(_,_)=>{
            bool show=left.Visibility!=Visibility.Visible;
            cols.ColumnDefinitions[0].Width=new(show?292:0);
            left.Visibility=show?Visibility.Visible:Visibility.Collapsed;
            toggle.Content=show?"‹":"›";toggle.ToolTip=show?"收起市场目录":"展开市场目录";
        };
        controls.Children.Add(toggle);
        Header();
        d.Body(cols, Card(controls, 5));
        if(c.AutoLoad) d.FirstShown(t => Load(id, t));
        return d;
    }
}
