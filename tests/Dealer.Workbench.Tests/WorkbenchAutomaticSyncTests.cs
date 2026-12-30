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
    [Theory]
    [InlineData("null")]
    [InlineData("{\"_key\":1,\"name\":null,\"categoryID\":9}")]
    [InlineData("{\"_key\":1}")]
    [InlineData("{\"_key\":2147483648}")]
    public void MalformedGroupReportsArchiveEntryAndLine(string invalid)
    {
        var file=Path.GetTempFileName();
        try
        {
            using (var zip=System.IO.Compression.ZipFile.Open(file,System.IO.Compression.ZipArchiveMode.Update))
            using (var writer=new StreamWriter(zip.CreateEntry("groups.jsonl").Open()))
                writer.WriteLine(invalid);
            var error=Assert.Throws<InvalidDataException>(()=>new Sync(_=>{},default).Parse(file));
            Assert.Contains("groups.jsonl 第 1 行",error.Message);
        }
        finally { File.Delete(file); }
    }

    sealed class OfflineSyncSource
    {
        readonly string pricesJson;
        int factories, typesCalls, pricesCalls, pages;
        internal bool FailTypes {get;set;}
        internal bool FailPrices {get;set;}
        internal bool FailPages {get;set;}
        internal bool BlockTypes {get;set;}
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
            if (FailPages) return Task.FromException<(int count, JsonElement data)>(new InvalidOperationException("synthetic station provider failure"));
            long location = call % 2 == 0 ? 60003760 : 60008494;
            long baseId = 1_000_000L + call * 10;
            string json = "["
                + $"{{\"order_id\":{baseId + 1},\"type_id\":100,\"is_buy_order\":true,\"price\":10.0,\"volume_remain\":100,\"min_volume\":1,\"location_id\":{location}}},"
                + $"{{\"order_id\":{baseId + 2},\"type_id\":100,\"is_buy_order\":false,\"price\":12.0,\"volume_remain\":100,\"min_volume\":1,\"location_id\":{location}}}"
                + "]";
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult((1, doc.RootElement.Clone()));
        }

        async Task<Item[]?> TypesAsync(CancellationToken stop)
        {
            Interlocked.Increment(ref typesCalls);
            if (BlockTypes) await Task.Delay(Timeout.Infinite, stop);
            if (FailTypes) throw new InvalidOperationException("synthetic SDE provider failure");
            return null;
        }

        Task<(JsonElement data, DateTimeOffset? expires)> PricesAsync(CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            Interlocked.Increment(ref pricesCalls);
            if (FailPrices) throw new InvalidOperationException("synthetic price provider failure");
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

    [Fact]
    public Task CatalogFailureKeepsRowsAndReportsOriginalErrorToSelfTest() => RunOnSta(async () =>
    {
        var shell = new Dealer.Shell();
        var empty = Path.GetTempFileName();
        try
        {
            await shell.LoadData(null, throwOnError: true);
            var rows = shell.Table.ItemsSource;
            Assert.True(shell.Table.Items.Count > 50000);
            await shell.LoadData(empty);
            Assert.StartsWith("打开失败", shell.SyncStatus);
            Assert.Same(rows, shell.Table.ItemsSource);

            var error = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(
                () => shell.LoadData(empty, throwOnError: true));
            Assert.Contains(error.Message, shell.SyncStatus);
            Assert.Same(rows, shell.Table.ItemsSource);
            Assert.True(shell.OpenButton.IsEnabled && shell.Refresh.IsEnabled && shell.Calculate.IsEnabled);
        }
        finally { shell.Close(); File.Delete(empty); }
    });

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

    static Dealer.Shell OpenShell(AppConfig config, OfflineSyncSource source, Func<DateTimeOffset> clock, string title)
    {
        var shell = Dealer.Shell.Create(config);
        shell.CreateSyncForTests = source.Create;
        shell.SyncClockForTests = clock;
        Isolate(shell, title);
        shell.Show();
        return shell;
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

    [Fact]
    public Task Real_reopen_after_two_minutes_starts_new_sync_while_within_window_still_reuses()
    {
        return RunOnSta(async () =>
        {
            string folder = Directory.CreateTempSubdirectory("dealer-workbench-expiry-").FullName;
            string cacheRoot = Path.Combine(folder, "cache");
            var config = AppConfig.Load(Path.Combine(folder, "config.json"));
            var start = new DateTimeOffset(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);
            var now = start;
            SyncContinuity.ResetForTests();
            using var scope = Sync.UseRootForTests(cacheRoot);
            Dealer.Shell? first = null, second = null, third = null;
            try
            {
                var source = new OfflineSyncSource();
                first = OpenShell(config, source, () => now, "isolated expiry probe first");
                await WaitUntil(() => source.Factories == 1 && !first.SyncInProgress && first.SyncStatus.StartsWith("同步完成"), "first success");
                first.Close();
                first = null;

                now = start.AddSeconds(119.9);
                var within = new OfflineSyncSource();
                second = OpenShell(config, within, () => now, "isolated expiry probe within window");
                await WaitUntil(() => !second.SyncInProgress && second.SyncStatus.Contains("近期已同步"), "within window reuse");
                Assert.Equal(0, within.Factories);
                second.Close();
                second = null;

                now = start.AddMinutes(2);
                var expired = new OfflineSyncSource();
                third = OpenShell(config, expired, () => now, "isolated expiry probe at boundary");
                await WaitUntil(() => expired.Factories == 1 && !third.SyncInProgress && third.SyncStatus.StartsWith("同步完成"), "expired automatic sync");
                Assert.Equal(1, expired.Factories);
                Assert.Equal(1, expired.TypeCalls);
                Assert.Equal(0, expired.PriceCalls);
                Assert.Equal(0, expired.PageCalls);
                Assert.DoesNotContain("近期已同步", third.SyncStatus);
            }
            finally
            {
                third?.Close();
                second?.Close();
                first?.Close();
                SyncContinuity.ResetForTests();
                scope.Dispose();
                Directory.Delete(folder, true);
            }
        });
    }

    [Fact]
    public Task Real_partial_failure_does_not_create_handoff_and_next_shell_runs_again()
    {
        return RunOnSta(async () =>
        {
            string folder = Directory.CreateTempSubdirectory("dealer-workbench-partial-").FullName;
            string cacheRoot = Path.Combine(folder, "cache");
            var config = AppConfig.Load(Path.Combine(folder, "config.json"));
            var now = new DateTimeOffset(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);
            SyncContinuity.ResetForTests();
            using var scope = Sync.UseRootForTests(cacheRoot);
            Dealer.Shell? first = null, second = null;
            try
            {
                var failed = new OfflineSyncSource { FailTypes = true };
                first = OpenShell(config, failed, () => now, "isolated partial failure probe");
                await WaitUntil(() => failed.Factories == 1 && failed.PageCalls == 2 && !first.SyncInProgress && first.SyncStatus.Contains("synthetic SDE provider failure"), "partial failure completion");
                Assert.Equal(1, failed.TypeCalls);
                Assert.Equal(1, failed.PriceCalls);
                Assert.DoesNotContain("同步完成", first.SyncStatus);
                first.Close();
                first = null;

                var next = new OfflineSyncSource();
                second = OpenShell(config, next, () => now, "isolated partial failure retry probe");
                await WaitUntil(() => next.Factories == 1 && !second.SyncInProgress && second.SyncStatus.StartsWith("同步完成"), "retry after partial failure");
                Assert.Equal(1, next.TypeCalls);
                Assert.Equal(0, next.PriceCalls);
                Assert.Equal(0, next.PageCalls);
                Assert.DoesNotContain("近期已同步", second.SyncStatus);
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

    [Theory]
    [InlineData("price")]
    [InlineData("station")]
    public Task Real_price_or_station_partial_failure_does_not_create_handoff(string failingStage)
    {
        return RunOnSta(async () =>
        {
            string folder = Directory.CreateTempSubdirectory("dealer-workbench-partial-" + failingStage + "-").FullName;
            string cacheRoot = Path.Combine(folder, "cache");
            var config = AppConfig.Load(Path.Combine(folder, "config.json"));
            var now = new DateTimeOffset(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);
            SyncContinuity.ResetForTests();
            using var scope = Sync.UseRootForTests(cacheRoot);
            Dealer.Shell? first = null, second = null;
            try
            {
                bool priceFailure = failingStage == "price";
                var failed = new OfflineSyncSource { FailPrices = priceFailure, FailPages = !priceFailure };
                first = OpenShell(config, failed, () => now, "isolated partial " + failingStage + " probe");
                await WaitUntil(() => failed.Factories == 1 && failed.PageCalls == 2 && !first.SyncInProgress
                    && first.SyncStatus.Contains(priceFailure ? "synthetic price provider failure" : "synthetic station provider failure"), "partial " + failingStage + " completion");
                Assert.Equal(1, failed.TypeCalls);
                Assert.Equal(1, failed.PriceCalls);
                Assert.DoesNotContain("同步完成", first.SyncStatus);
                if (priceFailure) Assert.True(File.Exists(Sync.Market)); else Assert.False(File.Exists(Sync.Market));
                first.Close();
                first = null;

                var next = new OfflineSyncSource();
                second = OpenShell(config, next, () => now, "isolated partial " + failingStage + " retry probe");
                await WaitUntil(() => next.Factories == 1 && !second.SyncInProgress && second.SyncStatus.StartsWith("同步完成"), "retry after partial " + failingStage);
                Assert.Equal(1, next.TypeCalls);
                Assert.Equal(priceFailure ? 1 : 0, next.PriceCalls);
                Assert.Equal(priceFailure ? 0 : 2, next.PageCalls);
                Assert.DoesNotContain("近期已同步", second.SyncStatus);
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

    [Theory]
    [InlineData("failure")]
    [InlineData("cancel")]
    public Task Real_new_unsuccessful_manual_attempt_invalidates_older_successful_handoff(string newAttempt)
    {
        return RunOnSta(async () =>
        {
            string folder = Directory.CreateTempSubdirectory("dealer-workbench-stale-" + newAttempt + "-").FullName;
            string cacheRoot = Path.Combine(folder, "cache");
            var config = AppConfig.Load(Path.Combine(folder, "config.json"));
            var now = new DateTimeOffset(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);
            SyncContinuity.ResetForTests();
            using var scope = Sync.UseRootForTests(cacheRoot);
            Dealer.Shell? first = null, second = null, third = null;
            try
            {
                var success = new OfflineSyncSource();
                first = OpenShell(config, success, () => now, "isolated older success probe");
                await WaitUntil(() => success.Factories == 1 && !first.SyncInProgress && first.SyncStatus.StartsWith("同步完成"), "older success");
                first.Close();
                first = null;

                var unsuccessful = new OfflineSyncSource { FailPages = newAttempt == "failure", BlockTypes = newAttempt == "cancel" };
                second = OpenShell(config, unsuccessful, () => now, "isolated next attempt probe");
                await WaitUntil(() => !second.SyncInProgress && second.SyncStatus.Contains("近期已同步"), "handoff initially available before explicit attempt");
                Assert.Equal(0, unsuccessful.Factories);
                var manual = second.Synchronize(false);
                if (newAttempt == "cancel")
                {
                    await WaitUntil(() => unsuccessful.TypeCalls == 1 && second.SyncInProgress, "new manual attempt blocked");
                    second.Abort.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                }
                await manual.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(1, unsuccessful.Factories);
                Assert.DoesNotContain("同步完成", second.SyncStatus);
                Assert.Contains(newAttempt == "failure" ? "synthetic station provider failure" : "同步已取消", second.SyncStatus);
                second.Close();
                second = null;

                var next = new OfflineSyncSource();
                third = OpenShell(config, next, () => now, "isolated retry after stale handoff");
                await WaitUntil(() => next.Factories == 1 && !third.SyncInProgress && third.SyncStatus.StartsWith("同步完成"), "automatic new attempt after old handoff invalidated");
                Assert.Equal(1, next.TypeCalls);
                Assert.Equal(0, next.PriceCalls);
                Assert.Equal(0, next.PageCalls);
                Assert.DoesNotContain("近期已同步", third.SyncStatus);
            }
            finally
            {
                third?.Close();
                second?.Close();
                first?.Close();
                SyncContinuity.ResetForTests();
                scope.Dispose();
                Directory.Delete(folder, true);
            }
        });
    }

    [Fact]
    public Task Real_user_cancel_does_not_create_handoff_and_next_shell_fetches_fresh()
    {
        return RunOnSta(async () =>
        {
            string folder = Directory.CreateTempSubdirectory("dealer-workbench-cancel-").FullName;
            string cacheRoot = Path.Combine(folder, "cache");
            var config = AppConfig.Load(Path.Combine(folder, "config.json"));
            var now = new DateTimeOffset(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);
            SyncContinuity.ResetForTests();
            using var scope = Sync.UseRootForTests(cacheRoot);
            Dealer.Shell? first = null, second = null;
            try
            {
                var blocked = new OfflineSyncSource { BlockTypes = true };
                first = OpenShell(config, blocked, () => now, "isolated cancellation probe");
                await WaitUntil(() => blocked.TypeCalls == 1 && first.SyncInProgress, "blocked type source entered");
                first.Abort.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await WaitUntil(() => !first.SyncInProgress && first.SyncStatus.Contains("同步已取消"), "abort completion");
                Assert.Equal(1, blocked.Factories);
                Assert.Equal(1, blocked.TypeCalls);
                Assert.Equal(0, blocked.PriceCalls);
                Assert.Equal(0, blocked.PageCalls);
                Assert.False(File.Exists(Sync.Market));
                first.Close();
                first = null;

                var next = new OfflineSyncSource();
                second = OpenShell(config, next, () => now, "isolated cancellation retry probe");
                await WaitUntil(() => next.Factories == 1 && !second.SyncInProgress && second.SyncStatus.StartsWith("同步完成"), "fresh sync after cancellation");
                Assert.Equal(1, next.TypeCalls);
                Assert.Equal(1, next.PriceCalls);
                Assert.Equal(2, next.PageCalls);
                Assert.DoesNotContain("近期已同步", second.SyncStatus);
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
