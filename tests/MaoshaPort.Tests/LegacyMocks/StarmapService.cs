using System.Globalization;
using MaoshaPort.Http;

namespace MaoshaPort.Starmap;

/// <summary>Starmap data and planning module: static universe, gate routes, jump ships, jump range and jump routes.</summary>
public sealed class StarmapService
{
    private const string BasePath = "/api/map/v1";
    private readonly MaoshaHttpClient _http;

    public StarmapService(MaoshaHttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public async Task<StarmapResponse> GetStarmapAsync(CancellationToken cancellationToken = default)
        => await _http.GetAsync<StarmapResponse>($"{BasePath}/starmap", cancellationToken: cancellationToken).ConfigureAwait(false);

    public async Task<JumpShipsResponse> GetJumpShipsAsync(CancellationToken cancellationToken = default)
        => await _http.GetAsync<JumpShipsResponse>($"{BasePath}/jump/ships", cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <summary>Gate-route planner. Waypoints and avoid lists are serialized as comma-separated ids, like the page.</summary>
    public async Task<GateRouteResponse> GetRouteAsync(MapRouteQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = new List<KeyValuePair<string, string?>>
        {
            new("from", query.From.ToString(CultureInfo.InvariantCulture)),
            new("to", query.To.ToString(CultureInfo.InvariantCulture)),
        };
        AddIdList(parameters, "waypoints", query.Waypoints);
        AddIdList(parameters, "avoid", query.Avoid);
        parameters.Add(new("prefer", string.IsNullOrEmpty(query.Prefer) ? "shortest" : query.Prefer));
        return await _http.GetAsync<GateRouteResponse>($"{BasePath}/route", parameters, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Capital / black-ops jump planner backed by CCP-style SDE distance data on the server.</summary>
    public async Task<JumpRouteResponse> GetJumpRouteAsync(JumpRouteQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = new List<KeyValuePair<string, string?>>
        {
            new("ship", query.Ship.ToString(CultureInfo.InvariantCulture)),
            new("jdc", query.Jdc.ToString(CultureInfo.InvariantCulture)),
            new("jfc", query.Jfc.ToString(CultureInfo.InvariantCulture)),
            new("jf", query.Jf.ToString(CultureInfo.InvariantCulture)),
            new("from", query.From.ToString(CultureInfo.InvariantCulture)),
            new("to", query.To.ToString(CultureInfo.InvariantCulture)),
        };
        AddIdList(parameters, "waypoints", query.Waypoints);
        AddIdList(parameters, "avoid", query.Avoid);
        return await _http.GetAsync<JumpRouteResponse>($"{BasePath}/jump/route", parameters, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Systems reachable from one origin in a single jump; jdc is 0..5 and boosts range by 20% per level.</summary>
    public async Task<JumpRangeResponse> GetJumpRangeAsync(long ship, long from, int jdc = 5,
        CancellationToken cancellationToken = default)
    {
        var parameters = new[]
        {
            new KeyValuePair<string, string?>("ship", ship.ToString(CultureInfo.InvariantCulture)),
            new KeyValuePair<string, string?>("jdc", jdc.ToString(CultureInfo.InvariantCulture)),
            new KeyValuePair<string, string?>("from", from.ToString(CultureInfo.InvariantCulture)),
        };
        return await _http.GetAsync<JumpRangeResponse>($"{BasePath}/jump/range", parameters, cancellationToken).ConfigureAwait(false);
    }

    private static void AddIdList(List<KeyValuePair<string, string?>> parameters, string name, IReadOnlyList<long>? values)
    {
        if (values is { Count: > 0 })
        {
            parameters.Add(new(name, string.Join(",", values.Select(value => value.ToString(CultureInfo.InvariantCulture)))));
        }
    }
}
