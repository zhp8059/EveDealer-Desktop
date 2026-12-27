using EveDealer.Core.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class ShoppingTrialExportTests
{
    [Fact]
    public void SelectedSiteAndTransfersShareOneSnapshotAndProduceTheDisplayedShortage()
    {
        var snapshot=new ScheduleSnapshot{
            Recipes=new Dictionary<int,ScheduleRecipe>{{100,new(100,[new(999,true,1)],[new(34,"三钛合金",10)],[])}},
            Blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>{{new("corp:7",100,1),new(1,100,0,0,-1,-1,false,100)}},
            StockByScope=new Dictionary<string,IReadOnlyDictionary<int,long>>{{"corp:7",new Dictionary<int,long>{{34,100}}}}};
        var job=new ScheduleOrder("测试","corp:7",1,100,1);
        var result=BatchView.TrialShopping(snapshot,[job,job],
            [new("corp:7",34,1,3),new("corp:7",34,2,5),new("char:7",34,2,20)],1);
        var material=Assert.Single(result.Materials);
        Assert.Equal((20L,3L,5L,12L),(material.Needed,material.Stock,material.Incoming,material.Buy));
        Assert.Equal(5,Assert.Single(result.Transfers).Quantity);
        var moved=BatchView.TrialShopping(snapshot,[job,job],
            [new("corp:7",34,1,3),new("corp:7",34,2,5),new("char:7",34,2,20)],2);
        var other=Assert.Single(moved.Materials);
        Assert.Equal((5L,3L,12L),(other.Stock,other.Incoming,other.Buy));
        foreach(long stamp in new[]{0L,10000L})
        {
            Assert.Null(Procurement.Quote.For(material.Buy,10000002,stamp,10601,[new(6,20,1)]).Budget);
            Assert.Equal("三钛合金 12",Assert.Single(BatchView.BuildTrialMultibuyLines(result.Materials)));
        }
    }

    [Fact]
    public void Trial_multibuy_lines_include_only_positive_net_shortages_in_material_order()
    {
        var rows=new[]
        {
            new ShoppingMaterial(34,"三钛合金",100,40,20,5),
            new ShoppingMaterial(35,"类晶体胶矿",50,50,0,0),
            new ShoppingMaterial(36,"同位素",12345,0,0,345)
        };
        Assert.Equal(["三钛合金 35","同位素 12000"],BatchView.BuildTrialMultibuyLines(rows));
    }

    [Fact]
    public void Fully_covered_or_empty_requirements_produce_no_multibuy_text()
    {
        Assert.Empty(BatchView.BuildTrialMultibuyLines([]));
        Assert.Empty(BatchView.BuildTrialMultibuyLines([new ShoppingMaterial(34,"三钛合金",10,5,5,0)]));
    }
}
