using System.Net;
using System.Text.Json;
using MaoshaPort.Common;
using MaoshaPort.Dscan;
using MaoshaPort.Http;

namespace MaoshaPort.Tests;

internal static class DscanTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("dscan: input detector matches ship/local rules", InputDetector);
        runner.Add("dscan: manual payload uses recon ship order and positive counts", ManualPayload);
        runner.Add("dscan: aggregate totals, capitals, categories and group ordering", AggregateRules);
        runner.Add("dscan: on-grid aggregation uses on_grid counts", OnGridAggregate);
        runner.Add("dscan: create sends payload, returns fixture and remembers token", CreateAsync);
        runner.Add("dscan: update supplies stored X-Dscan-Token and mode", UpdateAsync);
        runner.Add("dscan: forbidden update surfaces structured API error", ForbiddenUpdate);
        runner.Add("dscan: recent cache validates, sorts, limits and persists", RecentCache);
        runner.Add("dscan: legacy string token in JSON file remains readable", LegacyToken);
        runner.Add("dscan: threat request chunks ship types and keeps first pilots", ThreatChunking);
    }

    private static void InputDetector()
    {
        var ship = string.Join("\r\n", "11961\t1\tHuginn\t12 km", "11961\t1\tHuginn\t-", "too few\tcols",
            "+20125\t\tCurse\t0 km", "", "not-tabbed", "30000142\t1\tJita\t5 km");
        var result = DscanAnalyzer.AnalyzeInput(ship);
        AssertEx.Equal(6, result.LineCount);
        AssertEx.True(result.IsShipScan);
        AssertEx.Equal(3, result.OnGridCount);
        AssertEx.SequenceEqual(new[] { "Huginn", "Huginn", "Curse", "Jita" }, result.Entries);
        var mixed=DscanAnalyzer.AnalyzeInput("1\t\tName\t-\r\t1\t\tWrong\t1 km\r2\tX\tEmpty\t\r0\tA\tB\t2 km");
        AssertEx.Equal(4, mixed.LineCount);
        AssertEx.Equal(0, mixed.OnGridCount);
        AssertEx.SequenceEqual(new[] { "Name" }, mixed.Entries);
        AssertEx.SequenceEqual(new[] { "Ada", "Scout" }, DscanAnalyzer.AnalyzeInput(" Ada \rada\nScout").Entries);
        var local = DscanAnalyzer.AnalyzeInput("\n Alice \r\nBob\n\n");
        AssertEx.Equal(2, local.LineCount);
        AssertEx.False(local.IsShipScan);
        AssertEx.Equal(0, local.OnGridCount);
        AssertEx.Equal(0, DscanAnalyzer.AnalyzeInput("  \n\t").LineCount);
        AssertEx.Equal(1, DscanAnalyzer.AnalyzeInput("000\tx\ty\tz\n1\tx\ty\tz").OnGridCount);
    }

    private static void ManualPayload()
    {
        var counts = new Dictionary<long, int> { [11959] = 2, [11961] = 3, [20125] = 0, [97904] = 4, [999] = 5 };
        var payload = DscanAnalyzer.BuildManualPayload(counts);
        AssertEx.SequenceEqual(new long[] { 11961, 11959, 97904 }, payload.Select(entry => entry.TypeId));
        AssertEx.SequenceEqual(new[] { 3, 2, 4 }, payload.Select(entry => entry.Count));
        AssertEx.SequenceEqual(new long[] { 11961, 11971, 11959, 20125, 97904 }, DscanAnalyzer.ReconShips.Select(ship => ship.TypeId));
    }

    private static void AggregateRules()
    {
        DscanShipItem Item(long type, long group, string cls, bool capital, int total, int onGrid = 0)
            => new() { TypeId = type, GroupId = group, GroupName = new LocalizedText { En = "G" + group, Zh = "组" + group }, Class = cls, Capital = capital, Total = total, OnGrid = onGrid };

        var items = new[]
        {
            Item(1, 10, "ship", false, 5, 2),
            Item(2, 11, "ship", false, 3, 1),
            Item(3, 12, "ship", true, 4, 4),
            Item(4, 12, "ship", true, 2, 1),
            Item(5, 13, "structure", false, 6, 5),
            Item(6, 14, "misc", false, 7, 0),
            Item(7, 10, "ship", false, 0, 0),
        };
        var aggregate = DscanAnalyzer.Aggregate(items);
        AssertEx.SequenceEqual(new long[] { 7, 6, 5, 4, 3, 2 }, aggregate.Ships.Concat(aggregate.Structures).Concat(aggregate.Misc).Select(row => row.Count).OrderByDescending(x => x));
        AssertEx.Equal(14L, aggregate.Totals.Ships);
        AssertEx.Equal(6L, aggregate.Totals.Capitals);
        AssertEx.Equal(6L, aggregate.Totals.Structures);
        AssertEx.Equal(7L, aggregate.Totals.Misc);
        AssertEx.SequenceEqual(new long[] { 10, 11, 12 }, aggregate.Groups.Select(group => group.Id));
        AssertEx.Equal(6L, aggregate.Groups[2].Count);
        AssertEx.SequenceEqual(new long[] { 3, 4 }, aggregate.Groups[2].Rows.Select(row => row.Item.TypeId));
        AssertEx.Equal("组10", aggregate.Groups[0].Name.Resolve());
    }

    private static void OnGridAggregate()
    {
        var items = new[]
        {
            new DscanShipItem { TypeId = 1, GroupId = 10, Class = "ship", Total = 5, OnGrid = 2 },
            new DscanShipItem { TypeId = 2, GroupId = 11, Class = "ship", Total = 3, OnGrid = 1 },
            new DscanShipItem { TypeId = 3, GroupId = 12, Class = "ship", Capital = true, Total = 4, OnGrid = 4 },
            new DscanShipItem { TypeId = 4, GroupId = 12, Class = "ship", Capital = true, Total = 2, OnGrid = 1 },
            new DscanShipItem { TypeId = 5, GroupId = 13, Class = "structure", Total = 6, OnGrid = 5 },
            new DscanShipItem { TypeId = 6, GroupId = 14, Class = "misc", Total = 7, OnGrid = 0 },
        };
        var aggregate = DscanAnalyzer.Aggregate(items, onGridOnly: true);
        AssertEx.Equal(8L, aggregate.Totals.Ships);
        AssertEx.Equal(5L, aggregate.Totals.Capitals);
        AssertEx.Equal(5L, aggregate.Totals.Structures);
        AssertEx.Equal(0L, aggregate.Totals.Misc);
        AssertEx.SequenceEqual(new long[] { 10, 11, 12 }, aggregate.Groups.Select(group => group.Id));
        AssertEx.Equal(5L, aggregate.Groups.First(group => group.Capital).Count);
        AssertEx.Equal(0, aggregate.Misc.Count);
    }

    private static async Task CreateAsync()
    {
        var fixture = Fixtures.Read<DscanCreateResponse>("dscan_create.json");
        var handler = new MockHandler().Json(fixture);
        using var client = NewClient(handler);
        var response = await client.Dscan.CreateAsync(new DscanCreateRequest
        {
            Data = "",
            Manual = { new DscanManualEntry { TypeId = 11961, Count = 1 } },
        });
        AssertEx.Equal("ym1mGEBD", response.Id);
        AssertEx.Equal(1, handler.Requests.Count);
        var request = handler.Requests[0];
        AssertEx.Equal("POST", request.Method);
        AssertEx.Equal("/api/dscan/v1/scans", request.PathAndQuery);
        AssertEx.Equal("REDACTED_EDIT_TOKEN", client.Dscan.EditTokens.GetToken("ym1mGEBD"));
        var payload = JsonDocument.Parse(request.Body).RootElement;
        AssertEx.Equal("", payload.GetProperty("data").GetString());
        AssertEx.Equal(11961L, payload.GetProperty("manual")[0].GetProperty("type_id").GetInt64());
        AssertEx.Equal(1, client.Dscan.EditTokens.GetRecent().Count);
        AssertEx.Equal(1, client.Dscan.EditTokens.GetRecent()[0].Ships);
    }

    private static async Task UpdateAsync()
    {
        var fixture = Fixtures.Read<DscanCreateResponse>("dscan_create.json");
        var detail = Fixtures.Read<DscanScan>("dscan_local_resolved.json");
        var handler = new MockHandler().Json(fixture).Json(detail);
        using var client = NewClient(handler);
        await client.Dscan.CreateAsync(new DscanCreateRequest());
        var updated = await client.Dscan.UpdateAsync("ym1mGEBD", new DscanUpdateRequest
        {
            Data = "11961\t1\tHuginn\t12 km",
            Manual = { new DscanManualEntry { TypeId = 11959, Count = 2 } },
            Mode = DscanUpdateModes.Append,
        });
        AssertEx.Equal(2, handler.Requests.Count);
        var request = handler.Requests[1];
        AssertEx.Equal("POST", request.Method);
        AssertEx.Equal("/api/dscan/v1/scans/ym1mGEBD/update", request.PathAndQuery);
        AssertEx.Equal("REDACTED_EDIT_TOKEN", request.DscanToken);
        var payload = JsonDocument.Parse(request.Body).RootElement;
        AssertEx.Equal("append", payload.GetProperty("mode").GetString());
        AssertEx.Equal(2, payload.GetProperty("manual")[0].GetProperty("count").GetInt32());
        AssertEx.Equal(1, updated.Local!.Characters.Count);
        AssertEx.Equal("Chribba", updated.Local.Characters[0].Name);
        AssertEx.Equal("REDACTED_EDIT_TOKEN", client.Dscan.EditTokens.GetToken("ym1mGEBD"));
        AssertEx.Equal(1, client.Dscan.EditTokens.GetRecent()[0].Characters);
    }

    private static async Task ForbiddenUpdate()
    {
        var handler = new MockHandler().Json(new { code = "forbidden", message = "没有编辑此扫描的权限" }, HttpStatusCode.Forbidden);
        using var client = NewClient(handler);
        var error = await AssertEx.ThrowsAsync<MaoshaApiException>(() =>
            client.Dscan.UpdateAsync("missing", new DscanUpdateRequest { Mode = "replace" }));
        AssertEx.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        AssertEx.Equal("forbidden", error.Code);
        AssertEx.Equal("没有编辑此扫描的权限", error.Message);
        AssertEx.Equal(1, handler.Requests.Count);
    }

    private static void RecentCache()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "maosha-dscan-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new DscanEditTokenStore(path);
            var start = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
            for (var index = 0; index < 12; index++)
            {
                var scan = new DscanScan
                {
                    Id = "s" + index,
                    CreatedAt = start.AddMinutes(index),
                    Local = index % 2 == 0 ? new DscanLocalSummary { Characters = { new DscanLocalCharacter { Id = 1 } } } : null,
                    Ship = new DscanShipSummary
                    {
                        System = new DscanSystemInfo { Id = 30000142, Name = new LocalizedText { En = "Jita", Zh = "吉他" }, Security = 0.946 },
                        Items =
                        {
                            new DscanShipItem { TypeId = 670, GroupId = 547, Class = "ship", Capital = true, Total = 2 },
                            new DscanShipItem { TypeId = 587, GroupId = 25, Class = "ship", Total = 3 },
                        },
                    },
                };
                store.Remember("s" + index, "token" + index, scan);
            }

            var recent = store.GetRecent();
            AssertEx.Equal(10, recent.Count);
            AssertEx.Equal("s11", recent[0].Id);
            AssertEx.Equal("s2", recent[9].Id);
            AssertEx.Equal("token11", store.GetToken("s11"));
            AssertEx.Equal(5, recent[1].Ships, "ships includes the capital subset");
            AssertEx.Equal(2, recent[1].Capitals);
            AssertEx.Equal(1, recent[1].Characters);
            AssertEx.Equal(0, recent[0].Characters);
            AssertEx.Equal("吉他", recent[0].System!.Name.Resolve());
            AssertEx.Equal(0, store.GetRecent(0).Count);

            store.Remember("bad", "", new DscanScan());
            AssertEx.Equal<string?>(null, store.GetToken("bad"));
            var reloaded = new DscanEditTokenStore(path);
            AssertEx.Equal("token11", reloaded.GetToken("s11"));
            AssertEx.Equal(10, reloaded.GetRecent().Count);
            AssertEx.Equal("吉他", reloaded.GetRecent()[0].System!.Name.Zh);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static void LegacyToken()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "maosha-legacy-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{\"oldscan\":\"legacy-token\",\"broken\":{\"created_at\":\"nope\"}}");
            var store = new DscanEditTokenStore(path);
            AssertEx.Equal("legacy-token", store.GetToken("oldscan"));
            AssertEx.Equal(0, store.GetRecent().Count);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static async Task ThreatChunking()
    {
        var handler = new MockHandler();
        var call = 0;
        for (var index = 0; index < 3; index++)
        {
            var chunkIndex = index;
            handler.Enqueue(request =>
            {
                call++;
                var payload = JsonSerializer.Deserialize<DscanThreatRequest>(request.Content!.ReadAsStringAsync().Result, JsonOptions.Default)!;
                if (chunkIndex == 0)
                {
                    AssertEx.Equal(500, payload.ShipTypeIds.Count);
                    AssertEx.Equal(1000L, payload.ShipTypeIds[0]);
                    AssertEx.Equal(500, payload.CharacterIds.Count);
                    AssertEx.Equal(30000142L, payload.SystemId);
                }
                else if (chunkIndex == 1)
                {
                    AssertEx.Equal(500, payload.ShipTypeIds.Count);
                    AssertEx.Equal(1500L, payload.ShipTypeIds[0]);
                }
                else
                {
                    AssertEx.Equal(200, payload.ShipTypeIds.Count);
                    AssertEx.Equal(2000L, payload.ShipTypeIds[0]);
                }

                var response = new DscanThreatResult
                {
                    Pilots = chunkIndex == 0 ? new List<DscanThreatPilot> { new() { CharacterId = 42, Level = 3, Score = 12.5, Flags = { "recon" } } } : new List<DscanThreatPilot>(),
                    Ships = new List<DscanThreatShip> { new() { TypeId = 1000 + chunkIndex, Pilots = { new DscanThreatShipPilot { CharacterId = 42, LastAt = DateTimeOffset.UnixEpoch } } } },
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(response, JsonOptions.Default)) };
            });
        }

        using var client = NewClient(handler);
        var scan = new DscanScan
        {
            Ship = new DscanShipSummary
            {
                System = new DscanSystemInfo { Id = 30000142 },
                Items = Enumerable.Range(0, 1200).Select(i => new DscanShipItem { TypeId = 1000 + i, Class = "ship" }).ToList(),
            },
            Local = new DscanLocalSummary { Characters = Enumerable.Range(0, 505).Select(i => new DscanLocalCharacter { Id = i + 1 }).ToList() },
        };
        var threat = await client.Dscan.GetThreatAsync(scan);
        AssertEx.Equal(3, call);
        AssertEx.Equal(1, threat!.Pilots.Count);
        AssertEx.Equal(12.5, threat.Pilots[0].Score);
        AssertEx.Equal("recon", threat.Pilots[0].Flags[0]);
        AssertEx.Equal(3, threat.Ships.Count);
        AssertEx.Equal(3, handler.Requests.Count);
        AssertEx.Equal("/api/killmail/v1/threat", handler.Requests[0].PathAndQuery);
        AssertEx.True(await client.Dscan.GetThreatAsync(new DscanScan { Local = new DscanLocalSummary() }) is null);
        AssertEx.Equal(3, handler.Requests.Count);
    }

    private static MaoshaClient NewClient(MockHandler handler)
        => new(new MaoshaClientOptions
        {
            BaseUri = new Uri("https://example.test/"),
            HttpMessageHandler = handler,
            GetRetryDelay = TimeSpan.Zero,
        });
}
