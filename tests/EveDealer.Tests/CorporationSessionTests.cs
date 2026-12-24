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
    sealed class Api:HttpMessageHandler
    {
        public readonly ConcurrentBag<(string Path,string Reader)> Requests=[];
        public bool Deny,Fail,BadDivision;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var path=request.RequestUri!.AbsolutePath.Replace("/latest/","/");
            var reader=request.Headers.Authorization!.Parameter!;
            Requests.Add((path,reader));
            var status=HttpStatusCode.OK;
            string json=path switch
            {
                "/corporations/999/wallets/1/transactions/" when !request.RequestUri.Query.Contains("from_id=42")=>
                    """[{"transaction_id":42,"date":"2026-01-01T10:00:00Z","type_id":34,"quantity":1,"is_buy":true,"unit_price":10}]""",
                "/corporations/999/wallets/"=>"""[{"division":1,"balance":9000}]""",
                "/corporations/999/divisions/"=>"""{"wallet":[{"division":1,"name":"生产"}]}""",
                "/corporations/999/contracts/"=>"""[{"contract_id":1,"status":"outstanding","type":"auction"}]""",
                "/corporations/999/projects"=>"""{"projects":[]}""",
                "/corporations/999/freelance-jobs"=>"""{"freelance_jobs":[]}""",
                "/corporation/999/mining/observers/"=>"""[{"observer_id":17}]""",
                "/corporation/999/mining/observers/17/"=>"""[{"character_id":2,"type_id":34,"quantity":100}]""",
                _=>"[]"
            };
            if(BadDivision && path.EndsWith("/wallets/2/journal/"))status=HttpStatusCode.BadRequest;
            if(Deny && path.EndsWith("/contracts/") && reader=="director")status=HttpStatusCode.Forbidden;
            if(Fail && path.EndsWith("/projects"))status=HttpStatusCode.BadRequest;
            var response=new HttpResponseMessage(status){Content=new StringContent(json)};
            response.Headers.Add("X-Pages","1");
            return Task.FromResult(response);
        }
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
