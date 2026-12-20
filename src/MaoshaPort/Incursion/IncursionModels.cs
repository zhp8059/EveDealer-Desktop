using System.Text.Json.Serialization;
using MaoshaPort.Common;

namespace MaoshaPort.Incursion;

public sealed class IncursionListResponse
{
    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("items")]
    public List<IncursionSummary> Items { get; set; } = new();
}

public class IncursionSummary
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("faction")]
    public FactionRef Faction { get; set; } = new();

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("influence")]
    public double Influence { get; set; }

    [JsonPropertyName("has_boss")]
    public bool HasBoss { get; set; }

    [JsonPropertyName("staging")]
    public IncursionStagingSystem Staging { get; set; } = new();

    [JsonPropertyName("constellation")]
    public IncursionNamedRef Constellation { get; set; } = new();

    [JsonPropertyName("region")]
    public IncursionNamedRef Region { get; set; } = new();

    [JsonPropertyName("sov")]
    public IncursionSovereignty Sov { get; set; } = new();

    [JsonPropertyName("infested_count")]
    public int InfestedCount { get; set; }

    [JsonPropertyName("first_seen_at")]
    public DateTimeOffset FirstSeenAt { get; set; }

    [JsonPropertyName("spawn_observed")]
    public bool SpawnObserved { get; set; }

    [JsonPropertyName("mobilizing_at")]
    public DateTimeOffset? MobilizingAt { get; set; }

    [JsonPropertyName("withdrawing_at")]
    public DateTimeOffset? WithdrawingAt { get; set; }

    [JsonPropertyName("boss_seen_at")]
    public DateTimeOffset? BossSeenAt { get; set; }

    [JsonPropertyName("losses_24h")]
    public IncursionLosses Losses24h { get; set; } = new();
}

public sealed class IncursionDetail : IncursionSummary
{
    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("ended_at")]
    public DateTimeOffset? EndedAt { get; set; }

    [JsonPropertyName("losses_total")]
    public IncursionLosses LossesTotal { get; set; } = new();

    [JsonPropertyName("systems")]
    public List<IncursionSystem> Systems { get; set; } = new();

    [JsonPropertyName("history")]
    public List<IncursionHistoryPoint> History { get; set; } = new();

    [JsonPropertyName("losses_hourly")]
    public List<IncursionHourlyLosses> LossesHourly { get; set; } = new();
}

public sealed class IncursionStagingSystem
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();

    [JsonPropertyName("security")]
    public double Security { get; set; }

    [JsonPropertyName("constellation_id")]
    public long ConstellationId { get; set; }

    [JsonPropertyName("region_id")]
    public long RegionId { get; set; }
}

public sealed class IncursionNamedRef
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();
}

public sealed class IncursionSovereignty
{
    [JsonPropertyName("alliance_id")]
    public long AllianceId { get; set; }

    [JsonPropertyName("alliance_name")]
    public string AllianceName { get; set; } = string.Empty;

    [JsonPropertyName("corporation_id")]
    public long CorporationId { get; set; }

    [JsonPropertyName("faction_id")]
    public long FactionId { get; set; }

    [JsonPropertyName("faction_name")]
    public LocalizedText FactionName { get; set; } = new();
}

public class IncursionLosses
{
    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("value")]
    public double Value { get; set; }

    [JsonPropertyName("npc_count")]
    public int NpcCount { get; set; }

    [JsonPropertyName("npc_value")]
    public double NpcValue { get; set; }
}

public sealed class IncursionHourlyLosses : IncursionLosses
{
    [JsonPropertyName("hour")]
    public DateTimeOffset Hour { get; set; }
}

public sealed class IncursionSystem
{
    [JsonPropertyName("system")]
    public IncursionSystemInfo System { get; set; } = new();

    [JsonPropertyName("staging")]
    public bool Staging { get; set; }

    [JsonPropertyName("sov")]
    public IncursionSovereignty Sov { get; set; } = new();

    [JsonPropertyName("losses_24h")]
    public IncursionLosses Losses24h { get; set; } = new();
}

public sealed class IncursionSystemInfo
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();

    [JsonPropertyName("security")]
    public double Security { get; set; }

    [JsonPropertyName("constellation_id")]
    public long ConstellationId { get; set; }

    [JsonPropertyName("region_id")]
    public long RegionId { get; set; }
}

public sealed class IncursionHistoryPoint
{
    [JsonPropertyName("observed_at")]
    public DateTimeOffset ObservedAt { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("influence")]
    public double Influence { get; set; }

    [JsonPropertyName("has_boss")]
    public bool HasBoss { get; set; }
}

public sealed class IncursionHistoryResponse
{
    [JsonPropertyName("items")]
    public List<IncursionHistoryItem> Items { get; set; } = new();

    /// <summary>Opaque cursor (timestamp + "_" + id) for the next page, or null at the end.</summary>
    [JsonPropertyName("next_before")]
    public string? NextBefore { get; set; }
}

public sealed class IncursionHistoryItem
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("faction")]
    public FactionRef Faction { get; set; } = new();

    [JsonPropertyName("staging")]
    public IncursionStagingSystem Staging { get; set; } = new();

    [JsonPropertyName("constellation")]
    public IncursionNamedRef Constellation { get; set; } = new();

    [JsonPropertyName("region")]
    public IncursionNamedRef Region { get; set; } = new();

    [JsonPropertyName("sov")]
    public IncursionSovereignty Sov { get; set; } = new();

    [JsonPropertyName("first_seen_at")]
    public DateTimeOffset FirstSeenAt { get; set; }

    [JsonPropertyName("spawn_observed")]
    public bool SpawnObserved { get; set; }

    [JsonPropertyName("ended_at")]
    public DateTimeOffset EndedAt { get; set; }

    [JsonPropertyName("boss_seen_at")]
    public DateTimeOffset? BossSeenAt { get; set; }

    [JsonPropertyName("losses_total")]
    public IncursionLosses LossesTotal { get; set; } = new();
}

public sealed class IncursionSystemsResponse
{
    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("items")]
    public List<IncursionSystemState> Items { get; set; } = new();
}

public sealed class IncursionSystemState
{
    [JsonPropertyName("solar_system_id")]
    public long SolarSystemId { get; set; }

    [JsonPropertyName("incursion_id")]
    public long IncursionId { get; set; }

    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("influence")]
    public double Influence { get; set; }

    [JsonPropertyName("has_boss")]
    public bool HasBoss { get; set; }
}
