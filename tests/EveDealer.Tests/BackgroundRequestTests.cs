using System.Net;
using System.Net.Http;
using EveDealer.Core.Networking;
using EveDealer.Core.Storage;
using EveDealer.Core.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Tests;

public sealed class BackgroundRequestTests
{
    [Fact]
    public void FullSnapshotKeepsUnchangedOrdersAndRollsBackFailedDelta()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            const int hub=10000002;
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var rows=Enumerable.Range(1,18).Select(i=>new HubOrderRow(hub,i,34,false,10+i,5,1)).ToArray();
            db.ReplaceHubOrders(hub,2,rows);
            using var conn=new SqliteConnection($"Data Source={db.DbPath};Pooling=False");
            conn.Open();
            using var cmd=conn.CreateCommand();
            cmd.CommandText="""
                UPDATE hub_sync SET stamp=1;
                CREATE TRIGGER unchanged BEFORE DELETE ON hub_orders WHEN old.order_id=3
                BEGIN SELECT RAISE(ABORT,'unchanged row'); END;
                """;
            cmd.ExecuteNonQuery();
            db.ReplaceHubOrders(hub,2,rows);
            Assert.True(db.GetHubStamps()[hub]>1);
            var delta=rows.Skip(2).Append(rows[0] with{VolumeRemain=3}).Append(rows[1] with{OrderId=25,IsBuyOrder=true}).ToArray();
            cmd.CommandText="""
                UPDATE hub_sync SET stamp=2;
                CREATE TRIGGER blocked BEFORE INSERT ON hub_orders WHEN new.order_id=25
                BEGIN SELECT RAISE(ABORT,'test failure'); END;
                """;
            cmd.ExecuteNonQuery();
            Assert.Throws<SqliteException>(()=>db.ReplaceHubOrders(hub,3,delta));
            Assert.Equal(2,db.GetHubStamps()[hub]);
            Assert.Equal(90,db.LoadHubQuotes([34],[hub])[34][hub].SellVolume);
            cmd.CommandText="DROP TRIGGER blocked";
            cmd.ExecuteNonQuery();
            db.ReplaceHubOrders(hub,3,delta);
            var q=db.LoadHubQuotes([34],[hub])[34][hub];
            Assert.Equal(83,q.SellVolume);
            Assert.Equal(5,q.BuyVolume);
            Assert.Equal(12,q.Buy);
            Assert.True(q.Stamp>2);
            cmd.CommandText="SELECT order_count FROM hub_sync";
            Assert.Equal(18L,cmd.ExecuteScalar());
        }
        finally{dir.Delete(true);}
    }

    sealed class Handler:HttpMessageHandler
    {
        public readonly SemaphoreSlim Entered=new(0);
        public readonly SemaphoreSlim Respond=new(0);
        public int Active;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            Interlocked.Increment(ref Active);
            Entered.Release();
            try
            {
                await Respond.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("[]")};
            }
            finally{Interlocked.Decrement(ref Active);}
        }
    }

    [Fact]
    public async Task SwitchingToGameDrainsExistingRequestsWithoutLosingQueuedWork()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler=new Handler();
        using var client=new EsiClient("DealerTest/1.0",handler);
        Task Read()=>client.GetAsync("/markets/prices/",ct:timeout.Token);
        async Task Enter(int n)
        {
            for(int i=0;i<n;i++)await handler.Entered.WaitAsync(timeout.Token);
        }
        var work=Enumerable.Range(0,14).Select(_=>Read()).ToArray();
        await Enter(8);
        client.SetBackground(true);
        client.SetBackground(true);
        Assert.Equal(8,handler.Active);
        handler.Respond.Release(5);
        while(work.Count(t=>t.IsCompletedSuccessfully)<5)await Task.Delay(5,timeout.Token);
        Assert.Equal(3,handler.Active);
        Assert.Equal(0,handler.Entered.CurrentCount);
        using var cancel=new CancellationTokenSource();
        var queued=client.GetAsync("/markets/prices/",ct:cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>queued);
        handler.Respond.Release();
        await Enter(1);
        Assert.Equal(3,handler.Active);
        client.SetBackground(false);
        client.SetBackground(false);
        await Enter(5);
        Assert.Equal(8,handler.Active);
        handler.Respond.Release(8);
        await Task.WhenAll(work);
        Assert.Equal(0,handler.Active);
        client.SetBackground(true);
        var retry=Enumerable.Range(0,4).Select(_=>Read()).ToArray();
        await Enter(3);
        Assert.Equal(3,handler.Active);
        handler.Respond.Release(4);
        await Task.WhenAll(retry);
    }
}
