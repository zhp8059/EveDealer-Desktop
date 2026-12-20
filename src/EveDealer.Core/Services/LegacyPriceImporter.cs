using System.Text.Json;
using System.Text.Json.Serialization;
using EveDealer.Core.Models;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

public sealed record LegacyPriceImportReport(bool Imported,string? BackupPath,int ImportedCount,long SourceFetchedUnix,string Status);

public static class LegacyPriceImporter
{
    sealed class LegacyPriceFile
    {
        [JsonPropertyName("Fetched")]public DateTimeOffset Fetched{get;set;}
        [JsonPropertyName("RefreshAfter")]public DateTimeOffset RefreshAfter{get;set;}
        [JsonPropertyName("Values")]public Dictionary<int,decimal>? Values{get;set;}
    }

    public static LegacyPriceImportReport Import(string sourcePath,DealerDb main,string backupDirectory,DateTimeOffset? at=null)
    {
        ArgumentNullException.ThrowIfNull(main);
        if(string.IsNullOrWhiteSpace(sourcePath)||string.IsNullOrWhiteSpace(backupDirectory))throw new ArgumentException("旧参考价文件和备份目录不能为空。");
        string source=Path.GetFullPath(sourcePath);
        if(!File.Exists(source))throw new FileNotFoundException("找不到旧工作台参考价 prices.json。",source);
        LegacyPriceFile? file;
        try{file=JsonSerializer.Deserialize<LegacyPriceFile>(File.ReadAllBytes(source),new JsonSerializerOptions{PropertyNameCaseInsensitive=true});}
        catch(JsonException ex){throw new InvalidDataException("旧工作台参考价文件不是有效的JSON，未修改任何数据。",ex);}
        if(file?.Values is null || file.Values.Count<1000)throw new InvalidDataException("旧工作台参考价记录不足1000条或结构无效，拒绝导入。");
        var now=at??DateTimeOffset.UtcNow;
        long fetched=file.Fetched.ToUnixTimeSeconds(),refresh=file.RefreshAfter.ToUnixTimeSeconds();
        if(fetched<=0 || file.Fetched>now || refresh<fetched)throw new InvalidDataException("旧工作台参考价采集/刷新时间无效，拒绝导入。");
        var rows=new List<GlobalPriceRow>(file.Values.Count);
        foreach(var (typeId,price) in file.Values.OrderBy(pair=>pair.Key))
        {
            double avg=(double)price;
            if(typeId<=0 || price<=0 || !double.IsFinite(avg) || avg<=0)throw new InvalidDataException($"旧参考价包含无效记录 #{typeId}，拒绝导入。");
            rows.Add(new(typeId,null,avg));
        }
        using var lease=MarketWriterLease.Acquire();
        long? current=main.GetGlobalPricesUpdatedAt();
        if(current.HasValue && current.Value>fetched)
            return new(false,null,0,fetched,$"主库参考价快照时间 {current.Value} 比旧源 {fetched} 更新，未覆盖。");
        if(current.HasValue && current.Value==fetched && main.HasAdjustedGlobalPrices())
            return new(false,null,0,fetched,"主库同时间快照含官方调整价，不能用仅平均价的旧文件替换；未覆盖。");
        string backup=main.BackupToDirectory(backupDirectory,"before-legacy-price-import");
        try{main.ImportLegacyAveragePrices(rows,fetched);}
        catch(Exception ex) when(ex is not OutOfMemoryException){throw new InvalidOperationException($"旧参考价导入失败，主库事务未提交；导入前备份保存在 {backup}",ex);}
        if(main.GetGlobalPricesUpdatedAt()!=fetched)throw new InvalidOperationException($"导入后参考价时间校验失败；请停止使用行情并由备份恢复：{backup}");
        return new(true,backup,rows.Count,fetched,$"已导入 {rows.Count:N0} 条旧全服平均价，保留源采集时间；旧文件不含官方调整价，主库调整价留空，不伪造。");
    }
}
