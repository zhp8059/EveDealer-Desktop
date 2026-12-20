using System.Net;
using MaoshaPort.Http;
using MaoshaPort.Incursion;

namespace MaoshaPort.Tests;

internal static class IncursionTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("incursion: live fixtures deserialize with nanosecond timestamps", FixtureChecks);
        runner.Add("incursion: service paths and history cursor", ServiceRoutes);
        runner.Add("incursion: missing detail throws not_found API error", NotFound);
        runner.Add("incursion: influence, sovereignty, duration and unobserved-spawn rules", Insights);
    }

    private static void FixtureChecks()
    {
        var current = Fixtures.Read<IncursionListResponse>("incursions.json");
        AssertEx.Equal(4, current.Items.Count);
        AssertEx.Equal(20L, current.Items[0].Id);
        AssertEx.Equal("established", current.Items[0].State);
        AssertEx.Equal("萨沙共和国", current.Items[0].Faction.Name.Resolve());
        AssertEx.Equal(8, current.Items[0].InfestedCount);
        AssertEx.Equal("withdrawing", current.Items[1].State);
        AssertEx.Equal(9, current.Items[0].Losses24h.Count);
        AssertEx.Near(312253812.84, current.Items[0].Losses24h.Value, 1e-4);
        AssertEx.Equal(DateTimeOffset.Parse("2026-12-18T05:49:00.19755Z"), current.Items[0].BossSeenAt);
        AssertEx.Equal<DateTimeOffset?>(null, current.Items[0].MobilizingAt);

        var detail = Fixtures.Read<IncursionDetail>("incursion_detail_20.json");
        AssertEx.Equal(8, detail.Systems.Count);
        AssertEx.Equal(311, detail.History.Count);
        AssertEx.Equal(9, detail.LossesHourly.Count);
        AssertEx.Equal(43, detail.LossesTotal.Count);
        AssertEx.Equal<DateTimeOffset?>(null, detail.EndedAt);
        AssertEx.Equal(new DateTimeOffset(2026, 12, 17, 0, 9, 0, TimeSpan.Zero).AddTicks(1880580), detail.FirstSeenAt);
        AssertEx.True(detail.Systems[0].Staging);
        AssertEx.False(detail.Systems[1].Staging);
        AssertEx.Equal("established", detail.History[^1].State);

        var history = Fixtures.Read<IncursionHistoryResponse>("incursion_history.json");
        AssertEx.Equal(17, history.Items.Count);
        AssertEx.Equal<string?>(null, history.NextBefore);
        var unobserved = history.Items.Single(item => item.Id == 1);
        AssertEx.False(unobserved.SpawnObserved);
        AssertEx.Equal("Goonswarm Federation", unobserved.Sov.AllianceName);
        AssertEx.True(history.Items.All(item => item.EndedAt > item.FirstSeenAt));

        var systems = Fixtures.Read<IncursionSystemsResponse>("incursion_systems.json");
        AssertEx.Equal(32, systems.Items.Count);
        AssertEx.Equal(4, systems.Items.Count(item => item.Role == "staging"));
        AssertEx.Equal(5, systems.Items.Count(item => item.Role == "infested" && item.State == "withdrawing"));
        AssertEx.True(systems.Items.Any(item => item.SolarSystemId == 30003696 && item.IncursionId == 21 && item.HasBoss));
    }

    private static async Task ServiceRoutes()
    {
        var list = Fixtures.Read<IncursionListResponse>("incursions.json");
        var history = Fixtures.Read<IncursionHistoryResponse>("incursion_history.json");
        var systems = Fixtures.Read<IncursionSystemsResponse>("incursion_systems.json");
        var handler = new MockHandler().Json(list).Json(history).Json(systems);
        using var http = new MaoshaHttpClient(new MaoshaClientOptions { BaseUri = new Uri("https://example.test/"), HttpMessageHandler = handler });
        var service = new IncursionService(http);
        var current = await service.GetCurrentAsync();
        AssertEx.Equal(4, current.Items.Count);
        var page = await service.GetHistoryAsync(2, "2026-12-17T19:34:00.192078Z_15");
        AssertEx.Equal(17, page.Items.Count);
        var allSystems = await service.GetSystemsAsync();
        AssertEx.Equal(32, allSystems.Items.Count);
        AssertEx.Equal("/api/incursion/v1/incursions", handler.Requests[0].PathAndQuery);
        AssertEx.Equal("/api/incursion/v1/history?limit=2&before=2026-12-17T19%3A34%3A00.192078Z_15", handler.Requests[1].PathAndQuery);
        AssertEx.Equal("/api/incursion/v1/systems", handler.Requests[2].PathAndQuery);
        await AssertEx.ThrowsAsync<ArgumentOutOfRangeException>(() => service.GetDetailAsync(0));
        AssertEx.Equal(3, handler.Requests.Count);
    }

    private static async Task NotFound()
    {
        var handler = new MockHandler().Json(new { code = "not_found", message = "入侵不存在" }, HttpStatusCode.NotFound);
        using var http = new MaoshaHttpClient(new MaoshaClientOptions { BaseUri = new Uri("https://example.test/"), HttpMessageHandler = handler });
        var service = new IncursionService(http);
        var error = await AssertEx.ThrowsAsync<MaoshaApiException>(() => service.GetDetailAsync(999999));
        AssertEx.True(error.IsNotFound);
        AssertEx.Equal("入侵不存在", error.Message);
        AssertEx.Equal("/api/incursion/v1/incursions/999999", handler.Requests[0].PathAndQuery);
    }

    private static void Insights()
    {
        var detail = Fixtures.Read<IncursionDetail>("incursion_detail_20.json");
        var history = Fixtures.Read<IncursionHistoryResponse>("incursion_history.json");
        var current = Fixtures.Read<IncursionListResponse>("incursions.json");
        var fixedNow = new DateTimeOffset(2026, 12, 18, 21, 32, 0, TimeSpan.Zero);
        AssertEx.Equal("1d 21h", IncursionInsights.FormatDuration(detail, fixedNow));
        AssertEx.Equal("≥ 4d 14h", IncursionInsights.FormatDuration(history.Items.Single(item => item.Id == 1)));
        AssertEx.Equal("100%", IncursionInsights.FormatInfluence(1));
        AssertEx.Equal("12.3%", IncursionInsights.FormatInfluence(0.12345));
        AssertEx.Equal("Sigma Grindset", IncursionInsights.SovereigntyName(detail.Sov));
        AssertEx.Equal("艾玛帝国", IncursionInsights.SovereigntyName(current.Items[1].Sov));
        AssertEx.Equal("已结束", IncursionInsights.StateLabel("ended"));
        AssertEx.Equal("Withdrawing", IncursionInsights.StateLabel("withdrawing", english: true));
        AssertEx.Equal("ended", IncursionInsights.EffectiveState(new IncursionDetail { EndedAt = fixedNow }));
        AssertEx.Equal("#af3736", IncursionInsights.StateColor("withdrawing"));
        AssertEx.Equal("#e0605f", IncursionInsights.StateColor("withdrawing", forStatusText: true));
        var unobserved = history.Items.Single(item => item.Id == 1);
        var label = IncursionInsights.SpawnLabel(unobserved);
        AssertEx.True(label.StartsWith("早于 ", StringComparison.Ordinal), label);
        var observed = current.Items[0];
        var stage = IncursionInsights.StageLabel(observed, observed.BossSeenAt);
        AssertEx.True(stage!.StartsWith("2026-12-", StringComparison.Ordinal));
    }
}
