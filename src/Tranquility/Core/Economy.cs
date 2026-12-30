namespace Dealer.TQ;
public record Reprocessed(int Type, long Units, long Remainder, decimal Rate, Dictionary<int, long> Products);
public static class Economy
{
    public static Reprocessed Refine(Catalog db, int id, long units, decimal fraction)
    {
        if (units < 0 || fraction is < 0 or > 1)
            throw new ArgumentOutOfRangeException();
        var t = db.Items[id];
        if (!db.Materials.TryGetValue(id, out var materials) || materials.Count == 0 || t.Portion <= 0)
            return new(id, units, units, 0, []);
        var runs = units / t.Portion;
        var products = materials.Select(k => (k.Key, n: (long)decimal.Floor(k.Value * (decimal)runs * fraction))).Where(k => k.n > 0).ToDictionary(k => k.Key, k => k.n);
        return new(id, units, units % t.Portion, fraction, products);
    }

    public static Dictionary<int, long> Merge(IEnumerable<KeyValuePair<int, long>> source) => source.GroupBy(x => x.Key).ToDictionary(x => x.Key, x => x.Sum(s => s.Value));
    public static decimal? Value(Dictionary<int, long> rows, Dictionary<int, Quote> quotes, int basis) => Manifest.Total(rows.Select(x => quotes.TryGetValue(x.Key, out var q) ? basis switch
    {
        0 => q.Buy * x.Value,
        1 => q.Sell * x.Value,
        2 => q.Mid * x.Value,
        3 => Quote.Match(q.Bids, x.Value).Complete,
        4 => Quote.Match(q.Asks, x.Value).Complete,
        _ => null
    } : null));
    public static decimal? Volume(Catalog db, Dictionary<int, long> rows) => Manifest.Total(rows.Select(x => db.Size(x.Key) * x.Value));
    public static decimal? Net(Catalog db, Dictionary<int, long> rows, Dictionary<int, Quote> quotes, int basis, decimal fee, decimal freight)
    {
        if (rows.Count == 0)
            return null;
        return Value(rows, quotes, basis) * (1 - fee) - (freight == 0 ? 0 : Volume(db, rows) * freight);
    }

    public static string[] Bases => ["最高买单", "最低卖单", "买卖中间价", "立即卖出 · 逐档", "立即买入 · 逐档"];
}

public record Skill(int SkillId, int ActiveSkillLevel);
public record SkillSheet(Skill[] Skills);
public static class Training
{
    public static async Task<Dictionary<int, int>> Levels(Context c, CancellationToken ct) => (await c.Api.Read<SkillSheet>($"characters/{c.Active.Id}/skills", ct, c.Active, "esi-skills.read_skills.v1")).Data.Skills.ToDictionary(x => x.SkillId, x => x.ActiveSkillLevel);
    public static Dictionary<int, int> Require(Catalog db, IEnumerable<int> types)
    {
        Dictionary<int, int> output = [];
        var stack = new Stack<int>(types);
        while (stack.TryPop(out var id))
            if (db.Required.TryGetValue(id, out var needs))
                foreach (var(skill, level)in needs)
                    if (output.GetValueOrDefault(skill) < level)
                    {
                        output[skill] = level;
                        stack.Push(skill);
                    }

        return output;
    }
}
