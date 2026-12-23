using EveDealer.Core.Models;
using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Tests;

public sealed class StartupMarketSyncTests
{
    [Fact]
    public void Auto_sync_defaults_on_but_respects_false_and_rejects_malformed()
    {
        var dir=Directory.CreateTempSubdirectory("eve-startup-prefs-");
        try
        {
            Assert.True(StartupMarketSync.ReadAutoSyncPreference(dir.FullName));
            var path=Path.Combine(dir.FullName,"settings-prefs.json");
            File.WriteAllText(path,"""{"AutoSyncOnStartup":true,"RegionId":10000002}""");
            Assert.True(StartupMarketSync.ReadAutoSyncPreference(dir.FullName));
            File.WriteAllText(path,"""{"AutoSyncOnStartup":false}""");
            Assert.False(StartupMarketSync.ReadAutoSyncPreference(dir.FullName));
            File.WriteAllText(path,"""{"AutoSyncOnStartup":"true"}""");
            Assert.False(StartupMarketSync.ReadAutoSyncPreference(dir.FullName));
            File.WriteAllText(path,"{broken");
            Assert.False(StartupMarketSync.ReadAutoSyncPreference(dir.FullName));
        }
        finally{try{dir.Delete(true);}catch{}}
    }

    [Fact]
    public async Task Startup_sync_overlaps_prices_and_distinct_configured_hubs_and_reports_totals()
    {
        var calls=new List<string>();var progress=new List<(string Message,double Percent)>();
        var started=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcome=await StartupMarketSync.RunAsync(
            ct=>{calls.Add("prices");return started.Task.WaitAsync(TimeSpan.FromSeconds(3),ct);},
            (region,reporter,ct)=>{
                calls.Add($"hub:{region}");
                if(calls.Count==3)started.SetResult(5000);
                return Task.FromResult(new HubSyncResult(region,region.ToString(),2,2,30,100,12));
            },
            10000002,10000043,(message,percent)=>progress.Add((message,percent)),default);
        Assert.Equal(["prices","hub:10000002","hub:10000043"],calls);
        Assert.Equal(new StartupMarketSyncOutcome(5000,2,4,60),outcome);
        Assert.Equal(5,progress[0].Percent);
        Assert.Contains("全服参考价",progress[0].Message);
        Assert.Equal(100,progress[^1].Percent);
        Assert.Contains("完成",progress[^1].Message);
    }

    [Fact]
    public async Task Same_origin_and_destination_trades_once_and_unknown_hub_fails_before_network_work()
    {
        int hubs=0;
        var outcome=await StartupMarketSync.RunAsync(_=>Task.FromResult(1001),
            (region,_,_)=>{hubs++;return Task.FromResult(new HubSyncResult(region,"same",1,1,10,10,1));},
            10000002,10000002,null,default);
        Assert.Equal(1,hubs);Assert.Equal(new StartupMarketSyncOutcome(1001,1,1,10),outcome);
        bool priceCalled=false;
        await Assert.ThrowsAsync<ArgumentException>(()=>StartupMarketSync.RunAsync(_=>{priceCalled=true;return Task.FromResult(1);},
            (region,_,_)=>throw new InvalidOperationException(),42,10000043,null,default));
        Assert.False(priceCalled);
    }

    [Fact]
    public async Task Cancellation_after_prices_stops_before_hub_sync_and_failure_is_not_reported_as_success()
    {
        using var cts=new CancellationTokenSource();
        int hubCalls=0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>StartupMarketSync.RunAsync(
            _=>{cts.Cancel();return Task.FromResult(1001);},
            (region,_,_)=>{hubCalls++;return Task.FromResult(new HubSyncResult(region,"x",1,1,1,1,1));},
            10000002,10000043,null,cts.Token));
        Assert.Equal(0,hubCalls);

        var failure=await Assert.ThrowsAsync<HttpRequestException>(()=>StartupMarketSync.RunAsync(_=>Task.FromResult(1001),
            (region,_,_)=>region==10000043?Task.FromException<HubSyncResult>(new HttpRequestException("synthetic failure")):Task.FromResult(new HubSyncResult(region,"x",1,1,1,1,1)),
            10000002,10000043,null,default));
        Assert.Contains("synthetic failure",failure.Message);
    }
}
