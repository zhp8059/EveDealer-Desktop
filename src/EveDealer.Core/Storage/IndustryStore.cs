using EveDealer.Core.Models;
using Microsoft.Data.Sqlite;

namespace EveDealer.Core.Storage;

/// <summary>
/// 阶段 3 工业与配方数据层（SDE 蓝图活动/材料/产物/技能、精炼配方、我的蓝图库、生产规划、星系成本指数）。
/// </summary>
public sealed class IndustryStore
{
    private readonly DealerDb _db;

    public IndustryStore(DealerDb db)
    {
        _db = db;
        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS sde_blueprint_activities (
                blueprint_type_id    INTEGER NOT NULL,
                activity             TEXT    NOT NULL,
                time_seconds         INTEGER NOT NULL,
                max_production_limit INTEGER NOT NULL,
                PRIMARY KEY (blueprint_type_id, activity)
            );

            CREATE TABLE IF NOT EXISTS sde_activity_materials (
                blueprint_type_id INTEGER NOT NULL,
                activity          TEXT    NOT NULL,
                material_type_id  INTEGER NOT NULL,
                quantity          INTEGER NOT NULL,
                PRIMARY KEY (blueprint_type_id, activity, material_type_id)
            );

            CREATE TABLE IF NOT EXISTS sde_activity_products (
                blueprint_type_id INTEGER NOT NULL,
                activity          TEXT    NOT NULL,
                product_type_id   INTEGER NOT NULL,
                quantity          INTEGER NOT NULL,
                probability       REAL,
                PRIMARY KEY (blueprint_type_id, activity, product_type_id)
            );
            CREATE INDEX IF NOT EXISTS idx_sde_prod_product ON sde_activity_products (product_type_id, activity);

            CREATE TABLE IF NOT EXISTS sde_activity_skills (
                blueprint_type_id INTEGER NOT NULL,
                activity          TEXT    NOT NULL,
                skill_type_id     INTEGER NOT NULL,
                level             INTEGER NOT NULL,
                PRIMARY KEY (blueprint_type_id, activity, skill_type_id)
            );

            CREATE TABLE IF NOT EXISTS sde_type_materials (
                type_id          INTEGER NOT NULL,
                material_type_id INTEGER NOT NULL,
                quantity         INTEGER NOT NULL,
                PRIMARY KEY (type_id, material_type_id)
            );

            CREATE TABLE IF NOT EXISTS my_blueprints (
                blueprint_type_id INTEGER PRIMARY KEY,
                name              TEXT    NOT NULL,
                me                INTEGER NOT NULL DEFAULT 0,
                te                INTEGER NOT NULL DEFAULT 0,
                is_copy           INTEGER NOT NULL DEFAULT 0,
                runs              INTEGER NOT NULL DEFAULT 0,
                note              TEXT    NOT NULL DEFAULT '',
                updated_at        INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS production_plans (
                id                     INTEGER PRIMARY KEY AUTOINCREMENT,
                blueprint_type_id      INTEGER NOT NULL,
                blueprint_name         TEXT    NOT NULL,
                runs                   INTEGER NOT NULL,
                me                     INTEGER NOT NULL,
                te                     INTEGER NOT NULL,
                material_bonus_percent REAL    NOT NULL,
                time_bonus_percent     REAL    NOT NULL,
                activity               TEXT    NOT NULL,
                note                   TEXT    NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS cost_indices (
                solar_system_id INTEGER NOT NULL,
                activity        TEXT    NOT NULL,
                cost_index      REAL    NOT NULL,
                PRIMARY KEY (solar_system_id, activity)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public void ReplaceSdeIndustryData(
        IReadOnlyList<SdeBlueprintActivityRow> activities,
        IReadOnlyList<SdeActivityMaterialRow> materials,
        IReadOnlyList<SdeActivityProductRow> products,
        IReadOnlyList<SdeActivitySkillRow> skills,
        IReadOnlyList<SdeTypeMaterialRow> typeMaterials)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        void Exec(string sql)
        {
            using var c = conn.CreateCommand();
            c.Transaction = tx;
            c.CommandText = sql;
            c.ExecuteNonQuery();
        }

        Exec("DELETE FROM sde_blueprint_activities;");
        Exec("DELETE FROM sde_activity_materials;");
        Exec("DELETE FROM sde_activity_products;");
        Exec("DELETE FROM sde_activity_skills;");
        Exec("DELETE FROM sde_type_materials;");

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR REPLACE INTO sde_blueprint_activities (blueprint_type_id, activity, time_seconds, max_production_limit) VALUES ($bp, $act, $t, $lim);";
            var pBp = ins.Parameters.Add("$bp", SqliteType.Integer);
            var pAct = ins.Parameters.Add("$act", SqliteType.Text);
            var pT = ins.Parameters.Add("$t", SqliteType.Integer);
            var pLim = ins.Parameters.Add("$lim", SqliteType.Integer);
            foreach (var r in activities)
            {
                pBp.Value = r.BlueprintTypeId;
                pAct.Value = r.Activity;
                pT.Value = r.TimeSeconds;
                pLim.Value = r.MaxProductionLimit;
                ins.ExecuteNonQuery();
            }
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR REPLACE INTO sde_activity_materials (blueprint_type_id, activity, material_type_id, quantity) VALUES ($bp, $act, $m, $q);";
            var pBp = ins.Parameters.Add("$bp", SqliteType.Integer);
            var pAct = ins.Parameters.Add("$act", SqliteType.Text);
            var pM = ins.Parameters.Add("$m", SqliteType.Integer);
            var pQ = ins.Parameters.Add("$q", SqliteType.Integer);
            foreach (var r in materials)
            {
                pBp.Value = r.BlueprintTypeId;
                pAct.Value = r.Activity;
                pM.Value = r.MaterialTypeId;
                pQ.Value = r.Quantity;
                ins.ExecuteNonQuery();
            }
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR REPLACE INTO sde_activity_products (blueprint_type_id, activity, product_type_id, quantity, probability) VALUES ($bp, $act, $p, $q, $prob);";
            var pBp = ins.Parameters.Add("$bp", SqliteType.Integer);
            var pAct = ins.Parameters.Add("$act", SqliteType.Text);
            var pP = ins.Parameters.Add("$p", SqliteType.Integer);
            var pQ = ins.Parameters.Add("$q", SqliteType.Integer);
            var pProb = ins.Parameters.Add("$prob", SqliteType.Real);
            foreach (var r in products)
            {
                pBp.Value = r.BlueprintTypeId;
                pAct.Value = r.Activity;
                pP.Value = r.ProductTypeId;
                pQ.Value = r.Quantity;
                pProb.Value = r.Probability.HasValue ? r.Probability.Value : DBNull.Value;
                ins.ExecuteNonQuery();
            }
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR REPLACE INTO sde_activity_skills (blueprint_type_id, activity, skill_type_id, level) VALUES ($bp, $act, $s, $l);";
            var pBp = ins.Parameters.Add("$bp", SqliteType.Integer);
            var pAct = ins.Parameters.Add("$act", SqliteType.Text);
            var pS = ins.Parameters.Add("$s", SqliteType.Integer);
            var pL = ins.Parameters.Add("$l", SqliteType.Integer);
            foreach (var r in skills)
            {
                pBp.Value = r.BlueprintTypeId;
                pAct.Value = r.Activity;
                pS.Value = r.SkillTypeId;
                pL.Value = r.Level;
                ins.ExecuteNonQuery();
            }
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR REPLACE INTO sde_type_materials (type_id, material_type_id, quantity) VALUES ($t, $m, $q);";
            var pT = ins.Parameters.Add("$t", SqliteType.Integer);
            var pM = ins.Parameters.Add("$m", SqliteType.Integer);
            var pQ = ins.Parameters.Add("$q", SqliteType.Integer);
            foreach (var r in typeMaterials)
            {
                pT.Value = r.TypeId;
                pM.Value = r.MaterialTypeId;
                pQ.Value = r.Quantity;
                ins.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    public long CountBlueprints()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(DISTINCT blueprint_type_id) FROM sde_blueprint_activities;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public IReadOnlyList<(int BlueprintTypeId, string Name, string Activity)> SearchBlueprints(string query, int limit = 200)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        var q = (query ?? "").Trim();
        var sql = """
            SELECT a.blueprint_type_id,
                   COALESCE(NULLIF(t.name_zh, ''), NULLIF(t.name_en, ''), 'Blueprint #' || a.blueprint_type_id) AS bname,
                   a.activity
            FROM sde_blueprint_activities a
            LEFT JOIN sde_types t ON t.type_id = a.blueprint_type_id
            WHERE a.activity IN ('manufacturing', 'reaction')
            """;
        if (!string.IsNullOrEmpty(q))
        {
            if (int.TryParse(q, out var id))
            {
                sql += " AND (a.blueprint_type_id = $id OR t.name_zh LIKE $like OR t.name_en LIKE $like)";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$like", $"%{q}%");
            }
            else
            {
                sql += " AND (t.name_zh LIKE $like OR t.name_en LIKE $like)";
                cmd.Parameters.AddWithValue("$like", $"%{q}%");
            }
        }
        sql += " ORDER BY bname LIMIT $lim;";
        cmd.Parameters.AddWithValue("$lim", limit);
        cmd.CommandText = sql;

        using var r = cmd.ExecuteReader();
        var list = new List<(int, string, string)>();
        while (r.Read()) list.Add((r.GetInt32(0), r.GetString(1), r.GetString(2)));
        return list;
    }

    public void UpsertMyBlueprint(MyBlueprintRecord rec)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO my_blueprints (blueprint_type_id, name, me, te, is_copy, runs, note, updated_at)
            VALUES ($bp, $n, $me, $te, $cp, $runs, $note, $ts)
            ON CONFLICT(blueprint_type_id) DO UPDATE SET
                name = excluded.name, me = excluded.me, te = excluded.te,
                is_copy = excluded.is_copy, runs = excluded.runs, note = excluded.note, updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$bp", rec.BlueprintTypeId);
        cmd.Parameters.AddWithValue("$n", rec.Name);
        cmd.Parameters.AddWithValue("$me", rec.Me);
        cmd.Parameters.AddWithValue("$te", rec.Te);
        cmd.Parameters.AddWithValue("$cp", rec.IsCopy ? 1 : 0);
        cmd.Parameters.AddWithValue("$runs", rec.Runs);
        cmd.Parameters.AddWithValue("$note", rec.Note ?? "");
        cmd.Parameters.AddWithValue("$ts", rec.UpdatedAtUnix);
        cmd.ExecuteNonQuery();
    }

    public void DeleteMyBlueprint(int blueprintTypeId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM my_blueprints WHERE blueprint_type_id = $bp;";
        cmd.Parameters.AddWithValue("$bp", blueprintTypeId);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<MyBlueprintRecord> ListMyBlueprints()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT blueprint_type_id, name, me, te, is_copy, runs, note, updated_at FROM my_blueprints ORDER BY name;";
        using var r = cmd.ExecuteReader();
        var list = new List<MyBlueprintRecord>();
        while (r.Read())
            list.Add(new MyBlueprintRecord(r.GetInt32(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4) != 0, r.GetInt32(5), r.GetString(6), r.GetInt64(7)));
        return list;
    }

    public long AddProductionPlan(ProductionPlanItem item)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO production_plans (blueprint_type_id, blueprint_name, runs, me, te, material_bonus_percent, time_bonus_percent, activity, note)
            VALUES ($bp, $n, $r, $me, $te, $mb, $tb, $act, $note);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$bp", item.BlueprintTypeId);
        cmd.Parameters.AddWithValue("$n", item.BlueprintName);
        cmd.Parameters.AddWithValue("$r", item.Runs);
        cmd.Parameters.AddWithValue("$me", item.Me);
        cmd.Parameters.AddWithValue("$te", item.Te);
        cmd.Parameters.AddWithValue("$mb", item.MaterialBonusPercent);
        cmd.Parameters.AddWithValue("$tb", item.TimeBonusPercent);
        cmd.Parameters.AddWithValue("$act", item.Activity);
        cmd.Parameters.AddWithValue("$note", item.Note ?? "");
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public void DeleteProductionPlan(long id)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM production_plans WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public void ClearProductionPlans()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM production_plans;";
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<ProductionPlanItem> ListProductionPlans()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, blueprint_type_id, blueprint_name, runs, me, te, material_bonus_percent, time_bonus_percent, activity, note FROM production_plans ORDER BY id;";
        using var r = cmd.ExecuteReader();
        var list = new List<ProductionPlanItem>();
        while (r.Read())
            list.Add(new ProductionPlanItem(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetDouble(6), r.GetDouble(7), r.GetString(8), r.GetString(9)));
        return list;
    }

    public void ReplaceCostIndices(IReadOnlyList<SystemCostIndexRow> rows)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand()) { del.Transaction = tx; del.CommandText = "DELETE FROM cost_indices;"; del.ExecuteNonQuery(); }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR REPLACE INTO cost_indices (solar_system_id, activity, cost_index) VALUES ($s, $a, $idx);";
            var pS = ins.Parameters.Add("$s", SqliteType.Integer);
            var pA = ins.Parameters.Add("$a", SqliteType.Text);
            var pI = ins.Parameters.Add("$idx", SqliteType.Real);
            foreach (var r in rows) { pS.Value = r.SolarSystemId; pA.Value = r.Activity; pI.Value = r.CostIndex; ins.ExecuteNonQuery(); }
        }
        tx.Commit();
    }

    public double GetCostIndex(int solarSystemId, string activity, double fallback = 0.05)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT cost_index FROM cost_indices WHERE solar_system_id = $s AND activity = $a;";
        cmd.Parameters.AddWithValue("$s", solarSystemId);
        cmd.Parameters.AddWithValue("$a", activity);
        var v = cmd.ExecuteScalar();
        return v is null || v is DBNull ? fallback : Convert.ToDouble(v);
    }
}
