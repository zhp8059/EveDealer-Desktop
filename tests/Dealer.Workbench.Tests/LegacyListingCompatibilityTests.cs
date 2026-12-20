using Dealer;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using Xunit;

namespace Dealer.Workbench.Tests;

public sealed class LegacyListingCompatibilityTests
{
    static readonly SyntheticItem Item = new(2001, "合成挂单货", "Synthetic Listing", "测试", 1);

    static SyntheticMarket Market(long monthly, double average = 118, bool history = true) => new(
        new SyntheticMarketCase("旧工作台挂单兼容", [Item],
            [new(3001, 2001, false, 90, 1000, 1)],
            [new(4001, 2001, false, 120, 1000, 1), new(4002, 2001, true, 110, 1000, 1)],
            history ? [new SyntheticHistory(2001, average, monthly)] : []));

    static TradeParams Compat(int days = 7, double share = 10, bool allowAbnormal = false) => new()
    {
        Cash = 100_000,
        Cargo = 1000,
        SalesTaxPercent = 1.5,
        BrokerFeePercent = 1,
        SlippagePercent = 1,
        ListingMode = true,
        LegacyListingCompatibility = true,
        ListingPlanDays = days,
        ListingVolumeSharePercent = share,
        AllowAbnormalPrice = allowAbnormal
    };

    static void SameAsLegacy(Deal legacy, TradeOpportunity main)
    {
        Assert.Equal(legacy.Qty, main.Quantity);
        Assert.Equal((double)legacy.Cost, main.TotalCost, 8);
        Assert.Equal((double)legacy.Net, main.NetProfit, 8);
        Assert.Equal((double)legacy.Ask, main.AvgAsk, 8);
        Assert.Equal((double)legacy.Bid, main.AvgBid, 8);
        Assert.Equal((double)(legacy.Roi * 100), main.RoiPercent, 8);
        Assert.Equal((double)legacy.Density, main.ProfitPerM3, 8);
        Assert.Equal((double)legacy.Space, main.TotalVolume, 8);
        Assert.Equal((double)legacy.Daily!.Value, main.DailyVolume!.Value, 8);
        Assert.Equal((double)legacy.SellDays!.Value, main.EstimatedDays!.Value, 8);
        Assert.Equal(legacy.Note, main.Note);
    }

    [Theory]
    [InlineData(3000, 7, 10, 70, 6363, 1745.1, 7)]
    [InlineData(3000, 30, 100, 1000, 90900, 24930, 10)]
    [InlineData(4500, 10, 20, 300, 27270, 7479, 10)]
    public void Explicit_legacy_compatibility_reproduces_workbench_defaults_and_custom_share(
        long monthly, int days, double share, int quantity, double cost, double net, double sellDays)
    {
        using var market = Market(monthly);
        var limits = new Limits(100_000, 1000, 1.5m, 1, 0);
        var legacy = Assert.Single(market.WorkbenchScan(limits, listing: new ListingPlan(1, days, (decimal)share)).Deals);
        var main = Assert.Single(market.MainScan(Compat(days, share)).Opportunities);

        SameAsLegacy(legacy, main);
        Assert.Equal(quantity, main.Quantity);
        Assert.Equal(cost, main.TotalCost, 8);
        Assert.Equal(net, main.NetProfit, 8);
        Assert.Equal(sellDays, main.EstimatedDays!.Value, 8);
        Assert.Equal("挂单估算", main.Note);
        var syntheticBid = Assert.Single(main.Bids);
        Assert.Equal(120, syntheticBid.Price);
        Assert.Equal((int)(monthly * days * share / 3000), syntheticBid.Remaining);
        Assert.Equal(1, syntheticBid.MinVolume);
    }

    [Fact]
    public void Default_main_listing_stays_distinct_unless_compatibility_is_explicitly_selected()
    {
        using var market = Market(3000);
        var normal = Assert.Single(market.MainScan(new TradeParams
        {
            Cash = 100_000, Cargo = 1000, SalesTaxPercent = 1.5, BrokerFeePercent = 1,
            SlippagePercent = 1, ListingMode = true
        }).Opportunities);
        Assert.Equal(1000, normal.Quantity);
        Assert.Equal(10, normal.EstimatedDays!.Value);

        var compatible = Assert.Single(market.MainScan(Compat()).Opportunities);
        Assert.Equal(70, compatible.Quantity);
        Assert.Equal(7, compatible.EstimatedDays!.Value);
    }

    [Theory]
    [InlineData(29, 118, true)]
    [InlineData(30, 118, true)]
    [InlineData(3000, 300, true)]
    [InlineData(3000, 118, false)]
    public void Compatibility_rejects_thin_or_abnormal_history_even_when_main_override_is_checked(long monthly, double average, bool history)
    {
        using var market = Market(monthly, average, history);
        Assert.Empty(market.MainScan(Compat(allowAbnormal: true)).Opportunities);
        Assert.Empty(market.WorkbenchScan(new Limits(100_000, 1000, 1.5m, 1, 0), listing: new ListingPlan(1, 7, 10)).Deals);
    }

    [Fact]
    public void Expired_history_metadata_blocks_only_compat_listing_and_replay_restores_legacy_result()
    {
        using var market = Market(3000);
        market.ExpireMainHistory(2001);
        market.ExpireWorkbenchHistory(2001);

        Assert.Empty(market.MainScan(Compat()).Opportunities);
        Assert.Empty(market.WorkbenchScan(new Limits(100_000, 1000, 1.5m, 1, 0), listing: new ListingPlan(1, 7, 10)).Deals);

        var replay = market.MainScan(Compat() with { AllowStale = true });
        var main = Assert.Single(replay.Opportunities);
        var legacy = Assert.Single(market.WorkbenchScan(new Limits(100_000, 1000, 1.5m, 1, 0), replay: true, listing: new ListingPlan(1, 7, 10)).Deals);
        SameAsLegacy(legacy, main);

        var normal = Assert.Single(market.MainScan(new TradeParams
        {
            Cash = 100_000, Cargo = 1000, SalesTaxPercent = 1.5, BrokerFeePercent = 1,
            SlippagePercent = 1, ListingMode = true
        }).Opportunities);
        Assert.Equal(1000, normal.Quantity);
        Assert.NotEmpty(market.MainScan(new TradeParams
        {
            Cash = 100_000, Cargo = 1000, SalesTaxPercent = 1.5, BrokerFeePercent = 1, SlippagePercent = 1
        }).Opportunities);
    }

    [Fact]
    public void Compatibility_requires_provenance_while_default_main_listing_keeps_existing_rows()
    {
        using var market = Market(3000);
        market.SetMainHistoryMetadata(2001, null, null);
        Assert.Empty(market.MainScan(Compat()).Opportunities);
        Assert.Empty(market.MainScan(Compat() with { AllowStale = true }).Opportunities);

        var normal = Assert.Single(market.MainScan(new TradeParams
        {
            Cash = 100_000, Cargo = 1000, SalesTaxPercent = 1.5, BrokerFeePercent = 1,
            SlippagePercent = 1, ListingMode = true
        }).Opportunities);
        Assert.Equal(1000, normal.Quantity);
        Assert.NotEmpty(market.MainScan(new TradeParams
        {
            Cash = 100_000, Cargo = 1000, SalesTaxPercent = 1.5, BrokerFeePercent = 1, SlippagePercent = 1
        }).Opportunities);
    }

    [Fact]
    public void Invalid_history_metadata_is_rejected_even_for_replay_but_does_not_change_default_listing()
    {
        using var market = Market(3000);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var (fetched, expires) in new[] { (0L, now + 3600), (now + 3600, now + 7200), (now - 3600, now - 3600) })
        {
            market.SetMainHistoryMetadata(2001, fetched, expires);
            Assert.Empty(market.MainScan(Compat()).Opportunities);
            Assert.Empty(market.MainScan(Compat() with { AllowStale = true }).Opportunities);
            var normal = Assert.Single(market.MainScan(new TradeParams
            {
                Cash = 100_000, Cargo = 1000, SalesTaxPercent = 1.5, BrokerFeePercent = 1,
                SlippagePercent = 1, ListingMode = true
            }).Opportunities);
            Assert.Equal(1000, normal.Quantity);
        }
    }

    [Fact]
    public void Compatibility_ignores_main_only_filters_and_replayed_stale_quotes_keep_legacy_note()
    {
        using var market = Market(3000);
        var limits = new Limits(100_000, 1000, 1.5m, 1, 0);
        var strictMainOnly = Compat() with { MinOrders = 999, MaxSellDays = 1, MinDailyVolume = 999 };
        var normal = Assert.Single(market.MainScan(strictMainOnly).Opportunities);
        var expected = Assert.Single(market.WorkbenchScan(limits, listing: new ListingPlan(1, 7, 10)).Deals);
        SameAsLegacy(expected, normal);

        market.MakeQuotesStaleForReplay();
        var replay = Assert.Single(market.MainScan(Compat() with { AllowStale = true, MinOrders = 999, MaxSellDays = 1, MinDailyVolume = 999 }).Opportunities);
        var legacyReplay = Assert.Single(market.WorkbenchScan(limits, replay: true, listing: new ListingPlan(1, 7, 10)).Deals);
        SameAsLegacy(legacyReplay, replay);
        Assert.Equal("挂单估算", replay.Note);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(31, 10)]
    [InlineData(7, 0)]
    [InlineData(7, 100.01)]
    [InlineData(7, double.NaN)]
    public void Compatibility_plan_days_and_share_are_validated(int days, double share)
    {
        Assert.Throws<ArgumentException>(() => TradeEngine.Validate(Compat(days, share)));
    }
}
