using System.IO;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dealer;
using EveDealer.Core.Models;
using EveDealer.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Dealer.Workbench.Tests;

public sealed class HubCacheTests
{
    const int Jita = 10000002;
    const int Amarr = 10000043;
    static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    static JsonElement HistoryPayload(params (int DaysAgo, double Average, long Volume)[] rows) =>
        JsonSerializer.SerializeToElement(rows.Select(r => new
        {
            date = DateTime.UtcNow.AddDays(-r.DaysAgo).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            average = r.Average,
            volume = r.Volume
        }).ToArray());

    sealed class TempFolder : IDisposable
    {
        readonly string path = Directory.CreateTempSubdirectory("dealer-cache-tests-").FullName;
        internal string File(string name = "stations.db") => Path.Combine(path, name);
        public void Dispose() => Directory.Delete(path, true);
    }

    sealed record CachedRow(int Type, bool Buy, double Price, long Qty, long Minimum, long Id);
    sealed record CachedSnapshot(long Stamp, long Orders, List<CachedRow> Rows);

    static string ConnectionString(string file) => new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, DefaultTimeout = 3 }.ToString();

    static void Execute(string file, string sql)
    {
        using var db = new SqliteConnection(ConnectionString(file));
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    static void CreateEmptySqlite(string file)
    {
        using var db = new SqliteConnection(ConnectionString(file));
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE seed(value INTEGER); DROP TABLE seed; VACUUM;";
        command.ExecuteNonQuery();
    }

    static void SeedStation(string file, int region, long stamp, double ask = -1, double bid = -1)
    {
        var rows = region == Jita
            ? new Dictionary<long, Sync.Row> { [101] = new(34, false, ask < 0 ? 5 : ask, 100, 1), [102] = new(34, true, bid < 0 ? 4 : bid, 100, 1) }
            : new Dictionary<long, Sync.Row> { [201] = new(34, false, ask < 0 ? 6 : ask, 100, 1), [202] = new(34, true, bid < 0 ? 7 : bid, 100, 1) };
        new Sync(_ => { }, CancellationToken.None).Save(file, region, stamp, 1, rows);
    }

    static void SeedBoth(string file, long stamp)
    {
        SeedStation(file, Jita, stamp);
        SeedStation(file, Amarr, stamp);
    }

    static object Order(long id, int type, bool buy, double price, long quantity, long minimum, int region) => new Dictionary<string, object>
    {
        ["order_id"] = id, ["type_id"] = type, ["is_buy_order"] = buy, ["price"] = price, ["volume_remain"] = quantity,
        ["min_volume"] = minimum, ["location_id"] = region == Jita ? 60003760 : 60008494
    };

    static (int count, JsonElement data) ValidPage(int region, int pages = 1, int page = 1, double ask = -1, double bid = -1)
    {
        long id = region * 100L + page * 10;
        double sale = ask >= 0 ? ask : region == Jita ? 5 : 6;
        double purchase = bid >= 0 ? bid : region == Jita ? 4 : 7;
        object[] rows = [Order(id + 1, 34, false, sale, 100, 1, region), Order(id + 2, 34, true, purchase, 100, 1, region)];
        return (pages, JsonSerializer.SerializeToElement(rows));
    }

    static CachedSnapshot ReadSnapshot(string file, int region)
    {
        using var db = new SqliteConnection(ConnectionString(file));
        db.Open();
        using var sync = db.CreateCommand();
        sync.CommandText = "SELECT stamp,orders FROM hub_sync WHERE region=$r";
        sync.Parameters.AddWithValue("$r", region);
        using var reader = sync.ExecuteReader();
        Assert.True(reader.Read(), "snapshot header row missing");
        long stamp = reader.GetInt64(0), orders = reader.GetInt64(1);
        reader.Close();
        using var book = db.CreateCommand();
        book.CommandText = "SELECT type_id,buy,price,qty,minimum,order_id FROM hub_orders WHERE region=$r ORDER BY order_id";
        book.Parameters.AddWithValue("$r", region);
        List<CachedRow> rows = [];
        using var data = book.ExecuteReader();
        while (data.Read()) rows.Add(new(data.GetInt32(0), data.GetInt64(1) != 0, data.GetDouble(2), data.GetInt64(3), data.GetInt64(4), data.GetInt64(5)));
        return new(stamp, orders, rows);
    }

    static void AssertSameSnapshot(CachedSnapshot expected, CachedSnapshot actual)
    {
        Assert.Equal(expected.Stamp, actual.Stamp);
        Assert.Equal(expected.Orders, actual.Orders);
        Assert.Equal(expected.Rows, actual.Rows);
    }

    static async Task<InvalidDataException> RefusesAsync(Sync sync, string file, long now)
    {
        var error = await Record.ExceptionAsync(() => sync.Station(Jita, "吉他", true, file, now));
        return Assert.IsType<InvalidDataException>(error);
    }

    [Theory]
    [InlineData("missing-file", "Missing")]
    [InlineData("zero-bytes", "Blank")]
    [InlineData("empty-sqlite", "Blank")]
    [InlineData("missing-hub-sync", "Partial")]
    [InlineData("missing-hub-orders", "Partial")]
    [InlineData("missing-market-history", "Partial")]
    public async Task Blank_or_compatible_partial_cache_refreshes_then_fresh_auto_check_hits(string kind, string expectedName)
    {
        var expected = Enum.Parse<MarketCacheKind>(expectedName);
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        if (kind == "zero-bytes") File.WriteAllBytes(file, []);
        else if (kind == "empty-sqlite") CreateEmptySqlite(file);
        else if (kind.StartsWith("missing-hub", StringComparison.Ordinal) || kind == "missing-market-history")
        {
            SeedBoth(file, now);
            Execute(file, $"DROP TABLE {kind["missing-".Length..].Replace('-', '_')};");
        }

        var before = MarketCache.Inspect(file, Jita, now);
        Assert.Equal(expected, before.Kind);
        Assert.False(before.Fresh);

        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita)); });
        await sync.Station(Jita, "吉他", true, file, now);
        Assert.Equal(1, pages);

        var repaired = MarketCache.Inspect(file, Jita, now);
        Assert.Equal(MarketCacheKind.Complete, repaired.Kind);
        Assert.Equal(MarketCacheFreshness.Fresh, repaired.Freshness);
        Assert.Empty(repaired.MissingTables);
        Assert.True(repaired.Fresh);
        var snapshot = ReadSnapshot(file, Jita);
        Assert.Equal(now, snapshot.Stamp);
        Assert.Equal(2, snapshot.Orders);
        Assert.Equal(2, snapshot.Rows.Count);
        Assert.Equal("公开行情库", Backup.Inspect(file).Kind);

        byte[] saved = File.ReadAllBytes(file);
        await sync.Station(Jita, "吉他", true, file, now);
        Assert.Equal(1, pages);
        Assert.Equal(saved, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData(0, "Fresh")]
    [InlineData(899, "Fresh")]
    [InlineData(900, "Expired")]
    [InlineData(901, "Expired")]
    [InlineData(-1, "Future")]
    public void Freshness_keeps_the_original_inclusive_and_exclusive_boundaries(long offset, string expectedName)
    {
        var expected = Enum.Parse<MarketCacheFreshness>(expectedName);
        using var folder = new TempFolder();
        string file = folder.File();
        long stamp = 1900000000;
        SeedBoth(file, stamp);
        var result = MarketCache.Inspect(file, Jita, stamp + offset);
        Assert.Equal(MarketCacheKind.Complete, result.Kind);
        Assert.Equal(expected, result.Freshness);
        Assert.Equal(expected == MarketCacheFreshness.Fresh, result.Fresh);
        Assert.Equal(stamp, result.Stamp);
    }

    [Theory]
    [InlineData("count-mismatch", "CountMismatch")]
    [InlineData("one-sided-buy", "OneSided")]
    [InlineData("one-sided-sell", "OneSided")]
    [InlineData("missing-row", "MissingSnapshot")]
    [InlineData("zero-stamp", "InvalidTimestamp")]
    [InlineData("negative-stamp", "InvalidTimestamp")]
    [InlineData("future-stamp", "Future")]
    public async Task Incomplete_or_invalid_snapshot_is_not_fresh_and_auto_sync_replaces_it(string kind, string expectedName)
    {
        var expected = Enum.Parse<MarketCacheFreshness>(expectedName);
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedBoth(file, now);
        string sql = kind switch
        {
            "count-mismatch" => $"DELETE FROM hub_orders WHERE region={Jita} AND order_id=102",
            "one-sided-buy" => $"UPDATE hub_orders SET qty=0 WHERE region={Jita} AND buy=1",
            "one-sided-sell" => $"UPDATE hub_orders SET qty=0 WHERE region={Jita} AND buy=0",
            "missing-row" => $"DELETE FROM hub_sync WHERE region={Jita}",
            "zero-stamp" => $"UPDATE hub_sync SET stamp=0 WHERE region={Jita}",
            "future-stamp" => $"UPDATE hub_sync SET stamp={now + 3600} WHERE region={Jita}",
            _ => $"UPDATE hub_sync SET stamp=-5 WHERE region={Jita}"
        };
        Execute(file, sql);
        var damaged = MarketCache.Inspect(file, Jita, now);
        Assert.False(damaged.Fresh);
        Assert.Equal(expected, damaged.Freshness);
        Assert.True(MarketCache.Inspect(file, Amarr, now).Fresh, "other station must stay independently fresh");

        int pages = 0;
        long refreshedAt = now + 1;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita, ask: 8, bid: 6)); });
        await sync.Station(Jita, "吉他", true, file, refreshedAt);
        Assert.Equal(1, pages);
        var repaired = MarketCache.Inspect(file, Jita, refreshedAt);
        Assert.True(repaired.Fresh);
        Assert.Equal(refreshedAt, repaired.Stamp);
        var snapshot = ReadSnapshot(file, Jita);
        Assert.Equal(2, snapshot.Orders);
        Assert.Equal(2, snapshot.Rows.Count);
        Assert.Contains(snapshot.Rows, row => row.Price == 8);
        Assert.Contains(snapshot.Rows, row => row.Price == 6);
        Assert.Equal(now, ReadSnapshot(file, Amarr).Stamp);
    }

    [Fact]
    public async Task Only_the_stale_station_is_fetched_when_the_other_is_complete_and_fresh()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedStation(file, Jita, now - 950, ask: 3);
        SeedStation(file, Amarr, now - 100, bid: 9);
        Assert.Equal(MarketCacheFreshness.Expired, MarketCache.Inspect(file, Jita, now).Freshness);
        Assert.Equal(MarketCacheFreshness.Fresh, MarketCache.Inspect(file, Amarr, now).Freshness);

        var requested = new List<int>();
        var jita = new Sync(_ => { }, CancellationToken.None, (page, _) => { requested.Add(Jita); return Task.FromResult(ValidPage(Jita, ask: 5)); });
        var amarr = new Sync(_ => { }, CancellationToken.None, (page, _) => { requested.Add(Amarr); return Task.FromResult(ValidPage(Amarr)); });
        await jita.Station(Jita, "吉他", true, file, now);
        await amarr.Station(Amarr, "艾玛", true, file, now);
        Assert.Equal([Jita], requested);
        Assert.Equal(now, ReadSnapshot(file, Jita).Stamp);
        Assert.Equal(now - 100, ReadSnapshot(file, Amarr).Stamp);
        Assert.Equal(9, ReadSnapshot(file, Amarr).Rows.Single(row => row.Buy).Price);
    }

    [Fact]
    public async Task Manual_refresh_never_uses_the_fresh_cache_shortcut()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedBoth(file, now);
        Assert.True(MarketCache.Inspect(file, Jita, now).Fresh);
        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita, ask: 9, bid: 8)); });
        long manualAt = now + 5;
        await sync.Station(Jita, "吉他", false, file, manualAt);
        Assert.Equal(1, pages);
        var snapshot = ReadSnapshot(file, Jita);
        Assert.Equal(manualAt, snapshot.Stamp);
        Assert.Equal(9, snapshot.Rows.Single(row => !row.Buy).Price);
        Assert.Equal(8, snapshot.Rows.Single(row => row.Buy).Price);

        await sync.Station(Jita, "吉他", true, file, manualAt);
        Assert.Equal(1, pages);
    }

    [Fact]
    public async Task Cancellation_while_a_later_page_is_pending_preserves_rows_and_timestamp()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedBoth(file, now);
        byte[] before = File.ReadAllBytes(file);
        var original = ReadSnapshot(file, Jita);
        using var cancel = new CancellationTokenSource();
        int pages = 0;
        var sync = new Sync(_ => { }, cancel.Token, (page, token) =>
        {
            pages++;
            if (page == 1) return Task.FromResult(ValidPage(Jita, pages: 2, page: 1, ask: 99, bid: 98));
            cancel.Cancel();
            return Task.FromCanceled<(int count, JsonElement data)>(token);
        });
        var error = await Record.ExceptionAsync(() => sync.Station(Jita, "吉他", false, file, now + 5));
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.True(pages >= 1);
        Assert.Equal(before, File.ReadAllBytes(file));
        AssertSameSnapshot(original, ReadSnapshot(file, Jita));
    }

    [Fact]
    public async Task Failure_on_a_later_page_preserves_the_previous_complete_snapshot()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedBoth(file, now);
        byte[] before = File.ReadAllBytes(file);
        var original = ReadSnapshot(file, Jita);
        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) =>
        {
            pages++;
            if (page == 1) return Task.FromResult(ValidPage(Jita, pages: 2, page: 1, ask: 99, bid: 98));
            return Task.FromException<(int count, JsonElement data)>(new HttpRequestException("模拟后页失败"));
        });
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => sync.Station(Jita, "吉他", false, file, now + 5));
        Assert.Contains("模拟后页失败", error.Message);
        Assert.Equal(2, pages);
        Assert.Equal(before, File.ReadAllBytes(file));
        AssertSameSnapshot(original, ReadSnapshot(file, Jita));
    }

    [Fact]
    public async Task Older_result_arriving_late_is_rejected_without_overwriting_newer_rows_or_time()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedBoth(file, now);
        byte[] before = File.ReadAllBytes(file);
        var original = ReadSnapshot(file, Jita);
        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita, ask: 99, bid: 1)); });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => sync.Station(Jita, "吉他", false, file, now - 30));
        Assert.Contains("已有更新的市场快照", error.Message);
        Assert.Equal(1, pages);
        Assert.Equal(before, File.ReadAllBytes(file));
        AssertSameSnapshot(original, ReadSnapshot(file, Jita));
    }

    [Fact]
    public async Task Fresh_readonly_cache_is_reusable_but_stale_or_manual_refresh_is_refused_without_writes()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedStation(file, Jita, now - 100);
        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita, ask: 99)); });
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        try
        {
            byte[] before = File.ReadAllBytes(file);
            Assert.True(MarketCache.Inspect(file, Jita, now).Fresh);
            await sync.Station(Jita, "吉他", true, file, now);
            Assert.Equal(0, pages);
            Assert.Equal(before, File.ReadAllBytes(file));

            var manual = await Assert.ThrowsAsync<IOException>(() => sync.Station(Jita, "吉他", false, file, now));
            Assert.Contains("只读", manual.Message);
            Assert.Equal(0, pages);
            Assert.Equal(before, File.ReadAllBytes(file));

            var stale = await Assert.ThrowsAsync<IOException>(() => sync.Station(Jita, "吉他", true, file, now + 900));
            Assert.Contains("只读", stale.Message);
            Assert.Equal(0, pages);
            Assert.Equal(before, File.ReadAllBytes(file));
            Assert.Equal(now - 100, ReadSnapshot(file, Jita).Stamp);
        }
        finally { File.SetAttributes(file, FileAttributes.Normal); }
    }

    [Fact]
    public async Task Write_permission_denied_by_file_acl_is_reported_before_fetch_and_preserves_original()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedStation(file, Jita, now - 1000);
        byte[] before = File.ReadAllBytes(file);
        var owner = WindowsIdentity.GetCurrent().User!;
        var deny = new FileSystemAccessRule(owner,
            FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes,
            AccessControlType.Deny);
        var info = new FileInfo(file);
        var security = info.GetAccessControl();
        security.AddAccessRule(deny);
        info.SetAccessControl(security);
        try
        {
            Assert.Equal(MarketCacheFreshness.Expired, MarketCache.Inspect(file, Jita, now).Freshness);
            int pages = 0;
            var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita)); });
            var error = await Assert.ThrowsAsync<IOException>(() => sync.Station(Jita, "吉他", true, file, now));
            Assert.Contains("无权写入", error.Message);
            var historyDenied = Assert.Throws<IOException>(() => sync.SaveHistory(file, Amarr, 34, HistoryPayload((0, 5, 150)), null));
            Assert.Contains("无权写入", historyDenied.Message);
            Assert.Equal(0, pages);
            Assert.Equal(before, File.ReadAllBytes(file));
            Assert.Equal(now - 1000, ReadSnapshot(file, Jita).Stamp);
        }
        finally
        {
            var current = new FileInfo(file).GetAccessControl();
            current.RemoveAccessRuleSpecific(deny);
            new FileInfo(file).SetAccessControl(current);
        }
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Os_exclusive_lock_is_reported_before_fetch_and_preserves_original()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedStation(file, Jita, now - 1000);
        byte[] before = File.ReadAllBytes(file);
        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita)); });
        using (var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = await RefusesAsync(sync, file, now);
            Assert.Contains("公开行情缓存", error.Message);
            Assert.True(error.Message.Contains("独占") || error.Message.Contains("占用") || error.Message.Contains("无权限"), error.Message);
            Assert.IsAssignableFrom<SqliteException>(error.InnerException);
            var historyError = Assert.Throws<InvalidDataException>(() => sync.SaveHistory(file, Amarr, 34, HistoryPayload((0, 5, 150)), null));
            Assert.Contains("公开行情缓存", historyError.Message);
            Assert.IsAssignableFrom<SqliteException>(historyError.InnerException);
        }
        Assert.Equal(0, pages);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(now - 1000, ReadSnapshot(file, Jita).Stamp);
    }

    [Fact]
    public async Task Sqlite_exclusive_transaction_is_reported_as_locked_and_not_treated_as_expired()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedStation(file, Jita, now - 1000);
        byte[] before = File.ReadAllBytes(file);
        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita)); });
        InvalidDataException? captured = null;
        using (var locker = new SqliteConnection(ConnectionString(file)))
        {
            locker.Open();
            using (var hold = locker.CreateCommand())
            {
                hold.CommandText = "BEGIN EXCLUSIVE; UPDATE hub_sync SET stamp=stamp WHERE region=10000002;";
                hold.ExecuteNonQuery();
            }
            captured = await Record.ExceptionAsync(() => sync.Station(Jita, "吉他", true, file, now)) as InvalidDataException;
            var historyLocked = Assert.Throws<InvalidDataException>(() => sync.SaveHistory(file, Amarr, 34, HistoryPayload((0, 5, 150)), null));
            Assert.Contains("公开行情缓存", historyLocked.Message);
            Assert.True(historyLocked.Message.Contains("锁定") || historyLocked.Message.Contains("占用"), historyLocked.Message);
            Assert.Contains(Assert.IsType<SqliteException>(historyLocked.InnerException).SqliteErrorCode, new[] { 5, 6 });
        }
        Assert.NotNull(captured);
        Assert.Contains("公开行情缓存", captured!.Message);
        Assert.True(captured.Message.Contains("锁定") || captured.Message.Contains("占用"), captured.Message);
        var sqlite = Assert.IsType<SqliteException>(captured.InnerException);
        Assert.Contains(sqlite.SqliteErrorCode, new[] { 5, 6 });
        Assert.Equal(0, pages);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(now - 1000, ReadSnapshot(file, Jita).Stamp);
    }

    [Theory]
    [InlineData("unrelated-table", false)]
    [InlineData("legacy-business-tables", false)]
    [InlineData("mixed-known-and-unknown", true)]
    public async Task Unrelated_or_mixed_database_is_refused_by_station_and_save_without_modification(string kind, bool seedKnown)
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        if (seedKnown) SeedStation(file, Jita, now - 1000);
        string sql = kind switch
        {
            "mixed-known-and-unknown" => "CREATE TABLE notes(id INTEGER PRIMARY KEY, body TEXT); INSERT INTO notes VALUES(1,'keep');",
            "legacy-business-tables" => "CREATE TABLE characters(character_id INTEGER PRIMARY KEY,name TEXT); CREATE TABLE types(type_id INTEGER PRIMARY KEY,name TEXT); CREATE TABLE groups(group_id INTEGER PRIMARY KEY,name TEXT); CREATE TABLE assets(item_id INTEGER PRIMARY KEY,quantity INTEGER); CREATE TABLE blueprints(blueprint_id INTEGER PRIMARY KEY); INSERT INTO characters VALUES(7,'synthetic');",
            _ => "CREATE TABLE notes(id INTEGER PRIMARY KEY, body TEXT); INSERT INTO notes VALUES(1,'keep');"
        };
        Execute(file, sql);
        byte[] before = File.ReadAllBytes(file);
        var beforeTables = SchemaObjects(file);
        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita)); });
        var auto = await RefusesAsync(sync, file, now);
        Assert.Contains("不是兼容的工作台公开行情缓存", auto.Message);
        Assert.Contains("已拒绝", auto.Message);
        Assert.Equal(0, pages);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(beforeTables, SchemaObjects(file));
        var save = Assert.Throws<InvalidDataException>(() => sync.Save(file, Jita, now, 1, new() { [1] = new(34, false, 1, 1, 1), [2] = new(34, true, 1, 1, 1) }));
        Assert.Contains("不是兼容的工作台公开行情缓存", save.Message);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(beforeTables, SchemaObjects(file));
        var saveHistory = Assert.Throws<InvalidDataException>(() => sync.SaveHistory(file, Amarr, 34, HistoryPayload((0, 5, 150)), null));
        Assert.Contains("不是兼容的工作台公开行情缓存", saveHistory.Message);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(beforeTables, SchemaObjects(file));
        if (kind == "legacy-business-tables")
            Assert.Equal("synthetic", Scalar(file, "SELECT name FROM characters WHERE character_id=7"));
        if (kind == "mixed-known-and-unknown" || kind == "unrelated-table")
            Assert.Equal("keep", Scalar(file, "SELECT body FROM notes WHERE id=1"));
    }

    [Theory]
    [InlineData("wrong-type", "CREATE TABLE hub_sync(region INTEGER PRIMARY KEY, stamp TEXT, pages INTEGER, orders INTEGER)")]
    [InlineData("missing-column", "CREATE TABLE hub_orders(region INTEGER,type_id INTEGER,buy INTEGER,price REAL,qty INTEGER,order_id INTEGER,PRIMARY KEY(region,order_id)) WITHOUT ROWID")]
    [InlineData("extra-column", "CREATE TABLE hub_sync(region INTEGER PRIMARY KEY, stamp INTEGER, pages INTEGER, orders INTEGER, note TEXT)")]
    [InlineData("wrong-key", "CREATE TABLE hub_sync(region INTEGER, stamp INTEGER, pages INTEGER, orders INTEGER)")]
    [InlineData("wrong-key-order", "CREATE TABLE history_sync(region INTEGER, type_id INTEGER, fetched INTEGER, expires INTEGER, PRIMARY KEY(type_id,region))")]
    public async Task Wrong_column_structure_is_refused_by_inspect_station_and_save_without_modification(string kind, string sql)
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        Execute(file, sql);
        byte[] before = File.ReadAllBytes(file);
        var objects = SchemaObjects(file);
        var inspect = Assert.Throws<InvalidDataException>(() => MarketCache.Inspect(file, Jita, now));
        Assert.True(inspect.Message.Contains("结构不兼容"), $"{kind}: {inspect.Message}");
        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita)); });
        var auto = await RefusesAsync(sync, file, now);
        Assert.Contains("结构不兼容", auto.Message);
        var save = Assert.Throws<InvalidDataException>(() => sync.Save(file, Jita, now, 1, new() { [1] = new(34, false, 1, 1, 1), [2] = new(34, true, 1, 1, 1) }));
        Assert.Contains("结构不兼容", save.Message);
        var saveHistory = Assert.Throws<InvalidDataException>(() => sync.SaveHistory(file, Amarr, 34, HistoryPayload((0, 5, 150)), null));
        Assert.Contains("结构不兼容", saveHistory.Message);
        Assert.Equal(0, pages);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(objects, SchemaObjects(file));
    }

    [Theory]
    [InlineData("plain-text")]
    [InlineData("truncated-sqlite")]
    public async Task Corrupt_cache_is_reported_as_damage_and_original_bytes_are_preserved(string kind)
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        if (kind == "plain-text") File.WriteAllBytes(file, Encoding.UTF8.GetBytes("this is not a sqlite market cache"));
        else
        {
            SeedStation(file, Jita, now);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            stream.SetLength(237);
        }
        byte[] before = File.ReadAllBytes(file);
        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita)); });
        var error = await RefusesAsync(sync, file, now);
        Assert.Contains("公开行情缓存", error.Message);
        Assert.True(error.Message.Contains("损坏") || error.Message.Contains("不是有效"), error.Message);
        var saveHistory = Assert.Throws<InvalidDataException>(() => sync.SaveHistory(file, Amarr, 34, HistoryPayload((0, 5, 150)), null));
        Assert.True(saveHistory.Message.Contains("损坏") || saveHistory.Message.Contains("不是有效"), saveHistory.Message);
        Assert.Equal(0, pages);
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Repaired_cache_is_usable_by_trade_depth_appraisal_and_backup_without_mixing_databases()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        File.WriteAllBytes(file, []);
        var jita = new Sync(_ => { }, CancellationToken.None, (page, _) => Task.FromResult(ValidPage(Jita, ask: 5, bid: 4)));
        var amarr = new Sync(_ => { }, CancellationToken.None, (page, _) => Task.FromResult(ValidPage(Amarr, ask: 6, bid: 7)));
        await jita.Station(Jita, "吉他", true, file, now);
        await amarr.Station(Amarr, "艾玛", true, file, now);
        Assert.True(MarketCache.Inspect(file, Jita, now).Fresh);
        Assert.True(MarketCache.Inspect(file, Amarr, now).Fresh);

        var item = new Item(34, "三钛合金", "Tritanium", "矿物", 1);
        var limits = new Limits(Cash: 1000, Cargo: 10, Tax: 0, Slip: 0, Freight: 0);
        var scan = Data.Scan(file, [item], Jita, Amarr, limits, old: false, default);
        var deal = Assert.Single(scan.Deals);
        Assert.Equal(10, deal.Qty);
        Assert.Equal(50, deal.Cost);
        Assert.Equal(20, deal.Net);
        Assert.Contains("→", scan.Status);

        var depth = Depth.Read(file, 34, "吉他", Jita, "艾玛", Amarr);
        Assert.Equal(5, depth.Origin.Ask);
        Assert.Equal(7, depth.Destination.Bid);
        Assert.DoesNotContain("缺失", depth.Risk);

        var appraisal = Appraisal.Calculate([item], "34 1", file, Jita, Amarr, default);
        var valued = Assert.Single(appraisal.Rows);
        Assert.Equal(5, valued.Purchase);
        Assert.Equal(7, valued.Sale);
        Assert.Equal("公开行情库", Backup.Inspect(file).Kind);
    }

    [Fact]
    public async Task Real_main_dealer_database_with_hub_tables_is_refused_and_its_main_file_is_untouched()
    {
        using var folder = new TempFolder();
        string file = folder.File("dealer.db");
        using (var main = new DealerDb(file))
        {
            main.ReplaceHubOrders(Jita, 1, [new HubOrderRow(Jita, 5001, 34, false, 5, 10, 1), new HubOrderRow(Jita, 5002, 34, true, 4, 10, 1)]);
            main.UpsertMarketHistory(Jita, 34, [new MarketHistoryRow(Jita, 34, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1).ToString("yyyy-MM-dd"), 4.5, 5, 4, 3, 30)]);
        }
        byte[] before = File.ReadAllBytes(file);
        long now = Now();
        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita)); });
        var refused = await RefusesAsync(sync, file, now);
        Assert.Contains("不是兼容的工作台公开行情缓存", refused.Message);
        var save = Assert.Throws<InvalidDataException>(() => sync.Save(file, Jita, now, 1, new() { [7001] = new(34, false, 5, 10, 1), [7002] = new(34, true, 4, 10, 1) }));
        Assert.Contains("不是兼容的工作台公开行情缓存", save.Message);
        var saveHistory = Assert.Throws<InvalidDataException>(() => sync.SaveHistory(file, Amarr, 34, HistoryPayload((0, 99, 9999)), null));
        Assert.Contains("不是兼容的工作台公开行情缓存", saveHistory.Message);
        Assert.Equal(0, pages);
        Assert.Equal(before, File.ReadAllBytes(file));

        using var reopened = new DealerDb(file);
        long stamp = reopened.GetHubStamps()[Jita];
        Assert.InRange(stamp, now - 2, Now() + 1);
        var sell = Assert.Single(reopened.GetTypeOrders(Jita, 34, false));
        Assert.Equal(5, sell.Price); Assert.Equal(10, sell.Remaining);
        var buy = Assert.Single(reopened.GetTypeOrders(Jita, 34, true));
        Assert.Equal(4, buy.Price); Assert.Equal(10, buy.Remaining);
        var history = reopened.LoadRecent30DayHistory(Jita)[34];
        Assert.Equal(1.0, history.DailyVolume, 6);
        Assert.Equal(4.5, history.WeightedAvg!.Value, 6);
    }

    [Fact]
    public async Task Actual_unencrypted_personal_snapshot_database_is_refused_and_still_readable()
    {
        using var folder = new TempFolder();
        string file = folder.File("personal.db");
        var snapshot = new PersonalSnapshot<AssetRow>(42, "合成角色", Now(), [new AssetRow(11, 34, 2, 77, "Hangar")]);
        snapshot.Save(file);
        byte[] before = File.ReadAllBytes(file);
        long now = Now();
        int pages = 0;
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => { pages++; return Task.FromResult(ValidPage(Jita)); });
        var refused = await RefusesAsync(sync, file, now);
        Assert.Contains("不是兼容的工作台公开行情缓存", refused.Message);
        var save = Assert.Throws<InvalidDataException>(() => sync.Save(file, Jita, now, 1, new() { [7001] = new(34, false, 5, 10, 1), [7002] = new(34, true, 4, 10, 1) }));
        Assert.Contains("不是兼容的工作台公开行情缓存", save.Message);
        var saveHistory = Assert.Throws<InvalidDataException>(() => sync.SaveHistory(file, Amarr, 34, HistoryPayload((0, 99, 9999)), null));
        Assert.Contains("不是兼容的工作台公开行情缓存", saveHistory.Message);
        Assert.Equal(0, pages);
        Assert.Equal(before, File.ReadAllBytes(file));
        var read = Assert.Single(PersonalSnapshot<AssetRow>.Read(file));
        Assert.Equal(42, read.character_id);
        Assert.Equal("合成角色", read.name);
        Assert.Equal(snapshot.assets.Single(), Assert.Single(read.assets));
    }

    [Fact]
    public async Task Offline_history_download_initializes_blank_cache_then_station_repair_preserves_history()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        File.WriteAllBytes(file, []);
        int requests = 0;
        var payload = HistoryPayload((0, 118, 150), (1, 117, 100));
        var expiry = DateTimeOffset.UtcNow.AddDays(2);
        var sync = new Sync(_ => { }, CancellationToken.None, (page, _) => Task.FromResult(ValidPage(Jita)), (region, type, _) =>
        {
            requests++;
            Assert.Equal(Amarr, region);
            Assert.Equal(34, type);
            return Task.FromResult((payload, (DateTimeOffset?)expiry));
        });
        var series = await sync.DownloadHistory(file, Amarr, 34);
        Assert.Equal(1, requests);
        Assert.Equal(2, series.Days.Count);
        Assert.Equal(150, series.Days.Single(day => day.Day == DateOnly.FromDateTime(DateTime.UtcNow)).Volume);
        Assert.Equal(expiry.ToUnixTimeSeconds(), series.Expires.ToUnixTimeSeconds());
        var partial = MarketCache.Inspect(file, Amarr, now);
        Assert.Equal(MarketCacheKind.Partial, partial.Kind);
        Assert.Contains("market_history", partial.Tables);
        Assert.Contains("history_sync", partial.Tables);
        Assert.Contains("index:history_lookup:market_history", SchemaObjects(file));
        Assert.Equal("公开行情缓存（兼容结构待补齐）", Backup.Inspect(file).Kind);

        await sync.Station(Jita, "吉他", true, file, now);
        Assert.Equal(MarketCacheKind.Complete, MarketCache.Inspect(file, Jita, now).Kind);
        Assert.Equal(1, requests);
        var kept = Sync.CachedHistory(file, Amarr, 34)!;
        Assert.Equal(2, kept.Days.Count);
        Assert.Equal(150, kept.Days.Single(day => day.Day == DateOnly.FromDateTime(DateTime.UtcNow)).Volume);
        Assert.Equal("公开行情库", Backup.Inspect(file).Kind);
    }

    [Fact]
    public void History_save_repairs_missing_market_history_and_keeps_other_sync_metadata()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        Execute(file, $"CREATE TABLE history_sync(region INTEGER,type_id INTEGER,fetched INTEGER,expires INTEGER,PRIMARY KEY(region,type_id)); INSERT INTO history_sync VALUES({Amarr},99,{now - 10},{now + 1000});");
        Assert.Equal(MarketCacheKind.Partial, MarketCache.Inspect(file, Amarr, now).Kind);
        var sync = new Sync(_ => { }, CancellationToken.None);
        sync.SaveHistory(file, Amarr, 34, HistoryPayload((0, 118, 150), (1, 117, 100)), null);
        var series = Sync.CachedHistory(file, Amarr, 34)!;
        Assert.Equal(2, series.Days.Count);
        var other = Sync.CachedHistory(file, Amarr, 99)!;
        Assert.Empty(other.Days);
        Assert.Equal(now - 10, other.Fetched.ToUnixTimeSeconds());
        Assert.Equal(now + 1000, other.Expires.ToUnixTimeSeconds());
        Assert.Equal(2, Convert.ToInt64(Scalar(file, "SELECT count(*) FROM history_sync")));
        Assert.Equal("公开行情缓存（兼容结构待补齐）", Backup.Inspect(file).Kind);
        Assert.Equal(MarketCacheKind.Partial, MarketCache.Inspect(file, Amarr, now).Kind);
    }

    [Fact]
    public void Invalid_history_replacement_rolls_back_and_precanceled_write_is_a_noop()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedStation(file, Amarr, now);
        var sync = new Sync(_ => { }, CancellationToken.None);
        sync.SaveHistory(file, Amarr, 34, HistoryPayload((0, 118, 150), (1, 117, 100)), null);
        byte[] before = File.ReadAllBytes(file);
        var original = Sync.CachedHistory(file, Amarr, 34)!;
        var duplicateDays = HistoryPayload((0, 118, 150), (0, 119, 200));
        var duplicate = Assert.Throws<InvalidDataException>(() => sync.SaveHistory(file, Amarr, 34, duplicateDays, null));
        Assert.Contains("日期重复", duplicate.Message);
        Assert.Equal(before, File.ReadAllBytes(file));
        var afterInvalid = Sync.CachedHistory(file, Amarr, 34)!;
        Assert.Equal(original.Days, afterInvalid.Days);
        Assert.Equal(original.Fetched, afterInvalid.Fetched);
        Assert.Equal(original.Expires, afterInvalid.Expires);

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var stopped = new Sync(_ => { }, cancel.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => stopped.SaveHistory(file, Amarr, 34, HistoryPayload((2, 100, 50)), null));
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(original.Days, Sync.CachedHistory(file, Amarr, 34)!.Days);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("mixed")]
    [InlineData("corrupt")]
    [InlineData("readonly")]
    public async Task History_download_preflight_rejects_before_request_or_modification(string kind)
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        if (kind == "readonly") SeedStation(file, Amarr, now);
        else if (kind == "mixed")
        {
            SeedStation(file, Amarr, now);
            Execute(file, "CREATE TABLE notes(id INTEGER PRIMARY KEY, body TEXT); INSERT INTO notes VALUES(1,'keep');");
        }
        else if (kind == "legacy") Execute(file, "CREATE TABLE characters(character_id INTEGER PRIMARY KEY,name TEXT); INSERT INTO characters VALUES(7,'synthetic');");
        else File.WriteAllBytes(file, Encoding.UTF8.GetBytes("this is not a sqlite market cache"));
        byte[] before = File.ReadAllBytes(file);
        var objects = kind == "corrupt" ? null : SchemaObjects(file);
        if (kind == "readonly") File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        try
        {
            int requests = 0;
            var payload = HistoryPayload((0, 118, 150));
            var sync = new Sync(_ => { }, CancellationToken.None, null, (region, type, _) => { requests++; return Task.FromResult((payload, (DateTimeOffset?)null)); });
            var error = await Record.ExceptionAsync(() => sync.DownloadHistory(file, Amarr, 34));
            if (kind == "readonly")
            {
                var denied = Assert.IsType<IOException>(error);
                Assert.Contains("只读", denied.Message);
            }
            else
            {
                var refused = Assert.IsType<InvalidDataException>(error);
                Assert.Contains("公开行情缓存", refused.Message);
            }
            Assert.Equal(0, requests);
            Assert.Equal(before, File.ReadAllBytes(file));
            if (objects != null) Assert.Equal(objects, SchemaObjects(file));
        }
        finally { if (kind == "readonly") File.SetAttributes(file, FileAttributes.Normal); }
    }

    [Theory]
    [InlineData("missing-hub-sync")]
    [InlineData("missing-hub-orders")]
    [InlineData("missing-market-history")]
    [InlineData("empty-sqlite")]
    public void Existing_readers_and_backup_identify_incomplete_public_cache_without_raw_missing_table_errors(string kind)
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        if (kind == "empty-sqlite") CreateEmptySqlite(file);
        else
        {
            SeedBoth(file, now);
            Execute(file, $"DROP TABLE {kind["missing-".Length..].Replace('-', '_')};");
        }
        byte[] before = File.ReadAllBytes(file);
        var item = new Item(34, "三钛合金", "Tritanium", "矿物", 1);
        var limits = new Limits(Cash: 1000, Cargo: 10, Tax: 0, Slip: 0, Freight: 0);

        var scan = Data.Scan(file, [item], Jita, Amarr, limits, old: false, default);
        Assert.Empty(scan.Deals);
        Assert.Contains("缺少公开行情表", scan.Status);

        var depth = Depth.Read(file, 34, "吉他", Jita, "艾玛", Amarr);
        var appraisal = Appraisal.Calculate([item], "34 1", file, Jita, Amarr, default);
        var valued = Assert.Single(appraisal.Rows);
        if (kind == "missing-market-history")
        {
            Assert.DoesNotContain("缺少", depth.Risk);
            Assert.Equal(5, depth.Origin.Ask); Assert.Equal(7, depth.Destination.Bid);
            Assert.Equal(5, valued.Purchase); Assert.Equal(7, valued.Sale);
            Assert.DoesNotContain("缺少公开行情表", appraisal.Source);
            Assert.Equal("公开行情缓存（兼容结构待补齐）", Backup.Inspect(file).Kind);
        }
        else
        {
            Assert.Null(depth.Outbound);
            Assert.Contains("缺少公开行情表", depth.Risk);
            Assert.Null(valued.Purchase); Assert.Null(valued.Sale);
            Assert.Contains("缺少公开行情表", appraisal.Source);
            if (kind == "empty-sqlite")
            {
                var unrecognized = Assert.Throws<InvalidDataException>(() => Backup.Inspect(file));
                Assert.Contains("未识别", unrecognized.Message);
            }
            else Assert.Equal("公开行情缓存（兼容结构待补齐）", Backup.Inspect(file).Kind);
        }
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.True(MarketCache.Inspect(file, Jita, now).Kind != MarketCacheKind.Complete);
    }

    [Fact]
    public void Corrupt_database_is_not_swallowed_as_an_incomplete_cache_by_other_readers()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        File.WriteAllBytes(file, Encoding.UTF8.GetBytes("this is not a sqlite market cache"));
        byte[] before = File.ReadAllBytes(file);
        var item = new Item(34, "三钛合金", "Tritanium", "矿物", 1);
        var limits = new Limits(Cash: 1000, Cargo: 10, Tax: 0, Slip: 0, Freight: 0);
        Assert.IsType<SqliteException>(Record.Exception(() => Data.Scan(file, [item], Jita, Amarr, limits, false, default)));
        Assert.IsType<SqliteException>(Record.Exception(() => Depth.Read(file, 34, "吉他", Jita, "艾玛", Amarr)));
        Assert.IsType<SqliteException>(Record.Exception(() => Appraisal.Calculate([item], "34 1", file, Jita, Amarr, default)));
        Assert.IsType<SqliteException>(Record.Exception(() => Sync.CachedHistory(file, Amarr, 34)));
        Assert.Throws<SqliteException>(() => Backup.Inspect(file));
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public void History_cache_reader_returns_unavailable_when_its_data_table_is_missing()
    {
        using var folder = new TempFolder();
        string file = folder.File();
        long now = Now();
        SeedStation(file, Amarr, now);
        using (var json = System.Text.Json.JsonDocument.Parse($"[{{\"date\":\"{DateTime.UtcNow:yyyy-MM-dd}\",\"average\":5,\"volume\":150}}]"))
            new Sync(_ => { }, CancellationToken.None).SaveHistory(file, Amarr, 34, json.RootElement, null);
        Execute(file, "DROP TABLE market_history;");
        byte[] before = File.ReadAllBytes(file);
        Assert.Null(Sync.CachedHistory(file, Amarr, 34));
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal("公开行情缓存（兼容结构待补齐）", Backup.Inspect(file).Kind);
    }

    static List<string> SchemaObjects(string file)
    {
        using var db = new SqliteConnection(ConnectionString(file));
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT type || ':' || name || ':' || tbl_name FROM sqlite_master ORDER BY type,name";
        List<string> result = [];
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    static string Scalar(string file, string sql)
    {
        using var db = new SqliteConnection(ConnectionString(file));
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar())!;
    }
}
