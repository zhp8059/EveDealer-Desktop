using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using EveDealer.Desktop;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class DashboardRefreshTests
{
    sealed class Host : IHostNavigator
    {
        public long? ActiveCharacterId => null;
        public Task RunTaskAsync(string title, Func<IProgress<(string Message, double Percent)>, CancellationToken, Task> work, bool refreshSnapshots = false) => work(new Progress<(string, double)>(), CancellationToken.None);
        public void NavigateTo(string routeKey) { }
        public void PlanBlueprint(int typeId, string label, int me, int te) { }
        public void UpdateRouteBadge(int originRegion, int destRegion) { }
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

    static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    static async Task WithDashboard(Func<DashboardView, DesktopServices, Task> body)
    {
        string folder = Directory.CreateTempSubdirectory("eve-desktop-dashboard-").FullName;
        try
        {
            using var services = new DesktopServices(folder);
            var view = new DashboardView(services, new Host());
            await body(view, services);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public Task Display_only_preferences_reuse_raw_snapshot_without_market_scan_or_owner_reload()
    {
        return RunOnSta(async () =>
        {
            await WithDashboard(async (view, _) =>
            {
                await view.RefreshStatsAsync();
                Assert.True(view.HasRendered);
                Assert.Equal(1, view.OwnerLoadCount);
                Assert.Equal(1, view.MarketScanCount);
                Assert.Equal(1, view.OwnerRenderCount);
                Assert.True(view.TrendVisible);
                string initial = view.FirstCardText;

                var hide = Field<CheckBox>(view, "_hiddenCheck");
                hide.IsChecked = true;
                Assert.Equal("••••", view.FirstCardText);
                Assert.Equal(1, view.OwnerLoadCount);
                Assert.Equal(1, view.MarketScanCount);
                Assert.Equal(2, view.OwnerRenderCount);
                Assert.False(view.TrendVisible);

                var chart = Field<CheckBox>(view, "_historyVisibleCheck");
                chart.IsChecked = false;
                Assert.Equal(1, view.OwnerLoadCount);
                Assert.Equal(1, view.MarketScanCount);
                Assert.Equal(3, view.OwnerRenderCount);

                hide.IsChecked = false;
                Assert.Equal(initial, view.FirstCardText);
                Assert.Equal(1, view.OwnerLoadCount);
                Assert.Equal(1, view.MarketScanCount);
                Assert.Equal(4, view.OwnerRenderCount);
                Assert.False(view.TrendVisible);

                var days90 = Field<RadioButton>(view, "_days90Radio");
                days90.IsChecked = true;
                Assert.Equal(1, view.OwnerLoadCount);
                Assert.Equal(1, view.MarketScanCount);
                Assert.Equal(5, view.OwnerRenderCount);

                await view.RefreshStatsAsync();
                Assert.Equal(2, view.OwnerLoadCount);
                Assert.Equal(2, view.MarketScanCount);
                Assert.Equal(6, view.OwnerRenderCount);
            });
        });
    }

    [Fact]
    public Task Cancellation_during_owner_load_discards_result_and_reopening_can_refresh_again()
    {
        return RunOnSta(async () =>
        {
            await WithDashboard(async (view, _) =>
            {
                var entered = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task Gate(CancellationToken token)
                {
                    entered.TrySetResult(null);
                    await Task.Delay(Timeout.Infinite, token);
                }
                var pending = view.RefreshStatsAsync(Gate);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                view.CancelPendingRefresh();
                await pending.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(view.HasRendered);
                Assert.Equal(0, view.OwnerLoadCount);
                Assert.Equal(0, view.OwnerRenderCount);
                Assert.Equal(1, view.MarketScanCount);

                await view.RefreshStatsAsync();
                Assert.True(view.HasRendered);
                Assert.Equal(1, view.OwnerLoadCount);
                Assert.Equal(1, view.OwnerRenderCount);
            });
        });
    }

    [Fact]
    public Task Failed_refresh_keeps_last_valid_display_metrics_and_marks_info_with_failure()
    {
        return RunOnSta(async () =>
        {
            await WithDashboard(async (view, _) =>
            {
                await view.RefreshStatsAsync();
                string card = view.FirstCardText;
                string owners = Field<Dictionary<string, DataGrid>>(view, "_tables")["owners"].Items.Count.ToString();
                Assert.Equal(1, view.OwnerRenderCount);

                await view.RefreshStatsAsync(_ => Task.FromException(new InvalidOperationException("simulated owner failure")));
                Assert.True(view.HasRendered);
                Assert.Equal(1, view.OwnerLoadCount);
                Assert.Equal(1, view.OwnerRenderCount);
                Assert.Equal(card, view.FirstCardText);
                string after = Field<Dictionary<string, DataGrid>>(view, "_tables")["owners"].Items.Count.ToString();
                Assert.Equal(owners, after);
                Assert.Contains("上次有效数据", view.InfoText);
                Assert.Contains("simulated owner failure", view.InfoText);
            });
        });
    }
}
