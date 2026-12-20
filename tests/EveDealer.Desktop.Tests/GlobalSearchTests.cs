using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class GlobalSearchTests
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

    [Fact]
    public Task Direct_search_executes_once_per_call_and_explicit_refresh_requeries()
    {
        return RunOnSta(async () =>
        {
            string folder = Directory.CreateTempSubdirectory("eve-desktop-global-search-").FullName;
            try
            {
                using var services = new DesktopServices(folder);
                var view = new ItemsView(services, new Host());
                Assert.Equal(0, view.SearchQueryCount);
                view.SearchWith("691");
                Assert.Equal(1, view.SearchQueryCount);
                view.RefreshList();
                Assert.Equal(2, view.SearchQueryCount);
                await Task.CompletedTask;
            }
            finally { Directory.Delete(folder, true); }
        });
    }

}
