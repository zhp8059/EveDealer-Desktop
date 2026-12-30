namespace Dealer.TQ;
public record FactoryProfile(string 名称, int 星系ID, string 星系, string 工序, decimal 材料减免百分比, decimal 时间减免百分比, decimal 附加费百分比, int 产线)
{
    public int HullType {get;init;}
    public static (decimal Material,decimal Time,decimal Cost)? Hull(Catalog db,int id)
    {
        var a=db.Attributes.GetValueOrDefault(id);
        if(a==null || id is not (35825 or 35826 or 35827) ||
            !a.TryGetValue(2600,out var m)||!a.TryGetValue(2602,out var t)||!a.TryGetValue(2601,out var cost)||
            m is <=0 or >1 || t is <=0 or >1 || cost is <=0 or >1)return null;
        return ((1-m)*100,(1-t)*100,cost);
    }
    public decimal? InstallationRate(Catalog db,decimal? index) =>
        index*(HullType==0?1m:Hull(db,HullType)?.Cost)+附加费百分比/100;
    public static readonly FactoryProfile Default = new("未指定", 0, "", "manufacturing", 0, 0, 0, 1);
    public override string ToString() => 名称;
    public static IEnumerable<FactoryProfile> Manufacturing(Context c) => c.List<FactoryProfile>("factories").Where(x => x.工序 == "manufacturing").Prepend(Default);
    public long Need(long quantity, long runs, int me)
    {
        if (quantity < 1 || runs < 1 || me is < 0 or > 10 || 材料减免百分比 is < 0 or >= 100)
            throw new ArgumentException("无效的流程或材料加成");
        return Math.Max(runs, (long)Math.Ceiling(decimal.Round(quantity * (decimal)runs * (1 - me / 100m) * (1 - 材料减免百分比 / 100), 2, MidpointRounding.AwayFromZero)));
    }
}

public record IndustryIndex(int SolarSystemId, IndustryIndex.Entry[] CostIndices)
{
    public record Entry(string Activity, decimal CostIndex);
    public static async Task<IndustryIndex[]> Read(Context c, CancellationToken t) => (await c.Api.Read<IndustryIndex[]>("industry/systems", t)).Data;
    public decimal? Rate(string action) => CostIndices.SingleOrDefault(x => x.Activity == action)?.CostIndex is decimal rate && rate is >=0 and <=1 ? rate : null;
}
