using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace EveDealer.Core.Services;

public sealed record ManualSkillProfile(bool UseEsiActiveSkills,IReadOnlyDictionary<int,int> Skills);
public sealed record LegacyManualSkillImportReport(string? BackupPath,int Profiles,int ManualLevels,int ManualOnlyProfiles);

public static class ManualSkillProfiles
{
    sealed class StoredProfile
    {
        public bool UseEsiActiveSkills{get;set;}
        public Dictionary<int,int> Skills{get;set;}=[];
    }

    public static IReadOnlyDictionary<long,ManualSkillProfile> Read(string path)
    {
        var result=new Dictionary<long,ManualSkillProfile>();
        if(!File.Exists(path))return result;
        Dictionary<long,StoredProfile>? stored;
        try{stored=JsonSerializer.Deserialize<Dictionary<long,StoredProfile>>(File.ReadAllBytes(path));}
        catch(JsonException ex){throw new InvalidDataException("主程序人工技能档不是有效的JSON，未应用任何覆盖。",ex);}
        if(stored is null)throw new InvalidDataException("主程序人工技能档为空对象以外的无效结构。");
        foreach(var (pilot,profile) in stored)
        {
            if(pilot<=0 || profile is null || profile.Skills is null || profile.Skills.Any(skill=>skill.Key<=0 || skill.Value is <0 or >5))
                throw new InvalidDataException($"主程序人工技能档角色 #{pilot} 含无效角色或技能等级（须为0到5）；未应用任何覆盖。");
            result[pilot]=new(profile.UseEsiActiveSkills,new Dictionary<int,int>(profile.Skills));
        }
        return result;
    }

    public static void Write(string path,IReadOnlyDictionary<long,ManualSkillProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var stored=new Dictionary<long,StoredProfile>();
        foreach(var (pilot,profile) in profiles)
        {
            if(pilot<=0 || profile is null || profile.Skills is null || profile.Skills.Any(skill=>skill.Key<=0 || skill.Value is <0 or >5))throw new ArgumentException("人工技能档含无效角色、空档案或技能等级。");
            stored[pilot]=new(){UseEsiActiveSkills=profile.UseEsiActiveSkills,Skills=new(profile.Skills)};
        }
        string full=Path.GetFullPath(path),directory=Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(directory);string temp=Path.Combine(directory,Path.GetRandomFileName());
        try
        {
            File.WriteAllText(temp,JsonSerializer.Serialize(stored,new JsonSerializerOptions{WriteIndented=true}),new System.Text.UTF8Encoding(false));
            File.Move(temp,full,overwrite:true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }

    public static string? Disable(string path,string backupDirectory)
    {
        if(string.IsNullOrWhiteSpace(path))throw new ArgumentException("主程序人工技能档路径不能为空。");
        string full=Path.GetFullPath(path);
        if(!File.Exists(full))return null;
        _=Read(full);
        if(string.IsNullOrWhiteSpace(backupDirectory))throw new ArgumentException("清除主程序人工技能档前必须指定本地备份目录。");
        string folder=Path.GetFullPath(backupDirectory);Directory.CreateDirectory(folder);
        string backup=Path.Combine(folder,$"manual-skill-profiles-disabled-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}.json");
        File.Copy(full,backup);
        try{File.Delete(full);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"无法移除主程序人工技能档；原文件仍在，备份保存在 {backup}",ex);
        }
        return backup;
    }

    public static string? Restore(string backupPath,string destination,string backupDirectory)
    {
        if(string.IsNullOrWhiteSpace(backupPath)||string.IsNullOrWhiteSpace(destination))throw new ArgumentException("人工技能档备份与目标路径不能为空。");
        string source=Path.GetFullPath(backupPath),target=Path.GetFullPath(destination);
        if(source.Equals(target,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("人工技能档备份与目标不能是同一文件。");
        if(!File.Exists(source))throw new FileNotFoundException("找不到人工技能档备份。",source);
        var profiles=Read(source);
        _=Read(target);
        string? previous=null;
        if(File.Exists(target))
        {
            if(string.IsNullOrWhiteSpace(backupDirectory))throw new ArgumentException("恢复前备份当前人工技能档必须指定备份目录；未恢复。");
            string folder=Path.GetFullPath(backupDirectory);Directory.CreateDirectory(folder);
            previous=Path.Combine(folder,$"manual-skill-profiles-before-restore-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}.json");
            File.Copy(target,previous);
        }
        Write(target,profiles);
        return previous;
    }

    public static LegacyManualSkillImportReport ImportLegacy(string legacyDatabase,string destination,string backupDirectory)
    {
        if(string.IsNullOrWhiteSpace(legacyDatabase)||string.IsNullOrWhiteSpace(destination))throw new ArgumentException("旧库与主程序人工技能档路径不能为空。");
        string source=Path.GetFullPath(legacyDatabase),target=Path.GetFullPath(destination);
        if(source.Equals(target,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("旧数据库与主程序人工技能档不能是同一文件。");
        if(!File.Exists(source))throw new FileNotFoundException("找不到旧工作台数据库。",source);
        var profiles=new Dictionary<long,ManualSkillProfile>();
        try
        {
            var builder=new SqliteConnectionStringBuilder{DataSource=source,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=3};
            using var db=new SqliteConnection(builder.ToString());db.Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT p.character_id,p.auto_skills,p.skills FROM character_profiles p JOIN characters c ON c.character_id=p.character_id ORDER BY p.character_id";
            using var reader=cmd.ExecuteReader();
            while(reader.Read())
            {
                long pilot=reader.GetInt64(0);bool automatic=reader.IsDBNull(1)||Convert.ToInt32(reader.GetValue(1))!=0;string json=reader.IsDBNull(2)?"{}":reader.GetString(2);
                var skills=new Dictionary<int,int>();
                try
                {
                    using var doc=JsonDocument.Parse(json);
                    if(doc.RootElement.ValueKind==JsonValueKind.Object)
                        foreach(var property in doc.RootElement.EnumerateObject())
                            if(int.TryParse(property.Name,out int id)&&id>0&&int.TryParse(property.Value.ToString(),out int level))skills[id]=Math.Clamp(level,0,5);
                }
                catch(JsonException ex){throw new InvalidDataException($"角色 #{pilot} 的旧人工技能档不是有效JSON；未修改主程序人工技能档。",ex);}
                profiles[pilot]=new(automatic,skills);
            }
        }
        catch(SqliteException ex){throw new InvalidDataException("所选旧库缺少可读取的角色及 character_profiles 人工技能表；未修改任何数据。",ex);}
        _=Read(target);
        if(profiles.Count==0)return new(null,0,0,0);
        string? backup=null;
        if(File.Exists(target))
        {
            if(string.IsNullOrWhiteSpace(backupDirectory))throw new ArgumentException("覆盖主程序人工技能档前必须指定备份目录；未执行导入。");
            Directory.CreateDirectory(Path.GetFullPath(backupDirectory));
            backup=Path.Combine(backupDirectory,$"manual-skill-profiles-before-import-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}.json");
            File.Copy(target,backup);
        }
        Write(target,profiles);
        return new(backup,profiles.Count,profiles.Values.Sum(p=>p.Skills.Count),profiles.Values.Count(p=>!p.UseEsiActiveSkills));
    }
}
