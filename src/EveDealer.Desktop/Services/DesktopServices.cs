using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;
using EveDealer.Core.Auth;
using EveDealer.Core.Configuration;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;

namespace EveDealer.Desktop.Services;

public sealed class DesktopServices : IDisposable
{
    public string ConfigPath { get; }
    public AppConfig Config { get; }
    public string? RestoreStatus { get; }
    public DealerDb Db { get; }
    public CharacterStore Characters { get; }
    public IndustryStore IndustryStore { get; }
    public ExtendedStore ExtendedStore { get; }
    public EsiClient Esi { get; }
    public SdeImportService Sde { get; }
    public IconPackService Icons { get; }
    public MarketSyncService MarketSync { get; }
    public TradeEngine Trade { get; }
    public ProductAnalysisService ProductAnalysis { get; }
    public AppraisalService Appraisal { get; }
    public IndustryEngine Industry { get; }
    public SsoAuthService Sso { get; }
    public MaoshaPort.MaoshaClient Portal { get; } = new();
    public CharacterSyncService CharacterSync { get; }
    public ExtendedServices Extended { get; }

    private readonly ConcurrentDictionary<int, BitmapImage?> _iconCache = new();

    public DesktopServices(string? baseDir=null)
    {
        baseDir ??= AppContext.BaseDirectory;
        ConfigPath = Path.Combine(baseDir, "dealer-config.json");
        Config = AppConfig.Load(ConfigPath);

        if (!Path.IsPathRooted(Config.DataDirectory))
            Config.DataDirectory = Path.Combine(baseDir, Config.DataDirectory);

        if (File.Exists(Path.Combine(Config.DataDirectory, "backups", "pending.txt")))
            RestoreStatus = DealerDb.ApplyPendingRestoreIfAny(Config.DataDirectory, Config.DbPath)
                ? "已恢复主库备份"
                : "未恢复，备份缺失、无法读取或与主库不兼容。原库未替换。";
        Db = new DealerDb(Config.DbPath);
        Characters = new CharacterStore(Db);
        IndustryStore = new IndustryStore(Db);
        ExtendedStore = new ExtendedStore(Db);
        Esi = new EsiClient(Config.UserAgent);
        Sde = new SdeImportService(Db, Esi, IndustryStore, ExtendedStore);
        Icons = new IconPackService(FindIconPack(baseDir), () => typeof(Dealer.Shell).Assembly.GetManifestResourceStream("icons.pack"));
        MarketSync = new MarketSyncService(Esi, Db);
        Trade = new TradeEngine(Db);
        ProductAnalysis = new ProductAnalysisService(Db);
        Appraisal = new AppraisalService(Db);
        Industry = new IndustryEngine(Db, IndustryStore, Esi);
        Sso = new SsoAuthService(Config, Db);
        CharacterSync = new CharacterSyncService(Esi, Sso, Db, Characters);
        Extended = new ExtendedServices(Esi, Sso, ExtendedStore, Characters);
    }

    public BitmapImage? GetIconImage(int typeId)
    {
        return _iconCache.GetOrAdd(typeId, id =>
        {
            var bytes = Icons.GetIconPngBytes(id);
            if (bytes is null || bytes.Length == 0) return null;
            try
            {
                using var ms = new MemoryStream(bytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        });
    }

    private static string? FindIconPack(string baseDir)
    {
        string[] candidates =
        [
            Path.Combine(baseDir, "icons.pack"),
            Path.Combine(Directory.GetCurrentDirectory(), "icons.pack"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "icons.pack"))
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    public void Dispose()
    {
        Config.Save(ConfigPath);
        Icons.Dispose();
        Portal.Dispose();
        Esi.Dispose();
        Db.Dispose();
    }
}
