using System.Security.Cryptography;
using EveDealer.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Tests;

public sealed class ManualSkillOverridesTests
{
    [Fact]
    public void Main_profiles_round_trip_combine_or_manual_only_modes_and_reject_invalid_levels()
    {
        string root=Directory.CreateTempSubdirectory("eve-manual-skills-").FullName,path=Path.Combine(root,"manual-skill-profiles.json");
        Assert.Empty(ManualSkillProfiles.Read(path));
        var profiles=new Dictionary<long,ManualSkillProfile>
        {
            [1]=new(true,new Dictionary<int,int>{{3380,5},{3388,2}}),[2]=new(false,new Dictionary<int,int>{{3387,2}})
        };
        ManualSkillProfiles.Write(path,profiles);var read=ManualSkillProfiles.Read(path);
        Assert.True(read[1].UseEsiActiveSkills);Assert.Equal(5,read[1].Skills[3380]);Assert.False(read[2].UseEsiActiveSkills);Assert.Equal(2,read[2].Skills[3387]);
        File.WriteAllText(path,"{\"1\":{\"UseEsiActiveSkills\":true,\"Skills\":{\"3380\":6}}}");Assert.Throws<InvalidDataException>(()=>ManualSkillProfiles.Read(path));
        File.WriteAllText(path,"not json");Assert.Throws<InvalidDataException>(()=>ManualSkillProfiles.Read(path));
        Assert.Throws<ArgumentException>(()=>ManualSkillProfiles.Write(path,new Dictionary<long,ManualSkillProfile>{[1]=new(true,new Dictionary<int,int>{{3380,-1}})}));
        Assert.Throws<ArgumentException>(()=>ManualSkillProfiles.Write(path,new Dictionary<long,ManualSkillProfile>{[1]=null!}));
    }

    [Fact]
    public void Disable_backs_up_valid_main_profile_then_removes_it_and_protects_missing_or_corrupt_files()
    {
        string root=Directory.CreateTempSubdirectory("eve-manual-skills-disable-").FullName,path=Path.Combine(root,"main.json"),backups=Path.Combine(root,"backups");
        Assert.Null(ManualSkillProfiles.Disable(path,backups));Assert.False(Directory.Exists(backups));
        ManualSkillProfiles.Write(path,new Dictionary<long,ManualSkillProfile>{[1]=new(false,new Dictionary<int,int>{{3387,2}})});byte[] bytes=SHA256.HashData(File.ReadAllBytes(path));
        string? backup=ManualSkillProfiles.Disable(path,backups);Assert.NotNull(backup);Assert.True(File.Exists(backup));Assert.False(File.Exists(path));Assert.Equal(bytes,SHA256.HashData(File.ReadAllBytes(backup!)));Assert.Empty(ManualSkillProfiles.Read(path));
        string bad=Path.Combine(root,"bad.json");File.WriteAllText(bad,"not json");Assert.Throws<InvalidDataException>(()=>ManualSkillProfiles.Disable(bad,backups));Assert.Equal("not json",File.ReadAllText(bad));Assert.Single(Directory.GetFiles(backups,"manual-skill-profiles-disabled-*.json"));
    }

    [Fact]
    public void Restore_validates_backup_backs_up_current_profile_and_restores_exact_values()
    {
        string root=Directory.CreateTempSubdirectory("eve-manual-skills-restore-").FullName,path=Path.Combine(root,"main.json"),backups=Path.Combine(root,"backups");
        var original=new Dictionary<long,ManualSkillProfile>{[1]=new(false,new Dictionary<int,int>{{3387,2},{3389,3}})};ManualSkillProfiles.Write(path,original);
        string backup=ManualSkillProfiles.Disable(path,backups)!;
        ManualSkillProfiles.Write(path,new Dictionary<long,ManualSkillProfile>{[2]=new(true,new Dictionary<int,int>{{3380,5}})});byte[] current=SHA256.HashData(File.ReadAllBytes(path));
        string? previous=ManualSkillProfiles.Restore(backup,path,backups);Assert.NotNull(previous);Assert.Equal(current,SHA256.HashData(File.ReadAllBytes(previous!)));
        var restored=ManualSkillProfiles.Read(path);Assert.False(restored.ContainsKey(2));Assert.False(restored[1].UseEsiActiveSkills);Assert.Equal(2,restored[1].Skills[3387]);Assert.Equal(3,restored[1].Skills[3389]);
        string bad=Path.Combine(root,"bad.json");File.WriteAllText(bad,"not json");byte[] before=SHA256.HashData(File.ReadAllBytes(path));
        Assert.Throws<InvalidDataException>(()=>ManualSkillProfiles.Restore(bad,path,backups));Assert.Equal(before,SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Throws<ArgumentException>(()=>ManualSkillProfiles.Restore(backup,backup,backups));Assert.Throws<FileNotFoundException>(()=>ManualSkillProfiles.Restore(Path.Combine(root,"missing.json"),path,backups));
    }

    [Fact]
    public void Legacy_import_reads_only_skill_profiles_clamps_merges_and_backs_up_main_profile()
    {
        string root=Directory.CreateTempSubdirectory("eve-manual-skills-import-").FullName;string source=Path.Combine(root,"personal.db"),destination=Path.Combine(root,"main","manual-skill-profiles.json"),backups=Path.Combine(root,"backups");
        using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=source,Pooling=false}.ToString()))
        {
            db.Open();using var cmd=db.CreateCommand();cmd.CommandText="""
                CREATE TABLE characters(character_id INTEGER PRIMARY KEY,name TEXT);
                CREATE TABLE character_profiles(character_id INTEGER,auto_skills INTEGER,skills TEXT);
                CREATE TABLE synthetic_tokens(token TEXT);
                INSERT INTO characters VALUES(1,'甲'),(2,'乙');
                INSERT INTO character_profiles VALUES(1,0,'{"3380":"5","3387":3,"bad":"x","9999":99}'),(2,1,'{"3389":3}'),(3,1,'{"3389":5}');
                INSERT INTO synthetic_tokens VALUES('not-a-real-token');
                """;cmd.ExecuteNonQuery();
        }
        ManualSkillProfiles.Write(destination,new Dictionary<long,ManualSkillProfile>{[9]=new(true,new Dictionary<int,int>{{3380,1}})});
        byte[] beforeMain=SHA256.HashData(File.ReadAllBytes(destination)),beforeSource=SHA256.HashData(File.ReadAllBytes(source));
        var report=ManualSkillProfiles.ImportLegacy(source,destination,backups);
        Assert.Equal((2,4,1),(report.Profiles,report.ManualLevels,report.ManualOnlyProfiles));Assert.NotNull(report.BackupPath);Assert.True(File.Exists(report.BackupPath));
        Assert.Equal(beforeMain,SHA256.HashData(File.ReadAllBytes(report.BackupPath!)));Assert.Equal(beforeSource,SHA256.HashData(File.ReadAllBytes(source)));
        var profiles=ManualSkillProfiles.Read(destination);Assert.False(profiles.ContainsKey(9));Assert.False(profiles.ContainsKey(3));Assert.False(profiles[1].UseEsiActiveSkills);Assert.Equal(5,profiles[1].Skills[3380]);Assert.Equal(3,profiles[1].Skills[3387]);Assert.Equal(5,profiles[1].Skills[9999]);Assert.Equal(3,profiles[1].Skills.Count);Assert.True(profiles[2].UseEsiActiveSkills);Assert.Equal(3,profiles[2].Skills[3389]);
    }

    [Fact]
    public void Invalid_legacy_schema_or_skill_json_leaves_existing_main_profile_unchanged()
    {
        string root=Directory.CreateTempSubdirectory("eve-manual-skills-bad-").FullName;string destination=Path.Combine(root,"main.json"),backups=Path.Combine(root,"backups");
        ManualSkillProfiles.Write(destination,new Dictionary<long,ManualSkillProfile>{[1]=new(true,new Dictionary<int,int>{{3380,2}})});byte[] before=SHA256.HashData(File.ReadAllBytes(destination));
        string missingSchema=Path.Combine(root,"other.db");using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=missingSchema,Pooling=false}.ToString())){db.Open();using var cmd=db.CreateCommand();cmd.CommandText="CREATE TABLE unrelated(value TEXT);";cmd.ExecuteNonQuery();}
        Assert.Throws<InvalidDataException>(()=>ManualSkillProfiles.ImportLegacy(missingSchema,destination,backups));
        string badJson=Path.Combine(root,"bad-json.db");using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=badJson,Pooling=false}.ToString())){db.Open();using var cmd=db.CreateCommand();cmd.CommandText="CREATE TABLE characters(character_id INTEGER PRIMARY KEY,name TEXT);CREATE TABLE character_profiles(character_id INTEGER,auto_skills INTEGER,skills TEXT);INSERT INTO characters VALUES(1,'甲');INSERT INTO character_profiles VALUES(1,1,'{bad');";cmd.ExecuteNonQuery();}
        Assert.Throws<InvalidDataException>(()=>ManualSkillProfiles.ImportLegacy(badJson,destination,backups));
        Assert.Equal(before,SHA256.HashData(File.ReadAllBytes(destination)));Assert.False(Directory.Exists(backups));Assert.Throws<FileNotFoundException>(()=>ManualSkillProfiles.ImportLegacy(Path.Combine(root,"missing.db"),destination,backups));
    }
}
