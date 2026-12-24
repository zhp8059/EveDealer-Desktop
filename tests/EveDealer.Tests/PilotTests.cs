using EveDealer.Core.Networking;
using EveDealer.Core.Storage;
using EveDealer.Core.Services;
using EveDealer.Core.Models;
using Xunit;

namespace EveDealer.Tests;

public sealed class PilotTests
{
    sealed class Sample:IEsiClient
    {
        public HttpClient RawHttpClient=>throw new NotSupportedException();
        public int? Pages=1;
        public string Json="[]",Path="",Next="[]";
        public Task<EsiResponse> GetAsync(string path,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        {
            Assert.Equal(Path,path);
            Assert.Equal("sample",bearerToken);
            int page=int.Parse(query?.GetValueOrDefault("page")??"1");
            return Task.FromResult(new EsiResponse(System.Net.HttpStatusCode.OK,page==1?Json:Next,Pages,null,null,null,null));
        }
        public Task<EsiResponse> PostAsync(string path,object payload,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        {
            Assert.Null(bearerToken);
            Assert.Equal("/universe/names/",path);
            Assert.Equal(123456789,Assert.Single(Assert.IsType<long[]>(payload)));
            return Task.FromResult(new EsiResponse(System.Net.HttpStatusCode.OK,"""[{"id":123456789,"name":"发布人"}]""",null,null,null,null,null));
        }
        public void Dispose(){}
    }

    [Fact]
    public async Task ResolvePublicPartiesAndPrivateStructuresSeparately()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"names.db"));
            var store=new CharacterStore(db);
            using var e=new Sample{Path="/universe/structures/1000000000001/",Json="""{"name":"军团中心","solar_system_id":30000001}"""};
            var api=new PilotReads(e);
            long[] ids=[0,123456789,1000000000001];
            Assert.Equal("发布人",Assert.Single(await api.ResolveNames(store,ids,default)).Value);
            var names=await api.ResolveNames(store,ids,default,"sample");
            Assert.Contains("军团中心",names[1000000000001]);
            Assert.Empty(store.GetUniverseNames(ids));
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public async Task ContractsRespectOwnershipAndRejectIncompleteLists()
    {
        using var e=new Sample{Path="/characters/1/contracts/",Pages=2,Json="""[{"contract_id":10,"issuer_id":1}]""",
            Next="""[{"contract_id":11,"assignee_id":1}]"""};
        var api=new PilotReads(e);
        Assert.Equal(2,(await api.Contracts(1,null,"sample",default)).Count);
        e.Next=e.Json;
        await Assert.ThrowsAsync<InvalidDataException>(()=>api.Contracts(1,null,"sample",default));
        e.Pages=null;
        await Assert.ThrowsAsync<InvalidDataException>(()=>api.Contracts(1,null,"sample",default));
        e.Pages=1;e.Path="/corporations/2/contracts/";
        Assert.Equal(10,Assert.Single(await api.Contracts(1,2,"sample",default)).contract_id);
        e.Path="/corporations/2/contracts/10/bids/";
        e.Json="""[{"bid_id":42,"amount":1234.56}]""";
        Assert.Equal(1234.56m,Assert.Single(await api.Bids(1,2,10,"sample",default)).amount);
        e.Pages=2;
        e.Next="""[{"bid_id":43,"bidder_id":1,"amount":1500}]""";
        Assert.Equal(1,(await api.Bids(1,2,10,"sample",default))[1].bidder_id);
        e.Path="/characters/1/contracts/10/bids/";
        e.Pages=null;
        Assert.Equal(42,Assert.Single(await api.Bids(1,null,10,"sample",default)).bid_id);
        e.Path="/characters/1/contracts/10/items/";
        e.Json="""[{"record_id":5,"type_id":34,"quantity":5000000000,"is_included":true}]""";
        Assert.Equal(5000000000,Assert.Single(await api.Items(1,null,10,"sample",default)).quantity);
        e.Path="/corporations/2/contracts/10/items/";
        Assert.Equal(34,Assert.Single(await api.Items(1,2,10,"sample",default)).type_id);
        e.Path="/corporations/2/divisions/";
        e.Json="""{"hangar":[{"division":1,"name":"生产"}],"wallet":[{"division":1,"name":"采购"}]}""";
        var div=await api.Departments(2,"sample",default);
        Assert.Equal("生产",div.HangarName(1));Assert.Equal("采购",div.WalletName(1));
        Assert.Equal("主账户",new PilotReads.Divisions(null,[new(1," ")]).WalletName(1));
    }

    [Fact]
    public async Task BuildingDepthUsesBestFirstOnEachSide()
    {
        using var e=new Sample{Path="/markets/structures/42/",Json="""
            [{"order_id":1,"type_id":34,"price":7,"volume_remain":2,"location_id":42,"is_buy_order":true},
             {"order_id":2,"type_id":34,"price":8,"volume_remain":3,"location_id":42,"is_buy_order":true},
             {"order_id":3,"type_id":34,"price":9,"volume_remain":1,"location_id":42},
             {"order_id":4,"type_id":34,"price":9,"volume_remain":5,"location_id":42}]
            """};
        var api=new PilotReads(e);
        var levels=await api.Depth(42,"sample",default);
        Assert.Equal([3L,5L],levels.Where(l=>l.Buy).Select(l=>l.Cumulative));
        Assert.Equal((6L,2),levels.Where(l=>!l.Buy).Select(l=>(l.Quantity,l.Orders)).Single());
        e.Path="/markets/structures/43/";
        await Assert.ThrowsAsync<InvalidDataException>(()=>api.Depth(43,"sample",default));
    }

    [Fact]
    public async Task ColoniesArePrivateAndBrokerRateUsesRawStandings()
    {
        using var e=new Sample{Path="/characters/1/planets/",Json="""[{"owner_id":2,"planet_id":5}]"""};
        var api=new PilotReads(e);
        await Assert.ThrowsAsync<InvalidDataException>(()=>api.Colonies(1,"sample",default));
        e.Path="/characters/1/planets/5/";
        e.Json="""{"pins":[{"pin_id":12,"contents":[{"amount":20,"type_id":34}]}],"links":[{"source_pin_id":12,"destination_pin_id":13}],"routes":[{"quantity":20}]}""";
        var layout=await api.Planet(1,5,"sample",default);
        Assert.Equal(20,layout.pins[0].contents![0].amount);
        Assert.Equal(13,layout.links[0].destination_pin_id);
        Assert.Equal(20,layout.routes[0].quantity);
        e.Json="""{"pins":[{"pin_id":12,"extractor_details":{"product_type_id":34,"qty_per_cycle":31,"cycle_time":900}},{"pin_id":13,"factory_details":{"schematic_id":121}}],"links":[],"routes":[]}""";
        var pins=(await api.Planet(1,5,"sample",default)).pins;
        Assert.Equal(31,pins[0].extractor_details!.qty_per_cycle);
        Assert.Equal(121,pins[1].Recipe);
        e.Path="/characters/1/standings/";
        e.Json="""[{"from_type":"agent","from_id":4,"standing":10},{"from_type":"faction","from_id":500001,"standing":5},{"from_type":"npc_corp","from_id":1000035,"standing":8}]""";
        Assert.Equal(1.19m,PilotReads.JitaRate(await api.Standings(1,"sample",default),5));
    }

    [Fact]
    public void IndustrialJobsMergeHistoricalAndChangedRecords()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"job.db"));
            var store=new CharacterStore(db);
            var job=new IndustryJobRow(1,"character",1,1,2,3,4,5,6,7,1,123,"active",10,"start","end");
            store.ReplaceIndustryJobs(1,"character",[job,job with{JobId=2}],merge:true);
            store.ReplaceIndustryJobs(1,"character",[job with{Status="delivered"},job with{JobId=3}],merge:true);
            store.ReplaceIndustryJobs(1,"character",[],merge:true);
            Assert.Equal(3,store.GetIndustryJobs(1,"character").Count);
            Assert.Equal("delivered",store.GetIndustryJobs().Single(x=>x.JobId==1).Status);
            Assert.Throws<InvalidDataException>(()=>store.ReplaceIndustryJobs(2,"corporation",[job],merge:true));
        }
        finally{dir.Delete(true);}
    }
}
