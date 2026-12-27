using System.Collections.Concurrent;
using System.Net;
using EveDealer.Core.Auth;
using EveDealer.Core.Configuration;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;

namespace EveDealer.Tests;

public sealed class CorporationSessionTests
{
    internal static readonly string AllBalances=System.Text.Json.JsonSerializer.Serialize(
        Enumerable.Range(1,7).Select(i=>new{division=i,balance=i==1?0:i==7?-5:i*10}));

    sealed class Api:HttpMessageHandler
    {
        public readonly ConcurrentBag<(string Path,string Reader)> Requests=[];
        public bool Deny,Fail,BadDivision;
        public string Balances=AllBalances;
        public string? Repeated;
        public TaskCompletionSource<HttpResponseMessage>? DelayedProjects;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var path=request.RequestUri!.AbsolutePath.Replace("/latest/","/");
            if(path=="/universe/names/")
            {
                Assert.Null(request.Headers.Authorization);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                    Content=new StringContent("""[{"id":2,"name":"P2","category":"character"}]""") });
            }
            var reader=request.Headers.Authorization!.Parameter!;
            Requests.Add((path,reader));
            if(path.EndsWith("/projects") && DelayedProjects!=null)return DelayedProjects.Task;
            var status=HttpStatusCode.OK;
            string json=path switch
            {
                "/corporations/999/wallets/1/transactions/" when !request.RequestUri.Query.Contains("from_id=42")=>
                    """[{"transaction_id":42,"date":"2026-01-01T10:00:00Z","type_id":34,"quantity":1,"is_buy":true,"unit_price":10}]""",
                "/corporations/999/wallets/"=>Balances,
                "/corporations/999/divisions/"=>"""{"wallet":[{"division":1,"name":"生产"}]}""",
                "/corporations/999/contracts/"=>"""[{"contract_id":1,"status":"outstanding","type":"auction"}]""",
                "/corporations/999/projects"=>"""{"projects":[]}""",
                "/corporations/999/freelance-jobs"=>"""{"freelance_jobs":[]}""",
                "/corporation/999/mining/observers/"=>"""[{"observer_id":17}]""",
                "/corporation/999/mining/observers/17/"=>"""[{"character_id":2,"type_id":34,"quantity":100,"last_updated":"2026-12-01"}]""",
                _=>"[]"
            };
            if(Repeated!=null && path.EndsWith(Repeated))json=Repeated switch
            {
                "/structures/"=>"""[{"structure_id":100,"system_id":400,"type_id":34}]""",
                "/industry/jobs/"=>"""[{"job_id":123,"activity_id":1,"status":"active"}]""",
                "/mining/extractions/"=>"""[{"structure_id":100,"moon_id":200,"chunk_arrival_time":"2026-01-01T00:00:00Z"}]""",
                "/divisions/"=>"""{"wallet":[{"division":1,"name":"X"},{"division":1,"name":"Y"}]}""",
                _=>json
            };
            if(path.EndsWith("/wallets/2/journal/") && Repeated=="journal/")
                json="""[{"id":31,"date":"2026-01-01T10:00:00Z","ref_type":"transaction_tax","amount":-2.5}]""";
            if(BadDivision && path.EndsWith("/wallets/2/journal/"))status=HttpStatusCode.BadRequest;
            if(Deny && path.EndsWith("/contracts/") && reader=="director")status=HttpStatusCode.Forbidden;
            if(Fail && path.EndsWith("/projects"))status=HttpStatusCode.BadRequest;
            var response=new HttpResponseMessage(status){Content=new StringContent(json)};
            response.Headers.Add("X-Pages",Repeated!=null && path.EndsWith(Repeated)?"2":"1");
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task FailedDivisionDoesNotReplayOtherReadersOrCountAsComplete()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var chars=new CharacterStore(db);
            var http=new Api{BadDivision=true};
            using var esi=new EsiClient("tests/1.0",http);
            var auth=new SsoAuthService(new AppConfig(),db);
            var session=new CorporationSession(db,chars,new(esi,auth,db,chars),esi,new(esi,auth,new(db),chars));
            foreach(int id in new[]{1,2})
            {
                chars.UpsertCharacter(new(id,"P"+id,999,"Corp",0,0,id==1?"""{"roles":["Director"]}""":"[]",0,0,1));
                db.SaveToken(new(id,"P"+id,CorporationRead.Wallet.Scope+" "+(id==1?CorporationRead.Jobs.Scope:CorporationRead.Projects.Scope),
                    TokenProtector.Protect("test"),TokenProtector.Protect("reader-"+id),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            }
            var result=await session.RefreshAllAsync(new Progress<(string,double)>(),default);
            Assert.Contains("2/3",result);
            Assert.Single(http.Requests,x=>x.Path.EndsWith("/projects") && x.Reader=="reader-2");
            Assert.Single(http.Requests,x=>x.Path.EndsWith("/industry/jobs/") && x.Reader=="reader-1");
            Assert.Equal(7,http.Requests.Count(x=>x.Path.EndsWith("/journal/")));
            Assert.Single(http.Requests,x=>x.Path.EndsWith("/wallets/"));
            var shot=session.Find(999,1)!;
            Assert.Equal(6,shot.Wallet.Count);
            Assert.Equal("读取失败",shot.WalletErrors[2]);
            Assert.Equal(195,shot.Balances!.Sum(r=>r.Balance));
            Assert.Equal(0,shot.Balances!.Single(r=>r.Division==1).Balance);
            http.BadDivision=false;
            http.Requests.Clear();
            await session.WalletAsync(999,1,"reader-1",2,default);
            Assert.Empty(shot.WalletErrors);
            Assert.Equal(7,shot.Wallet.Count);
            Assert.Single(http.Requests,x=>x.Path.EndsWith("/journal/"));
            await Assert.ThrowsAsync<InvalidOperationException>(async ()=>await session.ProjectsAsync(999,1,false,"reader-1",default));
            db.MarkNeedsRelogin(1);
            Assert.Null(session.Find(999,1));
            Assert.NotNull(session.Find(999,2));
            chars.UpsertCharacter(new(2,"P2",1001,"Other",0,0,"[]",0,0,1));
            Assert.Null(session.Find(999,2));
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public async Task WalletFailuresKeepLastCompleteStorageAndDistinguishPartialCoverage()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var chars=new CharacterStore(db);
            var store=new ExtendedStore(db);
            var http=new Api();
            using var esi=new EsiClient("tests/1.0",http);
            var auth=new SsoAuthService(new AppConfig(),db);
            var session=new CorporationSession(db,chars,new(esi,auth,db,chars),esi,new(esi,auth,store,chars));
            chars.UpsertCharacter(new(1,"A",999,"Corp",0,0,"[]",0,0,1));
            db.SaveToken(new(1,"A",CorporationRead.Wallet.Scope,"","",0,false));
            Task<int> Refresh()=>session.WalletAsync(999,1,"fixture",2,default);
            Assert.Equal(7,await Refresh());
            var shot=session.Find(999,1)!;
            var previous=shot.Wallet[2];
            http.Repeated="journal/";
            await Assert.ThrowsAsync<InvalidDataException>(Refresh);
            Assert.Same(previous,shot.Wallet[2]);
            Assert.Equal("读取失败",shot.WalletErrors[2]);
            http.Repeated=null;
            http.Balances="""[{"division":2,"balance":0},{"division":3,"balance":10}]""";
            await Assert.ThrowsAsync<InvalidDataException>(Refresh);
            Assert.Equal(2,shot.Balances!.Count);
            Assert.Equal(10,shot.Balances!.Sum(b=>b.Balance));
            Assert.Empty(shot.WalletErrors);
            foreach(var invalid in new[]{"""[{"division":1}]""","""[{"division":1,"balance":1},{"division":1,"balance":2}]""",
                """[{"division":8,"balance":1}]"""})
            {
                http.Balances=invalid;
                await Assert.ThrowsAsync<InvalidDataException>(Refresh);
                Assert.Null(shot.Balances);
                Assert.Equal(195,store.ListCorpWalletBalances(999).Sum(x=>x.Balance));
            }
            http.Balances=AllBalances;
            Assert.Equal(7,await Refresh());
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public async Task SameReaderSharesProjectsAndLateResponseCannotRecreateRevokedSession()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var chars=new CharacterStore(db);
            var http=new Api{DelayedProjects=new(TaskCreationOptions.RunContinuationsAsynchronously)};
            using var esi=new EsiClient("tests/1.0",http);
            var auth=new SsoAuthService(new AppConfig(),db);
            var session=new CorporationSession(db,chars,new(esi,auth,db,chars),esi,new(esi,auth,new(db),chars));
            chars.UpsertCharacter(new(1,"A",999,"Corp",0,0,"[]",0,0,1));
            db.SaveToken(new(1,"A",CorporationRead.Projects.Scope,"","",0,false));
            Task<CorporationProjects.Item[]> Read()=>session.ProjectsAsync(999,1,false,"fixture",default);
            var a=Read();
            var b=Read();
            Assert.Single(http.Requests);
            db.DeleteToken(1);
            http.DelayedProjects.SetResult(new(HttpStatusCode.OK){Content=new StringContent("""{"projects":[]}""")});
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>a);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>b);
            Assert.Null(session.Find(999,1));
            Assert.Single(http.Requests);
        }
        finally{dir.Delete(true);}
    }

    [Theory]
    [InlineData("/structures/","军团建筑")]
    [InlineData("/industry/jobs/","军团工业任务")]
    [InlineData("/mining/extractions/","军团月矿")]
    [InlineData("/mining/observers/","军团月矿")]
    [InlineData("/mining/observers/17/","军团月矿")]
    [InlineData("/contracts/","军团合同")]
    [InlineData("/divisions/","机库与钱包部门")]
    public async Task DuplicateDataOnlyFailsTheAffectedModule(string endpoint,string label)
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var chars=new CharacterStore(db);
            var http=new Api{Repeated=endpoint};
            using var esi=new EsiClient("tests/1.0",http);
            var auth=new SsoAuthService(new AppConfig(),db);
            var session=new CorporationSession(db,chars,new(esi,auth,db,chars),esi,new(esi,auth,new(db),chars));
            chars.UpsertCharacter(new(1,"A",999,"Corp",0,0,"[]",0,0,1));
            db.SaveToken(new(1,"A",string.Join(" ",CorporationRead.Full.Select(x=>x.Scope)),
                TokenProtector.Protect("fixture"),TokenProtector.Protect("reader"),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            var result=await session.RefreshAsync(999,1,null,default);
            Assert.Equal(9,result.Updated);
            Assert.Contains(label,Assert.Single(result.Warnings));
            var shot=session.Find(999,1)!;
            Assert.Equal(7,shot.Wallet.Count);
            Assert.Empty(shot.Freelance!);
            if(endpoint.EndsWith("17/"))
            {
                Assert.Contains(17,shot.Mining!.Errors.Keys);
                Assert.Empty(shot.Mining.Ledger);
            }
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public async Task StartupAndButtonReadTheSameTenModulesAndAllDivisions()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var chars=new CharacterStore(db);
            var http=new Api();
            using var esi=new EsiClient("tests/1.0",http);
            var auth=new SsoAuthService(new AppConfig(),db);
            var session=new CorporationSession(db,chars,new(esi,auth,db,chars),esi,new(esi,auth,new(db),chars));
            void Add(int id,int corp,string token,string scopes,bool login=true)
            {
                chars.UpsertCharacter(new(id,"P"+id,corp,"Test",0,0,id==1?"""{"roles":["Director"]}""":"[]",0,0,1));
                db.SaveToken(new(id,"P"+id,scopes,TokenProtector.Protect("test"),TokenProtector.Protect(token),
                    DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),!login));
            }
            var full=string.Join(" ",CorporationRead.Full.Select(x=>x.Scope));
            Add(1,999,"director",full);
            Add(2,999,"second",full);
            Add(3,1000,"jobs",CorporationRead.Jobs.Scope);
            Add(4,1001,"personal","publicData");
            Add(5,1002,"expired",full,false);
            var summary=await session.RefreshAllAsync(new Progress<(string,double)>(),default);
            Assert.Contains("11/11",summary);
            Assert.Equal(2,http.Requests.Count(x=>x.Path.EndsWith("/industry/jobs/")));
            Assert.Single(http.Requests,x=>x.Reader=="jobs");
            Assert.DoesNotContain(http.Requests,x=>x.Reader is "second" or "personal" or "expired");
            var shot=session.Find(999,1)!;
            Assert.Equal(7,shot.Wallet.Count);
            for(int i=1;i<=7;i++)
            {
                Assert.Single(http.Requests,x=>x.Path==$"/corporations/999/wallets/{i}/journal/");
                Assert.Equal(i==1?2:1,http.Requests.Count(x=>x.Path==$"/corporations/999/wallets/{i}/transactions/"));
            }
            Assert.Equal(42,Assert.Single(shot.Wallet[1].Transactions).TransactionId);
            Assert.Equal("生产",shot.Divisions!.WalletName(1));
            Assert.Single(shot.Contracts!.Items);
            Assert.Equal(100,Assert.Single(shot.Mining!.Ledger[17]).Quantity);
            Assert.Equal("P2",shot.Mining.Names![2]);
            Assert.Empty(shot.Projects!);
            Assert.Empty(shot.Freelance!);
            Assert.Null(session.Find(999,2));
            var paths=http.Requests.Where(x=>x.Reader=="director").Select(x=>x.Path).Order().ToArray();
            http.Requests.Clear();
            var result=await session.RefreshAsync(999,1,null,default);
            Assert.Equal(10,result.Updated);
            Assert.Empty(result.Warnings);
            Assert.Equal(paths,http.Requests.Select(x=>x.Path).Order().ToArray());
            http.Requests.Clear();
            http.Deny=true;
            Assert.Contains("11/11",await session.RefreshAllAsync(new Progress<(string,double)>(),default));
            Assert.Equal("/corporations/999/contracts/",Assert.Single(http.Requests,x=>x.Reader=="second").Path);
            Assert.Null(shot.Contracts);
            Assert.NotNull(session.Find(999,2)!.Contracts);
            http.Deny=false;
            http.Fail=true;
            var old=shot.Projects;
            var partial=await session.RefreshAsync(999,1,null,default);
            Assert.Equal(9,partial.Updated);
            Assert.Contains("军团项目",Assert.Single(partial.Warnings));
            Assert.Same(old,shot.Projects);
            http.Fail=false;
            http.BadDivision=true;
            var last=shot.Wallet[2];
            var other=shot.Wallet[7];
            Assert.Equal(9,(await session.RefreshAsync(999,1,null,default)).Updated);
            Assert.Same(last,shot.Wallet[2]);
            Assert.NotSame(other,shot.Wallet[7]);
            session.SignOut(1);
            Assert.Null(session.Find(999,1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>session.RefreshAllAsync(new Progress<(string,double)>(),new(true)));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>session.RefreshAsync(1000,1,null,default));
        }
        finally{dir.Delete(true);}
    }
}
