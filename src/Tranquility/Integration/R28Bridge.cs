using EveDealer.Desktop.Services;

namespace Dealer.TQ;
public sealed class R28Bridge : IDisposable
{
    private readonly Esi api = new();
    private readonly Context context;
    private readonly CancellationTokenSource lifetime = new();
    public static IReadOnlyList<Module> Pages { get; } = Module.Discover();

    // Create a new bridge on login or pilot change. Dispose after removing its views.
    public R28Bridge(DesktopServices services, Catalog catalog, long? pilotId = null)
    {
        Pilot? pilot = null;
        if (pilotId is> 0)
        {
            var id = pilotId.Value;
            var profile = services.Characters.ListCharacters(id).SingleOrDefault(p => p.CharacterId == id);
            pilot = new(id, profile?.CorporationId ?? 0, async (scope, ct) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
                linked.Token.ThrowIfCancellationRequested();
                var saved = services.Db.GetToken(id);
                if (saved == null || saved.CharacterId != id || saved.NeedsRelogin || !saved.Scopes.Split(' ').Contains(scope, StringComparer.Ordinal))
                    throw new InvalidOperationException($"请为所选角色补充授权 {scope}");
                var access = await services.Sso.GetValidAccessTokenAsync(id, linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                return access;
            });
        }

        context = new(catalog, api, pilot);
    }

    public Desk Open(string moduleId)
    {
        ObjectDisposedException.ThrowIf(lifetime.IsCancellationRequested, this);
        var page = Pages.SingleOrDefault(m => m.Id == moduleId) ?? throw new ArgumentException("未安装模块 " + moduleId);
        return page.Create(context);
    }

    public void Dispose()
    {
        if (lifetime.IsCancellationRequested)
            return;
        lifetime.Cancel();
        api.Dispose();
        lifetime.Dispose();
    }
}
