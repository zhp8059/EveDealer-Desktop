using System.Security.Cryptography;
using EveDealer.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Tests;

public sealed class LegacyDataBackupTests
{
    [Fact]
    public void Sqlite_backup_preserves_source_bytes_and_publishes_verified_independent_copy()
    {
        string root=Directory.CreateTempSubdirectory("eve-legacy-backup-").FullName;string source=Path.Combine(root,"personal.db"),folder=Path.Combine(root,"backups");
        using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=source,Pooling=false}.ToString()))
        {
            db.Open();using var cmd=db.CreateCommand();cmd.CommandText="CREATE TABLE synthetic_private(id INTEGER PRIMARY KEY, note TEXT);INSERT INTO synthetic_private VALUES(1,'仅合成测试');";cmd.ExecuteNonQuery();
        }
        byte[] before=SHA256.HashData(File.ReadAllBytes(source));
        var result=LegacyDataBackupService.BackupSqlite(source,folder,DateTimeOffset.Parse("2026-12-21T00:00:00Z"));
        Assert.True(File.Exists(result.BackupPath));Assert.Equal(new FileInfo(result.BackupPath).Length,result.Bytes);Assert.Contains("legacy-workbench-20261221-000000-0000000-",Path.GetFileName(result.BackupPath));
        Assert.Equal(before,SHA256.HashData(File.ReadAllBytes(source)));
        using(var copy=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=result.BackupPath,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString()))
        {
            copy.Open();using var cmd=copy.CreateCommand();cmd.CommandText="SELECT note FROM synthetic_private WHERE id=1";Assert.Equal("仅合成测试",cmd.ExecuteScalar());
            cmd.CommandText="PRAGMA quick_check(1)";Assert.Equal("ok",cmd.ExecuteScalar());
        }
        Assert.False(File.Exists(source+"-wal"));Assert.False(File.Exists(source+"-shm"));
    }

    [Fact]
    public void Sqlite_backup_reads_committed_rows_from_active_uncheckpointed_wal_without_rewriting_source_or_wal()
    {
        string root=Directory.CreateTempSubdirectory("eve-legacy-backup-wal-").FullName;string source=Path.Combine(root,"active.db"),folder=Path.Combine(root,"backups");string wal=source+"-wal";
        using var writer=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=source,Pooling=false}.ToString());
        writer.Open();using(var setup=writer.CreateCommand()){setup.CommandText="PRAGMA journal_mode=WAL;PRAGMA wal_autocheckpoint=0;CREATE TABLE synthetic_private(id INTEGER PRIMARY KEY,note TEXT);";setup.ExecuteNonQuery();}
        using(var insert=writer.CreateCommand()){insert.CommandText="INSERT INTO synthetic_private VALUES(1,'仅WAL合成记录');";insert.ExecuteNonQuery();}
        Assert.True(File.Exists(wal));Assert.True(new FileInfo(wal).Length>0);
        static byte[] SharedHash(string path){using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);return SHA256.HashData(stream);}
        byte[] dbBefore=SharedHash(source),walBefore=SharedHash(wal);
        var result=LegacyDataBackupService.BackupSqlite(source,folder);
        Assert.Equal(dbBefore,SharedHash(source));Assert.Equal(walBefore,SharedHash(wal));
        using(var copy=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=result.BackupPath,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString()))
        {copy.Open();using var cmd=copy.CreateCommand();cmd.CommandText="SELECT note FROM synthetic_private WHERE id=1";Assert.Equal("仅WAL合成记录",cmd.ExecuteScalar());cmd.CommandText="PRAGMA quick_check(1)";Assert.Equal("ok",cmd.ExecuteScalar());}
    }

    [Fact]
    public void Missing_directory_or_corrupt_sources_are_rejected_without_publishing_backup()
    {
        string root=Directory.CreateTempSubdirectory("eve-legacy-backup-bad-").FullName;string folder=Path.Combine(root,"backups");
        Assert.Throws<FileNotFoundException>(()=>LegacyDataBackupService.BackupSqlite(Path.Combine(root,"missing.db"),folder));
        Assert.Throws<IOException>(()=>LegacyDataBackupService.BackupSqlite(root,folder));
        string corrupt=Path.Combine(root,"broken.db");File.WriteAllText(corrupt,"not a sqlite database");
        Assert.ThrowsAny<Exception>(()=>LegacyDataBackupService.BackupSqlite(corrupt,folder));
        Assert.True(!Directory.Exists(folder) || Directory.GetFiles(folder).Length==0);
        Assert.Equal("not a sqlite database",File.ReadAllText(corrupt));
    }
}
