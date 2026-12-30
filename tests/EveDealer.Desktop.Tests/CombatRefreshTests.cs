using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using MaoshaPort.Common;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Incursion;
using Xunit;
using static EveDealer.Desktop.Services.PublicIntel;

namespace EveDealer.Desktop.Tests;

public sealed class CombatRefreshTests
{
    [Fact]
    public void Public_feed_errors_omit_endpoint_without_changing_other_errors()
    {
        var host = "esi.evetech.net";
        var url = $"https://{host.ToUpperInvariant()}/api";
        Assert.DoesNotContain(host, DisplayError(new TimeoutException(url)), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(host, DisplayError(new System.Net.Http.HttpRequestException(host)));
        Assert.Equal("文件读取失败", DisplayError(new IOException("文件读取失败")));
    }

    [Theory]
    [InlineData(5,"稍后")]
    [InlineData(6,"稍后")]
    [InlineData(1,"检查数据库")]
    public void DatabaseFailuresDoNotDisplaySql(int code,string action)
    {
        var text=DisplayError(new Microsoft.Data.Sqlite.SqliteException("SELECT private_field",code));
        Assert.Contains(action,text);
        Assert.DoesNotContain("private_field",text);
    }

    [Theory]
    [InlineData(401,"登录")]
    [InlineData(403,"权限")]
    [InlineData(404,"请求条件")]
    [InlineData(420,"限流")]
    [InlineData(429,"限流")]
    [InlineData(503,"稍后")]
    public void ServiceFailuresDoNotDisplayServerPayload(int status,string action)
    {
        var code=(System.Net.HttpStatusCode)status;
        var message=DisplayError(new EveDealer.Core.Networking.EsiHttpException(code,"request-id-test","body-test"));
        Assert.Contains(status.ToString(),message);
        Assert.Contains(action,message);
        Assert.DoesNotContain("-test",message);
        Assert.Equal(message,DisplayError(new System.Net.Http.HttpRequestException("request-id-test",null,code)));
    }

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

    static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException(what);
            await Task.Delay(10);
        }
    }

    sealed class FakeCombatGateway : ICombatGateway
    {
        readonly Func<DateTimeOffset> clock;
        readonly Dictionary<string, (object Value, DateTimeOffset Until)> cache = new();
        public readonly Dictionary<string, int> Calls = new();
        public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(2);
        public int OverviewCalls => Calls.GetValueOrDefault("fw_overview");
        public int SystemCalls => Calls.GetValueOrDefault("fw_systems");
        public int FlipCalls => Calls.GetValueOrDefault("flips:24h");
        public int InsurgencyCalls => Calls.GetValueOrDefault("fw_insurgency");
        public int IncursionCalls => Calls.GetValueOrDefault("incursions");
        public int HistoryCalls(string? before = null) => Calls.GetValueOrDefault(before == null ? "incursion_history" : "incursion_history:" + before);
        public int DetailCalls(long id) => Calls.GetValueOrDefault("incursion_detail:" + id);
        public Func<Task<FwOverview>>? OverviewFetch { get; set; }
        public FwOverview Overview { get; }
        public FwSystemsResponse Systems { get; }
        public FwFlipsResponse FlipsData { get; }
        public FwInsurgencyResponse Insurgency { get; }
        public IncursionListResponse Incursions { get; }
        public IncursionHistoryResponse History { get; }
        public IncursionDetail Detail { get; }

        public FakeCombatGateway(Func<DateTimeOffset> clock)
        {
            this.clock = clock;
            string folder = Path.Combine(AppContext.BaseDirectory, "Fixtures");
            T Load<T>(string name) => JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(folder, name + ".json")), JsonOptions.Default)!;
            Overview = Load<FwOverview>("fw_overview");
            Systems = Load<FwSystemsResponse>("fw_systems");
            FlipsData = Load<FwFlipsResponse>("fw_flips");
            Insurgency = Load<FwInsurgencyResponse>("fw_insurgency");
            Incursions = Load<IncursionListResponse>("incursions");
            History = Load<IncursionHistoryResponse>("incursion_history");
            Detail = Load<IncursionDetail>("incursion_detail_20");
        }

        public T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonOptions.Default), JsonOptions.Default)!;
        void Count(string key) => Calls[key] = Calls.GetValueOrDefault(key) + 1;
        public T? Cached<T>(string key) where T : class => cache.TryGetValue(key, out var entry) ? (T)entry.Value : null;
        public Task Prime<T>(string key) where T : class => Task.CompletedTask;
        public async Task<T> Read<T>(string key, Func<Task<T>>? fetch = null) where T : class
        {
            if (cache.TryGetValue(key, out var entry) && (fetch == null || entry.Until > clock()))
                return (T)entry.Value;
            if (fetch == null) return await ReadDefault<T>(key);
            var value = await fetch();
            cache[key] = (value, clock() + Ttl);
            return value;
        }
        public Func<string,Task<Identity>>? FetchAlliance { get; set; }
        public async Task<T> ReadDefault<T>(string key) where T : class
        {
            Count(key);
            object value = key switch
            {
                "universe/factions" => Array.Empty<Faction>(),
                "fw/systems" => Array.Empty<Occupation>(),
                "sovereignty/systems" => new Map([]),
                _ when key.StartsWith("alliances/") && FetchAlliance!=null => await FetchAlliance(key),
                _ => throw new InvalidOperationException("unexpected default feed " + key)
            };
            var typed = (T)value;
            cache[key] = (typed, clock() + Ttl);
            return typed;
        }
        public async Task<FwOverview> FetchOverviewAsync()
        {
            Count("fw_overview");
            return OverviewFetch != null ? await OverviewFetch() : Copy(Overview);
        }
        public Task<FwSystemsResponse> FetchSystemsAsync() { Count("fw_systems"); return Task.FromResult(Copy(Systems)); }
        public Task<FwFlipsResponse> FetchFlipsAsync(string range) { Count("flips:" + range); return Task.FromResult(Copy(FlipsData)); }
        public bool Offline { get; set; }
        public Task<FwInsurgencyResponse> FetchInsurgencyAsync() { Count("fw_insurgency"); if (Offline) throw new System.Net.Http.HttpRequestException(); var data=Copy(Insurgency); data.UpdatedAt=clock(); return Task.FromResult(data); }
        public Task<IncursionListResponse> FetchIncursionsAsync() { Count("incursions"); return Task.FromResult(Copy(Incursions)); }
        public Task<IncursionHistoryResponse> FetchHistoryAsync(string? before) { Count(before==null?"incursion_history":"incursion_history:"+before); return Task.FromResult(Copy(History)); }
        public Task<IncursionDetail> FetchDetailAsync(long id) { Count("incursion_detail:"+id); return Task.FromResult(Copy(Detail)); }
    }

    sealed class Lab : IDisposable
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);
        public bool Visible { get; set; } = true;
        public FakeCombatGateway Gateway { get; }
        public CombatRuntime Runtime { get; }
        public CombatView View { get; }
        public Lab(string route)
        {
            Gateway = new FakeCombatGateway(() => Now);
            Runtime = new CombatRuntime(() => Now, () => Visible, AutomaticTimers: true, LoadLogos: false);
            View = new CombatView(Gateway, new Host(), route, Runtime);
        }
        public void Dispose() { }
    }

    [Fact]
    public Task AutomatedSamplesRetryFailedSourcesAndRespectCache() => RunOnSta(async () =>
    {
        using var lab=new Lab("势力战争");
        var feed=lab.Gateway;
        feed.Offline=true;
        await MainWindow.SampleIntelAsync(feed);
        feed.Offline=false;
        await MainWindow.SampleIntelAsync(feed);
        Assert.Equal((1,2,1),(feed.SystemCalls,feed.InsurgencyCalls,feed.IncursionCalls));
        lab.Now=lab.Now.AddMinutes(10);
        await MainWindow.SampleIntelAsync(feed);
        Assert.Equal((2,3,2),(feed.SystemCalls,feed.InsurgencyCalls,feed.IncursionCalls));
    });

    [Fact]
    public void PreviousCacheRequiresSameOccupierCampaignAndComparableTime()
    {
        var now=DateTimeOffset.UtcNow;
        FwSystemsResponse War(long occupier,double progress)=>new(){UpdatedAt=now,
            Systems=[new(){System=new(){Id=7},OccupierFactionId=occupier,VictoryPointsThreshold=100,Progress=progress}]};
        var current=War(1,35);
        var prior=War(2,20);
        prior.UpdatedAt=now.AddDays(-1);
        CcpCombatGateway.UsePrevious(current,prior);
        Assert.False(current.Systems[0].HasBaseline);
        prior.Systems[0].OccupierFactionId=1;
        CcpCombatGateway.UsePrevious(current,prior);
        Assert.True(current.Systems[0].HasBaseline);
        Assert.Equal(15,current.Systems[0].Progress24h);
        FwInsurgencyResponse Raid(long campaign,double pct)=>new(){UpdatedAt=now,
            Campaigns=[new(){CampaignId=campaign,Systems=[new(){System=new(){Id=7},CorruptionPct=pct,SuppressionPct=50-pct}]}]};
        var raid=Raid(1,20);
        var old=Raid(2,35);
        var star=raid.Campaigns[0].Systems[0];
        old.UpdatedAt=now.AddDays(-1);
        CcpCombatGateway.UsePrevious(raid,old);
        Assert.False(star.HasBaseline);
        old.Campaigns[0].CampaignId=1;
        old.UpdatedAt=now.AddHours(-20);
        CcpCombatGateway.UsePrevious(raid,old);
        Assert.False(star.HasBaseline);
        old.UpdatedAt=now.AddDays(-1);
        CcpCombatGateway.UsePrevious(raid,old);
        Assert.True(star.HasBaseline);
        Assert.Equal(-15,star.Corruption24h);
        Assert.Equal(15,star.Suppression24h);
    }

    [Fact]
    public Task FrontAndFactionFramesShareBothEdgesAndCenterGutter() => RunOnSta(async () =>
    {
        using var lab=new Lab("势力战争");
        var view=lab.View;
        view.Tick();
        await WaitUntil(()=>view.OverviewRenderCount==1,"势力概览");
        var scroll=((DockPanel)view.Content).Children.OfType<ScrollViewer>().Single(x=>x.Content is StackPanel);
        var grids=((StackPanel)scroll.Content).Children.OfType<UniformGrid>().ToArray();
        foreach(var width in new[]{1150,1441,610})
        {
            view.Measure(new Size(width,900));
            view.Arrange(new Rect(0,0,width,900));
            view.UpdateLayout();
            Rect Bounds(UniformGrid grid,int n)
            {
                var border=Assert.IsType<Border>(grid.Children[n]);
                Assert.True(border.BorderThickness.Left>0 && border.ActualWidth>0);
                return border.TransformToAncestor(view).TransformBounds(new Rect(border.RenderSize));
            }
            var card=Assert.IsType<StackPanel>(((Border)grids[1].Children[0]).Child);
            var cells=card.Children.OfType<UniformGrid>().Single();
            var fields=cells.Children.Cast<Border>().Select(c=>((StackPanel)c.Child).Children.Cast<Viewbox>()
                .Select(v=>((TextBlock)v.Child).Text).ToArray()).ToArray();
            Assert.Equal(["前线","争夺","≥80%","24h 夺取","击杀 24h"],fields.Select(x=>x[0]));
            Assert.StartsWith("+",fields[3][1]);
            Assert.All(cells.Children.Cast<Border>(),c=>Assert.True(c.ActualWidth>0));
            var a=Bounds(grids[0],0);
            var b=Bounds(grids[1],0);
            Assert.Equal(a.Left,b.Left,2);
            Assert.Equal(Bounds(grids[0],1).Right,Bounds(grids[1],3).Right,2);
            if(width>=1000)Assert.Equal(a.Right,Bounds(grids[1],1).Right,2);
        }
    });

    [Fact]
    public Task Hidden_battle_view_does_not_fetch_then_expired_restore_fetches_and_unchanged_payload_keeps_cards()
    {
        return RunOnSta(async () =>
        {
            using var lab = new Lab("势力战争");
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.OverviewCalls == 1 && !lab.View.IsBusy, "first refresh");
            Assert.Equal(1, lab.View.OverviewRenderCount);
            Assert.Equal(1, lab.View.FlipsRenderCount);
            Assert.Equal(1, lab.View.RowsRebindCount);
            Assert.Equal(1, lab.Gateway.SystemCalls);

            lab.Visible = false;
            lab.Now = lab.Now.AddMinutes(3);
            lab.View.Tick();
            await Task.Delay(80);
            Assert.Equal(1, lab.Gateway.OverviewCalls);
            Assert.Equal(1, lab.Gateway.SystemCalls);
            Assert.Equal(1, lab.Gateway.FlipCalls);

            lab.Visible = true;
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.OverviewCalls == 2 && !lab.View.IsBusy, "restore refresh");
            Assert.Equal(2, lab.Gateway.SystemCalls);
            Assert.Equal(2, lab.Gateway.FlipCalls);
            Assert.Equal(1, lab.View.OverviewRenderCount);
            Assert.Equal(1, lab.View.FlipsRenderCount);
            Assert.Equal(1, lab.View.RowsRebindCount);

            lab.Gateway.Overview.Fronts[0].AHeld++;
            lab.Now = lab.Now.AddMinutes(3);
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.OverviewCalls == 3 && !lab.View.IsBusy, "changed refresh");
            Assert.Equal(2, lab.View.OverviewRenderCount);
            Assert.Equal(1, lab.View.FlipsRenderCount);
            Assert.Equal(1, lab.View.RowsRebindCount);
        });
    }

    [Fact]
    public Task Refresh_requested_while_busy_is_coalesced_and_not_run_until_restored_visible()
    {
        return RunOnSta(async () =>
        {
            using var lab = new Lab("势力战争");
            var gate = new TaskCompletionSource<FwOverview>(TaskCreationOptions.RunContinuationsAsynchronously);
            int rawCalls = 0;
            lab.Gateway.OverviewFetch = () => Interlocked.Increment(ref rawCalls) == 1 ? gate.Task : Task.FromResult(lab.Gateway.Copy(lab.Gateway.Overview));

            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.OverviewCalls == 1 && lab.View.IsBusy, "gated refresh entered");
            lab.View.Tick();
            lab.View.Tick();
            lab.Visible = false;
            gate.SetResult(lab.Gateway.Copy(lab.Gateway.Overview));
            await WaitUntil(() => !lab.View.IsBusy, "first refresh complete");
            await Task.Delay(80);
            Assert.Equal(1, lab.Gateway.OverviewCalls);
            Assert.Equal(1, lab.Gateway.SystemCalls);
            Assert.Equal(1, lab.View.OverviewRenderCount);

            lab.Visible = true;
            lab.Now = lab.Now.AddMinutes(3);
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.OverviewCalls == 2 && !lab.View.IsBusy, "queued refresh on restore");
            Assert.Equal(2, rawCalls);
            Assert.Equal(1, lab.View.OverviewRenderCount);
            Assert.Equal(1, lab.View.FlipsRenderCount);
            Assert.Equal(1, lab.View.RowsRebindCount);
        });
    }

    [Fact]
    public Task Changed_war_rows_keep_search_filter_selection_and_sort_order()
    {
        return RunOnSta(async () =>
        {
            using var lab = new Lab("势力战争");
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.OverviewCalls == 1 && !lab.View.IsBusy, "initial war refresh");
            long target = lab.Gateway.Systems.Systems[0].System.Id;
            lab.View.FilterQuery = target.ToString();
            Assert.Equal(1, lab.View.VisibleRowCount);
            lab.View.SelectFirstVisibleRow();
            Assert.Equal(target, lab.View.SelectedRowId);
            lab.View.SortRows("安等", System.ComponentModel.ListSortDirection.Descending);
            var expectedSort = ("安等", System.ComponentModel.ListSortDirection.Descending);
            Assert.Equal([expectedSort], lab.View.RowSorts);
            int binds = lab.View.RowsRebindCount;

            lab.Gateway.Systems.Systems.First(x => x.System.Id == target).Progress += 1.25;
            lab.Now = lab.Now.AddMinutes(3);
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.SystemCalls == 2 && !lab.View.IsBusy, "changed rows refresh");
            Assert.True(lab.View.RowsRebindCount > binds);
            Assert.Equal(1, lab.View.VisibleRowCount);
            Assert.Equal(target.ToString(), lab.View.FilterQuery);
            Assert.Equal(target, lab.View.SelectedRowId);
            Assert.Equal([expectedSort], lab.View.RowSorts);
        });
    }

    [Fact]
    public Task Real_window_minimize_pauses_then_state_restored_refreshes_due_combat_without_manual_tick()
    {
        return RunOnSta(async () =>
        {
            var now = new DateTimeOffset(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);
            var gateway = new FakeCombatGateway(() => now);
            var runtime = new CombatRuntime(() => now, AutoVisible: null, AutomaticTimers: true, LoadLogos: false);
            var view = new CombatView(gateway, new Host(), "势力战争", runtime);
            var window = new Window
            {
                Content = view, Width = 820, Height = 600, ShowInTaskbar = false, Opacity = 0,
                WindowStyle = WindowStyle.None, ShowActivated = false, Left = -32000, Top = -32000,
                Title = "isolated combat lifecycle probe"
            };
            try
            {
                window.Show();
                await WaitUntil(() => gateway.OverviewCalls == 1 && !view.IsBusy, "first automatic loaded refresh");
                Assert.Equal(1, view.OverviewRenderCount);

                window.WindowState = WindowState.Minimized;
                now = now.AddMinutes(3);
                await Task.Delay(100);
                Assert.Equal(1, gateway.OverviewCalls);
                Assert.Equal(1, gateway.SystemCalls);

                window.WindowState = WindowState.Normal;
                window.Activate();
                await WaitUntil(() => gateway.OverviewCalls == 2 && !view.IsBusy, "state changed automatic due refresh");
                Assert.Equal(2, gateway.SystemCalls);
                Assert.Equal(1, view.OverviewRenderCount);
                Assert.Equal(1, view.RowsRebindCount);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public Task EndedIncursionsResolveRecordedAlliancesWithoutBlockingOrChangingSovereignty() => RunOnSta(async () =>
    {
        using var lab=new Lab("萨沙入侵");
        var feed=lab.Gateway;
        var delayed=new TaskCompletionSource<Identity>(TaskCreationOptions.RunContinuationsAsynchronously);
        feed.FetchAlliance=key=>key switch
        {
            "alliances/99003581"=>delayed.Task,
            "alliances/99014986"=>throw new System.Net.Http.HttpRequestException(),
            "alliances/99015350"=>Task.FromResult(new Identity("Detail Alliance","DET")),
            _=>throw new InvalidOperationException(key)
        };
        IncursionHistoryItem Entry(long id,long alliance,string name="")=>new()
        {
            Id=id, FirstSeenAt=lab.Now.AddDays(-1), EndedAt=lab.Now,
            Sov=new(){AllianceId=alliance,AllianceName=name}
        };
        feed.History.Items=[Entry(1,99003581),Entry(2,99003581),Entry(3,99014986),Entry(4,99003581,"旧名称")];
        var grid=(DataGrid)typeof(CombatView).GetField("grid",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.GetValue(lab.View)!;
        string Owner(long id)
        {
            var row=grid.Items.Cast<object>().Single(x=>Equals(x.GetType().GetProperty("编号")!.GetValue(x),id));
            return (string)row.GetType().GetProperty("主权")!.GetValue(row)!;
        }
        await lab.View.Page(null);
        Assert.Equal("观测 · 联盟 #99003581",Owner(1));
        Assert.Equal(1,feed.Calls.GetValueOrDefault("alliances/99003581"));
        grid.SelectedIndex=1;
        delayed.SetResult(new("Test Alliance","TST"));
        await WaitUntil(()=>Owner(1)=="观测 · Test Alliance","history name");
        Assert.Equal(Owner(1),Owner(2));
        Assert.Equal(1,grid.SelectedIndex);
        Assert.Equal("观测 · 联盟 #99014986",Owner(3));
        Assert.Equal("观测 · 旧名称",Owner(4));
        await lab.View.Page(null);
        Assert.Equal(1,feed.Calls["alliances/99003581"]);
        Assert.DoesNotContain("sovereignty/systems",feed.Calls.Keys);

        feed.Detail.EndedAt=lab.Now;
        feed.Detail.Sov=new(){AllianceId=99015350};
        foreach(var system in feed.Detail.Systems)system.Sov=new(){AllianceId=99015350};
        await lab.View.Detail(feed.Detail.Id);
        Assert.Equal(feed.Detail.Systems.Count,lab.View.DetailRowCount);
        Assert.Equal(1,feed.Calls["alliances/99015350"]);

        var late=new TaskCompletionSource<Identity>(TaskCreationOptions.RunContinuationsAsynchronously);
        feed.FetchAlliance=_=>late.Task;
        feed.History.Items=[Entry(5,99014986)];
        await lab.View.Page("two");
        Assert.Equal("观测 · 联盟 #99014986",Owner(5));
        feed.History.Items=[Entry(6,99003581)];
        await lab.View.Page("three");
        late.SetResult(new("Late Alliance","END"));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal("观测 · Test Alliance",Owner(6));
        await lab.View.Page("two");
        Assert.Equal("观测 · Late Alliance",Owner(5));
    });

    [Fact]
    public Task Incursion_history_page_and_detail_reuse_cache_then_refetch_after_ttl()
    {
        return RunOnSta(async () =>
        {
            using var lab = new Lab("萨沙入侵");
            Assert.NotEmpty(lab.Gateway.History.Items);
            Assert.NotEmpty(lab.Gateway.Detail.Systems);
            lab.Gateway.History.NextBefore = "cursor-2";
            long id = lab.Gateway.History.Items[0].Id;
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.IncursionCalls == 1 && lab.Gateway.HistoryCalls() == 1 && !lab.View.IsBusy, "initial incursion and history load");
            Assert.Equal(0, lab.Gateway.DetailCalls(id));

            await lab.View.Page(null);
            Assert.Equal(1, lab.Gateway.HistoryCalls());
            Assert.Equal(0, lab.Gateway.HistoryCalls("cursor-2"));
            await lab.View.Page("cursor-2");
            await lab.View.Page("cursor-2");
            Assert.Equal(1, lab.Gateway.HistoryCalls("cursor-2"));
            Assert.Equal(1, lab.Gateway.HistoryCalls());
            await lab.View.Detail(id);
            await lab.View.Detail(id);
            Assert.Equal(1, lab.Gateway.DetailCalls(id));
            Assert.Equal(lab.Gateway.Detail.Systems.Count, lab.View.DetailRowCount);

            lab.Now = lab.Now.AddMinutes(3);
            await lab.View.Page(null);
            await lab.View.Page("cursor-2");
            await lab.View.Detail(id);
            Assert.Equal(2, lab.Gateway.HistoryCalls());
            Assert.Equal(2, lab.Gateway.HistoryCalls("cursor-2"));
            Assert.Equal(2, lab.Gateway.DetailCalls(id));
            Assert.Equal(lab.Gateway.Detail.Systems.Count, lab.View.DetailRowCount);
        });
    }

    [Fact]
    public Task Incursion_refresh_reuses_cards_for_identical_new_payload_from_offline_fixture()
    {
        return RunOnSta(async () =>
        {
            using var lab = new Lab("萨沙入侵");
            Assert.NotEmpty(lab.Gateway.Incursions.Items);
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.IncursionCalls == 1 && !lab.View.IsBusy, "first incursion refresh");
            Assert.Equal(1, lab.View.IncursionRenderCount);
            string firstText = lab.View.FirstIncursionCardText;
            Assert.NotEmpty(firstText);

            lab.Now = lab.Now.AddHours(1);
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.IncursionCalls == 2 && !lab.View.IsBusy, "second incursion refresh");
            Assert.Equal(2, lab.Gateway.IncursionCalls);
            Assert.Equal(1, lab.View.IncursionRenderCount);
            await Task.Delay(50);
            Assert.Equal(1, lab.View.IncursionRenderCount);
            Assert.NotEqual(firstText, lab.View.FirstIncursionCardText);
        });
    }

    [Fact]
    public Task Insurgency_refresh_reuses_campaign_cards_and_rows_for_identical_new_payload()
    {
        return RunOnSta(async () =>
        {
            using var lab = new Lab("叛乱");
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.InsurgencyCalls == 1 && !lab.View.IsBusy, "first insurgency refresh");
            Assert.Equal(1, lab.View.CampaignRenderCount);
            int binds = lab.View.RowsRebindCount;
            Assert.True(binds >= 1);
            string firstStatus = lab.View.StatusText;

            lab.Now = lab.Now.AddMinutes(3);
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.InsurgencyCalls == 2 && !lab.View.IsBusy, "second insurgency refresh");
            Assert.Equal(1, lab.View.CampaignRenderCount);
            Assert.Equal(binds, lab.View.RowsRebindCount);
            Assert.NotEqual(firstStatus, lab.View.StatusText);
            Assert.Contains(lab.Now.LocalDateTime.ToString("g"), lab.View.StatusText);

            var rows = lab.View.VisibleRowCount;
            lab.Gateway.Offline = true;
            lab.Now = lab.Now.AddMinutes(3);
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.InsurgencyCalls == 3 && !lab.View.IsBusy, "offline insurgency refresh");
            Assert.Contains("保留上次快照", lab.View.StatusText);
            Assert.True(rows > 0);
            Assert.Equal(rows, lab.View.VisibleRowCount);
            lab.Gateway.Offline = false;
            lab.Gateway.Insurgency.Campaigns.Clear();
            lab.Now = lab.Now.AddMinutes(3);
            lab.View.Tick();
            await WaitUntil(() => lab.Gateway.InsurgencyCalls == 4 && !lab.View.IsBusy, "empty insurgency refresh");
            Assert.Contains("当前没有战役", lab.View.StatusText);
            Assert.Equal(0, lab.View.VisibleRowCount);
        });
    }
}
