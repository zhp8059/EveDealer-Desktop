using EveDealer.Core.Models;
using Xunit;

namespace Dealer.Workbench.Tests;

public sealed class RouteAppraisalTests
{
    static readonly SyntheticItem A=new(1001,"合成货 A","Synthetic A","测试",2);
    static readonly SyntheticItem B=new(1002,"合成货 B","Synthetic B","测试",10);
    static readonly SyntheticItem C=new(1003,"合成货 C","Synthetic C","测试",1);

    static SyntheticMarket Market()=>new(new SyntheticMarketCase("跨星域估价",
        [A,B,C],
        [new(1,1001,false,10,3,1),new(2,1001,false,12,5,1),new(3,1002,false,100,5,3),new(4,1003,false,7,4,1)],
        [new(11,1001,true,20,2,1),new(12,1001,true,18,5,1),new(13,1002,true,120,5,1)],
        []));

    [Fact]
    public void Route_valuation_walks_origin_asks_then_destination_bids_and_matches_legacy_totals()
    {
        using var market=Market();
        const string text="合成货 A\t4";
        var main=market.MainRouteAppraisal(text);
        var legacy=market.WorkbenchAppraisal(text);
        var row=Assert.Single(main.Lines);var original=Assert.Single(legacy.Rows);
        Assert.Equal(1001,row.TypeId);
        Assert.Equal(4,row.Quantity);
        Assert.Equal(42,row.PurchaseCost!.Value,8);
        Assert.Equal(76,row.SaleProceeds!.Value,8);
        Assert.Equal(34,main.GrossProfit!.Value,8);
        Assert.Equal(42,main.TotalPurchase!.Value,8);
        Assert.Equal(76,main.TotalSaleProceeds!.Value,8);
        Assert.Equal(8,main.TotalVolume!.Value,8);
        Assert.Equal("",row.Status);
        Assert.Equal((double)original.Purchase!.Value,row.PurchaseCost.Value,8);
        Assert.Equal((double)original.Sale!.Value,row.SaleProceeds.Value,8);
        Assert.Equal((double)original.Space!.Value,main.TotalVolume.Value,8);
        Assert.Equal(1,main.MatchedItems);Assert.Equal(0,main.UnmatchedItems);
        Assert.Equal(MarketDepthStatus.Available,main.OriginStation.Status);
        Assert.Equal(MarketDepthStatus.Available,main.DestinationStation.Status);
    }

    [Fact]
    public void Missing_depth_is_listed_per_item_and_makes_totals_incomplete_like_legacy()
    {
        using var market=Market();
        const string text="合成货 B\t2\n合成货 C\t1\n不存在货\t1";
        var main=market.MainRouteAppraisal(text);
        var legacy=market.WorkbenchAppraisal(text);
        Assert.Equal(3,main.Lines.Count);
        var b=main.Lines[0];var c=main.Lines[1];var unknown=main.Lines[2];
        Assert.Equal("采购不足",b.Status); Assert.Null(b.PurchaseCost); Assert.Equal(240,b.SaleProceeds!.Value,8);
        Assert.Equal("收购不足",c.Status); Assert.Equal(7,c.PurchaseCost!.Value,8); Assert.Null(c.SaleProceeds);
        Assert.Null(unknown.TypeId); Assert.Equal("未在 SDE 中找到",unknown.Status);
        Assert.Null(main.TotalPurchase);Assert.Null(main.TotalSaleProceeds);Assert.Null(main.GrossProfit);Assert.Null(main.TotalVolume);
        Assert.Equal(2,main.MatchedItems);Assert.Equal(1,main.UnmatchedItems);
        Assert.Equal(3,legacy.Rows.Count);
        Assert.Contains("采购不足",legacy.Rows.Single(r=>r.Name=="合成货 B").Note);
        Assert.Contains("收购不足",legacy.Rows.Single(r=>r.Name=="合成货 C").Note);
        Assert.Contains("未识别",legacy.Rows.Single(r=>r.Name=="不存在货").Note);
    }

    [Fact]
    public void Expired_station_quotes_remain_visible_with_explicit_route_status()
    {
        using var market=Market();
        market.MakeQuotesStaleForReplay();
        var result=market.MainRouteAppraisal("合成货 A\t4");
        Assert.Equal(MarketDepthStatus.Expired,result.OriginStation.Status);
        Assert.Equal(MarketDepthStatus.Expired,result.DestinationStation.Status);
        Assert.Equal(42,result.TotalPurchase!.Value,8);
        Assert.Equal(76,result.TotalSaleProceeds!.Value,8);
    }
}
