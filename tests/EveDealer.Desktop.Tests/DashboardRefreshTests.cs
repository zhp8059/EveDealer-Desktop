using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using EveDealer.Core.Configuration;
using EveDealer.Core.Services;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Desktop;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using InventionQuote = EveDealer.Desktop.Views.InventionScreenshot.Quote;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed partial class DashboardRefreshTests
{
    [Fact]
    public Task GateRouteSurvivesBrowsingButNotAChangedAvoidList()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var view=new PortalView(s.Portal,new Host(),"星图与跳跃");
        var atlas=await s.Portal.Atlas();
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        typeof(PortalView).GetMethod("ApplyAtlas",flags)!.Invoke(view,[atlas]);
        view.Modes.SelectedIndex=1;
        view.Start.Text="30000142";
        view.End.Text="30002187";
        await (Task)typeof(PortalView).GetMethod("Calculate",flags)!.Invoke(view,[CancellationToken.None])!;
        var path=Field<IReadOnlyList<long>>(view,"currentPath");
        Assert.True(path.Count>1);
        view.Modes.SelectedIndex=2;
        Assert.Empty(Field<IReadOnlyList<long>>(view,"currentPath"));
        view.FocusStar(30002187);
        Assert.Single(Field<DataGrid>(view,"grid").Items.Cast<object>());
        view.Modes.SelectedIndex=1;
        Assert.Equal(path,Field<IReadOnlyList<long>>(view,"currentPath"));
        Assert.Equal(path.Count,Field<DataGrid>(view,"grid").Items.Count);
        view.Modes.SelectedIndex=2;
        view.Avoid.Text=path[1].ToString();
        view.Modes.SelectedIndex=1;
        Assert.Empty(Field<IReadOnlyList<long>>(view,"currentPath"));
        Assert.Equal(Visibility.Collapsed,view.Results.Visibility);
    }));

    [Fact]
    public void BundledMarketGroupsFollowCatalogDisplayOrder()
    {
        using var stream=typeof(ItemsView).Assembly.GetManifestResourceStream("market-groups.json")!;
        var groups=System.Text.Json.JsonSerializer.Deserialize<SdeMarketGroup[]>(stream)!;
        Assert.NotEmpty(groups);
        Assert.Equal(groups.Length,groups.Select(g=>g.Id).Distinct().Count());
        var comparer=StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"),true);
        var expected=groups.OrderBy(g=>char.IsAsciiLetterOrDigit(g.Name[0]) ? 0 : 1)
            .ThenBy(g=>g.Name,comparer).ThenBy(g=>g.Id);
        Assert.Equal(expected.Select(g=>g.Id),groups.Select(g=>g.Id));
    }

    [Fact]
    public Task MarketTreeSortsVisibleSiblingsByNameThenId()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        SdeMarketGroup[] groups=[
            new(9,0,"制造","Manufacture",0),new(8,0,"B组","B",0),
            new(6,9,"子类","Child",0),new(5,9,"子类","Child",0),
            new(4,9,"A类","Alpha",0),new(3,9,"D类","Delta",0)
        ];
        var types=groups.Skip(1).Select(g=>new SdeTypeRecord(100+g.Id,18,g.Name,g.English,1,1,true,g.Id)).ToList();
        s.Db.ReplaceSdeData("test",[new(18,4,"测试","Test")],types,[],[]);
        using(var conn=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd=conn.CreateCommand();
            cmd.CommandText="UPDATE sde_meta SET value=$json WHERE key='market_groups'";
            cmd.Parameters.AddWithValue("$json",System.Text.Json.JsonSerializer.Serialize(groups));
            Assert.Equal(1,cmd.ExecuteNonQuery());
        }
        var view=ItemsView.OpenCatalog(s,new Host());
        view.RefreshList();
        var tree=Field<TreeView>(view,"_categoryTree");
        var filter=Field<TextBox>(view,"_filter");
        static string[] Names(ItemsControl parent)=>parent.Items.Cast<TreeViewItem>()
            .Select(x=>System.Windows.Automation.AutomationProperties.GetName(x)).ToArray();
        var window=new Window{Content=view,Width=1280,Height=800,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
        try
        {
            window.Show();
            Assert.Equal(new[]{"B组","制造"},Names(tree));
            var root=(TreeViewItem)tree.Items[1];
            root.IsExpanded=true;
            Assert.Equal(new[]{"A类","D类","子类","子类"},Names(root));
            root.IsExpanded=false;
            filter.Text="Child";
            window.UpdateLayout();
            root=Assert.Single(tree.Items.Cast<TreeViewItem>());
            Assert.Equal(new[]{"子类","子类"},Names(root));
            var grid=Field<DataGrid>(view,"_grid");
            foreach(int i in new[]{0,1})
            {
                ((TreeViewItem)root.Items[i]).IsSelected=true;
                Assert.Equal(105+i,Assert.Single(grid.Items.Cast<ItemsView.ItemVm>()).TypeId);
            }
        }
        finally{window.Close();}
        return Task.CompletedTask;
    }));

    [Fact]
    public Task MarketTreeUsesFullPathsAndPagesAllDescendants()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var ore=Enumerable.Range(1,301).Select(i=>new SdeTypeRecord(i,18,$"矿物{i:D3}","Ore",1,1,true,1857)).ToList();
        ore.Add(new(999,18,"芯片","Implant",1,1,true,1476));
        s.Db.ReplaceSdeData("snapshot",[new(18,4,"同一物品组","Same group")],ore,[],[]);
        var view=ItemsView.OpenCatalog(s,new Host());
        var window=new Window{Content=view,Width=1280,Height=800,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
        try
        {
            window.Show();
            view.RefreshList();
            var tree=Field<TreeView>(view,"_categoryTree");
            var filter=Field<TextBox>(view,"_filter");
            var grid=Field<DataGrid>(view,"_grid");
            var next=Field<Button>(view,"_next");
            static TreeViewItem Find(ItemsControl parent,string title)=>parent.Items.Cast<TreeViewItem>()
                .Single(x=>System.Windows.Automation.AutomationProperties.GetName(x)==title);
            window.UpdateLayout();
            var make=Find(tree,"制造和研究");
            make.IsSelected=true;
            Assert.Equal(300,grid.Items.Count);
            Assert.True(next.IsEnabled);
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(301,Assert.Single(grid.Items.Cast<ItemsView.ItemVm>()).TypeId);
            Assert.False(next.IsEnabled);
            grid.SelectedIndex=0;
            view.SearchWith("999");
            Assert.Equal(999,Assert.IsType<ItemsView.ItemVm>(grid.SelectedItem).TypeId);
            view.SearchWith("");
            Assert.Equal(301,Assert.IsType<ItemsView.ItemVm>(grid.SelectedItem).TypeId);
            filter.Text="导弹植入体";
            window.UpdateLayout();
            var leaf=Find(Find(Find(Find(tree,"植入体和增效剂"),"植入体"),"技能增强"),"导弹植入体");
            leaf.IsSelected=true;
            Assert.Equal(999,Assert.Single(grid.Items.Cast<ItemsView.ItemVm>()).TypeId);
            Assert.Equal(Visibility.Collapsed,next.Visibility);
            Assert.Contains("植入体和增效剂 / 植入体 / 技能增强 / 导弹植入体",Field<TextBlock>(view,"_titleLabel").Text);
            filter.Text="Minerals";
            window.UpdateLayout();
            Assert.True(Find(Find(tree,"制造和研究"),"材料").IsExpanded);
            filter.Clear();
            window.UpdateLayout();
            Assert.True(Find(Find(Find(Find(tree,"植入体和增效剂"),"植入体"),"技能增强"),"导弹植入体").IsSelected);
            s.Db.ReplaceSdeData("snapshot",[new(18,4,"同一物品组","Same group")],[ore[0]],[],[]);
            view.RefreshList();
            Assert.Same(Find(tree,"制造和研究"),Assert.Single(tree.Items.Cast<TreeViewItem>()));
            Assert.Single(grid.Items.Cast<ItemsView.ItemVm>());
            await Task.CompletedTask;
        }
        finally{window.Close();}
    }));

    [Fact]
    public Task JumpPlannerGroupsHullsAndPricesTheSelectedShip()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var view=new PortalView(s.Portal,new Host(),"星图与跳跃");
        var atlas=await s.Portal.Atlas();
        var apply=typeof(PortalView).GetMethod("ApplyAtlas",BindingFlags.Instance|BindingFlags.NonPublic)!;
        apply.Invoke(view,[atlas]);
        var window=new Window{Content=view,Width=1150,Height=760,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();
            view.Start.Text="30000240";
            view.End.Text="30000247";
            view.Modes.SelectedIndex=2;
            Assert.Equal(atlas.Ships.Ships.Select(x=>x.GroupId).Distinct().Count(),view.ShipGroups.Items.Count);
            Assert.Equal("航空母舰",view.ShipGroups.Text);
            Assert.Equal("执政官级",view.Ships.Text);
            Assert.Contains("氦同位素",view.RangeText.Text);
            view.Ships.SelectedItem=atlas.Ships.Ships.Single(x=>x.TypeId==23915);
            Assert.Equal("航空母舰",view.ShipGroups.Text);
            Assert.Equal("奇美拉级",view.Ships.Text);
            await WaitUntil(()=>view.Hops.Items.Count==1,"航母路线");
            Assert.Contains("氮同位素",view.HopCost.Text);

            view.ShipGroups.Text="战略货舰";
            Assert.Empty(view.Hops.Items);
            Assert.Equal(atlas.Ships.Ships.Count(x=>x.GroupId==902),view.Ships.Items.Count);
            view.Ships.SelectedItem=atlas.Ships.Ships.Single(x=>x.TypeId==28846);
            Assert.Contains("2050 氢同位素/ly",view.RangeText.Text);
            view.Jf.SelectedIndex=0;
            Assert.Contains("4100 氢同位素/ly",view.RangeText.Text);
            view.Jfc.SelectedIndex=0;
            Assert.Contains("8200 氢同位素/ly",view.RangeText.Text);
            await WaitUntil(()=>view.Hops.Items.Count==1,"游牧者级路线");
            Assert.Contains("氢同位素",view.HopCost.Text);
            view.Ships.SelectedItem=atlas.Ships.Ships.Single(x=>x.TypeId==28844);
            Assert.Empty(view.Hops.Items);
            Assert.Contains("10000 氮同位素/ly",view.RangeText.Text);
            view.Jf.SelectedIndex=5;
            Assert.Contains("5000 氮同位素/ly",view.RangeText.Text);
            view.Jfc.SelectedIndex=5;
            Assert.Contains("2500 氮同位素/ly",view.RangeText.Text);
            await WaitUntil(()=>view.Hops.Items.Count==1,"奥鸟级路线");
            Assert.Contains("氮同位素",view.HopCost.Text);
            apply.Invoke(view,[atlas]);
            Assert.Equal("战略货舰",view.ShipGroups.Text);
            Assert.Equal("奥鸟级",view.Ships.Text);
        }
        finally {window.Close();}
    }));

    [Fact]
    public Task JumpReportRestoresUnchangedHopsAndRejectsChangedInput()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var view=new PortalView(s.Portal,new Host(),"星图与跳跃");
        var atlas=await s.Portal.Atlas();
        typeof(PortalView).GetMethod("ApplyAtlas",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(view,[atlas]);
        var window=new Window{Content=view,Width=1150,Height=760,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();
            view.Start.Text="30000240";
            view.End.Text="30000247";
            view.Modes.SelectedIndex=2;
            await WaitUntil(()=>view.Hops.Items.Count==1,"旗舰跳跃");
            var rows=view.Hops.ItemsSource;
            Assert.Contains("通行条件未验证",view.HopTime.Text);
            view.Modes.SelectedIndex=1;
            Assert.Empty(Field<IReadOnlyList<long>>(view,"currentPath"));
            view.Modes.SelectedIndex=2;
            Assert.Same(rows,view.Hops.ItemsSource);
            Assert.Equal(new long[]{30000240,30000247},Field<IReadOnlyList<long>>(view,"currentPath"));
            view.Jfc.SelectedIndex=3;
            Assert.Empty(view.Hops.Items);
            await WaitUntil(()=>view.Hops.Items.Count==1,"重新计算燃料");
            Assert.NotSame(rows,view.Hops.ItemsSource);
            view.Avoid.Text="30000247";
            Assert.Empty(view.Hops.Items);
            await WaitUntil(()=>view.JumpReport.IsVisible,"不可达提示");
            Assert.Contains("避开",view.HopTime.Text);
            Assert.Empty(Field<IReadOnlyList<long>>(view,"currentPath"));
        }
        finally{window.Close();}
    }));

    [Fact]
    public Task LocalScanCountsOnlyDisplayableTargetsAndTrimsTheRoster()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        var view=new PortalView(s.Portal,new Host(),"定向扫描");
        var editor=Assert.Single(((DockPanel)view.Content).Children.OfType<TextBox>());
        var button=(Button)Field<WrapPanel>(view,"bar").Children[0];
        var table=Field<DataGrid>(view,"grid");
        var status=Field<TextBlock>(view,"status");
        editor.Text="987654321987654321987654321\tA\tBad\t9 km\r\n34\tA\tShip\t-\n34\tB\tShip\t1 km\n34\tshort";
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Single(table.Items.Cast<object>());
        Assert.Contains("2 个目标",status.Text);
        Assert.Contains("可见距离 1",status.Text);
        Assert.Contains("跳过 2 行",status.Text);
        editor.Text="  Pilot  \r\npILOt\nScout  ";
        Assert.Empty(table.Items);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(2,table.Items.Count);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task HoldingsReloadPreservesNestedLocationsAndClearsAnEmptySnapshot()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var view=new HoldingsView(s,new Host());
        var grid=Field<DataGrid>(view,"_grid");
        async Task Reload()
        {
            view.RefreshData();
            await WaitUntil(()=>!Field<bool>(view,"_isLoading"),"读取蓝图实物");
        }
        await Reload();
        Assert.Equal(Visibility.Collapsed,grid.Visibility);
        s.Characters.ReplaceAssets(7,"character",[new(7,"character",100,35,55000,"station","Hangar",1,true,false),
            new(7,"character",101,36,100,"item","Cargo",1,true,false)]);
        s.Characters.UpsertUniverseNames([(55000,"Station","station"),(35,"Outer","inventory_type"),(36,"Inner","inventory_type")]);
        s.Characters.ReplaceBlueprints(7,"character",[new(7,"character",102,691,101,"Cargo",-2,20,10,3)]);
        await Reload();
        Assert.Equal(Visibility.Visible,grid.Visibility);
        var row=Assert.Single(grid.Items.Cast<object>());
        var place=(string)row.GetType().GetProperty("PlaceDetails")!.GetValue(row)!;
        Assert.Contains("Outer #100",place);
        Assert.Contains("Inner #101",place);
        grid.SelectedIndex=0;
        s.Characters.ReplaceBlueprints(7,"character",[]);
        await Reload();
        Assert.Empty(grid.Items);
        Assert.Null(grid.SelectedItem);
        Assert.Equal(Visibility.Collapsed,grid.Visibility);
    }));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task IdleCheckCountsVisibleRowsAndTimerTicksOnlyWhileAttached(bool closeWindow)=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var shell=new MainWindow(s){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        var timer=Field<DispatcherTimer>(shell,"observations");
        try
        {
            shell.Show();
            var grid=new DataGrid{IsReadOnly=true,AutoGenerateColumns=false};
            grid.Columns.Add(new DataGridTextColumn{Header="物品"});
            shell.PageHost.Content=grid;
            var probe=new MainWindow.IdleActivity(shell,grid);
            Assert.False(timer.IsEnabled);
            var fired=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            timer.Tick+=(_,_)=>{timer.Stop();fired.TrySetResult();};
            async Task Fire()
            {
                fired=new(TaskCreationOptions.RunContinuationsAsynchronously);
                timer.Interval=TimeSpan.FromMilliseconds(20);
                timer.Start();
                await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            using var cleanup=probe;
            var start=probe.UiCpuTime();
            Assert.True(start>=TimeSpan.Zero);
            probe.Reset(System.Diagnostics.Stopwatch.GetTimestamp());
            await Task.Run(()=>Assert.Throws<InvalidOperationException>(()=>probe.UiCpuTime()));
            grid.ItemsSource=new[]{"三钛合金"};
            shell.UpdateLayout();
            Assert.True(probe.LoadedRows>0);
            Assert.True(probe.Layouts>0);
            grid.ItemsSource=null;
            shell.UpdateLayout();
            Assert.True(probe.UnloadedRows>0);
            Assert.Equal(probe.Layouts,probe.LayoutOffsetsMs.Count);
            Assert.True(probe.LayoutOffsetsMs[0]>=0);
            Assert.Equal(probe.LayoutOffsetsMs.Order(),probe.LayoutOffsetsMs);
            probe.Reset();
            Assert.Empty(probe.LayoutOffsetsMs);
            grid.ItemsSource=new[]{"类晶体胶矿"};
            shell.UpdateLayout();
            Assert.True(probe.Layouts>0);
            Assert.Empty(probe.LayoutOffsetsMs);
            await Fire();
            Assert.Equal(1,probe.Ticks);
            Assert.True(probe.UiCpuTime()>=start);
            if(closeWindow)shell.Close();
            else probe.Dispose();
            probe.Reset();
            grid.ItemsSource=new[]{"类晶体胶矿"};
            shell.UpdateLayout();
            await Fire();
            Assert.Equal((0,0,0,0),(probe.Layouts,probe.LoadedRows,probe.UnloadedRows,probe.Ticks));
        }
        finally{timer.Stop();shell.Close();}
    }));

    [Fact]
    public Task Preview96DetachedRefiningTabsKeepDistinctInputs()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        var shell=new MainWindow(s){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            shell.Show();
            shell.NavigateToImmediate("appraisal");
            var view=Assert.IsType<AppraisalView>(shell.PageHost.Content);
            var quote=Field<TextBox>(view,"_appraisalInputBox");
            quote.Text="34 x12";
            var mix=Field<Dictionary<int,long>>(view,"_mix");
            mix[1230]=250;
            shell.Detach(null,new RoutedEventArgs());
            var window=Window.GetWindow(view);
            Assert.NotSame(shell,window);
            shell.NavigateTo("smelting");
            var tab=Assert.IsType<TabItem>(Field<TabControl>(view,"_tabs").SelectedItem);
            var ore=Assert.Single(Assert.IsType<DockPanel>(tab.Content).Children.OfType<TextBox>());
            ore.Text="1230 x99";
            shell.NavigateTo("refining");
            Assert.Equal("refining",view.SelectedRoute);
            shell.NavigateTo("appraisal");
            window.Close();
            Assert.Same(view,shell.PageHost.Content);
            Assert.Equal("appraisal",view.SelectedRoute);
            Assert.Equal("34 x12",quote.Text);
            Assert.Equal("1230 x99",ore.Text);
            Assert.Equal(250,mix[1230]);
        }
        finally{shell.Close();}
        return Task.CompletedTask;
    }));

    [Fact]
    public Task HiddenIndustryPagesUseTheNewPilotOnReturn()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),"""{"AutomaticFees":true}""");
        foreach(var id in new[]{1,2})s.Db.SaveToken(new(id,"P"+id,"publicData","","",0,false));
        s.Characters.ReplaceSkills(2,[new(2,16622,5,5,0),new(2,3446,5,5,0)]);
        s.ExtendedStore.ReplaceSdeExtendedData([
            new(1,"水","Water",1800,20,20,"""[{"type_id":10,"quantity":3000}]""","[]")
        ],[],[]);
        s.ExtendedStore.UpsertCustomPrice(20,"水",1000);
        var shell=new MainWindow(s){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            shell.Show();
            shell.RefreshCharactersDropdown(1);
            shell.NavigateToImmediate("蓝图计算");
            var calc=Assert.IsType<BlueprintCalcView>(shell.PageHost.Content);
            shell.NavigateToImmediate("planets");
            var planets=Assert.IsType<PlanetsView>(shell.PageHost.Content);
            var detail=Field<TextBox>(planets,"_planDetailBox");
            Assert.Contains("利润/小时 34,200.00",detail.Text);
            shell.NavigateToImmediate("refining");
            shell.RefreshCharactersDropdown(2);
            Assert.Contains("利润/小时 34,200.00",detail.Text);
            shell.NavigateTo("planets");
            Assert.Same(planets,shell.PageHost.Content);
            Assert.Contains("利润/小时 36,450.00",detail.Text);
            shell.NavigateTo("蓝图计算");
            Assert.Same(calc,shell.PageHost.Content);
            Assert.Equal("3.375",Field<TextBox>(calc,"_salesTaxBox").Text);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        finally{shell.Close();}
    }));

    [Fact]
    public Task IndustryNavigationKeepsOnlyLocalCalculatorsMounted()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var shell=new MainWindow(s){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            shell.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source=new Uri("/EveDealer.Desktop;component/Themes/LightTheme.xaml",UriKind.Relative)
            });
            shell.Show();
            async Task<UserControl> Open(string route)
            {
                shell.NavigateToImmediate(route);
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                shell.UpdateLayout();
                var page=Assert.IsAssignableFrom<UserControl>(shell.PageHost.Content);
                Assert.True(page.IsVisible);
                return page;
            }
            var calc=Assert.IsType<BlueprintCalcView>(await Open("蓝图计算"));
            var search=Field<TextBox>(calc,"_searchBox");
            Assert.True(search.IsVisible);
            search.Text="123";
            var fee=Field<TextBox>(calc,"_salesTaxBox");
            fee.Text="2.25";
            var appraisal=Assert.IsType<AppraisalView>(await Open("refining"));
            var planets=Assert.IsType<PlanetsView>(await Open("planets"));
            Assert.True(calc.IsLoaded && appraisal.IsLoaded);
            Assert.False(calc.IsVisible || appraisal.IsVisible);
            Assert.False(ApplicationCommands.Find.CanExecute(null,calc));
            Assert.Same(calc,await Open("蓝图计算"));
            Assert.True(ApplicationCommands.Find.CanExecute(null,calc));
            Assert.Equal("123",search.Text);
            Assert.Equal("2.25",fee.Text);
            Assert.Same(appraisal,await Open("smelting"));
            Assert.Equal("smelting",appraisal.SelectedRoute);
            Assert.Same(planets,await Open("planets"));
            var colony=Field<PilotDataView>(planets,"_colonies");
            Assert.IsType<TabItem>(colony.Parent).IsSelected=true;
            shell.UpdateLayout();
            Assert.True(colony.IsVisible);
            Assert.Same(calc,await Open("蓝图计算"));
            Assert.False(colony.IsLoaded);
            shell.Detach(null,new RoutedEventArgs());
            var floating=Window.GetWindow(calc);
            Assert.NotSame(shell,floating);
            Assert.Same(appraisal,await Open("refining"));
            Assert.Same(floating,Window.GetWindow(calc));
            floating.Close();
            Assert.Same(calc,shell.PageHost.Content);
            Assert.Same(shell,Window.GetWindow(calc));
            await Open("home");
            Assert.False(calc.IsLoaded || planets.IsLoaded || appraisal.IsLoaded);
        }
        finally{shell.Close();}
    }));

    [Fact]
    public Task PlanetChainFilteringKeepsTreeAndResetsEmptySelection()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        void Load(int seconds)=>s.ExtendedStore.ReplaceSdeExtendedData([
            new(1,"水","Water",1800,20,20,"""[{"type_id":10,"quantity":3000}]""","[]"),
            new(2,"冷却剂","Coolant",seconds,30,5,"""[{"type_id":20,"quantity":40}]""","[]"),
            new(3,"冷气","Cold",3600,40,5,"""[{"type_id":20,"quantity":40}]""","[]")
        ],[],[]);
        Load(3600);
        var view=new PlanetsView(s,new Host());
        view.RefreshData();
        var grid=Field<DataGrid>(view,"_chainListGrid");
        var search=Field<TextBox>(view,"_chainSearchBox");
        var tier=Field<ComboBox>(view,"_chainTierBox");
        var tree=Field<TreeView>(view,"_chainTree");
        var title=Field<TextBlock>(view,"_chainTitleText");
        var usage=Field<TextBlock>(view,"_chainUsageText");
        var state=Field<TextBlock>(view,"_statusText");
        var source=grid.ItemsSource;
        grid.Items.SortDescriptions.Add(new("Name",System.ComponentModel.ListSortDirection.Descending));
        search.Text="coo";
        var selected=Assert.Single(grid.Items.Cast<object>());
        var node=Assert.IsType<TreeViewItem>(tree.Items[0]);
        node.IsExpanded=false;
        search.Text="冷";
        Assert.Equal(2,grid.Items.Count);
        Assert.Same(source,grid.ItemsSource);
        Assert.Same(selected,grid.SelectedItem);
        Assert.Single(grid.Items.SortDescriptions);
        Assert.Same(node,tree.Items[0]);
        Assert.False(node.IsExpanded);
        tier.SelectedIndex=1;
        Assert.Empty(grid.Items);
        Assert.Empty(tree.Items);
        Assert.Empty(usage.Text);
        Assert.Contains("没有匹配",title.Text);
        int resets=0;
        ((System.Collections.Specialized.INotifyCollectionChanged)grid.Items).CollectionChanged+=(_,_)=>resets++;
        search.Text="无匹配";
        Assert.Equal(0,resets);
        search.Text="冷";
        tier.SelectedIndex=2;
        Assert.Equal(2,grid.Items.Count);
        Assert.DoesNotContain("没有匹配",state.Text);
        grid.SelectedIndex=-1;
        Assert.Empty(tree.Items);
        Assert.Empty(usage.Text);
        Assert.Contains("请选择",title.Text);
        search.Text="Coolant";
        Assert.Contains("3600 秒",title.Text);
        Load(7200);
        view.RefreshData();
        Assert.Contains("7200 秒",title.Text);
        Assert.Single(grid.Items.Cast<object>());
        return Task.CompletedTask;
    }));

    private static void SeedPlanetProducts(DesktopServices s,int count)
    {
        // Synthetic output IDs overlap the bundled catalog. Keep names and recipes in the same fixture.
        var products=Enumerable.Range(0,count).Select(i=>
        {
            var label=i.ToString(count>100?"D3":"D2");
            return new SdePlanetSchematicRow(100+i,"产物"+label,"Product"+label,1800,1000+i,20,
                """[{"type_id":10,"quantity":3000}]""","[]");
        }).ToList();
        s.Db.ReplaceSdeData("test",[new(1,6,"物品","Item")],
            [new(10,1,"原料","Input",1,1,true,1),..products.Select(p=>
                new SdeTypeRecord(p.OutputTypeId,1,p.NameZh,p.NameEn,1,1,true,1))],[],[]);
        s.ExtendedStore.ReplaceSdeExtendedData(products,[],[]);
    }

    [Fact]
    public Task PlanetFilterCommitsCompositionOnceAndClearsWithUndo()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        SeedPlanetProducts(s,12);
        var view=new PlanetsView(s,new Host());
        var window=new Window{Content=view,Width=1100,Height=800,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
        try
        {
            var tabs=Assert.Single(((Grid)view.Content).Children.OfType<TabControl>());
            view.RefreshData();
            window.Show();
            foreach(var plan in new[]{false,true})
            {
                tabs.SelectedIndex=plan?1:0;
                if(plan) Assert.Single(((Grid)tabs.SelectedContent).Children.OfType<Expander>()).IsExpanded=true;
                window.UpdateLayout();
                var grid=Field<DataGrid>(view,plan?"_planGrid":"_chainListGrid");
                var box=Field<TextBox>(view,plan?"_planSearchBox":"_chainSearchBox");
                bool KeyDown(Key key)
                {
                    var e=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(box),Environment.TickCount,key)
                        {RoutedEvent=Keyboard.KeyDownEvent};
                    box.RaiseEvent(e);
                    return e.Handled;
                }
                var ime=new TextComposition(InputManager.Current,box,"",TextCompositionAutoComplete.Off);
                void Compose(RoutedEvent phase)=>box.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,ime)
                    {RoutedEvent=phase,Handled=phase==TextCompositionManager.TextInputEvent});
                box.Text="Product01";
                var selected=Assert.Single(grid.Items.Cast<object>());
                int changes=0;
                grid.SelectionChanged+=(_,_)=>changes++;
                Compose(TextCompositionManager.PreviewTextInputStartEvent);
                box.Text="chan";
                Assert.Same(selected,grid.SelectedItem);
                Assert.False(KeyDown(Key.Escape));
                Assert.False(KeyDown(Key.Enter));
                Assert.Equal("chan",box.Text);
                box.Text="Product01"; // Cancel composition and restore the original query.
                Compose(TextCompositionManager.TextInputEvent);
                Assert.Same(selected,grid.SelectedItem);
                Assert.Equal(0,changes);
                Compose(TextCompositionManager.PreviewTextInputStartEvent);
                box.Text="chan";
                box.Text="产物01";
                Compose(TextCompositionManager.TextInputEvent);
                Assert.Equal(0,changes);
                box.CaretIndex=box.Text.Length;
                KeyDown(Key.Left);
                Assert.Equal(box.Text.Length-1,box.CaretIndex);
                Assert.True(KeyDown(Key.Escape));
                Assert.Empty(box.Text);
                Assert.Equal(12,grid.Items.Count);
                Assert.Same(selected,grid.SelectedItem);
                Assert.False(KeyDown(Key.Escape));
                Assert.True(box.Undo());
                Assert.Equal("产物01",box.Text);
                Assert.Same(selected,Assert.Single(grid.Items.Cast<object>()));
                Assert.True(box.Redo());
                Assert.Equal(12,grid.Items.Count);
                Compose(TextCompositionManager.PreviewTextInputStartEvent);
                box.Text="产物03";
                Compose(TextCompositionManager.TextInputEvent);
                Assert.Equal("产物03",grid.Columns[1].OnCopyingCellClipboardContent(Assert.Single(grid.Items.Cast<object>())));
                Assert.Same(grid.Items[0],grid.SelectedItem);
                Compose(TextCompositionManager.PreviewTextInputStartEvent);
                box.Text="无匹配";
                box.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice,Environment.TickCount,box,grid)
                    {RoutedEvent=Keyboard.LostKeyboardFocusEvent});
                Assert.Empty(grid.Items);
                box.Clear();
                Assert.Equal(12,grid.Items.Count);
            }
        }
        finally{window.Close();}
        return Task.CompletedTask;
    }));

    [Fact]
    public Task PlanetFilteringKeepsSelectedCellsWhenRowsMove()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        SeedPlanetProducts(s,80);
        var view=new PlanetsView(s,new Host());
        var window=new Window{Content=view,Width=1100,Height=800,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
        try
        {
            window.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source=new Uri("/EveDealer.Desktop;component/Themes/LightTheme.xaml",UriKind.Relative)
            });
            var tabs=Assert.Single(((Grid)view.Content).Children.OfType<TabControl>());
            view.RefreshData();
            window.Show();
            foreach(var plan in new[]{false,true})
            {
                tabs.SelectedIndex=plan?1:0;
                var grid=Field<DataGrid>(view,plan?"_planGrid":"_chainListGrid");
                var search=Field<TextBox>(view,plan?"_planSearchBox":"_chainSearchBox");
                search.Text="Product00";
                window.UpdateLayout();
                var first=grid.SelectedItem;
                search.Text="无匹配";
                window.UpdateLayout();
                Assert.Null(grid.SelectedItem);
                Assert.Empty(grid.SelectedCells);
                search.Text="产物00";
                window.UpdateLayout();
                Assert.Same(first,grid.SelectedItem);
                Assert.Equal(grid.Columns.Count,grid.SelectedCells.Count);
                Assert.Equal("产物00",grid.Columns[1].OnCopyingCellClipboardContent(first));
                int changes=0, notifications=0;
                ((System.Collections.Specialized.INotifyCollectionChanged)grid.Items).CollectionChanged+=(_,_)=>notifications++;
                search.Clear();
                window.UpdateLayout();
                Assert.Equal(80,grid.Items.Count);
                Assert.Same(first,grid.SelectedItem);
                Assert.Equal(79,notifications);
                search.Text="Product01";
                window.UpdateLayout();
                var item=Assert.Single(grid.Items.Cast<object>());
                grid.Items.SortDescriptions.Add(new(plan?"TargetName":"Name",System.ComponentModel.ListSortDirection.Descending));
                window.UpdateLayout();
                grid.SelectedCellsChanged+=(_,_)=>changes++;
                foreach(var (term,index) in new[]{("Product0",8),("产物01",0),("",78),("Product01",0)})
                {
                    var oldCount=grid.Items.Count;
                    notifications=0;
                    search.Text=term;
                    window.UpdateLayout();
                    Assert.Equal(index,grid.SelectedIndex);
                    Assert.Same(item,grid.SelectedItem);
                    Assert.Equal(grid.Columns.Count,grid.SelectedCells.Count);
                    Assert.All(grid.SelectedCells,cell=>Assert.Same(item,cell.Item));
                    Assert.Equal(0,changes);
                    if(Math.Abs(grid.Items.Count-oldCount)==79)Assert.Equal(1,notifications);
                    Assert.Equal("产物01",grid.Columns[1].OnCopyingCellClipboardContent(item));
                }
                search.Text="无匹配";
                window.UpdateLayout();
                Assert.Empty(grid.SelectedCells);
                Assert.True(changes>0);
                changes=0;
                search.Clear();
                window.UpdateLayout();
                Assert.Equal(80,grid.Items.Count);
                Assert.NotNull(grid.SelectedItem);
                Assert.Equal("产物79",grid.SelectedItem.ToString());
                Assert.True(changes>0);
                grid.CurrentCell=new DataGridCellInfo(grid.SelectedItem,grid.Columns[1]);
                var cell=Assert.IsType<DataGridCell>(grid.Columns[1].GetCellContent(grid.SelectedItem).Parent);
                cell.Focus();
                changes=0;
                cell.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(grid),0,Key.Down)
                    {RoutedEvent=Keyboard.KeyDownEvent});
                window.UpdateLayout();
                Assert.Equal("产物78",grid.SelectedItem.ToString());
                Assert.True(changes>0);
                Assert.Equal("产物78",grid.Columns[1].OnCopyingCellClipboardContent(grid.SelectedItem));
                Assert.Contains("产物78",plan?Field<TextBox>(view,"_planDetailBox").Text:Field<TextBlock>(view,"_chainTitleText").Text);
                foreach(var index in new[]{79,0})
                {
                    grid.SelectedIndex=index;
                    grid.ScrollIntoView(grid.SelectedItem);
                    window.UpdateLayout();
                    var name=index==79?"产物00":"产物79";
                    Assert.Equal(name,Assert.IsType<TextBlock>(grid.Columns[1].GetCellContent(grid.SelectedItem)).Text);
                    Assert.Equal(name,grid.Columns[1].OnCopyingCellClipboardContent(grid.SelectedItem));
                    Assert.Equal(grid.Columns.Count,grid.SelectedCells.Count);
                    Assert.Contains(name,plan?Field<TextBox>(view,"_planDetailBox").Text:Field<TextBlock>(view,"_chainTitleText").Text);
                }
            }
        }
        finally{window.Close();}
        return Task.CompletedTask;
    }));

    [Fact]
    public Task PlanetFilterReusesRowsAcrossTabsButReleasesThemWithPage()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        SeedPlanetProducts(s,12);
        var page=new PlanetsView(s,new Host());
        var shell=new Window{Content=page,Width=1200,Height=840,ShowActivated=false,ShowInTaskbar=false,Opacity=0};
        try
        {
            var tabs=Assert.Single(((Grid)page.Content).Children.OfType<TabControl>());
            page.RefreshData();
            shell.Show();
            async Task Layout()
            {
                shell.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            foreach(bool plan in new[]{false,true})
            {
                tabs.SelectedIndex=plan?1:0;
                var grid=Field<DataGrid>(page,plan?"_planGrid":"_chainListGrid");
                var box=Field<TextBox>(page,plan?"_planSearchBox":"_chainSearchBox");
                await Layout();
                Assert.Equal(plan?11:4,grid.Columns.Count);
                Assert.True(grid.IsReadOnly);
                var rows=grid.Items.Cast<object>().Select(grid.ItemContainerGenerator.ContainerFromItem).OfType<DataGridRow>().ToHashSet();
                Assert.True(rows.Count>1);
                box.Text="无匹配";
                await Layout();
                tabs.SelectedIndex=plan?0:1;
                await Layout();
                Assert.False(grid.IsLoaded);
                shell.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source=new Uri($"/EveDealer.Desktop;component/Themes/LightTheme.xaml",UriKind.Relative)
                });
                tabs.SelectedIndex=plan?1:0;
                await Layout();
                box.Clear();
                await Layout();
                Assert.Equal(12,grid.Items.Count);
                Assert.Equal(plan?11:4,grid.Columns.Count);
                Assert.True(grid.IsReadOnly);
                var first=Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));
                Assert.Contains(first,rows);
                Assert.Same(grid.SelectedItem,first.Item);
                Assert.Equal("产物00",Assert.IsType<TextBlock>(grid.Columns[1].GetCellContent(first)).Text);
                Assert.Equal("产物00",grid.Columns[1].OnCopyingCellClipboardContent(first.Item));

                box.Text="无匹配";
                await Layout();
                shell.Content=null;
                await Layout();
                shell.Content=page;
                await Layout();
                box.Text="Product03";
                await Layout();
                var next=Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));
                Assert.DoesNotContain(next,rows);
                Assert.Equal("产物03",Assert.IsType<TextBlock>(grid.Columns[1].GetCellContent(next)).Text);
            }
        }
        finally{shell.Close();}
    }));

    [Fact]
    public Task PlanetFilterReusesRowsWithoutStaleValues()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        SeedPlanetProducts(s,80);
        s.ExtendedStore.UpsertCustomPrice(1000,"产物00",1000);
        s.ExtendedStore.UpsertCustomPrice(1001,"产物01",0.1);
        var view=new PlanetsView(s,new Host());
        var window=new Window{Content=view,Width=1100,Height=800,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
        try
        {
            window.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source=new Uri("/EveDealer.Desktop;component/Themes/LightTheme.xaml",UriKind.Relative)
            });
            var tabs=Assert.Single(((Grid)view.Content).Children.OfType<TabControl>());
            var grid=Field<DataGrid>(view,"_planGrid");
            var query=Field<TextBox>(view,"_planSearchBox");
            var details=Field<TextBox>(view,"_planDetailBox");
            view.RefreshData();
            query.Text="Product00";
            tabs.SelectedIndex=1;
            window.Show();
            window.UpdateLayout();
            Assert.Equal(11,grid.Columns.Count);
            Assert.True(grid.IsReadOnly);
            var peer=new DataGridAutomationPeer(grid);
            var seen=new HashSet<DataGridRow>();
            for(int i=0;i<6;i++)
            {
                var name=$"产物{i%3:D2}";
                query.Text=name;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var row=Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));
                seen.Add(row);
                Assert.Same(Assert.Single(grid.Items.Cast<object>()),row.Item);
                Assert.Same(row.Item,grid.SelectedItem);
                Assert.True(row.IsSelected);
                Assert.Equal(name,Assert.IsType<TextBlock>(grid.Columns[1].GetCellContent(row)).Text);
                Assert.Equal(name,new DataGridItemAutomationPeer(row.Item,peer).GetName());
                Assert.Equal(name,grid.Columns[1].OnCopyingCellClipboardContent(row.Item));
                var profit=Assert.IsType<TextBlock>(grid.Columns[7].GetCellContent(row)).Text;
                Assert.Equal(i%3==2,profit=="—");
                Assert.Equal(i%3==1,profit.StartsWith('-'));
                Assert.Contains(name,details.Text);
                Assert.True(details.IsReadOnly);
                Assert.False(details.IsUndoEnabled);
                details.SelectAll();
                Assert.Equal(details.Text,details.SelectedText);
                grid.SelectedIndex=-1;
                Assert.Equal(i%3==1,Equals(row.Foreground,window.FindResource("DangerBrush")));
                query.Text="无匹配";
                window.UpdateLayout();
                Assert.Empty(grid.Items);
                Assert.Null(grid.SelectedItem);
                Assert.Empty(details.Text);
            }
            Assert.Single(seen);
            int selections=0,updates=0;
            var cells=new List<(int Added,int Removed)>();
            grid.SelectedCellsChanged+=(_,e)=>cells.Add((e.AddedCells.Count,e.RemovedCells.Count));
            grid.SelectionChanged+=(_,_)=>selections++;
            details.TextChanged+=(_,_)=>updates++;
            query.Text="Product01";
            window.UpdateLayout();
            Assert.Equal((1,1),(selections,updates));
            Assert.Equal(grid.Columns.Count,grid.SelectedCells.Count);
            Assert.Contains("产物01",details.Text);
            var firstDetail=details.Text;
            query.Text="产物01";
            window.UpdateLayout();
            Assert.Equal((1,1),(selections,updates));
            query.Text="无匹配";
            window.UpdateLayout();
            Assert.Equal((2,2),(selections,updates));
            Assert.Empty(grid.SelectedCells);
            Assert.Empty(details.Text);
            Assert.Equal(new[]{(11,0),(0,11)},cells);

            query.Text="Product00";
            window.UpdateLayout();
            cells.Clear();
            selections=updates=0;
            query.Text="Product01";
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            // The same 11 cell coordinates can stay selected when the item at index zero changes.
            Assert.Equal((1,1),(selections,updates));
            Assert.InRange(cells.Sum(change=>change.Added),0,11);
            Assert.Equal(cells.Sum(change=>change.Added),cells.Sum(change=>change.Removed));
            Assert.Equal(11,grid.SelectedCells.Count);
            Assert.Same(Assert.Single(grid.Items.Cast<object>()),grid.SelectedItem);
            Assert.All(grid.SelectedCells,cell=>Assert.Same(grid.SelectedItem,cell.Item));
            Assert.Equal(firstDetail,details.Text);
            Assert.Equal("产物01",grid.Columns[1].OnCopyingCellClipboardContent(grid.SelectedItem));
            Assert.Equal("产物01",new DataGridItemAutomationPeer(grid.SelectedItem,peer).GetName());

            query.Clear();
            grid.Items.SortDescriptions.Add(new("TargetName",System.ComponentModel.ListSortDirection.Descending));
            foreach(int index in new[]{0,79,25,0})
            {
                grid.SelectedIndex=index;
                grid.ScrollIntoView(grid.SelectedItem);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal($"产物{79-index:D2}",Assert.IsType<TextBlock>(grid.Columns[1].GetCellContent(grid.SelectedItem)).Text);
            }
            query.Text="Product01";
            window.UpdateLayout();
            Assert.Single(grid.Items.SortDescriptions);
            Assert.Equal(firstDetail,details.Text);
            query.Text="无匹配";
            window.UpdateLayout();
            Assert.Null(grid.SelectedItem);
            Assert.Empty(grid.SelectedCells);
            Assert.Empty(details.Text);
            query.Text="Product02";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Single(grid.Items.SortDescriptions);
            Assert.Same(Assert.Single(grid.Items.Cast<object>()),grid.SelectedItem);
            Assert.Equal(grid.Columns.Count,grid.SelectedCells.Count);
            Assert.Equal("产物02",grid.Columns[1].OnCopyingCellClipboardContent(grid.SelectedItem));
            Assert.Equal("产物02",new DataGridItemAutomationPeer(grid.SelectedItem,peer).GetName());
            Assert.Contains("产物02",details.Text);
            query.Text="无匹配";
            window.UpdateLayout();
            s.ExtendedStore.UpsertCustomPrice(1001,"产物01",1000);
            view.RefreshData();
            query.Text="Product01";
            window.UpdateLayout();
            Assert.NotEqual(firstDetail,details.Text);
            Assert.Equal("34,200.00",Assert.IsType<TextBlock>(grid.Columns[7].GetCellContent(grid.SelectedItem)).Text);
            Assert.Equal("34,200.00",grid.Columns[7].OnCopyingCellClipboardContent(grid.SelectedItem));
            Assert.Contains("34,200.00",details.Text);
            tabs.SelectedIndex=0;
            var chain=Field<DataGrid>(view,"_chainListGrid");
            var input=Field<TextBox>(view,"_chainSearchBox");
            input.Text="Product00";
            window.UpdateLayout();
            var first=Assert.IsType<DataGridRow>(chain.ItemContainerGenerator.ContainerFromIndex(0));
            input.Text="Product01";
            window.UpdateLayout();
            Assert.Same(first,chain.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.Equal("产物01",Assert.IsType<TextBlock>(chain.Columns[1].GetCellContent(first)).Text);
            Assert.Equal("产物01",new DataGridItemAutomationPeer(first.Item,new DataGridAutomationPeer(chain)).GetName());
        }
        finally{window.Close();}
    }));

    [Fact]
    public Task Preview96PlanetSearchReusesPlansAndKeepsMissingPricesOutOfProfit()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.ExtendedStore.ReplaceSdeExtendedData([
            new(1,"水","Water",1800,20,20,"""[{"type_id":10,"quantity":3000}]""","[]"),
            new(2,"冷却剂","Coolant",3600,30,5,"""[{"type_id":20,"quantity":40}]""","[]")
        ],[],[]);
        s.ExtendedStore.UpsertCustomPrice(30,"冷却剂",1000);
        var view=new PlanetsView(s,new Host());
        view.RefreshData();
        var plans=Field<object>(view,"_plans");
        var query=Field<TextBox>(view,"_planSearchBox");
        var grid=Field<DataGrid>(view,"_planGrid");
        var original=grid.ItemsSource;
        query.Text="Coolant";
        var coolant=Assert.Single(grid.Items.Cast<object>());
        query.Text="无匹配";
        Assert.Empty(grid.Items);
        query.Text="冷却";
        Assert.Same(original,grid.ItemsSource);
        Assert.Same(coolant,Assert.Single(grid.Items.Cast<object>()));
        Assert.Same(coolant,grid.SelectedItem);
        Assert.Same(plans,Field<object>(view,"_plans"));
        var details=Field<TextBox>(view,"_planDetailBox");
        Assert.Contains("暂不计算利润",details.Text);
        Assert.Contains("1,000",details.Text);
        var status=Field<TextBlock>(view,"_statusText");
        status.Text="旧提示";
        view.RefreshData();
        Assert.Contains("已核算",status.Text);
        Assert.Same(original,grid.ItemsSource);
        Assert.Same(coolant,grid.SelectedItem);
        Assert.Same(plans,Field<object>(view,"_plans"));
        int changes=0;
        ((System.Collections.Specialized.INotifyCollectionChanged)grid.Items).CollectionChanged+=(_,_)=>changes++;
        query.Text="Cool";
        Assert.Equal(0,changes);
        grid.SelectedIndex=-1;
        Assert.Empty(details.Text);
        grid.SelectedItem=coolant;
        details.Select(2,4);
        query.Clear();
        Assert.Same(coolant,grid.SelectedItem);
        Assert.Equal(4,details.SelectionLength);
        query.Text="冷却";
        s.ExtendedStore.UpsertCustomPrice(20,"水",10);
        view.RefreshData();
        Assert.DoesNotContain("暂不计算利润",details.Text);
        Assert.Contains("产出 5/小时",details.Text);
        Assert.Contains("1,212.00",details.Text);
        Assert.Contains("875.00",details.Text);
        Assert.Contains("337.00",details.Text);
        Field<TextBox>(view,"_hoursBox").Text="48";
        Assert.Empty(Field<DataGrid>(view,"_planGrid").Items);
        Assert.Contains("重新计算",details.Text);
        query.Text="";
        Assert.Empty(grid.Items);
        Assert.Contains("重新计算",details.Text);
        s.ExtendedStore.ReplaceSdeExtendedData([
            new(1,"环","Loop",3600,20,1,"""[{"type_id":20,"quantity":1}]""","[]")
        ],[],[]);
        view.RefreshData();
        Assert.Empty(Field<DataGrid>(view,"_planGrid").Items);
        Assert.Contains("循环",details.Text);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task RefiningKeepsEligibleOresScrollableAndFiltersBeforeAdding()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var ore=Enumerable.Range(1,312).Select(i=>new SdeTypeRecord(i,18,$"矿{i:D3}","Ore",1,1,true,null,100)).ToList();
        ore.Add(new(500,465,"冰矿","Ice",1,1,true,5));
        ore.Add(new(501,21,"其他","Other",1,1,true,5));
        ore.Add(new(502,18,"随机矿","Random",1,1,true,5));
        s.Db.ReplaceSdeData("sample",[new(18,25,"矿","Ore"),new(465,25,"冰","Ice"),new(21,4,"非矿","Other")],ore,[],[]);
        using var db=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False");
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            INSERT INTO sde_type_materials SELECT type_id,900,1 FROM sde_types;
            INSERT INTO sde_random_materials VALUES(502,900,1,2);
            """;
        cmd.ExecuteNonQuery();
        Assert.Equal(Enumerable.Range(1,312).Append(500),s.IndustryStore.RefinableOres().Select(x=>x.TypeId));
        var view=new AppraisalView(s,new Host());
        view.SelectTab(0);
        var grid=Field<DataGrid>(view,"_oreGrid");
        var mode=Field<ComboBox>(view,"_oreModeCombo");
        var window=new Window{Content=view,Width=1200,Height=720,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
        try
        {
            window.Show();
            window.UpdateLayout();
            Assert.Equal(312,grid.Items.Count);
            Assert.Null(grid.ItemContainerGenerator.ContainerFromIndex(311));
            grid.SelectedIndex=311;
            grid.ScrollIntoView(grid.SelectedItem);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal("矿312",Assert.IsType<TextBlock>(grid.Columns[0].GetCellContent(grid.SelectedItem)).Text);
            Field<TextBox>(view,"_oreSearchBox").Text="312";
            mode.SelectedIndex=3;
            Assert.Single(grid.Items.Cast<object>());
            Assert.Equal(0,grid.SelectedIndex);
            typeof(AppraisalView).GetMethod("AddSelectedOre",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,null);
            Assert.Equal(100,Field<Dictionary<int,long>>(view,"_mix")[312]);
        }
        finally { window.Close(); }
    }));

    [Fact]
    public Task Preview96AppraisalKeepsRemaindersAndOriginalFreightBasis()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        using var db=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False");
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            INSERT INTO sde_groups VALUES(1,25,'矿石','Ore');
            INSERT INTO sde_types(type_id,group_id,name_zh,name_en,volume,packaged_volume,published,market_group_id,portion_size)
            VALUES(1230,1,'测试矿','Rock',0.2,0.1,1,5,100),(34,1,'测试矿物','Mineral',1,1,1,5,1);
            INSERT INTO sde_type_materials VALUES(1230,34,400);
            """;
        cmd.ExecuteNonQuery();
        s.ExtendedStore.UpsertCustomPrice(1230,"测试矿",10);
        s.ExtendedStore.UpsertCustomPrice(34,"测试矿物",3);
        var view=new AppraisalView(s,new Host());
        void Set(string name,string value)=>Field<TextBox>(view,name).Text=value;
        void Run(string name)=>typeof(AppraisalView).GetMethod(name,BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,null);
        Set("_appraisalInputBox","测试矿\t99\n1230\t151");
        Set("_discountBox","0.8");
        Set("_freightBox","2");
        Set("_freightPercent","5");
        Run("RunAppraisal");
        var grid=Field<DataGrid>(view,"_appraisalGrid");
        var first=Assert.Single(grid.Items.Cast<object>());
        Assert.Contains("2 批 · 余 50",first.ToString());
        var smelt = typeof(AppraisalView).GetMethod("Smelt",BindingFlags.NonPublic|BindingFlags.Instance)!;
        var result = (System.Runtime.CompilerServices.ITuple)smelt.Invoke(view,
            ["1230\t99\n测试矿\t151",new RefiningRates(50m,30m),10000002,"Buy",false,false])!;
        var quantities = ((System.Collections.IEnumerable)result[0]!).Cast<object>().ToDictionary(
            x => (string)x.GetType().GetProperty("类别")!.GetValue(x)!,
            x => (long)x.GetType().GetProperty("数量")!.GetValue(x)!);
        Assert.Equal(250,quantities["投入"]);
        Assert.Equal(400,quantities["产出"]);
        Assert.Equal(50,quantities["余料"]);
        string[] Totals()=>Field<Grid>(view,"_appraisalTotals").Children.OfType<TextBlock>().Select(x=>x.Text).ToArray();
        Assert.Equal("2,500.00",Totals()[5]);
        Assert.Equal("125.00",Totals()[13]);
        Assert.Equal("2,175.00",Totals()[17]);
        view.SelectTab(0);
        var mix=Field<Dictionary<int,long>>(view,"_mix");
        mix[1230]=99;
        Run("RefreshMix");
        Assert.Empty(Field<DataGrid>(view,"_mixOutputGrid").Items);
        Assert.Contains("余料价值",Field<TextBlock>(view,"_mixSummaryText").Text);
        Assert.Contains("990",Field<TextBlock>(view,"_mixSummaryText").Text);
        view.SelectTab(2);
        view.SelectTab(1);
        Assert.Equal("2,175.00",Totals()[17]);
        Field<CheckBox>(view,"_refineOresCheck").IsChecked=false;
        Assert.Empty(Totals());
        Run("RunAppraisal");
        Assert.Equal("2,175.00",Totals()[17]);
        var row=grid.Items[0];
        Assert.Equal("-",row.GetType().GetProperty("RefinedSellDisplay")!.GetValue(row));
        Set("_facilityBox","51");
        Assert.Empty(Totals());
        return Task.CompletedTask;
    }));

    [Fact]
    public Task AutomaticIndicesDisplayCleanPercentagesWithoutChangingManualOrScreenshotValues()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.IndustryStore.ReplaceCostIndices([new(30000142,"manufacturing",.0715),new(30000142,"invention",.0715),
            new(30000142,"researching_material_efficiency",.0091),new(30000142,"researching_time_efficiency",.0206)]);
        var calc=new BlueprintCalcView(s,new Host());
        var view=new ResearchView(s,new Host());
        Field<TabItem>(view,"_invention").IsSelected=true;
        var index=Field<TextBox>(view,"_invIndexBox");
        Assert.Equal("7.15",Field<TextBox>(calc,"_costIndexBox").Text);
        Assert.Equal("0.91",Field<TextBox>(view,"_sysIndexBox").Text);
        Assert.Equal("2.06",Field<TextBox>(view,"_teIndexBox").Text);
        Assert.Equal("7.15",index.Text);
        Assert.Equal(.0715,Assert.IsType<IndustryIndex>(index.Tag).Rate);
        index.Text="7.1506653882";
        Assert.Null(index.Tag);
        view.RefreshData();
        Assert.Equal("7.1506653882",index.Text);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task BlueprintCostReconcilesWithProcurementAndDisclosesRepricing()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        const int hub=10000002;
        File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),
            """{"JobTaxRate":"0.0125","AlphaCloneTax":"0.0025","SccSurcharge":"0.04","SalesTaxPercent":0,"BrokerFeePercent":0}""");
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","BP"),new(2,6,"物品","Item")],
            [new(10,1,"蓝图","BP",1,1,true,null),new(22,2,"产品","Output",1,1,true,1),new(34,2,"材料","Input",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",60,1)],
            [new(10,"manufacturing",34,10)],[new(10,"manufacturing",22,2,null)],[],[]);
        s.IndustryStore.ReplaceCostIndices([new(30000142,"manufacturing",.04),new(30002187,"manufacturing",.06)]);
        s.Db.ReplaceHubOrders(hub,1,[new(hub,1,34,false,6,10,1),new(hub,2,34,false,8,30,1)]);
        s.ExtendedStore.UpsertCustomPrice(22,"成品",100);
        var view=new BlueprintCalcView(s,new Host());
        view.RefreshData();
        string Text(string field)=>Field<TextBlock>(view,field).Text;
        Assert.Equal("待核",Text("_valInstallFee"));
        Assert.Contains("安装费待核",Text("_feeInfoText"));
        Assert.DoesNotContain("安装费合计",Text("_feeInfoText"));
        s.Db.ReplaceGlobalPrices([new(34,100,6)]);
        Field<TextBox>(view,"_meBox").Text="10";
        Field<TextBox>(view,"_runsBox").Text="3";
        void Calculate()=>typeof(BlueprintCalcView).GetMethod("Calculate",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(view,null);
        Calculate();
        Assert.Equal("285.00",Text("_valInstallFee"));
        Assert.Equal("74.50",Text("_valUnitCost"));
        Assert.Contains("Alpha 0.25% 7.50",Text("_feeInfoText"));
        Assert.Contains("设施税 1.25% 37.50",Text("_feeInfoText"));
        Assert.Contains("447.00 ÷ 6",Text("_feeInfoText"));
        var quote=new ProductionQuote(s,null,hub);
        var job=quote.Calculate(10,"manufacturing",3,10,0,0,0)!;
        Assert.Equal(3000,job.Eiv);
        Assert.Equal(447,job.TotalCost);
        Assert.Equal(27,Assert.Single(job.Materials).RequiredQty);
        Assert.Contains("设施税 1.25%",quote.Description);
        var order=new Procurement(s,null,hub,new Dictionary<int,long>{{34,27}},new Dictionary<int,long>{{34,7}},
            new Dictionary<int,long>{{22,job.ProductQuantity}},job.InstallFee,5,job.TimeSeconds);
        Assert.Contains("卖一估算 120.00　逐档采购 140.00　整单预算 160.00",order.Summary);
        Assert.Contains("现金需求 450.00",order.Summary);
        Assert.Contains("库存价值 42.00",order.Summary);
        Assert.Contains("总投入 492.00",order.Summary);
        Assert.Contains("单件成本 82.00",order.Summary);
        Assert.Equal("材料 20",Assert.Single(order.Multibuy()));
        IndustrySystemPicker.ShowIndex(Field<TextBox>(view,"_costIndexBox"),s.IndustryStore.Index(30002187));
        Field<TextBox>(view,"_systemBonusBox").Text="25";
        Calculate();
        Assert.Equal("300.00",Text("_valInstallFee"));
        Assert.Equal("77.00",Text("_valUnitCost"));
        Assert.Contains("30002187",Text("_feeInfoText"));
        File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),
            """{"JobTaxRate":"0.0225","AlphaCloneTax":"0.0025","SccSurcharge":"0.04"}""");
        Calculate();
        Assert.Equal("330.00",Text("_valInstallFee"));
        Field<TextBox>(view,"_facilityTaxBox").Text="1.25";
        Calculate();
        Assert.Equal("300.00",Text("_valInstallFee"));
        Field<TextBox>(view,"_sccTaxBox").Text="98.5";
        Calculate();
        Assert.Contains("Alpha",Text("_actionHint"));
        Assert.False(Field<Button>(view,"_btnAddPlan").IsEnabled);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task InventionCostShowsRoundedComponentsAcrossSystemsAndPreview()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),
            """{"JobTaxRate":"0.0125","AlphaCloneTax":"0.0025","SccSurcharge":"0.04"}""");
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","Blueprint")],[new(10,1,"源图","Source",1,1,true,1),new(20,1,"目标图","Target",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"invention",60,1)],[new(10,"invention",35,2),new(20,"manufacturing",34,4)],[new(10,"invention",20,10,.34)],[],[]);
        s.IndustryStore.ReplaceCostIndices([new(30000142,"invention",.04),new(30002187,"invention",.06)]);
        s.Db.ReplaceGlobalPrices([new(34,100150,1),new(35,1,10)]);
        var view=new ResearchView(s,new Host());
        Field<TabItem>(view,"_invention").IsSelected=true;
        Field<ComboBox>(view,"_invTarget").SelectedIndex=0;
        var index=Field<TextBox>(view,"_invIndexBox");
        var amount=Field<TextBox>(view,"_invAttemptCostBox");
        var summary=Field<TextBlock>(view,"_invSummary");
        Assert.Equal("780",amount.Text);
        Assert.Contains("设施税 1.25% 100",summary.Text);
        Assert.Contains("Alpha 0.25% 20",summary.Text);
        Assert.Contains("SCC 4% 320",summary.Text);
        Field<TextBox>(view,"_invPreviewFee").Text="701";
        Assert.Equal("721",amount.Text);
        Assert.Contains("单次合计 721.00",summary.Text);
        IndustrySystemPicker.ShowIndex(index,s.IndustryStore.Index(30002187,"invention"));
        Assert.Empty(Field<TextBox>(view,"_invPreviewFee").Text);
        Assert.Equal("941",amount.Text);
        Assert.Contains("30002187",summary.Text);
        Assert.Contains("星系费 481",summary.Text);
        Assert.Contains("单次合计 941.00",summary.Text);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task BlueprintSkillsRespectSnapshotAndMultibuyFollowsRuns()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","BP"),new(2,6,"物品","Item")],
            [new(10,1,"蓝图","BP",1,1,true,null),new(22,2,"产品","Output",1,1,true,1),
             new(34,2,"材料","Input",1,1,true,1),new(3380,2,"工业理论","Industry",1,1,true,null)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",60,1)],
            [new(10,"manufacturing",34,4)],[new(10,"manufacturing",22,1,null)],[new(10,"manufacturing",3380,2)],[]);
        var host=new Host();
        var view=new BlueprintCalcView(s,host);
        view.RefreshData();
        var materials=Field<DataGrid>(view,"_materialsGrid");
        var skills=Field<DataGrid>(view,"_skillsGrid");
        var footer=Field<TextBlock>(view,"_footerText");
        var copy=Field<Button>(view,"_btnCopyMultibuy");
        string Skill()=>Assert.Single(skills.Items.Cast<object>()).ToString()!;
        void Recalculate()=>typeof(BlueprintCalcView).GetMethod("Calculate",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(view,null);
        Assert.Equal("工业理论 Lv.2 / 未选角色",Skill());
        Assert.Equal("缺价",Field<TextBlock>(view,"_valTotalCost").Text);
        Assert.Equal("—",Field<TextBlock>(view,"_valProfit").Text);
        Assert.Contains("缺价材料",Field<TextBlock>(view,"_feeInfoText").Text);

        host.ActiveCharacterId=7;
        s.Db.SaveToken(new(7,"P7","esi-skills.read_skills.v1","","",0,false));
        Recalculate();
        Assert.Contains("技能未同步",Skill());
        Assert.Contains("未计角色技能",footer.Text);
        s.Characters.ReplaceSkills(7,[]);
        Recalculate();
        Assert.Contains("无记录",Skill());
        s.Characters.ReplaceSkills(7,[new(7,3380,3,5,0)]);
        Recalculate();
        Assert.Contains("缓存 Lv.3",Skill());
        s.Db.SaveToken(new(7,"P7","publicData","","",0,false));
        Field<TextBox>(view,"_runsBox").Text="3";
        Assert.False(copy.IsEnabled);
        Assert.Empty(materials.Items);
        Recalculate();
        Assert.Contains("无技能权限",Skill());
        Assert.Contains("未计角色技能",footer.Text);
        Assert.True(copy.IsEnabled);
        Assert.Equal("材料，需求 12，原料",Assert.Single(materials.Items.Cast<object>()).ToString());
        var result=Field<BlueprintCalcResult>(view,"_lastResult");
        Assert.Equal("材料\t12",Assert.Single(BlueprintCalcView.ShoppingLines(result.Materials,null)));
        Assert.Equal("材料\t7",Assert.Single(BlueprintCalcView.ShoppingLines(result.Materials,new Dictionary<int,long>{{34,5}})));
        return Task.CompletedTask;
    }));

    [Fact]
    public Task ResultPanesOccupySeparateCellsBeforeFirstLayout()=>RunOnSta(()=>
    {
        foreach(bool horizontal in new[]{true,false})
        {
            var first=new Border();
            var second=new Border();
            var pair=new ResultPair("主表",first,"副表",second,sideBySide:horizontal,preferSecond:true);
            Assert.Equal(2,horizontal?Grid.GetColumn(second):Grid.GetRow(second));
            void Layout(Size size){pair.Measure(size);pair.Arrange(new Rect(size));pair.UpdateLayout();}
            Layout(new Size(1000,500));
            Assert.Equal(Visibility.Visible,first.Visibility);
            Assert.Equal(Visibility.Visible,second.Visibility);
            Layout(new Size(600,240));
            Assert.Equal(Visibility.Collapsed,first.Visibility);
            Assert.Equal(Visibility.Visible,second.Visibility);
            pair.RevealFirst();
            Layout(new Size(1000,500));
            Assert.Equal(Visibility.Visible,first.Visibility);
            Assert.Equal(Visibility.Collapsed,second.Visibility);
        }
        return Task.CompletedTask;
    });


    [Fact]
    public Task BlueprintRefreshKeepsMissingRecipeNoticeStable()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        var page=new BlueprintCalcView(s,new Host());
        page.RefreshData();
        foreach(var field in new[]{"_calcTitle","_feeInfoText","_footerText"})
        {
            var label=Field<TextBlock>(page,field);
            Assert.NotEmpty(label.Text);
            var prop=System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty,typeof(TextBlock))!;
            int changes=0;
            EventHandler changed=(_,_)=>changes++;
            prop.AddValueChanged(label,changed);
            try { page.RefreshData(); }
            finally { prop.RemoveValueChanged(label,changed); }
            Assert.Equal(0,changes);
        }
        return Task.CompletedTask;
    }));

    [Theory]
    [InlineData("UnitPrice",true)]
    [InlineData("UnitPrice",false)]
    [InlineData("Name",true)]
    [InlineData("Name",false)]
    public Task BlueprintRepricingKeepsSortedSelectionAndCopy(string sort,bool descending)=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","BP"),new(2,6,"物品","Item")],
            [new(10,1,"蓝图","BP",1,1,true,null),new(22,2,"产品","Output",1,1,true,1),
             new(34,2,"材料A","InputA",1,1,true,1),new(35,2,"材料B","InputB",1,1,true,1),
             new(3380,2,"工业理论","Industry",1,1,true,null)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",60,1)],
            [new(10,"manufacturing",34,4),new(10,"manufacturing",35,2)],
            [new(10,"manufacturing",22,1,null)],[new(10,"manufacturing",3380,2)],[]);
        s.ExtendedStore.UpsertCustomPrice(34,"材料A",2);
        s.ExtendedStore.UpsertCustomPrice(35,"材料B",3);
        var page=new BlueprintCalcView(s,new Host());
        page.RefreshData();
        var grid=Field<DataGrid>(page,"_materialsGrid");
        var skills=Field<DataGrid>(page,"_skillsGrid");
        var column=grid.Columns[sort=="Name"?1:4];
        var order=descending?System.ComponentModel.ListSortDirection.Descending:System.ComponentModel.ListSortDirection.Ascending;
        grid.Items.SortDescriptions.Add(new(sort,order));
        column.SortDirection=order;
        grid.SelectedIndex=descending?1:0;
        skills.SelectedIndex=0;
        int resets=0;
        ((System.Collections.Specialized.INotifyCollectionChanged)grid.Items).CollectionChanged+=(_,e)=>
        {
            if(e.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
        };
        foreach(double price in new[]{5,3,2})
        {
            var old=grid.SelectedItem;
            Assert.Equal("材料A",grid.Columns[1].OnCopyingCellClipboardContent(old));
            resets=0;
            s.ExtendedStore.UpsertCustomPrice(34,"材料A",price);
            page.RefreshData();
            Assert.Equal(1,resets);
            var active=Assert.Single(grid.Items.SortDescriptions);
            Assert.Equal(sort,active.PropertyName);
            Assert.Equal(order,active.Direction);
            Assert.Equal(order,column.SortDirection);
            if(price!=3 || sort=="Name")
            {
                bool firstAscending=sort=="Name" || price<3;
                Assert.Equal(firstAscending!=descending?0:1,grid.SelectedIndex);
            }
            Assert.NotSame(old,grid.SelectedItem);
            Assert.Same(grid.Items[grid.SelectedIndex],grid.SelectedItem);
            Assert.Equal("材料A",grid.Columns[1].OnCopyingCellClipboardContent(grid.SelectedItem));
            Assert.Equal(price,grid.Columns[4].OnCopyingCellClipboardContent(grid.SelectedItem));
            Assert.Equal("工业理论 Lv.2 / 未选角色",skills.SelectedItem.ToString());
            var lines=BlueprintCalcView.ShoppingLines(Field<BlueprintCalcResult>(page,"_lastResult").Materials,null);
            Assert.Contains("材料A\t4",lines);
            Assert.Contains("材料B\t2",lines);
        }
        void Search(string query)
        {
            Field<TextBox>(page,"_searchBox").Text=query;
            typeof(BlueprintCalcView).GetMethod("SearchBlueprints",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(page,[query,true]);
        }
        Search("无匹配");
        page.RefreshData();
        Assert.Empty(grid.Items);
        Assert.Null(grid.SelectedItem);
        Assert.Empty(skills.Items);
        Assert.False(Field<Button>(page,"_btnCopyMultibuy").IsEnabled);
        Assert.Contains("未找到",Field<TextBlock>(page,"_calcTitle").Text);
        Search("蓝图");
        Assert.Equal(order,column.SortDirection);
        Assert.Null(grid.SelectedItem);
        Assert.Equal(descending?"材料B":"材料A",grid.Columns[1].OnCopyingCellClipboardContent(grid.Items[0]));
        Assert.True(Field<Button>(page,"_btnCopyMultibuy").IsEnabled);
        Field<TextBox>(page,"_runsBox").Text="0";
        page.RefreshData();
        Assert.Empty(grid.Items);
        Assert.Empty(skills.Items);
        Assert.False(Field<Button>(page,"_btnCopyMultibuy").IsEnabled);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task RefiningFilterKeepsSortAndDropsAbsentSelection()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.Db.ReplaceSdeData("sample",[new(18,25,"矿","Ore")],
            Enumerable.Range(1,12).Select(i=>new SdeTypeRecord(i,18,$"矿{i:D2}","Ore",1,1,true,null,100)).ToList(),[],[]);
        using var db=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False");
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="INSERT INTO sde_type_materials SELECT type_id,900,1 FROM sde_types";
        cmd.ExecuteNonQuery();
        var page=new AppraisalView(s,new Host());
        var grid=Field<DataGrid>(page,"_oreGrid");
        var input=Field<TextBox>(page,"_oreSearchBox");
        void Search(string text)
        {
            input.Text=text;
            typeof(AppraisalView).GetMethod("RefreshOreList",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(page,null);
        }
        const System.ComponentModel.ListSortDirection order=System.ComponentModel.ListSortDirection.Descending;
        grid.Items.SortDescriptions.Add(new("Name",order));
        grid.Columns[0].SortDirection=order;
        grid.SelectedIndex=7;
        Assert.Equal("矿05",grid.Columns[0].OnCopyingCellClipboardContent(grid.SelectedItem));
        Search("矿0");
        Assert.Equal(order,Assert.Single(grid.Items.SortDescriptions).Direction);
        Assert.Equal(order,grid.Columns[0].SortDirection);
        Assert.Equal(4,grid.SelectedIndex);
        Assert.Equal("矿05",grid.Columns[0].OnCopyingCellClipboardContent(grid.SelectedItem));
        int resets=0;
        ((System.Collections.Specialized.INotifyCollectionChanged)grid.Items).CollectionChanged+=(_,e)=>
        {
            if(e.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
        };
        Search("矿01");
        Assert.Single(grid.Items.Cast<object>());
        Assert.Null(grid.SelectedItem);
        Assert.Equal(1,resets);
        resets=0;
        Search("无匹配");
        Assert.Empty(grid.Items);
        Assert.Null(grid.SelectedItem);
        Assert.Equal(1,resets);
        resets=0;
        Search("");
        Assert.Equal(1,resets);
        Assert.Null(grid.SelectedItem);
        Assert.Equal("矿12",grid.Columns[0].OnCopyingCellClipboardContent(grid.Items[0]));
        return Task.CompletedTask;
    }));

    [Fact]
    public Task BlueprintRefreshKeepsUnchangedRowsAndClearsInvalidResults()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","BP"),new(2,6,"物品","Item")],
            [new(10,1,"蓝图","BP",1,1,true,null),new(22,2,"产品","Output",1,1,true,1),new(34,2,"材料","Input",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",60,1)],
            [new(10,"manufacturing",34,4)],[new(10,"manufacturing",22,1,null)],[],[]);
        var view=new BlueprintCalcView(s,new Host());
        view.RefreshData();
        var grid=Field<DataGrid>(view,"_materialsGrid");
        var skills=Field<DataGrid>(view,"_skillsGrid");
        var old=grid.ItemsSource;
        var levels=skills.ItemsSource;
        var material=Assert.Single(grid.Items.Cast<object>());
        var loader=material.GetType().GetProperty("IconLoader",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var original=loader.GetValue(material);
        Func<int,System.Windows.Media.Imaging.BitmapImage?> fail=_=>throw new InvalidOperationException("Row names must not load icons");
        loader.SetValue(material,fail);
        try { Assert.Equal("材料，需求 4，原料",material.ToString()); }
        finally { loader.SetValue(material,original); }
        Assert.Equal("SDE 未列技能要求",Assert.Single(skills.Items.Cast<object>()).ToString());
        grid.SelectedIndex=0;
        view.RefreshData();
        Assert.Same(old,grid.ItemsSource);
        Assert.Same(levels,skills.ItemsSource);
        Assert.Equal(0,grid.SelectedIndex);
        s.ExtendedStore.UpsertCustomPrice(34,"材料",123);
        view.RefreshData();
        Assert.NotSame(old,grid.ItemsSource);
        Assert.Same(levels,skills.ItemsSource);
        Field<TextBox>(view,"_runsBox").Text="0";
        view.RefreshData();
        Assert.Empty(grid.Items);
        Assert.Empty(skills.Items);
        Assert.False(Field<Button>(view,"_btnCopyMultibuy").IsEnabled);
        Assert.False(Field<Button>(view,"_btnAddPlan").IsEnabled);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task BlueprintMaterialsKeepIconsAndQuantitiesAfterScrollAndScale()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        int[] ids=[34,35,36,37,38,39,40,..Enumerable.Range(600,40)];
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","BP"),new(2,6,"物品","Item")],
            [new(10,1,"图纸甲","A",1,1,true,null),new(11,1,"图纸乙","B",1,1,true,null),
             new(22,2,"成品","Output",1,1,true,1),new(3380,2,"工业理论","Industry",1,1,true,null),
             ..ids.Select(id=>new SdeTypeRecord(id,2,$"材料{id}",$"Item{id}",1,1,true,1))],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",60,10),new(11,"manufacturing",60,10)],
            [..ids.Select(id=>new SdeActivityMaterialRow(10,"manufacturing",id,id)),new(11,"manufacturing",35,4)],
            [new(10,"manufacturing",22,1,null),new(11,"manufacturing",22,1,null)],
            [new(10,"manufacturing",3380,2),new(11,"manufacturing",3380,3)],[]);
        var view=new BlueprintCalcView(s,new Host());
        var grid=Field<DataGrid>(view,"_materialsGrid");
        var skills=Field<DataGrid>(view,"_skillsGrid");
        var window=new Window{Content=view,Width=1420,Height=860,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
        try
        {
            window.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source=new Uri("/EveDealer.Desktop;component/Themes/LightTheme.xaml",UriKind.Relative)
            });
            view.RefreshData();
            window.Show();
            async Task Check(int index,int quantity=0)
            {
                var item=grid.Items[index];
                grid.ScrollIntoView(item,grid.Columns[0]);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var row=Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromItem(item));
                var name=Assert.IsType<TextBlock>(grid.Columns[1].GetCellContent(row)).Text;
                int id=int.Parse(name["材料".Length..]);
                Assert.Contains(id,ids);
                Assert.Equal($"材料{id}",name);
                var icon=grid.Columns[0].GetCellContent(row);
                var image=Assert.IsType<Image>(System.Windows.Media.VisualTreeHelper.GetChild(icon,0));
                Assert.Same(s.GetIconImage(id),image.Source);
                if(id is >=34 and <=40)Assert.NotNull(image.Source);
                var required=quantity==0?id:quantity;
                Assert.Equal(required.ToString("N0"),Assert.IsType<TextBlock>(grid.Columns[3].GetCellContent(row)).Text);
                Assert.Equal($"材料{id}，需求 {required:N0}，原料",item.ToString());
            }
            view.UseBlueprint(10,"手工",0,0,null);
            Assert.Equal(ids.Length,grid.Items.Count);
            Assert.Equal("工业理论 Lv.2 / 未选角色",Assert.Single(skills.Items.Cast<object>()).ToString());
            foreach(double zoom in new[]{1d,1.25,1.5})
            {
                view.LayoutTransform=new System.Windows.Media.ScaleTransform(zoom,zoom);
                window.UpdateLayout();
                foreach(int i in new[]{0,46,23,0})await Check(i);
                Assert.True(VirtualizingPanel.GetIsVirtualizing(grid));
                Assert.Null(grid.ItemContainerGenerator.ContainerFromIndex(46));
                Assert.Equal("工业理论 Lv.2 / 未选角色",Assert.Single(skills.Items.Cast<object>()).ToString());
            }
            var order=System.ComponentModel.ListSortDirection.Ascending;
            grid.Items.SortDescriptions.Add(new("Name",order));
            grid.Columns[1].SortDirection=order;
            grid.SelectedIndex=0;
            Assert.Equal("材料34",grid.Columns[1].OnCopyingCellClipboardContent(grid.SelectedItem));
            view.UseBlueprint(11,"拷贝",0,0,3);
            Assert.Null(grid.SelectedItem);
            Assert.Empty(grid.SelectedCells);
            Assert.Equal(order,grid.Columns[1].SortDirection);
            Assert.Equal("工业理论 Lv.3 / 未选角色",Assert.Single(skills.Items.Cast<object>()).ToString());
            Assert.Equal("材料35，需求 12，原料",Assert.Single(grid.Items.Cast<object>()).ToString());
            await Check(0,12);
        }
        finally{window.Close();}
    }));

    [Fact]
    public Task PlanetSellModeCannotFallbackToAverageOrExpiredOrders()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,4,"原料","Material")],[new(20,1,"水","Water",1,1,true,1)],[],[]);
        foreach(var term in new[]{"水","Water","20"})
            Assert.Equal(20,Assert.Single(ItemsView.Search(s,term,5)).TypeId);
        s.ExtendedStore.ReplaceSdeExtendedData([
            new(1,"水","Water",1800,20,20,"""[{"type_id":10,"quantity":3000}]""","[]")
        ],[],[]);
        s.Db.ReplaceGlobalPrices([new(20,80,100)]);
        var view=new PlanetsView(s,new Host());
        var detail=Field<TextBox>(view,"_planDetailBox");
        view.RefreshData();
        Assert.Contains("暂不计算利润",detail.Text);
        var tree=Field<TreeView>(view,"_chainTree");
        var node=Assert.IsType<TreeViewItem>(tree.Items[0]);
        node.IsExpanded=false;
        const int region=10000002;
        s.Db.ReplaceHubOrders(region,1,[new(region,1,20,false,110,500,1)]);
        view.RefreshData();
        Assert.Contains("利润/小时",detail.Text);
        Assert.Same(node,tree.Items[0]);
        Assert.False(node.IsExpanded);
        using var conn=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False");
        conn.Open();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="UPDATE hub_sync SET stamp=unixepoch()-601";
        cmd.ExecuteNonQuery();
        view.RefreshData();
        Assert.Contains("暂不计算利润",detail.Text);
        Field<ComboBox>(view,"_outputModeBox").SelectedIndex=2;
        view.RefreshData();
        Assert.Contains("利润/小时",detail.Text);
        cmd.CommandText="UPDATE market_prices SET updated_at=1";
        cmd.ExecuteNonQuery();
        view.RefreshData();
        Assert.Contains("暂不计算利润",detail.Text);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task PlanetFilterKeepsOrderAndSelectionAcrossRepricedNavigation()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        SeedPlanetProducts(s,12);
        var shell=new MainWindow(s){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            shell.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source=new Uri("/EveDealer.Desktop;component/Themes/LightTheme.xaml",UriKind.Relative)
            });
            shell.Show();
            shell.NavigateToImmediate("planets");
            var page=Assert.IsType<PlanetsView>(shell.PageHost.Content);
            var tabs=(TabControl)ItemsControl.ItemsControlFromItemContainer((TabItem)Field<PilotDataView>(page,"_colonies").Parent);
            tabs.SelectedIndex=1;
            var query=Field<TextBox>(page,"_planSearchBox");
            var grid=Field<DataGrid>(page,"_planGrid");
            var detail=Field<TextBox>(page,"_planDetailBox");
            query.Text="Product0";
            const System.ComponentModel.ListSortDirection order=System.ComponentModel.ListSortDirection.Descending;
            grid.Items.SortDescriptions.Add(new("TargetName",order));
            grid.Columns[1].SortDirection=order;
            grid.SelectedIndex=4;
            shell.UpdateLayout();
            Assert.Contains("暂不计算利润",detail.Text);
            foreach(var reprice in new[]{false,true})
            {
                shell.NavigateToImmediate("蓝图计算");
                shell.NavigateToImmediate("refining");
                if(reprice)s.ExtendedStore.UpsertCustomPrice(1005,"产物05",1000);
                shell.NavigateToImmediate("planets");
                shell.UpdateLayout();
                Assert.Same(page,shell.PageHost.Content);
                Assert.Equal("Product0",query.Text);
                Assert.Equal(10,grid.Items.Count);
                Assert.Equal("产物05",grid.SelectedItem.ToString());
                Assert.Equal(reprice,detail.Text.Contains("利润/小时 34,200.00"));
                Assert.Equal("产物09",grid.Items[0].ToString());
                Assert.Equal(4,grid.SelectedIndex);
                Assert.Equal(order,Assert.Single(grid.Items.SortDescriptions).Direction);
                Assert.Equal(order,grid.Columns[1].SortDirection);
                Assert.Equal(11,grid.SelectedCells.Count);
                Assert.All(grid.SelectedCells,c=>Assert.Same(grid.SelectedItem,c.Item));
                Assert.Equal("产物05",grid.Columns[1].OnCopyingCellClipboardContent(grid.SelectedItem));
            }
        }
        finally{shell.Close();}
        return Task.CompletedTask;
    }));

    [Fact]
    public Task PlanetFilterRepricesAfterBrowsingAllPlans()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        SeedPlanetProducts(s,128);
        var view=new PlanetsView(s,new Host());
        var details=Field<TextBox>(view,"_planDetailBox");
        var query=Field<TextBox>(view,"_planSearchBox");
        var grid=Field<DataGrid>(view,"_planGrid");
        view.RefreshData();
        Assert.Equal(128,grid.Items.Count);
        for(int i=0;i<grid.Items.Count;i++)
        {
            grid.SelectedIndex=i;
            Assert.Contains($"目标：{grid.SelectedItem}（",details.Text);
        }
        query.Text="产物000";
        Assert.Contains("暂不计算利润",details.Text);
        query.Text="无匹配";
        s.ExtendedStore.UpsertCustomPrice(1000,"产物000",1000);
        view.RefreshData();
        Assert.Empty(details.Text);
        query.Text="Product000";
        Assert.Contains("利润/小时 34,200.00",details.Text);
        Field<TextBox>(view,"_salesTaxBox").Text="2";
        Assert.Empty(grid.Items);
        Assert.Contains("请重新计算",details.Text);
        view.RefreshData();
        Assert.Contains("销售税 2.000%",details.Text);
        Assert.DoesNotContain("34,200.00",details.Text);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task PlanetSwitchRepricesAutomaticFeesAndKeepsManualOverride()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),"""{"AutomaticFees":true}""");
        s.ExtendedStore.ReplaceSdeExtendedData([
            new(1,"水","Water",1800,20,20,"""[{"type_id":10,"quantity":3000}]""","[]")
        ],[],[]);
        s.ExtendedStore.UpsertCustomPrice(20,"水",1000);
        s.Characters.ReplaceSkills(2,[new(2,16622,5,5,0),new(2,3446,5,5,0)]);
        var host=new Host{ActiveCharacterId=1};
        var view=new PlanetsView(s,host);
        var detail=Field<TextBox>(view,"_planDetailBox");
        view.RefreshData();
        Assert.Contains("销售税 7.500%",detail.Text);
        Assert.Contains("利润/小时 34,200.00",detail.Text);
        host.ActiveCharacterId=2;
        view.SelectActive();
        Assert.Contains("销售税 3.375%",detail.Text);
        Assert.Contains("中介费 1.500%",detail.Text);
        Assert.Contains("利润/小时 36,450.00",detail.Text);
        Field<TextBox>(view,"_salesTaxBox").Text="2";
        view.RefreshData();
        host.ActiveCharacterId=1;
        view.SelectActive();
        Assert.Contains("销售税 2.000%",detail.Text);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task Preview96PlanetReplacesSameSizeRecipesAndRejectsInvalidCycles()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        void Load(int seconds)=>s.ExtendedStore.ReplaceSdeExtendedData([
            new(1,"水","Water",seconds,20,20,"""[{"type_id":10,"quantity":3000}]""","[]")
        ],[],[]);
        Load(1800);
        s.ExtendedStore.UpsertCustomPrice(20,"水",100);
        var view=new PlanetsView(s,new Host());
        view.RefreshData();
        var detail=Field<TextBox>(view,"_planDetailBox");
        Assert.Contains("产出 40/小时",detail.Text);
        Assert.Contains("150,000",detail.Text);
        Load(3600);
        view.RefreshData();
        Assert.Contains("产出 20/小时",detail.Text);
        Assert.Contains("75,000",detail.Text);
        Load(0);
        view.RefreshData();
        Assert.Empty(Field<DataGrid>(view,"_planGrid").Items);
        Assert.DoesNotContain("产出 20/小时",detail.Text);
        return Task.CompletedTask;
    }));

    [Theory]
    [InlineData("[")]
    [InlineData("[null]")]
    [InlineData("""[{"type_id":35,"quantity":0}]""")]
    public void LpInvalidMaterialCannotOutrankCompleteOffer(string invalid)
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            // 旧版自定义税率仍应优先于新角色默认值。
            File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),"""{"SalesTaxPercent":1.5,"BrokerFeePercent":1}""");
            s.Db.ReplaceSdeData("test",[new(1,6,"物品","Item")],[new(34,1,"成品","Product",1,1,true,1)],[],[]);
            s.ExtendedStore.UpsertCustomPrice(34,"成品",10000);
            s.ExtendedStore.ReplaceLpOffers(101,[new(101,1,34,1,10,0,0,invalid),new(101,2,34,1,10,850,0,"[]")]);
            Assert.Equal(900d,LpStoreView.BestRate(s,101,10,"buy","sell").Rate);
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public Task BattleReportLeavesDashboardEnabledAndFollowsItsLifetime()=>RunOnSta(async ()=>
    {
        var dashboard=new Window {Width=800,Height=550,ShowInTaskbar=false,ShowActivated=false,Opacity=0};
        dashboard.Show();
        var sides=new BattleSides(1,Guid.NewGuid(),new(),[],[],["a","b","c","d","e","f"]);
        BattleReportWindow Open()=>new(dashboard,new BattleReports([],sides),sides,new(),new(),new(),"测试",new(),new(),new())
            {ShowInTaskbar=false,ShowActivated=false,Opacity=0};
        try
        {
            var report=Open();
            var requested=new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var response=new TaskCompletionSource<System.Windows.Media.ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var images=new BattleReportImages((_,ct)=>{requested.TrySetResult(ct);return response.Task;});
            report.ConfigurePictures(null,images);
            var thumb=new BattleThumb();
            images.Attach(new(101,false),thumb);
            var first=report.ShowAlongsideAsync(dashboard);
            var token=await requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(first.IsCompleted);
            Assert.True(report.IsVisible && dashboard.IsEnabled);
            Assert.Null(report.Owner);
            dashboard.Content=new TextBox{Text="综合驾驶舱"};
            report.Close();
            try { Assert.True(token.IsCancellationRequested); }
            finally { response.TrySetResult(new System.Windows.Media.DrawingImage()); }
            await first.WaitAsync(TimeSpan.FromSeconds(3));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Null(thumb.Source);
            Assert.Null(report.GetValue(BattleThumb.CatalogProperty));
            Assert.True(dashboard.IsVisible);
            report=Open();
            var next=report.ShowAlongsideAsync(dashboard);
            dashboard.Close();
            await next.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(report.IsVisible);
        }
        finally{if(dashboard.IsVisible)dashboard.Close();}
    });

    [Fact]
    public Task LpNavigationRefreshesTheSearchIndexAndPreservesFilters()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            s.Config.OfflineImages=true;
            var corp=new SdeNpcCorpRow(101,"军团甲","Alpha",null,"XYZ","[]",true,false);
            s.ExtendedStore.ReplaceSdeExtendedData([],[],[corp]);
            var shell=new MainWindow(s){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
            try
            {
                shell.Show();
                shell.NavigateTo("lp-store");
                var view=Assert.IsType<LpStoreView>(shell.PageHost.Content);
                var corps=Field<ComboBox>(view,"_corpGrid");
                await WaitUntil(()=>corps.Items.Count==1,"导航加载军团");
                var first=corps.Items[0];
                Field<ComboBox>(view,"_factionCombo").SelectedIndex=1;
                var search=Field<TextBox>(view,"_corpSearchBox");
                search.Text="xyz";
                Assert.Same(first,Assert.Single(corps.Items.Cast<object>()));
                search.Text="10";
                Assert.Empty(corps.Items);
                search.Text="军团";
                Assert.Same(first,Assert.Single(corps.Items.Cast<object>()));
                s.ExtendedStore.ReplaceSdeExtendedData([],[],[corp,corp with {CorporationId=102,NameZh="军团乙"}]);
                shell.NavigateToImmediate("lp-store");
                Assert.Equal("军团",search.Text);
                Assert.Equal(2,corps.Items.Count);
            }
            finally{shell.Close();}
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task LpBlueprintUsesFinishedVolumeAndRejectsIncompleteCosts()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            // 旧版自定义税率仍应优先于新角色默认值。
            File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),"""{"SalesTaxPercent":1.5,"BrokerFeePercent":1}""");
            s.Config.OfflineImages=true;
            const int region=10000002;
            s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","Blueprint"),new(2,6,"物品","Item")],
                [new(10,1,"成品蓝图","BP",1,1,true,null),new(22,2,"成品","Product",1,1,true,1),new(23,2,"无成交","Other",1,1,true,1)],[],[]);
            s.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",10,1)],
                [new(10,"manufacturing",34,3)],[new(10,"manufacturing",22,5,null)],[],[]);
            var store=s.ExtendedStore;
            store.ReplaceSdeExtendedData([],[],[new(101,"商店","Store",null,"A","[]",true,false)]);
            const string req="""[{"type_id":35,"quantity":2}]""";
            var offer=new LpOfferRow(101,1,10,2,100,50,0,req);
            store.ReplaceLpOffers(101,[offer,offer with {OfferId=2,AkCost=1},offer with {OfferId=3,RequiredItemsJson="["},
                offer with {OfferId=4,RequiredItemsJson="""[{"type_id":99,"quantity":1}]"""},
                offer with {OfferId=5,TypeId=23,RequiredItemsJson="[]",Quantity=1}]);
            store.UpsertCustomPrice(22,"成品",1000);
            store.UpsertCustomPrice(23,"无成交",20000);
            store.UpsertCustomPrice(35,"兑换材料",20);
            double? Pilot()=>LpStoreView.BestRate(s,101,100,"buy","sell").Rate;
            Assert.Equal(196.5,Pilot());
            var now=DateTimeOffset.UtcNow;
            string Day(int n)=>now.UtcDateTime.AddDays(n).ToString("yyyy-MM-dd");
            s.Db.UpsertMarketHistory(region,22,new[]{-31,-30,-1,0}.Select(n=>
                new MarketHistoryRow(region,22,Day(n),1,1,1,1,n== -30?0:n== -1?20:800)).ToArray(),
                now.ToUnixTimeSeconds(),now.ToUnixTimeSeconds()+600);
            var view=new LpStoreView(s,new Host()){FetchHistoryAsync=(_,_,_)=>Task.CompletedTask};
            view.RefreshData();
            var grid=Field<DataGrid>(view,"_offerGrid");
            object? Read(int id,string key)
            {
                var row=grid.Items.Cast<object>().Single(x=>Equals(id,x.GetType().GetProperty("OfferId")!.GetValue(x)));
                return row.GetType().GetProperty(key)!.GetValue(row);
            }
            await WaitUntil(()=>grid.Items.Count==5,"蓝图报价");
            Assert.Null(Read(1,"ProfitPerLp"));
            store.UpsertCustomPrice(34,"制造材料",10);
            s.Db.ReplaceGlobalPrices([new(34,10,10)]);
            s.IndustryStore.ReplaceCostIndices([new(30000142,"manufacturing",.05)]);
            view.RefreshData();
            await WaitUntil(()=>grid.Items.Count==5 && Read(1,"ValuationNote")!.ToString()!.Contains("97.00"),"补齐制造材料");
            // 10 × 1000 × 98.5% − 6 × 10 − 2 × 20 − 50 = 9700 ISK.
            Assert.Equal(96.9445,(double)Read(1,"ProfitPerLp")!,6);
            Assert.Equal("10",Read(1,"DailyText"));
            Assert.Equal(true,Read(1,"Recommended"));
            Assert.Equal("成品蓝图",Field<TextBlock>(view,"BestItem").Text);
            Assert.Equal(5.55,(double)Read(1,"JobCost")!,6);
            Assert.Contains("96.94",Read(1,"ValuationNote")!.ToString());
            foreach(int id in new[]{2,3,4})Assert.Null(Read(id,"ProfitPerLp"));
            Assert.Equal("需 AK",Read(2,"Warning"));
            Assert.Equal("—",Read(5,"DailyText"));
            Assert.Equal(false,Read(5,"Recommended"));
            Field<CheckBox>(view,"_lpCapCheck").IsChecked=true;
            var cap=Field<TextBox>(view,"_lpCapBox");
            cap.Text="99";
            Assert.Equal("LP 上限不足",Field<TextBlock>(view,"BestItem").Text);
            cap.Text="100";
            Assert.Equal(96.9445,(double)Read(1,"ProfitPerLp")!,6);
            Assert.Equal("LP 余额不足",LpStoreView.BestRate(s,101,99,"buy","sell").Item);
            store.ReplaceLpOffers(101,[offer with {AkCost=1}]);
            Assert.Equal("另需 AK",LpStoreView.BestRate(s,101,100,"buy","sell").Item);
            store.ReplaceLpOffers(101,[offer]);
            Assert.Equal(15.555m,Read(1,"UnitCost"));
            Assert.Equal(1000m,Read(1,"UnitSale"));
            Assert.Equal(985m,Read(1,"UnitNet"));
            Assert.Equal(969.445m,Read(1,"UnitProfit"));
            Assert.Contains("每流程 5 件",(string)Read(1,"UnitSummary")!);
            Assert.Null(Read(2,"UnitCost"));
            Assert.Null(Read(3,"UnitProfit"));
            Assert.Null(Read(5,"UnitSale"));
            Assert.Equal(96.9445,(double)Read(1,"ProfitPerLp")!,6);
            Assert.Equal(96.9445,Pilot()!.Value,6);
            Assert.Equal("1 张 × 2 流程",Read(1,"QuantityLabel"));
            Assert.Equal(10L,Read(1,"OutputCount"));
            Assert.Equal("成品蓝图 · 1 张 × 2 流程",Read(1,"Title"));
            Assert.Equal("1 张 × 2 流程",Read(1,"Suffix"));
            Assert.Contains("ME 0% / TE 0%",Read(1,"ValuationNote")!.ToString());
            Assert.Equal(true,Read(1,"Recommended")); // 一张 2 流程，共 10 件，日均 10 件
            s.Db.UpsertMarketHistory(region,22,[new(region,22,Day(-1),1,1,1,1,40)],now.ToUnixTimeSeconds(),now.ToUnixTimeSeconds()+600);
            view.RefreshData();
            await WaitUntil(()=>grid.Items.Count==1 && Equals(true,Read(1,"Recommended")),"成交量恢复");
            Assert.Equal("成品蓝图",Field<TextBlock>(view,"BestItem").Text);
            store.ReplaceLpOffers(102,[offer with {CorporationId=102}]);
            Assert.Equal(96.9445,LpStoreView.BestRate(s,102,100,"buy","sell").Rate!.Value,6);
            store.ReplaceLpOffers(101,[offer with {IskCost=55}]);
            Assert.Equal(96.8945,Pilot()!.Value,6);
            foreach(var runs in new[]{1,5,10})
            {
                store.ReplaceLpOffers(101,[offer with {Quantity=runs,OfferId=19653}]);
                Assert.Equal((5*985*runs-30*runs-2.775*runs-40-50)/100,Pilot()!.Value,6);
            }
            foreach(var invalid in new[]{0,-1})
            {
                store.ReplaceLpOffers(101,[offer with {Quantity=invalid}]);
                Assert.Null(Pilot());
            }
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task LpSharesDepthAcrossRedemptionAndRecipeAndWalksBids()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        const int j=10000002;
        File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),"""{"SalesTaxPercent":0,"BrokerFeePercent":0,"IncludeJobCost":false,"IncludeJobTax":false}""");
        s.Db.ReplaceSdeData("depth",[new(1,9,"蓝图","Blueprint"),new(2,6,"物品","Item")],
            [new(10,1,"成品蓝图","BP",1,1,true,null),new(22,2,"成品","Product",1,1,true,1),new(34,2,"材料","Material",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",60,1)],
            [new(10,"manufacturing",34,2)],[new(10,"manufacturing",22,2,null)],[],[]);
        s.ExtendedStore.ReplaceSdeExtendedData([],[],[new(101,"模拟","Sim",null,"A","[]",true,false)]);
        var offer=new LpOfferRow(101,1,10,1,10,0,0,"""[{"type_id":34,"quantity":2}]""");
        s.ExtendedStore.ReplaceLpOffers(101,[offer]);
        void Book(long last,long second,long min=1)
        {
            var levels=new List<HubOrderRow>{new(j,1,34,false,6,1,1),new(j,2,34,false,8,2,1),new(j,3,22,true,120,1,1)};
            if(last>0)levels.Add(new(j,4,34,false,10,last,1));
            if(second>0)levels.Add(new(j,5,22,true,55,second,min));
            s.Db.ReplaceHubOrders(j,1,levels);
        }
        double? Rate()=>LpStoreView.BestRate(s,101,10,"buy","sell").Rate;
        Book(1,1);
        Assert.Equal(13.5,Rate()); // (120 + 55 - 4*10)/10
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        s.Db.UpsertMarketHistory(j,22,[new(j,22,DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd"),1,1,1,1,4)],now,now+3600);
        var store=new LpStoreView(s,new Host()){FetchHistoryAsync=(_,_,_)=>Task.CompletedTask};
        var grid=Field<DataGrid>(store,"_offerGrid");
        object? Read(string property)=>grid.Items.Count!=1?null:grid.Items[0].GetType().GetProperty(property)!.GetValue(grid.Items[0]);
        store.RefreshData();
        await WaitUntil(()=>Equals(true,Read("Recommended")),"足量报价参与推荐");
        Assert.Equal(13.5,Read("ProfitPerLp"));
        Assert.Equal(20d,Read("RequiredCost"));
        Assert.Equal(20d,Read("ManufacturingCost"));
        Assert.Equal(175d,Read("Income"));
        Assert.Equal(20m,Read("UnitCost"));
        Assert.Equal(87.5m,Read("UnitSale")); // 120 和 55 两档买单各一件
        Assert.Equal(67.5m,Read("UnitProfit"));
        Book(0,1);
        Assert.Null(Rate());
        store.RefreshData();
        await WaitUntil(()=>Equals(false,Read("Recommended")),"共用材料不能重复吃首档");
        Assert.Null(Read("ProfitPerLp"));
        Assert.Null(Read("UnitCost"));
        Assert.Null(Read("UnitProfit"));
        Assert.Equal("深度不足",Read("Warning"));
        Assert.Contains("卖盘不足，覆盖 3/4",(string)Read("Summary")!);
        Assert.Equal("—",Field<TextBlock>(store,"BestValue").Text);
        Book(1,0);
        Assert.Null(Rate());
        Book(1,10,2);
        Assert.Null(Rate());
        Book(1,1);
        Assert.Equal(13.5,Rate());
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",60,1)],
            [new(10,"manufacturing",34,2)],[new(10,"manufacturing",22,2,.5)],[],[]);
        Assert.Null(Rate());
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",60,1)],
            [new(10,"manufacturing",34,2)],[new(10,"manufacturing",22,2,null),new(10,"manufacturing",34,1,null)],[],[]);
        Assert.Null(Rate());
        s.ExtendedStore.ReplaceLpOffers(101,[offer with {TypeId=22,Quantity=2,RequiredItemsJson="[]"}]);
        Assert.Equal(17.5,Rate());
        Book(1,0);
        Assert.Null(Rate());
    }));

    [Fact]
    public Task LpStoreAndPilotUseSameNetRateButDifferentEligibility()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            // 旧版自定义税率仍应优先于新角色默认值。
            File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),"""{"SalesTaxPercent":1.5,"BrokerFeePercent":1}""");
            s.Config.OfflineImages=true;
            const int region=10000002;
            s.ExtendedStore.ReplaceSdeExtendedData([],[],[new(101,"商店","Store",null,"A","[]",true,false)]);
            s.Db.ReplaceSdeData("test",[new(1,6,"物品","Item")],[new(34,1,"成品","Product",1,1,true,1)],[],[]);
            s.ExtendedStore.ReplaceLpOffers(101,[new(101,1,34,1,1000,1900000,0,"[]")]);
            s.Db.ReplaceHubOrders(region,1,[new(region,1,34,true,4000000,100,1),new(region,2,34,false,4000000,100,1)]);
            var day=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
            void Volume(int n)=>s.Db.UpsertMarketHistory(region,34,[new(region,34,day,1,1,1,1,n)]);
            Volume(1);
            var store=new LpStoreView(s,new Host()){FetchHistoryAsync=(_,_,_)=>Task.CompletedTask};
            store.RefreshData();
            var list=Field<DataGrid>(store,"_offerGrid");
            var best=Field<TextBlock>(store,"BestValue");
            double? Rate()=>list.Items.Count==1?(double?)list.Items[0].GetType().GetProperty("ProfitPerLp")!.GetValue(list.Items[0]):null;
            double? Pilot(long lp=1000,string mode="sell")=>LpStoreView.BestRate(s,101,lp,mode,"sell").Rate;
            void Click(string button)=>Field<Button>(store,button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            // 4,000,000 less 60,000 sales tax, 40,000 listing fee and 1,900,000 redemption.
            await WaitUntil(()=>Rate()==2040,"即时出售只扣销售税");
            Assert.Equal(2040,Pilot(mode:"buy"));
            Field<RadioButton>(store,"SellToSell").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntil(()=>Rate()==2000,"挂卖单");
            Assert.Equal(2000,Pilot());
            Assert.Equal($"{2000:N0}",best.Text);
            var cap=Field<TextBox>(store,"_lpCapBox");
            Field<CheckBox>(store,"_lpCapCheck").IsChecked=true;
            cap.Text="1000";
            Assert.Equal(2000,Rate());
            foreach(var bad in new[]{"","-1","NaN","1,00","10.5","9223372036854775808"})
            {
                cap.Text=bad;
                Assert.Empty(list.Items);
                Assert.Equal("—",best.Text);
                cap.Text="1,000";
                Assert.Equal(2000,Rate());
            }
            Field<TextBox>(store,"_salesTaxBox").Text="4";
            Assert.Empty(list.Items);
            Assert.Equal("—",best.Text);
            Click("_recalcBtn");
            await WaitUntil(()=>Rate()==1900,"商店单独增加十万费用");
            Assert.Equal(2000,Pilot());
            Assert.Null(Pilot(999));
            Field<TextBox>(store,"_salesTaxBox").Text="1.5";
            Volume(0);
            Click("_recalcBtn");
            await WaitUntil(()=>Rate()==2000 && best.Text=="—","成交不足不影响单笔收益");
            Assert.Equal(2000,Pilot());
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task ResearchMissingIndexOnlySuspendsAffectedFee()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","BP"),new(2,6,"物品","Item")],
            [new(10,1,"研究蓝图","BP",1,1,true,null),new(22,2,"产品","Output",1,1,true,1),new(34,2,"材料","Input",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",60,1),new(10,"research_time",2100,1),new(10,"research_material",2100,1)],
            [new(10,"manufacturing",34,4)],[new(10,"manufacturing",22,1,null)],[],[]);
        s.IndustryStore.ReplaceCostIndices([new(30000142,"researching_material_efficiency",0)]);
        s.Db.ReplaceGlobalPrices([new(34,100000,1),new(22,500000,500000)]);
        var view=new ResearchView(s,new Host());
        view.RefreshData();
        TextBox Box(string name)=>Field<TextBox>(view,name);
        Box("_toMeBox").Text=Box("_toTeBox").Text="1";
        Box("_facTaxBox").Text="0";
        var grid=Field<DataGrid>(view,"_facilityGrid");
        var summary=Field<TextBlock>(view,"_resSummary");
        void Run()=>typeof(ResearchView).GetMethod("RunResearchSimulation",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,null);
        object? Value(string key)=>grid.Items[0].GetType().GetProperty(key)!.GetValue(grid.Items[0]);
        Run();
        Assert.Equal(160d,Value("MeCost"));
        Assert.Null(Value("TeCost"));
        Assert.Contains("安装费待核",summary.Text);
        var step=Field<DataGrid>(view,"_stepGrid").Items[1];
        Assert.Equal("—",step.GetType().GetProperty("StepCostText")!.GetValue(step));
        Assert.Equal(8000d.ToString("N0"),step.GetType().GetProperty("CumulativePtv")!.GetValue(step));
        Box("_toTeBox").Text="0";
        Run();
        Assert.Contains("最快方案安装费估算",summary.Text);
        Assert.Contains("TE 未研究",summary.Text);
        Box("_toTeBox").Text="1";
        Box("_teIndexBox").Text="2.06";
        Run();
        Assert.NotNull(Value("TeCost"));
        Assert.Contains("TE 手工指数",summary.Text);
        File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),"""{"IncludeJobTax":false}""");
        Run();
        Assert.Equal("0",Box("_sccTaxBox").Text);
        Assert.Equal("0",Box("_facTaxBox").Text);
        Box("_sccTaxBox").Text="1";
        File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),"""{"JobTaxRate":"0.02"}""");
        Run();
        Assert.Equal("1",Box("_sccTaxBox").Text);
        Assert.Equal("0",Box("_facTaxBox").Text);
        return Task.CompletedTask;
    }));

    [Fact]
    public void InventionScreenshotUsesBeforeDiscountAmountAndValidatesTotals()
    {
        InventionScreenshot.Line[] lines=[
            new("预估物品价值(EIV)",0,200,20,20),new("129,533,400星币",400,560,20,20),
            new("基础项目成本(JCB)",0,200,70,20),new("2.0%EIV",250,350,70,20),new("2,590,668星币",410,560,70,20),
            new("星系成本指数",0,200,180,20),new("7.15%JCB",250,350,180,20),new("185,250星币",410,560,180,20),
            new("项目总计毛成本",0,200,330,20),new("175,987星币",410,560,330,20),
            new("税总额",0,200,490,20),new("103,627星币",410,560,490,20),
            new("目总费用",25,200,550,20),new("279,614星",410,560,550,20)];
        Assert.Equal(new InventionQuote(7.1506653882m,2590668,null,279614),InventionScreenshot.Parse(lines));
        Assert.Equal("巨鸟级蓝图",InventionScreenshot.Parse([..lines,new("巨鸟级蓝图*",-500,0,40,20)]).SourceName);
        Assert.Throws<InvalidOperationException>(()=>InventionScreenshot.Parse(lines[..^1]));
        Assert.Throws<InvalidOperationException>(()=>InventionScreenshot.Parse([..lines,lines[7]]));
        lines[7]=lines[7] with {Text="195,250星币"};
        Assert.Throws<InvalidDataException>(()=>InventionScreenshot.Parse(lines));
        lines[7]=lines[7] with {Text="185,250星币"};
        lines[^1]=lines[^1] with {Text="279,615星"};
        Assert.Throws<InvalidDataException>(()=>InventionScreenshot.Parse(lines));
    }

    [Fact]
    public Task InventionPasteKeepsTextPasteAndRejectsLateResults()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var data=new DataObject();
        data.SetText("7.15");
        Assert.Null(InventionScreenshot.Image(data));
        var view=new ResearchView(s,new Host());
        var tab=Field<TabItem>(view,"_invention");
        var idx=Field<TextBox>(view,"_invIndexBox");
        var paste=Field<Button>(view,"_pasteScreenshot");
        await view.ApplyScreenshotAsync(()=>throw new Exception("Inactive tab"));
        tab.IsSelected=true;
        idx.Text="7.15";
        var late=new TaskCompletionSource<InventionQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task=view.ApplyScreenshotAsync(()=>late.Task);
        Assert.False(paste.IsEnabled);
        idx.Text="4.2";
        late.SetResult(new(7.1506653882m,2590668,null,279614));
        await task;
        Assert.True(paste.IsEnabled);
        Assert.Equal("4.2",idx.Text);
        await view.ApplyScreenshotAsync(()=>Task.FromException<InventionQuote>(new InvalidOperationException()));
        Assert.Equal("4.2",idx.Text);
        Assert.Contains("保留",Field<TextBlock>(view,"_inventionStatus").Text);
        var ui=SynchronizationContext.Current;
        try {
            SynchronizationContext.SetSynchronizationContext(null);
            task=view.ApplyScreenshotAsync(()=>Task.Run(()=>new InventionQuote(7.1506570242m,3761962,null,406033)));
        }
        finally {SynchronizationContext.SetSynchronizationContext(ui);}
        await task;
        Assert.Equal("7.1506570242",idx.Text);
        Assert.True(paste.IsEnabled);
        Assert.Null(idx.Tag);
    }));

    [Fact]
    public Task InventionLatestPasteWinsWhileOcrIsBusy()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var view=new ResearchView(s,new Host());
        Field<TabItem>(view,"_invention").IsSelected=true;
        var index=Field<TextBox>(view,"_invIndexBox");
        var status=Field<TextBlock>(view,"_inventionStatus");
        var active=new TaskCompletionSource<InventionQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first=view.ApplyScreenshotAsync(()=>{started.SetResult();return active.Task;});
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        int calls=0;
        var second=view.ApplyScreenshotAsync(()=>{calls++;return Task.FromResult(new InventionQuote(6m,1,null,1));});
        var third=view.ApplyScreenshotAsync(()=>{calls++;return Task.FromResult(new InventionQuote(7.1506570242m,3761962,null,406033));});
        Assert.Equal(0,calls);
        active.SetResult(new(7.1506653882m,2590668,null,279614));
        await Task.WhenAll(first,second,third);
        Assert.Equal(1,calls);
        Assert.Equal("7.1506570242",index.Text);

        var old=new TaskCompletionSource<InventionQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        first=view.ApplyScreenshotAsync(()=>old.Task);
        var invalid=view.ApplyScreenshotAsync(()=>throw new InvalidOperationException());
        old.SetResult(new(4m,1,null,1));
        await Task.WhenAll(first,invalid);
        Assert.Equal("7.1506570242",index.Text);
        Assert.Contains("保留",status.Text);

        index.Clear();
        var late=new TaskCompletionSource<InventionQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        first=view.ApplyScreenshotAsync(()=>late.Task);
        var pending=view.ApplyScreenshotAsync(()=>Task.FromResult(new InventionQuote(9m,1,null,1)));
        var system=Field<IndustrySystemPicker>(view,"_invSystem");
        system.RaiseEvent(new TextChangedEventArgs(TextBox.TextChangedEvent,UndoAction.None));
        late.SetResult(new(4m,1,null,1));
        await Task.WhenAll(first,pending);
        Assert.Empty(index.Text);
        var began=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale=new TaskCompletionSource<InventionQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        first=view.ApplyScreenshotAsync(()=>{began.SetResult();return stale.Task;});
        await began.Task.WaitAsync(TimeSpan.FromSeconds(5));
        s.Db.ReplaceGlobalPrices([new(34,100000,1)]);
        stale.SetResult(new(4m,1,null,1));
        await first;
        Assert.Empty(index.Text);
    }));

    [Fact]
    public Task SameSizeSdeRefreshReplacesBlueprintAndInventionOptions()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","Blueprint")],[
            new(10,1,"源图","Source",1,1,true,1),new(20,1,"甲蓝图","A",1,1,true,1),
            new(21,1,"乙蓝图","B",1,1,true,1)],[],[]);
        void Replace(int target)=>s.IndustryStore.ReplaceSdeIndustryData(
            [new(10,"invention",60,1),new(target,"manufacturing",60,1)],[],
            [new(10,"invention",target,1,.26)],[],[]);
        Replace(20);
        var calc=new BlueprintCalcView(s,new Host());
        calc.RefreshData();
        var options=Field<ComboBox>(calc,"_blueprintCombo");
        var view=new ResearchView(s,new Host());
        Field<TabItem>(view,"_invention").IsSelected=true;
        var targets=Field<ComboBox>(view,"_invTarget");
        targets.SelectedIndex=0;
        Assert.Contains("甲蓝图",options.Items[0].ToString());
        Assert.Contains("甲蓝图",targets.Text);
        Replace(21);
        calc.RefreshData();
        view.RefreshData();
        Assert.Contains("乙蓝图",options.Items[0].ToString());
        Assert.Contains("乙蓝图",targets.Items[0].ToString());
        Assert.Null(targets.SelectedItem);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task InventionReplaysEagleAndOnyxQuotesWithSeparateConsumables()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","Blueprint")],[
            new(10,1,"巨鸟级蓝图","Moa",1,1,true,1),new(20,1,"银鹰级蓝图","Eagle",1,1,true,1),
            new(21,1,"奥尼克斯级蓝图","Onyx",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"invention",60,1)],
            [new(10,"invention",35,2),new(20,"manufacturing",34,1),new(21,"manufacturing",36,1)],
            [new(10,"invention",20,1,.26),new(10,"invention",21,1,.26)],[],[]);
        s.Db.ReplaceGlobalPrices([new(34,129533400,1),new(35,1,10),new(36,188098100,1)]);
        var view=new ResearchView(s,new Host());
        Field<TabItem>(view,"_invention").IsSelected=true;
        var structure=Field<ComboBox>(view,"_invStructure");
        structure.SelectedIndex=structure.Items.Count-1;
        var tax=Field<TextBox>(view,"_invFacilityTax");
        tax.Text="0";
        var eagle=new InventionQuote(7.1506653882m,2590668,"巨鸟级蓝图",279614);
        var onyx=new InventionQuote(7.1506570242m,3761962,"巨鸟级蓝图",406033);
        foreach(var quote in new[]{eagle,onyx,eagle})
        {
            await view.ApplyScreenshotAsync(()=>Task.FromResult(quote));
            Assert.Contains(quote==eagle?"银鹰级蓝图":"奥尼克斯级蓝图",Field<ComboBox>(view,"_invTarget").Text);
            Assert.Contains("安装费与截图一致",Field<TextBlock>(view,"_inventionStatus").Text);
            Assert.Empty(Field<TextBox>(view,"_invPreviewFee").Text);
            Assert.Equal((quote.Total+20).ToString(),Field<TextBox>(view,"_invAttemptCostBox").Text);
        }
        tax.Text="1";
        await view.ApplyScreenshotAsync(()=>Task.FromResult(onyx));
        Assert.Equal("443673",Field<TextBox>(view,"_invAttemptCostBox").Text);
    }));

    [Fact]
    public Task InventionPasteSelectsOnlyUniqueSourceAndJobCostAndSwitchesTarget()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","Blueprint")],[
            new(10,1,"源图","Source",1,1,true,1),new(11,1,"其他图","Other",1,1,true,1),
            new(20,1,"甲蓝图","A",1,1,true,1),new(21,1,"乙蓝图","B",1,1,true,1),
            new(22,1,"丙蓝图","C",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"invention",60,1),new(11,"invention",60,1)],
            [new(10,"invention",35,2),new(20,"manufacturing",34,4),new(21,"manufacturing",36,2),
             new(22,"manufacturing",34,4)],
            [new(10,"invention",20,1,.26),new(10,"invention",21,1,.26),new(11,"invention",22,1,.26)],[],[]);
        s.Db.ReplaceGlobalPrices([new(34,100000,1),new(35,1,10),new(36,249990,1)]);
        var view=new ResearchView(s,new Host());
        Field<TabItem>(view,"_invention").IsSelected=true;
        var target=Field<ComboBox>(view,"_invTarget");
        var grid=Field<DataGrid>(view,"_inventionGrid");
        Task Paste(decimal jcb)=>view.ApplyScreenshotAsync(()=>Task.FromResult(new InventionQuote(7.15m,jcb,"源图",912)));
        Assert.Null(target.SelectedItem);
        await Paste(8000);
        Assert.Contains("甲蓝图",target.Text);
        Assert.Equal(9,grid.Items.Count);
        var delayed=new TaskCompletionSource<InventionQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first=view.ApplyScreenshotAsync(()=>{started.SetResult();return delayed.Task;});
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var last=Paste(10000);
        delayed.SetResult(new(4m,8000,"源图",912));
        await Task.WhenAll(first,last);
        Assert.Contains("乙蓝图",target.Text);
        Assert.Equal(9,grid.Items.Count);
        Assert.Contains("乙蓝图",Field<TextBlock>(view,"_inventionStatus").Text);
        await Paste(8000);
        Assert.Contains("甲蓝图",target.Text);
        await Paste(8001);
        Assert.Null(target.SelectedItem);
        Assert.Empty(grid.Items);
        s.Db.ReplaceGlobalPrices([new(34,100000,1),new(35,1,10),new(36,199990,1)]);
        await Paste(8000);
        Assert.Null(target.SelectedItem);
        Assert.Contains("无法唯一确定",Field<TextBlock>(view,"_inventionStatus").Text);
    }));

    [Fact]
    public Task InventionCroppedQuoteCannotUseAnUnrelatedTarget()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","Blueprint")],[
            new(10,1,"源图","Source",1,1,true,1),new(20,1,"甲蓝图","A",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"invention",60,1)],
            [new(10,"invention",35,2),new(20,"manufacturing",34,4)],[new(10,"invention",20,1,.26)],[],[]);
        s.Db.ReplaceGlobalPrices([new(34,100000,1),new(35,1,10)]);
        var view=new ResearchView(s,new Host());
        Field<TabItem>(view,"_invention").IsSelected=true;
        var target=Field<ComboBox>(view,"_invTarget");
        var grid=Field<DataGrid>(view,"_inventionGrid");
        var status=Field<TextBlock>(view,"_inventionStatus");
        target.SelectedIndex=0;
        await view.ApplyScreenshotAsync(()=>Task.FromResult(new InventionQuote(7.15m,8000,null,912)));
        Assert.Equal(9,grid.Items.Count);
        Assert.Contains("甲蓝图",target.Text);
        Assert.Contains("安装费与截图一致",status.Text);
        Field<TextBox>(view,"_invFacilityTax").Text="0";
        await view.ApplyScreenshotAsync(()=>Task.FromResult(new InventionQuote(7.15m,8000,null,912)));
        Assert.Contains("试算差额 -20 ISK",status.Text);
        Assert.Empty(Field<TextBox>(view,"_invPreviewFee").Text);
        Assert.Equal("912",Field<TextBox>(view,"_invAttemptCostBox").Text);
        await view.ApplyScreenshotAsync(()=>Task.FromResult(new InventionQuote(7.16m,10000,null,1141)));
        Assert.Null(target.SelectedItem);
        Assert.Empty(grid.Items);
        Assert.Empty(Field<TextBox>(view,"_invAttemptCostBox").Text);
        Assert.Equal("7.16",Field<TextBox>(view,"_invIndexBox").Text);
        Assert.Contains("目标",status.Text);
    }));

    [Fact]
    public Task InventionScreenshotReplacesQuoteUntilEditOrRefresh()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","Blueprint")],[new(10,1,"源图","Source",1,1,true,1),
            new(20,1,"A","A",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"invention",60,1)],
            [new(10,"invention",35,2),new(20,"manufacturing",34,4)],
            [new(10,"invention",20,1,.26)],[],[]);
        s.IndustryStore.ReplaceCostIndices([new(30000142,"invention",.04)]);
        s.Db.ReplaceGlobalPrices([new(34,100000,1),new(35,1,10)]);
        var view=new ResearchView(s,new Host());
        view.RefreshData();
        Field<TabItem>(view,"_invention").IsSelected=true;
        Field<ComboBox>(view,"_invTarget").SelectedIndex=0;
        var idx=Field<TextBox>(view,"_invIndexBox");
        var quote=Field<TextBox>(view,"_invPreviewFee");
        var amount=Field<TextBox>(view,"_invAttemptCostBox");
        var summary=Field<TextBlock>(view,"_invSummary");
        var grid=Field<DataGrid>(view,"_inventionGrid");
        for(int i=0;i<2;i++)
        {
            quote.Text="279,614";
            await view.ApplyScreenshotAsync(()=>Task.FromResult(new InventionQuote(7.1506653882m,8000,null,912)));
            Assert.Equal("7.1506653882",idx.Text);
            Assert.Empty(quote.Text);
            Assert.False(amount.IsReadOnly);
            Assert.Equal(9,grid.Items.Count);
            Assert.Contains("截图反推",summary.Text);
            Assert.DoesNotContain("最低期望",summary.Text);
        }
        s.IndustryStore.ReplaceCostIndices([new(30000142,"invention",.05)]);
        view.RefreshData();
        Assert.Empty(grid.Items);
        Assert.Empty(amount.Text);
        idx.Text="7.15";
        Assert.Contains("手工发明指数",summary.Text);
        Assert.NotEmpty(amount.Text);
    }));

    [Fact]
    public Task InventionQuoteIsScopedAndCannotReplaceMissingMaterials()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","Blueprint")],[new(10,1,"源图","Source",1,1,true,1),
            new(20,1,"A","A",1,1,true,1),new(21,1,"B","B",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"invention",60,1)],
            [new(10,"invention",35,2),new(20,"manufacturing",34,4),new(21,"manufacturing",34,6)],
            [new(10,"invention",20,1,.26),new(10,"invention",21,1,.26)],[],[]);
        s.IndustryStore.ReplaceCostIndices([new(30000142,"invention",.04)]);
        s.Db.ReplaceGlobalPrices([new(34,100000,1),new(35,1,10)]);
        var view=new ResearchView(s,new Host());
        Field<TabItem>(view,"_invention").IsSelected=true;
        var target=Field<ComboBox>(view,"_invTarget");
        target.SelectedIndex=0;
        TextBox Box(string name)=>Field<TextBox>(view,name);
        var amount=Box("_invAttemptCostBox");
        var quote=Box("_invPreviewFee");
        var summary=Field<TextBlock>(view,"_invSummary");
        var grid=Field<DataGrid>(view,"_inventionGrid");
        void Run()=>typeof(ResearchView).GetMethod("RunInventionSimulation",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,null);
        quote.Text="279,614";
        Assert.Equal("279634",amount.Text);
        Assert.True(amount.IsReadOnly);
        Box("_invTimeReduction").Text="12";
        Run();
        Assert.Equal(9,grid.Items.Count);
        Assert.Contains("游戏预览",summary.Text);
        Assert.DoesNotContain("最低期望",summary.Text);
        target.SelectedIndex=1;
        Assert.Empty(quote.Text);
        Assert.False(amount.IsReadOnly);
        Assert.Equal("1010",amount.Text);
        foreach(var invalid in new[]{"-1","NaN","1,00","1e9","1.2.3","1.239"})
        {
            quote.Text=invalid;
            Run();
            Assert.Empty(amount.Text);
            Assert.Empty(grid.Items);
        }
        quote.Text="406,033";
        Field<ComboBox>(view,"_invStructure").SelectedIndex=3;
        Assert.Empty(quote.Text);
        quote.Text="406033";
        Box("_invFacilityTax").Text="0";
        Assert.Empty(quote.Text);
        quote.Text="406033";
        Box("_invIndexBox").Text="7.15";
        Assert.Empty(quote.Text);
        amount.Text="12345";
        Box("_invTimeReduction").Text="5";
        Assert.Equal("12345",amount.Text);
        quote.Text="406033";
        s.Db.ReplaceGlobalPrices([new(34,100000,1)]);
        Box("_invBaseRunsBox").Text="2";
        Run();
        Assert.Empty(grid.Items);
        Assert.Empty(amount.Text);
        Assert.Empty(quote.Text);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task InventionAutomaticCostExpiresOnMarketOrFeeChange()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","Blueprint")],[new(10,1,"源图","Source",1,1,true,1),new(20,1,"目标图","Target",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"invention",60,1)],[new(10,"invention",35,2),new(20,"manufacturing",34,4)],[new(10,"invention",20,10,.34)],[],[]);
        s.IndustryStore.ReplaceCostIndices([new(30000142,"invention",.04)]);
        s.Db.ReplaceGlobalPrices([new(34,100000,1),new(35,1,10)]);
        var view=new ResearchView(s,new Host());
        Field<TabItem>(view,"_invention").IsSelected=true;
        var target=Field<ComboBox>(view,"_invTarget");
        void Read(){target.SelectedIndex=-1;target.SelectedIndex=0;}
        var grid=Field<DataGrid>(view,"_inventionGrid");
        var summary=Field<TextBlock>(view,"_invSummary");
        void Run()=>typeof(ResearchView).GetMethod("RunInventionSimulation",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,null);
        Read();Run();
        Assert.Equal(9,grid.Items.Count);
        var amount=Field<TextBox>(view,"_invAttemptCostBox");
        Assert.Equal("680",amount.Text);
        Field<ComboBox>(view,"_invStructure").SelectedIndex=3;
        Field<TextBox>(view,"_invFacilityTax").Text="0";
        Assert.Empty(grid.Items);
        Assert.Equal("644",amount.Text);
        Assert.Contains("624 ISK",summary.Text);
        Field<TextBox>(view,"_invFacilityTax").Text="NaN";
        Assert.Empty(amount.Text);
        Field<TextBox>(view,"_invFacilityTax").Text="0";
        s.Db.ReplaceGlobalPrices([new(34,100000,1),new(35,1,11)]);
        Run();
        Assert.Empty(grid.Items);
        Assert.Contains("重读",summary.Text);
        Read();Run();
        Assert.Equal(9,grid.Items.Count);
        File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),"""{"IncludeJobTax":false}""");
        Run();
        Assert.Empty(grid.Items);
        Read();Run();
        Assert.Equal(9,grid.Items.Count);
        s.IndustryStore.ReplaceCostIndices([new(30000142,"invention",.040001)]);
        Run();
        Assert.Empty(grid.Items);
        Field<TextBox>(view,"_invAttemptCostBox").Text="1000";
        Run();
        Assert.Contains("手工",summary.Text);
        Assert.DoesNotContain("最低期望",summary.Text);
        s.Db.ReplaceGlobalPrices([new(34,100000,1)]);
        Read();Run();
        Assert.Empty(grid.Items);
        Assert.Empty(amount.Text);
        Assert.Contains("安装费约",summary.Text);
        Assert.Contains("耗材均价待核",summary.Text);
        var index=Field<TextBox>(view,"_invIndexBox");
        Assert.Equal("4.0001",index.Text);
        Assert.Equal(.040001,Assert.IsType<IndustryIndex>(index.Tag).Rate);
        index.Text="7.123456789";
        Read();
        Assert.Equal("7.123456789",index.Text);
        Assert.Null(index.Tag);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task PlannerAndBatchRepriceCombinedDemandOnStationChange()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        const int j=10000002,a=10000043;
        const string m="manufacturing";
        s.Config.DefaultOriginRegion=j;
        s.Db.ReplaceSdeData("test",[new(1,6,"物品","Item")],[new(34,1,"三钛合金","Tritanium",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,m,60,10)],[new(10,m,34,2)],[new(10,m,22,1,null)],[],[]);
        s.IndustryStore.ReplaceCostIndices([new(30000142,m,.05)]);
        s.Db.ReplaceGlobalPrices([new(34,5,5),new(22,100,100)]);
        s.Db.ReplaceHubOrders(j,1,[new(j,1,34,false,6,1,1),new(j,2,34,false,8,1,1),new(j,3,34,false,10,2,1),new(j,4,22,false,100,5,1)]);
        s.Db.ReplaceHubOrders(a,1,[new(a,5,34,false,5,1,1)]);
        for(int i=0;i<2;i++)s.IndustryStore.AddProductionPlan(new(0,10,"测试",1,0,0,0,0,m,""));
        var batch=new BatchView(s,new Host());
        batch.RefreshData();
        var planner=new PlannerView(s,new Host());
        planner.RefreshData();
        typeof(PlannerView).GetMethod("SummarizeAllBatches",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(planner,null);
        foreach(var view in new object[]{batch,planner})
        {
            var summary=Field<TextBlock>(view,"_summaryText");
            var hub=Field<ComboBox>(view,"_hub");
            Assert.Contains("逐档采购 34.00　整单预算 40.00",summary.Text);
            hub.SelectedItem=AppConfig.Hubs[a];
            Assert.Contains("缺 3",summary.Text);
            Assert.Contains("暂停",summary.Text);
            Assert.Equal("三钛合金 4",Assert.Single(Field<List<string>>(view,"_multibuyLines")));
            hub.SelectedItem=AppConfig.Hubs[j];
            Assert.Contains("整单预算 40.00",summary.Text);
        }
        return Task.CompletedTask;
    }));

    [Fact]
    public Task BatchConsolidatesSharedComponentsAndSwitchingToBuyInvalidatesCopiedQuantities()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        const string m="manufacturing";
        s.IndustryStore.ReplaceSdeIndustryData([new(10,m,60,10),new(11,m,60,10),new(12,m,60,10),new(13,m,60,10)],
            [new(10,m,101,1),new(10,m,102,1),new(11,m,103,2),new(12,m,103,1),new(13,m,34,10)],
            [new(10,m,100,1,null),new(11,m,101,1,null),new(12,m,102,1,null),new(13,m,103,4,null)],[],[]);
        s.IndustryStore.AddProductionPlan(new(0,10,"测试",1,0,0,10,0,m,""));
        var view=new BatchView(s,new Host());
        view.RefreshData();
        var grid=Field<DataGrid>(view,"_table");
        var lines=Field<List<string>>(view,"_multibuyLines");
        var raw=Assert.Single(grid.Items.Cast<BatchView.BatchMaterialRowVm>());
        Assert.Equal(34,raw.IconTypeId);
        Assert.Equal(10,raw.ToBuy); // 成品设施加成不继承到子件
        Assert.EndsWith(" 10",Assert.Single(lines));
        s.IndustryStore.UpsertMyBlueprint(new(13,"子件蓝图",10,0,true,1,"",1));
        view.RefreshData();
        Assert.Equal(9,Assert.Single(grid.Items.Cast<BatchView.BatchMaterialRowVm>()).ToBuy);
        var option=Field<CheckBox>(view,"_buyComponents");
        option.IsChecked=true;
        option.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Empty(lines);
        Assert.Null(grid.ItemsSource);
        view.RefreshData();
        Assert.Equal(new[]{101,102},grid.Items.Cast<BatchView.BatchMaterialRowVm>().Select(x=>x.IconTypeId).Order());
        Assert.Equal(2,lines.Count);
        Assert.All(lines,line=>Assert.EndsWith(" 1",line));
        return Task.CompletedTask;
    }));

    [Fact]
    public Task IndustryProgressUsesCachedTimesWithoutCountingCancelledJobsAsDelivered()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        var now=DateTimeOffset.UtcNow;
        IndustryJobRow Job(long id,string state)=>new(101,"character",id,101,1,1,1,id,100,500,2,50,state,600,
            now.AddMinutes(-5).ToString("O"),now.AddMinutes(5).ToString("O"));
        s.Characters.UpsertCharacter(new(101,"Pilot",99,"Corp",0,0,"[]",0,0,1));
        s.Characters.ReplaceIndustryJobs(101,"character",[Job(1,"active"),Job(2,"ready"),Job(3,"paused"),
            Job(4,"cancelled"),Job(5,"reverted"),Job(6,"delivered")]);
        var view=new IndustryJobsView(s,new Host());
        view.RefreshData();
        var grid=Field<DataGrid>(view,"_grid");
        IndustryJobsView.IndustryJobRowVm Row(long id)=>grid.Items.Cast<IndustryJobsView.IndustryJobRowVm>().Single(x=>x.JobId==id);
        var summary=Field<TextBlock>(view,"_summaryCountText");
        Assert.Contains("已交付 1 · 已取消 1 · 已回退 1",summary.Text);
        var paused=Row(3);
        grid.SelectedItem=Row(1);
        view.UpdateProgress(now.AddMinutes(6));
        Assert.Same(paused,Row(3));
        Assert.Same(Row(1),grid.SelectedItem);
        Assert.Equal("ready",Row(1).StatusCode);
        Assert.Contains("待同步",Row(1).RemainingAndProgress);
        Assert.Contains("待交付 2",summary.Text);
        var status=Field<ComboBox>(view,"_statusCombo");
        status.SelectedIndex=2;
        Assert.Equal(2,grid.Items.Count);
        status.SelectedIndex=4;
        Assert.Same(Row(6),Assert.Single(grid.Items.Cast<object>()));
        status.SelectedIndex=5;
        Assert.Same(Row(4),Assert.Single(grid.Items.Cast<object>()));
        return Task.CompletedTask;
    }));

    [Fact]
    public Task IndustryCostSearchSuggestsRegionsAndKeepsSystemAndSecurityFilters()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        s.IndustryStore.ReplaceCostIndices([new(30000142,"manufacturing",.05),new(30000144,"manufacturing",.04),
            new(30000162,"manufacturing",.03),new(30000240,"manufacturing",.02),new(30002187,"manufacturing",.01)]);
        var view=new UniverseView(s,false);
        var search=Field<TextBox>(view,"search");
        var grid=Field<DataGrid>(view,"table");
        var filter=Field<ComboBox>(view,"filter");
        var chooser=Field<Dealer.SystemSuggestions>(view,"suggestions");
        await view.Load(false);
        Assert.Equal(5,grid.Items.Count);
        foreach(var query in new[]{"伏尔","THE fOrge","10000002","  forge  "})
        {
            search.Text=query;
            Assert.Equal(3,grid.Items.Count);
        }
        search.Text="the for";
        var hits=await chooser.Find(search.Text,CancellationToken.None);
        var first=hits.First();
        Assert.Equal("伏尔戈",first.Value);
        Assert.Contains("星域",first.Detail);
        Assert.Contains("The Forge",first.Caption);
        Assert.Single(hits,x=>x.Value=="伏尔戈");
        chooser.Show(Dealer.SystemSuggestions.Current(search.Text,0,false),hits);
        Assert.True(chooser.Handle(Key.Down));
        Assert.True(chooser.Handle(Key.Enter));
        Assert.Equal("伏尔戈",search.Text);
        Assert.Equal(3,grid.Items.Count);
        filter.SelectedIndex=2;
        Assert.Single(grid.Items.Cast<object>());
        Assert.Contains("马伊拉",grid.SelectedItem?.ToString());
        filter.SelectedIndex=3;
        Assert.Equal(2,grid.Items.Count);
        search.Text="静寂谷";
        Assert.Empty(grid.Items);
        Assert.Null(grid.SelectedItem);
        Assert.Empty(Field<System.Windows.Controls.Canvas>(view,"chart").Children);
        filter.SelectedIndex=1;
        Assert.Single(grid.Items.Cast<object>());
        Assert.Contains("4-HWWF",grid.SelectedItem?.ToString());
        Assert.Equal("静寂谷",(await chooser.Find("10000003",CancellationToken.None)).First().Value);
        search.Text="vale of";
        Assert.Single(grid.Items.Cast<object>());
        filter.SelectedIndex=0;
        foreach(var query in new[]{"吉他","JitA","30000142"})
        {
            search.Text=query;
            Assert.Single(grid.Items.Cast<object>());
            Assert.Contains("吉他",grid.SelectedItem?.ToString());
            Assert.Contains(await chooser.Find(query,CancellationToken.None),x=>x.Value=="吉他");
        }
        search.Clear();
        Assert.Equal(5,grid.Items.Count);
        Assert.DoesNotContain(await chooser.Find("",CancellationToken.None),x=>x.Value=="伏尔戈");
    }));


    [Fact]
    public Task IndustryIndexAndBlueprintHandoffUseLocalInputs()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            s.Config.OfflineImages=true;
            s.IndustryStore.ReplaceCostIndices([new(30000142,"manufacturing",.05),new(30000142,"researching_material_efficiency",.02),
                new(30000142,"researching_time_efficiency",.03),new(30000142,"copying",.04),new(30000142,"invention",.06),new(30000142,"reaction",.07)]);
            s.IndustryStore.ReplaceSdeIndustryData([new(691,"manufacturing",6000,30),new(691,"research_material",2100,30),
                new(691,"research_time",2100,30),new(691,"copying",4800,30)],[new(691,"manufacturing",34,32000)],
                [new(691,"manufacturing",587,1,null)],[new(691,"manufacturing",3380,1)],[]);
            var shell=new MainWindow(s){SuppressStartupAutomation=true};
            try
            {
                typeof(MainWindow).GetMethod("ShowIntel",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(shell,[true]);
                shell.NavigateToImmediate("工业系数");
                var view=Assert.IsType<UniverseView>(shell.PageHost.Content);
                using(var connection=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False"))
                {
                    connection.Open();
                    using var cmd=connection.CreateCommand();
                    cmd.CommandText="UPDATE cost_daily SET observed=day*86400 WHERE system=30000142";
                    Assert.Equal(1,cmd.ExecuteNonQuery());
                }
                Assert.Equal(0,Assert.Single(s.IndustryStore.CostSamples(30000142)).Stamp%86400);
                await view.Load(false);
                var cost=Assert.Single(Field<DataGrid>(view,"table").Items.Cast<object>());
                Assert.Equal(new double?[]{.05,.02,.03,.04,.06,.07},(double?[])cost.GetType().GetProperty("Values")!.GetValue(cost)!);
                Assert.Empty(s.IndustryStore.CostSamples(30002187));

                s.Characters.ReplaceBlueprints(42,"character",[
                    new(42,"character",1,691,1,"Hangar",-2,20,10,0),
                    new(42,"character",2,691,1,"Hangar",-2,18,9,3)]);
                var library=new BlueprintLibraryView(s,shell);
                typeof(BlueprintLibraryView).GetMethod("ImportFromEsi",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(library,[false]);
                var imported=Assert.Single(s.IndustryStore.ListMyBlueprints());
                Assert.Equal(3,imported.Runs);
                Assert.Equal(9,imported.Me);
                Assert.Equal(18,imported.Te);
                Assert.True(imported.IsCopy);

                shell.CalculateBlueprint(691,"实物 #1",10,20,3);
                var calc=Assert.IsType<BlueprintCalcView>(shell.PageHost.Content);
                var result=Field<BlueprintCalcResult>(calc,"_lastResult");
                Assert.Equal(3,result.Runs);
                Assert.Equal(10,result.Me);
                Assert.Equal(20,result.Te);
                Assert.Contains("实物 #1",Field<TextBlock>(calc,"_footerText").Text);
                Assert.Contains("未选角色",Field<DataGrid>(calc,"_skillsGrid").Items[0].ToString());
                Field<TextBox>(calc,"_runsBox").Text="4";
                typeof(BlueprintCalcView).GetMethod("Calculate",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(calc,null);
                Assert.Null(Field<BlueprintCalcResult?>(calc,"_lastResult"));
                Assert.Contains("仅剩 3",Field<TextBlock>(calc,"_actionHint").Text);
                calc.UseBlueprint(999,"手工",0,0,null);
                Assert.Null(Field<BlueprintCalcResult?>(calc,"_lastResult"));
                Assert.False(Field<Button>(calc,"_btnAddPlan").IsEnabled);

                var research=new ResearchView(s,new Host());
                research.RefreshData();
                typeof(ResearchView).GetMethod("RunResearchSimulation",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(research,null);
                var steps=Field<DataGrid>(research,"_stepGrid");
                Assert.Equal(Visibility.Visible,steps.Visibility);
                Assert.NotEmpty(steps.Items);
                var summary=Field<TextBlock>(research,"_resSummary").Text;
                Assert.Contains("复制基础工时 4800",summary);
                Assert.Contains("安装费待核",summary);
                Field<TextBox>(research,"_teIndexBox").Text="";
                Assert.Empty(Field<DataGrid>(research,"_facilityGrid").Items.Cast<object>());
                Assert.Equal(Visibility.Collapsed,steps.Visibility);
                var invention=Field<TabItem>(research,"_invention");
                Assert.Null(invention.Content);
                var tabs=Assert.Single(((Grid)research.Content).Children.OfType<TabControl>());
                tabs.SelectedItem=invention;
                var results=Field<DataGrid>(research,"_inventionGrid");
                Assert.Contains("缺价",results.Items[1].ToString());
                var first=results.ItemsSource;
                research.RefreshData();
                Assert.NotSame(first,results.ItemsSource);
                tabs.SelectedIndex=0;
                first=results.ItemsSource;
                research.RefreshData();
                Assert.Same(first,results.ItemsSource);
                tabs.SelectedItem=invention;
                Assert.NotSame(first,results.ItemsSource);
                tabs.SelectedIndex=0;
            }
            finally{shell.Close();}
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task TableMenuBuildsOnceAndRestoresTheOriginalWidth()=>RunOnSta(()=>
    {
        var grid = new DataGrid { IsReadOnly=true };
        var column = new DataGridTextColumn { Header="名称", Width=140 };
        grid.Columns.Add(column);
        var menu=App.TableMenu(grid);
        Assert.Empty(menu.Items);
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Assert.Equal(4,menu.Items.Count);
        Assert.Same(grid,Assert.IsType<MenuItem>(menu.Items[0]).CommandTarget);
        Assert.IsType<MenuItem>(menu.Items[2]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.True(column.Width.IsAuto);
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Assert.Equal(4,menu.Items.Count);
        Assert.IsType<MenuItem>(menu.Items[3]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(new DataGridLength(140),column.Width);
        return Task.CompletedTask;
    });

    [Fact]
    public Task TableWidthRestoreTracksTheColumnNotItsCaption()=>RunOnSta(()=>
    {
        var grid=new DataGrid {IsReadOnly=true};
        var first=new DataGridTextColumn{Header="数量",Width=84};
        var second=new DataGridTextColumn{Header="数量",Width=140};
        var icon=new DataGridTemplateColumn{Width=32};
        var hidden=new DataGridTextColumn{Header="内部",Width=60,Visibility=Visibility.Collapsed};
        foreach(var c in new DataGridColumn[]{first,second,icon,hidden})grid.Columns.Add(c);
        var menu=App.TableMenu(grid);
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        void Click(int index)=>Assert.IsType<MenuItem>(menu.Items[index]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Click(2);
        Assert.True(first.Width.IsAuto && second.Width.IsAuto && icon.Width.IsAuto);
        Assert.Equal(new DataGridLength(60),hidden.Width);
        first.Header="总数";
        second.DisplayIndex=0;
        Click(2);
        Click(3);
        Assert.Equal(new DataGridLength(84),first.Width);
        Assert.Equal(new DataGridLength(140),second.Width);
        Assert.Equal(new DataGridLength(32),icon.Width);
        first.Width=new DataGridLength(2,DataGridLengthUnitType.Star);
        Click(2);
        Click(3);
        Assert.Equal(new DataGridLength(2,DataGridLengthUnitType.Star),first.Width);
        return Task.CompletedTask;
    });

    [Fact]
    public Task HoldingsClearsRowsWhenScopeOrCacheIsUnavailable()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        s.Characters.ReplaceBlueprints(7,"character",[new(7,"character",102,691,101,"Cargo",-2,20,10,3)]);
        var page=new HoldingsView(s,new Host());
        var grid=Field<DataGrid>(page,"_grid");
        var box=Field<ComboBox>(page,"_ownerFilterCombo");
        async Task Reload()
        {
            page.RefreshData();
            await WaitUntil(()=>!Field<bool>(page,"_isLoading"),"读取蓝图");
        }
        await Reload();
        Assert.Single(grid.Items.Cast<object>());
        box.SelectedIndex=-1;
        Assert.Empty(grid.Items);
        box.SelectedIndex=0;
        Assert.Single(grid.Items.Cast<object>());
        grid.SelectedIndex=0;
        using var db=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False");
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="ALTER TABLE blueprints RENAME TO unavailable_blueprints";
        cmd.ExecuteNonQuery();
        try
        {
            await Reload();
            Assert.Empty(grid.Items);
            Assert.Null(grid.SelectedItem);
            Assert.Contains("失败",Field<TextBlock>(page,"_statusText").Text);
            Assert.DoesNotContain("SQLite",Field<TextBlock>(page,"_statusText").Text);
        }
        finally
        {
            cmd.CommandText="ALTER TABLE unavailable_blueprints RENAME TO blueprints";
            cmd.ExecuteNonQuery();
        }
        await Reload();
        Assert.Single(grid.Items.Cast<object>());
    }));

    [Fact]
    public Task LibraryRestoresRowsAfterEmptyFiltersAndClearsStaleLocations()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        var library = new BlueprintLibraryView(s,new Host());
        var grid = Field<DataGrid>(library,"_libraryGrid");
        var filter = Field<TextBox>(library,"_libraryFilterBox");
        library.RefreshData();
        Assert.Equal(Visibility.Collapsed,grid.Visibility);
        s.Characters.ReplaceBlueprints(42,"character",[new(42,"character",1,691,60003760,"Hangar",-2,20,10,3)]);
        s.IndustryStore.UpsertMyBlueprint(new(691,"测试蓝图",10,20,true,3,"",1));
        library.RefreshData();
        Assert.Equal(Visibility.Visible,grid.Visibility);
        Assert.Contains("60003760",Assert.IsType<BlueprintLibraryView.LibraryRowVm>(grid.Items[0]).Place);
        filter.Text = "no-match";
        Assert.Equal(Visibility.Collapsed,grid.Visibility);
        filter.Clear();
        Assert.Equal(Visibility.Visible,grid.Visibility);
        s.Characters.ReplaceBlueprints(42,"character",[]);
        library.RefreshData();
        Assert.Equal("无对应实物缓存",Assert.IsType<BlueprintLibraryView.LibraryRowVm>(grid.Items[0]).Place);
        s.IndustryStore.DeleteMyBlueprint(691);
        library.RefreshData();
        Assert.Equal(Visibility.Collapsed,grid.Visibility);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task ReadOnlyRowsRecycleAcrossScrollingAndInventionKeepsAllResults()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var page=new ItemsView(s,new Host());
        var grid=Field<DataGrid>(page,"_grid");
        grid.ItemsSource=Enumerable.Range(1,300).Select(i=>new ItemsView.ItemVm(i,"物品"+i,"Item"+i,"组","类",1,1,1,null,null)).ToList();
        var window=new Window{Content=page,Width=1100,Height=720,ShowInTaskbar=false,ShowActivated=false,Opacity=0};
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            grid.Items.SortDescriptions.Add(new(nameof(ItemsView.ItemVm.TypeId),System.ComponentModel.ListSortDirection.Descending));
            foreach(int index in Enumerable.Range(0,24).Concat([299,298,150,15,0]))
            {
                grid.SelectedIndex=index;
                grid.ScrollIntoView(grid.SelectedItem,grid.Columns[1]);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var row=Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(index));
                Assert.True(row.IsSelected);
                Assert.Equal(32d,row.ActualHeight,0);
                Assert.Equal("物品"+(300-index),Assert.IsType<TextBlock>(grid.Columns[1].GetCellContent(row)).Text);
                Assert.Equal((300-index).ToString(),Field<TextBlock>(page,"_valTypeId").Text);
            }
            var research=new ResearchView(s,new Host());
            window.Content=research;
            window.UpdateLayout();
            var tabs=Assert.Single(((Grid)research.Content).Children.OfType<TabControl>());
            tabs.SelectedIndex=1;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var results=Field<DataGrid>(research,"_inventionGrid");
            Assert.Equal(9,results.Items.Count);
            Assert.Equal(13,results.Columns.Count);
            results.ScrollIntoView(results.Items[8],results.Columns[12]);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.NotNull(results.Columns[12].GetCellContent(results.Items[8]));
        }
        finally{window.Close();}
    }));

    [Fact]
    public Task SixConditionalRoutesBuildAndLayoutOfflineWithFixtureVisibility()=>RunOnSta(()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            s.Config.OfflineImages=true;
            var shell=new MainWindow(s){SuppressStartupAutomation=true};
            try
            {
                void Show(bool enabled)=>typeof(MainWindow).GetMethod("ShowIntel",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(shell,[enabled]);
                string[] routes=["工业系数","主权","萨沙入侵","势力战争","叛乱","战场复盘"];
                var entries=shell.NavTree.Items.OfType<TreeViewItem>().SelectMany(top=>top.Items.OfType<TreeViewItem>())
                    .Where(x=>x.Tag is string tag && routes.Contains(tag)).ToList();
                Assert.Equal(routes.Length,entries.Count);
                Show(false);
                var previous=shell.PageHost.Content;
                foreach(var entry in entries)
                {
                    Assert.Equal(Visibility.Collapsed,entry.Visibility);
                    shell.NavigateToImmediate((string)entry.Tag);
                    Assert.Same(previous,shell.PageHost.Content);
                }
                Show(true);
                Assert.All(entries,e=>Assert.Equal(Visibility.Visible,e.Visibility));
                var seen=new HashSet<object>();
                foreach(var route in routes)
                {
                    Assert.True(MainWindow.Restricted(route));
                    shell.NavigateToImmediate(route);
                    var view=Assert.IsAssignableFrom<UserControl>(shell.PageHost.Content);
                    Assert.True(seen.Add(view));
                    Assert.Equal(route switch{"工业系数" or "主权"=>typeof(UniverseView),"战场复盘"=>typeof(BattleView),_=>typeof(CombatView)},view.GetType());
                    foreach(double scale in new[]{1.0,1.25,1.5})
                    {
                        view.LayoutTransform=new System.Windows.Media.ScaleTransform(scale,scale);
                        view.Measure(new Size(1280,800));
                        view.Arrange(new Rect(0,0,1280,800));
                        Assert.True(view.IsArrangeValid);
                        Assert.True(view.ActualWidth>0 && view.ActualHeight>0);
                    }
                }
                var battle=Assert.IsType<BattleView>(shell.PageHost.Content);
                var sides=new BattleSides(1,Guid.NewGuid(),new(),[],[],["a","b","c","d","e","f"]);
                var report=new BattleReportWindow(shell,new BattleReports([],sides),sides,new(),new(),new(),"样本",new(),new(),new())
                    {Opacity=0,ShowActivated=false,ShowInTaskbar=false};
                typeof(BattleView).GetField("reportWindow",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(battle,report);
                try
                {
                    report.Show();
                    Show(false);
                    Assert.False(report.IsVisible);
                }
                finally{if(report.IsVisible)report.Close();}
                Assert.All(entries,e=>Assert.Equal(Visibility.Collapsed,e.Visibility));
                Assert.False(shell.IntelVisible);
            }
            finally{shell.Close();}
        }
        finally{dir.Delete(true);}
        return Task.CompletedTask;
    });

    [Fact]
    public Task LpStoreSwitchesRatedCorporationsAndFiltersByFaction()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            s.Config.OfflineImages=true;
            s.ExtendedStore.ReplaceSdeExtendedData([],[new(1,"势力甲","A",null,null),new(2,"势力乙","B",null,null)],
                [new(101,"军团甲","Alpha",1,"A","[]",true,false),new(102,"军团乙","Beta",2,"B","[]",true,false)]);
            s.ExtendedStore.ReplaceLpOffers(101,[new(101,1,34,1,10,1,0,"[]")]);
            s.ExtendedStore.ReplaceLpOffers(102,[new(102,2,35,1,10,2,0,"[]")]);
            s.Db.ReplaceHubOrders(10000002,1,[new(10000002,1,34,true,1000,100,1),new(10000002,2,35,true,2000,100,1)]);
            var view=new LpStoreView(s,new Host()){FetchHistoryAsync=(_,_,_)=>Task.CompletedTask};
            view.RefreshData();
            var window=new Window{Content=view,Width=1000,Height=640,ShowActivated=false,ShowInTaskbar=false,Opacity=0};
            try
            {
                window.Show();
                var factions=Field<ComboBox>(view,"_factionCombo");
                var corps=Field<ComboBox>(view,"_corpGrid");
                var list=Field<DataGrid>(view,"_offerGrid");
                var title=Field<TextBlock>(view,"_currentCorpText");
                var query=Field<TextBox>(view,"_offerSearchBox");
                var search=Field<TextBox>(view,"_corpSearchBox");
                object Named(string name)=>corps.Items.Cast<object>().Single(x=>x.GetType().GetProperty("Name")!.GetValue(x)!.Equals(name));
                int TypeId()=>list.Items.Count==0?0:(int)list.Items[0].GetType().GetProperty("TypeId")!.GetValue(list.Items[0])!;
                await WaitUntil(()=>TypeId()==35,"加载上次商店");
                Assert.True(factions.IsVisible && factions.TranslatePoint(new(),view).X<corps.TranslatePoint(new(),view).X);
                query.Text="不存在的物品";
                Assert.Empty(list.Items);
                corps.SelectedItem=Named("军团甲");
                await WaitUntil(()=>TypeId()==34,"已更新收益的军团切换");
                Assert.Empty(query.Text);
                corps.SelectedItem=Named("军团乙");
                await WaitUntil(()=>TypeId()==35,"回到军团乙");
                search.Text="  bEtA ";
                Assert.Same(Named("军团乙"),corps.SelectedItem);
                search.Text="102";
                Assert.Single(corps.Items.Cast<object>());
                search.Text="B";
                Assert.Single(corps.Items.Cast<object>());
                factions.SelectedItem=factions.Items.Cast<object>().Single(x=>x.ToString()=="势力甲");
                Assert.Empty(search.Text);
                Assert.Single(corps.Items.Cast<object>());
                Assert.Null(corps.SelectedItem);
                Assert.Empty(list.Items);
                corps.SelectedItem=Named("军团甲");
                await WaitUntil(()=>TypeId()==34,"按所属势力选择");
                Assert.Equal("军团甲",title.Text);
                factions.SelectedIndex=0;
                Assert.Equal(2,corps.Items.Count);
                Assert.Same(Named("军团甲"),corps.SelectedItem);
            }
            finally{window.Close();}
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task LpHistorySkipsNonMarketOutputsAndIsolatesEsi400()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            s.Config.OfflineImages=true;
            s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","Blueprint"),new(2,6,"物品","Item")],
                [new(91175,1,"坚毅者级蓝图","BP",1,1,true,null),new(91174,2,"坚毅者级","Ship",1,1,true,2350),
                 new(101,2,"未上架","Unlisted",1,1,true,null),new(102,2,"未发布","Hidden",1,1,false,1),
                 new(103,2,"市场拒绝","Rejected",1,1,true,1),new(104,2,"参数错误","Other",1,1,true,1)],[],[]);
            s.IndustryStore.ReplaceSdeIndustryData([new(91175,"manufacturing",10,1)],[],[new(91175,"manufacturing",91174,1,null)],[],[]);
            s.ExtendedStore.ReplaceSdeExtendedData([],[],[new(100,"Nexus FreeNet","Nexus FreeNet",null,"A","[]",true,false)]);
            s.ExtendedStore.ReplaceLpOffers(100,new[]{101,102,103,104,91175,103,105,106,107}.Select((id,i)=>new LpOfferRow(100,i+1,id,1,0,0,0,"[]")).ToList());
            const int region=10000002;
            var day=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
            s.Db.UpsertMarketHistory(region,104,[new(region,104,day,1,1,1,1,12)]);
            var calls=new System.Collections.Concurrent.ConcurrentQueue<int>();
            var view=new LpStoreView(s,new Host()){FetchHistoryAsync=(rid,id,ct)=>{
                calls.Enqueue(id);
                if(id==103)throw new EveDealer.Core.Networking.EsiHttpException(System.Net.HttpStatusCode.BadRequest,"HTTP 400",
                    """{"error":"Type not tradable on market!"}""");
                if(id==106)throw new EsiHttpException(System.Net.HttpStatusCode.ServiceUnavailable,"HTTP 503");
                if(id==107)throw new TimeoutException();
                if(id==105)throw new TaskCanceledException("HTTP timeout");
                if(id==104)throw new EveDealer.Core.Networking.EsiHttpException(System.Net.HttpStatusCode.BadRequest,"HTTP 400",
                    """{"error":"Invalid parameter"}""");
                var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                s.Db.UpsertMarketHistory(rid,id,[new(rid,id,day,1,1,1,1,77)],now,now+600);
                return Task.CompletedTask;
            }};
            view.RefreshData();
            var list=Field<DataGrid>(view,"_offerGrid");
            var state=Field<TextBlock>(view,"HistoryStatus");
            var window=new Window{Content=view,Width=1000,Height=640,ShowActivated=false,ShowInTaskbar=false,Opacity=0};
            string[] Daily(int id)=>list.Items.Cast<object>().Where(x=>(int)x.GetType().GetProperty("TypeId")!.GetValue(x)! == id)
                .Select(x=>(string)x.GetType().GetProperty("DailyText")!.GetValue(x)!).ToArray();
            try
            {
                window.Show();
                await WaitUntil(()=>state.Text.Contains("未更新"),"成交完成且保留失败项");
                Assert.Equal(new[]{103,104,105,106,107,91174},calls.Order().ToArray());
                Assert.Equal(new[]{"77"},Daily(91175));
                Assert.Equal(new[]{"不可交易"},Daily(101));
                Assert.Equal(new[]{"不可交易"},Daily(102));
                Assert.Equal(new[]{"不可交易","不可交易"},Daily(103));
                Assert.Equal(new[]{"12"},Daily(104));
                Field<TextBox>(view,"_offerSearchBox").Text="市场拒绝";
                await WaitUntil(()=>state.Text.Contains("跳过"),"仅有不可交易商品");
                Assert.Equal(6,calls.Count);
                Field<TextBox>(view,"_offerSearchBox").Clear();
                await WaitUntil(()=>calls.Count>=10 && state.Text.Contains("未更新"),"普通错误允许重试");
                Assert.Equal(new[]{103,104,104,105,105,106,106,107,107,91174},calls.Order().ToArray());
            }
            finally{window.Close();}
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task LpHistoryReconcilesCompletedItemsAfterFilteringMidBatch()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            s.Config.OfflineImages=true;
            s.ExtendedStore.ReplaceSdeExtendedData([],[],[new(101,"商店","Alpha",null,"A","[]",true,false)]);
            s.Db.ReplaceSdeData("test",[new(1,6,"物品","Item")],
                new[]{34,35,36}.Select(id=>new SdeTypeRecord(id,1,$"物品 {id}","",1,1,true,1)).ToList(),[],[]);
            s.ExtendedStore.ReplaceLpOffers(101,[new(101,1,34,1,10,0,0,"[]"),new(101,2,35,1,10,0,0,"[]")]);
            const int region=10000002;
            s.Db.ReplaceHubOrders(region,1,[new(region,1,34,true,2000,100,1),new(region,2,35,true,1000,100,1)]);
            var day=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
            s.Db.UpsertMarketHistory(region,34,[new(region,34,day,1,1,1,1,77)]);
            int calls=0;
            var saved=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var view=new LpStoreView(s,new Host()){FetchHistoryAsync=async (rid,id,ct)=>{
                if(id==35){await Task.Delay(Timeout.Infinite,ct);return;}
                Interlocked.Increment(ref calls);
                var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                s.Db.UpsertMarketHistory(rid,id,[new(rid,id,day,1,1,1,1,0)],now,now+600);
                saved.TrySetResult();
            }};
            view.RefreshData();
            var list=Field<DataGrid>(view,"_offerGrid");
            var best=Field<TextBlock>(view,"BestItem");
            var state=Field<TextBlock>(view,"HistoryStatus");
            var window=new Window{Content=view,Width=1000,Height=640,ShowActivated=false,ShowInTaskbar=false,Opacity=0};
            try
            {
                window.Show();
                await saved.Task.WaitAsync(TimeSpan.FromSeconds(6));
                Assert.Contains("34",best.Text);
                Field<TextBox>(view,"_offerSearchBox").Text="34";
                await WaitUntil(()=>state.Text=="成交已缓存","筛选保留已同步商品");
                var row=Assert.Single(list.Items.Cast<object>());
                Assert.Equal("0",row.GetType().GetProperty("DailyText")!.GetValue(row));
                Assert.Contains("35",best.Text);
                Assert.Equal(1,calls);
            }
            finally{window.Close();}
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task LpHistoryFollowsVisiblePageAndCancelsStaleReads()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            s.Config.OfflineImages=true;
            s.ExtendedStore.ReplaceSdeExtendedData([],[],[new(101,"商店","Alpha",null,"A","[]",true,false)]);
            var items=Enumerable.Range(1,50).Select(id=>new LpOfferRow(101,id,id==1?34:35,1,10,id,0,"[]")).ToList();
            items.Add(new(101,51,36,1,10,51,0,"[]"));
            s.ExtendedStore.ReplaceLpOffers(101,items);
            const int region=10000002;
            s.Db.ReplaceHubOrders(region,1,[new(region,1,34,true,1001,100,1),new(region,2,35,true,1001,100,1),new(region,3,36,true,1001,100,1)]);
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            void Save(int id,long expiry)=>s.Db.UpsertMarketHistory(region,id,
                [new(region,id,DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd"),1,1,1,1,77)],now-90,expiry);
            Save(34,now+600);
            Save(35,now-1);
            var requests=new System.Collections.Concurrent.ConcurrentQueue<int>();
            var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var view=new LpStoreView(s,new Host()){FetchHistoryAsync=async (rid,id,ct)=>{
                requests.Enqueue(id);
                if(id==35 && started.TrySetResult())
                {
                    try{await Task.Delay(Timeout.Infinite,ct);}
                    finally{if(ct.IsCancellationRequested)cancelled.TrySetResult();}
                }
                Save(id,now+600);
            }};
            view.RefreshData();
            var list=Field<DataGrid>(view,"_offerGrid");
            var state=Field<TextBlock>(view,"HistoryStatus");
            var window=new Window{Content=view,Width=1000,Height=640,ShowActivated=false,ShowInTaskbar=false,Opacity=0};
            try
            {
                window.Show();
                await started.Task.WaitAsync(TimeSpan.FromSeconds(6));
                Assert.Equal(new[]{35},requests.ToArray());
                Field<Button>(view,"Next").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await WaitUntil(()=>state.Text=="成交已更新","翻页自动更新");
                Assert.Equal(new[]{35,36},requests.ToArray());
                var item=Assert.Single(list.Items.Cast<object>());
                Assert.Equal("77",item.GetType().GetProperty("DailyText")!.GetValue(item));
                Field<Button>(view,"Prev").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntil(()=>state.Text=="成交已更新","返回后补过期项");
                Field<TextBox>(view,"_offerSearchBox").Text="35";
                await WaitUntil(()=>state.Text=="成交已缓存","筛选后复用有效缓存");
                Assert.Equal(new[]{35,36,35},requests.ToArray());
            }
            finally{window.Close();}
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task LpStoreUsesFullListBeforePagingAndSkipsIncompleteOrThinQuotes()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            // 旧版自定义税率仍应优先于新角色默认值。
            File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),"""{"SalesTaxPercent":1.5,"BrokerFeePercent":1}""");
            s.ExtendedStore.ReplaceSdeExtendedData([],[],[new(123,"商店","Store",null,"A","[]",true,false)]);
            s.Db.ReplaceSdeData("test",[new(1,6,"物品","Item")],
                new[]{34,35,36}.Select(id=>new SdeTypeRecord(id,1,$"物品 {id}","",1,1,true,1)).ToList(),[],[]);
            var offers=Enumerable.Range(1,51).Select(id=>new LpOfferRow(123,id,34,1,10,id,0,"[]")).ToList();
            offers.Add(new(123,52,35,5,1,0,0,"[]"));
            offers.Add(new(123,53,36,1,1,0,0,"[]"));
            s.ExtendedStore.ReplaceLpOffers(123,offers);
            const int region=10000002;
            s.Db.ReplaceHubOrders(region,1,[new(region,1,34,true,1001,100,1),new(region,2,35,true,3000,10,1),
                new(region,3,34,false,2000,100,1)]);
            var day=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
            foreach(int id in new[]{34,35})s.Db.UpsertMarketHistory(region,id,[new(region,id,day,1,1,1,1,id==34?11:0)]);
            var view=new LpStoreView(s,new Host()){FetchHistoryAsync=(_,_,_)=>Task.CompletedTask};
            view.RefreshData();
            var list=Field<DataGrid>(view,"_offerGrid");
            Field<ComboBox>(view,"_corpGrid").SelectedIndex=0;
            var best=Field<TextBlock>(view,"BestValue");
            for(int i=0;i<100 && list.Items.Count==0;i++)await Task.Delay(20);
            Assert.Equal("98",best.Text);
            Assert.Equal(50,list.Items.Count);
            string Read(int index,string property)=>list.Items[index].GetType().GetProperty(property)!.GetValue(list.Items[index])!.ToString()!;
            Assert.Contains("少",Read(0,"Warning"));
            Assert.Equal("11",Read(1,"DailyText"));
            Field<Button>(view,"Next").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(3,list.Items.Count);
            Assert.Equal("缺价",Read(2,"Warning"));
            Assert.Equal("—",Read(2,"RatioText"));
            Assert.Equal("—",Read(2,"DailyText"));
            Field<TextBox>(view,"_offerSearchBox").Text="35";
            Assert.Single(list.Items.Cast<object>());
            Assert.Equal("35",Read(0,"TypeId"));
            var sell=Field<RadioButton>(view,"SellToSell");
            sell.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntil(()=>list.Items.Count==1 && best.Text!="98","切换卖单后重算完成");
            Assert.Equal("195",best.Text);
            s.Config.OfflineImages=true;
            var window=new Window{Width=1060,Height=720,Content=view,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
            try
            {
                window.Show();
                window.UpdateLayout();
                var line=Assert.IsType<DataGridRow>(list.ItemContainerGenerator.ContainerFromIndex(0));
                line.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,System.Windows.Input.MouseButton.Left)
                    {RoutedEvent=System.Windows.Input.Mouse.MouseUpEvent});
                Assert.True(Field<Grid>(view,"Drawer").IsVisible);
                Assert.Equal(2,Field<ItemsControl>(view,"DetailLines").Items.Count);
                Field<Button>(view,"Dismiss").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(Field<Grid>(view,"Drawer").IsVisible);
            }
            finally{window.Close();}
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public void RouteFieldsCheckTheRegionAndStillAcceptBareNamesAndIds()
    {
        var map=new MaoshaPort.Starmap.StarmapIndex(new()
        {
            Regions=[new(){Id=1,Name=new(){Zh="静寂谷"}},new(){Id=2,Name=new(){Zh="另一星域"}}],
            Systems=[
                new(){Id=30000240,Name=new(){En="4-HWWF"},RegionId=1},
                new(){Id=30000247,Name=new(){En="9OO-LH"},RegionId=1},
                new(){Id=3,Name=new(){Zh="同名",En="Alpha"},RegionId=1},
                new(){Id=4,Name=new(){Zh="同名",En="Beta"},RegionId=2}]
        });
        Assert.Equal(30000240,PortalView.MatchSystem(map,"4-hwwf · 静寂谷")?.Id);
        Assert.Equal(30000247,PortalView.MatchSystem(map,"9OO-LH·静寂谷")?.Id);
        Assert.Equal(30000247,PortalView.MatchSystem(map,"30000247")?.Id);
        Assert.Equal(3,PortalView.MatchSystem(map,"alpha")?.Id);
        Assert.Equal(4,PortalView.MatchSystem(map,"同名 · 另一星域")?.Id);
        Assert.Null(PortalView.MatchSystem(map,"同名"));
        Assert.Null(PortalView.MatchSystem(map,"4-HWWF · 另一星域"));
        Assert.Null(PortalView.MatchSystem(map,"30000247 · 另一星域"));
        Assert.Null(PortalView.MatchSystem(map,"9OO-LH · "));
    }

    [Fact]
    public void CorporationProjectRowKeepsUnknownRewardSeparateFromZero()
    {
        var now=DateTimeOffset.UtcNow;
        var item=new EveDealer.Core.Services.CorporationProjects.Item(Guid.NewGuid(),"示例","Active",new(0,1),
            new(3130,0),new("Soldier of Fortune",now.AddDays(180).AddHours(10),null));
        var row=EveDealer.Desktop.Views.CorpProjectsView.Format(item,now);
        Assert.Equal(("雇佣兵","0 / 1","0","180 天 10 时","进行中"),(row.Career,row.Quantity,row.Remaining,row.Expiry,row.State));
        var unknown=EveDealer.Desktop.Views.CorpProjectsView.Format(item with {reward=null,details=null},now);
        Assert.Equal(("—","—","—"),(unknown.Remaining,unknown.Initial,unknown.Expiry));
    }

    [Fact]
    public void LegacyDarkConfigRetainsOtherPreferencesAndSavesOnlyLight()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            string file=Path.Combine(dir.FullName,"config.json");
            File.WriteAllText(file,"""{"DarkTheme":true,"CompactRows":true}""");
            var config = AppConfig.Load(file);
            Assert.True(config.CompactRows);
            config.Save(file);
            Assert.DoesNotContain("DarkTheme",File.ReadAllText(file));
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public Task StartupDoesNotBlockLoginAndKeepsItsOwnProgressAndCancellation() => RunOnSta(async () =>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            var window=new MainWindow(services){SuppressStartupAutomation=true};
            using var guard=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            IProgress<(string,double)>? background=null;
            var startup=window.RunWorkAsync("启动",(p,ct)=>{
                background=p;
                p.Report(("吉他 213/426",50));
                return resume.Task.WaitAsync(ct);
            },false,startup:true);
            try
            {
                await Dispatcher.Yield(DispatcherPriority.DataBind);
                Assert.Equal("吉他 213/426",window.TaskLabel.Text);
                bool entered=false;
                string? during=null;
                await window.RunWorkAsync("登录",async (_,ct)=>{
                    entered=!ct.IsCancellationRequested;
                    background!.Report(("吉他 214/426",51));
                    await Dispatcher.Yield(DispatcherPriority.DataBind);
                    during=window.TaskLabel.Text;
                    throw new OperationCanceledException();
                },false,login:true).WaitAsync(guard.Token);
                Assert.True(entered);
                Assert.Equal("登录",during);
                Assert.False(startup.IsCompleted);
                Assert.Equal("吉他 214/426",window.TaskLabel.Text);
                Assert.True(window.CancelTaskButton.IsEnabled);

                CancellationToken foreground=default;
                await ((IHostNavigator)window).RunReadAsync("读取军团",async (_,ct)=>{
                    foreground=ct;
                    background!.Report(("吉他 397/426",93));
                    await Dispatcher.Yield(DispatcherPriority.DataBind);
                    during=window.TaskLabel.Text;
                    window.CancelTaskButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }).WaitAsync(guard.Token);
                Assert.True(foreground.IsCancellationRequested);
                Assert.False(startup.IsCompleted);
                Assert.Equal("读取军团",during);
                Assert.Equal("吉他 397/426",window.TaskLabel.Text);
                Assert.Equal(93d,window.GlobalProgress.Value);
            }
            finally
            {
                resume.TrySetResult();
                await startup.WaitAsync(guard.Token);
                window.Close();
            }
            Assert.False(window.CancelTaskButton.IsEnabled);
        }
        finally {dir.Delete(true);}
    });

    [Fact]
    public Task IndependentReadsBypassBusyKeysAndCanBeCancelledIndividually() => RunOnSta(async () =>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            var window=new MainWindow(services){SuppressStartupAutomation=true};
            var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started=new Dictionary<string,CancellationToken>();
            Task Read(string title,string key)=>window.RunReadAsync(title,(p,ct)=>{
                started.Add(title,ct);
                p.Report((title+" 40%",40));
                return release.Task.WaitAsync(ct);
            },resourceKey:key);
            var first=Read("库存","corp:1");
            var same=Read("总监","corp:1");
            var other=Read("合同","contracts");
            var third=Read("月矿","corp:2");
            var waiting=Read("物价","prices");
            try
            {
                await Dispatcher.Yield(DispatcherPriority.DataBind);
                Assert.Equal(3,started.Count);
                Assert.False(started.ContainsKey("总监"));
                Assert.False(started.ContainsKey("物价"));
                Assert.Equal("排队中 · 物价",window.TaskLabel.Text);
                Assert.Equal(Visibility.Visible,window.TaskSelector.Visibility);

                // The toolbar must join the same queue. Cancel before its real network work starts.
                window.RefreshDataButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(window.RefreshDataButton.IsEnabled);
                Assert.Equal("排队中 · 刷新数据",window.TaskLabel.Text);
                window.CancelTaskButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntil(()=>window.RefreshDataButton.IsEnabled,"toolbar cancellation");

                window.TaskSelector.SelectedIndex=0;
                Assert.Equal("库存 40%",window.TaskLabel.Text);
                window.CancelTaskButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await first.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitUntil(()=>started.ContainsKey("总监"),"resource handoff");
                Assert.True(started["库存"].IsCancellationRequested);
                Assert.False(started["合同"].IsCancellationRequested);
                Assert.False(started.ContainsKey("物价"));

                CancellationToken attempt=default;
                var login=window.RunWorkAsync("登录",(_,ct)=>{attempt=ct;return release.Task.WaitAsync(ct);},false,login:true);
                bool duplicate=false;
                await window.RunWorkAsync("重复登录",(_,_)=>{duplicate=true;return Task.CompletedTask;},false,login:true);
                Assert.False(duplicate);
                Assert.False(window.LoginButton.IsEnabled);
                var secondary = new Button();
                window.BindLoginButton(secondary);
                window.SetLoginStage(attempt, MaoshaPort.Auth.EveLoginStage.Waiting);
                Assert.Equal("取消登录", secondary.Content);
                Assert.True(secondary.IsEnabled);
                window.TaskSelector.SelectedIndex=0;
                window.LoginButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await login.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(window.LoginButton.IsEnabled);
                Assert.Equal("登录 EVE", secondary.Content);
                Assert.False(started["合同"].IsCancellationRequested);
                await window.RunWorkAsync("重试",(_,ct)=>{
                    window.SetLoginStage(ct, MaoshaPort.Auth.EveLoginStage.Waiting);
                    window.SetLoginStage(ct, MaoshaPort.Auth.EveLoginStage.Exchange);
                    window.SetLoginStage(attempt, MaoshaPort.Auth.EveLoginStage.Waiting);
                    Assert.False(secondary.IsEnabled);
                    return Task.CompletedTask;
                },false,login:true);
                Assert.Equal("排队中 · 物价",window.TaskLabel.Text);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var dashboard=Assert.IsType<DashboardView>(window.PageHost.Content);
                Assert.Equal(0,dashboard.OwnerLoadCount);
                Assert.Equal(0,dashboard.MarketScanCount);
                Assert.False(dashboard.HasRendered);
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(first,same,other,third,waiting).WaitAsync(TimeSpan.FromSeconds(5));
                window.Close();
            }
            Assert.True(started.ContainsKey("物价"));
            Assert.Empty(window.TaskSelector.Items);
            Assert.False(window.CancelTaskButton.IsEnabled);
        }
        finally {dir.Delete(true);}
    });

    [Fact]
    public Task ReplayCameraDrawsTheMapSeparatelyFromTheTimeline() => RunOnSta(() =>
    {
        var time=DateTimeOffset.UtcNow;
        var plot=new BattlePlot
        {
            Sides=new(1,Guid.NewGuid(),[],[],[],[]),Scope=new([1],time.AddHours(-48),time),
            FocusId=1,CursorUtc=time,Pick=(_,_)=>{},Description=_=>"",Seek=_=>{}
        };
        Assert.True(plot.ShowPlane);
        plot.Stars[1]=new(){Id=1};
        plot.Groups[603]=25;
        plot.Landmarks[1]=[new(123,"planet","吉他 IV",new(48000,2,3))];
        var loss=new EveDealer.Core.Services.Loss(1,"",time.AddSeconds(-1),1,10,new(1,1,1,603,1),new(1,2,3),[]);
        plot.Set(Enumerable.Range(1,100).Select(i=>loss with{Id=i}).ToArray());
        plot.Measure(new Size(800,600));plot.Arrange(new Rect(0,0,800,600));
        var map=Assert.IsType<System.Windows.Media.DrawingVisual>(System.Windows.Media.VisualTreeHelper.GetChild(plot,0));
        Assert.False(map.ContentBounds.IsEmpty);
        Assert.Equal(100,Field<System.Collections.ICollection>(plot,"hits").Count);
        Assert.Single(Field<List<Rect>>(plot,"labels"));
        var chart=Field<object>(plot,"chartDrawing");
        plot.Reset();
        plot.Arrange(new Rect(0,0,800,600));
        Assert.Same(chart,Field<object>(plot,"chartDrawing"));
        Assert.True(map.ContentBounds.Bottom<=543);

        // A prefetched point must never be visible or clickable before its own timestamp.
        plot.Set(Enumerable.Range(1,400).Select(i=>loss with{Id=i,Time=time.AddSeconds(i-401)}).ToArray());
        foreach(var count in new[]{1,2,25,0,17,400,3})
        {
            plot.CursorUtc=time.AddSeconds(count-401);
            plot.InvalidateVisual();
            plot.Arrange(new Rect(0,0,800,600));
            var visible=Field<List<(Point Point,int Id,EveDealer.Core.Services.Loss? Kill)>>(plot,"hits");
            Assert.Equal(count,visible.Count);
            Assert.All(visible,h=>Assert.True(h.Kill!.Time<=plot.CursorUtc));
            if(count>0) Assert.Same(visible[^1].Kill,plot.Find(visible[^1].Point).Kill);
            else Assert.Null(plot.Find(new Point(400,271)).Kill);
        }
        plot.CursorUtc=time;

        // A single distant loss must not shrink the main battlefield to one pixel.
        var losses=Enumerable.Range(1,454).Select(i=>loss with{Id=i,Position=new(
            8e11+(i==454?1e12:i==453?40000:0),2,3)}).ToArray();
        plot.Set(losses);
        plot.Arrange(new Rect(0,0,800,600));
        Assert.Equal(0,plot.Cluster);
        Assert.Equal(454,plot.Systems[1].Items.Length);
        var hits=Field<List<(Point Point,int Id,EveDealer.Core.Services.Loss? Kill)>>(plot,"hits");
        Assert.Equal(453,hits.Count);
        Assert.Equal(2,hits.Select(h=>h.Point).Distinct().Count());
        Assert.True((hits[0].Point-hits[^1].Point).Length>100);
        plot.ShowCluster(1);
        plot.Arrange(new Rect(0,0,800,600));
        Assert.Equal(454,Assert.Single(hits).Kill!.Id);
        plot.ShowCluster(-1);
        plot.Arrange(new Rect(0,0,800,600));
        Assert.Equal(454,hits.Count);
        Assert.Equal(time,plot.CursorUtc);
        foreach(var hit in hits.TakeLast(2))
        foreach(var dx in new[]{-16,-15,-1,0,13,15,16})
        {
            var at=hit.Point+new Vector(dx,0);
            var expected=hits.Where(h=>(h.Point-at).LengthSquared<=225)
                .OrderByDescending(h=>(h.Point-at).LengthSquared).LastOrDefault();
            Assert.Equal(expected,plot.Find(at));
        }
        plot.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Assert.Empty(hits);
        Assert.Empty(Field<int[]>(plot,"previousHit"));
        Assert.True(map.ContentBounds.IsEmpty);
        plot.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        plot.Arrange(new Rect(0,0,800,600));
        Assert.Equal(454,hits.Count);

        plot.Landmarks[1]=[
            new(11,"stargate","星门 → O-VWPB",new(1,2,3)),new(12,"stargate","星门 → 4VY-Y1",new(1,2,3)),
            new(13,"station","吉他 4 号行星 - 卫星 4 - 加达里海军组装车间",new(1,2,3)),
            new(14,"station","吉他 4 号行星 - 卫星 6 - 三岛集团精炼厂",new(1,2,3))];
        plot.Set([loss]);
        plot.Arrange(new Rect(0,0,800,600));
        var names=Field<List<Rect>>(plot,"labels");
        Assert.Equal(4,names.Count);
        foreach(var name in names)Assert.Single(names,other=>name.IntersectsWith(other));
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            var view=new BattleView(services);
            var toggle=Field<CheckBox>(view,"plane");
            Assert.True(toggle.IsChecked);
            typeof(BattleView).GetField("plot",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(view,plot);
            foreach(bool enabled in new[]{false,true})
            {
                toggle.IsChecked=enabled;
                toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.Equal(enabled,plot.ShowPlane);
                plot.Arrange(new Rect(0,0,800,600));
                Assert.Equal(4,names.Count);
            }
        }
        finally {dir.Delete(true);}
        return Task.CompletedTask;
    });

    [Fact]
    public Task ReplaySpeedButtonsUseRealSecondsAndSwitchAtTheCursor() => RunOnSta(() =>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            var view=new BattleView(services);
            var end=DateTimeOffset.UtcNow;
            var plot=new BattlePlot
            {
                Sides=new(1,Guid.NewGuid(),[],[],[],[]),Scope=new([1],end.AddHours(-1),end),
                FocusId=1,CursorUtc=end,Pick=(_,_)=>{},Description=_=>"",Seek=_=>{}
            };
            plot.Set([]);
            typeof(BattleView).GetField("plot",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(view,plot);
            var buttons=Field<WrapPanel>(view,"speeds").Children.Cast<RadioButton>().ToArray();
            Assert.Equal(new[]{"1X","10X","60X","120X","240X"},buttons.Select(b=>b.Content.ToString()));
            Assert.Same(buttons[0],Assert.Single(buttons,b=>b.IsChecked==true));
            var play=Field<Button>(view,"play");
            var slider=Field<Slider>(view,"slider");
            var elapsed=Field<System.Diagnostics.Stopwatch>(view,"elapsed");
            var timer=Field<DispatcherTimer>(view,"timer");
            slider.Value=.25;
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            int[] rates=[1,10,60,120,240];
            for(int i=0;i<rates.Length;i++)
            {
                Assert.True(timer.IsEnabled);
                Assert.Same(buttons[i],Assert.Single(buttons,b=>b.IsChecked==true));
                // Freeze the clock between timer ticks to check the exact advance on a switch.
                Thread.Sleep(3);
                elapsed.Stop();
                var expected=slider.Value+elapsed.Elapsed.TotalSeconds*rates[i]/3600;
                if(i+1<rates.Length)buttons[i+1].IsChecked=true;
                else play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(expected,slider.Value,10);
            }
            double paused=slider.Value;
            buttons[0].IsChecked=true;
            Assert.False(timer.IsEnabled);
            Assert.Equal(paused,slider.Value);
        }
        finally {dir.Delete(true);}
        return Task.CompletedTask;
    });

    [Fact]
    public void PublicLoginAddsOnlyPublicData()
    {
        var config = new AppConfig();
        using var client = new MaoshaPort.Auth.EveSsoClient(EveDealer.Core.Auth.SsoAuthService.Options(
            config.ResolveClientId(),config.ResolveCallbackUrl(),AppConfig.LoginScopes));
        Assert.Equal(35,client.RequestedScopes.Count);
        Assert.Single(client.RequestedScopes,s=>s=="esi-search.search_structures.v1");
        Assert.Single(client.RequestedScopes,s=>s=="esi-universe.read_structures.v1");
        Assert.Single(client.RequestedScopes,s=>s=="esi-killmails.read_killmails.v1");
        Assert.Equal(AppConfig.LoginScopes.Append("publicData").Order(),client.RequestedScopes.Order());
    }

    [Fact]
    public void WalletAndPlexKeepNumericValuesAndDistinguishUnknown()
    {
        var row = new OverviewView.OverviewRow("character:1",1,false,"A","角色",
            1234567.89,1234567.89,true,0,0,0,0,0,0,true,0,true,true,true,new System.Collections.Generic.Dictionary<int,int>(),10,50000000);
        Assert.Equal("1,234,567.89",row.CashText);
        Assert.Equal("0.00",(row with { Cash = 0 }).CashText);
        Assert.Equal("—",(row with { KnownCash = false }).CashText);
        Assert.Contains("50,000,000",row.PlexText);
        Assert.Equal("—",(row with { KnownAssets = false }).PlexText);
        Assert.False((row with { AssetFailed = true }).Complete);
    }

    [Fact]
    public Task BlueprintStockKeepsWholeRecipeAndRejectsPartialOrRevokedScope()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var store=s.Characters;
        foreach(long pilot in new long[]{101,102})
        {
            store.UpsertCharacter(new(pilot,"P"+pilot,9001,"Corp",0,0,"[]",0,0,1));
            s.Db.SaveToken(new(pilot,"P"+pilot,"esi-assets.read_assets.v1 esi-assets.read_corporation_assets.v1","","",0,false));
        }
        store.ReplaceAssets(101,"character",[
            new(101,"character",1,34,55,"station","Hangar",3,false,false),
            new(101,"character",2,34,56,"station","Hangar",2,false,false),
            new(101,"character",3,34,55,"station","Cargo",9,false,false),
            new(101,"character",4,34,55,"station","Hangar",9,false,true),
            new(101,"character",5,35,55,"station","Hangar",1,true,false),
            new(101,"character",6,34,5,"item","Locked",9,false,false),
            new(101,"character",7,36,5,"item","Unlocked",1,false,false)]);
        store.ReplaceAssets(102,"character",[]);
        store.ReplaceAssets(9001,"corporation",[new(9001,"corporation",2,34,55,"station","CorpSAG1",2,false,false)],viewer:101);
        var line=new EveDealer.Core.Models.BlueprintMaterialLine(34,"三钛合金",8,8,0,0,0,0,false);
        var a=store.ProcurementStock("char:101",55);
        Assert.Equal(1,a.Quantities[36]);
        Assert.Equal("三钛合金\t8",Assert.Single(BlueprintCalcView.ShoppingLines([line],null)));
        Assert.Equal("三钛合金\t5",Assert.Single(BlueprintCalcView.ShoppingLines([line],a.Quantities)));
        Assert.Equal("三钛合金\t13",Assert.Single(BlueprintCalcView.ShoppingLines([line,line],a.Quantities)));
        Assert.Equal("三钛合金\t3",Assert.Single(BlueprintCalcView.ShoppingLines([line],store.ProcurementStock("char:101",null).Quantities)));
        Assert.Equal(7,store.ProcurementStock("all",null).Quantities[34]);
        Assert.Empty(store.ProcurementStock("char:102",null).Quantities);
        Assert.Empty(BlueprintCalcView.ShoppingLines([line],new Dictionary<int,long>{{34,8}}));
        var host=new Host{ActiveCharacterId=101};
        var view=new BlueprintCalcView(s,host);
        var owner=Field<ComboBox>(view,"stockOwner");
        var site=Field<ComboBox>(view,"stockSite");
        var status=Field<TextBlock>(view,"stockStatus");
        view.RefreshData();
        await WaitUntil(()=>site.IsEnabled,"stock sites");
        owner.SelectedValue="corp:9001";
        await WaitUntil(()=>site.IsEnabled,"corp sites");
        site.SelectedValue=55L;
        await WaitUntil(()=>site.IsEnabled,"corp saved");
        Assert.Equal(("corp:9001",(long?)55),store.BlueprintScope(101));
        host.ActiveCharacterId=102;
        view.RefreshData();
        await WaitUntil(()=>site.IsEnabled,"new pilot");
        Assert.Equal("char:102",owner.SelectedValue);
        owner.SelectedValue="char:101";
        await WaitUntil(()=>site.IsEnabled,"personal");
        site.SelectedValue=56L;
        await WaitUntil(()=>site.IsEnabled,"site B");
        Assert.Equal(("char:101",(long?)56),store.BlueprintScope(102));
        host.ActiveCharacterId=101;
        view.RefreshData();
        await WaitUntil(()=>site.IsEnabled,"restore");
        Assert.Equal("corp:9001",owner.SelectedValue);
        Assert.Equal(55L,site.SelectedValue);
        store.ReplaceAssets(9001,"corporation",[]);
        view.RefreshData();
        await WaitUntil(()=>status.Text.Contains("地点已失效"),"missing site");
        Assert.Equal(-1,site.SelectedIndex);
        Assert.Equal(("corp:9001",(long?)55),store.BlueprintScope(101));
        store.MarkAssetFailure(102);
        Assert.Throws<InvalidDataException>(()=>store.ProcurementStock("all",null));
        Assert.Equal(3,store.ProcurementStock("char:101",55).Quantities[34]);
        store.ReplaceAssets(102,"character",[],expires:1);
        Assert.Throws<InvalidDataException>(()=>store.ProcurementStock("all",null));
        store.ReplaceAssets(102,"character",[],incomplete:true);
        Assert.Throws<InvalidDataException>(()=>store.ProcurementStock("all",null));
        store.ReplaceAssets(102,"character",[]);
        Assert.Equal(5,store.ProcurementStock("all",null).Quantities[34]);
        store.ReplaceAssets(9001,"corporation",[],viewer:101);
        store.UpsertCharacter(new(101,"A",9002,"Other",0,0,"[]",0,0,2));
        Assert.Throws<InvalidDataException>(()=>store.ProcurementStock("corp:9001",null));
        s.Db.DeleteToken(101);
        Assert.Throws<InvalidDataException>(()=>store.ProcurementStock("char:101",null));
        Assert.Throws<InvalidDataException>(()=>store.ProcurementStock("char:102",null,101));
    }));

    sealed class Host : IHostNavigator
    {
        public long? ActiveCharacterId {get;set;}
        public Task RunTaskAsync(string title, Func<IProgress<(string Message, double Percent)>, CancellationToken, Task> work, bool refreshSnapshots = false) => work(new Progress<(string, double)>(), CancellationToken.None);
        public void NavigateTo(string routeKey) { }
        public void PlanBlueprint(int typeId, string label, int me, int te) { }
        public void UpdateRouteBadge(int originRegion, int destRegion) { }
    }

    [Theory]
    [InlineData("character")]
    [InlineData("unknown")]
    [InlineData("corporation")]
    [InlineData("pilot_read")]
    [InlineData("pilot_mail")]
    [InlineData("all")]
    [InlineData("personal_full")]
    [InlineData("personal_full_mail")]
    [InlineData("combined")]
    [InlineData("combined_mail")]
    public Task LegacySettingsDoNotGrantAdditionalScopes(string tier)=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        var old=new {ScopeTier=tier,LoginConfigured=true,RegionId=10000043,SalesTaxPercent=4.5};
        File.WriteAllText(Path.Combine(s.Config.DataDirectory,"settings-prefs.json"),System.Text.Json.JsonSerializer.Serialize(old));
        s.Db.SaveToken(new(101,"A","publicData esi-assets.read_assets.v1","","",0,false));
        var prefs=SettingsView.Calculation(s);
        Assert.False(prefs.UnifiedLoginConfirmed);
        Assert.Equal(10000043,prefs.RegionId);
        Assert.False(prefs.AutomaticFees);
        var settings=new SettingsView(s,new Host());
        settings.RefreshStats();
        var row=Assert.Single(Field<DataGrid>(settings,"_charGrid").Items.Cast<SettingsView.CharRow>());
        Assert.Equal($"缺 {AppConfig.LoginScopes.Count-1} 项",row.MissingScopes);
        Assert.Equal("2 项",row.ScopeSummary);
        Assert.Equal("publicData esi-assets.read_assets.v1",s.Db.GetToken(101)!.Scopes);
        return Task.CompletedTask;
    }));

    [Fact]
    public void UnifiedLoginMatchesRegisteredBusinessScopes()
    {
        var scopes=AppConfig.LoginScopes;
        Assert.Equal(34,scopes.Count);
        Assert.Empty(AppConfig.AuditScopes(scopes));
                var registered=MaoshaPort.Auth.EveSsoDefaults.EnabledScopes.Except(["publicData"]).Concat([
                    "esi-characters.read_fatigue.v1", "esi-characters.read_loyalty.v1", "esi-clones.read_clones.v1",
                    "esi-clones.read_implants.v1", "esi-industry.read_character_mining.v1", "esi-location.read_online.v1",
                    "esi-location.read_ship_type.v1", "esi-mail.read_mail.v1", "esi-skills.read_skillqueue.v1",
                    "esi-corporations.read_projects.v1","esi-corporations.read_freelance_jobs.v1"]);
                Assert.Equal(registered.Order(StringComparer.Ordinal),scopes.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void OlderExternalPackFallsBackToEmbeddedZirnitraIcon()
    {
        var folder=Directory.CreateTempSubdirectory();
        try
        {
            var path=Path.Combine(folder.FullName,"icons.pack");
            using(var zip=System.IO.Compression.ZipFile.Open(path,System.IO.Compression.ZipArchiveMode.Create))
            using(var writer=new StreamWriter(zip.CreateEntry("index.json").Open()))
                writer.Write("""{"101":"missing.png"}""");
            using var services=new DesktopServices(folder.FullName);
            Assert.Equal(64,services.GetIconImage(52907)?.PixelWidth);
            Assert.NotNull(services.GetIconImage(35825));
            Assert.Null(services.GetIconImage(-1));
        }
        finally{folder.Delete(true);}
    }

    [Fact]
    public Task PublicContractSwitchClearsOldSelectionAndExcludesExpiredRows()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            var future=DateTimeOffset.UtcNow.AddDays(1).ToString("O");
            var row=new PublicContractRow(1,10000002,"item_exchange","BPC-A",1,1,100,0,0,0,"",future,"[]");
            s.ExtendedStore.ReplacePublicContracts(10000002,[row,row with {ContractId=2,DateExpired=DateTimeOffset.UtcNow.ToString("O")}]);
            s.ExtendedStore.ReplacePublicContracts(10000043,[row with {ContractId=3,RegionId=10000043,Title="BPC-B"}]);
            var view=new ContractsView(s,new Host());
            var grid=Field<DataGrid>(view,"_grid");
            var text=Field<TextBox>(view,"_detailText");
            var region=Field<ComboBox>(view,"_regionCombo");
            view.RefreshData();
            await WaitUntil(()=>grid.ItemsSource!=null,"读取公开合同");
            Assert.Single(grid.Items.OfType<ContractsView.ContractAnalysisRow>());
            grid.SelectedIndex=0;
            Assert.Contains("BPC-A",text.Text);
            region.SelectedIndex=1;
            Assert.Empty(text.Text);
            Assert.Empty(grid.Items);
            await WaitUntil(()=>grid.Items.Count==1,"切换星域");
            grid.SelectedIndex=0;
            Assert.Contains("BPC-B",text.Text);
            Field<TextBox>(view,"_searchBox").Text="BPC-A";
            Field<Button>(view,"_filterBtn").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(text.Text);
            Assert.Empty(grid.Items);
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public void ContractRolesAndDeadlinesRemainSeparateFromTheEsiStatus()
    {
        var now=DateTimeOffset.UtcNow;
        var c=new EveDealer.Core.Services.PilotReads.Contract(12,"courier","in_progress","货物",101,9001,
            false,102,0,100,null,null,null,now.AddDays(-5),now.AddDays(-3),0,0,now.AddDays(-2),3);
        Assert.Equal("正在进行",c.Stage);
        Assert.Empty(c.Reminder(now,true,false));
        Assert.Equal(now.AddDays(1),c.DeliveryDeadline);
        Assert.Empty(c.Overdue(now.AddDays(1).AddTicks(-1)));
        Assert.Null((c with {days_to_complete=int.MaxValue}).DeliveryDeadline);
        Assert.Equal("交付逾期",c.Reminder(now.AddDays(1),true,false));
        Assert.Empty((c with {date_accepted=null}).Reminder(now.AddDays(5),true,false));
        Assert.Empty((c with {status="finished"}).Reminder(now,true,true));
        Assert.Empty((c with {status="finished_issuer"}).Reminder(now,true,false));
        Assert.Equal("承接方待结算",(c with {status="finished_issuer"}).Reminder(now,false,true));
        Assert.Equal("发布方待结算",(c with {status="finished_contractor"}).Reminder(now,true,false));
        var auction=c with {type="auction",status="outstanding"};
        var row=Assert.Single(PilotDataView.ContractRows([(101,"A",auction),(102,"B",auction)],new(),null));
        var closed=Assert.Single(PilotDataView.ContractRows([(101,"A",auction),(102,"B",auction with {status="finished"})],new(),null));
        Assert.True(closed.Matches("已结束",new HashSet<long>()));
        Assert.False(closed.Matches("已逾期",new HashSet<long>()));
        Assert.Equal("A、B",row.关联角色);
        Assert.Equal(new[]{101L,102L},row.Readers);
        Assert.True(row.Matches("出价者",new HashSet<long>{12}));
        Assert.False(row.Matches("出价者",new HashSet<long>{1}));
        Assert.True(row.Matches("请关注",new HashSet<long>()));
        var bids=new HashSet<long>();
        Assert.True(row.Matches("已逾期",bids));
        Assert.False((row with {Entry=c}).Matches("已逾期",bids));
        Assert.True((row with {Entry=c with {days_to_complete=1}}).Matches("已逾期",bids));
        var settlement=row with {Entry=c with {status="finished_contractor"},Issuer=true};
        Assert.True(settlement.Matches("请关注",bids));
        Assert.False(settlement.Matches("已逾期",bids));
        Assert.Empty((auction with {date_expired=default}).Overdue(now));
        Assert.Empty((c with {date_accepted=DateTimeOffset.MinValue}).Overdue(now));
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("none")]
    [InlineData("decline")]
    [InlineData("restart")]
    [InlineData("close")]
    public Task UpdateDecisionPrecedesEveryStartupRead(string outcome)=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            var window=new MainWindow(services);
            var result=new TaskCompletionSource<ReleaseUpdate?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var choice=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int checks=0,prompts=0,syncs=0;
            Task Start()=>window.StartAfterUpdateAsync(ct=>{checks++;return result.Task.WaitAsync(ct);},
                release=>{prompts++;return choice.Task;},()=>{syncs++;return Task.CompletedTask;});
            var task=Start();
            await Start();
            Assert.False(window.TopBar.IsEnabled);
            Assert.False(window.WorkspaceArea.IsEnabled);
            Assert.False(await window.TryRunStartupMarketSyncAsync());
            Assert.Null(window.StartupSovereignty);
            Assert.Equal(0,syncs);
            if(outcome=="close")window.Close();
            else if(outcome=="offline")result.SetException(new IOException());
            else if(outcome=="none")result.SetResult(null);
            else
            {
                result.SetResult(new("3.6.0-preview.99",new Uri("https://github.com/"),10,""));
                await WaitUntil(()=>prompts==1,"更新提示");
                Assert.False(window.TopBar.IsEnabled);
                Assert.Equal(0,syncs);
                Assert.False(await window.TryRunStartupMarketSyncAsync());
                choice.SetResult(outcome=="restart");
            }
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            await Start();
            Assert.Equal(1,checks);
            Assert.Equal(outcome is "decline" or "restart"?1:0,prompts);
            Assert.Equal(outcome is "restart" or "close"?0:1,syncs);
            if(outcome!="close"){Assert.True(window.WorkspaceArea.IsEnabled);window.Close();}
        }
        finally{dir.Delete(true);}
    });

    sealed class HeldItems:IEsiClient
    {
        public string PathExpected {get;init;}="/corporations/9001/contracts/7/items/";
        public readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<EsiResponse> Response=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Net.Http.HttpClient RawHttpClient=>throw new NotSupportedException();
        public Task<EsiResponse> GetAsync(string path,Dictionary<string,string>? query=null,string? bearerToken=null,
            int maxRetries=2,CancellationToken ct=default)
        {
            Assert.Equal(PathExpected,path);
            Started.TrySetResult();
            return Response.Task;
        }
        public Task<EsiResponse> PostAsync(string path,object payload,Dictionary<string,string>? query=null,
            string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)=>throw new NotSupportedException();
        public void Dispose(){}
    }

    [Theory]
    [InlineData(26)]
    [InlineData(105)]
    [InlineData(5749)]
    public Task RouteSortingCoversAllRowsAndChangingHubClearsRows(int count)=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        const int a=10000002,b=10000043;
        var ids=Enumerable.Range(1,count).ToArray();
        s.Db.ReplaceSdeData("test",[new(1,1,"G","G")],
            ids.Select(i=>new SdeTypeRecord(i,1,$"T{i}","",2,2,true,1)).ToArray(),[],[]);
        s.Db.ReplaceHubOrders(a,1,ids.Select(i=>new HubOrderRow(a,i,i,false,i,10,1)).ToArray());
        s.Db.ReplaceHubOrders(b,1,ids.Select(i=>new HubOrderRow(b,i,i,true,1000+i*2,10,1)).ToArray());
        var view=new TradeView(s,new Host());
        var grid=Field<DataGrid>(view,"_grid");
        var dest=Field<ComboBox>(view,"_destCombo");
        dest.SelectedItem=AppConfig.Hubs[b];
        Field<ComboBox>(view,"_originCombo").SelectedItem=AppConfig.Hubs[a];
        await (Task)typeof(TradeView).GetMethod("ScanAsync",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,[false])!;
        Assert.Equal(count,grid.Items.Count);
        Assert.Equal(count,((TradeOpportunity)grid.Items[0]).TypeId);
        var window=new Window{Content=view,Width=1200,Height=700,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
        try
        {
            window.Show();
            window.UpdateLayout();
            view.SortRows(grid.Columns[1]);
            Assert.Equal(ids,grid.Items.Cast<TradeOpportunity>().Select(x=>x.TypeId));
            if(count>100)Assert.Null(grid.ItemContainerGenerator.ContainerFromIndex(count-1));
            grid.ScrollIntoView(grid.Items[count-1]);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.NotNull(grid.ItemContainerGenerator.ContainerFromIndex(count-1));
            grid.SelectedIndex=count-1;
            await (Task)typeof(TradeView).GetMethod("ScanAsync",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,[false])!;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(count,Assert.IsType<TradeOpportunity>(grid.SelectedItem).TypeId);
            Assert.NotNull(grid.ItemContainerGenerator.ContainerFromIndex(count-1));
            view.SortRows(grid.Columns[1]);
            Assert.Equal(ids.Reverse(),grid.Items.Cast<TradeOpportunity>().Select(x=>x.TypeId));
            Assert.Equal(count,Assert.IsType<TradeOpportunity>(grid.SelectedItem).TypeId);
            dest.SelectedItem=AppConfig.Hubs[a];
            Assert.Empty(grid.Items);
            Assert.Empty(Field<IReadOnlyList<TradeOpportunity>>(view,"_allRows"));
        }
        finally {window.Close();}
    }));

    [Fact]
    public Task ProfitRankingRepricesOnFacilityTaxChange()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var path=Path.Combine(s.Config.DataDirectory,"settings-prefs.json");
        File.WriteAllText(path,"""{"JobTaxRate":"0.0125","AlphaCloneTax":"0.0025","SccSurcharge":"0.04"}""");
        s.Db.ReplaceSdeData("test",[new(1,9,"蓝图","BP"),new(2,6,"物品","Item")],
            [new(10,1,"蓝图","BP",1,1,true,1),new(22,2,"产品","Output",1,1,true,1),new(34,2,"材料","Input",1,1,true,1)],[],[]);
        s.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",60,1)],
            [new(10,"manufacturing",34,10)],[new(10,"manufacturing",22,2,null)],[],[]);
        s.IndustryStore.ReplaceCostIndices([new(30000142,"manufacturing",.04)]);
        s.Db.ReplaceGlobalPrices([new(34,100,6)]);
        s.Db.ReplaceHubOrders(10000002,1,[new(10000002,1,34,false,6,10,1),new(10000002,2,22,false,100,20,1)]);
        var view=new ProfitRankView(s,new Host());
        async Task<double> Scan()
        {
            view.RefreshData();
            await WaitUntil(()=>Field<Button>(view,"_scanButton").IsEnabled,"利润排行重新核算");
            return Assert.Single(Field<IReadOnlyList<ProfitRankRow>>(view,"_rawRows")).TotalCost;
        }
        Assert.Equal(155,await Scan(),6);
        File.WriteAllText(path,"""{"JobTaxRate":"0.0225","AlphaCloneTax":"0.0025","SccSurcharge":"0.04"}""");
        Assert.Equal(165,await Scan(),6);
        Assert.Contains("设施税 2.25%",Field<TextBlock>(view,"_footerText").Text);
        using var ctx=new ContractsView.AnalysisContext(s,10000002);
        Assert.Contains("设施税 2.25%",ctx.CostNote);
    }));

    [Fact]
    public Task RankingUsesAllProductsBeforeLimit()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        var view=new ProfitRankView(s,new Host());
        ProfitRankRow[] data=[new(1,1,"Costly","",1,1000,1000,1500,1500,500,50,200),
                              new(2,2,"Lean","",1,10,10,20,20,10,100,100)];
        typeof(ProfitRankView).GetField("_rawRows",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(view,data);
        typeof(ProfitRankView).GetField("_resultLimit",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(view,1);
        var combo=Field<ComboBox>(view,"_sortCombo");
        string First()
        {
            var row=Assert.Single(Field<DataGrid>(view,"_grid").Items.Cast<object>());
            return (string)row.GetType().GetProperty("ProductName")!.GetValue(row)!;
        }
        combo.SelectedIndex=1;
        Assert.Equal("Costly",First());
        combo.SelectedIndex=0;
        Assert.Equal("Lean",First());
        return Task.CompletedTask;
    }));

    [Fact]
    public Task SwitchingCorpReadersIgnoresLateContractDetailsAndErrors()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            var sample=EveDealer.Core.Auth.TokenProtector.Protect("fixture");
            services.Db.SaveToken(new(101,"A",CorporationRead.Contracts.Scope,sample,sample,
                DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            foreach(bool fail in new[]{false,true})
            {
                long viewer=101,corp=9001;
                var view=new PilotDataView(services,PilotReads.Resource.CorpContracts,()=>viewer,()=>corp);
                using var api=new HeldItems();
                typeof(PilotDataView).GetField("api",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(view,new PilotReads(api));
                var row=new PilotReads.Contract(7,"item_exchange","outstanding","样本",viewer,corp,true,0,0,100,null,null,null,
                    DateTimeOffset.UtcNow,DateTimeOffset.UtcNow.AddDays(1),0,0);
                view.BindRows(PilotDataView.ContractRows([(viewer,"A",row)],new(),corp));
                var grid=Field<DataGrid>(view,"grid");
                grid.SelectedIndex=0;
                var pending=(Task)typeof(PilotDataView).GetMethod("Read",BindingFlags.NonPublic|BindingFlags.Instance)!
                    .Invoke(view,["合同物品"])!;
                await api.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                viewer=102;
                if(fail)corp=9002;
                view.EnsurePilot();
                Assert.True(grid.IsEnabled);
                Assert.Empty(grid.Items);
                var note=Field<TextBlock>(view,"note");
                var before=note.Text;
                if(fail)api.Response.SetException(new IOException("old response"));
                else api.Response.SetResult(new(System.Net.HttpStatusCode.OK,"[]",1,null,null,null,null));
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Empty(Field<TabControl>(view,"details").Items);
                Assert.Equal(before,note.Text);
            }
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task CorpWalletSeparatesPartialBalancesStaleFailuresAndRevokedReaders()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            foreach(int id in new[]{1,2,3})
            {
                s.Characters.UpsertCharacter(new(id,"P"+id,id==3?888:777,id==3?"Y":"X",0,0,"[]",0,0,1));
                s.Db.SaveToken(new(id,"P"+id,id==2?"publicData":CorporationRead.Wallet.Scope,"","",0,false));
            }
            var snapshot=(CorporationSession.Snapshot)typeof(CorporationSession).GetMethod("Get",BindingFlags.Instance|BindingFlags.NonPublic)!
                .Invoke(s.Corporations,[777L,1L,CorporationRead.Wallet])!;
            snapshot.Balances=[new(777,1,0),new(777,2,123)];
            snapshot.Wallet[1]=new(1,[],[]);
            snapshot.WalletErrors[2]="读取失败";
            s.ExtendedStore.ReplaceCorpWalletBalances(777,[new(777,1,9999)]);
            var shell=new MainWindow(s){SuppressStartupAutomation=true};
            var view=new CorpDirectorView(s,shell);
            var window=new Window{Content=view,ShowActivated=false,ShowInTaskbar=false,Opacity=0};
            try
            {
                window.Show();
                var text=Field<TextBlock>(view,"_walletSummaryText");
                var divisions=Field<ComboBox>(view,"_walletDivisionCombo");
                var viewers=Field<ComboBox>(view,"_viewerCombo");
                var corps=Field<ComboBox>(view,"_corpCombo");
                var balances=Field<DataGrid>(view,"_walletBalanceGrid");
                Assert.Equal(7,balances.Items.Count);
                Assert.Contains("已知余额 123.00",text.Text);
                Assert.Contains("总额未知",text.Text);
                Assert.Contains("流水 0",text.Text);
                Assert.Contains("0.00",balances.Items[0].ToString());
                Assert.Contains("未知",balances.Items[2].ToString());
                divisions.SelectedIndex=1;
                Assert.Contains("读取失败",text.Text);
                Assert.DoesNotContain("流水 0",text.Text);
                snapshot.Wallet[2]=new(1,[],[]);
                snapshot.Balances=Enumerable.Range(1,7).Select(i=>new CorpWalletBalanceRow(777,i,i==7?-1:i)).ToArray();
                view.RefreshData();
                Assert.Contains("显示上次记录",text.Text);
                Assert.Contains("总余额 20.00",text.Text);
                viewers.SelectedIndex=1;
                Assert.Contains("未授权",text.Text);
                Assert.Contains("余额未知",text.Text);
                corps.SelectedIndex=1;
                Assert.Contains("未读取",text.Text);
                Assert.Contains("余额未知",text.Text);
                corps.SelectedIndex=0;
                Assert.Contains("总余额 20.00",text.Text);
                s.Db.MarkNeedsRelogin(1);
                await WaitUntil(()=>text.Text.Contains("未授权"),"军团钱包撤销");
                Assert.Contains("余额未知",text.Text);
                Assert.Null(s.Corporations.Find(777,1));
            }
            finally {window.Close();shell.Close();}
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task CorporationContractStatusCombinesWithSearchAndResetsOnSwitch() => RunOnSta(() =>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            long corp=9001;
            var view=new PilotDataView(services,EveDealer.Core.Services.PilotReads.Resource.CorpContracts,()=>101,()=>corp);
            var now=DateTimeOffset.UtcNow;
            var one=new EveDealer.Core.Services.PilotReads.Contract(1,"item_exchange","outstanding","吉他",101,corp,
                true,0,0,100,null,null,null,now,now.AddDays(1),0,0);
            var two=one with {contract_id=2,title="已结束 吉他",date_expired=now.AddHours(-1)};
            var three=two with {contract_id=3,status="finished"};
            var four=three with {contract_id=4,title="艾玛",status="cancelled"};
            var rows=PilotDataView.ContractRows(new[]{one,two,three,four}.Select(c=>(101L,"Pilot",c)),new(),corp);
            view.BindRows(rows);
            var status=Field<ComboBox>(view,"contractStatus");
            var search=Field<TextBox>(view,"search");
            var grid=Field<DataGrid>(view,"grid");
            Assert.Equal("全部状态",status.SelectedItem);
            Assert.Equal(new[]{"全部状态","未决","正在进行","已结束","请关注","出价者","已逾期"},status.Items.Cast<string>());
            status.SelectedItem="请关注";
            Assert.Same(rows[1],Assert.Single(grid.Items.Cast<object>()));
            Assert.Equal("已过期",rows[1].提醒);
            status.SelectedItem="已逾期";
            Assert.Same(rows[1],Assert.Single(grid.Items.Cast<object>()));
            status.SelectedItem="已结束";
            Assert.Equal(2,grid.Items.Count);
            search.Text="吉他";
            Assert.Same(rows[2],Assert.Single(grid.Items.Cast<object>()));
            Assert.Equal("1 / 4 条",Field<TextBlock>(view,"contractCount").Text);
            view.BindRows(rows[..3]);
            Assert.Equal("已结束",status.SelectedItem);
            view.BindRows(rows[..2]);
            Assert.Equal("已结束",status.SelectedItem);
            Assert.Empty(grid.Items);
            status.SelectedItem="未决";
            Assert.Equal(2,grid.Items.Count);
            corp++;
            view.EnsurePilot();
            Assert.Equal("全部状态",status.SelectedItem);
            Assert.Empty(grid.Items.Cast<object>());
            Assert.Empty(search.Text);
        }
        finally{dir.Delete(true);}
        return Task.CompletedTask;
    });

    [Fact]
    public Task SovereigntyRowsDisplayRecordedFactionAndRespectOfflineImages()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        s.Config.OfflineImages=true;
        const string mapKey="sovereignty/systems",eventsKey="sovereignty/campaigns";
        var memory=(Dictionary<string,object>)typeof(PublicIntel).GetField("Memory",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
        var saved=memory.Where(x=>x.Key is mapKey or eventsKey).ToArray();
        var window=new Window{Width=1500,Height=640,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            var at=DateTimeOffset.Parse("2026-12-25T12:00:00Z");
            var until=DateTimeOffset.UtcNow.AddHours(1);
            var systems=Enumerable.Range(1,1000).Select(i=>new PublicIntel.SystemClaim(i,new(null,null,true))).ToArray();
            systems[41]=new(42,new(null,new(500001),false));
            UniverseView.RecordClaims(s.Db,new(new(systems),at,null,until));
            systems[41]=new(42,new(new(99000001,at.AddSeconds(1)),null,false));
            memory[mapKey]=new PublicIntel.Snapshot<PublicIntel.Map>(new(systems),at.AddSeconds(2),null,until);
            memory[eventsKey]=new PublicIntel.Snapshot<UniverseView.Campaign[]>([new(43,0,at,"ihub_defense")],at,null,until);
            s.Characters.UpsertUniverseNames([(500001,"NPC","faction"),(99000001,"模拟联盟","alliance")]);
            var view=new UniverseView(s,true);
            window.Content=view;
            window.Show();
            var grid=Field<DataGrid>(view,"table");
            await WaitUntil(()=>grid.Items.Count==2,"主权行");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Contains("To = 未知",grid.Items[0].ToString());
            Assert.Contains("To = 模拟联盟",grid.Items[1].ToString());
            Image Icon(string header)
            {
                int index=grid.Columns.IndexOf(grid.Columns.Single(c=>Equals(c.Header,header)))-1;
                var cell=grid.Columns[index].GetCellContent(grid.Items[1]);
                var border=Assert.IsType<Border>(System.Windows.Media.VisualTreeHelper.GetChild(cell,0));
                return Assert.IsType<Image>(border.Child);
            }
            var from=Icon("失去者");
            Assert.Same(CombatEmblems.Faction(500001),from.Source);
            Assert.Null(Icon("主权所有者").Source);
            window.Content=null;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Null(from.Source);
        }
        finally
        {
            window.Close();
            memory.Remove(mapKey);
            memory.Remove(eventsKey);
            foreach(var kv in saved)memory[kv.Key]=kv.Value;
        }
    }));

    [Fact]
    public Task SovereigntyStartupObservesOnceWithoutOpeningThePage() => RunOnSta(async () =>
    {
        var dir=Directory.CreateTempSubdirectory();
        var memory=(Dictionary<string,object>)typeof(PublicIntel).GetField("Memory",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
        const string campaigns="sovereignty/campaigns", systems="sovereignty/systems";
        var saved=memory.Where(p=>p.Key is campaigns or systems).ToArray();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            var shell=new MainWindow(services){SuppressStartupAutomation=true};
            try
            {
                var now=DateTimeOffset.UtcNow;
                var claims=Enumerable.Range(1,1000).Select(i=>new PublicIntel.SystemClaim(i,new(null,null,true))).ToArray();
                memory[campaigns]=new PublicIntel.Snapshot<UniverseView.Campaign[]>([],now,null,now.AddMinutes(2));
                memory[systems]=new PublicIntel.Snapshot<PublicIntel.Map>(new(claims),now,null,now.AddMinutes(2));
                void Show(bool enable)=>typeof(MainWindow).GetMethod("ShowIntel",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(shell,[enable]);
                Show(true);
                Assert.Null(shell.StartupSovereignty);
                shell.SuppressStartupAutomation=false;
                Show(false);
                Assert.Null(shell.StartupSovereignty);
                Show(true);
                await shell.StartupSovereignty!;
                var started=shell.StartupSovereignty;
                Show(true);
                Assert.Same(started,shell.StartupSovereignty);
                Assert.Throws<InvalidDataException>(()=>UniverseView.RecordClaims(services.Db,new(new([]),now.AddSeconds(1),null,now)));
                var changes=new EveDealer.Core.Storage.IntelHistory(services.Db).SovereigntyChanges(new(){[42]=7},now.ToUnixTimeSeconds()+2);
                Assert.Equal(42,Assert.Single(changes).SystemId);
            }
            finally{shell.Close();}
        }
        finally
        {
            memory.Remove(campaigns);
            memory.Remove(systems);
            foreach(var pair in saved)memory[pair.Key]=pair.Value;
            dir.Delete(true);
        }
    });

    [Fact]
    public Task PilotHubOpensAllTabsOfflineAndPaginatesOnlyPersonalItems() => RunOnSta(async () =>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            var store=services.Characters;
            store.UpsertCharacter(new(101,"Pilot",9001,"Corp",0,0,"[]",0,0,1),walletSynced:true);
            store.ReplaceAssets(101,"character",Enumerable.Range(1,51).Select(i=>new EveDealer.Core.Models.AssetRow(101,"character",i,34,55,"station","Hangar",3,false,false)).ToList());
            store.ReplaceAssets(9001,"corporation",[new(9001,"corporation",88,34,56,"station","CorpSAG1",1,false,false)]);
            store.ReplaceCharacterOrders(101,true,[new(101,123,34,1,55,false,false,10,5,5,1,"2026-12-01",30,"active")]);
            services.Db.ReplaceHubOrders(1,1,[new(1,123,34,false,10,5,1),new(1,124,34,false,11,5,1),new(1,125,34,true,8,5,1)]);
            services.Db.SaveToken(new(101,"Pilot","publicData","","",0,true));
            store.UpsertCharacter(new(102,"Other",9001,"Corp",0,0,"[]",0,0,1),walletSynced:true);
            var shell=new MainWindow(services){SuppressStartupAutomation=true};
            Assert.Equal(101,shell.ActiveCharacterId);
            shell.NavigateToImmediate("character-profile");
            var redirected=shell.PageHost.Content;
            shell.NavigateToImmediate("pilot-hub");
            Assert.Same(redirected,shell.PageHost.Content);
            var hub=Assert.IsType<PilotHubView>(shell.PageHost.Content);
            Assert.IsType<BusinessWorkspace>(hub.Content);
            shell.PageHost.Content=null;
            var window=new Window{Content=hub,Width=580,Height=560,Left=-6000,Top=-6000,ShowInTaskbar=false,ShowActivated=false};
            try
            {
                window.Show();
                var body=Field<ContentControl>(hub,"body");
                await WaitUntil(()=>Field<Button>(hub,"fetch").IsEnabled,"角色总览");
                var picker=Field<ComboBox>(hub,"picker");
                Assert.Equal("全部角色",picker.SelectedItem.ToString());
                Assert.Equal(3,picker.Items.Count);
                hub.SelectActive();
                await WaitUntil(()=>Field<Button>(hub,"fetch").IsEnabled,"重新绑定");
                Assert.Equal(0,picker.SelectedIndex);
                picker.SelectedIndex=1;
                await WaitUntil(()=>Field<Button>(hub,"fetch").IsEnabled,"选择单个角色");
                Assert.Equal(1,picker.SelectedIndex);
                picker.SelectedIndex=0;
                Assert.Equal(15,PilotHubView.Pages.Length);
                Assert.Contains("NPC 声望",PilotHubView.Pages);
                var saved=new Dictionary<string,object>();
                foreach(var tab in PilotHubView.Pages)
                {
                    hub.Go(tab);
                    await WaitUntil(()=>Field<Button>(hub,"fetch").IsEnabled,tab);
                    var refresh=Field<Button>(hub,"fetch");
                    Assert.Equal("刷新当前模块",refresh.Content);
                    Assert.Equal(Visibility.Visible,refresh.Visibility);
                    Assert.DoesNotContain("失败",Field<TextBlock>(hub,"notice").Text);
                    Assert.NotNull(body.Content);
                    window.UpdateLayout();
                    if(tab is "植入体" or "钱包" or "刷怪报表" or "账单" or "采矿记录" or "合同" or "忠诚点" or "NPC 声望" or "邮件")saved[tab]=body.Content;
                    if(tab!="资产")continue;
                    var panel=Assert.IsType<DockPanel>(body.Content);
                    var grid=panel.Children.OfType<DataGrid>().Single();
                    Assert.Equal(50,grid.Items.Count);
                    var buttons=panel.Children.OfType<StackPanel>().Single().Children.OfType<WrapPanel>().Last();
                    buttons.Children.OfType<Button>().Single(b=>Equals(b.Content,"下一页")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Single(grid.Items.Cast<object>());
                }
                foreach(var (tab,original) in saved)
                {
                    hub.Go(tab);
                    await WaitUntil(()=>Field<Button>(hub,"fetch").IsEnabled,tab);
                    Assert.Same(original,body.Content);
                }
                picker.SelectedIndex=1;
                await WaitUntil(()=>Field<Button>(hub,"fetch").IsEnabled,"角色切换");
                Assert.NotSame(saved["邮件"],body.Content);
                picker.SelectedIndex=0;
                hub.Go("资产");
                hub.Go("市场订单");
                await WaitUntil(()=>Field<Button>(hub,"fetch").IsEnabled,"最后页面");
                var order=Assert.Single(((DockPanel)body.Content).Children.OfType<DataGrid>().Single().Items.Cast<object>());
                var cells=Assert.IsType<object[]>(order.GetType().GetProperty("Cells")!.GetValue(order));
                Assert.Equal(11d,cells[4]);
                store.ReplaceCharacterOrders(101,false,[new(101,987,52907,1,55,true,false,4988000.25,2000,0,1,"2026-11-01",30,"expired")]);
                hub.Go("市场订单");
                await WaitUntil(()=>Field<Button>(hub,"fetch").IsEnabled,"历史订单");
                window.Width=1200;
                window.UpdateLayout();
                var orders=((DockPanel)body.Content).Children.OfType<DataGrid>().Single();
                var past=orders.Items.Cast<object>().Single(x=>((object[])x.GetType().GetProperty("Cells")!.GetValue(x)!)[2].Equals("已过期"));
                string Cell(string header)
                {
                    var col=orders.Columns.Single(c=>Equals(c.Header,header));
                    orders.ScrollIntoView(past,col);
                    orders.UpdateLayout();
                    var text=Assert.IsType<TextBlock>(col.GetCellContent(past));
                    Assert.Equal(TextAlignment.Center,text.TextAlignment);
                    return text.Text;
                }
                Assert.Equal("已过期",Cell("状态"));
                Assert.Equal("4,988,000.25",Cell("单价"));
                Assert.Equal("2,000",Cell("总量"));
                Assert.Equal("—",Cell("中心同向最优价（快照）"));
                Assert.NotNull(services.GetIconImage(52907));
                var refreshAll=Field<Button>(hub,"fetchAll");
                refreshAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntil(()=>refreshAll.IsEnabled,"无授权刷新");
                Assert.Contains("没有已登录的角色",Field<TextBlock>(hub,"notice").Text);
                Assert.Equal("刷新所有模块",refreshAll.Content);
            }
            finally{window.Close();shell.Close();}
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task PilotHubExcludesRevokedCashAndKeepsConfirmedZero()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            foreach(var id in new[]{1,2})
            {
                s.Db.SaveToken(new(id,"Test"+id,PilotLedger.WalletScope,"","",0,false));
                s.Characters.UpsertCharacter(new(id,"Test"+id,1,"Demo",0,id==1?987:0,"[]",0,0,1),walletSynced:true);
            }
            var shell=new MainWindow(s){SuppressStartupAutomation=true};
            try
            {
                var hub=new PilotHubView(s,shell);
                async Task<string[]> Overview()
                {
                    hub.Go("总览");
                    await WaitUntil(()=>Field<Button>(hub,"fetch").IsEnabled,"总览");
                    var root=(ScrollViewer)Field<ContentControl>(hub,"body").Content;
                    static IEnumerable<string> Labels(DependencyObject node)
                    {
                        if(node is TextBlock t)yield return t.Text;
                        foreach(var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                            foreach(var label in Labels(child))yield return label;
                    }
                    return Labels(root).ToArray();
                }
                Assert.Contains(987d.ToString("N2")+" ISK",await Overview());
                s.Db.SaveToken(new(1,"Test1","publicData","","",0,false));
                var after=await Overview();
                Assert.DoesNotContain(987d.ToString("N2")+" ISK",after);
                Assert.Contains("钱包 ISK · 已知 1 人",after);
                Assert.Contains(0d.ToString("N2")+" ISK",after);
                Assert.Contains(after,x=>x.Contains("未授权"));
                var rows=OverviewView.BuildOverviewSnapshot(s).Rows.Where(r=>!r.IsCorporation).ToArray();
                Assert.Equal(2,Assert.Single(rows,r=>r.KnownCash).OwnerId);
                Assert.All(rows,r=>Assert.Equal(0,r.TotalValue));
                s.Db.MarkNeedsRelogin(2);
                Assert.Contains("钱包 ISK · 已知 0 人",await Overview());
                Assert.Equal(987,s.Characters.ListCharacters(1).Single().WalletBalance);
            }
            finally{shell.Close();}
        }
        finally{dir.Delete(true);}
    });

    sealed class HeldResponse:SynchronizationContext
    {
        public readonly TaskCompletionSource<Action> Ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Post(SendOrPostCallback d,object? state)=>Ready.SetResult(()=>d(state));
    }

    [Fact]
    public Task AllPilotTabsDiscardAnOlderReaderAfterSwitch()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            foreach(var id in new[]{1,2})
            {
                s.Db.SaveToken(new(id,"Demo"+id,PilotLedger.WalletScope,"","",0,false));
                s.Characters.UpsertCharacter(new(id,"Demo"+id,1,"Corp",0,10*id,"[]",0,0,1),walletSynced:true);
            }
            var shell=new MainWindow(s){SuppressStartupAutomation=true};
            var hub=new PilotHubView(s,shell);
            var window=new Window{Content=hub,ShowActivated=false,ShowInTaskbar=false,Opacity=0};
            try
            {
                window.Show();
                var picker=Field<ComboBox>(hub,"picker");
                var body=Field<ContentControl>(hub,"body");
                var fetch=Field<Button>(hub,"fetch");
                var notice=Field<TextBlock>(hub,"notice");
                await WaitUntil(()=>fetch.IsEnabled && picker.Items.Count==3,"角色列表");
                Assert.Equal(15,PilotHubView.Pages.Length);
                foreach(var tab in PilotHubView.Pages)
                {
                    hub.Go(tab);
                    await WaitUntil(()=>fetch.IsEnabled,tab);
                    // Hold A's actual worker completion until after B is fully bound.
                    var held=new HeldResponse();
                    var ui=SynchronizationContext.Current;
                    SynchronizationContext.SetSynchronizationContext(held);
                    try {picker.SelectedIndex=1;}
                    finally {SynchronizationContext.SetSynchronizationContext(ui);}
                    var late=await held.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(fetch.IsEnabled);
                    picker.SelectedIndex=2;
                    await WaitUntil(()=>fetch.IsEnabled,tab+" B");
                    var current=body.Content;
                    Assert.NotNull(current);
                    var message=notice.Text;
                    late();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Assert.Equal("Demo2",picker.SelectedItem.ToString());
                    Assert.Equal(2L,Field<long?>(hub,"savedPilot"));
                    Assert.Same(current,body.Content);
                    Assert.Equal(message,notice.Text);
                    if(current is PilotLedgerView ledger)Assert.Equal(2L,Field<long?>(ledger,"pilot"));
                }
                s.Db.DeleteToken(2);
                await WaitUntil(()=>fetch.IsEnabled && !ReferenceEquals(body.Content,null) &&
                    Field<(long Id,string Name,string Scopes)[]>(hub,"readers").Single().Scopes=="","撤销后清除缓存");
            }
            finally {window.Close();shell.Close();}
        }
        finally {dir.Delete(true);}
    });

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

    static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException(what);
            await Task.Delay(10);
        }
    }

    [Fact]
    public Task InactiveMainWindowDefersDatabaseScanAndPageRebuild() => RunOnSta(async () =>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            var window=new MainWindow(services){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
            try
            {
                window.Show();
                await WaitUntil(()=>window.IsLoaded,"主窗");
                Assert.False(window.IsActive);
                await window.RunReadAsync("刷新",(_,_)=>Task.CompletedTask,true);
                Assert.True(Field<bool>(window,"checkAgain"));
                Assert.False(Field<bool>(window,"checking"));
                Assert.True(Field<bool>(Assert.IsType<DashboardView>(window.PageHost.Content),"_refreshInterrupted"));
                Assert.Equal("等待检查",services.LastDbCheck);
                var bar=window.GlobalProgress;
                bar.Value=50;
                window.UpdateLayout();
                var fill=Assert.IsType<Border>(bar.Template.FindName("PART_Indicator",bar));
                Assert.InRange(fill.Width,bar.ActualWidth/2-.01,bar.ActualWidth/2+.01);
            }
            finally {window.Close();}
        }
        finally {dir.Delete(true);}
    });

    [Fact]
    public Task InventoryKeepsOnlyLastRequestedScope() => RunOnSta(async () =>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            services.Characters.UpsertCharacter(new(101,"P",9001,"C",0,0,"[]",0,0,1));
            services.Characters.ReplaceAssets(101,"character",[new(101,"character",1,34,55,"station","Hangar",3,false,false)]);
            services.Characters.ReplaceAssets(9001,"corporation",[new(9001,"corporation",2,34,56,"station","CorpSAG1",6,false,false)]);
            var view=new InventoryView(services,new Host());
            var window=new Window{Content=view,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
            try
            {
                window.Show();
                await WaitUntil(()=>view.IsLoaded,"库存加载");
                view.RefreshData();
                var box=Field<ComboBox>(view,"_scopeCombo");
                foreach (var key in new[]{"character","all","corporation"})
                    box.SelectedItem=box.Items.Cast<ScopeOption>().Single(x=>x.Key==key);
                await WaitUntil(()=>Field<string?>(view,"_loadedScope")=="corporation","范围切换");
                var grid=Field<DataGrid>(view,"_grid");
                Assert.Equal(6,Assert.Single(grid.Items.Cast<InventoryView.InventoryRowVm>()).Quantity);

                services.Characters.ReplaceAssets(9001,"corporation",Enumerable.Range(1,101).Select(i=>
                    new EveDealer.Core.Models.AssetRow(9001,"corporation",i,i,56,"station","CorpSAG1",i,false,false)).ToArray());
                var sort=Field<List<(string,bool)>>(view,"_sortKeys");
                sort.Add(("type_id",false));
                view.RefreshData();
                await WaitUntil(()=>grid.Items.Count==100,"库存排序");
                Assert.Equal(1,((InventoryView.InventoryRowVm)grid.Items[0]).TypeId);
                var next=Field<Button>(view,"_nextButton");
                Assert.True(next.IsEnabled);
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntil(()=>grid.Items.Count==1,"库存末页");
                Assert.Equal(101,((InventoryView.InventoryRowVm)grid.Items[0]).TypeId);
                Assert.False(next.IsEnabled);
            }
            finally {window.Close();}
        }
        finally {dir.Delete(true);}
    });

    [Fact]
    public Task DashboardReusesUnchangedRowsAndCreatesSecondaryTabsOnce()=>RunOnSta(()=>WithDashboard(async (view,s)=>
    {
        var tables=Field<Dictionary<string,DataGrid>>(view,"_tables");
        Assert.DoesNotContain("rank",tables.Keys);
        Assert.DoesNotContain("market",tables.Keys);
        var notes=Field<StackPanel>(view,"_notes");
        await view.RefreshStatsAsync();
        var first=Assert.IsType<Button>(notes.Children[0]);
        await view.RefreshStatsAsync();
        Assert.Same(first,notes.Children[0]);
        var tabs=Assert.Single(((Grid)view.Content).Children.OfType<TabControl>());
        tabs.SelectedIndex=1;
        var rank=tables["rank"];
        tabs.SelectedIndex=0;
        tabs.SelectedIndex=1;
        Assert.Same(rank,tables["rank"]);
        int scans=view.MarketScanCount;
        tabs.SelectedIndex=2;
        var market=tables["market"];
        Assert.Contains("行情待刷新",Field<Dictionary<string,TextBlock>>(view,"_hints")["market"].Text);
        tabs.SelectedIndex=0;
        tabs.SelectedIndex=2;
        Assert.Same(market,tables["market"]);
        Assert.Equal(scans,view.MarketScanCount);
    }));

    [Fact]
    public Task MacroManufactureRequiresDepthAndAnEligibleRecipe()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        const int j=10000002;
        const string m="manufacturing";
        s.Db.ReplaceSdeData("macro",[new(1,9,"蓝图","BP"),new(2,6,"物品","Item")],
            [new(10,1,"图","BP",1,1,true,null),new(22,2,"成品","Product",1,1,true,1),new(34,2,"材料","Material",1,1,true,1)],[],[]);
        void Recipe(int time=60,double? probability=null)=>s.IndustryStore.ReplaceSdeIndustryData([new(10,m,time,1)],[new(10,m,34,4)],[new(10,m,22,1,probability)],[],[]);
        Recipe();
        s.IndustryStore.ReplaceCostIndices([new(30000142,m,.05)]);
        s.Db.ReplaceGlobalPrices([new(34,1,1),new(22,100,100)]);
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        s.Db.UpsertMarketHistory(j,22,[new(j,22,DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd"),1,1,1,1,5)],now,now+3600);
        void Stock(int qty,double price=100)=>s.Db.ReplaceHubOrders(j,1,
            [new(j,1,34,false,6,1,1),new(j,2,34,false,price,qty,1),new(j,3,22,false,100,100,1)]);
        var macro=new MacroView(s,new Host());
        object FieldOf(object value,string name)=>value.GetType().GetProperty(name)!.GetValue(value)!;
        (int Count,int Profitable) Calculate()
        {
            var report=typeof(MacroView).GetMethod("ComputeMacroReport",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(macro,[j])!;
            var groups=(IEnumerable<object>)FieldOf(FieldOf(report,"Indices"),"Groups");
            Assert.NotEmpty(groups);
            Assert.All(groups,g=>Assert.Null(FieldOf(g,"Index")));
            var env=FieldOf(report,"Environment");
            typeof(MacroView).GetMethod("RenderEnvironment",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(macro,[env]);
            var data=FieldOf(env,"Metrics");
            return ((int)FieldOf(data,"Products"),(int)FieldOf(data,"Profitable"));
        }
        Stock(2);
        Assert.Equal((0,0),Calculate());
        Assert.Equal("—",Field<TextBlock>(macro,"_prosperityVal").Text);
        Stock(3);
        Assert.Equal((1,0),Calculate());
        Stock(3,10);
        Assert.Equal((1,1),Calculate());
        Assert.Equal("未知",FieldOf(Assert.Single(Field<DataGrid>(macro,"_techGrid").Items.Cast<object>()),"Name"));
        s.Db.ReplaceHubOrders(j,1,[],22);
        Assert.Equal((0,0),Calculate());
        Stock(3,10);
        Recipe(0);
        Assert.Equal((0,0),Calculate());
        Recipe(60,.5);
        Assert.Equal((0,0),Calculate());
        s.IndustryStore.ReplaceSdeIndustryData([new(10,m,60,1)],[new(10,m,34,4)],
            [new(10,m,22,1,null),new(10,m,34,1,null)],[],[]);
        Assert.Equal((0,0),Calculate());
        Recipe();
        Assert.Equal((1,1),Calculate());
        s.Db.UpsertMarketHistory(j,22,[new(j,22,DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd"),1,1,1,1,5)],now-3600,now-1);
        Assert.Equal((0,0),Calculate());
        return Task.CompletedTask;
    }));

    [Fact]
    public Task MacroAndCompareUseRegionalSnapshotsAndPublicIndexIgnoresCustomPrices()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        const int a=10000002,b=10000043;
        var now=DateTimeOffset.UtcNow;
        using var conn=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False");
        conn.Open();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            INSERT INTO sde_types(type_id,group_id,name_zh,name_en,volume,packaged_volume,published,market_group_id,base_price)
            VALUES (35,18,'乙','B',1,1,1,1,5),(34,18,'甲','A',1,1,1,1,5),(36,18,'丙','C',1,1,1,NULL,5);
            """;
        cmd.ExecuteNonQuery();
        Assert.Equal(34,Assert.Single(ItemsView.Search(s,"",1)).TypeId);
        Assert.Equal(2,ItemsView.Search(s,"",5).Count);
        foreach(var region in new[]{a,b})
        {
            s.Db.ReplaceHubOrders(region,1,[new(region,1,34,false,region==a?10:20,1000,1)]);
            s.Db.UpsertMarketHistory(region,34,[new(region,34,now.UtcDateTime.AddDays(-1).ToString("yyyy-MM-dd"),7,7,7,1,5)],
                now.ToUnixTimeSeconds(),now.ToUnixTimeSeconds()+1000);
        }
        s.ExtendedStore.UpsertCustomPrice(34,"甲",55);
        var version=s.ExtendedStore.CustomPriceVersion;
        s.ExtendedStore.UpsertCustomPrice(34,"甲",55);
        Assert.Equal(version,s.ExtendedStore.CustomPriceVersion);
        Assert.Equal(55d,s.ExtendedStore.GetCustomPrice(34));
        var macro=new MacroView(s,new Host());
        string Snapshot(int region)
        {
            typeof(MacroView).GetMethod("ComputeMacroReport",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(macro,[region]);
            cmd.CommandText=$"SELECT value FROM macro_kv WHERE key='macro_price_index_history_{region}'";
            return Assert.IsType<string>(cmd.ExecuteScalar());
        }
        var first=Snapshot(a);
        Assert.NotEqual(first,Snapshot(b));
        s.ExtendedStore.DeleteCustomPrice(34);
        Assert.Null(s.ExtendedStore.GetCustomPrice(34));
        Assert.Equal(first,Snapshot(a));
        cmd.CommandText="UPDATE hub_sync SET stamp=1 WHERE region_id=10000002";
        cmd.ExecuteNonQuery();
        var compare=new PriceCompareView(s,new Host());
        typeof(PriceCompareView).GetMethod("BindCompareRows",BindingFlags.NonPublic|BindingFlags.Instance)!
            .Invoke(compare,[s.Db.SearchItems("34",1),s.Db.LoadHubQuotes([34],[a,b])]);
        var row=Assert.Single(Field<DataGrid>(compare,"_compareGrid").Items.Cast<object>());
        Assert.Equal(20d,row.GetType().GetProperty("BestSellPrice")!.GetValue(row));
        Assert.Equal(0d,row.GetType().GetProperty("BestBuyPrice")!.GetValue(row));
        return Task.CompletedTask;
    }));

    [Fact]
    public Task PendingProgressKeepsOnlyTheLastReportAndDoesNotLoseTheNextBurst()=>RunOnSta(async ()=>
    {
        var values=new List<double>();
        var progress=new MainWindow.TaskProgress(Dispatcher.CurrentDispatcher,p=>values.Add(p.Percent));
        for(int i=0;i<5000;i++)progress.Report(("phase",i/100d));
        progress.Report(("done",100));
        Assert.Empty(values);
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        Assert.Equal(100,Assert.Single(values));
        progress.Report(("next",12));
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        Assert.Equal(new double[]{100,12},values);
    });

    [Fact]
    public Task WorkspaceSearchSelectsTextAndDoesNotRunWhenSuggestionsHandleEnter()=>RunOnSta(()=>
    {
        var box=new TextBox {Text="合金"};
        var page=new UserControl {Content=box};
        var window=new Window {Content=page,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
        int runs=0;
        BusinessWorkspace.BindSearch(page,box,()=>runs++);
        try
        {
            window.Show();
            Assert.True(ApplicationCommands.Find.CanExecute(null,page));
            ApplicationCommands.Find.Execute(null,page);
            Assert.Equal("合金",box.SelectedText);
            Assert.Equal(0,runs);
            void Press(Key key,bool accepted=false)
            {
                var args=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(box),0,key)
                    {RoutedEvent=Keyboard.KeyDownEvent,Handled=accepted};
                box.RaiseEvent(args);
                Assert.True(args.Handled);
            }
            Press(Key.Enter,true);
            Assert.Equal(0,runs);
            Press(Key.Enter);
            Assert.Equal(1,runs);
            Press(Key.Escape);
            Assert.Equal(2,runs);
            Assert.Empty(box.Text);
            box.IsEnabled=false;
            Assert.False(ApplicationCommands.Find.CanExecute(null,page));
        }
        finally{window.Close();}
        return Task.CompletedTask;
    });

    [Fact]
    public Task BackgroundFloatCoalescesSnapshotsAndReloadsOnceOnReattach()=>RunOnSta(async ()=>
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            s.Config.OfflineImages=true;
            var shell=new MainWindow(s){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
            try
            {
                shell.Show();
                shell.NavigateToImmediate("库存");
                var view=Assert.IsType<InventoryView>(shell.PageHost.Content);
                shell.Detach(null,new RoutedEventArgs());
                var floating=Window.GetWindow(view)!;
                floating.WindowState=WindowState.Minimized;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var before=Field<int>(view,"_loadVersion");
                var pilots=shell.CharacterCombo.ItemsSource;
                for(int i=0;i<20;i++)await shell.RunReadAsync("sync",(_,_)=>Task.CompletedTask,true);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Same(pilots,shell.CharacterCombo.ItemsSource);
                Assert.Equal(before,Field<int>(view,"_loadVersion"));
                var pending=Field<Dictionary<string,Action>>(shell,"_pendingViews");
                Assert.Contains("库存",pending.Keys);
                floating.Close();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Same(view,shell.PageHost.Content);
                Assert.DoesNotContain("库存",pending.Keys);
                Assert.Equal(before+1,Field<int>(view,"_loadVersion"));
            }
            finally{shell.Close();}
        }
        finally{dir.Delete(true);}
    });

    [Fact]
    public Task InventoryKeepsBlueprintKindsStableAcrossPageBoundary()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        var view=new InventoryView(s,new Host());
        var grid=Field<DataGrid>(view,"_grid");
        var next=Field<Button>(view,"_nextButton");
        var prev=Field<Button>(view,"_prevButton");
        var rows=Enumerable.Range(1,99).Select(i=>new AssetRow(1,"character",i,i,55,"station","Hangar",1,false,false)).ToList();
        void Update(long copy,long original)
        {
            s.Characters.ReplaceAssets(1,"character",[..rows,
                new(1,"character",copy,100,55,"station","Hangar",1,true,true),
                new(1,"character",original,100,55,"station","Hangar",1,true,false)]);
            s.Characters.ReplaceBlueprints(1,"character",[new(1,"character",original,100,55,"Hangar",-1,0,0,-1)]);
            view.RefreshData();
        }
        Update(100,101);
        Assert.Equal(100,grid.Items.Count);
        Assert.True(next.IsEnabled);
        Assert.Contains("原图",Assert.IsType<InventoryView.InventoryRowVm>(grid.Items[99]).Name);
        next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        grid.SelectedIndex=0;
        var item=Assert.Single(grid.Items.Cast<InventoryView.InventoryRowVm>());
        Assert.Contains("拷贝图",item.Name);
        Field<List<(string,bool)>>(view,"_sortKeys").Add(("stacks",false));
        Update(101,100);
        Assert.Same(item,grid.SelectedItem);
        Assert.True(prev.IsEnabled);
        Assert.False(next.IsEnabled);
        rows.Clear();
        Update(101,100);
        Assert.False(prev.IsEnabled);
        Assert.Equal(2,grid.Items.Count);
        Assert.Equal(1,grid.SelectedIndex);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task InventoryAndLocationKeepBoxIdsOutOfPathsButSearchable()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        s.Characters.ReplaceAssets(7,"character",[
            new(7,"character",100,900,55000,"item","Hangar",1,true,false),
            new(7,"character",101,900,55000,"item","Hangar",1,true,false),
            new(7,"character",102,24555,100,"item","AutoFit",35,true,true),
            new(7,"character",103,24555,101,"item","AutoFit",7,true,true)]);
        s.Characters.UpsertUniverseNames([(55000L,"A-1 / A-1 - Research 2","structure"),
            (100L,"蓝图箱","item"),(101L,"蓝图箱","item")]);
        const string expected="A-1 / Research 2 / 物品机库 / 蓝图箱";
        var inv=new InventoryView(s,new Host());
        inv.RefreshData();
        var grid=Field<DataGrid>(inv,"_grid");
        var row=grid.Items.Cast<InventoryView.InventoryRowVm>().Single(i=>i.TypeId==24555);
        Assert.Equal("2 个位置",row.LocationName);
        Assert.Equal(42,row.Quantity);
        grid.SelectedItem=row;
        Field<Expander>(inv,"_distribution").IsExpanded=true;
        var parts=Field<DataGrid>(inv,"_parts");
        var split=parts.Items.Cast<InventoryView.Part>().ToList();
        Assert.Equal([100L,101L],split.Select(x=>x.位置ID));
        Assert.All(split,part=>
        {
            Assert.Equal(expected,part.位置);
            Assert.Empty(part.分区);
            Assert.Contains($"#{part.位置ID}",part.Details);
        });
        parts.Measure(new Size(1100,150));
        Assert.Equal(["归属","数量","堆叠数","位置","分区","位置ID","归属ID"],parts.Columns.Select(c=>c.Header.ToString()));
        var view=new AssetsLocationView(s,new Host());
        view.RefreshData();
        await WaitUntil(()=>!Field<bool>(view,"_isLoading"),"定位资产");
        Field<TextBox>(view,"_queryBox").Text="#100";
        Field<Button>(view,"_btnFilter").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var item=Assert.Single(Field<DataGrid>(view,"_grid").Items.Cast<AssetsLocationView.AssetLocationRow>());
        Assert.Equal(102,item.ItemId);
        Assert.Equal(expected,item.Place);
        Assert.Contains("蓝图箱 #100",item.PlaceDetails);
    }));

    [Fact]
    public Task AssetSuggestionsRespectScopeAndFilterBySelectedType()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        s.Db.ReplaceSdeData("snapshot",[new(18,4,"物品","Items")],
            [new(34,18,"吉他材料","Jita Material",1,1,true,1),new(35,18,"吉他材料蓝图","Jita Material Blueprint",1,1,true,null),
             new(36,18,"吉他材料箱","Jita Material Box",1,1,true,1)],[],[]);
        s.Characters.ReplaceAssets(7,"character",[
            new(7,"character",780,34,55000,"station","Hangar",2,false,false),
            new(7,"character",781,34,55000,"station","Hangar",1,false,false),
            new(7,"character",782,35,55000,"station","Hangar",34,true,true)]);
        s.Characters.ReplaceAssets(8,"corporation",[new(8,"corporation",783,36,55000,"station","Hangar",3,false,false)]);
        var inv=new InventoryView(s,new Host());
        inv.RefreshData();
        var view=new AssetsLocationView(s,new Host());
        view.RefreshData();
        await WaitUntil(()=>!Field<bool>(view,"_isLoading"),"定位资产");
        foreach(var location in new[]{false,true})
        {
            object page=location?view:inv;
            var input=Field<TextBox>(page,location?"_queryBox":"_searchBox");
            var scope=Field<ComboBox>(page,location?"_ownerFilterCombo":"_scopeCombo");
            var chooser=Field<Dealer.SystemSuggestions>(page,"_suggestions");
            var grid=Field<DataGrid>(page,"_grid");
            scope.SelectedItem=scope.Items.Cast<ScopeOption>().Single(x=>x.Key=="character");
            foreach(var query in new[]{"吉他材","jita mat","3"})
            {
                var hits=await chooser.Find(query,CancellationToken.None);
                Assert.Equal([34,35],hits.Where(x=>x.TypeId!=null).Select(x=>x.TypeId!.Value));
            }
            input.Text="吉他";
            var rows=await chooser.Find(input.Text,CancellationToken.None);
            Assert.Equal(location,rows.Any(x=>x.TypeId==null && x.Value=="吉他"));
            var token=Dealer.SystemSuggestions.Current(input.Text,0,false);
            chooser.Show(token,rows);
            Assert.True(chooser.Handle(System.Windows.Input.Key.Tab));
            Assert.Equal("吉他材料",input.Text);
            if(location)
                Assert.Equal([34,34],grid.Items.Cast<AssetsLocationView.AssetLocationRow>().Select(x=>x.TypeId));
            else
                Assert.Equal(34,Assert.Single(grid.Items.Cast<InventoryView.InventoryRowVm>()).TypeId);
            input.Text="34";
            Assert.Null(chooser.SelectedTypeId);
            if(location)
            {
                Field<Button>(view,"_btnFilter").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(3,grid.Items.Count);
            }
            scope.SelectedItem=scope.Items.Cast<ScopeOption>().Single(x=>x.Key=="corporation");
            var corpRows=await chooser.Find("材料",CancellationToken.None);
            Assert.Equal(36,Assert.Single(corpRows,x=>x.TypeId!=null).TypeId);
            input.Text="材料";
            chooser.Show(Dealer.SystemSuggestions.Current(input.Text,0,false),corpRows);
            Assert.True(chooser.Handle(System.Windows.Input.Key.Down));
            Assert.True(chooser.Handle(System.Windows.Input.Key.Enter));
            Assert.Equal("吉他材料箱",input.Text);
            Assert.Single(grid.Items.Cast<object>());
        }
    }));

    [Fact]
    public Task LocationPagesKeepFilteredTotalsAndNestedPaths()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var rows=Enumerable.Range(1,100).Select(i=>new AssetRow(7,"character",i,34,55_000,"station","Hangar",1,false,false)).ToList();
        rows.Add(new(7,"character",101,35,100,"item","Cargo",5,true,false));
        rows.Add(new(7,"character",102,36,101,"item","Cargo",7,false,false));
        s.Characters.ReplaceAssets(7,"character",rows);
        s.Characters.UpsertUniverseNames([(55_000,"Station","station"),(100,"Outer","item"),(101,"Inner","item")]);
        var view=new AssetsLocationView(s,new Host());
        var grid=Field<DataGrid>(view,"_grid");
        var label=Field<TextBlock>(view,"_summaryText");
        view.RefreshData();
        await WaitUntil(()=>!Field<bool>(view,"_isLoading"),"定位资产");
        Assert.Equal(100,grid.Items.Count);
        Field<Button>(view,"_btnNext").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(2,grid.Items.Count);
        Assert.Contains("总数量 112",label.Text);
        Field<TextBox>(view,"_queryBox").Text="Inner";
        Field<Button>(view,"_btnFilter").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var item=Assert.Single(grid.Items.Cast<AssetsLocationView.AssetLocationRow>());
        Assert.Equal(102,item.ItemId);
        Assert.Contains("Outer #100",item.PlaceDetails);
        Assert.Contains("Inner #101",item.PlaceDetails);
        Assert.Contains("总数量 7",label.Text);
    }));

    [Fact]
    public Task DiscountAndVaultStayOutsideDailyPersonalWealth()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        var store=s.Characters;
        s.Db.SaveToken(new(7,"Pilot",PilotLedger.WalletScope,"","",0,false));
        store.UpsertCharacter(new(7,"Pilot",9001,"Corp",0,100,"[]",0,0,1),walletSynced:true);
        s.Db.ReplaceGlobalPrices([new(34,AdjustedPrice:2,AveragePrice:4),new(35,5,null),new(29668,10,10)]);
        using(var conn=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False"))
        using(var cmd=conn.CreateCommand())
        {
            conn.Open();
            cmd.CommandText="INSERT INTO plex_quote VALUES(44992,10,unixepoch())";
            cmd.ExecuteNonQuery();
        }
        store.ReplaceAssets(7,"character",[
            new(7,"character",1,35,55,"station","Hangar",1,true,false),
            new(7,"character",2,34,1,"item","Cargo",3,false,false),
            new(7,"character",3,34,1,"item","Cargo",1,true,false),
            new(7,"character",4,44992,1,"item","Cargo",2,false,false),
            new(7,"character",5,29668,55,"station","Hangar",250,false,false)]);
        store.ReplaceAssets(9001,"corporation",[new(9001,"corporation",2,34,55,"station","Hangar",20,false,false)]);
        store.ReplaceBlueprints(7,"character",[new(7,"character",3,34,1,"Cargo",-2,0,0,4)]);
        store.AssignPlexAccount(7,"Group");
        store.SaveVault("Group",99);
        CharacterOrderRow Order(long id,int type,bool buy,bool corp,double price)=>new(7,id,type,1,55,buy,corp,price,5,2,1,"",1,"active");
        store.ReplaceCharacterOrders(7,true,[Order(1,34,true,false,25),Order(2,34,false,false,4),
            Order(3,34,false,true,500),Order(4,29668,false,false,100)]);
        var rows=OverviewView.BuildOverviewSnapshot(s).Rows;
        var pilot=Assert.Single(rows,r=>!r.IsCorporation);
        Assert.True(pilot.CanRecord);
        Assert.False((pilot with {KnownBlueprints=false}).CanRecord);
        Assert.False((pilot with {OrdersFailed=true}).CanRecord);
        Assert.False((pilot with {PrintsFailed=true}).CanRecord);
        Assert.False((pilot with {KnownOrders=false}).CanRecord);
        Assert.Equal(80,Assert.Single(rows,r=>r.IsCorporation).TotalValue);
        Assert.Equal(37,pilot.AssetsValue);
        Assert.Equal(50,pilot.OrdersEscrow);
        Assert.Equal(145,pilot.TotalValue);
        var today=DateTime.UtcNow.Date;
        string Day(int offset)=>today.AddDays(offset).ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
        store.UpsertWealthSnapshot(new(7,Day(0),100,37,50,8,145));
        store.UpsertWealthSnapshot(new(7,Day(-1),0,37,50,8,45,0,false));
        var view=new WealthView(s,new Host());
        var cards=Field<Dictionary<string,TextBlock>>(view,"_assetSummaryTexts");
        Assert.Equal("145.00",cards["total"].Text);
        Field<TextBox>(view,"_discountBox").Text="0.5";
        view.RefreshData();
        Assert.Equal("126.50",cards["total"].Text);
        var history=Field<DataGrid>(view,"_historyGrid").Items.Cast<WealthView.SnapshotViewRow>().ToList();
        Assert.Null(history[0].Cash);
        Assert.Equal(145,history[1].TotalValue);
        Assert.Single(Field<List<WealthView.SnapshotViewRow>>(view,"_historySnapshots"));
        return Task.CompletedTask;
    }));

    [Fact]
    public Task InventoryKeepsRowsForAmountsButRebindsWhenOrderChanges()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        var view=new InventoryView(s,new Host());
        void Update(int qty)
        {
            s.Characters.ReplaceAssets(1,"character",[new(1,"character",1,34,55,"station","Hangar",qty,false,false),
                new(1,"character",2,35,55,"station","Hangar",3,false,false)]);
            view.RefreshData();
        }
        Update(5);
        var grid=Field<DataGrid>(view,"_grid");
        grid.SelectedIndex=0;
        var row=Assert.IsType<InventoryView.InventoryRowVm>(grid.SelectedItem);
        var changed=new List<string?>();
        row.PropertyChanged+=(_,e)=>changed.Add(e.PropertyName);
        Update(8);
        Assert.Same(row,grid.SelectedItem);
        Assert.Equal(8,row.Quantity);
        Assert.Contains(nameof(row.Quantity),changed);
        Update(1);
        Assert.NotSame(row,grid.SelectedItem);
        Assert.Equal(1,grid.SelectedIndex);
        Assert.Equal(34,Assert.IsType<InventoryView.InventoryRowVm>(grid.SelectedItem).TypeId);
        return Task.CompletedTask;
    }));

    static async Task WithDashboard(Func<DashboardView, DesktopServices, Task> body)
    {
        string folder = Directory.CreateTempSubdirectory("eve-desktop-dashboard-").FullName;
        try
        {
            using var services = new DesktopServices(folder);
            var view = new DashboardView(services, new Host());
            await body(view, services);
        }
        finally
        {
            // Allow background readers to release the isolated SQLite file after window close.
            for(int retry=0;;retry++)
                try{Directory.Delete(folder,true);break;}
                catch(IOException) when(retry<20){
                    await Task.Delay(100);
                    // A reader can finish after Dispose and return its handle to the test pool.
                    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                }
        }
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

    [Fact]
    public Task Privacy_toggle_during_inflight_refresh_uses_latest_preference_in_both_directions()
    {
        return RunOnSta(async () =>
        {
            await WithDashboard(async (view, _) =>
            {
                await view.RefreshStatsAsync();
                var hide = Field<CheckBox>(view, "_hiddenCheck");
                string clearValue = view.FirstCardText;
                Assert.NotEqual("••••", clearValue);

                var entered = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task Gate(CancellationToken token)
                {
                    entered.TrySetResult(null);
                    await release.Task.WaitAsync(token);
                }
                var maskedRefresh = view.RefreshStatsAsync(Gate);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                hide.IsChecked = true;
                Assert.Equal("••••", view.FirstCardText);
                release.SetResult(null);
                await maskedRefresh.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal("••••", view.FirstCardText);

                hide.IsChecked = false;
                Assert.Equal(clearValue, view.FirstCardText);
                hide.IsChecked = true;
                Assert.Equal("••••", view.FirstCardText);
                var unmaskEntered = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var unmaskRelease = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task UnmaskGate(CancellationToken token)
                {
                    unmaskEntered.TrySetResult(null);
                    await unmaskRelease.Task.WaitAsync(token);
                }
                var clearRefresh = view.RefreshStatsAsync(UnmaskGate);
                await unmaskEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                hide.IsChecked = false;
                Assert.Equal(clearValue, view.FirstCardText);
                unmaskRelease.SetResult(null);
                await clearRefresh.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(clearValue, view.FirstCardText);
            });
        });
    }

    [Fact]
    public Task Unload_cancels_inflight_refresh_and_loaded_reattempts_automatically()
    {
        return RunOnSta(async () =>
        {
            await WithDashboard(async (view, _) =>
            {
                var entered = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task Gate(CancellationToken token)
                {
                    entered.TrySetResult(null);
                    await release.Task.WaitAsync(token);
                }
                var pending = view.RefreshStatsAsync(Gate);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                await pending.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(view.HasRendered);
                Assert.Equal(0, view.OwnerLoadCount);
                release.TrySetResult(null);

                view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                await WaitUntil(() => view.HasRendered && view.OwnerLoadCount == 1, "dashboard refresh restarted on reattach");
                Assert.Equal(1, view.OwnerRenderCount);
                Assert.DoesNotContain("正在读取", Field<TextBlock>(view, "summary").Text);
                view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            });
        });
    }
}
