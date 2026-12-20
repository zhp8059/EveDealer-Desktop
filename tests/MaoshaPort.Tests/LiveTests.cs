using MaoshaPort.Dscan;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Http;
using MaoshaPort.Starmap;

namespace MaoshaPort.Tests;

/// <summary>Opt-in read-only checks against anonymous public maomao endpoints. No login or account data is used.</summary>
internal static class LiveTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("LIVE: portal, incursions and FW public reads", IncursionAndFactionWarfare);
        runner.Add("LIVE: starmap, routes, jump planning and read-only D-Scan", StarmapAndDscan);
    }

    private static MaoshaClient NewClient()
        => new(new MaoshaClientOptions { Timeout = TimeSpan.FromSeconds(30) });

    private static async Task IncursionAndFactionWarfare()
    {
        using var client = NewClient();
        var modules = await client.GetModulesAsync();
        foreach (var id in new[] { "dscan", "incursion", "fw", "map", "killmail" })
        {
            AssertEx.True(modules.Modules.Any(module => module.Id == id), $"Portal module {id} missing.");
        }

        var current = await client.Incursions.GetCurrentAsync();
        AssertEx.True(current.UpdatedAt > new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        if (current.Items.Count > 0)
        {
            var detail = await client.Incursions.GetDetailAsync(current.Items[0].Id);
            AssertEx.Equal(current.Items[0].Id, detail.Id);
            AssertEx.True(detail.History.Count > 0);
            AssertEx.True(detail.Systems.Count > 0);
        }

        var history = await client.Incursions.GetHistoryAsync(2);
        AssertEx.True(history.Items.Count <= 2);
        var mapSystems = await client.Incursions.GetSystemsAsync();
        AssertEx.True(mapSystems.Items.Count == current.Items.Sum(item => item.InfestedCount));

        var overview = await client.FactionWarfare.GetOverviewAsync();
        AssertEx.True(overview.Factions.Count >= 4);
        var systems = await client.FactionWarfare.GetSystemsAsync();
        AssertEx.True(systems.Systems.Count > 0);
        var target = systems.Systems[0].System.Id;
        var detailFw = await client.FactionWarfare.GetSystemAsync(target);
        AssertEx.Equal(target, detailFw.System.System.Id);
        var historyFw = await client.FactionWarfare.GetSystemHistoryAsync(target, FwRanges.Day);
        AssertEx.True(historyFw.Points.Count > 0);
        var kills = await client.FactionWarfare.GetSystemKillsAsync(target, FwRanges.Day);
        AssertEx.True(kills.Buckets.Count > 0 && kills.StepMinutes > 0);
        var chunk = await client.FactionWarfare.GetFlipsChunkAsync(FwRanges.Week);
        AssertEx.True(chunk.Flips.Count <= 200);
        var insurgency = await client.FactionWarfare.GetInsurgencyAsync();
        AssertEx.True(insurgency.Factions.Count >= 4);
        Console.WriteLine($"      incursions={current.Items.Count}, fwSystems={systems.Systems.Count}, flips(7d)={chunk.Flips.Count}, campaigns={insurgency.Campaigns.Count}");
    }

    private static async Task StarmapAndDscan()
    {
        using var client = NewClient();
        var starmap = await client.Starmap.GetStarmapAsync();
        var index = new StarmapIndex(starmap);
        AssertEx.True(starmap.Systems.Count > 5000);
        AssertEx.True(index.SystemsById.ContainsKey(30000142));
        var ships = await client.Starmap.GetJumpShipsAsync();
        AssertEx.True(ships.Ships.Any(ship => ship.TypeId == 23757));
        var route = await client.Starmap.GetRouteAsync(new MapRouteQuery { From = 30000142, To = 30002187 });
        AssertEx.True(route.Jumps > 0 && route.Systems.Count == route.Jumps + 1);
        var range = await client.Starmap.GetJumpRangeAsync(23757, 30000142, 5);
        AssertEx.True(range.RangeLy > 0 && range.Systems.Count > 0);
        var jump = await client.Starmap.GetJumpRouteAsync(new JumpRouteQuery { From = 30000142, To = 30002718 });
        AssertEx.True(jump.Hops.Count > 0 && jump.TotalFuel > 0);
        Console.WriteLine($"      systems={starmap.Systems.Count}, gateJumps={route.Jumps}, jumpHops={jump.Hops.Count}, fuel={jump.TotalFuel}");

        var scanId = Environment.GetEnvironmentVariable("MAOSHA_LIVE_DSCAN_ID") ?? "ym1mGEBD";
        try
        {
            var scan = await client.Dscan.GetAsync(scanId);
            AssertEx.Equal(scanId, scan.Id);
            var aggregate = DscanAnalyzer.Aggregate(scan.Ship?.Items ?? new List<DscanShipItem>());
            AssertEx.True(aggregate.Totals.Ships >= 0);
            Console.WriteLine($"      dscan={scan.Id}, views={scan.ViewCount}, ships={aggregate.Totals.Ships}, localChars={scan.Local?.Characters.Count ?? 0}");
        }
        catch (MaoshaApiException ex) when (ex.IsNotFound)
        {
            Console.WriteLine($"      dscan check skipped: public diagnostic sample '{scanId}' is no longer retained; set MAOSHA_LIVE_DSCAN_ID to your own sample");
        }

    }
}
