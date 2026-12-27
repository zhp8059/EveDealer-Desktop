using System.Text.RegularExpressions;
using System.Globalization;
using EveDealer.Core.Models;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

public sealed partial class AppraisalService
{
    private readonly DealerDb _db;

    public AppraisalService(DealerDb db) => _db = db;

    [GeneratedRegex(@"^(?<name>.+?)\s*[x×\*]\s*(?<qty>[\d,]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex MultiplySuffixRegex();

    [GeneratedRegex(@"^(?<name>.+?)\s+(?<qty>[\d,]+)$")]
    private static partial Regex TrailingQtyRegex();

    [GeneratedRegex(@"^(?<name>.+?)\s+(?<qty>[\d,]+)\s+(?=\S).*[*＊].*$")]
    private static partial Regex InventoryColumns();

    public static double VolumeFreight(double volume,double rate)
    {
        var total=volume*rate;
        if(volume<0 || rate<0 || !double.IsFinite(total))throw new ArgumentOutOfRangeException(nameof(rate));
        return total;
    }

    public static (decimal Original, decimal Discounted, decimal Surcharge, decimal Final) QuoteTotals(
        decimal original, decimal discount, decimal baseFreight, decimal percent)
    {
        if (original < 0) throw new ArgumentOutOfRangeException(nameof(original));
        if (discount is < 0 or > 10) throw new ArgumentOutOfRangeException(nameof(discount));
        if (baseFreight < 0) throw new ArgumentOutOfRangeException(nameof(baseFreight));
        if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));

        var discounted = original * discount;
        var surcharge = original * percent / 100m;
        return (original, discounted, surcharge, discounted + baseFreight + surcharge);
    }

    public static List<(string Token, long Quantity)> ParseInput(string rawText)
    {
        var result = new List<(string, long)>();
        if (string.IsNullOrWhiteSpace(rawText)) return result;

        foreach (var rawLine in rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim().Replace('\u00a0',' ').TrimStart('\ufeff');
            if (string.IsNullOrEmpty(line)) continue;

            // 1. 机库复制（Tab 分隔）：名称 \t 数量 ...
            if (line.Contains('\t'))
            {
                var cols = line.Split('\t', StringSplitOptions.TrimEntries);
                var name = cols[0].TrimEnd('*','＊',' ');
                long qty = 1;
                if (cols.Length >= 2 && !string.IsNullOrWhiteSpace(cols[1]) &&
                    !TryParseQty(cols[1], out qty)) qty = 0;
                result.Add((name, qty));
                continue;
            }

            var columns = InventoryColumns().Match(line);
            if (columns.Success && TryParseQty(columns.Groups["qty"].Value,out var count))
            {
                result.Add((columns.Groups["name"].Value.TrimEnd('*','＊',' '),count));
                continue;
            }

            // 2. 名称 x100 或 名称 * 1,000
            var m1 = MultiplySuffixRegex().Match(line);
            if (m1.Success && TryParseQty(m1.Groups["qty"].Value, out var q1))
            {
                result.Add((m1.Groups["name"].Value.Trim(), q1));
                continue;
            }

            // 3. 名称 100
            var m2 = TrailingQtyRegex().Match(line);
            if (m2.Success && TryParseQty(m2.Groups["qty"].Value, out var q2))
            {
                result.Add((m2.Groups["name"].Value.Trim(), q2));
                continue;
            }

            result.Add((line, 1));
        }

        return result;
    }

    public AppraisalSummary Evaluate(string rawText, int regionId)
    {
        var parsed = ParseInput(rawText);
        var merged = new Dictionary<int, (ItemCatalogRow Item, long Qty, string Raw)>();
        var unmatched = new List<AppraisalLine>();

        foreach (var (token, qty) in parsed)
        {
            if (qty <= 0)
            {
                unmatched.Add(new AppraisalLine(token, null, token, qty, 0, 0, null, null, "数量无效"));
                continue;
            }

            var item = _db.FindItemByExactNameOrId(token);
            if (item is null)
            {
                unmatched.Add(new AppraisalLine(token, null, token, qty, 0, 0, null, null, "未在 SDE 中找到"));
                continue;
            }

            if (merged.TryGetValue(item.TypeId, out var prev))
                merged[item.TypeId] = (prev.Item, prev.Qty + qty, prev.Raw);
            else
                merged[item.TypeId] = (item, qty, token);
        }

        var lines = new List<AppraisalLine>();
        double totalBuy = 0, totalSell = 0, totalVol = 0;

        foreach (var (_, (item, qty, raw)) in merged)
        {
            var buyOrders = _db.GetTypeOrders(regionId, item.TypeId, isBuy: true);
            var sellOrders = _db.GetTypeOrders(regionId, item.TypeId, isBuy: false);

            var buyVal = WalkDepth(buyOrders, qty);
            var sellVal = WalkDepth(sellOrders, qty);
            var vol = item.EffectiveVolume * qty;
            totalVol += vol;
            if (buyVal.HasValue) totalBuy += buyVal.Value;
            if (sellVal.HasValue) totalSell += sellVal.Value;

            var status = (buyVal.HasValue, sellVal.HasValue) switch
            {
                (true, true) => "完整",
                (false, true) => "买单深度不足",
                (true, false) => "卖单深度不足",
                _ => "无盘口数据"
            };

            lines.Add(new AppraisalLine(raw, item.TypeId, item.DisplayName, qty, item.EffectiveVolume, vol, buyVal, sellVal, status));
        }

        lines.AddRange(unmatched);
        return new AppraisalSummary(lines, totalBuy, totalSell, totalVol, merged.Count, unmatched.Count);
    }

    // Orders are already sorted best first. Use a partial last order at the five-percent boundary.
    public static decimal? QuotePrice(IReadOnlyList<OrderLevel> orders, bool average)
    {
        decimal volume=0;
        foreach (var level in orders)
        {
            if (level.Remaining<=0 || !double.IsFinite(level.Price) || level.Price<=0) continue;
            if (!average) return (decimal)level.Price;
            volume+=level.Remaining;
        }
        if (volume==0) return null;
        var target=decimal.Ceiling(volume/20);
        decimal need=target, value=0;
        foreach (var level in orders)
        {
            if (level.Remaining<=0 || !double.IsFinite(level.Price) || level.Price<=0) continue;
            var take=Math.Min(need,level.Remaining);
            value+=take*(decimal)level.Price;
            need-=take;
            if (need==0) return value/target;
        }
        return null;
    }

    public static decimal? QuoteUnit(decimal? buy,decimal? sell,string side) => side switch
    {
        "Buy"=>buy, "Sell"=>sell, "Split"=>(buy+sell)/2, _=>throw new ArgumentException(nameof(side))
    };

    public readonly record struct Depth(long Requested,long Covered,double Amount,double? Best,double? Highest)
    {
        public double? Estimate => Requested==0?0:Best*Requested;
        public double? Filled => Requested==Covered?Amount:null;
        public double? Budget => Requested==0?0:Requested==Covered?Highest*Requested:null;
    }

    public static Depth MatchDepth(IReadOnlyList<OrderLevel> levels,long qty)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(qty);
        long need=qty;
        double sum=0;
        double? best=null,highest=null;
        foreach(var l in levels)
        {
            if(need==0)break;
            if(l.Remaining<=0 || l.MinVolume<=0 || !(l.Price>0) || !double.IsFinite(l.Price))continue;
            best??=l.Price;
            if(need<Math.Min(l.Remaining,l.MinVolume))continue;
            var take=Math.Min(need,l.Remaining);
            sum+=take*l.Price;
            highest=Math.Max(highest??0,l.Price);
            need-=take;
        }
        if(!double.IsFinite(sum) || !double.IsFinite((highest??best??0)*qty))
            throw new OverflowException("订单金额超出范围");
        return new(qty,qty-need,sum,best,highest);
    }

    public static double? BudgetUnitPrice(IReadOnlyList<OrderLevel> asks,long quantity)
    {
        try
        {
            var depth=MatchDepth(asks,quantity);
            return depth.Budget.HasValue?depth.Highest:null;
        }
        catch(OverflowException){return null;}
    }

    public static double? WalkDepth(IReadOnlyList<OrderLevel> levels,long qty)
        => qty<=0?null:MatchDepth(levels,qty).Filled;

    private static bool TryParseQty(string text, out long qty)
    {
        var clean = text.Replace(" ", "").Trim();
        qty=0;
        if (clean.Contains(','))
        {
            var parts=clean.Split(',');
            if (parts[0].Length is <1 or >3 || parts.Skip(1).Any(p=>p.Length!=3)) return false;
            clean=string.Concat(parts);
        }
        return long.TryParse(clean,System.Globalization.NumberStyles.None,CultureInfo.InvariantCulture,out qty) && qty > 0;
    }
}
