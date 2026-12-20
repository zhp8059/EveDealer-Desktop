using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Tests;

public sealed class ShoppingValuationTests
{
    [Fact]
    public void Valuation_uses_net_shortage_and_counts_only_missing_prices_that_need_purchase()
    {
        var rows=new[]
        {
            new ShoppingMaterial(34,"三钛合金",100,40,20,5),
            new ShoppingMaterial(35,"已覆盖材料",50,50,0,0),
            new ShoppingMaterial(36,"同位素",12345,0,0,345),
            new ShoppingMaterial(37,"异常价格材料",2,0,0,0)
        };
        var prices=new Dictionary<int,ShoppingReferencePrice>
        {
            [34]=new(2.5,"枢纽卖一"),[36]=new(.125,"全服均价"),[37]=new(double.NaN,"坏价源")
        };
        var result=ShoppingValuationCalculator.Value(rows,prices);
        Assert.Equal(1587.5,result.EstimatedPurchase,6);Assert.Equal(1,result.MissingPriceMaterials);
        var first=result.Rows[0];Assert.Equal(2.5,first.UnitPrice);Assert.Equal(87.5,first.EstimatedPurchaseCost);Assert.Equal("枢纽卖一",first.PriceSource);
        var covered=result.Rows[1];Assert.Null(covered.UnitPrice);Assert.Null(covered.EstimatedPurchaseCost);Assert.Equal("缺价",covered.PriceSource);
        Assert.Equal(1500.0,result.Rows[2].EstimatedPurchaseCost);
        var invalid=result.Rows[3];Assert.Null(invalid.UnitPrice);Assert.Null(invalid.EstimatedPurchaseCost);Assert.Equal("缺价",invalid.PriceSource);
    }

    [Fact]
    public void Null_price_entry_is_missing_but_finite_unit_price_times_quantity_overflow_is_reported_as_overflow()
    {
        var row=new ShoppingMaterial(34,"三钛合金",2,0,0,0);
        var missing=ShoppingValuationCalculator.Value([row],new Dictionary<int,ShoppingReferencePrice>{[34]=null!});
        Assert.Equal(1,missing.MissingPriceMaterials);Assert.Null(missing.Rows[0].UnitPrice);Assert.Equal("缺价",missing.Rows[0].PriceSource);
        var overflow=Assert.Throws<OverflowException>(()=>ShoppingValuationCalculator.Value([row],new Dictionary<int,ShoppingReferencePrice>{[34]=new(double.MaxValue,"极大参考价")}));
        Assert.Contains("金额溢出",overflow.Message);
    }

    [Fact]
    public void Missing_or_invalid_price_on_fully_covered_material_does_not_mark_purchase_valuation_incomplete()
    {
        var rows=new[] { new ShoppingMaterial(34,"三钛合金",15,10,5,0),new ShoppingMaterial(35,"已覆盖材料",10,10,0,0),new ShoppingMaterial(36,"零价材料",0,0,0,0) };
        var prices=new Dictionary<int,ShoppingReferencePrice> { [34]=new(4,"官方估值"),[35]=new(0,"坏价"),[36]=new(1,"") };
        var result=ShoppingValuationCalculator.Value(rows,prices);
        Assert.Equal(0,result.MissingPriceMaterials);Assert.Equal(0,result.EstimatedPurchase);Assert.Equal("缺价",result.Rows[1].PriceSource);
        Assert.Null(result.Rows[2].UnitPrice);Assert.Equal("缺价",result.Rows[2].PriceSource);
        var none=ShoppingValuationCalculator.Value([new ShoppingMaterial(34,"缺口",3,0,0,0)],null);
        Assert.Equal(1,none.MissingPriceMaterials);Assert.Null(none.Rows[0].UnitPrice);
    }
}
