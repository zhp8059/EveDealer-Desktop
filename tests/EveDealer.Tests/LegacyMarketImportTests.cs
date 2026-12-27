using System.Security.Cryptography;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Tests;

public sealed class LegacyMarketImportTests
{
    const int Jita=10000002,Amarr=10000043,Dodixie=10000032,Rens=10000030,Hek=10000042;

    static string Source(long now)
    {
        string path=Path.Combine(Directory.CreateTempSubdirectory("eve-legacy-import-src-").FullName,"stations.db");
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString());db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText=$"""
            CREATE TABLE hub_orders(region INTEGER,type_id INTEGER,buy INTEGER,price REAL,qty INTEGER,minimum INTEGER,order_id INTEGER,PRIMARY KEY(region,order_id));
            CREATE TABLE hub_sync(region INTEGER PRIMARY KEY,stamp INTEGER,pages INTEGER,orders INTEGER);
            CREATE TABLE market_history(region_id INTEGER,type_id INTEGER,date TEXT,volume INTEGER,average REAL);
            CREATE TABLE history_sync(region INTEGER,type_id INTEGER,fetched INTEGER,expires INTEGER,PRIMARY KEY(region,type_id));
            INSERT INTO hub_orders VALUES
              ({Jita},34,0,5.5,10,1,101),({Jita},35,1,90,4,2,102),
              ({Amarr},34,0,6.5,7,1,201),({Amarr},35,1,120,3,1,202),
              ({Dodixie},34,0,7,1,1,301),({Rens},34,0,8,2,1,401),({Rens},34,1,7,3,1,402),
              ({Hek},34,0,9,5,1,501),({Hek},34,1,8,4,1,502);
            INSERT INTO hub_sync VALUES({Jita},{now-10},2,2),({Amarr},{now-1000},1,2),({Dodixie},{now-10},1,1),({Rens},{now-10},2,99),({Hek},{now-10},1,2);
            INSERT INTO market_history VALUES({Jita},34,'2026-12-20',100,5.0);
            INSERT INTO history_sync VALUES({Jita},34,{now-10},{now+100});
            """;
        cmd.ExecuteNonQuery();return path;
    }

    static DealerDb NewMain()
    {
        var db=new DealerDb(Path.Combine(Directory.CreateTempSubdirectory("eve-legacy-import-main-").FullName,"dealer.db"));
        db.ReplaceGlobalPrices([new GlobalPriceRow(34,5,5.5)]);
        db.UpsertMarketHistory(Jita,34,[new MarketHistoryRow(Jita,34,"2026-12-20",5,6,4,3,100)]);
        db.ReplaceHubOrders(Hek,1,[new HubOrderRow(Hek,9001,34,false,99,10,1)]);
        return db;
    }

    [Fact]
    public void Import_backs_up_main_preserves_source_stamps_orders_and_skips_invalid_or_newer_hubs()
    {
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();string source=Source(now);byte[] before=SHA256.HashData(File.ReadAllBytes(source));
        using var main=NewMain();
        using(var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=main.DbPath,Pooling=false}.ToString()))
        {conn.Open();using var cmd=conn.CreateCommand();cmd.CommandText=$"UPDATE hub_sync SET stamp={now+10000} WHERE region_id={Hek}";cmd.ExecuteNonQuery();}
        string backupDir=Path.Combine(Path.GetDirectoryName(main.DbPath)!,"import-backups");
        var report=LegacyMarketImporter.Import(source,main,backupDir);
        Assert.NotNull(report.BackupPath);Assert.True(File.Exists(report.BackupPath));Assert.Contains("before-legacy-market-import",report.BackupPath);
        Assert.Equal([Jita,Amarr],report.Imported.Select(h=>h.RegionId));Assert.Equal(4,report.TotalOrders);
        var sync=main.GetHubSyncInfos();
        Assert.Equal(now-10,sync[Jita].StampUnix);Assert.Equal(2,sync[Jita].Pages);Assert.Equal(2,sync[Jita].OrderCount);Assert.Equal(2,sync[Jita].StoredOrderCount);
        Assert.Equal(now-1000,sync[Amarr].StampUnix);Assert.Equal(2,sync[Amarr].OrderCount);
        Assert.Equal(now+10000,sync[Hek].StampUnix);
        Assert.False(sync.ContainsKey(Dodixie));Assert.False(sync.ContainsKey(Rens));
        var asks=main.GetTypeOrders(Jita,34,false);
        Assert.Equal(5.5,Assert.Single(asks).Price);Assert.Equal(10,asks[0].Remaining);Assert.Equal(1,asks[0].MinVolume);
        Assert.Equal(90,Assert.Single(main.GetTypeOrders(Jita,35,true)).Price);
        Assert.NotEmpty(main.GetTypeOrders(Hek,34,false));Assert.Equal(99,main.GetTypeOrders(Hek,34,false)[0].Price);
        Assert.Equal(1,main.GetStats().GlobalPricesCount);
        Assert.Contains(report.Skipped,s=>s.Contains("多迪谢")&&s.Contains("仅单边"));
        Assert.Contains(report.Skipped,s=>s.Contains("伦斯")&&s.Contains("订单数不符"));
        Assert.Contains(report.Skipped,s=>s.Contains("赫克")&&s.Contains("主库快照更新"));
        Assert.Contains(report.Skipped,s=>s.Contains("成交历史与全服参考价本次不导入"));
        Assert.Equal(before,SHA256.HashData(File.ReadAllBytes(source)));
        Assert.False(File.Exists(source+"-wal"));
    }

    [Fact]
    public void Explicit_hub_selection_imports_only_chosen_valid_snapshots_and_rejects_unknown_choice_before_writing()
    {
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();string source=Source(now);
        using var main=NewMain();
        string backupDir=Path.Combine(Path.GetDirectoryName(main.DbPath)!,"selected-backups");
        Assert.Throws<ArgumentException>(()=>LegacyMarketImporter.Import(source,main,backupDir,selectedRegions:new HashSet<int>{Jita,42}));
        Assert.Throws<OperationCanceledException>(()=>LegacyMarketImporter.Import(source,main,backupDir,ct:new CancellationToken(true)));
        Assert.False(Directory.Exists(backupDir));
        Assert.False(main.GetHubSyncInfos().ContainsKey(Jita));
        var report=LegacyMarketImporter.Import(source,main,backupDir,selectedRegions:new HashSet<int>{Jita});
        var imported=Assert.Single(report.Imported);Assert.Equal(Jita,imported.RegionId);Assert.Equal(2,report.TotalOrders);
        var sync=main.GetHubSyncInfos();Assert.True(sync.ContainsKey(Jita));Assert.False(sync.ContainsKey(Amarr));
        Assert.Contains(report.Skipped,s=>s.Contains("艾玛")&&s.Contains("本次未选择"));
        var version = main.MarketVersion;
        var repeat = LegacyMarketImporter.Import(source,main,backupDir,selectedRegions:new HashSet<int>{Jita});
        Assert.Empty(repeat.Imported);
        Assert.Null(repeat.BackupPath);
        Assert.Equal(version, main.MarketVersion);
        Assert.Single(Directory.GetFiles(backupDir,"*.db"));
    }

    [Fact]
    public void Interrupted_or_mismatched_second_hub_rolls_back_the_entire_import()
    {
        var source = Source(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var before = SHA256.HashData(File.ReadAllBytes(source));
        using var main = NewMain();
        var backups = Path.Combine(Path.GetDirectoryName(main.DbPath)!, "backups");
        using var conn = new SqliteConnection($"Data Source={main.DbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        foreach (var failure in new[] { "SELECT RAISE(ABORT,'interrupted')", $"UPDATE hub_sync SET pages=0 WHERE region_id={Amarr}" })
        {
            cmd.CommandText = $"""
                DROP TRIGGER IF EXISTS interrupt;
                CREATE TRIGGER interrupt AFTER INSERT ON hub_sync WHEN NEW.region_id={Amarr}
                BEGIN {failure}; END;
                """;
            cmd.ExecuteNonQuery();
            Assert.Throws<InvalidOperationException>(()=>LegacyMarketImporter.Import(source,main,backups));
            Assert.Empty(main.GetTypeOrders(Jita,34,false));
            Assert.Empty(main.GetTypeOrders(Amarr,34,false));
            Assert.Equal(99,Assert.Single(main.GetTypeOrders(Hek,34,false)).Price);
            Assert.Equal(before,SHA256.HashData(File.ReadAllBytes(source)));
        }
    }

    [Fact]
    public void Invalid_source_orders_or_backup_failure_cannot_partially_change_main()
    {
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();string source=Source(now);
        using(var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=source,Pooling=false}.ToString()))
        {conn.Open();using var cmd=conn.CreateCommand();cmd.CommandText="UPDATE hub_orders SET qty=0 WHERE order_id IN(101,201)";cmd.ExecuteNonQuery();}
        using var main=NewMain();var baseline=string.Join(";",main.GetHubSyncInfos().OrderBy(x=>x.Key).Select(x=>$"{x.Key}:{x.Value.StampUnix}:{x.Value.OrderCount}"));
        var report=LegacyMarketImporter.Import(source,main,Path.Combine(Path.GetDirectoryName(main.DbPath)!,"b1"));
        Assert.Contains(report.Skipped,s=>s.Contains("吉他")&&s.Contains("未导入"));
        Assert.Null(report.BackupPath);
        Assert.Equal(baseline,string.Join(";",main.GetHubSyncInfos().OrderBy(x=>x.Key).Select(x=>$"{x.Key}:{x.Value.StampUnix}:{x.Value.OrderCount}")));

        string good=Source(now);string notDirectory=Path.Combine(Path.GetDirectoryName(main.DbPath)!,"backup-parent-file");
        File.WriteAllText(notDirectory,"occupied");
        Assert.ThrowsAny<IOException>(()=>LegacyMarketImporter.Import(good,main,notDirectory));
        Assert.Equal(baseline,string.Join(";",main.GetHubSyncInfos().OrderBy(x=>x.Key).Select(x=>$"{x.Key}:{x.Value.StampUnix}:{x.Value.OrderCount}")));
        Assert.Empty(main.GetTypeOrders(Jita,34,false));
    }
}
