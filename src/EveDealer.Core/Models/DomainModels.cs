namespace EveDealer.Core.Models;

public sealed record SdeCategoryRecord(int CategoryId, string NameZh, string NameEn);

public sealed record SdeGroupRecord(int GroupId, int CategoryId, string NameZh, string NameEn);

public sealed record SdeMarketGroup(int Id, int ParentId, string Name, string English, int IconType);

public sealed record SdeTypeRecord(
    int TypeId,
    int GroupId,
    string NameZh,
    string NameEn,
    double Volume,
    double PackagedVolume,
    bool Published,
    int? MarketGroupId,
    int PortionSize = 1,
    double BasePrice = 0,
    int? MetaGroupId = null);

public sealed record StargateHop(int SystemId, int RegionId, string Name, double Security);

public sealed record SdeSystemRecord(int SystemId, int RegionId, string NameZh, string NameEn, double Security);

public sealed record SdeStargateRecord(int FromSystemId, int ToSystemId);

public sealed record ItemCatalogRow(
    int TypeId,
    string NameZh,
    string NameEn,
    string GroupName,
    double EffectiveVolume,
    double? AveragePrice,
    double? AdjustedPrice)
{
    public long PriceStamp {get;init;}
    public string DisplayName => !string.IsNullOrWhiteSpace(NameZh) ? NameZh : (!string.IsNullOrWhiteSpace(NameEn) ? NameEn : $"Type #{TypeId}");
}

public sealed record GlobalPriceRow(int TypeId, double? AdjustedPrice, double? AveragePrice);

public sealed record HubOrderRow(
    int RegionId,
    long OrderId,
    int TypeId,
    bool IsBuyOrder,
    double Price,
    long VolumeRemain,
    long MinVolume);

public sealed record OrderLevel(double Price, long Remaining, long MinVolume);

public sealed record LegacyMarketSnapshotImport(int RegionId, long StampUnix, int Pages, IReadOnlyList<HubOrderRow> Orders);

// ESI regional orders retain individual stations, ranges and expiry times.
public sealed record RegionalOrder(long order_id,int type_id,long location_id,int system_id,bool is_buy_order,
    decimal price,long volume_remain,long min_volume,string range,DateTimeOffset issued,int duration);

public sealed record RegionalBook(DateTimeOffset Fetched,List<RegionalOrder> Orders);

public sealed record MarketHistoryRow(
    int RegionId,
    int TypeId,
    string Date,
    double Average,
    double Highest,
    double Lowest,
    long OrderCount,
    long Volume);

public sealed record HubSyncInfo(int RegionId, long StampUnix, int Pages, int OrderCount)
{
    public int StoredOrderCount { get; init; } = OrderCount;
}

public sealed record TradeParams
{
    public double Cash { get; init; } = 100_000_000;
    public double Cargo { get; init; } = 10_000;
    public double FreightPerM3 { get; init; } = 0;
    public double SalesTaxPercent { get; init; } = 7.5;
    public double BrokerFeePercent { get; init; } = 3.0;
    public double SlippagePercent { get; init; } = 1.0;
    public double MinProfit { get; init; } = 0;
    public double MinRoiPercent { get; init; } = 0;
    public double MinDensity { get; init; } = 0;
    public double MinDailyVolume { get; init; } = 0;
    public int MinOrders { get; init; } = 0;
    public int MaxSellDays { get; init; } = 0;
    public bool ListingMode { get; init; } = false;
    public bool LegacyListingCompatibility { get; init; } = false;
    public int ListingPlanDays { get; init; } = 7;
    public double ListingVolumeSharePercent { get; init; } = 10;
    public bool AllowStale { get; init; } = false;
    public bool AllowAbnormalPrice { get; init; } = false;
}

public sealed record FillSlice(int Quantity, double UnitCost, double UnitMargin, double AskPrice, double BidPrice);

public sealed record MatchResult(
    int Quantity,
    double AvgAsk,
    double AvgBid,
    double TotalCost,
    double NetProfit,
    double RoiPercent,
    double ProfitPerM3,
    double TotalVolume,
    IReadOnlyList<FillSlice> Fills);

public sealed record TradeOpportunity(
    int TypeId,
    string Name,
    string GroupName,
    double UnitVolume,
    int Quantity,
    double AvgAsk,
    double AvgBid,
    double TotalCost,
    double NetProfit,
    double RoiPercent,
    double ProfitPerM3,
    double TotalVolume,
    double? DailyVolume,
    double? EstimatedDays,
    int OrderCount,
    long SnapshotStampUnix,
    string Note,
    bool ListingMode,
    IReadOnlyList<OrderLevel> Asks,
    IReadOnlyList<OrderLevel> Bids)
{
    public long ValidUntilUnix { get; init; } = SnapshotStampUnix+900;
    public bool Synchronized { get; init; } = true;
    public bool IsListingPreview { get; init; }
    public bool CanLoad(long now) => !IsListingPreview && Synchronized && SnapshotStampUnix>0 && SnapshotStampUnix<=now &&
        now<=ValidUntilUnix && !Note.Contains("异常价",StringComparison.Ordinal);
}

public sealed record TradeScanResult(
    IReadOnlyList<TradeOpportunity> Opportunities,
    string SummaryText,
    bool IsStale)
{
    public IReadOnlyList<TradeOpportunity> ListingPreviews { get; init; } = [];
    public IReadOnlyList<int> PendingListingHistory { get; init; } = [];
}

public enum ManifestStrategy
{
    ProfitFirst,
    CargoDensityFirst,
    SafeLiquidityFirst,
    RoiFirst,
    MarginalDensityFirst
}

public sealed record ManifestItem(
    int TypeId,
    string Name,
    int Quantity,
    double AvgAsk,
    double AvgBid,
    double TotalCost,
    double NetProfit,
    double RoiPercent,
    double ProfitPerM3,
    double TotalVolume);

public sealed record OrderDepthRow(
    double Price,
    long Quantity,
    long MinVolume,
    long CumulativeQty,
    double CumulativeValue,
    double WeightedAveragePrice,
    int OrderCount = 0);

public enum MarketDepthStatus
{
    Available,
    Expired,
    Missing,
    InvalidTime
}

public sealed record MarketDepthStation(
    int RegionId,
    string Name,
    MarketDepthStatus Status,
    long StampUnix,
    IReadOnlyList<OrderDepthRow> Asks,
    IReadOnlyList<OrderDepthRow> Bids);

public sealed record MarketDepthSnapshot(
    int TypeId,
    MarketDepthStation Origin,
    MarketDepthStation Destination,
    double? OutboundSpread,
    double? ReturnSpread,
    string Risk);

public enum RegionalHistoryState
{
    NotCached,
    InvalidTime,
    Expired,
    NoTrades,
    Available,
    Unverified
}

public sealed record RegionalHistoryRow(
    int RegionId,
    string Hub,
    string HubName,
    int Days,
    long? Volume,
    double? WeightedAveragePrice,
    long? FetchedUnix,
    RegionalHistoryState State)
{
    public string StateLabel => State switch
    {
        RegionalHistoryState.Unverified => "时间未核验",
        RegionalHistoryState.NotCached => "未缓存",
        RegionalHistoryState.InvalidTime => "时间异常",
        RegionalHistoryState.Expired => "已过期",
        RegionalHistoryState.NoTrades => "无成交",
        _ => "有效"
    };
}

public sealed record RegionalHistoryRefreshResult(int Requested, int Updated, int Skipped);

public sealed record HistoryPeriodSummary(
    int Days,
    long TotalVolume,
    double DailyAverageVolume,
    double WeightedAveragePrice, int RecordedDays);

public sealed record AppraisalLine(
    string RawInput,
    int? TypeId,
    string DisplayName,
    long Quantity,
    double UnitVolume,
    double TotalVolume,
    double? BuyTotal,
    double? SellTotal,
    string Status);

public sealed record AppraisalSummary(
    IReadOnlyList<AppraisalLine> Lines,
    double TotalBuy,
    double TotalSell,
    double TotalVolume,
    int MatchedItems,
    int UnmatchedItems);

public sealed record RouteAppraisalLine(
    string RawInput,
    int? TypeId,
    string DisplayName,
    long Quantity,
    double UnitVolume,
    double? TotalVolume,
    double? PurchaseCost,
    double? SaleProceeds,
    string Status);

public sealed record RouteAppraisalSummary(
    IReadOnlyList<RouteAppraisalLine> Lines,
    double? TotalPurchase,
    double? TotalSaleProceeds,
    double? GrossProfit,
    double? TotalVolume,
    int MatchedItems,
    int UnmatchedItems,
    MarketDepthStation OriginStation,
    MarketDepthStation DestinationStation);

public sealed record AuthTokenRecord(
    long CharacterId,
    string CharacterName,
    string Scopes,
    string ProtectedRefreshToken,
    string AccessToken,
    long ExpiresAtUnix,
    bool NeedsRelogin);

public sealed record DatabaseStats(
    string DbPath,
    string QuickCheck,
    string SdeBuild,
    long SdeTypesCount,
    long SdeGroupsCount,
    long GlobalPricesCount,
    long HubOrdersCount,
    long MarketHistoryCount,
    IReadOnlyList<HubSyncInfo> HubSyncs,
    IReadOnlyList<AuthTokenRecord> Tokens);
