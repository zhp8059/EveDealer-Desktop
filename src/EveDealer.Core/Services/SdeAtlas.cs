using System.IO.Compression;
using System.Text.Json;
using EveDealer.Core.Models;
using MaoshaPort.Common;
using MaoshaPort.Starmap;

namespace EveDealer.Core.Services;

public sealed record SdeAtlas(StarmapResponse Map, JumpShipsResponse Ships)
{
    internal const double MetersPerLy=9_460_730_472_580_800d;
}

public sealed partial class SdeImportService
{
    public static SdeAtlas ReadAtlas(ZipArchive zip, CancellationToken ct = default) =>
        BuildAtlas(zip, ParseTypes(zip,ct), ParseGroups(zip,ct), ParseGates(zip,ct), ct)
        ?? throw new InvalidDataException("缺少星图或跳跃舰船数据。");

    static SdeAtlas? BuildAtlas(ZipArchive zip,List<SdeTypeRecord> types,List<SdeGroupRecord> groups,
        List<SdeStargateRecord> gates,CancellationToken ct)
    {
        if(gates.Count==0 || FindEntry(zip,"typeDogma.jsonl")==null) return null;
        void Read(string file,Action<int,JsonElement> action)
        {
            if(FindEntry(zip,file+".jsonl") is not {} entry) return;
            using var reader = new StreamReader(entry.Open());
            while(reader.ReadLine() is {} line)
            {
                ct.ThrowIfCancellationRequested();
                if(string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                action(TryGetInt(root,"_key",out int id)?id:0,root);
            }
        }
        static LocalizedText Name(JsonElement row)
        {
            var (zh,en)=ReadLocalized(row,"name");
            return new(){Zh=zh,En=en};
        }
        static double Axis(JsonElement p,string key)=>p.GetProperty(key).GetDouble()/SdeAtlas.MetersPerLy;
        var map = new StarmapResponse();
        Read("_sde",(_,r)=>{if(TryGetInt(r,"buildNumber",out int build))map.BuildNumber=build;});
        Read("mapSolarSystems",(id,r)=>
        {
            if(id<=0 || !r.TryGetProperty("position",out var p) || !r.TryGetProperty("position2D",out var q)
                || !TryGetInt(r,"regionID",out int region) || !TryGetInt(r,"constellationID",out int con)
                || !TryGetDouble(r,"securityStatus",out var sec)) return;
            map.Systems.Add(new(){Id=id,Name=Name(r),Security=sec,RegionId=region,ConstellationId=con,
                Position=[Axis(p,"x"),Axis(p,"y"),Axis(p,"z")],Position2d=[Axis(q,"x"),Axis(q,"y")]});
        });
        var ids=map.Systems.Select(s=>s.Id).ToHashSet();
        map.Jumps=gates.Where(g=>ids.Contains(g.FromSystemId)&&ids.Contains(g.ToSystemId))
            .Select(g=>(Math.Min(g.FromSystemId,g.ToSystemId),Math.Max(g.FromSystemId,g.ToSystemId)))
            .Distinct().Select(g=>new List<long>{g.Item1,g.Item2}).ToList();
        var regions=map.Systems.Select(s=>s.RegionId).ToHashSet();
        Read("mapRegions",(id,r)=>{if(regions.Contains(id))map.Regions.Add(new(){Id=id,Name=Name(r)});});
        Read("mapConstellations",(id,r)=>{
            if(TryGetInt(r,"regionID",out int region)&&regions.Contains(region))
                map.Constellations.Add(new(){Id=id,Name=Name(r),RegionId=region});
        });
        var ships=new JumpShipsResponse();
        var catalog=types.ToDictionary(t=>t.TypeId);
        var hulls=groups.Where(g=>g.CategoryId==6).ToDictionary(g=>g.GroupId);
        Read("typeDogma",(id,r)=>
        {
            if(!catalog.TryGetValue(id,out var t)||!t.Published||!hulls.TryGetValue(t.GroupId,out var group)
                || !r.TryGetProperty("dogmaAttributes",out var attributes))return;
            var values=attributes.EnumerateArray().ToDictionary(a=>a.GetProperty("attributeID").GetInt32(),a=>a.GetProperty("value").GetDouble());
            if(!values.TryGetValue(867,out var range)||range<=0||!values.TryGetValue(868,out var cost)||cost<=0
                ||!catalog.TryGetValue((int)values.GetValueOrDefault(866),out var fuel))return;
            ships.Ships.Add(new(){TypeId=id,Name=new(){En=t.NameEn,Zh=t.NameZh},GroupId=t.GroupId,
                GroupName=new(){En=group.NameEn,Zh=group.NameZh},BaseRangeLy=range,FuelPerLy=cost,
                FuelTypeId=fuel.TypeId,FuelName=new(){En=fuel.NameEn,Zh=fuel.NameZh},FatigueMultiplier=values.GetValueOrDefault(1971,1)});
        });
        return map.Jumps.Count>0 && ships.Ships.Count>0 ? new(map,ships) : null;
    }
}
