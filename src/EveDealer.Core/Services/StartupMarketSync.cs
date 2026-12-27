using System.Text.Json;
using EveDealer.Core.Configuration;

namespace EveDealer.Core.Services;

public sealed record StartupMarketSyncOutcome(int GlobalPrices, int Hubs, int FetchedPages, int StationOrders);

public static class StartupMarketSync
{
    public static bool ReadAutoSyncPreference(string dataDirectory)
    {
        var path=Path.Combine(dataDirectory,"settings-prefs.json");
        if(!File.Exists(path))return true;
        try
        {
            using var doc=JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind==JsonValueKind.Object &&
                   (!doc.RootElement.TryGetProperty("AutoSyncOnStartup",out var value) || value.ValueKind==JsonValueKind.True);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    internal static bool Fresh(long? stamp) => FreshAt(stamp,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    public static bool FreshAt(long? stamp,long now) => stamp>0 && stamp<=now && stamp>now-300;

    sealed class StageProgress(Action<string,double> report) : IProgress<(string Message,double Percent)>
    {
        public void Report((string Message,double Percent) value) => report(value.Message, value.Percent);
    }

    public static async Task RunStartupAsync(MarketSyncService market, SdeImportService sde,
        EveDealer.Core.Storage.DealerDb db, string directory, IProgress<(string Message,double Percent)> progress,
        CancellationToken ct, Func<Task,IProgress<(string Message,double Percent)>,CancellationToken,Task<string>>? syncPilots = null,
        Action<string>? recordStage = null)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string[] names = ["伊甸币", "全服参考价", "吉他", "角色与净值", "SDE"];
        double[] weights = syncPilots == null ? [5,10,65,0,20] : [5,10,55,15,15];
        var done = new double[names.Length];
        var failed = new bool[names.Length];
        var maintenance = new bool[names.Length];
        string pilots = "";
        long lastReport = -100;
        async Task Run(int index, Func<StageProgress,Task> action)
        {
            ct.ThrowIfCancellationRequested();
            var stage = new StageProgress((message, percent) =>
            {
                lock (done)
                {
                    done[index] = Math.Max(done[index], Math.Clamp(percent,0,100) * weights[index] / 100);
                    if (percent is >0 and <100 && watch.ElapsedMilliseconds-lastReport < 100) return;
                    lastReport = watch.ElapsedMilliseconds;
                    progress.Report((message, Math.Min(99,done.Sum())));
                }
            });
            // A fatal runtime exit may skip managed exception handlers. Log only fixed stage names.
            recordStage?.Invoke($"startup {names[index]} begin");
            stage.Report(($"启动同步 · {names[index]}", 0));
            try { await action(stage); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failed[index] = true;
                maintenance[index] = ex is Networking.EsiHttpException { StatusCode: System.Net.HttpStatusCode.ServiceUnavailable } && ex.Message.Contains("维护");
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
            finally
            {
                var state=ct.IsCancellationRequested ? "cancelled" : failed[index] ? "failed" : "end";
                recordStage?.Invoke($"startup {names[index]} {state}");
            }
            ct.ThrowIfCancellationRequested();
            lock (done) done[index] = weights[index];
        }

        // Only the database commits need a writer lease. Hub pages can overlap price lookup.
        var plex = Run(0, _ => market.SyncPlexAsync(ct));
        var prices = Run(1, async _ => {
            if (!Fresh(db.GetGlobalPricesUpdatedAt())) await market.SyncGlobalPricesAsync(ct);
        });
        var quotes = Task.WhenAll(plex,prices);
        var hub = Run(2, async stage => {
            if (!Fresh(db.GetHubStamps().GetValueOrDefault(10000002)))
                await market.SyncHubOrdersAsync(10000002, 5, null, stage, ct);
        });
        var writers = Task.WhenAll(quotes, hub);
        if (syncPilots != null)
            writers = Task.WhenAll(writers, Run(3, async stage => pilots = await syncPilots(quotes,stage,ct)));
        var data = Run(4, stage => sde.CheckOnStartupAsync(Path.Combine(directory,"sde"), stage, writers, ct));
        await Task.WhenAll(writers, data);
        ct.ThrowIfCancellationRequested();
        string summary = failed.Any(f => f)
            ? "启动同步未完成 · " + string.Join(" / ", names.Where((_,i) => failed[i]))
            : "启动同步完成";
        if (maintenance.Contains(true)) summary += " · ESI 维护中，结束后请重试";
        progress.Report(($"{summary} · {watch.Elapsed.TotalSeconds:F1} 秒" + (pilots.Length > 0 ? " · " + pilots : ""), 100));
    }

    public static Task<StartupMarketSyncOutcome> RunAsync(MarketSyncService service,int originRegion,int destinationRegion,Action<string,double>? progress,CancellationToken ct)
    {
        return RunAsync(
            token=>service.SyncGlobalPricesAsync(token),
            (region,reporter,token)=>service.SyncHubOrdersAsync(region,6,null,reporter,token),
            originRegion,destinationRegion,progress,ct);
    }

    public static async Task<StartupMarketSyncOutcome> RunAsync(
        Func<CancellationToken,Task<int>> syncPrices,
        Func<int,IProgress<(string Message,double Percent)>?,CancellationToken,Task<HubSyncResult>> syncHub,
        int originRegion,int destinationRegion,Action<string,double>? progress,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(syncPrices);ArgumentNullException.ThrowIfNull(syncHub);
        if(!AppConfig.Hubs.ContainsKey(originRegion) || !AppConfig.Hubs.ContainsKey(destinationRegion))
            throw new ArgumentException("自动同步的起终点必须是已知贸易中心。");
        var hubs=new[] { originRegion,destinationRegion }.Distinct().ToArray();
        progress?.Invoke("启动自动同步：全服参考价…",5);
        ct.ThrowIfCancellationRequested();
        var fractions=new double[hubs.Length];
        async Task<HubSyncResult> Hub(int index)
        {
            ct.ThrowIfCancellationRequested();
            int region=hubs[index];
            var hub=AppConfig.Hubs[region];
            var reporter=new StageProgress((message,percent)=>
            {
                lock(fractions)
                {
                    fractions[index]=Math.Clamp(percent,0,100);
                    progress?.Invoke(message,5+fractions.Average()*.9);
                }
            });
            reporter.Report(($"启动自动同步：{hub.ShortName} 空间站订单…",0));
            var result=await syncHub(region,reporter,ct);
            reporter.Report(($"启动自动同步：{hub.ShortName} 完成 {result.StationOrderCount:N0} 单 / {result.FetchedPages} 页",100));
            return result;
        }
        var global=syncPrices(ct);
        var results=Task.WhenAll(Enumerable.Range(0,hubs.Length).Select(Hub));
        await Task.WhenAll(global,results);
        ct.ThrowIfCancellationRequested();
        int prices=await global;
        int pages=(await results).Sum(r=>r.FetchedPages),orders=(await results).Sum(r=>r.StationOrderCount);
        progress?.Invoke($"启动行情同步完成：参考价 {prices:N0} 条，{hubs.Length} 个枢纽共 {orders:N0} 单。",100);
        return new(prices,hubs.Length,pages,orders);
    }
}
