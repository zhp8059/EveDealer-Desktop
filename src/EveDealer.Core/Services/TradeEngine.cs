using System.Text;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

/// <summary>
/// 严格对齐 Python 2.5.0 app/dealer/trade.py 的站内逐档撮合、挂单估算、装货清单与盘口深度计算引擎。
/// </summary>
public sealed class TradeEngine
{
    private readonly DealerDb _db;
    public const int Vale=10000003;
    public const long CentralStation=1053970513596;
    public static readonly HubInfo ValeHub=new(Vale,CentralStation,"静寂谷 (4-HWWF)","静寂谷");

    public TradeEngine(DealerDb db) => _db = db;

    public static void Validate(TradeParams p)
    {
        double[] values =
        [
            p.Cash, p.Cargo, p.FreightPerM3, p.SalesTaxPercent, p.BrokerFeePercent,
            p.SlippagePercent, p.MinProfit, p.MinRoiPercent, p.MinDensity, p.MinDailyVolume
        ];
        if (values.Any(v => !double.IsFinite(v) || v < 0) ||
            p.SalesTaxPercent + p.BrokerFeePercent >= 100 ||
            p.SlippagePercent >= 100)
        {
            throw new ArgumentException("请检查参数：金额与体积不能为负，费率总和与滑点须小于 100%。");
        }
        if (p.ListingMode && p.LegacyListingCompatibility &&
            (p.ListingPlanDays is < 1 or > 30 || !double.IsFinite(p.ListingVolumeSharePercent) || p.ListingVolumeSharePercent is <= 0 or > 100))
            throw new ArgumentException("旧工作台挂单口径：计划天数须为 1 至 30，预计占星域成交量份额须大于 0 且不超过 100%。");
    }

    public static MatchResult? Match(IReadOnlyList<OrderLevel> asks,IReadOnlyList<OrderLevel> bids,
        double unitVolume,TradeParams p) => MatchPrefix(asks,bids,unitVolume,p,-1,[]);

    // Full scans and marginal loading use the same decimal budget and minimum-volume rollback.
    internal static MatchResult? MatchPrefix(IReadOnlyList<OrderLevel> asks,IReadOnlyList<OrderLevel> bids,
        double unitVolume,TradeParams p,int afterQuantity=-1,List<FillSlice>? fills=null)
    {
        if(asks.Count==0 || bids.Count==0 || !double.IsFinite(unitVolume) || unitVolume<=0 ||
            p.Cash<=0 || p.Cargo<unitVolume) return null;
        decimal size=(decimal)unitVolume, slip=(decimal)p.SlippagePercent/100m;
        decimal cash=double.IsPositiveInfinity(p.Cash) ? decimal.MaxValue : (decimal)p.Cash;
        decimal fees=((decimal)p.SalesTaxPercent+(p.ListingMode?(decimal)p.BrokerFeePercent:0))/100m;
        decimal freight=size*(decimal)p.FreightPerM3;
        if(size<=0)return null;
        int room=(int)Math.Min(int.MaxValue,decimal.Floor((decimal)p.Cargo/size));
        decimal cost=0,net=0,purchases=0,sales=0;
        int quantity=0,i=0;
        long left=asks[0].Remaining;
        foreach(var bid in bids)
        {
            var before=(i,left,quantity,cost,net,purchases,sales);
            int start=fills?.Count??0;
            long need=bid.Remaining;
            if(need<=0)continue;
            decimal bidPrice=(decimal)bid.Price;
            decimal revenue=bidPrice*(1-slip)*(1-fees);
            while(need>0 && quantity<room && i<asks.Count)
            {
                var ask=asks[i];
                decimal askPrice=(decimal)ask.Price;
                decimal unit=askPrice*(1+slip)+freight;
                decimal gain=revenue-unit;
                if(unit<=0 || gain<=0)break;
                int n=(int)Math.Min(Math.Min(need,left),room-quantity);
                if(n*unit>cash-cost)n=(int)decimal.Floor((cash-cost)/unit);
                if(n<=0 || n<Math.Min(left,ask.MinVolume))break;
                quantity+=n;need-=n;cost+=n*unit;net+=n*gain;
                purchases+=n*askPrice;sales+=n*bidPrice;left-=n;
                fills?.Add(new(n,(double)unit,(double)gain,ask.Price,bid.Price));
                if(left==0 && ++i<asks.Count)left=asks[i].Remaining;
                if(afterQuantity>=0 && quantity>afterQuantity && quantity-before.quantity>=Math.Min(bid.Remaining,bid.MinVolume) &&
                   net>=(decimal)p.MinProfit)return Result();
            }
            if(quantity-before.quantity<Math.Min(bid.Remaining,bid.MinVolume))
            {
                (i,left,quantity,cost,net,purchases,sales)=before;
                fills?.RemoveRange(start,fills.Count-start);
            }
            if(room<=quantity || i==asks.Count || cost>=cash)break;
        }
        return quantity==0?null:Result();

        MatchResult Result()
        {
            decimal space=quantity*size;
            return new(quantity,(double)(purchases/quantity),(double)(sales/quantity),(double)cost,(double)net,
                (double)(net/cost*100),(double)(net/space),(double)space,fills??[]);
        }
    }

    // Private orders stay in the character's encrypted snapshot, never in the shared hub tables.
    Dictionary<int,HubSyncInfo> RouteStamps(int originRegion,int destinationRegion,RegionalBook? central)
    {
        var stamps=_db.GetHubSyncInfos(originRegion,destinationRegion);
        stamps.Remove(Vale);
        if(central!=null)
        {
            if(central.Orders.Any(x=>x.location_id!=CentralStation))
                throw new InvalidDataException("4-HWWF 快照包含其他建筑，请重新同步。");
            stamps[Vale]=new(Vale,central.Fetched.ToUnixTimeSeconds(),1,central.Orders.Count);
        }
        return stamps;
    }

    static Dictionary<int,List<OrderLevel>> CentralLevels(RegionalBook central,bool buy,IEnumerable<int>? types)
    {
        var ids=types?.ToHashSet();
        return central.Orders.Where(x=>x.is_buy_order==buy && (ids==null || ids.Contains(x.type_id)))
            .GroupBy(x=>x.type_id).ToDictionary(g=>g.Key,g=>g.OrderBy(x=>buy?-x.price:x.price)
                .ThenBy(x=>x.min_volume).ThenBy(x=>x.order_id)
                .Select(x=>new OrderLevel((double)x.price,x.volume_remain,Math.Max(1,x.min_volume))).ToList());
    }

    public TradeScanResult Scan(int originRegion, int destinationRegion, TradeParams p, string query = "", CancellationToken cancel = default,RegionalBook? central=null, bool replayExpiredOrders=false)
    {
        cancel.ThrowIfCancellationRequested();
        Validate(p);
        static bool IsHub(int region)=>region==Vale || AppConfig.Hubs.ContainsKey(region);
        if (originRegion == destinationRegion || !IsHub(originRegion) || !IsHub(destinationRegion))
            throw new ArgumentException("请选择两个不同的贸易中心。");

        var stamps = RouteStamps(originRegion,destinationRegion,central);
        if (!stamps.TryGetValue(originRegion, out var a) || !stamps.TryGetValue(destinationRegion, out var b) ||
            a.OrderCount<=0 || b.OrderCount<=0 || a.OrderCount!=a.StoredOrderCount || b.OrderCount!=b.StoredOrderCount)
            return new TradeScanResult([], "缺少完整空间站订单，请先点击「同步整条路线」。", false);

        var stamp = Math.Min(a.StampUnix,b.StampUnix);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (stamp <= 0 || Math.Max(a.StampUnix,b.StampUnix) > now)
            return new TradeScanResult([], "快照时间戳异常（未来时间或无效），请校正系统时间并重新同步。", true);

        long validUntil=Math.Min(a.StampUnix+MarketFreshness.CurrentSeconds(originRegion),
            b.StampUnix+MarketFreshness.CurrentSeconds(destinationRegion));
        bool synchronized=Math.Abs(a.StampUnix-b.StampUnix)<=300;
        var stale = now>validUntil;
        if (stale && !p.AllowStale && !replayExpiredOrders)
            return new TradeScanResult([], "报价已过期（吉他 10 分钟，其他星域 30 分钟），请重新同步路线或勾选「允许过期回放」。", true);
        var legacyListing = p.ListingMode && p.LegacyListingCompatibility;

        var items = _db.LoadActiveMarketItems(originRegion, destinationRegion);
        var q = (query ?? "").Trim();
        if (q.Length>0)
        {
            items=items.Where(x=>$"{x.Key} {x.Value.NameZh} {x.Value.NameEn} {x.Value.GroupName}"
                .Contains(q,StringComparison.OrdinalIgnoreCase)).ToDictionary();
            if(items.Count==0)return new([], "命中 0 项", stale);
        }
        cancel.ThrowIfCancellationRequested();
        var ids=q.Length>0 ? items.Keys : null;
        var askBook = originRegion==Vale?CentralLevels(central!,false,ids):_db.LoadOrderBookByType(originRegion,false,ids,cancel);
        var bidBook = destinationRegion==Vale?CentralLevels(central!,!p.ListingMode,ids):_db.LoadOrderBookByType(destinationRegion,!p.ListingMode,ids,cancel);
        var hist = _db.LoadRecent30DayHistory(destinationRegion,true,out var historyFreshness,
            askBook.Keys.Where(bidBook.ContainsKey));
        var latest=_db.GetHubStamps();
        if((originRegion!=Vale && latest.GetValueOrDefault(originRegion)!=a.StampUnix) ||
           (destinationRegion!=Vale && latest.GetValueOrDefault(destinationRegion)!=b.StampUnix))
            return new([], "扫描期间盘口已更新，请重新扫描。",true);
        var stats = new Dictionary<string, int>();
        void Inc(string k) => stats[k] = stats.TryGetValue(k, out var c) ? c + 1 : 1;

        var results = new List<TradeOpportunity>();
        var previews = new List<TradeOpportunity>();
        var pending = new List<(int TypeId, int Orders)>();

        foreach (var (tid, item) in items)
        {
            cancel.ThrowIfCancellationRequested();
            if (!askBook.TryGetValue(tid, out var asks) || asks.Count == 0)
            {
                Inc("缺起点卖单");
                continue;
            }
            if (!bidBook.TryGetValue(tid, out var rawBids) || rawBids.Count == 0)
            {
                Inc("缺目的报价");
                continue;
            }
            if (item.EffectiveVolume <= 0)
            {
                Inc("缺体积");
                continue;
            }

            var hasHist = hist.TryGetValue(tid, out var h);
            bool known=historyFreshness!.TryGetValue(tid,out var source) && source.Fetched>0 &&
                source.Fetched<=now && source.Expires>source.Fetched;
            bool current=known && source.Expires>now;
            double? daily = hasHist ? h.DailyVolume : current ? 0 : null;
            double? avg30 = hasHist ? h.WeightedAvg : null;

            IReadOnlyList<OrderLevel> effectiveBids = rawBids;
            long legacyMonthly = 0;
            bool preview = false;
            if (p.ListingMode)
            {
                int capQty;
                // Backfill every quoted item on the selected route, independent of profit and loading filters.
                if (!current) pending.Add((tid,rawBids.Count));
                if (!known || source.Expires<=now && !p.AllowStale)
                {
                    // A sell order provides a price, never proof of demand.
                    preview = true;
                    daily = avg30 = null;
                    capQty = 1;
                }
                else if (legacyListing)
                {
                    // The old workbench integrated only integer SUM(volume) over its 30-day window.
                    legacyMonthly = daily.HasValue ? (long)Math.Round(daily.Value * 30.0, MidpointRounding.AwayFromZero) : 0;
                    if (legacyMonthly < 30 || !avg30.HasValue || avg30.Value <= 0)
                    {
                        Inc("缺日均成交");
                        continue;
                    }
                    var legacyCap = decimal.Floor((decimal)legacyMonthly * p.ListingPlanDays * (decimal)p.ListingVolumeSharePercent / 3000m);
                    if (legacyCap < 1)
                    {
                        Inc("挂单容量不足");
                        continue;
                    }
                    capQty = legacyCap > int.MaxValue ? int.MaxValue : (int)legacyCap;
                }
                else
                {
                    if (!daily.HasValue || daily.Value < 1)
                    {
                        Inc("缺日均成交");
                        continue;
                    }
                    var capDays = p.MaxSellDays > 0 ? Math.Min(30, p.MaxSellDays) : 30;
                    capQty = (int)Math.Min(int.MaxValue, Math.Floor(daily.Value * capDays));
                    if (capQty <= 0)
                    {
                        Inc("挂单容量不足");
                        continue;
                    }
                }
                effectiveBids = [new OrderLevel(rawBids[0].Price, capQty, 1)];
            }

            var matched = MatchPrefix(asks, effectiveBids, item.EffectiveVolume, p);
            if (matched is null)
            {
                Inc(asks[0].Price >= effectiveBids[0].Price ? "价差不足" : "费用或数量限制");
                continue;
            }

            if (matched.RoiPercent < p.MinRoiPercent || matched.ProfitPerM3 < p.MinDensity ||
                !legacyListing && rawBids.Count < p.MinOrders)
            {
                Inc("筛选排除");
                continue;
            }
            // Instant trades need history only after a profitable match, before volume and age filters.
            if (!p.ListingMode && !current && matched.NetProfit>=p.MinProfit)
                pending.Add((tid,rawBids.Count));
            if (preview)
            {
                if (legacyListing || p.MinDailyVolume > 0 || p.MaxSellDays > 0 || matched.NetProfit < p.MinProfit)
                {
                    Inc("待核验成交历史");
                    continue;
                }
            }
            double? estDays = legacyListing
                ? matched.Quantity * 3000.0 / legacyMonthly / p.ListingVolumeSharePercent
                : daily.HasValue && daily.Value > 0 ? matched.Quantity / daily.Value : null;
            var abnormal = avg30.HasValue && avg30.Value > 0 && (matched.AvgBid / avg30.Value < 0.5 || matched.AvgBid / avg30.Value > 2.0);

            if (matched.NetProfit < p.MinProfit ||
                (!legacyListing && (daily ?? 0) < p.MinDailyVolume) ||
                (!legacyListing && p.MaxSellDays > 0 && (!estDays.HasValue || estDays.Value > p.MaxSellDays)) ||
                (abnormal && (!p.AllowAbnormalPrice || legacyListing)))
            {
                Inc("筛选排除");
                continue;
            }

            var notes = new List<string>();
            long itemValidUntil=validUntil;
            if(preview) notes.Add("单件试算·待核验");
            else if(p.ListingMode)
            {
                // Quote deadlines are inclusive, the history expiry is the first invalid second.
                itemValidUntil=Math.Min(validUntil,historyFreshness![tid].Expires-1);
                if(!legacyListing && historyFreshness[tid].Expires<=now)notes.Add("历史过期·仅回放");
                notes.Add("挂单估算");
            }
            if (!synchronized) notes.Add("两站不同步");
            if (stale && !legacyListing) notes.Add("过期");
            if (abnormal && !legacyListing) notes.Add("异常价");
            if (!p.ListingMode)
            {
                if (!daily.HasValue) notes.Add("缺历史");
                else if (!current) notes.Add(known ? "历史过期" : "历史未核验");
                else if (daily==0) notes.Add("近30天无成交");
            }

            (preview ? previews : results).Add(new TradeOpportunity(
                tid,
                item.DisplayName,
                item.GroupName,
                item.EffectiveVolume,
                matched.Quantity,
                matched.AvgAsk,
                matched.AvgBid,
                matched.TotalCost,
                matched.NetProfit,
                matched.RoiPercent,
                matched.ProfitPerM3,
                matched.TotalVolume,
                daily,
                estDays,
                rawBids.Count,
                stamp,
                string.Join(" · ", notes),
                p.ListingMode,
                asks,
                effectiveBids) {ValidUntilUnix=itemValidUntil,Synchronized=synchronized,IsListingPreview=preview});
        }

        results.Sort((x,y)=>x.NetProfit==y.NetProfit ? x.TypeId.CompareTo(y.TypeId) : y.NetProfit.CompareTo(x.NetProfit));
        previews.Sort((x,y)=>x.OrderCount==y.OrderCount ? x.TypeId.CompareTo(y.TypeId) : y.OrderCount.CompareTo(x.OrderCount));
        var summary = $"命中 {results.Count:N0} 项" +
                      (previews.Count>0 ? $" · 单件试算 {previews.Count:N0} 项（缺有效历史，不装货）" : "") +
                      (stats.Count > 0 ? " | " + string.Join(" · ", stats.Select(kv => $"{kv.Key} {kv.Value:N0}")) : "");
        if (stale) summary+=" · 已过期，仅供回放";
        else if(legacyListing && results.Any(r=>r.ValidUntilUnix<now))summary+=" · 含过期历史，仅供回放，相关行不装货";
        if (!synchronized) summary+=" · 采集相差超过 5 分钟，暂停装货";
        if (legacyListing)
            summary += $" | 旧工作台挂单口径：计划 {p.ListingPlanDays} 天，预计占星域成交量 {p.ListingVolumeSharePercent:0.##}%";
        return new TradeScanResult(results, summary, stale)
        {
            ListingPreviews=previews,
            PendingListingHistory=pending.OrderByDescending(x=>x.Orders).ThenBy(x=>x.TypeId).Select(x=>x.TypeId).ToArray()
        };
    }

    public static IReadOnlyList<ManifestItem> BuildManifest(
        IReadOnlyList<TradeOpportunity> candidates,
        TradeParams p,
        ManifestStrategy strategy)
    {
        if (strategy == ManifestStrategy.MarginalDensityFirst) return BuildMarginalManifest(candidates, p);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ordered = strategy switch
        {
            ManifestStrategy.ProfitFirst => candidates.OrderByDescending(c => c.NetProfit).ThenBy(c => c.TypeId),
            ManifestStrategy.CargoDensityFirst => candidates.OrderByDescending(c => c.ProfitPerM3).ThenBy(c => c.TypeId),
            ManifestStrategy.RoiFirst => candidates.OrderByDescending(c => c.RoiPercent).ThenBy(c => c.TypeId),
            ManifestStrategy.SafeLiquidityFirst => candidates.OrderByDescending(c => c.DailyVolume ?? 0).ThenBy(c => c.TypeId),
            _ => candidates.OrderByDescending(c => c.NetProfit)
        };

        var remainingCash = p.Cash;
        var remainingCargo = p.Cargo;
        var manifest = new List<ManifestItem>();

        foreach (var c in ordered)
        {
            if (!c.CanLoad(now)) continue;
            if (strategy == ManifestStrategy.SafeLiquidityFirst && (!c.DailyVolume.HasValue || c.OrderCount < 2))
                continue;

            var sliceParams = p with { Cash = remainingCash, Cargo = remainingCargo, ListingMode = c.ListingMode };
            var take = MatchPrefix(c.Asks, c.Bids, c.UnitVolume, sliceParams);
            if (take is null) continue;
            if (take.NetProfit < p.MinProfit || take.RoiPercent < p.MinRoiPercent || take.ProfitPerM3 < p.MinDensity)
                continue;

            remainingCash -= take.TotalCost;
            remainingCargo -= take.TotalVolume;
            manifest.Add(new ManifestItem(
                c.TypeId, c.Name, take.Quantity, take.AvgAsk, take.AvgBid,
                take.TotalCost, take.NetProfit, take.RoiPercent, take.ProfitPerM3, take.TotalVolume));

            if (remainingCash <= 0 || remainingCargo <= 0) break;
        }

        return manifest;
    }

    static IReadOnlyList<ManifestItem> BuildMarginalManifest(IReadOnlyList<TradeOpportunity> candidates,TradeParams p)
    {
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var loaded=new Dictionary<int,(TradeOpportunity Candidate,MatchResult Match)>();
        var queue=new PriorityQueue<(TradeOpportunity Candidate,MatchResult Match),(double Priority,int TypeId)>();
        foreach(var c in candidates)
        {
            if(c.ListingMode || !c.CanLoad(now))continue;
            var first=MatchPrefix(c.Asks,c.Bids,c.UnitVolume,p,0);
            if(first is null || !MeetsMarginalThreshold(first,p))continue;
            queue.Enqueue((c,first),(-(first.NetProfit/first.TotalVolume),c.TypeId));
        }
        double remainingCash=p.Cash,remainingCargo=p.Cargo;
        while(remainingCash>0 && remainingCargo>0 && queue.TryDequeue(out var row,out _))
        {
            int id=row.Candidate.TypeId;
            MatchResult? prior=loaded.TryGetValue(id,out var held)?held.Match:null;
            double cash=remainingCash+(prior?.TotalCost??0),room=remainingCargo+(prior?.TotalVolume??0);
            if(row.Match.TotalCost<=cash && row.Match.TotalVolume<=room)
            {
                loaded[id]=row;
                prior=row.Match;
                remainingCash=cash-row.Match.TotalCost;
                remainingCargo=room-row.Match.TotalVolume;
                if(remainingCash<=0 || remainingCargo<=0)break;
            }
            int priorQuantity=prior?.Quantity??0;
            double priorNet=prior?.NetProfit??0,priorSpace=prior?.TotalVolume??0;
            var next=MatchPrefix(row.Candidate.Asks,row.Candidate.Bids,row.Candidate.UnitVolume,
                p with {Cash=cash,Cargo=room,ListingMode=false},priorQuantity);
            if(next is null || next.Quantity<=priorQuantity || next.NetProfit<=priorNet || !MeetsMarginalThreshold(next,p))continue;
            double gain=(next.NetProfit-priorNet)/(next.TotalVolume-priorSpace);
            queue.Enqueue((row.Candidate,next),(-gain,id));
        }
        return loaded.Values.Select(x=>new ManifestItem(
            x.Candidate.TypeId,x.Candidate.Name,x.Match.Quantity,x.Match.AvgAsk,x.Match.AvgBid,
            x.Match.TotalCost,x.Match.NetProfit,x.Match.RoiPercent,x.Match.ProfitPerM3,x.Match.TotalVolume)).ToList();
    }

    static bool MeetsMarginalThreshold(MatchResult result,TradeParams p)=>
        result.NetProfit>=p.MinProfit && result.RoiPercent>=p.MinRoiPercent && result.ProfitPerM3>=p.MinDensity;

    public static IReadOnlyList<OrderDepthRow> BuildOrderDepth(IReadOnlyList<OrderLevel> levels)
    {
        var merged = new List<(double Price, long Qty, long MinVol, int Orders)>();
        foreach (var l in levels)
        {
            var effectiveMinimum = Math.Min(l.Remaining, l.MinVolume);
            if (merged.Count > 0 && Math.Abs(merged[^1].Price - l.Price) < 1e-9)
            {
                var last = merged[^1];
                merged[^1] = (last.Price, last.Qty + l.Remaining, Math.Min(last.MinVol, effectiveMinimum), last.Orders + 1);
            }
            else
            {
                merged.Add((l.Price, l.Remaining, effectiveMinimum, 1));
            }
        }

        var rows = new List<OrderDepthRow>(merged.Count);
        long cumQty = 0;
        double cumVal = 0;
        foreach (var (price, qty, minVol, orders) in merged)
        {
            cumQty += qty;
            cumVal += price * qty;
            rows.Add(new OrderDepthRow(price, qty, minVol, cumQty, cumVal, cumQty > 0 ? cumVal / cumQty : 0, orders));
        }
        return rows;
    }

    public MarketDepthSnapshot ReadMarketDepth(int typeId,int originRegion,int destinationRegion,DateTimeOffset? at=null,RegionalBook? central=null)
    {
        var now=at?.ToUnixTimeSeconds()??DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sync=RouteStamps(originRegion,destinationRegion,central);
        var stamps=new List<long>();
        MarketDepthStation Station(int region)
        {
            var name=region==Vale?ValeHub.Name:AppConfig.Hubs.TryGetValue(region,out var hub)?hub.Name:region.ToString();
            if(!sync.TryGetValue(region,out var info) || info.OrderCount<=0 || info.StoredOrderCount!=info.OrderCount)
                return new(region,name,MarketDepthStatus.Missing,0,[],[]);
            if(info.StampUnix<=0 || info.StampUnix>now)
                return new(region,name,MarketDepthStatus.InvalidTime,info.StampUnix,[],[]);
            stamps.Add(info.StampUnix);
            IReadOnlyList<OrderLevel> Levels(bool buy)=>region==Vale
                ? CentralLevels(central!,buy,[typeId]).GetValueOrDefault(typeId)??[]
                : _db.GetTypeOrders(region,typeId,buy);
            var asks=BuildOrderDepth(Levels(false));
            var bids=BuildOrderDepth(Levels(true));
            return new(region,name,now-info.StampUnix>MarketFreshness.CurrentSeconds(region)?MarketDepthStatus.Expired:MarketDepthStatus.Available,info.StampUnix,asks,bids);
        }
        var from=Station(originRegion);var to=Station(destinationRegion);
        var risk=stamps.Count<2?"快照缺失或订单数不符，请同步":stamps.Max()-stamps.Min()>300?"两站采集相差超过 5 分钟":"";
        double? outbound=from.Asks.Count>0 && to.Bids.Count>0?to.Bids[0].Price-from.Asks[0].Price:null;
        double? returning=to.Asks.Count>0 && from.Bids.Count>0?from.Bids[0].Price-to.Asks[0].Price:null;
        return new(typeId,from,to,outbound,returning,risk);
    }

    public IReadOnlyList<RegionalHistoryRow> CompareRegionalHistory(int typeId,int days,DateTimeOffset? at=null)
    {
        if(days<=0)throw new ArgumentOutOfRangeException(nameof(days),"历史比较天数必须大于零。");
        var now=at??DateTimeOffset.UtcNow;
        var today=DateOnly.FromDateTime(now.UtcDateTime);
        var cutoff=today.AddDays(-days);
        var rows=new List<RegionalHistoryRow>();
        foreach(var hub in MarketSyncService.HistoryHubs(typeId))
        {
            if(_db.RegionalHistory(hub.RegionId,typeId,cutoff,today) is not {} provenance)
            {
                rows.Add(new(hub.RegionId,hub.ShortName,hub.Name,days,null,null,null,RegionalHistoryState.NotCached));
                continue;
            }
            if(provenance.Fetched<=0 || provenance.Fetched>now.ToUnixTimeSeconds() || provenance.Expires<=provenance.Fetched)
            {
                rows.Add(new(hub.RegionId,hub.ShortName,hub.Name,days,null,null,null,RegionalHistoryState.InvalidTime));
                continue;
            }
            var state=provenance.Expires<=now.ToUnixTimeSeconds()?RegionalHistoryState.Expired:provenance.Average.HasValue?RegionalHistoryState.Available:RegionalHistoryState.NoTrades;
            rows.Add(new(hub.RegionId,hub.ShortName,hub.Name,days,provenance.Volume,provenance.Average,provenance.Fetched,state));
        }
        return rows;
    }

    public static IReadOnlyList<HistoryPeriodSummary> SummarizeHistory(IReadOnlyList<MarketHistoryRow> rows)
    {
        int[] windows = [7, 30, 90];
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var result = new List<HistoryPeriodSummary>(windows.Length);

        foreach (var days in windows)
        {
            var cutoff = today.AddDays(-days);
            int recorded=0;
            long vol = 0;
            double valueSum = 0;
            foreach (var r in rows)
            {
                if (DateOnly.TryParse(r.Date, out var d) && d >= cutoff && d < today)
                {
                    recorded++;
                    vol += r.Volume;
                    valueSum += r.Volume * r.Average;
                }
            }
            if(recorded>0)result.Add(new HistoryPeriodSummary(days,vol,vol/(double)recorded,vol>0 ? valueSum/vol : 0,recorded));
        }
        return result;
    }

    public static string FormatMultibuy(IEnumerable<ManifestItem> items)
    {
        var sb = new StringBuilder();
        foreach (var item in items)
            sb.AppendLine($"{item.Name} {item.Quantity}");
        return sb.ToString().TrimEnd();
    }
}
