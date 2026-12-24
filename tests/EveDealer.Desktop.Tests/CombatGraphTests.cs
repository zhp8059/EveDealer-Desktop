using System.IO;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using EveDealer.Desktop.Services;
using MaoshaPort.FactionWarfare;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class CombatGraphTests
{
    [Fact]
    public void ComparisonUsesOpposingHoldersAndObservedFlipsOnce()
    {
        var data=new FwOverview{Summary=[
            new(){FactionId=500003,Held=47,Contested=4,Captured24h=3},
            new(){FactionId=500004,Held=27,Contested=5,Captured24h=1},
            new(){FactionId=500002,Held=23,Contested=2,Captured24h=0},
            new(){FactionId=500001,Held=63,Contested=6,Captured24h=2}
        ]};
        CcpCombatGateway.PopulateFronts(data);
        CcpCombatGateway.PopulateFronts(data);
        Assert.Equal(2,data.Fronts.Count);
        Assert.Equal(500001,data.Fronts[0].AFactionId);
        Assert.Equal(500003,data.Fronts[1].BFactionId);
        Assert.Equal(3,data.Fronts[0].Flips24h);
        Assert.Equal([57,6,5,22],FactionWarfareInsights.BuildFrontSegments(data.Fronts[0]).Select(s=>s.Count));
    }

    [Fact]
    public void ProgressUsesSameOccupierAndDistinguishesZeroFromMissing()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            using var db=new DealerDb(Path.Combine(dir.FullName,"local.db"));
            var history=new IntelHistory(db);
            var now=DateTimeOffset.Parse("2026-01-01T00:00:00Z");
            FwSystem Sample(DateTimeOffset time,double progress,int holder=1)
            {
                var system=new FwSystem{System=new(){Id=3301},OccupierFactionId=holder,
                    VictoryPointsThreshold=100,Progress=progress};
                history.ObserveWar(new(){UpdatedAt=time,Systems=[system]});
                return system;
            }
            Assert.False(Sample(now,35.5).HasBaseline);
            Assert.False(Sample(now.AddHours(23),20).HasBaseline);
            Assert.Equal(-10.5,Sample(now.AddDays(1),25).Progress24h);
            var same=Sample(now.AddDays(1).AddMinutes(1),35.5);
            Assert.True(same.HasBaseline);
            Assert.Equal(0,same.Progress24h);
            Assert.False(Sample(now.AddDays(1).AddMinutes(2),0,2).HasBaseline);
            Assert.False(Sample(now.AddDays(1).AddMinutes(16),35.5).HasBaseline);
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void LocalReportsDeduplicateByKillIdAndPreserveUnpricedCounts()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var now=DateTimeOffset.Parse("2026-01-01T00:00:00Z");
            var pilot=new Pilot(1,1,1,1,1);
            Loss K(long id,int system,decimal? isk,int minute=0)=>new(id,new string('a',40),now.AddMinutes(minute),system,isk,pilot,null,[]);
            void Write(params Loss[] rows)
            {
                var id=Guid.NewGuid();
                BattleSnapshot.Write(Path.Combine(dir.FullName,id.ToString("N"),"loss.gz"),
                    new BattleSnapshot(1,id,new([1,2],now.AddHours(-1),now.AddHours(2)),"local",rows,0,[],[]));
            }
            Write(K(1,1,null),K(2,2,null),K(3,1,10,60),K(4,2,20,-1));
            Write(K(1,1,200) with {Attackers=[pilot with {FinalBlow=true}]},K(2,2,null),
                K(5,1,0) with {Attackers=[new Pilot(0,1000007,0,1,1,true)]});
            var detail=new CombatLossIndex.Breakdown();
            CombatLossIndex.Read(dir.FullName,[new(9,[1,2],now,now.AddHours(1))],default,detail);
            Assert.Equal(new CombatLossIndex.Bucket(3,1,1,2,200),detail.Total);
            Assert.Equal(detail.Total,Assert.Single(detail.Hours).Value);
            var totals=CombatLossIndex.Read(dir.FullName,[new(1,[1],now,now.AddHours(1)),
                new(9,[1,2],now,now.AddHours(1)),new(7,[7],now,now.AddHours(1))],default);
            Assert.Equal(0,totals.Skipped);
            Assert.Equal(new CombatLossIndex.Total(2,2,200),totals.Totals[1]);
            Assert.Equal(new CombatLossIndex.Total(3,2,200),totals.Totals[9]);
            Assert.DoesNotContain(7L,totals.Totals.Keys);
            Assert.Throws<OperationCanceledException>(()=>CombatLossIndex.Read(dir.FullName,
                [new(1,[1],now,now.AddHours(1))],new CancellationToken(true)));
        }
        finally{dir.Delete(true);}
    }
}
