using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using static EveDealer.Core.Services.PilotLedger;

namespace EveDealer.Desktop.Views;

internal sealed class PilotLedgerView : UserControl
{
    const string Positive="PositiveBrush", Negative="DangerBrush", Muted="TextMutedBrush", Signal="SignalBrush";
    readonly StackPanel body=new();
    readonly TextBlock status=Label("",Muted);
    readonly Report report;
    readonly DesktopServices services;
    readonly long? pilot;
    CancellationTokenSource? running;

    internal PilotLedgerView(DesktopServices services,long? pilot,string page)
    {
        this.services=services;
        this.pilot=pilot;
        report=page switch
        {
            "钱包"=>Report.Wallet, "账单"=>Report.Bills, "刷怪报表"=>Report.Bounties, "采矿记录"=>Report.Mining,
            _=>throw new ArgumentOutOfRangeException(nameof(page))
        };
        var read=new Button{Content="读取"+page,Margin=new(2),Padding=new(10,4,10,4)};
        var stop=ButtonOf("取消",()=>running?.Cancel());
        stop.IsEnabled=false;
        var head=Row(read,stop,status);
        status.Text="点击后仅读取已授权角色的"+(report==Report.Mining?"采矿记录":"个人钱包数据")+"，按 UTC 统计。";
        var scroll=new ScrollViewer{Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        DockPanel.SetDock(head,Dock.Top);
        Content=new DockPanel{Children={head,scroll}};
        Unloaded+=(_,_)=>running?.Cancel();
        read.Click+=async (_,_)=>{
            if(running!=null)return;
            using var request=new CancellationTokenSource();
            running=request;
            status.Text="正在并行读取…";
            read.IsEnabled=false;
            stop.IsEnabled=true;
            try
            {
                var book=await Task.Run(()=>LoadBook(services,pilot,report,request.Token),request.Token);
                request.Token.ThrowIfCancellationRequested();
                Present(book);
                scroll.ScrollToTop();
            }
            catch(OperationCanceledException) when(request.IsCancellationRequested){status.Text="已取消，未更新。";}
            catch(Exception){status.Text="本次读取或整理失败，请检查登录状态、网络和本地数据。";}
            finally
            {
                running=null;
                read.IsEnabled=true;
                stop.IsEnabled=false;
            }
        };
    }

    internal void Present(Book book)
    {
        body.Children.Clear();
        if(book.Results.Length==0)
        {
            status.Text="当前范围没有已登录的角色。";
            return;
        }
        static string Issue(string part)=>part is "余额" or "交易" or "流水" or "采矿"?part+"读取失败":part;
        var failures=book.Results.Where(p=>p.Missing.Length>0)
            .Select(p=>p.Pilot.Name+"（"+string.Join("、",p.Missing.Select(Issue))+"）").ToArray();
        status.Text=$"{book.Results.Length} 个角色 · {book.Time:MM-dd HH:mm} UTC · 仅统计已返回记录";
        if(failures.Length!=0)
        {
            status.Text+=$" · {failures.Length} 个角色读取不完整";
            body.Children.Add(Label("以下数据未计入  "+string.Join("，",failures),Negative));
        }
        if(book.Results.All(r=>r.Missing.Length!=0 && r.Current==null && r.Entries.Count+r.Ore.Count+r.Trades.Count==0))return;
        body.Children.Add(Label("ESI 仅提供近 30 天的流水与采矿记录。切换日期不会补齐历史，空白表示没有可用记录。",Muted));
        switch(report)
        {
            case Report.Wallet: Wallet(book); break;
            case Report.Bills: PeriodReport(book,false); break;
            case Report.Bounties: PeriodReport(book,true); break;
            case Report.Mining: MiningReport(book); break;
        }
    }

    internal record Flow(string Pilot,Journal Row,string First,string Second,string System)
    {
        public DateTime Time=>Row.date.UtcDateTime;
        public decimal? Change=>Row.amount;
        public string Note=>string.IsNullOrWhiteSpace(Row.reason)?Row.description:Row.description+" · "+Row.reason;
    }
    internal record Sale(string Pilot,Trade Row,string Type,string Client,string Location)
    {
        public DateTime Time=>Row.date.UtcDateTime;
        public string Direction=>Row.is_buy?"买入":"卖出";
        public decimal Total=>Row.quantity*Row.unit_price;
    }
    internal record Rock(string Pilot,Ore Row,string Type,string Category,string System,decimal? Volume,decimal? Raw,decimal? Refined);
    internal record Book(DateTime Time,Reading[] Results,Flow[] Flows,Sale[] Trades,Rock[] Rocks,
        Dictionary<DateTime,decimal> Balances,RefiningRates Rates,Dictionary<long,Statement?> Checks,Func<Ore,decimal?>? Combined=null);

    internal Report Kind=>report;
    sealed record Saved(Reading Data,DateTime Stamp);
    internal static async Task<Reading[]> RefreshLedger(DesktopServices services,Source[] pilots,Report kind,CancellationToken ct,bool all=false)
    {
        var data=await new PilotLedger(services.Esi).Read(pilots,kind,services.Sso.GetValidAccessTokenAsync,ct);
        var stamp=DateTime.UtcNow;
        foreach(var row in data)
        {
            if(row.Missing.Length!=0)
            {
                if(row.Missing.Any(x=>x.EndsWith("未授权")))
                {
                    if(kind==Report.Mining)services.Characters.ForgetModule(row.Pilot.Id,0,nameof(Report.Mining));
                    else foreach(var key in new[]{Report.Wallet,Report.Bills,Report.Bounties})
                        services.Characters.ForgetModule(row.Pilot.Id,0,key.ToString());
                }
                continue;
            }
            services.Characters.SaveModule(row.Pilot.Id,0,kind.ToString(),new Saved(row,stamp),ct);
            if(all && kind==Report.Wallet)
            {
                var journal=new Saved(row with {Current=null,Trades=[]},stamp);
                services.Characters.SaveModule(row.Pilot.Id,0,nameof(Report.Bills),journal,ct);
                services.Characters.SaveModule(row.Pilot.Id,0,nameof(Report.Bounties),journal,ct);
            }
        }
        return data;
    }

    internal async Task<Book?> LocalBook(CancellationToken ct,bool resolveNames=false)
    {
        var rows=services.Db.ListPilots(true).Where(p=>pilot==null || p.CharacterId==pilot)
            .Select(p=>services.Characters.ReadModule<Saved>(p.CharacterId,0,report.ToString()))
            .OfType<Saved>().ToArray();
        if(rows.Length==0)return null;
        return await LoadBook(services,pilot,report,ct,rows.Select(x=>x.Data).ToArray(),rows.Min(x=>x.Stamp),resolveNames);
    }

    internal static async Task<Book> LoadBook(DesktopServices services,long? pilot,Report report,CancellationToken ct,
        Reading[]? snapshot=null,DateTime? stamp=null,bool resolveNames=false)
    {
        var pilots=services.Db.ListPilots(signedInOnly:true).Where(p=>pilot==null||p.CharacterId==pilot)
            .Select(p=>new Source(p.CharacterId,p.CharacterName,p.Scopes)).ToArray();
        var data=snapshot==null
            ? await RefreshLedger(services,pilots,report,ct)
            : snapshot.Where(r=>pilots.Contains(r.Pilot)).ToArray();
        var now=stamp??DateTime.UtcNow;
        if(report is Report.Bills or Report.Bounties)
            data=data.Select(r=>r with {Trades=[],Entries=report==Report.Bounties?r.Entries.Where(j=>j.Category=="刷怪").ToList():r.Entries,
                Missing=r.Missing.Where(x=>x is not ("交易" or "余额" or "交易未授权" or "余额未授权")).ToArray()}).ToArray();
        var balances=new Dictionary<DateTime,decimal>();
        var checks=new Dictionary<long,Statement?>();
        if(report==Report.Wallet && pilots.Length>0)
        {
            var ids=pilots.Where(p=>p.Scopes.Split(' ').Contains(WalletScope)).Select(p=>p.Id).ToHashSet();
            var daily=new Dictionary<(long,DateTime),decimal>();
            foreach(var s in services.Characters.GetWealthSnapshots(pilot,365))
                if(ids.Contains(s.CharacterId) && s.WalletKnown &&
                    DateTime.TryParseExact(s.DateUtc,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day))
                    daily[(s.CharacterId,day)]=(decimal)s.Wallet;
            foreach(var r in data)
            {
                ct.ThrowIfCancellationRequested();
                checks[r.Pilot.Id]=Reconcile(r);
                foreach(var g in r.Entries.GroupBy(e=>e.date.UtcDateTime.Date))
                {
                    var last=g.MaxBy(e=>(e.date,e.id));
                    if(last?.balance is decimal balance)daily[(r.Pilot.Id,g.Key)]=balance;
                }
                if(r.Current is decimal current)daily[(r.Pilot.Id,now.Date)]=current;
                else daily.Remove((r.Pilot.Id,now.Date));
            }
            balances=daily.GroupBy(pair=>pair.Key.Item2).Where(g=>g.Count()==pilots.Length)
                .ToDictionary(g=>g.Key,g=>g.Sum(p=>p.Value));
        }

        ct.ThrowIfCancellationRequested();
        var oreIds=data.SelectMany(p=>p.Ore).Select(o=>o.type_id).Distinct().ToArray();
        var recipes=services.IndustryStore.RefiningRecipes(oreIds);
        var rates=report==Report.Mining?AppraisalView.SavedRates(services.Config):default;
        var itemIds=oreIds.Concat(recipes.Values.SelectMany(r=>r.Materials.Select(m=>m.MaterialId)))
            .Concat(data.SelectMany(p=>p.Trades).Select(t=>t.type_id));
        var items=Catalogue(services.Db,itemIds);
        var idsToResolve=data.SelectMany(p=>p.Ore.Select(o=>(long)o.solar_system_id)
            .Concat(p.Trades.SelectMany(t=>new[]{t.client_id,t.location_id}))
            .Concat(p.Entries.SelectMany(j=>new[]{j.first_party_id??0,j.second_party_id??0,
                j.context_id_type=="system_id"?j.context_id??0:0})));
        var names=snapshot==null || resolveNames ? await new PilotReads(services.Esi).ResolveNames(services.Characters,idsToResolve,ct)
            : services.Characters.GetUniverseNames(idsToResolve);
        foreach(var p in pilots)names[p.Id]=p.Name;
        string Who(long? id)=>id is >0?names.GetValueOrDefault(id.Value,"#"+id):"—";
        string What(int id)=>items.GetValueOrDefault(id)?.Name??"#"+id;
        ct.ThrowIfCancellationRequested();
        var flows=data.SelectMany(p=>p.Entries.Select(j=>new Flow(p.Pilot.Name,j,Who(j.first_party_id),
            Who(j.second_party_id),j.context_id_type=="system_id"?Who(j.context_id):"—")))
            .OrderByDescending(f=>f.Time).ThenByDescending(f=>f.Row.id).ToArray();
        var trades=data.SelectMany(p=>p.Trades.Select(t=>new Sale(p.Pilot.Name,t,What(t.type_id),Who(t.client_id),Who(t.location_id))))
            .OrderByDescending(s=>s.Time).ToArray();
        var rocks=data.SelectMany(p=>p.Ore.Select(o=>new Rock(p.Pilot.Name,o,What(o.type_id),
            items.GetValueOrDefault(o.type_id)?.Category??"其他",Who(o.solar_system_id),items.GetValueOrDefault(o.type_id)?.Volume*o.quantity,
            Value(o,items),Value(o,items,recipes.GetValueOrDefault(o.type_id),rates)))).OrderByDescending(r=>r.Row.date).ToArray();
        return new(now,data,flows,trades,rocks,balances,rates,checks,o=>Value(o,items,recipes.GetValueOrDefault(o.type_id),rates));
    }

    static TextBlock Label(string text,string color="TextPrimaryBrush",double size=13)
    {
        var label=new TextBlock{Text=text,FontSize=size,Margin=new(5,4,5,4),VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap};
        label.SetResourceReference(TextBlock.ForegroundProperty,color);
        return label;
    }
    static Button ButtonOf(string text,Action click)
    {
        var button=new Button{Content=text,Margin=new(2),Padding=new(10,4,10,4)};
        button.Click+=(_,_)=>click();
        return button;
    }
    static WrapPanel Row(params UIElement[] elements)
    {
        var row=new WrapPanel{Margin=new(0,3,0,3)};
        foreach(var element in elements)row.Children.Add(element);
        return row;
    }
    static Border Card(UIElement content)
    {
        var card=new Border{Padding=new(9,5,9,5),CornerRadius=new(5),Margin=new(3),Child=content};
        card.SetResourceReference(Border.BackgroundProperty,"CardBgBrush");
        return card;
    }
    static string Amount(decimal? n)=>n?.ToString("N2")??"—";
    static decimal? Known(IEnumerable<decimal?> values)
    {
        decimal? total=null;
        foreach(var value in values)if(value.HasValue)total=(total??0)+value;
        return total;
    }
    static Border Metric(string title,string value,string color=Signal)=>Card(new StackPanel
        {Children={Label(title,Muted,12),Label(value,color,17)}});
    static WrapPanel Tabs(string[] names,Action<int> changed,int selected=0)
    {
        var panel=Row();
        void Mark(int index)
        {
            foreach(Button b in panel.Children)
            {
                var active=(int)b.Tag==index;
                b.SetResourceReference(BackgroundProperty,active?"AccentBrush":"PanelBgBrush");
                b.SetResourceReference(ForegroundProperty,active?Signal:"TextPrimaryBrush");
                b.FontWeight=active?FontWeights.Bold:FontWeights.Normal;
            }
        }
        for(int j=0;j<names.Length;j++)
        {
            int i=j;
            var b=ButtonOf(names[i],()=>{Mark(i);changed(i);});
            b.Tag=i;
            panel.Children.Add(b);
        }
        Mark(selected);
        return panel;
    }

    static void Range(StackPanel panel,string title,DateTime today,Action<StackPanel,DateTime,DateTime> fill)
    {
        var content=new StackPanel();
        void Apply(int i)
        {
            content.Children.Clear();
            var days=new[]{7,30,90,365}[i];
            fill(content,today.AddDays(1-days),today);
        }
        panel.Children.Add(Row(Label(title,Signal,16),Tabs(["7 天","30 天","90 天","1 年"],Apply,1)));
        panel.Children.Add(content);
        Apply(1);
    }

    // Virtualize one continuous result set so sorting a column applies to every row.
    static DataGrid Table<T>(T[] rows,params (string Header,string Path,double Width,string? Format)[] cols)
    {
        var grid=new DataGrid{AutoGenerateColumns=false,IsReadOnly=true,CanUserAddRows=false,
            CanUserDeleteRows=false,EnableRowVirtualization=true,EnableColumnVirtualization=true,
            HeadersVisibility=DataGridHeadersVisibility.Column,ItemsSource=rows,Height=Math.Clamp(43+rows.Length*31,86,330)};
        var cell=PilotHubView.CenteredCell();
        foreach(var c in cols)
            grid.Columns.Add(new DataGridTextColumn{Header=c.Header,Width=c.Width,ElementStyle=cell,
                Binding=new Binding(c.Path){Mode=BindingMode.OneWay,StringFormat=c.Format,TargetNullValue="—"}});
        return grid;
    }

    void Wallet(Book book)
    {
        Range(body,"钱包余额 · ISK",book.Time.Date,(panel,first,last)=>
        {
            var cards=Row(Metric("已知合计",Amount(Known(book.Results.Select(p=>p.Current)))));
            foreach(var r in book.Results)cards.Children.Add(Metric(r.Pilot.Name,Amount(r.Current)));
            panel.Children.Add(cards);
            panel.Children.Add(new Trend(first,last,false,true,book.Balances.Select(p=>new Dot(p.Key,"余额",p.Value,Signal))));
            panel.Children.Add(Label("余额取日内最后一笔已知余额或本地快照。仅展示角色余额齐全的日期。",Muted));
        });
        var checks=new StackPanel();
        foreach(var r in book.Results)
        {
            var check=book.Checks.GetValueOrDefault(r.Pilot.Id);
            if(check==null)
            {
                checks.Children.Add(Label($"{r.Pilot.Name} · 流水或余额不足，无法核对",Muted));
                continue;
            }
            var state=check.Matches?"一致":"有差异，请核对中间流水";
            checks.Children.Add(Label($"{r.Pilot.Name} · {check.StartUtc:yyyy-MM-dd HH:mm:ss} 至 {check.EndUtc:yyyy-MM-dd HH:mm:ss} UTC · "+
                $"首笔后余额 {Amount(check.Opening)} ＋ 后续净额 {Amount(check.Net)} · 末笔后余额 {Amount(check.Closing)} ISK · {state}",
                check.Matches?Positive:Negative));
        }
        body.Children.Add(new Expander{Header="个人钱包对账 · 按角色核对全部已返回流水，不含独立查询的实时余额",Content=checks});
        Range(body,"收支 · ISK",book.Time.Date,(panel,first,last)=>
        {
            var rows=book.Flows.Where(f=>f.Time.Date>=first&&f.Time.Date<=last).ToArray();
            Totals(panel,rows);
            panel.Children.Add(CashChart(first,last,false,rows,true));
            panel.Children.Add(Legend(rows.Select(f=>(f.Row.Category,f.Change))));
        });
        var details=new StackPanel();
        var mode=0;
        var search=new TextBox{Width=176,Margin=new(3),ToolTip="搜索星系、角色、物品、类型、交易方或说明"};
        var filters=new WrapPanel();
        ComboBox Options(IEnumerable<string> values,string hint)
        {
            var box=new ComboBox{ItemsSource=values.Distinct().OrderBy(x=>x).Prepend(hint).ToArray(),
                SelectedIndex=0,MaxWidth=190,MinWidth=108,Margin=new(3)};
            return box;
        }
        var category=Options(book.Flows.Select(f=>f.Row.Category),"所有分类");
        var kind=Options(book.Flows.Select(f=>f.Row.Kind),"所有类型");
        var direction=Options(["买入","卖出"],"全部交易");
        var item=Options(book.Trades.Select(t=>t.Type),"所有物品");
        foreach(var box in new[]{category,kind,direction,item})box.SelectionChanged+=(_,_)=>Show();
        bool Match(string? value)=>value?.Contains(search.Text.Trim(),StringComparison.OrdinalIgnoreCase)==true;
        bool Pass(ComboBox box,string value)=>box.SelectedIndex<=0 || (string)box.SelectedItem==value;
        void Show()
        {
            details.Children.Clear();
            if(mode==0)
            {
                var list=book.Flows.Where(f=>Pass(category,f.Row.Category)&&Pass(kind,f.Row.Kind)&&
                    (Match(f.Pilot)||Match(f.First)||Match(f.Second)||Match(f.System)||Match(f.Row.Kind)||Match(f.Row.ref_type)||Match(f.Row.Category)||Match(f.Note))).ToArray();
                details.Children.Add(Label($"流水  {list.Length:N0} 笔 · 已知净额  {Amount(Known(list.Select(f=>f.Change)))} ISK",Muted));
                details.Children.Add(FlowGrid(list));
            }
            else
            {
                var list=book.Trades.Where(t=>Pass(direction,t.Direction)&&Pass(item,t.Type)&&
                    (Match(t.Pilot)||Match(t.Type)||Match(t.Client)||Match(t.Location))).ToArray();
                var buys=Known(list.Where(x=>x.Row.is_buy).Select(x=>(decimal?)x.Total));
                var sales=Known(list.Where(x=>!x.Row.is_buy).Select(x=>(decimal?)x.Total));
                details.Children.Add(Label($"个人交易  {list.Length:N0} 笔 · 买入  {Amount(buys)} · 卖出  {Amount(sales)} ISK",Muted));
                details.Children.Add(Table(list,("时间 UTC","Time",154,"yyyy-MM-dd HH:mm:ss"),("角色","Pilot",128,null),
                    ("方向","Direction",60,null),("物品","Type",165,null),("数量","Row.quantity",94,"N0"),
                    ("单价","Row.unit_price",120,"N2"),("总额","Total",140,"N2"),("客户","Client",138,null),("地点","Location",280,null)));
            }
        }
        void Set(int i)
        {
            mode=i;
            filters.Children.Clear();
            filters.Children.Add(i==0?category:direction);
            filters.Children.Add(i==0?kind:item);
            Show();
        }
        if(services!=null)Dealer.SystemSuggestions.Attach(search,services.Portal.Systems,accepted:Show,mixed:true);
        search.KeyDown+=(_,e)=>{if(e.Key==Key.Enter)Show();};
        var modes=Tabs(["流水","交易"],Set);
        modes.Margin=new(0);
        var toolbar=Row(modes,filters,search,ButtonOf("搜索",Show),ButtonOf("清空",()=>
        {
            search.Clear();
            foreach(ComboBox box in filters.Children)box.SelectedIndex=0;
            Show();
        }));
        foreach(var control in modes.Children.Cast<Control>().Concat(new[]{category,kind,direction,item}).Concat(toolbar.Children.OfType<Control>()))
        {
            control.Margin=new(2);
            control.MinHeight=30;
            control.VerticalAlignment=VerticalAlignment.Center;
            control.VerticalContentAlignment=VerticalAlignment.Center;
        }
        body.Children.Add(toolbar);
        body.Children.Add(details);
        Set(0);
    }
    static DataGrid FlowGrid(Flow[] rows)=>Table(rows,("时间 UTC","Time",154,"yyyy-MM-dd HH:mm:ss"),("角色","Pilot",127,null),
        ("分类","Row.Category",70,null),("类型","Row.Kind",162,null),("金额","Change",135,"N2"),("余额","Row.balance",148,"N2"),
        ("关联方一","First",130,null),("关联方二","Second",130,null),("星系","System",98,null),("说明","Note",520,null));

    static void Totals(StackPanel panel,Flow[] rows)
    {
        var net=Known(rows.Select(f=>f.Change));
        var income=net.HasValue?rows.Where(r=>r.Change>0).Sum(r=>r.Change):null;
        var expense=net.HasValue?-rows.Where(r=>r.Change<0).Sum(r=>r.Change):null;
        panel.Children.Add(Row(Metric("收入",Amount(income),Positive),Metric("支出",Amount(expense),Negative),
            Metric("净收入",Amount(net),net<0?Negative:Positive),Metric("笔数",rows.Length.ToString("N0"))));
        var count=rows.Count(r=>r.Change==null);
        if(count>0)panel.Children.Add(Label($"有 {count} 笔金额未知，未计入收支。",Muted));
    }

    static string ColorOf(string key)=>key switch
    {
        "税费" or "冰矿"=>Negative, "市场" or "卫星矿"=>"ProgressBrush", "转账" or "矿石"=>Signal,
        "刷怪" or "赏金"=>Positive, "任务" or "ESS 托管转账"=>"#AB75CC", "合同"=>"#D98432", "工业"=>"#799AE5", _=>Muted
    };
    static WrapPanel Legend(IEnumerable<(string Name,decimal? Value)> values)
    {
        var row=Row();
        foreach(var g in values.GroupBy(v=>v.Name))
        {
            var key=ColorOf(g.Key);
            var label=Label("■ "+g.Key+"   "+Amount(Known(g.Select(v=>v.Value))));
            if(key.StartsWith('#'))label.Foreground=Trend.Custom(key);
            else label.SetResourceReference(TextBlock.ForegroundProperty,key);
            row.Children.Add(label);
        }
        return row;
    }

    static Trend CashChart(DateTime first,DateTime last,bool year,Flow[] rows,bool split)=>new(first,last,year,false,
        rows.Where(r=>r.Change.HasValue).Select(r=>new Dot(r.Time.Date,split?r.Row.Category:r.Change>=0?"收入":"支出",
            r.Change!.Value,split?ColorOf(r.Row.Category):r.Change>=0?Positive:Negative)));

    void PeriodReport(Book book,bool ratting)
    {
        var all=ratting?book.Flows.Where(f=>f.Row.Category=="刷怪").ToArray():book.Flows;
        var year=false;
        var date=book.Time.Date;
        var title=Label("",Signal,16);
        var content=new StackPanel();
        void Apply(int step)
        {
            var start=new DateTime(date.Year,year?1:date.Month,1);
            date=year?start.AddYears(step):start.AddMonths(step);
            if(date>book.Time.Date)date=start;
            var last=(year?date.AddYears(1):date.AddMonths(1)).AddDays(-1);
            title.Text=date.ToString(year?"yyyy 年":"yyyy 年 MM 月");
            content.Children.Clear();
            var rows=all.Where(r=>r.Time.Date>=date&&r.Time.Date<=last).ToArray();
            content.Children.Add(Label(all.Length==0?"当前没有可用记录。":$"首条可用记录  {all[^1].Time:yyyy-MM-dd HH:mm} UTC",Muted));
            if(ratting)
            {
                var bounty=rows.Where(r=>r.Row.IsBounty).ToArray();
                var kills=bounty.Select(f=>f.Row.Kills()).ToArray();
                var missing=kills.Count(n=>!n.HasValue);
                content.Children.Add(Row(Metric("实际入账 · ISK",Amount(Known(rows.Select(f=>f.Change))),Positive),
                    Metric("到账赏金",Amount(Known(bounty.Select(f=>f.Change)))),
                    Metric("ESS",Amount(Known(rows.Where(f=>f.Row.ref_type=="ess_escrow_transfer").Select(f=>f.Change)))),
                    Metric("军团税（已披露）",Amount(Known(bounty.Select(f=>f.Row.tax))),Negative),
                    Metric("赏金结算",bounty.Length.ToString("N0")),
                    Metric("可识别击杀",missing==kills.Length?"—":kills.Sum()?.ToString("N0")+(missing==0?"":"（部分）")),
                    Metric("实际时长","—")));
                content.Children.Add(Label("按实际钱包变动汇总，税额不重复扣除。仅解析明确给出数量的赏金说明，结算间隔无法证明在线时长。",Muted));
                content.Children.Add(new Trend(date,last,year,false,rows.Where(f=>f.Change.HasValue)
                    .Select(f=>new Dot(f.Time.Date,f.Row.Kind,f.Change!.Value,ColorOf(f.Row.Kind)))));
                content.Children.Add(Legend(rows.Select(f=>(f.Row.Kind,f.Change))));
            }
            else
            {
                Totals(content,rows);
                content.Children.Add(CashChart(date,last,year,rows,false));
            }
            if(rows.Length==0){content.Children.Add(Label("所选期间无可用记录。",Muted));return;}
            var details=new StackPanel();
            void Detail(string name,Flow[] subset)
            {
                details.Children.Clear();
                details.Children.Add(Row(Label(name+" · "+subset.Length+" 笔",Signal),ButtonOf("全部明细",()=>Detail("全部",rows))));
                details.Children.Add(FlowGrid(subset));
            }
            void Breakdown(string label,bool positive)
            {
                var groups=rows.Where(r=>positive?r.Change>0:r.Change<0)
                    .GroupBy(r=>ratting?r.Row.Kind:r.Row.Category)
                    .Select(g=>(Name:g.Key,Total:Math.Abs(g.Sum(f=>f.Change??0)),Rows:g.ToArray())).OrderByDescending(g=>g.Total).ToArray();
                if(groups.Length==0)return;
                content.Children.Add(Label(label,positive?Positive:Negative,15));
                var total=groups.Sum(g=>g.Total);
                foreach(var g in groups)
                {
                    var share=(double)(g.Total/total);
                    var fill=new Border{CornerRadius=new(3)};
                    fill.SetResourceReference(Border.BackgroundProperty,positive?Positive:Negative);
                    var bar=new Grid{Height=7,Margin=new(6),Children={fill}};
                    bar.SetResourceReference(Panel.BackgroundProperty,"BorderBrushMain");
                    bar.ColumnDefinitions.Add(new(){Width=new(share,GridUnitType.Star)});
                    bar.ColumnDefinitions.Add(new(){Width=new(1-share,GridUnitType.Star)});
                    var btn=ButtonOf($"{g.Name}    {g.Total:N2}    {g.Total/total:P1}",()=>Detail(label+" · "+g.Name,g.Rows));
                    DockPanel.SetDock(btn,Dock.Left);
                    content.Children.Add(new DockPanel{Children={btn,bar}});
                }
            }
            Breakdown("收入分类",true);
            Breakdown("支出分类",false);
            var pilots=rows.GroupBy(f=>f.Pilot).Select(g=>new{
                Pilot=g.Key,Count=g.Count(),Income=g.Any(f=>f.Change!=null)?g.Where(f=>f.Change>0).Sum(f=>f.Change):null,
                Expense=g.Any(f=>f.Change!=null)?-g.Where(f=>f.Change<0).Sum(f=>f.Change):null,Net=Known(g.Select(r=>r.Change))
            }).OrderByDescending(p=>p.Net).ToArray();
            content.Children.Add(Label("角色分解 · ISK",Signal,15));
            content.Children.Add(Table(pilots,("角色","Pilot",170,null),("笔数","Count",80,"N0"),("收入","Income",160,"N2"),
                ("支出","Expense",160,"N2"),("净收入","Net",168,"N2")));
            content.Children.Add(details);
            Detail("全部",rows);
        }
        body.Children.Add(Row(Tabs(["月","年"],i=>{year=i==1;date=book.Time.Date;Apply(0);}),
            ButtonOf("上一期",()=>Apply(-1)),title,ButtonOf("下一期",()=>Apply(1)),ButtonOf("本期",()=>{date=book.Time.Date;Apply(0);})));
        body.Children.Add(content);
        Apply(0);
    }

    void MiningReport(Book book)
    {
        var refined=false;
        var volume=false;
        var tab=0;
        Range(body,"采矿记录",book.Time.Date,(panel,first,last)=>
        {
            var rocks=book.Rocks.Where(r=>r.Row.date>=DateOnly.FromDateTime(first)&&r.Row.date<=DateOnly.FromDateTime(last)).ToArray();
            var top=new StackPanel();
            var bottom=new StackPanel();
            decimal? Estimate(Rock r)=>refined?r.Refined:r.Raw;
            decimal? Measure(Rock r)=>volume?r.Volume:Estimate(r);
            void Details()
            {
                bottom.Children.Clear();
                if(rocks.Length==0){bottom.Children.Add(Label("所选期间无可用采矿记录。",Muted));return;}
                if(tab==2)
                {
                    var rows=rocks.Select(r=>new {r.Pilot,r.Row.date,r.Type,r.Category,r.System,r.Row.quantity,r.Volume,Price=Estimate(r)}).ToArray();
                    bottom.Children.Add(Table(rows,("日期 UTC","date",109,"yyyy-MM-dd"),("角色","Pilot",124,null),("矿石","Type",180,null),
                        ("类别","Category",84,null),("星系","System",116,null),("数量","quantity",108,"N0"),
                        ("体积 m³","Volume",127,"N2"),("估价 ISK","Price",158,"N2")));
                }
                else
                {
                    var total=Known(rocks.Select(Measure));
                    var rows=rocks.GroupBy(r=>tab==0?r.Type:r.System).Select(g=>new{
                        Name=g.Key,Quantity=g.Sum(r=>r.Row.quantity),Volume=Known(g.Select(r=>r.Volume)),Price=Known(g.Select(Estimate)),
                        Share=total>0?Known(g.Select(Measure))/total:null,Days=g.Select(r=>r.Row.date).Distinct().Count(),
                        Pilots=string.Join("、",g.Select(r=>r.Pilot).Distinct())
                    }).OrderByDescending(g=>g.Share).ToArray();
                    bottom.Children.Add(Table(rows,(tab==0?"矿石":"星系","Name",190,null),("数量","Quantity",106,"N0"),
                        ("体积 m³","Volume",121,"N2"),("估价 ISK","Price",156,"N2"),(volume?"体积占比":"估价占比","Share",94,"P1"),
                        ("天数","Days",60,null),("角色","Pilots",240,null)));
                }
            }
            void Draw()
            {
                top.Children.Clear();
                top.Children.Add(Row(Metric("已知估价 · ISK",Amount(Known(rocks.Select(Estimate))),Positive),
                    Metric("已知体积 · m³",Amount(Known(rocks.Select(r=>r.Volume)))),
                    Metric("采矿天数",rocks.Select(r=>r.Row.date).Distinct().Count().ToString()),
                    Metric("星系",rocks.Select(r=>r.Row.solar_system_id).Distinct().Count().ToString())));
                var merged=refined?rocks.GroupBy(r=>(r.Pilot,r.Row.type_id)).Select(g=>
                    book.Combined?.Invoke(g.First().Row with {quantity=g.Sum(r=>r.Row.quantity)})).ToArray():[];
                top.Children.Add(Label((refined?$"明细按每条记录整批精炼，余量按原矿计。同角色同矿合批参考 {Amount(Known(merged))} ISK（{merged.Count(x=>x.HasValue)}/{merged.Length} 组，未计搬运）。矿石产率 {book.Rates.Ore:N2}% · 气体 {book.Rates.Gas:N2}%":"采用本地市场均价，缺失时使用调整价。")+
                    $"  估价覆盖 {rocks.Count(r=>Estimate(r)!=null)}/{rocks.Length} 条 · 体积覆盖 {rocks.Count(r=>r.Volume!=null)}/{rocks.Length} 条，未知项不计入合计及占比。",Muted));
                top.Children.Add(new Trend(first,last,false,false,rocks.Where(r=>Measure(r)!=null).Select(r=>
                    new Dot(r.Row.date.ToDateTime(TimeOnly.MinValue),r.Category,Measure(r)!.Value,ColorOf(r.Category)))));
                top.Children.Add(Legend(rocks.Select(r=>(r.Category,Measure(r)))));
                Details();
            }
            panel.Children.Add(Row(Tabs(["原矿","精炼"],i=>{refined=i==1;Draw();},refined?1:0),
                Tabs(["估价 ISK","体积 m³"],i=>{volume=i==1;Draw();},volume?1:0)));
            panel.Children.Add(top);
            panel.Children.Add(Tabs(["按矿石","按星系","明细"],i=>{tab=i;Details();},tab));
            panel.Children.Add(bottom);
            Draw();
        });
    }

    record Dot(DateTime Date,string Series,decimal Value,string Color);

    // A single retained drawing, no animation clock, no element per day or transaction.
    sealed class Trend : FrameworkElement
    {
        const double Left=76;
        readonly DateTime start;
        readonly bool byMonth;
        readonly bool line;
        readonly int n;
        readonly Dictionary<int,Dot[]> groups;
        readonly ToolTip hint=new();
        double Step=>Math.Max(1,ActualWidth-Left-12)/n;
        public Trend(DateTime start,DateTime end,bool byMonth,bool line,IEnumerable<Dot> source)
        {
            this.start=start;
            this.byMonth=byMonth;
            this.line=line;
            n=byMonth?12:(end-start).Days+1;
            groups=source.Where(d=>d.Date>=start&&d.Date<=end)
                .GroupBy(d=>byMonth?d.Date.Month-1:(d.Date-start).Days)
                .ToDictionary(g=>g.Key,g=>g.GroupBy(d=>(d.Series,d.Color,Income:d.Value>=0))
                    .Select(items=>new Dot(items.First().Date,items.Key.Series,items.Sum(d=>d.Value),items.Key.Color)).ToArray());
            Height=line?155:184;
            Margin=new(4);
            ToolTip=hint;
            ToolTipService.SetInitialShowDelay(this,60);
            ToolTipService.SetShowDuration(this,45000);
        }
        int last=-1;
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var i=Math.Clamp((int)((e.GetPosition(this).X-Left)/Step),0,n-1);
            if(last==i)return;
            last=i;
            var title=byMonth?start.AddMonths(i).ToString("yyyy-MM"):start.AddDays(i).ToString("yyyy-MM-dd");
            hint.Content=title+" UTC\n"+(groups.TryGetValue(i,out var g)?
                string.Join("\n",g.Select(d=>d.Series+"   "+Amount(d.Value)))+(g.Length>1?"\n合计   "+Amount(g.Sum(d=>d.Value)):""):"无记录");
        }
        internal static Brush Custom(string key)
        {
            var b=new SolidColorBrush((Color)ColorConverter.ConvertFromString(key));
            b.Freeze();
            return b;
        }
        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            if(ActualWidth<130 || ActualHeight<70)return;
            Brush BrushOf(string key)=>key.StartsWith('#')?Custom(key):TryFindResource(key) as Brush??Brushes.SteelBlue;
            var ink=BrushOf(Muted);
            var dpi=VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var face=new Typeface("Segoe UI");
            void TextAt(string text,double x,double y,bool center=false)
            {
                var ft=new FormattedText(text,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,face,11,ink,dpi);
                dc.DrawText(ft,new Point(center?Math.Min(ActualWidth-ft.Width,Math.Max(0,x-ft.Width/2)):x,y));
            }
            dc.DrawRoundedRectangle(BrushOf("PanelBgBrush"),null,new Rect(RenderSize),6,6);
            if(groups.Count==0){TextAt("所选期间没有可绘制的数据",ActualWidth/2,ActualHeight/2-7,true);return;}
            var upper=groups.Values.Max(g=>g.Where(d=>line||d.Value>=0).Sum(d=>d.Value));
            var lower=groups.Values.Min(g=>g.Where(d=>line||d.Value<0).Sum(d=>d.Value));
            if(upper==lower){var pad=Math.Max(1,Math.Abs(upper)*.02m);upper+=pad;lower-=pad;}
            var step=Step;
            double Y(decimal value)=>12+(double)((upper-value)/(upper-lower))*(ActualHeight-43);
            static string Short(decimal v)=>Math.Abs(v) switch
            {
                >=1e12m=>(v/1e12m).ToString("0.##")+"T", >=1e9m=>(v/1e9m).ToString("0.##")+"B",
                >=1e6m=>(v/1e6m).ToString("0.##")+"M", >=1e3m=>(v/1e3m).ToString("0.##")+"K", _=>v.ToString("0.##")
            };
            var hair=new Pen(BrushOf("BorderBrushMain"),1);
            for(int k=0;k<=4;k++)
            {
                var v=upper-(upper-lower)*k/4;
                dc.DrawLine(hair,new Point(Left,Y(v)),new Point(ActualWidth-10,Y(v)));
                TextAt(Short(v),3,Y(v)-7);
            }
            if(!line)dc.DrawLine(new Pen(ink,1),new Point(Left,Y(0)),new Point(ActualWidth-10,Y(0)));
            var skip=Math.Max(1,(int)Math.Ceiling(60/step));
            var stroke=new Pen(BrushOf(Signal),1.8);
            var colors=new Dictionary<string,Brush>();
            Point? prev=null;
            for(int i=0;i<n;i++)
            {
                var x=Left+(i+.5)*step;
                if(i%skip==0)TextAt(byMonth?$"{i+1} 月":start.AddDays(i).ToString("MM-dd"),x,ActualHeight-20,true);
                if(!groups.TryGetValue(i,out var g)){prev=null;continue;}
                if(line)
                {
                    var point=new Point(x,Y(g[0].Value));
                    if(prev is Point p)
                    {
                        dc.DrawLine(stroke,p,new Point(x,p.Y));
                        dc.DrawLine(stroke,new Point(x,p.Y),point);
                    }
                    dc.DrawEllipse(stroke.Brush,null,point,2,2);
                    prev=point;
                    continue;
                }
                decimal up=0,down=0;
                foreach(var d in g)
                {
                    if(!colors.TryGetValue(d.Color,out var brush))colors[d.Color]=brush=BrushOf(d.Color);
                    var from=d.Value>=0?up:down;
                    if(d.Value>=0)up+=d.Value;else down+=d.Value;
                    var top=Y(from+d.Value);
                    var bottom=Y(from);
                    dc.DrawRectangle(brush,null,new Rect(x-.36*step,Math.Min(top,bottom),.72*step,Math.Max(1,Math.Abs(top-bottom))));
                }
            }
        }
    }
}
