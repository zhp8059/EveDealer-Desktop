using System.IO;
using System.Text.Json;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class InsurgencyTests
{
    const string Raw = """
    [{"campaignId":184,"pirateFactionId":500011,"state":"ACTIVE","startDateTime":"2026-12-14T11:27:47Z",
      "endDateTime":null,"corruptionThresHold":12,"suppressionThresHold":5,"extra":"preserve",
      "originSolarSystem":{"id":30002067,"name":"Brin","security":0.154825778601984,"securityBand":"Low-Sec"},
      "insurgencies":[{"corruptionPercentage":70.73,"corruptionState":4,"corruptionDate":null,
        "suppressionPercentage":100,"suppressionState":5,"suppressionDate":"2026-12-17T14:25:06Z",
        "solarSystem":{"id":30002560,"name":"Gultratren","security":0.309275657216791,"securityBand":"Low-Sec",
        "occupierFactionId":null,"ownerFactionId":500002}}]}]
    """;

    [Fact]
    public void CampaignsKeepNullOccupiersAndUseNearestMatchingObservation()
    {
        var file=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".db");
        try
        {
            using var db = new DealerDb(file);
            var history = new IntelHistory(db);
            var now = DateTimeOffset.Parse("2026-12-21T11:00:00Z");
            var target = now.AddDays(-1);
            var first = WarzoneInsurgency.Observe(history, Raw, target.AddMinutes(-16), null);
            var c = Assert.Single(first.Campaigns);
            Assert.Null(c.EndAt);
            Assert.Equal(12,c.CorruptionThreshold);
            Assert.Equal(5,c.SuppressionThreshold);
            Assert.Equal(0,c.Corrupted);
            Assert.Equal(1,c.Suppressed);
            var site = Assert.Single(c.Systems);
            Assert.False(site.HasBaseline);
            Assert.Equal(0,site.OccupierFactionId);
            Assert.Equal(0.309275657216791,site.System.Security);
            Assert.NotNull(site.SuppressionDate);
            var forecast = Raw.Replace("ACTIVE","FORECAST").Replace("\"campaignId\":184","\"campaignId\":185");
            Assert.Equal("FORECAST",WarzoneInsurgency.Observe(history,forecast,target,null).Campaigns[0].State);
            WarzoneInsurgency.Observe(history,Raw.Replace("30002560","30002561"),target.AddMinutes(-1),null);
            Assert.False(WarzoneInsurgency.Observe(history,Raw,now,null).Campaigns[0].Systems[0].HasBaseline);
            WarzoneInsurgency.Observe(history,Raw.Replace("70.73","60"),target.AddMinutes(8),null);
            WarzoneInsurgency.Observe(history,Raw.Replace("70.73","72.05"),target.AddMinutes(4),null);
            var result=WarzoneInsurgency.Observe(new IntelHistory(db),Raw,now.AddSeconds(1),null);
            var change=result.Campaigns[0].Systems[0];
            Assert.True(change.HasBaseline);
            Assert.Equal(-1.32,change.Corruption24h);
            Assert.Equal(0,change.Suppression24h);
            Assert.Empty(WarzoneInsurgency.Observe(history,"[]",now.AddMinutes(1),null).Campaigns);
            foreach(var broken in new[]{"{}","[null]",Raw[..^1],Raw.Replace("70.73","101"),Raw.Replace("corruptionState","bad")})
                Assert.Throws<JsonException>(()=>WarzoneInsurgency.Observe(history,broken,now.AddHours(2),null));
            Assert.Equal("FUTURE",WarzoneInsurgency.Observe(history,Raw.Replace("ACTIVE","FUTURE"),now.AddHours(2),null).Campaigns[0].State);
        }
        finally { File.Delete(file); }
    }
}
