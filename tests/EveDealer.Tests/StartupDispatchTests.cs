using System.Net;
using System.Text.Json;
using EveDealer.Core.Auth;
using EveDealer.Core.Configuration;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;

namespace EveDealer.Tests;

public sealed class StartupDispatchTests
{
    sealed class Fixture : IEsiClient
    {
        public readonly TaskCompletionSource Filled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int People,Companies,Peak,Active;
        public bool MissingPages,Limited,DenyRoles;
        public int DirectorCalls;
        public HttpClient RawHttpClient => throw new NotSupportedException();
        public void Dispose(){}
        public Task<EsiResponse> PostAsync(string path,object payload,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        {
            Assert.Equal("/characters/affiliation/",path);
            Assert.Null(bearerToken);
            var ids=Assert.IsType<long[]>(payload);
            Assert.Equal(24, ids.Length);
            return Task.FromResult(new EsiResponse(HttpStatusCode.OK,JsonSerializer.Serialize(ids.Select(id=>new {character_id=id,corporation_id=999})),1,null,null,null,null));
        }
        public async Task<EsiResponse> GetAsync(string path,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        {
            lock(this) Peak=Math.Max(Peak,++Active);
            try
            {
                if(path=="/markets/10000002/orders/")
                {
                    int page=int.Parse(query!["page"]);
                    if(page==2)await Filled.Task.WaitAsync(TimeSpan.FromSeconds(3),ct);
                    if(page==5)Filled.TrySetResult();
                    if(page>1)await Task.Delay(2,ct);
                    var data=JsonSerializer.Serialize(new[]{new{type_id=34,order_id=page,location_id=60003760,volume_remain=2,price=page}});
                    return new(HttpStatusCode.OK,data,MissingPages?null:9,null,null,null,null);
                }
                if(bearerToken=="director")
                {
                    Interlocked.Increment(ref DirectorCalls);
                    if(DenyRoles)throw new EsiHttpException(HttpStatusCode.Forbidden,"untrusted-raw-url","""{"error":"Character does not have required role(s)"}""");
                    if(path.EndsWith("/structures/"))await Filled.Task.WaitAsync(TimeSpan.FromSeconds(3),ct);
                    if(path.EndsWith("/assets/"))Filled.TrySetResult();
                    if(Limited && path.Contains("/structures/"))throw new EsiHttpException(HttpStatusCode.TooManyRequests,"limit");
                    await Task.Delay(8,ct);
                    return new(HttpStatusCode.OK,path.EndsWith("/wallets/")?CorporationSessionTests.AllBalances:"[]",1,null,null,null,null);
                }
                await Task.Delay(8,ct);
                if(path.StartsWith("/characters/"))
                {
                    Assert.Equal($"pilot-{path.Split('/')[2]}",bearerToken);
                    Interlocked.Increment(ref People);
                }
                else
                {
                    Assert.Equal("/corporations/999/industry/jobs/",path);
                    Interlocked.Increment(ref Companies);
                    if(bearerToken=="pilot-1")throw new EsiHttpException(HttpStatusCode.Forbidden,"role");
                    Assert.Equal("pilot-2",bearerToken);
                }
                return new(HttpStatusCode.OK,"[]",1,null,null,null,null);
            }
            finally {lock(this)Active--;}
        }
    }

    [Fact]
    public async Task SlowPageDoesNotBlockRefillAndIncompleteOrCancelledWritesPreservePriorHub()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            using var esi=new Fixture();
            var sync=new MarketSyncService(esi,db);
            var result=await sync.SyncHubOrdersAsync(10000002,3);
            Assert.Equal(9,result.FetchedPages);
            Assert.InRange(esi.Peak,2,3);
            esi.MissingPages=true;
            await Assert.ThrowsAsync<InvalidDataException>(()=>sync.SyncHubOrdersAsync(10000002,3));
            Assert.Throws<OperationCanceledException>(()=>db.ReplaceHubOrders(10000002,1,[],ct:new CancellationToken(true)));
            Assert.Equal(9,db.GetTypeOrders(10000002,34,false).Count);
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public async Task IndependentCorporationInventoriesOverlap()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var chars=new CharacterStore(db);
            foreach(int id in new[]{1,2,3})
            {
                chars.UpsertCharacter(new(id,"P"+id,9000+id,"C",0,0,"[]",0,0,1));
                db.SaveToken(new(id,"P"+id,CorporationRead.Assets.Scope,TokenProtector.Protect("test"),
                    TokenProtector.Protect("director"),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            }
            using var esi=new Fixture();
            var service=new CharacterSyncService(esi,new SsoAuthService(new AppConfig(),db),db,chars);
            Assert.Contains("3 个军团",await service.SyncCorporationAssetsAsync(null,default));
            Assert.Equal(3,esi.DirectorCalls);
            Assert.Equal(2,esi.Peak);
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public async Task DirectorReadsTwoAtATimeAndStopsAtRateLimitOrCancellation()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var chars=new CharacterStore(db);
            chars.UpsertCharacter(new(2,"P2",999,"C",0,0,"[]",0,0,1));
            db.SaveToken(new(2,"P2",string.Join(" ",CorporationRead.All.Select(item=>item.Scope)),TokenProtector.Protect("test"),TokenProtector.Protect("director"),
                DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            using var esi=new Fixture();
            var ext=new ExtendedServices(esi,new SsoAuthService(new AppConfig(),db),new ExtendedStore(db),chars);
            Assert.Empty((await ext.SyncCorpDirectorDataAsync(2,999)).Warnings);
            Assert.Equal(6,esi.DirectorCalls);
            Assert.Equal(2,esi.Peak);
            esi.Peak=0;
            await Task.WhenAll(ext.SyncJobsAsync(999,"director",default),ext.SyncJobsAsync(999,"director",default));
            Assert.Equal(1,esi.Peak);
            esi.DenyRoles=true;
            chars.ReplaceAssets(999,"corporation",[new(999,"corporation",1,34,55,"station","CorpSAG1",8,false,false)]);
            var denied=await ext.SyncCorpDirectorDataAsync(2,999);
            Assert.Equal(0,denied.Updated);
            Assert.Equal(5,denied.Warnings.Count);
            Assert.Contains(denied.Warnings,w=>w.Contains("总监") && w.Contains("库存") && w.Contains("蓝图"));
            Assert.DoesNotContain(denied.Warnings,w=>w.Contains("untrusted") || w.Contains("403"));
            Assert.Equal(8,Assert.Single(chars.GetAssets(999,"corporation")).Quantity);
            Assert.Equal("总监",CorporationRead.RoleHint("""{"roles":["Director"]}"""));
            esi.DenyRoles=false;
            esi.DirectorCalls=0;
            var original=db.GetToken(2)!;
            db.SaveToken(original with {Scopes=CorporationRead.Wallet.Scope});
            var partial=await ext.SyncCorpDirectorDataAsync(2,999);
            Assert.Equal(1,partial.Updated);
            Assert.Single(partial.Warnings);
            Assert.Equal(1,esi.DirectorCalls);
            db.SaveToken(original);
            esi.Limited=true;
            esi.DirectorCalls=0;
            await Assert.ThrowsAsync<EsiHttpException>(()=>ext.SyncCorpDirectorDataAsync(2,999));
            Assert.InRange(esi.DirectorCalls,1,2);
            esi.DirectorCalls=0;
            Assert.False(await CharacterSyncService.ResolveStructuresAsync(esi,chars,[1_000_000_000_001,1_000_000_000_002],"director",[],default));
            Assert.Equal(1,esi.DirectorCalls);
            Assert.Equal(0,esi.Active);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>ext.SyncCorpDirectorDataAsync(2,999,ct:new CancellationToken(true)));
            Assert.Equal(0,esi.Active);
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public async Task TwentyFourPilotsShareOneCorpWithRoleFallbackAndReuseOnlyFreshJobs()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var chars=new CharacterStore(db);
            using var esi=new Fixture();
            var auth=new SsoAuthService(new AppConfig(),db);
            var service=new CharacterSyncService(esi,auth,db,chars);
            var ext=new ExtendedServices(esi,auth,new ExtendedStore(db),chars);
            for(long id=1;id<=25;id++)
                db.SaveToken(new(id,$"P{id}","esi-industry.read_character_jobs.v1 esi-industry.read_corporation_jobs.v1",
                    TokenProtector.Protect("test"),TokenProtector.Protect($"pilot-{id}"),
                    DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),id==25));
            var first=await service.SyncIndustryAsync(ext,null,default);
            Assert.Contains("24 个角色、1 个军团",first);
            Assert.Equal(24,esi.People);
            Assert.Equal(2,esi.Companies);
            Assert.InRange(esi.Peak,2,3);
            Assert.Contains("复用 25",await service.SyncIndustryAsync(ext,null,default));
            Assert.Equal(24,esi.People);
            Assert.Equal(2,esi.Companies);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.SyncIndustryAsync(ext,null,new CancellationToken(true)));
        }
        finally {dir.Delete(true);}
    }
}
