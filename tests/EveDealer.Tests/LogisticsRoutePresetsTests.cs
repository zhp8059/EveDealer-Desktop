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
    public void Legacy_import_merges_deduplicates_backs_up_main_and_leaves_source_untouched()
    {
        string dir=Directory.CreateTempSubdirectory("eve-route-import-").FullName;string source=Path.Combine(dir,"old-routes.json"),main=Path.Combine(dir,"main","logistics-routes.json"),backupDir=Path.Combine(dir,"backups");
        var a=new LogisticsRoutePreset("Jita","Amarr","",false,10);var b=new LogisticsRoutePreset("Jita","Dodixie","2",true,20);var c=new LogisticsRoutePreset("Start","Target","",false,30);
        File.WriteAllText(source,"["+string.Join(",",new[]{a,b,a}.Select(x=>System.Text.Json.JsonSerializer.Serialize(x)))+"]");
        LogisticsRoutePreset.Update(main,b,false);LogisticsRoutePreset.Update(main,c,false);byte[] oldMain=SHA256.HashData(File.ReadAllBytes(main)),oldSource=SHA256.HashData(File.ReadAllBytes(source));
        var report=LegacyRoutePresetImporter.Import(source,main,backupDir);
        Assert.Equal((1,1,3),(report.Added,report.AlreadyPresent,report.Total));Assert.NotNull(report.BackupPath);Assert.True(File.Exists(report.BackupPath));
        Assert.Equal(oldMain,SHA256.HashData(File.ReadAllBytes(report.BackupPath!)));Assert.Equal(oldSource,SHA256.HashData(File.ReadAllBytes(source)));
        Assert.Equal([b,c,a],LogisticsRoutePreset.Read(main));
        var again=LegacyRoutePresetImporter.Import(source,main,backupDir);Assert.Equal((0,2,3),(again.Added,again.AlreadyPresent,again.Total));Assert.Null(again.BackupPath);
        Assert.Throws<ArgumentException>(()=>LegacyRoutePresetImporter.Import(source,source,backupDir));
    }

    [Fact]
    public void Invalid_source_or_main_preset_file_aborts_import_without_backup_or_write()
    {
        string dir=Directory.CreateTempSubdirectory("eve-route-import-bad-").FullName;string source=Path.Combine(dir,"old.json"),main=Path.Combine(dir,"main.json"),backupDir=Path.Combine(dir,"backups");
        File.WriteAllText(source,"[{\"Origin\":\"A\",\"Destination\":\"B\",\"Avoid\":\"\",\"High\":false,\"Fee\":-1}]");LogisticsRoutePreset.Update(main,new("Start","Target","",false,1),false);
        byte[] oldMain=SHA256.HashData(File.ReadAllBytes(main));
        Assert.Throws<InvalidDataException>(()=>LegacyRoutePresetImporter.Import(source,main,backupDir));Assert.Equal(oldMain,SHA256.HashData(File.ReadAllBytes(main)));Assert.False(Directory.Exists(backupDir));
        string good=Path.Combine(dir,"good.json");LogisticsRoutePreset.Update(good,new("Jita","Amarr","",false,10),false);File.WriteAllText(main,"not json");
        Assert.ThrowsAny<System.Text.Json.JsonException>(()=>LegacyRoutePresetImporter.Import(good,main,backupDir));Assert.Equal("not json",File.ReadAllText(main));Assert.False(Directory.Exists(backupDir));
        Assert.Throws<FileNotFoundException>(()=>LegacyRoutePresetImporter.Import(Path.Combine(dir,"missing.json"),main,backupDir));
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
