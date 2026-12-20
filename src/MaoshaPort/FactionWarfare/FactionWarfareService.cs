using System.Globalization;
using MaoshaPort.Common;
using MaoshaPort.Http;

namespace MaoshaPort.FactionWarfare;

public sealed class FwFlipChunk
{
    public List<FactionRef> Factions { get; init; } = new();
    public List<FwSystemFlip> Flips { get; init; } = new();
    public bool HasMore { get; init; }
}

/// <summary>Faction-warfare module: warzone overview, systems/details/history/kills, flip log and pirate insurgencies.</summary>
public sealed class FactionWarfareService
{
    private const string BasePath = "/api/fw/v1";
    private const int FlipPageSize = 50;
    private const int FlipProbeLimit = 51;
    private const int FlipMaxLimit = 200;
    private readonly MaoshaHttpClient _http;

    public FactionWarfareService(MaoshaHttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public async Task<FwOverview> GetOverviewAsync(CancellationToken cancellationToken = default)
        => await _http.GetAsync<FwOverview>($"{BasePath}/overview", cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <summary>GET /api/fw/v1/systems. The server accepts faction, line and contested filters.</summary>
    public async Task<FwSystemsResponse> GetSystemsAsync(long? factionId = null, string? line = null, string? contested = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<KeyValuePair<string, string?>>();
        if (factionId is not null)
        {
            query.Add(new("faction", factionId.Value.ToString(CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrEmpty(line))
        {
            query.Add(new("line", line));
        }

        if (!string.IsNullOrEmpty(contested))
        {
            query.Add(new("contested", contested));
        }

        return await _http.GetAsync<FwSystemsResponse>($"{BasePath}/systems", query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FwSystemDetailResponse> GetSystemAsync(long systemId, CancellationToken cancellationToken = default)
    {
        ValidatePositive(systemId, nameof(systemId));
        return await _http.GetAsync<FwSystemDetailResponse>($"{BasePath}/systems/{systemId}", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Progress history. Supported range values are 24h, 7d, 30d and all (default 7d).</summary>
    public async Task<FwHistoryResponse> GetSystemHistoryAsync(long systemId, string range = FwRanges.Week,
        CancellationToken cancellationToken = default)
    {
        ValidatePositive(systemId, nameof(systemId));
        var query = new[] { new KeyValuePair<string, string?>("range", range) };
        return await _http.GetAsync<FwHistoryResponse>($"{BasePath}/systems/{systemId}/history", query, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Hourly/daily kill buckets. Supported range values are 24h and 7d (default 24h).</summary>
    public async Task<FwKillsResponse> GetSystemKillsAsync(long systemId, string range = FwRanges.Day,
        CancellationToken cancellationToken = default)
    {
        ValidatePositive(systemId, nameof(systemId));
        var query = new[] { new KeyValuePair<string, string?>("range", range) };
        return await _http.GetAsync<FwKillsResponse>($"{BasePath}/systems/{systemId}/kills", query, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Raw flip-log request. The website's normal ranges are 24h and 7d; before is an observed_at cursor.</summary>
    public async Task<FwFlipsResponse> GetFlipsAsync(string? range = FwRanges.Day, string? before = null, int? limit = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<KeyValuePair<string, string?>>();
        if (!string.IsNullOrEmpty(range))
        {
            query.Add(new("range", range));
        }

        if (!string.IsNullOrEmpty(before))
        {
            query.Add(new("before", before));
        }

        if (limit is not null)
        {
            query.Add(new("limit", limit.Value.ToString(CultureInfo.InvariantCulture)));
        }

        return await _http.GetAsync<FwFlipsResponse>($"{BasePath}/flips", query, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Port of the warzone flip-list paginator. It requests 51 rows; when rows 50 and 51 share an
    /// observed_at timestamp it widens the request to 200 and never splits that timestamp group.
    /// HasMore reports whether another page exists.
    /// </summary>
    public async Task<FwFlipChunk> GetFlipsChunkAsync(string range = FwRanges.Day, string? before = null,
        CancellationToken cancellationToken = default)
    {
        var probe = await GetFlipsAsync(range, before, FlipProbeLimit, cancellationToken).ConfigureAwait(false);
        var boundary = probe.Flips.Count > FlipPageSize - 1 ? probe.Flips[FlipPageSize - 1].ObservedAt : (DateTimeOffset?)null;
        var nextAtBoundary = probe.Flips.Count > FlipPageSize ? probe.Flips[FlipPageSize].ObservedAt : (DateTimeOffset?)null;
        if (boundary is null || nextAtBoundary != boundary)
        {
            return new FwFlipChunk
            {
                Factions = probe.Factions,
                Flips = probe.Flips.Take(FlipPageSize).ToList(),
                HasMore = probe.Flips.Count > FlipPageSize,
            };
        }

        var wide = await GetFlipsAsync(range, before, FlipMaxLimit, cancellationToken).ConfigureAwait(false);
        var splitIndex = -1;
        for (var index = FlipPageSize; index < wide.Flips.Count; index++)
        {
            if (wide.Flips[index].ObservedAt != boundary.Value)
            {
                splitIndex = index;
                break;
            }
        }

        var end = splitIndex == -1 ? wide.Flips.Count : splitIndex;
        return new FwFlipChunk
        {
            Factions = wide.Factions,
            Flips = wide.Flips.Take(end).ToList(),
            HasMore = splitIndex != -1 || wide.Flips.Count == FlipMaxLimit,
        };
    }

    /// <summary>Pirate insurgency campaigns (corruption / suppression states), grouped by the client afterward.</summary>
    public async Task<FwInsurgencyResponse> GetInsurgencyAsync(CancellationToken cancellationToken = default)
        => await _http.GetAsync<FwInsurgencyResponse>($"{BasePath}/insurgency", cancellationToken: cancellationToken)
            .ConfigureAwait(false);

    private static void ValidatePositive(long value, string parameterName)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, "ID must be positive.");
        }
    }
}
