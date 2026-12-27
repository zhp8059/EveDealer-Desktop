namespace EveDealer.Core.Models;

public sealed record SdePlanetSchematicRow(
    int SchematicId,
    string NameZh,
    string NameEn,
    int CycleTime,
    int OutputTypeId,
    int OutputQuantity,
    string InputsJson,
    string PinsJson);

public sealed record SdeNpcFactionRow(
    int FactionId,
    string NameZh,
    string NameEn,
    int? CorporationId,
    int? MilitiaCorporationId);

public sealed record SdeNpcCorpRow(
    int CorporationId,
    string NameZh,
    string NameEn,
    int? FactionId,
    string Ticker,
    string LpOfferTablesJson,
    bool HasLpStore,
    bool Deleted);

public sealed record CustomPriceRow(
    int TypeId,
    string Name,
    double Price,
    string Note,
    long UpdatedAtUnix);

public sealed record PublicContractRow(
    long ContractId,
    int RegionId,
    string Type,
    string Title,
    long IssuerId,
    long StartLocationId,
    double Price,
    double Reward,
    double Collateral,
    double Volume,
    string DateIssued,
    string DateExpired,
    string ItemsJson)
{
    public bool PriceKnown { get; init; } = true;
    public double? Buyout { get; init; }
    public bool Auction=>Type.Equals("auction",StringComparison.OrdinalIgnoreCase);
    public double? Acquisition=>Auction ? Buyout is >0 ? Buyout : null : PriceKnown && Price>=0 ? Price : null;
}

public sealed record LpOfferRow(
    int CorporationId,
    int OfferId,
    int TypeId,
    int Quantity,
    long LpCost,
    double IskCost,
    long AkCost,
    string RequiredItemsJson);

public sealed record CorpStructureRow(
    long StructureId,
    long CorporationId,
    int TypeId,
    int SystemId,
    string Name,
    string State,
    string FuelExpires,
    string ServicesJson);

public sealed record CorpWalletBalanceRow(
    long CorporationId,
    int Division,
    double Balance);

public sealed record CorpMiningExtractionRow(
    long CorporationId,
    long StructureId,
    long MoonId,
    string ExtractionStartTime,
    string ChunkArrivalTime,
    string NaturalDecayTime);

public sealed record CorpDirectorSyncResult(
    long CorporationId,
    int StructuresCount,
    int JobsCount,
    int WalletDivisionsCount,
    int MiningExtractionsCount,
    IReadOnlyList<string> Warnings)
{
    public int Updated { get; init; }
}
