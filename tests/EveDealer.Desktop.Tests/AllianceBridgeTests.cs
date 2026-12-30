using System.IO;
using System.Net;
using System.Net.Http;
using Dealer.TQ;
using EveDealer.Desktop.Services;
using MaoshaPort.Starmap;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class AllianceBridgeTests
{
    sealed class EsiStub(bool reciprocal) : HttpMessageHandler
    {
        internal readonly List<string> Seen=[];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            Assert.Equal("esi.evetech.net",req.RequestUri!.Host);
            var path=req.RequestUri.PathAndQuery;
            Assert.Equal(HttpMethod.Get,req.Method);
            Assert.Equal(path!="/alliances/99",req.Headers.Authorization!=null);
            Seen.Add(path);
            var data=path switch
            {
                "/alliances/99"=>"""{"name":"Test Alliance","ticker":"FIX"}""",
                "/characters/7/search?categories=structure&search=a-b&strict=false"=>"""{"structure":[41,41,42,43,44,45]}""",
                "/characters/7/search?categories=structure&search=b-c&strict=false"=>"""{"structure":[42]}""",
                "/universe/structures/41"=>"""{"solar_system_id":1,"type_id":35841,"name":"A-B » B-C - Alpha"}""",
                "/universe/structures/42"=>reciprocal?"""{"solar_system_id":2,"type_id":35841,"name":"B-C » A-B - Beta"}""":"""{"solar_system_id":2,"type_id":35841,"name":"B-C » C-D - Outside"}""",
                "/universe/structures/43"=>"""{"solar_system_id":1,"type_id":35840,"name":"A-B » B-C - Fake"}""",
                "/universe/structures/44"=>"""{"solar_system_id":3,"type_id":35841,"name":"B-C » A-B"}""",
                "/universe/structures/45"=>"",
                _=>throw new Exception(path)
            };
            return Task.FromResult(new HttpResponseMessage(data==""?HttpStatusCode.Forbidden:HttpStatusCode.OK){Content=new StringContent(data)});
        }
    }

    [Theory, InlineData(true,true), InlineData(true,false), InlineData(false,false)]
    public async Task CurrentAllianceAndVisibleReciprocalEndpointsOnly(bool allied,bool reciprocal)
    {
        var fake=new EsiStub(reciprocal);
        using var esi=new Esi(fake);
        var c=new Context(new Catalog(),esi,new(7,123,(scope,_)=>{
            Assert.True(scope is AllianceBridges.DetailScope or AllianceBridges.SearchScope);
            return Task.FromResult("fixture");
        }));
        var map=new StarmapIndex(new(){Systems=[new(){Id=1,Name=new(){En="A-B"},Security=-.5,Position=[1,0,0]},new(){Id=2,Name=new(){En="B-C"},Security=-.2,Position=[2,0,0]},new(){Id=3,Name=new(){En="C-D"},Security=-.4,Position=[3,0,0]}]});
        PublicIntel.Map claims=new([new(1,new(new(99,null,true),null,false)),new(2,new(new(99,null),null,false)),new(3,new(new(11,null),null,false))]);
        var previews=new List<AllianceBridges.Result>();
        var scan=AllianceBridges.Read(c,map,claims,1,2,_=>{},default,previews.Add,allied?new(7,99,"P7"):null);
        if(!allied){await Assert.ThrowsAsync<InvalidDataException>(()=>scan);Assert.Empty(fake.Seen);return;}
        var found=await scan;
        Assert.Equal(2,found.Systems);Assert.Equal(1,found.Capital);Assert.Equal(1,found.Denied);
        Assert.Equal(reciprocal?1:0,found.Pairs.Length);
        Assert.Equal(reciprocal?1:3,found.Unresolved);
        Assert.Equal(8,fake.Seen.Count);
        Assert.Equal("P7 · Test Alliance [FIX] #99",found.Label);
        Assert.Equal(reciprocal?1:0,previews.LastOrDefault()?.Pairs.Length??0);
        Assert.Equal(3,found.Checks.Length);
        var repeat=await AllianceBridges.Read(c,map,claims,1,2,_=>{},default,null,new(7,99,"P7"));
        Assert.Equal(0,repeat.Searches);Assert.Equal(1,repeat.Details);Assert.Equal(found.Pairs.Length,repeat.Pairs.Length);
        var border=new PublicIntel.Map([claims.solar_systems[0]]);
        var local=await AllianceBridges.Read(c,map,border,1,2,_=>{},default,null,new(7,99,"P7"));
        Assert.Empty(local.Pairs);Assert.Contains(local.Checks,x=>x.核对.Contains("跨主权"));
        var cross=await AllianceBridges.Read(c,map,border,1,2,_=>{},default,null,new(7,99,"P7"),true);
        Assert.Equal(reciprocal?1:0,cross.Pairs.Length);
        Assert.Empty(c.List<int>("ansiblex-links"));
    }
    [Theory, InlineData(true), InlineData(false)]
    public async Task EndpointSearchSkipsAllianceAndChecksBothSides(bool reciprocal)
    {
        var fake=new EsiStub(reciprocal);
        using var esi=new Esi(fake);
        var c=new Context(new Catalog(),esi,new(7,123,(_,_)=>Task.FromResult("fixture")));
        var map=new StarmapIndex(new(){Systems=[new(){Id=1,Name=new(){En="A-B"},Security=-.5,Position=[1,0,0]},new(){Id=2,Name=new(){En="B-C"},Security=-.2,Position=[2,0,0]},new(){Id=3,Name=new(){En="C-D"},Security=-.4,Position=[3,0,0]}]});
        var result=await AllianceBridges.Read(c,map,null,1,null,_=>{},default);
        Assert.Equal(0,result.Alliance);
        Assert.Equal(2,result.Systems);
        Assert.Equal(reciprocal?1:0,result.Pairs.Length);
        Assert.DoesNotContain("/characters/7",fake.Seen);
        Assert.Contains(fake.Seen,x=>x.Contains("search=b-c"));
        Assert.DoesNotContain(fake.Seen,x=>x.Contains("search=c-d"));
        await Assert.ThrowsAsync<InvalidDataException>(()=>AllianceBridges.Read(c,map,null,null,null,_=>{},default));
    }

    [Fact] public void AllianceBelongsToTheActivePilot()
    {
        Assert.Throws<InvalidDataException>(()=>AllianceBridges.Resolve(7,"P",[new(8,99)]));
        Assert.Throws<InvalidDataException>(()=>AllianceBridges.Resolve(7,"P",[new(7)]));
        Assert.Throws<InvalidDataException>(()=>AllianceBridges.Resolve(7,"P",[new(7,99),new(7,88)]));
        Assert.Equal(99,AllianceBridges.Resolve(7,"P",[new(7,99)]).Alliance);
    }

    sealed class Populated(int reply) : HttpMessageHandler
    {
        public string? State;
        public string? Service;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct){
            var path=req.RequestUri!.AbsolutePath;
            object body;
            if(path=="/alliances/99")body=new {name="Fixture",ticker="TEST"};
            else if(path=="/corporations/123/structures"){
                if(State==null)return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                body=new[]{new {structure_id=1,type_id=35841,system_id=1,state=State,state_timer_end=DateTimeOffset.UtcNow.AddHours(2),
                    services=Service==null?null:new[]{new {name="Jump",state=Service}}}};
            }
            else if(path.EndsWith("/search")){
                var key=Uri.UnescapeDataString(req.RequestUri.Query).Split("&search=")[1].Split('&')[0];
                if(key==" » " || key=="» a"){
                    if(reply==400)return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
                    body=new {structure=reply==19?Enumerable.Range(1,18).Except([14,16,18]):Enumerable.Range(1,reply)};
                }else{
                    int i=int.Parse(key[2..]);
                    int[] pair=i<=18?[i,i%2==0?i-1:i+1]:[];
                    body=new {structure=Enumerable.Range(i*100,12).Concat(pair).Append(i*100)};
                }
            }else{
                int i=int.Parse(path.Split('/').Last());
                body=i<=18?new {type_id=35841,solar_system_id=i,name=$"A-{i:000} » A-{(i%2==0?i-1:i+1):000}"}:
                    new {type_id=35840,solar_system_id=i/100,name="Station"};
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(System.Text.Json.JsonSerializer.Serialize(body))});
        }
    }
    [Theory,InlineData(18),InlineData(19),InlineData(17),InlineData(0),InlineData(400),InlineData(500)]
    public async Task DenseSystemsPreviewBeforeCompletion(int reply)
    {
        using var esi=new Esi(new Populated(reply));
        Context Create()=>new(new Catalog(),esi,new(7,123,(_,_)=>Task.FromResult("fixture")));
        var ids=Enumerable.Range(1,36).ToArray();
        var index=new StarmapIndex(new(){Systems=ids.Select(i=>new StarSystem{Id=i,Name=new(){En=$"A-{i:000}"},Security=-.2,Position=[i,0,0]}).ToList()});
        var claims=new PublicIntel.Map(ids.Select(i=>new PublicIntel.SystemClaim(i,new(new(99,null),null,false))).ToArray());
        var pilot=AllianceBridges.Resolve(7,"模拟角色",[new(7,99)]);
        var cold=Create();
        var previews=new List<AllianceBridges.Result>();
        Task<AllianceBridges.Result> Run(Context c,bool fast)=>AllianceBridges.Read(c,index,claims,1,2,_=>{},default,previews.Add,pilot,fast:fast);
        var quick=await Run(cold,true);
        Assert.Equal(reply==17?new[]{3,6,8,9}:new[]{3,6,9},previews.Select(x=>x.Pairs.Length));
        Assert.Equal(9,quick.Pairs.Length);
        Assert.Equal(18,quick.Details);Assert.Equal(reply==18?1:reply==17?3:reply==19?7:38,quick.Searches);
        var warm=Create();warm.Restore(cold.Snapshot());
        var resume=await Run(warm,true);
        Assert.Equal(0,resume.Details);Assert.Equal(quick.Pairs,resume.Pairs);
        var slow=await Run(Create(),false);
        Assert.Equal(450,slow.Details);Assert.Equal(36,slow.Searches);
        Assert.Equal(quick.Pairs,slow.Pairs);
        await Assert.ThrowsAsync<ArgumentException>(()=>esi.Read<object>("characters/8/search?categories=structure&search=%C2%BB%20a&strict=false",default,cold.Active,AllianceBridges.SearchScope));
        if(reply==18 && Environment.GetEnvironmentVariable("TQ_TEST_SHOTS") is string dir){
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir,"密集跳桥.txt"),$"模拟 36 星系，同首字母，432 座普通设施、18 座跳桥、重复 ID。仅统计授权请求。\n逐星深查 {slow.Searches} 搜索 + {slow.Details} 详情\n桥名快查 {quick.Searches} 搜索 + {quick.Details} 详情\n缓存 {resume.Searches} 搜索 + {resume.Details} 详情\n首批 {previews[0].Pairs.Length} 对上图，最终 {quick.Pairs.Length} 对，结果与深查一致。");
        }
    }

    [Fact] public async Task RefreshChecksOwnersAndWithdrawsUnavailableLinks()
    {
        var fake=new Populated(18);
        using var esi=new Esi(fake);
        var c=new Context(new Catalog(),esi,new(7,123,(_,_)=>Task.FromResult("fixture")));
        var ids=Enumerable.Range(1,18).ToArray();
        var index=new StarmapIndex(new(){Systems=ids.Select(i=>new StarSystem{Id=i,Name=new(){En=$"A-{i:000}"},Security=-.2,Position=[i,0,0]}).ToList()});
        var claims=new PublicIntel.Map(ids.Select(i=>new PublicIntel.SystemClaim(i,new(new(99,null),null,false))).ToArray());
        Task<AllianceBridges.Result> Run()=>AllianceBridges.Read(c,index,claims,1,2,_=>{},default,null,new(7,99,"Test"),fast:true,corp:true);
        var acl=await Run();
        Assert.Equal(9,acl.Pairs.Length);Assert.Contains("未知",acl.Health);
        foreach(var state in new[]{"armor_reinforce","hull_reinforce","unanchored"}){
            fake.State=state;var next=await Run();
            Assert.Equal(8,next.Pairs.Length);Assert.DoesNotContain(next.Pairs,x=>x.A==2||x.B==2);
            Assert.Contains(1L,next.Unavailable.Keys);Assert.DoesNotContain(next.Pairs,x=>x.A==1||x.B==1);
            Assert.Contains(next.Checks,x=>x.核对.Contains(state=="unanchored"?"拆除":"增强"));
        }
        fake.State="shield_vulnerable";fake.Service="offline";Assert.Equal(8,(await Run()).Pairs.Length);
        fake.Service="online";Assert.Equal(9,(await Run()).Pairs.Length);
    }

    sealed class Irregular(bool fallback=false) : HttpMessageHandler
    {
        public readonly TaskCompletionSource Slow=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<int> Details=[];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct){
            string path=req.RequestUri!.AbsolutePath;
            object body;
            if(path=="/alliances/99")body=new {name="Fixture",ticker="TEST"};
            else if(path=="/corporations/123/structures")body=new[]{11,12}.Select(i=>new{structure_id=i,system_id=i,type_id=35841,state="shield_vulnerable",name=$"A-{i:000} » A-{23-i:000}"});
            else if(path.EndsWith("/search")){
                string key=Uri.UnescapeDataString(req.RequestUri.Query).Split("&search=")[1].Split('&')[0];
                body=new {structure=!fallback?Enumerable.Range(1,12):key==" » "?[]:Enumerable.Range(1,12).Where(i=>key[2]=='a'+(i%2==1?i:i-2))};
            }
            else{
                int i=int.Parse(path.Split('/').Last());
                lock(Details)Details.Add(i);
                if(i==1)await Slow.Task.WaitAsync(TimeSpan.FromSeconds(4),ct);
                else await Task.Delay(10,ct);
                string Star(int n)=>fallback?$"{(char)('A'+n-1)}-{n:000}":$"A-{n:000}";
                body=new {type_id=35841,solar_system_id=i,name=$"{Star(i)} » {Star(i%2==0?i-1:i+1)}"};
            }
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(System.Text.Json.JsonSerializer.Serialize(body))};
        }
    }
    [Fact] public async Task SlowDetailDoesNotBlockFollowingPairsAndAuthorizedNamesAreUsedOnce()
    {
        var handler=new Irregular();
        using var esi=new Esi(handler);
        var c=new Context(new Catalog(),esi,new(7,123,(_,_)=>Task.FromResult("fixture")));
        var ids=Enumerable.Range(1,12).ToArray();
        var index=new StarmapIndex(new(){Systems=ids.Select(i=>new StarSystem{Id=i,Name=new(){En=$"A-{i:000}"},Security=-.2,Position=[i,0,0]}).ToList()});
        var claims=new PublicIntel.Map(ids.Select(i=>new PublicIntel.SystemClaim(i,new(new(99,null),null,false))).ToArray());
        var log=new List<string>();
        var all=await AllianceBridges.Read(c,index,claims,1,2,_=>{},default,x=>{
            log.Add($"配对 {x.Pairs.Length} · 搜索 {x.Searches} · 详情 {x.Details} · 首端等待 {!handler.Slow.Task.IsCompleted}");
            if(x.Pairs.Any(p=>p.A==9 && p.B==10))handler.Slow.TrySetResult();
        },new(7,99,"模拟角色"),fast:true,corp:true);
        Assert.StartsWith("配对 1 · 搜索 0 · 详情 0",log[0]);
        Assert.Equal(6,all.Pairs.Length);
        Assert.Equal(10,all.Details);Assert.Equal(Enumerable.Range(1,10),handler.Details.OrderBy(x=>x));
        Assert.True(handler.Slow.Task.IsCompleted);
        if(Environment.GetEnvironmentVariable("TQ_TEST_SHOTS") is string dir){
            Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir,"慢端验证.txt"),new[]{"隔离模拟，军团列表有两端。故意让 1 号详情等到 9 和 10 配对后才返回。其余详情模拟 10 ms。首对由已授权军团页提供。"}.Concat(log));
        }
    }

    [Fact] public async Task PrefixFallbackReachesOtherGroupsBeforeFirstDetailCompletes()
    {
        var handler=new Irregular(true);
        using var esi=new Esi(handler);
        var c=new Context(new Catalog(),esi,new(7,123,(_,_)=>Task.FromResult("fixture")));
        var ids=Enumerable.Range(1,12).ToArray();
        var index=new StarmapIndex(new(){Systems=ids.Select(i=>new StarSystem{Id=i,Name=new(){En=$"{(char)('A'+i-1)}-{i:000}"},Security=-.2,Position=[i,0,0]}).ToList()});
        var claims=new PublicIntel.Map(ids.Select(i=>new PublicIntel.SystemClaim(i,new(new(99,null),null,false))).ToArray());
        var log=new List<string>();
        var origin=new AllianceBridges.Origin(7,99,"模拟角色");
        var result=await AllianceBridges.Read(c,index,claims,1,2,_=>{},default,x=>{
            log.Add($"搜索 {x.Searches} · 详情 {x.Details} · 配对 {x.Pairs.Length} · 首端等待 {!handler.Slow.Task.IsCompleted}");
            if(x.Pairs.Any(p=>p.A==9 && p.B==10))handler.Slow.TrySetResult();
        },origin,fast:true);
        Assert.True(handler.Slow.Task.IsCompleted);
        Assert.Equal(6,result.Pairs.Length);Assert.Equal(13,result.Searches);Assert.Equal(12,result.Details);
        var warm=await AllianceBridges.Read(c,index,claims,1,2,_=>{},default,null,origin,fast:true);
        Assert.Equal(0,warm.Searches+warm.Details);Assert.Equal(result.Pairs,warm.Pairs);
        if(Environment.GetEnvironmentVariable("TQ_TEST_SHOTS") is string dir){
            Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir,"跨组补查.txt"),new[]{"模拟桥名无结果，按 12 组补查。第 1 端等到后续分组中的 9 和 10 配对才返回。有效缓存重查无额外搜索和详情请求。"}.Concat(log));
        }
    }
    sealed class Spread(bool exact=true) : HttpMessageHandler
    {
        const string alphabet="0123456789abcdefghijklmnopqrstuvwxyz";
        public static string Star(int id)=>$"{alphabet[(id-1)%36]}-{id:000}";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct){
            string path=req.RequestUri!.AbsolutePath;
            object body;
            if(path=="/alliances/99")body=new {name="Fixture",ticker="TEST"};
            else if(path.EndsWith("/search")){
                string key=Uri.UnescapeDataString(req.RequestUri.Query).Split("&search=")[1].Split('&')[0];
                if(key==" » ")body=new {structure=Enumerable.Range(1,exact?30:0)};
                else if(key.StartsWith("» "))body=new {structure=Enumerable.Range(1,30).Where(i=>Star(i%2==0?i-1:i+1)[0]==key[2])};
                else{
                    int i=int.Parse(key[2..]);
                    int[] pair=i<=30?[i,i%2==0?i-1:i+1]:[];
                    body=new {structure=Enumerable.Range(i*100,12).Concat(pair)};
                }
            }else{
                int i=int.Parse(path.Split('/').Last());
                body=i<=30?new {type_id=35841,solar_system_id=i,name=$"{Star(i)} » {Star(i%2==0?i-1:i+1)}"}:
                    new {type_id=35840,solar_system_id=i/100,name="Station"};
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(System.Text.Json.JsonSerializer.Serialize(body))});
        }
    }

    [Fact] public async Task TerritoryWideNamesAndFirstBatchCancellation()
    {
        using var esi=new Esi(new Spread());
        Context Create()=>new(new Catalog(),esi,new(7,123,(_,_)=>Task.FromResult("fixture")));
        var ids=Enumerable.Range(1,342).ToArray();
        var index=new StarmapIndex(new(){Systems=ids.Select(i=>new StarSystem{Id=i,Name=new(){En=Spread.Star(i)},Security=-.2,Position=[i,0,0]}).ToList()});
        var claims=new PublicIntel.Map(ids.Select(i=>new PublicIntel.SystemClaim(i,new(new(99,null),null,false))).ToArray());
        var pilot=new AllianceBridges.Origin(7,99,"模拟角色");
        var previews=new List<AllianceBridges.Result>();
        var quick=await AllianceBridges.Read(Create(),index,claims,1,2,_=>{},default,previews.Add,pilot,fast:true);
        var deep=await AllianceBridges.Read(Create(),index,claims,1,2,_=>{},default,null,pilot);
        Assert.Equal(1,quick.Searches);Assert.Equal(30,quick.Details);Assert.Equal(15,quick.Pairs.Length);
        using var other=new Esi(new Spread(false));
        var fallback=new Context(new Catalog(),other,new(7,123,(_,_)=>Task.FromResult("fixture")));
        var grouped=await AllianceBridges.Read(fallback,index,claims,1,2,_=>{},default,null,pilot,fast:true);
        Assert.Equal(37,grouped.Searches);Assert.Equal(30,grouped.Details);
        Assert.Equal(quick.Pairs.OrderBy(x=>x.A),grouped.Pairs.OrderBy(x=>x.A));
        Assert.Equal(342,deep.Searches);Assert.Equal(4134,deep.Details);Assert.Equal(deep.Pairs.OrderBy(x=>x.A),quick.Pairs.OrderBy(x=>x.A));
        Assert.True(previews.First().Details<=6);Assert.Equal(15,previews.Last().Pairs.Length);
        using var stop=new CancellationTokenSource();
        var c=Create();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>AllianceBridges.Read(c,index,claims,1,2,_=>{},stop.Token,x=>stop.Cancel(),pilot,fast:true));
        var resume=await AllianceBridges.Read(c,index,claims,1,2,_=>{},default,null,pilot,fast:true);
        Assert.Equal(0,resume.Searches);Assert.Equal(24,resume.Details);Assert.Equal(15,resume.Pairs.Length);
        if(Environment.GetEnvironmentVariable("TQ_TEST_SHOTS") is string dir){
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir,"全区跳桥.txt"),$"342 星系 · 首字符分为 36 组 · 4104 座普通设施 · 30 个桥端点 · 模拟请求，未登录真实角色。\n深查 {deep.Searches} 搜索 + {deep.Details} 详情 = {deep.Searches+deep.Details} 次。\n快查 {quick.Searches} 搜索 + {quick.Details} 详情 = {quick.Searches+quick.Details} 次。\n分隔符无结果时自动退到分组搜索 {grouped.Searches} 搜索 + {grouped.Details} 详情，共 {grouped.Searches+grouped.Details} 次，配对相同。\n首批 {previews.First().Searches} 搜索和 {previews.First().Details} 详情后预览 {previews.First().Pairs.Length} 对，最终 {quick.Pairs.Length} 对与深查完全相同。\n首批停止后重试 {resume.Searches} 搜索 + {resume.Details} 详情。");
        }
    }

    sealed class LargeRegion : HttpMessageHandler
    {
        int running;
        internal int Peak;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            if(req.RequestUri!.AbsolutePath=="/alliances/99003581")
                return new(HttpStatusCode.OK){Content=new StringContent("""{"name":"Fraternity.","ticker":"FRT"}""")};
            Assert.StartsWith("/characters/7/search",req.RequestUri.PathAndQuery);
            int n=Interlocked.Increment(ref running);
            Peak=Math.Max(Peak,n);
            try{
                await Task.Delay(2,ct);
                return new(HttpStatusCode.OK){Content=new StringContent("{}")};
            }finally{Interlocked.Decrement(ref running);}
        }
    }

    [Fact] public async Task BatchedAndResumable()
    {
        var http=new LargeRegion();using var esi=new Esi(http);
        Context Create()=>new(new Catalog(),esi,new(7,123,(_,_)=>Task.FromResult("fixture")));
        var c=Create();
        var ids=Enumerable.Range(1,342).ToArray();
        var index=new StarmapIndex(new(){Systems=ids.Select(i=>new StarSystem{Id=i,Name=new(){En=$"A-{i:000}"},Security=-.2,Position=[i,0,0]}).ToList()});
        var claims=new PublicIntel.Map(ids.Select(i=>new PublicIntel.SystemClaim(i,new(new(99003581,null),null,false))).ToArray());
        var pilot=AllianceBridges.Resolve(7,"模拟角色",[new(7,99003581)]);
        var watch=System.Diagnostics.Stopwatch.StartNew();
        var cold=await AllianceBridges.Read(c,index,claims,1,2,_=>{},default,null,pilot);
        var duration=watch.ElapsedMilliseconds;
        Assert.Equal(342,cold.Searches);Assert.Equal(6,http.Peak);Assert.Contains("Fraternity. [FRT]",cold.Label);
        var restored=Create();restored.Restore(c.Snapshot());
        watch.Restart();
        var warm=await AllianceBridges.Read(restored,index,claims,1,2,_=>{},default,null,pilot);
        long cached=watch.ElapsedMilliseconds;
        Assert.Equal(0,warm.Searches);Assert.Equal(342,warm.Reused);
        using var stop=new CancellationTokenSource();
        var partial=Create();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>AllianceBridges.Read(partial,index,claims,1,2,x=>{if(x.Contains("逐星深查 6/"))stop.Cancel();},stop.Token,null,pilot));
        var resume=await AllianceBridges.Read(partial,index,claims,1,2,_=>{},default,null,pilot);
        Assert.Equal(6,resume.Reused);Assert.Equal(336,resume.Searches);
        await Assert.ThrowsAsync<InvalidDataException>(()=>AllianceBridges.Read(restored,index,claims,1,2,_=>{},default,null,new(8,99003581,"Other")));
        var noAlliance=claims with {solar_systems=[]};
        await Assert.ThrowsAsync<InvalidDataException>(()=>AllianceBridges.Read(restored,index,noAlliance,1,2,_=>{},default,null,pilot));
        if(Environment.GetEnvironmentVariable("TQ_TEST_SHOTS") is string path){
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path,"跳桥测速.txt"),$"隔离模拟，342 星系，模拟每次搜索等待 2ms，无建筑，非实服网络成绩。\n{cold.Label}\n首次 {cold.Searches} 次 / {duration} ms，峰值并发 {http.Peak}\n恢复角色快照后 {warm.Searches} 次 / {cached} ms，复用 {warm.Reused}\n中断后重试 {resume.Searches} 次，复用 {resume.Reused}。");
        }
    }
    [Fact] public void OnlyExplicitLinkNames()
    {
        Assert.Null(AllianceBridges.Parse("A-B - random B-C"));
        Assert.Equal(("A-B","B-C"),AllianceBridges.Parse("A-B ⇔ B-C")!.Value);
        Assert.Equal(("4-HWWF","C-FP70"),AllianceBridges.Parse("4-HWWF » C-FP70 - test")!.Value);
        Assert.Null(AllianceBridges.Parse("A-B » B-C/DE"));
    }
}
