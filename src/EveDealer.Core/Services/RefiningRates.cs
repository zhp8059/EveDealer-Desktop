namespace EveDealer.Core.Services;

// Percent throughout. Round the mineral output only after processing all full portions of one input type.
public readonly record struct RefiningRates(decimal Ore, decimal Scrap,decimal Gas=95m)
{
    public static decimal Facility(decimal structureBonus, int rigTier, decimal securityMultiplier)
    {
        var basis = rigTier switch { 0 => 50m, 1 => 51m, 2 => 53m, _ => throw new ArgumentOutOfRangeException(nameof(rigTier)) };
        return basis * (rigTier == 0 ? 1m : securityMultiplier) * (1m + structureBonus / 100m);
    }

    public static RefiningRates Calculate(decimal facility, int basic, int efficiency, int specific, int scrap,
        decimal implantMultiplier, decimal? npcStanding = null)
    {
        if (facility is < 0 or > 100 || basic is < 0 or > 5 || efficiency is < 0 or > 5 ||
            specific is < 0 or > 5 || scrap is < 0 or > 5 || npcStanding is < 0 or > 10 ||
            implantMultiplier is not (1m or 1.01m or 1.02m or 1.04m))
            throw new ArgumentException("请检查设施产率、技能等级、植入体和声望。");

        var net = npcStanding is decimal standing && facility <= 50m
            ? 1m - Math.Max(0m, 5m - standing * .75m) / 100m : 1m;
        var ore = facility * (1m + basic * .03m) * (1m + efficiency * .02m)
            * (1m + specific * .02m) * implantMultiplier;
        var modules = Math.Min(facility, 50m) * (1m + scrap * .02m);
        return new(Math.Min(100m, ore) * net, modules * net);
    }

    public static long Output(int units, long portions, decimal percent) =>
        checked((long)decimal.Floor((decimal)units * portions * percent / 100m));
}
