using System.IO;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using EveDealer.Desktop.Services;
using MaoshaPort.Starmap;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class CcpDataTests
{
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
            var now=DateTimeOffset.UtcNow;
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
            gateway.BuildIncursions(atlas.Map,[],later);
            var history=new IntelHistory(db);
            Assert.Equal(invasion.Id,Assert.Single(history.History(null).Items).Id);
            Assert.Equal(later,history.Detail(invasion.Id).EndedAt);
        }
        finally {File.Delete(file);}
    }

    [Fact]
    public void JumpUsesRealDistanceAndHonoursSecurityWaypointsAndAvoidance()
    {
        var map=new StarmapIndex(new StarmapResponse{
            Systems=[new(){Id=1,Position=[0,0,0]},new(){Id=2,Position=[3,4,0]},new(){Id=3,Position=[6,8,0]},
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
