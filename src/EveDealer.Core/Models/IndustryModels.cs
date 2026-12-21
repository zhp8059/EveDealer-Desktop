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
    public bool MaterialsPriced => Materials.All(m=>m.UnitPrice>0);
    public bool CanEstimateProfit => MaterialsPriced && UnitProductPrice>0;
}

public sealed record ResearchStepRow(
    int FromLevel,
    int ToLevel,
    double BaseSeconds,
    double EffectiveSeconds,
    double JobCost);

public sealed record ResearchSimResult(
    int BlueprintTypeId,
    string BlueprintName,
    string Kind,
    int StartLevel,
    int TargetLevel,
    double TotalSeconds,
    double TotalCost,
    IReadOnlyList<ResearchStepRow> Steps);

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
    double BudgetFor95Confidence);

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
