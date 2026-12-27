using EveDealer.Core.Networking;

namespace EveDealer.Core.Services;

// Field names follow the ESI schemas. Use only GET even for the planets scope.
public sealed class PilotReads(IEsiClient esi)
{
    public record Contract(long contract_id,string type,string status,string? title,long issuer_id,long issuer_corporation_id,
        bool for_corporation,long acceptor_id,long assignee_id,decimal? price,decimal? reward,decimal? collateral,decimal? buyout,
        DateTimeOffset date_issued,DateTimeOffset date_expired,long start_location_id,long end_location_id,
        DateTimeOffset? date_accepted=null,int? days_to_complete=null)
    {
        public string Stage=>status switch
        {
            "outstanding"=>"未决", "in_progress"=>"正在进行",
            "finished" or "finished_issuer" or "finished_contractor" or "cancelled" or "rejected" or "failed" or "deleted" or "reversed"=>"已结束",
            _=>"未知"
        };

        // ESI keeps overdue deliveries in progress. The listing deadline only applies before acceptance.
        public DateTimeOffset? DeliveryDeadline=>type=="courier" && date_accepted is {} start && start!=default &&
            days_to_complete is >0 && days_to_complete.Value<=(DateTimeOffset.MaxValue-start).Days
            ? start.ToUniversalTime().AddDays(days_to_complete.Value) : null;

        public string Overdue(DateTimeOffset now)=>status switch
        {
            "outstanding" when date_expired!=default && date_expired<=now=>"已过期",
            "in_progress" when DeliveryDeadline<=now=>"交付逾期",
            _=>""
        };

        public string Reminder(DateTimeOffset now,bool issuer,bool contractor)=>status switch
        {
            "finished_issuer" when contractor=>"承接方待结算",
            "finished_contractor" when issuer=>"发布方待结算",
            _=>Overdue(now)
        };
    }
    public record Item(long record_id,int type_id,long quantity,bool is_included,bool is_singleton,int? raw_quantity);
    public record Bid(long bid_id,long bidder_id,decimal amount,DateTimeOffset date_bid);
    public record Standing(long from_id,string from_type,decimal standing);
    public record Division(int division,string name);
    public record Divisions(Division[]? hangar,Division[]? wallet)
    {
        public string WalletName(int i)=>wallet?.FirstOrDefault(d=>d.division==i)?.name?.Trim() is {Length:>0} n?n:i==1?"主账户":$"钱包 {i}";
        public string HangarName(int i)=>hangar?.FirstOrDefault(d=>d.division==i)?.name?.Trim() is {Length:>0} n?n:$"机库 {i}";
    }
    public record Order(long order_id,long location_id,int type_id,bool is_buy_order,decimal price,long volume_remain,long min_volume);
    public record Level(int Type,bool Buy,decimal Price,long Quantity,long Cumulative,int Orders);
    public record Colony(long owner_id,long planet_id,string planet_type,long solar_system_id,int num_pins,int upgrade_level,DateTimeOffset last_update);
    public record Extractor(int? product_type_id,int? cycle_time,int? qty_per_cycle);
    public record Factory(int? schematic_id);
    public record Pin(long pin_id,int type_id,int? schematic_id,double latitude,double longitude,DateTimeOffset? expiry_time,Stock[]? contents,
        Extractor? extractor_details,Factory? factory_details,DateTimeOffset? install_time,DateTimeOffset? last_cycle_start)
    {
        public int? Recipe=>schematic_id??factory_details?.schematic_id;
    }
    public record Stock(int type_id,long amount);
    public record Link(long source_pin_id,long destination_pin_id,int link_level);
    public record Route(long route_id,long source_pin_id,long destination_pin_id,int content_type_id,long quantity,long[]? waypoints);
    public record Layout(Pin[] pins,Link[] links,Route[] routes);

    public enum Resource { PersonalContracts,CorpContracts,Divisions,Standings,Colony,Market }
    public static string Required(Resource source)=>source switch{
        Resource.PersonalContracts=>"esi-contracts.read_character_contracts.v1",
        Resource.CorpContracts=>"esi-contracts.read_corporation_contracts.v1",
        Resource.Divisions=>"esi-corporations.read_divisions.v1",
        Resource.Standings=>"esi-characters.read_standings.v1",
        Resource.Colony=>"esi-planets.manage_planets.v1",
        Resource.Market=>"esi-markets.structure_markets.v1",
        _=>throw new ArgumentOutOfRangeException(nameof(source))};
    public static decimal JitaRate(IEnumerable<Standing> rows,int level)
    {
        if(level is <0 or >5)throw new ArgumentOutOfRangeException(nameof(level));
        var faction=rows.SingleOrDefault(x=>x.from_type=="faction" && x.from_id==500001)?.standing??0;
        var corp=rows.SingleOrDefault(x=>x.from_type=="npc_corp" && x.from_id==1000035)?.standing??0;
        if(Math.Abs(faction)>10 || Math.Abs(corp)>10)throw new InvalidDataException("声望范围异常");
        return 3m-.3m*level-.03m*faction-.02m*corp;
    }

    async Task<T> Read<T>(string path,string token,CancellationToken ct)=>
        EsiClient.Deserialize<T>((await esi.GetAsync(path,bearerToken:token,ct:ct)).Body);

    async Task<List<T>> Pages<T>(string path,string token,Func<T,long> key,CancellationToken ct)
    {
        var rows=await CharacterSyncService.ReadPagesAsync<T>(esi,path,token,ct,requirePages:true);
        var seen=new HashSet<long>();
        if(rows.Any(x=>key(x)<=0 || !seen.Add(key(x))))throw new InvalidDataException("分页重复或编号缺失，请稍后重试");
        return rows;
    }

    record Entity(long id,string name);
    public async Task<Dictionary<long,string>> ResolveNames(Storage.CharacterStore store,IEnumerable<long> ids,CancellationToken ct,string? structureToken=null)
    {
        var wanted=ids.Where(i=>i>0).Distinct().ToArray();
        var names=store.GetUniverseNames(wanted);
        // Keep private structure IDs out of public lookups. Resolve one category at a time so a stale ID cannot hide other categories.
        foreach(var group in wanted.Where(i=>i<=int.MaxValue && !names.ContainsKey(i)).GroupBy(i=>i switch{
            <1000000=>0,<3000000=>1,<4000000=>2,<60000000=>3,<64000000=>4,_=>5}))
        foreach(var batch in group.Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result=await esi.PostAsync("/universe/names/",batch,maxRetries:0,ct:ct);
                foreach(var e in EsiClient.Deserialize<Entity[]>(result.Body))
                    if(!string.IsNullOrWhiteSpace(e.name))names[e.id]=e.name;
            }
            catch(EsiHttpException ex) when(ex.StatusCode==System.Net.HttpStatusCode.NotFound){continue;}
            catch(Exception ex) when(!ct.IsCancellationRequested && ex is EsiHttpException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidDataException){return names;}
        }
        if(structureToken!=null)
        {
            var structures=new List<(long,string,string)>();
            await CharacterSyncService.ResolveStructuresAsync(esi,store,wanted.Where(i=>!names.ContainsKey(i)),structureToken,structures,ct);
            foreach(var (key,name,_) in structures)names[key]=name;
        }
        return names;
    }

    static string ContractsPath(long pilot,long? corp)=>corp.HasValue?$"/corporations/{corp}/contracts/":$"/characters/{pilot}/contracts/";
    public Task<List<Contract>> Contracts(long pilot,long? corp,string token,CancellationToken ct)=>
        Pages<Contract>(ContractsPath(pilot,corp),token,x=>x.contract_id,ct);
    public Task<Item[]> Items(long pilot,long? corp,long contract,string token,CancellationToken ct)=>
        Read<Item[]>(ContractsPath(pilot,corp)+$"{contract}/items/",token,ct);
    public async Task<IReadOnlyList<Bid>> Bids(long pilot,long? corp,long contract,string token,CancellationToken ct)
    {
        var path=ContractsPath(pilot,corp)+$"{contract}/bids/";
        return corp.HasValue?await Pages<Bid>(path,token,x=>x.bid_id,ct):await Read<Bid[]>(path,token,ct);
    }
    public async Task<Divisions> Departments(long corp,string token,CancellationToken ct)
    {
        var result=await Read<Divisions>($"/corporations/{corp}/divisions/",token,ct);
        foreach(var list in new[]{result.hangar,result.wallet})
            if(list!=null && (list.Any(d=>d.division is <1 or >7) || list.DistinctBy(d=>d.division).Count()!=list.Length))
                throw new InvalidDataException("军团部门编号无效或重复");
        return result;
    }
    public Task<Standing[]> Standings(long pilot,string token,CancellationToken ct)=>Read<Standing[]>($"/characters/{pilot}/standings/",token,ct);
    public async Task<Colony[]> Colonies(long pilot,string token,CancellationToken ct)
    {
        var rows=await Read<Colony[]>($"/characters/{pilot}/planets/",token,ct);
        if(rows.Any(p=>p.owner_id!=pilot || p.planet_id<=0))throw new InvalidDataException("殖民地归属不符");
        return rows;
    }
    public Task<Layout> Planet(long pilot,long planet,string token,CancellationToken ct)=>Read<Layout>($"/characters/{pilot}/planets/{planet}/",token,ct);

    public async Task<List<Models.RegionalOrder>> StructureOrders(long structure,string token,CancellationToken ct)
    {
        var rows=await Pages<Models.RegionalOrder>($"/markets/structures/{structure}/",token,x=>x.order_id,ct);
        if(rows.Any(r=>r.location_id!=structure || r.type_id<=0 || r.price<=0 || r.volume_remain<=0 || r.min_volume<0 ||
            r.issued==default || r.duration<=0 || r.duration>3650))
            throw new InvalidDataException("建筑市场订单字段无效，保留上次快照。");
        return rows;
    }

    public async Task<List<Level>> Depth(long structure,string token,CancellationToken ct)
    {
        if(structure<=0)throw new ArgumentOutOfRangeException(nameof(structure));
        var rows=await Pages<Order>($"/markets/structures/{structure}/",token,x=>x.order_id,ct);
        if(rows.Any(r=>r.location_id!=structure || r.type_id<=0 || r.price<=0 || r.volume_remain<0))
            throw new InvalidDataException("市场订单位置、价格或数量异常");
        var result=new List<Level>();
        foreach(var book in rows.Where(r=>r.volume_remain>0 && r.type_id!=29668).GroupBy(r=>(r.type_id,r.is_buy_order)))
        {
            long sum=0;
            foreach(var group in book.GroupBy(r=>r.price).OrderBy(g=>book.Key.is_buy_order?-g.Key:g.Key))
            {
                long qty=group.Sum(r=>r.volume_remain);
                sum=checked(sum+qty);
                result.Add(new(book.Key.type_id,book.Key.is_buy_order,group.Key,qty,sum,group.Count()));
            }
        }
        return result;
    }
}
