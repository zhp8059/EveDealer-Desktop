using System.Net;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;

namespace EveDealer.Tests;

public sealed class ConcurrentRefreshTests
{
    sealed class Handler : HttpMessageHandler
    {
        internal int Calls;
        internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(10),ct);
            string path=request.RequestUri!.AbsolutePath;
            if(path.EndsWith("/partial/"))
                return new(HttpStatusCode.PartialContent){Content=new StringContent("[]")};
            if(path.EndsWith("/limited/"))
                return new(HttpStatusCode.TooManyRequests){Headers={RetryAfter=new(TimeSpan.FromSeconds(20))}};
            if(path.EndsWith("/low/"))
                return new(HttpStatusCode.OK){Headers={{"X-Esi-Error-Limit-Remain","2"},{"X-Esi-Error-Limit-Reset","20"}}};
            if(path.EndsWith("/history/"))
                return new(HttpStatusCode.OK){Content=new StringContent(
                    """[{"date":"2026-01-01","lowest":9,"highest":11,"average":10,"volume":50,"order_count":3}]""")};
            if(path.EndsWith("/orders/"))
                return new(HttpStatusCode.OK){Headers={{"X-Pages","1"}},Content=new StringContent(
                    """[{"order_id":13,"type_id":34,"location_id":60003760,"price":10,"volume_remain":5}]""")};
            return new(HttpStatusCode.OK){Content=new StringContent("[]")};
        }
    }

    [Fact]
    public async Task PartialContentCannotBeMistakenForAnEmptyList()
    {
        var handler=new Handler();
        handler.Release.SetResult();
        using var esi=new EsiClient("tests/1.0",handler);
        await Assert.ThrowsAsync<InvalidDataException>(()=>esi.GetAsync("/partial/"));
        Assert.Equal("[]",(await esi.GetAsync("/test/")).Body);
    }

    [Fact]
    public async Task GetAndPostShareCapacityAndHonorRouteAndGlobalBackoff()
    {
        var handler=new Handler();
        using var esi=new EsiClient("tests/1.0",handler);
        var work=Enumerable.Range(0,16).Select(i=>i%2==0?esi.GetAsync("/test/"):esi.PostAsync("/test/",new[]{1})).ToList();
        Assert.Equal(8,handler.Calls);
        using var stop=new CancellationTokenSource();
        var queued=esi.PostAsync("/test/",new[]{1},ct:stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>queued);
        handler.Release.SetResult();
        await Task.WhenAll(work);
        Assert.Equal(16,handler.Calls);

        await Assert.ThrowsAsync<EsiHttpException>(()=>esi.PostAsync("/limited/",new[]{1},maxRetries:0));
        using var cancel=new CancellationTokenSource();
        var blocked=esi.GetAsync("/limited/",new(){{"page","2"}},ct:cancel.Token);
        await esi.PostAsync("/low/",new[]{1});
        var other=esi.GetAsync("/test/",ct:cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>blocked);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>other);
        Assert.Equal(18,handler.Calls);
    }

    [Fact]
    public async Task SameHubSharesPagesAndConflictingItemWaitsWhileHistoryRuns()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"market.db"));
            var handler=new Handler();
            using var esi=new EsiClient("tests/1.0",handler);
            var sync=new MarketSyncService(esi,db);
            var first=sync.SyncHubOrdersAsync(10000002);
            var joined=sync.SyncHubOrdersAsync(10000002,2);
            var item=sync.SyncHubOrdersAsync(10000002,typeId:34);
            var history=sync.SyncHistoryAsync(10000002,34);
            Assert.Equal(2,handler.Calls);
            handler.Release.SetResult();
            await Task.WhenAll(first,joined,item,history).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(3,handler.Calls);
            Assert.Same(await first,await joined);
            Assert.Single(db.GetTypeOrders(10000002,34,false));
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public async Task CancelledWaiterDoesNotStopOwnerAndCancelledOwnerAllowsRetry()
    {
        var shared=new SharedRefresh<int,int>();
        using var owner=new CancellationTokenSource();
        using var stop=new CancellationTokenSource();
        var active=shared.RunAsync(1,async ()=>{await Task.Delay(Timeout.Infinite,owner.Token);return 1;},owner.Token);
        var waiter=shared.RunAsync(1,()=>Task.FromResult(2),stop.Token);
        var next=shared.RunAsync(1,()=>Task.FromResult(3),default);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>waiter);
        Assert.False(active.IsCompleted);
        owner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>active);
        Assert.Equal(3,await next.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task SimultaneousSdeChecksShareFailureAndReleaseQueueForRetry()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"data.db"));
            var handler=new Handler();
            using var esi=new EsiClient("tests/1.0",handler);
            var service=new SdeImportService(db,esi);
            var startup=service.CheckOnStartupAsync(dir.FullName,new Progress<(string,double)>(),Task.CompletedTask,default);
            var manual=service.DownloadAndImportLatestAsync(dir.FullName);
            var local=service.ImportFromZipAsync(Path.Combine(dir.FullName,"absent.zip"));
            Assert.False(local.IsCompleted);
            Assert.Equal(1,handler.Calls);
            handler.Release.SetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(()=>startup);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>manual);
            await Assert.ThrowsAsync<FileNotFoundException>(()=>local);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>service.DownloadAndImportLatestAsync(dir.FullName));
            Assert.Equal(2,handler.Calls);
        }
        finally {dir.Delete(true);}
    }
}
