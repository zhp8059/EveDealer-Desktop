using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Tests;

public sealed class ManufacturingShoppingTests
{
    static ScheduleRecipe Recipe(int bp,int product,params (int Type,long Qty)[] mats)=>new(bp,[new(product,true,1)],mats.Select(m=>new ScheduleMaterial(m.Type,"材料"+m.Type,m.Qty)).ToList(),[]);
    static ScheduleSnapshot Snapshot(int raw900=2)
    {
        var recipes=new Dictionary<int,ScheduleRecipe>
        {
            [10]=new(10,[new(100,true,1)],[new(900,"原料甲",raw900)],[]),
            [20]=Recipe(20,200,(100,3),(901,1)),
            [30]=Recipe(30,300,(301,1)),[31]=Recipe(31,301,(300,1)),
            [40]=Recipe(40,400,(5,0))
        };
        var blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>
        {
            [new("char:1",10,1)]=new(1,10,0,0,-2,3,false,1000),
            [new("char:1",20,2)]=new(2,20,0,0,-2,2,false,1000),
            [new("char:2",10,3)]=new(3,10,0,0,-2,1,false,1000),
            [new("char:1",10,4)]=new(4,10,0,0,-2,1,false,1000),
            [new("char:1",30,5)]=new(5,30,0,0,-2,1,false,1000),[new("char:1",31,6)]=new(6,31,0,0,-2,1,false,1000),
            [new("char:1",40,7)]=new(7,40,0,0,-2,1,false,1000)
        };
        return new(){Recipes=recipes,Blueprints=blueprints,StockByScope=new Dictionary<string,IReadOnlyDictionary<int,long>>{[ "char:1"]=new Dictionary<int,long>{{900,5},{901,1}}}};
    }

    [Fact]
    public void Gross_stock_and_planned_output_deductions_follow_legacy_order_per_scope()
    {
        var snapshot=Snapshot();var jobs=new[] { new ShoppingOrder("char:1",2,20,2),new ShoppingOrder("char:1",1,10,3) };
        var gross=ManufacturingShoppingCalculator.Calculate(snapshot,jobs).ToDictionary(r=>r.TypeId);
        Assert.Equal(6,gross[100].Needed);Assert.Equal(0,gross[100].Stock);Assert.Equal(6,gross[100].Buy);
        Assert.Equal(6,gross[900].Needed);Assert.Equal(2,gross[901].Needed);
        var stocked=ManufacturingShoppingCalculator.Calculate(snapshot,jobs,useStock:true).ToDictionary(r=>r.TypeId);
        Assert.Equal(5,stocked[900].Stock);Assert.Equal(1,stocked[900].Buy);Assert.Equal(1,stocked[901].Stock);Assert.Equal(1,stocked[901].Buy);
        Assert.Equal(6,stocked[100].Buy);
        var planned=ManufacturingShoppingCalculator.Calculate(snapshot,jobs,useStock:true,usePlannedOutput:true).ToDictionary(r=>r.TypeId);
        Assert.Equal(6,planned[100].Needed);Assert.Equal(0,planned[100].Stock);Assert.Equal(3,planned[100].Planned);Assert.Equal(3,planned[100].Buy);
        Assert.Equal(1,planned[900].Buy);Assert.Equal(1,planned[901].Buy);
        Assert.DoesNotContain(200,planned.Keys);
    }

    [Fact]
    public void Rounding_is_per_job_and_scopes_are_aggregated_only_after_deduction()
    {
        var snapshot=Snapshot(5);
        var twoJobs=ManufacturingShoppingCalculator.Calculate(snapshot,[new("char:2",3,10,1,.5m),new("char:1",4,10,1,.5m)],useStock:true,usePlannedOutput:true);
        var raw=twoJobs.Single(r=>r.TypeId==900);
        Assert.Equal(6,raw.Needed);Assert.Equal(3,raw.Stock);Assert.Equal(3,raw.Buy);
    }

    [Fact]
    public void Transfer_suggestions_only_fill_remaining_gap_from_other_sites_of_same_scope_largest_available_first()
    {
        var snapshot=Snapshot();var jobs=new[] { new ShoppingOrder("char:1",2,20,2),new ShoppingOrder("char:1",1,10,3) };
        var locations=new[]
        {
            new ShoppingStockLocation("char:1",900,100,4),new ShoppingStockLocation("char:1",900,101,2),new ShoppingStockLocation("char:1",900,7,50),
            new ShoppingStockLocation("char:2",900,100,99)
        };
        var result=ManufacturingShoppingCalculator.CalculateWithTransfers(snapshot,jobs,useStock:true,usePlannedOutput:true,locations,targetSite:7);
        var raw=result.Materials.Single(r=>r.TypeId==900);Assert.Equal(5,raw.Stock);Assert.Equal(1,raw.Incoming);Assert.Equal(0,raw.Buy);
        var move=Assert.Single(result.Transfers);Assert.Equal(("char:1",900,100L,7L,1L),(move.Scope,move.TypeId,move.FromSiteId,move.ToSiteId,move.Quantity));Assert.Equal("原料甲",move.MaterialName);
        Assert.Equal(1,result.Materials.Single(r=>r.TypeId==901).Buy);
        Assert.Throws<ArgumentException>(()=>ManufacturingShoppingCalculator.CalculateWithTransfers(snapshot,jobs,false,false,locations,7));
        Assert.Throws<ArgumentException>(()=>ManufacturingShoppingCalculator.CalculateWithTransfers(snapshot,jobs,true,false,[],null));
        var noTransfer=ManufacturingShoppingCalculator.CalculateWithTransfers(snapshot,jobs,true,false,[],7);Assert.Empty(noTransfer.Transfers);Assert.Equal(1,noTransfer.Materials.Single(r=>r.TypeId==900).Buy);
    }

    [Fact]
    public void SequentialOrdersRoundIndependentlyAndConsumeEachBalanceOnce()
    {
        var snapshot=Snapshot(5);
        var order=new ShoppingOrder("char:1",1,10,1,.5m);
        var result=ManufacturingShoppingCalculator.CalculateWithTransfers(snapshot,[order,order,order],
            true,true,[new("char:1",900,2,2),new("char:2",900,3,100)],1,sequentialJobs:true);
        var row=Assert.Single(result.Materials);
        Assert.Equal((9L,5L,2L,2L),(row.Needed,row.Stock,row.Incoming,row.Buy));
        Assert.Equal(2,Assert.Single(result.Transfers).Quantity);
        Assert.Throws<ArgumentException>(()=>ManufacturingShoppingCalculator.CalculateWithTransfers(
            snapshot,[order,order with {Runs=3}],sequentialJobs:true));
    }

    [Fact]
    public void SwitchToExternalPurchaseReplacesPlannedPartsAndDropsTheirIngredients()
    {
        var snapshot=Snapshot();
        var root=new ShoppingOrder("char:1",2,20,2);
        var part=new ShoppingOrder("char:1",1,10,3);
        ShoppingMaterial[] Rows(params ShoppingOrder[] jobs)=>ManufacturingShoppingCalculator.CalculateWithTransfers(
            snapshot,jobs,true,true,[new("char:1",100,2,2)],1).Materials.ToArray();
        var made=Rows(root,part);
        var bought=Rows(root);
        Assert.Equal(1,made.Single(x=>x.TypeId==900).Buy);
        Assert.Equal(1,made.Single(x=>x.TypeId==100).Buy);
        Assert.Equal(4,bought.Single(x=>x.TypeId==100).Buy);
        Assert.DoesNotContain(bought,x=>x.TypeId==900);
        Assert.All(bought,x=>Assert.Equal(x.Needed,x.Stock+x.Planned+x.Incoming+x.Buy));
    }

    [Fact]
    public void Duplicate_instance_missing_me_or_cycles_are_rejected_without_partial_rows()
    {
        var snapshot=Snapshot();var duplicate=new ShoppingOrder("char:1",1,10,1);
        var ex=Assert.Throws<ArgumentException>(()=>ManufacturingShoppingCalculator.Calculate(snapshot,[duplicate,duplicate]));Assert.Contains("同一蓝图实例",ex.Message);
        var noMe=new ScheduleSnapshot{Recipes=snapshot.Recipes,Blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>{[new("char:1",10,1)]=new(1,10,null,0,-2,1,false,1000)}};
        Assert.Contains("缺少 ME",Assert.Throws<ArgumentException>(()=>ManufacturingShoppingCalculator.Calculate(noMe,[duplicate])).Message);
        var cycle=Assert.Throws<InvalidOperationException>(()=>ManufacturingShoppingCalculator.Calculate(snapshot,[new("char:1",5,30,1),new("char:1",6,31,1)],usePlannedOutput:true));
        Assert.Contains("循环依赖",cycle.Message);
        Assert.Throws<ArgumentException>(()=>ManufacturingShoppingCalculator.Calculate(snapshot,[new("char:1",1,10,1,0m)]));
    }
}
