using EveDealer.Core.Configuration;
using EveDealer.Core.Models;

namespace EveDealer.Core.Services;

public sealed partial class AppraisalService
{
    public RouteAppraisalSummary EvaluateRoute(string rawText,int originRegion,int destinationRegion,DateTimeOffset? at=null)
    {
        var parsed=ParseInput(rawText);
        if(parsed.Count==0)throw new ArgumentException("请粘贴物品清单。");
        var merged=new Dictionary<int,(ItemCatalogRow Item,long Qty,string Raw)>();
        var unmatched=new List<RouteAppraisalLine>();
        foreach(var (token,qty) in parsed)
        {
            if(qty<=0)
            {
                unmatched.Add(new(token,null,token,qty,0,null,null,null,"数量无效"));
                continue;
            }
            var item=_db.FindItemByExactNameOrId(token);
            if(item is null)
            {
                unmatched.Add(new(token,null,token,qty,0,null,null,null,"未在 SDE 中找到"));
                continue;
            }
            if(merged.TryGetValue(item.TypeId,out var prior))merged[item.TypeId]=(prior.Item,checked(prior.Qty+qty),prior.Raw);
            else merged[item.TypeId]=(item,qty,token);
        }
        var now=at??DateTimeOffset.UtcNow;
        long nowUnix=now.ToUnixTimeSeconds();
        var sync=_db.GetHubSyncInfos(originRegion,destinationRegion);
        MarketDepthStation Station(int region)
        {
            var infoName=AppConfig.Hubs.TryGetValue(region,out var known)?known.Name:region.ToString();
            if(!sync.TryGetValue(region,out var info) || info.OrderCount<=0 || info.StoredOrderCount!=info.OrderCount)
                return new(region,infoName,MarketDepthStatus.Missing,0,[],[]);
            if(info.StampUnix<=0 || info.StampUnix>nowUnix)
                return new(region,infoName,MarketDepthStatus.InvalidTime,info.StampUnix,[],[]);
            return new(region,infoName,nowUnix-info.StampUnix>MarketFreshness.CurrentSeconds(region)?MarketDepthStatus.Expired:MarketDepthStatus.Available,info.StampUnix,[],[]);
        }
        var origin=Station(originRegion);var destination=Station(destinationRegion);
        Dictionary<int,double> Quote(int region,MarketDepthStatus state,bool buy)
        {
            var prices=new Dictionary<int,double>();
            if(state is not (MarketDepthStatus.Available or MarketDepthStatus.Expired))return prices;
            foreach(var (type,(_,qty,_)) in merged)
            {
                double amount=0;long left=qty;
                foreach(var level in _db.GetTypeOrders(region,type,buy))
                {
                    if(level.Price<=0 || level.Remaining<=0 || level.MinVolume<=0)throw new InvalidOperationException("订单数据异常，请重新同步。");
                    long take=Math.Min(left,level.Remaining);
                    if(take<Math.Min(level.Remaining,level.MinVolume))continue;
                    amount+=level.Price*take;
                    left-=take;
                    if(left==0)break;
                }
                if(left==0)prices[type]=amount;
            }
            return prices;
        }
        var asks=Quote(originRegion,origin.Status,false);
        var bids=Quote(destinationRegion,destination.Status,true);
        var lines=new List<RouteAppraisalLine>();
        foreach(var (type,(item,qty,raw)) in merged)
        {
            List<string> notes=[];
            double? purchase=asks.TryGetValue(type,out var ask)?ask:null;
            double? sale=bids.TryGetValue(type,out var bid)?bid:null;
            double? volume=item.EffectiveVolume>0?item.EffectiveVolume*qty:null;
            if(!purchase.HasValue)notes.Add("采购不足");
            if(!sale.HasValue)notes.Add("收购不足");
            if(item.EffectiveVolume<=0)notes.Add("缺体积");
            lines.Add(new(raw,type,item.DisplayName,qty,item.EffectiveVolume,volume,purchase,sale,string.Join(" · ",notes)));
        }
        lines.AddRange(unmatched);
        bool complete=lines.Count>0 && lines.All(l=>l.TypeId.HasValue);
        double? totalPurchase=complete && lines.All(l=>l.PurchaseCost.HasValue)?lines.Sum(l=>l.PurchaseCost!.Value):null;
        double? totalSale=complete && lines.All(l=>l.SaleProceeds.HasValue)?lines.Sum(l=>l.SaleProceeds!.Value):null;
        double? gross=totalPurchase.HasValue && totalSale.HasValue?totalSale.Value-totalPurchase.Value:null;
        double? totalVolume=complete && lines.All(l=>l.TotalVolume.HasValue)?lines.Sum(l=>l.TotalVolume!.Value):null;
        return new(lines,totalPurchase,totalSale,gross,totalVolume,merged.Count,unmatched.Count,origin,destination);
    }
}
