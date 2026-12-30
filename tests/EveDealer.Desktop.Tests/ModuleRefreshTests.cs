using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using EveDealer.Core.Auth;
using EveDealer.Core.Configuration;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed partial class DashboardRefreshTests
{
    sealed class ModuleApi : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Paths=new();
        public Func<HttpRequestMessage,HttpResponseMessage>? Override;
        public string Implants="[101]";
        public string Structures="""[{"structure_id":100,"system_id":400,"type_id":34}]""";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var path=request.RequestUri!.AbsolutePath.Replace("/latest/","/");
            Paths.Enqueue(path);
            if(Override!=null)return Task.FromResult(Override(request));
            string json=path switch
            {
                "/corporations/999/structures/"=>Structures,
                "/corporations/999/wallets/"=>System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(1,7).Select(d=>new{division=d,balance=d})),
                "/corporations/999/divisions/"=>"""{"wallet":[{"division":3,"name":"测试"}]}""",
                "/corporations/999/projects"=>"""{"projects":[{"id":"00000000-0000-0000-0000-000000000005","name":"测试项目","state":"Active","progress":{"current":0,"desired":5}}]}""",
                "/corporations/999/projects/00000000-0000-0000-0000-000000000005"=>"""{"id":"00000000-0000-0000-0000-000000000005","details":{"career":"Enforcer"}}""",
                "/corporations/999/freelance-jobs"=>"""{"freelance_jobs":[]}""",
                "/corporations/999/"=>"""{"name":"Corp"}""",
                "/characters/1/" or "/characters/2/"=>"""{"corporation_id":999}""",
                _ when path.EndsWith("/skills/")=>"""{"total_sp":50,"skills":[{"skill_id":42,"active_skill_level":1,"trained_skill_level":1,"skillpoints_in_skill":50}]}""",
                _ when path.EndsWith("/implants/")=>Implants,
                _ when path.EndsWith("/wallet/")=>"123",
                _ when path.EndsWith("/location/")=>"""{"solar_system_id":30000142}""",
                _ when new[]{"attributes/","online/","ship/","roles/","clones/","fatigue/","mail/labels/"}.Any(path.EndsWith)=>"{}",
                _=>"[]"
            };
            var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(json)};
            response.Headers.Add("X-Pages","1");
            return Task.FromResult(response);
        }
    }

    static ModuleApi IsolateModules(DesktopServices s,int count)
    {
        var api=new ModuleApi();
        s.Esi.RawHttpClient.Dispose();
        typeof(EsiClient).GetField("_http",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(s.Esi,new HttpClient(api));
        foreach(int id in Enumerable.Range(1,count))
        {
            s.Characters.UpsertCharacter(new(id,"P"+id,999,"Corp",0,0,"[]",0,0,1));
            s.Db.SaveToken(new(id,"P"+id,string.Join(" ",AppConfig.LoginScopes),TokenProtector.Protect("test"),
                TokenProtector.Protect("fixture-"+id),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
        }
        return api;
    }

    static async Task PressRefresh(Button button)
    {
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntil(()=>button.IsEnabled,"完成刷新");
    }

    [Fact]
    public Task StartupWithTwoSignedInPilotsReadsPublicDataOnly()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var api=IsolateModules(s,2);
        var shell=new MainWindow(s);
        try
        {
            Assert.True(await shell.TryRunStartupMarketSyncAsync());
            Assert.NotEmpty(api.Paths);
            // Public affiliation checks gate restricted intel without writing any character profile.
            Assert.All(api.Paths,p=>Assert.True(p=="/characters/affiliation/" || p.StartsWith("/markets/") || p.StartsWith("/static-data/"),p));
            Assert.Equal(1,Assert.Single(s.Characters.ListCharacters(1)).UpdatedAtUnix);
            Assert.Empty(s.Characters.GetSkills(1));
        }
        finally {shell.Close();}
    }));

    [Fact]
    public Task CorpDashboardResolvesFuelJobsAndMoonsFromLocalSnapshots()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var api=IsolateModules(s,3);
        s.Characters.UpsertCharacter(new(3,"P3",998,"Other",0,0,"[]",0,0,1));
        using(var db=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False"))
        {
            db.Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="""
                INSERT OR REPLACE INTO sde_solar_systems VALUES(30000259,10000003,'','A8A-JN',0);
                INSERT OR REPLACE INTO sde_landmarks(system_id,object_id,kind,planet,moon,x,y,z)
                    VALUES(30000259,40016269,'moon',6,5,0,0,0);
                INSERT OR REPLACE INTO sde_types(type_id,group_id,name_zh,name_en,volume,packaged_volume,published)
                    VALUES(35825,1404,'莱塔卢','',1,1,1),(45550,1415,'屹立三岛研究实验室','',1,1,1),(35891,1415,'普通','',1,1,1);
                INSERT OR REPLACE INTO sde_industry_attributes(type_id,fuel_hour,fuel_online,fuel_bonus)
                    VALUES(35825,null,null,-25),(45550,10,720,null),(35891,12,864,null);
                INSERT OR REPLACE INTO market_prices VALUES(4051,10,10,1),(81143,2,2,1);
                """;
            cmd.ExecuteNonQuery();
        }
        s.Characters.ReplaceAssets(999,"corporation",[
            new(999,"corporation",9,45550,1000000000001,"item","ServiceSlot0",1,true,false),
            new(999,"corporation",10,35891,1000000000001,"item","CorpSAG1",1,false,false)],
            DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),viewer:1);
        api.Override=request=>{
            var body=request.RequestUri!.AbsolutePath.Replace("/latest/","/") switch
            {
                "/corporations/999/structures/" => """
                    [{"structure_id":1000000000001,"name":"Lab","type_id":35825,"system_id":30000259,"state":"shield_vulnerable","services":[{"name":"Research","state":"online"}]},
                     {"structure_id":1000000000002,"name":"Miner","type_id":81826,"system_id":30000259,"services":[{"name":"Moon Drilling","state":"online"}]}]
                    """,
                "/corporations/999/industry/jobs/" => System.Text.Json.JsonSerializer.Serialize(
                    Enumerable.Range(1,91).Select(id=>new{job_id=id,activity_id=1,facility_id=1000000000001L,
                        runs=id==91?2:1,status=id==91?"active":"delivered",
                        end_date=id==91?"2099-10-01T00:00:00Z":"2020-10-01T00:00:00Z"})),
                "/corporation/999/mining/extractions/" => """[{"structure_id":1000000000002,"moon_id":40016269,"chunk_arrival_time":"2099-10-01T00:00:00Z"}]""",
                "/corporation/999/mining/observers/" => """[{"observer_id":1000000000003,"observer_type":"structure"}]""",
                "/corporation/999/mining/observers/1000000000003/" => """[{"character_id":2100000012,"type_id":34,"quantity":5,"last_updated":"2026-12-01"}]""",
                "/universe/names/" => """[{"id":2100000012,"name":"Miner Pilot","category":"character"}]""",
                "/universe/structures/1000000000003/" => """{"solar_system_id":30000259,"name":"Observer"}""",
                _=>throw new InvalidOperationException("Unexpected module")
            };
            var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body)};
            response.Headers.Add("X-Pages","1");
            return response;
        };
        var view=new CorpDirectorView(s,new Host());
        var window=new Window{Content=view,ShowInTaskbar=false,ShowActivated=false,Opacity=0};
        try
        {
            window.Show();
            var tabs=((Grid)view.Content).Children.OfType<TabControl>().Single();
            var refresh=Field<Button>(view,"_refreshCorpButton");
            object? Cell(string grid,string field,int index=0)
            {
                var row=Field<DataGrid>(view,grid).Items[index];
                return row.GetType().GetProperty(field)!.GetValue(row);
            }
            tabs.SelectedIndex=1;
            await PressRefresh(refresh);
            Assert.Equal("护盾可受攻击",Cell("_structureGrid","State"));
            Assert.Equal(180d,Cell("_structureGrid","FuelPerDay"));
            Assert.Contains("屹立三岛研究实验室",Field<TextBox>(view,"_structureDetailBox").Text);
            Assert.Equal(8400d,Cell("_structureGrid","CostPerDay",1));
            var viewers=Field<ComboBox>(view,"_viewerCombo");
            Assert.Equal(2,viewers.Items.Count);
            var requests=api.Paths.Count;
            viewers.SelectedIndex=1;
            Assert.Null(Cell("_structureGrid","FuelPerDay"));
            Assert.Contains("版本待确认",Field<TextBox>(view,"_structureDetailBox").Text);
            viewers.SelectedIndex=0;
            Assert.Equal(180d,Cell("_structureGrid","FuelPerDay"));
            Assert.Equal(requests,api.Paths.Count);
            tabs.SelectedIndex=0;
            await PressRefresh(refresh);
            Assert.Equal(1,Cell("_facilityGrid","Jobs"));
            Assert.Equal(91,Field<DataGrid>(view,"_jobGrid").Items.Count);
            Assert.Equal(2L,Cell("_facilityGrid","Runs"));
            Assert.Equal("已交付",Cell("_jobGrid","StatusLabel",1));
            Assert.Equal("—",Cell("_jobGrid","RemainingText",1));
            tabs.SelectedIndex=2;
            await PressRefresh(refresh);
            Assert.Equal("A8A-JN VI · 卫星 5",Cell("_miningExtractionGrid","MoonName"));
            Assert.Equal("Miner",Cell("_miningExtractionGrid","StructureName"));
            Assert.Equal("未提供",Cell("_miningExtractionGrid","ChunkSizeDisplay"));
            var text=Field<TextBox>(view,"_miningDetailBox").Text;
            Assert.Contains("A8A-JN / Observer",text);
            Assert.Contains("Miner Pilot",text);
            Assert.DoesNotContain("/universe/structures/1000000000002/",api.Paths);

            requests=api.Paths.Count;
            s.Db.SaveToken(s.Db.GetToken(2)! with {Scopes="publicData"});
            view.RefreshData();
            viewers.SelectedIndex=1;
            foreach(var name in new[]{"_facilityGrid","_jobGrid","_structureGrid","_miningExtractionGrid","_miningObserverGrid"})
                Assert.Empty(Field<DataGrid>(view,name).Items.Cast<object>());
            Assert.Empty(Field<TextBox>(view,"_structureDetailBox").Text);
            Assert.Empty(Field<TextBox>(view,"_miningDetailBox").Text);
            var metrics=Field<Panel>(view,"_metrics");
            Assert.Equal(4,metrics.Children.Count);
            Assert.All(metrics.Children.Cast<FrameworkElement>(),card=>Assert.Contains("未授权",card.ToolTip?.ToString()));
            viewers.SelectedIndex=0;
            Assert.Equal(91,Field<DataGrid>(view,"_jobGrid").Items.Count);
            Assert.Equal(2,Field<DataGrid>(view,"_structureGrid").Items.Count);
            Assert.Single(Field<DataGrid>(view,"_miningExtractionGrid").Items.Cast<object>());
            s.Db.DeleteToken(1);
            await WaitUntil(()=>Field<DataGrid>(view,"_jobGrid").Items.Count==0,"移除读取角色授权");
            Assert.Empty(Field<DataGrid>(view,"_structureGrid").Items.Cast<object>());
            Assert.Empty(Field<DataGrid>(view,"_miningExtractionGrid").Items.Cast<object>());
            Assert.All(metrics.Children.Cast<FrameworkElement>(),card=>Assert.Contains("未授权",card.ToolTip?.ToString()));
            Assert.Equal(requests,api.Paths.Count);
        }
        finally{window.Close();}
    }));

    [Fact]
    public Task InventoryRefreshUsesChosenOwnersAndOnlyTheirAssets()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var api=IsolateModules(s,3);
        s.Db.SaveToken(s.Db.GetToken(3)! with {Scopes="publicData"});
        s.Characters.UpsertCharacter(new(3,"P3",998,"Other",0,0,"[]",0,0,1));
        s.Characters.ReplaceAssets(998,"corporation",[new(998,"corporation",71,34,55,"station","CorpSAG1",4,false,false)]);
        s.Characters.ReplaceAssets(3,"character",[new(3,"character",61,34,55,"station","Hangar",7,false,false)]);
        var host=new Host{ActiveCharacterId=1};
        var view=new InventoryView(s,host);
        view.RefreshData();
        var button=Field<Button>(view,"_refreshEsiButton");
        var box=Field<ComboBox>(view,"_scopeCombo");
        async Task Check(string key,params string[] expected)
        {
            box.SelectedItem=box.Items.Cast<ScopeOption>().Single(x=>x.Key==key);
            api.Paths.Clear();
            await PressRefresh(button);
            Assert.Equal(expected.Order(),api.Paths.Order());
        }
        const string a="/characters/1/assets/", b="/characters/2/assets/", c="/corporations/999/assets/", d="/corporations/999/divisions/";
        await Check("char:2",b);
        await Check("character",a,b);
        await Check("corporation",c,d);
        await Check("all",a,b,c,d);
        Assert.Equal(7,Assert.Single(s.Characters.GetAssets(3,"character")).Quantity);
        Assert.DoesNotContain((3L,"assets.failed"),s.Characters.SnapshotTimes().Keys);
        Assert.DoesNotContain((998L,"corp.assets.failed"),s.Characters.SnapshotTimes().Keys);
        Assert.Equal(4,Assert.Single(s.Characters.GetAssets(998,"corporation")).Quantity);
        s.Characters.ReplaceAssets(2,"character",[new(2,"character",62,34,55,"station","Hangar",13,false,false)]);
        api.Override=req=>{
            var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(
                req.RequestUri!.AbsolutePath.EndsWith("/2/assets/") ? "[" : "[]")};
            response.Headers.Add("X-Pages","1");
            return response;
        };
        await Check("character",a,b);
        var (rows,stamps)=s.Characters.GetAssetSnapshot(null,"character");
        Assert.Equal(13,rows.Single(r=>r.OwnerId==2).Quantity);
        Assert.True(stamps.Single(r=>r.OwnerId==2).Failed);
        Assert.False(stamps.Single(r=>r.OwnerId==1).Failed);
        api.Override=null;
        await Check("char:2",b);
        var recovered=s.Characters.GetAssetSnapshot(2,"character");
        Assert.Empty(recovered.Rows);
        Assert.False(Assert.Single(recovered.Stamps).Failed);
    }));

    [Theory]
    [InlineData("industry_jobs",true)]
    [InlineData("assets",true)]
    [InlineData("blueprints",true)]
    [InlineData("inventory",true)]
    [InlineData("industry_jobs",false)]
    [InlineData("assets",false)]
    [InlineData("blueprints",false)]
    [InlineData("inventory",false)]
    public Task ScopeFailureClearsStaleDetailsAndRecoversAfterRetry(string module,bool switching)=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var api=IsolateModules(s,2);
        s.Characters.ReplaceIndustryJobs(1,"character",[new(1,"character",1,1,1,1,1,1,100,500,2,12345,"active",600,
            DateTimeOffset.UtcNow.ToString("O"),DateTimeOffset.UtcNow.AddMinutes(6).ToString("O"))]);
        s.Characters.ReplaceAssets(1,"character",[new(1,"character",11,34,55,"station","Hangar",17,false,false)]);
        s.Characters.ReplaceBlueprints(1,"character",[new(1,"character",12,691,55,"Hangar",-2,20,10,3)]);
        var host=new Host{ActiveCharacterId=1};
        UserControl page=module switch {
            "assets"=>new AssetsLocationView(s,host),
            "blueprints"=>new HoldingsView(s,host),
            "inventory"=>new InventoryView(s,host),
            _=>new IndustryJobsView(s,host)
        };
        bool local=page is AssetsLocationView or HoldingsView;
        var grid=Field<DataGrid>(page,"_grid");
        var scope=Field<ComboBox>(page,local?"_ownerFilterCombo":"_scopeCombo");
        var status=Field<TextBlock>(page,local?"_statusText":"_hintText");
        async Task Read(bool change)
        {
            switch(page)
            {
                case AssetsLocationView p: if(change)p.SelectActive();else p.RefreshData();break;
                case HoldingsView p: if(change)p.SelectActive();else p.RefreshData();break;
                case InventoryView p: if(change)p.SelectActive();else p.RefreshData();break;
                case IndustryJobsView p: if(change)p.SelectActive();else p.RefreshData();break;
            }
            if(local)await WaitUntil(()=>!Field<bool>(page,"_isLoading"),module);
        }
        await Read(false);
        Assert.Single(grid.Items.Cast<object>());
        grid.SelectedIndex=0;
        void CheckActions(bool enabled)
        {
            if(local)Assert.Equal(enabled,Field<Button>(page,"_btnCopyPlace").IsEnabled);
            if(page is HoldingsView)Assert.Equal(enabled,Field<Button>(page,"_btnPlan").IsEnabled);
        }
        CheckActions(true);
        using var db=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False");
        db.Open();
        using var cmd=db.CreateCommand();
        var table=switching?"characters":module=="inventory"?"assets":module;
        cmd.CommandText=$"ALTER TABLE {table} RENAME TO unavailable";
        cmd.ExecuteNonQuery();
        try
        {
            if(switching)host.ActiveCharacterId=2;
            await Read(switching);
            Assert.Empty(grid.Items);
            Assert.Null(grid.SelectedItem);
            CheckActions(false);
            if(switching)Assert.Empty(scope.Items);
            if(page is IndustryJobsView)
            {
                foreach(var key in new[]{"_summaryCostText","_summaryCountText","_summaryActivityText","_summaryEndText"})
                    Assert.Empty(Field<TextBlock>(page,key).Text);
                Field<ComboBox>(page,"_statusCombo").SelectedIndex=1;
            }
            if(local)
            {
                Assert.Null(status.ToolTip);
                Field<Button>(page,"_btnFilter").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.DoesNotContain("没有匹配",Field<TextBlock>(page,"_summaryText").Text);
            }
            if(page is InventoryView)Assert.Empty(Field<DataGrid>(page,"_parts").Items);
            Assert.Contains("失败",status.Text);
            Assert.DoesNotContain("SQLite",status.Text);
        }
        finally
        {
            cmd.CommandText=$"ALTER TABLE unavailable RENAME TO {table}";
            cmd.ExecuteNonQuery();
        }
        await Read(false);
        Assert.Equal(switching?"char:2":"char:1",Assert.IsType<ScopeOption>(scope.SelectedItem).Key);
        Assert.DoesNotContain("失败",status.Text);
        Assert.Equal(switching?0:1,grid.Items.Count);
        host.ActiveCharacterId=1;
        await Read(true);
        Assert.Single(grid.Items.Cast<object>());
        grid.SelectedIndex=0;
        CheckActions(true);
        Assert.Empty(api.Paths);
    }));

    [Fact]
    public Task ScopeSwitchDuringReadsKeepsOnlyLastPilot()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var api=IsolateModules(s,2);
        foreach(int id in new[]{1,2})
        {
            s.Characters.ReplaceAssets(id,"character",[new(id,"character",id+10,34,55,"station","Hangar",10*id,false,false)]);
            s.Characters.ReplaceBlueprints(id,"character",[new(id,"character",id+20,691,55,"Hangar",-2,20,10,3)]);
        }
        var host=new Host{ActiveCharacterId=1};
        var inv=new InventoryView(s,host);
        var loc=new AssetsLocationView(s,host);
        var bp=new HoldingsView(s,host);
        var gate=Field<System.Threading.SemaphoreSlim>(inv,"_inventoryGate");
        await gate.WaitAsync();
        try
        {
            inv.RefreshData();
            loc.RefreshData();
            bp.RefreshData();
            foreach(int id in new[]{2,1,2})
            {
                host.ActiveCharacterId=id;
                inv.SelectActive();
                loc.SelectActive();
                bp.SelectActive();
            }
            loc.RefreshData();
            bp.RefreshData();
        }
        finally{gate.Release();}
        await WaitUntil(()=>!Field<bool>(loc,"_isLoading") && !Field<bool>(bp,"_isLoading") &&
            Field<string?>(inv,"_loadedScope")=="char:2","切换归属后等待最后一次读取");
        Assert.Equal(20,Assert.Single(Field<DataGrid>(inv,"_grid").Items.Cast<InventoryView.InventoryRowVm>()).Quantity);
        Assert.Equal(2,Assert.Single(Field<DataGrid>(loc,"_grid").Items.Cast<AssetsLocationView.AssetLocationRow>()).OwnerId);
        Assert.Equal(2,Assert.Single(Field<DataGrid>(bp,"_grid").Items.Cast<HoldingsView.BlueprintHoldingRow>()).OwnerId);
        Assert.Empty(api.Paths);
    }));

    [Fact]
    public Task IndustryMissingScopeDoesNotKeepTotals()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        var page=new IndustryJobsView(s,new Host());
        page.RefreshData();
        var scope=Field<ComboBox>(page,"_scopeCombo");
        var cost=Field<TextBlock>(page,"_summaryCostText");
        Assert.NotEmpty(cost.Text);
        scope.SelectedIndex=-1;
        Assert.Empty(cost.Text);
        Assert.Contains("请选择归属",Field<TextBlock>(page,"_hintText").Text);
        scope.SelectedIndex=0;
        Assert.NotEmpty(cost.Text);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task JobRefreshDoesNotReadOtherPilotModules()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var api=IsolateModules(s,2);
        var jobs=new IndustryJobsView(s,new Host{ActiveCharacterId=1});
        jobs.RefreshData();
        var box=Field<ComboBox>(jobs,"_scopeCombo");
        var button=Field<Button>(jobs,"_refreshEsiButton");
        box.SelectedItem=box.Items.Cast<ScopeOption>().Single(x=>x.Key=="char:2");
        await PressRefresh(button);
        Assert.Equal("/characters/2/industry/jobs/",Assert.Single(api.Paths));
        api.Paths.Clear();
        box.SelectedItem=box.Items.Cast<ScopeOption>().Single(x=>x.Key=="character");
        await PressRefresh(button);
        Assert.Equal(new[]{"/characters/1/industry/jobs/","/characters/2/industry/jobs/"},api.Paths.Order());
    }));

    [Fact]
    public Task AssetStatusKeysIncludeOwnerKindAndNeverBorrowTheOtherSnapshot()=>RunOnSta(()=>WithDashboard((_,s)=>
    {
        s.Characters.ReplaceAssets(11,"character",[new(11,"character",21,34,55,"station","Hangar",2,false,false)]);
        s.Characters.ReplaceAssets(11,"corporation",[new(11,"corporation",22,34,55,"station","CorpSAG1",5,false,false)]);
        s.Characters.MarkAssetFailure(11);
        var (rows,stamps)=s.Characters.GetAssetSnapshot(11);
        Assert.Equal(2,stamps.Count);
        Assert.Equal(7,rows.Sum(r=>r.Quantity));
        Assert.True(stamps.Single(r=>r.Kind=="character").Failed);
        Assert.False(stamps.Single(r=>r.Kind=="corporation").Failed);
        var corp=s.Characters.GetAssetSnapshot(11,"corporation");
        Assert.Equal(5,Assert.Single(corp.Rows).Quantity);
        Assert.Equal("corporation",Assert.Single(corp.Stamps).Kind);
        return Task.CompletedTask;
    }));

    [Fact]
    public Task AssetViewsShareOwnerTimesAndDistinguishRetainedStockFromEmpty()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var api=IsolateModules(s,2);
        s.Characters.ReplaceAssets(1,"character",[new(1,"character",11,34,55,"station","Hangar",17,false,false)]);
        s.Characters.MarkAssetFailure(1,true);
        s.Characters.ReplaceAssets(2,"character",[]);
        s.Characters.ReplaceAssets(999,"corporation",[new(999,"corporation",12,34,56,"station","CorpSAG1",6,false,false)],incomplete:true);
        var host=new Host{ActiveCharacterId=1};
        var inv=new InventoryView(s,host);
        var loc=new AssetsLocationView(s,host);
        inv.RefreshData();
        loc.RefreshData();
        await WaitUntil(()=>!Field<bool>(loc,"_isLoading"),"读取位置");
        void Check(string status,long amount)
        {
            Assert.Contains(status,Field<TextBlock>(inv,"_hintText").Text);
            Assert.Contains(status,Field<TextBlock>(loc,"_statusText").Text);
            Assert.Equal(amount,Field<DataGrid>(inv,"_grid").Items.Cast<InventoryView.InventoryRowVm>().Sum(r=>r.Quantity));
            Assert.Equal(amount,Field<DataGrid>(loc,"_grid").Items.Cast<AssetsLocationView.AssetLocationRow>().Sum(r=>r.Quantity));
        }
        Check("上次取消",17);
        var rowGrid=Field<DataGrid>(loc,"_grid");
        rowGrid.SelectedIndex=0;
        Assert.Contains(((AssetsLocationView.AssetLocationRow)rowGrid.SelectedItem).Place,Field<TextBlock>(loc,"_statusText").Text);
        Check("上次取消",17);
        rowGrid.SelectedIndex=-1;
        Check("上次取消",17);
        foreach(var box in new[]{Field<ComboBox>(inv,"_scopeCombo"),Field<ComboBox>(loc,"_ownerFilterCombo")})
            box.SelectedIndex=-1;
        Check("请选择归属",0);
        host.ActiveCharacterId=2;
        inv.SelectActive();
        loc.SelectActive();
        Check("库存快照",0);
        Assert.DoesNotContain("取消",Field<TextBlock>(loc,"_statusText").Text);
        foreach(var key in new[]{"corp:999","all"})
        {
            foreach(var box in new[]{Field<ComboBox>(inv,"_scopeCombo"),Field<ComboBox>(loc,"_ownerFilterCombo")})
                box.SelectedItem=box.Items.Cast<ScopeOption>().Single(x=>x.Key==key);
            Check("不完整",key=="all"?23:6);
        }
        Assert.Empty(api.Paths);
    }));

    [Fact]
    public Task CorpRefreshOnlyReadsSelectedTabAndWalletDivision()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var api=IsolateModules(s,1);
        var view=new CorpDirectorView(s,new Host());
        var window=new Window{Content=view,ShowInTaskbar=false,ShowActivated=false,Opacity=0};
        try
        {
            window.Show();
            var tabs=((Grid)view.Content).Children.OfType<TabControl>().Single();
            var refresh=Field<Button>(view,"_refreshCorpButton");
            var all=Field<Button>(view,"_refreshAllButton");
            Assert.Equal("刷新当前模块",refresh.Content);
            Assert.Equal("刷新所有模块",all.Content);
            async Task Check(int index,params string[] expected)
            {
                tabs.SelectedIndex=index;
                window.UpdateLayout();
                await window.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Assert.Empty(api.Paths);
                await PressRefresh(refresh);
                Assert.Equal(expected.Order(),api.Paths.Order());
                api.Paths.Clear();
            }
            const string corp="/corporations/999/";
            await Check(1,corp+"structures/");
            Assert.Single(Field<DataGrid>(view,"_structureGrid").Items.Cast<object>());
            api.Structures="[]";
            await Check(1,corp+"structures/");
            Assert.Empty(Field<DataGrid>(view,"_structureGrid").Items.Cast<object>());
            await Check(0,corp+"industry/jobs/");
            await Check(2,"/corporation/999/mining/extractions/","/corporation/999/mining/observers/");
            Field<ComboBox>(view,"_walletDivisionCombo").SelectedIndex=2;
            await Check(3,corp+"wallets/",corp+"wallets/3/journal/",corp+"wallets/3/transactions/");
            await Check(4,corp+"divisions/");
            await Check(5,corp+"contracts/");
            await Check(6,corp+"projects",corp+"projects/00000000-0000-0000-0000-000000000005");
            var projects=Field<CorpProjectsView>(view,"_projects");
            Assert.True(s.Corporations.Find(999,1)?.Projects?.First().details!=null,Field<TextBlock>(projects,"status").Text);
            Field<Button>(projects,"freelance").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Check(6,corp+"freelance-jobs");
            using var reopened=new DealerDb(s.Db.DbPath);
            var store=new CharacterStore(reopened);
            var session=new CorporationSession(reopened,store,s.CharacterSync,s.Esi,s.Extended);
            session.Restore(999,1);
            var saved=session.Find(999,1)!;
            Assert.Equal("Enforcer",Assert.Single(saved.Projects!).details!.career);
            Assert.Empty(saved.Freelance!);
            Assert.NotNull(saved.Contracts);
            Assert.NotNull(saved.Mining);
            Assert.Equal("测试",saved.Divisions!.WalletName(3));
            Assert.Equal(7,saved.Balances!.Count);
            Assert.Equal(3,Assert.Single(saved.Wallet.Keys));
            Assert.Empty(api.Paths);
            await PressRefresh(all);
            foreach(var path in new[]{"structures/","industry/jobs/","assets/","blueprints/","wallets/7/journal/","contracts/","divisions/","projects","freelance-jobs"})
                Assert.Contains(corp+path,api.Paths);
            Assert.True(store.ReadModule<CorporationProjects.Item[]>(1,999,CorporationProjects.ProjectsScope)?.Length==1);
            s.Characters.UpsertCharacter(new(1,"P1",998,"Other",0,0,"[]",0,0,2));
            s.Characters.UpsertCharacter(new(1,"P1",999,"Corp",0,0,"[]",0,0,3));
            Assert.Null(store.ReadModule<CorporationProjects.Item[]>(1,999,CorporationProjects.ProjectsScope));
        }
        finally {window.Close();}
    }));

    [Fact]
    public Task PilotButtonsRespectSelectedReaderAndModuleAndRestoreOnlyCompleteSnapshots()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        var api=IsolateModules(s,2);
        var shell=new MainWindow(s){SuppressStartupAutomation=true};
        var hub=new PilotHubView(s,shell);
        var window=new Window{Content=hub,ShowInTaskbar=false,ShowActivated=false,Opacity=0};
        try
        {
            window.Show();
            var fetch=Field<Button>(hub,"fetch");
            var all=Field<Button>(hub,"fetchAll");
            var picker=Field<ComboBox>(hub,"picker");
            var note=Field<TextBlock>(hub,"notice");
            await WaitUntil(()=>fetch.IsEnabled && picker.Items.Count==3,"载入本地角色");
            picker.SelectedIndex=1;
            async Task Check(string tab,params string[] paths)
            {
                hub.Go(tab);
                await WaitUntil(()=>fetch.IsEnabled,tab);
                Assert.Empty(api.Paths);
                await PressRefresh(fetch);
                Assert.Equal(paths.Order(),api.Paths.Select(p=>p.StartsWith("/characters/1/")?p[14..]:p).Order());
                Assert.DoesNotContain("刷新失败",note.Text);
                Assert.DoesNotContain("读取失败",note.Text);
                api.Paths.Clear();
            }
            await Check("技能","skills/","attributes/","skillqueue/");
            Assert.Single(s.Characters.GetSkills(1));
            await Check("植入体","implants/","clones/","fatigue/");
            int[] Implants()=>s.Characters.ReadModule<PilotBriefing>(1,0,"植入体")!.Implants!;
            Assert.Equal(101,Assert.Single(Implants()));
            api.Implants="bad";
            await Check("植入体","implants/","clones/","fatigue/");
            Assert.Equal(101,Assert.Single(Implants()));
            api.Implants="[]";
            await Check("植入体","implants/","clones/","fatigue/");
            Assert.Empty(Implants());
            await Check("总览","","/corporations/999/","location/","roles/","wallet/","online/","ship/","skills/","skillqueue/","fatigue/","clones/");
            await Check("资产","assets/");
            await Check("蓝图","blueprints/");
            await Check("工业","industry/jobs/");
            await Check("市场订单","orders/","orders/history/");
            await Check("钱包","wallet/","wallet/journal/","wallet/transactions/");
            await Check("刷怪报表","wallet/journal/");
            await Check("账单","wallet/journal/");
            await Check("采矿记录","mining/");
            await Check("合同","contracts/");
            await Check("忠诚点","loyalty/points/");
            await Check("NPC 声望","standings/");
            await Check("邮件","mail/","mail/labels/");
            await PressRefresh(all);
            Assert.Contains("/characters/1/assets/",api.Paths);
            Assert.Contains("/characters/1/mail/",api.Paths);
            Assert.DoesNotContain(api.Paths,p=>p.StartsWith("/characters/2/"));
            api.Paths.Clear();
            picker.SelectedIndex=0;
            await Check("工业","industry/jobs/","/characters/2/industry/jobs/");
            var book=await new PilotLedgerView(s,1,"钱包").LocalBook(default);
            Assert.Equal(123m,Assert.Single(book!.Results).Current);
            Assert.Empty(api.Paths);
            using var reopened=new DealerDb(s.Db.DbPath);
            var store=new CharacterStore(reopened);
            Assert.Empty(store.ReadModule<PilotBriefing>(1,0,"植入体")!.Implants!);
            Assert.Equal(50,store.ReadModule<PilotBriefing>(1,0,"技能")!.Sp!.total_sp);
            Assert.Null(store.ReadModule<PilotBriefing>(2,0,"技能"));
            window.Content=null;
            await window.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            s.Db.DeleteToken(1);
            Assert.Null(s.Characters.ReadModule<PilotBriefing>(1,0,"植入体"));
        }
        finally {window.Close();shell.Close();}
    }));
}
