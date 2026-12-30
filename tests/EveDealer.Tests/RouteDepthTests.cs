using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;

namespace EveDealer.Tests;

public sealed class RouteDepthTests
{
    const int A=10000002, B=10000043;

    [Fact]
    public void InstantManifestRequiresVerifiedHistoryAndExpiresWithIt()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            db.ReplaceSdeData("test",[new(1,1,"G","G")],[new(6,1,"T6","",2,2,true,1)],[],[]);
            db.ReplaceHubOrders(A,1,[new(A,1,6,false,100,10,1)]);
            db.ReplaceHubOrders(B,1,[new(B,2,6,true,150,4,1),new(B,3,6,true,140,2,1)]);
            var engine=new TradeEngine(db);
            var param=new TradeParams {SalesTaxPercent=0,SlippagePercent=0};
            var route=Assert.Single(engine.Scan(A,B,param,"T6").Opportunities);
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Assert.False(route.CanLoad(now));
            foreach(var strategy in Enum.GetValues<ManifestStrategy>())
                Assert.Empty(TradeEngine.BuildManifest([route],param,strategy));
            var date=DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
            MarketHistoryRow[] history=[new(B,6,date,150,150,150,2,300)];
            db.UpsertMarketHistory(B,6,history,now-120,now-1);
            var expired=Assert.Single(engine.Scan(A,B,param with {AllowStale=true},"T6").Opportunities);
            Assert.Contains("历史过期",expired.Note);
            Assert.False(expired.CanLoad(now));
            db.UpsertMarketHistory(B,6,history,now,now+90);
            route=Assert.Single(engine.Scan(A,B,param,"T6").Opportunities);
            Assert.Equal(now+89,route.ValidUntilUnix);
            Assert.True(route.CanLoad(route.ValidUntilUnix));
            Assert.False(route.CanLoad(route.ValidUntilUnix+1));
            foreach(var strategy in Enum.GetValues<ManifestStrategy>())
            {
                Assert.Empty(TradeEngine.BuildManifest([route with {Synchronized=false}],param,strategy));
                Assert.Empty(TradeEngine.BuildManifest([expired],param,strategy));
                Assert.Single(TradeEngine.BuildManifest([route],param,strategy));
            }
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void RouteCountsOnlyItsOwnHubsAndStillRejectsPartialBooks()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            foreach(var region in new[]{A,B,10000032})
                db.ReplaceHubOrders(region,1,[new(region,1,34,region!=A,100,5,1)]);
            Assert.Equal(3,db.GetHubSyncInfos().Count);
            Assert.Equal(A,Assert.Single(db.GetHubSyncInfos(A,null)).Key);
            using var conn=db.OpenConnection();
            using var cmd=conn.CreateCommand();
            cmd.CommandText="DELETE FROM hub_orders WHERE region_id=$region";
            cmd.Parameters.AddWithValue("$region",B);
            Assert.Equal(1,cmd.ExecuteNonQuery());
            var pair=db.GetHubSyncInfos(A,B);
            Assert.Equal(new[]{A,B},pair.Keys.Order());
            Assert.Equal(0,pair[B].OrderCount);
            Assert.Equal(1,pair[B].StoredOrderCount);
            Assert.Contains("缺少完整",new TradeEngine(db).Scan(A,B,new TradeParams()).SummaryText);
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void LargeBudgetDoesNotSuppressSmallAffordableOrder()
    {
        var result=TradeEngine.Match([new(1,5,1)],[new(2,6,1)],1,
            new TradeParams {Cash=5_000_000_000,SlippagePercent=0,SalesTaxPercent=0});
        Assert.Equal(5,result?.Quantity);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    public void TiedLevelsRetainOrderIdPriorityAcrossSortBoundary(int count)
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            var orders=Enumerable.Range(1,count).Reverse()
                .Select(id=>new HubOrderRow(A,id,34,false,100+id%3,id+10,1+id%2)).ToArray();
            db.ReplaceHubOrders(A,1,orders);
            var actual=db.LoadOrderBookByType(A,false)[34];
            Assert.Equal(orders.OrderBy(x=>x.Price).ThenBy(x=>x.MinVolume).ThenBy(x=>x.OrderId).Select(x=>x.OrderId+10),
                actual.Select(x=>(long)x.Remaining));
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void FilteredAndFullScansPreservePriceMinimumAndOrderIdPriority()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            db.ReplaceHubOrders(A,1,[
                new(A,8,34,false,100,10,2),new(A,9,34,false,100,20,1),new(A,7,34,false,100,30,1),
                new(A,6,34,false,110,40,1),new(A,1,35,false,20,1,1),
                new(A,3,34,true,120,50,2),new(A,2,34,true,110,60,1),new(A,4,34,true,120,70,1)]);
            foreach(bool buy in new[]{false,true})
            {
                var full=db.LoadOrderBookByType(A,buy);
                var filtered=Assert.Single(db.LoadOrderBookByType(A,buy,[34]));
                Assert.Equal(34,filtered.Key);
                Assert.Equal(full[34],filtered.Value);
                Assert.Equal(buy ? new long[]{70,50,60} : new long[]{30,20,10,40},filtered.Value.Select(x=>x.Remaining));
            }
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void HaulUsesBothBooksBeforeTakingTopResults()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            db.ReplaceSdeData("test",[new(1,1,"G","G")],
                Enumerable.Range(1,7).Select(i=>new SdeTypeRecord(i,1,$"T{i}","",2,2,true,1)).ToArray(),[],[]);
            db.ReplaceHubOrders(A,1,[new(A,1,1,false,100,10,1),new(A,2,6,false,100,3,1),
                new(A,3,6,false,110,2,1),new(A,4,7,false,90,5,1)]);
            db.ReplaceHubOrders(B,1,[new(B,1,1,true,101,1,1),new(B,2,6,true,150,4,1),new(B,3,6,true,140,2,1)]);
            var service=new ProductAnalysisService(db);
            var query=new ProductAnalysisQuery { Mode=AnalysisMode.Haul, SalesTaxPercent=0, BrokerFeePercent=1, Limit=1 };
            var best=Assert.Single(service.Analyze(query).Rows);
            Assert.Equal(6,best.TypeId);
            Assert.Equal(104,best.SourcePrice);
            Assert.Equal(148,best.DestPrice);
            Assert.Equal(44,best.Profit);
            Assert.Equal(5,best.MatchedQuantity);
            Assert.Equal(220,best.MatchedProfit);
            Assert.Equal("—",best.IdealDailyProfitText);
            Assert.Equal("—",best.VolumeText);
            Assert.Single(service.Analyze(query with {Search="T6"}).Rows);
            Assert.Equal(2,service.Analyze(query with { Limit=100 }).Rows.Count);
            var engine=new TradeEngine(db);
            var param=new TradeParams {SalesTaxPercent=0,SlippagePercent=0};
            var route=Assert.Single(engine.Scan(A,B,param,"T6").Opportunities);
            Assert.Equal(520,route.TotalCost);
            Assert.Equal(5,route.Quantity);
            Assert.Equal(104,route.AvgAsk);
            Assert.Equal(220,route.NetProfit);
            Assert.False(route.CanLoad(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            db.ReplaceHubOrders(B,1,[new(B,1,6,false,200,1000,1)]);
            var estimate=Assert.Single(service.Analyze(query).Rows);
            Assert.Equal("挂单估算",estimate.Method);
            Assert.Null(estimate.MatchedQuantity);
            Assert.Null(estimate.MatchedProfit);
            Assert.Equal(98,estimate.Profit);
            Assert.Equal("—",estimate.IdealDailyProfitText);
            Assert.Empty(service.Analyze(query with { MinVolume=1 }).Rows);
            using var conn=db.OpenConnection();
            using var cmd=conn.CreateCommand();
            cmd.CommandText="UPDATE hub_sync SET stamp=unixepoch()-700 WHERE region_id=10000002";
            cmd.ExecuteNonQuery();
            Assert.Empty(service.Analyze(query).Rows);
            Assert.True(engine.Scan(A,B,param).IsStale);
            cmd.CommandText="UPDATE hub_sync SET stamp=unixepoch()+3600 WHERE region_id=10000043";
            cmd.ExecuteNonQuery();
            Assert.Empty(service.Analyze(query).Rows);
            Assert.Empty(new TradeEngine(db).Scan(A,B,new(){AllowStale=true}).Opportunities);
        }
        finally {dir.Delete(true);}
    }
}
