using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;

namespace EveDealer.Tests;

public sealed class BlueprintAuditTests
{
    [Fact]
    public void MaterialRoundingUsesTheWholeJob()
    {
        Assert.Equal(98,IndustryEngine.CalcRequiredMaterial(100,1,0,1.996,false));
        Assert.Equal(197,IndustryEngine.CalcRequiredMaterial(100,2,0,1.996,false));
        Assert.Equal(3,IndustryEngine.CalcRequiredMaterial(1,3,10,10,false));
        Assert.Equal(98,ManufacturingScheduler.MaterialQuantity(100,1,0,.98004m));
    }

    [Fact]
    public void InventionSeparatesExpectedOutputAndUnpricedOptions()
    {
        var options=IndustryEngine.SimulateInvention(.25,10,100,1,10);
        var plain=Assert.Single(options,x=>x.HasPrice);
        Assert.Equal(0,plain.DecryptorTypeId);
        Assert.Equal(400,plain.ExpectedCostPerBpc);
        Assert.Equal(4,plain.ExpectedAttemptsForTarget);
        Assert.Equal(11,plain.AttemptsFor95Confidence);
        Assert.Equal(1100,plain.BudgetFor95Confidence);
        static int Attempts(int count)=>IndustryEngine.SimulateInvention(.5,1,100,1,count).Single(x=>x.DecryptorTypeId==0).AttemptsFor95Confidence;
        Assert.Equal(8,Attempts(2));
        Assert.InRange(Attempts(3000),6120,6140);
        Assert.Equal(-1,Attempts(10001));
        Assert.All(options.Skip(1),x=>Assert.False(x.HasPrice));
    }

    [Fact]
    public void ReactionIgnoresBlueprintEfficiencyAndRequiresARecipe()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var store=new IndustryStore(db);
            store.ReplaceSdeIndustryData([new(22,"reaction",120,0),new(23,"manufacturing",90,10)],
                [new(22,"reaction",34,100)],[new(22,"reaction",35,2,null),new(23,"manufacturing",37,1,null)],[],[]);
            db.ReplaceGlobalPrices([new(34,null,2)]);
            var engine=new IndustryEngine(db,store,null!);
            var result=engine.CalculateBlueprint(22,"reaction",2,10,20,2,25)!;
            Assert.Equal(196,Assert.Single(result.Materials).RequiredQty);
            Assert.Equal(180,result.TimeSeconds);
            Assert.Equal(0,result.Me);
            Assert.Equal(0,result.Te);
            Assert.Equal(400,result.Eiv);
            Assert.False(result.HasAdjustedPrices);
            Assert.Null(engine.CalculateBlueprint(23));
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void ProductionChainRequiresUniqueDeterministicComponentsAndRejectsCycles()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var store=new IndustryStore(db);
            var engine=new IndustryEngine(db,store,null!);
            const string m="manufacturing";
            void Setup(double chance)=>store.ReplaceSdeIndustryData([new(10,m,60,1),new(11,m,60,1)],
                [new(10,m,101,5),new(11,m,100,2)],[new(10,m,100,1,null),new(11,m,101,1,chance)],[],[]);
            Setup(.5);
            var root=engine.CalculateBlueprint(10)!;
            var external=engine.ExpandProduction(root,3,10000002,0,0);
            Assert.Single(external.Jobs);
            Assert.Equal(5,external.Purchases[101]);
            Setup(1);
            Assert.Throws<InvalidOperationException>(()=>engine.ExpandProduction(root,3,10000002,0,0));
            Assert.Equal(5,engine.ExpandProduction(root,1,10000002,0,0).Purchases[101]);
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void ProductionTimeDoesNotOverflowInt32()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"test.db"));
            var store=new IndustryStore(db);
            store.ReplaceSdeIndustryData([new(691,"manufacturing",6000,30)],
                [new(691,"manufacturing",34,32000)],[new(691,"manufacturing",587,1,null)],[],[]);
            var engine=new IndustryEngine(db,store,null!);
            Assert.Equal(2400000000d,engine.CalculateBlueprint(691,runs:400000)!.TimeSeconds);
        }
        finally{dir.Delete(true);}
    }
}
