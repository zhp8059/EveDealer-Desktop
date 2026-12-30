namespace Dealer.TQ;
public sealed partial class Refining
{
    internal static decimal? PackedNet(Sale row,decimal perM3)
    {
        if(perM3<0)throw new ArgumentException("压缩费不能为负");
        return row.Net[2]-(perM3==0?0:row.Volumes[0]*perM3);
    }
    internal static decimal?[] SplitFee(decimal?[] amounts,decimal fee)
    {
        if(fee<0)throw new ArgumentException("整批费用不得为负");
        var result=new decimal?[amounts.Length];
        var positive=amounts.Select((v,i)=>(v,i)).Where(x=>x.v>0).ToArray();
        decimal total=positive.Sum(x=>x.v!.Value);
        decimal assigned=0;
        for(int i=0;i<positive.Length;i++){
            var (amount,index)=positive[i];
            var share=i==positive.Length-1?fee-assigned:decimal.Floor(fee*(amount!.Value/total)*100)/100;
            result[index]=amount-share;assigned+=share;
        }
        return result;
    }
    internal static decimal? Payout(IEnumerable<decimal?> amounts,decimal fee)
    {
        if(fee<0)throw new ArgumentException("整批费用不得为负");
        var known=amounts.OfType<decimal>().ToArray();
        return known.Length==0?null:known.Sum()-fee;
    }
    public record Sale(int Id, long Units, Reprocessed Batch, decimal? [] Net, decimal? [] Volumes)
    {
        public int? Locked { get; set; }
        public int Best => Locked ?? Optimum;
        public int Optimum => Enumerable.Range(0, 4).Where(i => Net[i].HasValue).OrderByDescending(i => Net[i]).DefaultIfEmpty(-1).First();
        public decimal? Value => Best < 0 ? null : Net[Best];
        public decimal? PerM3 => Volumes[0] > 0 ? Value / Volumes[0] : null;
    }

    static readonly string[] Ways = ["直接卖", "精炼后卖", "压缩后卖", "军团收购"];
    static int Compressed(Catalog db, int id) => db.Compressed.TryGetValue(id, out int packed) && db.Items[packed].Portion == db.Items[id].Portion && db.Items[id].Category == 25 ? packed : 0;
    public record Rule(int 类型,string 物品,decimal 收购百分比,long 最小批量=0,long 最大批量=0,decimal? 固定单价=null)
    {
        public string Terms => (固定单价 is decimal price?FormattableString.Invariant($"={price}"):FormattableString.Invariant($"{收购百分比}%"))+(最小批量==0&&最大批量==0?"":$"@{最小批量}-{最大批量}");
        public bool Accepts(long units)=> (固定单价??收购百分比)>0&&units>=最小批量&&(最大批量==0||units<=最大批量);
    }
    internal record Revision(int 类型,string 物品,string 现行,string 拟合并,string 变化);
    internal static IEnumerable<Revision> CompareRules(IEnumerable<Rule> existing,IEnumerable<Rule> incoming)
    {
        var current=existing.ToDictionary(x=>x.类型);
        foreach(var row in incoming){
            var prior=current.GetValueOrDefault(row.类型)?.Terms;
            yield return new(row.类型,row.物品,prior??"默认",row.Terms,prior==row.Terms?"不变":prior==null?"新增":row.Terms.StartsWith("0%")?"改为拒收":"替换");
        }
    }
    public static Rule[] ReadRules(Catalog db,string text)
    {
        if(text.Length>100000)throw new ArgumentException("规则清单过长");
        var items=new Dictionary<int,Rule>();
        foreach(var line in text.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
        {
            var cut=line.LastIndexOfAny([' ','\t']);
            var item=cut>0?db.Find(line[..cut].Trim()):null;
            var fields=line[(cut+1)..].Split('@');
            long min=0,max=0;
            if(fields.Length>1){
                var range=fields[1].Split('-');
                if(fields.Length!=2 || range.Length!=2 || !long.TryParse(range[0],out min)||!long.TryParse(range[1],out max)||
                    min<0 || max<0 || (max!=0 && max<min))throw new ArgumentException("批量格式示例 85%@100-5000，最大值 0 表示不限");
            }
            bool fixedPrice=fields[0].StartsWith('=');
            var number=fixedPrice?fields[0][1..]:fields[0].EndsWith('%')?fields[0][..^1]:fields[0];
            if(item==null || !decimal.TryParse(number,System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture,out var rate) || (fixedPrice?rate is <=0 or >1000000000000:rate is <0 or >1000) || !items.TryAdd(item.Id,new(item.Id,item.Name,fixedPrice?0:rate,min,max,fixedPrice?rate:null)))
                throw new ArgumentException("请检查物品、比例或重复项 · "+line);
        }
        if(items.Count==0)throw new ArgumentException("没有可导入的收购规则");
        return items.Values.ToArray();
    }
    public static decimal Offer(IEnumerable<Rule> rules,int id,decimal standard,long? units=null)
    {
        var rule=rules.FirstOrDefault(x=>x.类型==id);
        if(units.HasValue&&rule?.Accepts(units.Value)==false)return 0;
        return (rule?.收购百分比??standard)/100;
    }
    public static Sale Simulate(Catalog db, Reprocessed batch, Dictionary<int, decimal?> rates, decimal fee, decimal freight, decimal buyback,Rule? rule=null)
    {
        if (fee is < 0 or > 1 || freight < 0 || buyback < 0)
            throw new ArgumentException("费用或比例无效");
        int id = batch.Type;
        long n = batch.Units;
        int target = Compressed(db, id);
        var goods = batch.Products;
        decimal? [] space = [db.Size(id) * n, Economy.Volume(db, goods), target == 0 ? null : db.Size(target) * n, db.Size(id) * n];
        decimal? Cash(decimal? gross, int way) => gross * (1 - fee) - (freight == 0 ? 0 : space[way] * freight);
        var price = rates.GetValueOrDefault(id);
        return new(id, n, batch, [Cash(price * n, 0), Cash(Processing.Sum(goods, rates), 1), target == 0 ? null : Cash(rates.GetValueOrDefault(target) * n, 2), rule?.固定单价 is decimal manual?(rule.类型==id&&rule.Accepts(n)?manual*n:null):buyback <= 0 ? null : price * n * buyback], space);
    }

    public static int Family(Item t) => t.Group switch
    {
        465 => 2,
        1884 or 1920 or 1921 or 1922 or 1923 => 1,
        4168 or 711 => 3,
        _ => 0
    };
    public override Desk Create(Context c)
    {
        var db = c.Db;
        var d = new Desk(c, this, "粘贴物品或读取机库。矿石价值按每立方米计算，精炼使用完整份数，余料单列。");
        d.Tool("深度与逐项产率", () => Advanced(c));
        var text = Lines("", 157);
        var imported=Lines("",155);
        imported.IsReadOnly=true;
        var added=new HashSet<(long Site,int Type)>();
        var assets = Sheet();
        var location = Pick(Array.Empty<string>(), 196);
        var oreOnly = Check("仅矿石");
        var selected = new HashSet<int>();
        var grid = Sheet();
        var stock = Sheet();
        var sales = Sheet();
        var form = new Processing(c);
        var hub = Pick(Hub.All, 129, c.HomeIndex);
        var source = Pick(Sources, 154);
        var fees = Field("0", 63);
        var ship = Field("0", 83);
        var corp = Field("0", 64);
        Asset[] inspected=[];
        var rules=c.List<Rule>("refinery-buyback");

        var summary = Big();
        var volume = Big();
        var option = H("精炼参数");
        var sideTitle = H("参与精炼");
        var totals = Col();
        var ranking = Col();
        var extras = new StackPanel
        {
            Visibility = Visibility.Collapsed
        };
        var actions = Bar();
        var nav = Bar();
        var filter = Pick(new[] { "全部建议", "直接卖", "精炼后卖", "压缩后卖", "军团收购", "暂无报价" }, 137);
        var saleInfo = Small("");
        var note = Small("未载入机库");
        var entry = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        Sale[] rows = [];
        var salePanel = Card(Stack(sales, H("出售方案对比"), totals));
        var orePanel = Scroll(ranking);
        var stage = new Grid();
        var quotes = new Dictionary<int, decimal?>();
        int state = 0;
        bool editing = true;
        var inventory = new Dictionary<long, Dictionary<int, long>>();
        var invSelected = new HashSet<int>();
        var input = Sidebar(Card(Scroll(Col(Between(H("粘贴物品"), Bar(d.Do("粘贴", () => text.Text = Clipboard.GetText()), d.Do("清空", () => text.Clear()))), text, Between(H("机库清单"),d.Do("清空机库",()=>{added.Clear(); Sync();})),imported,Small("手填量与机库量相加。跨站合并按已运到一起计算，重读只更新机库。")))), Card(assets), 510);
        var outputPanel = Sidebar(Card(Stack(grid, Between(Bar(Col(Small("产物估价"), summary), Col(Small("体积 m³"), volume)), d.Do("复制精炼产物", () => d.Copy(Manifest.Text(db, Products())))))), Card(Stack(stock, sideTitle, Bar(d.Do("仅选矿石",()=>SelectSet(true)),d.Do("全选",()=>SelectSet(false)),d.Go("合并逐档",Depth)))), 420);
        Dictionary<int, long> Products() => Economy.Merge(rows.Where(x => selected.Contains(x.Id)).SelectMany(x => x.Batch.Products));
        void SelectSet(bool ore) { selected.Clear(); selected.UnionWith(rows.Where(x=>!ore || db.Items[x.Id].Category==25).Select(x=>x.Id)); stock.Show(rows); ProductTable(); }
        void ProductTable()
        {
            var items = Products();
            var values = items.Select(x => new Output(x.Key, x.Value, x.Value * quotes.GetValueOrDefault(x.Key))).OrderByDescending(x => x.Value).ToArray();
            var known = values.Sum(x => x.Value ?? 0);
            grid.Show(values);
            summary.Text = values.All(x => x.Value == null) ? "—" : Compact(known) + (values.Any(x => x.Value == null) ? " · 已知" : "");
            volume.Text = Compact(Economy.Volume(db, items));
            sideTitle.Text = $"参与精炼的 {selected.Count} / {rows.Length} 种";
        }

        void ShowSales()
        {
            sales.Show(rows.Where(x => filter.SelectedIndex == 0 || x.Best == (filter.SelectedIndex == 5 ? -1 : filter.SelectedIndex - 1)).OrderBy(x => x.Best).ThenByDescending(x => x.Value));
        }

        filter.SelectionChanged += (_, _) => ShowSales();
        void Update()
        {
            ProductTable();
            stock.Show(rows);
            Reprice();
            totals.Children.Clear();
            var all = new[]
            {
                -1,
                0,
                1,
                2,
                3
            }.Where(i => i != 3 || Num(corp) > 0 || rules.Any(x=>x.收购百分比>0 || x.固定单价!=null)).Select(i =>
            {
                var valued = rows.Where(x => (i < 0 ? x.Optimum<0 ? null : x.Net[x.Optimum] : x.Net[i]).HasValue).ToArray();
                var sum = valued.Sum(x => (i < 0 ? x.Optimum<0 ? null : x.Net[x.Optimum] : x.Net[i])!.Value);
                return new
                {
                    Title = i < 0 ? "逐项最优" : Ways[i],
                    Count = valued.Length,
                    Total = valued.Length == 0 ? (decimal? )null : sum,
                    Vol = Manifest.Total(valued.Select(x => x.Volumes[i < 0 ? x.Optimum : i]))
                };
            }).ToArray();
            decimal max = all.Select(x => x.Total ?? 0).DefaultIfEmpty().Max();
            foreach (var x in all)
                totals.Children.Add(Split(H(x.Title), Split(Col(Meter(x.Total, max, x.Title == "逐项最优" ? Blue : "#AAB9C4"), Small($"运输 {Compact(x.Vol)} m³   ·   {rows.Length - x.Count} 种未计入")), Label(Compact(x.Total), 17, Dark, true), .8), .15));
            saleInfo.Text = "各行按参考价估算，逐项最优只比较有价方案。军团收购假设本地交付，余料不计价。";
        }

        grid.Cell<Output>("产物", -1, x => TypeCell(db, x.Id));
        grid.TextCol("数量", "Quantity", 94, "#,##0");
        grid.Cell<Output>("价值占比", -1, x => Meter(x.Value, grid.Items.OfType<Output>().Select(t => t.Value ?? 0).DefaultIfEmpty().Max()));
        grid.Cell<Output>("估值", 100, x => Label(Compact(x.Value)), "Value");
        stock.Toggle<Sale>("选", x => selected.Contains(x.Id), (x, v) =>
        {
            if (v)
                selected.Add(x.Id);
            else
                selected.Remove(x.Id);
            ProductTable();
        }, null, 45);
        stock.Cell<Sale>("物品", -1, x => TypeCell(db, x.Id));
        stock.TextCol("数量", "Units", 77);
        stock.Cell<Sale>("余料", 61, x => Small(x.Batch.Remainder.ToString()));
        sales.Cell<Sale>("物品", -1, x => TypeCell(db, x.Id));
        sales.TextCol("数量", "Units", 78);
        for (int i = 0; i < 4; i++)
        {
            int k = i;
            sales.Cell<Sale>(Ways[i], 126, x => Label(x.Net[k] == null && k == 2 && Compressed(db, x.Id) == 0 ? "不可压缩" : Compact(x.Net[k]), 13, x.Best == k ? Blue : Muted, x.Best == k));
        }

        sales.Cell<Sale>("建议", 120, x => Label(x.Best < 0 ? "暂无报价" : Ways[x.Best]+(x.Locked.HasValue?" · 锁定":""), 13, Green, true));
        var path=Pick(Ways,134);
        var chosen=Small("");
        void Reprice()
        {
            var known=rows.Where(x=>x.Value!=null).ToArray();
            chosen.Text=$"当前选择 · 已知 {Compact(known.Sum(x=>x.Value))} ISK · 缺 {rows.Length-known.Length} 种";
            ShowSales();
        }
        async Task Depth(CancellationToken ct)
        {
            var bundle=Economy.Merge(rows.Where(x=>selected.Contains(x.Id)).SelectMany(x=>x.Batch.Products.Append(KeyValuePair.Create(x.Id,x.Batch.Remainder))).Where(x=>x.Value>0));
            if(bundle.Count==0)throw new ArgumentException("请先在精炼产物中选择物品");
            var books=await c.Books(bundle.Keys,(Hub)hub.SelectedItem,ct);
            var detail=Table();
            var view=bundle.Select(x=>{var f=Quote.Match(books[x.Key].Bids,x.Value);return new{产物及余料=db.Name(x.Key),数量=x.Value,成交=f.Filled,未售=x.Value-f.Filled,逐档收入=f.Total,全量=f.Complete};}).ToArray();
            detail.Show(view);
            d.Drawer("合并产物和余料 · 同一买单只消耗一次",Stack(detail,H("全量净收入 "+Compact(Economy.Net(db,bundle,books,3,Percent(fees),Num(ship)))),Small("按勾选原料精炼，余料按原样卖出。深度不足不显示全量净额。")));
        }
        var saleActions = Bar(filter,path,d.Do("锁定所选路径",()=>{
            if(sales.SelectedItem is not Sale x || x.Net[path.SelectedIndex]==null)throw new ArgumentException("请选择可报价的物品和路径");
            x.Locked=path.SelectedIndex; Reprice();
        }),d.Do("恢复最优",()=>{foreach(var x in rows)x.Locked=null;Reprice();}),chosen, d.Do("复制当前组", () => d.Copy(Manifest.Text(db, sales.Items.OfType<Sale>().ToDictionary(x => x.Id, x => x.Units)))), saleInfo);
        ((DockPanel)salePanel.Child).Children.Insert(2, Top(saleActions));
        void ShowState()
        {
            entry.Content = null;
            entry.Content = editing ? input : state == 0 ? outputPanel : state == 1 ? salePanel : orePanel;
            actions.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
            option.Text = editing ? "输入清单" : form.Summary;
        }

        void Reset()
        {
            rows = [];
            selected.Clear();
            stock.ItemsSource = grid.ItemsSource = sales.ItemsSource = null;
            summary.Text = volume.Text = "—";
            totals.Children.Clear();
            ranking.Children.Clear();
            saleInfo.Text = "参数已更改，请重新核算。";
        }

        foreach (var field in new[]
        {
            text,
            fees,
            ship,
            corp
        }

        )
            field.TextChanged += (_, _) => Reset();
        foreach (var box in new[]
        {
            source,
            hub
        }

        )
            box.SelectionChanged += (_, _) => Reset();
        oreOnly.Click += (_, _) => Reset();
        extras.Children.Add(Card(Split(form.Build(Reset), Col(Bar("交易站", hub, "卖出", source), Bar("税费 %", fees, "运费 ISK/m³", ship), Bar("军团收购 %", corp, Small("按所选报价比例")), Small("设施与技能按配置估算。气云使用手填产率，默认比例 0 仅启用已指定的例外。")), .48)));
        d.Commands.Children.Add(d.Do("精炼核对",()=>{
            var table=Table();var list=Table();var item=SearchBox("物品名称或 ID",150);var ratio=Field("0",136);var settlement=Table();
            var packed=Table();var packFee=Field("0",90);var batchFee=Field("0",105);var payment=Small("");
            void Settle(){
                var per=Num(packFee);
                var allocated=SplitFee(rows.Select(x=>x.Net[3]).ToArray(),Num(batchFee));
                packed.Show(rows.Select((x,i)=>{
                    var net=PackedNet(x,per);
                    return new{原料=db.Name(x.Id),件数=x.Units,原体积=x.Volumes[0],压后体积=x.Volumes[2],压缩费用=x.Net[2]==null?null:x.Net[2]-net,
                        扣费后压缩净额=net,比直接出售=net-x.Net[0],分摊后收购净额=allocated[i],比扣费后收购=net-allocated[i],每方压缩费上限=x.Volumes[0]>0?(x.Net[2]-x.Net[0])/x.Volumes[0]:null};
                }));
                var value=Payout(rows.Select(x=>x.Net[3]),Num(batchFee));
                payment.Text=value is decimal n?$"可收部分预计实收 {n:N2} ISK · 未计 {rows.Count(x=>x.Net[3]==null)} 项":"无可计明细";
            }
            Settle();packFee.TextChanged+=(_,_)=>packed.ItemsSource=null;batchFee.TextChanged+=(_,_)=>{packed.ItemsSource=null;payment.Text="费用已更改，请重新核算";};
            settlement.Show(rows.Select(x=>{
                var rule=rules.FirstOrDefault(r=>r.类型==x.Id);
                return new{物品=db.Name(x.Id),数量=x.Units,收购条件=rule?.Terms??corp.Text+"%",预估收购=x.Net[3],
                    状态=x.Net[3]!=null?(rule?.固定单价!=null?"约定单价":"参考报价"):(rule?.固定单价??rule?.收购百分比??Num(corp))==0?"拒收":rule?.Accepts(x.Units)==false?"超出批量":"缺价",
                    压缩物=Compressed(db,x.Id) is >0 and var id?db.Name(id):"无等份配方",压缩后体积=x.Volumes[2],节省体积=x.Volumes[0]-x.Volumes[2]};
            }));
            table.Show(inspected.GroupBy(x=>(x.LocationId,x.TypeId)).Select(g=>new{地点=g.Key.LocationId,物品=db.Name(g.Key.TypeId),数量=g.Sum(x=>x.Quantity),可精炼性=Stock.Eligibility(db,g.Key.TypeId,g.Sum(x=>x.Quantity)),军团条件=rules.FirstOrDefault(x=>x.类型==g.Key.TypeId)?.Terms??corp.Text+"%"}));
            list.Show(rules);
            var changes=Table();changes.Height=145;var paste=Lines("",95);paste.TextChanged+=(_,_)=>changes.ItemsSource=null;paste.ToolTip="每行：物品 ID 或名称 + 空格 + 收购百分比。0 拒收。";
            d.Drawer("精炼核对 · 读取机库后按地点合并",Stack(Tabs(("库存判定",table),("整批交付",Stack(settlement,Bar("整批扣费 ISK",batchFee,d.Do("核算实收",Settle),payment),Bar(d.Do("复制可收购明细",()=>d.Copy(Reports.SerializeRows(rows.Where(x=>x.Net[3]!=null).Select(x=>new{物品=db.Name(x.Id),数量=x.Units,收购金额=x.Net[3]})))),Small($"可计 {rows.Count(x=>x.Net[3]!=null)} 项 · 小计 {rows.Sum(x=>x.Net[3]):N2} ISK · 未计 {rows.Count(x=>x.Net[3]==null)} 项")))),("压缩费对照",Stack(packed,Bar("每原料 m³ 压缩费",packFee,d.Do("试算压缩费",Settle),d.Do("复制试算",()=>d.Copy(Reports.SerializeRows(packed.Items)))),Small("压缩费上限相对直接卖出，负数表示免费也不划算。仅试算，未改动主页建议。收购按正报价金额分摊整批扣费，最后一项补足尾差。"))),("军团例外",list),("批量规则",Col(Small("每行输入物品名称或 ID 与比例。1230 85%@100-5000 表示整批限 100 至 5000 件。最大值 0 不限。1230 =12.5 表示每件固定 12.5 ISK。"),paste,changes,Bar(d.Do("预览规则差异",()=>changes.Show(CompareRules(rules,ReadRules(db,paste.Text)))),
                d.Do("复制全部规则",()=>d.Copy(string.Join("\n",rules.Select(x=>FormattableString.Invariant($"{x.类型}\t{x.Terms}"))))),
                d.Do("校验并合并",()=>{
                    var batch=ReadRules(db,paste.Text).ToDictionary(x=>x.类型);
                    rules.RemoveAll(x=>batch.ContainsKey(x.类型));rules.AddRange(batch.Values);
                    Reset();d.CloseSheet();d.Say($"已合并 {batch.Count} 条规则，含 {batch.Values.Count(x=>x.收购百分比==0 && x.固定单价==null)} 条拒收。请重新计算。");
                },true))))),Bar(item,"比例或 =单价",ratio,d.Do("保存例外",()=>{
                var x=Resolve(db,item);var value=ReadRules(db,$"{x.Id} {ratio.Text.Trim()}").Single();rules.RemoveAll(y=>y.类型==x.Id);
                rules.Add(value);Reset();d.CloseSheet();d.Say("已记录本机规则，重新计算后生效。");
            }),d.Do("移除所选例外",()=>{if(list.SelectedItem is Rule r){rules.Remove(r);Reset();d.CloseSheet();}})),Small("0 拒收，=单价按本机约定结算。可加 @最小量-最大量。整批交付按本次计算数量判断，不拆单。只核对机库和容器内可叠放物资，实际设施服务与交付由游戏确认。")),920);
        }));
        async Task<Sale[]> Price(Dictionary<int, long> items, bool online, CancellationToken token)
        {
            await form.Ready(token);
            var batch = items.Select(x => Economy.Refine(db, x.Key, x.Value, form.Yield(db.Items[x.Key]))).ToArray();
            var ids = items.Keys.Concat(batch.SelectMany(x => x.Products.Keys)).Concat(items.Keys.Select(x => Compressed(db, x))).Where(x => x > 0);
            quotes = online ? await Rates(c, ids, (Hub)hub.SelectedItem, source.SelectedIndex, token) : [];
            return batch.Select(x => Simulate(db, x, quotes, Percent(fees), Num(ship), Offer(rules,x.Type,Num(corp, 0, 1000),x.Units),rules.FirstOrDefault(r=>r.类型==x.Type))).ToArray();
        }

        async Task Run(bool online, CancellationToken token)
        {
            Reset();
            var items = CheckedList(db, text.Text+"\n"+imported.Text).Where(x => oreOnly.IsChecked != true || db.Items[x.Key].Category == 25).ToDictionary();
            if (items.Count == 0)
                throw new ArgumentException("没有符合的物品");
            rows = await Price(items, online, token);
            selected.UnionWith(items.Keys);
            Update();
            editing = false;
            state = 0;
            extras.Visibility = Visibility.Collapsed;
            ShowState();
            d.Say(online ? "行情已核算，切换出售方案查看运费和收入。" : "只计算产物，未请求价格。");
        }

        var candidates=db.Items.Values.Where(x=>x.Listed && x.Volume>0 && x.Portion>0 && (x.Category==25 || x.Group is 4168 or 711) && db.Materials.ContainsKey(x.Id)).ToArray();
        async Task Rank(CancellationToken token)
        {
            var prior = quotes;
            Sale[] data;
            try
            {
                data = await Price(candidates.ToDictionary(x => x.Id, x => (long)Math.Max(1, x.Portion)), true, token);
            }
            finally
            {
                quotes = prior;
            }

            ranking.Children.Clear();
            FrameworkElement View(int family, string title)
            {
                var options = data.Where(x => Family(db.Items[x.Id]) == family).OrderByDescending(x => x.PerM3).ToArray();
                var cards = Col(H(title));
                decimal best = options.Select(x => x.PerM3 ?? 0).DefaultIfEmpty().Max();
                foreach (var x in options)
                    cards.Children.Add(Split(TypeCell(db, x.Id), Split(Meter(x.PerM3, best), Bar(Label(Compact(x.PerM3), 13, Dark, true), Small(x.Best < 0 ? "缺价" : Ways[x.Best])), .38), .41));
                return Card(cards);
            }

            ranking.Children.Add(Small($"每立方米净值 · {source.Text} · {data.Length} 种基础或可压缩矿种。按一个精炼批次试算，未模拟盘口深度。"));
            ranking.Children.Add(Strip(View(0, "小行星矿"), View(1, "月矿"), Col(View(2, "冰矿"), View(3, "气云"))));
            editing = false;
            state = 2;
            ShowState();
        }

        assets.Toggle<KeyValuePair<int, long>>("选", x => invSelected.Contains(x.Key), (x, v) =>
        {
            if (v)
                invSelected.Add(x.Key);
            else
                invSelected.Remove(x.Key);
        });
        assets.Cell<KeyValuePair<int, long>>("物品", -1, x => TypeCell(db, x.Key));
        assets.TextCol("库存", "Value", 93);
        void Inventory()
        {
            invSelected.Clear();
            assets.Show(location.SelectedItem is Depot row ? inventory[row.Id] : new Dictionary<int,long>());
        }

        void Sync()
        {
            var byType=Economy.Merge(added.Select(k=>KeyValuePair.Create(k.Type,inventory[k.Site][k.Type])));
            imported.Text=Manifest.Text(db,byType);
            note.Text=$"{inventory.Count} 处可用 · 已加 {added.Select(k=>k.Site).Distinct().Count()} 处 / {byType.Count} 种。含嵌套货柜，只列足一份且有产物配方的堆叠。";
            Reset();
        }

        void Add(long id,int mode)
        {
            foreach(var key in inventory[id].Keys)
                if(mode==0 || mode==1 && db.Items[key].Category==25 || mode==2 && invSelected.Contains(key))
                    added.Add((id,key));
            Sync();
        }

        var fill=Pick(new[]{"自动填充全部地点矿石","自动填充全部可精炼","只读取，不自动加入"},199);
        var places=Sheet();
        places.Height=145;
        places.RowHeight=48;
        places.Cell<Depot>("地点", -1, x=>Small(x.Name));
        places.Cell<Depot>("矿石",119,x=>d.Do("仅添加矿石",()=>Add(x.Id,1)));
        places.Cell<Depot>("全部",108,x=>d.Do("全部添加",()=>Add(x.Id,0)));
        places.SelectionChanged+=(_,_)=>{ if(places.SelectedItem is Depot p)location.SelectedItem=p; };
        location.SelectionChanged += (_, _) => Inventory();
        var pick = Bar(d.Go("读取机库", async ct =>
        {
            var assets=await c.Assets(ct);
            var next=Stock.Refinable(db,assets);
            inspected=assets;
            ct.ThrowIfCancellationRequested();
            inventory=next;
            var depots=inventory.Keys.Order().Select(id=>new Depot(id,(db.Systems.GetValueOrDefault(db.Stations.GetValueOrDefault(id))?.Name??"未知建筑")+" · "+id)).ToArray();
            added.Clear();
            location.ItemsSource=depots;
            location.SelectedIndex=depots.Length>0?0:-1;
            places.Show(depots);
            if(fill.SelectedIndex!=2)
                foreach(var (id,types) in inventory)
                    foreach(var type in types.Keys)
                        if(fill.SelectedIndex==1 || db.Items[type].Category==25) added.Add((id,type));
            Inventory();
            Sync();
        }), fill);
        var right=(Border)input.Children[1];
        right.Child=null;
        right.Child=Stack(assets, H("从机库选择"),pick,places,
            Bar(location,d.Do("加入所选",()=>{if(location.SelectedItem is Depot p)Add(p.Id,2);}),
            d.Do("移除此地",()=>{if(location.SelectedItem is Depot p)added.RemoveWhere(k=>k.Site==p.Id); Sync();})),note);
        actions.Children.Add(Bar(oreOnly,d.Do("逐行纠错",()=>FixLines(d,db,text)), d.Go("计算精炼", t => Run(true, t), true), d.Go("离线精炼", t => Run(false, t))));
        void Switch(int page)
        {
            state = page;
            editing = rows.Length == 0 && page != 2;
            ShowState();
            if (page == 2 && ranking.Children.Count == 0)
                ranking.Children.Add(Card(Col(H("矿石价值"), Small($"可比较 {candidates.Length} 种。选择全服参考均价可一次读取，买卖单需要逐个类型查询。"), d.Go("读取矿石价值", Rank, true))));
        }

        nav.Children.Add(Chips(["精炼产物", "出售方案", "矿石价值"], Switch));
        nav.Children.Add(Bar(option, d.Do("精炼 / 价格设置", () => extras.Visibility = extras.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible), d.Go("重新核算", t => state == 2 ? Rank(t) : Run(true, t)), d.Do("编辑清单", () =>
        {
            editing = true;
            ShowState();
        })));
        d.Body(WithFoot(entry, actions), Card(nav, 4), extras);
        ShowState();
        return d;
    }

    public record Output(int Id, long Quantity, decimal? Value);
    record Depot(long Id, string Name)
    {
        public override string ToString() => Name;
    }
}
