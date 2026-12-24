using System.Net;
using System.Net.Http;
using System.Resources;
using System.Windows.Media.Imaging;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Xunit;
namespace EveDealer.Desktop.Tests;

public sealed class CombatEmblemTests
{
    [Fact]
    public async Task SevenNpcFactionsUseDistinctFrozenOfflineLogos()
    {
        var all=new HashSet<string>();
        foreach(long id in new long[]{500001,500002,500003,500004,500010,500011,500019})
        {
            var key=new CombatLogo(id);
            Assert.Equal($"https://images.evetech.net/corporations/{id}/logo?size=64",key.Address.AbsoluteUri);
            var image=await CombatEmblems.Shared.Load(key,false);
            Assert.NotNull(image);
            Assert.True(image.IsFrozen);
            Assert.Equal(64,image.PixelWidth);
            Assert.Equal(64,image.PixelHeight);
            var pixels=new byte[64*64*4];
            image.CopyPixels(pixels,64*4,0);
            Assert.True(all.Add(Convert.ToBase64String(pixels)));
            Assert.Same(image,await CombatEmblems.Shared.Load(key,false));
            Assert.Null(await CombatEmblems.Shared.Load(new CombatLogo(id,true),false));
        }
    }

    sealed class Images:HttpMessageHandler
    {
        internal int Calls;
        internal TaskCompletionSource Gate=new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Assert.Equal("https://images.evetech.net/alliances/99000001/logo?size=64",request.RequestUri!.AbsoluteUri);
            int attempt=Interlocked.Increment(ref Calls);
            await Gate.Task.WaitAsync(token);
            var bytes=attempt==1?new byte[80]:Convert.FromBase64String(new ResourceManager(
                "EveDealer.Desktop.Services.CombatLogos",typeof(CombatLogo).Assembly).GetString("Faction500010")!);
            var body=new ByteArrayContent(bytes);
            body.Headers.ContentType=new("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK){Content=body};
        }
    }

    [Fact]
    public async Task AllianceCoalescesConcurrentLoadsAndRecoversFromInvalidImageAfterBackoff()
    {
        using var handler=new Images();
        using var http=new HttpClient(handler);
        var now=DateTimeOffset.UtcNow;
        var cache=new CombatEmblems(http,()=>now);
        var key=new CombatLogo(99000001,true);
        var first=cache.Load(key,true);
        var second=cache.Load(key,true);
        handler.Gate.SetResult();
        Assert.Null(await first);
        Assert.Null(await second);
        Assert.Null(await cache.Load(key,true));
        Assert.Equal(1,handler.Calls);
        now=now.AddMinutes(2);
        BitmapSource? recovered=await cache.Load(key,true);
        Assert.NotNull(recovered);
        Assert.Same(recovered,await cache.Load(key,true));
        Assert.Equal(2,handler.Calls);
    }

    [Fact]
    public void MissingWarzoneDataDoesNotProveASystemIsOutsideTheWarzone()
    {
        Assert.Equal("—",CombatView.CampaignLine(null,false));
        Assert.Equal("战区外",CombatView.CampaignLine("",true));
        Assert.Equal("前线",CombatView.CampaignLine("front",false));
    }

    [Fact]
    public void CampaignCompletionCountsLevelFiveAndKeepsPeakSeparate()
    {
        var corruption=CombatView.CampaignProgress("腐蚀",1,12,100);
        Assert.Contains("5 级",corruption.Target);
        Assert.Contains("1/12（8.3%）",corruption.Target);
        Assert.Contains("100%",corruption.Peak);
        var suppression=CombatView.CampaignProgress("镇压",0,5,54.75);
        Assert.Contains("0/5（0%）",suppression.Target);
        Assert.Contains("54.75%",suppression.Peak);
    }
}
