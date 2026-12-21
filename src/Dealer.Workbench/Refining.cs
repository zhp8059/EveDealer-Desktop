using EveDealer.Core.Services;

namespace Dealer;

internal record Refining(int Basic,int Efficiency,int Ore,int Scrap,decimal Implant,decimal? Standing,Dictionary<int,int>? Skills=null)
{
    internal static Dictionary<string,Dictionary<int,int>> Pilots(string file)
    {
        using var db=Data.Open(file);
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT c.name,c.character_id,coalesce(k.v,'{}'),coalesce(p.skills,'{}'),coalesce(p.auto_skills,1)
            FROM characters c LEFT JOIN character_profiles p ON p.character_id=c.character_id
            LEFT JOIN kv k ON k.k='skills:'||c.character_id ORDER BY c.name
            """;
        using var r=cmd.ExecuteReader();
        Dictionary<string,Dictionary<int,int>> pilots=[];
        while(r.Read())pilots.Add($"{r[0]} · {r[1]}",Schedule.Levels(r.GetString(2),r.GetString(3),r.GetBoolean(4)));
        return pilots;
    }

    internal decimal Rate(decimal facility,int group,int category,out string note)
    {
        int skill=group switch
        {
            // CCP SDE: typeDogma.reprocessingSkillType (790).
            458 or 459 or 460 or 462 or 4513 or 4857 or >=5083 and <=5086 => 60377,
            454 or 455 or 456 or 457 or 469 or 4514 or 4756 or 4759 => 60378,
            452 or 453 or 467 or 4755 => 60379,
            450 or 451 or 461 or 4515 or 4516 or 4757 or 4758 => 60380,
            4029 or 4030 or 4031 => 60381, 468 => 12189, 465 or 903 => 18025,
            1884=>46152,1920=>46153,1921=>46154,1922=>46155,1923=>46156,_=>category==25?0:12196
        };
        List<string> missing=[];
        int Level(int id,int fallback,string name)
        {
            if(Skills!=null && Skills.TryGetValue(id,out int level))return level;
            if(Skills!=null)missing.Add(name);
            return fallback;
        }
        bool scrap = skill == 12196;
        int basic = scrap ? 0 : Level(3385,Basic,"基础");
        int eff = scrap ? 0 : Level(3389,Efficiency,"效率");
        int spec = Level(skill, scrap ? Scrap : Ore, "专精");
        if (Standing != null && facility > 50) throw new ArgumentException("非 NPC 设施请留空声望。");
        var rates = RefiningRates.Calculate(facility, basic, eff, spec, spec, Implant, Standing);
        decimal rate = scrap ? rates.Scrap : rates.Ore;
        string kind=skill switch{12196=>"废金属",18025=>"冰矿",0=>"通用矿石",_=>$"矿石 {skill}"};
        note = scrap ? $"{rate:0.####}% · {kind} · {spec}" : $"{rate:0.####}% · {kind} · {basic}/{eff}/{spec}";
        if(missing.Count>0)note+=" · 模拟补足 "+string.Join("/",missing);
        return rate;
    }
}
