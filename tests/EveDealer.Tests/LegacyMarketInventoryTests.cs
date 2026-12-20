using System.Security.Cryptography;
using EveDealer.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Tests;

public sealed class LegacyMarketInventoryTests
{
    static string Fixture(long stamp,string extraSql="")
    {
        string path=Path.Combine(Directory.CreateTempSubdirectory("eve-legacy-market-").FullName,"stations.db");
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString());db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText=$"""
            CREATE TABLE hub_orders(region INTEGER,type_id INTEGER,buy INTEGER,price REAL,qty INTEGER,minimum INTEGER,order_id INTEGER,PRIMARY KEY(region,order_id));
            CREATE TABLE hub_sync(region INTEGER PRIMARY KEY,stamp INTEGER,pages INTEGER,orders INTEGER);
            CREATE TABLE market_history(region_id INTEGER,type_id INTEGER,date TEXT,volume INTEGER,average REAL);
            CREATE TABLE history_sync(region INTEGER,type_id INTEGER,fetched INTEGER,expires INTEGER,PRIMARY KEY(region,type_id));
            INSERT INTO hub_orders VALUES(10000002,34,0,5,10,1,1),(10000002,34,1,4,8,1,2),(10000043,34,0,6,5,1,3),(10000043,34,1,5,4,1,4),(10000032,34,0,5,1,1,5),(10000030,34,0,5,1,1,6),(10000042,34,0,7,2,1,7);
            INSERT INTO hub_sync VALUES(10000002,{stamp},2,2),(10000043,{stamp-1000},1,2),(10000032,{stamp+1000},1,1),(10000030,{stamp},1,99),(10000042,{stamp},1,1);
            INSERT INTO market_history VALUES(10000002,34,'2026-12-20',100,5.0),(10000002,35,'2026-12-20',50,7.0),(10000043,34,'2026-12-20',80,4.0);
            INSERT INTO history_sync VALUES(10000002,34,{stamp},{stamp+3600});
            {extraSql}
            """;
        cmd.ExecuteNonQuery();return path;
    }

    [Fact]
    public void Inventory_reports_hub_health_without_modifying_source_bytes()
    {
        long now=2_000_000_000;string path=Fixture(now);byte[] before=SHA256.HashData(File.ReadAllBytes(path));
        var inventory=LegacyMarketInventoryReader.Read(path,DateTimeOffset.FromUnixTimeSeconds(now));
        Assert.Equal(["history_sync","hub_orders","hub_sync","market_history"],inventory.Tables.OrderBy(x=>x));
        Assert.Equal(5,inventory.Hubs.Count);
        var byRegion=inventory.Hubs.ToDictionary(h=>h.RegionId);
        Assert.Equal(LegacyMarketSnapshotState.Fresh,byRegion[10000002].State);Assert.Equal(2,byRegion[10000002].HistoryTypes);Assert.Equal(1,byRegion[10000002].HistoryProvenance);
        Assert.Equal(LegacyMarketSnapshotState.Expired,byRegion[10000043].State);Assert.Equal(1,byRegion[10000043].HistoryTypes);
        Assert.Equal(LegacyMarketSnapshotState.InvalidTime,byRegion[10000032].State);
        Assert.Equal(LegacyMarketSnapshotState.CountMismatch,byRegion[10000030].State);
        Assert.Equal(LegacyMarketSnapshotState.OneSided,byRegion[10000042].State);
        Assert.False(byRegion[10000042].HasBuys);Assert.True(byRegion[10000042].HasSells);
        Assert.Equal("订单数不符",byRegion[10000030].StateLabel);
        Assert.Equal(before,SHA256.HashData(File.ReadAllBytes(path)));
        Assert.False(File.Exists(path+"-wal"));
    }

    [Fact]
    public void Unknown_objects_or_missing_public_tables_are_refused_without_writing()
    {
        long now=2_000_000_000;string foreign=Fixture(now,"CREATE TABLE auth_tokens(secret TEXT);");
        Assert.Throws<InvalidDataException>(()=>LegacyMarketInventoryReader.Read(foreign,DateTimeOffset.FromUnixTimeSeconds(now)));
        string folder=Directory.CreateTempSubdirectory("eve-legacy-market-bad-").FullName;string missing=Path.Combine(folder,"private.db");
        using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=missing,Pooling=false}.ToString()))
        {db.Open();using var cmd=db.CreateCommand();cmd.CommandText="CREATE TABLE personal(wallet REAL);";cmd.ExecuteNonQuery();}
        Assert.Throws<InvalidDataException>(()=>LegacyMarketInventoryReader.Read(missing,DateTimeOffset.FromUnixTimeSeconds(now)));
    }
    [Fact]
    public void Regional_history_is_read_only_and_keeps_periods_and_sources_separate()
    {
        var at = new DateTimeOffset(2026,12,21,12,0,0,TimeSpan.Zero);
        long now = at.ToUnixTimeSeconds();
        var file = Fixture(now, $"""
            INSERT INTO market_history VALUES
            (10000002,34,'2026-12-15',50,8),(10000002,34,'2026-12-14',10,20),
            (10000002,34,'2026-11-21',20,25),(10000002,34,'2026-09-22',1000,99);
            INSERT INTO history_sync VALUES
            (10000043,34,{now-600},{now}),(10000032,34,{now-10},{now+60}),(10000030,34,{now+1},{now+60});
            """);
        var before = File.ReadAllBytes(file);
        var history = LegacyRegionalHistory.Load(file,34,at:at);
        var rows = history.Compare(7,at);
        Assert.Equal(5,rows.Count);
        Assert.Equal("有效",rows[0].StateLabel);
        Assert.Equal(150,rows[0].Volume);
        Assert.Equal(6,rows[0].WeightedAveragePrice);
        Assert.Equal(now,rows[0].FetchedUnix);
        Assert.Equal("已过期",rows[1].StateLabel);
        Assert.Equal(80,rows[1].Volume);
        Assert.Equal("无成交",rows[2].StateLabel);
        Assert.Equal(0,rows[2].Volume);
        Assert.Null(rows[2].WeightedAveragePrice);
        Assert.Equal("时间异常",rows[3].StateLabel);
        Assert.Null(rows[3].Volume);
        Assert.Equal("未缓存",rows[4].StateLabel);
        Assert.Null(rows[4].Volume);
        Assert.Equal(160,history.Compare(30,at)[0].Volume);
        Assert.Equal(180,history.Compare(90,at)[0].Volume);
        Assert.Equal(before,File.ReadAllBytes(file));
    }

    [Fact]
    public void Missing_history_timestamp_is_never_inferred()
    {
        var at = new DateTimeOffset(2026,12,21,12,0,0,TimeSpan.Zero);
        var file = Fixture(at.ToUnixTimeSeconds(),"DROP TABLE history_sync;");
        var rows = LegacyRegionalHistory.Load(file,35,at:at).Compare(7,at);
        Assert.Equal("时间未核验",rows[0].StateLabel);
        Assert.Equal(50,rows[0].Volume);
        Assert.Null(rows[0].FetchedUnix);
        Assert.Null(rows[1].Volume);
        Assert.Throws<OperationCanceledException>(()=>LegacyRegionalHistory.Load(file,35,new CancellationToken(true)));
    }

    [Theory]
    [InlineData("CREATE TABLE private_data(token TEXT);")]
    [InlineData("DROP TABLE market_history;")]
    [InlineData("INSERT INTO market_history VALUES(10000002,34,'2026-12-20',9,10);")]
    [InlineData("UPDATE market_history SET date='bad-date';")]
    [InlineData("UPDATE market_history SET date='2099-01-01';")]
    [InlineData("UPDATE market_history SET volume=-2;")]
    [InlineData("UPDATE market_history SET average=0;")]
    public void Invalid_history_is_rejected_without_writes(string sql)
    {
        var file = Fixture(1700000000,sql);
        var before = File.ReadAllBytes(file);
        Assert.Throws<InvalidDataException>(()=>LegacyRegionalHistory.Load(file,34,at:new DateTimeOffset(2026,12,21,0,0,0,TimeSpan.Zero)));
        Assert.Equal(before, File.ReadAllBytes(file));
    }
}
