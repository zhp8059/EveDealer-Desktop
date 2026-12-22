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
        public int Participations,Losses,Priced,Finals,UnknownFinals,MissingOut,MissingIn;
        public decimal Dealt,Taken,Value;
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
                if(p.DamageKnown)Dealt+=p.Damage;else MissingOut++;
                if(p.FinalBlow==true)Finals++;
                if(p.FinalBlow==null)UnknownFinals++;
            }
        }
    }
    public Dictionary<long,Totals> People {get;}=[];
    public Dictionary<(int Side,int Ship),Totals> Fleet {get;}=[];
    public Dictionary<(int Source,int Target),Totals> Damage {get;}=[];
    public Dictionary<int,Totals> Teams {get;}=[];
    public Totals Total {get;}=new();

    public BattleReports(IEnumerable<Loss> events,BattleSides sides,CancellationToken ct=default)
    {
        static Totals Row<TKey>(Dictionary<TKey,Totals> rows,TKey key) where TKey:notnull
        {
            if(!rows.TryGetValue(key,out var row))rows.Add(key,row=new());
            return row;
        }
        foreach(var k in events)
        {
            ct.ThrowIfCancellationRequested();
            var victimSide=sides.Side(k);
            void Record(Pilot p,int side,bool victim)
            {
                Total.Count(k,p,side,victim);
                Row(Teams,side).Count(k,p,side,victim);
                if(p.Character>0)Row(People,p.Character).Count(k,p,side,victim);
                else if(!victim)return;
                Row(Fleet,(side,p.Ship)).Count(k,p,side,victim);
            }
            Record(k.Victim,victimSide,true);
            foreach(var p in k.Attackers)
            {
                int side=p.Character>0?sides.Side(p.Org):-1;
                Record(p,side,false);
                Row(Damage,(side,victimSide)).Count(k,p,side,false);
            }
        }
    }
}
