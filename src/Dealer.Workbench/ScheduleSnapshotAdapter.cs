using EveDealer.Core.Services;
using Microsoft.Data.Sqlite;

namespace Dealer;

internal static class ScheduleSnapshotAdapter
{
    internal static ScheduleSnapshot Load(string file,IReadOnlyList<Work> orders,bool dependencies,bool useStock,long? site)
    {
        using var db=Data.Open(file);
        using var tx=db.BeginTransaction(deferred:true);
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        var pilots=new List<SchedulePilot>();
        cmd.CommandText="""
            SELECT c.character_id,c.name,coalesce(c.corporation_id,0),coalesce(p.auto_skills,1),
            coalesce(p.skills,'{}'),coalesce(k.v,'{}'),
            (SELECT count(distinct job_id) FROM industry_jobs WHERE installer_id=c.character_id
             AND status IN ('active','paused','ready') AND activity_id=1)
            FROM characters c LEFT JOIN character_profiles p ON p.character_id=c.character_id
            LEFT JOIN kv k ON k.k='skills:'||c.character_id ORDER BY c.character_id
            """;
        using(var r=cmd.ExecuteReader())
            while(r.Read())
            {
                var skills=Schedule.Levels(r.GetString(5),r.GetString(4),r.GetBoolean(3));
                int slots=SkillRow.Manufacturing(skills)-r.GetInt32(6);
                pilots.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),skills,Enumerable.Repeat(0L,Math.Max(slots,0)).ToArray()));
            }

        var blueprints=new Dictionary<BlueprintKey,ScheduleBlueprint>();
        var recipes=new Dictionary<int,ScheduleRecipe>();
        foreach(var order in orders)
        {
            var key=new BlueprintKey(order.Blueprint.Scope,order.Blueprint.Type,order.Blueprint.Id);
            if(!blueprints.ContainsKey(key))
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$scope",order.Blueprint.Scope);
                cmd.Parameters.AddWithValue("$id",order.Blueprint.Id);
                cmd.Parameters.AddWithValue("$type",order.Blueprint.Type);
                cmd.CommandText="""
                    SELECT b.quantity,b.runs,b.time_efficiency,b.material_efficiency,a.time,
                    EXISTS(SELECT 1 FROM industry_jobs j WHERE j.scope=b.scope AND j.blueprint_id=b.item_id
                           AND j.status IN ('active','ready','paused'))
                    FROM blueprints b LEFT JOIN blueprint_activities a ON a.blueprint_type_id=b.type_id AND a.activity='manufacturing'
                    WHERE b.scope=$scope AND b.item_id=$id AND b.type_id=$type
                    """;
                using var reader=cmd.ExecuteReader();
                if(reader.Read())
                {
                    long quantity=reader.IsDBNull(0)?0:reader.GetInt64(0);
                    long runs=reader.IsDBNull(1)?-1:reader.GetInt64(1);
                    int? te=reader.IsDBNull(2)?null:reader.GetInt32(2);
                    int? me=reader.IsDBNull(3)?null:reader.GetInt32(3);
                    long? time=reader.IsDBNull(4)?null:reader.GetInt64(4);
                    blueprints[key]=new(order.Blueprint.Id,order.Blueprint.Type,me,te,quantity,runs,reader.GetBoolean(5),time);
                }
            }
            int type=order.Blueprint.Type;
            if(recipes.ContainsKey(type))continue;
            var products=new List<ScheduleProduct>();
            cmd.Parameters.Clear();cmd.Parameters.AddWithValue("$type",type);
            cmd.CommandText="""
                SELECT product_type_id,coalesce(probability,1)=1,quantity FROM activity_products
                WHERE blueprint_type_id=$type AND activity='manufacturing' AND quantity>0 ORDER BY product_type_id
                """;
            using(var reader=cmd.ExecuteReader())
                while(reader.Read())products.Add(new(reader.GetInt32(0),reader.GetBoolean(1),reader.GetInt64(2)));
            var materials=new List<ScheduleMaterial>();
            cmd.CommandText="""
                SELECT m.material_type_id,coalesce(p.name,p.name_en,'材料'),m.quantity
                FROM activity_materials m LEFT JOIN types p ON p.type_id=m.material_type_id
                WHERE m.blueprint_type_id=$type AND m.activity='manufacturing' ORDER BY m.material_type_id
                """;
            using(var reader=cmd.ExecuteReader())
                while(reader.Read())materials.Add(new(reader.GetInt32(0),reader.GetString(1),reader.GetInt64(2)));
            var skills=new List<ScheduleSkillRequirement>();
            cmd.CommandText="""
                SELECT s.skill_type_id,s.level,coalesce(t.name,t.name_en,'技能')
                FROM activity_skills s LEFT JOIN types t ON t.type_id=s.skill_type_id
                WHERE s.blueprint_type_id=$type AND s.activity='manufacturing' ORDER BY s.skill_type_id
                """;
            using(var reader=cmd.ExecuteReader())
                while(reader.Read())skills.Add(new(reader.GetInt32(0),reader.GetInt32(1),reader.GetString(2)));
            if(products.Count>0 || materials.Count>0 || skills.Count>0)
                recipes[type]=new(type,products,materials,skills);
        }

        var stock=new Dictionary<string,IReadOnlyDictionary<int,long>>(StringComparer.Ordinal);
        if(dependencies && useStock)
            foreach(string scope in orders.Select(o=>o.Blueprint.Scope).Distinct())
                stock[scope]=Materials.StockAt(tx,scope,site);
        return new() { Pilots=pilots,Blueprints=blueprints,Recipes=recipes,StockByScope=stock };
    }
}
