using System.Net;
using MaoshaPort.Common;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Http;
using MaoshaPort.Incursion;
using MaoshaPort.Starmap;

namespace MaoshaPort.Tests;

internal static class StarmapTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("starmap: live fixture builds system/region/constellation/jump indexes", IndexFixture);
        runner.Add("starmap: search, neighbours, region labels and 2D/3D coordinates", LookupAndCoordinates);
        runner.Add("starmap: jump range, jump route and gate route fixtures", PlanningFixtures);
        runner.Add("starmap: FW and incursion overlay edge builders", OverlayEdges);
        runner.Add("starmap: incursion markers, FW arcs and color precedence", VisualRules);
        runner.Add("starmap: security/region colors and multiplier helpers", ColorRules);
        runner.Add("starmap: jump formulas and fuel/wait/fatigue formatters", JumpFormatters);
        runner.Add("starmap: service paths, optional lists and API error", ServiceRoutes);
    }

    private static void IndexFixture()
    {
        var data = Fixtures.Read<StarmapResponse>("starmap.json");
        AssertEx.Equal(3857798L, data.BuildNumber);
        AssertEx.Equal(5485, data.Systems.Count);
        AssertEx.Equal(70, data.Regions.Count);
        AssertEx.Equal(799, data.Constellations.Count);
        AssertEx.Equal(6991, data.Jumps.Count);
        var index = new StarmapIndex(data);
        AssertEx.Equal(5485, index.SystemsById.Count);
        AssertEx.Equal(3, data.Systems[0].Position.Length);
        AssertEx.Equal(2, data.Systems[0].Position2d.Length);
        var totalDirected = data.Systems.Sum(system => index.GetNeighbourIds(system.Id).Count);
        AssertEx.Equal(data.Jumps.Count * 2, totalDirected);
        AssertEx.True(index.GetNeighbourIds(30000142).All(id => index.SystemsById.ContainsKey(id)));
    }

    private static void LookupAndCoordinates()
    {
        var index = new StarmapIndex(Fixtures.Read<StarmapResponse>("starmap.json"));
        var jita = index.SystemsById[30000142];
        AssertEx.Equal("Jita", jita.Name.En);
        AssertEx.Equal("吉他", jita.Name.Zh);
        AssertEx.Equal(0.946, jita.Security);
        AssertEx.Equal(10000002L, jita.RegionId);
        AssertEx.Equal("The Forge", index.RegionName(jita.RegionId, "en-US"));
        AssertEx.Equal("Kimotoro", index.ConstellationName(jita.Id, "en-US"));
        var found = index.SearchSystems("  JiTa ");
        AssertEx.Equal(30000142L, found.Single().Id);
        AssertEx.Equal(30000142L, index.SearchSystems(" 吉他 ").Single().Id);
        AssertEx.Equal(30000142L, index.SearchSystems("吉他 JITA").Single().Id);
        AssertEx.Equal(5485, index.SearchSystems("").Count);
        AssertEx.Equal(0, index.SearchSystems("no-such-system-xyz").Count);
        var neighbours = index.GetNeighboursBySecurity(jita.Id);
        AssertEx.Equal(7, neighbours.Count);
        AssertEx.SequenceEqual(new[] { "Ikuchi", "Niyabainen", "Perimeter", "New Caldari", "Maurasi" }, neighbours.Take(5).Select(system => system.Name.En));
        AssertEx.True(neighbours.Zip(neighbours.Skip(1)).All(pair => pair.First.Security >= pair.Second.Security));

        var threeD = StarmapIndex.ToScenePosition(jita, twoDimensional: false);
        AssertEx.Equal(new MapPosition(-13.643, 6.422, -12.417), threeD);
        var twoD = StarmapIndex.ToScenePosition(jita, twoDimensional: true);
        AssertEx.Equal(new MapPosition(-4.561, 0, -18.894), twoD);
        AssertEx.Equal(threeD, StarmapAnalyzer.GetScenePosition(index, jita.Id, false));
        AssertEx.Throws<KeyNotFoundException>(() => StarmapAnalyzer.GetScenePosition(index, 42, false));
    }

    private static void PlanningFixtures()
    {
        var ships = Fixtures.Read<JumpShipsResponse>("jump_ships.json");
        AssertEx.Equal(56, ships.Ships.Count);
        var archon = ships.Ships.Single(ship => ship.TypeId == 23757);
        var marshal = ships.Ships.Single(ship => ship.TypeId == 44996);
        AssertEx.Equal("Archon", archon.Name.En);
        AssertEx.Near(3.5, archon.BaseRangeLy);
        AssertEx.Near(3000, archon.FuelPerLy);
        AssertEx.Equal(16274L, archon.FuelTypeId);
        AssertEx.Near(0.25, marshal.FatigueMultiplier);
        AssertEx.True(ships.Ships.Any(ship => ship.GroupId == JumpPlannerSettings.JumpFreighterGroupId));

        var range = Fixtures.Read<JumpRangeResponse>("jump_range_archon.json");
        AssertEx.Equal(7, range.RangeLy);
        AssertEx.Equal(41, range.Systems.Count);
        AssertEx.Equal(30000203L, range.Systems[0].Id);
        AssertEx.Near(4.532, range.Systems[0].DistanceLy);
        AssertEx.True(range.Systems.Zip(range.Systems.Skip(1)).All(pair => pair.First.DistanceLy <= pair.Second.DistanceLy));

        var jump = Fixtures.Read<JumpRouteResponse>("jump_route_multi.json");
        AssertEx.Equal(7, jump.RangeLy);
        AssertEx.Equal(3, jump.Hops.Count);
        AssertEx.Equal(26331, jump.TotalFuel);
        AssertEx.Near(17.553, jump.TotalLy);
        AssertEx.Near(14.2, jump.WaitMinutes);
        AssertEx.Near(6.491, jump.Hops[0].DistanceLy);
        AssertEx.Near(9738, jump.Hops[0].Fuel);
        AssertEx.Near(300, jump.Hops[1].FatigueMinutes);
        AssertEx.SequenceEqual(new long[] { 30000142, 30002691, 30002088, 30003067 }, StarmapAnalyzer.GetJumpRouteSystemIds(jump));

        var gate = Fixtures.Read<GateRouteResponse>("route_shortest.json");
        AssertEx.Equal(11, gate.Jumps);
        AssertEx.Equal(12, gate.Systems.Count);
        AssertEx.Equal(30000142L, gate.Systems[0]);
        AssertEx.Equal(30002187L, gate.Systems[^1]);
        var index = new StarmapIndex(Fixtures.Read<StarmapResponse>("starmap.json"));
        AssertEx.True(StarmapAnalyzer.UnsafeRouteSystems(gate.Systems, index).All(id => GameFormat.NormalizeSecurity(index.SystemsById[id].Security) < 0.5));
    }

    private static void OverlayEdges()
    {
        var index = new StarmapIndex(Fixtures.Read<StarmapResponse>("starmap.json"));
        var fw = StarmapAnalyzer.BuildFwOverlay(index, Fixtures.Read<FwSystemsResponse>("fw_systems.json"));
        AssertEx.Equal(160, fw.Systems.Count);
        AssertEx.Equal(32, fw.FrontEdges.Count);
        AssertEx.Equal(32, fw.FrontEdges.Select(edge => edge.From < edge.To ? (edge.From, edge.To) : (edge.To, edge.From)).Distinct().Count());
        foreach (var (from, to) in fw.FrontEdges)
        {
            AssertEx.True(index.GetNeighbourIds(from).Contains(to));
            AssertEx.True(fw.Systems[from].EnemyNeighbours.Contains(to));
        }

        var incursion = StarmapAnalyzer.BuildIncursionOverlay(index, Fixtures.Read<IncursionSystemsResponse>("incursion_systems.json"));
        AssertEx.Equal(32, incursion.Systems.Count);
        AssertEx.Equal(34, incursion.Edges.Count);
        AssertEx.True(incursion.Edges.All(edge => edge.From < edge.To
            && index.GetNeighbourIds(edge.From).Contains(edge.To)
            && incursion.Systems[edge.From].IncursionId == incursion.Systems[edge.To].IncursionId));
        AssertEx.Equal(34, incursion.Edges.Distinct().Count());
    }

    private static void VisualRules()
    {
        var index = new StarmapIndex(Fixtures.Read<StarmapResponse>("starmap.json"));
        var fw = StarmapAnalyzer.BuildFwOverlay(index, Fixtures.Read<FwSystemsResponse>("fw_systems.json"));
        var inc = StarmapAnalyzer.BuildIncursionOverlay(index, Fixtures.Read<IncursionSystemsResponse>("incursion_systems.json"));
        var counts = inc.Systems.Keys.Select(id => StarmapAnalyzer.GetIncursionMarker(inc, id)).GroupBy(marker => marker).ToDictionary(group => group.Key, group => group.Count());
        AssertEx.Equal(28, counts[1]);
        AssertEx.Equal(0, counts.GetValueOrDefault(2));
        AssertEx.Equal(4, counts[3]);
        AssertEx.Equal(0, StarmapAnalyzer.GetIncursionMarker(inc, 30000142));
        AssertEx.Equal(0, StarmapAnalyzer.GetIncursionMarker(null, 30003696));
        var stagingWithBoss = inc.Systems.First(pair => pair.Value.Role == "staging" && pair.Value.HasBoss && pair.Value.State == "established");
        AssertEx.Equal(3, StarmapAnalyzer.GetIncursionMarker(inc, stagingWithBoss.Key));
        var stagingWithoutBoss = new IncursionMapOverlay { Systems = { [1] = new IncursionSystemState { Role = "staging", HasBoss = false } } };
        AssertEx.Equal(2, StarmapAnalyzer.GetIncursionMarker(stagingWithoutBoss, 1));
        AssertEx.Equal(3, StarmapAnalyzer.GetIncursionMarker(new IncursionMapOverlay { Systems = { [2] = new IncursionSystemState { Role = "staging", HasBoss = true } } }, 2));

        var huola = fw.Systems[30003067];
        var arc = StarmapAnalyzer.GetFwArc(huola);
        AssertEx.Equal(2, arc.RadiusTier);
        AssertEx.Near(0.8415, arc.Progress);
        AssertEx.Equal("#cd923b", arc.FactionColor);
        AssertEx.Equal(0, StarmapAnalyzer.GetFwArc(null).RadiusTier);
        AssertEx.Equal(3, StarmapAnalyzer.GetFwArc(fw.Systems.Values.First(info => info.Line == "front")).RadiusTier);
        AssertEx.Equal(1, StarmapAnalyzer.GetFwArc(fw.Systems.Values.First(info => info.Line == "rear")).RadiusTier);

        AssertEx.Equal("#414547", StarmapAnalyzer.GetFwColor(null, FwMapColorMode.Occupier));
        AssertEx.Equal("#FFB845", StarmapAnalyzer.GetFwColor(huola, FwMapColorMode.Line));
        AssertEx.Equal("#FF454B", StarmapAnalyzer.GetFwColor(fw.Systems.Values.First(info => info.Line == "front"), FwMapColorMode.Line));
        AssertEx.Equal("#cd923b", StarmapAnalyzer.GetFwColor(huola, FwMapColorMode.Occupier));
        AssertEx.Equal("#414547", StarmapAnalyzer.GetFwColor(new FwSystem { Progress = 0 }, FwMapColorMode.Progress));
        AssertEx.Equal("#FFB845", StarmapAnalyzer.GetFwColor(new FwSystem { Progress = 50 }, FwMapColorMode.Progress));
        AssertEx.Equal("#FF454B", StarmapAnalyzer.GetFwColor(new FwSystem { Progress = 100 }, FwMapColorMode.Progress));
        AssertEx.Equal("#414547", StarmapAnalyzer.GetFwColor(new FwSystem { Progress = -5 }, FwMapColorMode.Progress));

        var jita = index.SystemsById[30000142];
        AssertEx.Equal(GameFormat.SecurityColor(jita.Security), StarmapAnalyzer.GetPointColor(jita));
        var incSystem = index.SystemsById[stagingWithBoss.Key];
        AssertEx.Equal("#60b358", StarmapAnalyzer.GetPointColor(incSystem, fwOverlay: fw, incursionOverlay: inc));
        AssertEx.Equal("#414547", StarmapAnalyzer.GetPointColor(jita, fwOverlay: fw, incursionOverlay: inc));
        AssertEx.Equal("#cd923b", StarmapAnalyzer.GetPointColor(index.SystemsById[30003067], fwOverlay: fw));
        AssertEx.Equal("#414547", StarmapAnalyzer.GetPointColor(jita, fwOverlay: fw));
        AssertEx.Equal(StarmapAnalyzer.MultiplyHex(GameFormat.SecurityColor(jita.Security), 0.16), StarmapAnalyzer.GetPointColor(jita, highlighted: new HashSet<long>()));
        AssertEx.Equal(GameFormat.SecurityColor(jita.Security), StarmapAnalyzer.GetPointColor(jita, highlighted: new HashSet<long> { jita.Id }));
    }

    private static void ColorRules()
    {
        AssertEx.Equal("#8D3163", GameFormat.SecurityColor(-0.5));
        AssertEx.Equal("#8D3163", GameFormat.SecurityColor(0));
        AssertEx.Equal("#731F1F", GameFormat.SecurityColor(0.01));
        AssertEx.Equal("#731F1F", GameFormat.SecurityColor(0.05));
        AssertEx.Equal("#F5FF83", GameFormat.SecurityColor(0.5));
        AssertEx.Equal("#2C75E1", GameFormat.SecurityColor(1));
        AssertEx.Equal("#2C75E1", GameFormat.SecurityColor(0.999));
        AssertEx.Near(0.1, GameFormat.NormalizeSecurity(0.04));
        AssertEx.Near(0.3, GameFormat.NormalizeSecurity(0.33));
        AssertEx.Near(-0.5, GameFormat.NormalizeSecurity(-0.528354));
        AssertEx.Equal("0.9", GameFormat.FormatSecurity(0.946));
        AssertEx.Equal("1.0", GameFormat.FormatSecurity(1));
        AssertEx.Equal("-0.5", GameFormat.FormatSecurity(-0.528354));
        AssertEx.Equal("0.1", GameFormat.FormatSecurity(0.01));
        AssertEx.Equal("#a2db57", StarmapAnalyzer.RegionColor(30000142));
        AssertEx.Equal("#57dba4", StarmapAnalyzer.RegionColor(10000002));
        AssertEx.Equal("#db7d57", StarmapAnalyzer.RegionColor(10000001));
        AssertEx.Equal("#db9457", StarmapAnalyzer.RegionColor(123456));
        AssertEx.Equal("#57dbd5", StarmapAnalyzer.RegionColor(30003067));
        AssertEx.Equal("#414547", StarmapAnalyzer.MultiplyHex("#777d81", 0.55));
        AssertEx.Equal("#131415", StarmapAnalyzer.MultiplyHex("#777d81", 0.16));
        AssertEx.Equal("#FFB845", StarmapAnalyzer.LerpHex("#414547", "#FFB845", 1));
        AssertEx.Equal("#FFFFFF", StarmapAnalyzer.LerpHex("#000000", "#FFFFFF", 2));
    }

    private static void JumpFormatters()
    {
        var ships = Fixtures.Read<JumpShipsResponse>("jump_ships.json");
        var archon = ships.Ships.Single(ship => ship.TypeId == 23757);
        var marshal = ships.Ships.Single(ship => ship.TypeId == 44996);
        AssertEx.Near(7, StarmapAnalyzer.GetDisplayedRangeLy(archon, 5));
        AssertEx.Near(8, StarmapAnalyzer.GetDisplayedRangeLy(marshal, 5));
        AssertEx.Near(3.5, StarmapAnalyzer.GetDisplayedRangeLy(archon, 0));
        AssertEx.Near(4.8, StarmapAnalyzer.GetDisplayedRangeLy(marshal, 1));
        AssertEx.False(StarmapAnalyzer.IsJumpFreighter(archon));
        var freighter = ships.Ships.First(ship => ship.GroupId == JumpPlannerSettings.JumpFreighterGroupId);
        AssertEx.True(StarmapAnalyzer.IsJumpFreighter(freighter));
        AssertEx.Equal("14.2 分", StarmapAnalyzer.FormatWait(14.2));
        AssertEx.Equal("14.2 min", StarmapAnalyzer.FormatWait(14.2, english: true));
        AssertEx.Equal("0.0 分", StarmapAnalyzer.FormatWait(0));
        AssertEx.Equal("1 小时 17 分", StarmapAnalyzer.FormatWait(76.8));
        AssertEx.Equal("1h 17m", StarmapAnalyzer.FormatWait(76.8, english: true));
        AssertEx.Equal("5 小时 0 分", StarmapAnalyzer.FormatWait(300));
        AssertEx.Equal("2 小时 0 分", StarmapAnalyzer.FormatWait(119.6));
        AssertEx.Equal("1:17", StarmapAnalyzer.FormatFatigue(76.8));
        AssertEx.Equal("5:00", StarmapAnalyzer.FormatFatigue(300));
        AssertEx.Equal("0:08", StarmapAnalyzer.FormatFatigue(7.7));
    }

    private static async Task ServiceRoutes()
    {
        var handler = new MockHandler()
            .Json(new StarmapResponse { BuildNumber = 1 })
            .Json(new JumpShipsResponse())
            .Json(new GateRouteResponse { Systems = { 1, 2 }, Jumps = 1 })
            .Json(new JumpRouteResponse { RangeLy = 7, Hops = { new JumpHop { From = 1, To = 2 } } })
            .Json(new JumpRangeResponse { RangeLy = 7, Systems = { new JumpRangeSystem { Id = 2, DistanceLy = 4.5 } } });
        using var http = new MaoshaHttpClient(new MaoshaClientOptions { BaseUri = new Uri("https://example.test/"), HttpMessageHandler = handler });
        var service = new StarmapService(http);
        AssertEx.Equal(1L, (await service.GetStarmapAsync()).BuildNumber);
        AssertEx.Equal(0, (await service.GetJumpShipsAsync()).Ships.Count);
        var gate = await service.GetRouteAsync(new MapRouteQuery { From = 30000142, To = 30002187, Waypoints = new long[] { 30000144, 30000145 }, Avoid = new long[] { 30000140 }, Prefer = "secure" });
        AssertEx.Equal(1, gate.Jumps);
        var jump = await service.GetJumpRouteAsync(new JumpRouteQuery { From = 30000142, To = 30003067, Waypoints = new long[] { 30000144 }, Jdc = 4, Jfc = 3, Jf = 2 });
        AssertEx.Near(7, jump.RangeLy);
        var range = await service.GetJumpRangeAsync(23757, 30000142, 5);
        AssertEx.Near(4.5, range.Systems[0].DistanceLy);
        AssertEx.Equal("/api/map/v1/starmap", handler.Requests[0].PathAndQuery);
        AssertEx.Equal("/api/map/v1/jump/ships", handler.Requests[1].PathAndQuery);
        AssertEx.Equal("/api/map/v1/route?from=30000142&to=30002187&waypoints=30000144%2C30000145&avoid=30000140&prefer=secure", handler.Requests[2].PathAndQuery);
        AssertEx.Equal("/api/map/v1/jump/route?ship=23757&jdc=4&jfc=3&jf=2&from=30000142&to=30003067&waypoints=30000144", handler.Requests[3].PathAndQuery);
        AssertEx.Equal("/api/map/v1/jump/range?ship=23757&jdc=5&from=30000142", handler.Requests[4].PathAndQuery);

        var bad = new MockHandler().Json(new { code = "bad_request", message = "跳跃引擎不能跳进高安" }, HttpStatusCode.BadRequest);
        using var badHttp = new MaoshaHttpClient(new MaoshaClientOptions { BaseUri = new Uri("https://example.test/"), HttpMessageHandler = bad });
        var error = await AssertEx.ThrowsAsync<MaoshaApiException>(() => new StarmapService(badHttp).GetJumpRangeAsync(999999, 30000142));
        AssertEx.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        AssertEx.Equal("bad_request", error.Code);
        AssertEx.Equal("跳跃引擎不能跳进高安", error.Message);
    }
}
