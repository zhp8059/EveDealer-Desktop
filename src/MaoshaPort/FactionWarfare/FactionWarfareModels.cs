using System.Text.Json.Serialization;
using MaoshaPort.Common;

namespace MaoshaPort.FactionWarfare;

public static class FwLines
{
    public const string Front = "front";
    public const string Command = "command";
    public const string Rear = "rear";
    public const string All = "all";
}

public static class FwStates
{
    public const string Contested = "contested";
    public const string Vulnerable = "vulnerable";
    public const string Uncontested = "uncontested";
    public const string Captured = "captured";
    public const string All = "all";
}

public static class FwRanges
{
    public const string Day = "24h";
    public const string Week = "7d";
    public const string Month = "30d";
    public const string All = "all";
}

public sealed class FwOverview
{
    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("factions")]
    public List<FactionRef> Factions { get; set; } = new();

    [JsonPropertyName("wars")]
    public List<FwWar> Wars { get; set; } = new();

    [JsonPropertyName("fronts")]
    public List<FwFront> Fronts { get; set; } = new();

    [JsonPropertyName("summary")]
    public List<FwFactionSummary> Summary { get; set; } = new();

    [JsonPropertyName("stats")]
    public List<FwFactionStats> Stats { get; set; } = new();
}

public sealed class FwWar
{
    [JsonPropertyName("faction_id")]
    public long FactionId { get; set; }

    [JsonPropertyName("against_id")]
    public long AgainstId { get; set; }
}

public sealed class FwFront
{
    [JsonPropertyName("a_faction_id")]
    public long AFactionId { get; set; }

    [JsonPropertyName("b_faction_id")]
    public long BFactionId { get; set; }

    [JsonPropertyName("a_held")]
    public int AHeld { get; set; }

    [JsonPropertyName("b_held")]
    public int BHeld { get; set; }

    [JsonPropertyName("a_contested")]
    public int AContested { get; set; }

    [JsonPropertyName("b_contested")]
    public int BContested { get; set; }

    [JsonPropertyName("flips_24h")]
    public int Flips24h { get; set; }
}

public sealed class FwFactionSummary
{
    [JsonPropertyName("faction_id")]
    public long FactionId { get; set; }

    [JsonPropertyName("held")]
    public int Held { get; set; }

    [JsonPropertyName("front")]
    public int Front { get; set; }

    [JsonPropertyName("command")]
    public int Command { get; set; }

    [JsonPropertyName("rear")]
    public int Rear { get; set; }

    [JsonPropertyName("contested")]
    public int Contested { get; set; }

    [JsonPropertyName("critical")]
    public int Critical { get; set; }

    [JsonPropertyName("captured_24h")]
    public int Captured24h { get; set; }

    [JsonPropertyName("lost_24h")]
    public int Lost24h { get; set; }

    [JsonPropertyName("kills_24h")]
    public int Kills24h { get; set; }
}

public sealed class FwFactionStats
{
    [JsonPropertyName("faction_id")]
    public long FactionId { get; set; }

    [JsonPropertyName("pilots")]
    public long Pilots { get; set; }

    [JsonPropertyName("systems_controlled")]
    public int SystemsControlled { get; set; }

    [JsonPropertyName("kills_yesterday")]
    public long KillsYesterday { get; set; }

    [JsonPropertyName("kills_last_week")]
    public long KillsLastWeek { get; set; }

    [JsonPropertyName("kills_total")]
    public long KillsTotal { get; set; }

    [JsonPropertyName("vp_yesterday")]
    public long VpYesterday { get; set; }

    [JsonPropertyName("vp_last_week")]
    public long VpLastWeek { get; set; }

    [JsonPropertyName("vp_total")]
    public long VpTotal { get; set; }
}

public sealed class FwSystemInfo
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();

    [JsonPropertyName("security")]
    public double Security { get; set; }

    [JsonPropertyName("constellation_id")]
    public long ConstellationId { get; set; }

    [JsonPropertyName("constellation")]
    public LocalizedText Constellation { get; set; } = new();

    [JsonPropertyName("region_id")]
    public long RegionId { get; set; }

    [JsonPropertyName("region")]
    public LocalizedText Region { get; set; } = new();
}

public sealed class FwSystem
{
    [JsonPropertyName("system")]
    public FwSystemInfo System { get; set; } = new();

    [JsonPropertyName("owner_faction_id")]
    public long OwnerFactionId { get; set; }

    [JsonPropertyName("occupier_faction_id")]
    public long OccupierFactionId { get; set; }

    [JsonPropertyName("contested")]
    public string Contested { get; set; } = string.Empty;

    [JsonPropertyName("victory_points")]
    public long VictoryPoints { get; set; }

    [JsonPropertyName("victory_points_threshold")]
    public long VictoryPointsThreshold { get; set; }

    [JsonPropertyName("progress")]
    public double Progress { get; set; }

    [JsonPropertyName("has_baseline")]
    public bool HasBaseline { get; set; }

    [JsonPropertyName("progress_24h")]
    public double Progress24h { get; set; }

    [JsonPropertyName("line")]
    public string Line { get; set; } = string.Empty;

    [JsonPropertyName("kills_24h")]
    public int Kills24h { get; set; }

    [JsonPropertyName("enemy_neighbours")]
    public List<long> EnemyNeighbours { get; set; } = new();
}

public sealed class FwSystemsResponse
{
    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("factions")]
    public List<FactionRef> Factions { get; set; } = new();

    [JsonPropertyName("systems")]
    public List<FwSystem> Systems { get; set; } = new();
}

public sealed class FwSystemDetailResponse
{
    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("factions")]
    public List<FactionRef> Factions { get; set; } = new();

    [JsonPropertyName("system")]
    public FwSystem System { get; set; } = new();

    [JsonPropertyName("neighbours")]
    public List<FwNeighbour> Neighbours { get; set; } = new();

    [JsonPropertyName("flips")]
    public List<FwSystemFlip> Flips { get; set; } = new();
}

public sealed class FwNeighbour
{
    [JsonPropertyName("system")]
    public FwSystemInfo System { get; set; } = new();

    [JsonPropertyName("faction_id")]
    public long FactionId { get; set; }

    [JsonPropertyName("fw")]
    public bool Fw { get; set; }

    [JsonPropertyName("line")]
    public string Line { get; set; } = string.Empty;

    [JsonPropertyName("enemy")]
    public bool Enemy { get; set; }
}

public sealed class FwSystemFlip
{
    [JsonPropertyName("observed_at")]
    public DateTimeOffset ObservedAt { get; set; }

    [JsonPropertyName("system")]
    public FwSystemInfo? System { get; set; }

    [JsonPropertyName("from_faction_id")]
    public long FromFactionId { get; set; }

    [JsonPropertyName("to_faction_id")]
    public long ToFactionId { get; set; }
}

public sealed class FwFlipsResponse
{
    [JsonPropertyName("factions")]
    public List<FactionRef> Factions { get; set; } = new();

    [JsonPropertyName("flips")]
    public List<FwSystemFlip> Flips { get; set; } = new();
}

public sealed class FwHistoryResponse
{
    [JsonPropertyName("points")]
    public List<FwHistoryPoint> Points { get; set; } = new();
}

public sealed class FwHistoryPoint
{
    [JsonPropertyName("t")]
    public DateTimeOffset Time { get; set; }

    [JsonPropertyName("progress")]
    public double Progress { get; set; }

    [JsonPropertyName("victory_points")]
    public long VictoryPoints { get; set; }

    [JsonPropertyName("victory_points_threshold")]
    public long VictoryPointsThreshold { get; set; }

    [JsonPropertyName("contested")]
    public string Contested { get; set; } = string.Empty;

    [JsonPropertyName("occupier_faction_id")]
    public long OccupierFactionId { get; set; }
}

public sealed class FwKillsResponse
{
    [JsonPropertyName("step_minutes")]
    public int StepMinutes { get; set; }

    [JsonPropertyName("buckets")]
    public List<FwKillBucket> Buckets { get; set; } = new();
}

public sealed class FwKillBucket
{
    [JsonPropertyName("t")]
    public DateTimeOffset Time { get; set; }

    [JsonPropertyName("kills")]
    public int Kills { get; set; }

    [JsonPropertyName("value")]
    public double Value { get; set; }
}

public sealed class FwInsurgencyResponse
{
    [JsonIgnore]
    public DateTimeOffset CacheUntil { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyName("factions")]
    public List<FactionRef> Factions { get; set; } = new();

    [JsonPropertyName("campaigns")]
    public List<FwCampaign> Campaigns { get; set; } = new();
}

public sealed class FwCampaign
{
    [JsonPropertyName("campaign_id")]
    public long CampaignId { get; set; }

    [JsonPropertyName("pirate_faction_id")]
    public long PirateFactionId { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("start_at")]
    public DateTimeOffset StartAt { get; set; }

    /// <summary>The API returns an empty string for active campaigns.</summary>
    [JsonPropertyName("end_at")]
    public string? EndAt { get; set; }

    [JsonPropertyName("corruption_threshold")]
    public int CorruptionThreshold { get; set; }

    [JsonPropertyName("suppression_threshold")]
    public int SuppressionThreshold { get; set; }

    [JsonPropertyName("corrupted")]
    public int Corrupted { get; set; }

    [JsonPropertyName("suppressed")]
    public int Suppressed { get; set; }

    [JsonPropertyName("origin")]
    public FwSystemInfo Origin { get; set; } = new();

    [JsonPropertyName("systems")]
    public List<FwCampaignSystem> Systems { get; set; } = new();

    [JsonIgnore]
    public DateTimeOffset? EndAtTime => Timestamp.ParseNullable(EndAt);
}

public sealed class FwCampaignSystem
{
    [JsonPropertyName("has_baseline")]
    public bool HasBaseline { get; set; }

    [JsonPropertyName("corruption_date")]
    public DateTimeOffset? CorruptionDate { get; set; }

    [JsonPropertyName("suppression_date")]
    public DateTimeOffset? SuppressionDate { get; set; }

    [JsonPropertyName("system")]
    public FwSystemInfo System { get; set; } = new();

    [JsonPropertyName("occupier_faction_id")]
    public long OccupierFactionId { get; set; }

    [JsonPropertyName("owner_faction_id")]
    public long OwnerFactionId { get; set; }

    [JsonPropertyName("line")]
    public string Line { get; set; } = string.Empty;

    [JsonPropertyName("corruption_state")]
    public int CorruptionState { get; set; }

    [JsonPropertyName("corruption_pct")]
    public double CorruptionPct { get; set; }

    [JsonPropertyName("suppression_state")]
    public int SuppressionState { get; set; }

    [JsonPropertyName("suppression_pct")]
    public double SuppressionPct { get; set; }

    [JsonPropertyName("corruption_24h")]
    public double Corruption24h { get; set; }

    [JsonPropertyName("suppression_24h")]
    public double Suppression24h { get; set; }
}
