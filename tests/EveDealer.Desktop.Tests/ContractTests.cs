using EveDealer.Core.Models;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class ContractTests
{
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
                Assert.Equal(1768.9,complete.Profit!.Value,2);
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
