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

    public static MatchResult? Match(
        IReadOnlyList<OrderLevel> asks,
        IReadOnlyList<OrderLevel> bids,
        double unitVolume,
        TradeParams p)
    {
        if (asks.Count == 0 || bids.Count == 0 || unitVolume <= 0 || !double.IsFinite(unitVolume))
            return null;

        var slip = p.SlippagePercent / 100.0;
        var fees = (p.SalesTaxPercent + (p.ListingMode ? p.BrokerFeePercent : 0.0)) / 100.0;
        var cash = p.Cash;
        var room = (int)Math.Floor(p.Cargo / unitVolume);
        if (room <= 0 || cash <= 0) return null;

        var i = 0;
        var remaining = asks[0].Remaining;
        var fills = new List<FillSlice>();

        foreach (var bidLevel in bids)
        {
            var startI = i;
            var startRem = remaining;
            var startCash = cash;
            var startRoom = room;
            var startFillPos = fills.Count;

            var need = bidLevel.Remaining;
            var targetMin = Math.Min(need, bidLevel.MinVolume);

            while (need > 0 && room > 0 && i < asks.Count)
            {
                var ask = asks[i];
                var unitCost = ask.Price * (1.0 + slip) + unitVolume * p.FreightPerM3;
                if (unitCost <= 0) break;
                var unitMargin = bidLevel.Price * (1.0 - slip) * (1.0 - fees) - unitCost;
                var affordable = (int)Math.Floor(cash / unitCost);
                var n = Math.Min(Math.Min(remaining, need), Math.Min(room, affordable));

                if (n < Math.Min(remaining, ask.MinVolume) || unitMargin <= 0 || n <= 0)
                    break;

                cash -= n * unitCost;
                room -= n;
                remaining -= n;
                need -= n;
                fills.Add(new FillSlice(n, unitCost, unitMargin, ask.Price, bidLevel.Price));

                if (remaining == 0)
                {
                    i++;
                    if (i < asks.Count)
                        remaining = asks[i].Remaining;
                }
            }

            var filledThisBid = 0;
            for (var k = startFillPos; k < fills.Count; k++)
                filledThisBid += fills[k].Quantity;

            if (filledThisBid < targetMin)
            {
                i = startI;
                remaining = startRem;
                cash = startCash;
                room = startRoom;
                fills.RemoveRange(startFillPos, fills.Count - startFillPos);
            }

            if (room <= 0 || i >= asks.Count)
                break;
        }

        if (fills.Count == 0)
            return null;

        var totalQty = 0;
        double totalCost = 0, totalNet = 0, totalBuy = 0, totalSell = 0;
        foreach (var f in fills)
        {
            totalQty += f.Quantity;
            totalCost += f.Quantity * f.UnitCost;
            totalNet += f.Quantity * f.UnitMargin;
            totalBuy += f.Quantity * f.AskPrice;
            totalSell += f.Quantity * f.BidPrice;
        }

        if (totalQty <= 0 || totalCost <= 0)
            return null;

        var totalSpace = totalQty * unitVolume;
        return new MatchResult(
            totalQty,
            totalBuy / totalQty,
            totalSell / totalQty,
            totalCost,
            totalNet,
            100.0 * totalNet / totalCost,
            totalNet / totalSpace,
            totalSpace,
            fills);
    }

    public TradeScanResult Scan(int originRegion, int destinationRegion, TradeParams p, string query = "", CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        Validate(p);
        if (originRegion == destinationRegion || !AppConfig.Hubs.ContainsKey(originRegion) || !AppConfig.Hubs.ContainsKey(destinationRegion))
            throw new ArgumentException("请选择两个不同的贸易中心。");

        var stamps = _db.GetHubStamps();
        if (!stamps.TryGetValue(originRegion, out var sA) || !stamps.TryGetValue(destinationRegion, out var sB))
            return new TradeScanResult([], "缺少完整空间站订单，请先点击「同步当前路线」。", false);

        var stamp = Math.Min(sA, sB);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (stamp <= 0 || stamp > now + 300)
            return new TradeScanResult([], "快照时间戳异常（未来时间或无效），请校正系统时间并重新同步。", true);

        var stale = now - stamp > 900;
        if (stale && !p.AllowStale)
            return new TradeScanResult([], "报价超过 15 分钟，请重新同步路线或勾选「允许过期回放」。", true);
        var legacyListing = p.ListingMode && p.LegacyListingCompatibility;

        var askBook = _db.LoadOrderBookByType(originRegion, isBuy: false);
        var bidBook = _db.LoadOrderBookByType(destinationRegion, isBuy: !p.ListingMode);
        var hist = _db.LoadRecent30DayHistory(destinationRegion);
        var historyFreshness = legacyListing ? _db.LoadMarketHistoryFreshness(destinationRegion) : null;
        var items = _db.LoadActiveMarketItems(originRegion, destinationRegion);

        var stats = new Dictionary<string, int>();
        void Inc(string k) => stats[k] = stats.TryGetValue(k, out var c) ? c + 1 : 1;

        var q = (query ?? "").Trim();
        var results = new List<TradeOpportunity>();

        foreach (var (tid, item) in items)
        {
            cancel.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(q))
            {
                var hay = $"{tid} {item.NameZh} {item.NameEn} {item.GroupName}";
                if (!hay.Contains(q, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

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
                    capQty = (int)Math.Floor(daily.Value * capDays);
                    if (capQty <= 0)
                    {
                        Inc("挂单容量不足");
                        continue;
                    }
                }
                effectiveBids = [new OrderLevel(rawBids[0].Price, capQty, 1)];
            }

            var matched = Match(asks, effectiveBids, item.EffectiveVolume, p);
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
            if (p.ListingMode) notes.Add("挂单估算");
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
                effectiveBids));
        }

        results.Sort((x, y) => y.NetProfit.CompareTo(x.NetProfit));
        var summary = $"命中 {results.Count:N0} 项" +
                      (stats.Count > 0 ? " | " + string.Join(" · ", stats.Select(kv => $"{kv.Key} {kv.Value:N0}")) : "");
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
            if (!p.AllowStale && now - c.SnapshotStampUnix > 900) continue;
            if (c.Note.Contains("异常价", StringComparison.Ordinal)) continue;
            if (strategy == ManifestStrategy.SafeLiquidityFirst && (!c.DailyVolume.HasValue || c.OrderCount < 2))
                continue;

            var sliceParams = p with { Cash = remainingCash, Cargo = remainingCargo, ListingMode = c.ListingMode };
            var take = Match(c.Asks, c.Bids, c.UnitVolume, sliceParams);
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
            if(c.ListingMode || now-c.SnapshotStampUnix>900 || c.Note.Contains("异常价",StringComparison.Ordinal))continue;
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

    // Marginal loading requotes a growing prefix; afterQuantity<=0 returns the first bid-qualified prefix, -1 the full match.
    static MatchResult? MatchPrefix(IReadOnlyList<OrderLevel> asks,IReadOnlyList<OrderLevel> bids,double unitVolume,TradeParams p,int afterQuantity)
    {
        if(asks.Count==0 || bids.Count==0 || unitVolume<=0 || !double.IsFinite(unitVolume))return null;
        double slip=p.SlippagePercent/100.0,tax=p.SalesTaxPercent/100.0;
        double room=Math.Floor(p.Cargo/unitVolume);
        if(room<=0 || p.Cash<=0)return null;
        double cost=0,net=0,purchases=0,sales=0;
        long quantity=0,left=asks[0].Remaining;
        int i=0;
        foreach(var bid in bids)
        {
            var before=(i,left,quantity,cost,net,purchases,sales);
            long need=bid.Remaining;
            while(need>0 && room>quantity && i<asks.Count)
            {
                var ask=asks[i];
                double unit=ask.Price*(1+slip)+unitVolume*p.FreightPerM3;
                double gain=bid.Price*(1-slip)*(1-tax)-unit;
                if(gain<=0)break;
                double paid=Math.Min(Math.Floor((p.Cash-cost)/unit),room-quantity);
                long n=(long)Math.Min(Math.Min(need,left),(long)Math.Min(paid,long.MaxValue));
                if(n<=0 || n<Math.Min(left,ask.MinVolume))break;
                quantity+=n;need-=n;cost+=n*unit;net+=n*gain;purchases+=n*ask.Price;sales+=n*bid.Price;left-=n;
                if(left==0 && ++i<asks.Count)left=asks[i].Remaining;
                if(afterQuantity>=0 && quantity>afterQuantity && quantity-before.quantity>=Math.Min(bid.Remaining,bid.MinVolume) && net>=p.MinProfit)
                    return Result();
            }
            if(quantity-before.quantity<Math.Min(bid.Remaining,bid.MinVolume))
                (i,left,quantity,cost,net,purchases,sales)=before;
            if(room<=quantity || i==asks.Count)break;
        }
        return quantity==0?null:Result();
        MatchResult Result()
        {
            double space=quantity*unitVolume;
            return new((int)quantity,purchases/quantity,sales/quantity,cost,net,net/cost*100.0,net/space,space,[]);
        }
    }

    public static IReadOnlyList<OrderDepthRow> BuildOrderDepth(IReadOnlyList<OrderLevel> levels)
    {
        var merged = new List<(double Price, long Qty, int MinVol, int Orders)>();
        foreach (var l in levels)
        {
            var effectiveMinimum = (int)Math.Min(l.Remaining, l.MinVolume);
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
            return new(region,name,now-info.StampUnix>900?MarketDepthStatus.Expired:MarketDepthStatus.Available,info.StampUnix,asks,bids);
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
        foreach(var hub in AppConfig.Hubs.Values)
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
                if(!DateOnly.TryParse(r.Date,out var date) || date>today || date<=cutoff)continue;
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
            var cutoff = today.AddDays(-(days - 1));
            long vol = 0;
            double valueSum = 0;
            foreach (var r in rows)
            {
                if (DateOnly.TryParse(r.Date, out var d) && d >= cutoff)
                {
                    vol += r.Volume;
                    valueSum += r.Volume * r.Average;
                }
            }
            result.Add(new HistoryPeriodSummary(days, vol, vol / (double)days, vol > 0 ? valueSum / vol : 0));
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
