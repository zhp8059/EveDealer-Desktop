using EveDealer.Core.Auth;
using EveDealer.Core.Configuration;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;

namespace EveDealer.Tests;

public sealed class CorporationTests
{
    private sealed class Pages : IEsiClient
    {
        public bool FailSecond {get;set;}
        public HttpClient RawHttpClient=>throw new NotSupportedException();
        public void Dispose(){}
        public Task<EsiResponse> PostAsync(string path,object payload,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
            =>throw new NotSupportedException();
        public Task<EsiResponse> GetAsync(string path,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        {
            if(bearerToken!="pilot-102")throw new InvalidDataException("wrong viewer");
            int page=int.Parse(query?.GetValueOrDefault("page")??"1");
            if(FailSecond && page==2)throw new IOException("page two");
            var body=path switch
            {
                "/corporations/9001/assets/"=>$"[{{\"item_id\":{page},\"type_id\":34,\"location_id\":55,\"quantity\":{(FailSecond?99:page)}}}]",
                "/corporations/9001/blueprints/"=>$"[{{\"item_id\":{page},\"type_id\":691,\"location_id\":55,\"quantity\":-2,\"runs\":2}}]",
                "/corporations/9001/industry/jobs/"=>$"[{{\"job_id\":{page},\"installer_id\":102,\"activity_id\":1,\"status\":\"active\"}}]",
                _=>"[]"
            };
            return Task.FromResult(new EsiResponse(System.Net.HttpStatusCode.OK,body,body=="[]"?1:2,null,null,null,null));
        }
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
            db.SaveToken(new(102,"P102","publicData",TokenProtector.Protect("refresh"),
                TokenProtector.Protect("pilot-102"),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            store.ReplaceAssets(102,"character",[new(102,"character",1,34,55,"station","Hangar",8,false,false)]);
            using var esi=new Pages();
            var svc=new ExtendedServices(esi,new SsoAuthService(new AppConfig(),db),new ExtendedStore(db),store);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>svc.SyncCorpDirectorDataAsync(102,9002));
            for(int i=0;i<2;i++)
                Assert.Empty((await svc.SyncCorpDirectorDataAsync(102,9001)).Warnings);
            var before=store.SnapshotTimes();
            Assert.True(before[(9001,"corp.assets")]>0);
            esi.FailSecond=true;
            Assert.Equal(3,(await svc.SyncCorpDirectorDataAsync(102,9001)).Warnings.Count);
            Assert.Equal(before[(9001,"corp.assets")],store.SnapshotTimes()[(9001,"corp.assets")]);
            Assert.Equal(3,store.GetAssets(9001,"corporation").Sum(x=>x.Quantity));
            Assert.Equal(2,store.GetBlueprints(9001,"corporation").Count);
            Assert.Equal(2,store.GetIndustryJobs(9001,"corporation").Count);
            Assert.Equal(8,Assert.Single(store.GetAssets(102,"character")).Quantity);
            Assert.Throws<InvalidDataException>(()=>store.ReplaceAssets(102,"character",store.GetAssets(9001,"corporation")));
            Assert.Equal(8,Assert.Single(store.GetAssets(102,"character")).Quantity);
        }
        finally{dir.Delete(true);}
    }
}
