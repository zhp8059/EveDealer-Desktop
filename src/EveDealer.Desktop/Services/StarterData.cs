using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace EveDealer.Desktop.Services;

internal static class StarterData
{
    internal static void Install(string directory, Stream source)
    {
        var database = Path.Combine(directory, "dealer.db");
        if (File.Exists(database) || File.Exists(database + "-wal") || File.Exists(database + "-shm") ||
            File.Exists(database + "-journal")) return;

        using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count != 2 || archive.Entries[0] is not { Length: > 0 } sde ||
            !Regex.IsMatch(sde.FullName, @"\Asde-[0-9]+\.zip\z") ||
            archive.Entries[1] is not { FullName: "dealer.db", Length: > 0 } db)
            throw new InvalidDataException("内置静态数据包格式错误。");
        var cache = Directory.CreateDirectory(Path.Combine(directory, "sde"));
        CopyNew(sde, Path.Combine(cache.FullName, sde.FullName));
        CopyNew(db, database);
    }

    // Only publish complete files, including when two instances start together.
    static void CopyNew(ZipArchiveEntry entry, string path)
    {
        if (File.Exists(path)) return;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            entry.ExtractToFile(temp);
            File.Move(temp, path);
        }
        catch (IOException) when (File.Exists(path)) { }
        finally { File.Delete(temp); }
    }
}
