namespace Dealer.TQ;
public sealed partial class Appraisal
{
    public record Valuation(string 时间,string 金额,string 清单,int 口径,int 站点,string 比例,bool 装配);
    internal static string SharedValue(Catalog db,Valuation v){
        var items=CheckedList(db,v.清单,v.装配);
        // Only exchange the resolved types and quantities. Fitting titles, annotations and pasted links can identify pilots.
        return JsonSerializer.Serialize(v with {时间="",金额="",清单=string.Join("\n",items.Select(x=>$"{x.Key}\t{x.Value}"))});
    }
    public sealed record Detail(int Id, string Category, long Count, decimal? Volume, decimal? Direct, decimal? Processed, Reprocessed Output)
    {
        public bool Included { get; set; } = true;
        public bool Convert { get; set; }
        public decimal? Value => Convert ? Processed : Direct;
        public decimal? Gain => Convert ? Processed - Direct : 0;
        public string Status => Value == null ? "缺价" : Output.Products.Count == 0 ? "不可精炼或不足一份" : Output.Remainder > 0 ? "余料 " + Output.Remainder : "";

        public void Choose(int mode) => Convert = Output.Products.Count > 0 && (mode == 1 || mode == 2 && Processed != null && (Direct == null || Processed > Direct));
    }

    public static Detail[] Compare(Catalog db, Reprocessed[] rows, Dictionary<int, decimal?> rates, decimal ratio)
    {
        if (ratio is <= 0 or > 100)
            throw new ArgumentException("价格比例应大于 0 且不超过 10000%");
        return rows.Select(row => new Detail(row.Type, db.Groups.GetValueOrDefault(db.Items[row.Type].Group, ""), row.Units, db.Size(row.Type) * row.Units, rates.GetValueOrDefault(row.Type) * row.Units * ratio, Processing.Sum(row.Products, rates) * ratio, row)).OrderByDescending(r => r.Direct).ToArray();
    }

    public override Desk Create(Context c)
    {
        var d = new Desk(c, this, "粘贴清单后点击估价。缺价不计入总价，逐项最优按所选参考单价计算。");
        d.Tool("逐档与整单预算", () => Advanced(c));
        var db = c.Db;
        var history=c.List<Valuation>("valuations");
        var input = Lines("", 245);
        var basis = Pick(Sources, 167);
        var hub = Pick(Hub.All, 133, c.HomeIndex);
        var ratio = Field("100.00", 89);
        var fit = Check("装配文本");
        fit.ToolTip="支持 EFT 清单、游戏内装配链接和 DNA，例如 3x fitting:587:2048;1:: 可一次估算三套。EFT 可写 3x [裂谷级, 方案]，数量作用到下一个装配标题之前。导入后核对异常行。";
        var form = new Processing(c);
        var list = Sheet();
        var errors = Table();
        var output = Table();
        var sum = Big();
        var gain = Big("—", Green);
        var count = Big();
        var missed = Big();
        var info = Small("尚未估价");
        var entry = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        var edit = Link("编辑清单", () => entry.Visibility = entry.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible);
        Detail[] rows = [];
        Manifest? manifest = null;
        Dictionary<int, decimal?> prices = [];
        string stamp = "";
        decimal factor = 1;
        var tabs = Tabs(("估价明细", list), ("未识别 · 双击定位", errors), ("选中精炼产物", output));
        void Reset()
        {
            rows = [];
            manifest = null;
            list.ItemsSource = errors.ItemsSource = output.ItemsSource = null;
            count.Text = gain.Text = sum.Text = missed.Text = "—";
            info.Text = "粘贴物品后点击估价，或选择仅解析。";
        }

        Dictionary<int, long> Ores() => Economy.Merge(rows.Where(x => x.Included && x.Convert).SelectMany(x => x.Output.Products));
        void Totals()
        {
            var picked = rows.Where(x => x.Included).ToArray();
            int missing = picked.Count(x => !x.Value.HasValue);
            sum.Text = picked.All(x => x.Value == null) ? "—" : Money(picked.Sum(x => x.Value ?? 0)) + " ISK";
            gain.Text = picked.Length == 0 ? "—" : Money(Manifest.Total(picked.Select(x => x.Gain)));
            count.Text = $"{picked.Length} / {rows.Length} 项";
            missed.Text = (manifest?.Issues.Count ?? 0) + " 行";
            info.Text = $"{stamp}  ·  {missing} 种缺价  ·  {(missing > 0 || manifest?.Issues.Count > 0 ? "仅已知小计" : "已选合计")}  ·  余料未计价。";
            output.Show(Ores().Select(x => new { 物品 = db.Name(x.Key), 数量 = x.Value, 估值 = prices.GetValueOrDefault(x.Key) * x.Value * factor }));
        }

        void Redraw()
        {
            list.Show(rows);
            Totals();
        }

        list.Toggle<Detail>("选", x => x.Included, (x, v) =>
        {
            x.Included = v;
            Totals();
        }, null, 47);
        list.Cell<Detail>("物品", -2, x => TypeCell(db, x.Id));
        list.TextCol("类别", "Category", 117);
        list.TextCol("数量", "Count", 78);
        list.TextCol("体积 m³", "Volume", 92, "#,##0.##");
        list.Cell<Detail>("直接卖", 94, x => Label(Compact(x.Direct), 13), "Direct");
        list.Cell<Detail>("精炼后", 94, x => Label(Compact(x.Processed), 13, x.Processed > x.Direct ? Green : Muted), "Processed");
        list.Toggle<Detail>("精炼", x => x.Convert, (x, v) =>
        {
            x.Convert = v;
            Redraw();
        }, x => x.Output.Products.Count > 0, 58);
        list.Cell<Detail>("计入", 101, x => Label(Compact(x.Value), 13, Dark, true), "Value");
        list.TextCol("备注", "Status", 134);
        void Choose(int n)
        {
            foreach (var x in rows)
                x.Choose(n);
            Redraw();
        }

        async Task Run(bool online, CancellationToken token)
        {
            Reset();
            manifest = Manifest.Parse(db, input.Text, fit.IsChecked == true);
            errors.Show(manifest.Issues);
            tabs.SelectedIndex = manifest.Issues.Count > 0 ? 1 : 0;
            if (manifest.Items.Count is 0 or > 500)
                throw new ArgumentException("请输入 1 到 500 个类型，检查未识别行");
            factor = Num(ratio, .01m, 10000) / 100;
            await form.Ready(token);
            var parsed = manifest.Items.Select(x => Economy.Refine(db, x.Key, x.Value, form.Yield(db.Items[x.Key]))).ToArray();
            prices = [];
            rows = Compare(db, parsed, prices, factor);
            stamp = "只解析了名称和数量";
            Redraw();
            if (online)
            {
                prices = await Rates(c, manifest.Items.Keys.Concat(parsed.SelectMany(x => x.Products.Keys)), (Hub)hub.SelectedItem, basis.SelectedIndex, token);
                rows = Compare(db, parsed, prices, factor);
                stamp = $"{hub.Text} · {basis.Text} × {ratio.Text}% · 查询于 {Utc(DateTimeOffset.UtcNow)} UTC";
                Redraw();
                history.Add(new(Utc(DateTimeOffset.UtcNow),sum.Text,input.Text,basis.SelectedIndex,hub.SelectedIndex,ratio.Text,fit.IsChecked==true));
                if(history.Count>50)history.RemoveAt(0);
            }

            entry.Visibility = Visibility.Collapsed;
            d.Say("可单独勾选和切换精炼。切换编辑可返回原文。缺价不代表免费。");
        }

        void Restore(Valuation v)
        {
            if(v.清单==null||v.比例==null||v.口径<0||v.口径>=basis.Items.Count||v.站点<0||v.站点>=hub.Items.Count)throw new ArgumentException("估价参数无效");
            _=Num(Field(v.比例),.01m,10000);
            _=CheckedList(db,v.清单,v.装配);
            input.Text=v.清单;fit.IsChecked=v.装配;basis.SelectedIndex=v.口径;hub.SelectedIndex=v.站点;ratio.Text=v.比例;Reset();entry.Visibility=Visibility.Visible;d.CloseSheet();
            d.Say("已载入清单与参数，请重新估价。");
        }
        void History()
        {
            var g=Table();g.Show(history.AsEnumerable().Reverse());
            void Import(string text){
                if(text.Length>1500000)throw new ArgumentException("内容过长");
                Restore(JsonSerializer.Deserialize<Valuation>(ExchangeFile.Unwrap("value",text))??throw new ArgumentException("估价方案无效"));
            }
            string Share()=>SharedValue(db,g.SelectedItem as Valuation??throw new ArgumentException("请选择记录"));
            d.Drawer("本地估价记录",Stack(g,Bar(d.Do("载入原文",()=>{
                if(g.SelectedItem is not Valuation v)throw new ArgumentException("请选择记录");
                Restore(v);
            }),d.Do("复制估价方案",()=>d.Copy(Share())),d.Do("复制估价链接",()=>d.Copy(ExchangeFile.Link("value",Share()))),d.Do("导入估价方案",()=>Import(Clipboard.GetText())),
                d.Do("保存方案文件",()=>ExchangeFile.Save("估价方案",Share())),d.Do("打开方案文件",()=>{if(ExchangeFile.Open(1500000) is {} raw)Import(raw);}),
                d.Do("复制所选文本",()=>d.Copy((g.SelectedItem as Valuation)?.清单??""))),Small("复制链接或方案后点“导入估价方案”。只分享物品 ID、数量和计价参数，导入后重新估价。复制原文会保留自填备注。")),940);
        }

        void Contract()
        {
            var code=SearchBox("合同号或游戏链接",310);
            var lines=Table();
            var note=Small("自动读取公开合同明细，拷贝只参考同 ME、TE 和流程的本地挂牌。");
            d.Drawer("合同估价",Stack(lines,Bar(code,d.Go("获取并估价",async ct=>{
                var id=Contracts.ParseId(code.Text);
                var items=await c.Api.All<Contracts.Content>($"contracts/public/items/{id}",ct);
                if(items.Length==0 || items.Any(x=>x.Quantity<=0) || items.DistinctBy(x=>x.RecordId).Count()!=items.Length)throw new ArgumentException("合同明细不可用");
                var rate=await Rates(c,items.Where(x=>x.IsBlueprintCopy!=true).Select(x=>x.TypeId),(Hub)hub.SelectedItem,basis.SelectedIndex,ct);
                var rows=items.Select(x=>{
                    var copy=x.IsBlueprintCopy==true;
                    var sample=copy?Contracts.Comparable(c,x,id):[];
                    var unit=copy?Contracts.Median(sample):rate.GetValueOrDefault(x.TypeId);
                    return new{物品=db.Name(x.TypeId),方向=x.IsIncluded?"收到":"提供",数量=x.Quantity,剩余流程=x.Runs,ME=x.MaterialEfficiency,TE=x.TimeEfficiency,样本=sample.Length,来源=copy?"拷贝挂牌中位":"所选报价",风险=copy?Contracts.Risk(sample):"",净值=unit*x.Quantity*(x.IsIncluded?1:-1)*Num(ratio,.01m,10000)/100};
                }).ToArray();
                lines.Show(rows);
                note.Text=$"#{id} · 物品差额 {Money(Manifest.Total(rows.Select(x=>x.净值)))} ISK · 未含合同现金，缺价或拷贝无样本留空。";
            },true),d.Do("查看货架",()=>Contracts.Index(d,c,((Hub)hub.SelectedItem).Region))),note),920);
        }
        d.Commands.Children.Add(d.Do("合同号 / 链接",Contract));
        d.Commands.Children.Add(d.Do("估价历史",History));
        d.Commands.Children.Add(d.Do("逐行纠错",()=>FixLines(d,db,input,fit.IsChecked==true)));
        d.Commands.Children.Add(d.Go("价格风险",async ct=>{
            if(rows.Length==0)throw new ArgumentException("请先解析清单");
            var quotes=await c.Books(rows.Select(x=>x.Id),(Hub)hub.SelectedItem,ct);
            var refs=await c.Prices(ct);
            var grid=Table();
            grid.Show(rows.Select(x=>{
                var q=quotes[x.Id];var reference=refs.GetValueOrDefault(x.Id)?.AveragePrice;
                var enough=Quote.Match(q.Bids,x.Count).Complete;
                return new{类型=x.Id,物品=db.Name(x.Id),易混淆=db.Items[x.Id].Category is 9 or 91 || db.Name(x.Id).Contains("涂装")?"核对蓝图或涂装":"",买一=q.Buy,卖一=q.Sell,全服参考=reference,买单深度=enough==null?"不足":"充足",偏离参考=reference is not >0 || q.Buy==null?"未知":q.Buy>reference*2 || q.Buy<reference/2?"超过两倍区间":"区间内"};
            }));
            d.Drawer("买单风险 · 两倍区间为筛查阈值",grid,920);
        }));
        void Repair(bool delete)
        {
            if (errors.SelectedItem is not InvalidLine bad)
                throw new ArgumentException("请选择问题行");
            var lines = input.Text.Split('\n').ToList();
            int index = bad.行 - 1;
            if (delete)
                lines.RemoveAt(index);
            else
            {
                var t = db.Find(bad.建议) ?? throw new ArgumentException("没有可应用的名称建议，请手动核对");
                var fixedLine=Rename(lines[index],t.Name);
                if(Manifest.Parse(db,fixedLine).Issues.Count>0)throw new ArgumentException("请先核对数量");
                lines[index]=fixedLine;
            }

            input.Text = string.Join("\n", lines);
            entry.Visibility = Visibility.Visible;
        }

        errors.MouseDoubleClick += (_, _) =>
        {
            if (errors.SelectedItem is InvalidLine bad)
            {
                entry.Visibility = Visibility.Visible;
                input.Focus();
                input.ScrollToLine(bad.行 - 1);
                input.Select(input.GetCharacterIndexFromLineIndex(bad.行 - 1), bad.原文.Length);
            }
        };
        var settings = Col(Bar("估价口径", basis, hub), Bar("价格比例 %", ratio, fit), form.Build(Reset), Bar(d.Go("估价", t => Run(true, t), true), d.Go("仅解析", t => Run(false, t)), d.Do("清空", () => input.Clear())));
        entry.Content = Card(Sidebar(Col(Between(H("粘贴物品"), Bar(d.Do("粘贴", () => input.Text = Clipboard.GetText()), d.Do("清空文本", () => input.Clear()))), input, Small("支持游戏机库、多买、物品 ID 和中英文名称。")), settings, 392));
        foreach (var x in new[]
        {
            input,
            ratio
        }

        )
            x.TextChanged += (_, _) => Reset();
        foreach (var x in new[]
        {
            basis,
            hub
        }

        )
            x.SelectionChanged += (_, _) => Reset();
        fit.Click += (_, _) => Reset();
        var row = Between(Bar(Chips(["全部直接卖", "全部精炼", "逐项最优"], Choose), d.Do("全选 / 反选", () =>
        {
            var flag = rows.Any(x => !x.Included);
            foreach (var x in rows)
                x.Included = flag;
            Redraw();
        })), Bar(d.Do("复制勾选", () => d.Copy(Manifest.Text(db, rows.Where(x => x.Included).ToDictionary(x => x.Id, x => x.Count)))), d.Do("复制产物", () => d.Copy(Manifest.Text(db, Ores()))), edit));
        var errBar = Bar(d.Do("应用名称建议", () => Repair(false)), d.Do("删除此行", () => Repair(true)));
        errBar.Visibility = Visibility.Collapsed;
        tabs.SelectionChanged += (_, _) => errBar.Visibility = tabs.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        d.Body(Card(Stack(tabs, Between(Strip(Col(Small("估值"), sum), Col(Small("精炼增益"), gain), Col(Small("已勾选"), count), Col(Small("未识别"), missed)), d.Do("复制估值", () => d.Copy(sum.Text))), info, row, errBar)), entry);
        Reset();
        return d;
    }
}
