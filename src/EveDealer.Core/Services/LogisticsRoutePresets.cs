using System.Text.Json;

namespace EveDealer.Core.Services;

public sealed record LogisticsRoutePreset(string Origin,string Destination,string Avoid,bool High,decimal Fee)
{
    public override string ToString()=>$"{Origin} → {Destination} · {(High?"高安优先":"最少跳数")} · {Fee} ISK/跳"+(string.IsNullOrEmpty(Avoid)?"":" · 避让 "+Avoid);

    public static List<LogisticsRoutePreset> Read(string path)
    {
        if(!File.Exists(path))return [];
        var rows=JsonSerializer.Deserialize<List<LogisticsRoutePreset>>(File.ReadAllBytes(path))??[];
        if(rows.Any(r=>r is null || string.IsNullOrWhiteSpace(r.Origin)||string.IsNullOrWhiteSpace(r.Destination)||r.Avoid is null||r.Fee<0))
            throw new InvalidDataException("常用路线文件含缺失起终点、空避让或负费用的记录；未修改该文件。");
        return rows;
    }

    public static List<LogisticsRoutePreset> Update(string path,LogisticsRoutePreset preset,bool remove)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if(string.IsNullOrWhiteSpace(preset.Origin)||string.IsNullOrWhiteSpace(preset.Destination)||preset.Avoid is null||preset.Fee<0)
            throw new ArgumentException("常用路线须含起终点、非空避让字段（可为空字符串）及非负费用。");
        var rows=Read(path);
        if(remove)rows.RemoveAll(r=>r==preset);
        else
        {
            int index=rows.FindIndex(r=>r==preset);
            if(index>=0)rows[index]=preset;else rows.Add(preset);
        }
        Write(path,rows);
        return rows;
    }

    public static void Write(string path,IReadOnlyList<LogisticsRoutePreset> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if(rows.Any(r=>r is null || string.IsNullOrWhiteSpace(r.Origin)||string.IsNullOrWhiteSpace(r.Destination)||r.Avoid is null||r.Fee<0))
            throw new ArgumentException("常用路线须含起终点、非空避让字段（可为空字符串）及非负费用。");
        string full=Path.GetFullPath(path),directory=Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(directory);
        string temp=Path.Combine(directory,Path.GetRandomFileName());
        try
        {
            File.WriteAllText(temp,JsonSerializer.Serialize(rows,new JsonSerializerOptions{WriteIndented=true}),new System.Text.UTF8Encoding(false));
            File.Move(temp,full,overwrite:true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
}

public sealed record LegacyRoutePresetImportReport(string? BackupPath,int Added,int AlreadyPresent,int Total);

public static class LegacyRoutePresetImporter
{
    public static LegacyRoutePresetImportReport Import(string legacyPath,string mainPath,string backupDirectory)
    {
        if(string.IsNullOrWhiteSpace(legacyPath)||string.IsNullOrWhiteSpace(mainPath))throw new ArgumentException("旧收藏与主收藏路径均不能为空。");
        string source=Path.GetFullPath(legacyPath),destination=Path.GetFullPath(mainPath);
        if(source.Equals(destination,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("旧收藏和主收藏不能是同一文件；未执行导入。");
        if(!File.Exists(source))throw new FileNotFoundException("找不到旧工作台常用路线文件。",source);
        var incoming=LogisticsRoutePreset.Read(source);
        var current=LogisticsRoutePreset.Read(destination);
        var additions=incoming.Distinct().Where(route=>!current.Contains(route)).ToList();
        int present=incoming.Distinct().Count()-additions.Count;
        if(additions.Count==0)return new(null,0,present,current.Count);
        if(string.IsNullOrWhiteSpace(backupDirectory))throw new ArgumentException("主收藏需要新增时，必须指定备份目录；未执行导入。","backupDirectory");
        string? backup=null;
        if(File.Exists(destination))
        {
            string folder=Path.GetFullPath(backupDirectory);Directory.CreateDirectory(folder);
            backup=Path.Combine(folder,$"logistics-routes-before-import-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}.json");
            File.Copy(destination,backup);
        }
        var merged=current.Concat(additions).ToList();
        try{LogisticsRoutePreset.Write(destination,merged);}
        catch(Exception ex) when(ex is not OutOfMemoryException)
        {
            throw new IOException($"写入主路线收藏失败，旧收藏备份：{backup??"无（此前不存在主收藏）"}",ex);
        }
        return new(backup,additions.Count,present,merged.Count);
    }
}
