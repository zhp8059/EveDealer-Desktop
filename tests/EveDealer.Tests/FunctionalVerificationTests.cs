using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;
using Xunit.Abstractions;

namespace EveDealer.Tests;

public sealed class FunctionalVerificationTests
{
    private readonly ITestOutputHelper _output;

    public FunctionalVerificationTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void LegacyFormulaVectors_MatchPythonTestFormulasExactly()
    {
        // 对齐原版 EVE-Dealer-2.5.0 tests/test_formulas.py
        // RIFTER_BP = 691: base 32000 / 6000 / 2500 / 500
        Assert.Equal(32000, IndustryEngine.CalcRequiredMaterial(32000, 1, 0, 0, false));
        Assert.Equal(6000, IndustryEngine.CalcRequiredMaterial(6000, 1, 0, 0, false));
        Assert.Equal(2500, IndustryEngine.CalcRequiredMaterial(2500, 1, 0, 0, false));
        Assert.Equal(500, IndustryEngine.CalcRequiredMaterial(500, 1, 0, 0, false));

        // ME10
        Assert.Equal(28800, IndustryEngine.CalcRequiredMaterial(32000, 1, 10, 0, false));
        Assert.Equal(5400, IndustryEngine.CalcRequiredMaterial(6000, 1, 10, 0, false));
        Assert.Equal(2250, IndustryEngine.CalcRequiredMaterial(2500, 1, 10, 0, false));
        Assert.Equal(450, IndustryEngine.CalcRequiredMaterial(500, 1, 10, 0, false));

        // Raitaru (0.99) + T1 Ship Rig (0.98) => factor 0.9702 => bonus% = (1 - 0.9702) * 100 = 2.98%
        var raitaruRigBonus = (1.0 - 0.99 * 0.98) * 100.0;
        Assert.Equal(31047, IndustryEngine.CalcRequiredMaterial(32000, 1, 0, raitaruRigBonus, false));
        Assert.Equal(5822, IndustryEngine.CalcRequiredMaterial(6000, 1, 0, raitaruRigBonus, false));
        Assert.Equal(2426, IndustryEngine.CalcRequiredMaterial(2500, 1, 0, raitaruRigBonus, false));
        Assert.Equal(486, IndustryEngine.CalcRequiredMaterial(500, 1, 0, raitaruRigBonus, false));

        // ROCKET_BP = 2515: base 33 Trit / 28 Pye
        Assert.Equal(33, IndustryEngine.CalcRequiredMaterial(33, 1, 2, 0, false));
        Assert.Equal(28, IndustryEngine.CalcRequiredMaterial(28, 1, 2, 0, false));
        Assert.Equal(32, IndustryEngine.CalcRequiredMaterial(33, 1, 5, 0, false));
        Assert.Equal(27, IndustryEngine.CalcRequiredMaterial(28, 1, 5, 0, false));
        Assert.Equal(31, IndustryEngine.CalcRequiredMaterial(33, 1, 7, 0, false));
        Assert.Equal(27, IndustryEngine.CalcRequiredMaterial(28, 1, 7, 0, false));

        // ME2 x 2 runs: 先乘 runs 再向上取整
        Assert.Equal(65, IndustryEngine.CalcRequiredMaterial(33, 2, 2, 0, false));
        Assert.Equal(55, IndustryEngine.CalcRequiredMaterial(28, 2, 2, 0, false));

        // JAGUAR_BP = 11401: base 1 Rifter, ME10 x 10 runs => 10 (每流程至少 1)
        Assert.Equal(10, IndustryEngine.CalcRequiredMaterial(1, 10, 10, 0, false));

        // 反应配方不受 ME 影响
        Assert.Equal(1000, IndustryEngine.CalcRequiredMaterial(1000, 1, 10, 0, true));

        // 精炼产出公式校验：floor(baseQty * yield) * (qty / portionSize)
        long RefineOut(long baseQty, double yield, long totalUnits, int portionSize) =>
            (long)Math.Floor(baseQty * yield) * (totalUnits / portionSize);
        Assert.Equal(1500, RefineOut(100, 0.75, 2000, 100));
        Assert.Equal(799, RefineOut(1000, 0.799, 100, 100));
    }

    [Fact]
    public void BackupRestorePending_ReplacesDatabaseSafelyOnStartup()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eve-restore-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var backupDir = Path.Combine(root, "backups");
        var dbPath = Path.Combine(root, "dealer.db");
        var pendingPath = Path.Combine(backupDir, "pending.txt");

        try
        {
            string backupFile;
            using (var db = new DealerDb(dbPath))
            {
                db.ReplaceSdeData("build-orig", [], [], [], []);
                Assert.Equal("build-orig", db.GetSdeMeta("build_number"));
                backupFile = db.BackupToDirectory(backupDir, "manual");
            }

            // 模拟修改当前库
            using (var db = new DealerDb(dbPath))
            {
                db.ReplaceSdeData("build-modified", [], [], [], []);
                Assert.Equal("build-modified", db.GetSdeMeta("build_number"));
            }

            // 写入 pending.txt 并触发恢复
            File.WriteAllText(pendingPath, Path.GetFileName(backupFile));
            var applied = DealerDb.ApplyPendingRestoreIfAny(root, dbPath);
            Assert.True(applied);
            Assert.False(File.Exists(pendingPath));
            Assert.NotEmpty(Directory.GetFiles(backupDir, "*-before-restore.db"));

            using (var db = new DealerDb(dbPath))
            {
                Assert.Equal("ok", db.QuickCheck());
                Assert.Equal("build-orig", db.GetSdeMeta("build_number"));
            }

            // 校验损坏备份不会覆盖现有库且会清除 pending.txt
            var corruptPath = Path.Combine(backupDir, "corrupt.db");
            File.WriteAllText(corruptPath, "not a sqlite database");
            File.WriteAllText(pendingPath, "corrupt.db");
            var appliedCorrupt = DealerDb.ApplyPendingRestoreIfAny(root, dbPath);
            Assert.False(appliedCorrupt);
            Assert.False(File.Exists(pendingPath));

            using (var db = new DealerDb(dbPath))
            {
                Assert.Equal("build-orig", db.GetSdeMeta("build_number"));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RestoreRejectsUnrelatedDatabaseAndKeepsIndependentSnapshots()
    {
        var dir = Directory.CreateTempSubdirectory("dealer-restore-");
        try
        {
            var root = dir.FullName;
            var path = Path.Combine(root, "dealer.db");
            var backups = Path.Combine(root, "backups");
            var pending = Path.Combine(backups, "pending.txt");
            using var db = new DealerDb(path);
            var store = new CharacterStore(db);
            store.UpsertCharacter(new(101,"Pilot",9001,"Corp",0,0,"[]",0,0,1));
            store.ReplaceSkills(101,[new(101,3380,2,5,100)]);
            var first = db.BackupToDirectory(backups);
            store.ReplaceSkills(101,[new(101,3380,4,5,200)]);
            var second = db.BackupToDirectory(backups);
            Assert.NotEqual(first, second);

            using (var other = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={Path.Combine(backups, "unrelated.db")};Pooling=False"))
            {
                other.Open();
                using var cmd = other.CreateCommand();
                cmd.CommandText = "CREATE TABLE catalog(build INTEGER,items BLOB);";
                cmd.ExecuteNonQuery();
            }
            var sibling = Directory.CreateDirectory(Path.Combine(root,"backups-other"));
            File.Copy(first,Path.Combine(sibling.FullName,"outside.db"));
            File.Copy(first, Path.Combine(backups,"legacy-workbench-sample.db"));
            foreach (var value in new[]{"unrelated.db", "legacy-workbench-sample.db", "../backups-other/outside.db", first})
            {
                File.WriteAllText(pending,value);
                Assert.False(DealerDb.ApplyPendingRestoreIfAny(root,path));
                Assert.False(File.Exists(pending));
                Assert.Equal(4, Assert.Single(store.GetSkills(101)).ActiveLevel);
            }
            Assert.Empty(Directory.GetFiles(backups,"*-before-restore.db"));
            File.WriteAllText(pending,Path.GetFileName(first));
            Assert.True(DealerDb.ApplyPendingRestoreIfAny(root,path));
            Assert.Equal(2, Assert.Single(store.GetSkills(101)).ActiveLevel);
            using var safety = new DealerDb(Assert.Single(Directory.GetFiles(backups,"*-before-restore.db")));
            Assert.Equal(4, Assert.Single(new CharacterStore(safety).GetSkills(101)).ActiveLevel);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            dir.Delete(true);
        }
    }
    [Fact]
    public async Task RealOfficialSdeZip_FullImportAndMultiModuleQuery_Passes()
    {
        var sdeZip = FindLocalRealSdeZip();
        Assert.NotNull(sdeZip);
        _output.WriteLine($"Using real SDE archive: {sdeZip}");

        var dir = Path.Combine(Path.GetTempPath(), $"eve-real-sde-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "dealer.db");

        try
        {
            using var db = new DealerDb(dbPath);
            var industryStore = new IndustryStore(db);
            var extendedStore = new ExtendedStore(db);
            using var esi = new EsiClient("EVE-Dealer-Tests/1.0");
            var sde = new SdeImportService(db, esi, industryStore, extendedStore);
            var industry = new IndustryEngine(db, industryStore, esi);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var res = await sde.ImportFromZipAsync(sdeZip!);
            sw.Stop();
            var marks=sde.Landmarks(30000142);
            Assert.Equal(new BattlePoint(0,0,0),Assert.Single(marks,m=>m.Kind=="sun").Position);
            Assert.Contains(marks,m=>m.Id==40009077 && m.Kind=="planet" && m.Position.X==-35639949630);
            Assert.Contains(marks,m=>m.Id==40009081 && m.Kind=="moon" && m.Position.Y==21725629043);
            Assert.Contains(marks,m=>m.Id==60003760 && m.Kind=="station" && m.Position.Z==436489052160 && m.Label.Contains("吉他"));
            Assert.Contains(marks,m=>m.Kind=="stargate" && m.Label.StartsWith("星门 → ") && !m.Label.Contains("#"));
            var gate=Assert.Single(sde.Landmarks(30000777),m=>m.Id==50000001);
            Assert.Equal("stargate",gate.Kind);
            Assert.Equal(new BattlePoint(390565601280,41190481920,-893183385600),gate.Position);
            Assert.Contains("支点",Assert.Single(sde.Landmarks(30100000),m=>m.Id==60015187).Label);
            var destinations=sde.Landmarks(30002459).Where(m=>m.Kind=="stargate").Select(m=>m.Label);
            Assert.Equal(new[]{"星门 → O-VWPB","星门 → 04-LQM","星门 → 4VY-Y1","星门 → U-L4KS","星门 → 6YC-TU"},destinations);
            Assert.Empty(sde.Landmarks(-1));
            var station=new CharacterStore(db).GetUniverseNames([60003760])[60003760];
            Assert.Contains("吉他",station);
            Assert.Contains("卫星 4",station);
            var atlas = System.Text.Json.JsonSerializer.Deserialize<SdeAtlas>(db.GetSdeMeta("ccp_atlas"))!;
            Assert.Contains(atlas.Map.Systems, system => system.Id == 30000142);
            Assert.NotEmpty(atlas.Map.Jumps);
            Assert.Contains(atlas.Ships.Ships, ship => ship.TypeId == 23757);
            _output.WriteLine($"Import completed in {sw.Elapsed.TotalSeconds:F2}s: build={res.BuildNumber}, groups={res.GroupsCount}, types={res.TypesCount}, systems={res.SystemsCount}, gates={res.GatesCount}");

            long Count(string sql)
            {
                using var conn = new Microsoft.Data.Sqlite.SqliteConnection(
                    new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly
                    }.ToString());
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                return Convert.ToInt64(cmd.ExecuteScalar());
            }

            var typesCount = Count("SELECT COUNT(*) FROM sde_types;");
            var groupsCount = Count("SELECT COUNT(*) FROM sde_groups;");
            var catsCount = Count("SELECT COUNT(*) FROM sde_categories;");
            var bpActsCount = Count("SELECT COUNT(*) FROM sde_blueprint_activities;");
            var typeMatsCount = Count("SELECT COUNT(*) FROM sde_type_materials;");
            var schematicsCount = Count("SELECT COUNT(*) FROM sde_planet_schematics;");
            var factionsCount = Count("SELECT COUNT(*) FROM sde_npc_factions;");
            var lpCorpsCount = Count("SELECT COUNT(*) FROM sde_npc_corporations WHERE has_lp_store = 1;");
            var basePriceNonZero = Count("SELECT COUNT(*) FROM sde_types WHERE base_price > 0;");
            var metaGroupNonNull = Count("SELECT COUNT(*) FROM sde_types WHERE meta_group_id IS NOT NULL;");

            _output.WriteLine($"Counts => types={typesCount}, groups={groupsCount}, categories={catsCount}, bp_activities={bpActsCount}, type_materials={typeMatsCount}, schematics={schematicsCount}, factions={factionsCount}, lp_corps={lpCorpsCount}, base_price>0={basePriceNonZero}, meta_group_id!=null={metaGroupNonNull}");

            Assert.True(typesCount > 40000, $"Expected >40000 types, got {typesCount}");
            Assert.True(groupsCount > 1000, $"Expected >1000 groups, got {groupsCount}");
            Assert.True(catsCount > 30, $"Expected >30 categories, got {catsCount}");
            Assert.True(bpActsCount > 5000, $"Expected >5000 blueprint activities, got {bpActsCount}");
            Assert.True(typeMatsCount > 10000, $"Expected >10000 type materials, got {typeMatsCount}");
            Assert.True(schematicsCount > 60, $"Expected >60 planet schematics, got {schematicsCount}");
            Assert.True(factionsCount > 10, $"Expected >10 factions, got {factionsCount}");
            Assert.True(lpCorpsCount > 100, $"Expected >100 LP corporations, got {lpCorpsCount}");
            Assert.True(basePriceNonZero > 1000, $"Expected >1000 base_price>0, got {basePriceNonZero}");
            Assert.True(metaGroupNonNull > 1000, $"Expected >1000 meta_group_id not null, got {metaGroupNonNull}");

            // 验证真实蓝图 RIFTER_BP (691) ME10 材料向量
            var calc = industry.CalculateBlueprint(691, "manufacturing", runs: 1, me: 10);
            Assert.NotNull(calc);
            var byMat = calc!.Materials.ToDictionary(m => m.TypeId, m => m.RequiredQty);
            Assert.Equal(28800, byMat[34]);
            Assert.Equal(5400, byMat[35]);
            Assert.Equal(2250, byMat[36]);
            Assert.Equal(450, byMat[37]);

            Assert.False(calc.HasAdjustedPrices);
            db.ReplaceGlobalPrices([new(34,1,1),new(35,2,2),new(36,4,4),new(37,8,8)]);
            var job=industry.CalculateBlueprint(691,"manufacturing",3,10,20,2,25,5,.25,4,systemFeeBonusPercent:10)!;
            Assert.Equal(587,job.ProductTypeId);
            Assert.Equal(3,job.ProductQuantity);
            Assert.Equal(new long[]{84672,15876,6615,1323},job.Materials.OrderBy(m=>m.TypeId).Select(m=>m.RequiredQty));
            Assert.Contains(job.Skills,s=>s.SkillId==3380 && s.RequiredLevel==1);
            Assert.Equal(10800,job.TimeSeconds,6);
            Assert.True(job.HasAdjustedPrices);
            Assert.Equal(174000,job.Eiv);
            Assert.Equal(153468,job.MaterialCost);
            Assert.Equal(7830+435+6960,job.InstallFee,6);
            Assert.Equal(168693,job.TotalCost,6);
            var research=industry.SimulateResearch(691,false,0,1,.75,58000,5,4,.25)!;
            Assert.Equal(1575,research.TotalSeconds);
            Assert.Equal(107,research.TotalCost,6);
            Assert.Equal(2100,industry.SimulateResearch(691,true,0,1)!.TotalSeconds);
            var activities=industryStore.ResearchActivities(691);
            Assert.Contains(activities,a=>a.Activity=="copying" && a.Seconds==4800);
            Assert.Contains(activities,a=>a.Activity=="invention" && a.Seconds==63900 && a.Product==11372 && a.Probability==.3);
            Assert.Null(industry.CalculateBlueprint(691,"invention"));
            Assert.Null(industry.CalculateBlueprint(691,"copying"));
            Assert.Null(industry.CalculateBlueprint(-1));

            // 验证真实星门最短路径：Jita (30000142) -> Amarr (30002187)
            var route = db.FindShortestStargateRoute(30000142, 30002187);
            Assert.True(route.Count >= 10, $"Expected valid Jita->Amarr route, got {route.Count} systems");
            Assert.Equal(30000142, route[0].SystemId);
            Assert.Equal(30002187, route[^1].SystemId);
            _output.WriteLine($"Jita->Amarr shortest route: {route.Count - 1} hops ({string.Join(" -> ", route.Take(5).Select(h => h.Name))} ... {route[^1].Name})");

            Assert.Equal("ok", db.QuickCheck());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ConcurrentReadAndMacroKvWrite_DoesNotThrowSqliteLocked()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eve-lock-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "dealer.db");

        try
        {
            using var db = new DealerDb(dbPath);
            var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,
                Cache = Microsoft.Data.Sqlite.SqliteCacheMode.Default,
                DefaultTimeout = 10
            }.ToString();

            var tasks = new List<Task>();
            for (var i = 0; i < 6; i++)
            {
                var id = i;
                tasks.Add(Task.Run(() =>
                {
                    for (var iter = 0; iter < 15; iter++)
                    {
                        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(cs);
                        conn.Open();
                        using var pragma = conn.CreateCommand();
                        pragma.CommandText = "PRAGMA busy_timeout=10000;";
                        pragma.ExecuteNonQuery();

                        if (id % 2 == 0)
                        {
                            using var write = conn.CreateCommand();
                            write.CommandText = """
                                INSERT INTO macro_kv (key, value) VALUES ($k, $v)
                                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                                """;
                            write.Parameters.AddWithValue("$k", $"k_{id}");
                            write.Parameters.AddWithValue("$v", $"v_{iter}");
                            write.ExecuteNonQuery();
                        }
                        else
                        {
                            using var read = conn.CreateCommand();
                            read.CommandText = "SELECT COUNT(*) FROM macro_kv; SELECT COUNT(*) FROM sde_types;";
                            using var r = read.ExecuteReader();
                            while (r.Read()) { }
                        }
                    }
                }));
            }

            await Task.WhenAll(tasks);
            Assert.Equal("ok", db.QuickCheck());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static string? FindLocalRealSdeZip()
    {
        var source = Environment.GetEnvironmentVariable("EVE_TEST_SDE");
        if (!string.IsNullOrWhiteSpace(source)) return File.Exists(source) ? source : null;
        var cur = new DirectoryInfo(AppContext.BaseDirectory);
        while (cur is not null)
        {
            var candidateDir = Path.Combine(cur.FullName, "src", "EveDealer.Desktop", "bin", "Debug", "net10.0-windows10.0.19041.0", "data", "sde");
            if (Directory.Exists(candidateDir))
            {
                var zip = Directory.GetFiles(candidateDir, "sde-*.zip").OrderByDescending(f => f).FirstOrDefault();
                if (zip is not null) return zip;
            }
            cur = cur.Parent;
        }
        return null;
    }
}
