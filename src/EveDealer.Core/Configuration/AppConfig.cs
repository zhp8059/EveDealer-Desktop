using System.Text.Json;

namespace EveDealer.Core.Configuration;

public sealed record HubInfo(int RegionId, long StationId, string Name, string ShortName)
{
    public override string ToString() => Name;
}

public sealed class AppConfig
{
    public string ClientId { get; set; } = "";
    public string CallbackUrl { get; set; } = "";
    public string UserAgent { get; set; } = "eve-dealer-csharp/3.1 (+https://developers.eveonline.com/)";
    public string DataDirectory { get; set; } = "data";
    public bool DarkTheme { get; set; } = false;
    public bool CompactRows { get; set; } = false;
    public bool OfflineImages { get; set; }
    public int DefaultOriginRegion { get; set; } = 10000002;      // Jita
    public int DefaultDestinationRegion { get; set; } = 10000043; // Amarr

    public const string EsiBaseUrl = "https://esi.evetech.net/latest";
    public const string Datasource = "tranquility";


    public const string SdeLatestUrl = "https://developers.eveonline.com/static-data/tranquility/latest.jsonl";
    public static string SdeZipUrl(long build) =>
        $"https://developers.eveonline.com/static-data/tranquility/eve-online-static-data-{build}-jsonl.zip";

    public const string BuiltinClientId = MaoshaPort.Auth.EveSsoDefaults.ClientId;
    public const string BuiltinCallbackUrl = MaoshaPort.Auth.EveSsoDefaults.RedirectUri;

    public static readonly IReadOnlyList<string> CharacterScopes =
    [
        "esi-industry.read_character_jobs.v1",
        "esi-characters.read_blueprints.v1",
        "esi-assets.read_assets.v1",
        "esi-universe.read_structures.v1",
        "esi-characters.read_corporation_roles.v1",
        "esi-skills.read_skills.v1",
        "esi-location.read_location.v1",
        "esi-markets.read_character_orders.v1"
    ];

    public static readonly IReadOnlyList<string> CorporationScopes =
    [
        "esi-industry.read_corporation_jobs.v1",
        "esi-corporations.read_blueprints.v1",
        "esi-assets.read_corporation_assets.v1",
        "esi-corporations.read_structures.v1",
        "esi-corporations.read_divisions.v1"
    ];

    private static readonly string[] DangerousScopeMarkers =
    [
        "send_", "write_", "respond_", "organize_", "manage_", "open_window"
    ];

    public static readonly IReadOnlyDictionary<int, HubInfo> Hubs = new Dictionary<int, HubInfo>
    {
        [10000002] = new(10000002, 60003760, "吉他 (Jita IV-4)", "吉他"),
        [10000043] = new(10000043, 60008494, "艾玛 (Amarr VIII)", "艾玛"),
        [10000032] = new(10000032, 60011866, "多迪谢 (Dodixie IX-20)", "多迪谢"),
        [10000030] = new(10000030, 60004588, "伦斯 (Rens VI-8)", "伦斯"),
        [10000042] = new(10000042, 60005686, "赫克 (Hek VIII-12)", "赫克"),
    };

    public List<string> IndustrySystems { get; set; } = [];
    public string DbPath => Path.Combine(DataDirectory, "dealer.db");

    public string ResolveClientId() =>
        string.IsNullOrWhiteSpace(ClientId) ? BuiltinClientId : ClientId.Trim();

    public string ResolveCallbackUrl() =>
        string.IsNullOrWhiteSpace(CallbackUrl)
            ? BuiltinCallbackUrl
            : CallbackUrl.Trim();

    public static IReadOnlyList<string> AuditScopes(IEnumerable<string> scopes) =>
        scopes.Where(s => s!="esi-planets.manage_planets.v1" && DangerousScopeMarkers.Any(m => s.Contains(m, StringComparison.OrdinalIgnoreCase))).ToList();

    public static AppConfig Load(string path)
    {
        if (!File.Exists(path)) return new AppConfig();
        try
        {
            return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AppConfig();
        }
        catch
        {
            return new AppConfig();
        }
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, Path.GetRandomFileName());
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
