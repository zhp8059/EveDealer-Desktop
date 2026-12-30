using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed partial class DashboardRefreshTests
{
    [Fact]
    public Task RegionalOrdersResolvePerimeterOncePerReaderWithoutFetchingItsBook()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        const long station=1044752365771;
        const string name="Perimeter - 0.0% Neutral States Market HQ";
        var api=IsolateModules(s,2);
        var map=new MaoshaPort.Starmap.StarmapIndex((await s.Portal.Atlas()).Map);
        var market=new RegionalMarket(s);
        var bid=new RegionalOrder(10,93357,station,30000144,true,200,355,1,"4",DateTimeOffset.UtcNow,90);
        var denied=false;
        var authenticated=false;
        api.Override=req=>{
            if(req.RequestUri!.AbsolutePath.EndsWith("/markets/10000002/orders/"))
            {
                var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new[]{bid,bid with{order_id=11,is_buy_order=false}}))};
                response.Headers.Add("X-Pages","1");
                return response;
            }
            authenticated=req.Headers.Authorization?.Scheme=="Bearer";
            return new HttpResponseMessage(denied?HttpStatusCode.Forbidden:HttpStatusCode.OK){
                Content=new StringContent(JsonSerializer.Serialize(new{name,solar_system_id=30000144}))};
        };
        Task<RegionalMarket.Result> Read(long? pilot,bool local=false,bool force=false)=>
            market.Read(RegionalMarket.Forge,93357,pilot,map,local,force,default,new Progress<RegionalMarket.Result>());
        using(var db=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False"))
        {
            db.Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="INSERT INTO regional_books(region_id,type_id,payload) VALUES(10000002,93357,$book)";
            cmd.Parameters.AddWithValue("$book",JsonSerializer.Serialize(new RegionalBook(DateTimeOffset.UtcNow.AddHours(1),[])));
            cmd.ExecuteNonQuery();
        }
        Assert.Contains("时间异常",(await Read(null,local:true)).Status);
        Assert.Empty(api.Paths);
        Assert.Empty((await Read(null)).Names);
        Assert.Equal(new[]{"/markets/10000002/orders/"},api.Paths.ToArray());
        api.Paths.Clear();
        var result=await Read(1);
        Assert.Equal(bid,result.Rows.Single(o=>o.is_buy_order));
        Assert.Equal(name,result.Names[station]);
        Assert.True(authenticated);
        Assert.Empty(result.ReadableStructures);
        Assert.Equal(new[]{"/universe/structures/1044752365771/"},api.Paths.ToArray());
        api.Paths.Clear();
        Assert.Equal(name,(await Read(1,local:true)).Names[station]);
        Assert.Empty((await Read(2,local:true)).Names);
        Assert.Empty(api.Paths);
        denied=true;
        var blocked=await Read(1,force:true);
        Assert.Empty(blocked.Names);
        Assert.Equal(2,blocked.Rows.Length);
        Assert.Empty((await Read(1,local:true)).Names);
    }));

    [Fact]
    public Task ActiveOrdersKeepAllPagesAndSurviveStaleHistoryAndBrokenRefresh()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var api=IsolateModules(s,1);
        var expires=DateTimeOffset.UtcNow.AddMinutes(10);
        bool broken=false;
        api.Override=req=>{
            var history=req.RequestUri!.AbsolutePath.EndsWith("/orders/history/");
            var second=req.RequestUri.Query.Contains("page=2");
            var row=new{order_id=second?22:11,type_id=second?93357:96649,price=1,is_buy_order=true,
                volume_remain=1,volume_total=1,min_volume=1,range="station",state=history?"closed":"active"};
            var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new[]{row}))};
            response.Content.Headers.Expires=second?expires:expires.AddMinutes(-5);
            if(!broken || !second)response.Headers.Add("X-Pages",history?"1":"2");
            return response;
        };
        var read=await s.CharacterSync.SyncModuleAsync(1,"orders",default);
        Assert.Empty(read.Warnings);
        var orders=s.Characters.GetCharacterOrders(1,true);
        Assert.Equal(new[]{93357,96649},orders.Select(x=>x.TypeId).Order());
        Assert.All(orders,o=>Assert.Equal("station",o.Range));
        Assert.Equal(expires.ToUnixTimeSeconds(),s.Characters.SnapshotTimes()[(1,"orders.expires")]);
        broken=true;
        Assert.NotEmpty((await s.CharacterSync.SyncModuleAsync(1,"orders",default)).Warnings);
        Assert.Equal(orders,s.Characters.GetCharacterOrders(1,true));
        api.Override=_=>new HttpResponseMessage(HttpStatusCode.PartialContent){Content=new StringContent("[]")};
        Assert.NotEmpty((await s.CharacterSync.SyncModuleAsync(1,"orders",default)).Warnings);
        Assert.Equal(orders,s.Characters.GetCharacterOrders(1,true));
        api.Override=null;
        Assert.Empty((await s.CharacterSync.SyncModuleAsync(1,"orders",default)).Warnings);
        Assert.Empty(s.Characters.GetCharacterOrders(1,true));
    }));

    [Fact]
    public Task MarketOrdersWindowFollowsPersonalOrderAndIsolatesPrivateBooks()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        const long station=RegionalMarket.CentralStation;
        const int vale=RegionalMarket.Vale, forge=RegionalMarket.Forge;
        const string place="4-HWWF - WinterCo. Central Station";
        var api=IsolateModules(s,2);
        s.Db.ReplaceSdeData("test",[new(1,25,"测试","Test")],
            [new(34,1,"三钛合金","Tritanium",1,1,true,5),new(77,1,"测试物品","Sample",1,1,true,5)],[],[]);
        s.Config.OfflineImages=true;
        s.Characters.UpsertCharacter(new(2,"P2",999,"Corp",0,0,"[]",30000240,0,1));
        var now=DateTimeOffset.UtcNow;
        CharacterOrderRow sell=new(2,11,77,vale,station,false,false,30940,35,35,1,now.ToString("O"),90,"active");
        s.Characters.ReplaceCharacterOrders(2,true,[sell,sell with {OrderId=9,IsCorporation=true}]);
        s.Characters.ReplaceCharacterOrders(2,false,[sell with {OrderId=8,State="expired"}]);
        s.Characters.ReplaceCharacterOrders(1,true,[sell with {CharacterId=1,OrderId=20,TypeId=34,RegionId=forge,LocationId=60003760,IsBuyOrder=true}]);
        var phase="initial";
        using var release=new ManualResetEventSlim();
        var privateRequests=0;
        var sentPrivate=false;
        var forgeFiltered=false;
        RegionalOrder Order(long id,decimal price,bool buy=false,int item=77)=>new(id,item,station,0,buy,price,35,1,buy?"solarsystem":"station",now,90);
        static HttpResponseMessage Reply(object rows,int pages=1)
        {
            var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(rows))};
            response.Headers.Add("X-Pages",pages.ToString());
            return response;
        }
        api.Override=req=>{
            var path=req.RequestUri!.AbsolutePath;
            var query=req.RequestUri.Query;
            if(path.EndsWith("/markets/10000003/orders/"))
                return Reply(new[]{Order(13,phase=="broken"?320:300.7m,true) with {system_id=30000240}});
            if(path.EndsWith("/markets/10000002/history/"))
                return Reply(new[]{new{date=now.AddDays(-1).ToString("yyyy-MM-dd"),average=18,highest=19,lowest=17,order_count=3,volume=35}});
            if(path.EndsWith("/markets/10000002/orders/"))
            {
                forgeFiltered=query.Contains("type_id=34");
                return Reply(new[]{Order(20,18,true,34) with {location_id=60003760,system_id=30000142}});
            }
            if(path.EndsWith("/markets/structures/"+station+"/"))
            {
                privateRequests++;
                sentPrivate=req.Headers.Authorization?.Scheme=="Bearer";
                if(phase=="broken" && !release.Wait(TimeSpan.FromSeconds(5)))throw new TimeoutException();
                if(phase=="denied")return new(HttpStatusCode.Forbidden){Content=new StringContent("{}")};
                if(phase=="empty")return Reply(Array.Empty<RegionalOrder>());
                if(query.Contains("page=2") && phase!="broken")
                    return Reply(new[]{Order(11,30940),Order(13,300.7m,true),Order(15,100,true,88)},2);
                return Reply(new[]{Order(12,30950),Order(14,201.6m,true)},2);
            }
            if(path.EndsWith("/universe/structures/"+station+"/"))return Reply(new{name=place,solar_system_id=30000240});
            if(path.EndsWith("/universe/names/"))return Reply(new[]{new{id=60003760,name="Jita IV"}});
            if(path.EndsWith("/characters/2/orders/"))
            {
                var response=Reply(Array.Empty<int>());
                response.Headers.Remove("X-Pages");
                response.Content.Headers.Expires=now.AddMinutes(10);
                return response;
            }
            return Reply(Array.Empty<int>());
        };
        var view=new MarketOrdersView(s,new Host{ActiveCharacterId=1});
        T Control<T>(string name)=>Field<T>(view,name);
        var window=new Window{Content=view,Width=1430,Height=800,Left=-32000,Top=-32000,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        var note=Control<TextBlock>("quoteNote");
        var asks=Control<DataGrid>("sellers");
        var bids=Control<DataGrid>("buyers");
        var mine=Control<DataGrid>("selling");
        var owner=Control<ComboBox>("owner");
        var refresh=Control<Button>("read");
        void Aligned()
        {
            view.UpdateLayout();
            foreach(var (a,b) in new[]{(asks,mine),(bids,Control<DataGrid>("buying"))})
            {
                Assert.True(a.ActualHeight>0);
                Assert.Equal(a.TranslatePoint(new Point(),view).Y,b.TranslatePoint(new Point(),view).Y,1);
                Assert.Equal(a.ActualHeight,b.ActualHeight,1);
            }
        }
        Task Complete()=>WaitUntil(()=>note.Text.Contains("  ·  卖 ")||note.Text.Contains("读取市场失败"),"市场加载");
        void Refresh()=>refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            window.Show();
            await WaitUntil(()=>Control<Button>("sync").IsEnabled && mine.Items.Count==1,"读取个人挂单");
            await Complete();
            Aligned();
            Assert.Equal("三钛合金",Control<TextBox>("search").Text);
            Assert.Empty(api.Paths);
            Assert.Single(Control<DataGrid>("past").Items.Cast<object>());
            Assert.Single(Control<DataGrid>("buying").Items.Cast<object>());
            mine.SelectedIndex=0;
            await Complete();
            Assert.Contains("已发现的玩家市场 1/1",note.Text);
            Assert.Equal(1,Control<ComboBox>("region").SelectedIndex);
            Assert.Equal("测试物品",Control<TextBox>("search").Text);
            window.Width=860;
            Aligned();
            bids.SelectedIndex=0;
            view.UpdateLayout();
            await window.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            foreach(var grid in new[]{asks,bids,mine,Control<DataGrid>("buying")})
            {
                Assert.Equal(DataGridRowDetailsVisibilityMode.Collapsed,grid.RowDetailsVisibilityMode);
                Assert.All(grid.Columns,c=>Assert.Equal(Visibility.Visible,c.Visibility));
                Assert.False(grid.Columns[0].IsFrozen);
                var row=Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));
                Assert.Equal(Visibility.Collapsed,row.DetailsVisibility);
                var cell=Assert.IsType<TextBlock>(grid.Columns.OfType<DataGridTextColumn>().First().GetCellContent(row));
                Assert.Equal(TextWrapping.NoWrap,cell.TextWrapping);
                // The tooltip was bound earlier. Its countdown may cross a second before this assertion.
                var details=row.Item is MarketOrdersView.Personal order ? order.Details : ((MarketOrdersView.Quote)row.Item).Details;
                var tipPrefix=details[..(details.LastIndexOf("剩余 ",StringComparison.Ordinal)+"剩余 ".Length)];
                var tip=Assert.IsType<string>(cell.ToolTip);
                Assert.StartsWith(tipPrefix,tip);
                var remaining=TimeSpan.ParseExact(tip[tipPrefix.Length..],@"d'天 'hh\:mm\:ss",System.Globalization.CultureInfo.InvariantCulture);
                Assert.InRange(remaining.TotalSeconds,Math.Floor((now.AddDays(90)-DateTimeOffset.UtcNow).TotalSeconds),TimeSpan.FromDays(90).TotalSeconds);
                var first=grid.Columns[0].GetCellContent(row);
                var left=first.TranslatePoint(new Point(),grid).X;
                DependencyObject parent=row;
                while(parent is not ScrollViewer)parent=System.Windows.Media.VisualTreeHelper.GetParent(parent);
                var scroll=(ScrollViewer)parent;
                Assert.True(scroll.ScrollableWidth>0);
                scroll.ScrollToRightEnd();
                await WaitUntil(()=>scroll.HorizontalOffset>0 && first.TranslatePoint(new Point(),grid).X<left,"首列随横向滚动移动");
                scroll.ScrollToLeftEnd();
                await WaitUntil(()=>scroll.HorizontalOffset==0 && Math.Abs(first.TranslatePoint(new Point(),grid).X-left)<0.5,"返回首列");
            }
            Assert.Contains(place,((MarketOrdersView.Personal)mine.Items[0]).Details);
            Assert.Contains("最小成交量",((MarketOrdersView.Quote)bids.Items[0]).Details);
            window.Width=1430;
            Assert.True(sentPrivate);
            Assert.Equal(2,privateRequests);
            Assert.Equal(new decimal[]{30940,30950},asks.Items.Cast<MarketOrdersView.Quote>().Select(x=>x.Order.price));
            Assert.Equal(new decimal[]{300.7m,201.6m},bids.Items.Cast<MarketOrdersView.Quote>().Select(x=>x.Order.price));
            var best=(MarketOrdersView.Quote)asks.Items[0];
            Assert.True(best.Mine);
            Assert.False(((MarketOrdersView.Quote)asks.Items[1]).Mine);
            Assert.IsType<DataGridTemplateColumn>(asks.Columns[0]);
            Assert.Same(asks.CellStyle,bids.CellStyle);
            Assert.Equal(new[]{"价格 ISK","数量","地点","距到期还有"},asks.Columns.Select(c=>c.Header.ToString()));
            Assert.Equal(new[]{"价格 ISK","数量","地点","范围","最小成交量","距到期还有"},bids.Columns.Select(c=>c.Header.ToString()));
            Assert.Equal(place,best.Location);
            foreach(var grid in new[]{mine,Control<DataGrid>("buying"),Control<DataGrid>("past")})
            {
                Assert.Equal(0,grid.FrozenColumnCount);
                var columns=grid.Columns.Select(c=>c.Header.ToString()).ToList();
                Assert.Contains("价格 ISK",columns);
                Assert.Equal(columns.IndexOf("价格 ISK")+1,columns.IndexOf("剩余 / 总量"));
            }
            Assert.Equal("恒星系",((MarketOrdersView.Quote)bids.Items[0]).Range);
            Assert.All(bids.Columns,c=>Assert.True(c.CanUserSort));
            asks.Items.SortDescriptions.Add(new SortDescription(asks.Columns.Single(c=>Equals(c.Header,"价格 ISK")).SortMemberPath,ListSortDirection.Descending));
            Assert.Equal(30950,((MarketOrdersView.Quote)asks.Items[0]).Order.price);
            Control<DataGrid>("past").SelectedIndex=0;
            await Complete();
            Assert.Null(mine.SelectedItem);
            Assert.Equal(2,privateRequests);
            var before=api.Paths.Count;
            owner.SelectedIndex=1;
            await Complete();
            Assert.Empty(asks.Items.Cast<object>());
            Assert.Empty(mine.Items.Cast<object>());
            owner.SelectedIndex=2;
            await Complete();
            Assert.Equal(2,asks.Items.Count);
            Assert.Equal(before,api.Paths.Count);
            phase="broken";
            Refresh();
            try
            {
                await WaitUntil(()=>asks.Items.Count==2 && !note.Text.Contains("  ·  卖 "),"读取期间先展示上次完整订单");
            }
            finally{release.Set();}
            await Complete();
            Assert.Contains("沿用旧记录 1",note.Text);
            Assert.Contains("4-HWWF",note.Text);
            Assert.Equal(2,asks.Items.Count);
            Assert.Equal(320,((MarketOrdersView.Quote)bids.Items[0]).Order.price);
            phase="denied";
            Refresh();
            await Complete();
            Assert.Contains("无权或已关闭 1",note.Text);
            Assert.Empty(asks.Items.Cast<object>());
            Assert.Single(bids.Items.Cast<object>());
            Assert.Contains("站内订单可能缺失",note.Text);
            Assert.Null(s.Characters.ReadModule<RegionalMarket.StructureBook>(2,0,"vale-market/"+station));
            using(var db=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False"))
            {
                db.Open();
                using var cmd=db.CreateCommand();
                cmd.CommandText="CREATE TRIGGER fail_market BEFORE INSERT ON module_snapshots BEGIN SELECT RAISE(ABORT,'offline'); END;";
                cmd.ExecuteNonQuery();
                phase="unsaved";
                Refresh();
                await Complete();
                Assert.Contains("本地保存失败",note.Text);
                Assert.Equal(2,asks.Items.Count);
                cmd.CommandText="DROP TRIGGER fail_market";
                cmd.ExecuteNonQuery();
            }
            phase="empty";
            Refresh();
            await Complete();
            Assert.Empty(bids.Items.Cast<object>());
            var local=sell with {OrderId=25,IsBuyOrder=true,Price=1,VolumeRemain=1,VolumeTotal=1,Range="station"};
            s.Characters.ReplaceCharacterOrders(2,true,[sell,local,
                local with {OrderId=26,Issued=now.AddDays(-100).ToString("O")},
                local with {OrderId=27,TypeId=88},local with {OrderId=28,RegionId=forge}]);
            view.RefreshData();
            await WaitUntil(()=>note.Text.Contains("行情未确认") && bids.Items.Count==1,"市场快照缺少个人求购");
            var supplemental=Assert.Single(bids.Items.Cast<MarketOrdersView.Quote>());
            Assert.True(supplemental.Mine);
            Assert.Equal(1m,supplemental.Order.price);
            Assert.Contains("个人快照",supplemental.Location);
            Assert.Equal("空间站",supplemental.Range);
            var bid=Control<DataGrid>("buying").Items.Cast<MarketOrdersView.Personal>().Single(x=>x.Order.OrderId==25);
            Assert.Contains("范围 空间站 · 最小成交量 1",bid.Details);
            Assert.Empty(s.Characters.ReadModule<RegionalMarket.StructureBook>(2,0,RegionalMarket.Key(station))!.Book.Orders);
            s.Characters.ReplaceCharacterOrders(2,true,[sell]);
            view.RefreshData();
            await WaitUntil(()=>bids.Items.Count==0,"个人挂单移除后清理补充记录");
            owner.SelectedIndex=0;
            Control<DataGrid>("buying").SelectedIndex=0;
            await Complete();
            Assert.True(forgeFiltered);
            Assert.Equal("Jita IV",((MarketOrdersView.Quote)bids.Items[0]).Location);
            Assert.Equal(0,Control<ComboBox>("region").SelectedIndex);
            Control<TabControl>("left").SelectedIndex=1;
            await WaitUntil(()=>Control<DataGrid>("history").Items.Count==1,"读取伏尔戈成交历史");
            Assert.Equal(35,Assert.Single(s.Db.GetTypeHistory(forge,34)).Volume);
            Assert.DoesNotContain(api.Paths,p=>p.Contains("/characters/"));
            Control<TextBox>("filter").Text="77";
            Assert.Single(mine.Items.Cast<object>());
            Assert.Empty(Control<DataGrid>("buying").Items.Cast<object>());
            owner.SelectedIndex=2;
            api.Paths.Clear();
            await PressRefresh(Control<Button>("sync"));
            Assert.Equal(new[]{"/characters/2/orders/","/characters/2/orders/history/"},api.Paths.ToArray());
            Assert.Contains($"ESI 缓存至 {now.AddMinutes(10).ToLocalTime():HH:mm:ss}",Control<TextBlock>("personalNote").Text);
            owner.SelectedIndex=0;
            Assert.Contains("ESI 缓存最晚至",Control<TextBlock>("personalNote").Text);
            owner.SelectedIndex=2;
            Assert.Empty(s.Characters.GetCharacterOrders(2));
            Assert.Single(s.Characters.GetCharacterOrders(1));
            Assert.Empty(mine.Items.Cast<object>());
        }
        finally{window.Close();}
    }));

    [Fact]
    public Task RouteInputsRejectWrongBudgetsAndChartUsesCompletedUtcDays()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        const int forge=10000002,amarr=10000043;
        s.Db.ReplaceSdeData("test",[new(1,25,"测试","Test")],[new(34,1,"矿","Ore",1,1,true,1)],[],[]);
        s.Db.ReplaceHubOrders(forge,1,[new(forge,1,34,false,100,20,1)]);
        s.Db.ReplaceHubOrders(amarr,1,[new(amarr,2,34,true,200,20,1)]);
        var today=DateTime.UtcNow.Date;
        string Date(int ago)=>today.AddDays(-ago).ToString("yyyy-MM-dd");
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        s.Db.UpsertMarketHistory(amarr,34,new[]{0,1,7,8,30,31,90,91}.Select(i=>
            new MarketHistoryRow(amarr,34,Date(i),200+i,300,190,1,30)).ToArray(),now,now+600);
        var view=new TradeView(s,new Host());
        Field<ComboBox>(view,"_destCombo").SelectedItem=AppConfig.Hubs[amarr];
        var grid=Field<DataGrid>(view,"_grid");
        var cash=Field<TextBox>(view,"_cashBox");
        var orders=Field<TextBox>(view,"_minOrdersBox");
        var info=Field<TextBlock>(view,"_infoText");
        Task Scan()=>(Task)typeof(TradeView).GetMethod("RunScanAsync",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(view,null)!;
        foreach(var text in new[]{"abc","NaN","1,00",""})
        {
            cash.Text=text;
            await Scan();
            Assert.Contains("资金",info.Text);
            Assert.Empty(grid.Items);
        }
        cash.Text="10,000.50";
        orders.Text="0.9";
        await Scan();
        Assert.Contains("目的订单数",info.Text);
        orders.Text="1";
        await Scan();
        Assert.Single(grid.Items);
        grid.SelectedIndex=0;
        foreach(var days in new[]{7,30,90})
        {
            Field<RadioButton>(view,$"_days{days}Radio").IsChecked=true;
            var canvas=Field<Canvas>(view,"_chartCanvas");
            var labels=canvas.Children.OfType<TextBlock>().Select(x=>x.Text).ToArray();
            Assert.Contains(Date(days)[5..],labels);
            Assert.Contains(Date(1)[5..],labels);
            Assert.Contains((200+days).ToString("N2"),labels);
            Assert.Contains(201.ToString("N2"),labels);
            var line=Assert.Single(canvas.Children.OfType<System.Windows.Shapes.Polyline>());
            if(days==30)
                Assert.Equal(6d/29,(line.Points[^1].X-line.Points[^2].X)/(line.Points[^1].X-line.Points[0].X),6);
        }
        Field<RadioButton>(view,"_metricVolRadio").IsChecked=true;
        var flat=Field<Canvas>(view,"_chartCanvas");
        Assert.Single(flat.Children.OfType<TextBlock>(),x=>x.Text=="30");
        Assert.Contains(flat.Children.OfType<TextBlock>(),x=>x.Text.StartsWith("件"));
        Assert.Single(flat.Children.OfType<System.Windows.Shapes.Polyline>().Single().Points.Select(p=>p.Y).Distinct());
        grid.SelectedIndex=-1;
        Assert.Empty(Field<TextBlock>(view,"_detailBar").Text);
    }));

    [Fact]
    public Task OrdersPriceHistoryRefreshesExpiredRowsAndRetainsThemOnFailure()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        const int region=10000002;
        var api=IsolateModules(s,1);
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var date=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
        s.Db.UpsertMarketHistory(region,34,[new(region,34,date,200,210,190,1,300)],now-120,now-60);
        var view=new MarketOrdersView(s,new Host());
        Field<TabControl>(view,"left").SelectedIndex=1;
        var grid=Field<DataGrid>(view,"history");
        var note=Field<TextBlock>(view,"quoteNote");
        bool fail=true;
        api.Override=req=>new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(
            fail?"[":JsonSerializer.Serialize(new[]{new{date,average=200,volume=600}}))};
        async Task Load(bool local=false,bool force=false)
        {
            typeof(MarketOrdersView).GetMethod("LoadMarket",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(view,[force,local]);
            await WaitUntil(()=>Field<CancellationTokenSource?>(view,"quotes")==null,"读取价格历史");
        }
        await Load(local:true);
        Assert.Empty(api.Paths);
        Assert.Contains("过期",note.Text);
        await Load();
        Assert.Single(api.Paths);
        Assert.Contains("更新失败",note.Text);
        Assert.Equal(300,Assert.Single(grid.Items.Cast<MarketHistoryRow>()).Volume);
        fail=false;
        await Load();
        Assert.Equal(600,Assert.Single(grid.Items.Cast<MarketHistoryRow>()).Volume);
        await Load();
        Assert.Equal(2,api.Paths.Count);
        await Load(force:true);
        Assert.Equal(3,api.Paths.Count);
        s.Db.UpsertMarketHistory(region,34,s.Db.GetTypeHistory(region,34),now+3600,now+7200);
        await Load();
        Assert.Equal(4,api.Paths.Count);
    }));

    [Theory]
    [InlineData(true,false)]
    [InlineData(false,false)]
    [InlineData(true,true)]
    public Task RouteHistoryInterruptionKeepsSavedItemsAcrossNavigationAndRestart(bool listing,bool maintenance)=>RunOnSta(async ()=>
    {
        const int from=10000002,to=10000043;
        var folder=System.IO.Directory.CreateTempSubdirectory("eve-route-resume-");
        int saved=0;
        int[] ids=[1,2,3,4];
        var date=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
        var body=JsonSerializer.Serialize(new[]{new{date,average=200,volume=600}});
        TradeView Page(DesktopServices services,IHostNavigator host)
        {
            var page=new TradeView(services,host);
            Field<ComboBox>(page,"_destCombo").SelectedItem=AppConfig.Hubs[to];
            if(listing)Field<RadioButton>(page,"_listingRadio").IsChecked=true;
            return page;
        }
        Task Run(TradeView view)=>(Task)typeof(TradeView).GetMethod("RunScanAsync",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(view,null)!;
        try
        {
            using(var s=new DesktopServices(folder.FullName))
            {
                var api=IsolateModules(s,0);
                s.Db.ReplaceSdeData("test",[new(1,25,"测试","Test")],
                    ids.Select(i=>new SdeTypeRecord(i,1,$"T{i}","",2,2,true,1)).ToArray(),[],[]);
                s.Db.ReplaceHubOrders(from,1,ids.Select(i=>new HubOrderRow(from,i,i,false,100,40,1)).ToArray());
                s.Db.ReplaceHubOrders(to,1,ids.Select(i=>new HubOrderRow(to,i,i,!listing,200,20,1)).ToArray());
                var shell=new MainWindow(s){SuppressStartupAutomation=true};
                var page=Page(s,shell);
                var status=Field<TextBlock>(page,"_historyText");
                var window=new Window{Content=page,ShowActivated=false,ShowInTaskbar=false,Opacity=0};
                using var release=new ManualResetEventSlim();
                api.Override=req=>{
                    int id=int.Parse(System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query)["type_id"]!);
                    if(Interlocked.CompareExchange(ref saved,id,0)!=0)
                    {
                        release.Wait(TimeSpan.FromSeconds(8));
                        if(maintenance)return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable){Content=new StringContent("maintenance mode")};
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body)};
                };
                try
                {
                    window.Show();
                    var scan=Run(page);
                    await WaitUntil(()=>status.Text.Contains("已保存 1"),"等待首项写入");
                    window.Content=null;
                    await WaitUntil(()=>!page.IsLoaded,"切出跨星域页面");
                    window.Content=page;
                    await WaitUntil(()=>page.IsLoaded,"回到跨星域页面");
                    Assert.False(Field<Button>(page,"_scanButton").IsEnabled);
                    if(!maintenance)shell.CancelTaskButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    release.Set();
                    await scan.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Contains(maintenance?"服务暂不可用，已暂停":"已停止",status.Text);
                    Assert.Contains("已保存 1",status.Text);
                    Assert.Contains("队列剩余 3",status.Text);
                    Assert.Contains("仍需补齐 3",status.Text);
                    Assert.Contains("重试 0",status.Text);
                    Assert.True(Field<Button>(page,"_scanButton").IsEnabled);
                }
                finally{release.Set();window.Close();shell.Close();}
            }
            using var reopened=new DesktopServices(folder.FullName);
            var network=IsolateModules(reopened,0);
            var requested=new System.Collections.Concurrent.ConcurrentQueue<int>();
            network.Override=req=>{
                requested.Enqueue(int.Parse(System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query)["type_id"]!));
                return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body)};
            };
            var restored=Page(reopened,new Host());
            await Run(restored);
            Assert.Equal(ids.Where(id=>id!=saved),requested.Order());
            Assert.Contains("已补齐 3/3",Field<TextBlock>(restored,"_historyText").Text);
            var rows=Field<DataGrid>(restored,"_grid").Items.Cast<TradeOpportunity>().ToArray();
            Assert.Equal(4,rows.Length);
            Assert.All(rows,row=>{
                Assert.Equal(20d,row.DailyVolume);
                Assert.Equal(listing?2d:1d,row.EstimatedDays);
            });
        }
        finally{folder.Delete(true);}
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RouteHistorySeparatesRetryAttemptsFromPendingProducts(bool limited)=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        const int from=10000002,to=10000043;
        var api=IsolateModules(s,0);
        s.Db.ReplaceSdeData("test",[new(1,25,"测试","Test")],[new(1,1,"T1","",2,2,true,1)],[],[]);
        s.Db.ReplaceHubOrders(from,1,[new(from,1,1,false,100,40,1)]);
        s.Db.ReplaceHubOrders(to,1,[new(to,1,1,true,200,20,1)]);
        var page=new TradeView(s,new Host());
        Field<ComboBox>(page,"_destCombo").SelectedItem=AppConfig.Hubs[to];
        var status=Field<TextBlock>(page,"_historyText");
        int calls=0;
        api.Override=req=>{
            if(++calls==1)
            {
                var response=new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter=new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(limited?301:1));
                return response;
            }
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("[]")};
        };
        await (Task)typeof(TradeView).GetMethod("RunScanAsync",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(page,null)!;
        Assert.Equal(limited?1:2,calls);
        Assert.Contains(limited?"限流":"已补齐 1/1",status.Text);
        Assert.Contains(limited?"仍需补齐 1":"队列剩余 0",status.Text);
        Assert.Contains(limited?"重试 0":"重试 1",status.Text);
        Assert.Contains(limited?"已保存 0":"已保存 1",status.Text);
        Assert.Equal(limited?1:0,s.Trade.Scan(from,to,new()).PendingListingHistory.Count);
        Assert.True(Field<Button>(page,"_scanButton").IsEnabled);
    }));

    [Fact]
    public Task QueuedHistorySkipsNewlyConfirmedItemsAndResumesOnlyFailures()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        const int from=10000002,to=10000043;
        var api=IsolateModules(s,1);
        int[] ids=[1,2,3,4];
        s.Db.ReplaceSdeData("test",[new(1,25,"测试","Test")],
            ids.Select(i=>new SdeTypeRecord(i,1,$"T{i}","",2,2,true,1)).ToArray(),[],[]);
        s.Db.ReplaceHubOrders(from,1,ids.Select(i=>new HubOrderRow(from,i,i,false,100,400,1)).ToArray());
        s.Db.ReplaceHubOrders(to,1,ids.Select(i=>new HubOrderRow(to,i,i,false,200,50,1)).ToArray());
        var shell=new MainWindow(s){SuppressStartupAutomation=true};
        var view=new TradeView(s,shell);
        Field<ComboBox>(view,"_destCombo").SelectedItem=AppConfig.Hubs[to];
        Field<RadioButton>(view,"_listingRadio").IsChecked=true;
        var status=Field<TextBlock>(view,"_historyText");
        var date=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var requests=new System.Collections.Concurrent.ConcurrentQueue<int>();
        bool fail=true;
        api.Override=req=>{
            requests.Enqueue(int.Parse(System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query)["type_id"]!));
            var body=fail?"[":JsonSerializer.Serialize(new[]{new{date,average=200,volume=600}});
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body)};
        };
        Task Run()=>(Task)typeof(TradeView).GetMethod("RunScanAsync",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(view,null)!;
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first=shell.RunReadAsync("同星域任务",(_,ct)=>release.Task.WaitAsync(ct),resourceKey:$"route-history:{to}");
        try
        {
            var cancelled=Run();
            await WaitUntil(()=>shell.TaskLabel.Text.StartsWith("排队中"),"等待同星域任务");
            s.Db.UpsertMarketHistory(to,4,[],now,now+600,confirmedEmpty:true);
            shell.CancelTaskButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await cancelled.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("已停止",status.Text);
            Assert.Contains("仍需补齐 3",status.Text);
            Assert.Empty(requests);

            var next=Run();
            await WaitUntil(()=>shell.TaskLabel.Text.StartsWith("排队中"),"等待恢复");
            s.Db.UpsertMarketHistory(to,1,[new(to,1,date,200,210,190,1,300)],now,now+600);
            s.Db.UpsertMarketHistory(to,2,[],now,now+600,confirmedEmpty:true);
            s.Db.UpsertMarketHistory(from,3,[],now,now+600,confirmedEmpty:true);
            release.SetResult();
            await next;
            Assert.Equal(new[]{3},requests.ToArray());
            Assert.Contains("复用 2",status.Text);
            Assert.Contains("仍需补齐 1",status.Text);
            var grid=Field<DataGrid>(view,"_grid");
            Assert.Equal(10d,grid.Items.Cast<TradeOpportunity>().Single(x=>x.TypeId==1).DailyVolume);
            fail=false;
            await Run();
            Assert.Equal(new[]{3,3},requests.ToArray());
            Assert.Contains("已补齐",status.Text);
            Assert.Equal(20d,grid.Items.Cast<TradeOpportunity>().Single(x=>x.TypeId==3).DailyVolume);
        }
        finally
        {
            release.TrySetResult();
            await first;
            shell.Close();
        }
    }));

    [Fact]
    public Task InstantScanFillsOnlyViableMatchesBeforeVolumeFiltersAndReusesVerifiedHistory()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        const int from=10000002,to=10000043;
        var api=IsolateModules(s,1);
        int[] ids=[1,2,3,4,5];
        s.Db.ReplaceSdeData("test",[new(1,25,"测试","Test")],
            ids.Select(i=>new SdeTypeRecord(i,1,$"T{i}","",2,2,true,1)).ToArray(),[],[]);
        s.Db.ReplaceHubOrders(from,1,ids.Select(i=>new HubOrderRow(from,i,i,false,100,40,1)).ToArray());
        s.Db.ReplaceHubOrders(to,1,ids.Select(i=>new HubOrderRow(to,i,i,true,i==5?80:200,20,1)).ToArray());
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var date=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
        s.Db.UpsertMarketHistory(to,2,[new(to,2,date,200,210,190,1,300)],now-60,now-30);
        s.Db.UpsertMarketHistory(to,3,[new(to,3,date,200,210,190,1,300)],now,now+600);
        bool fail=true;
        var requests=new System.Collections.Concurrent.ConcurrentQueue<int>();
        api.Override=req=>{
            Assert.EndsWith("/markets/10000043/history/",req.RequestUri!.AbsolutePath);
            int id=int.Parse(System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["type_id"]!);
            requests.Enqueue(id);
            var body=id==4?"[]":id==2 && fail?"[":JsonSerializer.Serialize(new[]{new{date,average=200,volume=600}});
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body)};
        };
        var view=new TradeView(s,new Host());
        Field<ComboBox>(view,"_destCombo").SelectedItem=AppConfig.Hubs[to];
        var grid=Field<DataGrid>(view,"_grid");
        Task Run(string name="RunScanAsync")=>(Task)typeof(TradeView).GetMethod(name,System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(view,null)!;
        TradeOpportunity Row(int id)=>grid.Items.Cast<TradeOpportunity>().Single(r=>r.TypeId==id);
        Field<TextBox>(view,"_minDailyBox").Text="1";
        await Run();
        Assert.Equal(new[]{1,2,4},requests.Order());
        Assert.Equal(20d,Row(1).DailyVolume);
        Assert.Equal(1d,Row(1).EstimatedDays);
        Assert.Equal(10d,Row(3).DailyVolume);
        Assert.Contains("未取得 1",Field<TextBlock>(view,"_historyText").Text);
        Assert.Contains("历史过期",Row(2).Note);
        grid.SelectedItem=Row(2);
        fail=false;
        await Run("FetchSelectedHistoryAsync");
        Assert.Equal(1d,Row(2).EstimatedDays);
        Assert.Same(Row(2),grid.SelectedItem);
        Field<TextBox>(view,"_minDailyBox").Text="0";
        await Run();
        Assert.Equal(4,requests.Count);
        Assert.Equal(4,grid.Items.Count);
        Assert.Equal(0d,Row(4).DailyVolume);
        Assert.Null(Row(4).EstimatedDays);
        Assert.Contains("近30天无成交",Row(4).Note);
        Assert.True(Row(4).CanLoad(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    }));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ListingScanSeparatesSingleUnitPreviewsFromLoadableOrdersAndRefreshesInBatches(bool inactiveWindow)=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        const int forge=10000002,amarr=10000043;
        var api=IsolateModules(s,1);
        var ids=Enumerable.Range(1,27).ToArray();
        s.Db.ReplaceSdeData("test",[new(1,25,"测试","Test")],
            ids.Select(i=>new SdeTypeRecord(i,1,$"T{i}","",2,2,true,1)).ToArray(),[],[]);
        s.Db.ReplaceHubOrders(forge,1,ids.Take(26).Select(i=>new HubOrderRow(forge,i,i,false,100,400,1)).ToArray());
        s.Db.ReplaceHubOrders(amarr,1,ids.Select(i=>new HubOrderRow(amarr,i,i,false,i==26?90:200,50,1)).ToArray());
        var p=new TradeParams{ListingMode=true,SalesTaxPercent=5,BrokerFeePercent=1,FreightPerM3=2,SlippagePercent=0};
        var before=s.Trade.Scan(forge,amarr,p);
        Assert.Empty(before.Opportunities);
        Assert.Equal(25,before.ListingPreviews.Count);
        Assert.Equal(Enumerable.Range(1,26),before.PendingListingHistory);
        var first=before.ListingPreviews[0];
        Assert.Equal(1,first.Quantity);
        Assert.Equal(84,first.NetProfit);
        Assert.Null(first.DailyVolume);
        Assert.Null(first.EstimatedDays);
        Assert.Empty(TradeEngine.BuildManifest(before.ListingPreviews,p,ManifestStrategy.ProfitFirst));
        Assert.Empty(s.Trade.Scan(forge,amarr,p with {MinDailyVolume=1}).ListingPreviews);
        Assert.Empty(s.Trade.Scan(forge,amarr,p with {MaxSellDays=2}).ListingPreviews);
        Assert.Empty(s.Trade.Scan(forge,amarr,p with {LegacyListingCompatibility=true}).ListingPreviews);

        var view=new TradeView(s,new Host());
        Field<ComboBox>(view,"_originCombo").SelectedItem=AppConfig.Hubs[forge];
        Field<ComboBox>(view,"_destCombo").SelectedItem=AppConfig.Hubs[amarr];
        Field<RadioButton>(view,"_listingRadio").IsChecked=true;
        var grid=Field<DataGrid>(view,"_grid");
        var requests=new System.Collections.Concurrent.ConcurrentQueue<int>();
        var date=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
        bool fail=true;
        api.Override=req=>{
            Assert.EndsWith("/markets/10000043/history/",req.RequestUri!.AbsolutePath);
            var id=int.Parse(System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["type_id"]!);
            requests.Enqueue(id);
            string body=fail && id==1?"[":id==26?"[]":JsonSerializer.Serialize(new[]{new{date,average=200,volume=id==2?10:300}});
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body)};
        };
        Task Run(string name)=>(Task)typeof(TradeView).GetMethod(name,System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(view,null)!;
        var window=inactiveWindow ? new Window { Content=view,Left=-32000,Top=-32000,ShowInTaskbar=false,ShowActivated=false,Opacity=0 } : null;
        window?.Show();
        var status=Field<TextBlock>(view,"_historyText");
        try
        {
            var running=Run("RunScanAsync");
            await WaitUntil(()=>status.Text.Contains("剩余 25 "),"首条成交历史和剩余数量");
            Assert.False(Field<Button>(view,"_scanButton").IsEnabled);
            Assert.Equal(inactiveWindow,grid.IsVisible);
            Assert.False(window?.IsActive==true);
            grid.SelectedItem=grid.Items.Cast<TradeOpportunity>().Single(r=>r.TypeId==3);
            var source=DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty,typeof(DataGrid))!;
            int binds=0;
            void Bound(object? sender,EventArgs e)=>binds++;
            source.AddValueChanged(grid,Bound);
            await Run("RunScanAsync");
            await running;
            source.RemoveValueChanged(grid,Bound);
            Assert.Equal(1,binds);
        }
        finally {window?.Close();}
        var selected=Assert.IsType<TradeOpportunity>(grid.SelectedItem);
        Assert.Equal(3,selected.TypeId);
        Assert.False(selected.IsListingPreview);
        Assert.Contains("T3",Field<TextBlock>(view,"_detailBar").Text);
        Assert.True(Field<Button>(view,"_scanButton").IsEnabled);
        Assert.Contains("26/26",status.Text);
        Assert.Contains("剩余 0",status.Text);
        Assert.Contains("暂无成交记录 1",status.Text);
        Assert.Contains("未取得 1",status.Text);
        Assert.Equal(Enumerable.Range(1,26),requests.Order());
        Assert.Equal(24,grid.Items.Count);
        view.SortRows(grid.Columns[1]);
        var rows=grid.Items.Cast<TradeOpportunity>().ToArray();
        Assert.Equal(23,rows.Count(r=>!r.IsListingPreview));
        Assert.True(rows[^1].IsListingPreview);
        Assert.DoesNotContain(rows,r=>r.TypeId==2);
        var manifest=TradeEngine.BuildManifest(rows,p with {Cargo=20_000},ManifestStrategy.ProfitFirst);
        Assert.Equal(Enumerable.Range(3,23),manifest.Select(m=>m.TypeId).Order());
        fail=false;
        grid.SelectedItem=rows.Single(r=>r.TypeId==1);
        await Run("FetchSelectedHistoryAsync");
        Assert.Equal(27,requests.Count);
        Assert.False(grid.Items.Cast<TradeOpportunity>().Single(r=>r.TypeId==1).IsListingPreview);
        Assert.Equal(1,Assert.IsType<TradeOpportunity>(grid.SelectedItem).TypeId);
        await Run("RunScanAsync");
        await Run("RunScanAsync");
        Assert.Equal(27,requests.Count);
        Assert.All(grid.Items.Cast<TradeOpportunity>(),row=>Assert.Equal(10d,row.DailyVolume));
        Assert.Equal(Visibility.Collapsed,status.Visibility);
        s.Db.ReplaceHubOrders(forge,1,ids.Select(i=>new HubOrderRow(forge,i,i,false,10,400,1)).ToArray());
        var changed=Run("RunScanAsync");
        await WaitUntil(()=>status.Visibility==Visibility.Visible,"取消前进入历史队列");
        Field<TextBox>(view,"_queryBox").Text="different";
        await changed;
        Assert.Empty(grid.Items);
        Assert.True(Field<Button>(view,"_scanButton").IsEnabled);
        Assert.Equal(Visibility.Collapsed,status.Visibility);
    }));

    [Fact]
    public Task ValeRouteUsesOnlyTheActivePilotsCentralStationInBothDirections()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        const long central=RegionalMarket.CentralStation;
        const int vale=RegionalMarket.Vale,forge=RegionalMarket.Forge;
        var api=IsolateModules(s,2);
        s.Db.ReplaceSdeData("test",[new(1,25,"测试","Test")],[new(81350,1,"克尔序列器","Test",1,1,true,5)],[],[]);
        var host=new Host{ActiveCharacterId=1};
        var view=new TradeView(s,host);
        var from=Field<ComboBox>(view,"_originCombo");
        var to=Field<ComboBox>(view,"_destCombo");
        Assert.Equal(AppConfig.Hubs[forge],from.SelectedItem);
        Assert.Equal(TradeEngine.ValeHub,to.SelectedItem);
        var grid=Field<DataGrid>(view,"_grid");
        var sync=Field<Button>(view,"_syncRoute");
        var status=Field<TextBlock>(view,"_syncText");
        using var releaseJita=new ManualResetEventSlim();
        Task Run(string name)=>(Task)typeof(TradeView).GetMethod(name,System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(view,null)!;
        RegionalOrder Row(long id,long station,bool buy,decimal price,long qty)=>new(id,81350,station,0,buy,price,qty,1,"station",DateTimeOffset.UtcNow,90);
        int rounds=0;
        api.Override=req=>{
            var path=req.RequestUri!.AbsolutePath;
            if(path.EndsWith("/markets/10000003/history/") || path.EndsWith("/markets/10000002/history/"))
                return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("[]")};
            bool building=path.EndsWith("/markets/structures/"+central+"/");
            if(!building && !path.EndsWith("/markets/10000002/orders/"))throw new InvalidOperationException(path);
            if(!building && !releaseJita.Wait(TimeSpan.FromSeconds(8)))throw new TimeoutException();
            int page=int.Parse(System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["page"]!);
            if(building && page==1)Interlocked.Increment(ref rounds);
            RegionalOrder[] rows=!building?[Row(1,60003760,false,10,20),Row(2,60003760,true,9000,10)]:
                page==1?[Row(3,central,false,5000,14099)]:
                page==2?[Row(rounds==1?3:4,central,true,51.01m,662469)]:
                page==3?[Row(5,central,true,51,62743)]:[Row(6,central,false,100000000,1)];
            var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(rows))};
            response.Headers.Add("X-Pages",building?"4":"1");
            return response;
        };
        try
        {
            for(int i=0;i<6;i++)sync.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(sync.IsEnabled);
            Assert.False(Field<Button>(view,"_scanButton").IsEnabled);
            await WaitUntil(()=>status.Text.Contains("4-HWWF 已保存") && api.Paths.Any(p=>p.EndsWith("/markets/10000002/orders/")),"两站分别读取进度");
            Assert.Contains("吉他",status.Text);
            Assert.Single(api.Paths,p=>p.EndsWith("/markets/10000002/orders/"));
        }
        finally{releaseJita.Set();}
        await WaitUntil(()=>sync.IsEnabled && Field<Button>(view,"_scanButton").IsEnabled && grid.Items.Count==1,"同步完成后自动扫描");
        Assert.Contains("吉他 2 单",status.Text);
        Assert.Contains("静寂谷 4 单",status.Text);
        Assert.Equal(2,rounds);
        var go=Assert.Single(grid.Items.Cast<TradeOpportunity>());
        Assert.Equal(51.01,go.AvgBid);
        Assert.Equal(20,go.Quantity);
        Assert.Equal(0d,go.DailyVolume);
        Assert.Null(go.EstimatedDays);
        Assert.Contains("近30天无成交",go.Note);
        Assert.False(s.Db.GetHubSyncInfos().ContainsKey(vale));
        var snap=Field<RegionalBook>(view,"_central");
        var depth=s.Trade.ReadMarketDepth(81350,forge,vale,central:snap);
        Assert.Equal(5000,depth.Destination.Asks[0].Price);
        Assert.Equal(51.01,depth.Destination.Bids[0].Price);
        var expired=DateTimeOffset.UtcNow.ToUnixTimeSeconds()-60;
        s.Db.UpsertMarketHistory(vale,81350,[],expired,expired+30,confirmedEmpty:true);
        Field<RadioButton>(view,"_listingRadio").IsChecked=true;
        api.Override=req=>{
            Assert.EndsWith("/markets/10000003/history/",req.RequestUri!.AbsolutePath);
            Assert.Contains("type_id=81350",req.RequestUri.Query);
            var date=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new[]{new{date,average=5000,volume=60}}))};
        };
        await Run("RunScanAsync");
        var listing=Assert.Single(grid.Items.Cast<TradeOpportunity>());
        Assert.False(listing.IsListingPreview);
        Assert.Equal(5000,listing.AvgBid);
        Assert.Equal(2d,listing.DailyVolume);
        Assert.Equal(10d,listing.EstimatedDays);
        var requestsBeforeSwitch=api.Paths.Count;
        var page=new Window{Content=view,ShowInTaskbar=false,ShowActivated=false,Opacity=0,Width=940};
        var detached=new Window{ShowInTaskbar=false,ShowActivated=false,Opacity=0,Width=860};
        try
        {
            page.Show();
            detached.Show();
            var replay=Field<CheckBox>(view,"_staleCheck");
            Assert.Equal("允许过期回放",replay.Content);
            Assert.Same(Field<Button>(view,"_scanButton").Parent,replay.Parent);
            Assert.True(replay.IsVisible);
            grid.SelectedIndex=0;
            page.Content=new TextBlock();
            await WaitUntil(()=>!view.IsLoaded,"切换模块");
            detached.Content=view;
            await WaitUntil(()=>view.IsLoaded,"切至独立窗口");
            Assert.Same(listing,grid.SelectedItem);
            detached.Content=null;
            await WaitUntil(()=>!view.IsLoaded,"收回独立窗口");
            page.Content=view;
            await WaitUntil(()=>view.IsLoaded,"返回挂单页面");
            Assert.Same(listing,Assert.Single(grid.Items.Cast<TradeOpportunity>()));
            Assert.Equal(requestsBeforeSwitch,api.Paths.Count);
        }
        finally{detached.Close();page.Close();}
        Field<RadioButton>(view,"_instantRadio").IsChecked=true;
        (from.SelectedItem,to.SelectedItem)=(to.SelectedItem,from.SelectedItem);
        api.Override=req=>{
            Assert.EndsWith("/markets/10000002/history/",req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("[]")};
        };
        await Run("RunScanAsync");
        var back=Assert.Single(grid.Items.Cast<TradeOpportunity>());
        Assert.Equal(5000,back.AvgAsk);
        Assert.Equal(10,back.Quantity);
        host.ActiveCharacterId=2;
        view.RefreshFees();
        Assert.Empty(grid.Items);
        await Run("RunScanAsync");
        Assert.Empty(grid.Items);
        Assert.Equal(2,rounds);
        api.Override=req=>new HttpResponseMessage(HttpStatusCode.Forbidden){Content=new StringContent("{}")};
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Run("SyncRouteAsync"));
        Assert.Contains("同步失败",status.Text);
        Assert.Contains("403",status.Text);
        Assert.True(sync.IsEnabled);
    }));
}
