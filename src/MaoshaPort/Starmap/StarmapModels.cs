using System.Text.Json.Serialization;
using MaoshaPort.Common;

namespace MaoshaPort.Starmap;

public sealed class StarmapResponse
{
    [JsonPropertyName("build_number")]
    public long BuildNumber { get; set; }

    [JsonPropertyName("systems")]
    public List<StarSystem> Systems { get; set; } = new();

    [JsonPropertyName("regions")]
    public List<StarRegion> Regions { get; set; } = new();

    [JsonPropertyName("constellations")]
    public List<StarConstellation> Constellations { get; set; } = new();

    /// <summary>Undirected stargate edges, each as [fromSystemId, toSystemId].</summary>
    [JsonPropertyName("jumps")]
    public List<List<long>> Jumps { get; set; } = new();
}

public sealed class StarSystem
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();

    [JsonPropertyName("security")]
    public double Security { get; set; }

    [JsonPropertyName("security_class")]
    public string SecurityClass { get; set; } = string.Empty;

    [JsonPropertyName("constellation_id")]
    public long ConstellationId { get; set; }

    [JsonPropertyName("region_id")]
    public long RegionId { get; set; }

    /// <summary>EVE celestial x/y/z in light years.</summary>
    [JsonPropertyName("position")]
    public double[] Position { get; set; } = new double[3];

    /// <summary>Precomputed 2D map position [x, y].</summary>
    [JsonPropertyName("position_2d")]
    public double[] Position2d { get; set; } = new double[2];
}

public sealed class StarRegion
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();
}

public sealed class StarConstellation
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();

    [JsonPropertyName("region_id")]
    public long RegionId { get; set; }
}

public sealed class JumpShipsResponse
{
    [JsonPropertyName("ships")]
    public List<JumpShip> Ships { get; set; } = new();
}

public sealed class JumpShip
{
    [JsonPropertyName("type_id")]
    public long TypeId { get; set; }

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();

    [JsonPropertyName("group_id")]
    public long GroupId { get; set; }

    [JsonPropertyName("group_name")]
    public LocalizedText GroupName { get; set; } = new();

    [JsonPropertyName("base_range_ly")]
    public double BaseRangeLy { get; set; }

    [JsonPropertyName("fuel_per_ly")]
    public double FuelPerLy { get; set; }

    [JsonPropertyName("fuel_type_id")]
    public long FuelTypeId { get; set; }

    [JsonPropertyName("fuel_name")]
    public LocalizedText FuelName { get; set; } = new();

    [JsonPropertyName("fatigue_multiplier")]
    public double FatigueMultiplier { get; set; }
}

public sealed class GateRouteResponse
{
    [JsonPropertyName("systems")]
    public List<long> Systems { get; set; } = new();

    [JsonPropertyName("jumps")]
    public int Jumps { get; set; }
}

public sealed class JumpRouteResponse
{
    [JsonPropertyName("range_ly")]
    public double RangeLy { get; set; }

    [JsonPropertyName("fuel_type_id")]
    public long FuelTypeId { get; set; }

    [JsonPropertyName("fuel_name")]
    public LocalizedText FuelName { get; set; } = new();

    [JsonPropertyName("hops")]
    public List<JumpHop> Hops { get; set; } = new();

    [JsonPropertyName("total_ly")]
    public double TotalLy { get; set; }

    [JsonPropertyName("total_fuel")]
    public double TotalFuel { get; set; }

    [JsonPropertyName("wait_minutes")]
    public double WaitMinutes { get; set; }
}

public sealed class JumpHop
{
    [JsonIgnore] public bool Gate { get; set; }
    [JsonIgnore] public double ArrivalMinutes { get; set; }
    [JsonIgnore] public double FatigueBeforeMinutes { get; set; }

    [JsonPropertyName("from")]
    public long From { get; set; }

    [JsonPropertyName("to")]
    public long To { get; set; }

    [JsonPropertyName("distance_ly")]
    public double DistanceLy { get; set; }

    [JsonPropertyName("fuel")]
    public double Fuel { get; set; }

    [JsonPropertyName("cooldown_minutes")]
    public double CooldownMinutes { get; set; }

    [JsonPropertyName("fatigue_minutes")]
    public double FatigueMinutes { get; set; }
}

public sealed class JumpRangeResponse
{
    [JsonPropertyName("range_ly")]
    public double RangeLy { get; set; }

    [JsonPropertyName("systems")]
    public List<JumpRangeSystem> Systems { get; set; } = new();
}

public sealed class JumpRangeSystem
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("distance_ly")]
    public double DistanceLy { get; set; }
}

public sealed class MapRouteQuery
{
    public long From { get; set; }
    public long To { get; set; }
    public IReadOnlyList<long>? Waypoints { get; set; }
    public IReadOnlyList<long>? Avoid { get; set; }
    /// <summary>shortest (default), secure or insecure.</summary>
    public string Prefer { get; set; } = "shortest";
}

public sealed class JumpRouteQuery
{
    [JsonIgnore] public bool UseGates { get; set; }
    [JsonIgnore] public double Fatigue { get; set; }
    [JsonIgnore] public double Cooldown { get; set; }
    public long From { get; set; }
    public long To { get; set; }
    public long Ship { get; set; } = 23757;
    public int Jdc { get; set; } = 5;
    public int Jfc { get; set; } = 5;
    public int Jf { get; set; } = 5;
    public IReadOnlyList<long>? Waypoints { get; set; }
    public IReadOnlyList<long>? Avoid { get; set; }
}

/// <summary>Defaults persisted by the page under localStorage key "maomao.map.jump".</summary>
public sealed class JumpPlannerSettings
{
    public const long JumpFreighterGroupId = 902;
    public long Ship { get; set; } = 23757;
    public int Jdc { get; set; } = 5;
    public int Jfc { get; set; } = 5;
    public int Jf { get; set; } = 5;
    public bool ShowRange { get; set; } = true;
}
