using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Tests;

public sealed class MainScheduleAllocatorTests
{
    static readonly ScheduleRecipe Recipe=new(100,[new(500,true,1)],[],[new(3389,3,"制造技能")]);
    static readonly SchedulePilot Skilled=new(1,"合成角色甲",10,new Dictionary<int,int>{{3380,2},{3388,1},{3389,3}},[0]);
    static readonly SchedulePilot Limited=new(2,"合成角色乙",10,new Dictionary<int,int>{{3389,1}},[0]);

    static ScheduleBlueprint Copy(long id,int runs,int te=10)=>new(id,100,8,te,-2,runs,false,1000);
    static ScheduleBlueprint Original(long id,int te=0)=>new(id,100,8,te,-1,-1,false,1000);

    [Fact]
    public void AllocationSkipsFasterOwnerWithoutASlot()
    {
        var snapshot=new ScheduleSnapshot
        {
            Pilots=[Skilled with {FreeSlots=[]},Skilled with {CharacterId=2,Name="乙"}],
            Recipes=new Dictionary<int,ScheduleRecipe>{{100,Recipe}},
            Blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>
            {
                [new("char:1",100,1)]=Original(1,20),[new("char:2",100,2)]=Original(2)
            }
        };
        var result=MainScheduleAllocator.Allocate(snapshot,[new("成品",100,2)]);
        Assert.Equal("char:2",Assert.Single(result.Orders).Scope);
        Assert.Equal(TimeSpan.FromSeconds(1785),Assert.Single(ManufacturingScheduler.Build(snapshot,result.Orders)).Finish);
    }

    [Fact]
    public void Skips_unqualified_owner_and_uses_next_eligible_copy_then_reports_exhaustion()
    {
        var snapshot=new ScheduleSnapshot
        {
            Pilots=[Skilled,Limited],
            Recipes=new Dictionary<int,ScheduleRecipe>{[100]=Recipe},
            Blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>
            {
                [new("char:2",100,1)]=Copy(1,5),[new("char:1",100,2)]=Copy(2,2)
            }
        };
        var result=MainScheduleAllocator.Allocate(snapshot,[new("成品",100,2,1m,.8m),new("追加",100,1)]);
        var order=Assert.Single(result.Orders);
        Assert.Equal("char:1",order.Scope);Assert.Equal(2,order.InstanceId);Assert.Equal(2,order.Runs);Assert.Equal(.8m,order.MaterialFactor);
        var notice=Assert.Single(result.Notices);
        Assert.Contains("追加",notice);
        Assert.Contains("制造技能 #3389 1 → 3 级",notice);
    }

    [Fact]
    public void Fastest_first_then_another_free_instance_finishes_earlier()
    {
        var fast=new SchedulePilot(3,"合成角色丙",10,new Dictionary<int,int>{{3380,4},{3388,4},{3389,5}},[0]);
        var snapshot=new ScheduleSnapshot
        {
            Pilots=[Skilled,fast],
            Recipes=new Dictionary<int,ScheduleRecipe>{[100]=Recipe},
            Blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>
            {
                [new("char:1",100,4)]=Original(4,0),[new("corp:10",100,3)]=Original(3,20)
            }
        };
        var demands=new[] { new MainScheduleDemand("首单",100,1),new MainScheduleDemand("次单",100,1) };
        var allocation=MainScheduleAllocator.Allocate(snapshot,demands);
        Assert.Empty(allocation.Notices);
        Assert.Equal(2,allocation.Orders.Count);
        Assert.Equal(new long[]{3,4},allocation.Orders.Select(o=>o.InstanceId));

        var plan=ManufacturingScheduler.Build(snapshot,allocation.Orders);
        Assert.Equal(2,plan.Count);
        Assert.StartsWith("合成角色丙 #3",plan[0].Pilot);
        Assert.StartsWith("合成角色甲 #1",plan[1].Pilot);
        Assert.Equal(TimeSpan.FromSeconds(591),plan[0].Duration);
        Assert.Equal(TimeSpan.Zero,plan[1].Start);
        Assert.Equal(TimeSpan.FromSeconds(892),plan[1].Finish);
        var single=new ScheduleSnapshot{Pilots=[fast],Recipes=snapshot.Recipes,
            Blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>{{new("corp:10",100,3),Original(3,20)}}};
        var sequential=ManufacturingScheduler.Build(single,MainScheduleAllocator.Allocate(single,demands).Orders);
        Assert.Equal(TimeSpan.FromSeconds(591),sequential[1].Start);
        Assert.Equal(TimeSpan.FromSeconds(1182),sequential[1].Finish);
    }

    [Theory]
    [InlineData(0,1)]
    [InlineData(1,0)]
    [InlineData(1,10.1)]
    public void Invalid_runs_or_facility_factor_is_rejected(int runs,double factor)
    {
        var snapshot=new ScheduleSnapshot{Pilots=[Skilled],Recipes=new Dictionary<int,ScheduleRecipe>{[100]=Recipe}};
        Assert.Throws<ArgumentException>(()=>MainScheduleAllocator.Allocate(snapshot,[new("坏需求",100,runs,(decimal)factor)]));
    }
}
