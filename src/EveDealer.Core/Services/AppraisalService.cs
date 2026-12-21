using System.Text.RegularExpressions;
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

    public static double NetValue(double discounted, double freight, double percent)
    {
        if (!double.IsFinite(percent) || percent is <0 or >100 || !double.IsFinite(freight) || freight<0)
            throw new ArgumentOutOfRangeException(nameof(percent));
        return discounted*(1-percent/100)-freight;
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
                if (cols.Length >= 2 && TryParseQty(cols[1], out var q))
                    qty = q;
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

    public static double? WalkDepth(IReadOnlyList<OrderLevel> levels, long qty)
    {
        if (levels.Count == 0 || qty <= 0) return null;
        var need = qty;
        double sum = 0;
        foreach (var l in levels)
        {
            if (need < Math.Min(l.Remaining, l.MinVolume)) continue;
            var take = Math.Min(need, l.Remaining);
            sum += take * l.Price;
            need -= take;
            if (need == 0) return sum;
        }
        return null;
    }

    private static bool TryParseQty(string text, out long qty)
    {
        var clean = text.Replace(",", "").Replace(" ", "").Trim();
        return long.TryParse(clean, out qty) && qty > 0;
    }
}
