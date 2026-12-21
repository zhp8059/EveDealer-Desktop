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
    string EndDate);

public sealed record CharacterOrderRow(
    long CharacterId,
    long OrderId,
    int TypeId,
    int RegionId,
    long LocationId,
    bool IsBuyOrder,
    bool IsCorporation,
    double Price,
    int VolumeTotal,
    int VolumeRemain,
    int MinVolume,
    string Issued,
    int Duration,
    string State);

public sealed record WealthSnapshotRow(
    long CharacterId,
    string DateUtc,
    double Wallet,
    double AssetsValue,
    double OrdersEscrow,
    double OrdersSell,
    double TotalWealth);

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
