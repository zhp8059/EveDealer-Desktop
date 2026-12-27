using System.IO.Compression;
using System.Text.Json;
using System.Text;

namespace EveDealer.Core.Services;

/// <summary>
/// 读取原版兼容的 icons.pack (ZIP: index.json + categories.json + PNG)。
/// 仅返回原始 PNG 字节，零 UI 框架依赖，WPF 与未来 Web 均可直接复用。
/// </summary>
public sealed class IconPackService : IDisposable
{
    private readonly object _lock = new();
    private ZipArchive? _zip;
    private Lazy<IconPackService>? _embedded;
    private Dictionary<int, ZipArchiveEntry?> _index = new();

    public bool IsLoaded => _zip is not null && _index.Count > 0;
    public int IndexedCount => _index.Count;

    public IconPackService(string? packPath, Func<Stream?>? fallback = null)
    {
        try
        {
            if (File.Exists(packPath))
            {
                // A previously installed pack may predate ships included with this build.
                if(fallback!=null)_embedded=new(()=>new IconPackService(null,fallback));
                _zip = ZipFile.OpenRead(packPath);
            }
            else if (fallback?.Invoke() is Stream embedded) _zip = new ZipArchive(embedded, ZipArchiveMode.Read);
            else return;
            var idxEntry = _zip.GetEntry("index.json");
            if (idxEntry is not null)
            {
                using var stream = idxEntry.Open();
                // Keep numeric IDs and references to shared ZIP entries.
                var bytes = new byte[checked((int)idxEntry.Length)];
                stream.ReadExactly(bytes);
                var names = new Dictionary<string, ZipArchiveEntry>(_zip.Entries.Count, StringComparer.Ordinal);
                foreach (var entry in _zip.Entries) names.TryAdd(entry.FullName, entry);
                var lookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
                Span<char> buffer = stackalloc char[128];
                var reader = new Utf8JsonReader(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)
                    ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes);
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    bool numeric = reader.ValueIsEscaped ? int.TryParse(reader.GetString(), out var id)
                        : int.TryParse(reader.ValueSpan, out id);
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String) throw new JsonException();
                    if (!numeric) continue;
                    // Resolve repeated icon names without allocating a string for each type.
                    if (reader.ValueSpan.Length > buffer.Length) _index[id] = _zip.GetEntry(reader.GetString()!);
                    else
                    {
                        lookup.TryGetValue(buffer[..reader.CopyString(buffer)], out var icon);
                        _index[id] = icon;
                    }
                }
                if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) throw new JsonException();
            }
        }
        catch
        {
            _zip?.Dispose();
            _zip = null;
            _index = new();
        }
    }

    public byte[]? GetIconPngBytes(int typeId)
    {
        lock (_lock)
        {
            if (_zip == null || _index.GetValueOrDefault(typeId) is not {} entry)
                return _embedded?.Value.GetIconPngBytes(typeId);
            using var src = entry.Open();
            var bytes = new byte[checked((int)entry.Length)];
            src.ReadExactly(bytes);
            return bytes;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _zip?.Dispose();
            _zip = null;
            _index.Clear();
            if(_embedded?.IsValueCreated==true)_embedded.Value.Dispose();
            _embedded=null;
        }
    }
}
