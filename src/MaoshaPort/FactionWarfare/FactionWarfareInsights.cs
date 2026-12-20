using System.Globalization;
using MaoshaPort.Common;

namespace MaoshaPort.FactionWarfare;

public sealed record FwFrontSegment(long FactionId, int Count, bool Contested);

public sealed class FwCampaignGroup
{
    public long PirateFactionId { get; init; }
    public List<FwCampaign> Campaigns { get; init; } = new();
    public int SystemCount { get; init; }
}

/// <summary>Client-side filtering, grouping and formatting rules from the two faction-warfare tabs.</summary>
public static class FactionWarfareInsights
{
    public const string PrimaryColor = "#58A7BF";
    public const string PrimaryDarkColor = "#41707D";
    public const string FallbackColor = "#777d81";

    /// <summary>Port of the tug-bar segment builder, including its zero-count filtering and order.</summary>
    public static IReadOnlyList<FwFrontSegment> BuildFrontSegments(FwFront front)
    {
        ArgumentNullException.ThrowIfNull(front);
        var segments = new[]
        {
            new FwFrontSegment(front.AFactionId, front.AHeld - front.AContested, false),
            new FwFrontSegment(front.AFactionId, front.AContested, true),
            new FwFrontSegment(front.BFactionId, front.BContested, true),
            new FwFrontSegment(front.BFactionId, front.BHeld - front.BContested, false),
        };
        return segments.Where(segment => segment.Count > 0).ToList();
    }

    /// <summary>Front participants first, then remaining summary factions; includes only factions that have a summary row.</summary>
    public static IReadOnlyList<FwFactionSummary> OrderSummaries(FwOverview overview)
    {
        ArgumentNullException.ThrowIfNull(overview);
        var ids = new List<long>();
        var seen = new HashSet<long>();
        foreach (var front in overview.Fronts)
        {
            if (seen.Add(front.AFactionId)) ids.Add(front.AFactionId);
            if (seen.Add(front.BFactionId)) ids.Add(front.BFactionId);
        }

        foreach (var summary in overview.Summary)
        {
            if (seen.Add(summary.FactionId)) ids.Add(summary.FactionId);
        }

        var byId = overview.Summary.ToDictionary(summary => summary.FactionId, summary => summary);
        return ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
    }

    public static string FactionColor(long factionId)
    {
        return factionId switch
        {
            500001 => "#00acd1",
            500002 => "#fe3743",
            500003 => "#cd923b",
            500004 => "#37ba5b",
            500010 => "#d9d24a",
            500011 => "#c9b27a",
            _ => FallbackColor,
        };
    }

    public static string LineColor(string? line)
    {
        return line switch
        {
            FwLines.Front => "#FF454B",
            FwLines.Command => "#FFB845",
            FwLines.Rear => "#777d81",
            _ => FallbackColor,
        };
    }

    public static string StateColor(string? state)
    {
        return state switch
        {
            FwStates.Contested => "#FFB845",
            FwStates.Vulnerable => "#FF454B",
            FwStates.Captured => "#8DC169",
            _ => FallbackColor,
        };
    }

    public static string? FactionName(IEnumerable<FactionRef> factions, long factionId, string locale = "zh-CN")
    {
        var faction = factions.FirstOrDefault(item => item.Id == factionId);
        return string.IsNullOrEmpty(faction?.Name.Resolve(locale)) ? null : faction.Name.Resolve(locale);
    }

    public static string StateLabel(string? state, bool english = false)
    {
        return state switch
        {
            FwStates.Contested => english ? "Contested" : "争夺中",
            FwStates.Vulnerable => english ? "Vulnerable" : "可夺取",
            FwStates.Uncontested => english ? "Uncontested" : "未争夺",
            FwStates.Captured => english ? "Captured" : "已夺取",
            _ => state ?? "—",
        };
    }

    public static string LineLabel(string? line, bool english = false)
    {
        return line switch
        {
            FwLines.Front => english ? "Frontline" : "前线",
            FwLines.Command => english ? "Command" : "指挥",
            FwLines.Rear => english ? "Rear" : "后方",
            _ => "—",
        };
    }

    /// <summary>Warzone tab filters: line, contested state, localized substring search (en and zh), then selected sort.</summary>
    public static IReadOnlyList<FwSystem> FilterWarzoneSystems(IEnumerable<FwSystem> systems, string line = FwLines.All,
        string contested = FwStates.All, string? search = null, string locale = "zh-CN", string sort = "progress")
    {
        var query = GameFormat.TrimmedLower(search);
        var filtered = systems
            .Where(system => line == FwLines.All || system.Line == line)
            .Where(system => contested == FwStates.All || system.Contested == contested)
            .Where(system => Matches(system.System.Name, query));
        if (sort == "name")
        {
            var compareInfo = CultureInfo.GetCultureInfo(locale).CompareInfo;
            return filtered.OrderBy(system => system.System.Name.Resolve(locale), Comparer<string>.Create(compareInfo.Compare)).ToList();
        }

        return sort switch
        {
            "progress_24h" => filtered.OrderByDescending(system => system.Progress24h).ToList(),
            "kills_24h" => filtered.OrderByDescending(system => system.Kills24h).ToList(),
            _ => filtered.OrderByDescending(system => system.Progress).ToList(),
        };
    }

    /// <summary>Insurgency campaign-panel filters, using the same search/sort rules as the web page.</summary>
    public static IReadOnlyList<FwCampaignSystem> FilterCampaignSystems(IEnumerable<FwCampaignSystem> systems,
        string line = FwLines.All, string? search = null, string locale = "zh-CN", string sort = "corruption_pct")
    {
        var query = GameFormat.TrimmedLower(search);
        var filtered = systems
            .Where(system => line == FwLines.All || system.Line == line)
            .Where(system => Matches(system.System.Name, query));
        if (sort == "name")
        {
            var compareInfo = CultureInfo.GetCultureInfo(locale).CompareInfo;
            return filtered.OrderBy(system => system.System.Name.Resolve(locale), Comparer<string>.Create(compareInfo.Compare)).ToList();
        }

        return sort == "suppression_pct"
            ? filtered.OrderByDescending(system => system.SuppressionPct).ToList()
            : filtered.OrderByDescending(system => system.CorruptionPct).ToList();
    }

    /// <summary>Groups campaigns by pirate faction in first-seen order and counts distinct affected systems.</summary>
    public static IReadOnlyList<FwCampaignGroup> GroupCampaigns(IEnumerable<FwCampaign> campaigns)
    {
        var grouped = new Dictionary<long, List<FwCampaign>>();
        var order = new List<long>();
        foreach (var campaign in campaigns)
        {
            if (!grouped.TryGetValue(campaign.PirateFactionId, out var list))
            {
                list = new List<FwCampaign>();
                grouped[campaign.PirateFactionId] = list;
                order.Add(campaign.PirateFactionId);
            }

            list.Add(campaign);
        }

        return order.Select(id =>
        {
            var list = grouped[id];
            return new FwCampaignGroup
            {
                PirateFactionId = id,
                Campaigns = list,
                SystemCount = list.SelectMany(campaign => campaign.Systems).Select(system => system.System.Id).Distinct().Count(),
            };
        }).ToList();
    }

    public static double ThresholdPercent(int value, int threshold)
        => GameFormat.Clamp(GameFormat.Ratio(value, threshold), 0, 100);

    public static double ClampPercent(double value) => GameFormat.Clamp(value, 0, 100);

    public static string FormatPercent(double value, int digits = 1)
        => value.ToString("F" + digits, CultureInfo.InvariantCulture) + "%";

    public static string? MapFactionName(IReadOnlyList<FactionRef> factions, long id, string locale = "zh-CN")
    {
        var name = factions.FirstOrDefault(faction => faction.Id == id)?.Name.Resolve(locale);
        return string.IsNullOrEmpty(name) ? null : name;
    }

    private static bool Matches(LocalizedText? name, string query)
    {
        if (query.Length == 0)
        {
            return true;
        }

        return name is not null
               && (name.En.ToLowerInvariant().Contains(query, StringComparison.Ordinal)
                   || name.Zh.ToLowerInvariant().Contains(query, StringComparison.Ordinal));
    }
}
