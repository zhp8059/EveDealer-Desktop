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
    public string LastDbCheck { get; set; } = "等待检查";
    public CharacterStore Characters { get; }
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<(string Build,EveDealer.Core.Models.LpOfferRow Offer),int> VerifiedLpCopies=new();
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
    internal CcpCombatGateway Portal { get; }
    public CharacterSyncService CharacterSync { get; }
    internal event Action? HangarsChanged;
    internal void NotifyHangarsChanged()=>HangarsChanged?.Invoke();
    public ExtendedServices Extended { get; }
    internal CorporationSession Corporations { get; }

    sealed class IconCacheEntry(int typeId,BitmapImage? image)
    {
        internal int TypeId {get;}=typeId;
        internal BitmapImage? Image {get;}=image;
    }
    internal const int IconCacheCapacity=256;
    readonly object _iconGate=new();
    readonly Dictionary<int,LinkedListNode<IconCacheEntry>> _iconCache=new();
    readonly LinkedList<IconCacheEntry> _iconLru=new();
    int _iconHits,_iconMisses,_iconDecoded,_iconEvicted;
    internal int IconCacheCount {get{lock(_iconGate)return _iconCache.Count;}}
    internal int IconCacheHits {get{lock(_iconGate)return _iconHits;}}
    internal int IconCacheMisses {get{lock(_iconGate)return _iconMisses;}}
    internal int IconBitmapDecodeCount {get{lock(_iconGate)return _iconDecoded;}}
    internal int IconCacheEvictions {get{lock(_iconGate)return _iconEvicted;}}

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
        if (RestoreStatus == null && !File.Exists(Config.DbPath))
        {
            using var seed = typeof(DesktopServices).Assembly.GetManifestResourceStream("dealer-seed.zip");
            if (seed != null) StarterData.Install(Config.DataDirectory, seed);
        }
        Db = new DealerDb(Config.DbPath);
        Characters = new CharacterStore(Db);
        IndustryStore = new IndustryStore(Db);
        ExtendedStore = new ExtendedStore(Db);
        Esi = new EsiClient(Config.UserAgent);
        Portal = new(Db);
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
        Corporations = new(Db,Characters,CharacterSync,Esi,Extended);
    }

    public BitmapImage? GetIconImage(int typeId)
    {
        lock(_iconGate)
        {
            if(_iconCache.TryGetValue(typeId,out var hit))
            {
                _iconHits++;
                _iconLru.Remove(hit);
                _iconLru.AddFirst(hit);
                return hit.Value.Image;
            }
            _iconMisses++;
            BitmapImage? image=DecodeIcon(typeId);
            var node=_iconLru.AddFirst(new IconCacheEntry(typeId,image));
            _iconCache[typeId]=node;
            while(_iconCache.Count>IconCacheCapacity && _iconLru.Last is {} oldest)
            {
                _iconLru.RemoveLast();
                _iconCache.Remove(oldest.Value.TypeId);
                _iconEvicted++;
            }
            return image;
        }
    }

    BitmapImage? DecodeIcon(int typeId)
    {
        var bytes=Icons.GetIconPngBytes(typeId);
        if(bytes is null || bytes.Length==0)return null;
        try
        {
            using var ms=new MemoryStream(bytes);
            var bmp=new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption=BitmapCacheOption.OnLoad;
            bmp.StreamSource=ms;
            bmp.EndInit();
            bmp.Freeze();
            _iconDecoded++;
            return bmp;
        }
        catch{return null;}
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
        lock(_iconGate)
        {
            Icons.Dispose();
            _iconCache.Clear();
            _iconLru.Clear();
        }
        Config.Save(ConfigPath);
        Esi.Dispose();
        Db.Dispose();
    }
}
