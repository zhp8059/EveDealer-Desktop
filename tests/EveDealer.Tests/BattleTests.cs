using System.Net;
using System.Text.Json;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Tests;

public class BattleTests
{
    static readonly DateTimeOffset Start=new(2025,12,22,0,0,0,TimeSpan.Zero);
    static readonly BattleScope Scope=new([1],Start,Start.AddDays(30));
    static readonly string Hash=new('a',40);
    static object Row(int id,DateTimeOffset at,int system=1,string? hash=null)=>new
        {killmail_id=id,killmail_time=at,solar_system_id=system,zkb=new{hash=hash??Hash,totalValue=100.5m}};
    sealed class Pages(Func<Uri,string> get):HttpMessageHandler
    {
        public List<string> Paths=[];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var u=request.RequestUri!;
            Assert.Equal("https",u.Scheme);Assert.Equal("zkillboard.com",u.Host);
            Assert.Null(request.Headers.Authorization);Assert.False(request.Headers.Contains("Cookie"));
            Assert.Empty(u.Query);Assert.NotEmpty(request.Headers.UserAgent);
            Paths.Add(u.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(get(u))});
        }
    }
    sealed class Official:IEsiClient
    {
        public int Requests;
        public HttpClient RawHttpClient=>throw new NotSupportedException();
        public void Dispose(){}
        public Task<EsiResponse> PostAsync(string path,object payload,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<EsiResponse> GetAsync(string path,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        {
            Interlocked.Increment(ref Requests);
            Assert.Null(bearerToken);
            string json;
            if(path=="/wars/12/killmails/")json=JsonSerializer.Serialize(new[]{new{killmail_id=1,killmail_hash=Hash}});
            else
            {
                int id=int.Parse(path.Split('/')[2]);
                Assert.Equal($"/killmails/{id}/{Hash}/",path);
                if(id==4)throw new EsiHttpException(HttpStatusCode.NotFound,"404");
                json=JsonSerializer.Serialize(new{killmail_id=id,killmail_time=Start,solar_system_id=1,victim=new{ship_type_id=587},attackers=Array.Empty<object>()});
            }
            return Task.FromResult(new EsiResponse(HttpStatusCode.OK,json,1,null,null,null,null));
        }
    }

    [Fact]
    public async Task CrossYearPublicIndexIsExplicitDeduplicatedAndBounded()
    {
        var response=JsonSerializer.Serialize(new[]{Row(1,Start),Row(1,Start),Row(2,Scope.To),Row(3,Start,2),
            Row(4,Start),Row(5,Start,1,"bad"),Row(6,Start),Row(6,Start,1,new string('b',40)),Row(7,Start.AddDays(1))});
        var pages=new Pages(u=>u.AbsolutePath.Contains("/2025/")?response:"[]");
        using var kb=new KillboardIndex(pages,TimeSpan.Zero);
        using var client=new Official();
        var importer=new BattleImport(client);
        var data=await importer.Import(Scope,null,0,null,null,default,kb);
        Assert.Equal(["/api/solarSystemID/1/year/2025/month/12/page/1/","/api/solarSystemID/1/year/2026/month/1/page/1/"],pages.Paths);
        var only=Assert.Single(data.Kills);
        Assert.Null(only.Position);Assert.Equal(100.5m,only.Value);
        Assert.Equal(4,data.Failed);Assert.Equal(3,client.Requests);
        var war=await importer.Import(Scope,null,12,data,null,default);
        Assert.Null(Assert.Single(war.Kills).Value);
        Assert.Equal(4,client.Requests);
        Assert.Throws<ArgumentException>(()=>(Scope with{To=Start.AddDays(32)}).Check());
        Assert.Throws<ArgumentException>(()=>(Scope with{Systems=Enumerable.Range(1,17).ToArray()}).Check());
    }

    [Fact]
    public async Task FullPage100IsIncompleteAndCancelStops()
    {
        var full=JsonSerializer.Serialize(Enumerable.Repeat(Row(1,Start),200));
        var pages=new Pages(_=>full);
        using var kb=new KillboardIndex(pages,TimeSpan.Zero);
        using var client=new Official();
        var importer=new BattleImport(client);
        var result=await importer.Import(Scope with{To=Start.AddDays(1)},null,0,null,null,default,kb);
        Assert.Equal(100,pages.Paths.Count);Assert.Equal(1,result.Failed);
        Assert.Contains("SourceLimitReached",Assert.Single(result.Issues));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>importer.Import(Scope,null,0,null,null,new(true),kb));
        Assert.Equal(100,pages.Paths.Count);
    }

    [Fact]
    public async Task InvalidPagesAndOversizeFilesNeverStartDetailRequests()
    {
        using var client=new Official();
        var importer=new BattleImport(client);
        using var kb=new KillboardIndex(new Pages(_=>"<html>"),TimeSpan.Zero);
        await Assert.ThrowsAsync<InvalidDataException>(()=>importer.Import(Scope,null,0,null,null,default,kb));
        string temp=Path.GetTempFileName();
        try
        {
            File.WriteAllText(temp,JsonSerializer.Serialize(Enumerable.Range(1,10001).Select(i=>Row(i,Start))));
            await Assert.ThrowsAsync<InvalidDataException>(()=>importer.Import(Scope,temp,0,null,null,default));
            Assert.Equal(0,client.Requests);
            File.WriteAllText(temp,JsonSerializer.Serialize(new[]{Row(1,Start)}));
            var data=await importer.Import(Scope,temp,0,null,null,default);
            Assert.Single(data.Kills);Assert.Equal(1,client.Requests);
        }
        finally{File.Delete(temp);}
    }

    [Fact]
    public void SideLimitsOverridesAtomicStorageAndCursor()
    {
        Pilot Pilot(int i)=>new(i,i,100+i,587,2);
        var kills=(from i in Enumerable.Range(1,6) from j in Enumerable.Range(i+1,6-i)
            select new Loss(i*100+j,Hash,Start,1,null,Pilot(i),null,[Pilot(j)])).ToArray();
        var data=new BattleSnapshot(1,Guid.NewGuid(),Scope,"测试",kills,0,[],[]);
        var sides=BattleSides.Infer(data);
        Assert.Equal(5,sides.Auto.Count);
        Assert.Equal(5,sides.Auto.Values.Distinct().Count());
        var sample=kills[0] with{Attackers=[Pilot(2),Pilot(3)]};
        var team=BattleSides.Infer(data with{Kills=[sample]});
        Assert.Equal(team.Side(Pilot(2).Org),team.Side(Pilot(3).Org));
        Assert.NotEqual(team.Side(sample),team.Side(Pilot(2).Org));
        var npc=BattleSides.Infer(data with{Kills=[sample with{Attackers=[Pilot(0)]}]});
        Assert.Empty(npc.Auto);
        sides.Manual[sample.Victim.Org]=4;
        Assert.Equal(4,sides.Side(sample));
        sides.Overrides[sample.Id]=0;
        Assert.Equal(0,sides.Side(sample));
        var temp=Path.GetTempFileName();
        try
        {
            BattleSnapshot.Write(temp,data);
            Assert.ThrowsAny<OperationCanceledException>(()=>BattleSnapshot.Write(temp,sides,new(true)));
            Assert.ThrowsAny<OperationCanceledException>(()=>BattleSnapshot.Read<BattleSnapshot>(temp,new(true)));
            Assert.Equal(15,BattleSnapshot.Read<BattleSnapshot>(temp).Kills.Length);
            Assert.Throws<InvalidDataException>(()=>(data with{Kills=[null!]}).Validate());
            Assert.Throws<InvalidDataException>(()=>(data with{Kills=[kills[0] with{Attackers=null!}]}).Validate());
            Assert.Throws<InvalidDataException>(()=>(sides with{Auto=null!}).Check(data.Id));
            BattleSnapshot.Write(temp,sides);
            var read=BattleSnapshot.Read<BattleSides>(temp);
            read.Check(data.Id);
            Assert.Equal(0,read.Side(sample));
            read.Overrides[sample.Id]=6;Assert.Throws<InvalidDataException>(()=>read.Check(data.Id));
        }
        finally{File.Delete(temp);}
        var timeline=new LossTimeline(Enumerable.Range(0,10000).Select(i=>sample with{Id=i+1,Time=Start.AddSeconds(i/2),Value=i%2==0?25m:null}).ToArray());
        Assert.Equal(0,timeline.CountAt(Start.AddTicks(-1)));Assert.Equal(2,timeline.CountAt(Start));
        Assert.Equal(10000,timeline.MissingPosition);Assert.Equal(125000m,timeline.Values[^1]);
        Assert.Equal(5000,timeline.Known[^1]);
    }

    const string BrId="0123456789abcdef01234567";
    const string BrUrl="https://br.evetools.org/br/"+BrId;

    sealed class ReportHandler(string body,string endpoint="https://br.evetools.org/newapi/br/composition/"+BrId,string? detail=null):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get,request.Method);
            bool data=detail!=null && request.RequestUri!.AbsoluteUri=="https://warbeacon.net/api/killmail/1";
            if(!data)Assert.Equal(endpoint,request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(data?detail!:body)});
        }
    }

    [Fact]
    public async Task ScersUsesSavedTeamsOffsetTimeAndInclusiveEnd()
    {
        const string id="6a24ac31d289f314";
        var at=Start.ToOffset(TimeSpan.FromHours(8));
        var json=JsonSerializer.Serialize(new{hash=id,team_ids=new[]{"A","B"},org_team_map=new Dictionary<string,string>{{"22","B"}},
            report=new{systems=new[]{new{system_id=1,start_time=at,end_time=at}},kill_count=1,
                teams=new[]{new{members=new[]{new{org_id=22}}}},
                killmails=new[]{new{killmail_id=1,killmail_hash=Hash,solar_system_id=1,killmail_time=at,zkb_value=42.5m}}}});
        var url="https://br.scers.cn/s/"+id;
        var handler=new ReportHandler(json,"https://scit.scers.cn:45161/api/public/battle_reports/share/"+id+"?lang=zh");
        var report=await EveToolsReport.Fetch(url,handler,default);
        Assert.Equal(2,report.Teams[22]);
        Assert.Equal(TimeSpan.Zero,report.Scope.From.Offset);
        using var esi=new Official();
        var data=await new BattleImport(esi).Import(report.Scope,null,0,null,null,default,report:report);
        Assert.Equal(42.5m,Assert.Single(data.Kills).Value);
        Assert.StartsWith("SCERS",data.Source);
        string file=Path.GetTempFileName();
        try
        {
            BattleSnapshot.Write(file,data with{Names=new(){{1,new string('x',6000)}}});
            var scope=BattleSnapshot.ReadScope(file);
            Assert.Equal(Start,scope.From);
            Assert.True(scope.Includes(1,Start));
            Assert.Equal(1,Assert.Single(scope.Systems));
        }
        finally {File.Delete(file);}
        Assert.Throws<ArgumentException>(()=>EveToolsReport.IdFromLink(url+"?redirect=1"));
        Assert.Throws<ArgumentException>(()=>EveToolsReport.IdFromLink(url.Replace(".cn/",".cn.other/")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WarBeaconOnlyUsesMatchingPublicKillmailDetails(bool match)
    {
        const string uuid="5bf0c81b-43e5-47f2-9008-62c1cee3a92f";
        var json=JsonSerializer.Serialize(new{success=true,data=new{uuid,
            locations=new[]{new{id=1,startTime=Start,endTime=Start.AddHours(1)}},
            killmails=new[]{new{killmail_id=1,solar_system_id=1,killmail_time=Start,total_value=145}},
            teams=new[]{new{alliance_456=2}}}});
        var mail=JsonSerializer.Serialize(new{success=true,data=Row(match?1:2,Start)});
        var handler=new ReportHandler(json,"https://warbeacon.net/api/br/report/"+uuid,mail);
        var url="https://warbeacon.net/br/report/"+uuid;
        var report=await EveToolsReport.Fetch(url,handler,default);
        Assert.Equal(1,report.Teams[456]);
        Assert.Equal(match?0:1,report.Rejected);
        if(match)
        {
            using var esi=new Official();
            var data=await new BattleImport(esi).Import(report.Scope,null,0,null,null,default,report:report);
            Assert.Equal(145m,Assert.Single(data.Kills).Value);
            Assert.StartsWith("WarBeacon",data.Source);
            var cached=await EveToolsReport.Fetch(url,new ReportHandler(json,"https://warbeacon.net/api/br/report/"+uuid),default,cache:data);
            Assert.Equal(Hash,Assert.Single(cached.Records).Hash);
        }
        else Assert.Empty(report.Records);
        Assert.Throws<ArgumentException>(()=>EveToolsReport.IdFromLink(url+"/edit"));
        Assert.Throws<ArgumentException>(()=>EveToolsReport.IdFromLink(url.Replace("https:","http:")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicReportChecksEveryMailAndKeepsGroups(bool compact)
    {
        var t=Start.ToUnixTimeSeconds();
        object record=compact?new{id=1,sys=1,hash=Hash,time=t,sumV=12.5}:new{id=1,system=1,hash=Hash,time=t*1000,totalValue=12.5};
        var json=JsonSerializer.Serialize(new{status="success",id=BrId,teams=new[]{new[]{"100"},new[]{"101"}},
            relateds=new[]{new{systemID=1,start=t,end=t+60,kms=new[]{record,record}}}});
        var report=await EveToolsReport.Fetch(BrUrl+"/",new ReportHandler(json),default);
        var client=new Official();
        var result=await new BattleImport(client).Import(report.Scope,null,0,null,null,default,report:report);
        Assert.Equal(1,client.Requests);
        var loss=Assert.Single(result.Kills);
        Assert.Equal(12.5m,loss.Value);
        Assert.Equal(Start,result.Scope.From);
        Assert.Equal(Start.AddMinutes(1),result.Scope.To);
        var withOrgs=result with{Kills=[loss with{Victim=new(1,5,100,587,33),Attackers=[new(2,101,0,621,33),new(3,200,101,621,0)]}]};
        var sides=report.Group(withOrgs);
        Assert.Equal(1,sides.Side(withOrgs.Kills[0]));
        Assert.Equal(2,sides.Side("联盟 #101"));
        Assert.DoesNotContain("军团 #101",sides.Manual.Keys);
        sides.Manual["军团 #101"]=2;
        Assert.Equal(0,sides.Side("军团 #101"));
        Assert.Equal("",withOrgs.Kills[0].Attackers[0].Org);
    }

    [Fact]
    public async Task ReportRequiresExactPublicLinkAndMatchingId()
    {
        foreach(var s in new[]{BrUrl+"?x=1",BrUrl+"#other",BrUrl+"/edit",BrUrl.Replace("https:","http:"),
            BrUrl.Replace(".org/",".org.example/"),BrUrl.Replace(".org/",".org@elsewhere/"),BrUrl[..^1]})
            Assert.Throws<ArgumentException>(()=>EveToolsReport.IdFromLink(s));
        await Assert.ThrowsAsync<InvalidDataException>(()=>EveToolsReport.Fetch(BrUrl,new ReportHandler(
            """{"status":"success","id":"abc","relateds":[{}]}"""),default));
    }

    [Fact]
    public void DamagePilotAndCompositionReconcileWithoutCountingShipsAsCharacters()
    {
        Pilot target=new(1,201,101,587,80);
        Pilot shooter=new(2,202,102,621,45,true);
        Loss a=new(1,Hash,Start,1,100,target,null,[shooter,shooter with{Damage=5,FinalBlow=false},new(0,0,0,0,30,false)]);
        Loss b=new(2,Hash,Start.AddMinutes(2),1,null,target with{Character=0,Damage=50},null,[shooter with{Ship=638,Damage=50}]);
        var sides=new BattleSides(1,Guid.NewGuid(),[],new(){{target.Org,1},{shooter.Org,2}},new(){{2,3}},["?","A","B","C","D","E"]);
        var report=new BattleReports([a,b],sides);
        Assert.Equal(2,report.People.Count);
        Assert.Equal(2,report.People[2].Participations);
        Assert.Equal(2,report.People[2].Ships.Count);
        Assert.Equal(100,report.Teams[2].Dealt);
        Assert.Equal(50,report.Damage[(2,3)].Dealt);
        Assert.Equal(30,report.Damage[(-1,1)].Dealt);
        Assert.Equal(130,report.Total.Taken);
        Assert.Equal(report.Total.Taken,report.Total.Dealt);
        Assert.Equal(2,report.Total.Finals);
        Assert.Equal(1,report.Total.Priced);
        Assert.Equal(2,report.Fleet.Values.Sum(r=>r.Losses));
        Assert.Empty(report.Fleet[(3,587)].Pilots);
        Assert.Single(new BattleReports([a],sides).People[2].Ships);
        Assert.Empty(new BattleReports([],sides).People);
    }

    [Fact]
    public void MissingDamageAndFinalBlowStayUnknown()
    {
        var loss=new Loss(1,Hash,Start,1,null,new(1,3,4,5,0,DamageKnown:false),null,[new(7,8,9,10,0,DamageKnown:false)]);
        var report=new BattleReports([loss],new(1,Guid.NewGuid(),[],[],[],["?","A","B","C","D","E"]));
        Assert.Equal(1,report.Total.MissingIn);
        Assert.Equal(1,report.Total.MissingOut);
        Assert.Equal(1,report.Total.UnknownFinals);
    }

    [Fact]
    public async Task EsiRejectsNonLocalPathsBeforeSending()
    {
        using var client=new EsiClient("test/1.0");
        foreach(var path in new[]{"https://example.invalid","//example.invalid",@"\example.invalid"})
        {
            await Assert.ThrowsAsync<ArgumentException>(()=>client.GetAsync(path,bearerToken:"sample"));
            await Assert.ThrowsAsync<ArgumentException>(()=>client.PostAsync(path,new{},bearerToken:"sample"));
        }
        Assert.Equal(144,AppraisalService.VolumeFreight(12,12));
        Assert.Throws<ArgumentOutOfRangeException>(()=>AppraisalService.VolumeFreight(-1,12));
    }
}
