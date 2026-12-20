using MaoshaPort.Http;

namespace MaoshaPort.Incursion;

/// <summary>Sansha incursion module: current incursions, detail charts data, ended history and map layer states.</summary>
public sealed class IncursionService
{
    private const string BasePath = "/api/incursion/v1";
    private readonly MaoshaHttpClient _http;

    public IncursionService(MaoshaHttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public async Task<IncursionListResponse> GetCurrentAsync(CancellationToken cancellationToken = default)
        => await _http.GetAsync<IncursionListResponse>($"{BasePath}/incursions", cancellationToken: cancellationToken)
            .ConfigureAwait(false);

    public async Task<IncursionDetail> GetDetailAsync(long incursionId, CancellationToken cancellationToken = default)
    {
        if (incursionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(incursionId), "Incursion ID must be positive.");
        }

        return await _http.GetAsync<IncursionDetail>($"{BasePath}/incursions/{incursionId}", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Ended incursions, newest first. Pass the prior response's NextBefore to fetch the next page.</summary>
    public async Task<IncursionHistoryResponse> GetHistoryAsync(int limit = 20, string? before = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<KeyValuePair<string, string?>>
        {
            new("limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        if (!string.IsNullOrEmpty(before))
        {
            query.Add(new KeyValuePair<string, string?>("before", before));
        }

        return await _http.GetAsync<IncursionHistoryResponse>($"{BasePath}/history", query, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>All systems in active incursions, used by the starmap's incursion overlay.</summary>
    public async Task<IncursionSystemsResponse> GetSystemsAsync(CancellationToken cancellationToken = default)
        => await _http.GetAsync<IncursionSystemsResponse>($"{BasePath}/systems", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
}
