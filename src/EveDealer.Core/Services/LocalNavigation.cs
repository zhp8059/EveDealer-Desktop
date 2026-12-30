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

    // The atlas uses astronomical ly. The jump drive uses the CCP value from the map data guide.
    const double JumpLy=9_460_000_000_000_000d/SdeAtlas.MetersPerLy;

    public static double Distance(StarSystem a,StarSystem b)
    {
        var p=a.Position; var q=b.Position;
        if(p.Length<3 || q.Length<3)return double.PositiveInfinity;
        var x=p[0]-q[0]; var y=p[1]-q[1]; var z=p[2]-q[2];
        return Math.Sqrt(x*x+y*y+z*z)/JumpLy;
    }

    public static double FuelForDistance(JumpShip ship,double ly,int conservation,int freighter) =>
        ly*ship.FuelPerLy*(1-0.1*conservation)*(StarmapAnalyzer.IsJumpFreighter(ship)?1-0.1*freighter:1);

    // Static reachability only. A valid cyno, system access and the pilot's timers are not in the SDE.
    public static JumpRouteResponse Jump(StarmapIndex map,JumpShip ship,JumpRouteQuery query,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var radius=StarmapAnalyzer.GetDisplayedRangeLy(ship,query.Jdc);
        if (query.Jdc is <0 or >5 || query.Jfc is <0 or >5 || query.Jf is <0 or >5 ||
            !double.IsFinite(radius) || radius<=0 || !double.IsFinite(ship.FuelPerLy) || ship.FuelPerLy<=0 ||
            !double.IsFinite(ship.FatigueMultiplier) || ship.FatigueMultiplier<0)
            throw new InvalidDataException("请核对跳跃技能和舰船参数。");
        var blocked=query.Avoid?.ToHashSet()??[];
        var result=new JumpRouteResponse{RangeLy=radius,FuelName=ship.FuelName,FuelTypeId=ship.FuelTypeId};
        static bool Located(StarSystem s) => s.Position is [var x,var y,var z,..] &&
            double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z);
        if (!map.SystemsById.TryGetValue(query.From,out var from) || !Located(from))
            throw new InvalidDataException("起点或坐标无效。");
        if(blocked.Contains(from.Id)||from.RegionId is 10000070 or >=11000000) throw new InvalidDataException("起点在避开列表或属于特殊空间。");
        bool highGates=query.UseGates && (StarmapAnalyzer.IsJumpFreighter(ship) || ship.GroupId==898);
        var candidates=map.SystemsById.Values.Where(s=>(highGates || s.Security<0.45) && !blocked.Contains(s.Id)
            && s.RegionId!=10000070 && s.RegionId<11000000 && map.GetNeighbourIds(s.Id).Count>0 && Located(s)).ToArray();
        // Nearby X/Z cells only narrow the search. Each edge still uses the full 3D distance.
        double size=Math.BitIncrement(radius*JumpLy);
        (int X,int Z) Cell(StarSystem s) => ((int)Math.Floor(s.Position[0]/size),(int)Math.Floor(s.Position[2]/size));
        var cells=Enumerable.Range(0,candidates.Length).ToLookup(i=>Cell(candidates[i]));
        var nextIds=new List<int>();
        if(!double.IsFinite(query.Fatigue)||!double.IsFinite(query.Cooldown)||query.Fatigue is <0 or >300 || query.Cooldown is <0 or >30)
            throw new InvalidDataException("当前疲劳应在 0–300 分，冷却在 0–30 分。");
        double fatigue=query.Fatigue,waitBeforeNext=query.Cooldown;
        foreach(var end in (query.Waypoints??[]).Append(query.To))
        {
            if(end==from.Id)continue;
            if(!candidates.Any(s=>s.Id==end))throw new InvalidDataException("途经或终点无效、位于高安、特殊空间或避开列表。");
            var previous=new Dictionary<long,StarSystem>();
            var gates=new HashSet<long>();
            var visited=new bool[candidates.Length];
            var eligible=candidates.ToDictionary(a=>a.Id);
            var best=new Dictionary<long,(int Steps,int Jumps)>{{from.Id,default}};
            var queue=new PriorityQueue<StarSystem,(int Steps,int Jumps,int Order)>();
            int order=0;
            queue.Enqueue(from,default);
            while(queue.TryDequeue(out var current,out var score))
            {
                if(best[current.Id]!=(score.Steps,score.Jumps))continue;
                if(current.Id==end)break;
                ct.ThrowIfCancellationRequested();
                void Next(StarSystem next,bool gate)
                {
                    var rank=(score.Steps+1,score.Jumps+(gate?0:1));
                    if(best.TryGetValue(next.Id,out var prior) && prior.CompareTo(rank)<=0)return;
                    best[next.Id]=rank;
                    previous[next.Id]=current;
                    if(gate)gates.Add(next.Id);else gates.Remove(next.Id);
                    queue.Enqueue(next,(rank.Item1,rank.Item2,++order));
                }
                if(query.UseGates)
                    foreach(var n in map.GetNeighbourIds(current.Id))
                        if(eligible.TryGetValue(n,out var next))Next(next,true);
                var (x,z)=Cell(current);
                nextIds.Clear();
                for(int dx=-1;dx<=1;dx++)
                for(int dz=-1;dz<=1;dz++)
                foreach(int i in cells[(x+dx,z+dz)])
                {
                    if(visited[i] || candidates[i].Id==from.Id || candidates[i].Security>=.45)continue;
                    var distance=Distance(current,candidates[i]);
                    if(!(distance>0 && distance<=radius))continue;
                    visited[i]=true;
                    nextIds.Add(i);
                }
                nextIds.Sort();
                foreach(int i in nextIds)Next(candidates[i],false);
            }
            if(!previous.ContainsKey(end))throw new InvalidDataException("当前射程和避开条件下没有可用的跳跃路线。");
            var path=new Stack<StarSystem>();
            for(var n=map.SystemsById[end];n.Id!=from.Id;n=previous[n.Id])path.Push(n);
            foreach(var next in path)
            {
                var ly=Distance(from,next);
                if(gates.Contains(next.Id))
                {
                    result.Hops.Add(new(){From=from.Id,To=next.Id,Gate=true,DistanceLy=ly,ArrivalMinutes=result.WaitMinutes,
                        FatigueBeforeMinutes=fatigue,FatigueMinutes=fatigue,CooldownMinutes=waitBeforeNext});
                    from=next;
                    continue;
                }
                var fuel=Math.Ceiling(FuelForDistance(ship,ly,query.Jfc,query.Jf));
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
