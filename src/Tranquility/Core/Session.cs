namespace Dealer.TQ;

public static class Session
{
    public static List<T> List<T>(this Context c, string name)
    {
        if (!c.State.TryGetValue(name, out var value))
            c.State[name] = value = new List<T>();
        if (value is JsonElement saved)
            c.State[name] = value = saved.Deserialize<List<T>>() ?? throw new ArgumentException("无法读取本地记录");
        return (List<T>)value;
    }

    public static string Snapshot(this Context c) => JsonSerializer.Serialize(new Stored(c.User?.Id, c.Stars, c.State));

    public static bool HasMonitor(string json,long? owner)
    {
        using var doc=JsonDocument.Parse(json);
        var root=doc.RootElement;
        if(root.GetProperty("Owner").Deserialize<long?>()!=owner)return false;
        var state=root.GetProperty("State");
        return state.TryGetProperty("contract-watch",out var watch) && watch.GetArrayLength()>0 ||
            state.TryGetProperty("market-alarm",out var alerts) && alerts.EnumerateArray().Any(x=>!x.TryGetProperty("暂停",out var muted) || muted.ValueKind==JsonValueKind.False);
    }

    public static void Restore(this Context c, string json)
    {
        var saved = JsonSerializer.Deserialize<Stored>(json);
        if (saved == null || saved.Owner != c.User?.Id || saved.Stars == null || saved.State == null)
            throw new ArgumentException("本地记录与角色不一致");
        foreach (var item in saved.Stars) c.Stars.Add(item.Key, item.Value);
        foreach (var item in saved.State) c.State.Add(item.Key, item.Value);
    }

    record Stored(long? Owner, Dictionary<string,HashSet<long>> Stars, Dictionary<string,object> State);
}
