using System.Net;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using static EveDealer.Core.Services.PilotLedger;
using Xunit;

namespace EveDealer.Tests;

public sealed class PilotLedgerTests
{
    [Theory]
    [InlineData("researching_time_productivity","工业","时间效率研究")]
    [InlineData("researching_material_productivity","工业","材料效率研究")]
    [InlineData("player_trading","市场","玩家交易")]
    [InlineData("bounty_prizes","刷怪","赏金")]
    [InlineData("ess_escrow_transfer","刷怪","ESS 托管转账")]
    [InlineData("contract_deposit_refund","合同","保证金退款")]
    [InlineData("future_reference","其他","future_reference")]
    public void WalletReferenceNamesRetainUnknownCodes(string code,string category,string kind)
    {
        Assert.Equal((category,kind),Describe(code));
    }

    sealed class Fake(Func<string,Dictionary<string,string>?,string?,EsiResponse> serve) : IEsiClient
    {
        public HttpClient RawHttpClient=>throw new NotSupportedException();
        public Task<EsiResponse> GetAsync(string path, Dictionary<string,string>? query=null, string? bearerToken=null,
            int maxRetries=2, CancellationToken ct=default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(serve(path,query,bearerToken));
        }
        public Task<EsiResponse> PostAsync(string path,object payload,Dictionary<string,string>? query=null,string? bearerToken=null,
            int maxRetries=2,CancellationToken ct=default)=>throw new NotSupportedException();
        public void Dispose(){}
    }

    static EsiResponse Ok(string json,int? pages=1)=>new(HttpStatusCode.OK,json,pages,null,null,null,null);
    [Fact]
    public async Task PublicContractItemsCommitCompletePagesOnly()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var store=new ExtendedStore(db);
            store.ReplacePublicContracts(10,[new(1,10,"item_exchange","BPC",1,1,20,0,0,1,"","","[]")]);
            var fail=false;
            using var esi=new Fake((path,q,token)=>
            {
                Assert.Equal("/contracts/public/items/1/",path);
                Assert.Null(token);
                if(q!["page"]=="1")return Ok("""[{"type_id":10,"quantity":1,"is_included":true}]""",2);
                if(fail)throw new TimeoutException();
                return Ok("""[{"type_id":35,"quantity":4,"is_included":false}]""",2);
            });
            var service=new ExtendedServices(esi,null!,store,new CharacterStore(db));
            var both=await service.FetchContractItemsAsync(1);
            Assert.Contains("is_included\":false",both);
            fail=true;
            await Assert.ThrowsAsync<TimeoutException>(()=>service.FetchContractItemsAsync(1));
            Assert.Equal(both,Assert.Single(store.ListPublicContracts(10)).ItemsJson);
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public async Task PublicContractRefreshPreservesDetailsAndCountsDistinctOffers()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var store=new ExtendedStore(db);
            const string items="""[{"type_id":34,"quantity":2,"is_included":true}]""";
            var response=Ok("""[{"contract_id":1},{"contract_id":2}]""");
            using var esi=new Fake((_,_,token)=>{Assert.Null(token);return response;});
            var service=new ExtendedServices(esi,null!,store,new CharacterStore(db));
            await service.SyncPublicContractsAsync(10);
            response=Ok(items);
            await service.FetchContractItemsAsync(1);
            response=Ok("""[{"contract_id":1,"title":"updated"}]""",2);
            var count=await service.SyncPublicContractsAsync(10);
            var row=Assert.Single(store.ListPublicContracts(10));
            Assert.Equal(items,row.ItemsJson);
            Assert.Equal("updated",row.Title);
            Assert.Equal(1,count);
            response=Ok("""[{"contract_id":0}]""");
            await Assert.ThrowsAsync<InvalidDataException>(()=>service.SyncPublicContractsAsync(10));
            response=Ok("""[{"type_id":34}]""");
            await Assert.ThrowsAsync<InvalidDataException>(()=>service.FetchContractItemsAsync(1));
            Assert.Equal(items,Assert.Single(store.ListPublicContracts(10)).ItemsJson);
            response=Ok("""[{"offer_id":5,"type_id":34,"quantity":1},{"offer_id":5,"type_id":34,"quantity":1}]""");
            Assert.Equal(1,await service.SyncLpOffersAsync(11));
            Assert.Single(store.ListLpOffers(11));
        }
        finally{dir.Delete(true);}
    }

    const string Entry="""[{"id":50,"date":"2026-12-10T17:22:45Z","ref_type":"bounty_prizes","amount":12.5,"reason":"100:2,105:7","tax":1.25}]""";
    const string Buy="""[{"transaction_id":9,"date":"2026-12-10T17:22:45Z","type_id":34,"location_id":700,"unit_price":3.25,"quantity":5,"client_id":800,"is_buy":true,"is_personal":true}]""";
    const string MiningJson="""[{"date":"2026-12-10","solar_system_id":123,"type_id":5,"quantity":33}]""";

    [Fact]
    public async Task UsesOnlyRequestedScopesAndKeepsSuccessfulRowsOnPartialFailure()
    {
        var api=new PilotLedger(new Fake((path,q,t)=>
        {
            Assert.Equal("one",t);
            return path switch
            {
                "/characters/1/wallet/"=>Ok("0"),
                "/characters/1/wallet/journal/"=>Ok(Entry),
                _=>throw new InvalidDataException("unavailable")
            };
        }));
        var calls=0;
        var results=await api.Read([new(1,"A",WalletScope),new(2,"B",MiningScope)],Report.Wallet,(id,ct)=>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult("one");
        },default);
        Assert.Equal(1,calls);
        Assert.Equal(0m,results[0].Current);
        Assert.Null(results[1].Current);
        Assert.Single(results[1].Missing);
        Assert.Equal("交易",Assert.Single(results[0].Missing));
        var row=Assert.Single(results[0].Entries);
        Assert.Equal(9,row.Kills());
        Assert.Equal(12.5m,row.amount);
        Assert.Null(row.balance);
        Assert.Null((row with { reason="100:2,..." }).Kills());
        Assert.Null((row with { ref_type="market_transaction" }).Kills());
    }

    [Fact]
    public async Task ReconcilesEachPersonalWalletAcrossUtcMidnightWithoutCountingOpeningTwice()
    {
        var api=new PilotLedger(new Fake((path,q,token)=>Ok(q!["page"]=="2"
            ? """[{"id":1,"date":"2026-12-10T23:59:58Z","ref_type":"player_donation","amount":75,"balance":100}]"""
            : """[{"id":3,"date":"2026-12-11T08:00:01+08:00","ref_type":"transaction_tax","amount":-2.25,"balance":110.25},{"id":2,"date":"2026-12-11T00:00:00Z","ref_type":"bounty_prizes","amount":12.50,"balance":112.50}]""",2)));
        var a=new Source(1,"A",WalletScope);
        var b=new Source(2,"B",WalletScope);
        Task<Reading[]> Read(params Source[] sources)=>api.Read(sources,Report.Bills,(id,ct)=>Task.FromResult("fixture"),default);
        var both=await Read(a,b);
        var single=Assert.Single(await Read(a));
        Assert.Equal(3,single.Entries.Count);
        var expected=new Statement(new(2026,12,10,23,59,58,DateTimeKind.Utc),new(2026,12,11,0,0,1,DateTimeKind.Utc),100,10.25m,110.25m,true);
        Assert.Equal(expected,Reconcile(single));
        Assert.All(both,r=>Assert.Equal(expected,Reconcile(r)));
        Assert.Equal(20.50m,both.Sum(r=>Reconcile(r)!.Net));
        single.Entries[1]=single.Entries[1] with {balance=113};
        Assert.False(Reconcile(single)!.Matches);
        single.Entries[1]=single.Entries[1] with {amount=null};
        Assert.Null(Reconcile(single));
    }

    [Fact]
    public async Task DuplicateJournalAndDeniedBalanceNeverBecomeZero()
    {
        var api=new PilotLedger(new Fake((path,q,t)=>path.EndsWith("journal/")?Ok(Entry,2):
            path.EndsWith("wallet/")?throw new EsiHttpException(HttpStatusCode.Forbidden,"fixture"):Ok("[]")));
        var result=Assert.Single(await api.Read([new(1,"A",WalletScope)],Report.Wallet,(_,_)=>Task.FromResult("fixture"),default));
        Assert.Null(result.Current);
        Assert.Empty(result.Entries);
        Assert.Contains("余额未授权",result.Missing);
        Assert.Contains("流水",result.Missing);
        Assert.Null(Reconcile(result));
        await Assert.ThrowsAsync<InvalidDataException>(()=>CharacterSyncService.ReadBlueprintsAsync(
            new Fake((path,q,t)=>Ok("""[{"item_id":5,"type_id":34,"location_id":99,"quantity":-1}]""",2)),1,false,"fixture",default));
    }

    [Fact]
    public async Task PagesMiningAndRejectsMissingOrDuplicatePages()
    {
        var api=new PilotLedger(new Fake((path,q,t)=>Ok(q!["page"]=="1"?MiningJson:MiningJson.Replace("123","124"),2)));
        var rows=await api.Mining(23,"one",default);
        Assert.Equal(new[]{123,124},rows.Select(x=>x.solar_system_id));
        var bad=new PilotLedger(new Fake((path,q,t)=>path.EndsWith("journal/")?Ok(Entry,null):Ok(MiningJson,2)));
        await Assert.ThrowsAsync<InvalidDataException>(()=>bad.Entries(1,"one",default));
        await Assert.ThrowsAsync<InvalidDataException>(()=>bad.Mining(1,"one",default));
    }

    [Fact]
    public async Task FollowsStrictlyDecreasingCursorAndExcludesCorporateOrders()
    {
        var api=new PilotLedger(new Fake((path,q,t)=>Ok(q?["from_id"] switch
        {
            null=>Buy,
            "9"=>Buy.Replace(":9,",":8,").Replace("true}]","false}]"),
            "8"=>"[]",
            _=>throw new InvalidOperationException()
        })));
        var t=Assert.Single(await api.Transactions(1,"one",default));
        Assert.Equal(9,t.transaction_id);
        Assert.True(t.is_buy);
        var repeated=new PilotLedger(new Fake((path,q,token)=>Ok(Buy)));
        await Assert.ThrowsAsync<InvalidDataException>(()=>repeated.Transactions(1,"one",default));
    }

    [Fact]
    public async Task RestrictsReportReadsToTwoPilotsAndUsesTheirOwnTokens()
    {
        var active=0;
        var maximum=0;
        var sync=new object();
        var api=new PilotLedger(new Fake((path,q,t)=>
        {
            Assert.Equal("/characters/"+t+"/mining/",path);
            return Ok(MiningJson);
        }));
        var result=await api.Read(Enumerable.Range(1,10).Select(i=>new Source(i,$"P{i}",MiningScope)).ToList(),
            Report.Mining,async (id,ct)=>
            {
                lock(sync)maximum=Math.Max(maximum,++active);
                await Task.Delay(8,ct);
                lock(sync)active--;
                return id.ToString();
            },default);
        Assert.InRange(maximum,1,2);
        Assert.All(result,x=>Assert.Single(x.Ore));
        using var source=new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>api.Read([new(1,"test",WalletScope)],Report.Bills,(id,ct)=>
        {
            source.Cancel();
            return Task.FromResult("one");
        },source.Token));
    }

    [Fact]
    public void CatalogueDistinguishesIceAndMoonOreAndFallsBackOnlyToPositiveAdjustedPrices()
    {
        var dir=Directory.CreateTempSubdirectory("ledger-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"synthetic.db"));
            using(var conn=db.OpenConnection())
            using(var cmd=conn.CreateCommand())
            {
                cmd.CommandText="""
                    INSERT INTO sde_groups VALUES(465,25,'冰','Ice'),(1920,25,'月','Moon'),(462,25,'矿','Ore');
                    INSERT INTO sde_types(type_id,group_id,name_zh,name_en,volume,packaged_volume,published)
                    VALUES(1,465,'冰料','A',20,1,1),(2,1920,'','B',10,1,1),(3,462,'','',0,1,1);
                    INSERT INTO market_prices VALUES(1,1,2.25,0),(2,10,0,0),(3,0,NULL,0);
                    """;
                cmd.ExecuteNonQuery();
            }
            var map=Catalogue(db,[1,2,3,2,999]);
            Assert.Equal(3,map.Count);
            Assert.Equal(new Item("冰料","冰矿",20m,2.25m),map[1]);
            Assert.Equal(new Item("B","卫星矿",10m,10m),map[2]);
            Assert.Equal(new Item("#3","矿石",null,null),map[3]);
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void OreValuationIncludesUnrefinedRemainderAndPreservesUnknowns()
    {
        var ore=new Ore(new DateOnly(2026,12,10),123,5,233);
        var rates=new RefiningRates(75,40);
        var recipe=new IndustryStore.RefiningRecipe(true,100,[(34,7)]);
        var items=new Dictionary<int,Item>{{5,new("A","矿石",.1m,2)},{34,new("B","其他",.01m,10)}};
        Assert.Equal(466m,Value(ore,items));
        Assert.Equal(166m,Value(ore,items,recipe,rates));
        Assert.Null(Value(ore,items,null,rates));
        items.Remove(5);
        Assert.Null(Value(ore,items,recipe,rates));
        Assert.Equal(100m,Value(ore with{quantity=200},items,recipe,rates));
        items.Clear();
        Assert.Null(Value(ore,items));
    }
}
