using System.Net;
using MaoshaPort.Common;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Http;

namespace MaoshaPort.Tests;

internal static class FactionWarfareTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("fw: overview, systems, detail, history, kills and insurgency fixtures", FixtureChecks);
        runner.Add("fw: service endpoints, query strings and defaults", ServiceRoutes);
        runner.Add("fw: missing system surfaces structured API error", NotFound);
        runner.Add("fw: overview front segments and summary order", OverviewRules);
        runner.Add("fw: warzone line/state/search/sort filters", WarzoneFilters);
        runner.Add("fw: insurgency grouping and campaign filters", InsurgencyRules);
        runner.Add("fw: flip pagination avoids splitting equal observed_at groups", FlipPagination);
        runner.Add("fw: colors, labels and threshold formatting", PresentationRules);
    }

    private static void FixtureChecks()
    {
        var overview = Fixtures.Read<FwOverview>("fw_overview.json");
        AssertEx.Equal(6, overview.Factions.Count);
        AssertEx.Equal(12, overview.Wars.Count);
        AssertEx.Equal(2, overview.Fronts.Count);
        AssertEx.Equal(4, overview.Summary.Count);
        AssertEx.Equal(6, overview.Stats.Count);
        AssertEx.Equal(228207399L, overview.Stats[0].VpTotal);
        var systems = Fixtures.Read<FwSystemsResponse>("fw_systems.json");
        AssertEx.Equal(160, systems.Systems.Count);
        AssertEx.Equal(4, systems.Factions.Count);
        var huola = systems.Systems.Single(system => system.System.Id == 30003067);
        AssertEx.Equal(84.15, huola.Progress);
        AssertEx.Equal(75000L, huola.VictoryPointsThreshold);
        AssertEx.Equal("霍拉", huola.System.Name.Zh);
        AssertEx.Equal("command", huola.Line);
        AssertEx.Equal(0, huola.EnemyNeighbours.Count);
        AssertEx.Equal(63, systems.Systems.Sum(system => system.EnemyNeighbours.Count));
        var detail = Fixtures.Read<FwSystemDetailResponse>("fw_system_detail.json");
        AssertEx.Equal(30003067L, detail.System.System.Id);
        AssertEx.Equal(2, detail.Factions.Count);
        AssertEx.Equal(3, detail.Neighbours.Count);
        AssertEx.Equal(2, detail.Flips.Count);
        AssertEx.True(detail.Flips[0].System is null);
        AssertEx.True(detail.Neighbours[0].Fw);
        AssertEx.False(detail.Neighbours[0].Enemy);
        var history = Fixtures.Read<FwHistoryResponse>("fw_history_24h.json");
        AssertEx.Equal(20, history.Points.Count);
        AssertEx.Equal(88.81, history.Points[0].Progress);
        AssertEx.True(history.Points.Zip(history.Points.Skip(1)).All(pair => pair.First.Time <= pair.Second.Time));
        var kills = Fixtures.Read<FwKillsResponse>("fw_kills_24h.json");
        AssertEx.Equal(60, kills.StepMinutes);
        AssertEx.Equal(24, kills.Buckets.Count);
        AssertEx.Equal(2, kills.Buckets[0].Kills);
        var flips = Fixtures.Read<FwFlipsResponse>("fw_flips.json");
        AssertEx.Equal(6, flips.Factions.Count);
        AssertEx.Equal(27, flips.Flips.Count);
        AssertEx.Equal(30002092L, flips.Flips[0].System!.Id);
        AssertEx.Equal(500002L, flips.Flips[0].FromFactionId);
        AssertEx.Equal(500003L, flips.Flips[0].ToFactionId);
        var insurgency = Fixtures.Read<FwInsurgencyResponse>("fw_insurgency.json");
        AssertEx.Equal(6, insurgency.Factions.Count);
        AssertEx.Equal(2, insurgency.Campaigns.Count);
        AssertEx.Equal(183L, insurgency.Campaigns[0].CampaignId);
        AssertEx.Equal("ACTIVE", insurgency.Campaigns[0].State);
        AssertEx.Equal("", insurgency.Campaigns[0].EndAt);
        AssertEx.Equal<DateTimeOffset?>(null, insurgency.Campaigns[0].EndAtTime);
        AssertEx.Equal(11, insurgency.Campaigns[0].CorruptionThreshold);
        AssertEx.Equal(17, insurgency.Campaigns[0].Systems.Count);
        AssertEx.Equal(6, insurgency.Campaigns[0].Corrupted);
        AssertEx.Equal("Isoma", insurgency.Campaigns[0].Origin.Constellation.En);
    }

    private static async Task ServiceRoutes()
    {
        var overview = Fixtures.Read<FwOverview>("fw_overview.json");
        var systems = Fixtures.Read<FwSystemsResponse>("fw_systems.json");
        var detail = Fixtures.Read<FwSystemDetailResponse>("fw_system_detail.json");
        var history = Fixtures.Read<FwHistoryResponse>("fw_history_24h.json");
        var kills = Fixtures.Read<FwKillsResponse>("fw_kills_24h.json");
        var flips = Fixtures.Read<FwFlipsResponse>("fw_flips.json");
        var insurgency = Fixtures.Read<FwInsurgencyResponse>("fw_insurgency.json");
        var handler = new MockHandler().Json(overview).Json(systems).Json(systems).Json(detail).Json(history).Json(kills).Json(flips).Json(insurgency);
        using var http = new MaoshaHttpClient(new MaoshaClientOptions { BaseUri = new Uri("https://example.test/"), HttpMessageHandler = handler });
        var service = new FactionWarfareService(http);
        AssertEx.Equal(6, (await service.GetOverviewAsync()).Factions.Count);
        AssertEx.Equal(160, (await service.GetSystemsAsync()).Systems.Count);
        await service.GetSystemsAsync(500003, "front", "contested");
        AssertEx.Equal(2, (await service.GetSystemAsync(30003067)).Flips.Count);
        await service.GetSystemHistoryAsync(30003067, FwRanges.Day);
        await service.GetSystemKillsAsync(30003067);
        await service.GetFlipsAsync(FwRanges.Week, "2026-12-16T13:54:00.323423Z", 3);
        AssertEx.Equal(2, (await service.GetInsurgencyAsync()).Campaigns.Count);
        AssertEx.Equal(8, handler.Requests.Count);
        AssertEx.Equal("/api/fw/v1/overview", handler.Requests[0].PathAndQuery);
        AssertEx.Equal("/api/fw/v1/systems", handler.Requests[1].PathAndQuery);
        AssertEx.Equal("/api/fw/v1/systems?faction=500003&line=front&contested=contested", handler.Requests[2].PathAndQuery);
        AssertEx.Equal("/api/fw/v1/systems/30003067", handler.Requests[3].PathAndQuery);
        AssertEx.Equal("/api/fw/v1/systems/30003067/history?range=24h", handler.Requests[4].PathAndQuery);
        AssertEx.Equal("/api/fw/v1/systems/30003067/kills?range=24h", handler.Requests[5].PathAndQuery);
        AssertEx.Equal("/api/fw/v1/flips?range=7d&before=2026-12-16T13%3A54%3A00.323423Z&limit=3", handler.Requests[6].PathAndQuery);
        AssertEx.Equal("/api/fw/v1/insurgency", handler.Requests[7].PathAndQuery);
        await AssertEx.ThrowsAsync<ArgumentOutOfRangeException>(() => service.GetSystemAsync(-1));
    }

    private static async Task NotFound()
    {
        var handler = new MockHandler().Json(new { code = "not_found", message = "星系不在当前战区" }, HttpStatusCode.NotFound);
        using var http = new MaoshaHttpClient(new MaoshaClientOptions { BaseUri = new Uri("https://example.test/"), HttpMessageHandler = handler });
        var error = await AssertEx.ThrowsAsync<MaoshaApiException>(() => new FactionWarfareService(http).GetSystemAsync(999999));
        AssertEx.True(error.IsNotFound);
        AssertEx.Equal("not_found", error.Code);
        AssertEx.Equal("星系不在当前战区", error.Message);
    }

    private static void OverviewRules()
    {
        var overview = Fixtures.Read<FwOverview>("fw_overview.json");
        var segments = FactionWarfareInsights.BuildFrontSegments(overview.Fronts[0]);
        AssertEx.SequenceEqual(new long[] { 500001, 500001, 500004, 500004 }, segments.Select(segment => segment.FactionId));
        AssertEx.SequenceEqual(new[] { 37, 26, 8, 19 }, segments.Select(segment => segment.Count));
        AssertEx.SequenceEqual(new[] { false, true, true, false }, segments.Select(segment => segment.Contested));
        AssertEx.SequenceEqual(new long[] { 500001, 500004, 500002, 500003 }, FactionWarfareInsights.OrderSummaries(overview).Select(summary => summary.FactionId));
    }

    private static void WarzoneFilters()
    {
        var systems = Fixtures.Read<FwSystemsResponse>("fw_systems.json").Systems;
        var all = FactionWarfareInsights.FilterWarzoneSystems(systems);
        AssertEx.Equal(160, all.Count);
        AssertEx.True(all.Zip(all.Skip(1)).All(pair => pair.First.Progress >= pair.Second.Progress));
        var front = FactionWarfareInsights.FilterWarzoneSystems(systems, line: FwLines.Front);
        AssertEx.Equal(38, front.Count);
        AssertEx.True(front.All(system => system.Line == FwLines.Front));
        var contested = FactionWarfareInsights.FilterWarzoneSystems(systems, contested: FwStates.Contested);
        AssertEx.Equal(70, contested.Count);
        AssertEx.True(contested.All(system => system.Contested == FwStates.Contested));
        var combined = FactionWarfareInsights.FilterWarzoneSystems(systems, FwLines.Command, FwStates.Contested, sort: "kills_24h");
        AssertEx.True(combined.Count > 0 && combined.All(system => system.Line == FwLines.Command && system.Contested == FwStates.Contested));
        AssertEx.True(combined.Zip(combined.Skip(1)).All(pair => pair.First.Kills24h >= pair.Second.Kills24h));
        var byName = FactionWarfareInsights.FilterWarzoneSystems(systems, search: "  HuOlA ", sort: "name");
        AssertEx.Equal(1, byName.Count);
        AssertEx.Equal(30003067L, byName[0].System.Id);
        var byChinese = FactionWarfareInsights.FilterWarzoneSystems(systems, search: " 霍拉 ");
        AssertEx.Equal(30003067L, byChinese.Single().System.Id);
        var none = FactionWarfareInsights.FilterWarzoneSystems(systems, FwLines.Rear, FwStates.Captured, "no such system");
        AssertEx.Equal(0, none.Count);
        var byChange = FactionWarfareInsights.FilterWarzoneSystems(systems, sort: "progress_24h");
        AssertEx.True(byChange.Zip(byChange.Skip(1)).All(pair => pair.First.Progress24h >= pair.Second.Progress24h));
    }

    private static void InsurgencyRules()
    {
        var data = Fixtures.Read<FwInsurgencyResponse>("fw_insurgency.json");
        var groups = FactionWarfareInsights.GroupCampaigns(data.Campaigns);
        AssertEx.Equal(2, groups.Count);
        AssertEx.Equal(500010L, groups[0].PirateFactionId);
        AssertEx.Equal(1, groups[0].Campaigns.Count);
        AssertEx.Equal(17, groups[0].SystemCount);
        AssertEx.Equal(500011L, groups[1].PirateFactionId);
        AssertEx.Equal(16, groups[1].SystemCount);
        var campaign = data.Campaigns[0];
        var sorted = FactionWarfareInsights.FilterCampaignSystems(campaign.Systems);
        AssertEx.Equal(17, sorted.Count);
        AssertEx.True(sorted.Zip(sorted.Skip(1)).All(pair => pair.First.CorruptionPct >= pair.Second.CorruptionPct));
        var sortedSuppression = FactionWarfareInsights.FilterCampaignSystems(campaign.Systems, sort: "suppression_pct");
        AssertEx.True(sortedSuppression.Zip(sortedSuppression.Skip(1)).All(pair => pair.First.SuppressionPct >= pair.Second.SuppressionPct));
        var front = FactionWarfareInsights.FilterCampaignSystems(campaign.Systems, FwLines.Front, "nag");
        AssertEx.Equal(1, front.Count);
        AssertEx.Equal("Nagamanen", front[0].System.Name.En);
        AssertEx.Equal(5, FactionWarfareInsights.FilterCampaignSystems(campaign.Systems, line: FwLines.Front).Count);
        AssertEx.Near(54.54545, FactionWarfareInsights.ThresholdPercent(campaign.Corrupted, campaign.CorruptionThreshold), 1e-4);
        AssertEx.Equal(0, FactionWarfareInsights.ThresholdPercent(3, 0));
        AssertEx.Equal(100, FactionWarfareInsights.ThresholdPercent(15, 11));
    }

    private static async Task FlipPagination()
    {
        List<FwSystemFlip> Make(int count, Func<int, DateTimeOffset> time)
            => Enumerable.Range(0, count).Select(i => new FwSystemFlip { ObservedAt = time(i), FromFactionId = 1, ToFactionId = 2 }).ToList();

        var start = new DateTimeOffset(2026, 12, 18, 20, 0, 0, TimeSpan.Zero);
        // 60 distinct rows: fetch only the 51-row probe and return 50 rows with HasMore.
        var handler = new MockHandler().Json(new FwFlipsResponse { Flips = Make(60, i => start.AddMinutes(-i)) });
        using (var client = Client(handler))
        {
            var chunk = await client.FactionWarfare.GetFlipsChunkAsync("7d");
            AssertEx.Equal(50, chunk.Flips.Count);
            AssertEx.True(chunk.HasMore);
            AssertEx.Equal("/api/fw/v1/flips?range=7d&limit=51", handler.Requests[0].PathAndQuery);
            AssertEx.Equal(1, handler.Requests.Count);
        }

        // Exactly 50 rows is the end, and no second request is needed.
        handler = new MockHandler().Json(new FwFlipsResponse { Flips = Make(50, i => start.AddMinutes(-i)) });
        using (var client = Client(handler))
        {
            var chunk = await client.FactionWarfare.GetFlipsChunkAsync();
            AssertEx.Equal(50, chunk.Flips.Count);
            AssertEx.False(chunk.HasMore);
            AssertEx.Equal(1, handler.Requests.Count);
        }

        // Rows 50 and 51 share a timestamp. The client widens to 200 and returns the entire tied group.
        var tieTime = start.AddHours(-1);
        var wide = Make(120, i => i < 49 ? start.AddMinutes(-i) : i < 104 ? tieTime : tieTime.AddSeconds(-(i - 103)));
        handler = new MockHandler()
            .Json(new FwFlipsResponse { Flips = Make(51, i => i < 49 ? start.AddMinutes(-i) : tieTime) })
            .Json(new FwFlipsResponse { Flips = wide });
        using (var client = Client(handler))
        {
            var chunk = await client.FactionWarfare.GetFlipsChunkAsync("24h", "cursor");
            AssertEx.Equal(104, chunk.Flips.Count);
            AssertEx.True(chunk.HasMore);
            AssertEx.Equal("/api/fw/v1/flips?range=24h&before=cursor&limit=51", handler.Requests[0].PathAndQuery);
            AssertEx.Equal("/api/fw/v1/flips?range=24h&before=cursor&limit=200", handler.Requests[1].PathAndQuery);
            AssertEx.Equal(49, chunk.Flips.Count(flip => flip.ObservedAt > tieTime));
            AssertEx.Equal(55, chunk.Flips.Count(flip => flip.ObservedAt == tieTime));
        }

        // A tie group that reaches the 200-row cap reports HasMore even though no later timestamp was seen.
        var capped = Make(200, i => i < 49 ? start.AddMinutes(-i) : tieTime);
        handler = new MockHandler()
            .Json(new FwFlipsResponse { Flips = Make(51, i => i < 49 ? start.AddMinutes(-i) : tieTime) })
            .Json(new FwFlipsResponse { Flips = capped });
        using (var client = Client(handler))
        {
            var chunk = await client.FactionWarfare.GetFlipsChunkAsync();
            AssertEx.Equal(200, chunk.Flips.Count);
            AssertEx.True(chunk.HasMore);
        }

        // Tie group ends before the cap and nothing follows: no more pages.
        var tail = Make(80, i => i < 49 ? start.AddMinutes(-i) : tieTime);
        handler = new MockHandler()
            .Json(new FwFlipsResponse { Flips = Make(51, i => i < 49 ? start.AddMinutes(-i) : tieTime) })
            .Json(new FwFlipsResponse { Flips = tail });
        using (var client = Client(handler))
        {
            var chunk = await client.FactionWarfare.GetFlipsChunkAsync();
            AssertEx.Equal(80, chunk.Flips.Count);
            AssertEx.False(chunk.HasMore);
        }
    }

    private static void PresentationRules()
    {
        AssertEx.Equal("#00acd1", FactionWarfareInsights.FactionColor(500001));
        AssertEx.Equal("#cd923b", FactionWarfareInsights.FactionColor(500003));
        AssertEx.Equal("#777d81", FactionWarfareInsights.FactionColor(42));
        AssertEx.Equal("#FF454B", FactionWarfareInsights.LineColor("front"));
        AssertEx.Equal("#FFB845", FactionWarfareInsights.LineColor("command"));
        AssertEx.Equal("84.2%", FactionWarfareInsights.FormatPercent(84.15));
        AssertEx.Equal("+1.9", GameFormat.FormatSignedPercent(1.86));
        AssertEx.Equal("-4.7", GameFormat.FormatSignedPercent(-4.66));
        AssertEx.Equal("争夺中", FactionWarfareInsights.StateLabel("contested"));
        AssertEx.Equal("Frontline", FactionWarfareInsights.LineLabel("front", english: true));
        var overview = Fixtures.Read<FwOverview>("fw_overview.json");
        AssertEx.Equal("加达里合众国", FactionWarfareInsights.FactionName(overview.Factions, 500001));
        AssertEx.Equal("Caldari State", FactionWarfareInsights.FactionName(overview.Factions, 500001, "en-US"));
        AssertEx.Equal<string?>(null, FactionWarfareInsights.FactionName(overview.Factions, 999));
    }

    private static MaoshaClient Client(MockHandler handler)
        => new(new MaoshaClientOptions
        {
            BaseUri = new Uri("https://example.test/"),
            HttpMessageHandler = handler,
            GetRetryDelay = TimeSpan.Zero,
        });
}
