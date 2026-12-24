using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

public sealed record LogisticsHop(int Step,int SystemId,string Name,double? Security)
{
    public bool High=>Zone=="高安";
    public string Zone=>SecurityZone(Security);
    public static string SecurityZone(double? security)=>security switch
    {
        >=0.45 and <=1=>"高安", >0 and <0.45=>"低安", >=-1 and <=0=>"零安", _=>"未知"
    };
}

public sealed record LogisticsRouteSystem(int SystemId,string Name,string English,double? Security)
{
    public string Region { get; init; } = "";
}

public sealed class LogisticsRouteGraph
{
    readonly Dictionary<int,(string Name,string English,double? Security)> _systems=new();
    readonly Dictionary<int,List<int>> _gates=new();

    public int SystemCount=>_systems.Count;
    public IEnumerable<LogisticsRouteSystem> Systems=>_systems.Select(s=>new LogisticsRouteSystem(s.Key,s.Value.Name,s.Value.English,s.Value.Security));

    public static LogisticsRouteGraph From(IEnumerable<LogisticsRouteSystem> systems,IEnumerable<(int From,int To)> gates)
    {
        ArgumentNullException.ThrowIfNull(systems);ArgumentNullException.ThrowIfNull(gates);
        var graph=new LogisticsRouteGraph();
        foreach(var system in systems)
        {
            if(graph._systems.ContainsKey(system.SystemId))throw new ArgumentException($"重复的星系 ID：{system.SystemId}。");
            graph._systems[system.SystemId]=(system.Name??"",system.English??"",system.Security);
        }
        foreach(var (from,to) in gates)
        {
            if(!graph._gates.TryGetValue(from,out var links))graph._gates[from]=links=[];
            links.Add(to);
        }
        return graph;
    }

    public static LogisticsRouteGraph Load(DealerDb db)
    {
        ArgumentNullException.ThrowIfNull(db);
        var graph=new LogisticsRouteGraph();
        using var conn=db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT system_id,name_zh,name_en,security FROM sde_solar_systems ORDER BY system_id;";
        using(var r=cmd.ExecuteReader())
            while(r.Read())graph._systems[r.GetInt32(0)]=(r.GetString(1),r.GetString(2),r.IsDBNull(3)?null:r.GetDouble(3));
        cmd.CommandText="SELECT from_system_id,to_system_id FROM sde_stargates ORDER BY from_system_id,to_system_id;";
        using(var r=cmd.ExecuteReader())
            while(r.Read())
            {
                int from=r.GetInt32(0),to=r.GetInt32(1);
                if(!graph._gates.TryGetValue(from,out var links))graph._gates[from]=links=[];
                links.Add(to);
            }
        return graph;
    }

    public int Resolve(string raw)
    {
        string value=(raw??"").Trim();
        if(int.TryParse(value,out int id)&&_systems.ContainsKey(id))return id;
        if(value=="艾玛")value="Amarr";
        var matches=_systems.Where(s=>value.Length>0&&(s.Value.Name.Equals(value,StringComparison.OrdinalIgnoreCase)||
            s.Value.English.Equals(value,StringComparison.OrdinalIgnoreCase))).Take(2).ToList();
        if(matches.Count!=1)throw new ArgumentException("星系名称缺失或不唯一，请输入完整中英文名或星系 ID。");
        return matches[0].Key;
    }

    public HashSet<int> ParseAvoided(string text)
    {
        var ids=new HashSet<int>();
        foreach(var value in (text??"").Split([',','，','、',';','；','\r','\n'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
        {
            try{ids.Add(Resolve(value));}
            catch(ArgumentException){throw new ArgumentException($"无法识别避让星系「{value}」，请核对全名或使用星系 ID。");}
        }
        return ids;
    }

    public IReadOnlyList<LogisticsHop> Route(string origin,string destination,bool preferHigh=false,IReadOnlySet<int>? avoid=null,bool preferLow=false,CancellationToken ct=default)
    {
        int a=Resolve(origin),b=Resolve(destination);
        if(avoid is not null && (avoid.Contains(a)||avoid.Contains(b)))throw new ArgumentException("避让列表包含起点或终点，请先移除。");
        var previous=new Dictionary<int,int>{{a,a}};
        var best=new Dictionary<int,(int Risk,int Jumps)>{{a,(0,0)}};
        var queue=new PriorityQueue<int,(int Risk,int Jumps,int Sequence)>();
        int sequence=0;queue.Enqueue(a,(0,0,sequence++));
        while(queue.TryDequeue(out int current,out var rank))
        {
            ct.ThrowIfCancellationRequested();
            if(best[current]!=(rank.Risk,rank.Jumps))continue;
            if(current==b)
            {
                var path=new Stack<int>();
                while(current!=a){path.Push(current);current=previous[current];}
                path.Push(a);
                return path.Select((id,index)=>new LogisticsHop(index,id,_systems[id].Name,_systems[id].Security)).ToList();
            }
            if(!_gates.TryGetValue(current,out var links))continue;
            foreach(int nextId in links)
            {
                if(avoid?.Contains(nextId)==true || !_systems.TryGetValue(nextId,out var system))continue;
                bool penalize = preferHigh && system.Security is not (>=0.45 and <=1) || preferLow && system.Security is not (>0 and <0.45);
                int risk=rank.Risk+(penalize?1:0);
                var next=(risk,rank.Jumps+1);
                if(best.TryGetValue(nextId,out var known)&&known.CompareTo(next)<=0)continue;
                best[nextId]=next;previous[nextId]=current;queue.Enqueue(nextId,(risk,rank.Jumps+1,sequence++));
            }
        }
        return [];
    }
}
