using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Tests;

public sealed class LogisticsRoutePlannerTests
{
    [Theory]
    [InlineData(-1d,"零安")]
    [InlineData(0d,"零安")]
    [InlineData(0.001,"低安")]
    [InlineData(0.4499,"低安")]
    [InlineData(0.45,"高安")]
    [InlineData(1d,"高安")]
    [InlineData(null,"未知")]
    public void IndustrialSecurityZones(double? value,string zone)=>Assert.Equal(zone,LogisticsHop.SecurityZone(value));

    static DealerDb Database()
    {
        var db=new DealerDb(Path.Combine(Directory.CreateTempSubdirectory("eve-logistics-route-").FullName,"dealer.db"));
        using var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=db.DbPath,Pooling=false}.ToString());conn.Open();using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            INSERT INTO sde_solar_systems(system_id,region_id,name_zh,name_en,security) VALUES
              (1,10,'起点','Start',0.9),(2,10,'低安中转','Lowland',0.3),(3,10,'终点','Target',0.9),
              (4,10,'高安D','Delta',0.7),(5,10,'高安E','Echo',0.6),(6,10,'同名','Same',0.5),
              (7,10,'同名','Same',0.5),(8,10,'孤岛','Isolated',0.8);
            INSERT INTO sde_stargates(from_system_id,to_system_id) VALUES
              (1,2),(2,1),(2,3),(3,2),(1,4),(4,1),(4,5),(5,4),(5,3),(3,5);
            """;cmd.ExecuteNonQuery();return db;
    }

    [Fact]
    public void Shortest_and_high_security_routes_match_legacy_lexicographic_weighting()
    {
        using var db=Database();var graph=LogisticsRouteGraph.Load(db);
        Assert.Equal(8,graph.SystemCount);
        var shortest=graph.Route("Start","Target");
        Assert.Equal([1,2,3],shortest.Select(h=>h.SystemId));Assert.Equal([0,1,2],shortest.Select(h=>h.Step));
        Assert.Equal("高安",shortest[0].Zone);Assert.Equal("低安",shortest[1].Zone);Assert.Equal("终点",shortest[2].Name);
        var high=graph.Route("起点","终点",preferHigh:true);
        Assert.Equal([1,4,5,3],high.Select(h=>h.SystemId));Assert.All(high,h=>Assert.Equal("高安",h.Zone));
        var avoided=graph.ParseAvoided("Lowland，4、Echo");
        Assert.Equal(new HashSet<int>{2,4,5},avoided);
        Assert.Empty(graph.Route("Start","Target",avoid:avoided));
    }

    [Fact]
    public void In_memory_graph_construction_preserves_weighted_routes_and_rejects_duplicate_systems()
    {
        var graph=LogisticsRouteGraph.From([
            new(1,"起点","Start",0.9),new(2,"低安","Low",0.3),new(3,"终点","Target",0.9),new(4,"安全绕路","Safe",0.6)
        ],[(1,2),(2,3),(1,4),(4,3)]);
        Assert.Equal([1,2,3],graph.Route("Start","Target").Select(h=>h.SystemId));
        Assert.Equal([1,4,3],graph.Route("Start","Target",preferHigh:true).Select(h=>h.SystemId));
        Assert.Throws<ArgumentException>(()=>LogisticsRouteGraph.From([new(1,"A","A",0),new(1,"B","B",0)],[]));
    }

    [Fact]
    public void Names_ids_aliases_and_invalid_avoid_or_ambiguous_names_are_handled()
    {
        using var db=Database();var graph=LogisticsRouteGraph.Load(db);
        Assert.Equal(4,graph.Resolve("  delta "));Assert.Equal(3,graph.Resolve("3"));Assert.Equal(3,graph.Resolve("终点"));
        Assert.Throws<ArgumentException>(()=>graph.Resolve("same"));
        Assert.Throws<ArgumentException>(()=>graph.Resolve("不存在"));
        Assert.Throws<ArgumentException>(()=>graph.Route("Start","Target",avoid:new HashSet<int>{1}));
        var ex=Assert.Throws<ArgumentException>(()=>graph.ParseAvoided("Lowland，不存在"));Assert.Contains("无法识别避让星系",ex.Message);
        Assert.Empty(graph.Route("Start","Isolated"));
        Assert.Equal([8],graph.Route("Isolated","Isolated").Select(h=>h.SystemId));
    }
}
