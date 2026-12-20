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
        string full=Path.GetFullPath(path),directory=Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(directory);
        string temp=Path.Combine(directory,Path.GetRandomFileName());
        try
        {
            File.WriteAllText(temp,JsonSerializer.Serialize(rows,new JsonSerializerOptions{WriteIndented=true}),new System.Text.UTF8Encoding(false));
            File.Move(temp,full,overwrite:true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
        return rows;
    }
}
