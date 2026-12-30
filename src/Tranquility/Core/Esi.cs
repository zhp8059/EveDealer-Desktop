using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Collections.Concurrent;

namespace Dealer.TQ;
// The host owns SSO and refresh. This context is tied to one character.
public sealed record Pilot(long Id, long Corp, Func<string, CancellationToken, Task<string>> Token);
public sealed class Esi : IDisposable
{
    readonly HttpClient http;
    readonly SemaphoreSlim gate = new(3);
    public const int StructureParallelism=6;
    readonly SemaphoreSlim structures=new(StructureParallelism);
    readonly ConcurrentDictionary<string, (byte[] Data, int Pages, DateTimeOffset Until)> cache = new();
    static readonly JsonSerializerOptions json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
    long pause;
    public Esi() : this(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All, UseCookies = false })
    {
    }

    internal Esi(HttpMessageHandler handler)
    {
        http = new(handler)
        {
            BaseAddress = new("https://esi.evetech.net/"),
            Timeout = TimeSpan.FromSeconds(36),
            MaxResponseContentBufferSize = 32 * 1024 * 1024
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("EveDealer-TQ-Modules/2.0 (+https://github.com/zhp8059/EveDealer-Desktop-Releases)");
        http.DefaultRequestHeaders.Add("X-Compatibility-Date", "2025-12-16");
    }

    public void Dispose() => http.Dispose();
    public record Page<T>(T Data, int Pages, DateTimeOffset Until);
    public async Task<Page<T>> Read<T>(string route, CancellationToken ct, Pilot? who = null, string? scope = null)
    {
        if (ct.IsCancellationRequested)
            ct.ThrowIfCancellationRequested();
        bool bridgeQuery=scope=="esi-search.search_structures.v1" && who?.Id>0 &&
            System.Text.RegularExpressions.Regex.IsMatch(route, $@"\Acharacters/{who.Id}/search\?categories=structure&search=(?:%20%C2%BB%20|%C2%BB%20[a-z0-9])&strict=false\z");
        if (!bridgeQuery && !System.Text.RegularExpressions.Regex.IsMatch(route, @"^[a-z][a-z0-9_/?=&-]*$") || route.Contains("//") || route.Contains("datasource=") || route.Contains('\n'))
            throw new ArgumentException("无效的 ESI 路径");
        if (scope != null && (who == null || who.Id <= 0))
            throw new InvalidOperationException("请由宿主选择已授权的宁静角色。");
        bool pub = scope == null;
        Page<T> Parse((byte[] Data, int Pages, DateTimeOffset Until) c)
        {
            var body = JsonSerializer.Deserialize<T>(c.Data, json);
            return body == null ? throw new InvalidDataException("ESI 没有返回有效内容") : new(body, c.Pages, c.Until);
        }

        var lane=scope is "esi-search.search_structures.v1" or "esi-universe.read_structures.v1"?structures:gate;
        await lane.WaitAsync(ct);
        try
        {
            if (pub && cache.TryGetValue(route, out var hit) && hit.Until > DateTimeOffset.UtcNow)
                return Parse(hit);
            for (int attempt = 0;; attempt++)
            {
                if (Interlocked.Read(ref pause) > Environment.TickCount64)
                    throw new InvalidOperationException("ESI 要求暂停，请稍后重试。");
                using var request = new HttpRequestMessage(HttpMethod.Get, route);
                if (scope != null)
                {
                    string token = await who!.Token(scope, ct);
                    if (string.IsNullOrWhiteSpace(token))
                        throw new InvalidOperationException("缺少授权 " + scope);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                using var response = await http.SendAsync(request, ct);
                int Header(string key, int fallback) => response.Headers.TryGetValues(key, out var vs) && int.TryParse(vs.FirstOrDefault(), out int n) ? n : fallback;
                var status = (int)response.StatusCode;
                if (status is 420 or 429 || Header("X-Esi-Error-Limit-Remain", 100) < 8)
                    Interlocked.Exchange(ref pause, Environment.TickCount64 + Math.Clamp(Header("Retry-After", Header("X-Esi-Error-Limit-Reset", 60)), 1, 3600) * 1000L);
                if (status is 502 or 503 or 504 && attempt < 2)
                {
                    await Task.Delay(1500 * (attempt + 1), ct);
                    continue;
                }

                if (status != 200)
                    throw new HttpRequestException($"ESI {status} · " + (status switch
                    {
                        204 when route.StartsWith("contracts/public/") => "合同已到期或刚被接受，明细不可用",
                        401 or 403 => "请检查角色授权或军团职位",
                        404 => "未找到记录或页面",
                        420 or 429 => "请求受限，请稍后重试",
                        _ => "读取失败，未更新结果"
                    }), null, response.StatusCode);
                int pages = Header("X-Pages", 1);
                if (pages < 1 || pages > 5000)
                    throw new InvalidDataException("ESI 分页异常");
                var until = response.Content.Headers.Expires ?? DateTimeOffset.UtcNow.Add(response.Headers.CacheControl?.MaxAge ?? TimeSpan.FromSeconds(30));
                if(pub && until<=DateTimeOffset.UtcNow)throw new InvalidDataException("ESI 数据已过期，请稍后刷新");
                var data = await response.Content.ReadAsByteArrayAsync(ct);
                var result = Parse((data, pages, until));
                if (pub && until > DateTimeOffset.UtcNow && data.Length < 3000000)
                {
                    if (cache.Count >= 200)
                        foreach (var key in cache.OrderBy(k => k.Value.Until).Take(40).Select(x => x.Key))
                            cache.TryRemove(key, out _);
                    cache[route] = (data, pages, until);
                }

                return result;
            }
        }
        finally
        {
            lane.Release();
        }
    }

    public async Task<T[]> All<T>(string route, CancellationToken ct, Pilot? who = null, string? scope = null) =>
        (await AllPages<T>(route,ct,who,scope)).Data;
    public async Task<Page<T[]>> AllPages<T>(string route,CancellationToken ct,Pilot? who=null,string? scope=null)
    {
        string sep = route.Contains('?') ? "&" : "?";
        var list = new List<T>();
        int pages = 1;
        DateTimeOffset expiry = DateTimeOffset.MaxValue;
        for (int i = 1; i <= pages; i++)
        {
            var r = await Read<T[]>(route + sep + "page=" + i, ct, who, scope);
            if (i != 1 && pages != r.Pages)
                throw new InvalidDataException("分页数变化，请重新读取。");
            if (r.Until < expiry)
                expiry = r.Until;
            pages = r.Pages;
            list.AddRange(r.Data);
        }

        if (expiry <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("ESI 已跨过缓存周期，请重新读取。");
        return new(list.ToArray(),pages,expiry);
    }
}

public sealed class Context(Catalog db, Esi esi, Pilot? pilot = null)
{
    internal bool Scanning {get;set;}
    internal Dictionary<string,object> State { get; } = [];
    public Pilot[] Members { get; init; } = [];
    public Func<IReadOnlyDictionary<int,int>,IEnumerable<int>,decimal>? ManufacturingTime {get;init;}
    public Func<Context,bool>? Save {get;init;}
    public Func<long,int,decimal>? ResearchSeconds { get; init; }
    public Func<int,(string English,int Icon)>? GroupMeta {get;init;}
    public Func<int,ImageSource?>? ItemIcon {get;init;}
    public Action<long>? ShowStar { get; init; }
    public bool AutoLoad { get; init; } = true;
    public int HomeIndex { get; set; }
    public Catalog Db { get; } = db;
    public Esi Api { get; } = esi;
    public Pilot? User { get; } = pilot;
    public Pilot Active => User ?? throw new InvalidOperationException("请先登录并选择角色。公开功能无需登录。");
    public Dictionary<string, HashSet<long>> Stars { get; } = [];

    public HashSet<long> Watch(string key)
    {
        if (!Stars.TryGetValue(key, out var set))
            Stars[key] = set = [];
        return set;
    }

    public async Task<Quote> Book(int id, Hub market, CancellationToken ct)
    {
        if(id==44992)market=new("全球 PLEX",19000001,0);
        var orders = await Api.All<Order>($"markets/{market.Region}/orders?order_type=all&type_id={id}", ct);
        if (orders.Select(o => o.OrderId).Distinct().Count() != orders.Length || orders.Any(o => o.TypeId != id || o.Price <= 0 || o.VolumeRemain < 0))
            throw new InvalidDataException("盘口含重复或异常订单，请重新查询");
        return Quote.From(orders, market.Station);
    }

    public async Task<Dictionary<int, Quote>> Books(IEnumerable<int> ids, Hub hub, CancellationToken ct)
    {
        var result = new ConcurrentDictionary<int, Quote>();
        await Parallel.ForEachAsync(ids.Distinct(), new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct }, async (id, c) =>
        {
            try
            {
                result[id] = await Book(id, hub, c);
            }
            catch (HttpRequestException ex)when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                result[id] = new([], []);
            }
        });
        return result.ToDictionary();
    }

    public async Task<Dictionary<int, Price>> Prices(CancellationToken ct) => (await Api.Read<Price[]>("markets/prices", ct)).Data.Select(x=>x with {AveragePrice=x.AveragePrice>0?x.AveragePrice:null,AdjustedPrice=x.AdjustedPrice>0?x.AdjustedPrice:null}).ToDictionary(x => x.TypeId);
    public async Task<Day[]> History(int id,int region,CancellationToken ct)
    {
        var days=(await Api.Read<Day[]>($"markets/{(id==44992?19000001:region)}/history?type_id={id}",ct)).Data;
        if(days.DistinctBy(x=>x.Date).Count()!=days.Length || days.Any(x=>x.Date==default || x.Volume<0 || x.Volume>0 && x.Average<=0))
            throw new InvalidDataException("历史成交记录重复或无效。");
        return days.OrderBy(d=>d.Date).ToArray();
    }
}

public record Price(int TypeId, decimal? AveragePrice, decimal? AdjustedPrice);
public record Day(DateOnly Date, decimal Average, decimal Highest, decimal Lowest, long Volume, long OrderCount);
public record Order(long OrderId, int TypeId, long LocationId, bool IsBuyOrder, decimal Price, long VolumeRemain, long MinVolume, int SystemId = 0, string Range = "", DateTimeOffset Issued = default, int Duration = 0);
public record Fill(long Wanted, long Filled, decimal Total, decimal? Limit)
{
    public decimal? Complete => Filled == Wanted ? Total : null;
    public decimal? Budget => Filled == Wanted ? Limit * Wanted : null;
}

public record Quote(Order[] Bids, Order[] Asks)
{
    public static Quote From(IEnumerable<Order> orders, long station)
    {
        var current = orders.Where(x => (station == 0 || x.LocationId == station) && x.Price > 0 && x.VolumeRemain > 0 && (x.Duration == 0 || x.Issued.AddDays(x.Duration) > DateTimeOffset.UtcNow)).ToList();
        return new(current.Where(x => x.IsBuyOrder).OrderByDescending(x => x.Price).ThenBy(x => x.Issued).ToArray(), current.Where(x => !x.IsBuyOrder).OrderBy(x => x.Price).ThenBy(x => x.Issued).ToArray());
    }

    public decimal? Buy => Bids.FirstOrDefault()?.Price;
    public decimal? Sell => Asks.FirstOrDefault()?.Price;
    public decimal? Mid => (Buy + Sell) / 2;

    public static Fill Match(IEnumerable<Order> orders, long n)
    {
        if (n <= 0)
            throw new ArgumentOutOfRangeException(nameof(n));
        long left = n;
        decimal amount = 0;
        decimal? limit = null;
        foreach (var x in orders)
        {
            long take = Math.Min(left, x.VolumeRemain);
            if (take < Math.Min(x.MinVolume, x.VolumeRemain) || take <= 0 || x.Price <= 0)
                continue;
            amount += take * x.Price;
            left -= take;
            limit = x.Price;
            if (left == 0)
                break;
        }

        return new(n, n - left, amount, limit);
    }
}
