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
        public string? Route { get; private set; }
        public void NavigateTo(string routeKey) => Route = routeKey;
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
    public Task Secretary_shortcuts_use_the_main_menu_routes()=>RunOnSta(()=>
    {
        var host = new Host();
        var view = new SecretaryView(null!,host);
        static IEnumerable<System.Windows.Controls.Button> Buttons(DependencyObject node)
        {
            if (node is System.Windows.Controls.Button button) yield return button;
            else foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                foreach (var b in Buttons(child)) yield return b;
        }
        var links = Buttons(view).Where(b=>!Equals(b.Content,"复制全文")).ToList();
        Assert.Equal(11,links.Count);
        string[] expected = ["product-analysis","pilot-hub","asset-wealth","corp-director","macro-economy","custom-prices","物品","instances","生产规划","maintenance","设置"];
        foreach (var (button,route) in links.Zip(expected))
        {
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.Equal(route,host.Route);
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task CatalogueFiltersInternalTypesAndKeepsPublishedNonMarketBlueprintsSearchable()=>RunOnSta(()=>
    {
        var folder=Directory.CreateTempSubdirectory("eve-catalog-").FullName;
        try
        {
            using var services=new DesktopServices(folder);
            using var db=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={services.Db.DbPath};Pooling=False");
            db.Open();
            using var sql=db.CreateCommand();
            sql.CommandText="""
                INSERT INTO sde_groups VALUES(1,1,'人物角色','Character'),(2,5,'伊甸币','PLEX'),(3,9,'蓝图','Blueprint');
                INSERT INTO sde_types(type_id,group_id,name_zh,name_en,volume,packaged_volume,published,market_group_id)
                VALUES(34574,1,'CharacterLegacy14','CharacterLegacy14',0,0,1,12),
                      (29668,2,'伊甸币','PLEX',0,0,1,1923),(44992,2,'伊甸币','PLEX',0,0,1,1923),
                      (101,2,'测试','Testing',0,0,0,1),(102,3,'蓝图甲','Plan',0,0,1,NULL);
                """;
            sql.ExecuteNonQuery();
            foreach(var q in new[]{"","伊甸","plex","4499","44992"})
                Assert.Equal(44992,Assert.Single(ItemsView.Search(services,q,8)).TypeId);
            foreach(var q in new[]{"34574","人物角色","CharacterLegacy","Testing","29668"})
                Assert.Empty(ItemsView.Search(services,q,8));
            Assert.Empty(services.Db.SearchItems("34574"));
            Assert.Equal(102,Assert.Single(ItemsView.Search(services,"蓝图甲",8)).TypeId);
            sql.CommandText="SELECT COUNT(*) FROM sde_types";
            Assert.Equal(5L,sql.ExecuteScalar());
            var view=ItemsView.OpenCatalog(services,new Host());
            view.RefreshList();
            var body=Assert.IsType<System.Windows.Controls.Grid>(((System.Windows.Controls.Grid)view.Content).Children[2]);
            var grid=Assert.Single(body.Children.OfType<System.Windows.Controls.DataGrid>());
            Assert.Equal(ItemsView.Search(services,"",300).Select(i=>i.TypeId),grid.Items.Cast<ItemsView.ItemVm>().Select(i=>i.TypeId));
            var probe=new ItemsView.ItemVm(34,"矿","Ore","","",1,1,1,null,null)
                { IconLoader=_=>throw new InvalidOperationException("Text conversion should not decode an icon") };
            Assert.Equal("34 矿 Ore", probe.ToString());
            var identity=Assert.IsType<System.Windows.Controls.DataGridTemplateColumn>(grid.Columns[0]);
            Assert.Equal(nameof(ItemsView.ItemVm.TypeId),identity.SortMemberPath);
            Assert.Equal(nameof(ItemsView.ItemVm.TypeId),Assert.IsType<System.Windows.Data.Binding>(identity.ClipboardContentBinding).Path.Path);
            var detail=Assert.Single(body.Children.OfType<System.Windows.Controls.GroupBox>());
            var empty=Assert.IsType<System.Windows.Controls.TextBlock>(detail.Content);
            view.SearchWith("44992");
            Assert.Equal(44992,Assert.IsType<ItemsView.ItemVm>(grid.SelectedItem).TypeId);
            var panelContent=Assert.IsType<System.Windows.Controls.Grid>(detail.Content);
            grid.SelectedIndex=-1;
            Assert.Same(empty,detail.Content);
            grid.SelectedIndex=0;
            Assert.Same(panelContent,detail.Content);
            var panel=Assert.IsType<System.Windows.Controls.Grid>(view.Content);
            var left=Assert.IsType<System.Windows.Controls.Border>(panel.Children[0]);
            var content=Assert.IsType<System.Windows.Controls.Grid>(left.Child);
            var tree=Assert.Single(content.Children.OfType<System.Windows.Controls.TreeView>());
            var category=Assert.IsType<System.Windows.Controls.TreeViewItem>(Assert.Single(tree.Items.Cast<object>()));
            Assert.Contains("飞行员服务",category.ToolTip.ToString());
            category.IsExpanded=true;
            var group=Assert.IsType<System.Windows.Controls.TreeViewItem>(category.Items[0]);
            Assert.Contains("飞行员执照",group.ToolTip.ToString());
            group.IsSelected=true;
            view.Measure(new Size(1280,800));
            view.Arrange(new Rect(0,0,1280,800));
            return Task.CompletedTask;
        }
        finally{Directory.Delete(folder,true);}
    });

    [Fact]
    public void PlexShowsUnitAndMonthlyTotalsOnBothSides()
    {
        Assert.Equal($"卖一：{5505000:N2} ISK    ·    月卡（500 枚）：{2752500000L:N2} ISK",ItemsView.PlexQuote("卖一",5505000));
        Assert.Contains($"{2630000000L:N2}",ItemsView.PlexQuote("买一",5260000));
        Assert.EndsWith("—",ItemsView.PlexQuote("买一",null));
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
