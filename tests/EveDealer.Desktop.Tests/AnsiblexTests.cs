using System.IO;
using MaoshaPort.Starmap;
using EveDealer.Core.Services;
using static EveDealer.Core.Services.Ansiblex;
using Xunit;

namespace EveDealer.Desktop.Tests;
public sealed class AnsiblexTests
{
    static StarmapIndex Map()=>new(new StarmapResponse{Systems=Enumerable.Range(1,4).Select(i=>new StarSystem{Id=i,Security=-.2,Position=[i,0,0]}).ToList(),Jumps=[[1,2],[2,3],[3,4]]});

    [Fact] public void OnlyIndustrialCapitalExceptions()
    {
        foreach(var id in new[]{30,485,547,659,1538,4594,5120})Assert.False(CanBridge(id,1));
        foreach(var id in new[]{513,883,902}){Assert.True(CanBridge(id,1));Assert.False(CanBridge(id,0));}
        Assert.True(CanBridge(25,1));Assert.False(CanBridge(25,0));
    }

    [Fact] public void EndpointAndRecharge()
    {
        Assert.Equal(new[]{1,2,3,4,5},new[]{5d,10,15,20,21}.Select(Zone));
        Assert.Equal(78m,Fleet([(13,1)],3,1250).Total);
        Assert.Equal(162m,Fleet([(18,1)],4,1250).Total);
        Assert.Equal(0,Fleet([(19,99)],1,0).Minutes);
        Assert.Equal(375,ChargeMinutes(0,1250));
        Assert.InRange(ChargeMinutes(0,312.5m),51.98,52);
        Assert.Equal(0,Fleet([(4,10),(6,7)],5,1250).Minutes);
        var fleet=Fleet([(19,14),(4,30)],5,625);
        Assert.True(fleet.Minutes>0 && fleet.Batches>1 && fleet.Remaining>=0);
        Assert.Throws<ArgumentException>(()=>Fleet([(0,1)],1,1250));
        Assert.Throws<ArgumentException>(()=>Fleet([(1,10001)],1,1250));
    }

    [Fact] public void RouteOptInAndReturn()
    {
        var map=Map();
        List<Leg> Run(string mode,bool wait,long? cap=null)=>Route(map,1,4,[],[],mode,[new(1,4,0,100)],cap,19,2,50,wait,default);
        Assert.Equal(3,Run("shortest",false).Count);
        Assert.True(Assert.Single(Run("shortest",true)).Wait>0);
        Assert.Equal(3,Run("save",true).Count);
        Assert.Equal(0,Assert.Single(Run("shortest",false,1)).Cost);
        Assert.Throws<InvalidDataException>(()=>Run("high",true));
        Assert.Throws<InvalidDataException>(()=>Route(map,1,4,[],[2],"shortest",[],1,19,1,100,true,default));
        Assert.Throws<InvalidDataException>(()=>Route(map,1,4,[],[],"shortest",[new(1,3),new(1,4)],1,19,1,100,true,default));
        Assert.Throws<OperationCanceledException>(()=>Route(map,1,4,[],[],"shortest",[],1,19,1,100,true,new(true)));
    }

    [Fact] public void FreighterCanEnterHighSecurityOnlyViaGate()
    {
        var map=Map();
        map.SystemsById[4].Security=.6;
        var ship=new JumpShip{GroupId=902,BaseRangeLy=4,FuelPerLy=100,FatigueMultiplier=1};
        Assert.Throws<InvalidDataException>(()=>LocalNavigation.Jump(map,ship,new(){From=1,To=4},default));
        var result=LocalNavigation.Jump(map,ship,new(){From=1,To=4,UseGates=true},default);
        Assert.True(result.Hops.Last().Gate);
        Assert.Equal(2,result.Hops.Count);
    }

    [Fact] public void HybridGatesAndInitialFatigue()
    {
        var map=Map();
        var ship=new JumpShip{BaseRangeLy=1.1,FuelPerLy=100,FatigueMultiplier=1};
        var result=LocalNavigation.Jump(map,ship,new(){From=1,To=4,UseGates=true,Fatigue=100,Cooldown=8},default);
        Assert.Equal(2,result.Hops.Count); Assert.Single(result.Hops,h=>h.Gate);
        Assert.Equal(8,result.WaitMinutes);Assert.Equal(92,result.Hops.Single(x=>!x.Gate).FatigueBeforeMinutes);
        Assert.Equal(0,LocalNavigation.Jump(map,ship,new(){From=1,To=2,UseGates=true},default).TotalFuel);
    }
}
