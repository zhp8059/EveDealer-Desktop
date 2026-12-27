using System.IO;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Views;
using EveDealer.Desktop.Services;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class FormulaAuditTests
{
    [Theory]
    [InlineData(0,7.5,3)]
    [InlineData(1,6.675,2.7)]
    [InlineData(2,5.85,2.4)]
    [InlineData(3,5.025,2.1)]
    [InlineData(4,4.2,1.8)]
    [InlineData(5,3.375,1.5)]
    public void NeutralNpcRates(int level,double sales,double broker)
    {
        var f=MarketFees.Npc(level,level);
        Assert.Equal(sales,f.Sales,8);
        Assert.Equal(broker,f.Broker,8);
        Assert.Equal(1,MarketFees.Npc(5,5,10,10).Broker,8);
        Assert.False(MarketFees.Valid(double.NaN,0));
        Assert.False(MarketFees.Valid(97,3));
    }

    [Fact]
    public void CustomsInstallationAndInventionLimits()
    {
        Assert.Equal(720,PlanetsView.Customs(2,2,.05),8);
        Assert.Equal(24000,PlanetsView.Customs(4,1,.02),8);
        Assert.Throws<ArgumentOutOfRangeException>(()=>PlanetsView.Customs(1,1,double.NaN));
        Assert.Equal(4,new SettingsView.ExtendedSettings {SccSurcharge="4%"}.Scc);
        Assert.Equal(4,new SettingsView.ExtendedSettings {SccSurcharge="0.04"}.Scc);
        Assert.Equal(0,new SettingsView.ExtendedSettings {IncludeJobTax=false}.Scc);
        Assert.Equal(.8m*.85m*.95m,ManufacturingScheduler.SkillTime(new Dictionary<int,int>{{3380,5},{3388,5},{11442,5}},[11442,11442]));
        Assert.Throws<ArgumentException>(()=>IndustryEngine.SimulateInvention(0,1,1,1,1));
        Assert.All(IndustryEngine.SimulateInvention(.01,1,1,1,200000),r=>Assert.Equal(-1,r.AttemptsFor95Confidence));
        Assert.Equal(19000001,MarketSyncService.HistoryRegion(10000043,44992));
        Assert.Equal(10000043,MarketSyncService.HistoryRegion(10000043,34));
    }

    [Fact]
    public void HighestBidIgnoresOrderingButRejectsMissingAmounts()
    {
        static double? Read(string json)=>ExtendedServices.HighestBid(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement[]>(json)!);
        Assert.Equal(42,Read("""[{"amount":42},{"amount":31}]"""));
        Assert.Null(Read("[]"));
        Assert.Throws<InvalidDataException>(()=>Read("[{}]"));
    }

    [Fact]
    public void FuelUsesOnlyMatchingServicesAndSeparatesOnlineCost()
    {
        Dictionary<int,(int,double?,double?,double?)> fuel=new()
        {
            [35835]=(1406,null,null,-20),[35899]=(1322,10,720,null),[45009]=(1887,5,360,null)
        };
        var value=CorpDirectorView.FuelBudget(fuel,35835,[new("Reprocessing","online",0),new("Moon Drilling","online",0),new("Unknown","offline",0)]);
        Assert.Equal(312,value.Day);
        Assert.Equal(1080,value.Start);
        Assert.Null(CorpDirectorView.FuelBudget(fuel,35835,[new("Unknown","online",0)]).Day);
        Assert.Null(CorpDirectorView.FuelBudget(fuel,35835,[]).Day);
    }

    [Fact]
    public void MixedCargoCannotAssumeAllShipsArePackaged()
    {
        var rows=new HaulItem[]{new("A","ship",587,"1",2,2),new("A","ship",587,"1",2,1,27289)};
        Dictionary<int,decimal> sizes=new(){{587,2500}};
        Assert.Equal(32289,HaulEstimator.Estimate(rows,sizes,new(50000,0,0,0)).TotalVolume);
        Assert.False(HaulEstimator.Estimate(rows,sizes,new(10000,0,0,0)).Complete);
    }

    [Fact]
    public void SnapshotsPreserveUnknownAndLongVolumes()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            const int hub=10000002;
            s.Db.ReplaceHubOrders(hub,1,[new(hub,1,34,true,100,2,1),new(hub,2,34,true,90,2147483648L,1),
                new(hub,3,34,false,110,1,1),new(hub,4,34,false,110,2,1),new(hub,5,34,false,120,97,1)]);
            var quote=s.Db.LoadHubQuotes([34],[hub],true)[34][hub];
            Assert.Equal(2147483650L,quote.BuyVolume);
            Assert.Equal(2,quote.BestBuyVolume);
            Assert.Equal(100,quote.SellVolume);
            Assert.Equal(3,quote.BestSellVolume);
            var input=ProductionQuote.Prices(s,null,hub,[34]);
            Assert.Equal(110,input[34].Price);
            s.ExtendedStore.UpsertCustomPrice(34,"材料",85);
            Assert.Equal(85,ProductionQuote.Prices(s,null,hub,[34])[34].Price);
            var job=new IndustryJobRow(1,"character",7,1,1,1,8,2,10,20,5,0,"active",3600,"",""){CostKnown=false,SuccessfulRuns=3};
            s.Characters.ReplaceIndustryJobs(1,"character",[job],true);
            s.Characters.ReplaceIndustryJobs(1,"character",[],true);
            var old=Assert.Single(s.Characters.GetIndustryJobs());
            Assert.Equal("unconfirmed",old.Status);
            Assert.False(old.CostKnown);
            Assert.Equal(3,old.SuccessfulRuns);
            s.IndustryStore.ReplaceSdeIndustryData([new(10,"research_material",210,1)],
                [new(20,"manufacturing",34,50),new(21,"manufacturing",35,20)],
                [new(10,"invention",20,1,.4),new(10,"invention",21,1,.4)],[],[]);
            s.Db.ReplaceGlobalPrices([new(34,100,100)]);
            Assert.Null(s.IndustryStore.InventionBasis(10,21));
            s.Db.ReplaceGlobalPrices([new(34,100,100),new(35,50,50)]);
            Assert.Equal(100,s.IndustryStore.InventionBasis(10,20));
            Assert.Equal(20,s.IndustryStore.InventionBasis(10,21));
            var research=s.Industry.SimulateResearch(10,false,0,1,eiv:50000000,systemIndexPercent:0,facilityTaxPercent:0)!;
            Assert.Equal(20000,research.TotalCost,6);
            Assert.Equal(210,research.FirstLevelSeconds);
        }
        finally {Directory.Delete(dir.FullName,true);}
    }
}
