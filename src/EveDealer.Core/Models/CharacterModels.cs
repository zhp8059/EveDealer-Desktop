namespace EveDealer.Core.Models;

public sealed record CharacterProfileRecord(
    long CharacterId,
    string Name,
    long CorporationId,
    string CorporationName,
    long AllianceId,
    double WalletBalance,
    string RolesJson,
    long SolarSystemId,
    long StationId,
    long UpdatedAtUnix);

public sealed record CharacterSkillRow(
    long CharacterId,
    int SkillId,
    int ActiveLevel,
    int TrainedLevel,
    long SkillPoints);

public sealed record AssetRow(
    long OwnerId,
    string OwnerType,
    long ItemId,
    int TypeId,
    long LocationId,
    string LocationType,
    string LocationFlag,
    long Quantity,
    bool IsSingleton,
    bool IsBlueprintCopy)
{
    public bool HasBlueprintDetails { get; init; }
    public string BlueprintLabel => IsBlueprintCopy ? " · 拷贝图" : HasBlueprintDetails ? " · 原图" : "";
}

public sealed record BlueprintInstanceRow(
    long OwnerId,
    string OwnerType,
    long ItemId,
    int TypeId,
    long LocationId,
    string LocationFlag,
    int Quantity,
    int TimeEfficiency,
    int MaterialEfficiency,
    int Runs);

public sealed record IndustryJobRow(
    long OwnerId,
    string OwnerType,
    long JobId,
    long InstallerId,
    long FacilityId,
    long StationId,
    int ActivityId,
    long BlueprintId,
    int BlueprintTypeId,
    int? ProductTypeId,
    int Runs,
    double Cost,
    string Status,
    int DurationSeconds,
    string StartDate,
    string EndDate)
{
    public bool CostKnown {get;init;}=true;
    public int? LicensedRuns {get;init;}
    public int? SuccessfulRuns {get;init;}
    public string RunNote=>ActivityId switch
    {
        5=>$" · {Runs} 份 × {LicensedRuns?.ToString()??"?"} 流程",
        8=>$" · 尝试 {Runs}，成功 {SuccessfulRuns?.ToString()??"?"}",
        _=>""
    };
}

public sealed record CharacterOrderRow(
    long CharacterId,
    long OrderId,
    int TypeId,
    int RegionId,
    long LocationId,
    bool IsBuyOrder,
    bool IsCorporation,
    double Price,
    long VolumeTotal,
    long VolumeRemain,
    long MinVolume,
    string Issued,
    int Duration,
    string State)
{
    public string Range { get; init; } = "";
    public bool IsPersonalWealthOrder => !IsCorporation && TypeId != 29668;
}

public sealed record WealthSnapshotRow(
    long CharacterId,
    string DateUtc,
    double Wallet,
    double AssetsValue,
    double OrdersEscrow,
    double OrdersSell,
    double TotalWealth,
    int MissingPrices = 0,
    bool WalletKnown = true)
{
    public bool Partial => MissingPrices > 0 || !WalletKnown;
    public string Coverage => !Partial ? "已记录" :
        string.Join(" · ", new[] { WalletKnown ? null : "不含钱包", MissingPrices > 0 ? $"缺价 {MissingPrices:N0} 条" : null }.OfType<string>());
}

public sealed record CharacterSyncSummary(
    long CharacterId,
    string CharacterName,
    int AssetsCount,
    int BlueprintsCount,
    int JobsCount,
    int ActiveOrdersCount,
    int SkillsCount,
    double WalletBalance,
    IReadOnlyList<string> Warnings,
    string? SnapshotNotice = null);
