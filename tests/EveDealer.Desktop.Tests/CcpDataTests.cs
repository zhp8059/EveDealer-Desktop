using System.IO;
using System.Net;
using System.Net.Http;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using EveDealer.Desktop.Services;
using MaoshaPort.Starmap;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class CcpDataTests
{
    [Fact]
    public void OfflineBattleLabelUsesBattleUtcAndSystemNames()
    {
        var start=new DateTimeOffset(2026,12,24,7,45,0,TimeSpan.FromHours(8));
        var label=Views.BattleView.OfflineLabel(new([1,2],start,start.AddHours(1)),id=>id==1?"6L78-1":"C-N4OD",204800);
        Assert.Contains("2026-12-23 23:45–2026-12-24 00:45 UTC",label);
        Assert.Contains("6L78-1、C-N4OD",label);
        Assert.Contains("200",label);
        Assert.EndsWith(" KB",label);
    }

    [Fact]
    public void CampaignProgressSeparatesLevelFiveFromLocalProgress()
    {
        var label=Views.CombatView.CampaignProgress("腐蚀",0,12,49.25);
        Assert.Contains("0/12（0%）",label.Target);
        Assert.Contains("49.25%",label.Peak);
        Assert.Contains("50%",Views.CombatView.CampaignProgress("镇压",3,6,100).Target);
        Assert.Contains("未公布",Views.CombatView.CampaignProgress("镇压",0,0,0).Target);
        Assert.Contains("暂无",Views.CombatView.CampaignProgress("镇压",0,0,null).Peak);
        Assert.Contains("0%",Views.CombatView.CampaignProgress("镇压",0,5,0).Peak);
    }

    [Fact]
    public void IncursionKeepsOnlyContemporaneousClaims()
    {
        var now=DateTimeOffset.Parse("2026-12-25T12:00:00Z");
        var feed=new PublicIntel.Map([new(1,new(new(42,now.AddDays(-1)),null,false)),
            new(2,new(null,new(500001),false)),new(3,new(new(55,now.AddMinutes(1)),null,false))]);
        var map=new PublicIntel.Snapshot<PublicIntel.Map>(feed,now,null,now.AddHours(1));
        Assert.Equal(42,PublicIntel.ObservedClaim(map,1,now).AllianceId);
        Assert.Equal(500001,PublicIntel.ObservedClaim(map,2,now).FactionId);
        Assert.Equal(0,PublicIntel.ObservedClaim(map,3,now).AllianceId);
        Assert.Equal(0,PublicIntel.ObservedClaim(map,1,now.AddDays(1)).AllianceId);
        var future=new PublicIntel.Snapshot<PublicIntel.Map>(new([new(1,new(new(42,null),null,false)),
            new(2,new(null,new(500001),false))]),now.AddMinutes(3),null,now.AddHours(1));
        Assert.Equal(0,PublicIntel.ObservedClaim(future,1,now).AllianceId);
        Assert.Equal(0,PublicIntel.ObservedClaim(future,2,now).FactionId);
        Assert.Equal(0,PublicIntel.ObservedClaim(null,1,now).AllianceId);
    }

    [Fact]
    public void ReplayIncludesSecondDayAndSplitsOnlyAfter48Hours()
    {
        var start=new DateTimeOffset(2026,12,31,12,0,0,TimeSpan.Zero);
        var scope=new BattleScope([30000142],start,start.AddHours(48));
        Assert.Equal(scope,Assert.Single(Views.BattleView.Segments(scope)).Scope);
        var longer=scope with{To=start.AddDays(31)};
        var parts=Views.BattleView.Segments(longer).Select(s=>s.Scope).ToArray();
        Assert.Equal(16,parts.Length);
        Assert.Equal(start,parts.First().From);
        Assert.Equal(longer.To,parts.Last().To);
        Assert.All(parts,p=>Assert.InRange((p.To-p.From).TotalHours,1,48));
        Assert.All(parts.Zip(parts.Skip(1)),p=>Assert.Equal(p.First.To,p.Second.From));
        foreach(var at in new[]{start,start.AddHours(24),scope.To.AddTicks(-1),scope.To,longer.To.AddTicks(-1)})
            Assert.Single(parts,p=>p.From<=at && at<p.To);
    }

    [Theory]
    [InlineData("2026-12-21 10:30")]
    [InlineData("2026-12-21 18:30 +08:00")]
    [InlineData("2026-12-21T10:30:00Z")]
    [InlineData("2026-12-21T06:30-04:00")]
    public void ImportTimeIsNormalizedToUtc(string input)
    {
        var time=Views.BattleView.ParseUtc(input);
        Assert.Equal(TimeSpan.Zero,time.Offset);
        Assert.Equal(new DateTimeOffset(2026,12,21,10,30,0,TimeSpan.Zero),time);
    }

    sealed class NameBatches:IEsiClient
    {
        public int Requests;
        readonly TaskCompletionSource second=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpClient RawHttpClient=>throw new NotSupportedException();
        public void Dispose(){}
        public Task<EsiResponse> GetAsync(string path, Dictionary<string,string>? query=null,string? bearerToken=null,
            int maxRetries=2,CancellationToken ct=default)=>throw new NotSupportedException();
        public async Task<EsiResponse> PostAsync(string path,object payload,Dictionary<string,string>? query=null,
            string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        {
            Assert.Equal("/universe/names/",path);
            Assert.Null(bearerToken);
            var ids=Assert.IsType<long[]>(payload);
            Assert.InRange(ids.Length,1,500);
            Assert.DoesNotContain(1L,ids);
            if(++Requests==1)await second.Task.WaitAsync(TimeSpan.FromSeconds(3),ct);
            else second.TrySetResult();
            var rows=ids.Append(1L).Append(1000000L).Select(id=>new{id,name="P"+id});
            return new(HttpStatusCode.OK,System.Text.Json.JsonSerializer.Serialize(rows),null,null,null,null,null);
        }
    }

    [Fact]
    public async Task ReportNamesDeduplicateAndOverlapPublicBatchesWithoutSendingCachedNames()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var store=new CharacterStore(db);
            store.UpsertUniverseNames([(1,"local","character")]);
            using var esi=new NameBatches();
            var at=DateTimeOffset.UtcNow;
            var pilots=Enumerable.Range(1,1002).Select(i=>new Pilot(i,99998,0,603,1)).ToArray();
            var loss=new Loss(1,"",at,1,1,pilots[0],null,pilots);
            var snapshot=new BattleSnapshot(1,Guid.NewGuid(),new([1],at,at.AddMinutes(1)),"sample",[loss],0,[],[]);
            await BattleAssets.Names(esi,store,snapshot,default);
            Assert.Equal(3,esi.Requests);
            Assert.Equal(1002,snapshot.Names.Count);
            Assert.Equal("local",snapshot.Names[1]);
            Assert.Equal("P1002",snapshot.Names[1002]);
            Assert.False(snapshot.Names.ContainsKey(1000000));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>BattleAssets.Names(esi,store,snapshot,new CancellationToken(true)));
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public async Task FactionLogosRankDistinctPilotsAndReadOldSnapshotsOffline()
    {
        var at=DateTimeOffset.UtcNow;
        var corp=new Pilot(42,1000044,0,1,0);
        var pilots=Enumerable.Range(1,35).Select(i=>new Pilot(i,i,i,1,0)).ToArray();
        var a=new Pilot(100,1,99003581,1,0);
        var loss=new Loss(1,"",at,1,1,corp,null,[..pilots,a,a,a with{Character=101}]);
        var snapshot=new BattleSnapshot(1,Guid.NewGuid(),new([1],at,at.AddHours(1)),"sample",[loss],0,[],[]);
        var rows=BattleAssets.Organizations(snapshot);
        Assert.Equal(36,rows.Length);
        Assert.Equal((99003581L,2,"盟"),(rows[0].Id,rows[0].Count,rows[0].Initial));
        Assert.DoesNotContain(rows,r=>!r.Alliance || r.Id==1000044);
        var root=Directory.CreateTempSubdirectory();
        try
        {
            var image=typeof(Views.BattleView).Assembly;
            using var stream=image.GetManifestResourceStream("Brackets.stargate.png");
            Assert.NotNull(stream);
            using(var file=File.Create(Path.Combine(root.FullName,"-99003581.img")))stream.CopyTo(file);
            File.WriteAllText(Path.Combine(root.FullName,"-1000044.img"),"bad image");
            await BattleAssets.LoadLogos(rows,root.FullName,false,default);
            Assert.True(rows[0].Logo?.IsFrozen);
            Assert.Empty(rows[0].Initial);
            Assert.Equal("bad image",File.ReadAllText(Path.Combine(root.FullName,"-1000044.img")));
            Assert.Equal(2,root.GetFiles().Length);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>BattleAssets.LoadLogos(rows,root.FullName,true,new CancellationToken(true)));
        }
        finally{root.Delete(true);}
    }

    [Fact]
    public void AxisGridUsesDynamicMetricStepsAtAllScales()
    {
        Assert.Equal(1,Views.BattlePlot.GridMetres(100,1));
        Assert.Equal(200,Views.BattlePlot.GridMetres(.2,1));
        Assert.Equal(10_000,Views.BattlePlot.GridMetres(.0036,1));
        Assert.Equal(50_000,Views.BattlePlot.GridMetres(.001,-.5));
        Assert.Equal(1e12,Views.BattlePlot.GridMetres(1e-10,0));
        Assert.Equal(Views.BattlePlot.GridMetres(.01,.4),Views.BattlePlot.GridMetres(.01,-.4));
    }

    [Fact]
    public void BundledBracketsIncludeTheOfficialMoonDrillAndStructureSizes()
    {
        var files=typeof(HullMarkers).Assembly.GetManifestResourceNames().Where(x=>x.StartsWith("Brackets.")).ToArray();
        Assert.Equal(271,files.Length);
        foreach(var file in files) Assert.True(HullMarkers.Bracket(file[9..^4]).IsFrozen);
        var drill=HullMarkers.For(4744,81826);
        Assert.Equal("昇威卫星钻探",drill.Name);
        var source=HullMarkers.Bracket("auto_moon_miner_bracket_16px");
        var image=Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(drill.Colors[1]);
        var original=new byte[16*16*4];
        var tinted=new byte[original.Length];
        source.CopyPixels(original,64,0);
        image.CopyPixels(tinted,64,0);
        for(int i=3;i<original.Length;i+=4) Assert.Equal(original[i],tinted[i]);
        Assert.NotSame(HullMarkers.For(1657,35832),HullMarkers.For(1657,35833));
        Assert.NotSame(HullMarkers.For(1406,35835),HullMarkers.For(1406,35836));
        Assert.NotSame(drill,HullMarkers.For(416));
        Assert.NotSame(HullMarkers.For(363,12237),HullMarkers.For(363,24646));
        Assert.Same(HullMarkers.For(237),HullMarkers.For(25,3532));
        Assert.Same(HullMarkers.For(513),HullMarkers.For(883));
        Assert.Same(HullMarkers.For(1283),HullMarkers.For(0,95862));
        Assert.Null(HullMarkers.For(1073,3522).Colors[1]);
        Assert.Null(HullMarkers.For(1704,41235).Colors[1]);
    }

    [Fact]
    public void TonnageMarkersUseOfficialHullGroupsAndShareFrozenDrawings()
    {
        Assert.Same(HullMarkers.For(25).Colors[1],HullMarkers.For(324).Colors[1]);
        Assert.NotSame(HullMarkers.For(26).Colors[1],HullMarkers.For(27).Colors[1]);
        Assert.Equal("未分类",HullMarkers.For(0).Name);
        Assert.All(HullMarkers.For(4744,81826).Colors,icon=>Assert.True(icon?.IsFrozen));
        Assert.Same(HullMarkers.For(4744,81826),HullMarkers.For(0,81826));
        Assert.NotSame(HullMarkers.For(25).Colors[1],HullMarkers.For(25).Colors[2]);
        Assert.All(HullMarkers.For(485).Colors,icon=>Assert.True(icon?.IsFrozen));
        Assert.Same(HullMarkers.For(1283),HullMarkers.For(25,32880));
        Assert.NotSame(HullMarkers.For(420,89240),HullMarkers.For(420));
        foreach(string kind in new[]{"sun","moon","planet","station","stargate"})
            Assert.True(HullMarkers.Bracket(kind).IsFrozen);
        var original=HullMarkers.Bracket("frigate_16");
        var blue=Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(HullMarkers.For(25).Colors[1]);
        var pixels=new byte[16*16*4];
        var tinted=new byte[pixels.Length];
        original.CopyPixels(pixels,64,0);
        blue.CopyPixels(tinted,64,0);
        Assert.NotEqual(pixels,tinted);
        for(int i=3;i<pixels.Length;i+=4)Assert.Equal(pixels[i],tinted[i]);
    }

    [Fact]
    public void SovereigntyCountdownAndSystemSelection()
    {
        Assert.Equal("已到时",Views.UniverseView.RemainingTime(TimeSpan.Zero));
        Assert.Equal("01小时02分03秒",Views.UniverseView.RemainingTime(new TimeSpan(1,2,3)));
        Assert.Equal("1天01小时02分03秒",Views.UniverseView.RemainingTime(new TimeSpan(1,1,2,3)));
        var star=new StarSystem{Id=30000142};
        Assert.Same(star,Views.IndustrySystemPicker.Match([star]," 30000142 "));
        Assert.Null(Views.IndustrySystemPicker.Match([star],""));
    }

    [Fact]
    public async Task OfficialAtlasSupportsOfflineRoutingAndPersistentObservations()
    {
        var file=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".db");
        try
        {
            using var db=new DealerDb(file);
            var gateway=new CcpCombatGateway(db);
            var atlas=await gateway.Atlas();
            Assert.True(atlas.Map.BuildNumber>0);
            var index=new StarmapIndex(atlas.Map);
            Assert.Equal("Jita",index.SystemsById[30000142].Name.En);
            var route=LocalNavigation.Gates(index,30000142,30002187,[],[],"shortest",default);
            Assert.True(route.Count>1);
            Assert.All(route.Zip(route.Skip(1)),edge=>Assert.Contains(edge.Second,index.GetNeighbourIds(edge.First)));
            Assert.Throws<ArgumentException>(()=>LocalNavigation.Gates(index,30000142,30002187,[],[30000142],"secure",default));
            var ship=atlas.Ships.Ships.Single(s=>s.TypeId==23757);
            Assert.Equal(7,StarmapAnalyzer.GetDisplayedRangeLy(ship,5));
            var jump=LocalNavigation.Jump(index,ship,new(){From=30000240,To=30000247},default);
            var hop=Assert.Single(jump.Hops);
            Assert.Equal(2.758829,hop.DistanceLy,6);
            Assert.Equal(4139,jump.TotalFuel);
            Assert.Equal(0,jump.WaitMinutes);
            Assert.Equal(3.8,Math.Round(hop.CooldownMinutes,1));
            Assert.Equal("0:38",StarmapAnalyzer.FormatFatigue(hop.FatigueMinutes));

            // 4-48K1 → N0C-UN → P-FSQE → 0-YMBJ → 4-ABS8, Archon with both skills at V.
            var four=LocalNavigation.Jump(index,ship,new(){From=30004317,To=30002015,Waypoints=[30001302,30001268,30000857]},default);
            Assert.Equal(34188,four.TotalFuel);
            Assert.Equal(new[]{0d,66.74,292.45,270.75},four.Hops.Select(x=>Math.Round(x.FatigueBeforeMinutes,2)));
            Assert.Equal(new[]{7.42,7.55,29.25,27.08},four.Hops.Select(x=>Math.Round(x.CooldownMinutes,2)));
            Assert.Equal(new[]{74.16,300d,300,300},four.Hops.Select(x=>Math.Round(x.FatigueMinutes,2)));
            Assert.Equal(new[]{0d,7.42,14.96,44.21},four.Hops.Select(x=>Math.Round(x.ArrivalMinutes,2)));
            Assert.Equal(44.21,Math.Round(four.WaitMinutes,2));
            Assert.Equal(71.28,Math.Round(four.WaitMinutes+four.Hops[^1].CooldownMinutes,2));
            var now=DateTimeOffset.Parse("2026-12-25T12:00:00Z");
            int i=(int)route[0],j=(int)route[1];
            var first=gateway.BuildWar(atlas.Map,[new(i,1,1,"contested",1,4),new(j,2,2)],now);
            Assert.Empty(first.Flips);
            Assert.Equal("front",first.Systems.Systems[0].Line);
            Assert.Equal(25,first.Systems.Systems[0].Progress);
            var later=now.AddMinutes(5);
            var second=gateway.BuildWar(atlas.Map,[new(i,1,2),new(j,2,2)],later);
            Assert.Equal(i,Assert.Single(second.Flips).System!.Id);
            Assert.Single(gateway.BuildWar(atlas.Map,[new(i,1,2),new(j,2,2)],later).Flips);
            var entry=new CcpCombatGateway.Invasion(1,500019,true,[j],0.5,i,"mobilizing","Incursion");
            var invasion=Assert.Single(gateway.BuildIncursions(atlas.Map,[entry],now).Items);
            Assert.Equal(2,(await gateway.FetchDetailAsync(invasion.Id)).Systems.Count);
            var change=entry with {state="withdrawing",has_boss=false};
            gateway.BuildIncursions(atlas.Map,[change],now.AddMinutes(2));
            gateway.BuildIncursions(atlas.Map,[change],now.AddMinutes(2));
            var detail=await gateway.FetchDetailAsync(invasion.Id);
            Assert.Equal(now,detail.BossSeenAt);
            Assert.Equal(now,detail.MobilizingAt);
            Assert.Equal(now.AddMinutes(2),detail.WithdrawingAt);
            Assert.Equal(2,detail.History.Count);
            gateway.BuildIncursions(atlas.Map,[],later);
            var history=new IntelHistory(db);
            Assert.Equal(invasion.Id,Assert.Single(history.History(null).Items).Id);
            Assert.Equal(later,history.Detail(invasion.Id).EndedAt);
            var stale=gateway.BuildIncursions(atlas.Map,[entry],now.AddMinutes(4));
            Assert.Empty(stale.Items);
            Assert.Equal(later,stale.UpdatedAt);
            var latest=gateway.BuildIncursions(atlas.Map,[entry,entry],later.AddMinutes(1));
            Assert.NotEqual(invasion.Id,Assert.Single(latest.Items).Id);
            var delayed=gateway.BuildIncursions(atlas.Map,[],later);
            Assert.Equal(latest.UpdatedAt,delayed.UpdatedAt);
            Assert.Equal(latest.Items[0].Id,Assert.Single(delayed.Items).Id);
            Assert.Single(history.History(null).Items);
        }
        finally {File.Delete(file);}
    }

    const double JumpLy=9_460_000_000_000_000d/9_460_730_472_580_800d;

    [Fact]
    public void JumpSearchRespectsThreeDimensionsAndAtlasOrderAtCellBoundaries()
    {
        var map=new StarmapIndex(new StarmapResponse
        {
            Systems=[
                new(){Id=1,Name=new(){Zh="同名"},RegionId=10,Position=[0,0,-4*JumpLy]},
                new(){Id=2,Name=new(){Zh="同名"},RegionId=11,Position=[3*JumpLy,0,0]},
                new(){Id=3,Position=[-3*JumpLy,0,0]},
                new(){Id=4,Position=[0,0,4*JumpLy]},
                new(){Id=5,Position=[0,6*JumpLy,0]}],
            Regions=[new(){Id=10,Name=new(){Zh="甲"}},new(){Id=11,Name=new(){Zh="乙"}}],
            Jumps=[[1,5],[5,4],[1,2],[1,3]]
        });
        Assert.Null(Views.PortalView.MatchSystem(map,"同名"));
        Assert.Equal(2,Views.PortalView.MatchSystem(map,"同名 · 乙")!.Id);
        Assert.Null(Views.PortalView.MatchSystem(map,"1 · 乙"));
        var ship=new JumpShip{BaseRangeLy=2.5,FuelPerLy=100,FatigueMultiplier=1};
        var query=new JumpRouteQuery{From=1,To=4};
        JumpRouteResponse Plan()=>LocalNavigation.Jump(map,ship,query,default);
        Assert.Equal(new long[]{1,5,4},LocalNavigation.Gates(map,1,4,[],[],"shortest",default));
        Assert.Throws<InvalidDataException>(()=>LocalNavigation.Gates(map,1,4,[],[5],"shortest",default));
        Assert.Equal(new long[]{1,2,4},StarmapAnalyzer.GetJumpRouteSystemIds(Plan()));
        query.Avoid=[2];
        Assert.Equal(new long[]{1,3,4},StarmapAnalyzer.GetJumpRouteSystemIds(Plan()));
        query.Avoid=[2,3];
        Assert.Throws<InvalidDataException>(()=>Plan());
        query.Avoid=[];
        query.From=99;
        Assert.Throws<InvalidDataException>(()=>Plan());
        query.From=1;
        Assert.Throws<OperationCanceledException>(()=>LocalNavigation.Jump(map,ship,query,new CancellationToken(true)));
        query.Jfc=6;
        Assert.Throws<InvalidDataException>(()=>Plan());
    }

    [Fact]
    public void JumpWaitExcludesTheLastCooldownAndFatigueDecaysAcrossWaypoints()
    {
        var map=new StarmapIndex(new StarmapResponse{
            Systems=Enumerable.Range(1,4).Select(i=>new StarSystem {Id=i,Position=[5*i*JumpLy,0,0]}).ToList(),
            Jumps=[[1,2],[2,3],[3,4]]});
        var ship=new JumpShip{BaseRangeLy=3.5,FuelPerLy=3000,FatigueMultiplier=1};
        var path=LocalNavigation.Jump(map,ship,new(){From=1,To=4,Waypoints=[2,3]},default);
        Assert.Equal(new double[]{6,6,29.4},path.Hops.Select(x=>Math.Round(x.CooldownMinutes,1)));
        Assert.Equal(new double[]{60,300,300},path.Hops.Select(x=>Math.Round(x.FatigueMinutes,1)));
        Assert.Equal(12,path.WaitMinutes,8);
        map.SystemsById[2].Position=[7.75861591*JumpLy,0,0];
        ship.BaseRangeLy=4;
        ship.FatigueMultiplier=0.1;
        path=LocalNavigation.Jump(map,ship,new(){From=1,To=4,Waypoints=[2,1]},default);
        Assert.Equal(1.275861591,path.Hops[0].CooldownMinutes,8);
        Assert.Equal(9*Math.Pow(1.275861591,2),path.Hops[1].FatigueMinutes,8);
        Assert.Equal(path.Hops.SkipLast(1).Sum(h=>h.CooldownMinutes),path.WaitMinutes,8);
    }

    [Fact]
    public void JumpUsesRealDistanceAndHonoursSecurityWaypointsAndAvoidance()
    {
        var map=new StarmapIndex(new StarmapResponse{
            Systems=[new(){Id=1,Position=[0,0,0]},new(){Id=2,Position=[3*JumpLy,4*JumpLy,0]},new(){Id=3,Position=[6*JumpLy,8*JumpLy,0]},
                new(){Id=4,Position=[1,1,0],Security=0.8}],
            Jumps=[[1,2],[2,3],[3,4]]});
        var ship=new JumpShip{BaseRangeLy=2.5,FuelPerLy=100,FatigueMultiplier=1};
        var query=new JumpRouteQuery{From=1,To=3,Waypoints=[2],Jdc=5,Jfc=5};
        var path=LocalNavigation.Jump(map,ship,query,default);
        Assert.Equal(2,path.Hops.Count);
        Assert.Equal(500,path.TotalFuel);
        Assert.Equal(10,path.TotalLy);
        query.Avoid=[2];
        Assert.Throws<InvalidDataException>(()=>LocalNavigation.Jump(map,ship,query,default));
        query.Avoid=[];
        query.Waypoints=[];
        query.To=4;
        Assert.Throws<InvalidDataException>(()=>LocalNavigation.Jump(map,ship,query,default));
        query.To=3;
        query.Jdc=0;
        Assert.Throws<InvalidDataException>(()=>LocalNavigation.Jump(map,ship,query,default));
    }
}
