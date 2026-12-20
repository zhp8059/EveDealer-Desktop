using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Threading;
using Dealer;
using EveDealer.Core.Configuration;
using Xunit;

namespace Dealer.Workbench.Tests;

public sealed class WorkbenchAutomaticSyncTests
{
    sealed class OfflineSyncSource
    {
        readonly string pricesJson;
        int factories, typesCalls, pricesCalls, pages;
        internal int Factories => Volatile.Read(ref factories);
        internal int TypeCalls => Volatile.Read(ref typesCalls);
        internal int PriceCalls => Volatile.Read(ref pricesCalls);
        internal int PageCalls => Volatile.Read(ref pages);

        internal OfflineSyncSource()
        {
            var json = new StringBuilder("[");
            for (int i = 1; i <= 1001; i++)
            {
                if (i > 1) json.Append(',');
                json.Append("{\"type_id\":").Append(i).Append(",\"average_price\":10.5}");
            }
            json.Append(']');
            pricesJson = json.ToString();
        }

        Task<(int count, JsonElement data)> PageAsync(int page, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref pages) - 1;
            long location = call % 2 == 0 ? 60003760 : 60008494;
            long baseId = 1_000_000L + call * 10;
            string json = "["
                + $"{{\"order_id\":{baseId + 1},\"type_id\":100,\"is_buy_order\":true,\"price\":10.0,\"volume_remain\":100,\"min_volume\":1,\"location_id\":{location}}},"
                + $"{{\"order_id\":{baseId + 2},\"type_id\":100,\"is_buy_order\":false,\"price\":12.0,\"volume_remain\":100,\"min_volume\":1,\"location_id\":{location}}}"
                + "]";
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult((1, doc.RootElement.Clone()));
        }

        Task<Item[]?> TypesAsync(CancellationToken stop)
        {
            Interlocked.Increment(ref typesCalls);
            return Task.FromResult<Item[]?>(null);
        }

        Task<(JsonElement data, DateTimeOffset? expires)> PricesAsync(CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            Interlocked.Increment(ref pricesCalls);
            using var doc = JsonDocument.Parse(pricesJson);
            return Task.FromResult((doc.RootElement.Clone(), (DateTimeOffset?)null));
        }

        internal Sync Create(Action<string> report, CancellationToken stop)
        {
            Interlocked.Increment(ref factories);
            return new Sync(report, stop, pageSource: PageAsync, historySource: null, typesSource: TypesAsync, pricesSource: PricesAsync);
        }
    }

    static Task RunOnSta(Func<Task> body)
    {
        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            async void Start()
            {
                try { await body(); completion.TrySetResult(null); }
                catch (Exception ex) { completion.TrySetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }
            dispatcher.BeginInvoke(new Action(Start));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return completion.Task;
    }

    static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException(what);
            await Task.Delay(15);
        }
    }

    static void Isolate(System.Windows.Window window, string title)
    {
        window.WindowStyle = System.Windows.WindowStyle.None;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.Opacity = 0;
        window.Left = -32000;
        window.Top = -32000;
        window.Title = title;
    }

    [Fact]
    public Task Real_reopen_reuses_successful_sync_and_manual_refresh_still_calls_source()
    {
        return RunOnSta(async () =>
        {
            string folder = Directory.CreateTempSubdirectory("dealer-workbench-sync-").FullName;
            string cacheRoot = Path.Combine(folder, "cache");
            var config = AppConfig.Load(Path.Combine(folder, "config.json"));
            SyncContinuity.ResetForTests();
            using var scope = Sync.UseRootForTests(cacheRoot);
            Dealer.Shell? first = null, second = null;
            try
            {
                var source = new OfflineSyncSource();
                first = Dealer.Shell.Create(config);
                first.CreateSyncForTests = source.Create;
                Isolate(first, "isolated workbench automatic sync probe one");
                first.Show();
                await WaitUntil(() => source.Factories == 1 && source.PageCalls == 2 && !first.SyncInProgress && first.SyncStatus.StartsWith("同步完成"), "first automatic sync");
                Assert.Equal(1, source.TypeCalls);
                Assert.Equal(1, source.PriceCalls);
                Assert.Equal(2, source.PageCalls);
                Assert.True(File.Exists(Sync.Market));
                Assert.True(File.Exists(Sync.PriceFile));
                first.Close();
                first = null;

                var secondSource = new OfflineSyncSource();
                second = Dealer.Shell.Create(config);
                second.CreateSyncForTests = secondSource.Create;
                Isolate(second, "isolated workbench automatic sync probe two");
                second.Show();
                await WaitUntil(() => !second.SyncInProgress && second.SyncStatus.Contains("近期已同步"), "reused recent sync");
                Assert.Equal(0, secondSource.Factories);
                Assert.Equal(0, secondSource.TypeCalls);
                Assert.Equal(0, secondSource.PriceCalls);
                Assert.Equal(0, secondSource.PageCalls);
                Assert.Equal(1, source.Factories);
                Assert.Equal(1, source.TypeCalls);
                Assert.Equal(1, source.PriceCalls);
                Assert.Equal(2, source.PageCalls);
                Assert.Contains("复用本地完整快照", second.SyncStatus);
                Assert.True(MarketCache.Inspect(Sync.Market, 10000002, DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Fresh);
                Assert.True(MarketCache.Inspect(Sync.Market, 10000043, DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Fresh);

                await second.Synchronize(false);
                Assert.Equal(1, secondSource.Factories);
                Assert.Equal(1, secondSource.TypeCalls);
                Assert.Equal(0, secondSource.PriceCalls);
                Assert.Equal(2, secondSource.PageCalls);
                Assert.StartsWith("同步完成", second.SyncStatus);
            }
            finally
            {
                second?.Close();
                first?.Close();
                SyncContinuity.ResetForTests();
                scope.Dispose();
                Directory.Delete(folder, true);
            }
        });
    }
}
