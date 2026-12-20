using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Tests;

public sealed class HaulEstimatorTests
{
    static readonly IReadOnlyDictionary<int,decimal> Sizes=new Dictionary<int,decimal>{{1,6m},{2,4m}};

    [Fact]
    public void Packing_matches_legacy_trip_counter_for_whole_items_and_bulk_freight()
    {
        Assert.Equal(3m,HaulEstimator.Trips([(6m,3)],10));
        Assert.Equal(1m,HaulEstimator.Trips([(4m,1),(6m,1)],10));
        Assert.Equal(1000m,HaulEstimator.Trips([(.01m,1_000_000_000L)],10000));
        Assert.Equal(0m,HaulEstimator.Trips([],10));
        Assert.Throws<ArgumentException>(()=>HaulEstimator.Trips([(6m,1)],0));
        Assert.Throws<ArgumentException>(()=>HaulEstimator.Trips([(11m,1)],10));
        Assert.Throws<ArgumentException>(()=>HaulEstimator.Trips([(6m,0)],10));
    }

    [Fact]
    public void Route_freight_matches_legacy_return_leg_and_owner_grouping_examples()
    {
        var row=new HaulItem("char:1","材料",1,"100",7,3);
        var partial=HaulEstimator.Estimate([row],Sizes,new(10,2,5,3));
        Assert.True(partial.Complete);Assert.Equal(18m,partial.TotalVolume);Assert.Equal(3m,partial.TotalTrips);Assert.Equal(2m,partial.TotalReturns);Assert.Equal(57m,partial.TotalCost);
        var full=HaulEstimator.Estimate([row],Sizes,new(10,2,5,3,ReturnLastTrip:true));
        Assert.Equal(60m,full.TotalCost);Assert.Equal(3m,full.TotalReturns);
        var small=row with {TypeId=2,Quantity=1};
        var separated=HaulEstimator.Estimate([small,small with {Owner="char:2"}],Sizes,new(10,3,0,0));
        Assert.Equal(2,separated.Routes.Count);Assert.Equal(8m,separated.TotalVolume);Assert.Equal(2m,separated.TotalTrips);Assert.Equal(0m,separated.TotalReturns);Assert.Equal(24m,separated.TotalCost);
        var route=Assert.Single(full.Routes);Assert.Equal("char:1",route.Owner);Assert.Equal("100",route.From);Assert.Equal(7,route.Destination);Assert.Equal(1,Assert.Single(route.Items).TypeId);
    }

    [Fact]
    public void Missing_volume_or_oversize_item_marks_only_that_route_unestimable_and_refuses_total()
    {
        var row=new HaulItem("char:1","材料",1,"100",7,1);
        var missing=HaulEstimator.Estimate([row],new Dictionary<int,decimal>(),new(10,0,0,0));
        Assert.False(missing.Complete);Assert.Null(missing.TotalCost);Assert.Equal(0m,missing.TotalTrips);
        Assert.Contains("缺少体积",Assert.Single(missing.Routes).Error);
        var oversize=HaulEstimator.Estimate([row],new Dictionary<int,decimal>{{1,11}},new(10,0,0,0));
        Assert.False(oversize.Complete);Assert.Contains("单件超出",Assert.Single(oversize.Routes).Error);
        Assert.Empty(HaulEstimator.Estimate([],Sizes,new(10,0,0,0)).Routes);
        Assert.Throws<ArgumentException>(()=>HaulEstimator.Estimate([row],Sizes,new(10,-1,0,0)));
        Assert.Throws<ArgumentException>(()=>HaulEstimator.Estimate([row],Sizes,new(0,0,0,0)));
    }
}
