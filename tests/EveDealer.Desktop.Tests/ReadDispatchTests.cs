using System.IO;
using System.Windows;
using System.Windows.Controls;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class ReadDispatchTests
{
    sealed class Host : IHostNavigator
    {
        public long? ActiveCharacterId => null;
        public readonly List<string?> Keys=[];
        public int Exclusive;
        public Task RunReadAsync(string title, Func<IProgress<(string Message, double Percent)>, CancellationToken, Task> work,
            bool refreshSnapshots=false, string? resourceKey=null)
        {
            Keys.Add(resourceKey);
            return Task.CompletedTask;
        }
        public Task RunTaskAsync(string title, Func<IProgress<(string Message, double Percent)>, CancellationToken, Task> work,
            bool refreshSnapshots=false)
        {
            Exclusive++;
            return Task.CompletedTask;
        }
        public void NavigateTo(string routeKey) { }
        public void PlanBlueprint(int typeId,string label,int me,int te) { }
        public void UpdateRouteBadge(int originRegion,int destRegion) { }
    }

    [Fact]
    public Task RegionalHistoryWindowsDispatchByItemWithoutStartingMaintenance()
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(() =>
        {
            try
            {
                var folder=Directory.CreateTempSubdirectory("regional-reads-");
                try
                {
                    using var services=new DesktopServices(folder.FullName);
                    var host=new Host();
                    foreach(var typeId in new[]{34,35,34})
                    {
                        var window=TradeView.CreateRegionalHistoryWindow(services,typeId,"测试",_=>null,host);
                        try
                        {
                            var bar=((DockPanel)window.Content).Children.OfType<WrapPanel>().Single();
                            var refresh=bar.Children.OfType<Button>().Single(b=>Equals(b.Content,"补齐主库历史"));
                            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                        finally { window.Close(); }
                    }
                    Assert.Equal(new[]{"regional-history:34","regional-history:35","regional-history:34"},host.Keys);
                    Assert.Equal(0,host.Exclusive);
                }
                finally { folder.Delete(true); }
                done.SetResult();
            }
            catch(Exception ex) { done.SetException(ex); }
        }) { IsBackground=true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
