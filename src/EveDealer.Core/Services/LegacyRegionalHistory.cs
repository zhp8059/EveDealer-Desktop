using System.Globalization;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using Microsoft.Data.Sqlite;

namespace EveDealer.Core.Services;

// Old history has no high, low or order count. Keep it outside the main market tables.
public sealed class LegacyRegionalHistory
{
    private readonly Dictionary<int, Dictionary<DateOnly, (long Volume, double Average)>> _days = new();
    private readonly Dictionary<int, (long Fetched, long Expires)> _times = new();

    private LegacyRegionalHistory() { }

    public static LegacyRegionalHistory Load(string path, int typeId, CancellationToken token = default, DateTimeOffset? at = null)
    {
        if (typeId <= 0) throw new ArgumentOutOfRangeException(nameof(typeId));
        token.ThrowIfCancellationRequested();
        var today = DateOnly.FromDateTime((at ?? DateTimeOffset.UtcNow).UtcDateTime);
        var snapshot = new LegacyRegionalHistory();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(path), Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 3
        }.ToString());
        db.Open();
        using var tx = db.BeginTransaction(deferred: true);
        var tables = LegacyMarketInventoryReader.ValidateTables(db, tx);
        if (!tables.Contains("market_history", StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("旧行情库没有成交历史表。");
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$type", typeId);
        var region = cmd.Parameters.Add("$region", SqliteType.Integer);
        bool hasSync = tables.Contains("history_sync", StringComparer.OrdinalIgnoreCase);
        foreach (int id in AppConfig.Hubs.Keys)
        {
            token.ThrowIfCancellationRequested();
            region.Value = id;
            if (hasSync)
            {
                cmd.CommandText = "SELECT fetched,expires FROM history_sync WHERE region=$region AND type_id=$type";
                using var stamps = cmd.ExecuteReader();
                if (stamps.Read())
                {
                    if (stamps.GetValue(0) is not long fetched || stamps.GetValue(1) is not long expires || stamps.Read())
                        throw new InvalidDataException($"星域 {id} 的历史采集记录异常或重复。");
                    snapshot._times.Add(id, (fetched, expires));
                }
            }
            cmd.CommandText = "SELECT date,volume,average FROM market_history WHERE region_id=$region AND type_id=$type";
            using var reader = cmd.ExecuteReader();
            var series = snapshot._days[id] = new();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.GetValue(0) is not string text ||
                    !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                    date > today || reader.GetValue(1) is not long volume || volume < 0 ||
                    reader.GetValue(2) is not (double or long) || !double.IsFinite(reader.GetDouble(2)) || reader.GetDouble(2) <= 0 ||
                    !series.TryAdd(date, (volume, reader.GetDouble(2))))
                    throw new InvalidDataException($"星域 {id} 的历史日期重复或成交数据无效。请检查旧行情库。");
            }
        }
        return snapshot;
    }

    public IReadOnlyList<RegionalHistoryRow> Compare(int days, DateTimeOffset? at = null)
    {
        if (days is not (7 or 30 or 90)) throw new ArgumentOutOfRangeException(nameof(days));
        var now = at ?? DateTimeOffset.UtcNow;
        var cutoff = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-days);
        var rows = new List<RegionalHistoryRow>();
        foreach (var hub in AppConfig.Hubs.Values)
        {
            var series = _days[hub.RegionId];
            bool known = _times.TryGetValue(hub.RegionId, out var time);
            if (known && (time.Fetched <= 0 || time.Fetched > now.ToUnixTimeSeconds() || time.Expires < time.Fetched))
            {
                rows.Add(new(hub.RegionId, hub.ShortName, hub.Name, days, null, null, null, RegionalHistoryState.InvalidTime));
                continue;
            }
            long volume = 0;
            double value = 0;
            bool found = false;
            foreach (var (date, point) in series)
            {
                if (date <= cutoff || date > DateOnly.FromDateTime(now.UtcDateTime)) continue;
                found = true;
                volume = checked(volume + point.Volume);
                value += point.Volume * point.Average;
            }
            if (!double.IsFinite(value)) throw new InvalidDataException("旧历史成交金额超出范围。");
            var state = !known ? (series.Count == 0 ? RegionalHistoryState.NotCached : RegionalHistoryState.Unverified)
                : time.Expires <= now.ToUnixTimeSeconds() ? RegionalHistoryState.Expired
                : volume == 0 ? RegionalHistoryState.NoTrades : RegionalHistoryState.Available;
            rows.Add(new(hub.RegionId, hub.ShortName, hub.Name, days, known || found ? volume : null,
                volume > 0 ? value / volume : null, known ? time.Fetched : null, state));
        }
        return rows;
    }
}
