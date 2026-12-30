using System.Text.Json;
using System.IO.Compression;
using Dealer.TQ;
using J = System.Text.Json.JsonElement;

if (args.Length != 2)
    throw new ArgumentException("Tools <CCP JSONL zip 或 latest> <catalog.json.gz>");
var db = new Catalog();
using var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
{
    Timeout = TimeSpan.FromMinutes(8)
};
http.DefaultRequestHeaders.UserAgent.ParseAdd("EveDealer-TQ-Modules/2.0 (+https://github.com/zhp8059/EveDealer-Desktop-Releases)");
using var zip = args[0] == "latest" ? null : ZipFile.OpenRead(args[0]);
string root = "https://sde.evetech.net/tranquility/";
if (zip == null)
{
    var latest = JsonSerializer.Deserialize<J>(await http.GetStringAsync(root + "latest/"));
    string release = latest.GetProperty("release").GetString()!;
    if (!System.Text.RegularExpressions.Regex.IsMatch(release, @"^\d{8}T\d{6}Z$"))
        throw new InvalidDataException("CCP release");
    root += release + "/";
    db.Build = latest.GetProperty("buildNumber").GetInt64();
}

void Each(string table, Action<int, J> use)
{
    Console.WriteLine(table);
    using var input = zip == null ? http.GetStreamAsync(root + table + ".jsonl").GetAwaiter().GetResult() : zip.GetEntry(table + ".jsonl")?.Open() ?? throw new InvalidDataException(table);
    using var r = new StreamReader(input);
    while (r.ReadLine()is string line)
    {
        using var d = JsonDocument.Parse(line);
        J x = d.RootElement;
        use(table == "_sde" ? 0 : x.GetProperty("_key").GetInt32(), x);
    }
}

static int I(J e, string k, int alt = 0) => e.TryGetProperty(k, out var v) ? v.GetInt32() : alt;
static decimal? N(J e, string k) => e.TryGetProperty(k, out var v) && v.TryGetDecimal(out var value) ? value : null;
static string Name(J x, string lang = "zh") => x.TryGetProperty("name", out var n) && n.TryGetProperty(lang, out var t) ? t.GetString() ?? "" : "";
if (zip != null)
    Each("_sde", (_, x) => db.Build = x.GetProperty("buildNumber").GetInt64());
Dictionary<int, int> cats = [], classes = [], regions = [];
Each("groups", (k, x) =>
{
    cats[k] = I(x, "categoryID");
    db.Groups[k] = Name(x);
});
Each("marketGroups", (k, x) => db.MarketTree[k] = new(Name(x).Length > 0 ? Name(x) : Name(x, "en"), I(x, "parentGroupID")));
Each("mapPlanets", (k, x) =>
{
    var sys = I(x, "solarSystemID");
    if (!db.Planets.TryGetValue(sys, out var list))
        db.Planets[sys] = list = [];
    list.Add(new(k, sys, I(x, "celestialIndex"), I(x, "typeID")));
});
Each("types", (k, x) =>
{
    int g = I(x, "groupID");
    if (I(x, "marketGroupID") > 0)
        db.MarketGroup[k] = I(x, "marketGroupID");
    if (N(x, "packagedVolume")is decimal vol)
        db.Packaged[k] = vol;
    db.Items[k] = new(k, Name(x), Name(x, "en"), g, cats.GetValueOrDefault(g), I(x, "portionSize", 1), N(x, "volume"), N(x, "mass"), N(x, "capacity"), x.TryGetProperty("published", out var p) && p.GetBoolean());
});
Each("mapRegions", (k, x) =>
{
    db.Regions[k] = Name(x).Length > 0 ? Name(x) : Name(x, "en");
    regions[k] = I(x, "wormholeClassID");
});
Each("mapConstellations", (k, x) => classes[k] = I(x, "wormholeClassID", regions.GetValueOrDefault(I(x, "regionID"))));
Each("mapSolarSystems", (k, x) =>
{
    var p = x.GetProperty("position");
    db.Systems[k] = new(k, Name(x).Length > 0 ? Name(x) : Name(x, "en"), Name(x, "en"), I(x, "regionID"), x.TryGetProperty("securityStatus", out var sec) ? sec.GetDouble() : -1, I(x, "wormholeClassID", classes.GetValueOrDefault(I(x, "constellationID"))), p.GetProperty("x").GetDouble(), p.GetProperty("z").GetDouble());
});
Each("mapSecondarySuns", (k, x) => db.Suns[I(x, "solarSystemID")] = I(x, "effectBeaconTypeID", I(x, "typeID")));
Each("npcStations", (k, x) => db.Stations[k] = I(x, "solarSystemID"));
Each("mapStargates", (k, x) =>
{
    int f = I(x, "solarSystemID");
    if (!db.Gates.ContainsKey(f))
        db.Gates[f] = [];
    db.Gates[f].Add(I(x.GetProperty("destination"), "solarSystemID"));
});
Each("typeMaterials", (k, x) =>
{
    if (x.TryGetProperty("materials", out var m))
        db.Materials[k] = m.EnumerateArray().ToDictionary(a => I(a, "materialTypeID"), a => (long)I(a, "quantity"));
});
Each("compressibleTypes", (k, x) => db.Compressed[k] = I(x, "compressedTypeID"));
Each("planetSchematics", (k, x) =>
{
    var t = x.GetProperty("types").EnumerateArray().ToArray();
    var o = t.Single(y => !y.GetProperty("isInput").GetBoolean());
    int id = I(o, "_key");
    db.PI[id] = new(k, id, I(o, "quantity"), I(x, "cycleTime"), t.Where(y => y.GetProperty("isInput").GetBoolean()).ToDictionary(y => I(y, "_key"), y => (long)I(y, "quantity")), x.GetProperty("pins").EnumerateArray().Select(y => y.GetInt32()).ToArray());
});
Each("blueprints", (k, x) =>
{
    var actions=x.GetProperty("activities");
    Dictionary<int,int> Needs(J work)=>work.TryGetProperty("skills",out var sk)?sk.EnumerateArray().GroupBy(v=>I(v,"typeID")).ToDictionary(g=>g.Key,g=>g.Max(v=>I(v,"level"))):[];
    if(actions.TryGetProperty("copying",out var copy))db.CopySeconds[k]=I(copy,"time");
    if(actions.TryGetProperty("research_material",out var rm))db.ResearchME[k]=I(rm,"time");
    if(actions.TryGetProperty("research_time",out var rt))db.ResearchTE[k]=I(rt,"time");
    if(actions.TryGetProperty("invention",out var research))db.InventSkills[k]=Needs(research);
    if(actions.TryGetProperty("reaction",out var reaction) && reaction.TryGetProperty("materials",out var req) && reaction.TryGetProperty("products",out var prod) && prod.GetArrayLength()==1)
    {
        int product=I(prod[0],"typeID");
        db.Reactions.TryAdd(product,new(k,product,I(prod[0],"quantity"),I(reaction,"time"),req.EnumerateArray().GroupBy(v=>I(v,"typeID")).ToDictionary(g=>g.Key,g=>g.Sum(v=>(long)I(v,"quantity"))),[]));
    }
    if (x.GetProperty("activities").TryGetProperty("invention", out var inv) && inv.TryGetProperty("products", out var output) && inv.TryGetProperty("materials", out var input))
    {
        foreach (var bpc in output.EnumerateArray())
        {
            int target = I(bpc, "typeID");
            if (N(bpc, "probability")is decimal chance && chance > 0)
                db.Inventions.TryAdd(target, new(k, target, I(bpc, "quantity"), I(inv, "time"), chance, input.EnumerateArray().GroupBy(v => I(v, "typeID")).ToDictionary(g => g.Key, g => g.Sum(v => (long)I(v, "quantity")))));
        }
    }

    if (!x.GetProperty("activities").TryGetProperty("manufacturing", out var a) || !a.TryGetProperty("materials", out var m) || !a.TryGetProperty("products", out var p) || p.GetArrayLength() != 1)
        return;
    int id = I(p[0], "typeID");
    if(!db.Manufacturing.ContainsKey(id))db.BuildSkills[id]=Needs(a);
    db.Manufacturing.TryAdd(id, new(k, id, I(p[0], "quantity"), I(a, "time"), m.EnumerateArray().GroupBy(y => I(y, "typeID")).ToDictionary(g => g.Key, g => g.Sum(y => (long)I(y, "quantity"))), []));
});
var suns = db.Suns.Values.ToHashSet();
Each("typeDogma", (k, x) =>
{
    if (!x.TryGetProperty("dogmaAttributes", out var attr) || !db.Items.TryGetValue(k, out var item))
        return;
    var a = attr.EnumerateArray().Where(v => v.GetProperty("value").TryGetDecimal(out _)).ToDictionary(v => I(v, "attributeID"), v => v.GetProperty("value").GetDecimal());
    int A(int key) => (int)a.GetValueOrDefault(key);
    if (item.Group == 988 && item.En.StartsWith("Wormhole "))
        db.Holes.Add(new(k, item.En.Split(' ').Last(), A(1381), A(1382), (long)a.GetValueOrDefault(1383), (long)a.GetValueOrDefault(1385), (long)a.GetValueOrDefault(1384)));
    Dictionary<int, int> req = [];
    foreach (var(s, l)in new[]
    {
        (182, 277),
        (183, 278),
        (184, 279),
        (1285, 1286),
        (1289, 1287),
        (1290, 1288)
    }

    )
        if (A(s) > 0 && A(l) > 0)
            req[A(s)] = A(l);
    if (req.Count > 0)
        db.Required[k] = req;
    var keep = a.Where(q => suns.Contains(k) || q.Key is 11 or 15 or 30 or 48 or 49 or 50 or 1132 or 1137 or 790 or 6 or 12 or 13 or 14 or 1367 or 1368 or 1112 or 1113 or 1114 or 1124 or 2600 or 2601 or 2602 or 6364).ToDictionary();
    if (keep.Count > 0)
        db.Attributes[k] = keep;
});
var effectIds = suns.SelectMany(id => (db.Attributes.GetValueOrDefault(id) ?? []).Keys).ToHashSet();
Each("dogmaAttributes", (k, x) =>
{
    if (!effectIds.Contains(k))
        return;
    db.EffectNames[k] = x.TryGetProperty("displayName", out var name) && name.TryGetProperty("zh", out var zh) ? zh.GetString()! : x.GetProperty("name").GetString()!;
});
var tmp = args[1] + ".building";
using (var data = new GZipStream(File.Create(tmp), CompressionLevel.Optimal))
    JsonSerializer.Serialize(data, db);
var check = Catalog.Load(File.OpenRead(tmp));
if (check.Inventions.Count == 0 || check.Planets.Count < 5000 || check.MarketTree.Count == 0)
    throw new InvalidDataException("缺少发明、行星或市场目录");
if (check.Systems[30000142].Security < .45 || check.PI.Count < 50 || check.Materials.Count < 100 || check.Holes.Count < 40)
    throw new InvalidDataException("SDE 完整性检查失败");
File.Move(tmp, args[1], true);
Console.WriteLine($"SDE {db.Build}, types {db.Items.Count}, systems {db.Systems.Count}, PI {db.PI.Count}, holes {db.Holes.Count}");
