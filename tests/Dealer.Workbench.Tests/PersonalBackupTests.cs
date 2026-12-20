using System.IO;
using System.Text;
using System.Text.Json;
using Dealer;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Dealer.Workbench.Tests;

public sealed class PersonalBackupTests
{
    sealed class TempFolder : IDisposable
    {
        readonly string path = Directory.CreateTempSubdirectory("dealer-personal-backup-").FullName;
        internal string File(string name = "personal.db") => Path.Combine(path, name);
        public void Dispose() => Directory.Delete(path, true);
    }

    static string Connect(string file) => new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, DefaultTimeout = 3 }.ToString();

    static void SaveAsset(string file, long pilot, params AssetRow[] rows) =>
        new PersonalSnapshot<AssetRow>(pilot, "合成角色", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), rows).Save(file);

    static void SaveBlueprint(string file, long pilot, params BlueprintRow[] rows) =>
        new PersonalSnapshot<BlueprintRow>(pilot, "合成角色", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), rows).Save(file);

    static void SaveJob(string file, long pilot, params JobRow[] rows) =>
        new PersonalSnapshot<JobRow>(pilot, "合成角色", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), rows).Save(file);

    static void SaveSkill(string file, long pilot, params SkillRow[] rows) =>
        new PersonalSnapshot<SkillRow>(pilot, "合成角色", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), rows).Save(file);

    static void SeedAllModules(string file)
    {
        long end = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        SaveAsset(file, 42, new AssetRow(11, 34, 200, 77, "Hangar"), new AssetRow(12, 35, 10, 77, "Cargo"));
        SaveAsset(file, 43, new AssetRow(21, 34, 50, 88, "Hangar"));
        SaveBlueprint(file, 42, new BlueprintRow(101, 688, -2, 77, "Hangar", 10, 20, 3), new BlueprintRow(102, 689, 1, 77, "Hangar", 0, 0, -1));
        SaveJob(file, 42, new JobRow(301, 42, 1, 101, 688, 3, "active", DateTimeOffset.FromUnixTimeSeconds(end)));
        SaveSkill(file, 42, new SkillRow(3387, 5, 5, 1280000), new SkillRow(24625, 4, 5, 512000));
        SaveSkill(file, 43, new SkillRow(3387, 3, 3, 80000));
    }

    [Fact]
    public void Inspection_validates_all_four_modules_and_summarizes_pilots_without_names()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        SeedAllModules(file);
        byte[] before = File.ReadAllBytes(file);
        var info = Backup.Inspect(file);
        Assert.Equal(PersonalBackup.Kind, info.Kind);
        Assert.Equal(2, info.Characters);
        Assert.Equal(9, info.Types);
        Assert.Equal(0, info.Orders);
        string text = info.ToString();
        Assert.Contains("未加密", text);
        Assert.Contains("资产 2 角色 / 3 条", text);
        Assert.Contains("蓝图 1 角色 / 2 条", text);
        Assert.Contains("工业任务 1 角色 / 1 条", text);
        Assert.Contains("技能 2 角色 / 3 条", text);
        Assert.Contains("逻辑容量", text);
        Assert.DoesNotContain("合成角色", text);
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public void Verified_personal_backup_drill_and_restore_create_new_files_and_never_overwrite()
    {
        using var folder = new TempFolder();
        string source = folder.File();
        SeedAllModules(source);
        byte[] before = File.ReadAllBytes(source);
        var info = Backup.Inspect(source);
        var drill = Backup.Copy(source, null, info.Kind);
        Assert.Equal(PersonalBackup.Kind, drill.Kind);
        Assert.Equal(info.Characters, drill.Characters);
        Assert.Equal(info.Types, drill.Types);
        Assert.Equal(before, File.ReadAllBytes(source));
        Assert.Equal([source], Directory.GetFiles(Path.GetDirectoryName(source)!));

        string backup = folder.File("backup.db"), restored = folder.File("restored.db");
        var saved = Backup.Copy(source, backup, info.Kind);
        Assert.Equal(info.Characters, saved.Characters);
        Assert.True(File.Exists(backup));
        Assert.Equal(before, File.ReadAllBytes(source));
        var recovered = Backup.Copy(backup, restored, info.Kind);
        Assert.Equal(info.Characters, recovered.Characters);
        Assert.Equal(info.Types, recovered.Types);
        Assert.Equal(Backup.Inspect(source).ToString(), Backup.Inspect(restored).ToString());
        Assert.Equal(before, File.ReadAllBytes(source));

        var expectedAssets = PersonalSnapshot<AssetRow>.Read(source).OrderBy(x => x.character_id).Select(x => x.assets).ToArray();
        var actualAssets = PersonalSnapshot<AssetRow>.Read(restored).OrderBy(x => x.character_id).Select(x => x.assets).ToArray();
        Assert.Equal(expectedAssets[0], actualAssets[0]);
        Assert.Equal(expectedAssets[1], actualAssets[1]);
        Assert.Equal(PersonalSnapshot<JobRow>.Read(source).Single().assets.Single(), PersonalSnapshot<JobRow>.Read(restored).Single().assets.Single());
        Assert.Equal(PersonalSnapshot<SkillRow>.Read(source).Sum(x => x.assets.Length), PersonalSnapshot<SkillRow>.Read(restored).Sum(x => x.assets.Length));

        byte[] restoredBefore = File.ReadAllBytes(restored);
        Assert.Throws<IOException>(() => Backup.Copy(backup, restored, info.Kind));
        Assert.Equal(restoredBefore, File.ReadAllBytes(restored));
        Assert.Throws<InvalidDataException>(() => Backup.Copy(backup, folder.File("wrong-kind.db"), "公开行情库"));
        Assert.False(File.Exists(folder.File("wrong-kind.db")));
    }

    [Fact]
    public void Partial_module_tables_and_explicit_empty_snapshots_are_distinct()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        SaveAsset(file, 42, new AssetRow(11, 34, 5, 77, "Hangar"));
        var partial = Backup.Inspect(file);
        Assert.Equal(PersonalBackup.Kind, partial.Kind);
        Assert.Equal(1, partial.Characters); Assert.Equal(1, partial.Types);
        Assert.Contains("资产 1 角色 / 1 条", partial.ToString());
        Assert.Contains("尚未同步的模块：蓝图、工业任务、技能", partial.ToString());

        SaveSkill(file, 43);
        var withEmpty = Backup.Inspect(file);
        Assert.Equal(2, withEmpty.Characters); Assert.Equal(1, withEmpty.Types);
        Assert.Contains("技能 1 角色 / 0 条", withEmpty.ToString());
        Assert.Contains("尚未同步的模块：蓝图、工业任务", withEmpty.ToString());
        Assert.Single(PersonalSnapshot<SkillRow>.Read(file));
        Assert.Empty(PersonalSnapshot<SkillRow>.Read(file).Single().assets);
    }

    [Theory]
    [InlineData("malformed-json")]
    [InlineData("pilot-mismatch")]
    [InlineData("stamp-mismatch")]
    [InlineData("invalid-skill-level")]
    public void Invalid_payload_or_ownership_is_rejected_as_not_verified(string kind)
    {
        using var folder = new TempFolder();
        string file = folder.File();
        if (kind == "invalid-skill-level")
        {
            SeedAllModules(file);
            using var db = new SqliteConnection(Connect(file));
            db.Open();
            string forged = JsonSerializer.Serialize(new PersonalSnapshot<SkillRow>(42, "合成角色", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), [new SkillRow(3387, 9, 5, 123)]));
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE personal_skills SET payload=$p WHERE pilot=42";
            cmd.Parameters.AddWithValue("$p", Encoding.UTF8.GetBytes(forged));
            cmd.ExecuteNonQuery();
        }
        else
        {
            SaveAsset(file, 42, new AssetRow(11, 34, 5, 77, "Hangar"));
            using var db = new SqliteConnection(Connect(file));
            db.Open();
            using var cmd = db.CreateCommand();
            if (kind == "malformed-json") cmd.CommandText = "UPDATE personal_assets SET payload=$p";
            else if (kind == "pilot-mismatch") cmd.CommandText = "UPDATE personal_assets SET pilot=99";
            else cmd.CommandText = "UPDATE personal_assets SET stamp=stamp+1";
            if (kind == "malformed-json") cmd.Parameters.AddWithValue("$p", Encoding.UTF8.GetBytes("{not a snapshot"));
            cmd.ExecuteNonQuery();
        }
        byte[] before = File.ReadAllBytes(file);
        var error = Assert.Throws<InvalidDataException>(() => Backup.Inspect(file));
        Assert.Contains("未通过", error.Message);
        Assert.Contains("原文件未被修改", error.Message);
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData("wrong-column")]
    [InlineData("mixed-unknown-table")]
    public void Incompatible_or_mixed_personal_database_is_not_accepted_for_backup(string kind)
    {
        using var folder = new TempFolder();
        string file = folder.File();
        using (var db = new SqliteConnection(Connect(file)))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = kind == "wrong-column"
                ? "CREATE TABLE personal_assets(pilot INTEGER PRIMARY KEY,stamp INTEGER NOT NULL,payload TEXT NOT NULL)"
                : "CREATE TABLE personal_assets(pilot INTEGER PRIMARY KEY,stamp INTEGER NOT NULL,payload BLOB NOT NULL); CREATE TABLE secrets(note TEXT); INSERT INTO secrets VALUES('keep');";
            cmd.ExecuteNonQuery();
        }
        byte[] before = File.ReadAllBytes(file);
        var error = Assert.Throws<InvalidDataException>(() => Backup.Inspect(file));
        Assert.True(error.Message.Contains("结构不兼容") || error.Message.Contains("未识别"), error.Message);
        Assert.Equal(before, File.ReadAllBytes(file));
    }
}
