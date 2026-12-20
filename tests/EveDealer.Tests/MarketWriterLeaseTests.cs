using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Tests;

public sealed class MarketWriterLeaseTests
{
    [Fact]
    public async Task Lease_excludes_other_acquirers_across_await_and_can_be_reacquired_after_release()
    {
        string dir=Directory.CreateTempSubdirectory("eve-market-lease-").FullName;string path=Path.Combine(dir,"writer.lock");
        try
        {
            var lease=MarketWriterLease.Acquire(TimeSpan.Zero,path);
            await Task.Delay(60);
            var failures=await Task.WhenAll(Enumerable.Range(0,3).Select(_=>Task.Run(()=>Record.Exception(()=>MarketWriterLease.Acquire(TimeSpan.Zero,path)))));
            Assert.All(failures,e=>Assert.IsType<MarketWriterBusyException>(e));
            lease.Dispose();
            Assert.Contains($"pid={Environment.ProcessId}",File.ReadAllText(path));
            using var reacquired=MarketWriterLease.Acquire(TimeSpan.Zero,path);
            Assert.Throws<MarketWriterBusyException>(()=>MarketWriterLease.Acquire(TimeSpan.Zero,path));
        }
        finally{Directory.Delete(dir,true);}
    }

    [Fact]
    public async Task Waiting_acquirer_succeeds_after_holder_releases_on_another_thread()
    {
        string dir=Directory.CreateTempSubdirectory("eve-market-lease-wait-").FullName;string path=Path.Combine(dir,"writer.lock");
        try
        {
            var first=MarketWriterLease.Acquire(TimeSpan.Zero,path);
            var waiting=Task.Run(()=>MarketWriterLease.Acquire(TimeSpan.FromSeconds(3),path));
            await Task.Delay(120);
            Assert.False(waiting.IsCompleted);
            first.Dispose();
            using var second=await waiting;
            Assert.Throws<MarketWriterBusyException>(()=>MarketWriterLease.Acquire(TimeSpan.Zero,path));
        }
        finally{Directory.Delete(dir,true);}
    }
}
