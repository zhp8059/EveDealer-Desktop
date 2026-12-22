namespace EveDealer.Core.Services;

public sealed record BattleSides(int Version,Guid Snapshot,Dictionary<string,int> Auto,
    Dictionary<string,int> Manual,Dictionary<long,int> Overrides,string[] Labels)
{
    public int Side(Loss loss) => Overrides.TryGetValue(loss.Id,out int side)?side:Side(loss.Victim.Org);
    public int Side(string org) => Manual.GetValueOrDefault(org,Auto.GetValueOrDefault(org));
    public void Check(Guid id)
    {
        if(Version!=1 || Snapshot!=id || Auto==null || Manual==null || Overrides==null || Labels is not {Length:6} || Labels.Any(x=>string.IsNullOrWhiteSpace(x) || x.Length>18)
            || Auto.Values.Concat(Manual.Values).Concat(Overrides.Values).Any(x=>x is <0 or >5))
            throw new InvalidDataException("势力配置无效或版本不支持。");
    }

    public static BattleSides Infer(BattleSnapshot snapshot)
    {
        const double tolerance=.25;
        var enemies=new Dictionary<string,Dictionary<string,double>>();
        var weight=new Dictionary<string,double>();
        // Keep only the linear per-event shares until the 50 participating organisations are known.
        var events=new List<(string Org,double Share)[]>();
        void Hostile(string a,string b,double amount)
        {
            if(!enemies.TryGetValue(a,out var near))enemies[a]=near=[];
            near[b]=near.GetValueOrDefault(b)+amount;
            weight[a]=weight.GetValueOrDefault(a)+amount;
        }
        foreach(var k in snapshot.Kills.OrderBy(x=>x.Id))
        {
            var target=k.Victim.Org;
            if(target=="" || k.Victim.Character<=0)continue;
            var damage=k.Attackers.Where(a=>a.Character>0 && a.Org!="" && a.Org!=target)
                .GroupBy(a=>a.Org).Select(g=>(g.Key,Damage:g.Sum(p=>(double)Math.Max(0,p.Damage))))
                .OrderBy(p=>p.Key,StringComparer.Ordinal).ToArray();
            double total=damage.Sum(x=>x.Damage);
            var shares=damage.Select(d=>(d.Key,Share:total>0?d.Damage/total:1d/damage.Length)).Where(x=>x.Share>0).ToArray();
            foreach(var (attacker,share) in shares)
            {
                Hostile(target,attacker,share);
                Hostile(attacker,target,share);
                weight[attacker]+=share*(1-share);
            }
            if(shares.Length>1)events.Add(shares);
        }
        var ranked=weight.Keys.OrderByDescending(o=>weight[o]).ThenBy(o=>o,StringComparer.Ordinal).Take(50).ToArray();
        var rank=ranked.Select((o,i)=>(o,i)).ToDictionary(x=>x.o,x=>x.i);
        var cooperation=new double[50,50];
        foreach(var group in events)
        {
            var active=group.Where(a=>rank.ContainsKey(a.Org)).Select(a=>(Index:rank[a.Org],a.Share)).ToArray();
            foreach(var a in active)foreach(var b in active)cooperation[a.Index,b.Index]+=a.Share*b.Share;
        }
        var result=new BattleSides(1,snapshot.Id,[],[],[],["未分类","蓝方","红方","绿方","紫方","橙方"]);
        int assigned=0;
        foreach(var org in ranked)
        {
            var near=enemies[org];
            double best=0;
            int slot=0;
            for(int i=1;i<=assigned;i++)
            {
                double conflict=0,bond=0;
                foreach(var (member,side) in result.Auto)
                {
                    if(side!=i)continue;
                    conflict+=near.GetValueOrDefault(member);
                    bond+=cooperation[rank[org],rank[member]];
                    foreach(var (enemy,d) in near)bond+=Math.Min(d,enemies[member].GetValueOrDefault(enemy));
                }
                if(conflict<=tolerance && bond>best){best=bond;slot=i;}
            }
            if(slot==0 && assigned<5)slot=++assigned;
            if(slot!=0)result.Auto[org]=slot;
        }
        return result;
    }
}

public sealed class LossTimeline
{
    public Loss[] Items {get;}
    public decimal[] Values {get;}
    public int[] Known {get;}
    public int MissingPosition {get;}
    public LossTimeline(Loss[] sorted)
    {
        Items=sorted;
        Values=new decimal[sorted.Length+1];
        Known=new int[sorted.Length+1];
        for(int i=0;i<sorted.Length;i++)
        {
            Values[i+1]=Values[i]+(sorted[i].Value??0);
            Known[i+1]=Known[i]+(sorted[i].Value.HasValue?1:0);
            if(sorted[i].Position==null)MissingPosition++;
        }
    }
    public int CountAt(DateTimeOffset cursor)
    {
        int low=0,high=Items.Length;
        while(low<high)
        {
            int mid=(low+high)/2;
            if(Items[mid].Time<=cursor)low=mid+1;
            else high=mid;
        }
        return low;
    }
}
