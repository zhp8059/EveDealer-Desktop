using MaoshaPort.Starmap;

namespace EveDealer.Core.Services;

public static class Ansiblex
{
    // CCP SDE type 35841, attributes 482 (GJ), 55 (ms) and 867 (ly). Costs use attribute 6364.
    public const decimal Capacity=1250m;
    public const double Cycle=375;
    // Industrial capitals, freighters and jump freighters with an SDE cost are eligible on gate routes.
    public static bool CanBridge(int group, decimal cost)=>cost>0 && group is not (30 or 485 or 547 or 659 or 1538 or 4594 or 5120);
    public record Link(long A,long B,decimal? APercent=null,decimal? BPercent=null);
    public record Leg(long From,long To,int Zone=0,decimal Cost=0,double Wait=0);
    public record Estimate(decimal Total,double Minutes,decimal Remaining,int Batches);
    public static int Zone(double distance) => distance switch
    {
        <0 => throw new ArgumentException("距离不能为负"), <=5=>1, <=10=>2, <=15=>3, <=20=>4, _=>5
    };
    public static int Factor(int zone)=>zone switch {1=>0,2=>2,3=>6,4=>9,5=>15,_=>throw new ArgumentException("分区无效")};

    public static void Validate(StarmapIndex map,Link edge)
    {
        if(!map.SystemsById.TryGetValue(edge.A,out var a)||!map.SystemsById.TryGetValue(edge.B,out var b)||
            a.Id==b.Id || a.Security>0 || b.Security>0 || a.RegionId is 10000070 or >=11000000 || b.RegionId is 10000070 or >=11000000 ||
            LocalNavigation.Distance(a,b) is not (>0 and <=5) || edge.APercent is <0 or >100 || edge.BPercent is <0 or >100)
            throw new InvalidDataException("请核对跳桥，两端须为不同的零安普通星系、距离不超过 5 光年，电容为 0–100%。");
    }

    // Estimate only. The observed percentage is supplied by the pilot, not a live structure reading.
    public static double ChargeMinutes(decimal current,decimal target)
    {
        if(current is <0 or >Capacity || target is <0 or >Capacity)throw new ArgumentOutOfRangeException();
        if(target<=current)return 0;
        double At(decimal value)=>value==Capacity?Cycle:Math.Min(Cycle,-Cycle/5*Math.Log(1-Math.Sqrt((double)(value/Capacity))));
        return Math.Max(.001,At(target)-At(current));
    }

    public static Estimate Fleet(IEnumerable<(decimal Base,int Count)> ships,int zone,decimal available)
    {
        if(available is <0 or >Capacity)throw new ArgumentException("电量超出范围");
        var rows=ships.Select(x=>(Unit:x.Base*Factor(zone),x.Count,x.Base)).ToArray();
        if(rows.Length==0 || rows.Any(x=>x.Base<=0 || x.Count is <1 or >10000 || x.Unit>Capacity) || rows.Sum(x=>(long)x.Count)>10000)
            throw new ArgumentException("请核对船型、单艘通行限制和编队数量（1–10000）");
        decimal total=rows.Sum(x=>x.Unit*x.Count);
        if(total<=available)return new(total,0,available-total,1);
        var best=new Estimate(total,total<=Capacity?ChargeMinutes(available,total):double.PositiveInfinity,0,1);
        // Compare waiting together and staggered crossings close to peak recharge.
        foreach(var order in new[]{rows.OrderByDescending(x=>x.Unit),rows.OrderBy(x=>x.Unit)})
        {
            var cap=available;
            decimal left=total;
            double elapsed=0;
            int batches=0;
            foreach(var (unit,count,_) in order)
            for(int i=0;i<count;i++)
            {
                var goal=Math.Min(left,Capacity/4+unit/2);
                if(cap<goal)
                {
                    elapsed+=ChargeMinutes(cap,goal);
                    cap=goal;
                    batches++;
                }
                else if(batches==0)batches=1;
                cap-=unit; left-=unit;
            }
            if(elapsed<best.Minutes)best=new(total,elapsed,cap,batches);
        }
        return best;
    }

    public static List<Leg> Route(StarmapIndex index,long start,long end,long[] via,long[] avoid,
        string mode,Link[] links,long? capital,decimal baseCost,int count,decimal percent,bool allowWait,CancellationToken ct)
    {
        var stops=avoid.ToHashSet();
        if(percent is <0 or >100 || count is <1 or >10000 || baseCost<=0 || capital.HasValue&&!index.SystemsById.ContainsKey(capital.Value))
            throw new InvalidDataException("请核对电容、选船、数量及首都");
        var bridges=new Dictionary<long,(long To,decimal Charge)>();
        foreach(var link in links)
        {
            Validate(index,link);
            if(!bridges.TryAdd(link.A,(link.B,(link.APercent??percent)*Capacity/100)) ||
               !bridges.TryAdd(link.B,(link.A,(link.BPercent??percent)*Capacity/100)))
                throw new InvalidDataException("同一星系重复登记跳桥");
        }
        var result=new List<Leg>();
        bool Can(long id)=>!stops.Contains(id) && index.SystemsById.TryGetValue(id,out var s) && (mode!="high" || s.Security>=.45);
        foreach(var dest in via.Append(end))
        {
            ct.ThrowIfCancellationRequested();
            if(!Can(start)||!Can(dest))throw new InvalidDataException("起终点或途经点与避开条件或全高安设置冲突");
            if(dest==start)continue;
            var parent=new Dictionary<long,Leg>();
            var best=new Dictionary<long,(decimal First,decimal Second,double Delay)>{{start,default}};
            var queue=new PriorityQueue<long,(decimal First,decimal Second,double Delay)>();
            queue.Enqueue(start,default);
            while(queue.TryDequeue(out var u,out var distance))
            {
                ct.ThrowIfCancellationRequested();
                if(distance!=best[u])continue;
                if(u==dest)break;
                void Visit(Leg leg)
                {
                    if(!Can(leg.To))return;
                    var high=index.SystemsById[leg.To].Security>=.45;
                    var weight=mode=="secure"&&!high || mode=="insecure"&&high?1000:1;
                    var score=(distance.First+(mode=="save"?leg.Cost:weight),distance.Second+(mode=="save"?1:leg.Cost),distance.Delay+leg.Wait);
                    if(best.TryGetValue(leg.To,out var prior)&&prior.CompareTo(score)<=0)return;
                    parent[leg.To]=leg;best[leg.To]=score;queue.Enqueue(leg.To,score);
                }
                foreach(var v in index.GetNeighbourIds(u)) Visit(new(u,v));
                if(!bridges.TryGetValue(u,out var b))continue;
                int zone=capital is long c?Zone(LocalNavigation.Distance(index.SystemsById[c],index.SystemsById[b.To])):5;
                var e=Fleet([(baseCost,count)],zone,b.Charge);
                if(allowWait || e.Minutes==0)Visit(new(u,b.To,zone,e.Total,e.Minutes));
            }
            if(!parent.ContainsKey(dest))throw new InvalidDataException("路线不可达，请核对避开列表、全高安及等待回充条件。");
            var legPath=new Stack<Leg>();
            for(var v=dest;v!=start;v=parent[v].From)legPath.Push(parent[v]);
            foreach(var leg in legPath)
            {
                result.Add(leg);
                if(leg.Zone>0)
                {
                    var b=bridges[leg.From];
                    bridges[leg.From]=(leg.To,Fleet([(baseCost,count)],leg.Zone,b.Charge).Remaining);
                }
            }
            start=dest;
        }
        if(result.Count==0)throw new InvalidDataException("请选择不同的起点和终点");
        return result;
    }
}
