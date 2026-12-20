namespace EveDealer.Core.Services;

public sealed record ShoppingReferencePrice(double Price,string Source);
public sealed record ShoppingValuationRow(ShoppingMaterial Material,double? UnitPrice,string PriceSource,double? EstimatedPurchaseCost);
public sealed record ShoppingValuationResult(IReadOnlyList<ShoppingValuationRow> Rows,double EstimatedPurchase,int MissingPriceMaterials);

public static class ShoppingValuationCalculator
{
    public static ShoppingValuationResult Value(IReadOnlyList<ShoppingMaterial> rows,IReadOnlyDictionary<int,ShoppingReferencePrice>? prices)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var valued=new List<ShoppingValuationRow>(rows.Count);
        double total=0;int missing=0;
        foreach(var row in rows)
        {
            ShoppingReferencePrice? reference=null;
            bool priced=prices is not null && prices.TryGetValue(row.TypeId,out reference) && reference is not null && double.IsFinite(reference.Price) && reference.Price>0 && !string.IsNullOrWhiteSpace(reference.Source);
            double? cost=null;
            if(priced)
            {
                double candidate=reference!.Price*row.Buy;
                if(!double.IsFinite(candidate))throw new OverflowException($"材料「{row.Name}」参考单价与仍需采购数量的金额溢出，无法估值。");
                cost=candidate;
            }
            if(priced)
            {
                if(row.Buy>0)total+=cost!.Value;
            }
            else if(row.Buy>0)missing++;
            valued.Add(new(row,priced?reference!.Price:null,priced?reference!.Source:"缺价",cost));
        }
        if(!double.IsFinite(total))throw new OverflowException("参考采购金额超出可表示范围。");
        return new(valued,total,missing);
    }
}
