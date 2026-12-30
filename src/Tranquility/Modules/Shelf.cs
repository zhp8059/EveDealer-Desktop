using System.Net.Http;
using System.Text.RegularExpressions;

namespace Dealer.TQ;
public sealed partial class Contracts
{
    public record Sample(int Region,Contract Offer,Content[] Lines,DateTimeOffset Seen,DateTimeOffset? Gone=null);
    public static long ParseId(string text)
    {
        var m=Regex.Match(text.Trim(),@"^(?:https://(?:www\.)?eveonline\.com/(?:[a-z-]+/)?contracts?/|https://esi\.evetech\.net/(?:latest/)?contracts/public/items/|(?:<url=)?contract:\d+//)?([1-9]\d{0,18})(?:/|>[^<]*</url>)?$",RegexOptions.IgnoreCase);
        return m.Success && long.TryParse(m.Groups[1].Value,out var id)?id:throw new ArgumentException("请输入合同号、游戏 contract:星系//合同号 或 CCP 合同物品链接。");
    }

    public static IEnumerable<Sample> Shelf(Context c)=>c.List<Sample>("shelf");
    public static decimal? Unit(Sample s)
    {
        if(s.Offer.Type!="item_exchange" || s.Lines.Length!=1 || !s.Lines[0].IsIncluded || s.Offer.Price is not >0 || s.Offer.Reward is >0 || s.Lines[0].Quantity<=0)return null;
        return s.Offer.Price/s.Lines[0].Quantity;
    }
    public static decimal? Median(IEnumerable<decimal> samples)
    {
        var a=samples.Order().ToArray();
        return a.Length==0?null:(a[a.Length/2]+a[(a.Length-1)/2])/2;
    }
    public static decimal[] Comparable(Context c,Content item,long except=0) => Shelf(c).Where(x=>x.Offer.ContractId!=except)
        .Where(x=>Live(x,DateTimeOffset.UtcNow) && Unit(x)!=null)
        .Where(x=>x.Lines[0].TypeId==item.TypeId && (x.Lines[0].IsBlueprintCopy==true)==(item.IsBlueprintCopy==true)
            && (item.IsBlueprintCopy!=true || item.Runs is >0 && item.MaterialEfficiency!=null && item.TimeEfficiency!=null && x.Lines[0].Runs==item.Runs && x.Lines[0].MaterialEfficiency==item.MaterialEfficiency && x.Lines[0].TimeEfficiency==item.TimeEfficiency))
        .DistinctBy(x=>x.Offer.ContractId).Select(x=>Unit(x)!.Value).ToArray();
    internal static bool Includes(Catalog db,Content[] items,string required,string excluded,long minimum,bool included=true)=>Filter(db,required,excluded,minimum,included)(items);
    internal static Func<Content[],bool> Filter(Catalog db,string required,string excluded,long minimum,bool included,bool any=false,bool both=false)
    {
        static string[] Terms(string text)=>text.Split([';','；'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        var must=Terms(required).Distinct(StringComparer.OrdinalIgnoreCase).Select(k=>{
            var qty=Regex.Match(k,@"^(.+?)\s*[×*]\s*(\d+)$");
            if(!qty.Success)return Match(db,k,minimum,included);
            if(!long.TryParse(qty.Groups[2].Value,out var n) || n<1)throw new ArgumentException("请核对每种物品数量");
            return Match(db,qty.Groups[1].Value.Trim(),n,included);
        }).ToArray();
        var reject=Terms(excluded).Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(k=>both?new[]{Match(db,k,1,true),Match(db,k,1,false)}:new[]{Match(db,k,1,included)}).ToArray();
        return items=>(any && must.Length>0?must.Any(test=>test(items)):must.All(test=>test(items))) && !reject.Any(test=>test(items));
    }
    internal static decimal? Estimate(Content[] lines,bool incoming,Dictionary<int,decimal> prices)
    {
        decimal sum=0;
        foreach(var x in lines.Where(x=>x.IsIncluded==incoming))
        {
            if(x.Quantity<=0 || x.IsBlueprintCopy==true || !prices.TryGetValue(x.TypeId,out var price) || price<=0)return null;
            sum+=x.Quantity*price;
        }
        return sum>0?sum:null;
    }
    internal static long? Origin(Catalog db,Contract offer)=>db.Stations.TryGetValue(offer.StartLocationId??0,out var id)?id:null;
    internal static decimal? IndependentMedian(Context c,Content item,long id,long issuer,long? organization=null)
        =>Median(Independent(c,item,id,issuer,organization));
    internal static decimal[] Independent(Context c,Content item,long id,long issuer,long? organization=null,bool perRun=false)
    {
        if(item.IsBlueprintCopy!=true || item.Runs is not >0 || item.MaterialEfficiency==null || item.TimeEfficiency==null)return [];
        var now=DateTimeOffset.UtcNow;
        return Shelf(c).Where(s=>s.Offer.IssuerId>0 && s.Offer.IssuerId!=issuer && s.Offer.ContractId!=id &&
            (s.Offer.ForCorporation!=true || s.Offer.IssuerCorporationId>0 && s.Offer.IssuerCorporationId!=organization) &&
            s.Gone==null && s.Offer.DateExpired>now && s.Seen>now.AddHours(-1) && s.Seen<=now && Unit(s)!=null &&
            s.Lines[0] is {IsBlueprintCopy:true} k && k.TypeId==item.TypeId && (perRun?k.Runs>0:k.Runs==item.Runs) && k.MaterialEfficiency==item.MaterialEfficiency && k.TimeEfficiency==item.TimeEfficiency)
            .GroupBy(s=>s.Offer.ForCorporation==true?-s.Offer.IssuerCorporationId!.Value:s.Offer.IssuerId).Select(g=>g.Min(x=>Unit(x)!.Value/(perRun?x.Lines[0].Runs!.Value:1))).Order().ToArray();
    }
    internal static decimal? Premium(decimal? asking,decimal? reference)=>asking>0 && reference>0?decimal.Round((asking.Value/reference.Value-1)*100,2):null;
    internal static bool Live(Sample sample,DateTimeOffset now)=>sample.Gone==null && sample.Offer.DateExpired>now && sample.Seen>now.AddHours(-1) && sample.Seen<=now;
    internal static long SellerKey(Contract offer)=>offer.ForCorporation==true?-(offer.IssuerCorporationId??0):offer.IssuerId;
    internal static int[] Rotation(IEnumerable<int> watched,List<Sweep> stats)=>
        watched.Distinct().OrderBy(id=>stats.FirstOrDefault(x=>x.星域==id)?.目录时间UTC)
            .ThenByDescending(id=>stats.FirstOrDefault(x=>x.星域==id)?.待核).ToArray();
    internal static string Risk(decimal[] prices)=>prices.Length switch{
        0=>"无同类挂牌",<3=>"不足 3 份",_=>prices.Max()>prices.Min()*2?"最高超最低两倍":"仅挂牌，非成交"};
    internal static decimal? HaulNet(decimal? reward,int systems,decimal cost)=>systems>0?reward-cost*(systems-1):null;
    static void Track(Context c,int region,Contract offer,Content[] lines)
    {
        var list=c.List<Sample>("shelf");
        list.RemoveAll(x=>x.Offer.ContractId==offer.ContractId);
        list.Add(new(region,offer,lines,DateTimeOffset.UtcNow));
        if(list.Count>12000)list.RemoveRange(0,list.Count-12000); // Bound the per-pilot snapshot even when all regions are selected.
    }
    public record Sweep(int 星域,DateTimeOffset 目录时间UTC,int 有效合同,int 明细已核,long 上次编号)
    {
        public int 待核=>Math.Max(0,有效合同-明细已核);
        public decimal? 覆盖率=>有效合同>0?Math.Min(100,decimal.Round(明细已核*100m/有效合同,1)):null;
        public int 预计轮次(int cap)=>checked((int)Math.Ceiling((decimal)待核/Math.Max(1,cap)));
    }
    static async Task<int> ReadRegion(Context c,int region,int limit,Action<int> report,CancellationToken t)
    {
        var list=c.List<Sample>("shelf");
        var stats=c.List<Sweep>("contract-coverage");
        var batch=await c.Api.All<Contract>($"contracts/public/{region}",t);
        var ids=batch.Select(x=>x.ContractId).ToHashSet();
        if(ids.Count!=batch.Length || ids.Any(x=>x<=0))throw new ArgumentException("合同分页异常，请重试");
        var now=DateTimeOffset.UtcNow;
        var valid=batch.Where(x=>x.Type!="courier" && x.DateExpired>now).OrderByDescending(x=>x.ContractId).ToArray();
        var active=valid.Select(x=>x.ContractId).ToHashSet();
        for(int i=0;i<list.Count;i++)
        {
            var old=list[i];
            if(old.Region!=region)continue;
            if(ids.Contains(old.Offer.ContractId))list[i]=old with {Seen=now,Gone=null};
            else if(old.Gone==null)list[i]=old with {Gone=now};
        }
        var last=stats.FirstOrDefault(x=>x.星域==region)?.上次编号??0;
        var seen=list.Where(x=>x.Gone==null).Select(x=>x.Offer.ContractId).ToHashSet();
        int added=0,attempts=0;
        try
        {
            foreach(var x in valid.OrderBy(x=>x.ContractId>=last).Where(x=>!seen.Contains(x.ContractId)))
            {
                if(attempts++>=limit)break;
                t.ThrowIfCancellationRequested();
                try
                {
                    var items=await c.Api.All<Content>($"contracts/public/items/{x.ContractId}",t);
                    if(items.Length>0 && items.All(i=>i.Quantity>0) && items.DistinctBy(i=>i.RecordId).Count()==items.Length)
                    {
                        Track(c,region,x,items);report(++added);
                    }
                }
                catch(HttpRequestException ex) when((int?)ex.StatusCode is 204 or 404){}
                last=x.ContractId;
                await Task.Delay(300,t);
            }
        }
        finally
        {
            stats.RemoveAll(x=>x.星域==region);
            stats.Add(new(region,now,valid.Length,list.Where(x=>x.Region==region && x.Gone==null && active.Contains(x.Offer.ContractId)).Select(x=>x.Offer.ContractId).Distinct().Count(),last));
        }
        return added;
    }
    public static async Task Maintain(Context c,CancellationToken token)
    {
        var subscriptions=c.List<int>("contract-watch");
        if(subscriptions.Count==0 || c.Scanning)return;
        var stats=c.List<Sweep>("contract-coverage");
        var region=Rotation(subscriptions,stats).First();
        c.Scanning=true;
        try{await ReadRegion(c,region,12,_=>{},token);}
        finally{c.Scanning=false;}
    }
    internal record SavedQuery(string Name,int Region,bool All,string Items,string Excluded,long Count,decimal Min,long? Issuer,long? Org,bool Live,bool Give)
    {
        public decimal Floor {get;init;}
        public bool Any {get;init;}
        public bool Both {get;init;}
        public override string ToString()=>Name;
        public bool Seller(Contract offer)=>(Issuer==null||offer.IssuerId==Issuer) && (Org==null||offer.ForCorporation==true&&offer.IssuerCorporationId==Org);
    }
    internal static int Backlog(IEnumerable<Sweep> rows,IEnumerable<int> watch)
    {
        var selected=watch.ToHashSet();
        return rows.Where(x=>selected.Contains(x.星域)).Sum(x=>x.待核);
    }
    internal static void Index(Desk d,Context c,int initial,int product=0)
    {
        var regions=c.Db.Regions.Where(x=>x.Key is >=10000001 and <11000000).OrderBy(x=>x.Value).ToArray();
        var region=Pick(regions,150,Array.FindIndex(regions,x=>x.Key==initial));
        region.DisplayMemberPath="Value";
        var all=Check("全部星域");
        var term=SearchBox("物品或 ID",160);
        if(product!=0)term.Text=product.ToString();
        var any=Check("任一命中");var both=Check("双向排除");var estimate=Field("0",105);
        Dictionary<int,decimal> averages=[];DateTimeOffset until=default;
        var min=Field("0",95);var qty=Field("1",64);var issuer=Field("",120);
        var live=Check("近一小时在架");var side=Pick(new[]{"我收到","我提供"},96);
        var missing=Check("优先补缺");var count=Field("5",42);
        var budget=Field("10",52);
        var exclude=SearchBox("排除物品",120);
        var grid=Table();
        var status=Small("手动补齐可中断续查。订阅后工具运行期间每五分钟轮查一个星域，最多 12 份。保留最近 12,000 份。");
        var watch=c.List<int>("contract-watch");
        var stats=c.List<Sweep>("contract-coverage");
        var coverage=Table();var organization=Field("",112);
        var saved=c.List<SavedQuery>("shelf-query");
        var profile=Pick(saved.ToArray(),146);var title=Field("",108,"条件名称");
        SavedQuery Criteria()=>new(title.Text.Trim(),Selected(),all.IsChecked==true,term.Text,exclude.Text,CountOf(qty),Num(min),
            string.IsNullOrWhiteSpace(issuer.Text)?null:CountOf(issuer),string.IsNullOrWhiteSpace(organization.Text)?null:CountOf(organization),live.IsChecked==true,side.SelectedIndex==1){Floor=Num(estimate),Any=any.IsChecked==true,Both=both.IsChecked==true};
        void Profiles(){profile.ItemsSource=saved.ToArray();profile.SelectedIndex=saved.Count-1;}
        void Summary(){
            var queue=Rotation(watch,stats).Select((id,i)=>(id,i)).ToDictionary(x=>x.id,x=>x.i+1);
            var active=c.List<Sample>("shelf").Where(x=>x.Gone==null && x.Offer.DateExpired>DateTimeOffset.UtcNow).ToLookup(x=>x.Region);
            coverage.Show(regions.Where(x=>watch.Contains(x.Key)||stats.Any(y=>y.星域==x.Key)).Select(x=>{
            var record=stats.FirstOrDefault(y=>y.星域==x.Key);
            return new{星域=x.Value,订阅=watch.Contains(x.Key),下轮顺序=queue.TryGetValue(x.Key,out var order)?order:(int?)null,小时内核过=active[x.Key].Count(y=>Live(y,DateTimeOffset.UtcNow)),目录时间UTC=record?.目录时间UTC,当时非快递=record?.有效合同,当时已核=record?.明细已核,覆盖百分比=record?.覆盖率,按后台每轮12份=record?.预计轮次(12),待核=record?.待核,上次编号=record?.上次编号,当前保留=active[x.Key].Count()};
        }));
        }
        var metrics=H("");
        var list=c.List<Sample>("shelf");
        int Selected()=>region.SelectedItem is KeyValuePair<int,string> v?v.Key:throw new ArgumentException("请选择星域");
        var sellers=Table();var tabs=Tabs(("物品检索",grid),("订阅与覆盖",coverage),("独立发布方",sellers));
        Contract[] shown=[];
        Contract Chosen()=>grid.SelectedItem is object row && grid.ItemsSource is Array source?shown[Array.IndexOf(source,row)]:throw new ArgumentException("请先选一份合同");
        void Display()
        {
            var query=Criteria();
            var floor=query.Min;var minimum=query.Count;
            var cutoff=DateTimeOffset.UtcNow;
            var incoming=side.SelectedIndex==0;
            if(until<=cutoff)averages.Clear();
            if(query.Floor>0 && averages.Count==0){grid.ItemsSource=sellers.ItemsSource=null;metrics.Text="请先读取有效的 CCP 均价，再按估值检索";return;}
            var matches=Filter(c.Db,term.Text,exclude.Text,minimum,incoming,query.Any,query.Both);
            var hit=list.Where(x=>(all.IsChecked==true || x.Region==Selected()) && query.Seller(x.Offer)
                && (live.IsChecked!=true || Live(x,cutoff))
                && x.Lines.Any(i=>i.IsIncluded==incoming) && matches(x.Lines) && (floor==0 || x.Offer.Price>=floor) && (query.Floor==0 || Estimate(x.Lines,incoming,averages)>=query.Floor)).Reverse().ToArray();
            var fresh=hit.Where(x=>Live(x,cutoff)).DistinctBy(x=>x.Offer.ContractId).ToArray();
            sellers.Show(fresh.GroupBy(x=>SellerKey(x.Offer)).Where(g=>g.Key!=0).Select(g=>new{
                类型=g.Key<0?"军团代发":"个人",编号=Math.Abs(g.Key),在架样本=g.Count(),代发人数=g.Select(x=>x.Offer.IssuerId).Distinct().Count(),
                涉及星域=g.Select(x=>x.Region).Distinct().Count(),最近核对UTC=Utc(g.Max(x=>x.Seen))}).OrderByDescending(x=>x.在架样本));
            var prices=fresh.Where(x=>Unit(x)!=null).ToArray();
            bool comparable=prices.Select(x=>(x.Lines[0].TypeId,x.Lines[0].IsBlueprintCopy==true,x.Lines[0].Runs,x.Lines[0].MaterialEfficiency,x.Lines[0].TimeEfficiency)).Distinct().Count()==1;
            var units=prices.Select(x=>Unit(x)!.Value).ToArray();
            metrics.Text=$"匹配 {hit.Length} / {list.Count} · "+(comparable?$"近一小时单品挂牌 {units.Length} 份 · 最低 {Money(units.Min())} · 中位 {Money(Median(units))} · 均价 {Money(units.Average())}":"请筛选同类单品比较价格");
            shown=hit.Select(x=>x.Offer).ToArray();
            grid.Show(hit.Select(s=>new{编号=s.Offer.ContractId,所选方向估值=Estimate(s.Lines,incoming,averages),发布者=s.Offer.IssuerId,代军团=s.Offer.ForCorporation,军团=s.Offer.IssuerCorporationId,星域=c.Db.Regions.GetValueOrDefault(s.Region),物品=string.Join("、",s.Lines.Select(i=>(i.IsIncluded?"":"需提供 ")+c.Db.Name(i.TypeId)+(i.IsBlueprintCopy==true?$" BPC {i.Runs} 流程 ME{i.MaterialEfficiency}/TE{i.TimeEfficiency}":""))),报价=s.Offer.Price,单价=Unit(s),最近核对=Utc(s.Seen),下架观察=s.Gone is {} g?Utc(g):s.Offer.DateExpired<=DateTimeOffset.UtcNow?"到期":"未知"}));
        }
        async Task Scan(CancellationToken t,bool round=false)
        {
            if(c.Scanning)throw new ArgumentException("当前已有索引任务，请稍后再试");
            var cap=round?(int)CountOf(budget,1,50):int.MaxValue;
            var order=Rotation(watch,stats);
            if(missing.IsChecked==true)order=order.OrderByDescending(k=>stats.FirstOrDefault(x=>x.星域==k)?.待核??int.MaxValue).ToArray();
            var ids=round?order.Take((int)CountOf(count,1,Math.Max(1,regions.Length))).ToArray():regions.Where(x=>all.IsChecked==true || x.Key==Selected()).Select(x=>x.Key).ToArray();
            if(ids.Length==0)throw new ArgumentException("请先订阅要轮查的星域");
            c.Scanning=true;
            int total=0;
            try
            {
                foreach(var key in ids)
                {
                    t.ThrowIfCancellationRequested();
                    var name=c.Db.Regions.GetValueOrDefault(key);
                    status.Text="读取 "+name;
                    total+=await ReadRegion(c,key,cap,n=>status.Text=$"{name} · 已核 {total+n} 份，停止后保留已核明细",t);
                }
                status.Text=$"本轮新增 {total} 份 · 已有目录的订阅区尚待核对 {Backlog(stats,watch)} 份。尚未读取目录 {watch.Distinct().Count(x=>stats.All(y=>y.星域!=x))} 区。";
            }
            finally {c.Scanning=false;Summary();Display();}
        }
        Display();
        Summary();
        void Watch(bool value)
        {
            foreach(var pair in regions.Where(x=>all.IsChecked==true||x.Key==Selected()))
            {
                watch.Remove(pair.Key);if(value)watch.Add(pair.Key);
            }
            Summary();status.Text=$"订阅 {watch.Count} 区 · 每五分钟轮查一区，每次补读最多 12 份明细";
        }
        d.Drawer("合同货架 · 本地样本",Stack(tabs,Bar(region,all,d.Do("订阅",()=>Watch(true)),d.Do("退订",()=>Watch(false)),d.Go("补齐索引",t=>Scan(t),true),"每区",budget,"轮查区数",count,missing,d.Go("轮查订阅区",t=>Scan(t,true))),
            Bar("条件",profile,d.Do("套用",()=>{
                var q=profile.SelectedItem as SavedQuery??throw new ArgumentException("请选择条件");
                int idx=Array.FindIndex(regions,x=>x.Key==q.Region);
                if(idx<0)throw new ArgumentException("原星域已不可用");
                title.Text=q.Name;region.SelectedIndex=idx;all.IsChecked=q.All;term.Text=q.Items;exclude.Text=q.Excluded;
                qty.Text=q.Count.ToString();min.Text=q.Min.ToString(System.Globalization.CultureInfo.InvariantCulture);issuer.Text=q.Issuer?.ToString()??"";
                estimate.Text=q.Floor.ToString(System.Globalization.CultureInfo.InvariantCulture);any.IsChecked=q.Any;both.IsChecked=q.Both;
                organization.Text=q.Org?.ToString()??"";side.SelectedIndex=q.Give?1:0;live.IsChecked=q.Live;Display();
            }),title,d.Do("保存同名条件",()=>{
                var q=Criteria();if(q.Name.Length is <1 or >50 || q.Items.Length+q.Excluded.Length>500)throw new ArgumentException("请核对条件名称与关键词长度");
                if(saved.Count>=40 && !saved.Any(x=>x.Name==q.Name))throw new ArgumentException("最多 40 组条件");
                saved.RemoveAll(x=>x.Name==q.Name);saved.Add(q);Profiles();
            }),d.Do("移除所选条件",()=>{if(profile.SelectedItem is SavedQuery q)saved.Remove(q);Profiles();}),"代发军团 ID",organization,
                d.Do("复制覆盖表",()=>d.Copy(Reports.SerializeRows(coverage.Items)))),
            Bar(side,term,"每种至少",qty,exclude,"最低报价",min,"发布者 ID",issuer,live,d.Do("检索",Display,true)),
            Bar(any,both,"最低估值",estimate,d.Go("读取 CCP 均价",async ct=>{
                var data=await c.Api.Read<Price[]>("markets/prices",ct);
                averages=data.Data.Where(x=>x.AveragePrice>0).ToDictionary(x=>x.TypeId,x=>x.AveragePrice!.Value);until=data.Until;Display();
            }),d.Do("同发布方",()=>{
                var key=SellerKey(Chosen());if(key==0)throw new ArgumentException("缺少发布方 ID");
                issuer.Text=key>0?key.ToString():"";organization.Text=key<0?(-key).ToString():"";Display();
            }),d.Do("所选起点星图",()=>{
                var star=Origin(c.Db,Chosen())??throw new ArgumentException("无法确认起点星系");
                if(c.ShowStar==null)throw new ArgumentException("需由宿主打开星图");
                c.ShowStar(star);
            })),
            Small("例 34×100;35×20。按所选方向合计 CCP 均价，含拷贝或缺价则未知。仅检索已核明细，独立发布方仅计近一小时样本。"),status,metrics),1110);
    }

    static void Delivery(Desk d,Context c,Contract contract)
    {
        var db=c.Db;
        int start=db.Stations.GetValueOrDefault(contract.StartLocationId??0),end=db.Stations.GetValueOrDefault(contract.EndLocationId??0);
        var path=db.Route(start,end);
        var safe=db.Route(start,end,true);
        if(safe.Any(i=>db.Systems[i].Security<.45))safe=[];
        var perJump=Field("0",72);var legs=Table();var cargo=Field("",94);var wallet=Field("",140);
        var note=H("等待核对");
        var table=Table();
        string Name(int x)=>db.Systems.GetValueOrDefault(x)?.Name??"未知地点";
        var from=Bar(H(Name(start)+" → "+Name(end)),d.Do("起点星图",()=>{if(start>0)c.ShowStar?.Invoke(start);}),d.Do("终点星图",()=>{if(end>0)c.ShowStar?.Invoke(end);}));
        d.Drawer("运输核验",Stack(Tabs(("路线概览",table),("逐跳记录",legs)),from,Bar("每跳成本",perJump,"货舱 m³",cargo,"钱包",wallet,d.Go("读取钱包",async t=>wallet.Text=(await Reports.Self<decimal>(c,"wallet","esi-wallet.read_character_wallet.v1",t)).ToString(CultureInfo.InvariantCulture)),
            d.Go("比较路线",async t=>{
                var cost=Num(perJump);legs.ItemsSource=table.ItemsSource=null;
                note.Text=$"抵押缺口 {Money(contract.Collateral is {} dep?Math.Max(0,dep-Num(wallet)):null)} · 仓容缺口 {Money(contract.Volume is {} size?Math.Max(0,size-Num(cargo)):null)} m³";
                var kills=(await Wormholes.ReadLosses(c,t)).ToDictionary(k=>k.SystemId);
                var history=c.List<Wormholes.LossHour>("system-loss-samples").Where(x=>x.Expiry>DateTimeOffset.UtcNow.AddHours(-23)).OrderBy(x=>x.Expiry).ToList();
                note.Text+=$" · 近 24 小时保留 {history.Count} 份快照，缺失时段未知";
                legs.Show(new[]{path,safe}.SelectMany((a,i)=>a.Select((id,j)=>new{策略=i==0?"最短":"仅高安",序号=j,星系=Name(id),
                    安全等级=db.Systems[id].Security,上小时舰损=kills.GetValueOrDefault(id)?.ShipKills,
                    有记录快照=history.Count(h=>h.Ships.ContainsKey(id)),已知峰值=history.Select(h=>h.Ships.TryGetValue(id,out var n)?(int?)n:null).Max()})));
                table.Show(new[]{path,safe}.Select((a,i)=>new{策略=i==0?"最短":"仅高安",跳数=a.Length>0?a.Length-1:(int?)null,扣成本后=HaulNet(contract.Reward,a.Length,cost),每立方报酬=contract.Volume>0?contract.Reward/contract.Volume:null,每跳=a.Length>1?contract.Reward/(a.Length-1):null,上小时已知舰损=a.Any(kills.ContainsKey)?a.Where(kills.ContainsKey).Sum(x=>kills[x].ShipKills):(int?)null,样本最大单次舰损=history.Select(s=>a.Any(s.Ships.ContainsKey)?a.Where(s.Ships.ContainsKey).Sum(id=>s.Ships[id]):(int?)null).Max(),完整覆盖快照=a.Length>0?history.Count(s=>a.All(s.Ships.ContainsKey)):0,未列星系=a.Count(x=>!kills.ContainsKey(x)),路径=a.Length>0?string.Join(" → ",a.Select(Name)):"未知或不可达"}));
            })),note,Small("货舱按实际可用空间填写。快照为独立观察，未列出不代表安全。")),860);
    }
}
