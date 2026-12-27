using System.Net;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Tests;

public sealed class CorporationProjectsTests
{
    const string Id="30f87afd-327c-4d2b-9421-c87809f6d11d";
    const string Row="{\"id\":\""+Id+"\",\"name\":\"示例\",\"state\":\"Active\",\"progress\":{\"current\":1,\"desired\":4},\"reward\":{\"remaining\":0,\"initial\":3130.2}}";
    sealed class Handler(Func<Uri,string> respond):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            var uri=req.RequestUri!;
            Assert.Equal("https://esi.evetech.net",uri.GetLeftPart(UriPartial.Authority));
            Assert.Equal("2026-08-18",Assert.Single(req.Headers.GetValues("X-Compatibility-Date")));
            Assert.Equal(uri.AbsolutePath.StartsWith("/corporations/")?"Bearer test":null,req.Headers.Authorization?.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(respond(uri))});
        }
    }
    static CorporationProjects Api(Func<Uri,string> respond)=>new(new EsiClient("tests/1.0",new Handler(respond)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsDatedListsBeforeCursorAndJoinsCorrectDetail(bool freelance)
    {
        var path="/corporations/123/"+(freelance?"freelance-jobs":"projects");
        var key=freelance?"freelance_jobs":"projects";
        var calls=0;
        var api=Api(uri=>{
            if(++calls==3)
            {
                Assert.Equal((freelance?"/freelance-jobs":path)+"/"+Id,uri.AbsolutePath);
                var config=freelance?"{\"method\":\"BoostShield\"}":"{\"lost_ship\":{}}";
                return "{\"id\":\""+Id+"\",\"details\":{\"career\":\"Soldier of Fortune\"},\"configuration\":"+config+"}";
            }
            Assert.Equal(path,uri.AbsolutePath);
            Assert.Equal(!freelance,uri.Query.Contains("state=All"));
            Assert.Contains("limit=100",uri.Query);
            Assert.Contains(calls==2?"before=abc%2B1":"before=0",uri.Query);
            var cursor=calls==1?",\"cursor\":{\"before\":\"abc+1\"}":"";
            return "{\""+key+"\":["+Row+"]"+cursor+"}";
        });
        var row=Assert.Single(await api.ListAsync(123,freelance,"test",default));
        var detail=await api.DescribeAsync(123,freelance,row,"test",default);
        Assert.Equal("雇佣兵",detail.Career);
        Assert.Equal(freelance?"遥修护盾":"损失舰船",detail.Kind);
        Assert.Equal(25,detail.Percent);
        Assert.Equal(3130.2m,detail.reward!.initial);
        Assert.Equal(0m,detail.reward.remaining);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyIntermediatePageDoesNotTruncateEitherList(bool freelance)
    {
        var key=freelance?"freelance_jobs":"projects";
        int calls=0;
        var api=Api(uri=>{
            calls++;
            var (rows,cursor)=calls switch
            {
                1=>(Row,"next"),
                2=>("","end"),
                3=>(Row+","+Row.Replace(Id,"40f87afd-327c-4d2b-9421-c87809f6d11d"),""),
                _=>throw new InvalidOperationException()
            };
            return $$$"""{"{{{key}}}":[{{{rows}}}],"cursor":{"before":"{{{cursor}}}"}}""";
        });
        var items=await api.ListAsync(123,freelance,"test",default);
        Assert.Equal(3,calls);
        Assert.Equal(2,items.Length);
        Assert.NotEqual(items[0].id,items[1].id);
    }

    [Fact]
    public async Task RepeatedCursorMissingListAndAbsentAuthorizationAreNotEmptySuccesses()
    {
        var api=Api(_=>"{\"projects\":["+Row+"],\"cursor\":{\"before\":\"repeat\"}}");
        await Assert.ThrowsAsync<InvalidDataException>(()=>api.ListAsync(123,false,"test",default));
        await Assert.ThrowsAsync<InvalidDataException>(()=>api.ListAsync(123,true,"test",default));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>api.ListAsync(123,true,"",default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>api.ListAsync(123,true,"test",new(true)));
    }
}
