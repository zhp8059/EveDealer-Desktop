using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace EveDealer.Core.Services;

public sealed record BattleLandmark(int Id,string Kind,string Label,BattlePoint Position);

public sealed partial class SdeImportService
{
    sealed record MapObject(int _key,int solarSystemID,int celestialIndex,int orbitIndex,LocalPosition? position,GateTarget? destination);
    sealed record GateTarget(int solarSystemID);
    sealed record LocalPosition(double? x,double? y,double? z);

    static async Task WriteLandmarks(ZipArchive zip,SqliteTransaction tx,CancellationToken ct,bool gatesOnly=false)
    {
        using var cmd=tx.Connection!.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="INSERT OR REPLACE INTO sde_landmarks(system_id,object_id,kind,planet,moon,x,y,z,destination_system_id) VALUES ($s,$id,$k,$p,$m,$x,$y,$z,$dest)";
        var system=cmd.Parameters.Add("$s",SqliteType.Integer);
        var id=cmd.Parameters.Add("$id",SqliteType.Integer);
        var kind=cmd.Parameters.Add("$k",SqliteType.Text);
        var planet=cmd.Parameters.Add("$p",SqliteType.Integer);
        var moon=cmd.Parameters.Add("$m",SqliteType.Integer);
        var x=cmd.Parameters.Add("$x",SqliteType.Real);
        var y=cmd.Parameters.Add("$y",SqliteType.Real);
        var z=cmd.Parameters.Add("$z",SqliteType.Real);
        var target=cmd.Parameters.Add("$dest",SqliteType.Integer);
        cmd.Prepare();
        foreach(var (name,symbol) in new[]{("mapStars","sun"),("mapPlanets","planet"),("mapMoons","moon"),("npcStations","station"),("mapStargates","stargate")})
        {
            if(gatesOnly && symbol!="stargate")continue;
            if(FindEntry(zip,name+".jsonl") is not {} entry)continue;
            kind.Value=symbol;
            using var input=entry.Open();
            // Stream top-level JSONL objects. Retain no orbital statistics or system-wide lists in memory.
            await foreach(var row in JsonSerializer.DeserializeAsyncEnumerable<MapObject>(input,topLevelValues:true,cancellationToken:ct))
            {
                ct.ThrowIfCancellationRequested();
                if(row is not {_key:>0,solarSystemID:>0})continue;
                // mapStars omits position for the primary sun at the system origin.
                var pos=row.position??(symbol=="sun"?new LocalPosition(0,0,0):null);
                if(pos is not {x:double px,y:double py,z:double pz} || !new BattlePoint(px,py,pz).Valid)continue;
                target.Value=row.destination is { solarSystemID:>0 } gate ? gate.solarSystemID : DBNull.Value;
                system.Value=row.solarSystemID;id.Value=row._key;
                planet.Value=row.celestialIndex;moon.Value=row.orbitIndex;
                x.Value=px;y.Value=py;z.Value=pz;
                cmd.ExecuteNonQuery();
            }
        }
    }

    static readonly string[] Digits=["","I","II","III","IV","V","VI","VII","VIII","IX"];
    static string PlanetNumber(int index) => index is >0 and <40 ? new string('X',index/10)+Digits[index%10] : index.ToString();

    public Dictionary<int,string> MoonNames(IReadOnlyCollection<int> ids)
    {
        Dictionary<int,string> names = new();
        if (ids.Count == 0) return names;
        using var db = _db.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT object_id,COALESCE(NULLIF(name_zh,''),name_en),planet,moon
            FROM sde_landmarks JOIN sde_solar_systems USING(system_id)
            WHERE kind='moon' AND object_id IN (SELECT value FROM json_each($ids))
              AND planet>0 AND moon>0
            """;
        cmd.Parameters.AddWithValue("$ids",JsonSerializer.Serialize(ids));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            names[reader.GetInt32(0)] = $"{reader.GetString(1)} {PlanetNumber(reader.GetInt32(2))} · 卫星 {reader.GetInt32(3)}";
        return names;
    }

    public BattleLandmark[] Landmarks(int systemId)
    {
        using var db=_db.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT object_id,kind,planet,moon,x,y,z,name,COALESCE(NULLIF(s.name_zh,''),NULLIF(s.name_en,''),'#'||destination_system_id)
                 ,COALESCE(NULLIF(home.name_zh,''),NULLIF(home.name_en,''),'#'||l.system_id)
            FROM sde_landmarks l
            LEFT JOIN sde_solar_systems home ON home.system_id=l.system_id
            LEFT JOIN sde_station_names ON station_id=object_id
            LEFT JOIN sde_solar_systems s ON s.system_id=destination_system_id
            WHERE l.system_id=$s
            ORDER BY CASE kind WHEN 'stargate' THEN 0 WHEN 'station' THEN 1 WHEN 'sun' THEN 2 WHEN 'planet' THEN 3 ELSE 4 END,object_id
            """;
        cmd.Parameters.AddWithValue("$s",systemId);
        using var reader=cmd.ExecuteReader();
        var result=new List<BattleLandmark>();
        while(reader.Read())
        {
            var id=reader.GetInt32(0);
            var kind=reader.GetString(1);
            var star=reader.GetString(9);
            int index=reader.GetInt32(2);
            var planet=PlanetNumber(index);
            var label=kind switch{
                "sun"=>$"{star} 恒星",
                "stargate"=>reader.IsDBNull(8)?$"星门 #{id}":$"星门 → {reader.GetString(8)}",
                "planet"=>$"{star} {planet}",
                "moon"=>$"{star} {planet} · 卫星 {reader.GetInt32(3)}",
                _=>reader.IsDBNull(7)?$"空间站 #{id}":reader.GetString(7)};
            result.Add(new(id,kind,label,new(reader.GetDouble(4),reader.GetDouble(5),reader.GetDouble(6))));
        }
        return result.ToArray();
    }
}
