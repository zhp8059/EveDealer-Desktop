using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using MaoshaPort.Starmap;

namespace EveDealer.Desktop.Views;

internal sealed partial class MarketOrdersView : UserControl
{
    const int Forge=RegionalMarket.Forge, Vale=RegionalMarket.Vale;
    const string OrderScope="esi-markets.read_character_orders.v1";
    readonly DesktopServices s;
    readonly RegionalMarket books;
    readonly IHostNavigator host;
    readonly ComboBox region=new(){Width=122}, owner=new(){Width=136};
    readonly TextBox search=new(){Width=160,ToolTip="物品中英文名或类型 ID"};
    readonly TextBox filter=new(){Width=130,ToolTip="按物品名称或 ID 筛选"};
    readonly TextBlock quoteNote=Note(), personalNote=Note(), total=Note(), title=Note();
    readonly Image icon=new(){Height=30,Width=30,Margin=new(4,0,3,0)};
    readonly Button read=new(){Content="刷新市场"}, sync=new(){Content="刷新个人挂单"};
    readonly TabControl left=new(),right=new();
    readonly DataGrid sellers=Table(),buyers=Table(),selling=Table(),buying=Table(),history=Table(),past=Table();
    readonly Dictionary<int,string> regions=new(){[Forge]="伏尔戈",[Vale]="静寂谷",[19000001]="全球市场"};
    List<Personal> orders=[];
    Dictionary<long,long> cacheUntil=[];
    RegionalMarket.Result? displayed;
    StarmapIndex? map;
    CancellationTokenSource? quotes, personal;
    int type;
    string itemName="";
    long? orderReader;
    bool binding;
    record Choice(long Id,string Name){public override string ToString()=>Name;}
    static string RangeText(string? value)=>value switch{"station"=>"空间站","solarsystem"=>"恒星系","region"=>"星域",null or ""=>"—",var n=>n+" 跳"};
    static int RangeKey(string? value)=>value switch{"station"=>-1,"solarsystem"=>0,"region"=>int.MaxValue,var n=>int.TryParse(n,out var i)?i:-2};
    internal record Personal(CharacterOrderRow Order,string Item,string Pilot,string Location,string Region)
    {
        public string Quantity=>$"{Order.VolumeRemain:N0} / {Order.VolumeTotal:N0}";
        public DateTimeOffset? End=>DateTimeOffset.TryParse(Order.Issued,out var d) && Order.Duration is >0 and <=3650?d.AddDays(Order.Duration):null;
        public string Remaining=>TimeLeft(End);
        public string Side=>Order.IsBuyOrder?"买入":"卖出";
        public string State=>WealthView.StateLabel(Order.State);
        public string Range=>RangeText(Order.Range);
        public int RangeSort=>RangeKey(Order.Range);
        public string Details=>$"{Item} · {Order.Price:N2} ISK · {Quantity}\n{Location} · {Region} · {Pilot}\n" +
            (Order.IsBuyOrder?$"范围 {Range} · 最小成交量 {Order.MinVolume:N0} · ":"") +
            (Order.State=="active" ? $"剩余 {Remaining}" : $"{Side} · {State} · 签发 {Order.Issued}");
    }
    internal record Quote(RegionalOrder Order,string Location,bool Mine)
    {
        public DateTimeOffset End=>Order.issued.AddDays(Order.duration);
        public string Remaining=>TimeLeft(End);
        public string Range=>RangeText(Order.range);
        public int RangeSort=>RangeKey(Order.range);
        public string Details=>$"{Order.price:N2} ISK · 数量 {Order.volume_remain:N0}\n{Location}\n"+
            (Order.is_buy_order?$"范围 {Range} · 最小成交量 {Order.min_volume:N0} · ":"")+$"剩余 {Remaining}";
    }
    static string TimeLeft(DateTimeOffset? end)
    {
        if(end==null)return "—";
        var t=end.Value-DateTimeOffset.UtcNow;
        return t<=TimeSpan.Zero?"已到期":$"{(t.Days>0?t.Days+"天 ":"")}{t.Hours:00}:{t.Minutes:00}:{t.Seconds:00}";
    }
    static TextBlock Note()=>new(){Margin=new(4,5,4,5),TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center};
    static DataGrid Table()=>new(){IsReadOnly=true,AutoGenerateColumns=false,CanUserSortColumns=true,RowHeight=double.NaN,MinRowHeight=30,
        RowDetailsVisibilityMode=DataGridRowDetailsVisibilityMode.Collapsed,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
        SelectionMode=DataGridSelectionMode.Single,SelectionUnit=DataGridSelectionUnit.FullRow,CanUserAddRows=false};
    void Col(DataGrid grid,string caption,string field,int width,string? format=null,string? sort=null,bool expand=false)
    {
        var style=new Style(typeof(TextBlock),DataGridTextColumn.DefaultElementStyle);
        style.Setters.Add(new Setter(MarginProperty,new Thickness(5,0,5,0)));
        style.Setters.Add(new Setter(VerticalAlignmentProperty,VerticalAlignment.Center));
        if(grid!=history)
        {
            style.Setters.Add(new Setter(TextBlock.TextWrappingProperty,TextWrapping.NoWrap));
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis));
            style.Setters.Add(new Setter(ToolTipProperty,new Binding("Details")));
        }
        else
        {
            style.Setters.Add(new Setter(TextBlock.TextWrappingProperty,TextWrapping.Wrap));
            style.Setters.Add(new Setter(ToolTipProperty,new Binding("Text"){RelativeSource=RelativeSource.Self}));
        }
        if(format!=null)style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,TextAlignment.Right));
        grid.Columns.Add(new DataGridTextColumn{Header=caption,ElementStyle=style,MinWidth=width,Width=expand?new(1,DataGridLengthUnitType.Star):new(width),
            Binding=new Binding(field){Mode=BindingMode.OneWay,StringFormat=format},SortMemberPath=sort??field,CanUserSort=true});
    }
    static Grid Pair(string upper,DataGrid a,string lower,DataGrid b)
    {
        var panel=new Grid();
        panel.RowDefinitions.Add(new(){MinHeight=100});
        panel.RowDefinitions.Add(new(){Height=GridLength.Auto});
        panel.RowDefinitions.Add(new(){MinHeight=100});
        panel.Children.Add(new GroupBox{Header=upper,Content=a,Margin=new(0)});
        var splitter=new GridSplitter{Height=5,HorizontalAlignment=HorizontalAlignment.Stretch,ResizeDirection=GridResizeDirection.Rows};
        Grid.SetRow(splitter,1);panel.Children.Add(splitter);
        var second=new GroupBox{Header=lower,Content=b,Margin=new(0)};
        Grid.SetRow(second,2);panel.Children.Add(second);
        return panel;
    }

    internal MarketOrdersView(DesktopServices services,IHostNavigator navigator)
    {
        InitializeComponent();
        s=services;host=navigator;books=new(s);
        foreach(var grid in new[]{sellers,buyers})
        {
            grid.CellStyle=(Style)Resources["QuoteCell"];
            grid.Columns.Add(new DataGridTemplateColumn{Header="价格 ISK",MinWidth=139,Width=139,
                CellTemplate=(DataTemplate)Resources["QuotePrice"],SortMemberPath="Order.price",CanUserSort=true});
            Col(grid,"数量","Order.volume_remain",82,"N0");
            Col(grid,"地点","Location",266,expand:true);
            if(grid==buyers){Col(grid,"范围","Range",66,sort:"RangeSort");Col(grid,"最小成交量","Order.min_volume",91,"N0");}
            Col(grid,"距到期还有","Remaining",112,sort:"End");
        }
        Col(history,"日期","Date",102);
        Col(history,"均价","Average",105,"N2");
        Col(history,"最低价","Lowest",105,"N2");
        Col(history,"最高价","Highest",105,"N2");
        Col(history,"成交量","Volume",85,"N0");
        Col(history,"订单数","OrderCount",74,"N0");
        foreach(var grid in new[]{selling,buying,past})
        {
            Col(grid,"类型","Item",140,expand:true);
            Col(grid,"价格 ISK","Order.Price",112,"N2");
            Col(grid,"剩余 / 总量","Quantity",102,sort:"Order.VolumeRemain");
            if(grid==past){Col(grid,"方向","Side",63);Col(grid,"状态","State",80);}
            Col(grid,"空间站","Location",240,expand:true);
            Col(grid,"星域","Region",86);
            if(grid==buying){Col(grid,"范围","Range",66,sort:"RangeSort");Col(grid,"最小成交量","Order.MinVolume",91,"N0");}
            if(grid==past)Col(grid,"签发时间","Order.Issued",158);
            else Col(grid,"距到期还有","Remaining",112,sort:"End");
            Col(grid,"角色","Pilot",110);
            grid.SelectionChanged+=(_,_)=>{
                if(grid.SelectedItem is not Personal row)return;
                foreach(var other in new[]{selling,buying,past})
                    if(other!=grid)other.UnselectAll();
                SelectOrder(row);
            };
            grid.PreviewMouseLeftButtonDown+=(_,e)=>{
                if(e.OriginalSource is DependencyObject obj && ItemsControl.ContainerFromElement(grid,obj) is DataGridRow {IsSelected:true,Item:Personal row})
                    SelectOrder(row);
            };
        }
        left.Items.Add(new TabItem{Header="市场数据",Content=Pair("卖家",sellers,"买家",buyers)});
        left.Items.Add(new TabItem{Header="价格历史",Content=history});
        right.Items.Add(new TabItem{Header="个人订单",Content=Pair("出售中",selling,"求购中",buying)});
        right.Items.Add(new TabItem{Header="订单历史",Content=past});
        region.Margin=owner.Margin=new Thickness(5,0,10,0);
        search.Margin=filter.Margin=new Thickness(5,0,6,0);
        var market=new WrapPanel{Children={new TextBlock{Text="星域",VerticalAlignment=VerticalAlignment.Center},region,
            new TextBlock{Text="物品",VerticalAlignment=VerticalAlignment.Center},search,read}};
        var heading=new DockPanel{Children={icon,title}};
        title.FontWeight=FontWeights.SemiBold;title.FontSize=15;
        var mine=new WrapPanel{Children={owner,new TextBlock{Text="筛选",VerticalAlignment=VerticalAlignment.Center},filter,sync}};
        var root=new Grid{Margin=new(3)};
        root.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star),MinWidth=375});
        root.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        root.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star),MinWidth=375});
        void Row(FrameworkElement a,FrameworkElement b,GridLength height)
        {
            int row=root.RowDefinitions.Count;
            root.RowDefinitions.Add(new(){Height=height});
            Grid.SetRow(a,row);Grid.SetRow(b,row);Grid.SetColumn(b,2);
            root.Children.Add(a);root.Children.Add(b);
        }
        Row(market,mine,GridLength.Auto);
        Row(heading,total,GridLength.Auto);
        Row(quoteNote,personalNote,GridLength.Auto);
        Row(left,right,new GridLength(1,GridUnitType.Star));
        var divider=new GridSplitter{Width=6,HorizontalAlignment=HorizontalAlignment.Stretch,ResizeDirection=GridResizeDirection.Columns};
        Grid.SetColumn(divider,1);Grid.SetRowSpan(divider,root.RowDefinitions.Count);
        root.Children.Add(divider);Content=root;

        region.Items.Add(new Choice(Forge,"伏尔戈"));region.Items.Add(new Choice(Vale,"静寂谷"));region.SelectedIndex=0;
        ShowItem(34);
        BusinessWorkspace.BindSearch(this, search);
        ItemsView.AttachSuggestions(search,s,()=>Search(false),()=>search.Text!=itemName);
        search.KeyDown+=(_,e)=>{if(e.Key==Key.Enter){e.Handled=true;Search(false);}};
        read.Click+=(_,_)=>Search(true);
        region.SelectionChanged+=(_,_)=>{if(!binding)Search(false);};
        owner.SelectionChanged+=(_,_)=>{
            if(binding)return;
            orderReader=null;
            ShowOrderStatus();
            ApplyFilter();
            LoadMarket(false,true);
        };
        filter.TextChanged+=(_,_)=>ApplyFilter();
        sync.Click+=(_,_)=>SyncOrders();
        left.SelectionChanged+=(_,e)=>{if(e.Source==left && !binding && IsLoaded)LoadMarket(false);};
        Loaded+=(_,_)=>{s.Db.AuthorizationChanged+=AuthorizationChanged;RefreshData();LoadMarket(false,true);};
        Unloaded+=(_,_)=>{s.Db.AuthorizationChanged-=AuthorizationChanged;quotes?.Cancel();personal?.Cancel();};
    }

    void AuthorizationChanged(long id)=>Dispatcher.InvokeAsync(()=>{if(IsLoaded)SelectActive();});
    internal void SelectActive()
    {
        personal?.Cancel();
        quotes?.Cancel();
        orderReader=null;
        total.Text="";
        orders.Clear();selling.ItemsSource=buying.ItemsSource=past.ItemsSource=null;
        displayed=null;
        sellers.ItemsSource=buyers.ItemsSource=null;
        if(IsLoaded){RefreshData();LoadMarket(false,true);}
    }

    void ShowItem(int id)
    {
        type=id;
        itemName=s.Db.FindItemByExactNameOrId(id.ToString())?.DisplayName??id.ToString();
        search.Text=itemName;
    }

    void Search(bool force)
    {
        var q=search.Text.Trim();
        int id;
        if(q==itemName)id=type;
        else if(!int.TryParse(q,out id))
        {
            var found=s.Db.FindItemByExactNameOrId(q);
            if(found==null && q.Length>0)
            {
                var hits=ItemsView.Search(s,q,2);
                if(hits.Count==1)id=hits[0].TypeId;
            }
            else if(found!=null)id=found.TypeId;
        }
        if(id<=0 || id==29668)
        {
            quotes?.Cancel();displayed=null;sellers.ItemsSource=buyers.ItemsSource=history.ItemsSource=null;
            quoteNote.Text="请输入物品 ID、完整名称，或从搜索建议中选择。";title.Text="";icon.Source=null;
            return;
        }
        ShowItem(id);
        LoadMarket(force);
    }

    long? Reader=>owner.SelectedItem is Choice {Id:>0} choice?choice.Id:host.ActiveCharacterId;
    int Region=>(int)((region.SelectedItem as Choice)?.Id??Forge);
    void SelectOrder(Personal row)
    {
        var o=row.Order;
        if(o.RegionId<=0){quoteNote.Text="订单缺少星域信息。";return;}
        binding=true;
        var target=region.Items.OfType<Choice>().FirstOrDefault(r=>r.Id==o.RegionId);
        if(target==null){target=new Choice(o.RegionId,row.Region);region.Items.Add(target);}
        region.SelectedItem=target;
        ShowItem(o.TypeId);
        left.SelectedIndex=0;
        binding=false;
        orderReader=o.CharacterId;
        LoadMarket(false);
    }
    async void LoadMarket(bool force,bool local=false)
    {
        quotes?.Cancel();
        using var request=new CancellationTokenSource();
        quotes=request;
        var ct=request.Token;
        var reader=orderReader??Reader;
        var item=type;
        var area=MarketSyncService.HistoryRegion(Region,item);
        var prices=left.SelectedIndex==1;
        displayed=null;
        quoteNote.ToolTip=null;
        sellers.ItemsSource=buyers.ItemsSource=history.ItemsSource=null;
        quoteNote.Text=local?"读取本地行情…":"正在读取市场数据…";
        try
        {
            title.Text=(itemName==item.ToString()?$"物品 #{item}":itemName)+"  ·  "+regions.GetValueOrDefault(area,$"星域 #{area}");
            icon.Source=s.GetIconImage(item);
            if(prices)
            {
                var data=s.Db.GetTypeHistory(area,item,out _,out var current);
                bool failed=false;
                if(!local && (force || !current))
                {
                    try{data=await s.MarketSync.SyncHistoryAsync(area,item,ct);}
                    catch(Exception)when(!ct.IsCancellationRequested){failed=true;}
                }
                ct.ThrowIfCancellationRequested();
                history.ItemsSource=data.OrderByDescending(x=>x.Date).ToList();
                if(failed)
                    quoteNote.Text=data.Count>0?$"更新失败，保留上次历史 {data.Count:N0} 条，仅供参考":"更新失败，暂无成交记录可显示，请重试。";
                else if(local && !current)
                    quoteNote.Text=data.Count>0?$"历史已过期或时间异常，保留 {data.Count:N0} 条，点击刷新市场":"暂无有效历史，点击刷新市场";
                else
                    quoteNote.Text=data.Count>0?$"每日成交记录 {data.Count:N0} 条":"已核对，暂无成交记录";
                return;
            }
            map??=new StarmapIndex((await s.Portal.Atlas()).Map);
            ct.ThrowIfCancellationRequested();
            var profile=reader.HasValue?s.Characters.ListCharacters(reader).SingleOrDefault():null;
            void Display(RegionalMarket.Result result,bool complete)
            {
                if(quotes!=request || ct.IsCancellationRequested)return;
                var book=result with {Status=(profile==null?"":profile.Name+"  ·  ")+result.Status};
                if(complete)displayed=book;
                DisplayQuotes(book,complete);
            }
            var progress=new Progress<RegionalMarket.Result>(r=>Display(r,false));
            var result=await Task.Run(()=>books.Read(area,item,reader,map,local,force,ct,progress),ct);
            ct.ThrowIfCancellationRequested();
            Display(result,true);
            quoteNote.ToolTip="蓝色人物图标和蓝底表示所选角色范围内的个人挂单。静寂谷包含当前角色可读取的已发现建筑，未发现的私有市场可能缺失。";
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception e){if(!ct.IsCancellationRequested)quoteNote.Text="读取市场失败 · "+PublicIntel.DisplayError(e);}
        finally{if(quotes==request)quotes=null;}
    }

    internal void RefreshData()=>Reload(false);
    void SyncOrders()=>Reload(true);
    async void Reload(bool online)
    {
        personal?.Cancel();
        using var request=new CancellationTokenSource();
        personal=request;
        var ct=request.Token;
        sync.IsEnabled=false;
        var selected=(owner.SelectedItem as Choice)?.Id??0;
        personalNote.Text=online?"正在刷新个人挂单…":"正在读取本地订单…";
        try
        {
            var pilots=s.Db.ListPilots(true).Where(p=>p.Scopes.Split(' ').Contains(OrderScope)).ToArray();
            int errors=0;
            if(online)
                await Parallel.ForEachAsync(pilots.Where(p=>selected==0 || selected==p.CharacterId),
                    new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=2},async(p,c)=>{
                        try
                        {
                            var result=await s.CharacterSync.SyncModuleAsync(p.CharacterId,"orders",c);
                            if(result.Warnings.Count!=0)Interlocked.Increment(ref errors);
                        }
                        catch(Exception)when(!c.IsCancellationRequested){Interlocked.Increment(ref errors);}
                    });
            map??=new StarmapIndex((await s.Portal.Atlas()).Map);
            ct.ThrowIfCancellationRequested();
            foreach(var r in map.RegionsById.Values)regions.TryAdd((int)r.Id,r.Name.Resolve());
            var names=pilots.ToDictionary(p=>p.CharacterId,p=>p.CharacterName);
            var rows=s.Characters.GetCharacterOrders().Where(o=>!o.IsCorporation && names.ContainsKey(o.CharacterId)).ToArray();
            var items=s.IndustryStore.ShipNames(rows.Select(o=>o.TypeId).Distinct().ToArray(),includeGroup:false);
            var places=s.Characters.GetUniverseNames(rows.Select(o=>o.LocationId));
            if(online)
            {
                var api=new PilotReads(s.Esi);
                foreach(var p in pilots.Where(p=>selected==0 || selected==p.CharacterId))
                {
                    var keys=rows.Where(o=>o.CharacterId==p.CharacterId && !places.ContainsKey(o.LocationId)).Select(o=>o.LocationId).Distinct().ToArray();
                    if(keys.Length==0)continue;
                    string? token=p.Scopes.Split(' ').Contains("esi-universe.read_structures.v1")?await s.Sso.GetValidAccessTokenAsync(p.CharacterId,ct):null;
                    var resolved=await api.ResolveNames(s.Characters,keys,ct,token);
                    ct.ThrowIfCancellationRequested();
                    s.Characters.UpsertUniverseNames(resolved.Select(x=>(x.Key,x.Value,x.Key>int.MaxValue?"structure":"station")).ToList());
                    foreach(var pair in resolved)places[pair.Key]=pair.Value;
                }
            }
            ct.ThrowIfCancellationRequested();
            binding=true;
            owner.ItemsSource=pilots.Select(p=>new Choice(p.CharacterId,p.CharacterName)).Prepend(new(0,"全部角色")).ToList();
            owner.SelectedItem=owner.Items.OfType<Choice>().FirstOrDefault(x=>x.Id==selected)??owner.Items[0];
            binding=false;
            orders=rows.Select(o=>new Personal(o,items.GetValueOrDefault(o.TypeId,$"#{o.TypeId}"),names[o.CharacterId],
                places.GetValueOrDefault(o.LocationId,o.LocationId==RegionalMarket.CentralStation?RegionalMarket.CentralName:$"#{o.LocationId}"),
                regions.GetValueOrDefault(o.RegionId,$"#{o.RegionId}"))).ToList();
            var stamps=s.Characters.SnapshotTimes();
            cacheUntil=pilots.ToDictionary(p=>p.CharacterId,p=>stamps.GetValueOrDefault((p.CharacterId,"orders.expires")));
            ApplyFilter();
            if(displayed!=null)DisplayQuotes(displayed,true);
            ShowOrderStatus(online,errors);
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception e){if(!ct.IsCancellationRequested)personalNote.Text="读取订单失败 · "+PublicIntel.DisplayError(e);}
        finally{if(personal==request){personal=null;sync.IsEnabled=true;}}
    }
    void ShowOrderStatus(bool online=false,int errors=0)
    {
        if(cacheUntil.Count==0){personalNote.Text="请登录已授权读取个人订单的角色。";return;}
        var who=(owner.SelectedItem as Choice)?.Id??0;
        var expires=who==0?cacheUntil.Values.Max():cacheUntil.GetValueOrDefault(who);
        var status=errors>0?$"{errors} 个角色未完整更新，显示可用记录":online?"已读取":"本地记录";
        personalNote.Text=status+" · "+(expires>DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            ? $"ESI 缓存{(who==0 && cacheUntil.Count>1?"最晚":"")}至 {DateTimeOffset.FromUnixTimeSeconds(expires).ToLocalTime():HH:mm:ss}，新挂单可能延迟，请到期后刷新"
            : "单击订单查看对应星域行情");
    }
    void DisplayQuotes(RegionalMarket.Result book,bool complete)
    {
        var who=(owner.SelectedItem as Choice)?.Id??0;
        var area=MarketSyncService.HistoryRegion(Region,type);
        var active=orders.Where(x=>x.Order.State=="active" && (who==0 || x.Order.CharacterId==who) &&
            x.Order.TypeId==type && MarketSyncService.HistoryRegion(x.Order.RegionId,type)==area).ToArray();
        var mine=active.Select(x=>x.Order.OrderId).ToHashSet();
        var rows=book.Rows.Select(o=>{
            var system=map?.SystemsById.GetValueOrDefault(o.system_id)?.Name.Resolve();
            var place=book.Names.GetValueOrDefault(o.location_id,system==null?$"#{o.location_id}":$"{system} · #{o.location_id}");
            return new Quote(o,place,mine.Contains(o.order_id));
        }).ToList();
        // Personal and market snapshots have different cache lifetimes. Keep supplements out of the shared order book.
        var now=DateTimeOffset.UtcNow;
        mine.ExceptWith(book.Rows.Select(o=>o.order_id));
        foreach(var personal in active)
        {
            var o=personal.Order;
            if(!mine.Remove(o.OrderId) || o.OrderId<=0 || o.VolumeRemain<=0 || o.Price<=0 || !double.IsFinite(o.Price) ||
               o.Price>=(double)decimal.MaxValue || personal.End is not {} end || end<=now ||
               o.LocationId>=1_000_000_000_000 && !book.ReadableStructures.Contains(o.LocationId))continue;
            var order=new RegionalOrder(o.OrderId,type,o.LocationId,0,o.IsBuyOrder,(decimal)o.Price,
                o.VolumeRemain,o.MinVolume,o.Range,end.AddDays(-o.Duration),o.Duration);
            rows.Add(new Quote(order,"个人快照 · "+personal.Location,true));
        }
        sellers.ItemsSource=rows.Where(x=>!x.Order.is_buy_order).OrderBy(x=>x.Order.price).ToList();
        buyers.ItemsSource=rows.Where(x=>x.Order.is_buy_order).OrderByDescending(x=>x.Order.price).ToList();
        var added=rows.Count-book.Rows.Length;
        quoteNote.Text=book.Status+(complete?$"  ·  卖 {sellers.Items.Count:N0}  买 {buyers.Items.Count:N0}":"")+
            (added>0?$"  ·  含个人快照 {added} 单，行情未确认":"");
    }

    void ApplyFilter()
    {
        var who=(owner.SelectedItem as Choice)?.Id??0;
        var q=filter.Text.Trim();
        var matches=orders.Where(x=>(who==0 || x.Order.CharacterId==who) &&
            (x.Item.Contains(q,StringComparison.OrdinalIgnoreCase)||x.Order.TypeId.ToString().Contains(q))).ToList();
        var active=matches.Where(x=>x.Order.State=="active").ToArray();
        var asks=active.Where(x=>!x.Order.IsBuyOrder).ToList();
        var bids=active.Where(x=>x.Order.IsBuyOrder).ToList();
        selling.ItemsSource=asks;buying.ItemsSource=bids;
        past.ItemsSource=matches.Where(x=>x.Order.State!="active").ToList();
        total.Text=$"出售 {asks.Count} 单  {asks.Sum(x=>x.Order.Price*x.Order.VolumeRemain):N2} ISK   ·   求购 {bids.Count} 单  {bids.Sum(x=>x.Order.Price*x.Order.VolumeRemain):N2} ISK";
    }
}
