using EveDealer.Core.Models;
using Microsoft.Data.Sqlite;

namespace EveDealer.Core.Storage;

public sealed class DealerDb : IDisposable
{
    private readonly string _connectionString;
    public string DbPath { get; }

    public DealerDb(string dbPath)
    {
        DbPath = Path.GetFullPath(dbPath);
        var dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            DefaultTimeout = 10
        }.ToString();

        InitializeSchema();
    }

    internal SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=10000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA busy_timeout=10000;

            CREATE TABLE IF NOT EXISTS regional_books (
                region_id INTEGER NOT NULL, type_id INTEGER NOT NULL, payload TEXT NOT NULL,
                PRIMARY KEY(region_id,type_id));

            CREATE TABLE IF NOT EXISTS sde_meta (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS sde_categories (
                category_id INTEGER PRIMARY KEY,
                name_zh     TEXT    NOT NULL,
                name_en     TEXT    NOT NULL
            );

            CREATE TABLE IF NOT EXISTS sde_groups (
                group_id    INTEGER PRIMARY KEY,
                category_id INTEGER NOT NULL,
                name_zh     TEXT    NOT NULL,
                name_en     TEXT    NOT NULL
            );

            CREATE TABLE IF NOT EXISTS sde_types (
                type_id         INTEGER PRIMARY KEY,
                group_id        INTEGER NOT NULL,
                name_zh         TEXT    NOT NULL,
                name_en         TEXT    NOT NULL,
                volume          REAL    NOT NULL,
                packaged_volume REAL    NOT NULL,
                published       INTEGER NOT NULL,
                market_group_id INTEGER,
                portion_size    INTEGER NOT NULL DEFAULT 1,
                base_price      REAL    NOT NULL DEFAULT 0,
                meta_group_id   INTEGER
            );
            CREATE INDEX IF NOT EXISTS idx_catalog_groups ON sde_types(group_id)
                WHERE published=1 AND market_group_id>0;
            CREATE INDEX IF NOT EXISTS idx_catalog_market ON sde_types(market_group_id,group_id)
                WHERE published=1 AND market_group_id>0;
            CREATE INDEX IF NOT EXISTS idx_sde_types_name_zh ON sde_types (name_zh);
            CREATE INDEX IF NOT EXISTS idx_sde_types_name_en ON sde_types (name_en);

            CREATE TABLE IF NOT EXISTS sde_solar_systems (
                system_id INTEGER PRIMARY KEY,
                region_id INTEGER NOT NULL,
                name_zh   TEXT    NOT NULL,
                name_en   TEXT    NOT NULL,
                security  REAL    NOT NULL
            );

            CREATE TABLE IF NOT EXISTS sde_industry_attributes(type_id INTEGER PRIMARY KEY,tech_level INTEGER,fuel_hour REAL,fuel_online REAL,fuel_bonus REAL,specialist INTEGER);
            CREATE TABLE IF NOT EXISTS sde_random_materials(type_id INTEGER,material_type_id INTEGER,minimum INTEGER NOT NULL,maximum INTEGER NOT NULL,PRIMARY KEY(type_id,material_type_id));
            CREATE TABLE IF NOT EXISTS sde_compression(type_id INTEGER PRIMARY KEY, compressed_id INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS sde_landmarks (
                system_id INTEGER NOT NULL, object_id INTEGER NOT NULL, kind TEXT NOT NULL,
                planet INTEGER NOT NULL, moon INTEGER NOT NULL,
                x REAL NOT NULL, y REAL NOT NULL, z REAL NOT NULL,
                PRIMARY KEY(system_id,object_id)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS sde_npc_names (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS sde_station_names (
                station_id INTEGER PRIMARY KEY,
                name TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS sde_stargates (
                from_system_id INTEGER NOT NULL,
                to_system_id   INTEGER NOT NULL,
                PRIMARY KEY (from_system_id, to_system_id)
            );

            CREATE TABLE IF NOT EXISTS market_prices (
                type_id        INTEGER PRIMARY KEY,
                adjusted_price REAL,
                average_price  REAL,
                updated_at     INTEGER NOT NULL
            );

            CREATE VIEW IF NOT EXISTS current_market_prices AS
                SELECT * FROM market_prices
                WHERE updated_at>0 AND updated_at BETWEEN unixepoch()-{Services.MarketFreshness.DailySeconds} AND unixepoch();

            CREATE VIEW IF NOT EXISTS active_item_types AS SELECT * FROM sde_types WHERE type_id<>29668;
            CREATE VIEW IF NOT EXISTS catalog_item_types AS
                SELECT * FROM active_item_types WHERE published=1 AND group_id NOT IN
                    (SELECT group_id FROM sde_groups WHERE category_id IN (1,11,26,54));
            CREATE TABLE IF NOT EXISTS manual_vault (
                label TEXT PRIMARY KEY COLLATE NOCASE, qty INTEGER NOT NULL CHECK(qty>=0), stamp INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS plex_bid (
                type_id INTEGER PRIMARY KEY CHECK(type_id=44992), price REAL, updated_at INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS plex_quote (
                type_id INTEGER PRIMARY KEY CHECK(type_id=44992), price REAL NOT NULL, updated_at INTEGER NOT NULL
            );
            CREATE VIEW IF NOT EXISTS asset_prices AS
                SELECT type_id,average_price,adjusted_price FROM market_prices WHERE type_id NOT IN (44992,29668)
                UNION ALL SELECT type_id,price,NULL FROM plex_quote;

            CREATE TABLE IF NOT EXISTS hub_orders (
                region_id  INTEGER NOT NULL,
                order_id   INTEGER NOT NULL,
                type_id    INTEGER NOT NULL,
                is_buy     INTEGER NOT NULL,
                price      REAL    NOT NULL,
                qty        INTEGER NOT NULL,
                min_volume INTEGER NOT NULL,
                PRIMARY KEY (region_id, order_id)
            );
            CREATE INDEX IF NOT EXISTS idx_hub_orders_lookup
                ON hub_orders (region_id, type_id, is_buy, price);

            CREATE TABLE IF NOT EXISTS hub_sync (
                region_id   INTEGER PRIMARY KEY,
                stamp       INTEGER NOT NULL,
                pages       INTEGER NOT NULL,
                order_count INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS hub_item_sync (
                region_id INTEGER NOT NULL, type_id INTEGER NOT NULL, stamp INTEGER NOT NULL,
                PRIMARY KEY(region_id,type_id)
            );

            CREATE TABLE IF NOT EXISTS market_history (
                region_id   INTEGER NOT NULL,
                type_id     INTEGER NOT NULL,
                date        TEXT    NOT NULL,
                average     REAL    NOT NULL,
                highest     REAL    NOT NULL,
                lowest      REAL    NOT NULL,
                order_count INTEGER NOT NULL,
                volume      INTEGER NOT NULL,
                PRIMARY KEY (region_id, type_id, date)
            );

            CREATE TABLE IF NOT EXISTS market_history_sync (
                region_id INTEGER NOT NULL,
                type_id   INTEGER NOT NULL,
                fetched   INTEGER NOT NULL,
                expires   INTEGER NOT NULL,
                PRIMARY KEY (region_id, type_id)
            );

            CREATE TABLE IF NOT EXISTS auth_tokens (
                character_id            INTEGER PRIMARY KEY,
                character_name          TEXT    NOT NULL,
                scopes                  TEXT    NOT NULL,
                protected_refresh_token TEXT    NOT NULL,
                access_token            TEXT    NOT NULL,
                expires_at              INTEGER NOT NULL,
                needs_relogin           INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS macro_kv (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();

        cmd.CommandText = "SELECT 1 FROM pragma_table_info('sde_landmarks') WHERE name='destination_system_id'";
        if (cmd.ExecuteScalar() is null)
        {
            cmd.CommandText = "ALTER TABLE sde_landmarks ADD COLUMN destination_system_id INTEGER";
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_landmark_gates ON sde_landmarks(kind) WHERE kind='stargate'";
        cmd.ExecuteNonQuery();

        // 幂等升级既有库：若 sde_types 缺少 portion_size / base_price / meta_group_id 列则补充
        var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = conn.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(sde_types);";
            using var r = info.ExecuteReader();
            while (r.Read())
                existingCols.Add(r.GetString(1));
        }
        if (!existingCols.Contains("portion_size"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE sde_types ADD COLUMN portion_size INTEGER NOT NULL DEFAULT 1;";
            alter.ExecuteNonQuery();
        }
        if (!existingCols.Contains("base_price"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE sde_types ADD COLUMN base_price REAL NOT NULL DEFAULT 0;";
            alter.ExecuteNonQuery();
        }
        if (!existingCols.Contains("meta_group_id"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE sde_types ADD COLUMN meta_group_id INTEGER;";
            alter.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 启动前检查并应用 backups/pending.txt 指定的数据库恢复（对应 maintenance.py「下次启动恢复」）。
    /// 返回是否成功替换了数据库文件。
    /// </summary>
    public static bool ApplyPendingRestoreIfAny(string dataDir, string dbPath)
    {
        var backupDir = Path.Combine(dataDir, "backups");
        var pendingPath = Path.Combine(backupDir, "pending.txt");
        if (!File.Exists(pendingPath))
            return false;

        var fileName = File.ReadAllText(pendingPath).Trim();
        if (fileName.StartsWith(Services.LegacyDataBackupService.BackupPrefix, StringComparison.OrdinalIgnoreCase) ||
            fileName != Path.GetFileName(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(pendingPath);
            return false;
        }

        var srcPath = Path.Combine(backupDir, fileName);
        if (!File.Exists(srcPath) || File.GetAttributes(srcPath).HasFlag(FileAttributes.ReparsePoint))
        {
            File.Delete(pendingPath);
            return false;
        }

        using var source = BackupConnection(srcPath, SqliteOpenMode.ReadOnly);
        try
        {
            source.Open();
            ValidateMainBackup(source);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidDataException)
        {
            File.Delete(pendingPath);
            return false;
        }

        var fullDbPath = Path.GetFullPath(dbPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullDbPath)!);
        SqliteConnection.ClearAllPools();
        bool existing = File.Exists(fullDbPath);
        using var destination = BackupConnection(fullDbPath, SqliteOpenMode.ReadWriteCreate);
        destination.Open();
        if (existing)
            SaveBackup(destination, backupDir, "before-restore");

        // SQLite copies the committed snapshot transactionally, including WAL content.
        source.BackupDatabase(destination);
        File.Delete(pendingPath);
        return true;
    }

    private static SqliteConnection BackupConnection(string path, SqliteOpenMode mode) =>
        new(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 5 }.ToString());

    private static void ValidateMainBackup(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check;";
        if (!string.Equals(cmd.ExecuteScalar()?.ToString(), "ok", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("主库备份完整性校验失败。");
        cmd.CommandText = """
            SELECT COUNT(*) FROM sqlite_master WHERE type='table'
                AND name IN ('sde_meta','sde_types','auth_tokens','hub_orders');
            """;
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 4)
            throw new InvalidDataException("该文件不是工具集主库备份。");
        cmd.CommandText = """
            SELECT key,value FROM sde_meta LIMIT 0;
            SELECT character_id,protected_refresh_token FROM auth_tokens LIMIT 0;
            SELECT type_id,name_zh,name_en FROM sde_types LIMIT 0;
            SELECT order_id,region_id FROM hub_orders LIMIT 0;
            """;
        cmd.ExecuteNonQuery();
    }
    public string QuickCheck()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check;";
        return cmd.ExecuteScalar()?.ToString() ?? "unknown";
    }

    public string GetSdeMeta(string key, string fallback = "")
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM sde_meta WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar()?.ToString() ?? fallback;
    }

    private int _sdeVersion;
    public int SdeVersion=>Volatile.Read(ref _sdeVersion);
    internal void SdeCommitted()=>Interlocked.Increment(ref _sdeVersion);

    public void ReplaceSdeData(
        string buildNumber,
        IReadOnlyList<SdeGroupRecord> groups,
        IReadOnlyList<SdeTypeRecord> types,
        IReadOnlyList<SdeSystemRecord> systems,
        IReadOnlyList<SdeStargateRecord> gates,
        IReadOnlyList<SdeCategoryRecord>? categories = null, string atlas = "")
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        WriteSdeData(tx,buildNumber,groups,types,systems,gates,categories,atlas);
        tx.Commit();
        SdeCommitted();
    }

    internal static void WriteSdeData(SqliteTransaction tx,
        string buildNumber,
        IReadOnlyList<SdeGroupRecord> groups,
        IReadOnlyList<SdeTypeRecord> types,
        IReadOnlyList<SdeSystemRecord> systems,
        IReadOnlyList<SdeStargateRecord> gates,
        IReadOnlyList<SdeCategoryRecord>? categories, string atlas, string marketGroups = "")
    {
        var conn=tx.Connection!;
        void Exec(string sql)
        {
            using var c = conn.CreateCommand();
            c.Transaction = tx;
            c.CommandText = sql;
            c.ExecuteNonQuery();
        }

        Exec("DELETE FROM sde_categories;");
        Exec("DELETE FROM sde_groups;");
        Exec("DELETE FROM sde_types;");
        Exec("DELETE FROM sde_station_names;");
        Exec("DELETE FROM sde_npc_names;");
        Exec("DELETE FROM sde_landmarks;");
        Exec("DELETE FROM sde_compression;DELETE FROM sde_industry_attributes;DELETE FROM sde_random_materials;");
        Exec("DELETE FROM sde_solar_systems;");
        Exec("DELETE FROM sde_stargates;");

        if (categories is { Count: > 0 })
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO sde_categories (category_id, name_zh, name_en) VALUES ($id, $zh, $en);";
            var pId = ins.Parameters.Add("$id", SqliteType.Integer);
            var pZh = ins.Parameters.Add("$zh", SqliteType.Text);
            var pEn = ins.Parameters.Add("$en", SqliteType.Text);
            foreach (var c in categories)
            {
                pId.Value = c.CategoryId;
                pZh.Value = c.NameZh;
                pEn.Value = c.NameEn;
                ins.ExecuteNonQuery();
            }
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO sde_groups (group_id, category_id, name_zh, name_en) VALUES ($id, $cat, $zh, $en);";
            var pId = ins.Parameters.Add("$id", SqliteType.Integer);
            var pCat = ins.Parameters.Add("$cat", SqliteType.Integer);
            var pZh = ins.Parameters.Add("$zh", SqliteType.Text);
            var pEn = ins.Parameters.Add("$en", SqliteType.Text);
            foreach (var g in groups)
            {
                pId.Value = g.GroupId;
                pCat.Value = g.CategoryId;
                pZh.Value = g.NameZh;
                pEn.Value = g.NameEn;
                ins.ExecuteNonQuery();
            }
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO sde_types (type_id, group_id, name_zh, name_en, volume, packaged_volume, published, market_group_id, portion_size, base_price, meta_group_id)
                VALUES ($id, $gid, $zh, $en, $vol, $pvol, $pub, $mgid, $ps, $bp, $meta);
                """;
            var pId = ins.Parameters.Add("$id", SqliteType.Integer);
            var pGid = ins.Parameters.Add("$gid", SqliteType.Integer);
            var pZh = ins.Parameters.Add("$zh", SqliteType.Text);
            var pEn = ins.Parameters.Add("$en", SqliteType.Text);
            var pVol = ins.Parameters.Add("$vol", SqliteType.Real);
            var pPvol = ins.Parameters.Add("$pvol", SqliteType.Real);
            var pPub = ins.Parameters.Add("$pub", SqliteType.Integer);
            var pMgid = ins.Parameters.Add("$mgid", SqliteType.Integer);
            var pPs = ins.Parameters.Add("$ps", SqliteType.Integer);
            var pBp = ins.Parameters.Add("$bp", SqliteType.Real);
            var pMeta = ins.Parameters.Add("$meta", SqliteType.Integer);
            foreach (var t in types)
            {
                pId.Value = t.TypeId;
                pGid.Value = t.GroupId;
                pZh.Value = t.NameZh;
                pEn.Value = t.NameEn;
                pVol.Value = t.Volume;
                pPvol.Value = t.PackagedVolume;
                pPub.Value = t.Published ? 1 : 0;
                pMgid.Value = t.MarketGroupId.HasValue ? t.MarketGroupId.Value : DBNull.Value;
                pPs.Value = Math.Max(1, t.PortionSize);
                pBp.Value = t.BasePrice;
                pMeta.Value = t.MetaGroupId.HasValue ? t.MetaGroupId.Value : DBNull.Value;
                ins.ExecuteNonQuery();
            }
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO sde_solar_systems (system_id, region_id, name_zh, name_en, security) VALUES ($id, $reg, $zh, $en, $sec);";
            var pId = ins.Parameters.Add("$id", SqliteType.Integer);
            var pReg = ins.Parameters.Add("$reg", SqliteType.Integer);
            var pZh = ins.Parameters.Add("$zh", SqliteType.Text);
            var pEn = ins.Parameters.Add("$en", SqliteType.Text);
            var pSec = ins.Parameters.Add("$sec", SqliteType.Real);
            foreach (var s in systems)
            {
                pId.Value = s.SystemId;
                pReg.Value = s.RegionId;
                pZh.Value = s.NameZh;
                pEn.Value = s.NameEn;
                pSec.Value = s.Security;
                ins.ExecuteNonQuery();
            }
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR IGNORE INTO sde_stargates (from_system_id, to_system_id) VALUES ($f, $t);";
            var pF = ins.Parameters.Add("$f", SqliteType.Integer);
            var pT = ins.Parameters.Add("$t", SqliteType.Integer);
            foreach (var g in gates)
            {
                pF.Value = g.FromSystemId;
                pT.Value = g.ToSystemId;
                ins.ExecuteNonQuery();
            }
        }

        using (var meta = conn.CreateCommand())
        {
            meta.Transaction = tx;
            meta.CommandText = """
                INSERT INTO sde_meta (key, value) VALUES ('build_number', $b), ('ccp_atlas', $atlas), ('market_groups', $market)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            meta.Parameters.AddWithValue("$b", buildNumber);
            meta.Parameters.AddWithValue("$atlas", atlas);
            meta.Parameters.AddWithValue("$market", marketGroups);
            meta.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<ItemCatalogRow> SearchItems(string query, int limit = 300)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var trimmed = (query ?? "").Trim();

        if (string.IsNullOrEmpty(trimmed))
        {
            cmd.CommandText = """
                SELECT t.type_id, t.name_zh, t.name_en, COALESCE(g.name_zh, g.name_en, ''),
                       CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE t.volume END,
                       p.average_price, p.adjusted_price, p.updated_at
                FROM catalog_item_types t
                LEFT JOIN sde_groups g ON g.group_id = t.group_id
                LEFT JOIN market_prices p ON p.type_id = t.type_id
                WHERE t.published = 1
                ORDER BY t.type_id
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$lim", limit);
        }
        else if (int.TryParse(trimmed, out var exactId))
        {
            cmd.CommandText = """
                SELECT t.type_id, t.name_zh, t.name_en, COALESCE(g.name_zh, g.name_en, ''),
                       CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE t.volume END,
                       p.average_price, p.adjusted_price, p.updated_at
                FROM catalog_item_types t
                LEFT JOIN sde_groups g ON g.group_id = t.group_id
                LEFT JOIN market_prices p ON p.type_id = t.type_id
                WHERE t.type_id = $id OR t.name_zh LIKE $like OR t.name_en LIKE $like
                ORDER BY CASE WHEN t.type_id = $id THEN 0 ELSE 1 END, t.type_id
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$id", exactId);
            cmd.Parameters.AddWithValue("$like", $"%{trimmed}%");
            cmd.Parameters.AddWithValue("$lim", limit);
        }
        else
        {
            cmd.CommandText = """
                SELECT t.type_id, t.name_zh, t.name_en, COALESCE(g.name_zh, g.name_en, ''),
                       CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE t.volume END,
                       p.average_price, p.adjusted_price, p.updated_at
                FROM catalog_item_types t
                LEFT JOIN sde_groups g ON g.group_id = t.group_id
                LEFT JOIN market_prices p ON p.type_id = t.type_id
                WHERE t.name_zh LIKE $like OR t.name_en LIKE $like OR g.name_zh LIKE $like OR g.name_en LIKE $like
                ORDER BY t.published DESC, t.type_id
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$like", $"%{trimmed}%");
            cmd.Parameters.AddWithValue("$lim", limit);
        }

        using var r = cmd.ExecuteReader();
        var list = new List<ItemCatalogRow>();
        while (r.Read())
        {
            list.Add(new ItemCatalogRow(
                r.GetInt32(0),
                r.GetString(1),
                r.GetString(2),
                r.GetString(3),
                r.GetDouble(4),
                r.IsDBNull(5) ? null : r.GetDouble(5),
                r.IsDBNull(6) ? null : r.GetDouble(6)){PriceStamp=r.IsDBNull(7)?0:r.GetInt64(7)});
        }
        return list;
    }

    public ItemCatalogRow? FindItemByExactNameOrId(string token)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        if (int.TryParse(token.Trim(), out var id))
        {
            cmd.CommandText = """
                SELECT t.type_id, t.name_zh, t.name_en, COALESCE(g.name_zh, g.name_en, ''),
                       CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE t.volume END,
                       p.average_price, p.adjusted_price, p.updated_at
                FROM active_item_types t
                LEFT JOIN sde_groups g ON g.group_id = t.group_id
                LEFT JOIN market_prices p ON p.type_id = t.type_id
                WHERE t.type_id = $id LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$id", id);
        }
        else
        {
            cmd.CommandText = """
                SELECT t.type_id, t.name_zh, t.name_en, COALESCE(g.name_zh, g.name_en, ''),
                       CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE t.volume END,
                       p.average_price, p.adjusted_price, p.updated_at
                FROM active_item_types t
                LEFT JOIN sde_groups g ON g.group_id = t.group_id
                LEFT JOIN market_prices p ON p.type_id = t.type_id
                WHERE LOWER(t.name_zh) = LOWER($n) OR LOWER(t.name_en) = LOWER($n)
                ORDER BY t.published DESC, t.type_id LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$n", token.Trim());
        }

        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new ItemCatalogRow(
            r.GetInt32(0),
            r.GetString(1),
            r.GetString(2),
            r.GetString(3),
            r.GetDouble(4),
            r.IsDBNull(5) ? null : r.GetDouble(5),
            r.IsDBNull(6) ? null : r.GetDouble(6)){PriceStamp=r.IsDBNull(7)?0:r.GetInt64(7)};
    }

    private int _marketVersion;
    public int MarketVersion => Volatile.Read(ref _marketVersion);

    public void ReplaceGlobalPrices(IReadOnlyList<GlobalPriceRow> rows)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM market_prices;";
            del.ExecuteNonQuery();
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO market_prices (type_id, adjusted_price, average_price, updated_at)
                VALUES ($id, $adj, $avg, $ts);
                """;
            var pId = ins.Parameters.Add("$id", SqliteType.Integer);
            var pAdj = ins.Parameters.Add("$adj", SqliteType.Real);
            var pAvg = ins.Parameters.Add("$avg", SqliteType.Real);
            var pTs = ins.Parameters.Add("$ts", SqliteType.Integer);
            pTs.Value = now;

            foreach (var r in rows)
            {
                pId.Value = r.TypeId;
                pAdj.Value = r.AdjustedPrice.HasValue ? r.AdjustedPrice.Value : DBNull.Value;
                pAvg.Value = r.AveragePrice.HasValue ? r.AveragePrice.Value : DBNull.Value;
                ins.ExecuteNonQuery();
            }
        }

        tx.Commit();
        Interlocked.Increment(ref _marketVersion);
    }

    public (double? Sell,double? Buy,long Time) PlexBook()
    {
        using var db=OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT q.price,b.price,q.updated_at FROM plex_quote q LEFT JOIN plex_bid b ON q.type_id=b.type_id AND b.updated_at=q.updated_at";
        using var r=cmd.ExecuteReader();
        return r.Read()?(r.GetDouble(0),r.IsDBNull(1)?null:r.GetDouble(1),r.GetInt64(2)):default;
    }

    public long PlexQuoteTime()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT updated_at FROM plex_quote";
        return cmd.ExecuteScalar() as long? ?? 0;
    }

    public long? GetGlobalPricesUpdatedAt()
    {
        using var conn=OpenConnection();using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT max(updated_at) FROM market_prices;";
        object? value=cmd.ExecuteScalar();return value is null or DBNull?null:Convert.ToInt64(value);
    }

    public bool HasAdjustedGlobalPrices()
    {
        using var conn=OpenConnection();using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM market_prices WHERE adjusted_price IS NOT NULL);";
        return Convert.ToInt64(cmd.ExecuteScalar())!=0;
    }

    public void ImportLegacyAveragePrices(IReadOnlyList<GlobalPriceRow> rows,long fetchedUnix)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if(fetchedUnix<=0 || rows.Count<1000 || rows.Select(r=>r.TypeId).Distinct().Count()!=rows.Count || rows.Any(r=>r.TypeId<=0 || r.AdjustedPrice.HasValue || r.AveragePrice is not >0 || !double.IsFinite(r.AveragePrice.Value)))
            throw new InvalidDataException("旧参考价导入仅接受至少1000条、ID唯一且平均价为正的有限数值；不伪造官方调整价，源时间必须为正。");
        using var conn=OpenConnection();using var tx=conn.BeginTransaction();
        using(var current=conn.CreateCommand())
        {
            current.Transaction=tx;current.CommandText="SELECT max(updated_at) FROM market_prices;";
            object? value=current.ExecuteScalar();
            if(value is not null and not DBNull)
            {
                long existing=Convert.ToInt64(value);
                if(existing>fetchedUnix)throw new InvalidOperationException("主库全服参考价比旧源更新，拒绝以旧文件覆盖。");
                if(existing==fetchedUnix)
                {
                    current.CommandText="SELECT EXISTS(SELECT 1 FROM market_prices WHERE adjusted_price IS NOT NULL);";
                    if(Convert.ToInt64(current.ExecuteScalar())!=0)throw new InvalidOperationException("主库同一时间为含官方调整价的快照，不能由仅平均价的旧源覆盖。");
                }
            }
        }
        using(var del=conn.CreateCommand()){del.Transaction=tx;del.CommandText="DELETE FROM market_prices;";del.ExecuteNonQuery();}
        using var ins=conn.CreateCommand();ins.Transaction=tx;
        ins.CommandText="INSERT INTO market_prices(type_id,adjusted_price,average_price,updated_at) VALUES($id,NULL,$avg,$ts);";
        ins.Parameters.Add("$id",SqliteType.Integer);ins.Parameters.Add("$avg",SqliteType.Real);ins.Parameters.Add("$ts",SqliteType.Integer);
        foreach(var r in rows){ins.Parameters["$id"].Value=r.TypeId;ins.Parameters["$avg"].Value=r.AveragePrice!.Value;ins.Parameters["$ts"].Value=fetchedUnix;ins.ExecuteNonQuery();}
        using var verify=conn.CreateCommand();verify.Transaction=tx;verify.CommandText="SELECT count(*),min(updated_at),max(updated_at) FROM market_prices;";
        using(var reader=verify.ExecuteReader())
            if(!reader.Read() || reader.GetInt64(0)!=rows.Count || reader.GetInt64(1)!=fetchedUnix || reader.GetInt64(2)!=fetchedUnix)throw new InvalidDataException("旧参考价事务内校验失败，全部回滚。");
        tx.Commit();
        Interlocked.Increment(ref _marketVersion);
    }

    public readonly record struct HubQuote(long Stamp,double Sell,long SellVolume,int SellCount,double Buy,long BuyVolume,int BuyCount,long BestSellVolume=0,long BestBuyVolume=0);

    public Dictionary<int,Dictionary<int,HubQuote>> LoadHubQuotes(IReadOnlyList<int> types,IReadOnlyList<int> regions,bool detail=false)
    {
        var result=new Dictionary<int,Dictionary<int,HubQuote>>();
        if(types.Count==0 || regions.Count==0)return result;
        using var db=OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            WITH items(tid) AS (SELECT DISTINCT value FROM json_each($types) WHERE value NOT IN (29668,44992)),
                 hubs(reg) AS (SELECT DISTINCT value FROM json_each($regions))
            SELECT tid,reg,COALESCE(i.stamp,s.stamp,0),
                   COALESCE(MIN(price) FILTER(WHERE is_buy=0),0),COALESCE(SUM(qty) FILTER(WHERE is_buy=0),0),COUNT(*) FILTER(WHERE is_buy=0),
                   COALESCE(MAX(price) FILTER(WHERE is_buy=1),0),COALESCE(SUM(qty) FILTER(WHERE is_buy=1),0),COUNT(*) FILTER(WHERE is_buy=1),
                CASE WHEN $detail THEN (SELECT SUM(qty) FROM hub_orders WHERE region_id=reg AND type_id=tid AND is_buy=0
                    AND price=(SELECT MIN(price) FROM hub_orders WHERE region_id=reg AND type_id=tid AND is_buy=0)) END,
                CASE WHEN $detail THEN (SELECT SUM(qty) FROM hub_orders WHERE region_id=reg AND type_id=tid AND is_buy=1
                    AND price=(SELECT MAX(price) FROM hub_orders WHERE region_id=reg AND type_id=tid AND is_buy=1)) END
            FROM items CROSS JOIN hubs
            LEFT JOIN hub_item_sync i ON i.region_id=reg AND i.type_id=tid
            LEFT JOIN hub_sync s ON s.region_id=reg
            LEFT JOIN hub_orders o ON o.region_id=reg AND o.type_id=tid
            GROUP BY tid,reg;
            """;
        cmd.Parameters.AddWithValue("$types",System.Text.Json.JsonSerializer.Serialize(types));
        cmd.Parameters.AddWithValue("$detail",detail);
        cmd.Parameters.AddWithValue("$regions",System.Text.Json.JsonSerializer.Serialize(regions));
        using var r=cmd.ExecuteReader();
        while(r.Read())
        {
            var id=r.GetInt32(0);
            if(!result.TryGetValue(id,out var quotes))result[id]=quotes=[];
            quotes[r.GetInt32(1)]=new(r.GetInt64(2),r.GetDouble(3),r.GetInt64(4),r.GetInt32(5),r.GetDouble(6),r.GetInt64(7),r.GetInt32(8),r.IsDBNull(9)?0:r.GetInt64(9),r.IsDBNull(10)?0:r.GetInt64(10));
        }
        return result;
    }

    // Compare under the same transaction as the sync stamp. Large replacements use the bulk delete below.
    static bool TryHubDelta(SqliteTransaction tx,int region,IReadOnlyCollection<HubOrderRow> rows,
        CancellationToken ct,out IReadOnlyCollection<HubOrderRow> changes)
    {
        changes=rows;
        using var cmd=tx.Connection!.CreateCommand();
        cmd.Transaction=tx;
        cmd.Parameters.AddWithValue("$r",region);
        cmd.CommandText="SELECT order_id,type_id,is_buy,price,qty,min_volume FROM hub_orders WHERE region_id=$r";
        var obsolete=new List<long>();
        using(var r=cmd.ExecuteReader())
        {
            if(!r.Read())return true;
            var pending=rows.ToDictionary(o=>o.OrderId);
            int read=0;
            do
            {
                if((read++ & 511)==0)ct.ThrowIfCancellationRequested();
                var id=r.GetInt64(0);
                if(pending.TryGetValue(id,out var row) && row.TypeId==r.GetInt32(1) &&
                   row.IsBuyOrder==r.GetBoolean(2) && row.Price==r.GetDouble(3) &&
                   row.VolumeRemain==r.GetInt64(4) && row.MinVolume==r.GetInt64(5))
                    pending.Remove(id);
                else if(obsolete.Count>=rows.Count/3)return false;
                else obsolete.Add(id);
            }while(r.Read());
            changes=pending.Values;
        }
        if(obsolete.Count==0)return true;
        cmd.CommandText="DELETE FROM hub_orders WHERE region_id=$r AND order_id=$id";
        var key=cmd.Parameters.Add("$id",SqliteType.Integer);
        foreach(var id in obsolete)
        {
            ct.ThrowIfCancellationRequested();
            key.Value=id;
            cmd.ExecuteNonQuery();
        }
        return true;
    }

    public void ReplaceHubOrders(int regionId, int pages, IReadOnlyCollection<HubOrderRow> rows,int? typeId=null, CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        if(rows.Any(r=>r.RegionId!=regionId))throw new InvalidDataException("星域不匹配，保留原盘口。");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        int removed=0;
        var writes=rows;
        if(typeId==null && TryHubDelta(tx,regionId,rows,ct,out var changes))
            writes=changes;
        else using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM hub_orders WHERE region_id = $region";
            if(typeId is int selected)
            {
                if(selected<=0 || rows.Any(r=>r.TypeId!=selected))throw new InvalidDataException("物品订单类型不匹配。");
                del.CommandText+=" AND type_id=$type";
                del.Parameters.AddWithValue("$type",selected);
            }
            del.Parameters.AddWithValue("$region", regionId);
            removed=del.ExecuteNonQuery();
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO hub_orders (region_id, order_id, type_id, is_buy, price, qty, min_volume)
                VALUES ($region, $oid, $tid, $buy, $price, $qty, $min);
                """;
            var pRegion = ins.Parameters.Add("$region", SqliteType.Integer);
            var pOid = ins.Parameters.Add("$oid", SqliteType.Integer);
            var pTid = ins.Parameters.Add("$tid", SqliteType.Integer);
            var pBuy = ins.Parameters.Add("$buy", SqliteType.Integer);
            var pPrice = ins.Parameters.Add("$price", SqliteType.Real);
            var pQty = ins.Parameters.Add("$qty", SqliteType.Integer);
            var pMin = ins.Parameters.Add("$min", SqliteType.Integer);

            pRegion.Value = regionId;
            int written = 0;
            foreach (var r in writes)
            {
                if ((written++ & 511) == 0) ct.ThrowIfCancellationRequested();
                pOid.Value = r.OrderId;
                pTid.Value = r.TypeId;
                pBuy.Value = r.IsBuyOrder ? 1 : 0;
                pPrice.Value = r.Price;
                pQty.Value = r.VolumeRemain;
                pMin.Value = r.MinVolume;
                ins.ExecuteNonQuery();
            }
        }

        // A per-item refresh must not advance the whole region's freshness timestamp.
        if(typeId!=null)
        {
            using var update=conn.CreateCommand();
            update.Transaction=tx;
            update.CommandText="""
                UPDATE hub_sync SET order_count=order_count+$delta WHERE region_id=$region AND $delta<>0;
                INSERT INTO hub_item_sync(region_id,type_id,stamp) VALUES($region,$type,$stamp)
                ON CONFLICT(region_id,type_id) DO UPDATE SET stamp=excluded.stamp;
                """;
            update.Parameters.AddWithValue("$type",typeId);
            update.Parameters.AddWithValue("$stamp",now);
            update.Parameters.AddWithValue("$delta",rows.Count-removed);
            update.Parameters.AddWithValue("$region",regionId);
            update.ExecuteNonQuery();
        }
        else using (var sync = conn.CreateCommand())
        {
            sync.Transaction = tx;
            sync.CommandText = """
                DELETE FROM hub_item_sync WHERE region_id=$region;
                INSERT INTO hub_sync (region_id, stamp, pages, order_count)
                VALUES ($region, $stamp, $pages, $cnt)
                ON CONFLICT(region_id) DO UPDATE SET
                    stamp = excluded.stamp,
                    pages = excluded.pages,
                    order_count = excluded.order_count;
                """;
            sync.Parameters.AddWithValue("$region", regionId);
            sync.Parameters.AddWithValue("$stamp", now);
            sync.Parameters.AddWithValue("$pages", pages);
            sync.Parameters.AddWithValue("$cnt", rows.Count);
            sync.ExecuteNonQuery();
        }

        ct.ThrowIfCancellationRequested();
        tx.Commit();
        Interlocked.Increment(ref _marketVersion);
    }

    public void ImportLegacyPublicMarketSnapshots(IReadOnlyList<LegacyMarketSnapshotImport> snapshots, CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        if(snapshots.Count==0)throw new ArgumentException("没有可导入的公开行情快照。");
        if(snapshots.Select(s=>s.RegionId).Distinct().Count()!=snapshots.Count)throw new ArgumentException("同一星域不能在一次导入中出现多次。");
        foreach(var snapshot in snapshots)
        {
            if(snapshot.RegionId<=0 || snapshot.StampUnix<=0 || snapshot.Pages<=0 || snapshot.Orders.Count==0)
                throw new InvalidDataException("旧公开行情快照的星域、时间、页数或订单为空，拒绝导入。");
            if(snapshot.Orders.Any(o=>o.RegionId!=snapshot.RegionId || o.OrderId<=0 || o.TypeId<=0 || !double.IsFinite(o.Price) || o.Price<=0 || o.VolumeRemain<=0 || o.MinVolume<=0) || snapshot.Orders.Select(o=>o.OrderId).Distinct().Count()!=snapshot.Orders.Count)
                throw new InvalidDataException("旧公开订单数据无效或订单ID重复，拒绝导入。");
        }
        using var conn=OpenConnection();
        using var tx=conn.BeginTransaction();
        using var del=conn.CreateCommand();del.Transaction=tx;
        del.CommandText="DELETE FROM hub_orders WHERE region_id=$region; DELETE FROM hub_item_sync WHERE region_id=$region;";
        var delRegion=del.Parameters.Add("$region",SqliteType.Integer);
        using var ins=conn.CreateCommand();ins.Transaction=tx;
        ins.CommandText="INSERT INTO hub_orders(region_id,order_id,type_id,is_buy,price,qty,min_volume) VALUES($region,$oid,$tid,$buy,$price,$qty,$min);";
        var pRegion=ins.Parameters.Add("$region",SqliteType.Integer);var pOid=ins.Parameters.Add("$oid",SqliteType.Integer);var pTid=ins.Parameters.Add("$tid",SqliteType.Integer);
        var pBuy=ins.Parameters.Add("$buy",SqliteType.Integer);var pPrice=ins.Parameters.Add("$price",SqliteType.Real);var pQty=ins.Parameters.Add("$qty",SqliteType.Integer);var pMin=ins.Parameters.Add("$min",SqliteType.Integer);
        using var sync=conn.CreateCommand();sync.Transaction=tx;
        sync.CommandText="""
            INSERT INTO hub_sync(region_id,stamp,pages,order_count) VALUES($region,$stamp,$pages,$cnt)
            ON CONFLICT(region_id) DO UPDATE SET stamp=excluded.stamp,pages=excluded.pages,order_count=excluded.order_count;
            """;
        sync.Parameters.AddWithValue("$region",0);sync.Parameters.AddWithValue("$stamp",0L);sync.Parameters.AddWithValue("$pages",0);sync.Parameters.AddWithValue("$cnt",0);
        using var verify=conn.CreateCommand();verify.Transaction=tx;
        verify.CommandText="SELECT stamp,pages,order_count,(SELECT count(*) FROM hub_orders WHERE region_id=$region) FROM hub_sync WHERE region_id=$region;";
        verify.Parameters.AddWithValue("$region",0);
        foreach(var snapshot in snapshots)
        {
            delRegion.Value=snapshot.RegionId;del.ExecuteNonQuery();
            pRegion.Value=snapshot.RegionId;
            foreach(var row in snapshot.Orders)
            {
                ct.ThrowIfCancellationRequested();
                pOid.Value=row.OrderId;pTid.Value=row.TypeId;pBuy.Value=row.IsBuyOrder?1:0;pPrice.Value=row.Price;pQty.Value=row.VolumeRemain;pMin.Value=row.MinVolume;ins.ExecuteNonQuery();
            }
            sync.Parameters["$region"].Value=snapshot.RegionId;sync.Parameters["$stamp"].Value=snapshot.StampUnix;sync.Parameters["$pages"].Value=snapshot.Pages;sync.Parameters["$cnt"].Value=snapshot.Orders.Count;sync.ExecuteNonQuery();
            verify.Parameters["$region"].Value=snapshot.RegionId;
            using var r=verify.ExecuteReader();
            if(!r.Read() || r.IsDBNull(0) || r.GetInt64(0)!=snapshot.StampUnix || r.GetInt32(1)!=snapshot.Pages ||
                r.GetInt32(2)!=snapshot.Orders.Count || r.GetInt64(3)!=snapshot.Orders.Count)
                throw new InvalidDataException($"星域 {snapshot.RegionId} 导入后事务内校验失败，全部回滚。");
        }
        ct.ThrowIfCancellationRequested();
        tx.Commit();
        Interlocked.Increment(ref _marketVersion);
    }

    public void UpsertMarketHistory(int regionId, int typeId, IReadOnlyList<MarketHistoryRow> rows,
        long? fetchedUnix = null, long? expiresUnix = null, bool confirmedEmpty = false)
    {
        if(rows.Any(r=>r.RegionId!=regionId || r.TypeId!=typeId || r.Volume<0 || !DateOnly.TryParseExact(r.Date,"yyyy-MM-dd",out _)))
            throw new InvalidDataException("历史记录的星域、物品、成交量或日期无效。");
        if (fetchedUnix.HasValue != expiresUnix.HasValue)
            throw new ArgumentException("历史抓取时间与过期时间必须同时提供。");
        if (fetchedUnix is <= 0 || fetchedUnix.HasValue && expiresUnix!.Value <= fetchedUnix.Value)
            throw new ArgumentException("历史抓取时间必须为正，过期时间必须晚于抓取时间。");
        if (fetchedUnix.HasValue && rows.Count == 0 && !confirmedEmpty)
            throw new InvalidDataException("历史抓取结果为空，不能标记为已同步。");
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();
        if (fetchedUnix.HasValue && rows.Count==0)
        {
            // An empty ESI array can confirm no history, but must not erase or re-date existing trades.
            using var prior=conn.CreateCommand();
            prior.Transaction=tx;
            prior.CommandText="SELECT 1 FROM market_history WHERE region_id=$region AND type_id=$tid LIMIT 1";
            prior.Parameters.AddWithValue("$region",regionId);
            prior.Parameters.AddWithValue("$tid",typeId);
            if(prior.ExecuteScalar()!=null)throw new InvalidDataException("接口返回空列表，保留原有成交历史和采集时间。");
        }
        else if (fetchedUnix.HasValue)
        {
            using var replace = conn.CreateCommand();
            replace.Transaction = tx;
            replace.CommandText = "DELETE FROM market_history WHERE region_id=$region AND type_id=$tid AND date NOT IN (SELECT value FROM json_each($dates));";
            replace.Parameters.AddWithValue("$dates",System.Text.Json.JsonSerializer.Serialize(rows.Select(r=>r.Date)));
            replace.Parameters.AddWithValue("$region", regionId);
            replace.Parameters.AddWithValue("$tid", typeId);
            replace.ExecuteNonQuery();
        }
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO market_history (region_id, type_id, date, average, highest, lowest, order_count, volume)
            VALUES ($region, $tid, $date, $avg, $hi, $lo, $cnt, $vol)
            ON CONFLICT(region_id, type_id, date) DO UPDATE SET
                average = excluded.average,
                highest = excluded.highest,
                lowest = excluded.lowest,
                order_count = excluded.order_count,
                volume = excluded.volume
            WHERE (average,highest,lowest,order_count,volume) <>
                  (excluded.average,excluded.highest,excluded.lowest,excluded.order_count,excluded.volume);
            """;
        var pRegion = ins.Parameters.Add("$region", SqliteType.Integer);
        var pTid = ins.Parameters.Add("$tid", SqliteType.Integer);
        var pDate = ins.Parameters.Add("$date", SqliteType.Text);
        var pAvg = ins.Parameters.Add("$avg", SqliteType.Real);
        var pHi = ins.Parameters.Add("$hi", SqliteType.Real);
        var pLo = ins.Parameters.Add("$lo", SqliteType.Real);
        var pCnt = ins.Parameters.Add("$cnt", SqliteType.Integer);
        var pVol = ins.Parameters.Add("$vol", SqliteType.Integer);

        pRegion.Value = regionId;
        pTid.Value = typeId;
        foreach (var r in rows)
        {
            pDate.Value = r.Date;
            pAvg.Value = r.Average;
            pHi.Value = r.Highest;
            pLo.Value = r.Lowest;
            pCnt.Value = r.OrderCount;
            pVol.Value = r.Volume;
            ins.ExecuteNonQuery();
        }
        if (fetchedUnix.HasValue)
        {
            using var sync = conn.CreateCommand();
            sync.Transaction = tx;
            sync.CommandText = """
                INSERT INTO market_history_sync (region_id, type_id, fetched, expires)
                VALUES ($region, $tid, $fetched, $expires)
                ON CONFLICT(region_id, type_id) DO UPDATE SET fetched = excluded.fetched, expires = excluded.expires;
                """;
            sync.Parameters.AddWithValue("$region", regionId);
            sync.Parameters.AddWithValue("$tid", typeId);
            sync.Parameters.AddWithValue("$fetched", fetchedUnix.Value);
            sync.Parameters.AddWithValue("$expires", expiresUnix!.Value);
            sync.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public Dictionary<int, (long Fetched, long Expires)> LoadMarketHistoryFreshness(int regionId,IReadOnlyList<int>? types=null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        return HistoryFreshness(cmd,regionId,types==null?null:System.Text.Json.JsonSerializer.Serialize(types));
    }

    static string HistoryTypeFilter(SqliteCommand cmd,string? ids)
    {
        if(ids==null)return "";
        cmd.Parameters.AddWithValue("$ids",ids);
        return " AND type_id IN (SELECT value FROM json_each($ids))";
    }

    static Dictionary<int,(long Fetched,long Expires)> HistoryFreshness(SqliteCommand cmd,int regionId,string? ids=null)
    {
        cmd.CommandText = "SELECT type_id, fetched, expires FROM market_history_sync WHERE region_id = $region"+HistoryTypeFilter(cmd,ids);
        cmd.Parameters.AddWithValue("$region", regionId);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, (long, long)>();
        while (r.Read()) map[r.GetInt32(0)] = (r.GetInt64(1), r.GetInt64(2));
        return map;
    }

    public Dictionary<int, long> GetHubStamps()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT region_id, stamp FROM hub_sync;";
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, long>();
        while (r.Read()) map[r.GetInt32(0)] = r.GetInt64(1);
        return map;
    }

    public Dictionary<int, HubSyncInfo> GetHubSyncInfos() => GetHubSyncInfos(null,null);

    internal Dictionary<int, HubSyncInfo> GetHubSyncInfos(int? origin, int? destination)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.region_id, s.stamp, s.pages, s.order_count,
                   (SELECT count(*) FROM hub_orders o WHERE o.region_id = s.region_id)
            FROM hub_sync s
            """;
        if (origin.HasValue)
        {
            cmd.CommandText += " WHERE s.region_id IN ($a,$b)";
            cmd.Parameters.AddWithValue("$a", origin.Value);
            cmd.Parameters.AddWithValue("$b", destination ?? origin.Value);
        }
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, HubSyncInfo>();
        while (r.Read())
            map[r.GetInt32(0)] = new HubSyncInfo(r.GetInt32(0), r.GetInt64(1), r.GetInt32(2), (int)r.GetInt64(4)) { StoredOrderCount = r.GetInt32(3) };
        return map;
    }

    internal const string CurrentOrders = """
        WITH fresh AS (
            SELECT o.*,coalesce(i.stamp,s.stamp,0) AS sampled
            FROM hub_orders o LEFT JOIN hub_item_sync i USING(region_id,type_id)
            LEFT JOIN hub_sync s USING(region_id)
            WHERE o.region_id=$reg AND o.qty>0 AND o.price>0 AND o.min_volume>0
              AND coalesce(i.stamp,s.stamp,0) BETWEEN unixepoch()-$life AND unixepoch()
        )
        """;

    public Dictionary<int,List<OrderLevel>> LoadCurrentOrders(int regionId,bool isBuy,out long validThrough,IEnumerable<int>? types=null)
    {
        using var conn=OpenConnection();
        using var cmd=conn.CreateCommand();
        var life=Services.MarketFreshness.CurrentSeconds(regionId);
        var filter=types==null?"":" AND type_id IN (SELECT value FROM json_each($ids))";
        cmd.CommandText=CurrentOrders+$"""
            SELECT type_id,price,qty,min_volume,sampled FROM fresh WHERE is_buy=$buy{filter}
            ORDER BY type_id,price {(isBuy?"DESC":"ASC")},min_volume,order_id
            """;
        cmd.Parameters.AddWithValue("$buy",isBuy);
        if(types!=null)cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(types));
        cmd.Parameters.AddWithValue("$reg",regionId);
        cmd.Parameters.AddWithValue("$life",life);
        using var reader=cmd.ExecuteReader();
        var orders=new Dictionary<int,List<OrderLevel>>();
        validThrough=long.MaxValue;
        while(reader.Read())
        {
            int type=reader.GetInt32(0);
            double price=reader.GetDouble(1);
            if(!double.IsFinite(price))continue;
            if(!orders.TryGetValue(type,out var book))orders[type]=book=[];
            book.Add(new(price,reader.GetInt64(2),reader.GetInt64(3)));
            validThrough=Math.Min(validThrough,reader.GetInt64(4)+life);
        }
        return orders;
    }

    public Dictionary<int, List<OrderLevel>> LoadOrderBookByType(int regionId, bool isBuy,
        IEnumerable<int>? types=null, CancellationToken ct=default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT type_id, price, qty, min_volume
            FROM hub_orders {(types==null ? "" : "INDEXED BY idx_hub_orders_lookup")}
            WHERE region_id = $reg AND is_buy = $buy
              {(types==null ? "" : "AND type_id IN (SELECT value FROM json_each($ids))")}
            ORDER BY order_id;
            """;
        cmd.Parameters.AddWithValue("$reg", regionId);
        cmd.Parameters.AddWithValue("$buy", isBuy ? 1 : 0);

        if(types!=null)cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(types));
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, List<OrderLevel>>();
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            var tid = r.GetInt32(0);
            if (!map.TryGetValue(tid, out var list))
            {
                list = [];
                map[tid] = list;
            }
            var order=new OrderLevel(r.GetDouble(1), r.GetInt64(2), r.GetInt64(3));
            if(order.Price<=0 || !double.IsFinite(order.Price) || order.Remaining<=0 || order.MinVolume<=0)
                throw new InvalidDataException("订单数据无效，请重新同步。");
            list.Add(order);
        }
        // Keep order_id priority for equal prices and minimums. Small books can sort in place.
        bool After(OrderLevel a, OrderLevel b) => a.Price==b.Price ? a.MinVolume>b.MinVolume :
            isBuy ? a.Price<b.Price : a.Price>b.Price;
        foreach(var (id,orders) in map)
        {
            ct.ThrowIfCancellationRequested();
            for(int i=1;i<orders.Count;i++)
            {
                var current=orders[i];
                if(!After(orders[i-1],current))continue;
                if(orders.Count>16)
                {
                    var sorted=isBuy ? orders.OrderByDescending(o=>o.Price) : orders.OrderBy(o=>o.Price);
                    map[id]=sorted.ThenBy(o=>o.MinVolume).ToList();
                    break;
                }
                int j=i;
                do { orders[j]=orders[j-1]; j--; } while(j>0 && After(orders[j-1],current));
                orders[j]=current;
            }
        }
        return map;
    }

    public (double? Sell, double? Buy) BestQuotes(int regionId, int typeId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
              (SELECT price FROM hub_orders WHERE region_id=$reg AND type_id=$tid AND is_buy=0
               AND qty>0 AND price>0 AND price<=$max ORDER BY price LIMIT 1),
              (SELECT price FROM hub_orders WHERE region_id=$reg AND type_id=$tid AND is_buy=1
               AND qty>0 AND price>0 AND price<=$max ORDER BY price DESC LIMIT 1)
            """;
        cmd.Parameters.AddWithValue("$reg",regionId);
        cmd.Parameters.AddWithValue("$tid",typeId);
        cmd.Parameters.AddWithValue("$max",double.MaxValue);
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.IsDBNull(0) ? null : r.GetDouble(0), r.IsDBNull(1) ? null : r.GetDouble(1));
    }

    public RegionalBook? GetRegionalBook(int region,int type)
    {
        using var conn=OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT payload FROM regional_books WHERE region_id=$r AND type_id=$t";
        cmd.Parameters.AddWithValue("$r",region);
        cmd.Parameters.AddWithValue("$t",type);
        return cmd.ExecuteScalar() is string json ? System.Text.Json.JsonSerializer.Deserialize<RegionalBook>(json) : null;
    }

    internal void ReplaceRegionalBook(int region,int type,RegionalBook book)
    {
        using var conn=OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="INSERT OR REPLACE INTO regional_books(region_id,type_id,payload) VALUES($r,$t,$data)";
        cmd.Parameters.AddWithValue("$r",region);
        cmd.Parameters.AddWithValue("$t",type);
        cmd.Parameters.AddWithValue("$data",System.Text.Json.JsonSerializer.Serialize(book));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<OrderLevel> GetTypeOrders(int regionId, int typeId, bool isBuy)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        var dir = isBuy ? "DESC" : "ASC";
        cmd.CommandText = $"""
            SELECT price, qty, min_volume
            FROM hub_orders
            WHERE region_id = $reg AND type_id = $tid AND is_buy = $buy
            ORDER BY price {dir}, min_volume ASC;
            """;
        cmd.Parameters.AddWithValue("$reg", regionId);
        cmd.Parameters.AddWithValue("$tid", typeId);
        cmd.Parameters.AddWithValue("$buy", isBuy ? 1 : 0);

        using var r = cmd.ExecuteReader();
        var list = new List<OrderLevel>();
        while (r.Read())
            list.Add(new OrderLevel(r.GetDouble(0), r.GetInt64(1), r.GetInt64(2)));
        return list;
    }

    internal (long Fetched,long Expires,long Volume,double? Average)? RegionalHistory(int regionId,int typeId,DateOnly from,DateOnly until)
    {
        using var conn=OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT s.fetched,s.expires,coalesce(sum(h.volume),0),
                   sum(h.volume*h.average)/nullif(sum(h.volume),0)
            FROM market_history_sync s LEFT JOIN market_history h
              ON h.region_id=s.region_id AND h.type_id=s.type_id AND h.date >= $from AND h.date < $until
            WHERE s.region_id=$region AND s.type_id=$type GROUP BY s.region_id,s.type_id
            """;
        cmd.Parameters.AddWithValue("$region",regionId);
        cmd.Parameters.AddWithValue("$type",typeId);
        cmd.Parameters.AddWithValue("$from",from.ToString("O"));
        cmd.Parameters.AddWithValue("$until",until.ToString("O"));
        using var reader=cmd.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0),reader.GetInt64(1),reader.GetInt64(2),
            reader.IsDBNull(3)?null:reader.GetDouble(3)) : null;
    }

    public Dictionary<int, (double DailyVolume, double? WeightedAvg)> LoadRecent30DayHistory(int regionId)
        => LoadRecent30DayHistory(regionId,false,out _);

    internal Dictionary<int, (double DailyVolume, double? WeightedAvg)> LoadRecent30DayHistory(
        int regionId,bool listing,out Dictionary<int,(long Fetched,long Expires)>? freshness,IEnumerable<int>? types=null)
    {
        // Restrict the (region_id, type_id, date) index to the route before summing the 30-day window.
        var ids=types==null?null:System.Text.Json.JsonSerializer.Serialize(types);
        using var conn = OpenConnection();
        // A concurrent backfill must not pair old volume with a new expiry.
        using var tx = listing ? conn.BeginTransaction(deferred:true) : null;
        using var cmd = conn.CreateCommand();
        cmd.Transaction=tx;
        freshness=listing?HistoryFreshness(cmd,regionId,ids):null;
        cmd.Parameters.Clear();
        cmd.CommandText = $"""
            SELECT type_id,
                   SUM(volume) / 30.0,
                   SUM(volume * average) / NULLIF(SUM(volume), 0)
            FROM market_history
            WHERE region_id = $reg{HistoryTypeFilter(cmd,ids)}
              AND date >= date('now', '-30 days') AND date < date('now')
            GROUP BY type_id;
            """;
        cmd.Parameters.AddWithValue("$reg", regionId);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, (double, double?)>();
        while (r.Read())
        {
            map[r.GetInt32(0)] = (r.GetDouble(1), r.IsDBNull(2) ? null : r.GetDouble(2));
        }
        return map;
    }

    public IReadOnlyList<MarketHistoryRow> GetTypeHistory(int regionId, int typeId)=>GetTypeHistory(regionId,typeId,out _);

    public IReadOnlyList<MarketHistoryRow> GetTypeHistory(int regionId,int typeId,out long fetched)
        =>GetTypeHistory(regionId,typeId,out fetched,out _);

    public IReadOnlyList<MarketHistoryRow> GetTypeHistory(int regionId,int typeId,out long fetched,out bool current)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        // Keep the sync stamp and rows in one snapshot, including a confirmed empty response.
        cmd.CommandText = """
            SELECT h.date, h.average, h.highest, h.lowest, h.order_count, h.volume, s.fetched, s.expires
            FROM (SELECT $reg AS region_id, $tid AS type_id)
            LEFT JOIN market_history_sync AS s USING(region_id, type_id)
            LEFT JOIN market_history AS h USING(region_id, type_id)
            ORDER BY h.date DESC;
            """;
        cmd.Parameters.AddWithValue("$reg", regionId);
        cmd.Parameters.AddWithValue("$tid", typeId);
        using var r = cmd.ExecuteReader();
        var list = new List<MarketHistoryRow>();
        fetched=0;
        current=false;
        while (r.Read())
        {
            if(list.Count==0 && !r.IsDBNull(6))
            {
                fetched=r.GetInt64(6);
                current=Services.MarketFreshness.HistoryCurrent(fetched,r.GetInt64(7),DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            if(r.IsDBNull(0))break;
            list.Add(new MarketHistoryRow(regionId,typeId,r.GetString(0),
                r.GetDouble(1),r.GetDouble(2),r.GetDouble(3),r.GetInt64(4),r.GetInt64(5)));
        }
        if(list.Count==0 && !current)fetched=0;
        return list;
    }

    public Dictionary<int, ItemCatalogRow> LoadActiveMarketItems(int regionA, int regionB)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.type_id, t.name_zh, t.name_en, COALESCE(g.name_zh, g.name_en, ''),
                   CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE t.volume END,
                   p.average_price, p.adjusted_price
            FROM active_item_types t
            LEFT JOIN sde_groups g ON g.group_id = t.group_id
            LEFT JOIN market_prices p ON p.type_id = t.type_id
            WHERE t.type_id IN (SELECT DISTINCT type_id FROM hub_orders WHERE region_id IN ($a, $b));
            """;
        cmd.Parameters.AddWithValue("$a", regionA);
        cmd.Parameters.AddWithValue("$b", regionB);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, ItemCatalogRow>();
        while (r.Read())
        {
            var row = new ItemCatalogRow(
                r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetDouble(4), r.IsDBNull(5) ? null : r.GetDouble(5), r.IsDBNull(6) ? null : r.GetDouble(6));
            map[row.TypeId] = row;
        }
        return map;
    }

    public event Action<long>? AuthorizationChanged;

    public void SaveToken(AuthTokenRecord record) => SaveToken(record,null);

    internal void SaveToken(AuthTokenRecord record,AuthTokenRecord? previous)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO auth_tokens (
                character_id, character_name, scopes,
                protected_refresh_token, access_token, expires_at, needs_relogin
            ) SELECT $cid, $name, $scopes, $rt, $at, $exp, $relogin
            WHERE $previous IS NULL OR EXISTS (
                SELECT 1 FROM auth_tokens WHERE character_id=$cid AND needs_relogin=0 AND protected_refresh_token=$previous
            )
            ON CONFLICT(character_id) DO UPDATE SET
                character_name = excluded.character_name,
                scopes = excluded.scopes,
                protected_refresh_token = excluded.protected_refresh_token,
                access_token = excluded.access_token,
                expires_at = excluded.expires_at,
                needs_relogin = excluded.needs_relogin;
            """;
        cmd.Parameters.AddWithValue("$cid", record.CharacterId);
        cmd.Parameters.AddWithValue("$name", record.CharacterName);
        cmd.Parameters.AddWithValue("$scopes", record.Scopes);
        cmd.Parameters.AddWithValue("$rt", record.ProtectedRefreshToken);
        cmd.Parameters.AddWithValue("$at", record.AccessToken);
        cmd.Parameters.AddWithValue("$exp", record.ExpiresAtUnix);
        cmd.Parameters.AddWithValue("$relogin", record.NeedsRelogin ? 1 : 0);
        // A refresh that finishes after removal must never recreate the login.
        cmd.Parameters.AddWithValue("$previous",(object?)previous?.ProtectedRefreshToken??DBNull.Value);
        if(cmd.ExecuteNonQuery()!=1)throw new InvalidDataException("角色授权已更改，请重新登录。");
        if(previous==null || previous.Scopes!=record.Scopes || previous.CharacterName!=record.CharacterName)
            AuthorizationChanged?.Invoke(record.CharacterId);
    }

    public AuthTokenRecord? GetToken(long? characterId = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        if (characterId.HasValue)
        {
            cmd.CommandText = "SELECT character_id, character_name, scopes, protected_refresh_token, access_token, expires_at, needs_relogin FROM auth_tokens WHERE character_id = $cid;";
            cmd.Parameters.AddWithValue("$cid", characterId.Value);
        }
        else
        {
            cmd.CommandText = "SELECT character_id, character_name, scopes, protected_refresh_token, access_token, expires_at, needs_relogin FROM auth_tokens ORDER BY expires_at DESC LIMIT 1;";
        }

        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new AuthTokenRecord(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetInt32(6) != 0);
    }

    public void MarkNeedsRelogin(long characterId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE auth_tokens SET needs_relogin = 1 WHERE character_id = $cid;";
        cmd.Parameters.AddWithValue("$cid", characterId);
        if(cmd.ExecuteNonQuery()>0)AuthorizationChanged?.Invoke(characterId);
    }

    public void DeleteToken(long characterId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM auth_tokens WHERE character_id = $cid;";
        cmd.Parameters.AddWithValue("$cid", characterId);
        if(cmd.ExecuteNonQuery()>0)AuthorizationChanged?.Invoke(characterId);
    }

    public string BackupToDirectory(string backupDir, string reason = "manual")
    {
        using var src = OpenConnection();
        return SaveBackup(src, backupDir, reason);
    }

    private static string SaveBackup(SqliteConnection source, string backupDir, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("无效的备份名称。", nameof(reason));
        Directory.CreateDirectory(backupDir);
        var destPath = Path.Combine(backupDir, $"dealer-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}-{reason}.db");
        var temp = Path.Combine(backupDir, Path.GetRandomFileName());
        using (File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            using (var dst = BackupConnection(temp, SqliteOpenMode.ReadWrite))
            {
                dst.Open();
                source.BackupDatabase(dst);
                ValidateMainBackup(dst);
            }
            File.Move(temp, destPath);
            return destPath;
        }
        finally { File.Delete(temp); }
    }
    public IReadOnlyList<StargateHop> FindShortestStargateRoute(int fromSystemId, int toSystemId)
    {
        if (fromSystemId == toSystemId) return [];
        using var conn = OpenConnection();

        var adj = new Dictionary<int, List<int>>();
        using (var gcmd = conn.CreateCommand())
        {
            gcmd.CommandText = "SELECT from_system_id, to_system_id FROM sde_stargates;";
            using var r = gcmd.ExecuteReader();
            while (r.Read())
            {
                var f = r.GetInt32(0);
                var t = r.GetInt32(1);
                if (!adj.TryGetValue(f, out var list))
                {
                    list = [];
                    adj[f] = list;
                }
                list.Add(t);
            }
        }

        if (!adj.ContainsKey(fromSystemId))
            return [];

        var prev = new Dictionary<int, int> { [fromSystemId] = -1 };
        var queue = new Queue<int>();
        queue.Enqueue(fromSystemId);
        var found = false;

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur == toSystemId)
            {
                found = true;
                break;
            }
            if (!adj.TryGetValue(cur, out var neighbors)) continue;
            foreach (var next in neighbors)
            {
                if (prev.ContainsKey(next)) continue;
                prev[next] = cur;
                queue.Enqueue(next);
            }
        }

        if (!found) return [];

        var path = new List<int>();
        for (var cur = toSystemId; cur != -1; cur = prev[cur])
            path.Add(cur);
        path.Reverse();

        var sysMap = new Dictionary<int, StargateHop>();
        using (var scmd = conn.CreateCommand())
        {
            scmd.CommandText = "SELECT system_id, region_id, name_zh, name_en, security FROM sde_solar_systems;";
            using var r = scmd.ExecuteReader();
            while (r.Read())
            {
                var sid = r.GetInt32(0);
                var zh = r.GetString(2);
                var en = r.GetString(3);
                var name = !string.IsNullOrWhiteSpace(zh) ? zh : (!string.IsNullOrWhiteSpace(en) ? en : sid.ToString());
                sysMap[sid] = new StargateHop(sid, r.GetInt32(1), name, r.GetDouble(4));
            }
        }

        return path.Select(id => sysMap.TryGetValue(id, out var h) ? h : new StargateHop(id, 0, id.ToString(), 0)).ToList();
    }

    public List<(long CharacterId,string CharacterName,string Scopes)> ListPilots(bool signedInOnly=false)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT character_id,character_name,scopes FROM auth_tokens " +
            (signedInOnly ? "WHERE needs_relogin=0 " : "") + "ORDER BY character_id";
        using var r = cmd.ExecuteReader();
        var pilots = new List<(long,string,string)>();
        while (r.Read()) pilots.Add((r.GetInt64(0),r.GetString(1),r.GetString(2)));
        return pilots;
    }

    public (string Build,bool HasTypes,long Origin,long Destination,int Pilots) DashboardStatus(int origin,int destination)
    {
        using var conn=OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT COALESCE((SELECT value FROM sde_meta WHERE key='build_number'),'未导入'),
                   EXISTS(SELECT 1 FROM sde_types),
                   COALESCE((SELECT stamp FROM hub_sync WHERE region_id=$a),0),
                   COALESCE((SELECT stamp FROM hub_sync WHERE region_id=$b),0),
                   (SELECT count(*) FROM auth_tokens);
            """;
        cmd.Parameters.AddWithValue("$a",origin);
        cmd.Parameters.AddWithValue("$b",destination);
        using var r=cmd.ExecuteReader();
        r.Read();
        return (r.GetString(0),r.GetBoolean(1),r.GetInt64(2),r.GetInt64(3),r.GetInt32(4));
    }

    public (int Types,int Groups) SdeCounts()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT (SELECT count(*) FROM sde_types),(SELECT count(*) FROM sde_groups)";
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0),r.GetInt32(1));
    }

    public DatabaseStats GetStats(string? previousCheck=null)
    {
        using var conn = OpenConnection();

        long Count(string table)
        {
            using var c = conn.CreateCommand();
            c.CommandText = $"SELECT COUNT(*) FROM {table};";
            return Convert.ToInt64(c.ExecuteScalar());
        }

        var syncs = new List<HubSyncInfo>();
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT region_id, stamp, pages, order_count FROM hub_sync ORDER BY region_id;";
            using var r = c.ExecuteReader();
            while (r.Read()) syncs.Add(new HubSyncInfo(r.GetInt32(0), r.GetInt64(1), r.GetInt32(2), r.GetInt32(3)));
        }

        var tokens = new List<AuthTokenRecord>();
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT character_id, character_name, scopes, protected_refresh_token, access_token, expires_at, needs_relogin FROM auth_tokens ORDER BY character_id;";
            using var r = c.ExecuteReader();
            while (r.Read())
                tokens.Add(new AuthTokenRecord(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetInt32(6) != 0));
        }

        return new DatabaseStats(
            DbPath,
            previousCheck ?? QuickCheck(),
            GetSdeMeta("build_number", "未导入"),
            Count("sde_types"),
            Count("sde_groups"),
            Count("market_prices"),
            Count("hub_orders"),
            Count("market_history"),
            syncs,
            tokens);
    }

    public void Dispose() => SqliteConnection.ClearAllPools();
}
