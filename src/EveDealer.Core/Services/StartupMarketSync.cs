using System.Text.Json;
using EveDealer.Core.Configuration;

namespace EveDealer.Core.Services;

public sealed record StartupMarketSyncOutcome(int GlobalPrices, int Hubs, int FetchedPages, int StationOrders);

public static class StartupMarketSync
{
    public static bool ReadAutoSyncPreference(string dataDirectory)
    {
        var path=Path.Combine(dataDirectory,"settings-prefs.json");
        if(!File.Exists(path))return false;
        try
        {
            using var doc=JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind==JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("AutoSyncOnStartup",out var value) &&
                   value.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                   value.GetBoolean();
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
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
        int prices=await syncPrices(ct);
        ct.ThrowIfCancellationRequested();
        int pages=0,orders=0,index=0;
        foreach(int region in hubs)
        {
            ct.ThrowIfCancellationRequested();
            var hub=AppConfig.Hubs[region];
            index++;
            double start=5+90.0*(index-1)/hubs.Length, span=90.0/hubs.Length;
            progress?.Invoke($"启动自动同步：{hub.ShortName} 空间站订单…",start);
            var reporter=new Progress<(string Message,double Percent)>(p=>progress?.Invoke(p.Message,start+span*p.Percent/100.0));
            var result=await syncHub(region,reporter,ct);
            pages+=result.FetchedPages;orders+=result.StationOrderCount;
            progress?.Invoke($"启动自动同步：{hub.ShortName} 完成 {result.StationOrderCount:N0} 单 / {result.FetchedPages} 页",start+span);
        }
        progress?.Invoke($"启动行情同步完成：参考价 {prices:N0} 条，{hubs.Length} 个枢纽共 {orders:N0} 单。",100);
        return new(prices,hubs.Length,pages,orders);
    }
}
