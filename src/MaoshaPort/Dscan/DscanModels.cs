using System.Text.Json;
using System.Text.Json.Serialization;
using MaoshaPort.Common;

namespace MaoshaPort.Dscan;

public static class DscanUpdateModes
{
    public const string Append = "append";
    public const string Replace = "replace";
}

public sealed record DscanReconShip(long TypeId, string EnglishName, string ChineseName);

public sealed class DscanManualEntry
{
    [JsonPropertyName("type_id")]
    public long TypeId { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }
}

public sealed class DscanCreateRequest
{
    [JsonPropertyName("data")]
    public string Data { get; set; } = string.Empty;

    [JsonPropertyName("manual")]
    public List<DscanManualEntry> Manual { get; set; } = new();
}

public sealed class DscanUpdateRequest
{
    [JsonPropertyName("data")]
    public string Data { get; set; } = string.Empty;

    [JsonPropertyName("manual")]
    public List<DscanManualEntry> Manual { get; set; } = new();

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = DscanUpdateModes.Append;
}

public sealed class DscanCreateResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("edit_token")]
    public string EditToken { get; set; } = string.Empty;

    [JsonPropertyName("scan")]
    public DscanScan Scan { get; set; } = new();
}

public sealed class DscanScan
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("view_count")]
    public int ViewCount { get; set; }

    [JsonPropertyName("owned")]
    public bool Owned { get; set; }

    [JsonPropertyName("ship")]
    public DscanShipSummary? Ship { get; set; }

    [JsonPropertyName("local")]
    public DscanLocalSummary? Local { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class DscanShipSummary
{
    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("system")]
    public DscanSystemInfo? System { get; set; }

    [JsonPropertyName("items")]
    public List<DscanShipItem> Items { get; set; } = new();
}

public sealed class DscanSystemInfo
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();

    [JsonPropertyName("security")]
    public double Security { get; set; }

    [JsonPropertyName("constellation_name")]
    public LocalizedText? ConstellationName { get; set; }

    [JsonPropertyName("region_name")]
    public LocalizedText? RegionName { get; set; }

    [JsonPropertyName("constellation_id")]
    public long? ConstellationId { get; set; }

    [JsonPropertyName("region_id")]
    public long? RegionId { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class DscanShipItem
{
    [JsonPropertyName("type_id")]
    public long TypeId { get; set; }

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();

    [JsonPropertyName("group_id")]
    public long GroupId { get; set; }

    [JsonPropertyName("group_name")]
    public LocalizedText GroupName { get; set; } = new();

    [JsonPropertyName("category_id")]
    public int CategoryId { get; set; }

    [JsonPropertyName("class")]
    public string Class { get; set; } = string.Empty;

    [JsonPropertyName("capital")]
    public bool Capital { get; set; }

    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("on_grid")]
    public int OnGrid { get; set; }

    [JsonPropertyName("manual")]
    public int Manual { get; set; }
}

public sealed class DscanLocalSummary
{
    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("alliances")]
    public List<DscanLocalAlliance> Alliances { get; set; } = new();

    [JsonPropertyName("corporations")]
    public List<DscanLocalCorporation> Corporations { get; set; } = new();

    [JsonPropertyName("characters")]
    public List<DscanLocalCharacter> Characters { get; set; } = new();

    [JsonPropertyName("unresolved")]
    public List<string> Unresolved { get; set; } = new();
}

public sealed class DscanLocalAlliance
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("ticker")]
    public string Ticker { get; set; } = string.Empty;
}

public sealed class DscanLocalCorporation
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("ticker")]
    public string Ticker { get; set; } = string.Empty;

    [JsonPropertyName("alliance_id")]
    public long? AllianceId { get; set; }
}

public sealed class DscanLocalCharacter
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("corporation_id")]
    public long? CorporationId { get; set; }

    [JsonPropertyName("alliance_id")]
    public long? AllianceId { get; set; }
}

public sealed class DscanThreatRequest
{
    [JsonPropertyName("character_ids")]
    public List<long> CharacterIds { get; set; } = new();

    [JsonPropertyName("ship_type_ids")]
    public List<long> ShipTypeIds { get; set; } = new();

    [JsonPropertyName("system_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SystemId { get; set; }
}

public sealed class DscanThreatResult
{
    [JsonPropertyName("pilots")]
    public List<DscanThreatPilot> Pilots { get; set; } = new();

    [JsonPropertyName("ships")]
    public List<DscanThreatShip> Ships { get; set; } = new();
}

public sealed class DscanThreatPilot
{
    [JsonPropertyName("character_id")]
    public long CharacterId { get; set; }

    [JsonPropertyName("level")]
    public int Level { get; set; }

    [JsonPropertyName("score")]
    public double Score { get; set; }

    [JsonPropertyName("kills")]
    public long Kills { get; set; }

    [JsonPropertyName("final_blows")]
    public long FinalBlows { get; set; }

    [JsonPropertyName("solo")]
    public long Solo { get; set; }

    [JsonPropertyName("losses")]
    public long Losses { get; set; }

    [JsonPropertyName("avg_gang")]
    public double AvgGang { get; set; }

    [JsonPropertyName("ships")]
    public List<DscanThreatPilotShip> Ships { get; set; } = new();

    [JsonPropertyName("last_seen")]
    public DscanThreatLastSeen? LastSeen { get; set; }

    [JsonPropertyName("flags")]
    public List<string> Flags { get; set; } = new();
}

public sealed class DscanThreatPilotShip
{
    [JsonPropertyName("type_id")]
    public long TypeId { get; set; }

    [JsonPropertyName("kills")]
    public long Kills { get; set; }

    [JsonPropertyName("last_at")]
    public DateTimeOffset LastAt { get; set; }
}

public sealed class DscanThreatLastSeen
{
    [JsonPropertyName("solar_system_id")]
    public long SolarSystemId { get; set; }

    [JsonPropertyName("time")]
    public DateTimeOffset Time { get; set; }
}

public sealed class DscanThreatShip
{
    [JsonPropertyName("type_id")]
    public long TypeId { get; set; }

    [JsonPropertyName("pilots")]
    public List<DscanThreatShipPilot> Pilots { get; set; } = new();
}

public sealed class DscanThreatShipPilot
{
    [JsonPropertyName("character_id")]
    public long CharacterId { get; set; }

    [JsonPropertyName("last_at")]
    public DateTimeOffset LastAt { get; set; }
}
