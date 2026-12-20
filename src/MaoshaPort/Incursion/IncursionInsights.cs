using MaoshaPort.Common;

namespace MaoshaPort.Incursion;

/// <summary>Pure formatting and stage rules from the incursion pages.</summary>
public static class IncursionInsights
{
    public static readonly string[] ActiveStates = { "established", "mobilizing", "withdrawing" };
    public static readonly string[] AllStates = { "established", "mobilizing", "withdrawing", "ended" };

    public static string StateLabel(string? state, bool english = false)
    {
        return state switch
        {
            "established" => english ? "Established" : "已建立",
            "mobilizing" => english ? "Mobilizing" : "动员中",
            "withdrawing" => english ? "Withdrawing" : "撤退中",
            "ended" => english ? "Ended" : "已结束",
            _ => state ?? "—",
        };
    }

    public static string FormatInfluence(double influence) => GameFormat.FormatFractionAsPercent(influence);

    public static string SovereigntyName(IncursionSovereignty? sov, string locale = "zh-CN")
        => sov is null ? string.Empty : sov.AllianceId != 0 ? sov.AllianceName : sov.FactionName.Resolve(locale);

    /// <summary>Format an incursion's elapsed time. A "≥ " prefix appears when the true spawn was not observed.</summary>
    public static string FormatDuration(IncursionSummary item, DateTimeOffset end)
    {
        var duration = GameFormat.FormatDuration((end - item.FirstSeenAt).TotalSeconds);
        return item.SpawnObserved ? duration : "≥ " + duration;
    }

    public static string FormatDuration(IncursionHistoryItem item)
        => FormatDuration(item, item.EndedAt);

    private static string FormatDuration(IncursionHistoryItem item, DateTimeOffset end)
    {
        var duration = GameFormat.FormatDuration((end - item.FirstSeenAt).TotalSeconds);
        return item.SpawnObserved ? duration : "≥ " + duration;
    }

    /// <summary>Initial "spawned" timestamp label; unobserved spawns are labelled as earlier than first sighting.</summary>
    public static string SpawnLabel(IncursionSummary item, bool english = false)
        => FormatSpawnLabel(item.FirstSeenAt, item.SpawnObserved, english);

    public static string SpawnLabel(IncursionHistoryItem item, bool english = false)
        => FormatSpawnLabel(item.FirstSeenAt, item.SpawnObserved, english);

    private static string FormatSpawnLabel(DateTimeOffset firstSeenAt, bool spawnObserved, bool english)
        => !spawnObserved
            ? (english ? "before " : "早于 ") + FormatLocalTime(firstSeenAt)
            : FormatLocalTime(firstSeenAt);

    /// <summary>Format one stage timestamp, preserving the "before first seen" rule for the initial observation.</summary>
    public static string? StageLabel(IncursionSummary item, DateTimeOffset? timestamp, bool english = false)
    {
        if (timestamp is null)
        {
            return null;
        }

        if (!item.SpawnObserved && timestamp == item.FirstSeenAt)
        {
            return (english ? "before " : "早于 ") + FormatLocalTime(timestamp.Value);
        }

        return FormatLocalTime(timestamp.Value);
    }

    public static string FormatLocalTime(DateTimeOffset value)
        => value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Active detail state is "ended" once ended_at exists, otherwise the server state.</summary>
    public static string EffectiveState(IncursionDetail detail)
        => detail.EndedAt is not null ? "ended" : string.IsNullOrEmpty(detail.State) ? "established" : detail.State;

    public static string StateColor(string? state, bool forStatusText = false)
    {
        return state switch
        {
            "established" => "#60b358",
            "mobilizing" => "#df6437",
            "withdrawing" => forStatusText ? "#e0605f" : "#af3736",
            _ => "var(--eve-text-2)",
        };
    }
}
