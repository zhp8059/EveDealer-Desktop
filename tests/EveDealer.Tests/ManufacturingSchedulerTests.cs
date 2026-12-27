using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Tests;

public sealed class ManufacturingSchedulerTests
{
    static readonly SchedulePilot Skilled=new(1,"合成角色甲",10,new Dictionary<int,int>{{3387,1},{3380,2},{3388,1},{3389,3}},[0,0]);
    static readonly SchedulePilot Missing=new(2,"合成角色乙",10,new Dictionary<int,int>{{3389,1}},[0]);
    static readonly ScheduleRecipe Simple=new(100,[new(500,true,2)],[new(999,"原料",5)],[]);
    static readonly ScheduleRecipe Consumer=new(101,[new(600,true,1)],[new(500,"中间件",3)],[new(3389,3,"制造技能")]);

    static ScheduleSnapshot Snapshot(IReadOnlyList<SchedulePilot>? pilots=null,long? bpcRuns=10,bool undelivered=false,int? me=8,int? te=10,long? baseTime=1000,IReadOnlyDictionary<string,IReadOnlyDictionary<int,long>>? stock=null,long? rawQuantity=-1)
    {
        return new()
        {
            Pilots=pilots??[Skilled,Missing],
            Blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>
            {
                [new("char:1",100,1)]=new(1,100,me,te,rawQuantity,bpcRuns,undelivered,baseTime),
                [new("char:1",100,2)]=new(2,100,me,te,rawQuantity,bpcRuns,undelivered,baseTime),
                [new("corp:10",100,3)]=new(3,100,me,te,rawQuantity,bpcRuns,undelivered,baseTime),
                [new("char:1",101,4)]=new(4,101,me,te,rawQuantity,bpcRuns,undelivered,baseTime)
            },
            Recipes=new Dictionary<int,ScheduleRecipe>{[100]=Simple,[101]=Consumer},
            StockByScope=stock??new Dictionary<string,IReadOnlyDictionary<int,long>>()
        };
    }

    [Fact]
    public void Positive_run_assigns_best_skilled_pilot_first_slot_with_skill_and_TE_duration()
    {
        var plan=ManufacturingScheduler.Build(Snapshot(),[new("合成蓝图", "char:1",1,100,2)]);
        var row=Assert.Single(plan);
        Assert.Equal("合成角色甲 #1",row.Pilot);Assert.Equal(1,row.Slot);Assert.Equal("合成蓝图",row.BlueprintName);Assert.Equal(1,row.InstanceId);Assert.Equal(2,row.Runs);
        Assert.Equal(TimeSpan.Zero,row.Start);
        Assert.Equal(TimeSpan.FromSeconds(1606),row.Finish);
        Assert.Equal(TimeSpan.FromSeconds(1606),row.Duration);
        Assert.Equal("",row.Parents);
    }

    [Fact]
    public void Sequential_runs_on_one_instance_advance_readiness_and_use_next_free_slot()
    {
        var plan=ManufacturingScheduler.Build(Snapshot(),[new("合成蓝图","char:1",1,100,2),new("合成蓝图","char:1",1,100,1)]);
        Assert.Equal(2,plan.Count);
        Assert.Equal(1,plan[0].Slot);Assert.Equal(TimeSpan.Zero,plan[0].Start);Assert.Equal(TimeSpan.FromSeconds(1606),plan[0].Finish);
        var second=plan[1];
        Assert.Equal(TimeSpan.FromSeconds(1606),second.Start);
        // The second order is placed on whichever slot is free earliest; its readiness waits for the first run.
        Assert.Equal(TimeSpan.FromSeconds(1606+803),second.Finish);
        Assert.Equal(TimeSpan.FromSeconds(1606),second.Start);
    }

    [Fact]
    public void Recommendation_records_missing_skill_and_missing_slots_without_throwing_when_options_requested()
    {
        var choices=new List<SchedulePilotOption>();
        var limited=new SchedulePilot(1,"合成角色乙",10,new Dictionary<int,int>{{3389,1}},[0]);
        var plan=ManufacturingScheduler.Build(Snapshot(pilots:[limited]),[new("受限蓝图","char:1",4,101,1)],options:choices);
        Assert.Empty(plan);
        var choice=Assert.Single(choices);
        Assert.Equal("合成角色乙 #1 制造技能 #3389 1 → 3 级",choice.Pilot+" "+choice.Reason);
        Assert.Equal("受限",choice.Status);
        Assert.Null(choice.Duration);
        var none=Assert.Throws<InvalidOperationException>(()=>ManufacturingScheduler.Build(Snapshot(pilots:[limited]),[new("受限蓝图","char:1",4,101,1)]));
        Assert.Contains("制造技能 #3389 1 → 3 级",none.Message);
    }

    [Fact]
    public void Corporation_blueprint_can_be_installed_by_matching_corp_pilot_only()
    {
        var plan=ManufacturingScheduler.Build(Snapshot(),[new("军团蓝图","corp:10",3,100,1)]);
        var row=Assert.Single(plan);
        Assert.StartsWith("合成角色甲 #1",row.Pilot);
        var noOwner=Snapshot(pilots:[new SchedulePilot(3,"外人",99,new Dictionary<int,int>{{3389,5}, {3387,3}, {3380,5}, {3388,5}},[0])]);
        Assert.Throws<InvalidOperationException>(()=>ManufacturingScheduler.Build(noOwner,[new("军团蓝图","corp:10",3,100,1)]));
    }

    [Fact]
    public void SharedCorpStockCoversOnlyFirstOrderAndOnlyRequiredProductionBlocksTheNext()
    {
        var pilots=new[]{Skilled with {FreeSlots=[0]}, Missing with {SkillLevels=new Dictionary<int,int>{{3389,3}},FreeSlots=[0]}};
        var data=Snapshot();
        var stock=new Dictionary<string,IReadOnlyDictionary<int,long>>{{"corp:10",new Dictionary<int,long>{{500,3}}}};
        var inventory=new ScheduleSnapshot{Pilots=pilots,Recipes=data.Recipes,StockByScope=stock,
            Blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>{
                [new("corp:10",101,1)]=new(1,101,0,0,-1,-1,false,1000),
                [new("corp:10",101,2)]=new(2,101,0,0,-1,-1,false,1000),
                [new("corp:10",100,3)]=new(3,100,0,0,-1,-1,false,1000)}};
        ScheduleOrder[] jobs=[new("甲","corp:10",1,101,1),new("乙","corp:10",2,101,1),new("前置","corp:10",3,100,2)];
        var plan=ManufacturingScheduler.Build(inventory,jobs,true,useStock:true);
        Assert.Equal("",plan[0].Parents);
        Assert.Equal(TimeSpan.FromSeconds(892),plan[0].Finish);
        Assert.Equal(TimeSpan.Zero,plan[1].Start);
        Assert.Equal(TimeSpan.FromSeconds(2000),plan[1].Finish);
        Assert.Equal("3",plan[2].Parents);
        Assert.Equal(plan[1].Finish,plan[2].Start);
        Assert.Equal(TimeSpan.FromSeconds(2892),plan[2].Finish);
        foreach(var group in plan.GroupBy(x=>(x.Pilot,x.Slot)))
            Assert.All(group.Zip(group.Skip(1)),pair=>Assert.True(pair.First.Finish<=pair.Second.Start));
        var list=ManufacturingShoppingCalculator.Calculate(inventory,jobs.Select(j=>new ShoppingOrder(j.Scope,j.InstanceId,j.BlueprintTypeId,j.Runs)).ToArray(),true,true);
        var shared=list.Single(x=>x.TypeId==500);
        Assert.Equal((6L,3L,3L,0L),(shared.Needed,shared.Stock,shared.Planned,shared.Buy));
    }

    [Fact]
    public void DependenciesUseEachOrdersFacilityMaterialFactor()
    {
        var jobs=new ScheduleOrder[]{new("成品","char:1",4,101,2,MaterialFactor:.7m),new("中间件","char:1",1,100,2)};
        var snapshot=Snapshot();
        var plan=ManufacturingScheduler.Build(snapshot,jobs,dependencies:true);
        Assert.Equal(2,plan.Count);
        Assert.Equal(plan[0].Finish,plan[1].Start);
        Assert.Equal(4,ManufacturingScheduler.MaterialQuantity(3,2,8,.7m));
    }

    [Fact]
    public void Dependencies_wait_for_deterministic_producer_and_validate_shortage_or_stock()
    {
        var orders=new List<ScheduleOrder> { new("成品","char:1",4,101,2),new("中间件","char:1",1,100,1) };
        var shortage=Assert.Throws<InvalidOperationException>(()=>ManufacturingScheduler.Build(Snapshot(),orders,dependencies:true));
        Assert.Contains("前置产量不足：需求 6，产出 2，库存抵扣 0，缺少 4",shortage.Message);

        var stock=new Dictionary<string,IReadOnlyDictionary<int,long>>{["char:1"]=new Dictionary<int,long>{{500,4}}};
        var stocked=ManufacturingScheduler.Build(Snapshot(stock:stock),orders,dependencies:true,useStock:true);
        Assert.Equal(2,stocked.Count);
        Assert.Equal(["中间件","成品"],stocked.Select(p=>p.BlueprintName));
        Assert.Equal("1",stocked[1].Parents);
        Assert.True(stocked[1].Start>=stocked[0].Finish);
    }

    [Fact]
    public void Dependency_cycle_is_rejected_and_material_rounding_matches_legacy_ceiling()
    {
        var cyclic=new ScheduleSnapshot
        {
            Pilots=[Skilled],
            Blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>
            {
                [new("char:1",200,11)]=new(11,200,10,20,-1,10,false,100),
                [new("char:1",201,12)]=new(12,201,10,20,-1,10,false,100)
            },
            Recipes=new Dictionary<int,ScheduleRecipe>
            {
                [200]=new(200,[new(202,true,1)],[new(203,"B",1)],[new(3389,3,"制造技能")]),
                [201]=new(201,[new(203,true,1)],[new(202,"A",1)],[new(3389,3,"制造技能")])
            }
        };
        var error=Assert.Throws<InvalidOperationException>(()=>ManufacturingScheduler.Build(cyclic,
            [new("A","char:1",11,200,1),new("B","char:1",12,201,1)],dependencies:true));
        Assert.Contains("依赖循环",error.Message);
        Assert.Equal(9,ManufacturingScheduler.MaterialQuantity(5,2,10,0.98m));
        Assert.Equal(2,ManufacturingScheduler.MaterialQuantity(1,2,10,1m));
        Assert.Throws<ArgumentException>(()=>ManufacturingScheduler.MaterialQuantity(5,2,11,1m));
    }

    [Theory]
    [InlineData(1L,-1L,false,8,10,1000L)]
    [InlineData(null,0L,false,8,10,1000L)]
    [InlineData(10L,-1L,true,8,10,1000L)]
    [InlineData(10L,-1L,false,8,-1,1000L)]
    [InlineData(10L,-1L,false,8,21,1000L)]
    [InlineData(10L,-1L,false,8,10,0L)]
    public void Insufficient_copies_undelivered_blueprints_invalid_ME_TE_or_time_are_rejected(long? runs,long? quantity,bool undelivered,int? me,int? te,long? time)
    {
        var snapshot=Snapshot(bpcRuns:runs,undelivered:undelivered,me:me,te:te,baseTime:time,rawQuantity:quantity);
        Assert.Throws<InvalidOperationException>(()=>ManufacturingScheduler.Build(snapshot,[new("坏蓝图","char:1",1,100,2)]));
    }
}
