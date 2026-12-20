using EveDealer.Core.Storage;
using Microsoft.Data.Sqlite;

namespace EveDealer.Core.Services;

public static class MainScheduleSnapshotLoader
{
    static string Scope(string ownerType,long ownerId)=>
        ownerType.StartsWith("corp",StringComparison.OrdinalIgnoreCase)?$"corp:{ownerId}":$"char:{ownerId}";

    public static ScheduleSnapshot Load(DealerDb db,IReadOnlyList<ScheduleOrder> orders,bool useStock=false,long? site=null,bool allBlueprints=false,IReadOnlyDictionary<long,ManualSkillProfile>? manualSkills=null)
    {
        ArgumentNullException.ThrowIfNull(db);ArgumentNullException.ThrowIfNull(orders);
        if(site is <=0)throw new ArgumentException("地点 ID 必须为正数。");
        using var conn=db.OpenConnection();
        using var tx=conn.BeginTransaction(deferred:true);
        using var cmd=conn.CreateCommand();cmd.Transaction=tx;

        var occupied=new Dictionary<long,int>();
        cmd.CommandText="""
            SELECT installer_id,count(distinct job_id) FROM industry_jobs
            WHERE status IN ('active','paused','ready') AND activity_id=1 GROUP BY installer_id
            """;
        using(var reader=cmd.ExecuteReader())
            while(reader.Read())occupied[reader.GetInt64(0)]=reader.GetInt32(1);
        var pilots=new List<SchedulePilot>();
        var skillsByPilot=new Dictionary<long,Dictionary<int,int>>();
        cmd.CommandText="""
            SELECT c.character_id,c.name,coalesce(c.corporation_id,0),s.skill_id,s.active_skill_level
            FROM characters c LEFT JOIN character_skills s ON s.character_id=c.character_id
            ORDER BY c.character_id,s.skill_id
            """;
        var rows=new Dictionary<long,(string Name,long Corp)>();
        using(var reader=cmd.ExecuteReader())
            while(reader.Read())
            {
                long id=reader.GetInt64(0);
                rows[id]=(reader.GetString(1),reader.GetInt64(2));
                if(!skillsByPilot.TryGetValue(id,out var skills))skillsByPilot[id]=skills=new Dictionary<int,int>();
                if(!reader.IsDBNull(3))skills[reader.GetInt32(3)]=reader.GetInt32(4);
            }
        foreach(var (id,(name,corp)) in rows)
        {
            var skills=new Dictionary<int,int>(skillsByPilot[id]);
            if(manualSkills is not null && manualSkills.TryGetValue(id,out var manual))
            {
                if(!manual.UseEsiActiveSkills)skills.Clear();
                foreach(var (skill,level) in manual.Skills)skills[skill]=Math.Clamp(level,0,5);
            }
            int slots=Math.Max(0,ManufacturingScheduler.ManufacturingSlots(skills)-occupied.GetValueOrDefault(id));
            pilots.Add(new(id,name,corp,skills,Enumerable.Repeat(0L,slots).ToArray()));
        }

        var jobScopes=new HashSet<(string Scope,long BlueprintId)>();
        cmd.CommandText="""
            SELECT owner_id,owner_type,blueprint_id FROM industry_jobs
            WHERE status IN ('active','ready','paused')
            """;
        using(var reader=cmd.ExecuteReader())
            while(reader.Read())jobScopes.Add((Scope(reader.GetString(1),reader.GetInt64(0)),reader.GetInt64(2)));
        var wanted=new HashSet<BlueprintKey>(orders.Select(o=>new BlueprintKey(o.Scope,o.BlueprintTypeId,o.InstanceId)));
        var blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>();
        cmd.CommandText="""
            SELECT b.owner_id,b.owner_type,b.item_id,b.type_id,b.quantity,b.time_efficiency,b.material_efficiency,
                   a.time_seconds
            FROM blueprints b LEFT JOIN sde_blueprint_activities a
              ON a.blueprint_type_id=b.type_id AND a.activity='manufacturing'
            """;
        using(var reader=cmd.ExecuteReader())
            while(reader.Read())
            {
                string scope=Scope(reader.GetString(1),reader.GetInt64(0));long item=reader.GetInt64(2);int type=reader.GetInt32(3);
                var key=new BlueprintKey(scope,type,item);
                if(!allBlueprints && !wanted.Contains(key))continue;
                blueprints[key]=new(item,type,reader.GetInt32(6),reader.GetInt32(5),reader.GetInt64(4),reader.GetInt64(4),
                    jobScopes.Contains((scope,item)),reader.IsDBNull(7)?null:reader.GetInt64(7));
            }

        var recipes=new Dictionary<int,ScheduleRecipe>();
        var recipeTypes=orders.Select(o=>o.BlueprintTypeId);
        if(allBlueprints)recipeTypes=recipeTypes.Concat(blueprints.Keys.Select(k=>k.BlueprintTypeId));
        foreach(int type in recipeTypes.Distinct())
        {
            var products=new List<ScheduleProduct>();
            cmd.Parameters.Clear();cmd.Parameters.AddWithValue("$type",type);
            cmd.CommandText="""
                SELECT product_type_id,coalesce(probability,1)=1,quantity FROM sde_activity_products
                WHERE blueprint_type_id=$type AND activity='manufacturing' AND quantity>0 ORDER BY product_type_id
                """;
            using(var reader=cmd.ExecuteReader())
                while(reader.Read())products.Add(new(reader.GetInt32(0),reader.GetBoolean(1),reader.GetInt64(2)));
            var materials=new List<ScheduleMaterial>();
            cmd.CommandText="""
                SELECT m.material_type_id,coalesce(nullif(t.name_zh,''),nullif(t.name_en,''),'材料 #'||m.material_type_id),m.quantity
                FROM sde_activity_materials m LEFT JOIN sde_types t ON t.type_id=m.material_type_id
                WHERE m.blueprint_type_id=$type AND m.activity='manufacturing' ORDER BY m.material_type_id
                """;
            using(var reader=cmd.ExecuteReader())
                while(reader.Read())materials.Add(new(reader.GetInt32(0),reader.GetString(1),reader.GetInt64(2)));
            var skills=new List<ScheduleSkillRequirement>();
            cmd.CommandText="""
                SELECT s.skill_type_id,s.level,coalesce(nullif(t.name_zh,''),nullif(t.name_en,''),'技能 #'||s.skill_type_id)
                FROM sde_activity_skills s LEFT JOIN sde_types t ON t.type_id=s.skill_type_id
                WHERE s.blueprint_type_id=$type AND s.activity='manufacturing' ORDER BY s.skill_type_id
                """;
            using(var reader=cmd.ExecuteReader())
                while(reader.Read())skills.Add(new(reader.GetInt32(0),reader.GetInt32(1),reader.GetString(2)));
            if(products.Count>0 || materials.Count>0 || skills.Count>0)recipes[type]=new(type,products,materials,skills);
        }

        var stock=new Dictionary<string,IReadOnlyDictionary<int,long>>(StringComparer.Ordinal);
        if(useStock)
            foreach(var scope in orders.Select(o=>o.Scope).Distinct())
            {
                cmd.Parameters.Clear();
                bool corporation=scope.StartsWith("corp:",StringComparison.Ordinal);
                if(!long.TryParse(scope[(scope.IndexOf(':')+1)..],out long owner))continue;
                cmd.Parameters.AddWithValue("$owner",owner);
                cmd.Parameters.AddWithValue("$type",corporation?"corporation":"character");
                if(site.HasValue)
                {
                    cmd.Parameters.AddWithValue("$site",site.Value);
                    cmd.CommandText="""
                        WITH RECURSIVE locations(id) AS (
                            SELECT $site UNION
                            SELECT a.item_id FROM assets a JOIN locations l ON a.location_id=l.id
                            WHERE a.owner_id=$owner AND a.owner_type=$type
                        )
                        SELECT type_id,sum(quantity) FROM assets WHERE owner_id=$owner AND owner_type=$type AND quantity>0
                        AND location_id IN (SELECT id FROM locations) GROUP BY type_id
                        """;
                }
                else
                {
                    cmd.CommandText="SELECT type_id,sum(quantity) FROM assets WHERE owner_id=$owner AND owner_type=$type AND quantity>0 GROUP BY type_id";
                }
                var balances=new Dictionary<int,long>();
                using var reader=cmd.ExecuteReader();
                while(reader.Read())balances[reader.GetInt32(0)]=reader.GetInt64(1);
                stock[scope]=balances;
            }
        return new() { Pilots=pilots,Blueprints=blueprints,Recipes=recipes,StockByScope=stock };
    }

    public static IReadOnlyList<ShoppingStockLocation> LoadStockLocations(DealerDb db,IEnumerable<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(db);ArgumentNullException.ThrowIfNull(scopes);
        var rows=new List<ShoppingStockLocation>();
        using var conn=db.OpenConnection();using var tx=conn.BeginTransaction(deferred:true);
        foreach(var scope in scopes.Distinct(StringComparer.Ordinal))
        {
            bool corporation=scope.StartsWith("corp:",StringComparison.Ordinal);
            if(!long.TryParse(scope[(scope.IndexOf(':')+1)..],out long owner))continue;
            using var cmd=conn.CreateCommand();cmd.Transaction=tx;
            cmd.Parameters.AddWithValue("$owner",owner);cmd.Parameters.AddWithValue("$type",corporation?"corporation":"character");
            cmd.CommandText="""
                WITH RECURSIVE up(owner_id,owner_type,item_id,type_id,quantity,site_id,depth) AS (
                    SELECT a.owner_id,a.owner_type,a.item_id,a.type_id,a.quantity,a.location_id,0
                    FROM assets a WHERE a.owner_id=$owner AND a.owner_type=$type AND a.quantity>0
                    UNION ALL
                    SELECT u.owner_id,u.owner_type,u.item_id,u.type_id,u.quantity,p.location_id,u.depth+1
                    FROM up u JOIN assets p ON p.owner_id=u.owner_id AND p.owner_type=u.owner_type AND p.item_id=u.site_id
                    WHERE u.depth<32 AND p.location_id<>u.site_id
                )
                SELECT u.type_id,u.site_id,sum(u.quantity) FROM up u
                WHERE NOT EXISTS(SELECT 1 FROM assets parent WHERE parent.owner_id=u.owner_id AND parent.owner_type=u.owner_type AND parent.item_id=u.site_id)
                GROUP BY u.type_id,u.site_id ORDER BY u.site_id,u.type_id
                """;
            using var reader=cmd.ExecuteReader();
            while(reader.Read())rows.Add(new(scope,reader.GetInt32(0),reader.GetInt64(1),reader.GetInt64(2)));
        }
        return rows;
    }

    public static IReadOnlyDictionary<int,decimal> LoadCargoVolumes(DealerDb db,IEnumerable<int> typeIds)
    {
        ArgumentNullException.ThrowIfNull(db);ArgumentNullException.ThrowIfNull(typeIds);
        var volumes=new Dictionary<int,decimal>();
        using var conn=db.OpenConnection();
        foreach(var chunk in typeIds.Where(id=>id>0).Distinct().Chunk(400))
        {
            using var cmd=conn.CreateCommand();
            for(int i=0;i<chunk.Length;i++)cmd.Parameters.AddWithValue($"$t{i}",chunk[i]);
            cmd.CommandText=$"SELECT type_id,CASE WHEN packaged_volume>0 THEN packaged_volume ELSE volume END FROM sde_types WHERE type_id IN ({string.Join(",",chunk.Select((_,i)=>$"$t{i}"))})";
            using var reader=cmd.ExecuteReader();while(reader.Read())volumes[reader.GetInt32(0)]=(decimal)reader.GetDouble(1);
        }
        return volumes;
    }

    public static IReadOnlyDictionary<long,string> LoadLocationLabels(DealerDb db,IEnumerable<long> locationIds)
    {
        ArgumentNullException.ThrowIfNull(db);ArgumentNullException.ThrowIfNull(locationIds);
        var labels=new Dictionary<long,string>();
        using var conn=db.OpenConnection();
        var tables=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using(var list=conn.CreateCommand())
        {
            list.CommandText="SELECT name FROM sqlite_master WHERE type='table'";
            using var r=list.ExecuteReader();while(r.Read())tables.Add(r.GetString(0));
        }
        foreach(var chunk in locationIds.Where(id=>id>0).Distinct().Chunk(400))
        {
            string marks=string.Join(",",Enumerable.Range(0,chunk.Length).Select(i=>$"$id{i}"));
            using var cmd=conn.CreateCommand();
            for(int i=0;i<chunk.Length;i++)cmd.Parameters.AddWithValue($"$id{i}",chunk[i]);
            if(tables.Contains("universe_names"))
            {
                cmd.CommandText=$"SELECT id,name FROM universe_names WHERE id IN ({marks})";
                using var r=cmd.ExecuteReader();while(r.Read()){string name=r.GetString(1).Trim();if(name.Length>0)labels.TryAdd(r.GetInt64(0),name);}
            }
            if(tables.Contains("corp_structures"))
            {
                cmd.CommandText=$"SELECT structure_id,name FROM corp_structures WHERE structure_id IN ({marks})";
                using var r=cmd.ExecuteReader();while(r.Read()){string name=r.GetString(1).Trim();if(name.Length>0)labels.TryAdd(r.GetInt64(0),name);}
            }
            var systemIds=chunk.Where(id=>id<=int.MaxValue).Select(id=>(int)id).ToArray();
            if(systemIds.Length>0)
            {
                cmd.Parameters.Clear();
                string systemMarks=string.Join(",",systemIds.Select((_,i)=>$"$sys{i}"));
                for(int i=0;i<systemIds.Length;i++)cmd.Parameters.AddWithValue($"$sys{i}",systemIds[i]);
                cmd.CommandText=$"SELECT system_id,CASE WHEN trim(name_zh)<>'' THEN name_zh ELSE name_en END FROM sde_solar_systems WHERE system_id IN ({systemMarks})";
                using var r=cmd.ExecuteReader();while(r.Read()){string name=r.GetString(1).Trim();if(name.Length>0)labels.TryAdd(r.GetInt32(0),name);}
            }
        }
        return labels;
    }
}
