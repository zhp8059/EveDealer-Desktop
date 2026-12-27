using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

public sealed record LegacyMarketImportedHub(int RegionId,string Name,long StampUnix,int Pages,int Orders);
public sealed record LegacyMarketImportReport(string? BackupPath,IReadOnlyList<LegacyMarketImportedHub> Imported,IReadOnlyList<string> Skipped,int TotalOrders);

public static class LegacyMarketImporter
{
    public static LegacyMarketImportReport Import(string sourcePath,DealerDb main,string backupDirectory,DateTimeOffset? at=null,IReadOnlySet<int>? selectedRegions=null,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(main);
        if(string.IsNullOrWhiteSpace(backupDirectory))throw new ArgumentException("必须为导入前备份指定目录。",nameof(backupDirectory));
        if(selectedRegions is not null && selectedRegions.Any(r=>!AppConfig.Hubs.ContainsKey(r)))
            throw new ArgumentException("导入选择中包含未知贸易中心；未执行任何写入。",nameof(selectedRegions));
        ct.ThrowIfCancellationRequested();
        using var lease=MarketWriterLease.Acquire();
        var inventory=LegacyMarketInventoryReader.Read(sourcePath,at);
        var existing=main.GetHubSyncInfos();
        var skipped=new List<string>();
        var pending=new List<(LegacyMarketHubInventory Inventory,LegacyMarketSnapshotImport Snapshot)>();
        foreach(var hub in inventory.Hubs)
        {
            ct.ThrowIfCancellationRequested();
            if(!AppConfig.Hubs.ContainsKey(hub.RegionId))
            {
                skipped.Add($"{hub.Name} #{hub.RegionId}：不是主程序已知贸易中心，未导入。");
                continue;
            }
            if(selectedRegions is not null && !selectedRegions.Contains(hub.RegionId))
            {
                skipped.Add($"{hub.Name}：本次未选择，未导入。");
                continue;
            }
            if(hub.State is not (LegacyMarketSnapshotState.Fresh or LegacyMarketSnapshotState.Expired))
            {
                skipped.Add($"{hub.Name}：{hub.StateLabel}，未导入。");
                continue;
            }
            if(existing.TryGetValue(hub.RegionId,out var current) && current.StampUnix>hub.StampUnix)
            {
                skipped.Add($"{hub.Name}：主库快照更新（{current.StampUnix} > {hub.StampUnix}），拒绝用旧快照覆盖。");
                continue;
            }
            if(current != null && current.StampUnix == hub.StampUnix && current.Pages == hub.Pages &&
               current.StoredOrderCount == hub.ActualOrders && current.OrderCount == hub.ActualOrders)
            {
                skipped.Add($"{hub.Name}：主库已有同时间、同页数和订单数的快照，未覆盖。");
                continue;
            }
            try
            {
                var orders=LegacyMarketInventoryReader.ReadOrders(sourcePath,hub.RegionId,hub.StampUnix,hub.ActualOrders);
                pending.Add((hub,new(hub.RegionId,hub.StampUnix,hub.Pages,orders)));
            }
            catch(InvalidDataException ex)
            {
                skipped.Add($"{hub.Name}：{ex.Message}");
            }
        }
        skipped.Add("成交历史与全服参考价本次不导入：旧历史缺少主库必填列，不伪造数据；仅导入完整的两边订单快照并保留原始时间戳。");
        if(pending.Count==0)return new(null,[],skipped,0);
        ct.ThrowIfCancellationRequested();
        string backup=main.BackupToDirectory(backupDirectory,"before-legacy-market-import");
        try
        {
            main.ImportLegacyPublicMarketSnapshots(pending.Select(p=>p.Snapshot).ToList(),ct);
        }
        catch(Exception ex) when(ex is not (OutOfMemoryException or OperationCanceledException))
        {
            throw new InvalidOperationException($"旧公开行情导入失败，主库事务未提交；导入前备份保存在 {backup}",ex);
        }
        var imported=pending.Select(p=>new LegacyMarketImportedHub(p.Inventory.RegionId,p.Inventory.Name,p.Inventory.StampUnix,p.Inventory.Pages,p.Snapshot.Orders.Count)).ToList();
        return new(backup,imported,skipped,pending.Sum(p=>p.Snapshot.Orders.Count));
    }
}
