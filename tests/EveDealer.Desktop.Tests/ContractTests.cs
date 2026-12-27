using EveDealer.Core.Models;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class ContractTests
{
    [Fact]
    public void ContractsShareDepthAndRejectStaleOrReferenceOnlyProfit()
    {
        var dir=System.IO.Directory.CreateTempSubdirectory();
        try
        {
            using var s=new DesktopServices(dir.FullName);
            const int j=10000002;
            const string m="manufacturing";
            s.IndustryStore.ReplaceSdeIndustryData([new(10,m,60,1)],[new(10,m,34,2)],[new(10,m,22,1,null)],[],[]);
            s.Db.ReplaceGlobalPrices([new(34,1,6),new(22,100,100)]);
            s.IndustryStore.ReplaceCostIndices([new(30000142,m,.05)]);
            var contract=new PublicContractRow(1,j,"item_exchange","BPC",1,1,100,0,0,0,"","","");
            var copy=new ContractsView.ContractItemDto{TypeId=10,IsIncluded=true,IsBlueprintCopy=true,Quantity=1,Runs=1,MaterialEfficiency=0,TimeEfficiency=0};
            ContractsView.ContractAnalysisRow Read()
            {
                using var ctx=new ContractsView.AnalysisContext(s,j);
                return ctx.Analyze(contract,[copy,copy])!;
            }
            Assert.Null(Read().Profit);
            void Stock(int units)=>s.Db.ReplaceHubOrders(j,1,[new(j,1,34,false,6,1,1),new(j,2,34,false,10,units,1),new(j,3,22,false,100,1,1)]);
            Stock(2);
            Assert.Null(Read().Profit);
            Stock(3);
            Assert.Equal(40,Read().MaterialCost);
            Assert.Equal(38.63,Read().Profit!.Value,6);
            using var c=new SqliteConnection($"Data Source={s.Db.DbPath};Pooling=False");
            c.Open();
            using var sql=c.CreateCommand();
            sql.CommandText="UPDATE hub_sync SET stamp=unixepoch()-601";
            sql.ExecuteNonQuery();
            Assert.Null(Read().Profit);
            s.Db.ReplaceHubOrders(j,1,[new(j,3,22,false,100,1,1)],22);
            Assert.Null(Read().Profit);
            s.Db.ReplaceHubOrders(j,1,[new(j,4,34,false,10,4,1)],34);
            Assert.Equal(38.63,Read().Profit!.Value,6);
        }
        finally{SqliteConnection.ClearAllPools();dir.Delete(true);}
    }

    [Fact]
    public void EachCopyRoundsSeparatelyAndIncompleteQuotesHaveNoProfit()
    {
        var dir=System.IO.Directory.CreateTempSubdirectory();
        try
        {
            using var services=new DesktopServices(dir.FullName);
            using var conn=new SqliteConnection($"Data Source={services.Db.DbPath};Pooling=False");
            conn.Open();
            using var cmd=conn.CreateCommand();
            cmd.CommandText="""
                INSERT INTO sde_blueprint_activities VALUES(10,'manufacturing',600,1);
                INSERT INTO sde_activity_materials VALUES(10,'manufacturing',34,6);
                INSERT INTO sde_activity_products VALUES(10,'manufacturing',22,1,NULL);
                """;
            cmd.ExecuteNonQuery();
            var contract=new PublicContractRow(1,10000002,"item_exchange","BPC",1,1,100,0,0,0,"","","");
            var copy=new ContractsView.ContractItemDto{TypeId=10,IsIncluded=true,IsBlueprintCopy=true,Quantity=2,Runs=1,MaterialEfficiency=10};
            var wanted=new ContractsView.ContractItemDto{TypeId=34,Quantity=1};
            services.ExtendedStore.UpsertCustomPrice(22,"产物",1000);
            using(var ctx=new ContractsView.AnalysisContext(services,10000002))
            {
                Assert.Contains("默认",ctx.CostNote);
                var missing=ctx.Analyze(contract,[copy])!;
                Assert.Null(missing.Profit);
                Assert.Contains("缺价",missing.Comment);
            }
            var version=services.ExtendedStore.CustomPriceVersion;
            services.ExtendedStore.UpsertCustomPrice(34,"原料",10);
            Assert.NotEqual(version,services.ExtendedStore.CustomPriceVersion);
            services.IndustryStore.ReplaceCostIndices([new(30000142,"manufacturing",.05),new(30000142,"invention",0)]);
            using(var ctx=new ContractsView.AnalysisContext(services,10000002))
            {
                Assert.DoesNotContain("默认",ctx.CostNote);
                var complete=ctx.Analyze(contract,[copy])!;
                Assert.Equal(120d,complete.MaterialCost);
                Assert.Null(complete.Profit); // 手工报价不能补全 EIV
                services.Db.ReplaceGlobalPrices([new(34,10,10)]);
                using var priced=new ContractsView.AnalysisContext(services,10000002);
                Assert.Equal(1558.9,priced.Analyze(contract,[copy])!.Profit!.Value,2);
                Assert.Null(priced.Analyze(contract with {PriceKnown=false},[copy])!.Profit);
                Assert.Equal(1658.9,priced.Analyze(contract with {Price=0},[copy])!.Profit!.Value,2);
                Assert.Null(priced.Analyze(contract with {Type="auction"},[copy])!.Profit);
                Assert.Equal(1258.9,priced.Analyze(contract with {Type="auction",Buyout=400},[copy])!.Profit!.Value,2);
                Assert.Null(ctx.Analyze(contract,[copy,wanted])!.Profit);
                Assert.Null(ctx.Analyze(contract,[copy,new(){TypeId=11,IsIncluded=true,IsBlueprintCopy=true,Quantity=1,Runs=1}])!.Profit);
            }
            services.ExtendedStore.DeleteCustomPrice(22);
            using var last=new ContractsView.AnalysisContext(services,10000002);
            Assert.Null(last.Analyze(contract,[copy])!.Profit);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(true);
        }
    }
}
