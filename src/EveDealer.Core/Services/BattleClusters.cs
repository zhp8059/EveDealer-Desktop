namespace EveDealer.Core.Services;

public static class BattleClusters
{
    public const int RangeKm=2_000;
    const double Radius=RangeKm*1_000;
    // A half-radius cube has diagonal < Radius. Every point inside belongs to one component.
    static long Cell(double metres)=>(long)Math.Floor(metres/(Radius/2));

    public static Loss[][] Split(Loss[] sorted)
    {
        var cells=new Dictionary<(int System,long X,long Y,long Z),List<int>>();
        var distinct=new HashSet<(int System,BattlePoint Point)>();
        var parent=new int[sorted.Length];
        int Root(int i)
        {
            while(parent[i]!=i)
            {
                parent[i]=parent[parent[i]];
                i=parent[i];
            }
            return i;
        }

        for(int i=0;i<sorted.Length;i++)
        {
            if(sorted[i].Position is not {Valid:true} p)continue;
            var key=(sorted[i].SystemId,Cell(p.X),Cell(p.Y),Cell(p.Z));
            if(!cells.TryGetValue(key,out var bucket))cells[key]=bucket=[];
            parent[i]=bucket.Count==0?i:bucket[0];
            if(distinct.Add((sorted[i].SystemId,p)))bucket.Add(i);
        }

        foreach(var ((system,x,y,z),bucket) in cells)
        {
            // Visit each pair of occupied cubes once, stopping at the first connecting edge.
            for(long a=x-2;a<=x+2;a++)
            for(long b=y-2;b<=y+2;b++)
            for(long c=z-2;c<=z+2;c++)
            {
                if(!cells.TryGetValue((system,a,b,c),out var other) || other[0]>=bucket[0])continue;
                int left=Root(bucket[0]),right=Root(other[0]);
                if(left!=right && Touches(bucket,other))parent[right]=left;
            }
        }

        bool Touches(List<int> first,List<int> second)
        {
            foreach(int i in first)
            foreach(int j in second)
            {
                var p=sorted[i].Position!;
                var q=sorted[j].Position!;
                double dx=p.X-q.X,dy=p.Y-q.Y,dz=p.Z-q.Z;
                if(dx*dx+dy*dy+dz*dz<=Radius*Radius)return true;
            }
            return false;
        }

        return Enumerable.Range(0,sorted.Length).Where(i=>sorted[i].Position is {Valid:true})
            .GroupBy(Root,i=>sorted[i]).Select(g=>g.ToArray()).OrderByDescending(g=>g.Length).ToArray();
    }
}
