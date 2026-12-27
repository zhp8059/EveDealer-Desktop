using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Tests;

public sealed class MarketDepthTests
{
    const int Jita = 10000002, Amarr = 10000043, Type = 4001;
    static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);

    static void SetStamp(DealerDb db, int region, long stamp, int? storedCount = null)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db.DbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = storedCount.HasValue
            ? "UPDATE hub_sync SET stamp=$stamp, order_count=$count WHERE region_id=$region"
            : "UPDATE hub_sync SET stamp=$stamp WHERE region_id=$region";
        cmd.Parameters.AddWithValue("$stamp", stamp);
        cmd.Parameters.AddWithValue("$region", region);
        if (storedCount.HasValue) cmd.Parameters.AddWithValue("$count", storedCount.Value);
        cmd.ExecuteNonQuery();
    }

    static DealerDb Seeded()
    {
        var temp = Directory.CreateTempSubdirectory("eve-market-depth-");
        var db = new DealerDb(Path.Combine(temp.FullName, "dealer.db"));
        db.ReplaceHubOrders(Jita, 1,
        [
            new(Jita, 1, Type, false, 10, 3, 5), new(Jita, 2, Type, false, 10, 4, 6), new(Jita, 3, Type, false, 12, 1, 1),
            new(Jita, 4, Type, true, 9, 2, 1)
        ]);
        db.ReplaceHubOrders(Amarr, 1,
        [
            new(Amarr, 5, Type, false, 11, 1, 1),
            new(Amarr, 6, Type, true, 12, 5, 2), new(Amarr, 7, Type, true, 8, 2, 3)
        ]);
        return db;
    }

    [Fact]
    public void Four_sides_match_grouped_depth_and_compute_outbound_and_return_spreads()
    {
        using var db = Seeded();
        var snapshot = new TradeEngine(db).ReadMarketDepth(Type, Jita, Amarr);
        Assert.Equal(MarketDepthStatus.Available, snapshot.Origin.Status);
        Assert.Equal(MarketDepthStatus.Available, snapshot.Destination.Status);
        Assert.Equal("", snapshot.Risk);
        Assert.Equal(2.0, snapshot.OutboundSpread!.Value, 8);
        Assert.Equal(-2.0, snapshot.ReturnSpread!.Value, 8);

        var bestOriginAsk = snapshot.Origin.Asks[0];
        Assert.Equal(10, bestOriginAsk.Price);
        Assert.Equal(7, bestOriginAsk.Quantity);
        Assert.Equal(2, bestOriginAsk.OrderCount);
        Assert.Equal(3, bestOriginAsk.MinVolume);
        Assert.Equal(70.0, bestOriginAsk.CumulativeValue, 8);
        Assert.Equal(12, snapshot.Origin.Asks[1].Price);
        Assert.Equal(9, snapshot.Origin.Bids[0].Price);
        Assert.Equal(2, snapshot.Origin.Bids[0].Quantity);
        Assert.Equal(5, snapshot.Destination.Bids[0].Quantity);
        Assert.Equal(2, snapshot.Destination.Bids[0].MinVolume);
        Assert.Equal(7, snapshot.Destination.Bids[1].CumulativeQty);
        Assert.Equal(11, snapshot.Destination.Asks[0].Price);
    }

    [Fact]
    public void Station_age_clock_anomaly_count_mismatch_and_cross_station_skew_are_distinct()
    {
        using var db = Seeded();
        var engine = new TradeEngine(db);
        long now = At.ToUnixTimeSeconds();

        SetStamp(db, Jita, now - 1000); SetStamp(db, Amarr, now - 1000);
        var middle=engine.ReadMarketDepth(Type,Jita,Amarr,At);
        Assert.Equal(MarketDepthStatus.Expired,middle.Origin.Status);
        Assert.Equal(MarketDepthStatus.Available,middle.Destination.Status);
        SetStamp(db, Jita, now - 1801); SetStamp(db, Amarr, now - 1801);
        var bothExpired = engine.ReadMarketDepth(Type, Jita, Amarr, At);
        Assert.Equal(MarketDepthStatus.Expired, bothExpired.Origin.Status);
        Assert.Equal(MarketDepthStatus.Expired, bothExpired.Destination.Status);
        Assert.Equal("", bothExpired.Risk);
        Assert.NotEmpty(bothExpired.Origin.Asks);

        SetStamp(db, Amarr, now - 100);
        var skewed = engine.ReadMarketDepth(Type, Jita, Amarr, At);
        Assert.Equal(MarketDepthStatus.Expired, skewed.Origin.Status);
        Assert.Equal(MarketDepthStatus.Available, skewed.Destination.Status);
        Assert.Equal("两站采集相差超过 5 分钟", skewed.Risk);

        SetStamp(db, Jita, now + 1);
        var future = engine.ReadMarketDepth(Type, Jita, Amarr, At);
        Assert.Equal(MarketDepthStatus.InvalidTime, future.Origin.Status);
        Assert.Empty(future.Origin.Asks);
        Assert.Null(future.OutboundSpread);
        Assert.Equal("快照缺失或订单数不符，请同步", future.Risk);

        SetStamp(db, Jita, now, storedCount: 99);
        var mismatch = engine.ReadMarketDepth(Type, Jita, Amarr, At);
        Assert.Equal(MarketDepthStatus.Missing, mismatch.Origin.Status);
        Assert.Empty(mismatch.Origin.Bids);
        Assert.Equal("快照缺失或订单数不符，请同步", mismatch.Risk);
    }

    [Fact]
    public void Missing_hub_snapshot_is_reported_without_throwing()
    {
        var temp = Directory.CreateTempSubdirectory("eve-market-depth-empty-");
        try
        {
            using var db = new DealerDb(Path.Combine(temp.FullName, "dealer.db"));
            var snapshot = new TradeEngine(db).ReadMarketDepth(Type, Jita, Amarr, At);
            Assert.Equal(MarketDepthStatus.Missing, snapshot.Origin.Status);
            Assert.Equal(MarketDepthStatus.Missing, snapshot.Destination.Status);
            Assert.Null(snapshot.OutboundSpread);
            Assert.Null(snapshot.ReturnSpread);
            Assert.Equal("快照缺失或订单数不符，请同步", snapshot.Risk);
        }
        finally { try { temp.Delete(true); } catch { } }
    }
}
