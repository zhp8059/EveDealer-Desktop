using System.IO;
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
    public void ReleasesCheckSourceDigestAndVersion()
    {
        const string name="EveDealer-3.6.0-win-x64.exe";
        var digest="sha256:"+new string('a',64);
        var url="https://github.com/zhp8059/EveDealer-Desktop-Releases/releases/download/v3.6.0/"+name;
        string json=JsonSerializer.Serialize(new{tag_name="v3.6.0",draft=false,assets=new[]{new{name,digest,size=5,browser_download_url=url}}});
        Assert.Equal("3.6.0",ReleaseUpdate.Parse(json,"v3.6.0-preview.65")!.Version);
        Assert.Null(ReleaseUpdate.Parse(json,"v3.6.0"));
        Assert.False(ReleaseUpdate.Parse(json,"v3.5.0")!.ManualOnly("v3.5.0"));
        Assert.True(ReleaseUpdate.Parse(json,"v3.6.0-preview.65")!.ManualOnly("v3.6.0-preview.65"));
        Assert.Throws<InvalidDataException>(()=>ReleaseUpdate.Parse(json.Replace("github.com","example.org"),"v3.5.0"));
        Assert.Throws<InvalidDataException>(()=>ReleaseUpdate.Parse(json.Replace(digest,""),"v3.5.0"));
    }

    [Fact]
    public void PreviewFeedChoosesNewerManualZipWithoutOfferingItToStable()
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
        Assert.True(found.ManualOnly("3.6.0-preview.8"));
        Assert.Null(ReleaseUpdate.Parse(json,"3.6.0-preview.67"));
        Assert.Null(ReleaseUpdate.Parse(json,"3.5.0"));
        Assert.Null(ReleaseUpdate.Parse("[]","3.6.0-preview.67"));
        Assert.Throws<InvalidDataException>(()=>ReleaseUpdate.Parse(json.Replace("github.com","example.org"),"3.6.0-preview.8"));
        var stable=JsonSerializer.Serialize(new[]{Release("3.6.0",false,false),Release("3.6.0-preview.68")});
        Assert.True(ReleaseUpdate.Parse(stable,"3.5.0")!.ManualOnly("3.5.0"));
        Assert.Equal("3.6.0",ReleaseUpdate.Parse(stable,"3.6.0-preview.67")!.Version);
    }

    [Fact]
    public async Task DamagedCancelledAndUnsignedPackagesCannotInstall()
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
            Assert.Throws<InvalidDataException>(()=>Installer.Verify(original,original,update.Hash));
            Assert.Equal(bytes,File.ReadAllBytes(original));
            var signed=Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe");
            Installer.Verify(signed,signed,Installer.Digest(signed));
            Assert.Throws<InvalidDataException>(()=>Installer.Verify(signed,original,update.Hash));
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void AtomicReplacementKeepsOneBackupAndRestoresOnFailure()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            string path=Path.Combine(dir.FullName,"test"),temp=path+".candidate",backup=path+".previous.exe";
            File.WriteAllText(path,"initial");
            File.WriteAllText(temp,"upgrade");
            Installer.ReplaceAndStart(path,temp,()=>Assert.Equal("upgrade",File.ReadAllText(path)));
            Assert.Equal("initial",File.ReadAllText(backup));
            Assert.Equal(Installer.Digest(backup),File.ReadAllText(backup+".sha256"));
            File.Copy(backup,temp);
            Installer.ReplaceAndStart(path,temp,()=>Assert.Equal("initial",File.ReadAllText(path)));
            Assert.Equal("upgrade",File.ReadAllText(backup));
            File.WriteAllText(temp,"invalid");
            Assert.Throws<IOException>(()=>Installer.ReplaceAndStart(path,temp,()=>throw new IOException()));
            Assert.Equal("initial",File.ReadAllText(path));
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public void HistoryAndMembershipRespectLocalTimeAndBothIds()
    {
        const string time="2026-12-20T20:50:01Z";
        Assert.Equal(DateTimeOffset.Parse(time).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),OverviewView.TodoTime(time));
        Assert.True(MainWindow.IntelMember(98598862,99003581));
        Assert.False(MainWindow.IntelMember(98598862,1));
        Assert.False(MainWindow.IntelMember(1,99003581));
        var full=SettingsView.GetScopesForTier("all");
        Assert.Equal(21,full.Distinct().Count());
        Assert.Empty(AppConfig.AuditScopes(full));
        Assert.Single(AppConfig.AuditScopes(["esi-mail.send_mail.v1"]));
        Assert.All(Enum.GetValues<PilotReads.Resource>(),r=>Assert.Contains(PilotReads.Required(r),full));
        Assert.DoesNotContain(PilotReads.Required(PilotReads.Resource.Colony),SettingsView.GetScopesForTier("character"));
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
