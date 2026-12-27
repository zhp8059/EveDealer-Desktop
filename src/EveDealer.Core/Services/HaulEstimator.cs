namespace EveDealer.Core.Services;

public sealed record HaulItem(string Owner,string Name,int TypeId,string From,long Destination,long Quantity,decimal? UnitVolume=null);
public sealed record HaulCosts(decimal CargoCapacity,decimal RatePerCubicMeter,decimal OutboundPerTrip,decimal InboundPerTrip,bool ReturnLastTrip=false);
public sealed record HaulRouteEstimate(string Owner,string From,long Destination,bool Estimated,string? Error,decimal Volume,decimal Trips,decimal Returns,decimal? Cost,IReadOnlyList<HaulItem> Items);
public sealed record HaulEstimate(IReadOnlyList<HaulRouteEstimate> Routes,decimal TotalVolume,decimal TotalTrips,decimal TotalReturns,bool Complete,decimal? TotalCost);

public static class HaulEstimator
{
    public static decimal Trips(IEnumerable<(decimal Size,long Quantity)> stacks,decimal capacity)
    {
        if(capacity<=0)throw new ArgumentException("货舱容量必须大于零。");
        decimal trips=0,free=0;
        foreach(var (size,quantity) in stacks.OrderByDescending(s=>s.Size))
        {
            if(quantity<=0 || size<=0 || size>capacity)throw new ArgumentException("请检查物品数量、体积与货舱。");
            decimal remaining=quantity;
            decimal take=Math.Min(remaining,decimal.Floor(free/size));
            remaining-=take;free-=take*size;
            if(remaining==0)continue;
            decimal perTrip=decimal.Floor(capacity/size);
            decimal extra=decimal.Ceiling(remaining/perTrip);
            trips+=extra;
            free=capacity-(remaining-(extra-1)*perTrip)*size;
        }
        return trips;
    }

    public static HaulEstimate Estimate(IReadOnlyList<HaulItem> rows,IReadOnlyDictionary<int,decimal> sizes,HaulCosts costs)
    {
        ArgumentNullException.ThrowIfNull(rows);ArgumentNullException.ThrowIfNull(sizes);ArgumentNullException.ThrowIfNull(costs);
        if(costs.CargoCapacity<=0 || costs.RatePerCubicMeter<0 || costs.OutboundPerTrip<0 || costs.InboundPerTrip<0)
            throw new ArgumentException("货舱须大于零，运费不能为负。");
        decimal volume=0,trips=0,returns=0,cost=0;bool complete=true;
        decimal Size(HaulItem item)=>item.UnitVolume??sizes.GetValueOrDefault(item.TypeId);
        var results=new List<HaulRouteEstimate>();
        foreach(var route in rows.GroupBy(x=>(x.Owner,x.From,x.Destination)))
        {
            var routeItems=route.ToList();
            var invalid=routeItems.FirstOrDefault(x=>Size(x)<=0 || Size(x)>costs.CargoCapacity);
            if(invalid is not null)
            {
                complete=false;
                string error=invalid.Name+(Size(invalid)<=0?" 缺少体积":" 单件超出货舱")+"，此路线无法估算";
                results.Add(new(route.Key.Owner,route.Key.From,route.Key.Destination,false,error,0,0,0,null,routeItems));
                continue;
            }
            decimal space=0;
            foreach(var item in routeItems)space+=Size(item)*item.Quantity;
            decimal count=Trips(routeItems.Select(x=>(Size(x),x.Quantity)),costs.CargoCapacity);
            decimal back=costs.ReturnLastTrip?count:count-1;
            decimal freight=space*costs.RatePerCubicMeter+count*costs.OutboundPerTrip+back*costs.InboundPerTrip;
            volume+=space;trips+=count;returns+=back;cost+=freight;
            results.Add(new(route.Key.Owner,route.Key.From,route.Key.Destination,true,null,space,count,back,freight,routeItems));
        }
        return new(results,volume,trips,returns,complete,complete?cost:null);
    }
}
