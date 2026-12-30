using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dealer.TQ;
public record Item(int Id, string Zh, string En, int Group, int Category, int Portion, decimal? Volume, decimal? Mass, decimal? Capacity, bool Listed)
{
    public string Name => Zh.Length > 0 ? Zh : En;

    public override string ToString() => Name;
}

public record SystemInfo(int Id, string Name, string En, int Region, double Security, int Class, double X, double Z);
public record Recipe(int Id, int Product, long Amount, int Seconds, Dictionary<int, long> Inputs, int[] Machines);
public record Hole(int Type, string Code, int Target, long Lifetime, long Stable, long MaxJump, long Regeneration);
public record Hub(string Name, int Region, long Station)
{
    public override string ToString() => Name;
    public static readonly Hub[] All = [new("吉他 IV - 4", 10000002, 60003760), new("艾玛 VIII", 10000043, 60008494), new("多迪谢 IX", 10000032, 60011866), new("伦斯 VI", 10000030, 60004588), new("赫克 VIII", 10000042, 60005686)];
}

public record Planet(int Id, int System, int Index, int Type);
public record MarketNode(string Name, int Parent);
public record Invention(int From, int Bpc, int Runs, int Seconds, decimal Probability, Dictionary<int, long> Inputs);
public sealed class Catalog
{
    public Dictionary<int,Dictionary<int,int>> InventSkills { get; set; } = [];
    public Dictionary<int,Dictionary<int,int>> BuildSkills { get; set; } = [];
    public Dictionary<int,int> ResearchME { get; set; } = [];
    public Dictionary<int,int> ResearchTE { get; set; } = [];
    public Dictionary<int,int> CopySeconds { get; set; } = [];
    public Dictionary<int,Recipe> Reactions { get; set; } = [];
    public Dictionary<int, MarketNode> MarketTree { get; set; } = [];
    public Dictionary<int, int> MarketGroup { get; set; } = [];
    public Dictionary<int, decimal> Packaged { get; set; } = [];
    public Dictionary<int, List<Planet>> Planets { get; set; } = [];
    public Dictionary<int, Invention> Inventions { get; set; } = [];

    public decimal? Size(int id) => Packaged.TryGetValue(id, out var p) ? p : Items.GetValueOrDefault(id)?.Volume;
    public Dictionary<int, string> EffectNames { get; set; } = [];
    public long Build { get; set; }
    public Dictionary<int, Item> Items { get; set; } = [];
    public Dictionary<int, string> Groups { get; set; } = [];
    public Dictionary<int, string> Regions { get; set; } = [];
    public Dictionary<int, SystemInfo> Systems { get; set; } = [];
    public Dictionary<int, int> Suns { get; set; } = [];
    public Dictionary<long, int> Stations { get; set; } = [];
    public Dictionary<int, List<int>> Gates { get; set; } = [];
    public Dictionary<int, Dictionary<int, long>> Materials { get; set; } = [];
    public Dictionary<int, int> Compressed { get; set; } = [];
    public Dictionary<int, Recipe> PI { get; set; } = [];
    public Dictionary<int, Recipe> Manufacturing { get; set; } = [];
    public Dictionary<int, Dictionary<int, int>> Required { get; set; } = [];
    public Dictionary<int, Dictionary<int, decimal>> Attributes { get; set; } = [];
    public List<Hole> Holes { get; set; } = [];

    readonly Dictionary<string, int> names = new(StringComparer.OrdinalIgnoreCase);
    public static Catalog Load(Stream? source = null)
    {
        using var zip = new GZipStream(source ?? typeof(Catalog).Assembly.GetManifestResourceStream("tq.catalog") ?? throw new InvalidDataException("未找到宁静 SDE，请先运行 Tools。"), CompressionMode.Decompress);
        var db = JsonSerializer.Deserialize<Catalog>(zip) ?? throw new InvalidDataException("SDE 目录无效");
        if (db.Build < 1 || !db.Items.ContainsKey(34) || db.PI.Count == 0 || !db.Holes.Any(h => h.Code == "B274"))
            throw new InvalidDataException("SDE 不完整");
        foreach (var t in db.Items.Values.OrderByDescending(x => x.Listed))
            foreach (var name in new[]
            {
                t.Zh,
                t.En
            }.Where(n => n.Length > 0))
            {
                if (!db.names.TryAdd(name, t.Id) && db.names[name] != t.Id && t.Listed)
                    db.names[name] = 0;
            }

        return db;
    }

    public Item? Find(string name)
    {
        name = name.Trim();
        int id = int.TryParse(name, out var key) ? key : names.GetValueOrDefault(name);
        return id > 0 ? Items.GetValueOrDefault(id) : null;
    }

    public string Name(int id) => Items.TryGetValue(id, out var t) ? t.Name : $"#{id}";
    public IEnumerable<Item> Search(string query)
    {
        query = query.Trim();
        var exact = Find(query)?.Id;
        return Items.Values.Where(t => t.Listed && (t.Id.ToString() == query || t.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || t.En.Contains(query, StringComparison.OrdinalIgnoreCase))).OrderByDescending(t => t.Id == exact).ThenBy(t => t.Name.Length).ThenBy(t => t.Name);
    }

    public SystemInfo? SystemOf(string name) => Systems.Values.FirstOrDefault(s => s.Id.ToString() == name.Trim() || s.En.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase) || s.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
    public int[] Route(int from, int to, bool safe = false, ISet<int>? avoid = null)
    {
        if (!Systems.ContainsKey(from) || !Systems.ContainsKey(to))
            return[];
        var via = new Dictionary<int, int>
        {
            {
                from,
                -1
            }
        };
        var q = new Queue<int>();
        q.Enqueue(from);
        while (q.TryDequeue(out var v))
        {
            if (v == to)
            {
                var path = new List<int>();
                for (; v > 0; v = via[v])
                    path.Add(v);
                path.Reverse();
                return path.ToArray();
            }

            if (!Gates.TryGetValue(v, out var ns))
                continue;
            foreach (int n in ns)
                if (avoid?.Contains(n) != true && Systems.TryGetValue(n, out var s) && (!safe || s.Security >= .45) && via.TryAdd(n, v))
                    q.Enqueue(n);
        }

        return[];
    }
}
