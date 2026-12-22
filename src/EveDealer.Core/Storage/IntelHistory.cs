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

    public List<FwSystemFlip> ObserveWar(FwSystemsResponse data)=>WithStore(sql=>
    {
        var now=data.UpdatedAt.ToUnixTimeSeconds();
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
        return sql("SELECT payload FROM intel_flips ORDER BY observed DESC",[]).Select(s=>JsonSerializer.Deserialize<FwSystemFlip>(s)!).ToList();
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
        foreach(var item in items)
        {
            active.Remove(item.Staging.Id,out var old);
            item.UpdatedAt=time;
            item.FirstSeenAt=old?.FirstSeenAt??time;
            if(old!=null && item.Sov.AllianceId==0 && item.Sov.FactionId==0)item.Sov=old.Sov;
            item.BossSeenAt=old?.BossSeenAt??(item.HasBoss?time:null);
            if(old==null)
                item.Id=long.Parse(sql("INSERT INTO intel_incursions(staging,payload) VALUES($0,'') RETURNING CAST(id AS TEXT)",[item.Staging.Id]).Single());
            else item.Id=old.Id;
            sql("UPDATE intel_incursions SET payload=$0 WHERE id=$1",[JsonSerializer.Serialize(item),item.Id]);
        }
        foreach(var old in active.Values)
        {
            if(old.UpdatedAt>=time)continue;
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
