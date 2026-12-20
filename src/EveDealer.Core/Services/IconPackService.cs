using System.IO.Compression;
using System.Text.Json;

namespace EveDealer.Core.Services;

/// <summary>
/// 读取原版兼容的 icons.pack (ZIP: index.json + categories.json + PNG)。
/// 仅返回原始 PNG 字节，零 UI 框架依赖，WPF 与未来 Web 均可直接复用。
/// </summary>
public sealed class IconPackService : IDisposable
{
    private readonly object _lock = new();
    private ZipArchive? _zip;
    private Dictionary<string, string> _index = new();

    public bool IsLoaded => _zip is not null && _index.Count > 0;
    public int IndexedCount => _index.Count;

    public IconPackService(string? packPath, Func<Stream?>? fallback = null)
    {
        try
        {
            if (File.Exists(packPath)) _zip = ZipFile.OpenRead(packPath);
            else if (fallback?.Invoke() is Stream embedded) _zip = new ZipArchive(embedded, ZipArchiveMode.Read);
            else return;
            var idxEntry = _zip.GetEntry("index.json");
            if (idxEntry is not null)
            {
                using var sr = new StreamReader(idxEntry.Open());
                _index = JsonSerializer.Deserialize<Dictionary<string, string>>(sr.ReadToEnd()) ?? new();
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
        if (_zip is null || !_index.TryGetValue(typeId.ToString(), out var entryName))
            return null;

        lock (_lock)
        {
            var entry = _zip.GetEntry(entryName);
            if (entry is null) return null;
            using var src = entry.Open();
            using var ms = new MemoryStream((int)Math.Max(1024, entry.Length));
            src.CopyTo(ms);
            return ms.ToArray();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _zip?.Dispose();
            _zip = null;
        }
    }
}
