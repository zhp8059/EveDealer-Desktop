using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using EveDealer.Core.Services;
using EveDealer.Core.Configuration;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public class UpdateTests
{
    [Fact]
    public async Task UpdateChecksZipBeforeStagingOnlyTheDesktopExecutable()
    {
        var dir=Directory.CreateTempSubdirectory();
        var bytes="package"u8.ToArray();
        async Task Stage(bool broken,params string[] names)
        {
            using var file=new MemoryStream();
            using(var zip=new ZipArchive(file,ZipArchiveMode.Create,true))
                foreach(var name in names)
                {
                    using var entry=zip.CreateEntry(name).Open();
                    entry.Write(bytes);
                }
            var release=new ReleaseUpdate("3.6.1",new Uri("https://github.com/asset.zip"),file.Length,
                broken?"bad":Convert.ToHexString(SHA256.HashData(file.ToArray())));
            var path=Path.Combine(dir.FullName,Guid.NewGuid()+".exe");
            file.Position=0;
            var hash=await release.StagePackage(file,path,new Progress<(string,double)>(),default);
            Assert.Equal(bytes,File.ReadAllBytes(path));
            Assert.Equal(Installer.Digest(path),hash);
        }
        try
        {
            const string name="EveDealer.Desktop.exe";
            await Stage(false,name);
            await Assert.ThrowsAsync<InvalidDataException>(()=>Stage(true,name));
            await Assert.ThrowsAsync<InvalidDataException>(()=>Stage(false,"nested/"+name));
            await Assert.ThrowsAsync<InvalidDataException>(()=>Stage(false,name,"data/example"));
            await Assert.ThrowsAsync<InvalidDataException>(()=>Stage(false));
            Assert.Empty(dir.GetFiles("*.zip"));
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void Preferences_are_checked_before_changes_and_old_exports_still_load()
    {
        var config = new AppConfig();
        var next = MaintenanceView.ReadPreferences("""{"dark_ui":true,"dash_days":30,"origin_region":10000042}""",config);
        Assert.Equal((10000042,10000043),next);
        foreach (var invalid in new[] { """{"dark_ui":true,"origin_region":"bad"}""", """{"destination_region":0}""",
            """{"dark_ui":true,"dark_ui":false}""", """{"dash_days":30}""", """{"ClientId":"bad"}""" })
            Assert.Throws<InvalidDataException>(()=>MaintenanceView.ReadPreferences(invalid,config));
        Assert.Throws<InvalidDataException>(()=>MaintenanceView.ReadPreferences("""{"dark_ui":true}""",config));
        Assert.Equal(10000002,config.DefaultOriginRegion);
    }

    [Fact]
    public void ReleasesCheckSourceDigestAndVersion()
    {
        const string name="EveDealer-3.6.0-win-x64.exe";
        var digest="sha256:"+new string('a',64);
        var url="https://github.com/zhp8059/EveDealer-Desktop-Releases/releases/download/v3.6.0/"+name;
        string json=JsonSerializer.Serialize(new{tag_name="v3.6.0",draft=false,assets=new[]{new{name,digest,size=5,browser_download_url=url}}});
        Assert.Equal("3.6.0",ReleaseUpdate.Parse(json,"v3.6.0-preview.65")!.Version);
        Assert.Null(ReleaseUpdate.Parse(json,"v3.6.0"));
        Assert.False(ReleaseUpdate.Parse(json,"v3.5.0")!.IsArchive);
        Assert.False(ReleaseUpdate.Parse(json,"v3.6.0-preview.65")!.IsArchive);
        Assert.Throws<InvalidDataException>(()=>ReleaseUpdate.Parse(json.Replace("github.com","example.org"),"v3.5.0"));
        Assert.Throws<InvalidDataException>(()=>ReleaseUpdate.Parse(json.Replace(digest,""),"v3.5.0"));
    }

    [Fact]
    public void PreviewFeedChoosesNewerZipWithoutOfferingItToStable()
    {
        object Release(string version,bool draft=false,bool prerelease=true)
        {
            var name=$"EveDealer-{version}-win-x64.zip";
            var url=$"{ReleaseUpdate.Releases}/download/v{version}/{name}";
            return new{tag_name="v"+version,draft,prerelease,assets=new[]{new{name,digest="sha256:"+new string('b',64),size=999,browser_download_url=url}}};
        }
        var json=JsonSerializer.Serialize(new[]{Release("3.6.0-preview.9"),Release("3.6.0-preview.67"),Release("3.6.0-preview.68",true),Release("nightly")});
        var found=ReleaseUpdate.Parse(json,"v3.6.0-preview.8")!;
        Assert.Equal("3.6.0-preview.67",found.Version);
        Assert.Equal(ReleaseUpdate.Releases+"/tag/v3.6.0-preview.67",found.Page.AbsoluteUri);
        Assert.True(found.IsArchive);
        Assert.Null(ReleaseUpdate.Parse(json,"3.6.0-preview.67"));
        Assert.Null(ReleaseUpdate.Parse(json,"3.5.0"));
        Assert.Null(ReleaseUpdate.Parse("[]","3.6.0-preview.67"));
        Assert.Throws<InvalidDataException>(()=>ReleaseUpdate.Parse(json.Replace("github.com","example.org"),"3.6.0-preview.8"));
        var revisions=JsonSerializer.Serialize(new[]{Release("3.7.0-R9"),Release("3.7.0-R12"),Release("3.7.0-preview.100")});
        Assert.Equal("3.7.0-R12",ReleaseUpdate.Parse(revisions,"v3.7.0-R9")!.Version);
        Assert.Equal("3.7.0-R12",ReleaseUpdate.Parse(revisions,"3.6.0-preview.100")!.Version);
        Assert.Null(ReleaseUpdate.Parse(revisions,"3.7.0-R12"));
        Assert.Null(ReleaseUpdate.Parse(revisions,"3.6.0"));
        var final=JsonSerializer.Serialize(new[]{Release("3.7.0",prerelease:false),Release("3.7.0-R12"),Release("3.7.1-R1",draft:true)});
        Assert.Equal("3.7.0",ReleaseUpdate.Parse(final,"3.7.0-R12")!.Version);
        Assert.Null(ReleaseUpdate.Parse(final,"3.7.0"));
        Assert.Null(ReleaseUpdate.Parse(revisions,"3.7.0"));
        Assert.Null(ReleaseUpdate.Parse(JsonSerializer.Serialize(Release("3.7.1-R1")),"3.7.0"));
        var patch=JsonSerializer.Serialize(new[]{Release("3.7.1",prerelease:false),Release("3.7.0",prerelease:false)});
        Assert.Equal("3.7.1",ReleaseUpdate.Parse(patch,"3.7.0")!.Version);
        Assert.Null(ReleaseUpdate.Parse(patch,"3.7.1"));
        var catalog=JsonSerializer.Serialize(new[]{Release("3.7.2",prerelease:false),Release("3.7.1",prerelease:false)});
        Assert.Equal("3.7.2",ReleaseUpdate.Parse(catalog,"3.7.1")!.Version);
        Assert.Null(ReleaseUpdate.Parse(catalog,"3.7.2"));
        var latest=JsonSerializer.Serialize(Release("3.7.4",prerelease:false));
        Assert.Equal("3.7.4",ReleaseUpdate.Parse(latest,"3.7.3")!.Version);
        Assert.Null(ReleaseUpdate.Parse(latest,"3.7.4"));
        var candidate=JsonSerializer.Serialize(Release("3.7.5",prerelease:false));
        Assert.Equal("3.7.5",ReleaseUpdate.Parse(candidate,"3.7.4")!.Version);
        Assert.Null(ReleaseUpdate.Parse(candidate,"3.7.5"));
        var release376=JsonSerializer.Serialize(Release("3.7.6",prerelease:false));
        foreach(var current in new[]{"3.7.5","3.7.6-R1","3.7.6-R2","3.7.6-R3"})
            Assert.Equal("3.7.6",ReleaseUpdate.Parse(release376,current)!.Version);
        Assert.Null(ReleaseUpdate.Parse(release376,"3.7.6"));
        var stable=JsonSerializer.Serialize(new[]{Release("3.6.0",false,false),Release("3.6.0-preview.68")});
        Assert.True(ReleaseUpdate.Parse(stable,"3.5.0")!.IsArchive);
        Assert.Equal("3.6.0",ReleaseUpdate.Parse(stable,"3.6.0-preview.67")!.Version);
    }

    [Fact]
    public async Task DamagedCancelledAndMismatchedPackagesCannotInstall()
    {
        byte[] bytes="sample"u8.ToArray();
        var update=new ReleaseUpdate("3.6.1",new Uri("https://github.com"),bytes.Length,Convert.ToHexString(SHA256.HashData(bytes)));
        Task Copy(byte[] input,CancellationToken token=default)=>update.CopyChecked(new MemoryStream(input),Stream.Null,new Progress<(string,double)>(),token);
        await Copy(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(()=>Copy(bytes[..3]));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Copy([..bytes,1]));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Copy("broken"u8.ToArray()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Copy(bytes,new CancellationToken(true)));
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var original=Path.Combine(dir.FullName,"unsigned.exe");
            File.WriteAllBytes(original,bytes);
            Assert.Throws<InvalidDataException>(()=>Installer.Verify(original,update.Hash));
            Assert.Equal(bytes,File.ReadAllBytes(original));
            var app=typeof(Installer).Assembly.Location;
            Installer.Verify(app,Installer.Digest(app),App.ReleaseVersion);
            Assert.Throws<InvalidDataException>(()=>Installer.Verify(app,Installer.Digest(app),"1.0.0"));
            Assert.Throws<InvalidDataException>(()=>Installer.Verify(app,update.Hash));
            Assert.False(Installer.SingleFile);
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void AtomicReplacementCleansOnlyAfterAcknowledgementAndRestoresOnFailure()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            string path=Path.Combine(dir.FullName,"test"),temp=path+".candidate",backup=path+".previous.exe";
            File.WriteAllText(path,"initial");
            File.WriteAllText(temp,"upgrade");
            Installer.ReplaceAndStart(path,temp,()=>{Assert.Equal("upgrade",File.ReadAllText(path));return false;});
            Assert.Equal("initial",File.ReadAllText(backup));
            Assert.Equal(Installer.Digest(backup),File.ReadAllText(backup+".sha256"));
            File.Copy(backup,temp);
            Installer.ReplaceAndStart(path,temp,()=>{Assert.Equal("initial",File.ReadAllText(path));return true;});
            Assert.False(File.Exists(backup));
            Assert.False(File.Exists(backup+".sha256"));
            File.WriteAllText(temp,"invalid");
            Assert.Throws<IOException>(()=>Installer.ReplaceAndStart(path,temp,()=>throw new IOException()));
            Assert.Equal("initial",File.ReadAllText(path));
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public void UpdateRequiresMatchingStartupTicketAndUnchangedBackup()
    {
        var ticket=Guid.NewGuid().ToString("N");
        using var signal=new EventWaitHandle(false,EventResetMode.ManualReset,@"Local\EveDealer-"+ticket);
        Installer.ConfirmStartup(["--updated",Guid.NewGuid().ToString("N")]);
        Assert.False(signal.WaitOne(0));
        Installer.ConfirmStartup(["--updated",ticket]);
        Assert.True(signal.WaitOne(0));
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            string path=Path.Combine(dir.FullName,"test"),temp=path+".candidate",backup=path+".previous.exe";
            File.WriteAllText(path,"old");
            File.WriteAllText(temp,"new");
            Installer.ReplaceAndStart(path,temp,()=>{File.WriteAllText(backup,"changed");return true;});
            Assert.Equal("new",File.ReadAllText(path));
            Assert.Equal("changed",File.ReadAllText(backup));
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public void SeedOnlyInitializesFreshDatabaseAndNeverReplacesCache()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var file=new MemoryStream();
            using(var zip=new ZipArchive(file,ZipArchiveMode.Create,true))
            {
                using(var sde=zip.CreateEntry("sde-123.zip").Open())sde.Write("sde"u8);
                using(var db=zip.CreateEntry("dealer.db").Open())db.Write("initial"u8);
            }
            var path=Path.Combine(dir.FullName,"dealer.db");
            var cache=Path.Combine(dir.FullName,"sde","sde-123.zip");
            File.WriteAllText(path+"-wal","pending");
            Services.StarterData.Install(dir.FullName,file);
            Assert.False(File.Exists(path));
            File.Delete(path+"-wal");
            Services.StarterData.Install(dir.FullName,file);
            Assert.Equal("initial",File.ReadAllText(path));
            Assert.Equal("sde",File.ReadAllText(cache));
            File.WriteAllText(cache,"cache");
            File.Delete(path);
            Services.StarterData.Install(dir.FullName,file);
            Assert.Equal("cache",File.ReadAllText(cache));
            File.WriteAllText(path,"existing");
            Services.StarterData.Install(dir.FullName,file);
            Assert.Equal("existing",File.ReadAllText(path));
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public async Task IntelFollowsAnyValidLoginAndStopsAtTheFirstValidMember()
    {
        var pilots=Enumerable.Range(1,24).Select(i=>(long)i).ToArray();
        int calls=0;
        var validated=new List<long>();
        Task<MainWindow.Affiliation[]> Lookup(long[] batch)
        {
            calls++;
            return Task.FromResult<MainWindow.Affiliation[]>([new(88,1354830081),
                ..batch.OrderBy(x=>x==4?100:x).Select(x=>new MainWindow.Affiliation(x,x is 2 or 3 or 4 or 24?99003581:0))]);
        }
        Task<bool> Login(long id)
        {
            validated.Add(id);
            if(id==3)throw new InvalidDataException("expired");
            return Task.FromResult(id==24);
        }
        Assert.Equal(new MainWindow.IntelDecision(24L,false),await MainWindow.FindIntelMember(pilots,Lookup,Login,default));
        Assert.Equal(1,calls);
        Assert.Equal(new long[]{2,3,24},validated);
        Assert.Equal(default,await MainWindow.FindIntelMember(pilots[..23],Lookup,Login,default));
        Assert.Equal(default,await MainWindow.FindIntelMember([],Lookup,Login,default));
        Assert.Equal(2,calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>MainWindow.FindIntelMember(pilots,Lookup,Login,new CancellationToken(true)));
        Assert.Equal(2,calls);
    }

    [Theory]
    [InlineData(1354830081L)]
    [InlineData(1900696668L)]
    public async Task IntelDenyAppliesAcrossAllSignedInBatches(long denied)
    {
        var roster=Enumerable.Range(1,1001).Select(x=>(long)x).ToArray();
        int calls=0,checks=0;
        Task<MainWindow.Affiliation[]> Lookup(long[] batch)
        {
            calls++;
            return Task.FromResult(batch.Select(id=>new MainWindow.Affiliation(id,id==1001?denied:id==1?99003581:0)).ToArray());
        }
        Task<bool> Check(long id){checks++;return Task.FromResult(true);}
        var stop=await MainWindow.FindIntelMember(roster,Lookup,Check,default);
        Assert.True(stop.Blocked);Assert.Null(stop.Pilot);Assert.Equal(2,calls);Assert.Equal(0,checks);
        Assert.Equal(stop,await MainWindow.FindIntelMember([1001,1],Lookup,Check,default));
        Assert.Equal(stop,await MainWindow.FindIntelMember([1,1001],Lookup,Check,default));
        Assert.Equal(new MainWindow.IntelDecision(1,false),await MainWindow.FindIntelMember([1,2],Lookup,Check,default));
        await Assert.ThrowsAsync<InvalidDataException>(()=>MainWindow.FindIntelMember([1,2],_=>Lookup([1]),Check,default));
    }

    [Fact]
    public void HistoryAndMembershipRespectLocalTimeAndAllianceOnly()
    {
        const string time="2026-12-20T20:50:01Z";
        Assert.Equal(DateTimeOffset.Parse(time).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),OverviewView.TodoTime(time));
        var member=System.Text.Json.JsonSerializer.Deserialize<MainWindow.Affiliation>(
            """{"character_id":2,"corporation_id":1,"alliance_id":99003581}""")!;
        Assert.True(MainWindow.IntelMember(member.alliance_id));
        Assert.False(MainWindow.IntelMember(1));
        Assert.False(MainWindow.IntelMember(0));
        var full=AppConfig.LoginScopes;
        Assert.Equal(34,full.Distinct().Count());
        Assert.Contains("esi-killmails.read_killmails.v1",AppConfig.CharacterScopes);
        Assert.Contains("esi-search.search_structures.v1",AppConfig.CharacterScopes);
        Assert.Contains("esi-universe.read_structures.v1",AppConfig.CharacterScopes);
        Assert.Empty(AppConfig.AuditScopes(full));
        Assert.Single(AppConfig.AuditScopes(["esi-mail.send_mail.v1"]));
        Assert.All(Enum.GetValues<PilotReads.Resource>(),r=>Assert.Contains(PilotReads.Required(r),full));
        Assert.DoesNotContain(PilotReads.Required(PilotReads.Resource.Colony),AppConfig.CharacterScopes);
    }

    [Fact]
    public void PlayheadUsesChartBoundsAndFilteredUtcRange()
    {
        var start=DateTimeOffset.Parse("2026-12-19T13:00:00.123+00:00");
        var end=start.AddHours(48);
        Assert.Equal(156d,BattleTimeline.Position(start,start,end,1214));
        Assert.Equal(1156d,BattleTimeline.Position(end,start,end,1214));
        var cursor=start.AddHours(12).ToOffset(TimeSpan.FromHours(8));
        Assert.Equal(406d,BattleTimeline.Position(cursor,start,end,1214));
        Assert.Equal(1156d,BattleTimeline.Position(cursor,start.AddHours(6),start.AddHours(18),2214));
    }

    [Fact]
    public void LanesUseAllianceAndConfirmedFinalBlowOnce()
    {
        var start=DateTimeOffset.UtcNow;
        var victim=new Pilot(7,1,12,1,100);
        var attacker=new Pilot(8,2,13,2,90,true);
        var sides=new BattleSides(1,Guid.NewGuid(),new(){[victim.Org]=1,[attacker.Org]=2},[],[],["a","b","c","d","e","f"]);
        Assert.Equal(victim.Org,(victim with{Corporation=99}).Org);
        var loss=new Loss(1,"",start,1,100,victim,null,[attacker,attacker with{FinalBlow=false}]);
        Loss[] events=[loss,loss with{Id=2,Value=null,Attackers=[]},loss with{Id=3,Time=start.AddHours(48)}];
        var lanes=BattleTimeline.Series(events,sides,start,start.AddHours(48),0,2,[1,2]);
        Assert.Equal(2,lanes.Length);
        Assert.Equal(2,lanes[0].Events.Length);
        Assert.Single(lanes[1].Events);
        Assert.Equal(100m,lanes[1].Total);
        Assert.Empty(BattleTimeline.Series(events,sides,start,start.AddHours(48),101,0,[1]));
    }
}
