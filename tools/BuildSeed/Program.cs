using System.IO.Compression;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;

if (args.Length != 3 || !long.TryParse(args[1], out var build) || build <= 0)
    throw new ArgumentException("BuildSeed <CCP SDE JSONL ZIP> <build number> <new seed.zip>");

// Never open an existing database or load desktop settings when building a release.
var dir = Directory.CreateTempSubdirectory("dealer-seed-");
try
{
    var path = Path.Combine(dir.FullName, "dealer.db");
    using var source = File.OpenRead(args[0]);
    using (var db = new DealerDb(path))
    using (var esi = new EsiClient("EveDealer-BuildSeed"))
    {
        var service = new SdeImportService(db, esi, new IndustryStore(db), new ExtendedStore(db));
        var result = await service.ImportFromZipAsync(args[0], build.ToString());
        if (db.QuickCheck() != "ok" || db.ListPilots().Count != 0 || db.GetSdeMeta("build_number", "") != build.ToString())
            throw new InvalidDataException("初始库校验失败。");
        Console.WriteLine(result);
    }
    if (File.Exists(path + "-wal")) throw new IOException("初始库尚未完成写入。");
    using var zip = ZipFile.Open(args[2], ZipArchiveMode.Create);
    zip.CreateEntryFromFile(args[0], $"sde-{build}.zip", CompressionLevel.NoCompression);
    zip.CreateEntryFromFile(path, "dealer.db");
}
finally { dir.Delete(true); }
