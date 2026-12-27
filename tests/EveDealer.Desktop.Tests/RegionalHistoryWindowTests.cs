using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class RegionalHistoryWindowTests
{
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
    public Task Read_only_comparison_preserves_main_history_on_period_change_removal_and_error() => RunOnSta(async () =>
    {
        var folder = Directory.CreateTempSubdirectory("eve-compare-");
        try
        {
            using var services = new DesktopServices(folder.FullName);
            var at = DateTimeOffset.UtcNow;
            var today = at.UtcDateTime.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var prior = at.UtcDateTime.AddDays(-10).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            services.Db.UpsertMarketHistory(10000002,34,[new(10000002,34,today,20,22,18,3,8)],
                at.ToUnixTimeSeconds(), at.AddHours(1).ToUnixTimeSeconds());
            var file = Path.Combine(folder.FullName, "stations.db");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=file, Pooling=false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"""
                    CREATE TABLE hub_orders(region INTEGER,type_id INTEGER,buy INTEGER,price REAL,qty INTEGER,minimum INTEGER,order_id INTEGER);
                    CREATE TABLE hub_sync(region INTEGER,stamp INTEGER,pages INTEGER,orders INTEGER);
                    CREATE TABLE market_history(region_id INTEGER,type_id INTEGER,date TEXT,volume INTEGER,average REAL);
                    INSERT INTO market_history VALUES(10000002,34,'{today}',2,5),(10000002,34,'{prior}',3,10);
                    """;
                cmd.ExecuteNonQuery();
            }
            var win = TradeView.CreateRegionalHistoryWindow(services,34,"测试",_ => file);
            try
            {
                win.Opacity = 0;
                win.ShowActivated = false;
                win.Show();
                var panel = (DockPanel)win.Content;
                var controls = panel.Children.OfType<WrapPanel>().Single();
                var compare = controls.Children.OfType<Button>().Single(b => Equals(b.Content,"对照旧库…"));
                var grid = panel.Children.OfType<DataGrid>().Single();
                var period = controls.Children.OfType<ComboBox>().Single();
                object? Field(int row,string key) => grid.Items[row].GetType().GetProperty(key)!.GetValue(grid.Items[row]);
                async Task Click()
                {
                    compare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for(int i=0; i<200 && !compare.IsEnabled; i++) await Task.Delay(25);
                    Assert.True(compare.IsEnabled);
                }
                Assert.Equal(5,grid.Items.Count);
                await Click();
                Assert.Equal(10,grid.Items.Count);
                Assert.Equal("主库",Field(0,"Source"));
                Assert.Equal(8L,Field(0,"Volume"));
                Assert.Equal("旧库",Field(1,"Source"));
                Assert.Equal(5L,Field(1,"Volume"));
                Assert.Equal("时间未核验",Field(1,"State"));
                period.SelectedItem = 7;
                Assert.Equal(2L,Field(1,"Volume"));
                await Click();
                Assert.Equal(5,grid.Items.Count);
                file = services.Db.DbPath;
                await Click();
                Assert.Contains(panel.Children.OfType<TextBlock>(), t => t.Text.Contains("对照失败"));
                Assert.Equal(5,grid.Items.Count);
                Assert.Equal(8L,Field(0,"Volume"));
                Assert.Equal(8,services.Db.GetTypeHistory(10000002,34).Single().Volume);
            }
            finally { win.Close(); }
        }
        finally { folder.Delete(true); }
    });
}
