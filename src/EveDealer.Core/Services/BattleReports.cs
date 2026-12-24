namespace EveDealer.Core.Services;

// Aggregate only when opening a report. A ship observation is a (pilot, type) pair, not a unique hull.
public sealed class BattleReports
{
    public sealed class Totals
    {
        public HashSet<long> Pilots {get;}=[];
        public HashSet<int> Ships {get;}=[];
        public HashSet<int> Sides {get;}=[];
        public long Corporation,Alliance;
        public int Participations,Losses,Priced,Finals,UnknownFinals,KnownOut,MissingOut,MissingIn;
        public decimal Dealt,Taken,Value,StructureDamage;
        public bool UnknownTarget;
        public DateTimeOffset First=DateTimeOffset.MaxValue,Last=DateTimeOffset.MinValue;
        long lastMail;
        internal void Count(Loss k,Pilot p,int side,bool victim)
        {
            if(p.Character>0)Pilots.Add(p.Character);
            if(p.Ship>0)Ships.Add(p.Ship);
            Sides.Add(side);
            if(k.Time<First)First=k.Time;
            if(k.Time>=Last)
            {
                Last=k.Time;
                Corporation=p.Corporation;
                Alliance=p.Alliance;
            }
            if(victim)
            {
                Losses++;
                if(p.DamageKnown)Taken+=p.Damage;else MissingIn++;
                if(k.Value is decimal v){Priced++;Value+=v;}
            }
            else
            {
                if(lastMail!=k.Id){lastMail=k.Id;Participations++;}
                if(p.DamageKnown){KnownOut++;Dealt+=p.Damage;}else MissingOut++;
                if(p.FinalBlow==true)Finals++;
                if(p.FinalBlow==null)UnknownFinals++;
            }
        }
    }
    public Dictionary<long,Totals> People {get;}=[];
    public Dictionary<(int Side,long Character),Totals> Members {get;}=[];
    public Dictionary<(int Side,int Group),Totals> Groups {get;}=[];
    public List<(int Side,Loss Event)> Timeline {get;}=[];
    public Dictionary<(int Side,int Ship),Totals> Fleet {get;}=[];
    public Dictionary<(int Source,int Target),Totals> Damage {get;}=[];
    public Dictionary<int,Totals> Teams {get;}=[];
    public Totals Total {get;}=new();

    public static (Dictionary<int,string> Names,Dictionary<int,int> Categories) GroupInfo(
        Storage.DealerDb db,IEnumerable<int> ids)
    {
        var names=new Dictionary<int,string>();
        var categories=new Dictionary<int,int>();
        using var connection=db.OpenConnection();
        using var cmd=connection.CreateCommand();
        cmd.CommandText="""
            SELECT group_id,category_id,COALESCE(NULLIF(name_zh,''),name_en,'')
              FROM sde_groups WHERE group_id IN (SELECT value FROM json_each($groups))
            """;
        cmd.Parameters.AddWithValue("$groups",System.Text.Json.JsonSerializer.Serialize(ids.Distinct().ToArray()));
        using var reader=cmd.ExecuteReader();
        while(reader.Read())
        {
            int id=reader.GetInt32(0);
            if(!reader.IsDBNull(1))categories[id]=reader.GetInt32(1);
            if(reader.GetString(2) is {Length:>0} name)names[id]=name;
        }
        return (names,categories);
    }

    public static decimal? Efficiency(Totals team,Totals other)
    {
        var sum=team.Value+other.Value;
        return sum>0 && team.Priced==team.Losses && other.Priced==other.Losses ? other.Value/sum : null;
    }

    public BattleReports(IEnumerable<Loss> events,BattleSides sides,CancellationToken ct=default,
        IReadOnlyDictionary<int,int>? shipGroups=null,IReadOnlyDictionary<int,int>? categories=null)
    {
        static Totals Row<TKey>(Dictionary<TKey,Totals> rows,TKey key) where TKey:notnull
        {
            if(!rows.TryGetValue(key,out var row))rows.Add(key,row=new());
            return row;
        }
        bool ordered=true;
        foreach(var k in events)
        {
            ct.ThrowIfCancellationRequested();
            var victimSide=sides.Side(k);
            if(ordered && Timeline.Count!=0)
            {
                var prev=Timeline[^1].Event;
                ordered=prev.Time<k.Time || prev.Time==k.Time && prev.Id<=k.Id;
            }
            Timeline.Add((victimSide,k));
            int category=categories?.GetValueOrDefault(shipGroups?.GetValueOrDefault(k.Victim.Ship)??0)??0;
            void Record(Pilot p,int side,bool victim)
            {
                Total.Count(k,p,side,victim);
                var team=Row(Teams,side);
                team.Count(k,p,side,victim);
                if(!victim)
                {
                    if(category is 23 or 40 or 46 or 65)
                    {
                        if(p.DamageKnown)team.StructureDamage+=p.Damage;
                        else team.UnknownTarget=true;
                    }
                    else if(category==0 && (!p.DamageKnown || p.Damage!=0))team.UnknownTarget=true;
                }
                if(p.Character>0)Row(People,p.Character).Count(k,p,side,victim);
                else if(!victim)return;
                Row(Fleet,(side,p.Ship)).Count(k,p,side,victim);
                Row(Groups,(side,shipGroups?.GetValueOrDefault(p.Ship)??0)).Count(k,p,side,victim);
            }
            Record(k.Victim,victimSide,true);
            foreach(var p in k.Attackers)
            {
                int side=p.Character>0?sides.Side(p.Org):-1;
                Record(p,side,false);
                Row(Damage,(side,victimSide)).Count(k,p,side,false);
            }
        }

        if(!ordered)Timeline.Sort(static (x,y)=>x.Event.Time==y.Event.Time
            ?x.Event.Id.CompareTo(y.Event.Id):x.Event.Time.CompareTo(y.Event.Time));

        // A pilot normally has a single side. Share the three sets and rebuild only split records.
        foreach(var (id,pilot) in People)
            if(pilot.Sides.Count==1)Members[(pilot.Sides.First(),id)]=pilot;
        if(People.Count==Members.Count)return;
        foreach(var (side,k) in Timeline)
        {
            ct.ThrowIfCancellationRequested();
            if(k.Victim.Character>0 && People[k.Victim.Character].Sides.Count>1)
                Row(Members,(side,k.Victim.Character)).Count(k,k.Victim,side,true);
            foreach(var p in k.Attackers)
            {
                if(p.Character<=0 || People[p.Character].Sides.Count==1)continue;
                int source=sides.Side(p.Org);
                Row(Members,(source,p.Character)).Count(k,p,source,false);
            }
        }
    }
}
