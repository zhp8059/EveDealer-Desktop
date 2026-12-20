using MaoshaPort.Common;
using MaoshaPort.Dscan;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Http;
using MaoshaPort.Incursion;
using MaoshaPort.Starmap;

namespace MaoshaPort;

/// <summary>
/// Composition root for the public maomao modules: D-Scan, Sansha incursions, faction warfare
/// and starmap. Login is intentionally separate: the only supported login is <see cref="Auth.EveSsoClient"/>,
/// which authenticates directly with the official EVE SSO and does not use this client.
/// </summary>
public sealed class MaoshaClient : IDisposable
{
    private bool _disposed;

    public MaoshaClient(MaoshaClientOptions? options = null, DscanEditTokenStore? dscanEditTokens = null)
    {
        Http = new MaoshaHttpClient(options);
        Dscan = new DscanService(Http, dscanEditTokens ?? new DscanEditTokenStore());
        Incursions = new IncursionService(Http);
        FactionWarfare = new FactionWarfareService(Http);
        Starmap = new StarmapService(Http);
    }

    public MaoshaHttpClient Http { get; }
    public DscanService Dscan { get; }
    public IncursionService Incursions { get; }
    public FactionWarfareService FactionWarfare { get; }
    public StarmapService Starmap { get; }

    /// <summary>Portal flags used by the web page to decide whether each optional public module is online.</summary>
    public async Task<PortalModulesResponse> GetModulesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return await Http.GetAsync<PortalModulesResponse>("/api/portal/v1/modules", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Http.Dispose();
    }
}
