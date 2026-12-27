using System.Text.Json;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Incursion;

namespace EveDealer.Core.Storage;

// Each ESI observation and its derived transitions commit together.
public sealed class IntelHistory(DealerDb db)
{
    T WithStore<T>(Func<Func<string,object?[],List<string>>,T> action)
    {
        using var c=db.OpenConnection();
        using var tx=c.BeginTransaction();
        List<string> Sql(string sql,object?[] args)
        {
            using var cmd=c.CreateCommand();
            cmd.Transaction=tx;
            cmd.CommandText=sql;
            for(int i=0;i<args.Length;i++)cmd.Parameters.AddWithValue("$"+i,args[i]??DBNull.Value);
            using var reader=cmd.ExecuteReader();
            var rows=new List<string>();
            while(reader.Read())rows.Add(reader.GetString(0));
            return rows;
        }
        Sql("""
            CREATE TABLE IF NOT EXISTS intel_occupancy(id INTEGER PRIMARY KEY,observed INTEGER NOT NULL,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS intel_flips(observed INTEGER NOT NULL,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS intel_incursions(id INTEGER PRIMARY KEY,staging INTEGER NOT NULL,ended INTEGER,payload TEXT NOT NULL);
            """,[]);
        var result=action(Sql);
        tx.Commit();
        return result;
    }

    // Store the unmodified CCP batch, including empty responses and fields added in future.
    internal List<string> ObserveCampaigns(DateTimeOffset time, string raw) => WithStore(sql =>
    {
        var now = time.ToUnixTimeSeconds();
        sql("CREATE TABLE IF NOT EXISTS intel_campaigns(observed INTEGER PRIMARY KEY, payload TEXT NOT NULL)", []);
        sql("INSERT OR IGNORE INTO intel_campaigns VALUES($0,$1)", [now, raw]);
        sql("DELETE FROM intel_campaigns WHERE observed < $0", [now - 3 * 86400]);
        var target = now - 86400;
        return sql("""
            SELECT payload FROM intel_campaigns WHERE observed BETWEEN $0 AND $1
            ORDER BY abs(observed - $2), observed DESC
            """, [target - 900, target + 900, target]);
    });

    sealed record WarPoint(long Owner, double Progress);

    public List<FwSystemFlip> ObserveWar(FwSystemsResponse data)=>WithStore(sql=>
    {
        var now=data.UpdatedAt.ToUnixTimeSeconds();
        // One bounded observation per five-minute bucket, independent of UI refresh frequency.
        // Only compare victory points for the same occupier. A capture resets progress.
        sql("CREATE TABLE IF NOT EXISTS intel_war_progress(bucket INTEGER PRIMARY KEY, observed INTEGER NOT NULL, payload TEXT NOT NULL)",[]);
        var target=now-86400;
        var prior=sql("""
            SELECT payload FROM intel_war_progress
             WHERE bucket BETWEEN $0 AND $1 AND abs(observed-$2)<=900
             ORDER BY abs(observed-$2), observed DESC LIMIT 1
            """,[(target-900)/300,(target+900)/300,target]).FirstOrDefault();
        var baseline=prior==null?[]:JsonSerializer.Deserialize<Dictionary<long,WarPoint>>(prior)!;
        var points=new Dictionary<long,WarPoint>(data.Systems.Count);
        foreach(var s in data.Systems)
        {
            s.HasBaseline=false;
            s.Progress24h=0;
            if(s.VictoryPointsThreshold<=0 || s.OccupierFactionId<=0 || !double.IsFinite(s.Progress))continue;
            points[s.System.Id]=new(s.OccupierFactionId,s.Progress);
            if(baseline.TryGetValue(s.System.Id,out var point) && point.Owner==s.OccupierFactionId)
            {
                s.HasBaseline=true;
                s.Progress24h=Math.Round(s.Progress-point.Progress,2);
            }
        }
        if(points.Count>0)
            sql("""
                INSERT INTO intel_war_progress VALUES($0,$1,$2)
                ON CONFLICT(bucket) DO UPDATE SET observed=$1,payload=$2 WHERE observed<$1
                """,[now/300,now,JsonSerializer.Serialize(points)]);
        sql("DELETE FROM intel_war_progress WHERE bucket<$0",[(now-2*86400)/300]);
        var last=sql("SELECT payload FROM intel_occupancy WHERE id=1 AND observed<$0",[now]).FirstOrDefault();
        var previous=last==null?[]:JsonSerializer.Deserialize<Dictionary<long,long>>(last)!;
        foreach(var s in data.Systems)
            if(previous.TryGetValue(s.System.Id,out long old)&&old!=s.OccupierFactionId)
            {
                var flip=new FwSystemFlip{System=s.System,ObservedAt=data.UpdatedAt,FromFactionId=old,ToFactionId=s.OccupierFactionId};
                sql("INSERT INTO intel_flips VALUES($0,$1)",[now,JsonSerializer.Serialize(flip)]);
            }
        sql("INSERT INTO intel_occupancy VALUES(1,$0,$1) ON CONFLICT(id) DO UPDATE SET observed=$0,payload=$1 WHERE observed<$0",
            [now,JsonSerializer.Serialize(data.Systems.ToDictionary(s=>s.System.Id,s=>s.OccupierFactionId))]);
        sql("DELETE FROM intel_flips WHERE observed<$0",[now-7*86400]);
        return sql("SELECT payload FROM intel_flips WHERE observed BETWEEN $0 AND $1 ORDER BY observed DESC",[now-7*86400,now]).Select(s=>JsonSerializer.Deserialize<FwSystemFlip>(s)!).ToList();
    });

    public record Change(long SystemId,long Previous,long Current,long Time);
    public List<Change> SovereigntyChanges(Dictionary<long,long>? owners=null,long stamp=0) => WithStore(sql=>
    {
        sql("CREATE TABLE IF NOT EXISTS sov_baseline(id INTEGER PRIMARY KEY,stamp INTEGER,payload TEXT); CREATE TABLE IF NOT EXISTS sov_changes(stamp INTEGER,payload TEXT)",[]);
        var last=sql("SELECT payload FROM sov_baseline WHERE stamp<$0",[stamp]).SingleOrDefault();
        if (owners is {Count:>0} && stamp>0)
        {
            if(last!=null)
            {
                var previous=JsonSerializer.Deserialize<Dictionary<long,long>>(last)!;
                foreach(var (id,current) in owners)
                    if(previous.TryGetValue(id,out var old) && old!=current)
                        sql("INSERT INTO sov_changes VALUES($0,$1)",[stamp,JsonSerializer.Serialize(new Change(id,old,current,stamp))]);
            }
            sql("INSERT INTO sov_baseline VALUES(1,$0,$1) ON CONFLICT(id) DO UPDATE SET stamp=$0,payload=$1 WHERE stamp<$0",
                [stamp,JsonSerializer.Serialize(owners)]);
        }
        return sql("SELECT payload FROM sov_changes ORDER BY stamp DESC",[]).Select(x=>JsonSerializer.Deserialize<Change>(x)!).ToList();
    });

    public IncursionListResponse ObserveIncursions(DateTimeOffset time,List<IncursionDetail> items)=>WithStore(sql=>
    {
        var active=sql("SELECT payload FROM intel_incursions WHERE ended IS NULL",[])
            .Select(s=>JsonSerializer.Deserialize<IncursionDetail>(s)!).ToDictionary(s=>s.Staging.Id);
        // An empty observation also ends a snapshot. A delayed response must not reopen it.
        sql("CREATE TABLE IF NOT EXISTS intel_incursion_clock(id INTEGER PRIMARY KEY,utc_ticks INTEGER NOT NULL)",[]);
        var stamp=sql("SELECT CAST(utc_ticks AS TEXT) FROM intel_incursion_clock WHERE id=1",[]).SingleOrDefault();
        DateTimeOffset last;
        if(stamp!=null)last=new DateTimeOffset(long.Parse(stamp),TimeSpan.Zero);
        else
        {
            var ended=sql("SELECT CAST(ended AS TEXT) FROM intel_incursions WHERE ended IS NOT NULL ORDER BY ended DESC LIMIT 1",[]).FirstOrDefault();
            var closed=ended==null?DateTimeOffset.MinValue:DateTimeOffset.FromUnixTimeSeconds(long.Parse(ended));
            last=active.Values.Select(x=>x.UpdatedAt).Append(closed).Max();
        }
        if(time<=last)
            return new IncursionListResponse{UpdatedAt=last,Items=active.Values.Cast<IncursionSummary>().ToList()};
        sql("INSERT OR REPLACE INTO intel_incursion_clock VALUES(1,$0)",[time.UtcTicks]);
        items=items.DistinctBy(x=>x.Staging.Id).ToList();
        foreach(var item in items)
        {
            active.Remove(item.Staging.Id,out var old);
            item.UpdatedAt=time;
            item.FirstSeenAt=old?.FirstSeenAt??time;
            item.SpawnObserved=old?.SpawnObserved??false;
            item.MobilizingAt=old?.MobilizingAt??(item.State=="mobilizing"?time:null);
            item.WithdrawingAt=old?.WithdrawingAt??(item.State=="withdrawing"?time:null);
            item.BossSeenAt=old?.BossSeenAt??(old?.HasBoss==true?old.UpdatedAt:item.HasBoss?time:null);
            if(old!=null)
            {
                item.History=old.History;
                if(item.History.Count==0)
                    item.History.Add(new(){ObservedAt=old.UpdatedAt,Influence=old.Influence,HasBoss=old.HasBoss,State=old.State});
                if(item.Sov.AllianceId==0 && item.Sov.FactionId==0)item.Sov=old.Sov;
                foreach(var star in item.Systems)
                    if(star.Sov.AllianceId==0 && star.Sov.FactionId==0 && old.Systems.FirstOrDefault(s=>s.System.Id==star.System.Id) is {} previous)
                        star.Sov=previous.Sov;
            }
            var point=new IncursionHistoryPoint{ObservedAt=time,Influence=item.Influence,State=item.State,HasBoss=item.HasBoss};
            if(item.History.Count>=2 && item.History[^1].ObservedAt.ToUnixTimeSeconds()/300==time.ToUnixTimeSeconds()/300
                && item.History[^1].State==point.State && item.History[^1].HasBoss==point.HasBoss)item.History[^1]=point;
            else item.History.Add(point);
            if(item.History.Count>4096)item.History.RemoveRange(1,item.History.Count-4096);
            if(old==null)
                item.Id=long.Parse(sql("INSERT INTO intel_incursions(staging,payload) VALUES($0,'') RETURNING CAST(id AS TEXT)",[item.Staging.Id]).Single());
            else item.Id=old.Id;
            sql("UPDATE intel_incursions SET payload=$0 WHERE id=$1",[JsonSerializer.Serialize(item),item.Id]);
        }
        foreach(var old in active.Values)
        {
            old.EndedAt=time;
            sql("UPDATE intel_incursions SET ended=$0,payload=$1 WHERE id=$2",[time.ToUnixTimeSeconds(),JsonSerializer.Serialize(old),old.Id]);
        }
        return new IncursionListResponse{UpdatedAt=time,Items=items.Cast<IncursionSummary>().ToList()};
    });

    public IncursionDetail Detail(long id)=>WithStore(sql=>
        JsonSerializer.Deserialize<IncursionDetail>(sql("SELECT payload FROM intel_incursions WHERE id=$0",[id]).SingleOrDefault()
            ??throw new InvalidDataException("本机未记录此入侵编号。"))!);

    public IncursionHistoryResponse History(string? cursor)=>WithStore(sql=>
    {
        var rows=sql("SELECT payload FROM intel_incursions WHERE ended IS NOT NULL AND id<$0 ORDER BY id DESC LIMIT 51",
            [long.TryParse(cursor,out var id)?id:long.MaxValue]).Select(s=>JsonSerializer.Deserialize<IncursionHistoryItem>(s)!).ToList();
        return new IncursionHistoryResponse{Items=rows.Take(50).ToList(),NextBefore=rows.Count>50?rows[49].Id.ToString():null};
    });
}
