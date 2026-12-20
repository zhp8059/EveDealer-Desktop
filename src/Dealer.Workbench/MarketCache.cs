using System.IO;
using Microsoft.Data.Sqlite;

namespace Dealer;

internal enum MarketCacheKind { Missing, Blank, Partial, Complete }

internal enum MarketCacheFreshness { NotApplicable, Fresh, MissingSnapshot, InvalidTimestamp, Future, Expired, CountMismatch, OneSided }

internal sealed record MarketCacheInspection(MarketCacheKind Kind, IReadOnlyList<string> Tables,
    IReadOnlyList<string> MissingTables, MarketCacheFreshness Freshness, long Stamp)
{
    internal bool Fresh => Freshness == MarketCacheFreshness.Fresh;
}

// Only the workbench's own public market database may be initialized or refreshed here.
internal static class MarketCache
{
    internal const long LifetimeSeconds = 900;
    static readonly string[] RequiredTables = ["hub_sync", "hub_orders", "market_history"];
    static readonly Dictionary<string, Column[]> Schema = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hub_orders"] = [new("region", "INTEGER", 1), new("type_id", "INTEGER", 0), new("buy", "INTEGER", 0),
            new("price", "REAL", 0), new("qty", "INTEGER", 0), new("minimum", "INTEGER", 0), new("order_id", "INTEGER", 2)],
        ["hub_sync"] = [new("region", "INTEGER", 1), new("stamp", "INTEGER", 0), new("pages", "INTEGER", 0), new("orders", "INTEGER", 0)],
        ["market_history"] = [new("region_id", "INTEGER", 0), new("type_id", "INTEGER", 0), new("date", "TEXT", 0),
            new("volume", "INTEGER", 0), new("average", "REAL", 0)],
        ["history_sync"] = [new("region", "INTEGER", 1), new("type_id", "INTEGER", 2), new("fetched", "INTEGER", 0), new("expires", "INTEGER", 0)]
    };
    sealed record Column(string Name, string Affinity, int Key);

    internal static MarketCacheInspection Inspect(string file, int region, long now)
    {
        if (Directory.Exists(file))
            throw new InvalidDataException($"公开行情缓存路径是目录，无法作为 SQLite 数据库读取：{file}。原目录未被修改，请检查工作台数据目录。");
        if (!File.Exists(file))
            return new(MarketCacheKind.Missing, [], [.. RequiredTables], MarketCacheFreshness.NotApplicable, 0);
        try
        {
            if (new FileInfo(file).Length == 0)
                return new(MarketCacheKind.Blank, [], [.. RequiredTables], MarketCacheFreshness.NotApplicable, 0);
            using var db = Data.Open(file);
            var (kind, tables, missing) = InspectSchema(db, file);
            if (kind != MarketCacheKind.Complete)
                return new(kind, tables, missing, MarketCacheFreshness.NotApplicable, 0);
            var freshness = ReadFreshness(db, region, now, out long stamp);
            return new(kind, tables, missing, freshness, stamp);
        }
        catch (SqliteException ex) { throw Translate(file, ex, "读取"); }
        catch (UnauthorizedAccessException ex) { throw new IOException($"无权读取公开行情缓存：{file}。原文件未修改，请检查文件权限后重试。", ex); }
        catch (IOException ex)
        {
            throw new IOException($"无法读取公开行情缓存：{file}。文件可能被其他程序占用或存储不可用，原文件未修改。", ex);
        }
    }

    static MarketCacheFreshness ReadFreshness(SqliteConnection db, int region, long now, out long stamp)
    {
        stamp = 0;
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$r", region);
        cmd.CommandText = """
            SELECT s.stamp,s.orders,
              (SELECT count(*) FROM hub_orders WHERE region=$r),
              EXISTS(SELECT 1 FROM hub_orders WHERE region=$r AND buy=1 AND qty>0),
              EXISTS(SELECT 1 FROM hub_orders WHERE region=$r AND buy=0 AND qty>0)
            FROM hub_sync s WHERE s.region=$r
            """;
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return MarketCacheFreshness.MissingSnapshot;
        if (reader.IsDBNull(0) || reader.GetValue(0) is not long t || t <= 0) return MarketCacheFreshness.InvalidTimestamp;
        stamp = t;
        if (t > now) return MarketCacheFreshness.Future;
        if (now - t >= LifetimeSeconds) return MarketCacheFreshness.Expired;
        if (reader.IsDBNull(1) || reader.GetValue(1) is not long recorded || recorded <= 0) return MarketCacheFreshness.CountMismatch;
        long count = reader.GetInt64(2);
        if (recorded != count || count <= 0) return MarketCacheFreshness.CountMismatch;
        if (reader.GetInt64(3) == 0 || reader.GetInt64(4) == 0) return MarketCacheFreshness.OneSided;
        return MarketCacheFreshness.Fresh;
    }

    static (MarketCacheKind Kind, List<string> Tables, List<string> Missing) InspectSchema(SqliteConnection db, string file, SqliteTransaction? transaction = null)
    {
        using (var integrity = db.CreateCommand())
        {
            integrity.Transaction = transaction;
            integrity.CommandText = "PRAGMA quick_check(1)";
            if (integrity.ExecuteScalar() as string != "ok")
                throw new InvalidDataException($"公开行情缓存未通过完整性检查：{file}。文件可能已损坏，程序未修改原件；请保留并备份原件，将损坏文件移走后重新同步。");
        }
        List<(string Type, string Name, string Table)> objects = [];
        using (var list = db.CreateCommand())
        {
            list.Transaction = transaction;
            list.CommandText = "SELECT type,name,tbl_name FROM sqlite_master WHERE substr(name,1,7)<>'sqlite_' ORDER BY type,name";
            using var reader = list.ExecuteReader();
            while (reader.Read()) objects.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        var unknown = objects.Where(o => o.Type switch
        {
            "table" => !Schema.ContainsKey(o.Name),
            "index" => !Schema.ContainsKey(o.Table),
            _ => true
        }).Select(o => $"{o.Type} {o.Name}").ToList();
        if (unknown.Count > 0)
            throw new InvalidDataException($"所选文件不是兼容的工作台公开行情缓存，包含未识别的{collapse(unknown)}。已拒绝读取或写入并保留原件；该文件可能是主库、个人库、旧业务库或其他程序的数据。请换回原缓存，或备份并移走该文件后重新同步。");
        var tables = objects.Where(o => o.Type == "table").Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (tables.Count == 0)
            return (MarketCacheKind.Blank, tables, [.. RequiredTables]);
        foreach (var table in tables)
        {
            var expected = Schema[table];
            List<(string Name, string Declared, int Key)> actual = [];
            using var info = db.CreateCommand();
            info.Transaction = transaction;
            info.CommandText = $"PRAGMA table_info(\"{table}\")";
            using var reader = info.ExecuteReader();
            while (reader.Read()) actual.Add((reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2), reader.GetInt32(5)));
            if (actual.Count != expected.Length)
                throw Incompatible(file, table, $"{actual.Count} 列，应为 {expected.Length} 列");
            for (int i = 0; i < expected.Length; i++)
            {
                if (!string.Equals(actual[i].Name, expected[i].Name, StringComparison.OrdinalIgnoreCase))
                    throw Incompatible(file, table, $"第 {i + 1} 列是 {actual[i].Name}，应为 {expected[i].Name}");
                if (Affinity(actual[i].Declared) != expected[i].Affinity)
                    throw Incompatible(file, table, $"列 {expected[i].Name} 的类型是 {actual[i].Declared}，应为 {expected[i].Affinity}");
                if (actual[i].Key != expected[i].Key)
                    throw Incompatible(file, table, $"列 {expected[i].Name} 的主键定义不兼容");
            }
        }
        var missing = RequiredTables.Where(t => !tables.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
        return (missing.Count == 0 ? MarketCacheKind.Complete : MarketCacheKind.Partial, tables, missing);
    }

    static string collapse(List<string> unknown)
    {
        string names = string.Join("、", unknown.Take(6));
        return unknown.Count > 6 ? $" {names} 等 {unknown.Count} 个对象" : $" {names} ";
    }

    static string Affinity(string declared)
    {
        var type = declared.ToUpperInvariant();
        if (type.Contains("INT")) return "INTEGER";
        if (type.Contains("CHAR") || type.Contains("CLOB") || type.Contains("TEXT")) return "TEXT";
        if (type.Length == 0 || type.Contains("BLOB")) return "BLOB";
        if (type.Contains("REAL") || type.Contains("FLOA") || type.Contains("DOUB")) return "REAL";
        return type;
    }

    static InvalidDataException Incompatible(string file, string table, string reason) =>
        new($"公开行情缓存结构不兼容：表 {table} 的{reason}。已拒绝读取或写入并保留原件（{file}）；请备份该缓存后恢复为兼容的工作台缓存，或移走原件再重新同步。不要用它替换主库、个人库或旧业务库。");

    internal static void EnsureWritable(string file)
    {
        if (Directory.Exists(file))
            throw new InvalidDataException($"公开行情缓存路径是目录，无法写入：{file}。原目录未被修改。");
        if (!File.Exists(file)) return;
        FileAttributes attributes;
        try { attributes = File.GetAttributes(file); }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException($"无权检查公开行情缓存：{file}。原文件未被修改；请检查文件权限后重试。", ex);
        }
        catch (IOException ex)
        {
            throw new IOException($"无法访问公开行情缓存：{file}。原文件未被修改；请检查文件是否被占用或存储是否可用。", ex);
        }
        if ((attributes & FileAttributes.ReadOnly) != 0)
            throw new IOException($"公开行情缓存为只读文件，无法刷新：{file}。原文件未被修改；请关闭占用程序后重试，或备份原件并取消只读属性，或移走原件后改用可写缓存。");
        try
        {
            using var probe = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException($"无权写入公开行情缓存：{file}。原文件未被修改；请检查当前用户对文件及目录的写入权限，或备份后改用可写缓存。", ex);
        }
        catch (IOException ex)
        {
            throw new IOException($"公开行情缓存当前不可写或正被其他程序独占：{file}。原文件未被修改；请关闭占用程序、检查只读属性及磁盘状态后重试。", ex);
        }
    }

    internal static void PrepareForWrite(string file)
    {
        if (Directory.Exists(file))
            throw new InvalidDataException($"公开行情缓存路径是目录，无法写入：{file}。原目录未被修改。");
        if (!File.Exists(file)) return;
        try
        {
            using var db = Data.Open(file);
            InspectSchema(db, file);
        }
        catch (SqliteException ex) { throw Translate(file, ex, "检查待写入的"); }
        catch (UnauthorizedAccessException ex) { throw new IOException($"无权读取公开行情缓存：{file}。原文件未修改，无法安全刷新。", ex); }
        catch (IOException ex)
        {
            throw new IOException($"无法读取公开行情缓存：{file}。文件可能被占用或存储不可用，原文件未修改。", ex);
        }
        EnsureWritable(file);
    }

    internal static void VerifyOpen(SqliteConnection db, SqliteTransaction transaction, string file)
    {
        try { InspectSchema(db, file, transaction); }
        catch (SqliteException ex) { throw Translate(file, ex, "写入前核对"); }
    }

    internal static bool IsMissingMarketTable(SqliteException ex, params string[] tables) =>
        ex.SqliteErrorCode == 1 && tables.Any(table => ex.Message.Contains($"no such table: {table}", StringComparison.OrdinalIgnoreCase));

    internal static InvalidDataException Translate(string file, SqliteException ex, string action)
    {
        (string reason, string guide) = ex.SqliteErrorCode switch
        {
            5 or 6 => ("正被其他程序或数据库事务占用（锁定）", "请关闭占用该缓存的程序或等待事务结束后重试；原文件未被删除或改写。"),
            8 => ("为只读，无法写入", "请备份后检查只读属性或权限，再重试或恢复旧缓存；原文件未被修改。"),
            10 => ("发生 I/O 错误，文件可能已损坏或存储不可用", "请保留并备份原件，检查磁盘状态；若文件损坏，将其移走后重新同步。"),
            11 or 26 => ("已损坏或不是有效的 SQLite 数据库", "请保留并备份原件，将损坏文件移走后重新同步；程序不会自动删库，也不会改写其他数据库。"),
            13 => ("所在磁盘空间不足", "请释放空间或备份后换用有足够空间的可写目录；原缓存未被替换。"),
            14 => ("无法打开，可能无权限、路径不可用，或正被其他程序独占/锁定", "请关闭占用该文件的程序，并检查文件权限、目录和磁盘；若误选了其他程序的数据，请保留原件并换回正确的工作台缓存。"),
            _ => ("发生 SQLite 错误", "请保留并备份原件，检查文件权限和磁盘后重试；若并非工作台公开行情缓存，请勿写入。")
        };
        return new InvalidDataException($"{action}公开行情缓存失败：{reason}（SQLite {ex.SqliteErrorCode}: {ex.Message}）：{file}。{guide}", ex);
    }
}
