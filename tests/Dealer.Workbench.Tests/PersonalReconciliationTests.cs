using System.IO;
using System.Security.Cryptography;
using System.Text;
using Dealer;
using EveDealer.Core.Models;
using EveDealer.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreAsset = EveDealer.Core.Models.AssetRow;
using CoreBlueprint = EveDealer.Core.Models.BlueprintInstanceRow;
using CoreJob = EveDealer.Core.Models.IndustryJobRow;
using CoreSkill = EveDealer.Core.Models.CharacterSkillRow;

namespace Dealer.Workbench.Tests;

public sealed class PersonalReconciliationTests
{
    sealed class Lab : IDisposable
    {
        internal readonly string Folder = Directory.CreateTempSubdirectory("dealer-reconcile-").FullName;
        internal string MainPath => Path.Combine(Folder, "dealer.db");
        internal string PersonalPath => Path.Combine(Folder, "personal.db");
        internal DealerDb Main { get; }
        internal CharacterStore Store { get; }
        internal Lab()
        {
            Main = new DealerDb(MainPath);
            Store = new CharacterStore(Main);
        }
        public void Dispose()
        {
            Main.Dispose();
            Directory.Delete(Folder, true);
        }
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

    static CoreAsset MainAsset(long pilot, long item, int type, long quantity, string flag = "Hangar", long location = 77, bool singleton = false, bool copy = false) =>
        new(pilot, "character", item, type, location, "station", flag, quantity, singleton, copy);

    static byte[] ReadShared(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    // SQLite may update lock bytes in transient -shm shared memory on any read; database and WAL contents must stay identical.
    static string FileDigests(string folder) => string.Join("\n", Directory.GetFiles(folder).Where(x => !x.EndsWith("-shm", StringComparison.Ordinal)).OrderBy(x => x).Select(file => $"{Path.GetFileName(file)}:{Convert.ToHexString(SHA256.HashData(ReadShared(file)))}"));

    static ReconciliationRow Row(ReconciliationReport report, string module, long id) => report.Rows.Single(x => x.Module == module && x.RecordId == id);
    static ReconciliationCoverage Coverage(ReconciliationReport report, string module, long pilot) => report.Coverage.Single(x => x.Module == module && x.Pilot == pilot);

    static void SeedEqualPilot42(Lab lab)
    {
        lab.Store.ReplaceAssets(42, "character", [MainAsset(42, 11, 34, 200)]);
        lab.Store.ReplaceBlueprints(42, "character", [new CoreBlueprint(42, "character", 101, 688, 77, "Hangar", -2, 20, 10, 3)]);
        lab.Store.ReplaceIndustryJobs(42, "character", [new CoreJob(42, "character", 301, 42, 777, 600, 1, 101, 688, 500, 3, 1234.5, "active", 3600, "2026-12-21T05:00:00Z", "2026-12-21T06:00:00Z")]);
        lab.Store.ReplaceSkills(42, [new CoreSkill(42, 3387, 5, 5, 1280000), new CoreSkill(42, 24625, 4, 5, 512000)]);
        SaveAsset(lab.PersonalPath, 42, new AssetRow(11, 34, 200, 77, "Hangar"));
        SaveBlueprint(lab.PersonalPath, 42, new BlueprintRow(101, 688, -2, 77, "Hangar", 10, 20, 3));
        DateTimeOffset end = DateTimeOffset.Parse("2026-12-21T08:00:00+02:00", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
        SaveJob(lab.PersonalPath, 42, new JobRow(301, 42, 1, 101, 688, 3, "active", end));
        SaveSkill(lab.PersonalPath, 42, new SkillRow(3387, 5, 5, 1280000), new SkillRow(24625, 4, 5, 512000));
    }

    [Fact]
    public void Equal_common_fields_match_with_explicit_unavailable_fields_and_corporation_rows_are_excluded()
    {
        using var lab = new Lab();
        SeedEqualPilot42(lab);
        lab.Store.ReplaceAssets(999, "corporation", [new CoreAsset(999, "corporation", 991, 34, 88, "station", "CorpSilo", 500, false, false)]);
        string before = FileDigests(lab.Folder);
        var report = PersonalReconciliation.Compare(lab.MainPath, lab.PersonalPath);
        Assert.Equal(5, report.Rows.Count);
        Assert.DoesNotContain(report.Coverage, x => x.Pilot == 999);
        var asset = Row(report, "资产", 11);
        Assert.Equal(ReconciliationChange.SameWithLimitations, asset.Change);
        Assert.Contains("location_type", asset.Detail);
        Assert.Contains("is_singleton", asset.Detail);
        Assert.Contains("is_blueprint_copy", asset.Detail);
        Assert.Contains("location_type=station", asset.MainValue);
        Assert.DoesNotContain("location_type", asset.WorkbenchValue);
        Assert.Equal(ReconciliationChange.Same, Row(report, "蓝图", 101).Change);
        Assert.Contains("ME/TE", Row(report, "蓝图", 101).Detail);
        var job = Row(report, "工业任务", 301);
        Assert.Equal(ReconciliationChange.SameWithLimitations, job.Change);
        Assert.Contains("结束时间按UTC时刻比较", job.Detail);
        Assert.Contains("facility_id", job.Detail);
        Assert.Equal(ReconciliationChange.Same, Row(report, "技能", 3387).Change);
        Assert.Equal(ReconciliationChange.Same, Row(report, "技能", 24625).Change);
        var assets = report.Summaries.Single(x => x.Module == "资产");
        Assert.Equal((0, 1, 0, 0, 0), (assets.Same, assets.SameWithLimitations, assets.Different, assets.OnlyMain, assets.OnlyWorkbench));
        Assert.All(report.Coverage, x => { Assert.Equal(SnapshotCoverage.HasRecords, x.Main); Assert.Equal(SnapshotCoverage.HasRecords, x.Workbench); Assert.NotNull(x.MainStamp); Assert.NotNull(x.WorkbenchStamp); });
        Assert.Contains(report.Notes, x => x.Contains("军团记录") && x.Contains("不参与"));
        Assert.Contains(report.Notes, x => x.Contains("不按时间戳先后判冲突"));
        Assert.Equal(before, FileDigests(lab.Folder));
    }

    [Fact]
    public void Differences_and_one_sided_records_are_reported_independently_for_each_module()
    {
        using var lab = new Lab();
        lab.Store.ReplaceAssets(42, "character", [MainAsset(42, 11, 34, 200), MainAsset(42, 12, 35, 5, "Cargo")]);
        lab.Store.ReplaceBlueprints(42, "character", [new CoreBlueprint(42, "character", 101, 688, 77, "Hangar", -2, 19, 10, 3)]);
        lab.Store.ReplaceIndustryJobs(42, "character", [
            new CoreJob(42, "character", 301, 42, 777, 600, 1, 101, 688, 500, 3, 1234.5, "active", 3600, "2026-12-21T05:00:00Z", "2026-12-21T06:00:00Z"),
            new CoreJob(42, "character", 302, 42, 777, 600, 1, 102, 689, 501, 7, 100, "paused", 3600, "2026-12-21T05:00:00Z", "2026-12-21T07:00:00Z")]);
        lab.Store.ReplaceSkills(42, [new CoreSkill(42, 3387, 5, 5, 1280000)]);
        SaveAsset(lab.PersonalPath, 42, new AssetRow(11, 34, 201, 77, "Hangar"), new AssetRow(13, 36, 1, 77, "Hangar"));
        SaveBlueprint(lab.PersonalPath, 42, new BlueprintRow(101, 688, -2, 77, "Hangar", 10, 20, 3));
        DateTimeOffset sameEnd = DateTimeOffset.Parse("2026-12-21T08:00:00+02:00", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
        SaveJob(lab.PersonalPath, 42,
            new JobRow(301, 42, 1, 101, 688, 3, "active", sameEnd),
            new JobRow(303, 42, 1, 103, 690, 4, "ready", DateTimeOffset.UtcNow.AddHours(3)));
        SaveSkill(lab.PersonalPath, 42, new SkillRow(3387, 4, 5, 1279990), new SkillRow(24625, 4, 5, 512000));

        var report = PersonalReconciliation.Compare(lab.MainPath, lab.PersonalPath);
        var asset11 = Row(report, "资产", 11);
        Assert.Equal(ReconciliationChange.Different, asset11.Change);
        Assert.Contains("quantity: 主库=200 / 工作台=201", asset11.Detail);
        Assert.Equal(ReconciliationChange.OnlyMain, Row(report, "资产", 12).Change);
        Assert.Equal(ReconciliationChange.OnlyWorkbench, Row(report, "资产", 13).Change);
        var bp = Row(report, "蓝图", 101);
        Assert.Equal(ReconciliationChange.Different, bp.Change);
        Assert.Contains("time_efficiency: 主库=19 / 工作台=20", bp.Detail);
        Assert.Equal(ReconciliationChange.SameWithLimitations, Row(report, "工业任务", 301).Change);
        Assert.Equal(ReconciliationChange.OnlyMain, Row(report, "工业任务", 302).Change);
        Assert.Equal(ReconciliationChange.OnlyWorkbench, Row(report, "工业任务", 303).Change);
        var skill = Row(report, "技能", 3387);
        Assert.Equal(ReconciliationChange.Different, skill.Change);
        Assert.Contains("active_skill_level: 主库=5 / 工作台=4", skill.Detail);
        Assert.Contains("skillpoints: 主库=1280000 / 工作台=1279990", skill.Detail);
        Assert.Equal(ReconciliationChange.OnlyWorkbench, Row(report, "技能", 24625).Change);
        Assert.Equal((0, 0, 1, 0, 0), report.Summaries.Where(x => x.Module == "蓝图").Select(x => (x.Same, x.SameWithLimitations, x.Different, x.OnlyMain, x.OnlyWorkbench)).Single());
        Assert.Equal((0, 0, 1, 1, 1), report.Summaries.Where(x => x.Module == "资产").Select(x => (x.Same, x.SameWithLimitations, x.Different, x.OnlyMain, x.OnlyWorkbench)).Single());
        Assert.Equal((0, 1, 0, 1, 1), report.Summaries.Where(x => x.Module == "工业任务").Select(x => (x.Same, x.SameWithLimitations, x.Different, x.OnlyMain, x.OnlyWorkbench)).Single());
        Assert.Equal((0, 0, 1, 0, 1), report.Summaries.Where(x => x.Module == "技能").Select(x => (x.Same, x.SameWithLimitations, x.Different, x.OnlyMain, x.OnlyWorkbench)).Single());
        Assert.All(report.Rows, row => Assert.True(row.Pilot == 42));
    }

    [Fact]
    public void Shared_skill_ids_are_compared_per_pilot_without_overwriting_or_duplicate_keys()
    {
        using var lab = new Lab();
        lab.Store.ReplaceSkills(42, [new CoreSkill(42, 3327, 5, 5, 100), new CoreSkill(42, 3387, 5, 5, 1280000)]);
        lab.Store.ReplaceSkills(43, [new CoreSkill(43, 3327, 4, 4, 200)]);
        SaveSkill(lab.PersonalPath, 42, new SkillRow(3327, 5, 5, 100));
        SaveSkill(lab.PersonalPath, 43, new SkillRow(3327, 4, 5, 250), new SkillRow(24625, 1, 1, 5));

        var report = PersonalReconciliation.Compare(lab.MainPath, lab.PersonalPath);
        var skills = report.Rows.Where(x => x.Module == "技能").ToList();
        Assert.Equal(4, skills.Count);
        Assert.Equal(ReconciliationChange.Same, skills.Single(x => x.Pilot == 42 && x.RecordId == 3327).Change);
        var pilot43Shared = skills.Single(x => x.Pilot == 43 && x.RecordId == 3327);
        Assert.Equal(ReconciliationChange.Different, pilot43Shared.Change);
        Assert.Contains("trained_skill_level: 主库=4 / 工作台=5", pilot43Shared.Detail);
        Assert.Contains("skillpoints: 主库=200 / 工作台=250", pilot43Shared.Detail);
        Assert.Equal(ReconciliationChange.OnlyMain, skills.Single(x => x.Pilot == 42 && x.RecordId == 3387).Change);
        Assert.Equal(ReconciliationChange.OnlyWorkbench, skills.Single(x => x.Pilot == 43 && x.RecordId == 24625).Change);

        var pilot42 = Coverage(report, "技能", 42);
        Assert.Equal((2, 1), (pilot42.MainRecords, pilot42.WorkbenchRecords));
        var pilot43 = Coverage(report, "技能", 43);
        Assert.Equal((1, 2), (pilot43.MainRecords, pilot43.WorkbenchRecords));
        var summary = report.Summaries.Single(x => x.Module == "技能");
        Assert.Equal((1, 0, 1, 1, 1), (summary.Same, summary.SameWithLimitations, summary.Different, summary.OnlyMain, summary.OnlyWorkbench));
    }

    [Fact]
    public void Coverage_distinguishes_not_synced_explicit_empty_and_record_presence_per_pilot_and_module()
    {
        using var lab = new Lab();
        lab.Store.ReplaceAssets(42, "character", []);
        lab.Store.ReplaceSkills(42, []);
        lab.Store.ReplaceAssets(44, "character", [MainAsset(44, 441, 34, 10)]);
        SaveAsset(lab.PersonalPath, 42);
        SaveBlueprint(lab.PersonalPath, 43);
        SaveAsset(lab.PersonalPath, 45, new AssetRow(451, 35, 3, 99, "Hangar"));
        var report = PersonalReconciliation.Compare(lab.MainPath, lab.PersonalPath);
        Assert.Equal([42L, 43L, 44L, 45L], report.Coverage.Select(x => x.Pilot).Distinct().Order().ToArray());

        var assets42 = Coverage(report, "资产", 42);
        Assert.Equal(SnapshotCoverage.ExplicitEmpty, assets42.Main); Assert.Equal(SnapshotCoverage.ExplicitEmpty, assets42.Workbench);
        Assert.Equal(0, assets42.MainRecords); Assert.Equal(0, assets42.WorkbenchRecords); Assert.NotNull(assets42.MainStamp); Assert.NotNull(assets42.WorkbenchStamp);
        var skills42 = Coverage(report, "技能", 42);
        Assert.Equal(SnapshotCoverage.ExplicitEmpty, skills42.Main); Assert.Equal(SnapshotCoverage.NotSynced, skills42.Workbench);
        Assert.Null(skills42.WorkbenchStamp);
        var bp43 = Coverage(report, "蓝图", 43);
        Assert.Equal(SnapshotCoverage.NotSynced, bp43.Main); Assert.Equal(SnapshotCoverage.ExplicitEmpty, bp43.Workbench);
        Assert.Equal(0, bp43.WorkbenchRecords);
        var assets44 = Coverage(report, "资产", 44);
        Assert.Equal(SnapshotCoverage.HasRecords, assets44.Main); Assert.Equal(SnapshotCoverage.NotSynced, assets44.Workbench);
        var assets45 = Coverage(report, "资产", 45);
        Assert.Equal(SnapshotCoverage.NotSynced, assets45.Main); Assert.Equal(SnapshotCoverage.HasRecords, assets45.Workbench);
        Assert.Equal(ReconciliationChange.OnlyMain, Row(report, "资产", 441).Change);
        Assert.Equal(ReconciliationChange.OnlyWorkbench, Row(report, "资产", 451).Change);
        Assert.Equal(2, report.Rows.Count);
        Assert.DoesNotContain(report.Rows, x => x.Module == "技能" || x.Module == "蓝图" || x.RecordId == 441 && x.Change == ReconciliationChange.Different);
        Assert.Contains(report.Notes, x => x.Contains("尚未创建快照表") && x.Contains("工业任务") && x.Contains("技能"));
        Assert.Contains(ReconciliationReport.CoverageLabel(SnapshotCoverage.NotSynced), "未同步");
        Assert.Contains("空", ReconciliationReport.CoverageLabel(SnapshotCoverage.ExplicitEmpty));
    }

    [Fact]
    public void Invalid_or_wrong_type_sources_are_rejected_without_creating_or_modifying_files()
    {
        using var folder = new TempFolder();
        string missingMain = folder.File("missing-main.db"), missingWorkbench = folder.File("missing-personal.db");
        Assert.Throws<FileNotFoundException>(() => PersonalReconciliation.Compare(missingMain, missingWorkbench));
        Assert.False(File.Exists(missingMain)); Assert.False(File.Exists(missingWorkbench));

        using var lab = new Lab();
        SeedEqualPilot42(lab);
        var wrongType = Assert.Throws<InvalidDataException>(() => PersonalReconciliation.Compare(lab.MainPath, lab.MainPath));
        Assert.Contains("不是受验证的工作台个人快照库", wrongType.Message);
        byte[] mainBefore = ReadShared(lab.MainPath), personalBefore = ReadShared(lab.PersonalPath);
        using (var db = new SqliteConnection(Connect(lab.PersonalPath)))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE personal_assets SET payload=$p";
            cmd.Parameters.AddWithValue("$p", Encoding.UTF8.GetBytes("{broken snapshot"));
            cmd.ExecuteNonQuery();
        }
        byte[] malformedBefore = ReadShared(lab.PersonalPath);
        Assert.Throws<InvalidDataException>(() => PersonalReconciliation.Compare(lab.MainPath, lab.PersonalPath));
        Assert.Equal(mainBefore, ReadShared(lab.MainPath));
        Assert.Equal(malformedBefore, ReadShared(lab.PersonalPath));

        string emptyMain = folder.File("empty-main.db");
        using (var db = new SqliteConnection(Connect(emptyMain))) db.Open();
        byte[] emptyBefore = File.ReadAllBytes(emptyMain);
        var notMain = Assert.Throws<InvalidDataException>(() => PersonalReconciliation.Compare(emptyMain, lab.PersonalPath));
        Assert.Contains("缺少只读对账所需表", notMain.Message);
        Assert.Equal(emptyBefore, File.ReadAllBytes(emptyMain));
        Assert.NotEqual(Convert.ToBase64String(personalBefore), Convert.ToBase64String(File.ReadAllBytes(lab.PersonalPath)));
    }

    [Fact]
    public void Pre_canceled_comparison_does_not_read_or_write_sources()
    {
        using var lab = new Lab();
        SeedEqualPilot42(lab);
        string before = FileDigests(lab.Folder);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => PersonalReconciliation.Compare(lab.MainPath, lab.PersonalPath, cancel.Token));
        Assert.Equal(before, FileDigests(lab.Folder));
    }

    sealed class TempFolder : IDisposable
    {
        readonly string path = Directory.CreateTempSubdirectory("dealer-reconcile-invalid-").FullName;
        internal string File(string name) => Path.Combine(path, name);
        public void Dispose() => Directory.Delete(path, true);
    }
}
