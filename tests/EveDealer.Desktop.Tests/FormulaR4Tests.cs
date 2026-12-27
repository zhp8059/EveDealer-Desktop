using System.IO;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class FormulaR4Tests : IDisposable
{
    const int J=10000002,A=10000043,SystemId=30000142;
    const long Now=1798286400;
    readonly DirectoryInfo dir=Directory.CreateTempSubdirectory();
    readonly DesktopServices app;
    public FormulaR4Tests()=>app=new(dir.FullName);
    public void Dispose()
    {
        app.Dispose();
        SqliteConnection.ClearAllPools();
        dir.Delete(true);
    }
    void Sql(string sql)
    {
        using var db=new SqliteConnection($"Data Source={app.Db.DbPath};Pooling=False");
        db.Open();
        using var command=db.CreateCommand();
        command.CommandText=sql;
        command.ExecuteNonQuery();
    }

    void SaleBook(long second=3,long minimum=1)
    {
        app.Db.ReplaceHubOrders(J,1,[new(J,1,34,false,50,20,1),new(J,2,22,true,120,1,1),
            new(J,3,22,true,20,second,minimum),new(J,4,22,false,140,1,1)]);
    }

    void SaleRecipe()
    {
        File.WriteAllText(Path.Combine(app.Config.DataDirectory,"settings-prefs.json"),
            """{"ProductPriceSource":"jita_buy","SalesTaxPercent":7.5,"BrokerFeePercent":3,"IncludeJobCost":false,"IncludeJobTax":false}""");
        app.Db.ReplaceSdeData("sale",[new(1,9,"蓝图","BP"),new(2,6,"物品","Item")],
            [new(10,1,"图","BP",1,1,true,null),new(22,2,"成品","Product",1,1,true,1),new(34,2,"材料","Material",1,1,true,1)],[],[]);
        app.IndustryStore.ReplaceSdeIndustryData([new(10,"manufacturing",60,1)],
            [new(10,"manufacturing",34,4)],[new(10,"manufacturing",22,4,null)],[],[]);
        app.Db.ReplaceGlobalPrices([new(34,1,1),new(22,150,150)]);
        SaleBook();
    }

    ContractsView.ContractAnalysisRow SingleCopy()
    {
        using var ctx=new ContractsView.AnalysisContext(app,J);
        var offer=new PublicContractRow(1,J,"item_exchange","BPC",1,1,100,0,0,0,"","","");
        var copy=new ContractsView.ContractItemDto{TypeId=10,IsIncluded=true,IsBlueprintCopy=true,
            Quantity=1,Runs=1,MaterialEfficiency=0,TimeEfficiency=0};
        return ctx.Analyze(offer,[copy])!;
    }

    [Fact]
    public void GlobalPriceAgeControlsBlueprintRankingProductAndLp()
    {
        SaleRecipe();
        File.WriteAllText(Path.Combine(app.Config.DataDirectory,"settings-prefs.json"),
            """{"IncludeJobCost":false,"IncludeJobTax":true}""");
        app.ExtendedStore.ReplaceSdeExtendedData([],[],[new(101,"商店","Store",null,"A","[]",true,false)]);
        var offer=new LpOfferRow(101,1,10,1,10,0,0,"[]");
        app.ExtendedStore.ReplaceLpOffers(101,[offer]);
        app.VerifiedLpCopies[(app.Db.GetSdeMeta("build_number",""),offer)]=1;
        var products=new ProductAnalysisService(app.Db);
        var query=new ProductAnalysisQuery{Mode=AnalysisMode.Manufacture,IndexReliable=true,InstallationPercent=4.25};
        void Check(bool valid)
        {
            var job=app.Industry.CalculateBlueprint(10,systemCostIndexPercent:0)!;
            Assert.Equal(valid,job.HasAdjustedPrices);
            Assert.Equal(valid,job.CanEstimateProfit);
            Assert.Equal(valid,app.Industry.ComputeProfitRanking(includeIndex:false).Any());
            Assert.Equal(valid,products.Analyze(query).Rows.Any());
            Assert.Equal(valid,LpStoreView.BestRate(app,101,10,"sell","sell").Rate.HasValue);
            Assert.Equal(valid,SingleCopy().Profit.HasValue);
        }
        Check(true);
        foreach(var stamp in new[]{"unixepoch()-86401","0","unixepoch()+3600"})
        {
            Sql($"UPDATE market_prices SET updated_at={stamp} WHERE type_id=34");
            Check(false);
            Assert.True(app.Industry.CalculateBlueprint(10,systemCostIndexPercent:0,facilityTaxPercent:0,sccTaxPercent:0)!.CanEstimateProfit);
        }
        app.ExtendedStore.UpsertCustomPrice(34,"材料",50);
        Check(false);
        app.Db.ReplaceGlobalPrices([new(34,1,1),new(22,150,150)]);
        Check(true);
    }

    [Fact]
    public void ContractCacheExpiresAtEarliestDailyPriceBoundary()
    {
        SaleRecipe();
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Sql($"UPDATE market_prices SET updated_at={now-86400+60} WHERE type_id=34");
        using var ctx=new ContractsView.AnalysisContext(app,J);
        Assert.Equal(now+60,ctx.ValidThrough);
    }

    [Fact]
    public void ProcurementRejectsExpiredReferenceValuesButKeepsNetQuantity()
    {
        SaleRecipe();
        File.WriteAllText(Path.Combine(app.Config.DataDirectory,"settings-prefs.json"),
            """{"MaterialPriceSource":"average","ProductPriceSource":"adjusted","SalesTaxPercent":0,"BrokerFeePercent":0}""");
        Sql($"UPDATE hub_sync SET stamp={Now};UPDATE market_prices SET updated_at={Now-86400}");
        Procurement Order()=>new(app,null,J,new Dictionary<int,long>{{34,4}},new Dictionary<int,long>{{34,1}},
            new Dictionary<int,long>{{22,1}},0,0,3600,at:Now);
        Assert.Contains("正式利润 -1.00",Order().Summary);
        Sql("UPDATE market_prices SET updated_at=updated_at-1 WHERE type_id=34");
        Assert.Contains("库存价值未知",Order().Summary);
        Assert.Equal("材料 3",Assert.Single(Order().Multibuy()));
        Sql("UPDATE market_prices SET updated_at=unixepoch()-86401");
        Assert.Empty(ProductionQuote.Prices(app,null,J,[34]));
        File.WriteAllText(Path.Combine(app.Config.DataDirectory,"settings-prefs.json"),"""{"MaterialPriceSource":"jita_sell"}""");
        Sql("UPDATE hub_sync SET stamp=unixepoch()-601");
        Assert.Empty(ProductionQuote.Prices(app,null,J,[34]));
        app.Db.ReplaceHubOrders(J,1,[new(J,1,34,false,50,20,1)],34);
        Assert.Equal(50,ProductionQuote.Prices(app,null,J,[34])[34].Price);
        Sql($"UPDATE hub_item_sync SET stamp={Now};UPDATE hub_sync SET stamp={Now}");
        File.WriteAllText(Path.Combine(app.Config.DataDirectory,"settings-prefs.json"),
            """{"MaterialPriceSource":"average","ProductPriceSource":"adjusted","SalesTaxPercent":0,"BrokerFeePercent":0}""");
        Sql($"UPDATE market_prices SET updated_at={Now} WHERE type_id=34;UPDATE market_prices SET updated_at={Now+1} WHERE type_id=22");
        Assert.Contains("暂停",Order().Summary);
        app.ExtendedStore.UpsertCustomPrice(22,"成品",160);
        Assert.Contains("正式利润 9.00",Order().Summary);
    }

    [Fact]
    public void InventionBasisAndInputsExpireIndependently()
    {
        app.IndustryStore.ReplaceSdeIndustryData([new(10,"invention",60,1)],
            [new(10,"invention",35,2),new(20,"manufacturing",34,4)],[new(10,"invention",20,10,.34)],[],[]);
        void Fresh()=>app.Db.ReplaceGlobalPrices([new(34,1000,100),new(35,1,20)]);
        double? Input()=>Assert.Single(app.IndustryStore.ActivityInputs(10,"invention")).Price;
        Fresh();
        Assert.Equal(80,app.IndustryStore.InventionBasis(10,20));
        Assert.Equal(20,Input());
        Sql("UPDATE market_prices SET updated_at=unixepoch()-86401 WHERE type_id=34");
        Assert.Null(app.IndustryStore.InventionBasis(10,20));
        Assert.Equal(20,Input());
        Fresh();
        Sql("UPDATE market_prices SET updated_at=0 WHERE type_id=35");
        Assert.Equal(80,app.IndustryStore.InventionBasis(10,20));
        Assert.Null(Input());
        Fresh();
        Assert.Equal(20,Input());
    }

    [Fact]
    public void OnlyZeroInstallationRateCanSkipMissingAdjustedPrice()
    {
        SaleRecipe();
        Sql("DELETE FROM market_prices WHERE type_id=34");
        BlueprintCalcResult Calc(double scc)=>app.Industry.CalculateBlueprint(10,systemCostIndexPercent:0,facilityTaxPercent:0,sccTaxPercent:scc)!;
        var free=Calc(0);
        Assert.False(free.HasAdjustedPrices);
        Assert.True(free.InstallationKnown);
        Assert.Equal(0,free.InstallFee);
        Assert.Equal(301.2,free.Profit,6);
        Assert.True(free.CanEstimateProfit);
        Assert.False(Calc(4).CanEstimateProfit);
        Assert.False(app.Industry.CalculateBlueprint(10,facilityTaxPercent:0,sccTaxPercent:0)!.InstallationKnown);
        Assert.Equal(301.2,Assert.Single(app.Industry.ComputeProfitRanking(includeIndex:false,facilityPercent:0,sccPercent:0)).Profit,6);
        Assert.Empty(app.Industry.ComputeProfitRanking(includeIndex:false,facilityPercent:0,sccPercent:4));
        var analysis=new ProductAnalysisService(app.Db);
        var query=new ProductAnalysisQuery{Mode=AnalysisMode.Manufacture,IndexReliable=true,InstallationPercent=0};
        Assert.Equal(75.3,Assert.Single(analysis.Analyze(query).Rows).Profit,6);
        Assert.Empty(analysis.Analyze(query with { InstallationPercent=4 }).Rows);
    }

    [Fact]
    public void ContractRespectsZeroFeeButRejectsIncompleteOrUncertainRecipes()
    {
        SaleRecipe();
        Sql("DELETE FROM market_prices WHERE type_id=34");
        Assert.Equal(201.2,SingleCopy().Profit!.Value,6);
        File.WriteAllText(Path.Combine(app.Config.DataDirectory,"settings-prefs.json"),"""{"IncludeJobCost":false,"IncludeJobTax":true}""");
        Assert.Null(SingleCopy().Profit);
        app.Db.ReplaceGlobalPrices([new(34,1,1)]);
        Assert.NotNull(SingleCopy().Profit);
        Sql("UPDATE sde_activity_products SET probability=.5");
        Assert.Null(SingleCopy().Profit);
        Sql("UPDATE sde_activity_products SET probability=1;UPDATE sde_blueprint_activities SET time_seconds=0");
        Assert.Null(SingleCopy().Profit);
        Sql("UPDATE sde_blueprint_activities SET time_seconds=60;UPDATE sde_activity_materials SET quantity=0");
        Assert.Null(SingleCopy().Profit);
        Sql("UPDATE sde_activity_materials SET quantity=4;UPDATE sde_activity_products SET quantity=0");
        Assert.Null(SingleCopy().Profit);
    }

    [Fact]
    public void RankingRequiresPublishedOutputButPreservesHistoricBlueprintSearch()
    {
        SaleRecipe();
        IReadOnlyList<ProfitRankRow> Rank()=>app.Industry.ComputeProfitRanking(includeIndex:false);
        Assert.Single(Rank());
        Sql("UPDATE sde_types SET published=0 WHERE type_id=22");
        Assert.Empty(Rank());
        Assert.Single(app.IndustryStore.SearchBlueprints("10"));
        Assert.NotNull(app.Industry.CalculateBlueprint(10));
        Assert.Null(SingleCopy().Profit);
        Sql("UPDATE sde_types SET published=1 WHERE type_id=22;UPDATE sde_activity_products SET probability=.5");
        Assert.Empty(Rank());
        Assert.Null(app.Industry.CalculateBlueprint(10));
        Sql("UPDATE sde_activity_products SET probability=1");
        Assert.Single(Rank());
        Sql("INSERT INTO sde_activity_products VALUES(10,'manufacturing',34,1,NULL)");
        Assert.Empty(Rank());
        Assert.Null(app.Industry.CalculateBlueprint(10));
    }

    [Fact]
    public void ProductAnalysisRejectsNonpositiveIngredientsAndAmbiguousOutputs()
    {
        SaleRecipe();
        var analysis=new ProductAnalysisService(app.Db);
        var query=new ProductAnalysisQuery{Mode=AnalysisMode.Manufacture,IndexReliable=true,MaterialPriceMode="average"};
        Assert.Single(analysis.Analyze(query).Rows);
        Sql("UPDATE sde_activity_materials SET quantity=0");
        Assert.Empty(analysis.Analyze(query).Rows);
        Sql("UPDATE sde_activity_materials SET quantity=4;INSERT INTO sde_activity_products VALUES(10,'manufacturing',34,1,NULL)");
        Assert.Empty(analysis.Analyze(query).Rows);
    }

    [Fact]
    public void CombinedPlansSellOnceAcrossAllBidsAndKeepShoppingListWhenShort()
    {
        SaleRecipe();
        Procurement Order(int runs=1)=>new(app,null,J,new Dictionary<int,long>{{34,4*runs}},new Dictionary<int,long>(),
            new Dictionary<int,long>{{22,4*runs}},0,0,60*runs,true);
        Assert.Contains("正式利润 -33.50",Order().Summary);
        var partial=Order(2);
        Assert.Contains("买盘不足",partial.Summary);
        Assert.Contains("4/8",partial.Summary);
        Assert.Contains("暂停",partial.Summary);
        Assert.Equal("材料 8",Assert.Single(partial.Multibuy()));
        SaleBook(7);
        Assert.Contains("净收入 240.50",Order(2).Summary);
        SaleBook(10,4);
        Assert.Contains("买盘不足",Order().Summary);
        Sql("UPDATE hub_sync SET stamp=unixepoch()-601");
        app.Db.ReplaceHubOrders(J,1,[new(J,1,34,false,50,20,1)],34);
        Assert.Contains("暂停",Order().Summary);
        app.ExtendedStore.UpsertCustomPrice(22,"成品",60);
        Assert.Contains("正式利润 22.00",Order().Summary);
    }

    [Fact]
    public void RankingAndBlueprintUseSameExecutableBidRevenue()
    {
        SaleRecipe();
        const IndustryEngine.Pricing bid=IndustryEngine.Pricing.Buy;
        BlueprintCalcResult Calc(double scale=100)=>app.Industry.CalculateBlueprint(10,systemCostIndexPercent:0,
            facilityTaxPercent:0,sccTaxPercent:0,product:bid,productPercent:scale)!;
        IReadOnlyList<ProfitRankRow> Rank()=>app.Industry.ComputeProfitRanking(productMode:bid,includeIndex:false,
            facilityPercent:0,sccPercent:0);
        Assert.Equal(-33.5,Assert.Single(Rank()).Profit,6);
        Assert.Equal(45,Calc().UnitProductPrice);
        Assert.Equal(180,Calc().GrossRevenue);
        Assert.Equal(90,Calc(50).GrossRevenue);
        Assert.Equal(-33.5,Calc().Profit,6);
        SaleBook(2);
        Assert.Empty(Rank());
        Assert.False(Calc().CanEstimateProfit);
        Assert.Equal(4,Assert.Single(Calc().Materials).RequiredQty);
        SaleBook(10,4);
        Assert.Empty(Rank());
        Assert.False(Calc().CanEstimateProfit);
        SaleBook();
        Sql("UPDATE hub_sync SET stamp=unixepoch()-601");
        app.Db.ReplaceHubOrders(J,1,[new(J,1,34,false,50,20,1)],34);
        Assert.Empty(Rank());
        Assert.False(Calc().CanEstimateProfit);
        app.ExtendedStore.UpsertCustomPrice(22,"成品",60);
        Assert.Equal(22,Assert.Single(Rank()).Profit,6);
        Assert.Equal(22,Calc().Profit,6);
    }

    [Fact]
    public void StationDepthAndStockAreIndependentOfClipboardQuantities()
    {
        File.WriteAllText(Path.Combine(app.Config.DataDirectory,"settings-prefs.json"),"""{"SalesTaxPercent":0,"BrokerFeePercent":0}""");
        app.Db.ReplaceSdeData("test",[new(1,6,"物品","Item")],[new(34,1,"三钛合金","Tritanium",1,1,true,1)],[],[]);
        app.ExtendedStore.UpsertCustomPrice(22,"成品",100);
        app.ExtendedStore.UpsertCustomPrice(34,"材料",5);
        void Seed(long last)
        {
            app.Db.ReplaceHubOrders(J,1,[new(J,1,34,false,6,1,1),new(J,2,34,false,8,1,1),
                new(J,3,34,false,10,last,1),new(J,4,35,false,5,3,1)]);
            app.Db.ReplaceHubOrders(A,1,[new(A,5,34,false,1,1,1)]);
            Sql($"UPDATE hub_sync SET stamp={Now}");
        }
        Procurement Order(int need=10,int held=6,long clock=Now,int hub=J)=>new(app,null,hub,
            new Dictionary<int,long>{{34,need}},new Dictionary<int,long>{{34,held}},new Dictionary<int,long>{{22,1}},5,0,3600,true,clock);
        Seed(1);
        var shortOrder=Order();
        var row=Assert.Single(shortOrder.Lines);
        Assert.Null(row.Selected.Budget);
        Assert.Contains("共 24.00，缺 1",row.Issue);
        Assert.Contains("缺 3",Order(hub:A).Summary);
        Assert.Contains("暂停",shortOrder.Summary);
        Assert.Equal("三钛合金 4",Assert.Single(shortOrder.Multibuy()));
        Seed(2);
        var valid=Order();
        Assert.Contains("整单预算 40.00",valid.Summary);
        Assert.Contains("现金需求 45.00",valid.Summary);
        Assert.Contains("正式利润 25.00",valid.Summary);
        Assert.Contains("库存价值 30.00",valid.Summary);
        Assert.Equal(34,Assert.Single(valid.Lines).Selected.Filled);
        Assert.Equal(24,Assert.Single(valid.Lines).Selected.First);
        Assert.Contains("过期",Order(clock:Now+601).Summary);
        Assert.Equal(1,Order(1,0,Now+1800,A).Lines[0].Selected.Budget);
        Assert.Contains("过期",Order(1,0,Now+1801,A).Summary);
        Assert.Equal(valid.Multibuy(),Order(clock:Now+601).Multibuy());
        Assert.Contains("时间未知",Order(clock:Now-1).Summary);
        Assert.NotNull(Order(clock:Now+600).Lines[0].Selected.Budget);
        var mixed=new Procurement(app,null,J,new Dictionary<int,long>{{34,2},{35,3}},new Dictionary<int,long>(),
            new Dictionary<int,long>{{22,1}},0,0,3600,at:Now);
        Assert.Contains("卖一估算 27.00　逐档采购 29.00　整单预算 31.00",mixed.Summary);
        app.ExtendedStore.DeleteCustomPrice(34);
        var held=Order(10,10,Now+601);
        Assert.Contains("整单预算 0.00",held.Summary);
        Assert.Contains("库存价值未知",held.Summary);
        Assert.Empty(held.Multibuy());
        foreach(long n in new[]{2147483647L,2147483648L})
        {
            app.Db.ReplaceHubOrders(J,1,[new(J,6,34,false,1,n,n),new(J,7,34,false,9,n,1)],34);
            Sql($"UPDATE hub_item_sync SET stamp={Now+601} WHERE type_id=34");
            Assert.Equal(36,Order(clock:Now+601).Lines[0].Selected.Budget);
            Assert.Equal(n,app.Db.GetTypeOrders(J,34,false)[0].MinVolume);
            Assert.Equal(2*n,app.Db.LoadHubQuotes([34,35],[J],true)[34][J].SellVolume);
            Assert.Equal(Now,app.Db.LoadHubQuotes([35],[J])[35][J].Stamp);
        }
    }

    [Fact]
    public void ThreePricesDoNotExtrapolateLastLevel()
    {
        var a=AppraisalService.MatchDepth([new(6,1,1),new(8,1,1),new(10,1,1)],3);
        Assert.Equal(18,a.Estimate);
        Assert.Equal(24,a.Filled);
        Assert.Equal(-2,28-a.Budget);
        var b=AppraisalService.MatchDepth([new(100,1,1),new(200,99,1)],100);
        Assert.Equal(10000,b.Estimate);
        Assert.Equal(19900,b.Filled);
        Assert.Equal(20000,b.Budget);
        Assert.Null(AppraisalService.WalkDepth([new(6,1,1)],4));
        Assert.Equal(24,AppraisalService.MatchDepth([new(6,1,1),new(6,3,1)],4).Budget);
        Assert.Throws<OverflowException>(()=>AppraisalService.MatchDepth([new(double.MaxValue,2,1)],2));
        Assert.Null(AppraisalService.BudgetUnitPrice([new(double.MaxValue,2,1)],2));
        Assert.Null(AppraisalService.BudgetUnitPrice([new(6,90,1)],91));
        Assert.Equal(10,AppraisalService.BudgetUnitPrice([new(6,1,1),new(10,2,1)],3));
        foreach(string raw in new[]{"NaN","Infinity","-Infinity","-1","1e308","1e999"})Assert.False(BatchView.TryFreight(raw,out _));
        Assert.True(BatchView.TryFreight("0",out _));
    }

    [Fact]
    public void ManufacturingUsesOnlyItsOwnCurrentIndex()
    {
        var store=app.IndustryStore;
        const string act="manufacturing";
        store.ReplaceSdeIndustryData([new(11,act,60,1)],[new(11,act,34,1)],[new(11,act,22,1,null)],[],[]);
        app.Db.ReplaceGlobalPrices([new(34,100000000,100000000),new(22,200000000,200000000)]);
        BlueprintCalcResult Run()=>app.Industry.CalculateBlueprint(11,systemFeeBonusPercent:20)!;
        Assert.False(Run().CanEstimateProfit);
        store.ReplaceCostIndices([new(SystemId,act,.05)]);
        Assert.Equal(8250000,Run().InstallFee,6);
        Assert.True(Run().CanEstimateProfit);
        Assert.False(store.Index(activity:"invention").Reliable);
        Assert.False(store.Index(activity:"reaction").Reliable);
        Assert.True(store.Index(enabled:false).Reliable);
        Assert.Equal(0,store.Index(enabled:false).Rate);
        Sql($"UPDATE cost_daily SET observed={Now}");
        Assert.False(store.Index(now:Now+86400).Reliable);
        Assert.False(store.Index(now:Now-1).Reliable);
        Assert.True(store.Index(now:Now).Reliable);
        Sql("DELETE FROM cost_indices");
        Assert.False(Run().CanEstimateProfit);
        store.ReplaceCostIndices([new(SystemId,act,0)]);
        Assert.Equal(4250000,Run().InstallFee,6);
        Assert.True(Run().CanEstimateProfit);
        Assert.Equal("手工指数",app.Industry.CalculateBlueprint(11,systemCostIndexPercent:3)!.Index!.Source);
    }

    [Fact]
    public void LpCopyCannotUseBlueprintMarketPriceWhenRecipeMissing()
    {
        app.Db.ReplaceSdeData("lp",[new(1,9,"蓝图","Blueprint")],[new(15932,1,"蓝图","BP",1,1,true,1)],[],[]);
        app.ExtendedStore.ReplaceSdeExtendedData([],[],[new(1000035,"商店","Store",null,"A","[]",true,false)]);
        app.ExtendedStore.ReplaceLpOffers(1000035,[new(1000035,4323,15932,5,168750,67500000,0,"[]")]);
        app.ExtendedStore.UpsertCustomPrice(15932,"蓝图",100000000);
        Assert.Null(LpStoreView.BestRate(app,1000035,168750,"buy","sell").Rate);
    }

    [Fact]
    public void LpCostAndRunsAreOfferSpecific()
    {
        var offer=new LpOfferRow(1000084,1,98846,1,270000,375000000,0,"[]");
        Assert.Equal(5,LpStoreView.LicensedRuns(offer));
        Assert.Null(LpStoreView.LicensedRuns(offer with {CorporationId=1000179}));
        Assert.Equal(5,LpStoreView.LicensedRuns(offer with {CorporationId=1000179,LpCost=150000}));
        Assert.Null(LpStoreView.LicensedRuns(offer with {Quantity=2}));
        var bomb=new LpOfferRow(1000035,4323,15932,5,168750,67500000,0,"[]");
        Assert.Equal(5,LpStoreView.LicensedRuns(bomb));
        Assert.Null(LpStoreView.LicensedRuns(bomb with {Quantity=1}));
        Assert.Null(LpStoreView.LicensedRuns(bomb with {OfferId=4324}));
        var loss=LpStoreView.NetValue(200000,50000,20000,30000,120000,1000,0,true);
        Assert.Equal(-20000,loss.Profit);
        Assert.Equal(-20,loss.Ratio);
        var ordinary=LpStoreView.NetValue(15000,0,0,0,0,1000,0,true);
        Assert.Equal(15,ordinary.Ratio);
        Assert.True(ordinary.Ratio>loss.Ratio);
        Assert.Null(LpStoreView.NetValue(15000,0,0,0,0,1000,0,false).Ratio);
        Assert.Null(LpStoreView.NetValue(15000,0,0,0,null,1000,0,true).Ratio);
        Assert.Null(LpStoreView.NetValue(15000,0,0,0,0,1000,1,true).Ratio);
        Assert.Null(LpStoreView.NetValue(15000,0,0,0,0,0,0,true).Ratio);
    }

    [Theory]
    [InlineData(false,.91,.748,.496,155,370,1202)]
    [InlineData(true,2.06,.79,.58,209,498,1405)]
    public void ResearchPreviewUsesBlueprintFirstLevel(bool te,double sci,double rigCost,double rigTime,int first,int total,int seconds)
    {
        app.IndustryStore.ReplaceSdeIndustryData([new(683,te?"research_time":"research_material",2100,1)],[],[],[],[]);
        var sim=app.Industry.SimulateResearch(683,te,0,2,.75*.85*.95*.8*rigTime,293311.67881854286,sci*.96*rigCost,2,0)!;
        Assert.Equal(5866,Math.Round(sim.Steps[0].Ptv));
        Assert.Equal(13967,Math.Round(sim.Steps.Sum(x=>x.Ptv)));
        Assert.Equal(first,sim.Steps[0].JobCost);
        Assert.Equal(total,sim.TotalCost);
        Assert.Equal(seconds,Math.Round(sim.TotalSeconds));
        var second=app.Industry.SimulateResearch(683,te,1,2,1,293311.67881854286,sci*.96*rigCost,2,0)!;
        Assert.Equal(total-first,second.TotalCost);
    }

    [Fact]
    public void InventionUsesSelectedTargetAndWholeCopies()
    {
        app.IndustryStore.ReplaceSdeIndustryData([new(10,"invention",10,1)],
            [new(20,"manufacturing",34,4),new(21,"manufacturing",35,6)],
            [new(10,"invention",20,10,.34),new(10,"invention",21,10,.34)],[],[]);
        app.Db.ReplaceGlobalPrices([new(34,10000000,1)]);
        Assert.Null(app.IndustryStore.InventionBasis(10,21));
        Assert.Null(app.IndustryStore.InventionBasis(11,20));
        Assert.Equal(800000,app.IndustryStore.InventionBasis(10,20));
        app.Db.ReplaceGlobalPrices([new(34,10000000,1),new(35,10000000,1)]);
        Assert.Equal(800000,app.IndustryStore.InventionBasis(10,20));
        Assert.Equal(1200000,app.IndustryStore.InventionBasis(10,21));
        Sql("DELETE FROM sde_activity_materials WHERE blueprint_type_id=21");
        Assert.Null(app.IndustryStore.InventionBasis(10,21));
        foreach(var n in new[]{1,10,11})
        {
            var row=IndustryEngine.SimulateInvention(.34,10,340000,1,n).Single(x=>x.HasPrice);
            Assert.Equal(100000*n,row.ExpectedPerRun*n,6);
            Assert.Equal(n==11?2000000:1000000,row.ExpectedWholeCost,6);
        }
        foreach(var p in new[]{0,1.1,double.NaN,double.PositiveInfinity})
            Assert.Throws<ArgumentException>(()=>IndustryEngine.SimulateInvention(p,1,1,1,1));
        Assert.Throws<ArgumentException>(()=>IndustryEngine.SimulateInvention(.34,0,1,1,1));
    }
}
