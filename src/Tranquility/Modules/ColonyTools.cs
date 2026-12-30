namespace Dealer.TQ;
public sealed partial class Planetary
{
    public record Service(long 行星,int 维护天数,int 到期采集器,int 未接发射台设施,decimal? 最早断料小时,decimal? 最早满仓小时,decimal? 补货趟数,decimal? 取货趟数,decimal 关税,decimal? 运费,decimal? 现货收支,int 缺料路由,int 产出无去向,decimal? 预计周期净值,decimal? 每日净值)
    {
        public DateTime? 提前提醒UTC {get;init;}
        public int 风险管线 {get;init;}
        public decimal? 采集剩余小时 {get;init;}
        public decimal? 最早维护小时=>风险管线+未接发射台设施+缺料路由+产出无去向>0?0:new[]{最早断料小时,最早满仓小时,采集剩余小时}.Min();
        public DateTime? 建议维护UTC {get;init;}
        public int 未设容量管段 {get;init;}
        public decimal? 最高负载百分比 {get;init;}
        public string 建议=>风险管线>0?"先核对管线":未接发射台设施+缺料路由+产出无去向>0?"修复路由":
            最早断料小时<=维护天数*24 || 最早满仓小时<=维护天数*24?"提前维护":到期采集器>0?"重启采集":"未见已知预警";
    }
    internal static Service ChargeTrips(Service x,decimal fee)
    {
        if(fee==0)return x;
        var net=x.预计周期净值-fee*(x.补货趟数+x.取货趟数);
        return x with {预计周期净值=net,每日净值=net/x.维护天数,现货收支=x.现货收支-fee*(x.补货趟数+x.取货趟数)};
    }
    internal static string FirstEvent(Service x)
    {
        if(x.建议维护UTC==null)return "周期内未推得时间";
        if(x.风险管线+x.未接发射台设施+x.缺料路由+x.产出无去向>0)return "先核对线路";
        var reasons=new List<string>();
        if(x.最早断料小时==x.最早维护小时)reasons.Add("断料");
        if(x.最早满仓小时==x.最早维护小时)reasons.Add("满仓");
        if(x.采集剩余小时==x.最早维护小时)reasons.Add("采集到期");
        return string.Join("、",reasons);
    }
    internal static Service? Preferred(IEnumerable<Service> choices)=>choices.Where(x=>x.每日净值!=null &&
        x.风险管线+x.未设容量管段+x.未接发射台设施+x.缺料路由+x.产出无去向==0 &&
        (x.最早维护小时==null || x.最早维护小时>=x.维护天数*24) && x.到期采集器==0)
        .OrderByDescending(x=>x.每日净值).ThenByDescending(x=>x.维护天数).FirstOrDefault();
    internal static string Urgency(Service x,DateTime now)=>x.建议维护UTC<=now?"立即处理":x.提前提醒UTC<=now?"提醒期内":x.建议维护UTC!=null?"稍后核对":"时间未知";
    internal static decimal? CargoCost(Catalog db,Restock row,decimal freight)
    {
        var volume=db.Items.GetValueOrDefault(row.类型)?.Volume;
        return row.仍需采购==0||freight==0?0:volume>0?row.仍需采购*volume*freight:null;
    }
    public record Transfer(string 星系,long 来源,long 目标,string 物品,long 数量,decimal? 体积,int 类型=0);
    internal record Restock(long 行星,string 物品,int 类型,long 调拨前,long 调入,long 仍需采购);
    internal static Restock[] Remaining(IEnumerable<Shipment> demand,Transfer[] moves)
    {
        var received=moves.ToLookup(x=>(x.目标,x.类型));
        return demand.Where(x=>x.待补充>0).GroupBy(x=>(x.行星,x.TypeId)).Select(g=>{
            var n=g.Sum(x=>x.待补充);var local=received[g.Key].Sum(x=>x.数量);
            return new Restock(g.Key.行星,g.First().物品,g.Key.TypeId,n,local,Math.Max(0,n-local));
        }).ToArray();
    }
    internal static DateTime? Alert(Service row,DateTimeOffset now,int lead)
        =>row.建议维护UTC is {} date?new DateTime(Math.Max(now.UtcDateTime.Ticks,date.AddHours(-lead).Ticks),DateTimeKind.Utc):null;
    internal record Haul(string 星系,long 来源,long 目标,int 种类,decimal? 总体积,decimal? 最少趟数);
    internal static Haul[] Loads(IEnumerable<Transfer> moves,decimal cargo)
    {
        if(cargo<=0)throw new ArgumentException("请输入有效货舱容量");
        return moves.GroupBy(x=>(x.星系,x.来源,x.目标)).Select(g=>{
            decimal? volume=Manifest.Total(g.Select(x=>x.体积));
            return new Haul(g.Key.星系,g.Key.来源,g.Key.目标,g.Count(),volume,volume==null?null:Math.Ceiling(volume.Value/cargo));
        }).ToArray();
    }
    internal record Pickup(string 星系,long 来源,int 目的地数,decimal? 装货体积,decimal? 分送趟数,decimal? 合并趟数下限,string 分送清单);
    internal static IEnumerable<Pickup> Pickups(Transfer[] moves,decimal cargo)
    {
        var separate=Loads(moves,cargo).ToLookup(x=>(x.星系,x.来源));
        foreach(var g in moves.GroupBy(x=>(x.星系,x.来源))){
            var v=Manifest.Total(g.Select(x=>x.体积));
            yield return new(g.Key.星系,g.Key.来源,separate[g.Key].Count(),v,Manifest.Total(separate[g.Key].Select(x=>x.最少趟数)),
                v.HasValue?Math.Ceiling(v.Value/cargo):null,string.Join("、",g.OrderBy(x=>x.目标).Select(x=>$"{x.目标} · {x.物品} × {x.数量}")));
        }
    }
    internal static IEnumerable<Transfer> Transfers(Catalog db,IEnumerable<(Colony Place,Shipment Row)> candidates)
    {
        foreach(var group in candidates.GroupBy(x=>(x.Place.OwnerId,x.Place.SolarSystemId,x.Row.TypeId))){
            var balances=group.Select(x=>x.Row).ToDictionary(x=>x.行星,x=>x.可调出-x.待补充);
            var supply=balances.Where(x=>x.Value>0).OrderByDescending(x=>x.Value).Select(x=>x.Key).ToArray();
            foreach(var (_,row) in group.OrderByDescending(x=>x.Row.待补充)){
                if(balances[row.行星]>=0)continue;
                foreach(long from in supply){
                    long n=Math.Min(balances[from],-balances[row.行星]);
                    if(n<=0)continue;
                    balances[from]-=n;balances[row.行星]+=n;
                    yield return new(row.星系,from,row.行星,row.物品,n,db.Size(row.TypeId)*n,row.TypeId);
                    if(balances[row.行星]==0)break;
                }
            }
        }
    }
    public static Service Review(Catalog db,Colony colony,Layout layout,int days,decimal cargo,decimal tax,decimal fee,decimal rate,Dictionary<int,decimal?> prices,DateTimeOffset now,Band[]? bands=null)
    {
        if(days is <1 or >30 || tax is <0 or >1 || fee is <0 or >1 || rate<0)throw new ArgumentException("检查天数和费用");
        var plan=StockPlan(db,colony,layout,days*24,cargo,now);
        var warnings=Forecast(db,layout,now);
        var ports=layout.Pins.Where(x=>db.Items.GetValueOrDefault(x.TypeId)?.En.Contains("Launchpad",StringComparison.OrdinalIgnoreCase)==true).ToArray();
        var isolated=layout.Pins.Count(p=>(p.SchematicId!=null||p.FactoryDetails!=null||p.ExtractorDetails!=null||p.Contents?.Length>0)&&!ports.Any(x=>Connected(layout,p.PinId,x.PinId)));
        var (missing,blocked)=RouteGaps(db,layout);
        var due=layout.Pins.Count(p=>p.ExtractorDetails!=null&&p.ExpiryTime<=now.AddDays(days));
        decimal? inbound=Manifest.Total(plan.Select(x=>x.待补充>0?x.补货体积:0));
        decimal? outbound=Manifest.Total(plan.Select(x=>x.可调出>0?x.取货体积:0));
        decimal? Trips(decimal? volume)=>volume.HasValue?Math.Ceiling(volume.Value/cargo):null;
        decimal? freight=rate==0?0:(inbound+outbound)*rate;
        var toll=plan.Sum(x=>Tariff(Tier(db,x.TypeId))*tax*(x.待补充/2m+x.可调出));
        var delta=Manifest.Total(plan.Select(x=>x.可调出==0&&x.待补充==0?0:prices.GetValueOrDefault(x.TypeId)*(x.可调出*(1-fee)-x.待补充)));
        decimal? cycle=Manifest.Total(plan.Select(x=>{
            var net=(x.每小时产量-x.每小时消耗)*24*days;
            if(net==0)return (decimal?)0;
            var taxCost=Tariff(Tier(db,x.TypeId))*tax*(net>0?net:-net/2);
            var shipping=rate==0?0:db.Items.GetValueOrDefault(x.TypeId)?.Volume*Math.Abs(net)*rate;
            return prices.GetValueOrDefault(x.TypeId)*(net>0?net*(1-fee):net)-taxCost-shipping;
        }));
        var links=bands??Traffic(db,colony.PlanetId,layout,0).ToArray();
        var risks=links.Count(x=>x.校验 is not ("未设阈值" or "阈值内"));
        if(risks+isolated+missing+blocked>0 || layout.Pins.Any(x=>x.ExtractorDetails is {} e &&
            (x.ExpiryTime==null || e.QtyPerCycle is not >0 || e.CycleTime is not >0)))cycle=null;
        var result=new Service(colony.PlanetId,days,due,isolated,warnings.Min(x=>x.断料小时),warnings.Min(x=>x.满仓小时),Trips(inbound),Trips(outbound),toll,freight,isolated+missing+blocked>0?null:delta-toll-freight,missing,blocked,cycle,cycle/days){
            风险管线=risks,未设容量管段=links.Count(x=>x.校验=="未设阈值"),最高负载百分比=links.Select(x=>x.负载百分比).Max(),
            采集剩余小时=layout.Pins.Where(x=>x.ExtractorDetails!=null && x.ExpiryTime!=null)
                .Select(x=>(decimal?)Math.Max(0,(x.ExpiryTime!.Value-now).TotalHours)).Min()
        };
        return result with {建议维护UTC=result.最早维护小时 is decimal h && h<=days*24?now.UtcDateTime.AddHours((double)Math.Max(0,h)):null};
    }
    public record Band(long 行星,long 起点,long 终点,int 级别,decimal? 负载每小时,string 校验)
    {
        public decimal? 上限 {get;init;}
        public decimal? 负载百分比=>上限>0 && 负载每小时!=null?decimal.Round(100*负载每小时!.Value/上限.Value,2):null;
    }
    public record BandLimit(long Planet,long A,long B,decimal Capacity);
    static IEnumerable<(long,long)> Path(Flow flow)
    {
        long last=flow.SourcePinId;
        foreach(long point in (flow.Waypoints??[]).Append(flow.DestinationPinId))
        {
            yield return (Math.Min(last,point),Math.Max(last,point));
            last=point;
        }
    }
    static (long,long) Edge(Link link)=>(Math.Min(link.SourcePinId,link.DestinationPinId),Math.Max(link.SourcePinId,link.DestinationPinId));
    public static IEnumerable<Band> Traffic(Catalog db,long planet,Layout layout,decimal limit,List<BandLimit>? custom=null)
    {
        var pins=layout.Pins.ToDictionary(x=>x.PinId);
        var recipes=db.PI.Values.ToDictionary(x=>x.Id);
        var loads=layout.Links.ToDictionary(Edge,x=>(decimal?)0m);
        int? Period(long id)=>pins.GetValueOrDefault(id) is {} pin?
            pin.ExtractorDetails?.CycleTime??recipes.GetValueOrDefault(pin.SchematicId??pin.FactoryDetails?.SchematicId??0)?.Seconds:null;
        foreach(var f in layout.Routes)
        {
            var seconds=Period(f.SourcePinId)??Period(f.DestinationPinId);
            decimal? volume=seconds>0 && f.Quantity>0 ? db.Items.GetValueOrDefault(f.ContentTypeId)?.Volume*f.Quantity*3600/seconds:null;
            foreach(var edge in Path(f))
                if(loads.ContainsKey(edge))loads[edge]+=volume;
                else yield return new(planet,edge.Item1,edge.Item2,-1,null,"缺少实际管线");
        }
        foreach(var link in layout.Links)
        {
            var load=loads[Edge(link)];
            var cap=custom?.FirstOrDefault(x=>x.Planet==planet && (x.A,x.B)==Edge(link))?.Capacity??limit;
            yield return new(planet,link.SourcePinId,link.DestinationPinId,link.LinkLevel,load,
                load==null?"周期或体积未知":cap<=0?"未设阈值":load>cap?"超过阈值":"阈值内"){上限=cap<=0?null:cap};
        }
    }
    public static (int Inputs,int Outputs) RouteGaps(Catalog db,Layout layout)
    {
        var recipes=db.PI.Values.ToDictionary(x=>x.Id);
        var ids=layout.Pins.Select(x=>x.PinId).ToHashSet();
        var links=layout.Links.Select(Edge).ToHashSet();
        var valid=layout.Routes.Where(x=>x.Quantity>0 && x.SourcePinId!=x.DestinationPinId &&
            ids.Contains(x.SourcePinId) && ids.Contains(x.DestinationPinId) && Path(x).All(links.Contains)).ToArray();
        int missing=0,blocked=0;
        foreach(var pin in layout.Pins)
        {
            var recipe=recipes.GetValueOrDefault(pin.SchematicId??pin.FactoryDetails?.SchematicId??0);
            if(recipe!=null)missing+=recipe.Inputs.Keys.Count(k=>!valid.Any(x=>x.DestinationPinId==pin.PinId && x.ContentTypeId==k));
            if((recipe?.Product??pin.ExtractorDetails?.ProductTypeId) is int id &&
                !valid.Any(x=>x.SourcePinId==pin.PinId && x.ContentTypeId==id))blocked++;
        }
        return (missing,blocked);
    }
    public record Duty(long 角色,int 上限,int 已用,int 中心等级,int 空位);
    public record Run(long 角色,int 行星,string 名称,int 产品,int 维护间隔天);
    public record SiteTax(int Id,decimal Rate);
    public static (decimal? Share,decimal? Payback) Liquidity(Scenario row, Day[] history,decimal cost)
    {
        var volume=history.Sum(x=>(decimal)x.Volume);
        return (volume>0?3000m*row.Daily/volume:null,row.Profit>0?cost/row.Profit:null);
    }
    public static bool Connected(Layout layout,long from,long to)
    {
        var seen=new HashSet<long>{from};
        var q=new Queue<long>();q.Enqueue(from);
        while(q.TryDequeue(out var id))
        {
            if(id==to)return true;
            foreach(var edge in layout.Links)
            {
                var next=edge.SourcePinId==id?edge.DestinationPinId:edge.DestinationPinId==id?edge.SourcePinId:0;
                if(next!=0 && seen.Add(next))q.Enqueue(next);
            }
        }
        return false;
    }

    static void Editor(Desk d,Context c,Dictionary<long,Layout> snapshots)
    {
        if(snapshots.Count==0)throw new ArgumentException("请先同步殖民地");
        var sites=Pick(snapshots.Keys,140);
        var edits=c.List<KeyValuePair<long,Layout>>("pi-layouts");
        var history=new Stack<Layout>();
        var canvas=Chart(290);
        canvas.Background=Ink("#EFF5FC");
        canvas.ClipToBounds=true;
        var rows=Table();var routes=Table();
        var src=Field("",112);var dst=Field("",112);
        var item=Field("",115);var qty=Field("1",65);
        long Site()=>(long)sites.SelectedItem;
        Layout state=snapshots[Site()];
        void Show()
        {
            canvas.Children.Clear();
            var w=Math.Max(300,canvas.ActualWidth)-36;
            Point Pos(Pin x)=>new(10+w*(x.Longitude/(2*Math.PI)),10+248*x.Latitude/Math.PI);
            var pts=state.Pins.ToDictionary(x=>x.PinId,Pos);
            foreach(var link in state.Links)
                if(pts.TryGetValue(link.SourcePinId,out var a) && pts.TryGetValue(link.DestinationPinId,out var b))
                    Ui.Line(canvas,a.X,a.Y,b.X,b.Y,"#89A5D8",2);
            foreach(var pin in state.Pins)
            {
                var p=pts[pin.PinId];
                var marker=new Border{Background=Ink(pin.ExtractorDetails!=null?Green:Blue),Width=16,Height=16,CornerRadius=new(8),ToolTip=c.Db.Name(pin.TypeId)+" · "+pin.PinId,Cursor=System.Windows.Input.Cursors.Hand};
                Canvas.SetLeft(marker,p.X-8);Canvas.SetTop(marker,p.Y-8);canvas.Children.Add(marker);
                marker.MouseLeftButtonDown+=(_,e)=>{marker.CaptureMouse();e.Handled=true;};
                marker.MouseMove+=(_,e)=>{if(marker.IsMouseCaptured){var pt=e.GetPosition(canvas);Canvas.SetLeft(marker,pt.X-8);Canvas.SetTop(marker,pt.Y-8);}};
                marker.MouseLeftButtonUp+=(_,e)=>{
                    if(!marker.IsMouseCaptured)return;
                    marker.ReleaseMouseCapture();
                    var pt=e.GetPosition(canvas);
                    if((pt-p).Length<5){if(src.Text==""||dst.Text!=""){src.Text=pin.PinId.ToString();dst.Clear();}else dst.Text=pin.PinId.ToString();Show();return;}
                    history.Push(state);
                    state=state with {Pins=state.Pins.Select(x=>x!=pin?x:x with {Longitude=Math.Clamp((pt.X-10)/w,0,1)*2*Math.PI,Latitude=Math.Clamp((pt.Y-10)/248,0,1)*Math.PI}).ToArray()};
                    Show();
                };
            }
            rows.Show(Forecast(c.Db,state,DateTimeOffset.UtcNow));
            routes.Show(state.Routes.Select(x=>new{起点=x.SourcePinId,终点=x.DestinationPinId,货物=c.Db.Name(x.ContentTypeId),每周期=x.Quantity,有连接=Connected(state,x.SourcePinId,x.DestinationPinId)}));
        }
        void Load()
        {
            state=edits.FirstOrDefault(x=>x.Key==Site()).Value??snapshots[Site()];
            src.Clear();dst.Clear();history.Clear();Show();
        }
        sites.SelectionChanged+=(_,_)=>Load();
        canvas.SizeChanged+=(_,_)=>Show();
        Load();
        d.Drawer("本地布局 · 拖动设施，单击两点选起终点",Stack(Tabs(("产能预测",rows),("线路",routes)),Bar(sites,d.Do("撤销",()=>{if(history.TryPop(out var old)){state=old;Show();}}),
            d.Do("还原快照",()=>{history.Push(state);state=snapshots[Site()];Show();}),d.Do("保存本地布局",()=>{edits.RemoveAll(x=>x.Key==Site());edits.Add(new(Site(),state));d.Say("已保存模拟布局，原始同步快照不变。");})),
            canvas,Bar(src,"→",dst,"货物",item,"数量",qty,d.Do("调整路线",()=>{
                var a=CountOf(src,1,long.MaxValue);var b=CountOf(dst,1,long.MaxValue);
                if(a==b||!Connected(state,a,b))throw new ArgumentException("请选两个已有管线连接的设施");
                var type=Resolve(c.Db,item).Id;var count=CountOf(qty,0);
                var next=state.Routes.Where(x=>x.SourcePinId!=a||x.DestinationPinId!=b||x.ContentTypeId!=type).ToList();
                if(count>0)next.Add(new(a,b,type,count));
                history.Push(state);state=state with {Routes=next.ToArray()};Show();
            },true)),Small("填 0 移除路线。按净流量预测，未验证管线带宽、真实距离及争用。")),1000);
    }
}
