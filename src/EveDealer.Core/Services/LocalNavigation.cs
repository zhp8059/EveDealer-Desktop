using MaoshaPort.Starmap;

namespace EveDealer.Core.Services;

public static class LocalNavigation
{
    public static List<long> Gates(StarmapIndex map, long from,long to,long[] via,long[] avoid,string prefer,CancellationToken ct)
    {
        var graph=LogisticsRouteGraph.From(map.SystemsById.Values.Select(s=>
            new LogisticsRouteSystem((int)s.Id,s.Name.Zh,s.Name.En,s.Security)),
            map.SystemsById.Keys.SelectMany(id=>map.GetNeighbourIds(id).Select(n=>((int)id,(int)n))));
        var blocked=avoid.Select(id=>(int)id).ToHashSet();
        var ids=new List<long>{from};
        foreach(var end in via.Append(to))
        {
            var leg=graph.Route(ids[^1].ToString(),end.ToString(),prefer=="secure",blocked,prefer=="insecure",ct);
            if(leg.Count==0)throw new InvalidDataException("当前条件下星门路线不可达。");
            ids.AddRange(leg.Skip(1).Select(h=>(long)h.SystemId));
        }
        return ids;
    }

    public static double Distance(StarSystem a,StarSystem b)
    {
        var p=a.Position; var q=b.Position;
        if(p.Length<3 || q.Length<3)return double.PositiveInfinity;
        var x=p[0]-q[0]; var y=p[1]-q[1]; var z=p[2]-q[2];
        // Stored atlases use astronomical ly. Jump drives use CCP's shorter ly (developers.eveonline.com/docs/guides/map-data/).
        const double jumpLy=9_460_000_000_000_000d/SdeAtlas.MetersPerLy;
        return Math.Sqrt(x*x+y*y+z*z)/jumpLy;
    }

    // Static reachability only. A valid cyno, system access and the pilot's timers are not in the SDE.
    public static JumpRouteResponse Jump(StarmapIndex map,JumpShip ship,JumpRouteQuery query,CancellationToken ct)
    {
        var radius=StarmapAnalyzer.GetDisplayedRangeLy(ship,query.Jdc);
        var blocked=query.Avoid?.ToHashSet()??[];
        var result=new JumpRouteResponse{RangeLy=radius,FuelName=ship.FuelName,FuelTypeId=ship.FuelTypeId};
        var from=map.SystemsById[query.From];
        if(blocked.Contains(from.Id)||from.RegionId==10000070) throw new InvalidDataException("起点在避开列表或属于特殊空间。");
        var candidates=map.SystemsById.Values.Where(s=>s.Security<0.45 && !blocked.Contains(s.Id)
            && s.RegionId!=10000070 && s.RegionId<11000000 && map.GetNeighbourIds(s.Id).Count>0).ToArray();
        double fatigue=0,waitBeforeNext=0;
        foreach(var end in (query.Waypoints??[]).Append(query.To))
        {
            if(end==from.Id)continue;
            var open=candidates.ToDictionary(s=>s.Id);
            if(!open.ContainsKey(end))throw new InvalidDataException("途经或终点位于高安、特殊空间或避开列表。");
            open.Remove(from.Id);
            var queue=new Queue<StarSystem>();
            queue.Enqueue(from);
            var previous=new Dictionary<long,StarSystem>();
            while(!previous.ContainsKey(end) && queue.TryDequeue(out var current))
            {
                ct.ThrowIfCancellationRequested();
                foreach(var next in open.Values)
                {
                    var distance=Distance(current,next);
                    if(!(distance>0 && distance<=radius))continue;
                    previous.Add(next.Id,current);
                    queue.Enqueue(next);
                    open.Remove(next.Id);
                    if(next.Id==end)break;
                }
            }
            if(!previous.ContainsKey(end))throw new InvalidDataException("当前射程和避开条件下没有可用的跳跃路线。");
            var path=new Stack<StarSystem>();
            for(var n=map.SystemsById[end];n.Id!=from.Id;n=previous[n.Id])path.Push(n);
            foreach(var next in path)
            {
                var ly=Distance(from,next);
                var fuel=Math.Ceiling(ly*ship.FuelPerLy*(1-0.1*query.Jfc)*(StarmapAnalyzer.IsJumpFreighter(ship)?1-0.1*query.Jf:1));
                // Both timers decay together. Only waits before departure count towards arrival.
                result.WaitMinutes+=waitBeforeNext;
                fatigue=Math.Max(0,fatigue-waitBeforeNext);
                var factor=1+ly*ship.FatigueMultiplier;
                var cooldown=Math.Min(30,Math.Max(factor,fatigue/10));
                var after=Math.Min(300,Math.Max(10,fatigue)*factor);
                result.Hops.Add(new(){From=from.Id,To=next.Id,DistanceLy=ly,Fuel=fuel,
                    ArrivalMinutes=result.WaitMinutes,FatigueBeforeMinutes=fatigue,
                    CooldownMinutes=cooldown,FatigueMinutes=after});
                result.TotalFuel+=fuel;
                result.TotalLy+=ly;
                waitBeforeNext=cooldown;
                fatigue=after;
                from=next;
            }
        }
        if(result.Hops.Count==0)throw new InvalidDataException("请选择不同的起点和终点。");
        return result;
    }
}
