using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class IconLazyLoadingTests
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

    static async Task WithServices(Func<DesktopServices, Task> body)
    {
        string folder = Directory.CreateTempSubdirectory("eve-desktop-icons-").FullName;
        try
        {
            using var services = new DesktopServices(folder);
            await body(services);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public Task Icon_cache_is_bounded_keeps_hot_entries_and_decodes_each_miss_once()
    {
        return RunOnSta(async () =>
        {
            await WithServices(async services =>
            {
                var first = services.GetIconImage(34);
                Assert.NotNull(first);
                Assert.True(first!.IsFrozen);
                Assert.Equal(1, services.IconBitmapDecodeCount);
                Assert.Same(first, services.GetIconImage(34));
                Assert.Equal(1, services.IconCacheHits);
                Assert.Equal(1, services.IconCacheMisses);

                foreach (int id in Enumerable.Range(0, DesktopServices.IconCacheCapacity + 30).Select(i => -1000 - i))
                    Assert.Null(services.GetIconImage(id));
                Assert.Equal(DesktopServices.IconCacheCapacity, services.IconCacheCount);
                Assert.Equal(31, services.IconCacheEvictions);
                Assert.Equal(1, services.IconBitmapDecodeCount);
                Assert.Equal(1, services.IconCacheHits);

                var decodedAgain = services.GetIconImage(34);
                Assert.NotNull(decodedAgain);
                Assert.Equal(2, services.IconBitmapDecodeCount);
                Assert.Equal(32, services.IconCacheEvictions);
                Assert.Equal(DesktopServices.IconCacheCapacity, services.IconCacheCount);
                await Task.CompletedTask;
            });
        });
    }

    [Fact]
    public Task Background_warmup_shares_frozen_image_and_closed_pack_returns_no_bytes()
    {
        return RunOnSta(() => WithServices(async services =>
        {
            var icon = await Task.Run(() => services.GetIconImage(34));
            Assert.True(icon?.IsFrozen);
            Assert.Same(icon,services.GetIconImage(34));
            Assert.Equal(1,services.IconBitmapDecodeCount);
            services.Icons.Dispose();
            Assert.Null(services.Icons.GetIconPngBytes(34));
        }));
    }

    [Fact]
    public Task Recently_used_icon_survives_eviction_pressure()
    {
        return RunOnSta(async () =>
        {
            await WithServices(async services =>
            {
                var first = services.GetIconImage(34);
                Assert.NotNull(first);
                foreach (int id in Enumerable.Range(0, DesktopServices.IconCacheCapacity - 2).Select(i => -5000 - i))
                    Assert.Null(services.GetIconImage(id));
                Assert.Equal(0, services.IconCacheEvictions);
                Assert.Same(first, services.GetIconImage(34));
                Assert.Equal(0, services.IconCacheEvictions);
                foreach (int id in Enumerable.Range(0, 4).Select(i => -7000 - i))
                    Assert.Null(services.GetIconImage(id));
                Assert.Equal(3, services.IconCacheEvictions);
                Assert.Same(first, services.GetIconImage(34));
                Assert.Equal(DesktopServices.IconCacheCapacity, services.IconCacheCount);
                Assert.Equal(1, services.IconBitmapDecodeCount);
                await Task.CompletedTask;
            });
        });
    }

    [Fact]
    public Task Items_data_grid_only_requests_icons_for_realized_rows()
    {
        return RunOnSta(async () =>
        {
            await WithServices(async services =>
            {
                int calls = 0;
                var requestedRows = new HashSet<int>();
                BitmapImage? Loader(int id) { calls++; requestedRows.Add(id); return id == 34 ? services.GetIconImage(id) : null; }
                var items = Enumerable.Range(0, 300).Select(i => new ItemsView.ItemVm(34 + i, "合成物品 " + i, "Synthetic " + i, "分组", "类别", 1, 1, 1, null, null) { IconLoader = Loader }).ToList();
                Assert.Equal(0, calls);

                var grid = new DataGrid
                {
                    AutoGenerateColumns = false, IsReadOnly = true, ItemsSource = items, Width = 620, Height = 230,
                    RowHeight = 28, HeadersVisibility = DataGridHeadersVisibility.None, CanUserAddRows = false,
                    EnableRowVirtualization = true
                };
                var image = new FrameworkElementFactory(typeof(Image));
                image.SetBinding(Image.SourceProperty, new Binding(nameof(ItemsView.ItemVm.Icon)));
                image.SetValue(FrameworkElement.WidthProperty, 20.0);
                image.SetValue(FrameworkElement.HeightProperty, 20.0);
                grid.Columns.Add(new DataGridTemplateColumn { Width = 30, CellTemplate = new DataTemplate { VisualTree = image } });
                grid.Columns.Add(new DataGridTextColumn { Binding = new Binding(nameof(ItemsView.ItemVm.NameZh)), Width = 500 });
                var window = new Window
                {
                    Content = grid, Width = 640, Height = 250, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
                    ShowActivated = false, Left = -32000, Top = -32000, Title = "isolated icon virtualization probe"
                };
                try
                {
                    window.Show();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    grid.UpdateLayout();
                    await Task.Delay(120);
                    Assert.True(calls >= requestedRows.Count);
                    Assert.InRange(requestedRows.Count, 1, 60);
                    Assert.True(requestedRows.Count < items.Count / 4);
                    Assert.Contains(34, requestedRows);
                    Assert.Equal(1, services.IconBitmapDecodeCount);
                    Assert.Equal(1, services.IconCacheMisses);
                }
                finally { window.Close(); }
                await Task.CompletedTask;
            });
        });
    }
}
