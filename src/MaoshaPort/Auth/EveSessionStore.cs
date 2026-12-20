namespace MaoshaPort.Auth;

/// <summary>
/// Persistence boundary for native EVE OAuth sessions, including the long-lived refresh token.
/// The default is memory-only. A desktop host should encrypt persisted sessions with its OS secret store.
/// </summary>
public interface IEveSessionStore
{
    EveAuthSession? Current { get; }
    void Save(EveAuthSession session);
    void Clear();
}

public sealed class InMemoryEveSessionStore : IEveSessionStore
{
    private readonly object _gate = new();
    private EveAuthSession? _current;

    public EveAuthSession? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public void Save(EveAuthSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.AccessToken) || string.IsNullOrWhiteSpace(session.RefreshToken))
        {
            throw new ArgumentException("An EVE session requires both an access token and a refresh token.", nameof(session));
        }

        lock (_gate)
        {
            _current = session;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _current = null;
        }
    }
}
