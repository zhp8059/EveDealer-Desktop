using EveDealer.Core.Models;
using Microsoft.Data.Sqlite;

namespace EveDealer.Core.Storage;

/// <summary>
/// 阶段 4 扩展数据层（行星配方、NPC 势力/军团、自定义价格、公开合同、LP 商店报价、军团建筑/钱包/月矿）。
/// 纯 .NET 9 零 WPF 依赖，共用 dealer.db。
/// </summary>
public sealed class ExtendedStore
{
    private readonly DealerDb _db;

    public ExtendedStore(DealerDb db)
    {
        _db = db;
        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS sde_planet_schematics (
                schematic_id    INTEGER PRIMARY KEY,
                name_zh         TEXT    NOT NULL,
                name_en         TEXT    NOT NULL,
                cycle_time      INTEGER NOT NULL,
                output_type_id  INTEGER NOT NULL,
                output_quantity INTEGER NOT NULL,
                inputs_json     TEXT    NOT NULL,
                pins_json       TEXT    NOT NULL
            );

            CREATE TABLE IF NOT EXISTS sde_npc_factions (
                faction_id             INTEGER PRIMARY KEY,
                name_zh                TEXT    NOT NULL,
                name_en                TEXT    NOT NULL,
                corporation_id         INTEGER,
                militia_corporation_id INTEGER
            );

            CREATE TABLE IF NOT EXISTS sde_npc_corporations (
                corporation_id       INTEGER PRIMARY KEY,
                name_zh              TEXT    NOT NULL,
                name_en              TEXT    NOT NULL,
                faction_id           INTEGER,
                ticker               TEXT    NOT NULL,
                lp_offer_tables_json TEXT    NOT NULL,
                has_lp_store         INTEGER NOT NULL,
                deleted              INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS custom_prices (
                type_id    INTEGER PRIMARY KEY,
                name       TEXT    NOT NULL,
                price      REAL    NOT NULL,
                note       TEXT    NOT NULL DEFAULT '',
                updated_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS public_contracts (
                contract_id       INTEGER PRIMARY KEY,
                region_id         INTEGER NOT NULL,
                type              TEXT    NOT NULL,
                title             TEXT    NOT NULL,
                issuer_id         INTEGER NOT NULL,
                start_location_id INTEGER NOT NULL,
                price             REAL    NOT NULL,
                reward            REAL    NOT NULL,
                collateral        REAL    NOT NULL,
                volume            REAL    NOT NULL,
                date_issued       TEXT    NOT NULL,
                date_expired      TEXT    NOT NULL,
                items_json        TEXT    NOT NULL DEFAULT '[]'
            );
            CREATE INDEX IF NOT EXISTS idx_public_contracts_region ON public_contracts (region_id, type);

            CREATE TABLE IF NOT EXISTS lp_offers (
                corporation_id      INTEGER NOT NULL,
                offer_id            INTEGER NOT NULL,
                type_id             INTEGER NOT NULL,
                quantity            INTEGER NOT NULL,
                lp_cost             INTEGER NOT NULL,
                isk_cost            REAL    NOT NULL,
                ak_cost             INTEGER NOT NULL,
                required_items_json TEXT    NOT NULL DEFAULT '[]',
                PRIMARY KEY (corporation_id, offer_id)
            );

            CREATE TABLE IF NOT EXISTS corp_structures (
                structure_id   INTEGER PRIMARY KEY,
                corporation_id INTEGER NOT NULL,
                type_id        INTEGER NOT NULL,
                system_id      INTEGER NOT NULL,
                name           TEXT    NOT NULL,
                state          TEXT    NOT NULL,
                fuel_expires   TEXT    NOT NULL,
                services_json  TEXT    NOT NULL DEFAULT '[]'
            );
            CREATE INDEX IF NOT EXISTS idx_corp_structures_corp ON corp_structures (corporation_id);

            CREATE TABLE IF NOT EXISTS corp_wallet_balances (
                corporation_id INTEGER NOT NULL,
                division       INTEGER NOT NULL,
                balance        REAL    NOT NULL,
                PRIMARY KEY (corporation_id, division)
            );

            CREATE TABLE IF NOT EXISTS corp_mining_extractions (
                corporation_id        INTEGER NOT NULL,
                structure_id          INTEGER NOT NULL,
                moon_id               INTEGER NOT NULL,
                extraction_start_time TEXT    NOT NULL,
                chunk_arrival_time    TEXT    NOT NULL,
                natural_decay_time    TEXT    NOT NULL,
                PRIMARY KEY (corporation_id, structure_id, chunk_arrival_time)
            );
            """;
        cmd.ExecuteNonQuery();
        using var tx=conn.BeginTransaction();
        cmd.Transaction=tx;
        cmd.CommandText="SELECT count(*) FROM pragma_table_info('public_contracts') WHERE name='price_known'";
        if(Convert.ToInt32(cmd.ExecuteScalar())==0)
        {
            cmd.CommandText="""
                ALTER TABLE public_contracts ADD COLUMN price_known INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE public_contracts ADD COLUMN buyout REAL;
                UPDATE public_contracts SET price_known=1 WHERE price>0;
                """;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void ReplaceSdeExtendedData(
        IReadOnlyList<SdePlanetSchematicRow> schematics,
        IReadOnlyList<SdeNpcFactionRow> factions,
        IReadOnlyList<SdeNpcCorpRow> npcCorps)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        WriteSdeExtendedData(tx,schematics,factions,npcCorps);
        tx.Commit();
        _db.SdeCommitted();
    }

    internal static void WriteSdeExtendedData(SqliteTransaction tx,
        IReadOnlyList<SdePlanetSchematicRow> schematics,
        IReadOnlyList<SdeNpcFactionRow> factions,
        IReadOnlyList<SdeNpcCorpRow> npcCorps)
    {
        var conn=tx.Connection!;
        void Exec(string sql)
        {
            using var c = conn.CreateCommand();
            c.Transaction = tx;
            c.CommandText = sql;
            c.ExecuteNonQuery();
        }

        if (schematics.Count > 0)
        {
            Exec("DELETE FROM sde_planet_schematics;");
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO sde_planet_schematics
                    (schematic_id, name_zh, name_en, cycle_time, output_type_id, output_quantity, inputs_json, pins_json)
                VALUES ($id, $zh, $en, $ct, $ot, $oq, $in, $pins);
                """;
            var pId = ins.Parameters.Add("$id", SqliteType.Integer);
            var pZh = ins.Parameters.Add("$zh", SqliteType.Text);
            var pEn = ins.Parameters.Add("$en", SqliteType.Text);
            var pCt = ins.Parameters.Add("$ct", SqliteType.Integer);
            var pOt = ins.Parameters.Add("$ot", SqliteType.Integer);
            var pOq = ins.Parameters.Add("$oq", SqliteType.Integer);
            var pIn = ins.Parameters.Add("$in", SqliteType.Text);
            var pPins = ins.Parameters.Add("$pins", SqliteType.Text);
            foreach (var s in schematics)
            {
                pId.Value = s.SchematicId;
                pZh.Value = s.NameZh;
                pEn.Value = s.NameEn;
                pCt.Value = s.CycleTime;
                pOt.Value = s.OutputTypeId;
                pOq.Value = s.OutputQuantity;
                pIn.Value = s.InputsJson;
                pPins.Value = s.PinsJson;
                ins.ExecuteNonQuery();
            }
        }

        if (factions.Count > 0)
        {
            Exec("DELETE FROM sde_npc_factions;");
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO sde_npc_factions
                    (faction_id, name_zh, name_en, corporation_id, militia_corporation_id)
                VALUES ($id, $zh, $en, $cid, $mid);
                """;
            var pId = ins.Parameters.Add("$id", SqliteType.Integer);
            var pZh = ins.Parameters.Add("$zh", SqliteType.Text);
            var pEn = ins.Parameters.Add("$en", SqliteType.Text);
            var pCid = ins.Parameters.Add("$cid", SqliteType.Integer);
            var pMid = ins.Parameters.Add("$mid", SqliteType.Integer);
            foreach (var f in factions)
            {
                pId.Value = f.FactionId;
                pZh.Value = f.NameZh;
                pEn.Value = f.NameEn;
                pCid.Value = f.CorporationId.HasValue ? f.CorporationId.Value : DBNull.Value;
                pMid.Value = f.MilitiaCorporationId.HasValue ? f.MilitiaCorporationId.Value : DBNull.Value;
                ins.ExecuteNonQuery();
            }
        }

        if (npcCorps.Count > 0)
        {
            Exec("DELETE FROM sde_npc_corporations;");
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO sde_npc_corporations
                    (corporation_id, name_zh, name_en, faction_id, ticker, lp_offer_tables_json, has_lp_store, deleted)
                VALUES ($id, $zh, $en, $fid, $tk, $tbl, $lp, $del);
                """;
            var pId = ins.Parameters.Add("$id", SqliteType.Integer);
            var pZh = ins.Parameters.Add("$zh", SqliteType.Text);
            var pEn = ins.Parameters.Add("$en", SqliteType.Text);
            var pFid = ins.Parameters.Add("$fid", SqliteType.Integer);
            var pTk = ins.Parameters.Add("$tk", SqliteType.Text);
            var pTbl = ins.Parameters.Add("$tbl", SqliteType.Text);
            var pLp = ins.Parameters.Add("$lp", SqliteType.Integer);
            var pDel = ins.Parameters.Add("$del", SqliteType.Integer);
            foreach (var c in npcCorps)
            {
                pId.Value = c.CorporationId;
                pZh.Value = c.NameZh;
                pEn.Value = c.NameEn;
                pFid.Value = c.FactionId.HasValue ? c.FactionId.Value : DBNull.Value;
                pTk.Value = c.Ticker;
                pTbl.Value = c.LpOfferTablesJson;
                pLp.Value = c.HasLpStore ? 1 : 0;
                pDel.Value = c.Deleted ? 1 : 0;
                ins.ExecuteNonQuery();
            }
        }
    }

    public Dictionary<int,(string Name,double Average,double Adjusted)> PlanetItems(IEnumerable<int> ids)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.type_id,COALESCE(NULLIF(t.name_zh,''),t.name_en,''),
                   COALESCE(p.average_price,0),COALESCE(p.adjusted_price,0)
            FROM active_item_types t LEFT JOIN market_prices p ON p.type_id=t.type_id
            WHERE t.type_id IN (SELECT value FROM json_each($ids))
            """;
        cmd.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(ids));
        using var r = cmd.ExecuteReader();
        var items = new Dictionary<int,(string,double,double)>();
        while (r.Read()) items[r.GetInt32(0)] = (r.GetString(1), r.GetDouble(2), r.GetDouble(3));
        return items;
    }

    public IReadOnlyList<SdePlanetSchematicRow> ListPlanetSchematics()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT schematic_id, name_zh, name_en, cycle_time, output_type_id, output_quantity, inputs_json, pins_json FROM sde_planet_schematics ORDER BY schematic_id;";
        using var r = cmd.ExecuteReader();
        var list = new List<SdePlanetSchematicRow>();
        while (r.Read())
            list.Add(new SdePlanetSchematicRow(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetString(6), r.GetString(7)));
        return list;
    }

    public IReadOnlyList<SdeNpcFactionRow> ListNpcFactions()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT faction_id, name_zh, name_en, corporation_id, militia_corporation_id FROM sde_npc_factions ORDER BY name_zh, name_en;";
        using var r = cmd.ExecuteReader();
        var list = new List<SdeNpcFactionRow>();
        while (r.Read())
            list.Add(new SdeNpcFactionRow(r.GetInt32(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetInt32(3), r.IsDBNull(4) ? null : r.GetInt32(4)));
        return list;
    }

    public IReadOnlyList<SdeNpcCorpRow> ListLpCorporations(int? factionId = null, string? search = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = "SELECT corporation_id, name_zh, name_en, faction_id, ticker, lp_offer_tables_json, has_lp_store, deleted FROM sde_npc_corporations WHERE has_lp_store = 1 AND deleted = 0";
        if (factionId.HasValue)
        {
            sql += " AND faction_id = $fid";
            cmd.Parameters.AddWithValue("$fid", factionId.Value);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            sql += " AND (name_zh LIKE $q OR name_en LIKE $q OR ticker LIKE $q OR CAST(corporation_id AS TEXT) = $exact)";
            cmd.Parameters.AddWithValue("$q", $"%{search.Trim()}%");
            cmd.Parameters.AddWithValue("$exact", search.Trim());
        }
        sql += " ORDER BY name_zh, name_en;";
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<SdeNpcCorpRow>();
        while (r.Read())
            list.Add(new SdeNpcCorpRow(r.GetInt32(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetInt32(3), r.GetString(4), r.GetString(5), r.GetInt32(6) != 0, r.GetInt32(7) != 0));
        return list;
    }

    // ---------- Custom Prices ----------
    public IReadOnlyList<CustomPriceRow> ListCustomPrices()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT type_id, name, price, note, updated_at FROM custom_prices ORDER BY name, type_id;";
        using var r = cmd.ExecuteReader();
        var list = new List<CustomPriceRow>();
        while (r.Read())
            list.Add(new CustomPriceRow(r.GetInt32(0), r.GetString(1), r.GetDouble(2), r.GetString(3), r.GetInt64(4)));
        return list;
    }

    public double? GetCustomPrice(int typeId)
    {
        using var db=_db.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT price FROM custom_prices WHERE type_id=$id AND price>0";
        cmd.Parameters.AddWithValue("$id",typeId);
        return cmd.ExecuteScalar() as double?;
    }

    public Dictionary<int, double> GetCustomPriceMap()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT type_id, price FROM custom_prices;";
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<int, double>();
        while (r.Read())
        {
            var p = r.GetDouble(1);
            if (p > 0) map[r.GetInt32(0)] = p;
        }
        return map;
    }

    public int CustomPriceVersion { get; private set; }

    public void UpsertCustomPrice(int typeId, string name, double price, string note = "")
    {
        if(!double.IsFinite(price) || price<=0)throw new ArgumentOutOfRangeException(nameof(price));
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO custom_prices (type_id, name, price, note, updated_at)
            VALUES ($id, $n, $p, $note, $ts)
            ON CONFLICT(type_id) DO UPDATE SET
                name = excluded.name,
                price = excluded.price,
                note = excluded.note,
                updated_at = excluded.updated_at
            WHERE name<>excluded.name OR price<>excluded.price OR note<>excluded.note;
            """;
        cmd.Parameters.AddWithValue("$id", typeId);
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$p", price);
        cmd.Parameters.AddWithValue("$note", note ?? "");
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if(cmd.ExecuteNonQuery()>0)CustomPriceVersion++;
    }

    public void DeleteCustomPrice(int typeId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM custom_prices WHERE type_id = $id;";
        cmd.Parameters.AddWithValue("$id", typeId);
        if(cmd.ExecuteNonQuery()>0) CustomPriceVersion++;
    }

    // ---------- Public Contracts ----------
    public void ReplacePublicContracts(int regionId, IReadOnlyList<PublicContractRow> rows)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            // 合同编号唯一，列表不含物品。仅清理本星域已离开列表的合同。
            del.CommandText = "DELETE FROM public_contracts WHERE region_id = $r AND contract_id NOT IN (SELECT value FROM json_each($ids));";
            del.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(rows.Select(c=>c.ContractId)));
            del.Parameters.AddWithValue("$r", regionId);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO public_contracts
                    (contract_id, region_id, type, title, issuer_id, start_location_id, price, reward, collateral, volume, date_issued, date_expired, items_json, price_known, buyout)
                VALUES ($cid, $reg, $t, $title, $iss, $loc, $p, $rew, $col, $vol, $di, $de,
                    COALESCE((SELECT items_json FROM public_contracts WHERE contract_id=$cid AND region_id=$reg AND $items='[]'), $items),$known,$buyout);
                """;
            var pCid = ins.Parameters.Add("$cid", SqliteType.Integer);
            var pReg = ins.Parameters.Add("$reg", SqliteType.Integer);
            var pT = ins.Parameters.Add("$t", SqliteType.Text);
            var pTitle = ins.Parameters.Add("$title", SqliteType.Text);
            var pIss = ins.Parameters.Add("$iss", SqliteType.Integer);
            var pLoc = ins.Parameters.Add("$loc", SqliteType.Integer);
            var pP = ins.Parameters.Add("$p", SqliteType.Real);
            var pRew = ins.Parameters.Add("$rew", SqliteType.Real);
            var pCol = ins.Parameters.Add("$col", SqliteType.Real);
            var pVol = ins.Parameters.Add("$vol", SqliteType.Real);
            var pDi = ins.Parameters.Add("$di", SqliteType.Text);
            var pDe = ins.Parameters.Add("$de", SqliteType.Text);
            var pItems = ins.Parameters.Add("$items", SqliteType.Text);
        var known=ins.Parameters.Add("$known",SqliteType.Integer);
        var buyout=ins.Parameters.Add("$buyout",SqliteType.Real);
            pReg.Value = regionId;
            foreach (var c in rows)
            {
                pCid.Value = c.ContractId;
                pT.Value = c.Type;
                pTitle.Value = c.Title;
                pIss.Value = c.IssuerId;
                pLoc.Value = c.StartLocationId;
                pP.Value = c.Price;
                pRew.Value = c.Reward;
                pCol.Value = c.Collateral;
                pVol.Value = c.Volume;
                pDi.Value = c.DateIssued;
                pDe.Value = c.DateExpired;
                pItems.Value = c.ItemsJson;
            known.Value=c.PriceKnown;
            buyout.Value=(object?)c.Buyout??DBNull.Value;
                ins.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    public void UpdateContractItems(long contractId, string itemsJson)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE public_contracts SET items_json = $items WHERE contract_id = $cid;";
        cmd.Parameters.AddWithValue("$items", itemsJson);
        cmd.Parameters.AddWithValue("$cid", contractId);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<PublicContractRow> ListPublicContracts(int regionId, string? type = null, int limit = 500)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = "SELECT contract_id, region_id, type, title, issuer_id, start_location_id, price, reward, collateral, volume, date_issued, date_expired, items_json,price_known,buyout FROM public_contracts WHERE region_id = $r";
        cmd.Parameters.AddWithValue("$r", regionId);
        if (!string.IsNullOrWhiteSpace(type) && type != "all")
        {
            sql += " AND type = $t";
            cmd.Parameters.AddWithValue("$t", type);
        }
        sql += " ORDER BY date_issued DESC LIMIT $lim;";
        cmd.Parameters.AddWithValue("$lim", limit);
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<PublicContractRow>();
        while (r.Read())
            list.Add(new PublicContractRow(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt64(5), r.GetDouble(6), r.GetDouble(7), r.GetDouble(8), r.GetDouble(9), r.GetString(10), r.GetString(11), r.GetString(12)){PriceKnown=r.GetBoolean(13),Buyout=r.IsDBNull(14)?null:r.GetDouble(14)});
        return list;
    }

    // ---------- LP Offers ----------
    public void ReplaceLpOffers(int corporationId, IReadOnlyList<LpOfferRow> rows)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM lp_offers WHERE corporation_id = $cid;";
            del.Parameters.AddWithValue("$cid", corporationId);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO lp_offers
                    (corporation_id, offer_id, type_id, quantity, lp_cost, isk_cost, ak_cost, required_items_json)
                VALUES ($cid, $oid, $tid, $q, $lp, $isk, $ak, $req);
                """;
            var pCid = ins.Parameters.Add("$cid", SqliteType.Integer);
            var pOid = ins.Parameters.Add("$oid", SqliteType.Integer);
            var pTid = ins.Parameters.Add("$tid", SqliteType.Integer);
            var pQ = ins.Parameters.Add("$q", SqliteType.Integer);
            var pLp = ins.Parameters.Add("$lp", SqliteType.Integer);
            var pIsk = ins.Parameters.Add("$isk", SqliteType.Real);
            var pAk = ins.Parameters.Add("$ak", SqliteType.Integer);
            var pReq = ins.Parameters.Add("$req", SqliteType.Text);
            pCid.Value = corporationId;
            foreach (var o in rows)
            {
                pOid.Value = o.OfferId;
                pTid.Value = o.TypeId;
                pQ.Value = o.Quantity;
                pLp.Value = o.LpCost;
                pIsk.Value = o.IskCost;
                pAk.Value = o.AkCost;
                pReq.Value = o.RequiredItemsJson;
                ins.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    public IReadOnlyList<LpOfferRow> ListLpOffers(int corporationId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT corporation_id, offer_id, type_id, quantity, lp_cost, isk_cost, ak_cost, required_items_json FROM lp_offers WHERE corporation_id = $cid ORDER BY offer_id;";
        cmd.Parameters.AddWithValue("$cid", corporationId);
        using var r = cmd.ExecuteReader();
        var list = new List<LpOfferRow>();
        while (r.Read())
            list.Add(new LpOfferRow(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt64(4), r.GetDouble(5), r.GetInt64(6), r.GetString(7)));
        return list;
    }

    // ---------- Corp Structures / Wallets / Mining ----------
    public void ReplaceCorpStructures(long corporationId, IReadOnlyList<CorpStructureRow> rows)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM corp_structures WHERE corporation_id = $cid;";
            del.Parameters.AddWithValue("$cid", corporationId);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO corp_structures
                    (structure_id, corporation_id, type_id, system_id, name, state, fuel_expires, services_json)
                VALUES ($sid, $cid, $tid, $sys, $n, $st, $fe, $svc);
                """;
            var pSid = ins.Parameters.Add("$sid", SqliteType.Integer);
            var pCid = ins.Parameters.Add("$cid", SqliteType.Integer);
            var pTid = ins.Parameters.Add("$tid", SqliteType.Integer);
            var pSys = ins.Parameters.Add("$sys", SqliteType.Integer);
            var pN = ins.Parameters.Add("$n", SqliteType.Text);
            var pSt = ins.Parameters.Add("$st", SqliteType.Text);
            var pFe = ins.Parameters.Add("$fe", SqliteType.Text);
            var pSvc = ins.Parameters.Add("$svc", SqliteType.Text);
            pCid.Value = corporationId;
            foreach (var s in rows)
            {
                pSid.Value = s.StructureId;
                pTid.Value = s.TypeId;
                pSys.Value = s.SystemId;
                pN.Value = s.Name;
                pSt.Value = s.State;
                pFe.Value = s.FuelExpires;
                pSvc.Value = s.ServicesJson;
                ins.ExecuteNonQuery();
            }
        }
        CharacterStore.Stamp(tx,corporationId,"corp.structures");
        tx.Commit();
    }

    public IReadOnlyList<CorpStructureRow> ListCorpStructures(long? corporationId = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        var sql = "SELECT structure_id, corporation_id, type_id, system_id, name, state, fuel_expires, services_json FROM corp_structures";
        if (corporationId.HasValue)
        {
            sql += " WHERE corporation_id = $cid";
            cmd.Parameters.AddWithValue("$cid", corporationId.Value);
        }
        sql += " ORDER BY fuel_expires, name;";
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<CorpStructureRow>();
        while (r.Read())
            list.Add(new CorpStructureRow(r.GetInt64(0), r.GetInt64(1), r.GetInt32(2), r.GetInt32(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7)));
        return list;
    }

    public void ReplaceCorpWalletBalances(long corporationId, IReadOnlyList<CorpWalletBalanceRow> rows)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM corp_wallet_balances WHERE corporation_id = $cid;";
            del.Parameters.AddWithValue("$cid", corporationId);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR REPLACE INTO corp_wallet_balances (corporation_id, division, balance) VALUES ($cid, $div, $bal);";
            var pCid = ins.Parameters.Add("$cid", SqliteType.Integer);
            var pDiv = ins.Parameters.Add("$div", SqliteType.Integer);
            var pBal = ins.Parameters.Add("$bal", SqliteType.Real);
            pCid.Value = corporationId;
            foreach (var w in rows)
            {
                pDiv.Value = w.Division;
                pBal.Value = w.Balance;
                ins.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    public IReadOnlyList<CorpWalletBalanceRow> ListCorpWalletBalances(long corporationId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT corporation_id, division, balance FROM corp_wallet_balances WHERE corporation_id = $cid ORDER BY division;";
        cmd.Parameters.AddWithValue("$cid", corporationId);
        using var r = cmd.ExecuteReader();
        var list = new List<CorpWalletBalanceRow>();
        while (r.Read())
            list.Add(new CorpWalletBalanceRow(r.GetInt64(0), r.GetInt32(1), r.GetDouble(2)));
        return list;
    }

    public void ReplaceCorpMiningExtractions(long corporationId, IReadOnlyList<CorpMiningExtractionRow> rows)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM corp_mining_extractions WHERE corporation_id = $cid;";
            del.Parameters.AddWithValue("$cid", corporationId);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO corp_mining_extractions
                    (corporation_id, structure_id, moon_id, extraction_start_time, chunk_arrival_time, natural_decay_time)
                VALUES ($cid, $sid, $mid, $es, $ca, $nd);
                """;
            var pCid = ins.Parameters.Add("$cid", SqliteType.Integer);
            var pSid = ins.Parameters.Add("$sid", SqliteType.Integer);
            var pMid = ins.Parameters.Add("$mid", SqliteType.Integer);
            var pEs = ins.Parameters.Add("$es", SqliteType.Text);
            var pCa = ins.Parameters.Add("$ca", SqliteType.Text);
            var pNd = ins.Parameters.Add("$nd", SqliteType.Text);
            pCid.Value = corporationId;
            foreach (var m in rows)
            {
                pSid.Value = m.StructureId;
                pMid.Value = m.MoonId;
                pEs.Value = m.ExtractionStartTime;
                pCa.Value = m.ChunkArrivalTime;
                pNd.Value = m.NaturalDecayTime;
                ins.ExecuteNonQuery();
            }
        }
        CharacterStore.Stamp(tx,corporationId,"corp.mining");
        tx.Commit();
    }

    public IReadOnlyList<CorpMiningExtractionRow> ListCorpMiningExtractions(long corporationId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT corporation_id, structure_id, moon_id, extraction_start_time, chunk_arrival_time, natural_decay_time FROM corp_mining_extractions WHERE corporation_id = $cid ORDER BY chunk_arrival_time;";
        cmd.Parameters.AddWithValue("$cid", corporationId);
        using var r = cmd.ExecuteReader();
        var list = new List<CorpMiningExtractionRow>();
        while (r.Read())
            list.Add(new CorpMiningExtractionRow(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetString(5)));
        return list;
    }
}
