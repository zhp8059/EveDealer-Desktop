namespace EveDealer.Core.Models;

public sealed record SdeBlueprintActivityRow(int BlueprintTypeId, string Activity, int TimeSeconds, int MaxProductionLimit);
public sealed record SdeActivityMaterialRow(int BlueprintTypeId, string Activity, int MaterialTypeId, int Quantity);
public sealed record SdeActivityProductRow(int BlueprintTypeId, string Activity, int ProductTypeId, int Quantity, double? Probability);
public sealed record SdeActivitySkillRow(int BlueprintTypeId, string Activity, int SkillTypeId, int Level);
public sealed record SdeTypeMaterialRow(int TypeId, int MaterialTypeId, int Quantity);

public sealed record MyBlueprintRecord(
    int BlueprintTypeId,
    string Name,
    int Me,
    int Te,
    bool IsCopy,
    int Runs,
    string Note,
    long UpdatedAtUnix);

public sealed record ProductionPlanItem(
    long Id,
    int BlueprintTypeId,
    string BlueprintName,
    int Runs,
    int Me,
    int Te,
    double MaterialBonusPercent,
    double TimeBonusPercent,
    string Activity,
    string Note)
{
    public int Stage { get; init; }
}

public sealed record SystemCostIndexRow(int SolarSystemId, string Activity, double CostIndex);

public sealed record IndustryIndex(int SystemId,string Activity,double Rate,long? Observed,string Source,bool Reliable)
{
    public string Label => $"#{SystemId} {Activity switch
    {
        "manufacturing"=>"制造", "reaction"=>"反应", "invention"=>"发明",
        "researching_material_efficiency"=>"ME", "researching_time_efficiency"=>"TE", _=>Activity
    }} {Rate:P2} · {Source}" + (Observed is long t ? $" {DateTimeOffset.FromUnixTimeSeconds(t):MM-dd HH:mm} UTC" : "");
}

public sealed record BlueprintMaterialLine(
    int TypeId,
    string Name,
    long BaseQtyPerRun,
    long RequiredQty,
    double UnitPrice,
    double TotalCost,
    double UnitVolume,
    double TotalVolume,
    bool HasBlueprint);

public sealed record BlueprintCalcResult(
    int BlueprintTypeId,
    string BlueprintName,
    string Activity,
    int ProductTypeId,
    string ProductName,
    long ProductQuantity,
    int Runs,
    int Me,
    int Te,
    double TimeSeconds,
    double Eiv,
    double MaterialCost,
    double InstallFee,
    double TotalCost,
    double UnitProductPrice,
    double GrossRevenue,
    double NetRevenue,
    double Profit,
    double RoiPercent,
    double IskPerHour,
    IReadOnlyList<BlueprintMaterialLine> Materials,
    IReadOnlyList<(int SkillId, string SkillName, int RequiredLevel)> Skills)
{
    public bool HasAdjustedPrices {get;init;}
    public bool MaterialsPriced => Materials.Count>0 && Materials.All(m=>m.UnitPrice>0);
    public IndustryIndex? Index {get;init;}
    public bool RequiresAdjustedPrices {get;init;}=true;
    public bool InstallationKnown => (!RequiresAdjustedPrices || HasAdjustedPrices) && Index is not {Reliable:false} && double.IsFinite(InstallFee);
    public bool CanEstimateProfit => InstallationKnown && double.IsFinite(Profit+RoiPercent+IskPerHour) && MaterialsPriced && UnitProductPrice>0;
}

public sealed record ResearchStepRow(
    int FromLevel,
    int ToLevel,
    double BaseSeconds,
    double EffectiveSeconds,
    double JobCost)
{
    public double Ptv { get; init; }
}

public sealed record ResearchSimResult(
    int BlueprintTypeId,
    string BlueprintName,
    string Kind,
    int StartLevel,
    int TargetLevel,
    double TotalSeconds,
    double TotalCost,
    IReadOnlyList<ResearchStepRow> Steps)
{
    public int FirstLevelSeconds {get;init;}
}

public sealed record DecryptorSpec(
    int TypeId,
    string Name,
    double ProbMultiplier,
    int MeMod,
    int TeMod,
    int RunsMod);

public sealed record InventionOptionRow(
    string DecryptorName,
    int DecryptorTypeId,
    double SuccessProbability,
    int OutputRuns,
    int OutputMe,
    int OutputTe,
    double AttemptCost,
    double ExpectedCostPerBpc,
    double ExpectedAttemptsForTarget,
    int AttemptsFor95Confidence,
    double BudgetFor95Confidence)
{
    public bool HasPrice {get;init;}
    public double ExpectedWholeCost=>ExpectedAttemptsForTarget*AttemptCost;
    public double ExpectedPerRun=>ExpectedCostPerBpc/OutputRuns;
}

public sealed record ProfitRankRow(
    int BlueprintTypeId,
    int ProductTypeId,
    string ProductName,
    string GroupName,
    long OutputQty,
    double MaterialCost,
    double TotalCost,
    double ProductPrice,
    double NetRevenue,
    double Profit,
    double RoiPercent,
    double IskPerHour);
