using MaoshaPort.Http;

namespace MaoshaPort.Dscan;

/// <summary>Directional-scan module: create, read, update with anonymous edit tokens, and threat enrichment.</summary>
public sealed class DscanService
{
    private const string ScansPath = "/api/dscan/v1/scans";
    private readonly MaoshaHttpClient _http;

    public DscanService(MaoshaHttpClient http, DscanEditTokenStore? editTokens = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        EditTokens = editTokens ?? new DscanEditTokenStore();
    }

    public DscanEditTokenStore EditTokens { get; }

    /// <summary>POST /api/dscan/v1/scans and, like the page, remembers the returned edit token and recent-scan summary.</summary>
    public async Task<DscanCreateResponse> CreateAsync(DscanCreateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = await _http.PostAsync<DscanCreateResponse>(ScansPath, request, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (response.Scan is not null)
        {
            EditTokens.Remember(response.Id, response.EditToken, response.Scan);
        }

        return response;
    }

    public async Task<DscanScan> GetAsync(string scanId, CancellationToken cancellationToken = default)
    {
        ValidateScanId(scanId);
        return await _http.GetAsync<DscanScan>($"{ScansPath}/{Uri.EscapeDataString(scanId)}", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>POST /api/dscan/v1/scans/{id}/update, sending the remembered X-Dscan-Token when present.</summary>
    public async Task<DscanScan> UpdateAsync(string scanId, DscanUpdateRequest request, CancellationToken cancellationToken = default)
    {
        ValidateScanId(scanId);
        ArgumentNullException.ThrowIfNull(request);
        var token = EditTokens.GetToken(scanId);
        var scan = await UpdateWithTokenAsync(scanId, request, token, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token))
        {
            EditTokens.Remember(scanId, token, scan);
        }

        return scan;
    }

    /// <summary>Lower-level update with an explicit edit token (null for cookie/token-authenticated owners).</summary>
    public async Task<DscanScan> UpdateWithTokenAsync(string scanId, DscanUpdateRequest request, string? editToken,
        CancellationToken cancellationToken = default)
    {
        ValidateScanId(scanId);
        ArgumentNullException.ThrowIfNull(request);
        var headers = string.IsNullOrEmpty(editToken)
            ? null
            : new Dictionary<string, string> { ["X-Dscan-Token"] = editToken };
        return await _http.PostAsync<DscanScan>($"{ScansPath}/{Uri.EscapeDataString(scanId)}/update", request, headers,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// POST /api/killmail/v1/threat. The page sends at most the first 500 local character IDs, unique
    /// "ship" type IDs in chunks of 500, and the inferred system when present. Returns null when there
    /// are no local characters or no pilots with records, matching the disabled threat tab.
    /// </summary>
    public async Task<DscanThreatResult?> GetThreatAsync(DscanScan scan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        var localCharacters = scan.Local?.Characters;
        if (localCharacters is null || localCharacters.Count == 0)
        {
            return null;
        }

        var characterIds = localCharacters.Take(DscanAnalyzer.LocalCharacterLimit).Select(character => character.Id).ToList();
        var shipIds = scan.Ship?.Items
            .Where(item => item.Class == "ship")
            .Select(item => item.TypeId)
            .Distinct()
            .ToList() ?? new List<long>();
        var systemId = scan.Ship?.System?.Id;
        List<DscanThreatPilot>? pilots = null;
        var ships = new List<DscanThreatShip>();
        var chunks = Math.Max(1, (int)Math.Ceiling(shipIds.Count / (double)DscanAnalyzer.ShipTypeChunkSize));
        for (var index = 0; index < chunks; index++)
        {
            var request = new DscanThreatRequest
            {
                CharacterIds = characterIds,
                ShipTypeIds = shipIds.Skip(index * DscanAnalyzer.ShipTypeChunkSize).Take(DscanAnalyzer.ShipTypeChunkSize).ToList(),
                SystemId = systemId is > 0 ? systemId : null,
            };
            var response = await _http.PostAsync<DscanThreatResult>("/api/killmail/v1/threat", request,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            pilots ??= response.Pilots;
            ships.AddRange(response.Ships);
        }

        if (pilots is null || pilots.Count == 0)
        {
            return null;
        }

        return new DscanThreatResult { Pilots = pilots, Ships = ships };
    }

    private static void ValidateScanId(string scanId)
    {
        if (string.IsNullOrWhiteSpace(scanId))
        {
            throw new ArgumentException("Scan ID is required.", nameof(scanId));
        }
    }
}
