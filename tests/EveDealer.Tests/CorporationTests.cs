using EveDealer.Core.Auth;
using EveDealer.Core.Models;
using EveDealer.Core.Configuration;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;

namespace EveDealer.Tests;

public sealed class CorporationTests
{
    [Fact]
    public async Task MaintenanceSuppressesGetAndPostOnlyForExplicitDowntime()
    {
        using var esi=new EsiClient("test-agent/1.0");
        esi.CheckMaintenance(System.Net.HttpStatusCode.ServiceUnavailable,"busy");
        esi.CheckMaintenance(System.Net.HttpStatusCode.OK,"maintenance mode");
        var error=Assert.Throws<EsiHttpException>(()=>esi.CheckMaintenance(System.Net.HttpStatusCode.ServiceUnavailable,
            """{"error":"ESI is currently in maintenance mode. Please try again later."}"""));
        Assert.Contains("维护",error.Message);
        Assert.Equal(error.Message,(await Assert.ThrowsAsync<EsiHttpException>(()=>esi.GetAsync("/status/"))).Message);
        Assert.Equal(error.Message,(await Assert.ThrowsAsync<EsiHttpException>(()=>esi.PostAsync("/universe/names/",new[]{1}))).Message);
    }

    static readonly string WithWallet = string.Join(' ',AppConfig.CharacterScopes) + " esi-wallet.read_character_wallet.v1";

    [Fact]
    public void IdenticalAssetsKeepRawRowsButRefreshStatusAndChangedRowsReplaceAtomically()
    {
        var dir=Directory.CreateTempSubdirectory("asset-refresh-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            EveDealer.Core.Models.AssetRow item=new(7,"character",1,34,55,"station","Hangar",3,false,false);
            var legacy=item with{ItemId=2,TypeId=29668,LocationType="item",LocationFlag="Cargo"};
            store.ReplaceAssets(7,"character",[item,legacy]);
            store.MarkAssetFailure(7);
            using var conn=db.OpenConnection();
            using var cmd=conn.CreateCommand();
            cmd.CommandText="""
                UPDATE snapshot_times SET stamp=0 WHERE pilot=7 AND module='assets';
                CREATE TRIGGER no_delete BEFORE DELETE ON assets BEGIN SELECT RAISE(ABORT,'unexpected rewrite'); END;
                """;
            cmd.ExecuteNonQuery();
            store.ReplaceAssets(7,"character",[legacy,item]);
            var stamps=store.SnapshotTimes();
            Assert.True(stamps[(7,"assets")]>0);
            Assert.False(stamps.ContainsKey((7,"assets.failed")));
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(()=>store.ReplaceAssets(7,"character",[item,legacy with{Quantity=1}]));
            Assert.Equal(item,Assert.Single(store.GetAssets(7)));
            cmd.CommandText="DROP TRIGGER no_delete";
            cmd.ExecuteNonQuery();
            foreach(var changed in new[]{item with{LocationFlag="Cargo"},item with{LocationType="item"},
                item with{LocationId=56},item with{IsSingleton=true},item with{IsBlueprintCopy=true},
                item with{Quantity=4},item with{TypeId=35},item with{ItemId=3}})
            {
                store.ReplaceAssets(7,"character",[changed,legacy]);
                Assert.Equal(changed,Assert.Single(store.GetAssets(7)));
                store.ReplaceAssets(7,"character",[item,legacy]);
            }
            store.ReplaceAssets(7,"character",[]);
            Assert.Empty(store.GetAssets(7));
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public void BestQuotesIgnoreEmptyOrdersAndKeepMissingSidesUnknown()
    {
        var dir=Directory.CreateTempSubdirectory("eve-quotes-");
        try
        {
            var file=Path.Combine(dir.FullName,"dealer.db");
            using var db=new DealerDb(file);
            using var c=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False");
            c.Open();
            using var cmd=c.CreateCommand();
            cmd.CommandText="""
                INSERT INTO hub_orders VALUES
                (1,1,34,0,17,5,1),(1,2,34,0,11,1,1),(1,3,34,0,1,0,1),
                (1,4,34,1,9,5,1),(1,5,34,1,5,3,1),(1,6,34,1,12,0,1),
                (2,7,34,1,25,5,1);
                """;
            cmd.ExecuteNonQuery();
            var (sell,buy)=db.BestQuotes(1,34);
            Assert.Equal(11,sell);
            Assert.Equal(9,buy);
            Assert.Null(db.BestQuotes(2,34).Sell);
            Assert.Null(db.BestQuotes(1,35).Buy);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Blueprint_locations_keep_nested_boxes_cycles_and_owner_scope_without_loose_assets()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var db = new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store = new CharacterStore(db);
            store.ReplaceAssets(1,"character",[
                new(1,"character",10,42,60003760,"station","Hangar",1,true,false),
                new(1,"character",20,42,10,"item","Cargo",1,true,false),
                new(1,"character",30,42,30,"item","Cargo",1,true,false),
                new(1,"character",40,34,60003760,"station","Hangar",50,false,false)]);
            store.ReplaceBlueprints(1,"character",[new(1,"character",80,691,20,"Cargo",-2,20,10,3)]);
            var boxes = store.GetAssets(containersOnly:true);
            Assert.Equal([10L,20L,30L],boxes.Select(a=>a.ItemId).Order());
            var full = store.AssetPaths(store.GetAssets(),[20]);
            var fast = store.AssetPaths(boxes,boxes.Select(a=>a.ItemId));
            foreach (var id in new long[]{20,30,60003760})
                Assert.Equal(full("character",1,id,"Cargo"),fast("character",1,id,"Cargo"));
            Assert.DoesNotContain("#10",fast("corporation",1,20,"Cargo").Details);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void LocationsUseOwnerAndPreserveCustomNamesWithoutRepeatingSystem()
    {
        var dir=Directory.CreateTempSubdirectory("eve-locations-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            store.UpsertUniverseNames([(110L,"4-HWWF / 4-HWWF - Central Station","structure"),
                (111L,"9OO-LH / My 9OO-LH - Refinery","structure"),(100L,"蓝图箱","container")]);
            EveDealer.Core.Models.AssetRow[] items=[new(1,"character",100,42,110,"item","Hangar",1,true,false),
                new(2,"corporation",100,42,111,"item","CorpSAG2",1,true,false),
                new(1,"character",200,42,100,"item","Unlocked",1,true,false),
                new(1,"character",300,42,300,"item","Hangar",1,true,false)];
            var path=store.AssetPaths(items,[200],new Dictionary<int,string>{{42,"集装箱"}});
            Assert.Equal("4-HWWF / Central Station / 物品机库 / 蓝图箱 / 未锁定 / 集装箱 #200 / 自动装配",path("character",1,200,"AutoFit").Display);
            Assert.Equal("9OO-LH / My 9OO-LH - Refinery / 军团机库 2 / 蓝图箱 / 已锁定",path("corporation",2,100,"Locked").Display);
            Assert.Equal("容器链循环 #300",path("character",1,300,"Cargo").Display);
            Assert.Contains("#404",path("character",1,404,"Cargo").Display);
            Assert.Equal("4-HWWF / Central Station / 物品机库 / 蓝图箱",path("character",1,100,"Hangar").Display);
            Assert.Contains("蓝图箱 #100",path("character",1,100,"Hangar").Details);
            var concise=store.AssetPaths(items,[200],new Dictionary<int,string>{{42,"集装箱"}},concise:true);
            var box=concise("character",1,200,"AutoFit");
            Assert.Equal("4-HWWF / Central Station / 物品机库 / 蓝图箱 / 未锁定 / 集装箱",box.Display);
            Assert.Empty(box.Division);
            Assert.Contains("集装箱 #200",box.Details);
            Assert.DoesNotContain("自动装配",box.Details);
            Assert.Equal("9OO-LH / My 9OO-LH - Refinery / 军团机库 2 / 蓝图箱 / 货柜舱",concise("corporation",2,100,"Cargo").Display);
            Assert.Equal("容器链循环",concise("character",1,300,"Cargo").Display);
            Assert.Equal("未缓存地点或容器",concise("character",1,404,"AutoFit").Display);
            var safety=store.AssetPaths([new(1,"character",400,60,110,"item","AssetSafety",1,true,false)],[400]);
            Assert.Equal("4-HWWF / Central Station / 资产安全",safety("character",1,400,"AssetSafety").Display);
            Assert.Contains("#400",safety("character",1,400,"AssetSafety").Details);
            var duplicates=store.AssetPaths([new(1,"character",400,42,110,"item","AssetSafety",1,true,false)],[400]);
            Assert.Contains("#400",duplicates("character",1,400,"Hangar").Display);
            store.UpsertUniverseNames([(401L,"蓝图箱","container")]);
            var boxes=store.AssetPaths([items[0],new(1,"character",401,42,110,"item","Hangar",1,true,false)],[100,401]);
            Assert.NotEqual(boxes("character",1,100,"Hangar").Display,boxes("character",1,401,"Hangar").Display);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task IndustrialScansKeepHistoryAndContractsOnTheSameBatch()
    {
        var dir=Directory.CreateTempSubdirectory("eve-cost-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            using var esi=new Pages();
            var store=new IndustryStore(db);
            var engine=new IndustryEngine(db,store,esi);
            const int jita=30000142;
            string[] names=["manufacturing","researching_material_efficiency","researching_time_efficiency","copying","invention","reaction"];
            string Feed(int start,int count)=>System.Text.Json.JsonSerializer.Serialize(
                Enumerable.Range(start,5485-start).Select(i=>new {solar_system_id=jita+i,
                    cost_indices=names.Take(i==0?count:1).Select((activity,n)=>new{activity,cost_index=(n+count)*0.01})}));
            Assert.Null(store.ContractIndices(jita).Manufacturing);
            esi.Indices=Feed(0,6);
            Assert.Equal(5485,await engine.SyncCostIndicesAsync());
            Assert.Equal(names.Select((_,i)=>(double?)((i+6)*0.01)),Assert.Single(store.CostSamples(jita)).Values);
            var version=store.CostVersion;
            var single=Feed(0,1);
            foreach(var bad in new[]{Feed(1,6),single.Replace("cost_index","incomplete"),
                single.Replace("30000143","30000142"),Feed(0,2).Replace(names[1],names[0])})
            {
                esi.Indices=bad;
                await Assert.ThrowsAsync<InvalidDataException>(()=>engine.SyncCostIndicesAsync());
                Assert.Equal(version,store.CostVersion);
                Assert.Equal(.06,store.GetCostIndex(jita,"manufacturing"));
                Assert.Equal(.10,store.ContractIndices(jita).Invention);
                Assert.Equal(.06,Assert.Single(store.CostSamples(jita)).Values[0]);
            }
            using var conn=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db.DbPath};Pooling=False");
            conn.Open();
            using var cmd=conn.CreateCommand();
            cmd.CommandText="""
                INSERT INTO cost_daily(system,day,observed) VALUES
                  (30000142,unixepoch()/86400-365,1),(30000142,unixepoch()/86400-364,2);
                """;
            cmd.ExecuteNonQuery();
            esi.Indices=single;
            Assert.Equal(5485,await engine.SyncCostIndicesAsync());
            Assert.True(store.CostVersion>version);
            Assert.Equal(5485,store.CostSamples().Count);
            Assert.Equal(.01,store.ContractIndices(jita).Manufacturing);
            Assert.Null(store.ContractIndices(jita).Invention);
            Assert.Null(store.CostSamples(jita).Last().Values[4]);
            cmd.CommandText="SELECT COUNT(*) FROM cost_daily WHERE system=30000142";
            Assert.Equal(2L,cmd.ExecuteScalar());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task OrderHistoryRequiresAllPagesAndUniqueOrders()
    {
        var dir=Directory.CreateTempSubdirectory("eve-orders-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            db.SaveToken(new(102,"P102","esi-markets.read_character_orders.v1",TokenProtector.Protect("refresh"),
                TokenProtector.Protect("pilot-102"),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            using var esi=new Pages{History=true};
            var service=new CharacterSyncService(esi,new SsoAuthService(new AppConfig(),db),db,store);
            await service.SyncCharacterAsync(102);
            Assert.Equal(2,store.GetCharacterOrders(102,false).Count);
            esi.Recover=true;
            foreach(bool fail in new[]{true,false})
            {
                esi.FailSecond=fail;
                esi.Duplicate=!fail;
                Assert.Contains((await service.SyncCharacterAsync(102)).Warnings,x=>x.Contains("个人挂单"));
                var old=store.GetCharacterOrders(102,false);
                Assert.Equal(2,old.Count);
                Assert.All(old,x=>Assert.Equal(9,x.Price));
            }
            esi.Duplicate=false;
            await service.SyncCharacterAsync(102);
            Assert.All(store.GetCharacterOrders(102,false),x=>Assert.Equal(5,x.Price));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task OneOriginalTwoCopiesAreThreeItemsAndOneValuation()
    {
        var dir=Directory.CreateTempSubdirectory("eve-mixed-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            db.SaveToken(new(102,"P102",WithWallet,TokenProtector.Protect("refresh"),
                TokenProtector.Protect("pilot-102"),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            using var esi=new Pages{Mixed=true,Wallet="0"};
            db.ReplaceGlobalPrices([new(34,50000000,50000000)]);
            var service=new CharacterSyncService(esi,new SsoAuthService(new AppConfig(),db),db,store);
            Assert.Null((await service.SyncCharacterAsync(102)).SnapshotNotice);
            var items=store.GetAssets(102,"character");
            Assert.Equal(3,items.Sum(x=>x.Quantity));
            Assert.Equal(2,items.Count(x=>x.IsBlueprintCopy));
            Assert.Equal(50000000,Assert.Single(store.GetWealthSnapshots(102)).AssetsValue);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void UniverseHistoryAndContainerPathsUseActualObservations()
    {
        var dir=Directory.CreateTempSubdirectory("eve-observations-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var intel=new IntelHistory(db);
            Assert.Empty(intel.SovereigntyChanges(new(){[42]=1,[43]=0},100));
            var swap=Assert.Single(intel.SovereigntyChanges(new(){[42]=2,[43]=0},200));
            Assert.Equal(new IntelHistory.Change(42,1,2,200),swap);
            Assert.Single(intel.SovereigntyChanges(new(){[42]=1},110));
            Assert.Single(intel.SovereigntyChanges(new(){[42]=2},210));
            var store=new IndustryStore(db);
            store.ReplaceCostIndices([new(42,"manufacturing",0.04),new(42,"reaction",0.03)]);
            Assert.Equal(0.03,Assert.Single(store.CostSamples(42)).Values[5]);
            store.ReplaceCostIndices([new(42,"manufacturing",0.08)]);
            Assert.Equal(0.08,Assert.Single(store.CostSamples()).Values[0]);
            Assert.Throws<InvalidDataException>(()=>store.ReplaceCostIndices([]));
            Assert.Equal(0.08,store.GetCostIndex(42,"manufacturing"));
            var chars=new CharacterStore(db);
            chars.UpsertUniverseNames([(60003760,"吉他 IV","station"),(123,"蓝图箱","container")]);
            var places=chars.AssetPaths([new(1,"character",123,42,60003760,"station","Hangar",1,true,false)],[123]);
            Assert.Equal("吉他 IV / 物品机库 / 蓝图箱",places("character",1,123,"").Display);
            var transferred=chars.AssetPaths([new(1,"character",123,42,60003760,"station","Hangar",1,true,false),
                new(2,"corporation",123,42,60003761,"station","Hangar",1,true,false)],[123]);
            Assert.Contains("吉他 IV",transferred("character",1,123,"").Display);
            Assert.Contains("60003761",transferred("corporation",2,123,"").Display);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task CancelledPlexPagesPreserveOnlyLastCompleteSnapshot()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            db.SaveToken(new(102,"P102",WithWallet,TokenProtector.Protect("refresh"),
                TokenProtector.Protect("pilot-102"),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            using var esi=new Pages{Wallet="0",SmallStacks=true,Plex=true};
            var service=new CharacterSyncService(esi,new SsoAuthService(new AppConfig(),db),db,store);
            store.AssignPlexAccount(102,"Test");
            store.SaveVault("Test",0);
            PlexAccount Account()=>Assert.Single(store.ReadPlexAccounts().Accounts);
            async Task Cancel()
            {
                using var source=new CancellationTokenSource();
                esi.CancelSecond=source;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.SyncCharacterAsync(102,ct:source.Token));
                esi.CancelSecond=null;
                Assert.Equal("已取消",store.ReadPlexAccounts().Pilots.Single().Status);
                Assert.Null(Account().Total);
            }
            await Cancel();
            Assert.Null(store.ReadPlexAccounts().Pilots.Single().Quantity);
            esi.Plex=false;
            db.ReplaceGlobalPrices([new(34,4,4)]);
            await service.SyncCharacterAsync(102);
            Assert.Equal(0,Account().Total);
            var prior=store.GetWealthSnapshots(102).Single();
            var stamp=store.SnapshotTimes()[(102,"assets")];
            esi.Plex=true;
            await Cancel();
            Assert.Equal(0,store.ReadPlexAccounts().Pilots.Single().Quantity);
            Assert.Equal(stamp,store.SnapshotTimes()[(102,"assets")]);
            Assert.Equal(prior,store.GetWealthSnapshots(102).Single());
            esi.EmptyMiddle=true;
            Assert.Contains("资产",(await service.SyncCharacterAsync(102)).SnapshotNotice);
            Assert.Equal(stamp,store.SnapshotTimes()[(102,"assets")]);
            Assert.Equal(prior,store.GetWealthSnapshots(102).Single());
            Assert.Null(Account().Total);
            esi.EmptyMiddle=false;
            await service.SyncCharacterAsync(102);
            Assert.Equal(10,Account().Total);
            Assert.Null(Account().Value);
            await new MarketSyncService(esi,db).SyncPlexAsync(default);
            Assert.Equal(10,db.PlexBook().Sell);
            Assert.Equal(9,db.PlexBook().Buy);
            Assert.Equal(100,Account().Value);
            esi.Duplicate=true;
            await service.SyncCharacterAsync(102);
            Assert.Null(Account().Total);
            Assert.Equal(10,store.ReadPlexAccounts().Pilots.Single().Quantity);
            esi.Duplicate=false;
            await service.SyncCharacterAsync(102);
            Assert.Equal(10,Account().Total);
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void PlexMembershipAndManualConfirmationPersistWithoutDoubleCounting()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var s=new CharacterStore(db);
            using(var c=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dir.FullName,"dealer.db")};Pooling=False"))
            using(var cmd=c.CreateCommand()){
                c.Open();
                cmd.CommandText="INSERT INTO plex_quote VALUES(44992,5000000,unixepoch())";
                cmd.ExecuteNonQuery();
            }
            void Stack(long pilot,long item,long qty) => s.ReplaceAssets(pilot,"character",
                [new(pilot,"character",item,44992,60003760,"station","Cargo",qty,true,false),
                 new(pilot,"character",item+100,29668,60003760,"station","Hangar",250,false,false)]);
            foreach(var id in new[]{1,2})
            {
                db.SaveToken(new(id,"P"+id,"esi-assets.read_assets.v1","fake","fake",0,false));
                Stack(id,id,100*id);
                s.AssignPlexAccount(id,"Group");
            }
            PlexAccount Group()=>s.ReadPlexAccounts().Accounts.Single(a=>a.Label=="Group");
            Assert.Null(Group().Total);
            s.SaveVault("Group",5630);
            Assert.Equal(5930,Group().Total);
            var report=s.ReadPlexAccounts();
            Assert.Same(report.AccountFor(1),report.AccountFor(2));
            Assert.Equal(5630,report.AccountFor(1)!.Vault);
            Assert.Null(report.AccountFor(3));
            Assert.Equal(29650000000d,Group().Value);
            Stack(1,1,200);
            Assert.Equal("金库待核对",Group().Status);
            Assert.Equal(6030,Group().Total);
            s=new CharacterStore(db);
            Assert.Equal("金库待核对",Group().Status);
            s.SaveVault("Group",5530);
            Assert.Equal("已核对",Group().Status);
            Assert.Equal(5930,Group().Total);
            Stack(2,1,200);
            Assert.Null(Group().Total);
            Stack(2,2,200);
            s.AssignPlexAccount(2,"Other");
            Assert.Equal(5730,Group().Total);
            s.SaveVault("Other",0);
            Assert.Equal(200,s.ReadPlexAccounts().Accounts.Single(a=>a.Label=="Other").Total);
            s.SaveVault("Group",null);
            Assert.Null(Group().Total);
            Assert.Equal(200,Group().Physical);
            s.SaveVault("Group",0);
            db.DeleteToken(1);
            Assert.Null(Group().Total);
            Assert.Equal(200,s.ReadPlexAccounts().Accounts.Single(a=>a.Label=="Other").Total);
            s.AssignPlexAccount(1,null);
            Assert.Null(Group().Physical);
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public async Task RefreshAllIsolatesFailuresAndCancellationStopsBeforeNextPilot()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            db.ReplaceGlobalPrices([new(34,4,4)]);
            for(int id=1;id<=24;id++)
            {
                db.SaveToken(new(id,"Test"+id,WithWallet,
                    TokenProtector.Protect("refresh"),TokenProtector.Protect($"pilot-{id}"),
                    DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),id==2));
                store.ReplaceAssets(id,"character",[new(id,"character",id,34,55,"station","Hangar",99,false,false)]);
            }
            using var esi=new Pages{Many=true,Wallet="10"};
            var service=new CharacterSyncService(esi,new SsoAuthService(new AppConfig(),db),db,store);
            var notes=new List<string>();
            var progress=new Progress<(string,double)>();
            Assert.Equal((23,24),await service.SyncPilotsAsync(notes,progress,default));
            Assert.Equal(4,notes.Count);
            Assert.Equal(1,esi.Paths.Count(p=>p=="/corporations/9001/"));
            Assert.Equal(23,esi.Paths.Count(p=>p.EndsWith("/wallet/")));
            foreach(var id in new long[]{2,3,4,5})
            {
                Assert.Equal(99,store.GetAssets(id).Single().Quantity);
                Assert.True(store.SnapshotTimes().ContainsKey((id,"assets.failed")));
            }
            Assert.Single(store.GetWealthSnapshots(24));
            Assert.Equal(20,store.GetWealthSnapshots().Count);
            esi.Paths.Clear();
            using var cts=new CancellationTokenSource();
            esi.Stop=cts;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.SyncPilotsAsync([],progress,cts.Token)
                .WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(cts.IsCancellationRequested);
            Assert.Contains("/characters/7/assets/",esi.Paths);
            Assert.Contains("/characters/8/assets/",esi.Paths);
            Assert.DoesNotContain("/characters/9/",esi.Paths);
            esi.Stop=null;
            esi.Recover=true;
            notes.Clear();
            esi.Paths.Clear();
            await service.SyncPilotsAsync(notes,progress,default);
            Assert.Equal(1,esi.Paths.Count(p=>p=="/corporations/9001/"));
            Assert.Single(notes);
            Assert.Equal(23,store.GetWealthSnapshots().Count);
            Assert.Equal("ok",db.QuickCheck());
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void StartupFreshnessHandlesBoundaryAndClockSkew()
    {
        Assert.True(StartupMarketSync.FreshAt(701,1000));
        Assert.False(StartupMarketSync.FreshAt(700,1000));
        Assert.False(StartupMarketSync.FreshAt(1001,1000));
        Assert.False(StartupMarketSync.FreshAt(null,1000));
    }

    private sealed class StaticData : HttpMessageHandler
    {
        public int Build=123,Downloads,Checks;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            if(req.RequestUri!.AbsoluteUri==AppConfig.SdeLatestUrl)
            {
                Checks++;
                return Task.FromResult(new HttpResponseMessage{Content=new StringContent($"{{\"buildNumber\":{Build}}}")});
            }
            Assert.Equal($"https://developers.eveonline.com/static-data/tranquility/eve-online-static-data-{Build}-jsonl.zip", req.RequestUri.AbsoluteUri);
            Downloads++;
            using var bytes=new MemoryStream();
            using(var zip=new System.IO.Compression.ZipArchive(bytes,System.IO.Compression.ZipArchiveMode.Create,true))
            {
                void Add(string name,string data){using var writer=new StreamWriter(zip.CreateEntry(name+".jsonl").Open());writer.WriteLine(data);}
                Add("_sde",$"{{\"buildNumber\":{Build}}}");
                Add("groups","""{"_key":18,"categoryID":4,"name":{"en":"Mineral"}}""");
                Add("types",string.Join("\n",Enumerable.Range(1,1001).Select(i=>$"{{\"_key\":{i},\"groupID\":18,\"name\":{{\"en\":\"T{i}\"}}}}")));
                Add("mapSolarSystems","""{"_key":30000142,"regionID":10000002,"name":{"en":"Jita"}}""");
                Add("mapStars","""{"_key":40009076,"solarSystemID":30000142}""");
                Add("mapStargates","""{"_key":50000001,"solarSystemID":30000142,"destination":{"solarSystemID":30000144},"position":{"x":10,"y":20,"z":30}}""");
            }
            return Task.FromResult(new HttpResponseMessage{Content=new ByteArrayContent(bytes.ToArray())});
        }
    }

    [Fact]
    public async Task StartupDownloadsOnlyChangedBuildAndRetriesBadCache()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            using var data=new StaticData();
            using var client=new HttpClient(data);
            using var esi=new Pages{Http=client};
            var sde=new SdeImportService(db,esi);
            for(int i=0;i<3;i++)
            {
                Assert.True(StartupMarketSync.ReadAutoSyncPreference(dir.FullName));
                await sde.DownloadAndImportLatestAsync(dir.FullName);
                Assert.Equal(1,data.Downloads);
                var marks=sde.Landmarks(30000142);
                Assert.Equal(2,marks.Length);
                Assert.Equal("星门 → #30000144",Assert.Single(marks,m=>m.Kind=="stargate").Label);
                if(i==0)
                {
                    // Model a previous install with the same cached build and only non-gate landmarks.
                    using(var conn=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db.DbPath};Pooling=False"))
                    {
                        conn.Open();
                        using var cmd=conn.CreateCommand();
                        cmd.CommandText="DELETE FROM sde_landmarks WHERE kind='stargate'; ALTER TABLE sde_landmarks DROP COLUMN destination_system_id;";
                        cmd.ExecuteNonQuery();
                    }
                    using var upgraded=new DealerDb(db.DbPath);
                    Assert.Equal("sun",Assert.Single(sde.Landmarks(30000142)).Kind);
                }
            }
            data.Build++;
            File.WriteAllText(Path.Combine(dir.FullName,"sde-124.zip"),"bad archive");
            await Assert.ThrowsAsync<InvalidDataException>(()=>sde.DownloadAndImportLatestAsync(dir.FullName));
            Assert.Equal("123",db.GetSdeMeta("build_number"));
            await sde.DownloadAndImportLatestAsync(dir.FullName);
            Assert.Equal("124",db.GetSdeMeta("build_number"));
            Assert.Equal(2,data.Downloads);
            int before=data.Checks;
            for(int i=0;i<2;i++)await sde.CheckOnStartupAsync(dir.FullName,new Progress<(string,double)>(),Task.CompletedTask,default);
            Assert.Equal(before+1,data.Checks);
            await sde.DownloadAndImportLatestAsync(dir.FullName);
            Assert.Equal(before+2,data.Checks);
            foreach(string pref in new[]{"{","""{"AutoSyncOnStartup":false}"""})
            {
                File.WriteAllText(Path.Combine(dir.FullName,"settings-prefs.json"),pref);
                Assert.False(StartupMarketSync.ReadAutoSyncPreference(dir.FullName));
            }
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public async Task ItemRefreshPreservesOtherItemsAndRegionalSyncTime()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"items.db"));
            using var esi=new Pages{Hub=true};
            var sync=new MarketSyncService(esi,db);
            db.ReplaceHubOrders(10000002,4,[new(10000002,100,35,false,55,4,1)]);
            var stamp=db.GetHubSyncInfos()[10000002];
            await sync.SyncHubOrdersAsync(10000002,typeId:34);
            Assert.Equal("34",esi.LastHubType);
            Assert.Equal(8,db.GetTypeOrders(10000002,34,false).Count);
            Assert.Single(db.GetTypeOrders(10000002,35,false));
            var after=db.GetHubSyncInfos()[10000002];
            Assert.Equal(stamp.StampUnix,after.StampUnix);
            Assert.Equal(stamp.Pages,after.Pages);
            Assert.Equal(9,after.OrderCount);
            Assert.Equal(after.OrderCount,after.StoredOrderCount);
            await Assert.ThrowsAsync<InvalidDataException>(()=>sync.SyncHubOrdersAsync(10000002,typeId:35));
            Assert.Single(db.GetTypeOrders(10000002,35,false));
            esi.FailSecond=true;
            await Assert.ThrowsAsync<IOException>(()=>sync.SyncHubOrdersAsync(10000002,typeId:34));
            Assert.Equal(8,db.GetTypeOrders(10000002,34,false).Count);
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public async Task HubBatchesKeepPreviousOrdersWhenPageTwoFails()
    {
        var dir=Directory.CreateTempSubdirectory("eve-hub-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            using var esi=new Pages{Hub=true};
            var sync=new MarketSyncService(esi,db);
            var result=await sync.SyncHubOrdersAsync(10000002,3);
            Assert.Equal(8,result.FetchedPages);
            Assert.Equal(8,db.GetTypeOrders(10000002,34,false).Count);
            esi.FailSecond=true;
            esi.Paths.Clear();
            await Assert.ThrowsAsync<IOException>(()=>sync.SyncHubOrdersAsync(10000002,3));
            Assert.Equal(4,esi.Paths.Count);
            Assert.Equal(8,db.GetTypeOrders(10000002,34,false).Count);
        }
        finally { dir.Delete(true); }
    }

    private sealed class Pages : IEsiClient
    {
        public bool Many,Recover,Mixed,History,Unpriced;
        public string? Indices;
        public CancellationTokenSource? Stop;
        public TaskCompletionSource? WalletRequested;
        public TaskCompletionSource<EsiResponse>? DelayedWallet;
        public TaskCompletionSource<EsiResponse>? Prices;
        public bool FailSecond {get;set;}
        public CancellationTokenSource? CancelSecond {get;set;}
        public bool SmallStacks {get;set;}
        public bool EmptyMiddle {get;set;}
        public List<string> Paths { get; } = [];
        public bool Plex {get;set;}
        public bool Hub {get;set;}
        public bool Duplicate {get;set;}
        public string? Wallet { get; set; }
        public string? Hangar { get; set; }
        public bool FailOrders { get; set; }
        public string? LastHubType;
        public HttpClient? Http;
        public HttpClient RawHttpClient=>Http??throw new NotSupportedException();
        public void Dispose(){}
        public Task<EsiResponse> PostAsync(string path,object payload,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
            =>throw new NotSupportedException();
        public Task<EsiResponse> GetAsync(string path,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        {
            lock(Paths) Paths.Add(path);
            if(path=="/markets/prices/" && Prices!=null)return Prices.Task.WaitAsync(ct);
            if(path.EndsWith("/wallet/"))
            {
                WalletRequested?.TrySetResult();
                if(DelayedWallet!=null)return DelayedWallet.Task;
            }
            if(path=="/corporations/9001/divisions/")
            {
                Assert.Equal("pilot-101",bearerToken);
                if(Hangar==null)throw new EsiHttpException(System.Net.HttpStatusCode.Forbidden,"No divisions");
                var json=System.Text.Json.JsonSerializer.Serialize(new {hangar=new[]{new {division=3,name=Hangar}}});
                return Task.FromResult(new EsiResponse(System.Net.HttpStatusCode.OK,json,null,null,null,null,null));
            }
            if(path=="/industry/systems/" && Indices!=null)
                return Task.FromResult(new EsiResponse(System.Net.HttpStatusCode.OK,Indices,1,null,null,null,null));
            if(Many && path.StartsWith("/characters/"))
            {
                var id=int.Parse(path.Split('/')[2]);
                if(path!=$"/characters/{id}/" && bearerToken!=$"pilot-{id}")throw new Exception("wrong pilot");
                if(path.EndsWith("/assets/"))
                {
                    // Both workers must be in flight before cancelling, or the faster one can legitimately start pilot 9.
                    if(Stop!=null && id is 7 or 8)
                    {
                        bool both;
                        lock(Paths)both=Paths.Contains(id==7?"/characters/8/assets/":"/characters/7/assets/");
                        if(both)Stop.Cancel();
                        return new TaskCompletionSource<EsiResponse>().Task.WaitAsync(ct);
                    }
                    if(!Recover && id is 3 or 4)throw new HttpRequestException("test",null,id==3?
                        System.Net.HttpStatusCode.TooManyRequests:System.Net.HttpStatusCode.ServiceUnavailable);
                    if(!Recover && id==5)return Task.FromResult(new EsiResponse(System.Net.HttpStatusCode.OK,"[]",null,null,null,null,null));
                }
                path=path.Replace($"/characters/{id}/","/characters/102/");
                if(bearerToken!=null)bearerToken="pilot-102";
            }
            if(Hub && path=="/markets/10000002/orders/")
            {
                LastHubType=query!.GetValueOrDefault("type_id");
                int n=int.Parse(query!["page"]);
                if(FailSecond && n==2)return Task.FromException<EsiResponse>(new IOException("test"));
                var hubBody=System.Text.Json.JsonSerializer.Serialize(new[]{new {order_id=n,type_id=34,price=9,location_id=60003760,volume_remain=20}});
                return Task.FromResult(new EsiResponse(System.Net.HttpStatusCode.OK,hubBody,8,null,null,null,null));
            }
            if(path=="/markets/19000001/orders/")
            {
                Assert.Equal("44992",query!["type_id"]);
                Assert.Equal("all",query["order_type"]);
                return Task.FromResult(new EsiResponse(System.Net.HttpStatusCode.OK,
                    """[{"type_id":44992,"price":9,"volume_remain":100,"is_buy_order":true},{"type_id":44992,"price":12,"volume_remain":2},{"type_id":44992,"price":10,"volume_remain":5}]""",1,null,null,null,null));
            }
            if(bearerToken!="pilot-102" && path is not ("/characters/102/" or "/corporations/9001/"))throw new InvalidDataException("wrong viewer");
            int page=int.Parse(query?.GetValueOrDefault("page")??"1");
            if (page==2 && path=="/characters/102/assets/" && CancelSecond!=null)
            {
                CancelSecond.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            if(FailSecond && page==2)throw new IOException("page two");
            if(History && path=="/characters/102/orders/history/")
            {
                var result=System.Text.Json.JsonSerializer.Serialize(new[]{new {order_id=10+(Duplicate?1:page),type_id=34,price=Recover?5:9,state="expired"}});
                return Task.FromResult(new EsiResponse(System.Net.HttpStatusCode.OK,result,2,null,null,null,null));
            }
            if(Plex && path=="/characters/102/assets/")
            {
                var bodyPage=page switch {
                    1 => """[{"item_id":1,"type_id":44992,"location_id":55,"quantity":3000000000}]""",
                    2 => EmptyMiddle?"[]":"""[{"item_id":4,"type_id":29668,"location_id":55,"quantity":250}]""",
                    _ => $$$"""[{"item_id":{{{(Duplicate?1:3)}}},"type_id":44992,"location_id":55,"quantity":10}]"""
                };
                if(SmallStacks)bodyPage=bodyPage.Replace("3000000000","3").Replace("\"quantity\":10}","\"quantity\":7}");
                return Task.FromResult(new EsiResponse(System.Net.HttpStatusCode.OK,bodyPage,3,null,null,null,null));
            }
            var body=path switch
            {
                "/characters/102/" => """{"corporation_id":9001}""",
                "/corporations/9001/" => """{"name":"Corp"}""",
                "/characters/102/location/" => "{}",
                "/characters/102/skills/" => """{"skills":[]}""",
                "/characters/102/wallet/" => Wallet ?? throw new IOException("wallet unavailable"),
                "/characters/102/assets/" => """[{"item_id":1,"type_id":34,"location_id":55,"quantity":3},{"item_id":2,"type_id":34,"location_id":55,"quantity":1},{"item_id":3,"type_id":99,"location_id":55,"quantity":1,"is_blueprint_copy":true}]""",
                "/characters/102/blueprints/" => """[{"item_id":1,"type_id":34,"location_id":55,"quantity":-1,"runs":-1},{"item_id":2,"type_id":34,"location_id":55,"quantity":-2,"runs":3}]""",
                "/characters/102/orders/" => FailOrders ? throw new IOException("orders unavailable") : """
                    [{"order_id":1,"type_id":34,"price":5,"volume_remain":2,"is_buy_order":true},
                     {"order_id":2,"type_id":34,"price":2,"volume_remain":4},
                     {"order_id":3,"type_id":34,"price":1000,"volume_remain":1,"is_corporation":true}]
                    """,
                "/corporations/9001/wallets/"=>CorporationSessionTests.AllBalances,
                "/corporations/9001/assets/"=>$"[{{\"item_id\":{page},\"type_id\":34,\"location_id\":55,\"quantity\":{(FailSecond?99:page)}}}]",
                "/corporations/9001/blueprints/"=>$"[{{\"item_id\":{page},\"type_id\":691,\"location_id\":55,\"quantity\":-2,\"runs\":2}}]",
                "/corporations/9001/industry/jobs/"=>$"[{{\"job_id\":{page},\"installer_id\":102,\"activity_id\":1,\"status\":\"active\"}}]",
                _=>"[]"
            };
            if(Unpriced && path=="/characters/102/assets/")
                body=body[..^1]+""",{"item_id":4,"type_id":35,"location_id":55,"quantity":7}]""";
            if(Mixed && path=="/characters/102/assets/")
                body=body.Replace("\"quantity\":3","\"quantity\":1").Replace("\"type_id\":99","\"type_id\":34");
            return Task.FromResult(new EsiResponse(System.Net.HttpStatusCode.OK,body,path.StartsWith("/corporations/9001/") && body.StartsWith("[{") ? 2 : 1,null,null,null,null));
        }
    }

    [Fact]
    public async Task ToolbarRefreshLoadsPilotsAndPlexWhileWaitingForPrices()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            using var esi=new Pages { Wallet="10",Prices=new(TaskCreationOptions.RunContinuationsAsynchronously),
                WalletRequested=new(TaskCreationOptions.RunContinuationsAsynchronously) };
            db.SaveToken(new(102,"P102",WithWallet,TokenProtector.Protect("test"),TokenProtector.Protect("pilot-102"),
                DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            var service=new CharacterSyncService(esi,new SsoAuthService(new AppConfig(),db),db,store);
            var notes=new List<string>();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var refresh=service.SyncPilotsAsync(notes,new Progress<(string,double)>(),timeout.Token,new MarketSyncService(esi,db));
            await esi.WalletRequested.Task.WaitAsync(timeout.Token);
            Assert.Contains("/markets/19000001/orders/",esi.Paths);
            Assert.Empty(store.GetWealthSnapshots());
            Assert.False(refresh.IsCompleted);
            var prices=System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(1,1000).Select(type_id=>new{type_id,average_price=4,adjusted_price=4}));
            esi.Prices.SetResult(new(System.Net.HttpStatusCode.OK,prices,1,null,null,null,null));
            Assert.Equal((1,1),await refresh);
            Assert.DoesNotContain("全服均价未更新",notes);
            Assert.True(Assert.Single(store.GetWealthSnapshots()).WalletKnown);
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public async Task LoginThenStartupRepricesKnownInventoryWithoutLosingCompleteDays()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            using var esi=new Pages { Many=true,Recover=true,Wallet="0",Unpriced=true };
            var auth=new SsoAuthService(new AppConfig(),db);
            var service=new CharacterSyncService(esi,auth,db,store);
            var extended=new ExtendedServices(esi,auth,new ExtendedStore(db),store);
            for(int id=1;id<=25;id++)
                db.SaveToken(new(id,$"P{id}",id==2 ? string.Join(' ',AppConfig.CharacterScopes) : WithWallet,
                    TokenProtector.Protect("refresh"),TokenProtector.Protect($"pilot-{id}"),
                    DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),id==25));
            var progress=new Progress<(string,double)>();
            var quotes=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            esi.WalletRequested=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var login=service.SyncSignedInAsync(extended,1,quotes.Task,progress,default);
            await esi.WalletRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(store.GetWealthSnapshots());
            db.ReplaceGlobalPrices([new(34,4,4)]);
            quotes.SetResult();
            Assert.Contains("缺价 1 条",await login);
            var partial=Assert.Single(store.GetWealthSnapshots());
            Assert.True(partial.Partial);
            Assert.Equal(20,partial.TotalWealth);
            Assert.True(partial.WalletKnown);
            Assert.Single(esi.Paths,x=>x.EndsWith("/industry/jobs/"));
            esi.Paths.Clear();
            db.ReplaceGlobalPrices([new(34,4,4),new(35,3,3)]);
            esi.Wallet="10.25";
            esi.Hub=true;
            var stages=new System.Collections.Concurrent.ConcurrentBag<string>();
            Task Start() => StartupMarketSync.RunStartupAsync(new(esi,db),new(db,esi),db,dir.FullName,progress,default,
                (ready,stage,ct)=>service.SyncSignedInAsync(extended,null,ready,stage,ct),stages.Add);
            await Start();
            Assert.Equal(10,stages.Count);
            Assert.Contains("startup 角色与净值 end",stages);
            Assert.Contains("startup SDE failed",stages);
            Assert.DoesNotContain(stages,line=>line.Contains("P1") || line.Contains("pilot-"));
            Assert.Equal(8,esi.Paths.Count(x=>x=="/markets/10000002/orders/"));
            Assert.Equal(24,store.GetWealthSnapshots().Count);
            var full=Assert.Single(store.GetWealthSnapshots(1));
            Assert.Equal(51.25,full.TotalWealth);
            Assert.False(full.Partial);
            var noWallet=Assert.Single(store.GetWealthSnapshots(2));
            Assert.False(noWallet.WalletKnown);
            Assert.Equal(41,noWallet.TotalWealth);
            Assert.DoesNotContain("/characters/2/wallet/",esi.Paths);
            Assert.DoesNotContain("/characters/25/",esi.Paths);
            Assert.Equal(24,esi.Paths.Count(x=>x.EndsWith("/industry/jobs/")));
            db.ReplaceGlobalPrices([new(34,5,5)]);
            esi.Paths.Clear();
            await Start();
            Assert.DoesNotContain("/markets/10000002/orders/",esi.Paths);
            Assert.Equal(24,esi.Paths.Count(x=>x.EndsWith("/assets/")));
            Assert.Equal(full,Assert.Single(store.GetWealthSnapshots(1)));
            using var stop=new CancellationTokenSource();
            esi.WalletRequested=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending=service.SyncSignedInAsync(extended,1,new TaskCompletionSource().Task,progress,stop.Token);
            await esi.WalletRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(full,Assert.Single(store.GetWealthSnapshots(1)));
            Assert.Equal("ok",db.QuickCheck());
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public void OverviewAndDailyPriceTheSameInventoryPerOwner()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            db.ReplaceGlobalPrices([new(34,4,0),new(44992,90,90),new(29668,70,70)]);
            store.ReplaceAssets(7,"character",[
                new(7,"character",1,34,55,"station","Hangar",3,false,false),
                new(7,"character",2,34,55,"station","Hangar",10,false,false),
                new(7,"character",3,44992,55,"station","Hangar",9,false,false),
                new(7,"character",4,29668,55,"station","Hangar",250,false,false)]);
            store.ReplaceBlueprints(7,"character",[new(7,"character",2,34,55,"Hangar",-2,0,0,5)]);
            store.ReplaceAssets(7,"corporation",[new(7,"corporation",2,34,55,"station","Hangar",5,false,false)]);
            var totals=store.InventoryValues();
            var pilot=Assert.Single(store.InventoryValues(7));
            Assert.Equal(pilot,Assert.Single(totals,x=>x.OwnerType=="character"));
            Assert.Equal(12,pilot.Value);
            Assert.Equal(1,pilot.Missing);
            Assert.Equal(9,pilot.Plex);
            Assert.Equal(20,Assert.Single(totals,x=>x.OwnerType=="corporation").Value);
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public void WealthSchemaUpgradeKeepsOldValuesAndRejectsPartialAutomaticOverwrite()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            using(var conn=db.OpenConnection())
            using(var cmd=conn.CreateCommand())
            {
                cmd.CommandText="""
                    CREATE TABLE wealth_snapshots(character_id INTEGER,date_utc TEXT,wallet REAL,assets_value REAL,
                    orders_escrow REAL,orders_sell REAL,total_wealth REAL,PRIMARY KEY(character_id,date_utc));
                    INSERT INTO wealth_snapshots VALUES(1,date('now'),0,5,1,2,7);
                    """;
                cmd.ExecuteNonQuery();
            }
            var store=new CharacterStore(db);
            var old=Assert.Single(store.GetWealthSnapshots());
            Assert.False(old.Partial);
            Assert.False(store.UpsertWealthSnapshot(old with {MissingPrices=1},automatic:true));
            Assert.Equal(old,Assert.Single(new CharacterStore(db).GetWealthSnapshots()));
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public async Task StartupAttemptsJitaEvenAfterPriceAndSdeFailuresAndHonorsCancellation()
    {
        var dir=Directory.CreateTempSubdirectory("startup-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            using var esi=new Pages();
            var market=new MarketSyncService(esi,db);
            var sde=new SdeImportService(db,esi);
            Task Start(CancellationToken ct)=>StartupMarketSync.RunStartupAsync(market,sde,db,
                dir.FullName,new Progress<(string,double)>(),ct);
            await Start(default);
            Assert.Equal(new[]{"/markets/19000001/orders/","/markets/prices/","/markets/10000002/orders/"},esi.Paths);
            esi.Paths.Clear();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Start(new CancellationToken(true)));
            Assert.Empty(esi.Paths);
            await Start(default);
            Assert.DoesNotContain("/markets/19000001/orders/",esi.Paths);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task LateWalletAfterRemovalCannotOverwritePriorSnapshot()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            store.UpsertCharacter(new(102,"Demo",9001,"Corp",0,25,"[]",0,0,1),walletSynced:true);
            db.SaveToken(new(102,"Demo",PilotLedger.WalletScope,TokenProtector.Protect("sample"),
                TokenProtector.Protect("pilot-102"),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            using var esi=new Pages{WalletRequested=new(),DelayedWallet=new()};
            var service=new CharacterSyncService(esi,new SsoAuthService(new AppConfig(),db),db,store);
            Assert.Equal(25,store.KnownWallets()[102].Balance);
            var read=service.SyncCharacterAsync(102);
            await esi.WalletRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            db.DeleteToken(102);
            esi.DelayedWallet.SetResult(new(System.Net.HttpStatusCode.OK,"999",null,null,null,null,null));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>read);
            Assert.Empty(store.KnownWallets());
            Assert.Equal(25,Assert.Single(store.ListCharacters()).WalletBalance);
            Assert.Empty(store.GetWealthSnapshots());
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public void ManualSnapshotCannotReplaceCompleteDayWithPartialValuation()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            var today=DateTime.UtcNow.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
            var full=new WealthSnapshotRow(7,today,100,12,55,8,120);
            Assert.True(store.UpsertWealthSnapshot(full));
            Assert.False(store.UpsertWealthSnapshot(full with { AssetsValue=0,TotalWealth=108,MissingPrices=1 }));
            Assert.False(store.UpsertWealthSnapshot(full with { Wallet=0,TotalWealth=20,WalletKnown=false }));
            Assert.Equal(full,Assert.Single(store.GetWealthSnapshots(7)));
            var day=DateOnly.ParseExact(today,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
            string Offset(int n)=>day.AddDays(n).ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
            foreach(var offset in new[]{-7,-6,-1,1})
                Assert.True(store.UpsertWealthSnapshot(full with { DateUtc=Offset(offset),MissingPrices=1 }));
            Assert.False(store.UpsertWealthSnapshot(full with { DateUtc=Offset(-1),MissingPrices=2 },automatic:true));
            Assert.True(store.UpsertWealthSnapshot(full with { DateUtc=Offset(-1) }));
            Assert.Equal(new[]{Offset(-6),Offset(-1),today},store.GetWealthSnapshots(7,7).Select(s=>s.DateUtc));
            Assert.Equal(full,Assert.Single(store.GetWealthSnapshots(7,1)));
            Assert.Equal(4,store.GetWealthSnapshots(7,0).Count);
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public async Task PartialCharacterSyncKeepsPriorNetWorthAndSeparatesZeroFromUnknown()
    {
        var dir=Directory.CreateTempSubdirectory("pilot-wealth-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            db.SaveToken(new(102,"P102",WithWallet,TokenProtector.Protect("refresh"),
                TokenProtector.Protect("pilot-102"),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            using var esi=new Pages();
            var service=new CharacterSyncService(esi,new SsoAuthService(new AppConfig(),db),db,store);
            Assert.Contains("钱包",(await service.SyncCharacterAsync(102)).SnapshotNotice);
            Assert.False(store.SnapshotTimes().ContainsKey((102,"wallet")));
            Assert.True(store.SnapshotTimes().ContainsKey((102,"blueprints")));
            Assert.Empty(store.GetWealthSnapshots(102));

            esi.Wallet="0";
            Assert.Contains("物价",(await service.SyncCharacterAsync(102)).SnapshotNotice);
            Assert.True(store.SnapshotTimes().ContainsKey((102,"wallet")));
            Assert.Empty(store.GetWealthSnapshots(102));
            db.ReplaceGlobalPrices([new(34,4,4)]);
            var ok=await service.SyncCharacterAsync(102);
            Assert.Null(ok.SnapshotNotice);
            Assert.Empty(ok.Warnings);
            var prior=Assert.Single(store.GetWealthSnapshots(102));
            Assert.Equal(0,prior.Wallet);
            Assert.Equal(12,prior.AssetsValue);
            var mixed = store.GetAssets(102,"character");
            Assert.Equal(5,mixed.Sum(x=>x.Quantity));
            Assert.Equal(2,mixed.Count(x=>x.IsBlueprintCopy));
            Assert.Contains("原图",mixed[0].BlueprintLabel);
            Assert.Equal(8,prior.OrdersSell);
            Assert.Equal(10,prior.OrdersEscrow);
            Assert.Equal(20,prior.TotalWealth);

            store.SaveVault("account",0);
            Assert.Equal(0,Assert.Single(store.Vaults()).Qty);
            store.SaveVault("Account",99);
            Assert.Equal(99,Assert.Single(store.Vaults()).Qty);
            store.SaveVault("account",null);
            Assert.Empty(store.Vaults());
            Assert.Throws<ArgumentException>(()=>store.SaveVault("a",-1));

            esi.Wallet="80";
            esi.FailOrders=true;
            Assert.Contains("订单",(await service.SyncCharacterAsync(102)).SnapshotNotice);
            Assert.Equal(prior,Assert.Single(store.GetWealthSnapshots(102)));
            Assert.True(store.SnapshotTimes().ContainsKey((102,"orders.failed")));
            esi.FailOrders=false;
            esi.Wallet=null;
            Assert.Contains("钱包",(await service.SyncCharacterAsync(102)).SnapshotNotice);
            Assert.False(store.SnapshotTimes().ContainsKey((102,"orders.failed")));
            Assert.Equal(80,Assert.Single(store.ListCharacters()).WalletBalance);
            Assert.True(store.SnapshotTimes().ContainsKey((102,"wallet.failed")));
            Assert.Empty(store.KnownWallets());
            Assert.Equal(prior,Assert.Single(store.GetWealthSnapshots(102)));

            esi.Plex=true;
            esi.Wallet="0";
            await new MarketSyncService(esi,db).SyncPlexAsync(default);
            Assert.Equal(10,db.PlexBook().Sell);
            Assert.Equal(9,db.PlexBook().Buy);
            Assert.Null((await service.SyncCharacterAsync(102)).SnapshotNotice);
            Assert.False(store.SnapshotTimes().ContainsKey((102,"wallet.failed")));
            Assert.Equal(0,store.KnownWallets()[102].Balance);
            var plex=store.GetAssets(102,"character");
            Assert.All(plex,a=>Assert.Equal(44992,a.TypeId));
            Assert.Equal(3000000010L,plex.Sum(a=>a.Quantity));
            Assert.Equal(30000000100d,Assert.Single(store.GetWealthSnapshots(102)).AssetsValue);
            esi.Duplicate=true;
            Assert.Contains("资产",(await service.SyncCharacterAsync(102)).SnapshotNotice);
            Assert.True(store.SnapshotTimes().ContainsKey((102,"assets.failed")));
            esi.FailSecond=true;
            Assert.Contains("资产",(await service.SyncCharacterAsync(102)).SnapshotNotice);
            Assert.Equal(plex,store.GetAssets(102,"character"));
            esi.Duplicate=esi.FailSecond=false;
            await service.SyncCharacterAsync(102);
            Assert.False(store.SnapshotTimes().ContainsKey((102,"assets.failed")));
        }
        finally { dir.Delete(true); }
    }
    [Fact]
    public async Task InventoryUsesAuthorizedDivisionNamesPerOwnerAcrossRefreshes()
    {
        var dir=Directory.CreateTempSubdirectory("hangars-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            using var esi=new Pages{Hangar=" 初始 "};
            var sync=new CharacterSyncService(esi,new SsoAuthService(new AppConfig(),db),db,store);
            void Viewer(int id,long corp,string scopes)
            {
                store.UpsertCharacter(new(id,"P"+id,corp,"C",0,0,"[]",0,0,1));
                db.SaveToken(new(id,"P"+id,scopes,TokenProtector.Protect("r"),TokenProtector.Protect($"pilot-{id}"),
                    DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            }
            var scope=PilotReads.Required(PilotReads.Resource.Divisions);
            Viewer(102,9001,"esi-assets.read_corporation_assets.v1");
            Viewer(103,9002,scope);
            store.ReplaceHangars(9002,103,new([new(3,"另一军团")],null));
            await sync.SyncCorporationAssetsAsync(9001,default);
            Assert.DoesNotContain(esi.Paths,p=>p.EndsWith("/divisions/"));
            Viewer(101,9001,scope);
            await sync.SyncCorporationAssetsAsync(9001,default);
            EveDealer.Core.Models.AssetRow[] assets=[
                new(9001,"corporation",100,42,55,"station","OfficeFolder",1,true,false),
                new(9001,"corporation",101,42,100,"item","CorpSAG3",1,true,false),
                new(9002,"corporation",100,42,55,"station","OfficeFolder",1,true,false),
                new(9001,"character",100,42,55,"station","Hangar",1,true,false)];
            var path=new CharacterStore(db).AssetPaths(assets, [100,101]);
            Assert.Equal("初始",path("corporation",9001,100,"CorpSAG3").Division);
            Assert.Contains("初始",path("corporation",9001,100,"CorpSAG3").Display);
            Assert.Equal("初始",path("corporation",9001,101,"Unlocked").Division);
            Assert.Equal("另一军团",path("corporation",9002,100,"CorpSAG3").Division);
            Assert.Equal("军团机库 3",path("character",9001,100,"CorpSAG3").Division);
            Assert.Equal("机库 7",path("corporation",9001,100,"CorpSAG7").Division);
            string Current()=>store.AssetPaths(assets,[100])("corporation",9001,100,"CorpSAG3").Division;
            esi.Hangar="改名后";
            await sync.ReadDivisionsAsync(9001,101,"pilot-101",default);
            Assert.Equal("改名后",Current());
            Viewer(101,9001,"publicData");
            Assert.Equal("军团机库 3",Current());
            Viewer(101,9001,scope);
            esi.Hangar=null;
            await sync.SyncCorporationAssetsAsync(9001,default);
            Assert.Equal("军团机库 3",Current());
            Assert.NotEmpty(store.GetAssets(9001,"corporation"));
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public async Task SharedCorpPagesAreAtomicAndSeparateFromPersonalAssets()
    {
        var dir=Directory.CreateTempSubdirectory("corp-test-");
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var store=new CharacterStore(db);
            foreach(var id in new[]{101,102})
                store.UpsertCharacter(new(id,"P"+id,9001,"C",0,0,"[]",0,0,1));
            db.SaveToken(new(102,"P102",string.Join(" ",CorporationRead.All.Select(item=>item.Scope)),TokenProtector.Protect("refresh"),
                TokenProtector.Protect("pilot-102"),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            store.ReplaceAssets(102,"character",[new(102,"character",1,34,55,"station","Hangar",8,false,false)]);
            using var esi=new Pages();
            var svc=new ExtendedServices(esi,new SsoAuthService(new AppConfig(),db),new ExtendedStore(db),store);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>svc.SyncCorpDirectorDataAsync(102,9002));
            for(int i=0;i<2;i++)
                Assert.Empty((await svc.SyncCorpDirectorDataAsync(102,9001)).Warnings);
            var inventory=new CharacterSyncService(esi,new SsoAuthService(new AppConfig(),db),db,store);
            var director=db.GetToken(102)!;
            db.SaveToken(director with {Scopes="publicData"});
            await Assert.ThrowsAsync<InvalidOperationException>(()=>inventory.SyncCorporationAssetsAsync(null,default));
            db.SaveToken(db.GetToken(102)! with {Scopes="esi-assets.read_corporation_assets.v1"});
            esi.Paths.Clear();
            Assert.Contains("1 个军团",await inventory.SyncCorporationAssetsAsync(null,default));
            Assert.Equal(2,esi.Paths.Count(p=>p=="/corporations/9001/assets/"));
            Assert.DoesNotContain(esi.Paths,p=>p.Contains("wallet") || p.Contains("jobs"));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>inventory.SyncCorporationAssetsAsync(9002,default));
            Assert.Equal("军团目标交付",CharacterStore.Hangar("CorporationGoalDeliveries"));
            Assert.Single(store.ListCharacters(102));
            var before=store.SnapshotTimes();
            Assert.True(before[(9001,"corp.assets")]>0);
            db.SaveToken(director);
            esi.FailSecond=true;
            Assert.Equal(3,(await svc.SyncCorpDirectorDataAsync(102,9001)).Warnings.Count);
            Assert.Equal(before[(9001,"corp.assets")],store.SnapshotTimes()[(9001,"corp.assets")]);
            Assert.Equal(3,store.GetAssets(9001,"corporation").Sum(x=>x.Quantity));
            Assert.Throws<InvalidDataException>(()=>store.ProcurementStock("corp:9001",null));
            esi.FailSecond=false;
            await inventory.SyncCorporationAssetsAsync(9001,default);
            Assert.False(store.SnapshotTimes().ContainsKey((9001,"corp.assets.failed")));
            Assert.NotNull(store.ProcurementStock("corp:9001",null));
            Assert.Equal(2,store.GetBlueprints(9001,"corporation").Count);
            Assert.Equal(2,store.GetIndustryJobs(9001,"corporation").Count);
            Assert.Equal(8,Assert.Single(store.GetAssets(102,"character")).Quantity);
            Assert.Throws<InvalidDataException>(()=>store.ReplaceAssets(102,"character",store.GetAssets(9001,"corporation")));
            Assert.Equal(8,Assert.Single(store.GetAssets(102,"character")).Quantity);
        }
        finally{dir.Delete(true);}
    }
}
