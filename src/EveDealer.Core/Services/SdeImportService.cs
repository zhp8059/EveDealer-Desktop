using System.IO.Compression;
using System.Text.Json;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

public sealed record SdeImportResult(string BuildNumber, int GroupsCount, int TypesCount, int SystemsCount, int GatesCount);

public sealed partial class SdeImportService
{
    private readonly DealerDb _db;
    private readonly IEsiClient _esi;
    private readonly IndustryStore? _industry;
    private readonly ExtendedStore? _extended;
    private readonly SharedRefresh<(bool Local,string Path,string? Build),SdeImportResult> imports=new((_,_)=>true);

    public SdeImportService(DealerDb db, IEsiClient esi, IndustryStore? industry = null, ExtendedStore? extended = null)
    {
        _db = db;
        _esi = esi;
        _industry = industry;
        _extended = extended;
    }

    public async Task<string> FetchLatestBuildNumberAsync(CancellationToken ct = default)
    {
        using var resp = await _esi.RawHttpClient.GetAsync(AppConfig.SdeLatestUrl, ct);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(ct);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("buildNumber", out var b))
                if (long.TryParse(b.ToString(), out var build) && build > 0) return build.ToString();
        }
        throw new InvalidDataException("CCP 未返回有效 SDE 版本号。");
    }

    internal async Task CheckOnStartupAsync(string cacheDir, IProgress<(string Message,double Percent)> progress,
        Task otherWriters, CancellationToken ct)
    {
        // Skip only a successful recent check for this exact local build. Manual updates always check CCP.
        var build = _db.GetSdeMeta("build_number");
        if(long.TryParse(build,out var number) && number>0 && !HasIndustryData())
        {
            string path=Path.Combine(cacheDir,$"sde-{number}.zip");
            if(File.Exists(path))
            {
                await otherWriters.WaitAsync(ct);
                await Task.Run(()=>
                {
                    using var zip=ZipFile.OpenRead(path);
                    if(ReadBuildFromZip(zip) is string version && version!=build)return;
                    using var db=_db.OpenConnection();
                    using var tx=db.BeginTransaction();
                    using var check=db.CreateCommand();
                    check.Transaction=tx;
                    check.CommandText="SELECT value FROM sde_meta WHERE key='build_number'";
                    if(check.ExecuteScalar() as string!=build)return;
                    WriteIndustryAttributes(zip,tx,ct);
                    tx.Commit();
                },ct);
            }
        }
        var checkedAt = _db.GetSdeMeta("startup_checked").Split('/');
        if (build.Length > 0 && checkedAt.Length == 2 && checkedAt[0] == build &&
            long.TryParse(checkedAt[1], out var stamp) && StartupMarketSync.Fresh(stamp) && _db.SdeCounts().Types > 1000)
            return;
        var result = await DownloadAndImportLatestAsync(cacheDir,progress,ct,otherWriters);
        ct.ThrowIfCancellationRequested();
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO sde_meta(key,value) VALUES('startup_checked',$stamp)";
        cmd.Parameters.AddWithValue("$stamp", $"{result.BuildNumber}/{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
        cmd.ExecuteNonQuery();
    }

    private bool HasIndustryData()
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT 1 FROM sde_industry_attributes LIMIT 1";
        return cmd.ExecuteScalar()!=null;
    }

    public Task<SdeImportResult> DownloadAndImportLatestAsync(
        string cacheDir,
        IProgress<(string Message, double Percent)>? progress = null,
        CancellationToken ct = default) => DownloadAndImportLatestAsync(cacheDir,progress,ct,null);

    private Task<SdeImportResult> DownloadAndImportLatestAsync(string cacheDir,
        IProgress<(string Message, double Percent)>? progress, CancellationToken ct, Task? otherWriters)
        =>imports.RunAsync((false,Path.GetFullPath(cacheDir),null),()=>DownloadLatestAsync(cacheDir,progress,ct,otherWriters),ct);

    private async Task<SdeImportResult> DownloadLatestAsync(string cacheDir,
        IProgress<(string Message, double Percent)>? progress, CancellationToken ct, Task? otherWriters)
    {
        Directory.CreateDirectory(cacheDir);
        progress?.Report(("正在检查 CCP 官方 SDE 最新版本...", 2));
        using var checkTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (otherWriters != null) checkTimeout.CancelAfter(TimeSpan.FromSeconds(12));
        var latestBuild = await FetchLatestBuildNumberAsync(checkTimeout.Token);
        var zipPath = Path.Combine(cacheDir, $"sde-{latestBuild}.zip");
        var currentBuild = _db.GetSdeMeta("build_number", "");
        if (!string.IsNullOrEmpty(currentBuild) && currentBuild == latestBuild)
        {
            var stats = _db.SdeCounts();
            if (stats.Types > 1000 && (File.Exists(zipPath) || HasIndustryData()))
            {
                // Backfill newly indexed SDE sections without importing the full archive again.
                if (File.Exists(zipPath))
                {
                    using var conn = _db.OpenConnection();
                    using var check = conn.CreateCommand();
                    check.CommandText = "SELECT 1 FROM sde_station_names WHERE EXISTS(SELECT 1 FROM sde_meta WHERE key='station_names_version' AND value='2') LIMIT 1";
                    bool noNames=check.ExecuteScalar() is null;
                    check.CommandText = "SELECT 1 FROM sde_compression LIMIT 1";
                    bool noCompression=check.ExecuteScalar() is null;
                    check.CommandText = "SELECT 1 FROM sde_landmarks LIMIT 1";
                    bool noLandmarks=check.ExecuteScalar() is null;
                    check.CommandText = "SELECT 1 FROM sde_landmarks WHERE kind='stargate' AND destination_system_id IS NOT NULL LIMIT 1";
                    bool noGates=check.ExecuteScalar() is null;
                    check.CommandText = "SELECT 1 FROM sde_npc_names LIMIT 1";
                    bool noNpcs=check.ExecuteScalar() is null;
                    check.CommandText = "SELECT 1 FROM sde_industry_attributes LIMIT 1";
                    bool noAttributes=check.ExecuteScalar() is null;
                    if (noAttributes || noNames || noNpcs || noCompression || noLandmarks || noGates)
                    {
                        if (otherWriters != null) await otherWriters.WaitAsync(ct);
                        await Task.Run(async () =>
                        {
                            using var zip = ZipFile.OpenRead(zipPath);
                            if (ReadBuildFromZip(zip) is string build && build != latestBuild) return;
                            var names = noNames?StationNames(zip, ParseSystems(zip, ct), ParseNpcCorporations(zip, ct), ct):null;
                            using var tx = conn.BeginTransaction();
                            if(names!=null)WriteStations(tx, names, ct);
                            if(noNpcs)WriteNpcNames(zip,tx,ParseFactions(zip,ct),ParseNpcCorporations(zip,ct),ct);
                            if(noCompression)WriteCompression(zip,tx,ct);
                            if(noAttributes)WriteIndustryAttributes(zip,tx,ct);
                            if(noLandmarks || noGates)await WriteLandmarks(zip,tx,ct,gatesOnly:!noLandmarks);
                            ct.ThrowIfCancellationRequested();
                            tx.Commit();
                        }, ct);
                    }
                }
                progress?.Report(($"本地 SDE 已是最新版本 ({latestBuild})，跳过下载。", 100));
                return new SdeImportResult(latestBuild, stats.Groups, stats.Types, 0, 0);
            }
        }

        if (!File.Exists(zipPath))
        {
            var tmp = zipPath + ".part";
            progress?.Report(($"正在下载 SDE JSONL 包 (Build {latestBuild})...", 5));
            // CCP's latest ZIP alias returns 302. Request the exact build already checked on this host.
            using var resp = await _esi.RawHttpClient.GetAsync(AppConfig.SdeZipUrl(long.Parse(latestBuild)), HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            if (resp.StatusCode != System.Net.HttpStatusCode.OK)
                throw new InvalidDataException("SDE 下载不完整，保留原版本。");
            var total = resp.Content.Headers.ContentLength ?? -1L;
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = File.Create(tmp))
            {
                var buf = new byte[81920];
                long readTotal = 0, reported = 0;
                int n;
                while (true)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(30));
                    try { n = await src.ReadAsync(buf, idle.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    { throw new TimeoutException("SDE 下载 30 秒未收到数据，请稍后重试。"); }
                    if (n==0) break;
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    readTotal += n;
                    if (total > 0 && (readTotal - reported >= 524288 || readTotal == total))
                    {
                        reported = readTotal;
                        var pct = 5 + 45.0 * readTotal / total;
                        progress?.Report(($"下载 SDE：{readTotal / (1024.0 * 1024.0):F1} / {total / (1024.0 * 1024.0):F1} MB", pct));
                    }
                }
            }
            ct.ThrowIfCancellationRequested();
            if (total >= 0 && new FileInfo(tmp).Length != total)
                throw new InvalidDataException("SDE 包长度不符，请稍后重试。");
            File.Move(tmp, zipPath, overwrite: true);
        }

        // Download while ESI is busy, but don't hold the long SDE write transaction over other saves.
        if (otherWriters != null) await otherWriters.WaitAsync(ct);
        try { return await ImportCoreAsync(zipPath, latestBuild, progress, ct); }
        catch(Exception ex) when (ex is InvalidDataException or JsonException)
        {
            // Keep an invalid download for diagnosis without blocking the next version check.
            if(File.Exists(zipPath)) File.Move(zipPath,zipPath+"."+Guid.NewGuid().ToString("N")+".invalid");
            throw;
        }
    }

    public Task<SdeImportResult> ImportFromZipAsync(
        string zipPath,
        string? explicitBuild = null,
        IProgress<(string Message, double Percent)>? progress = null,
        CancellationToken ct = default)
        =>imports.RunAsync((true,Path.GetFullPath(zipPath),explicitBuild),()=>ImportCoreAsync(zipPath,explicitBuild,progress,ct),ct);

    private Task<SdeImportResult> ImportCoreAsync(string zipPath,string? explicitBuild,
        IProgress<(string Message,double Percent)>? progress,CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            if (!File.Exists(zipPath))
                throw new FileNotFoundException("未找到 SDE ZIP 文件", zipPath);

            using var zip = ZipFile.OpenRead(zipPath);
            var declared=ReadBuildFromZip(zip);
            if (declared!=null && explicitBuild!=null && declared!=explicitBuild)
                throw new InvalidDataException("SDE 包版本与请求版本不一致。");
            var build = explicitBuild ?? declared ?? Path.GetFileNameWithoutExtension(zipPath);

            progress?.Report(("正在解析物品分类与分组...", 52));
            var categories = ParseCategories(zip, ct);
            var groups = ParseGroups(zip, ct);

            progress?.Report(("正在解析物品目录 (types.jsonl)...", 62));
            var iconTypes = new Dictionary<int,int>();
            var types = ParseTypes(zip, ct, iconTypes);
            var marketGroups = ParseMarketGroups(zip, iconTypes, ct);

            progress?.Report(("正在解析星系与星门...", 74));
            var systems = ParseSystems(zip, ct);
            var gates = ParseGates(zip, ct);

            progress?.Report(("正在解析蓝图与精炼配方...", 78));
            var (bpActs, bpMats, bpProds, bpSkills) = ParseBlueprints(zip, ct);
            var typeMats = ParseTypeMaterials(zip, ct);

            progress?.Report(("正在解析行星配方、NPC 势力与军团...", 84));
            var schematics = ParsePlanetSchematics(zip, ct);
            var factions = ParseFactions(zip, ct);
            var npcCorps = ParseNpcCorporations(zip, ct);
            var stations = StationNames(zip, systems, npcCorps, ct);

            progress?.Report(("正在写入 SQLite（单事务原子提交）...", 88));
            ct.ThrowIfCancellationRequested();
            var atlas = BuildAtlas(zip, types, groups, gates, ct);
            if (groups.Count==0 || types.Count==0 || (explicitBuild!=null && (systems.Count==0 || gates.Count==0))) throw new InvalidDataException("SDE 物品或分组为空，保留原版本。");
            var atlasJson=atlas==null?"":JsonSerializer.Serialize(atlas);
            ct.ThrowIfCancellationRequested();
            using var conn=_db.OpenConnection();
            using var tx=conn.BeginTransaction();
            DealerDb.WriteSdeData(tx,build, groups, types, systems, gates, categories,
                atlasJson,marketGroups);
            WriteStations(tx, stations, ct);
            WriteNpcNames(zip,tx,factions,npcCorps,ct);
            await WriteLandmarks(zip,tx,ct);
            WriteCompression(zip,tx,ct);
        WriteIndustryAttributes(zip,tx,ct);
            ct.ThrowIfCancellationRequested();
            if (_industry is not null && (bpActs.Count > 0 || typeMats.Count > 0))
            {
                IndustryStore.WriteSdeIndustryData(tx,bpActs, bpMats, bpProds, bpSkills, typeMats);
            }
            if (_extended is not null && (schematics.Count > 0 || factions.Count > 0 || npcCorps.Count > 0))
            {
                ExtendedStore.WriteSdeExtendedData(tx,schematics, factions, npcCorps);
            }

            ct.ThrowIfCancellationRequested();
            using var verify=conn.CreateCommand();
            verify.Transaction=tx;
            verify.CommandText="PRAGMA quick_check";
            var check=verify.ExecuteScalar() as string ?? "unknown";
            if (!check.Equals("ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"SDE 写入后数据库校验失败：{check}");

            ct.ThrowIfCancellationRequested();
            tx.Commit();
            _db.SdeCommitted();
            progress?.Report(($"SDE 导入完成：{types.Count:N0} 物品，{groups.Count:N0} 分组 (Build {build})", 100));
            return new SdeImportResult(build, groups.Count, types.Count, systems.Count, gates.Count);
        }, ct);
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive zip, string fileName) =>
        zip.Entries.FirstOrDefault(e =>
            e.Name.Equals(fileName, StringComparison.OrdinalIgnoreCase));

    private static string? ReadBuildFromZip(ZipArchive zip)
    {
        var entry = FindEntry(zip, "_sde.jsonl");
        if (entry is null) return null;
        using var sr = new StreamReader(entry.Open());
        while (sr.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("buildNumber", out var b))
                if (long.TryParse(b.ToString(), out var build) && build > 0) return build.ToString();
        }
        return null;
    }

    private static List<SdeCategoryRecord> ParseCategories(ZipArchive zip, CancellationToken ct)
    {
        var list = new List<SdeCategoryRecord>();
        var entry = FindEntry(zip, "categories.jsonl");
        if (entry is null) return list;

        using var sr = new StreamReader(entry.Open());
        while (sr.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!TryGetInt(root, "_key", out var id) && !TryGetInt(root, "categoryID", out id))
                continue;
            var (zh, en) = ReadLocalized(root, "name");
            list.Add(new SdeCategoryRecord(id, zh, en));
        }
        return list;
    }

    private static List<SdeGroupRecord> ParseGroups(ZipArchive zip, CancellationToken ct)
    {
        var list = new List<SdeGroupRecord>();
        var entry = FindEntry(zip, "groups.jsonl");
        if (entry is null) return list;

        using var sr = new StreamReader(entry.Open());
        while (sr.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!TryGetInt(root, "_key", out var id) && !TryGetInt(root, "groupID", out id))
                continue;
            TryGetInt(root, "categoryID", out var catId);
            var (zh, en) = ReadLocalized(root, "name");
            list.Add(new SdeGroupRecord(id, catId, zh, en));
        }
        return list;
    }

    private static string ParseMarketGroups(ZipArchive zip, Dictionary<int,int> iconTypes, CancellationToken ct)
    {
        var entry = FindEntry(zip,"marketGroups.jsonl");
        if (entry == null) return "";
        using var reader = new StreamReader(entry.Open());
        var groups = new Dictionary<int,SdeMarketGroup>();
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!TryGetInt(root,"_key",out var id) && !TryGetInt(root,"marketGroupID",out id))
                throw new InvalidDataException("市场目录缺少分组 ID。");
            if (!TryGetInt(root,"parentGroupID",out var parent) &&
                root.TryGetProperty("parentGroupID",out var parentValue) && parentValue.ValueKind!=JsonValueKind.Null)
                throw new InvalidDataException($"市场分组 {id} 的父级 ID 无效。");
            TryGetInt(root,"iconID",out var icon);
            var (zh,en) = ReadLocalized(root,"name");
            if (string.IsNullOrWhiteSpace(zh))
                throw new InvalidDataException($"市场分组 {id} 缺少名称。");
            if (id <= 0 || !groups.TryAdd(id,new(id,parent,zh,en,iconTypes.GetValueOrDefault(icon))))
                throw new InvalidDataException($"无效或重复的市场分组 ID {id}。");
        }
        foreach (var group in groups.Values)
        {
            var current = group;
            for (int depth=0; current.ParentId!=0; depth++)
                if (depth>=64 || !groups.TryGetValue(current.ParentId,out current))
                    throw new InvalidDataException($"市场分组 {group.Id} 的父级缺失或循环引用。");
        }
        return groups.Count==0 ? "" : JsonSerializer.Serialize(groups.Values);
    }

    private static List<SdeTypeRecord> ParseTypes(ZipArchive zip, CancellationToken ct, Dictionary<int,int>? iconTypes=null)
    {
        var list = new List<SdeTypeRecord>(55000);
        var entry = FindEntry(zip, "types.jsonl");
        if (entry is null)
            throw new InvalidDataException("SDE ZIP 中缺少 types.jsonl");

        using var sr = new StreamReader(entry.Open());
        while (sr.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!TryGetInt(root, "_key", out var id) && !TryGetInt(root, "typeID", out id))
                continue;

            TryGetInt(root, "groupID", out var gid);
            var (zh, en) = ReadLocalized(root, "name");
            var vol = TryGetDouble(root, "volume", out var v) ? v : 0;
            var pvol = TryGetDouble(root, "packagedVolume", out var pv) ? pv : 0;
            var pub = root.TryGetProperty("published", out var pubEl) && pubEl.ValueKind == JsonValueKind.True;
            // The bundled icon pack is keyed by type ID, not by SDE icon ID.
            if (pub && iconTypes!=null && TryGetInt(root,"iconID",out var iconId)) iconTypes.TryAdd(iconId,id);
            int? mgid = TryGetInt(root, "marketGroupID", out var mg) ? mg : null;
            var portionSize = TryGetInt(root, "portionSize", out var ps) && ps > 0 ? ps : 1;
            var basePrice = TryGetDouble(root, "basePrice", out var bp) ? bp : 0;
            int? metaGroupId = TryGetInt(root, "metaGroupID", out var meta) ? meta : null;

            list.Add(new SdeTypeRecord(id, gid, zh, en, vol, pvol, pub, mgid, portionSize, basePrice, metaGroupId));
        }
        return list;
    }

    private static List<SdeSystemRecord> ParseSystems(ZipArchive zip, CancellationToken ct)
    {
        var list = new List<SdeSystemRecord>();
        var entry = FindEntry(zip, "mapSolarSystems.jsonl");
        if (entry is null) return list;

        using var sr = new StreamReader(entry.Open());
        while (sr.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!TryGetInt(root, "_key", out var id) && !TryGetInt(root, "solarSystemID", out id))
                continue;
            TryGetInt(root, "regionID", out var reg);
            var (zh, en) = ReadLocalized(root, "name");
            var sec = TryGetDouble(root, "securityStatus", out var s) ? s : 0;
            list.Add(new SdeSystemRecord(id, reg, zh, en, sec));
        }
        return list;
    }

    private static List<SdeStargateRecord> ParseGates(ZipArchive zip, CancellationToken ct)
    {
        var list = new List<SdeStargateRecord>();
        var entry = FindEntry(zip, "mapStargates.jsonl");
        if (entry is null) return list;

        using var sr = new StreamReader(entry.Open());
        while (sr.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!TryGetInt(root, "solarSystemID", out var from)) continue;
            if (root.TryGetProperty("destination", out var dest) &&
                dest.ValueKind == JsonValueKind.Object &&
                TryGetInt(dest, "solarSystemID", out var to))
            {
                list.Add(new SdeStargateRecord(from, to));
            }
        }
        return list;
    }

    private static (List<SdeBlueprintActivityRow>, List<SdeActivityMaterialRow>, List<SdeActivityProductRow>, List<SdeActivitySkillRow>) ParseBlueprints(ZipArchive zip, CancellationToken ct)
    {
        var acts = new List<SdeBlueprintActivityRow>();
        var mats = new List<SdeActivityMaterialRow>();
        var prods = new List<SdeActivityProductRow>();
        var skills = new List<SdeActivitySkillRow>();
        var entry = FindEntry(zip, "blueprints.jsonl");
        if (entry is null) return (acts, mats, prods, skills);

        using var sr = new StreamReader(entry.Open());
        while (sr.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!TryGetInt(root, "blueprintTypeID", out var bpId) && !TryGetInt(root, "_key", out bpId))
                continue;
            var maxLimit = TryGetInt(root, "maxProductionLimit", out var ml) ? ml : 1;

            if (!root.TryGetProperty("activities", out var actObj) || actObj.ValueKind != JsonValueKind.Object)
                continue;

            foreach (var prop in actObj.EnumerateObject())
            {
                var actName = prop.Name;
                var payload = prop.Value;
                if (payload.ValueKind != JsonValueKind.Object) continue;
                var time = TryGetInt(payload, "time", out var t) ? t : 0;
                acts.Add(new SdeBlueprintActivityRow(bpId, actName, time, maxLimit));

                if (payload.TryGetProperty("materials", out var mArr) && mArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in mArr.EnumerateArray())
                    {
                        if (TryGetInt(m, "typeID", out var tid) && TryGetInt(m, "quantity", out var qty))
                            mats.Add(new SdeActivityMaterialRow(bpId, actName, tid, qty));
                    }
                }
                if (payload.TryGetProperty("products", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in pArr.EnumerateArray())
                    {
                        if (TryGetInt(p, "typeID", out var tid))
                        {
                            var qty = TryGetInt(p, "quantity", out var q) ? q : 1;
                            double? prob = TryGetDouble(p, "probability", out var pr) ? pr : null;
                            prods.Add(new SdeActivityProductRow(bpId, actName, tid, qty, prob));
                        }
                    }
                }
                if (payload.TryGetProperty("skills", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in sArr.EnumerateArray())
                    {
                        if (TryGetInt(s, "typeID", out var tid))
                        {
                            var lv = TryGetInt(s, "level", out var l) ? l : 1;
                            skills.Add(new SdeActivitySkillRow(bpId, actName, tid, lv));
                        }
                    }
                }
            }
        }
        return (acts, mats, prods, skills);
    }

    private static List<SdeTypeMaterialRow> ParseTypeMaterials(ZipArchive zip, CancellationToken ct)
    {
        var list = new List<SdeTypeMaterialRow>();
        var entry = FindEntry(zip, "typeMaterials.jsonl");
        if (entry is null) return list;

        using var sr = new StreamReader(entry.Open());
        while (sr.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!TryGetInt(root, "_key", out var tid)) continue;
            if (root.TryGetProperty("materials", out var mArr) && mArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in mArr.EnumerateArray())
                {
                    if (TryGetInt(m, "materialTypeID", out var mid) && TryGetInt(m, "quantity", out var qty))
                        list.Add(new SdeTypeMaterialRow(tid, mid, qty));
                }
            }
        }
        return list;
    }

    private static List<SdePlanetSchematicRow> ParsePlanetSchematics(ZipArchive zip, CancellationToken ct)
    {
        var list = new List<SdePlanetSchematicRow>();
        var entry = FindEntry(zip, "planetSchematics.jsonl");
        if (entry is null) return list;

        using var sr = new StreamReader(entry.Open());
        while (sr.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!TryGetInt(root, "_key", out var id)) continue;
            var (zh, en) = ReadLocalized(root, "name");
            var cycleTime = TryGetInt(root, "cycleTime", out var ctSec) ? ctSec : 0;

            int outTypeId = 0, outQty = 1;
            var inputs = new List<object>();
            if (root.TryGetProperty("types", out var typesArr) && typesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in typesArr.EnumerateArray())
                {
                    if (!TryGetInt(t, "_key", out var tid)) continue;
                    var qty = TryGetInt(t, "quantity", out var q) ? q : 1;
                    var isInput = t.TryGetProperty("isInput", out var inp) && inp.ValueKind == JsonValueKind.True;
                    if (isInput)
                        inputs.Add(new { type_id = tid, quantity = qty });
                    else if (outTypeId == 0)
                    {
                        outTypeId = tid;
                        outQty = qty;
                    }
                }
            }
            if (outTypeId == 0) continue;

            var pinsJson = root.TryGetProperty("pins", out var pins) ? pins.GetRawText() : "[]";
            var inputsJson = JsonSerializer.Serialize(inputs);
            list.Add(new SdePlanetSchematicRow(id, zh, en, cycleTime, outTypeId, outQty, inputsJson, pinsJson));
        }
        return list;
    }

    private static List<SdeNpcFactionRow> ParseFactions(ZipArchive zip, CancellationToken ct)
    {
        var list = new List<SdeNpcFactionRow>();
        var entry = FindEntry(zip, "factions.jsonl");
        if (entry is null) return list;

        using var sr = new StreamReader(entry.Open());
        while (sr.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!TryGetInt(root, "_key", out var id)) continue;
            var (zh, en) = ReadLocalized(root, "name");
            int? corpId = TryGetInt(root, "corporationID", out var cid) ? cid : null;
            int? milId = TryGetInt(root, "militiaCorporationID", out var mid) ? mid : null;
            list.Add(new SdeNpcFactionRow(id, zh, en, corpId, milId));
        }
        return list;
    }

    private static Dictionary<int,string> StationNames(ZipArchive zip, List<SdeSystemRecord> systems,
        List<SdeNpcCorpRow> corporations, CancellationToken ct)
    {
        var stations = new Dictionary<int,string>();
        if (FindEntry(zip,"npcStations.jsonl") is not { } entry ||
            FindEntry(zip,"stationOperations.jsonl") is not { } operations) return stations;
        var stars = systems.ToDictionary(s=>s.SystemId,s=>s.NameZh);
        var owners = corporations.ToDictionary(c=>c.CorporationId,c=>c.NameZh);
        var jobs = new Dictionary<int,string>();
        using (var reader = new StreamReader(operations.Open()))
            while (reader.ReadLine() is string line)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var row = doc.RootElement;
                if (TryGetInt(row,"_key",out var id)) jobs[id] = ReadLocalized(row,"operationName").Zh;
            }
        using var input = new StreamReader(entry.Open());
        while (input.ReadLine() is string line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            if (!TryGetInt(row,"_key",out var id) || !TryGetInt(row,"solarSystemID",out var system) ||
                !stars.TryGetValue(system,out var star) || !TryGetInt(row,"ownerID",out var owner) ||
                !owners.TryGetValue(owner,out var corp) ||
                string.IsNullOrWhiteSpace(star) || string.IsNullOrWhiteSpace(corp)) continue;
            // A station orbiting the star directly has no celestialIndex.
            var orbitName=TryGetInt(row,"celestialIndex",out var planet) && planet>0 ? $"{star} {planet} 号行星" : star;
            var moon = TryGetInt(row,"orbitIndex",out var orbit) && orbit>0 ? $" - 卫星 {orbit}" : "";
            var operation = "";
            if (row.TryGetProperty("useOperationName",out var use) && use.ValueKind==JsonValueKind.True &&
                (!TryGetInt(row,"operationID",out var job) || !jobs.TryGetValue(job,out operation))) continue;
            stations.Add(id,$"{orbitName}{moon} - {corp}{operation}");
        }
        return stations;
    }

    static void WriteNpcNames(ZipArchive zip,Microsoft.Data.Sqlite.SqliteTransaction tx,
        List<SdeNpcFactionRow> factions,List<SdeNpcCorpRow> corps,CancellationToken ct)
    {
        using var cmd=tx.Connection!.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="INSERT OR REPLACE INTO sde_npc_names(id,name) VALUES($id,$name)";
        var id=cmd.Parameters.Add("$id",Microsoft.Data.Sqlite.SqliteType.Integer);
        var name=cmd.Parameters.Add("$name",Microsoft.Data.Sqlite.SqliteType.Text);
        void Add(int key,string zh,string en)
        {
            var label=string.IsNullOrWhiteSpace(zh)?en:zh;
            if(key<=0 || string.IsNullOrWhiteSpace(label))return;
            id.Value=key;name.Value=label;
            cmd.ExecuteNonQuery();
        }
        foreach(var f in factions)Add(f.FactionId,f.NameZh,f.NameEn);
        foreach(var c in corps)Add(c.CorporationId,c.NameZh,c.NameEn);
        if(FindEntry(zip,"npcCharacters.jsonl") is not {} entry)return;
        using var sr=new StreamReader(entry.Open());
        while(sr.ReadLine() is {} line)
        {
            ct.ThrowIfCancellationRequested();
            if(string.IsNullOrWhiteSpace(line))continue;
            using var doc=JsonDocument.Parse(line);
            if(!TryGetInt(doc.RootElement,"_key",out var key))continue;
            var (zh,en)=ReadLocalized(doc.RootElement,"name");
            Add(key,zh,en);
        }
    }

    private static void WriteIndustryAttributes(ZipArchive zip, Microsoft.Data.Sqlite.SqliteTransaction tx, CancellationToken ct)
    {
        using var cmd=tx.Connection!.CreateCommand();
        cmd.Transaction=tx;
        foreach(var dogma in new[]{true,false})
        {
            if(FindEntry(zip,dogma?"typeDogma.jsonl":"typeMaterials.jsonl") is not {} entry) continue;
            using var reader=new StreamReader(entry.Open());
            cmd.CommandText=dogma
                ? "INSERT OR REPLACE INTO sde_industry_attributes VALUES ($id,$a,$b,$c,$d,$e)"
                : "INSERT OR REPLACE INTO sde_random_materials VALUES ($id,$a,$b,$c)";
            cmd.Parameters.Clear();
            var id=cmd.Parameters.AddWithValue("$id",0);
            int[] keys=[422,2109,2110,2339,790];
            var values="abcde".Take(dogma?5:3).Select(k=>cmd.Parameters.AddWithValue("$"+k,DBNull.Value)).ToArray();
            while(reader.ReadLine() is {} line)
            {
                ct.ThrowIfCancellationRequested();
                if(string.IsNullOrWhiteSpace(line))continue;
                using var doc=JsonDocument.Parse(line);
                var root=doc.RootElement;
                if(!root.TryGetProperty(dogma?"dogmaAttributes":"randomizedMaterials",out var attributes) ||
                    attributes.ValueKind!=JsonValueKind.Array)continue;
                id.Value=root.GetProperty("_key").GetInt32();
                if(!dogma)
                {
                    foreach(var item in attributes.EnumerateArray())
                    {
                        values[0].Value=item.GetProperty("materialTypeID").GetInt32();
                        values[1].Value=item.GetProperty("quantityMin").GetInt32();
                        values[2].Value=item.GetProperty("quantityMax").GetInt32();
                        cmd.ExecuteNonQuery();
                    }
                    continue;
                }
                foreach(var value in values)value.Value=DBNull.Value;
                bool found=false;
                foreach(var attr in attributes.EnumerateArray())
                {
                    int i=Array.IndexOf(keys,attr.GetProperty("attributeID").GetInt32());
                    if(i<0)continue;
                    values[i].Value=attr.GetProperty("value").GetDouble();
                    found=true;
                }
                if(found)cmd.ExecuteNonQuery();
            }
        }
    }

    private static void WriteCompression(ZipArchive zip,Microsoft.Data.Sqlite.SqliteTransaction tx,CancellationToken ct)
    {
        if(FindEntry(zip,"compressibleTypes.jsonl") is not {} entry)return;
        using var reader=new StreamReader(entry.Open());
        using var cmd=tx.Connection!.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="INSERT INTO sde_compression VALUES ($id,$target)";
        var id=cmd.Parameters.AddWithValue("$id",0);
        var target=cmd.Parameters.AddWithValue("$target",0);
        while(reader.ReadLine() is {} line)
        {
            ct.ThrowIfCancellationRequested();
            if(string.IsNullOrWhiteSpace(line))continue;
            using var doc=JsonDocument.Parse(line);
            id.Value=doc.RootElement.GetProperty("_key").GetInt32();
            target.Value=doc.RootElement.GetProperty("compressedTypeID").GetInt32();
            cmd.ExecuteNonQuery();
        }
    }

    private static void WriteStations(Microsoft.Data.Sqlite.SqliteTransaction tx, Dictionary<int,string> names, CancellationToken ct)
    {
        using var cmd=tx.Connection!.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="INSERT OR REPLACE INTO sde_meta(key,value) VALUES('station_names_version','2')";
        cmd.ExecuteNonQuery();
        cmd.CommandText="INSERT OR REPLACE INTO sde_station_names(station_id,name) VALUES($id,$name)";
        var id=cmd.Parameters.Add("$id",Microsoft.Data.Sqlite.SqliteType.Integer);
        var name=cmd.Parameters.Add("$name",Microsoft.Data.Sqlite.SqliteType.Text);
        foreach (var station in names)
        {
            ct.ThrowIfCancellationRequested();
            id.Value=station.Key;
            name.Value=station.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static List<SdeNpcCorpRow> ParseNpcCorporations(ZipArchive zip, CancellationToken ct)
    {
        var list = new List<SdeNpcCorpRow>();
        var entry = FindEntry(zip, "npcCorporations.jsonl");
        if (entry is null) return list;

        using var sr = new StreamReader(entry.Open());
        while (sr.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!TryGetInt(root, "_key", out var id)) continue;
            var (zh, en) = ReadLocalized(root, "name");
            int? facId = TryGetInt(root, "factionID", out var fid) ? fid : null;
            var ticker = root.TryGetProperty("tickerName", out var tk) && tk.ValueKind == JsonValueKind.String ? tk.GetString() ?? "" : "";
            var lpJson = "[]";
            var hasLp = false;
            if (root.TryGetProperty("lpOfferTables", out var lp) && lp.ValueKind == JsonValueKind.Array && lp.GetArrayLength() > 0)
            {
                lpJson = lp.GetRawText();
                hasLp = true;
            }
            var deleted = root.TryGetProperty("deleted", out var del) && del.ValueKind == JsonValueKind.True;
            list.Add(new SdeNpcCorpRow(id, zh, en, facId, ticker, lpJson, hasLp, deleted));
        }
        return list;
    }

    private static (string Zh, string En) ReadLocalized(JsonElement root, string prop)
    {
        if (!root.TryGetProperty(prop, out var el)) return ("", "");
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString() ?? "";
            return (s, s);
        }
        if (el.ValueKind != JsonValueKind.Object) return ("", "");
        var zh = el.TryGetProperty("zh", out var z) && z.ValueKind == JsonValueKind.String ? z.GetString() ?? "" : "";
        var en = el.TryGetProperty("en", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(zh)) zh = en;
        return (zh, en);
    }

    private static bool TryGetInt(JsonElement root, string prop, out int value)
    {
        value = 0;
        if (!root.TryGetProperty(prop, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value)) return true;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out value)) return true;
        return false;
    }

    private static bool TryGetDouble(JsonElement root, string prop, out double value)
    {
        value = 0;
        if (!root.TryGetProperty(prop, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value)) return true;
        return false;
    }
}
