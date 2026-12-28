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
        public List<(string Path,string? TypeId)> Requests { get; } = [];
        public HttpClient RawHttpClient { get; } = new();
        public Task<EsiResponse> GetAsync(string path, Dictionary<string, string>? query = null, string? bearerToken = null, int maxRetries = 2, CancellationToken ct = default)
        {
            Requests.Add((path,query is not null && query.TryGetValue("type_id",out var type)?type:null));
            return Task.FromResult(new EsiResponse(HttpStatusCode.OK, Body, null, null, null, Expires, "\"synthetic\""));
        }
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
            var today = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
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
            // A five-minute response can extend past midnight. Use the recorded fetch day even if the test crosses UTC midnight.
            static long NextMidnight(long fetched) => new DateTimeOffset(
                DateTimeOffset.FromUnixTimeSeconds(fetched).UtcDateTime.Date.AddDays(1)).ToUnixTimeSeconds();
            Assert.Equal(Math.Max(NextMidnight(provenance.Value.Fetched), esi.Expires.Value.ToUnixTimeSeconds()), provenance.Value.Expires);
            var stored = Assert.Single(db.GetTypeHistory(Region, Type));
            Assert.Equal(today.ToString("yyyy-MM-dd"), stored.Date);
            Assert.Equal(119.0, stored.Average, 8);
            Assert.Equal(3100L, stored.Volume);

            esi.Expires = null;
            await sync.SyncHistoryAsync(Region, Type);
            var unstamped = Assert.Single(db.LoadMarketHistoryFreshness(Region)).Value;
            Assert.Equal(NextMidnight(unstamped.Fetched), unstamped.Expires);
            foreach(string invalid in new[]{
                $"[{esi.Body[1..^1]},{esi.Body[1..^1]}]",
                """[{"date":"2026-01-01","average":100}]""",
                """[{"date":"2026-01-01","average":-1,"volume":1}]"""})
            {
                esi.Body=invalid;
                await Assert.ThrowsAsync<InvalidDataException>(()=>sync.SyncHistoryAsync(Region,Type));
                Assert.Equal(stored,Assert.Single(db.GetTypeHistory(Region,Type)));
                Assert.Equal(unstamped,db.LoadMarketHistoryFreshness(Region)[Type]);
            }
            esi.Body="[]";
            await Assert.ThrowsAsync<InvalidDataException>(()=>sync.SyncHistoryAsync(Region,Type));
            Assert.Equal(unstamped,db.LoadMarketHistoryFreshness(Region)[Type]);
            Assert.Equal(stored,Assert.Single(db.GetTypeHistory(Region,Type)));
            Assert.Empty(await sync.SyncHistoryAsync(Region,Type+1));
            Assert.Empty(db.GetTypeHistory(Region,Type+1,out var checkedAt));
            Assert.True(checkedAt>0);
            Assert.Equal(RegionalHistoryState.NoTrades,new TradeEngine(db).CompareRegionalHistory(Type+1,7).Single(r=>r.RegionId==Region).State);
        }
        finally { try { temp.Delete(true); } catch { } }
    }

    [Fact]
    public void RouteHistoryScopesVolumeAndExpiryToTheSameQuotedItems()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"history.db"));
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var yesterday=DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1).ToString("O");
            foreach(var id in new[]{Type,Type+1})
                db.UpsertMarketHistory(Region,id,[new(Region,id,yesterday,100,101,99,2,300)],now,now+600);
            db.UpsertMarketHistory(Region,Type+2,[],now,now+600,confirmedEmpty:true);

            var scoped=db.LoadRecent30DayHistory(Region,true,out var expiry,[Type,Type+2,Type+3]);
            Assert.Equal(Type,Assert.Single(scoped).Key);
            Assert.Equal(10d,scoped[Type].DailyVolume);
            Assert.Equal(new[]{Type,Type+2},expiry!.Keys.Order());
            Assert.Equal(now+600,expiry[Type].Expires);
            Assert.Empty(db.LoadRecent30DayHistory(Region,true,out var empty,[]));
            Assert.Empty(empty!);
            var instant=db.LoadRecent30DayHistory(Region,false,out var none,[Type+1]);
            Assert.Equal(Type+1,Assert.Single(instant).Key);
            Assert.Null(none);
            Assert.Equal(2,db.LoadRecent30DayHistory(Region).Count);
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public async Task ListingHistory5749ResumesAfterRestartWithoutRepeatingSuccessfulItems()
    {
        const int origin=10000002, count=5749;
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var path=Path.Combine(dir.FullName,"test.db");
            var ids=Enumerable.Range(1,count).ToArray();
            var p=new TradeParams{ListingMode=true};
            using var esi=new HistoryEsi();
            string data=History(DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd"),200);
            using(var db=new DealerDb(path))
            {
                db.ReplaceSdeData("test",[new(1,25,"测试","Test")],
                    ids.Select(i=>new SdeTypeRecord(i,1,$"T{i}","",2,2,true,1)).ToArray(),[],[]);
                foreach(int region in new[]{origin,Region})
                    db.ReplaceHubOrders(region,1,ids.Select(i=>new HubOrderRow(region,i,i,false,region==origin?100:200,50,1)).ToArray());
                var scan=new TradeEngine(db).Scan(origin,Region,p);
                Assert.Equal(ids,scan.PendingListingHistory);
                var sync=new MarketSyncService(esi,db);
                foreach(var id in ids.Take(96))
                {
                    esi.Body=id==1?"[]":id==2?"[":data;
                    if(id==2)await Assert.ThrowsAsync<System.Text.Json.JsonException>(()=>sync.SyncHistoryAsync(Region,id));
                    else await sync.SyncHistoryAsync(Region,id);
                }
                using var stop=new CancellationTokenSource();
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>sync.SyncHistoryAsync(Region,97,stop.Token));
            }
            using var reopened=new DealerDb(path);
            var engine=new TradeEngine(reopened);
            var pending=engine.Scan(origin,Region,p).PendingListingHistory;
            Assert.Equal(ids.Skip(96).Prepend(2),pending);
            Assert.Equal(new[]{count},engine.Scan(origin,Region,p,$"T{count}").PendingListingHistory);
            esi.Requests.Clear();
            var resume=new MarketSyncService(esi,reopened);
            esi.Body=data;
            foreach(var batch in pending.Chunk(24))
                foreach(int id in batch)await resume.SyncHistoryAsync(Region,id);
            Assert.Equal(pending,esi.Requests.Select(r=>int.Parse(r.TypeId!)));
            var final=engine.Scan(origin,Region,p);
            Assert.Empty(final.PendingListingHistory);
            Assert.Equal(count-1,final.Opportunities.Count);
            Assert.DoesNotContain(final.Opportunities,x=>x.TypeId==1);
            var filtered=engine.Scan(origin,Region,p,$"T{count}");
            Assert.Empty(filtered.PendingListingHistory);
            Assert.Equal(final.Opportunities.Single(x=>x.TypeId==count).DailyVolume,Assert.Single(filtered.Opportunities).DailyVolume);
            var expiry=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+120;
            reopened.UpsertMarketHistory(Region,2,reopened.GetTypeHistory(Region,2),expiry-150,expiry);
            var order=engine.Scan(origin,Region,p).Opportunities.Single(x=>x.TypeId==2);
            Assert.True(order.CanLoad(expiry-1));
            Assert.False(order.CanLoad(expiry));
        }
        finally {dir.Delete(true);}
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

    [Fact]
    public void Five_hub_comparison_reports_states_and_window_weighted_average()
    {
        var temp = Directory.CreateTempSubdirectory("eve-regional-history-");
        try
        {
            using var db = new DealerDb(Path.Combine(temp.FullName, "dealer.db"));
            var at = DateTimeOffset.UtcNow;
            long now = at.ToUnixTimeSeconds();
            var today = DateOnly.FromDateTime(at.UtcDateTime);
            MarketHistoryRow Row(int region,int daysAgo,double avg,long vol)=>new(region,Type,today.AddDays(-daysAgo).ToString("yyyy-MM-dd"),avg,avg,avg,1,vol);
            db.UpsertMarketHistory(10000002,Type,[Row(10000002,1,100,10),Row(10000002,7,110,20),Row(10000002,8,999,100),Row(10000002,0,888,500)],now-100,now+3600);
            db.UpsertMarketHistory(10000043,Type,[Row(10000043,1,50,5)],now-7200,now-1);
            db.UpsertMarketHistory(10000032,Type,[Row(10000032,0,1,0)],now-100,now+3600);
            db.UpsertMarketHistory(10000030,Type,[Row(10000030,0,70,9)],now+3600,now+7200);

            var rows = new TradeEngine(db).CompareRegionalHistory(Type,7,at);
            Assert.Equal(["吉他","艾玛","多迪谢","伦斯","赫克"],rows.Select(r=>r.Hub));
            var jita = rows[0];
            Assert.Equal(RegionalHistoryState.Available,jita.State);
            Assert.Equal(30,jita.Volume);
            Assert.Equal((10*100.0+20*110.0)/30,jita.WeightedAveragePrice!.Value,8);
            Assert.Equal(now-100,jita.FetchedUnix);
            Assert.Equal(RegionalHistoryState.Expired,rows[1].State); Assert.Equal(5,rows[1].Volume); Assert.NotNull(rows[1].WeightedAveragePrice);
            Assert.Equal(RegionalHistoryState.NoTrades,rows[2].State); Assert.Equal(0,rows[2].Volume); Assert.Null(rows[2].WeightedAveragePrice);
            Assert.Equal(RegionalHistoryState.InvalidTime,rows[3].State); Assert.Null(rows[3].FetchedUnix); Assert.Null(rows[3].Volume);
            Assert.Equal(RegionalHistoryState.NotCached,rows[4].State); Assert.Null(rows[4].FetchedUnix);
            Assert.Equal("时间异常",rows[3].StateLabel);
        }
        finally { try { temp.Delete(true); } catch { } }
    }

    [Fact]
    public async Task Regional_backfill_fetches_only_missing_expired_or_invalid_hubs_and_preserves_fresh_ones()
    {
        var temp = Directory.CreateTempSubdirectory("eve-regional-refresh-");
        try
        {
            using var db = new DealerDb(Path.Combine(temp.FullName, "dealer.db"));
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var today = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
            MarketHistoryRow Row(int region,double avg,long vol)=>new(region,Type,today.ToString("yyyy-MM-dd"),avg,avg,avg,1,vol);
            db.UpsertMarketHistory(10000002,Type,[Row(10000002,100,10)],now-100,now+3600);
            db.UpsertMarketHistory(10000032,Type,[Row(10000032,1,0)],now-100,now+3600);
            db.UpsertMarketHistory(10000043,Type,[Row(10000043,50,5)],now-7200,now-1);

            using var esi = new HistoryEsi { Body=History(today.ToString("yyyy-MM-dd"),118,3000),Expires=DateTimeOffset.UtcNow.AddDays(3) };
            var sync = new MarketSyncService(esi,db);
            var progress=new List<string>();
            var result=await sync.SyncRegionalHistoriesAsync(Type,progress.Add);
            Assert.Equal(new RegionalHistoryRefreshResult(5,3,2),result);
            Assert.Equal(5,progress.Count);
            Assert.Equal(["10000043","10000030","10000042"],esi.Requests.Select(r=>r.Path.Split('/')[2]).ToArray());
            Assert.All(esi.Requests,r=>Assert.Equal(Type.ToString(),r.TypeId));

            var after=new TradeEngine(db).CompareRegionalHistory(Type,7);
            Assert.Equal(10,after[0].Volume);
            Assert.Equal(3000,after[1].Volume);
            Assert.Equal(0,after[2].Volume);
            Assert.Equal(RegionalHistoryState.NoTrades,after[2].State);
            Assert.Null(after[2].WeightedAveragePrice);
            Assert.Equal(3000,after[3].Volume);
            Assert.Equal(3000,after[4].Volume);
            Assert.Equal(RegionalHistoryState.Available,after[0].State);
            Assert.Equal(RegionalHistoryState.Available,after[1].State);
            Assert.Equal(RegionalHistoryState.Available,after[3].State);
            Assert.Equal(RegionalHistoryState.Available,after[4].State);
            Assert.Equal(100.0,after[0].WeightedAveragePrice!.Value,8);
            foreach(int i in new[]{1,3,4})Assert.Equal(118.0,after[i].WeightedAveragePrice!.Value,8);
        }
        finally { try { temp.Delete(true); } catch { } }
    }
}
