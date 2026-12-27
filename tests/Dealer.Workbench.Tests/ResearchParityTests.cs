using Dealer;
using EveDealer.Core.Services;
using Xunit;

namespace Dealer.Workbench.Tests;

public class ResearchParityTests
{
    [Fact]
    public void TwoLevelBantamPreviewAddsRoundedComponentsPerStep()
    {
        var me=new ResearchFees(293311.67881854286m,.96m*.748m,2,0,0);
        var te=me with {Factor=.96m*.79m};
        var steps=Research.Times(2100,0,2,1);
        Assert.Equal(155m,me.Cost(steps[0],.91m,2100));
        Assert.Equal(209m,te.Cost(steps[0],2.06m,2100));
        Assert.Equal(370m,steps.Sum(t=>me.Cost(t,.91m,2100)));
        Assert.Equal(498m,steps.Sum(t=>te.Cost(t,2.06m,2100)));
    }

    [Theory]
    [InlineData(811,105)]
    [InlineData(683,2100)]
    [InlineData(784,819)]
    public void FeesUseUnroundedBaseTime(int blueprint,int first)
    {
        var fees=new ResearchFees(50000000,1,2,0,0);
        var times=Research.Times(first,0,4,1);
        Assert.Equal(20000,fees.Cost(times[0],0,first));
        Assert.Equal(Research.Times(first,0,2,1).Sum(),times[0]+times[1]);
        Assert.Equal(times.Sum()*.5m,Research.Times(first,0,4,.5m).Sum());
        Assert.Equal(fees.Cost(times[0],0,first), (fees with {Factor=.8m}).Cost(times[0],0,first));
        Assert.Equal(fees.Cost(times[0],4,first), (fees with {Factor=.8m}).Cost(times[0],5,first));
        if(blueprint==784)
        {
            Assert.Equal(11029.2m,times.Sum());
            Assert.Equal(269333m,times.Sum(time=>fees.Cost(time,0,first)));
        }
    }
}
