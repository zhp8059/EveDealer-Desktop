using System.Security.Cryptography;
using System.Text.Json;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Tests;

public sealed class LegacyPriceImportTests
{
    static readonly DateTimeOffset Now=DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);
    static string Source(string path,long fetched,long refresh,int count=1000,decimal offset=0)
    {
        var values=Enumerable.Range(1,count).ToDictionary(i=>i,i=>i+0.5m+offset);
        File.WriteAllText(path,JsonSerializer.Serialize(new{Fetched=DateTimeOffset.FromUnixTimeSeconds(fetched),RefreshAfter=DateTimeOffset.FromUnixTimeSeconds(refresh),Values=values}));
        return path;
    }

    static DealerDb NewMain()=>new(Path.Combine(Directory.CreateTempSubdirectory("eve-legacy-price-main-").FullName,"dealer.db"));

    static (long Updated,double Avg,bool AdjustedNull) ReadOne(DealerDb db,int type)
    {
        using var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=db.DbPath,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());conn.Open();using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT updated_at,average_price,adjusted_price IS NULL FROM market_prices WHERE type_id=$t";cmd.Parameters.AddWithValue("$t",type);using var r=cmd.ExecuteReader();r.Read();return(r.GetInt64(0),r.GetDouble(1),r.GetInt32(2)==1);
    }

    [Fact]
    public void Import_backs_up_main_preserves_source_fetch_time_and_never_overwrites_with_older_prices()
    {
        string root=Directory.CreateTempSubdirectory("eve-legacy-price-src-").FullName,path=Path.Combine(root,"prices.json"),backup=Path.Combine(root,"backups");
        long fetched=Now.ToUnixTimeSeconds()-1000;Source(path,fetched,fetched+3600);byte[] sourceHash=SHA256.HashData(File.ReadAllBytes(path));
        using var main=NewMain();var report=LegacyPriceImporter.Import(path,main,backup,Now);
        Assert.True(report.Imported);Assert.Equal(1000,report.ImportedCount);Assert.Equal(fetched,report.SourceFetchedUnix);Assert.NotNull(report.BackupPath);Assert.True(File.Exists(report.BackupPath));
        Assert.Equal(fetched,main.GetGlobalPricesUpdatedAt());Assert.Equal((fetched,10.5,true),ReadOne(main,10));Assert.Equal(sourceHash,SHA256.HashData(File.ReadAllBytes(path)));
        string older=Source(Path.Combine(root,"older.json"),fetched-1000,fetched-500,1000,100);var skipped=LegacyPriceImporter.Import(older,main,backup,Now);
        Assert.False(skipped.Imported);Assert.Null(skipped.BackupPath);Assert.Contains("比旧源",skipped.Status);Assert.Equal((fetched,10.5,true),ReadOne(main,10));
        long newer=fetched+500;string newPath=Source(Path.Combine(root,"newer.json"),newer,newer+3600,1000,100);var replaced=LegacyPriceImporter.Import(newPath,main,backup,Now);
        Assert.True(replaced.Imported);Assert.NotNull(replaced.BackupPath);Assert.NotEqual(report.BackupPath,replaced.BackupPath);Assert.Equal((newer,110.5,true),ReadOne(main,10));
    }

    [Fact]
    public void Equal_timestamp_official_snapshot_with_adjusted_prices_is_not_downgraded_to_average_only_rows()
    {
        string root=Directory.CreateTempSubdirectory("eve-legacy-price-equal-").FullName,path=Path.Combine(root,"prices.json"),backup=Path.Combine(root,"backups");long fetched=Now.ToUnixTimeSeconds()-500;
        Source(path,fetched,fetched+3600,1000,50);using var main=NewMain();main.ReplaceGlobalPrices([new GlobalPriceRow(34,10,9)]);
        using(var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=main.DbPath,Pooling=false}.ToString())){conn.Open();using var cmd=conn.CreateCommand();cmd.CommandText=$"UPDATE market_prices SET updated_at={fetched}";cmd.ExecuteNonQuery();}
        var report=LegacyPriceImporter.Import(path,main,backup,Now);
        Assert.False(report.Imported);Assert.Null(report.BackupPath);Assert.Contains("官方调整价",report.Status);Assert.Equal((fetched,9.0,false),ReadOne(main,34));Assert.False(Directory.Exists(backup));
    }

    [Fact]
    public void Invalid_structure_values_or_future_time_are_rejected_before_backup_or_write()
    {
        string root=Directory.CreateTempSubdirectory("eve-legacy-price-bad-").FullName,backup=Path.Combine(root,"backups");
        using var main=NewMain();
        Assert.Throws<FileNotFoundException>(()=>LegacyPriceImporter.Import(Path.Combine(root,"missing.json"),main,backup,Now));
        string low=Source(Path.Combine(root,"low.json"),Now.ToUnixTimeSeconds()-10,Now.ToUnixTimeSeconds()+10,999);
        Assert.Throws<InvalidDataException>(()=>LegacyPriceImporter.Import(low,main,backup,Now));
        string future=Source(Path.Combine(root,"future.json"),Now.ToUnixTimeSeconds()+10,Now.ToUnixTimeSeconds()+20);
        Assert.Contains("时间无效",Assert.Throws<InvalidDataException>(()=>LegacyPriceImporter.Import(future,main,backup,Now)).Message);
        string bad=Path.Combine(root,"bad.json");File.WriteAllText(bad,"{\"Fetched\":\"2026-12-20T00:00:00Z\",\"RefreshAfter\":\"2026-12-20T01:00:00Z\",\"Values\":{\"1\":10,\"2\":-1}}");
        Assert.Throws<InvalidDataException>(()=>LegacyPriceImporter.Import(bad,main,backup,Now));
        Assert.Null(main.GetGlobalPricesUpdatedAt());Assert.False(Directory.Exists(backup));
    }
}
