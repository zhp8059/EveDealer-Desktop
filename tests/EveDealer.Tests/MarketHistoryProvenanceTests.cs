using System.Net;
using System.Net.Http;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;

namespace EveDealer.Tests;

public sealed class MarketHistoryProvenanceTests
{
    const int Region = 10000043, Type = 2001;

    sealed class HistoryEsi : IEsiClient
    {
        public string Body { get; set; } = "";
        public DateTimeOffset? Expires { get; set; }
        public HttpClient RawHttpClient { get; } = new();
        public Task<EsiResponse> GetAsync(string path, Dictionary<string, string>? query = null, string? bearerToken = null, int maxRetries = 2, CancellationToken ct = default) =>
            Task.FromResult(new EsiResponse(HttpStatusCode.OK, Body, null, null, null, Expires, "\"synthetic\""));
        public Task<EsiResponse> PostAsync(string path, object payload, Dictionary<string, string>? query = null, string? bearerToken = null, int maxRetries = 2, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public void Dispose() => RawHttpClient.Dispose();
    }

    static string History(string date,double average=118,long volume=3000) =>
        $$"""[{"date":"{{date}}","average":{{average}},"highest":{{average + 2}},"lowest":{{average - 2}},"order_count":5,"volume":{{volume}}}]""";

    [Fact]
    public async Task Network_history_sync_records_fetched_and_expiry_and_replaces_vanished_days()
    {
        var temp = Directory.CreateTempSubdirectory("eve-history-provenance-");
        try
        {
            using var db = new DealerDb(Path.Combine(temp.FullName, "dealer.db"));
            using var esi = new HistoryEsi();
            var sync = new MarketSyncService(esi, db);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            esi.Body = "[" + History(today.ToString("yyyy-MM-dd")).Trim('[', ']') + "," + History(today.AddDays(-1).ToString("yyyy-MM-dd"), 117, 2900).Trim('[', ']') + "]";
            esi.Expires = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds());
            long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var rows = await sync.SyncHistoryAsync(Region, Type);
            long after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            Assert.Equal(2, rows.Count);
            var provenance = Assert.Single(db.LoadMarketHistoryFreshness(Region));
            Assert.Equal(Type, provenance.Key);
            Assert.InRange(provenance.Value.Fetched, before, after);
            Assert.Equal(esi.Expires!.Value.ToUnixTimeSeconds(), provenance.Value.Expires);
            Assert.Equal(2, db.GetTypeHistory(Region, Type).Count);

            esi.Body = History(today.ToString("yyyy-MM-dd"), 119, 3100);
            esi.Expires = DateTimeOffset.UtcNow.AddMinutes(5);
            long secondBefore = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await sync.SyncHistoryAsync(Region, Type);
            long secondAfter = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            provenance = Assert.Single(db.LoadMarketHistoryFreshness(Region));
            Assert.InRange(provenance.Value.Fetched, secondBefore, secondAfter);
            long nextUtcDay = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(1), TimeSpan.Zero).ToUnixTimeSeconds();
            Assert.Equal(nextUtcDay, provenance.Value.Expires);
            var stored = Assert.Single(db.GetTypeHistory(Region, Type));
            Assert.Equal(today.ToString("yyyy-MM-dd"), stored.Date);
            Assert.Equal(119.0, stored.Average, 8);
            Assert.Equal(3100L, stored.Volume);
        }
        finally { try { temp.Delete(true); } catch { } }
    }

    [Fact]
    public void Provenance_write_validates_pairs_times_and_nonempty_rows()
    {
        var temp = Directory.CreateTempSubdirectory("eve-history-provenance-");
        try
        {
            using var db = new DealerDb(Path.Combine(temp.FullName, "dealer.db"));
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            MarketHistoryRow[] rows = [new(Region, Type, "2026-12-20", 118, 120, 116, 5, 3000)];
            Assert.Throws<ArgumentException>(() => db.UpsertMarketHistory(Region, Type, rows, now, null));
            Assert.Throws<ArgumentException>(() => db.UpsertMarketHistory(Region, Type, rows, null, now + 60));
            Assert.Throws<ArgumentException>(() => db.UpsertMarketHistory(Region, Type, rows, 0, now + 60));
            Assert.Throws<ArgumentException>(() => db.UpsertMarketHistory(Region, Type, rows, now, now));
            Assert.Throws<InvalidDataException>(() => db.UpsertMarketHistory(Region, Type, [], now, now + 60));
            Assert.Empty(db.LoadMarketHistoryFreshness(Region));
        }
        finally { try { temp.Delete(true); } catch { } }
    }
}
