using System.Globalization;
using MaoshaPort.Common;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Incursion;

namespace MaoshaPort.Starmap;

public readonly record struct MapPosition(double X, double Y, double Z);

public enum MapColorMode
{
    Security,
    Region,
}

public enum FwMapColorMode
{
    Occupier,
    Line,
    Progress,
}

public sealed class FwMapOverlay
{
    public Dictionary<long, FwSystem> Systems { get; init; } = new();
    public IReadOnlyList<(long From, long To)> FrontEdges { get; init; } = Array.Empty<(long, long)>();
}

public sealed class IncursionMapOverlay
{
    public Dictionary<long, IncursionSystemState> Systems { get; init; } = new();
    public IReadOnlyList<(long From, long To)> Edges { get; init; } = Array.Empty<(long, long)>();
}

/// <summary>Typed index over a starmap snapshot: lookups, labels, neighbours, search and renderer coordinates.</summary>
public sealed class StarmapIndex
{
    private readonly Dictionary<long, List<long>> _neighbourIds = new();

    public StarmapIndex(StarmapResponse data)
    {
        Data = data ?? throw new ArgumentNullException(nameof(data));
        var systemsById = new Dictionary<long, StarSystem>(data.Systems.Count);
        _neighbourIds.EnsureCapacity(data.Systems.Count);
        SystemsById = systemsById;
        RegionsById = data.Regions.ToDictionary(region => region.Id);
        ConstellationsById = data.Constellations.ToDictionary(constellation => constellation.Id);
        foreach (var system in data.Systems)
        {
            systemsById[system.Id] = system;
            _neighbourIds.TryAdd(system.Id, new List<long>());
        }

        foreach (var pair in data.Jumps)
        {
            if (pair.Count < 2 || !SystemsById.ContainsKey(pair[0]) || !SystemsById.ContainsKey(pair[1]))
            {
                continue;
            }

            _neighbourIds[pair[0]].Add(pair[1]);
            _neighbourIds[pair[1]].Add(pair[0]);
        }
    }

    public StarmapResponse Data { get; }
    public IReadOnlyDictionary<long, StarSystem> SystemsById { get; }
    public IReadOnlyDictionary<long, StarRegion> RegionsById { get; }
    public IReadOnlyDictionary<long, StarConstellation> ConstellationsById { get; }

    public IReadOnlyList<long> GetNeighbourIds(long systemId)
        => _neighbourIds.TryGetValue(systemId, out var neighbours) ? neighbours : Array.Empty<long>();

    /// <summary>Neighbours in the selected panel, highest security first (stable for ties).</summary>
    public IReadOnlyList<StarSystem> GetNeighboursBySecurity(long systemId)
        => GetNeighbourIds(systemId).Where(SystemsById.ContainsKey).Select(id => SystemsById[id])
            .OrderByDescending(system => system.Security).ToList();

    /// <summary>Substring search across both raw Chinese and English names, trimmed and case-folded.</summary>
    public IReadOnlyList<StarSystem> SearchSystems(string? query)
    {
        var needle = GameFormat.TrimmedLower(query);
        if (needle.Length == 0)
        {
            return Data.Systems.ToList();
        }

        bool combined = needle.Contains(' ');
        return Data.Systems.Where(system => combined
            ? (system.Name.Zh + " " + system.Name.En).Contains(needle, StringComparison.OrdinalIgnoreCase)
            : system.Name.Zh?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true ||
              system.Name.En?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true).ToList();
    }

    public string RegionName(long regionId, string locale = "zh-CN")
        => RegionsById.TryGetValue(regionId, out var region) ? region.Name.Resolve(locale) : string.Empty;

    public string ConstellationName(long systemId, string locale = "zh-CN")
        => SystemsById.TryGetValue(systemId, out var system) && ConstellationsById.TryGetValue(system.ConstellationId, out var constellation)
            ? constellation.Name.Resolve(locale)
            : string.Empty;

    /// <summary>Renderer coordinate convention: 3D negates z, 2D uses (position_2d.x, 0, -position_2d.y).</summary>
    public static MapPosition ToScenePosition(StarSystem system, bool twoDimensional)
    {
        if (twoDimensional)
        {
            return new MapPosition(system.Position2d[0], 0, -system.Position2d[1]);
        }

        return new MapPosition(system.Position[0], system.Position[1], -system.Position[2]);
    }
}

/// <summary>
/// Pure scene preparation extracted from the Three.js-backed map component. It prepares graph,
/// overlay edge pairs, marker states and colors; actual drawing/camera input remains UI work.
/// </summary>
public static class StarmapAnalyzer
{
    public const long JumpFreighterGroupId = JumpPlannerSettings.JumpFreighterGroupId;
    public const string DimmedBaseColor = "#414547";
    public const string HighlightDimmedFactorColor = "#131415";

    public static MapPosition GetScenePosition(StarmapIndex index, long systemId, bool twoDimensional)
    {
        if (!index.SystemsById.TryGetValue(systemId, out var system))
        {
            throw new KeyNotFoundException($"System {systemId} is not in this starmap.");
        }

        return StarmapIndex.ToScenePosition(system, twoDimensional);
    }

    public static FwMapOverlay BuildFwOverlay(StarmapIndex index, FwSystemsResponse response)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(response);
        var systems = new Dictionary<long, FwSystem>();
        foreach (var system in response.Systems)
        {
            systems[system.System.Id] = system;
        }

        var edges = new List<(long, long)>();
        var seen = new HashSet<(long, long)>();
        foreach (var (systemId, fw) in systems)
        {
            var neighbours = index.GetNeighbourIds(systemId);
            if (neighbours.Count == 0)
            {
                continue;
            }

            foreach (var enemyId in fw.EnemyNeighbours)
            {
                if (!neighbours.Contains(enemyId))
                {
                    continue;
                }

                var key = systemId < enemyId ? (systemId, enemyId) : (enemyId, systemId);
                if (seen.Add(key))
                {
                    edges.Add((systemId, enemyId));
                }
            }
        }

        return new FwMapOverlay { Systems = systems, FrontEdges = edges };
    }

    public static IncursionMapOverlay BuildIncursionOverlay(StarmapIndex index, IncursionSystemsResponse response)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(response);
        var systems = new Dictionary<long, IncursionSystemState>();
        foreach (var item in response.Items)
        {
            systems[item.SolarSystemId] = item;
        }

        var edges = new List<(long, long)>();
        foreach (var (systemId, info) in systems)
        {
            foreach (var neighbourId in index.GetNeighbourIds(systemId))
            {
                if (systemId < neighbourId && systems.TryGetValue(neighbourId, out var other)
                    && other.IncursionId == info.IncursionId)
                {
                    edges.Add((systemId, neighbourId));
                }
            }
        }

        return new IncursionMapOverlay { Systems = systems, Edges = edges };
    }

    /// <summary>0 = unaffected, 1 = infested, 2 = staging, 3 = staging with mothership.</summary>
    public static int GetIncursionMarker(IncursionMapOverlay? overlay, long systemId)
    {
        if (overlay is null || !overlay.Systems.TryGetValue(systemId, out var info))
        {
            return 0;
        }

        if (info.Role != "staging")
        {
            return 1;
        }

        return info.HasBoss ? 3 : 2;
    }

    /// <summary>(radius tier, progress 0..1, occupier faction color) used to draw a FW system arc.</summary>
    public static (int RadiusTier, double Progress, string FactionColor) GetFwArc(FwSystem? info)
    {
        if (info is null)
        {
            return (0, 0, FactionWarfareInsights.FallbackColor);
        }

        var tier = info.Line switch { FwLines.Front => 3, FwLines.Command => 2, FwLines.Rear => 1, _ => 0 };
        var progress = GameFormat.Clamp(info.Progress, 0, 100) / 100;
        return (tier, progress, FactionWarfareInsights.FactionColor(info.OccupierFactionId));
    }

    public static string GetBaseColor(StarSystem system, MapColorMode mode)
        => mode == MapColorMode.Security ? GameFormat.SecurityColor(system.Security) : RegionColor(system.RegionId);

    public static string GetFwColor(FwSystem? info, FwMapColorMode mode)
    {
        if (info is null)
        {
            return DimmedBaseColor;
        }

        if (mode == FwMapColorMode.Line)
        {
            return FactionWarfareInsights.LineColor(info.Line);
        }

        if (mode == FwMapColorMode.Occupier)
        {
            return FactionWarfareInsights.FactionColor(info.OccupierFactionId);
        }

        var fraction = GameFormat.Clamp(info.Progress, 0, 100) / 100;
        return fraction < 0.5
            ? LerpHex(DimmedBaseColor, FactionWarfareInsights.LineColor(FwLines.Command), fraction * 2)
            : LerpHex(FactionWarfareInsights.LineColor(FwLines.Command), FactionWarfareInsights.LineColor(FwLines.Front), fraction * 2 - 1);
    }

    /// <summary>Resolves point color precedence: incursion layer, then FW layer, then the base security/region mode.</summary>
    public static string GetPointColor(StarSystem system, MapColorMode baseMode = MapColorMode.Security,
        FwMapOverlay? fwOverlay = null, FwMapColorMode fwMode = FwMapColorMode.Occupier,
        IncursionMapOverlay? incursionOverlay = null, ISet<long>? highlighted = null)
    {
        string color;
        var incursion = incursionOverlay is not null && incursionOverlay.Systems.TryGetValue(system.Id, out var found) ? found : null;
        if (incursion is not null)
        {
            color = IncursionInsights.StateColor(incursion.State);
        }
        else if (incursionOverlay is not null)
        {
            color = DimmedBaseColor;
        }
        else if (fwOverlay is not null)
        {
            fwOverlay.Systems.TryGetValue(system.Id, out var fw);
            color = GetFwColor(fw, fwMode);
        }
        else
        {
            color = GetBaseColor(system, baseMode);
        }

        if (highlighted is not null && !highlighted.Contains(system.Id))
        {
            color = MultiplyHex(color, 0.16);
        }

        return color;
    }

    /// <summary>Deterministic region hue: HSL(h = id * 137.508 mod 360, s = 0.65, l = 0.60).</summary>
    public static string RegionColor(long regionId)
    {
        var hue = ((regionId * 137.508) % 360) / 360;
        const double saturation = 0.65;
        const double lightness = 0.6;

        double Channel(double offset)
        {
            var k = (offset + hue * 12) % 12;
            var a = saturation * Math.Min(lightness, 1 - lightness);
            return lightness - a * Math.Max(-1, Math.Min(k - 3, Math.Min(9 - k, 1)));
        }

        string ToHex(double value)
            => ((int)Math.Floor(value * 255 + 0.5)).ToString("x2", CultureInfo.InvariantCulture);

        return "#" + ToHex(Channel(0)) + ToHex(Channel(8)) + ToHex(Channel(4));
    }

    public static string MultiplyHex(string hex, double factor)
    {
        var (r, g, b) = ParseHex(hex);
        return ToHex(r * factor, g * factor, b * factor);
    }

    public static string LerpHex(string from, string to, double amount)
    {
        var (r1, g1, b1) = ParseHex(from);
        var (r2, g2, b2) = ParseHex(to);
        var t = GameFormat.Clamp(amount, 0, 1);
        return ToHex(r1 + (r2 - r1) * t, g1 + (g2 - g1) * t, b1 + (b2 - b1) * t);
    }

    public static double GetDisplayedRangeLy(JumpShip ship, int jdc)
    {
        ArgumentNullException.ThrowIfNull(ship);
        return ship.BaseRangeLy * (1 + 0.2 * jdc);
    }

    public static bool IsJumpFreighter(JumpShip ship) => ship.GroupId == JumpPlannerSettings.JumpFreighterGroupId;

    public static IReadOnlyList<long> GetJumpRouteSystemIds(JumpRouteResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.Hops.Count == 0)
        {
            return Array.Empty<long>();
        }

        var ids = new List<long> { response.Hops[0].From };
        ids.AddRange(response.Hops.Select(hop => hop.To));
        return ids;
    }

    /// <summary>Mirrors the jump panel's wait-time formatter (minutes below an hour, otherwise hours + minutes).</summary>
    public static string FormatWait(double minutes, bool english = false)
    {
        if (minutes < 60)
        {
            return minutes.ToString("F1", CultureInfo.InvariantCulture) + (english ? " min" : " 分");
        }

        var rounded = (long)Math.Floor(minutes + 0.5);
        var hours = rounded / 60;
        var remainder = rounded % 60;
        return english ? $"{hours}h {remainder}m" : $"{hours} 小时 {remainder} 分";
    }

    /// <summary>Fatigue is displayed as whole-minute hours:minutes, e.g. 76.8 → 1:17.</summary>
    public static string FormatFatigue(double minutes)
    {
        var rounded = (long)Math.Floor(minutes + 0.5);
        return $"{rounded / 60}:{rounded % 60:00}";
    }

    public static IReadOnlyList<long> UnsafeRouteSystems(IEnumerable<long> routeSystemIds, StarmapIndex index)
    {
        return routeSystemIds.Where(index.SystemsById.ContainsKey)
            .Where(id => GameFormat.NormalizeSecurity(index.SystemsById[id].Security) < 0.5).ToList();
    }

    private static (double R, double G, double B) ParseHex(string hex)
    {
        var value = hex.Trim().TrimStart('#');
        if (value.Length != 6 || !int.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
        {
            throw new FormatException($"Unsupported color '{hex}'.");
        }

        return (((rgb >> 16) & 0xff) / 255.0, ((rgb >> 8) & 0xff) / 255.0, (rgb & 0xff) / 255.0);
    }

    private static string ToHex(double r, double g, double b)
        => "#" + Channel(r) + Channel(g) + Channel(b);

    private static string Channel(double value)
        => Math.Clamp((int)Math.Floor(GameFormat.Clamp(value, 0, 1) * 255 + 0.5), 0, 255).ToString("X2", CultureInfo.InvariantCulture);
}
