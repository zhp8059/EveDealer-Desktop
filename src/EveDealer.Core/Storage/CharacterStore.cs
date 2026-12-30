using EveDealer.Core.Models;
using EveDealer.Core.Auth;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace EveDealer.Core.Storage;

/// <summary>
/// 阶段 2 角色、资产、蓝图、工业任务、个人订单与财富快照数据访问层（共用 dealer.db，纯 .NET 9 零 WPF 依赖）。
/// </summary>
public sealed partial class CharacterStore
{
    private readonly DealerDb _db;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(long Owner,string Module),SemaphoreSlim> _readLocks=new();

    internal HashSet<string> GrantedScopes(long characterId)=>
        (_db.ListPilots(signedInOnly:true).FirstOrDefault(p=>p.CharacterId==characterId).Scopes??"")
            .Split(' ',StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    // Different screens can request the same snapshot. Serialize its fetch and commit, not unrelated modules.
    internal async Task<T> RefreshAsync<T>(long owner,string module,Func<Task<T>> read,CancellationToken ct)
    {
        var gate=_readLocks.GetOrAdd((owner,module),static _=>new SemaphoreSlim(1,1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try {return await read().ConfigureAwait(false);}
        finally {gate.Release();}
    }

    private static readonly JsonSerializerOptions SnapshotJson=new(){IncludeFields=true,IgnoreReadOnlyProperties=true};

    public void SaveModule<T>(long pilot,long corp,string module,T data,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var payload=TokenProtector.Protect(JsonSerializer.Serialize(data,SnapshotJson));
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            INSERT INTO module_snapshots(pilot,corp,module,payload)
            SELECT $id,$corp,$module,$payload FROM auth_tokens t LEFT JOIN characters c USING(character_id)
            WHERE t.character_id=$id AND t.needs_relogin=0 AND ($corp=0 OR c.corporation_id=$corp)
            ON CONFLICT(pilot,corp,module) DO UPDATE SET payload=excluded.payload;
            """;
        cmd.Parameters.AddWithValue("$id",pilot);
        cmd.Parameters.AddWithValue("$corp",corp);
        cmd.Parameters.AddWithValue("$module",module);
        cmd.Parameters.AddWithValue("$payload",payload);
        ct.ThrowIfCancellationRequested();
        if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("角色授权或军团已变更，请重新选择。");
    }

    public T? ReadModule<T>(long pilot,long corp,string module) where T:class
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT m.payload FROM module_snapshots m JOIN auth_tokens t ON t.character_id=m.pilot
            LEFT JOIN characters c ON c.character_id=m.pilot
            WHERE m.pilot=$id AND m.corp=$corp AND m.module=$module AND t.needs_relogin=0
              AND (m.corp=0 OR c.corporation_id=m.corp);
            """;
        cmd.Parameters.AddWithValue("$id",pilot);
        cmd.Parameters.AddWithValue("$corp",corp);
        cmd.Parameters.AddWithValue("$module",module);
        if(cmd.ExecuteScalar() is not string payload)return null;
        try { return JsonSerializer.Deserialize<T>(TokenProtector.Unprotect(payload),SnapshotJson); }
        catch(Exception ex) when(ex is System.Security.Cryptography.CryptographicException or FormatException or JsonException)
        {
            System.Diagnostics.Trace.WriteLine("本地模块快照不可用 "+module);
            return null;
        }
    }

    public void ForgetModule(long pilot,long corp,string module)
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="DELETE FROM module_snapshots WHERE pilot=$id AND corp=$corp AND (module=$module OR instr(module,$module||'/')=1)";
        cmd.Parameters.AddWithValue("$id",pilot);
        cmd.Parameters.AddWithValue("$corp",corp);
        cmd.Parameters.AddWithValue("$module",module);
        cmd.ExecuteNonQuery();
    }

    public CharacterStore(DealerDb db)
    {
        _db = db;
        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS plex_members (
                pilot INTEGER PRIMARY KEY, label TEXT NOT NULL COLLATE NOCASE,
                confirmed_qty INTEGER);
            CREATE TABLE IF NOT EXISTS blueprint_stock_scope (
                pilot INTEGER PRIMARY KEY, scope TEXT NOT NULL, site INTEGER);
            CREATE TABLE IF NOT EXISTS stock_receipts (
                owner INTEGER, kind TEXT, expires INTEGER, incomplete INTEGER NOT NULL, viewer INTEGER,
                PRIMARY KEY(owner,kind));
            CREATE TABLE IF NOT EXISTS snapshot_times (
                pilot INTEGER NOT NULL, module TEXT NOT NULL, stamp INTEGER NOT NULL,
                PRIMARY KEY(pilot,module));
            CREATE TABLE IF NOT EXISTS characters (
                character_id     INTEGER PRIMARY KEY,
                name             TEXT    NOT NULL,
                corporation_id   INTEGER NOT NULL DEFAULT 0,
                corporation_name TEXT    NOT NULL DEFAULT '',
                alliance_id      INTEGER NOT NULL DEFAULT 0,
                wallet_balance   REAL    NOT NULL DEFAULT 0,
                roles_json       TEXT    NOT NULL DEFAULT '[]',
                solar_system_id  INTEGER NOT NULL DEFAULT 0,
                station_id       INTEGER NOT NULL DEFAULT 0,
                updated_at       INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS module_snapshots (
                pilot INTEGER NOT NULL, corp INTEGER NOT NULL, module TEXT NOT NULL, payload TEXT NOT NULL,
                PRIMARY KEY(pilot,corp,module));
            CREATE TRIGGER IF NOT EXISTS drop_removed_snapshots AFTER DELETE ON auth_tokens
                BEGIN DELETE FROM module_snapshots WHERE pilot=OLD.character_id; END;
            CREATE TRIGGER IF NOT EXISTS drop_revoked_snapshots AFTER UPDATE ON auth_tokens
                WHEN NEW.needs_relogin<>0 OR NEW.scopes<>OLD.scopes
                BEGIN DELETE FROM module_snapshots WHERE pilot=OLD.character_id; END;
            CREATE TRIGGER IF NOT EXISTS drop_old_corp_snapshots AFTER UPDATE OF corporation_id ON characters
                WHEN NEW.corporation_id<>OLD.corporation_id
                BEGIN DELETE FROM module_snapshots WHERE pilot=OLD.character_id AND corp<>0; END;

            CREATE TABLE IF NOT EXISTS corp_hangars (
                corporation_id INTEGER NOT NULL, division INTEGER NOT NULL, viewer INTEGER NOT NULL, name TEXT NOT NULL,
                PRIMARY KEY(corporation_id,division));
            CREATE TABLE IF NOT EXISTS character_skills (
                character_id        INTEGER NOT NULL,
                skill_id            INTEGER NOT NULL,
                active_skill_level  INTEGER NOT NULL,
                trained_skill_level INTEGER NOT NULL,
                skillpoints         INTEGER NOT NULL,
                PRIMARY KEY (character_id, skill_id)
            );

            CREATE TABLE IF NOT EXISTS assets (
                owner_id          INTEGER NOT NULL,
                owner_type        TEXT    NOT NULL,
                item_id           INTEGER NOT NULL,
                type_id           INTEGER NOT NULL,
                location_id       INTEGER NOT NULL,
                location_type     TEXT    NOT NULL,
                location_flag     TEXT    NOT NULL,
                quantity          INTEGER NOT NULL,
                is_singleton      INTEGER NOT NULL,
                is_blueprint_copy INTEGER NOT NULL,
                PRIMARY KEY (owner_id, owner_type, item_id)
            );
            CREATE INDEX IF NOT EXISTS idx_assets_owner_type ON assets (owner_id, owner_type, type_id);
            CREATE INDEX IF NOT EXISTS idx_plex_assets ON assets(owner_id,item_id) WHERE type_id=44992 AND owner_type='character';
            CREATE INDEX IF NOT EXISTS idx_assets_loc ON assets (owner_id, owner_type, location_id);

            CREATE TABLE IF NOT EXISTS blueprints (
                owner_id            INTEGER NOT NULL,
                owner_type          TEXT    NOT NULL,
                item_id             INTEGER NOT NULL,
                type_id             INTEGER NOT NULL,
                location_id         INTEGER NOT NULL,
                location_flag       TEXT    NOT NULL,
                quantity            INTEGER NOT NULL,
                time_efficiency     INTEGER NOT NULL,
                material_efficiency INTEGER NOT NULL,
                runs                INTEGER NOT NULL,
                PRIMARY KEY (owner_id, owner_type, item_id)
            );

            CREATE TABLE IF NOT EXISTS industry_jobs (
                owner_id          INTEGER NOT NULL,
                owner_type        TEXT    NOT NULL,
                job_id            INTEGER NOT NULL,
                installer_id      INTEGER NOT NULL,
                facility_id       INTEGER NOT NULL,
                station_id        INTEGER NOT NULL,
                activity_id       INTEGER NOT NULL,
                blueprint_id      INTEGER NOT NULL,
                blueprint_type_id INTEGER NOT NULL,
                product_type_id   INTEGER,
                runs              INTEGER NOT NULL,
                cost              REAL    NOT NULL,
                status            TEXT    NOT NULL,
                duration          INTEGER NOT NULL,
                start_date        TEXT    NOT NULL,
                end_date          TEXT    NOT NULL,
                PRIMARY KEY (owner_id, owner_type, job_id)
            );

            CREATE TABLE IF NOT EXISTS character_orders (
                character_id   INTEGER NOT NULL,
                order_id       INTEGER NOT NULL,
                type_id        INTEGER NOT NULL,
                region_id      INTEGER NOT NULL,
                location_id    INTEGER NOT NULL,
                is_buy         INTEGER NOT NULL,
                is_corporation INTEGER NOT NULL,
                price          REAL    NOT NULL,
                volume_total   INTEGER NOT NULL,
                volume_remain  INTEGER NOT NULL,
                min_volume     INTEGER NOT NULL,
                issued         TEXT    NOT NULL,
                duration       INTEGER NOT NULL,
                state          TEXT    NOT NULL,
                PRIMARY KEY (character_id, order_id)
            );

            CREATE TABLE IF NOT EXISTS wealth_snapshots (
                character_id  INTEGER NOT NULL,
                date_utc      TEXT    NOT NULL,
                wallet        REAL    NOT NULL,
                assets_value  REAL    NOT NULL,
                orders_escrow REAL    NOT NULL,
                orders_sell   REAL    NOT NULL,
                total_wealth  REAL    NOT NULL,
                missing_prices INTEGER NOT NULL DEFAULT 0,
                wallet_known INTEGER NOT NULL DEFAULT 1,
                PRIMARY KEY (character_id, date_utc)
            );

            CREATE TABLE IF NOT EXISTS universe_names (
                id       INTEGER PRIMARY KEY,
                name     TEXT NOT NULL,
                category TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
        using(var migration=conn.BeginTransaction())
        {
            cmd.Transaction=migration;
            cmd.CommandText="SELECT count(*) FROM pragma_table_info('character_orders') WHERE name='order_range'";
            if(Convert.ToInt32(cmd.ExecuteScalar())==0)
            {
                cmd.CommandText="ALTER TABLE character_orders ADD COLUMN order_range TEXT NOT NULL DEFAULT ''";
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText="SELECT count(*) FROM pragma_table_info('industry_jobs') WHERE name='cost_known'";
            if(Convert.ToInt32(cmd.ExecuteScalar())==0)
            {
                cmd.CommandText="""
                    ALTER TABLE industry_jobs ADD COLUMN cost_known INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE industry_jobs ADD COLUMN licensed_runs INTEGER;
                    ALTER TABLE industry_jobs ADD COLUMN successful_runs INTEGER;
                    UPDATE industry_jobs SET cost_known=1 WHERE cost>0;
                    """;
                cmd.ExecuteNonQuery();
            }
            migration.Commit();
            cmd.Transaction=null;
        }
        cmd.CommandText = "SELECT count(*) FROM pragma_table_info('wealth_snapshots') WHERE name='missing_prices'";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
        {
            using var tx = conn.BeginTransaction();
            cmd.Transaction = tx;
            cmd.CommandText = """
                ALTER TABLE wealth_snapshots ADD COLUMN missing_prices INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE wealth_snapshots ADD COLUMN wallet_known INTEGER NOT NULL DEFAULT 1;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    internal event Action<long,long>? AffiliationSaved;
    public void UpsertCharacter(CharacterProfileRecord rec, bool walletSynced = false, bool walletFailed = false)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO characters (
                character_id, name, corporation_id, corporation_name, alliance_id,
                wallet_balance, roles_json, solar_system_id, station_id, updated_at
            ) VALUES (
                $cid, $name, $corpId, $corpName, $allyId,
                $wallet, $roles, $sysId, $staId, $ts
            )
            ON CONFLICT(character_id) DO UPDATE SET
                name = excluded.name,
                corporation_id = excluded.corporation_id,
                corporation_name = excluded.corporation_name,
                alliance_id = excluded.alliance_id,
                wallet_balance = excluded.wallet_balance,
                roles_json = excluded.roles_json,
                solar_system_id = excluded.solar_system_id,
                station_id = excluded.station_id,
                updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$cid", rec.CharacterId);
        cmd.Parameters.AddWithValue("$name", rec.Name);
        cmd.Parameters.AddWithValue("$corpId", rec.CorporationId);
        cmd.Parameters.AddWithValue("$corpName", rec.CorporationName);
        cmd.Parameters.AddWithValue("$allyId", rec.AllianceId);
        cmd.Parameters.AddWithValue("$wallet", rec.WalletBalance);
        cmd.Parameters.AddWithValue("$roles", rec.RolesJson);
        cmd.Parameters.AddWithValue("$sysId", rec.SolarSystemId);
        cmd.Parameters.AddWithValue("$staId", rec.StationId);
        cmd.Parameters.AddWithValue("$ts", rec.UpdatedAtUnix);
        cmd.ExecuteNonQuery();
        if (walletSynced)
        {
            Stamp(tx, rec.CharacterId, "wallet");
            cmd.CommandText="DELETE FROM snapshot_times WHERE pilot=$cid AND module='wallet.failed'";
            cmd.ExecuteNonQuery();
        }
        else if(walletFailed) Stamp(tx,rec.CharacterId,"wallet.failed");
        tx.Commit();
        AffiliationSaved?.Invoke(rec.CharacterId,rec.CorporationId);
    }

    public IReadOnlyList<CharacterProfileRecord> ListCharacters(long? characterId = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT character_id, name, corporation_id, corporation_name, alliance_id, wallet_balance, roles_json, solar_system_id, station_id, updated_at FROM characters " +
            (characterId.HasValue ? "WHERE character_id=$id" : "ORDER BY character_id");
        if (characterId.HasValue) cmd.Parameters.AddWithValue("$id",characterId.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<CharacterProfileRecord>();
        while (r.Read())
        {
            list.Add(new CharacterProfileRecord(
                r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetInt64(4),
                r.GetDouble(5), r.GetString(6), r.GetInt64(7), r.GetInt64(8), r.GetInt64(9)));
        }
        return list;
    }

    internal static void Stamp(SqliteTransaction tx,long pilot,string module)
    {
        using var cmd=tx.Connection!.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="INSERT OR REPLACE INTO snapshot_times VALUES ($id,$module,unixepoch());";
        if(module is "orders" or "blueprints" or "corp.assets")
            cmd.CommandText+="DELETE FROM snapshot_times WHERE pilot=$id AND module=$module||'.failed';";
        cmd.Parameters.AddWithValue("$id",pilot);
        cmd.Parameters.AddWithValue("$module",module);
        cmd.ExecuteNonQuery();
    }

    public Dictionary<long,(double Balance,long Stamp)> KnownWallets()
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT c.character_id,c.wallet_balance,s.stamp
            FROM characters c JOIN auth_tokens a USING(character_id)
            JOIN snapshot_times s ON s.pilot=c.character_id AND s.module='wallet'
            WHERE a.needs_relogin=0 AND instr(' '||a.scopes||' ',' '||$scope||' ')>0
              AND NOT EXISTS(SELECT 1 FROM snapshot_times f WHERE f.pilot=c.character_id AND f.module='wallet.failed')
            """;
        cmd.Parameters.AddWithValue("$scope",Services.PilotLedger.WalletScope);
        using var r=cmd.ExecuteReader();
        var result=new Dictionary<long,(double,long)>();
        while(r.Read())result.Add(r.GetInt64(0),(r.GetDouble(1),r.GetInt64(2)));
        return result;
    }

    public Dictionary<(long,string),long> SnapshotTimes()
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT pilot,module,stamp FROM snapshot_times";
        using var reader=cmd.ExecuteReader();
        var times=new Dictionary<(long,string),long>();
        while(reader.Read()) times[(reader.GetInt64(0),reader.GetString(1))]=reader.GetInt64(2);
        return times;
    }

    internal void MarkModuleFailure(long pilot,string module)
    {
        using var conn=_db.OpenConnection();
        using var tx=conn.BeginTransaction();
        Stamp(tx,pilot,module+".failed");
        tx.Commit();
    }

    public void MarkAssetFailure(long pilot, bool cancelled=false)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        Stamp(tx, pilot, "assets.failed");
        if(cancelled) Stamp(tx,pilot,"assets.cancelled");
        else
        {
            using var reset=conn.CreateCommand();
            reset.Transaction=tx;
            reset.CommandText="DELETE FROM snapshot_times WHERE pilot=$p AND module='assets.cancelled'";
            reset.Parameters.AddWithValue("$p",pilot);
            reset.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void SaveVault(string label, long? quantity)
    {
        label = label.Trim();
        if (label.Length is 0 or > 40 || label.Any(char.IsControl) || quantity < 0)
            throw new ArgumentException("请输入 1–40 字的账号标签与非负整数。");
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = quantity.HasValue
            ? "INSERT OR REPLACE INTO manual_vault VALUES($label,$qty,unixepoch())"
            : "DELETE FROM manual_vault WHERE label=$label";
        cmd.Parameters.AddWithValue("$label",label);
        if (quantity.HasValue) cmd.Parameters.AddWithValue("$qty",quantity.Value);
        using var tx=conn.BeginTransaction();
        cmd.Transaction=tx;
        cmd.ExecuteNonQuery();
        cmd.CommandText="""
            UPDATE plex_members SET confirmed_qty=CASE WHEN EXISTS
                (SELECT 1 FROM snapshot_times WHERE pilot=plex_members.pilot AND module='assets')
                AND NOT EXISTS (SELECT 1 FROM snapshot_times WHERE pilot=plex_members.pilot AND module='assets.failed')
                THEN (SELECT coalesce(sum(quantity),0) FROM assets WHERE owner_id=plex_members.pilot
                    AND owner_type='character' AND type_id=44992 AND quantity>0) END
            WHERE label=$label;
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public List<(string Label,long Qty,long Stamp)> Vaults()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT label,qty,stamp FROM manual_vault ORDER BY label";
        using var reader = cmd.ExecuteReader();
        var rows = new List<(string,long,long)>();
        while (reader.Read()) rows.Add((reader.GetString(0),reader.GetInt64(1),reader.GetInt64(2)));
        return rows;
    }

    public void ReplaceSkills(long characterId, IReadOnlyList<CharacterSkillRow> rows)
    {
        if(characterId<=0 || rows.Any(row=>row.CharacterId!=characterId))
            throw new InvalidDataException("角色归属不符，保留原快照");
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM character_skills WHERE character_id = $cid;";
            del.Parameters.AddWithValue("$cid", characterId);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO character_skills (character_id, skill_id, active_skill_level, trained_skill_level, skillpoints) VALUES ($cid, $sid, $act, $trn, $sp);";
            var pCid = ins.Parameters.Add("$cid", SqliteType.Integer);
            var pSid = ins.Parameters.Add("$sid", SqliteType.Integer);
            var pAct = ins.Parameters.Add("$act", SqliteType.Integer);
            var pTrn = ins.Parameters.Add("$trn", SqliteType.Integer);
            var pSp = ins.Parameters.Add("$sp", SqliteType.Integer);
            pCid.Value = characterId;
            foreach (var r in rows)
            {
                pSid.Value = r.SkillId;
                pAct.Value = r.ActiveLevel;
                pTrn.Value = r.TrainedLevel;
                pSp.Value = r.SkillPoints;
                ins.ExecuteNonQuery();
            }
        }
        Stamp(tx,characterId,"skills");
        tx.Commit();
    }

    public IReadOnlyList<CharacterSkillRow> GetSkills(long? characterId=null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT character_id, skill_id, active_skill_level, trained_skill_level, skillpoints FROM character_skills";
        if(characterId is long id)
        {
            cmd.CommandText+=" WHERE character_id = $cid ORDER BY skill_id";
            cmd.Parameters.AddWithValue("$cid",id);
        }
        using var r = cmd.ExecuteReader();
        var list = new List<CharacterSkillRow>();
        while (r.Read())
            list.Add(new CharacterSkillRow(r.GetInt64(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt64(4)));
        return list;
    }

    public void ReplaceAssets(long ownerId, string ownerType, IReadOnlyList<AssetRow> rows, long? expires=null, bool incomplete=false, long? viewer=null)
    {
        if(ownerId<=0 || rows.Any(row=>row.OwnerId!=ownerId || row.OwnerType!=ownerType))
            throw new InvalidDataException("记录归属不符，保留原快照");
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        if (!SameAssets(tx, ownerId, ownerType, rows))
            WriteAssets(tx, ownerId, ownerType, rows);
        if(ownerType=="character")
        {
            Stamp(tx,ownerId,"assets");
            using var clear = conn.CreateCommand();
            clear.Transaction = tx;
            clear.CommandText = """
                DELETE FROM snapshot_times WHERE pilot=$id AND module IN ('assets.failed','assets.cancelled');
                UPDATE plex_members SET confirmed_qty=NULL WHERE pilot=$id
                    AND confirmed_qty<>(SELECT coalesce(sum(quantity),0) FROM assets WHERE owner_id=$id
                        AND owner_type='character' AND type_id=44992 AND quantity>0);
                """;
            clear.Parameters.AddWithValue("$id",ownerId);
            clear.ExecuteNonQuery();
        }
        if(ownerType=="corporation") Stamp(tx,ownerId,"corp.assets");
        using var receipt=conn.CreateCommand();
        receipt.Transaction=tx;
        receipt.CommandText="INSERT OR REPLACE INTO stock_receipts VALUES($owner,$kind,$expires,$incomplete,$viewer)";
        receipt.Parameters.AddWithValue("$owner",ownerId);
        receipt.Parameters.AddWithValue("$kind",ownerType);
        receipt.Parameters.AddWithValue("$expires",(object?)expires??DBNull.Value);
        receipt.Parameters.AddWithValue("$incomplete",incomplete);
        receipt.Parameters.AddWithValue("$viewer",(object?)viewer??DBNull.Value);
        receipt.ExecuteNonQuery();
        tx.Commit();
    }

    // Compare raw rows inside the write transaction. GetAssets hides old PLEX and derives copy flags.
    private static bool SameAssets(SqliteTransaction tx, long ownerId, string ownerType, IReadOnlyList<AssetRow> rows)
    {
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT item_id,type_id,location_id,quantity,is_singleton,is_blueprint_copy,
                   NULLIF(location_type,'station'),NULLIF(location_flag,'Hangar')
            FROM assets WHERE owner_id=$id AND owner_type=$kind ORDER BY item_id;
            """;
        cmd.Parameters.AddWithValue("$id",ownerId);
        cmd.Parameters.AddWithValue("$kind",ownerType);
        using var reader = cmd.ExecuteReader();
        Dictionary<long,AssetRow>? byId = null;
        int count = 0;
        while (reader.Read())
        {
            if (count == rows.Count) return false;
            var item = rows[count++];
            var id = reader.GetInt64(0);
            if (item.ItemId != id)
            {
                byId ??= rows.ToDictionary(row => row.ItemId);
                if (!byId.TryGetValue(id,out item)) return false;
            }
            if (reader.GetInt64(1) != item.TypeId || reader.GetInt64(2) != item.LocationId ||
                reader.GetInt64(3) != item.Quantity || reader.GetInt64(4) != (item.IsSingleton ? 1 : 0) ||
                reader.GetInt64(5) != (item.IsBlueprintCopy ? 1 : 0) ||
                (reader.IsDBNull(6) ? "station" : reader.GetString(6)) != item.LocationType ||
                (reader.IsDBNull(7) ? "Hangar" : reader.GetString(7)) != item.LocationFlag) return false;
        }
        return count == rows.Count;
    }

    private static void WriteAssets(SqliteTransaction tx, long ownerId, string ownerType, IReadOnlyList<AssetRow> rows)
    {
        var conn = tx.Connection!;
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM assets WHERE owner_id = $oid AND owner_type = $ot;";
            del.Parameters.AddWithValue("$oid", ownerId);
            del.Parameters.AddWithValue("$ot", ownerType);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO assets (owner_id, owner_type, item_id, type_id, location_id, location_type, location_flag, quantity, is_singleton, is_blueprint_copy)
                VALUES ($oid, $ot, $iid, $tid, $loc, $ltype, $lflag, $qty, $sing, $bpc);
                """;
            var pOid = ins.Parameters.Add("$oid", SqliteType.Integer);
            var pOt = ins.Parameters.Add("$ot", SqliteType.Text);
            var pIid = ins.Parameters.Add("$iid", SqliteType.Integer);
            var pTid = ins.Parameters.Add("$tid", SqliteType.Integer);
            var pLoc = ins.Parameters.Add("$loc", SqliteType.Integer);
            var pLtype = ins.Parameters.Add("$ltype", SqliteType.Text);
            var pLflag = ins.Parameters.Add("$lflag", SqliteType.Text);
            var pQty = ins.Parameters.Add("$qty", SqliteType.Integer);
            var pSing = ins.Parameters.Add("$sing", SqliteType.Integer);
            var pBpc = ins.Parameters.Add("$bpc", SqliteType.Integer);
            pOid.Value = ownerId;
            pOt.Value = ownerType;
            foreach (var r in rows)
            {
                pIid.Value = r.ItemId;
                pTid.Value = r.TypeId;
                pLoc.Value = r.LocationId;
                pLtype.Value = r.LocationType;
                pLflag.Value = r.LocationFlag;
                pQty.Value = r.Quantity;
                pSing.Value = r.IsSingleton ? 1 : 0;
                pBpc.Value = r.IsBlueprintCopy ? 1 : 0;
                ins.ExecuteNonQuery();
            }
        }
    }

    public Dictionary<int,long> ProductionStock(long? owner,string? type,long? site)
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText=EveDealer.Core.Services.MainScheduleSnapshotLoader.StockSql;
        cmd.Parameters.AddWithValue("$owner",(object?)owner??DBNull.Value);
        cmd.Parameters.AddWithValue("$type",(object?)type??DBNull.Value);
        cmd.Parameters.AddWithValue("$site",(object?)site??DBNull.Value);
        using var reader=cmd.ExecuteReader();
        var result=new Dictionary<int,long>();
        while(reader.Read())
        {
            int id=reader.GetInt32(0);
            result[id]=checked(result.GetValueOrDefault(id)+reader.GetInt64(2));
        }
        return result;
    }

    public IReadOnlyList<AssetRow> GetAssets(long? ownerId = null, string? ownerType = null, bool containersOnly = false)
    {
        using var conn = _db.OpenConnection();
        return ReadAssets(conn,null,ownerId,ownerType,containersOnly);
    }

    public sealed record AssetStamp(long OwnerId,string Kind,long Updated,bool Failed,bool Cancelled,bool Incomplete);

    // Read quantities and their sync status in one SQLite snapshot, including successful empty results.
    public (IReadOnlyList<AssetRow> Rows,List<AssetStamp> Stamps) GetAssetSnapshot(long? ownerId=null,string? ownerType=null)
    {
        using var conn=_db.OpenConnection();
        using var tx=conn.BeginTransaction(deferred:true);
        var rows=ReadAssets(conn,tx,ownerId,ownerType,false);
        using var cmd=conn.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            WITH times AS (
                SELECT pilot, CASE WHEN module LIKE 'corp.%' THEN 'corporation' ELSE 'character' END kind,
                    max(CASE WHEN module IN ('assets','corp.assets') THEN stamp ELSE 0 END) updated,
                    max(module IN ('assets.failed','corp.assets.failed')) failed,
                    max(module='assets.cancelled') cancelled
                FROM snapshot_times
                WHERE module IN ('assets','corp.assets','assets.failed','assets.cancelled','corp.assets.failed')
                    AND ($id IS NULL OR pilot=$id)
                GROUP BY pilot,2
            )
            SELECT t.pilot,t.kind,t.updated,t.failed,t.cancelled,coalesce(r.incomplete,0)
            FROM times t LEFT JOIN stock_receipts r ON r.owner=t.pilot AND r.kind=t.kind
            WHERE $kind IS NULL OR t.kind=$kind
            """;
        cmd.Parameters.AddWithValue("$id",(object?)ownerId??DBNull.Value);
        cmd.Parameters.AddWithValue("$kind",(object?)ownerType??DBNull.Value);
        var stamps=new List<AssetStamp>();
        using var r=cmd.ExecuteReader();
        while(r.Read())stamps.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetBoolean(3),r.GetBoolean(4),r.GetBoolean(5)));
        return (rows,stamps);
    }

    private static IReadOnlyList<AssetRow> ReadAssets(SqliteConnection conn,SqliteTransaction? tx,long? ownerId,string? ownerType,bool containersOnly)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction=tx;
        var sql = """
            SELECT owner_id,NULLIF(owner_type,'character'),item_id,type_id,a.location_id,
                   NULLIF(a.location_type,'station'),NULLIF(a.location_flag,'Hangar'),
                   a.quantity,a.is_singleton,a.is_blueprint_copy OR COALESCE(b.quantity=-2 OR b.runs>=0,0),
                   b.item_id IS NOT NULL
            FROM assets a LEFT JOIN blueprints b USING(owner_id,owner_type,item_id,type_id)
            WHERE a.type_id<>29668
            """;
        if (ownerId.HasValue) { sql += " AND owner_id = $oid"; cmd.Parameters.AddWithValue("$oid", ownerId.Value); }
        if (!string.IsNullOrEmpty(ownerType)) { sql += " AND owner_type = $ot"; cmd.Parameters.AddWithValue("$ot", ownerType); }
        if (containersOnly)
            sql += " AND a.item_id IN (SELECT location_id FROM assets WHERE type_id<>29668 UNION ALL SELECT location_id FROM blueprints)";
        else
            sql += " ORDER BY type_id, item_id;";
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<AssetRow>();
        // Reuse low-cardinality ESI tags only for the lifetime of this snapshot.
        var tags = new HashSet<string>(StringComparer.Ordinal);
        string Tag(int ordinal,string common)
        {
            // These columns are NOT NULL. NULLIF avoids decoding the common UTF-8 strings for every row.
            if (r.IsDBNull(ordinal)) return common;
            var value = r.GetString(ordinal);
            if (tags.TryGetValue(value,out var known)) return known;
            tags.Add(value);
            return value;
        }
        while (r.Read())
            list.Add(new AssetRow(r.GetInt64(0), Tag(1,"character"), r.GetInt64(2), r.GetInt32(3), r.GetInt64(4), Tag(5,"station"), Tag(6,"Hangar"), r.GetInt64(7), r.GetInt32(8) != 0, r.GetInt32(9) != 0) { HasBlueprintDetails = r.GetInt32(10) != 0 });
        return list;
    }

    public void ReplaceBlueprints(long ownerId, string ownerType, IReadOnlyList<BlueprintInstanceRow> rows)
    {
        if(ownerId<=0 || rows.Any(row=>row.OwnerId!=ownerId || row.OwnerType!=ownerType))
            throw new InvalidDataException("记录归属不符，保留原快照");
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM blueprints WHERE owner_id = $oid AND owner_type = $ot;";
            del.Parameters.AddWithValue("$oid", ownerId);
            del.Parameters.AddWithValue("$ot", ownerType);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO blueprints (owner_id, owner_type, item_id, type_id, location_id, location_flag, quantity, time_efficiency, material_efficiency, runs)
                VALUES ($oid, $ot, $iid, $tid, $loc, $flag, $qty, $te, $me, $runs);
                """;
            var pOid = ins.Parameters.Add("$oid", SqliteType.Integer);
            var pOt = ins.Parameters.Add("$ot", SqliteType.Text);
            var pIid = ins.Parameters.Add("$iid", SqliteType.Integer);
            var pTid = ins.Parameters.Add("$tid", SqliteType.Integer);
            var pLoc = ins.Parameters.Add("$loc", SqliteType.Integer);
            var pFlag = ins.Parameters.Add("$flag", SqliteType.Text);
            var pQty = ins.Parameters.Add("$qty", SqliteType.Integer);
            var pTe = ins.Parameters.Add("$te", SqliteType.Integer);
            var pMe = ins.Parameters.Add("$me", SqliteType.Integer);
            var pRuns = ins.Parameters.Add("$runs", SqliteType.Integer);
            pOid.Value = ownerId;
            pOt.Value = ownerType;
            foreach (var r in rows)
            {
                pIid.Value = r.ItemId;
                pTid.Value = r.TypeId;
                pLoc.Value = r.LocationId;
                pFlag.Value = r.LocationFlag;
                pQty.Value = r.Quantity;
                pTe.Value = r.TimeEfficiency;
                pMe.Value = r.MaterialEfficiency;
                pRuns.Value = r.Runs;
                ins.ExecuteNonQuery();
            }
        }
        if(ownerType=="character") Stamp(tx,ownerId,"blueprints");
        if(ownerType=="corporation") Stamp(tx,ownerId,"corp.blueprints");
        tx.Commit();
    }

    public IReadOnlyList<BlueprintInstanceRow> GetBlueprints(long? ownerId = null, string? ownerType = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = "SELECT owner_id, owner_type, item_id, type_id, location_id, location_flag, quantity, time_efficiency, material_efficiency, runs FROM blueprints WHERE 1=1";
        if (ownerId.HasValue) { sql += " AND owner_id = $oid"; cmd.Parameters.AddWithValue("$oid", ownerId.Value); }
        if (!string.IsNullOrEmpty(ownerType)) { sql += " AND owner_type = $ot"; cmd.Parameters.AddWithValue("$ot", ownerType); }
        sql += " ORDER BY type_id, item_id;";
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<BlueprintInstanceRow>();
        while (r.Read())
            list.Add(new BlueprintInstanceRow(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt32(3), r.GetInt64(4), r.GetString(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9)));
        return list;
    }

    public void ReplaceIndustryJobs(long ownerId, string ownerType, IReadOnlyList<IndustryJobRow> rows,bool merge=false)
    {
        if(ownerId<=0 || rows.Any(row=>row.OwnerId!=ownerId || row.OwnerType!=ownerType))
            throw new InvalidDataException("记录归属不符，保留原快照");
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        // ESI returns a moving history window. Older rows must survive successful refreshes.
        if(merge)
        {
            using var missing=conn.CreateCommand();
            missing.Transaction=tx;
            missing.CommandText="""
                UPDATE industry_jobs SET status='unconfirmed'
                WHERE owner_id=$id AND owner_type=$type AND status IN ('active','ready','paused')
                AND job_id NOT IN (SELECT value FROM json_each($ids))
                """;
            missing.Parameters.AddWithValue("$id",ownerId);
            missing.Parameters.AddWithValue("$type",ownerType);
            missing.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(rows.Select(j=>j.JobId)));
            missing.ExecuteNonQuery();
        }
        if(!merge)
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM industry_jobs WHERE owner_id = $oid AND owner_type = $ot;";
            del.Parameters.AddWithValue("$oid", ownerId);
            del.Parameters.AddWithValue("$ot", ownerType);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO industry_jobs (
                    owner_id, owner_type, job_id, installer_id, facility_id, station_id,
                    activity_id, blueprint_id, blueprint_type_id, product_type_id,
                    runs, cost, status, duration, start_date, end_date, cost_known, licensed_runs, successful_runs
                ) VALUES (
                    $oid, $ot, $jid, $inst, $fac, $sta,
                    $act, $bpid, $bptid, $ptid,
                    $runs, $cost, $st, $dur, $sd, $ed, $known, $licensed, $successful
                ) ON CONFLICT(owner_id, owner_type, job_id) DO UPDATE SET
                    cost_known=excluded.cost_known,licensed_runs=excluded.licensed_runs,successful_runs=excluded.successful_runs,
                    status=excluded.status,end_date=excluded.end_date, start_date=excluded.start_date,
                    duration=excluded.duration,cost=excluded.cost,product_type_id=excluded.product_type_id,
                    runs=excluded.runs, installer_id=excluded.installer_id,facility_id=excluded.facility_id,
                    station_id=excluded.station_id,activity_id=excluded.activity_id,
                    blueprint_id=excluded.blueprint_id,blueprint_type_id=excluded.blueprint_type_id
                WHERE (cost_known,licensed_runs,successful_runs,status,end_date,start_date,duration,cost,product_type_id,runs,installer_id,facility_id,station_id,activity_id,blueprint_id,blueprint_type_id)
                    IS NOT (excluded.cost_known,excluded.licensed_runs,excluded.successful_runs,excluded.status,excluded.end_date,excluded.start_date,excluded.duration,excluded.cost,excluded.product_type_id,excluded.runs,
                    excluded.installer_id,excluded.facility_id,excluded.station_id,excluded.activity_id,excluded.blueprint_id,excluded.blueprint_type_id);
                """;
            var pOid = ins.Parameters.Add("$oid", SqliteType.Integer);
            var pOt = ins.Parameters.Add("$ot", SqliteType.Text);
            var pJid = ins.Parameters.Add("$jid", SqliteType.Integer);
            var pInst = ins.Parameters.Add("$inst", SqliteType.Integer);
            var pFac = ins.Parameters.Add("$fac", SqliteType.Integer);
            var pSta = ins.Parameters.Add("$sta", SqliteType.Integer);
            var pAct = ins.Parameters.Add("$act", SqliteType.Integer);
            var pBpid = ins.Parameters.Add("$bpid", SqliteType.Integer);
            var pBptid = ins.Parameters.Add("$bptid", SqliteType.Integer);
            var pPtid = ins.Parameters.Add("$ptid", SqliteType.Integer);
            var pRuns = ins.Parameters.Add("$runs", SqliteType.Integer);
            var pCost = ins.Parameters.Add("$cost", SqliteType.Real);
            var pSt = ins.Parameters.Add("$st", SqliteType.Text);
            var pDur = ins.Parameters.Add("$dur", SqliteType.Integer);
            var pSd = ins.Parameters.Add("$sd", SqliteType.Text);
            var pEd = ins.Parameters.Add("$ed", SqliteType.Text);
            var known=ins.Parameters.Add("$known",SqliteType.Integer);
            var licensed=ins.Parameters.Add("$licensed",SqliteType.Integer);
            var successful=ins.Parameters.Add("$successful",SqliteType.Integer);
            pOid.Value = ownerId;
            pOt.Value = ownerType;
            foreach (var r in rows)
            {
                pJid.Value = r.JobId;
                pInst.Value = r.InstallerId;
                pFac.Value = r.FacilityId;
                pSta.Value = r.StationId;
                pAct.Value = r.ActivityId;
                pBpid.Value = r.BlueprintId;
                pBptid.Value = r.BlueprintTypeId;
                pPtid.Value = r.ProductTypeId.HasValue ? r.ProductTypeId.Value : DBNull.Value;
                pRuns.Value = r.Runs;
                pCost.Value = r.Cost;
                pSt.Value = r.Status;
                pDur.Value = r.DurationSeconds;
                pSd.Value = r.StartDate;
                pEd.Value = r.EndDate;
                known.Value=r.CostKnown;
                licensed.Value=(object?)r.LicensedRuns??DBNull.Value;
                successful.Value=(object?)r.SuccessfulRuns??DBNull.Value;
                ins.ExecuteNonQuery();
            }
        }
        if(ownerType=="character") Stamp(tx,ownerId,"jobs");
        if(ownerType=="corporation") Stamp(tx,ownerId,"corp.jobs");
        tx.Commit();
    }

    public IReadOnlyList<IndustryJobRow> GetIndustryJobs(long? ownerId = null, string? ownerType = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = "SELECT owner_id, owner_type, job_id, installer_id, facility_id, station_id, activity_id, blueprint_id, blueprint_type_id, product_type_id, runs, cost, status, duration, start_date, end_date, cost_known, licensed_runs, successful_runs FROM industry_jobs WHERE 1=1";
        if (ownerId.HasValue) { sql += " AND owner_id = $oid"; cmd.Parameters.AddWithValue("$oid", ownerId.Value); }
        if (!string.IsNullOrEmpty(ownerType)) { sql += " AND owner_type = $ot"; cmd.Parameters.AddWithValue("$ot", ownerType); }
        sql += " ORDER BY end_date DESC;";
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<IndustryJobRow>();
        while (r.Read())
            list.Add(new IndustryJobRow(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt32(6), r.GetInt64(7), r.GetInt32(8), r.IsDBNull(9) ? null : r.GetInt32(9), r.GetInt32(10), r.GetDouble(11), r.GetString(12), r.GetInt32(13), r.GetString(14), r.GetString(15)){CostKnown=r.GetBoolean(16),LicensedRuns=r.IsDBNull(17)?null:r.GetInt32(17),SuccessfulRuns=r.IsDBNull(18)?null:r.GetInt32(18)});
        return list;
    }

    public void ReplaceCharacterOrders(long characterId, bool activeOnly, IReadOnlyList<CharacterOrderRow> rows, DateTimeOffset? expires=null)
    {
        if(characterId<=0 || rows.Any(row=>row.CharacterId!=characterId))
            throw new InvalidDataException("角色归属不符，保留原快照");
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = activeOnly
                ? "DELETE FROM character_orders WHERE character_id = $cid AND state = 'active';"
                : "DELETE FROM character_orders WHERE character_id = $cid AND state != 'active';";
            del.Parameters.AddWithValue("$cid", characterId);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO character_orders (
                    character_id, order_id, type_id, region_id, location_id,
                    is_buy, is_corporation, price, volume_total, volume_remain,
                    min_volume, issued, duration, state, order_range
                ) VALUES (
                    $cid, $oid, $tid, $reg, $loc,
                    $buy, $corp, $price, $vt, $vr,
                    $min, $iss, $dur, $state, $range
                )
                ON CONFLICT(character_id, order_id) DO UPDATE SET
                    price = excluded.price,
                    volume_remain = excluded.volume_remain,
                    order_range = excluded.order_range,
                    state = excluded.state
                WHERE excluded.state='active' OR character_orders.state!='active';
                """;
            var pCid = ins.Parameters.Add("$cid", SqliteType.Integer);
            var pOid = ins.Parameters.Add("$oid", SqliteType.Integer);
            var pTid = ins.Parameters.Add("$tid", SqliteType.Integer);
            var pReg = ins.Parameters.Add("$reg", SqliteType.Integer);
            var pLoc = ins.Parameters.Add("$loc", SqliteType.Integer);
            var pBuy = ins.Parameters.Add("$buy", SqliteType.Integer);
            var pCorp = ins.Parameters.Add("$corp", SqliteType.Integer);
            var pPrice = ins.Parameters.Add("$price", SqliteType.Real);
            var pVt = ins.Parameters.Add("$vt", SqliteType.Integer);
            var pVr = ins.Parameters.Add("$vr", SqliteType.Integer);
            var pMin = ins.Parameters.Add("$min", SqliteType.Integer);
            var pIss = ins.Parameters.Add("$iss", SqliteType.Text);
            var pDur = ins.Parameters.Add("$dur", SqliteType.Integer);
            var pState = ins.Parameters.Add("$state", SqliteType.Text);
            var pRange = ins.Parameters.Add("$range", SqliteType.Text);
            pCid.Value = characterId;
            foreach (var r in rows)
            {
                pOid.Value = r.OrderId;
                pTid.Value = r.TypeId;
                pReg.Value = r.RegionId;
                pLoc.Value = r.LocationId;
                pBuy.Value = r.IsBuyOrder ? 1 : 0;
                pCorp.Value = r.IsCorporation ? 1 : 0;
                pPrice.Value = r.Price;
                pVt.Value = r.VolumeTotal;
                pVr.Value = r.VolumeRemain;
                pMin.Value = r.MinVolume;
                pIss.Value = r.Issued;
                pDur.Value = r.Duration;
                pState.Value = r.State;
                pRange.Value = r.Range;
                ins.ExecuteNonQuery();
            }
        }
        if(activeOnly)
        {
            Stamp(tx,characterId,"orders");
            using var cache=conn.CreateCommand();
            cache.Transaction=tx;
            cache.CommandText="INSERT OR REPLACE INTO snapshot_times VALUES($id,'orders.expires',$expires)";
            cache.Parameters.AddWithValue("$id",characterId);
            cache.Parameters.AddWithValue("$expires",expires?.ToUnixTimeSeconds()??0);
            cache.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<CharacterOrderRow> GetCharacterOrders(long? characterId = null, bool? activeOnly = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = "SELECT character_id, order_id, type_id, region_id, location_id, is_buy, is_corporation, price, volume_total, volume_remain, min_volume, issued, duration, state, order_range FROM character_orders WHERE 1=1";
        if (characterId.HasValue) { sql += " AND character_id = $cid"; cmd.Parameters.AddWithValue("$cid", characterId.Value); }
        if (activeOnly == true) sql += " AND state = 'active'";
        else if (activeOnly == false) sql += " AND state != 'active'";
        sql += " ORDER BY issued DESC;";
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<CharacterOrderRow>();
        while (r.Read())
            list.Add(new CharacterOrderRow(r.GetInt64(0), r.GetInt64(1), r.GetInt32(2), r.GetInt32(3), r.GetInt64(4), r.GetInt32(5) != 0, r.GetInt32(6) != 0, r.GetDouble(7), r.GetInt64(8), r.GetInt64(9), r.GetInt64(10), r.GetString(11), r.GetInt32(12), r.GetString(13)) { Range=r.GetString(14) });
        return list;
    }

    public readonly record struct InventoryValue(long OwnerId, string OwnerType, double Value, int Missing, long Plex);

    public List<InventoryValue> InventoryValues(long? characterId = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        // Aggregate in SQLite. Joining the UNION in asset_prices would materialize the full market for each pilot.
        var filter = characterId.HasValue ? "AND a.owner_type='character' AND a.owner_id=$id" : "";
        cmd.CommandText = $"""
            WITH inventory AS (
                SELECT a.owner_id, a.owner_type, a.type_id, a.quantity AS qty,
                       a.is_blueprint_copy OR COALESCE(b.quantity=-2 OR b.runs>=0,0) AS copy,
                       CASE WHEN a.type_id=44992 THEN (SELECT price FROM plex_quote WHERE type_id=44992)
                            WHEN m.average_price>0 THEN m.average_price ELSE m.adjusted_price END AS unit
                FROM assets a LEFT JOIN blueprints b USING(owner_id,owner_type,item_id,type_id)
                LEFT JOIN market_prices m ON m.type_id=a.type_id
                WHERE a.quantity>0 AND a.type_id<>29668 {filter}
            )
            SELECT owner_id, owner_type,
                   total(unit*qty) FILTER (WHERE NOT copy AND unit>0 AND unit<=1.7976931348623157e308),
                   count(*) FILTER (WHERE NOT copy AND (unit IS NULL OR unit<=0 OR unit>1.7976931348623157e308)),
                   coalesce(sum(qty) FILTER (WHERE type_id=44992 AND NOT copy),0)
            FROM inventory GROUP BY owner_id,owner_type
            """;
        if (characterId.HasValue) cmd.Parameters.AddWithValue("$id",characterId.Value);
        using var row = cmd.ExecuteReader();
        var result = new List<InventoryValue>();
        while (row.Read()) result.Add(new(row.GetInt64(0),row.GetString(1),row.GetDouble(2),row.GetInt32(3),row.GetInt64(4)));
        return result;
    }

    // Keep the public argument for existing callers. Both save paths must preserve coverage.
    public bool UpsertWealthSnapshot(WealthSnapshotRow snap, bool automatic = false)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO wealth_snapshots (character_id, date_utc, wallet, assets_value, orders_escrow, orders_sell, total_wealth, missing_prices, wallet_known)
            VALUES ($cid, $d, $w, $a, $e, $s, $t, $missing, $known)
            ON CONFLICT(character_id, date_utc) DO UPDATE SET
                wallet = excluded.wallet,
                assets_value = excluded.assets_value,
                orders_escrow = excluded.orders_escrow,
                orders_sell = excluded.orders_sell,
                total_wealth = excluded.total_wealth,
                missing_prices = excluded.missing_prices,
                wallet_known = excluded.wallet_known
            WHERE excluded.wallet_known >= wallet_known AND excluded.missing_prices <= missing_prices;
            """;
        cmd.Parameters.AddWithValue("$cid", snap.CharacterId);
        cmd.Parameters.AddWithValue("$d", snap.DateUtc);
        cmd.Parameters.AddWithValue("$w", snap.Wallet);
        cmd.Parameters.AddWithValue("$a", snap.AssetsValue);
        cmd.Parameters.AddWithValue("$e", snap.OrdersEscrow);
        cmd.Parameters.AddWithValue("$s", snap.OrdersSell);
        cmd.Parameters.AddWithValue("$t", snap.TotalWealth);
        cmd.Parameters.AddWithValue("$missing", snap.MissingPrices);
        cmd.Parameters.AddWithValue("$known", snap.WalletKnown);
        return cmd.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<WealthSnapshotRow> GetWealthSnapshots(long? characterId = null, int days = 30)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = "SELECT character_id, date_utc, wallet, assets_value, orders_escrow, orders_sell, total_wealth, missing_prices, wallet_known FROM wealth_snapshots WHERE date_utc <= date('now')";
        if (characterId.HasValue) { sql += " AND character_id = $cid"; cmd.Parameters.AddWithValue("$cid", characterId.Value); }
        if (days > 0) { sql += " AND date_utc >= date('now', $off)"; cmd.Parameters.AddWithValue("$off", $"-{days-1} days"); }
        sql += " ORDER BY date_utc ASC;";
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<WealthSnapshotRow>();
        while (r.Read())
            list.Add(new WealthSnapshotRow(r.GetInt64(0), r.GetString(1), r.GetDouble(2), r.GetDouble(3), r.GetDouble(4), r.GetDouble(5), r.GetDouble(6), r.GetInt32(7), r.GetBoolean(8)));
        return list;
    }

    public void UpsertUniverseNames(IReadOnlyList<(long Id, string Name, string Category)> entries)
    {
        if (entries.Count == 0) return;
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO universe_names (id, name, category) VALUES ($id, $n, $c)
            ON CONFLICT(id) DO UPDATE SET name = excluded.name, category = excluded.category;
            """;
        var pId = ins.Parameters.Add("$id", SqliteType.Integer);
        var pN = ins.Parameters.Add("$n", SqliteType.Text);
        var pC = ins.Parameters.Add("$c", SqliteType.Text);
        foreach (var (id, name, cat) in entries)
        {
            pId.Value = id;
            pN.Value = name;
            pC.Value = cat;
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public string GetSystemName(int id)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(NULLIF(name_zh,''),name_en) FROM sde_solar_systems WHERE system_id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        return cmd.ExecuteScalar() as string ?? $"星系 #{id}";
    }

    internal void ReplaceHangars(long corp, long viewer, Services.PilotReads.Divisions? divisions)
    {
        using var conn=_db.OpenConnection();
        using var tx=conn.BeginTransaction();
        using var cmd=conn.CreateCommand();
        cmd.Transaction=tx;
        cmd.Parameters.AddWithValue("$corp",corp);
        cmd.Parameters.AddWithValue("$viewer",viewer);
        if(divisions==null)
        {
            cmd.CommandText="DELETE FROM corp_hangars WHERE corporation_id=$corp AND viewer=$viewer";
            cmd.ExecuteNonQuery();
        }
        else
        {
            cmd.CommandText="INSERT OR REPLACE INTO corp_hangars(corporation_id,division,viewer,name) VALUES($corp,$division,$viewer,$name)";
            var number=cmd.Parameters.Add("$division",SqliteType.Integer);
            var name=cmd.Parameters.Add("$name",SqliteType.Text);
            for(int i=1;i<=7;i++)
            {
                number.Value=i;
                name.Value=divisions.HangarName(i);
                cmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    private Dictionary<(long,string),string> HangarNames()
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        // A prior viewer may have left the corporation or revoked division access.
        cmd.CommandText="""
            SELECT h.corporation_id,h.division,h.name FROM corp_hangars h
            JOIN characters c ON c.character_id=h.viewer AND c.corporation_id=h.corporation_id
            JOIN auth_tokens t ON t.character_id=h.viewer AND t.needs_relogin=0
            WHERE instr(' ' || t.scopes || ' ', $scope)>0
            """;
        cmd.Parameters.AddWithValue("$scope"," "+Services.PilotReads.Required(Services.PilotReads.Resource.Divisions)+" ");
        using var r=cmd.ExecuteReader();
        var names=new Dictionary<(long,string),string>();
        while(r.Read())names[(r.GetInt64(0),"CorpSAG"+r.GetInt32(1))]=r.GetString(2);
        return names;
    }

    public sealed record AssetPlace(string Display, string Details, string Division="");

    public Func<string,long,long,string,AssetPlace> AssetPaths(IReadOnlyList<AssetRow> assets, IEnumerable<long> extra,
        IReadOnlyDictionary<int,string>? types = null, bool concise = false)
    {
        var ids = assets.Select(a=>a.LocationId).Concat(extra).ToHashSet();
        var names = GetUniverseNames(ids);
        var containers = assets.Where(a=>ids.Contains(a.ItemId)).ToDictionary(a=>(a.OwnerType,a.OwnerId,a.ItemId));
        HashSet<long> repeated = concise ? [] : containers.Values.Where(a=>names.ContainsKey(a.ItemId))
            .GroupBy(a=>(a.OwnerType,a.OwnerId,a.LocationId,names[a.ItemId]))
            .Where(g=>g.Count()>1).SelectMany(g=>g.Select(a=>a.ItemId)).ToHashSet();
        var hangars=new Lazy<Dictionary<(long,string),string>>(HangarNames);
        var cache = new Dictionary<(string,long,long,string),AssetPlace>();
        return (kind,owner,id,flag) =>
        {
            var key=(kind,owner,id,flag);
            if (cache.TryGetValue(key,out var path)) return path;
            string Label(string slot)=>kind=="corporation" ? hangars.Value.GetValueOrDefault((owner,slot))??Hangar(slot) : Hangar(slot);
            string Detail(string slot)
            {
                var standard=Hangar(slot);
                var label=Label(slot);
                return standard==label?standard:$"{label}（{standard}）";
            }
            // Inventory and asset location keep IDs in Details. AutoFit is not a physical location.
            bool ShowSlot(string slot)=>!string.IsNullOrWhiteSpace(slot) && !(concise && slot=="AutoFit");
            var division=ShowSlot(flag)?Label(flag):"";
            var parts = new Stack<string>();
            var details = new Stack<string>();
            var seen = new HashSet<long>();
            while (containers.TryGetValue((kind,owner,id),out var parent))
            {
                if (!seen.Add(id))
                {
                    var cycle = $"容器链循环 #{id}";
                    return cache[key] = new(concise?"容器链循环":cycle,cycle,division);
                }
                var custom = names.GetValueOrDefault(id);
                var name = custom ?? (types?.GetValueOrDefault(parent.TypeId) is {Length:>0} type ? type : "容器");
                var safety = parent.LocationFlag == "AssetSafety" && parent.TypeId == 60;
                // A blueprint inside a box can repeat the outer hangar instead of its slot.
                if (ShowSlot(flag))
                {
                    details.Push(Detail(flag));
                    if (flag != "Hangar" && !(safety && flag == "AssetSafety")) parts.Push(Label(flag));
                }
                details.Push($"{name} #{id}");
                if (!safety && parent.LocationFlag != "OfficeFolder")
                    parts.Push(!concise && (custom == null || repeated.Contains(id)) ? $"{name} #{id}" : name);
                flag = parent.LocationFlag;
                if(kind=="corporation" && flag.StartsWith("CorpSAG",StringComparison.Ordinal))division=Label(flag);
                id = parent.LocationId;
            }
            if (ShowSlot(flag))
            {
                parts.Push(Label(flag));
                details.Push(Detail(flag));
            }
            var root = id<=0 ? "ESI 未提供地点" : names.GetValueOrDefault(id) ?? $"未缓存地点或容器 #{id}";
            parts.Push(concise && id>0 && !names.ContainsKey(id) ? "未缓存地点或容器" : root);
            details.Push(names.ContainsKey(id) ? $"{root} #{id}" : root);
            return cache[key] = new(string.Join(" / ",parts),string.Join(" / ",details),division);
        };
    }

    internal static string StructureName(string system,string name)
    {
        var prefix=system+" - ";
        if (name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)) name=name[prefix.Length..];
        return name.Equals(system,StringComparison.OrdinalIgnoreCase)?system:$"{system} / {name}";
    }

    public static string Hangar(string flag) => flag switch
    {
        "CorporationGoalDeliveries" => "军团目标交付", "CorpDeliveries" => "军团交付机库",
        "Hangar" => "物品机库", "Cargo" => "货柜舱", "FleetHangar" => "舰队机库",
        "ShipHangar" => "舰船机库", "Deliveries" => "交付机库", "AssetSafety" => "资产安全",
        "Unlocked" => "未锁定", "Locked" => "已锁定", "AutoFit" => "自动装配",
        "DroneBay" => "无人机挂舱", "ShipMaintenanceBay" => "舰船维护舱", "OfficeFolder" => "军团办公室",
        "SpecializedOreHold" => "矿石舱", "SpecializedFuelBay" => "燃料舱", "FighterBay" => "铁骑舰载机挂舱",
        _ when flag.StartsWith("CorpSAG") => "军团机库 " + flag[7..],
        _ => flag
    };

    public Dictionary<long, string> GetUniverseNames(IEnumerable<long> ids)
    {
        var list = ids.Distinct().ToList();
        var map = new Dictionary<long, string>();
        if (list.Count == 0) return map;
        using var conn = _db.OpenConnection();
        foreach (var chunk in list.Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
            cmd.CommandText = $"""
                SELECT id, name, category FROM universe_names WHERE id IN ({marks})
                UNION ALL SELECT id, name, 'npc' FROM sde_npc_names WHERE id IN ({marks})
                UNION ALL SELECT system_id, COALESCE(NULLIF(name_zh,''),name_en), 'system' FROM sde_solar_systems WHERE system_id IN ({marks})
                UNION ALL SELECT station_id, name, 'station' FROM sde_station_names WHERE station_id IN ({marks});
                """;
            for (var i = 0; i < chunk.Length; i++)
                cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var name = r.GetString(1);
                if (r.GetString(2)=="structure" && name.IndexOf(" / ",StringComparison.Ordinal) is int split && split>0)
                    name = StructureName(name[..split],name[(split+3)..]);
                if (!string.IsNullOrWhiteSpace(name)) map[r.GetInt64(0)] = name;
            }
        }
        return map;
    }
}
