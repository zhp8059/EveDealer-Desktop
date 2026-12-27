using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;

namespace EveDealer.Tests;

public class MarketFreshnessTests
{
    [Theory]
    [InlineData(10000002,600,3600)]
    [InlineData(10000043,1800,10800)]
    [InlineData(0,86400,259200)]
    public void AgeBoundaries(int region,int normal,int limit)
    {
        const long now=1800000000;
        QuoteState Age(long seconds)=>region==0 ? MarketFreshness.Daily(now-seconds,now) : MarketFreshness.Hub(region,now-seconds,now);
        Assert.Equal(QuoteState.Unknown,Age(now));
        Assert.Equal(QuoteState.Unknown,Age(-1));
        Assert.Equal(QuoteState.Current,Age(normal-1));
        Assert.Equal(QuoteState.Current,Age(normal));
        Assert.Equal(QuoteState.Reference,Age(normal+1));
        Assert.Equal(QuoteState.Reference,Age(limit-1));
        Assert.Equal(QuoteState.Reference,Age(limit));
        Assert.Equal(QuoteState.Expired,Age(limit+1));
    }

    [Fact]
    public void CacheEndsAtExpiryOrUtcMidnight()
    {
        var utc=new DateTimeOffset(2026,12,25,23,59,59,TimeSpan.Zero);
        var now=utc.ToUnixTimeSeconds();
        Assert.True(MarketFreshness.CanReuseHistory(now-1,now+30,utc));
        Assert.False(MarketFreshness.CanReuseHistory(now-1,now,utc));
        Assert.False(MarketFreshness.CanReuseHistory(now-1,now+30,utc.AddSeconds(1)));
    }

    [Fact]
    public void HistoryUsesRecordedCompletedUtcDaysIncludingKnownZeros()
    {
        var today=DateTime.UtcNow.Date;
        MarketHistoryRow Row(int days,int volume)=>new(1,34,today.AddDays(-days).ToString("yyyy-MM-dd"),5,5,5,2,volume);
        var result=TradeEngine.SummarizeHistory([Row(0,999),Row(-1,999),Row(7,40),Row(3,0),Row(30,50),Row(31,70)]);
        Assert.Equal(new HistoryPeriodSummary(7,40,20,5,2),result[0]);
        Assert.Equal(new HistoryPeriodSummary(30,90,30,5,3),result[1]);
        Assert.Empty(TradeEngine.SummarizeHistory([Row(0,100)]));
    }

    [Fact]
    public void SingleItemAndWholeHubHaveDistinctClocksAndAtomicFailure()
    {
        const int a=10000002,b=10000043;
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"dealer.db"));
            db.ReplaceHubOrders(a,1,[new(a,1,34,true,5,4,1),new(a,2,35,false,7,5,1)]);
            using var conn=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db.DbPath};Pooling=False");
            conn.Open();
            using var cmd=conn.CreateCommand();
            cmd.CommandText="UPDATE hub_sync SET stamp=42";
            cmd.ExecuteNonQuery();
            db.ReplaceHubOrders(a,1,[new(a,3,34,false,6,2,1),new(a,4,34,false,7,4,1)],34);
            var map=db.LoadHubQuotes([34,35,44992],[a,b]);
            Assert.DoesNotContain(44992,map.Keys);
            Assert.Equal(42,map[35][a].Stamp);
            Assert.Equal(42,db.GetHubStamps()[a]);
            Assert.Equal(0,map[34][b].Stamp);
            var q=map[34][a];
            Assert.True(q.Stamp>42);
            Assert.Equal(0,q.Buy);
            Assert.Equal(6,q.Sell);
            Assert.Equal(6,q.SellVolume);
            Assert.Throws<InvalidDataException>(()=>db.ReplaceHubOrders(a,1,[new(b,1,34,true,9,1,1)]));
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(()=>db.ReplaceHubOrders(a,1,[new(a,2,34,true,9,1,1)],34));
            Assert.Equal(q,db.LoadHubQuotes([34],[a])[34][a]);
            db.ReplaceHubOrders(a,1,[],34);
            Assert.True(db.LoadHubQuotes([34],[a])[34][a].Stamp>42);
            db.ReplaceHubOrders(a,1,[new(a,5,34,true,4,5,1)]);
            cmd.CommandText="SELECT count(*) FROM hub_item_sync";
            Assert.Equal(0L,cmd.ExecuteScalar());
            Assert.Equal(4,db.LoadHubQuotes([34],[a])[34][a].Buy);
        }
        finally{dir.Delete(true);}
    }
}
