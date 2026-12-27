using System.Globalization;

namespace MaoshaPort.Dscan;

public sealed record DscanInputAnalysis(int LineCount, bool IsShipScan, int OnGridCount)
{
    public IReadOnlyList<string> Entries { get; init; } = [];
}

public sealed class DscanTotals
{
    public long Ships { get; set; }
    public long Capitals { get; set; }
    public long Structures { get; set; }
    public long Misc { get; set; }
}

public sealed class DscanCountedItem
{
    public DscanCountedItem(DscanShipItem item, long count)
    {
        Item = item;
        Count = count;
    }

    public DscanShipItem Item { get; }
    public long Count { get; }
}

public sealed class DscanShipGroup
{
    public long Id { get; init; }
    public Common.LocalizedText Name { get; init; } = new();
    public bool Capital { get; init; }
    public long Count { get; set; }
    public List<DscanCountedItem> Rows { get; } = new();
}

public sealed class DscanAggregate
{
    public DscanTotals Totals { get; init; } = new();
    public List<DscanCountedItem> Ships { get; } = new();
    public List<DscanCountedItem> Structures { get; } = new();
    public List<DscanCountedItem> Misc { get; } = new();
    public List<DscanShipGroup> Groups { get; } = new();
}

/// <summary>Pure client-side logic extracted from the web D-Scan bundle.</summary>
public static class DscanAnalyzer
{
    public const int LocalCharacterLimit = 500;
    public const int ShipTypeChunkSize = 500;

    /// <summary>Order used by the "combat reconnaissance ships" stepper on the web page.</summary>
    public static IReadOnlyList<DscanReconShip> ReconShips { get; } = new[]
    {
        new DscanReconShip(11961, "Huginn", "休津级"),
        new DscanReconShip(11971, "Lachesis", "拉克希斯级"),
        new DscanReconShip(11959, "Rook", "白嘴鸦级"),
        new DscanReconShip(20125, "Curse", "诅咒级"),
        new DscanReconShip(97904, "Penitence", "赎罪级"),
    };

    /// <summary>Port of the scan-form detector that decides between local and ship scan input.</summary>
    public static DscanInputAnalysis AnalyzeInput(string? text)
    {
        var lines = (text ?? "").Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        if (!lines.Any(line => line.Contains('\t')))
            return new(lines.Length, false, 0)
            {
                Entries = lines.Select(line => line.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            };

        var types = new List<string>();
        int visible = 0;
        foreach (var line in lines)
        {
            var fields = line.Split('\t', StringSplitOptions.TrimEntries);
            if (fields.Length != 4 || fields[2].Length == 0 || fields[3].Length == 0 ||
                !long.TryParse(fields[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) || id <= 0)
                continue;
            types.Add(fields[2]);
            if (fields[3] != "-") visible++;
        }
        return new(lines.Length, true, visible) { Entries = types };
    }

    /// <summary>Builds the manual payload in the same fixed order as the frontend; only positive counts are sent.</summary>
    public static List<DscanManualEntry> BuildManualPayload(IReadOnlyDictionary<long, int> counts)
    {
        var result = new List<DscanManualEntry>();
        foreach (var ship in ReconShips)
        {
            if (counts.TryGetValue(ship.TypeId, out var count) && count > 0)
            {
                result.Add(new DscanManualEntry { TypeId = ship.TypeId, Count = count });
            }
        }

        return result;
    }

    /// <summary>
    /// Port of the result aggregation: choose total or on-grid quantity per row, sort by count,
    /// split ships/structures/misc, accumulate capitals and group ships with non-capitals first.
    /// Ordering is stable, matching modern JavaScript Array.prototype.sort.
    /// </summary>
    public static DscanAggregate Aggregate(IEnumerable<DscanShipItem> items, bool onGridOnly = false)
    {
        var aggregate = new DscanAggregate();
        var ordered = items
            .Select(item => new DscanCountedItem(item, onGridOnly ? item.OnGrid : item.Total))
            .Where(row => row.Count > 0)
            .OrderByDescending(row => row.Count)
            .ToList();
        var groups = new Dictionary<long, DscanShipGroup>();

        foreach (var row in ordered)
        {
            var item = row.Item;
            if (item.Class == "structure")
            {
                aggregate.Structures.Add(row);
                aggregate.Totals.Structures += row.Count;
            }
            else if (item.Class == "misc")
            {
                aggregate.Misc.Add(row);
                aggregate.Totals.Misc += row.Count;
            }
            else
            {
                aggregate.Ships.Add(row);
                aggregate.Totals.Ships += row.Count;
                if (item.Capital)
                {
                    aggregate.Totals.Capitals += row.Count;
                }

                if (!groups.TryGetValue(item.GroupId, out var group))
                {
                    group = new DscanShipGroup
                    {
                        Id = item.GroupId,
                        Name = new Common.LocalizedText { En = item.GroupName.En, Zh = item.GroupName.Zh },
                        Capital = item.Capital,
                    };
                    groups[item.GroupId] = group;
                }

                group.Count += row.Count;
                group.Rows.Add(row);
            }
        }

        aggregate.Groups.AddRange(groups.Values
            .OrderBy(group => group.Capital ? 1 : 0)
            .ThenByDescending(group => group.Count));
        return aggregate;
    }

    /// <summary>Joins threat pilots to local-scan characters, dropping pilots absent from the paste, sorted by score.</summary>
    public static IReadOnlyList<(DscanThreatPilot Pilot, DscanLocalCharacter Character)> JoinThreatPilots(
        DscanThreatResult? threat, DscanLocalSummary? local)
    {
        if (threat is null || local is null)
        {
            return Array.Empty<(DscanThreatPilot, DscanLocalCharacter)>();
        }

        var characters = local.Characters.ToDictionary(character => character.Id);
        return threat.Pilots
            .OrderByDescending(pilot => pilot.Score)
            .Where(pilot => characters.ContainsKey(pilot.CharacterId))
            .Select(pilot => (pilot, characters[pilot.CharacterId]))
            .ToList();
    }

}
