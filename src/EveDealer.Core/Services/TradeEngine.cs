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

    public TradeScanResult Scan(int originRegion, int destinationRegion, TradeParams p, string query = "", CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        Validate(p);
        if (originRegion == destinationRegion || !AppConfig.Hubs.ContainsKey(originRegion) || !AppConfig.Hubs.ContainsKey(destinationRegion))
            throw new ArgumentException("请选择两个不同的贸易中心。");

        var stamps = _db.GetHubSyncInfos();
        if (!stamps.TryGetValue(originRegion, out var a) || !stamps.TryGetValue(destinationRegion, out var b) ||
            a.OrderCount<=0 || b.OrderCount<=0 || a.OrderCount!=a.StoredOrderCount || b.OrderCount!=b.StoredOrderCount)
            return new TradeScanResult([], "缺少完整空间站订单，请先点击「同步当前路线」。", false);

        var stamp = Math.Min(a.StampUnix,b.StampUnix);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (stamp <= 0 || Math.Max(a.StampUnix,b.StampUnix) > now)
            return new TradeScanResult([], "快照时间戳异常（未来时间或无效），请校正系统时间并重新同步。", true);

        long validUntil=Math.Min(a.StampUnix+MarketFreshness.CurrentSeconds(originRegion),
            b.StampUnix+MarketFreshness.CurrentSeconds(destinationRegion));
        bool synchronized=Math.Abs(a.StampUnix-b.StampUnix)<=300;
        var stale = now>validUntil;
        if (stale && !p.AllowStale)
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
        var askBook = _db.LoadOrderBookByType(originRegion,false,ids,cancel);
        var bidBook = _db.LoadOrderBookByType(destinationRegion,!p.ListingMode,ids,cancel);
        var hist = _db.LoadRecent30DayHistory(destinationRegion);
        var historyFreshness = p.ListingMode ? _db.LoadMarketHistoryFreshness(destinationRegion) : null;
        var latest=_db.GetHubStamps();
        if(latest.GetValueOrDefault(originRegion)!=a.StampUnix || latest.GetValueOrDefault(destinationRegion)!=b.StampUnix)
            return new([], "扫描期间盘口已更新，请重新扫描。",true);
        var stats = new Dictionary<string, int>();
        void Inc(string k) => stats[k] = stats.TryGetValue(k, out var c) ? c + 1 : 1;

        var results = new List<TradeOpportunity>();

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
            double? daily = hasHist ? h.DailyVolume : null;
            double? avg30 = hasHist ? h.WeightedAvg : null;

            IReadOnlyList<OrderLevel> effectiveBids = rawBids;
            long legacyMonthly = 0;
            if (p.ListingMode)
            {
                int capQty;
                if (!legacyListing)
                {
                    bool known=historyFreshness!.TryGetValue(tid,out var source) && source.Fetched>0 &&
                        source.Fetched<=now && source.Expires>source.Fetched;
                    if(!known || source.Expires<=now && !p.AllowStale)
                    {
                        Inc("挂单成交历史缺失或过期");
                        continue;
                    }
                }
                if (legacyListing)
                {
                    if (!historyFreshness!.TryGetValue(tid, out var provenance))
                    {
                        Inc("成交历史未核验");
                        continue;
                    }
                    var validProvenance = provenance.Fetched > 0 && provenance.Fetched <= now && provenance.Expires > provenance.Fetched;
                    if (!validProvenance || provenance.Expires <= now && !p.AllowStale)
                    {
                        Inc(provenance.Expires <= now && validProvenance ? "成交历史过期" : "成交历史时间异常");
                        continue;
                    }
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

            double? estDays = legacyListing
                ? matched.Quantity * 3000.0 / legacyMonthly / p.ListingVolumeSharePercent
                : daily.HasValue && daily.Value > 0 ? matched.Quantity / daily.Value : null;
            var abnormal = avg30.HasValue && avg30.Value > 0 && (matched.AvgBid / avg30.Value < 0.5 || matched.AvgBid / avg30.Value > 2.0);

            if (matched.NetProfit < p.MinProfit ||
                matched.RoiPercent < p.MinRoiPercent ||
                matched.ProfitPerM3 < p.MinDensity ||
                (!legacyListing && (daily ?? 0) < p.MinDailyVolume) ||
                (!legacyListing && rawBids.Count < p.MinOrders) ||
                (!legacyListing && p.MaxSellDays > 0 && (!estDays.HasValue || estDays.Value > p.MaxSellDays)) ||
                (abnormal && (!p.AllowAbnormalPrice || legacyListing)))
            {
                Inc("筛选排除");
                continue;
            }

            var notes = new List<string>();
            long itemValidUntil=validUntil;
            if(p.ListingMode)
            {
                itemValidUntil=Math.Min(validUntil,historyFreshness![tid].Expires);
                if(!legacyListing && itemValidUntil<=now)notes.Add("历史过期·仅回放");
            }
            if (p.ListingMode) notes.Add("挂单估算");
            if (!synchronized) notes.Add("两站不同步");
            if (stale && !legacyListing) notes.Add("过期");
            if (abnormal && !legacyListing) notes.Add("异常价");
            if (!daily.HasValue && !legacyListing) notes.Add("缺历史");

            results.Add(new TradeOpportunity(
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
                effectiveBids) {ValidUntilUnix=itemValidUntil,Synchronized=synchronized});
        }

        results.Sort((x,y)=>x.NetProfit==y.NetProfit ? x.TypeId.CompareTo(y.TypeId) : y.NetProfit.CompareTo(x.NetProfit));
        var summary = $"命中 {results.Count:N0} 项" +
                      (stats.Count > 0 ? " | " + string.Join(" · ", stats.Select(kv => $"{kv.Key} {kv.Value:N0}")) : "");
        if (stale) summary+=" · 已过期，仅供回放";
        if (!synchronized) summary+=" · 采集相差超过 5 分钟，暂停装货";
        if (legacyListing)
            summary += $" | 旧工作台挂单口径：计划 {p.ListingPlanDays} 天，预计占星域成交量 {p.ListingVolumeSharePercent:0.##}%";
        return new TradeScanResult(results, summary, stale);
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

    public MarketDepthSnapshot ReadMarketDepth(int typeId,int originRegion,int destinationRegion,DateTimeOffset? at=null)
    {
        var now=at?.ToUnixTimeSeconds()??DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sync=_db.GetHubSyncInfos();
        var stamps=new List<long>();
        MarketDepthStation Station(int region)
        {
            var name=AppConfig.Hubs.TryGetValue(region,out var hub)?hub.Name:region.ToString();
            if(!sync.TryGetValue(region,out var info) || info.OrderCount<=0 || info.StoredOrderCount!=info.OrderCount)
                return new(region,name,MarketDepthStatus.Missing,0,[],[]);
            if(info.StampUnix<=0 || info.StampUnix>now)
                return new(region,name,MarketDepthStatus.InvalidTime,info.StampUnix,[],[]);
            stamps.Add(info.StampUnix);
            var asks=BuildOrderDepth(_db.GetTypeOrders(region,typeId,false));
            var bids=BuildOrderDepth(_db.GetTypeOrders(region,typeId,true));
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
            var freshness=_db.LoadMarketHistoryFreshness(hub.RegionId);
            if(!freshness.TryGetValue(typeId,out var provenance))
            {
                rows.Add(new(hub.RegionId,hub.ShortName,hub.Name,days,null,null,null,RegionalHistoryState.NotCached));
                continue;
            }
            if(provenance.Fetched>now.ToUnixTimeSeconds() || provenance.Expires<provenance.Fetched)
            {
                rows.Add(new(hub.RegionId,hub.ShortName,hub.Name,days,null,null,null,RegionalHistoryState.InvalidTime));
                continue;
            }
            long volume=0;double value=0;
            foreach(var r in _db.GetTypeHistory(hub.RegionId,typeId))
            {
                if(!DateOnly.TryParse(r.Date,out var date) || date>=today || date<cutoff)continue;
                volume+=r.Volume;value+=r.Volume*r.Average;
            }
            double? average=volume>0?value/volume:null;
            var state=provenance.Expires<=now.ToUnixTimeSeconds()?RegionalHistoryState.Expired:average.HasValue?RegionalHistoryState.Available:RegionalHistoryState.NoTrades;
            rows.Add(new(hub.RegionId,hub.ShortName,hub.Name,days,volume,average,provenance.Fetched,state));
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
