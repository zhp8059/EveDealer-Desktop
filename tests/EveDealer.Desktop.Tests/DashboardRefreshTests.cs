using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using EveDealer.Core.Configuration;
using EveDealer.Core.Services;
using EveDealer.Core.Models;
using EveDealer.Desktop;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class DashboardRefreshTests
{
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
            var first=report.ShowAlongsideAsync(dashboard);
            Assert.False(first.IsCompleted);
            Assert.True(report.IsVisible && dashboard.IsEnabled);
            Assert.Null(report.Owner);
            dashboard.Content=new TextBox{Text="综合驾驶舱"};
            report.Close();
            await first.WaitAsync(TimeSpan.FromSeconds(3));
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
            s.ExtendedStore.ReplaceLpOffers(100,new[]{101,102,103,104,91175,103,105}.Select((id,i)=>new LpOfferRow(100,i+1,id,1,0,0,0,"[]")).ToList());
            const int region=10000002;
            var day=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
            s.Db.UpsertMarketHistory(region,104,[new(region,104,day,1,1,1,1,12)]);
            var calls=new System.Collections.Concurrent.ConcurrentQueue<int>();
            var view=new LpStoreView(s,new Host()){FetchHistoryAsync=(rid,id,ct)=>{
                calls.Enqueue(id);
                if(id==103)throw new EveDealer.Core.Networking.EsiHttpException(System.Net.HttpStatusCode.BadRequest,"HTTP 400",
                    """{"error":"Type not tradable on market!"}""");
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
                Assert.Equal(new[]{103,104,105,91174},calls.Order().ToArray());
                Assert.Equal(new[]{"77"},Daily(91175));
                Assert.Equal(new[]{"不可交易"},Daily(101));
                Assert.Equal(new[]{"不可交易"},Daily(102));
                Assert.Equal(new[]{"不可交易","不可交易"},Daily(103));
                Assert.Equal(new[]{"12"},Daily(104));
                Field<TextBox>(view,"_offerSearchBox").Text="市场拒绝";
                await WaitUntil(()=>state.Text.Contains("跳过"),"仅有不可交易商品");
                Assert.Equal(4,calls.Count);
                Field<TextBox>(view,"_offerSearchBox").Clear();
                await WaitUntil(()=>calls.Count>=6 && state.Text.Contains("未更新"),"普通错误允许重试");
                Assert.Equal(new[]{103,104,104,105,105,91174},calls.Order().ToArray());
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
            s.ExtendedStore.ReplaceSdeExtendedData([],[],[new(123,"商店","Store",null,"A","[]",true,false)]);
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
            Assert.Equal("100",best.Text);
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
            for(int i=0;i<100 && best.Text=="100";i++)await Task.Delay(20);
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
    public void FreshAndLegacyConfigsDefaultToLightWithoutOverwritingDark()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            string file=Path.Combine(dir.FullName,"config.json");
            Assert.False(AppConfig.Load(file).DarkTheme);
            File.WriteAllText(file,"{}");
            Assert.False(AppConfig.Load(file).DarkTheme);
            new AppConfig{DarkTheme=true}.Save(file);
            Assert.True(AppConfig.Load(file).DarkTheme);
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

                var login=window.RunWorkAsync("登录",(_,ct)=>release.Task.WaitAsync(ct),false,login:true);
                bool duplicate=false;
                await window.RunWorkAsync("重复登录",(_,_)=>{duplicate=true;return Task.CompletedTask;},false,login:true);
                Assert.False(duplicate);
                Assert.False(window.LoginButton.IsEnabled);
                window.CancelTaskButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await login.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(window.LoginButton.IsEnabled);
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
    public void ToolbarRequestsWalletOnlyAfterOptIn()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "settings-prefs.json");
        var config = new AppConfig { DataDirectory = dir.FullName };
        const string wallet = "esi-wallet.read_character_wallet.v1";
        try
        {
            Assert.Equal(AppConfig.CharacterScopes, SettingsView.ToolbarLoginScopes(config));
            File.WriteAllText(path, """{"ScopeTier":"wallet"}""");
            var personal = SettingsView.ToolbarLoginScopes(config);
            Assert.Contains(wallet, personal);
            Assert.DoesNotContain(AppConfig.CorporationScopes[0], personal);
            File.WriteAllText(path, """{"ScopeTier":"corp_wallet"}""");
            var combined = SettingsView.ToolbarLoginScopes(config);
            Assert.Contains(wallet, combined);
            Assert.Contains(AppConfig.CorporationScopes[0], combined);
            File.WriteAllText(path, "{");
            Assert.Equal(AppConfig.CharacterScopes, SettingsView.ToolbarLoginScopes(config));
        }
        finally { File.Delete(path); dir.Delete(); }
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

    sealed class Host : IHostNavigator
    {
        public long? ActiveCharacterId => null;
        public Task RunTaskAsync(string title, Func<IProgress<(string Message, double Percent)>, CancellationToken, Task> work, bool refreshSnapshots = false) => work(new Progress<(string, double)>(), CancellationToken.None);
        public void NavigateTo(string routeKey) { }
        public void PlanBlueprint(int typeId, string label, int me, int te) { }
        public void UpdateRouteBadge(int originRegion, int destRegion) { }
    }

    [Theory]
    [InlineData("character",8,false,false)]
    [InlineData("unknown",8,false,false)]
    [InlineData("corporation",13,false,false)]
    [InlineData("pilot_read",18,false,false)]
    [InlineData("pilot_mail",19,false,true)]
    [InlineData("all",23,true,false)]
    [InlineData("personal_full",21,false,false)]
    [InlineData("personal_full_mail",22,false,true)]
    [InlineData("combined",31,true,false)]
    [InlineData("combined_mail",32,true,true)]
    public void MergedLoginTiersRetainExplicitConsentAndLegacySets(string tier,int count,bool corp,bool mail)
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var config=new AppConfig{DataDirectory=dir.FullName};
            File.WriteAllText(Path.Combine(dir.FullName,"settings-prefs.json"),System.Text.Json.JsonSerializer.Serialize(new {ScopeTier=tier}));
            var scopes=SettingsView.ToolbarLoginScopes(config);
            Assert.Equal(count,scopes.Distinct().Count());
            Assert.Equal(count,scopes.Count);
            Assert.Empty(AppConfig.AuditScopes(scopes));
            Assert.Equal(mail,scopes.Contains("esi-mail.read_mail.v1"));
            Assert.Equal(corp,scopes.Contains("esi-contracts.read_corporation_contracts.v1"));
            if(tier=="combined_mail")
            {
                // The registered set also includes publicData. A registration does not grant mail by default.
                var registered=MaoshaPort.Auth.EveSsoDefaults.EnabledScopes.Except(["publicData"]).Concat([
                    "esi-characters.read_fatigue.v1", "esi-characters.read_loyalty.v1", "esi-clones.read_clones.v1",
                    "esi-clones.read_implants.v1", "esi-industry.read_character_mining.v1", "esi-location.read_online.v1",
                    "esi-location.read_ship_type.v1", "esi-mail.read_mail.v1", "esi-skills.read_skillqueue.v1",
                    "esi-corporations.read_projects.v1","esi-corporations.read_freelance_jobs.v1"]);
                Assert.Equal(registered.Order(StringComparer.Ordinal),scopes.Order(StringComparer.Ordinal));
                Assert.Empty(SettingsView.GetScopesForTier("all").Except(scopes));
                Assert.Empty(SettingsView.GetScopesForTier("pilot_mail").Except(scopes));
            }
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void MailReadIsOptInAndHasNoWriteScope()
    {
        var plain=SettingsView.GetScopesForTier("pilot_read");
        var mail=SettingsView.GetScopesForTier("pilot_mail");
        Assert.Equal(["esi-mail.read_mail.v1"],mail.Except(plain));
        Assert.DoesNotContain("esi-mail.read_mail.v1",SettingsView.GetScopesForTier("all"));
        Assert.Contains("esi-industry.read_character_mining.v1",plain);
        Assert.Empty(AppConfig.AuditScopes(mail));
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
            }
            finally{window.Close();shell.Close();}
        }
        finally{dir.Delete(true);}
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
                Assert.True(Field<bool>(window,"_snapshotRefreshPending"));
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
