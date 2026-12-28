using EveDealer.Core.Models;
using EveDealer.Core.Services;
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

    public List<(int TypeId, string Name, string English, string Group, int GroupId, int Portion)> RefinableOres()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.type_id, COALESCE(NULLIF(t.name_zh,''),t.name_en), t.name_en,
                   COALESCE(NULLIF(g.name_zh,''),g.name_en), t.group_id, t.portion_size
              FROM sde_groups g JOIN sde_types t ON t.group_id = g.group_id
             WHERE t.group_id IN (SELECT group_id FROM sde_groups WHERE category_id = 25)
               AND t.published = 1 AND t.portion_size > 0
               AND NOT EXISTS (SELECT 1 FROM sde_random_materials r WHERE r.type_id = t.type_id)
               AND EXISTS (SELECT 1 FROM sde_type_materials m WHERE m.type_id = t.type_id)
             ORDER BY t.group_id, t.type_id
            """;
        using var r = cmd.ExecuteReader();
        var ores = new List<(int, string, string, string, int, int)>();
        while (r.Read())
            ores.Add((r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5)));
        return ores;
    }

    public Dictionary<int,string> ShipNames(int[] types,Dictionary<int,int>? groups=null,bool includeGroup=true)
    {
        var names=new Dictionary<int,string>();
        using var c=_db.OpenConnection();
        using var cmd=c.CreateCommand();
        cmd.CommandText="""
            SELECT t.type_id,COALESCE(NULLIF(t.name_zh,''),t.name_en),COALESCE(NULLIF(g.name_zh,''),g.name_en,''),t.group_id
            FROM active_item_types t LEFT JOIN sde_groups g ON g.group_id=t.group_id
            WHERE t.type_id IN (SELECT value FROM json_each($ids))
            """;
        cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(types));
        using var r=cmd.ExecuteReader();
        while(r.Read())
        {
            names[r.GetInt32(0)]=includeGroup?r.GetString(1)+" · "+r.GetString(2):r.GetString(1);
            if(groups!=null && !r.IsDBNull(3))groups[r.GetInt32(0)]=r.GetInt32(3);
        }
        return names;
    }

    public Dictionary<int,(int Group,double? Hour,double? Online,double? Bonus)> FuelAttributes()
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT a.type_id,t.group_id,a.fuel_hour,a.fuel_online,a.fuel_bonus
            FROM sde_industry_attributes a JOIN sde_types t ON t.type_id=a.type_id
            WHERE a.fuel_hour IS NOT NULL OR a.fuel_bonus IS NOT NULL
            """;
        using var reader=cmd.ExecuteReader();
        var result=new Dictionary<int,(int,double?,double?,double?)>();
        double? Read(int i)=>reader.IsDBNull(i)?null:reader.GetDouble(i);
        while(reader.Read())result[reader.GetInt32(0)]=(reader.GetInt32(1),Read(2),Read(3),Read(4));
        return result;
    }

    public Dictionary<int,string> RandomOutputs(IEnumerable<int> ids)
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT m.type_id,group_concat('#'||material_type_id||' '||minimum||'–'||maximum,'，')
            FROM sde_random_materials m WHERE type_id IN (SELECT value FROM json_each($ids)) GROUP BY m.type_id
            """;
        cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(ids.Distinct()));
        using var reader=cmd.ExecuteReader();
        var result=new Dictionary<int,string>();
        while(reader.Read())result[reader.GetInt32(0)]=reader.GetString(1);
        return result;
    }

    public Dictionary<int,int> CompressibleTypes()
    {
        var result=new Dictionary<int,int>();
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT type_id, compressed_id FROM sde_compression";
        using var r=cmd.ExecuteReader();
        while(r.Read())result.Add(r.GetInt32(0),r.GetInt32(1));
        return result;
    }

    public sealed record RefiningRecipe(bool IsOre, int Portion, List<(int MaterialId, int Qty)> Materials, bool Gas=false)
    {
        public (long Batches, long Leftover, decimal Rate, List<(int Id,long Quantity)> Products) Process(long quantity, RefiningRates rates)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(quantity);
            if (Portion <= 0) throw new InvalidDataException("精炼批量必须为正数。");
            var rate = Gas ? rates.Gas : IsOre ? rates.Ore : rates.Scrap;
            long batches = Math.DivRem(quantity, Portion, out long leftover);
            var products = new List<(int,long)>();
            if (batches > 0)
                foreach (var (id, units) in Materials)
                {
                    long amount = RefiningRates.Output(units, batches, rate);
                    if (amount > 0) products.Add((id, amount));
                }
            return (batches, leftover, rate, products);
        }
    }

    public Dictionary<int, RefiningRecipe> RefiningRecipes(IEnumerable<int> typeIds)
    {
        var recipes = new Dictionary<int, RefiningRecipe>();
        var ids = typeIds.Distinct().ToArray();
        if (ids.Length == 0) return recipes;
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.type_id, g.category_id, t.portion_size, m.material_type_id, m.quantity, t.group_id
              FROM sde_type_materials m JOIN sde_types t ON t.type_id = m.type_id
              JOIN sde_groups g ON g.group_id = t.group_id
             WHERE m.type_id IN (SELECT value FROM json_each($ids)) AND t.portion_size > 0 AND NOT EXISTS(SELECT 1 FROM sde_random_materials r WHERE r.type_id=m.type_id)
            """;
        cmd.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(ids));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetInt32(0);
            if (!recipes.TryGetValue(id, out var recipe))
                recipes[id] = recipe = new(r.GetInt32(1) == 25, r.GetInt32(2), [], r.GetInt32(5)==4168);
            recipe.Materials.Add((r.GetInt32(3), r.GetInt32(4)));
        }
        return recipes;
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

            CREATE TABLE IF NOT EXISTS plan_display(
                plan_id INTEGER PRIMARY KEY,position INTEGER NOT NULL,stage INTEGER NOT NULL DEFAULT 0);
            CREATE TRIGGER IF NOT EXISTS clear_plan_display AFTER DELETE ON production_plans
                BEGIN DELETE FROM plan_display WHERE plan_id=OLD.id; END;

            CREATE TABLE IF NOT EXISTS cost_daily(
                system INTEGER NOT NULL, day INTEGER NOT NULL, observed INTEGER NOT NULL,
                manufacturing REAL, material REAL, duration REAL, copying REAL, invention REAL, reaction REAL,
                PRIMARY KEY(system,day)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS cost_day ON cost_daily(day);
            DELETE FROM cost_daily WHERE day < unixepoch()/86400-364;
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

        WriteSdeIndustryData(tx,activities,materials,products,skills,typeMaterials);
        tx.Commit();
        _db.SdeCommitted();
    }

    internal static void WriteSdeIndustryData(SqliteTransaction tx,
        IReadOnlyList<SdeBlueprintActivityRow> activities,
        IReadOnlyList<SdeActivityMaterialRow> materials,
        IReadOnlyList<SdeActivityProductRow> products,
        IReadOnlyList<SdeActivitySkillRow> skills,
        IReadOnlyList<SdeTypeMaterialRow> typeMaterials)
    {
        var conn=tx.Connection!;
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
    }

    public long CountBlueprints()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(DISTINCT blueprint_type_id) FROM sde_blueprint_activities;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public sealed record InventionTarget(int Source,int Target,string Name,int Runs,double? Probability,int Seconds,string SourceName="")
    {
        public override string ToString()=>$"#{Source} → {Name} #{Target}";
    }

    public List<InventionTarget> InventionTargets()
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT p.blueprint_type_id,p.product_type_id,coalesce(nullif(t.name_zh,''),t.name_en,''),p.quantity,p.probability,coalesce(a.time_seconds,0),coalesce(s.name_zh,'')
            FROM sde_activity_products p JOIN sde_types s ON s.type_id=p.blueprint_type_id
            JOIN sde_types t ON t.type_id=p.product_type_id
            LEFT JOIN sde_blueprint_activities a ON a.blueprint_type_id=p.blueprint_type_id AND a.activity=p.activity
            WHERE p.activity='invention' AND s.published=1 AND t.published=1
            ORDER BY 3,1,2
            """;
        using var r=cmd.ExecuteReader();
        var list=new List<InventionTarget>();
        while(r.Read())list.Add(new(r.GetInt32(0),r.GetInt32(1),r.GetString(2),r.GetInt32(3),r.IsDBNull(4)?null:r.GetDouble(4),r.GetInt32(5),r.GetString(6)));
        return list;
    }

    public List<(int Id,string Name,long Units,double? Price,bool Skill)> ActivityInputs(int bp,string activity)
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            WITH inputs(id,n,skill) AS (
                SELECT material_type_id,quantity,0 FROM sde_activity_materials WHERE blueprint_type_id=$bp AND activity=$act
                UNION ALL SELECT skill_type_id,level,1 FROM sde_activity_skills WHERE blueprint_type_id=$bp AND activity=$act)
            SELECT id,coalesce(nullif(t.name_zh,''),t.name_en,'#'||id),n,m.average_price,skill
            FROM inputs LEFT JOIN sde_types t ON t.type_id=id LEFT JOIN current_market_prices m ON m.type_id=id
            ORDER BY skill,id
            """;
        cmd.Parameters.AddWithValue("$bp",bp);
        cmd.Parameters.AddWithValue("$act",activity);
        var rows=new List<(int,string,long,double?,bool)>();
        using var r=cmd.ExecuteReader();
        while(r.Read())rows.Add((r.GetInt32(0),r.GetString(1),r.GetInt64(2),r.IsDBNull(3)||r.GetDouble(3)<=0?null:r.GetDouble(3),r.GetBoolean(4)));
        return rows;
    }

    public double? InventionBasis(int source, int target)
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT SUM(m.quantity * a.adjusted_price),
                MIN(CASE WHEN m.quantity>0 AND a.adjusted_price>0 THEN 1 ELSE 0 END)
            FROM sde_activity_products p LEFT JOIN sde_activity_materials m
              ON m.blueprint_type_id=p.product_type_id AND m.activity='manufacturing'
            LEFT JOIN current_market_prices a ON a.type_id=m.material_type_id
            WHERE p.blueprint_type_id=$bp AND p.activity='invention' AND p.product_type_id=$target GROUP BY p.product_type_id
            """;
        cmd.Parameters.AddWithValue("$bp",source);
        cmd.Parameters.AddWithValue("$target",target);
        using var r=cmd.ExecuteReader();
        if(!r.Read() || !r.GetBoolean(1))return null;
        var eiv=r.GetDouble(0);
        return double.IsFinite(eiv) && eiv>0 ? .02*eiv : null;
    }

    public List<(string Activity,int Seconds,int? Product,double? Probability)> ResearchActivities(int blueprint)
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT a.activity,a.time_seconds,p.product_type_id,p.probability
            FROM sde_blueprint_activities a LEFT JOIN sde_activity_products p USING(blueprint_type_id,activity)
            WHERE a.blueprint_type_id=$bp AND a.activity IN ('copying','invention')
            ORDER BY a.activity,p.product_type_id
            """;
        cmd.Parameters.AddWithValue("$bp",blueprint);
        using var r=cmd.ExecuteReader();
        var rows=new List<(string,int,int?,double?)>();
        while(r.Read())rows.Add((r.GetString(0),r.GetInt32(1),r.IsDBNull(2)?null:r.GetInt32(2),r.IsDBNull(3)?null:r.GetDouble(3)));
        return rows;
    }

    public IReadOnlyList<(int BlueprintTypeId, string Name, string Activity)> SearchBlueprints(string query, int limit = 200,bool publishedOnly=false)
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
        if(publishedOnly)sql+="""
             AND t.published=1 AND EXISTS (
                 SELECT 1 FROM sde_activity_products p JOIN sde_types product ON product.type_id=p.product_type_id
                 WHERE p.blueprint_type_id=a.blueprint_type_id AND p.activity=a.activity AND product.published=1
             )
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
        sql += cmd.Parameters.Contains("$id") ? " ORDER BY a.blueprint_type_id=$id DESC,bname LIMIT $lim;" : " ORDER BY bname LIMIT $lim;";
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

    public void UpdatePlanDisplay(long id,int move=0,int? stage=null)
    {
        if(stage is <0 or >4)throw new ArgumentOutOfRangeException(nameof(stage));
        using var conn=_db.OpenConnection();
        using var tx=conn.BeginTransaction();
        using var cmd=conn.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="SELECT id FROM production_plans LEFT JOIN plan_display ON id=plan_id ORDER BY position IS NULL,position,id";
        var ids=new List<long>();
        using(var r=cmd.ExecuteReader())while(r.Read())ids.Add(r.GetInt64(0));
        int old=ids.IndexOf(id);
        if(old<0)throw new InvalidOperationException("批次已移除，请重读清单。");
        ids.RemoveAt(old);
        ids.Insert((int)Math.Clamp((long)old+move,0,ids.Count),id);
        cmd.CommandText="""
            INSERT INTO plan_display(plan_id,position,stage) VALUES($id,$pos,coalesce($stage,0))
            ON CONFLICT(plan_id) DO UPDATE SET position=$pos,stage=coalesce($stage,stage)
            """;
        var key=cmd.Parameters.AddWithValue("$id",0);
        var pos=cmd.Parameters.AddWithValue("$pos",0);
        var state=cmd.Parameters.AddWithValue("$stage",0);
        for(int i=0;i<ids.Count;i++)
        {
            key.Value=ids[i];pos.Value=i;
            state.Value=ids[i]==id && stage.HasValue?stage.Value:DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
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
        cmd.CommandText = "SELECT id, blueprint_type_id, blueprint_name, runs, me, te, material_bonus_percent, time_bonus_percent, activity, note, coalesce(stage,0) FROM production_plans LEFT JOIN plan_display ON id=plan_id ORDER BY position IS NULL,position,id;";
        using var r = cmd.ExecuteReader();
        var list = new List<ProductionPlanItem>();
        while (r.Read())
            list.Add(new ProductionPlanItem(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetDouble(6), r.GetDouble(7), r.GetString(8), r.GetString(9)){Stage=r.GetInt32(10)});
        return list;
    }

    public void ReplaceCostIndices(IReadOnlyList<SystemCostIndexRow> rows, CancellationToken ct=default)
    {
        if (rows.Count==0 || rows.Any(x=>x.SolarSystemId<=0 || string.IsNullOrWhiteSpace(x.Activity)
            || !double.IsFinite(x.CostIndex) || x.CostIndex is <0 or >1))
            throw new InvalidDataException("工业系数为空或无效，保留上次扫描。");
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        ct.ThrowIfCancellationRequested();
        var incoming=rows.Select(x=>x.SolarSystemId).ToHashSet();
        using(var previous=conn.CreateCommand())
        {
            previous.Transaction=tx;
            previous.CommandText="SELECT DISTINCT solar_system_id FROM cost_indices";
            using var systems=previous.ExecuteReader();
            while(systems.Read())
                if(!incoming.Contains(systems.GetInt32(0)))
                    throw new InvalidDataException($"本次缺少上次扫描的星系 #{systems.GetInt32(0)}，保留上次完整批次。");
        }
        using (var del = conn.CreateCommand()) { del.Transaction = tx; del.CommandText = "DELETE FROM cost_indices;"; del.ExecuteNonQuery(); }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR REPLACE INTO cost_indices (solar_system_id, activity, cost_index) VALUES ($s, $a, $idx);";
            var pS = ins.Parameters.Add("$s", SqliteType.Integer);
            var pA = ins.Parameters.Add("$a", SqliteType.Text);
            var pI = ins.Parameters.Add("$idx", SqliteType.Real);
            foreach (var r in rows) { ct.ThrowIfCancellationRequested(); pS.Value = r.SolarSystemId; pA.Value = r.Activity; pI.Value = r.CostIndex; ins.ExecuteNonQuery(); }
        }
        using var daily=conn.CreateCommand();
        daily.Transaction=tx;
        daily.CommandText="""
            DELETE FROM cost_daily WHERE day < $day-364 OR day=$day;
            INSERT INTO cost_daily
            SELECT solar_system_id,$day,$stamp,
              max(CASE WHEN activity='manufacturing' THEN cost_index END),
              max(CASE WHEN activity='researching_material_efficiency' THEN cost_index END),
              max(CASE WHEN activity='researching_time_efficiency' THEN cost_index END),
              max(CASE WHEN activity='copying' THEN cost_index END),
              max(CASE WHEN activity='invention' THEN cost_index END),
              max(CASE WHEN activity='reaction' THEN cost_index END)
            FROM cost_indices GROUP BY solar_system_id;
            """;
        var stamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        daily.Parameters.AddWithValue("$day",stamp/86400);
        daily.Parameters.AddWithValue("$stamp",stamp);
        daily.ExecuteNonQuery();
        ct.ThrowIfCancellationRequested();
        tx.Commit();
        Interlocked.Increment(ref _costVersion);
    }

    public List<(int SystemId,long Stamp,double?[] Values)> CostSamples(int? system=null)
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText=system.HasValue
            ? "SELECT * FROM cost_daily WHERE system=$id AND day>=unixepoch()/86400-364 ORDER BY day"
            : "SELECT * FROM cost_daily WHERE day=(SELECT max(day) FROM cost_daily) AND day>=unixepoch()/86400-364";
        if(system.HasValue)cmd.Parameters.AddWithValue("$id",system.Value);
        using var r=cmd.ExecuteReader();
        var result=new List<(int,long,double?[])>();
        while(r.Read())
        {
            var values=new double?[6];
            for(int i=0;i<6;i++) if(!r.IsDBNull(i+3)) values[i]=r.GetDouble(i+3);
            result.Add((r.GetInt32(0),r.GetInt64(2),values));
        }
        return result;
    }

    int _costVersion;
    public int CostVersion=>Volatile.Read(ref _costVersion);

    public (double? Manufacturing,double? Invention) ContractIndices(int systemId)
    {
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT max(CASE WHEN activity='manufacturing' THEN cost_index END),
                   max(CASE WHEN activity='invention' THEN cost_index END)
            FROM cost_indices WHERE solar_system_id=$id;
            """;
        cmd.Parameters.AddWithValue("$id",systemId);
        using var r=cmd.ExecuteReader();
        r.Read();
        return (r.IsDBNull(0)?null:r.GetDouble(0),r.IsDBNull(1)?null:r.GetDouble(1));
    }

    public IndustryIndex Index(int systemId=30000142,string activity="manufacturing",bool enabled=true,long? now=null)
    {
        if(!enabled)return new(systemId,activity,0,null,"设置已关闭 SCI",true);
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT i.cost_index,d.observed,CASE i.activity
                WHEN 'manufacturing' THEN d.manufacturing WHEN 'reaction' THEN d.reaction
                WHEN 'invention' THEN d.invention WHEN 'copying' THEN d.copying
                WHEN 'researching_material_efficiency' THEN d.material
                WHEN 'researching_time_efficiency' THEN d.duration END
            FROM cost_indices i LEFT JOIN cost_daily d ON d.system=i.solar_system_id
            WHERE i.solar_system_id=$s AND i.activity=$a ORDER BY d.day DESC LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$s",systemId);
        cmd.Parameters.AddWithValue("$a",activity);
        using var r=cmd.ExecuteReader();
        if(!r.Read() || r.IsDBNull(0) || !(r.GetDouble(0) is >=0 and <=1))
            return new(systemId,activity,activity=="invention"?.02:.05,null,"缺指数，默认示例待核",false);
        var rate=r.GetDouble(0);
        if(r.IsDBNull(1) || r.IsDBNull(2) || rate!=r.GetDouble(2) || r.GetInt64(1) is <=0 or >253402300799)
            return new(systemId,activity,rate,null,"采样时间未核",false);
        long stamp=r.GetInt64(1),utc=now??DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool current=stamp<=utc && stamp/86400==utc/86400;
        return new(systemId,activity,rate,stamp,current?"ESI":stamp>utc?"未来时间待核":"过期参考",current);
    }

    public double GetCostIndex(int solarSystemId,string activity) => Index(solarSystemId,activity).Rate;
}
