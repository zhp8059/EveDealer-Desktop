using System.Security.Cryptography;
using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Tests;

public sealed class LogisticsRoutePresetsTests
{
    [Fact]
    public void Presets_round_trip_in_legacy_compatible_json_and_deduplicate_exact_entries()
    {
        string dir=Directory.CreateTempSubdirectory("eve-route-presets-").FullName;string path=Path.Combine(dir,"routes.json");
        Assert.Empty(LogisticsRoutePreset.Read(path));
        var route=new LogisticsRoutePreset("Start","Target","2, 4",true,1234.5m);
        var rows=LogisticsRoutePreset.Update(path,route,false);Assert.Equal(route,Assert.Single(rows));
        Assert.Equal(route,Assert.Single(LogisticsRoutePreset.Read(path)));
        Assert.Equal("Start → Target · 高安优先 · 1234.5 ISK/跳 · 避让 2, 4",route.ToString());
        Assert.Single(LogisticsRoutePreset.Update(path,route,false));
        Assert.Empty(LogisticsRoutePreset.Update(path,route,true));Assert.Empty(LogisticsRoutePreset.Read(path));
        File.WriteAllText(path,"[{\"Origin\":\"Jita\",\"Destination\":\"Amarr\",\"Avoid\":\"\",\"High\":true,\"Fee\":12.5}]");
        var old=Assert.Single(LogisticsRoutePreset.Read(path));Assert.Equal("Jita",old.Origin);Assert.Equal(12.5m,old.Fee);Assert.True(old.High);
    }

    [Fact]
    public void Invalid_saved_file_or_negative_fee_is_rejected_without_rewriting_file()
    {
        string dir=Directory.CreateTempSubdirectory("eve-route-presets-bad-").FullName;string path=Path.Combine(dir,"routes.json");
        File.WriteAllText(path,"[{\"Origin\":\"Start\",\"Destination\":\"Target\",\"Avoid\":\"\",\"High\":false,\"Fee\":-1}]");
        byte[] before=SHA256.HashData(File.ReadAllBytes(path));
        Assert.Throws<InvalidDataException>(()=>LogisticsRoutePreset.Read(path));
        Assert.Throws<InvalidDataException>(()=>LogisticsRoutePreset.Update(path,new("Start","Target","",false,5),false));
        Assert.Equal(before,SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Throws<ArgumentException>(()=>LogisticsRoutePreset.Update(path,new("Start","Target",null!,false,5),false));
        Assert.Throws<ArgumentException>(()=>LogisticsRoutePreset.Update(path,new("","Target","",false,5),false));
    }
}
