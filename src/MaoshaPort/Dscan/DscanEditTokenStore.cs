using System.Text.Json;
using System.Text.Json.Serialization;
using MaoshaPort.Common;

namespace MaoshaPort.Dscan;

/// <summary>
/// Port of localStorage key "maomao.dscan.tokens": remembers anonymous edit tokens and a
/// compact summary of the ten most recently created scans. An optional JSON file gives a
/// desktop process the same persistence the browser gets from localStorage.
/// </summary>
public sealed class DscanEditTokenStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DscanCachedToken> _entries = new(StringComparer.Ordinal);
    private readonly string? _path;

    public DscanEditTokenStore(string? persistencePath = null)
    {
        _path = persistencePath;
        if (!string.IsNullOrEmpty(_path))
        {
            Load();
        }
    }

    public string? GetToken(string scanId)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(scanId, out var entry) && !string.IsNullOrWhiteSpace(entry.Token)
                ? entry.Token
                : null;
        }
    }

    public void Remember(string scanId, string token, DscanScan scan)
    {
        if (string.IsNullOrEmpty(scanId) || string.IsNullOrWhiteSpace(token) || scan is null)
        {
            return;
        }

        var totals = scan.Ship is null ? null : DscanAnalyzer.Aggregate(scan.Ship.Items).Totals;
        var system = scan.Ship?.System;
        var entry = new DscanCachedToken
        {
            Token = token,
            CreatedAt = scan.CreatedAt,
            System = system is null
                ? null
                : new DscanCachedSystem
                {
                    Name = new LocalizedText { En = system.Name.En, Zh = system.Name.Zh },
                    Security = system.Security,
                },
            Ships = totals is null ? null : checked((int)totals.Ships),
            Capitals = totals is null ? null : checked((int)totals.Capitals),
            Characters = scan.Local?.Characters.Count ?? 0,
        };

        lock (_gate)
        {
            _entries[scanId] = entry;
            Persist();
        }
    }

    public IReadOnlyList<DscanRecentScan> GetRecent(int limit = 10)
    {
        if (limit <= 0)
        {
            return Array.Empty<DscanRecentScan>();
        }

        lock (_gate)
        {
            return _entries
                .Where(pair => IsValidRecent(pair.Value))
                .Select(pair => ToRecent(pair.Key, pair.Value))
                .OrderByDescending(item => item.CreatedAt)
                .Take(limit)
                .ToList();
        }
    }

    private static bool IsValidRecent(DscanCachedToken entry)
        => !string.IsNullOrWhiteSpace(entry.Token)
           && entry.CreatedAt is not null
           && (entry.System is null
               || (entry.System.Name is not null && double.IsFinite(entry.System.Security)))
           && entry.Characters is not null;

    private static DscanRecentScan ToRecent(string id, DscanCachedToken entry)
        => new()
        {
            Id = id,
            Token = entry.Token,
            CreatedAt = entry.CreatedAt!.Value,
            System = entry.System is null
                ? null
                : new DscanCachedSystem
                {
                    Name = new LocalizedText { En = entry.System.Name.En, Zh = entry.System.Name.Zh },
                    Security = entry.System.Security,
                },
            Ships = entry.Ships,
            Capitals = entry.Capitals,
            Characters = entry.Characters ?? 0,
        };

    private void Load()
    {
        try
        {
            if (string.IsNullOrEmpty(_path) || !File.Exists(_path))
            {
                return;
            }

            var text = File.ReadAllText(_path);
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    var oldToken = property.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(oldToken))
                    {
                        _entries[property.Name] = new DscanCachedToken { Token = oldToken };
                    }
                }
                else if (property.Value.ValueKind == JsonValueKind.Object)
                {
                    try
                    {
                        var entry = property.Value.Deserialize<DscanCachedToken>(JsonOptions.Default);
                        if (entry is not null)
                        {
                            _entries[property.Name] = entry;
                        }
                    }
                    catch (Exception ex) when (ex is JsonException or FormatException or OverflowException)
                    {
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _entries.Clear();
        }
    }

    private void Persist()
    {
        if (string.IsNullOrEmpty(_path))
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(_entries, JsonOptions.Default);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

public sealed class DscanRecentScan
{
    public string Id { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DscanCachedSystem? System { get; set; }
    public int? Ships { get; set; }
    public int? Capitals { get; set; }
    public int Characters { get; set; }
}

public sealed class DscanCachedSystem
{
    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();

    [JsonPropertyName("security")]
    public double Security { get; set; }
}

public sealed class DscanCachedToken
{
    [JsonPropertyName("token")]
    public string Token { get; set; } = string.Empty;

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("system")]
    public DscanCachedSystem? System { get; set; }

    [JsonPropertyName("ships")]
    public int? Ships { get; set; }

    [JsonPropertyName("capitals")]
    public int? Capitals { get; set; }

    [JsonPropertyName("characters")]
    public int? Characters { get; set; }
}
