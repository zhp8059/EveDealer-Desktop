using Microsoft.Data.Sqlite;

namespace EveDealer.Core.Services;

public sealed record LegacyDataBackupResult(string BackupPath,long Bytes);

public static class LegacyDataBackupService
{
    public const string BackupPrefix = "legacy-workbench-";

    public static LegacyDataBackupResult BackupSqlite(string sourcePath,string backupDirectory,DateTimeOffset? at=null)
    {
        if(string.IsNullOrWhiteSpace(sourcePath)||string.IsNullOrWhiteSpace(backupDirectory))throw new ArgumentException("旧库路径和备份目录不能为空。");
        string source=Path.GetFullPath(sourcePath),folder=Path.GetFullPath(backupDirectory);
        if(Directory.Exists(source))throw new IOException("选择的旧库路径是目录，未执行备份。");
        if(!File.Exists(source))throw new FileNotFoundException("找不到旧工作台数据库，未执行备份。",source);
        Directory.CreateDirectory(folder);
        string stamp=(at??DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyyMMdd-HHmmss-fffffff");
        string destination=Path.Combine(folder,$"{BackupPrefix}{stamp}-{Guid.NewGuid():N}.db");
        if(source.Equals(destination,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("旧库与备份目标不能是同一文件。");
        string temp=Path.Combine(folder,Path.GetRandomFileName());
        try
        {
            var sourceBuilder=new SqliteConnectionStringBuilder{DataSource=source,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=3};
            var destBuilder=new SqliteConnectionStringBuilder{DataSource=temp,Mode=SqliteOpenMode.ReadWriteCreate,Pooling=false};
            using(var origin=new SqliteConnection(sourceBuilder.ToString()))
            using(var copy=new SqliteConnection(destBuilder.ToString()))
            {
                origin.Open();copy.Open();
                origin.BackupDatabase(copy);
                using var check=copy.CreateCommand();
                check.CommandText="PRAGMA quick_check(1)";
                if(check.ExecuteScalar() as string!="ok")throw new InvalidDataException("旧工作台数据库备份未通过完整性检查；临时副本未发布，源文件未修改。");
            }
            File.Move(temp,destination);
            return new(destination,new FileInfo(destination).Length);
        }
        finally
        {
            try{if(File.Exists(temp))File.Delete(temp);}catch(IOException){}
        }
    }
}
