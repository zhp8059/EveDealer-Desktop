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
        Assert.Contains("上限",Assert.Single(result.Issues));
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
        Pilot Pilot(int i)=>new(i,i,0,587,2);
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
            Assert.Equal(15,BattleSnapshot.Read<BattleSnapshot>(temp).Kills.Length);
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
