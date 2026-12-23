using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Tests;

public class BattleClustersTests
{
    static Loss At(int id,BattlePoint? point,int system=1)=>
        new(id,"",DateTimeOffset.UnixEpoch.AddSeconds(id),system,null,new(1,2,3,4,5),point,[]);

    [Fact]
    public void LateBridgeConnectsAtExactly2000KmAndKeepsInputOrder()
    {
        Loss[] data=[At(1,new(1e16,0,0)),At(2,new(-1_200_000,-1_600_000,0)),At(3,null),
            At(4,new(0,0,2_000_000)),At(5,new(0,0,0)),At(6,new(0,0,4_000_001)),At(7,new(0,0,0),2)];
        var groups=BattleClusters.Split(data);
        Assert.Equal(4,groups.Length);
        Assert.Equal(new long[]{2,4,5},groups[0].Select(k=>k.Id));
        Assert.Equal(new long[]{1,6,7},groups.Skip(1).Select(g=>Assert.Single(g).Id));
        Assert.Same(data[1],groups[0][0]);
        Assert.Empty(BattleClusters.Split([data[2]]));
    }

    [Fact]
    public void ThreeDimensionalDiagonalIsOutsideRadiusAndTiesUseFirstAppearance()
    {
        var groups=BattleClusters.Split([At(1,new(1_200_000,1_200_000,1_200_000)),At(2,new(0,0,0)),
            At(3,new(-1,0,0)),At(4,new(1_200_000,1_200_000,1_200_000))]);
        Assert.Equal(2,groups.Length);
        Assert.Equal(new long[]{1,4},groups[0].Select(k=>k.Id));
        Assert.Equal(new long[]{2,3},groups[1].Select(k=>k.Id));
    }

    [Fact]
    public void CoincidentLossesKeepTheirOriginalRecords()
    {
        var losses=Enumerable.Range(1,BattleImport.Limit).Select(i=>At(i,new(1e18,-1e18,20))).ToArray();
        Assert.Equal(losses,Assert.Single(BattleClusters.Split(losses)));
    }
}
