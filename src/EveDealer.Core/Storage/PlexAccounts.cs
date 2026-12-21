namespace EveDealer.Core.Storage;

public sealed record PlexPilot(long Id, string Name, string? Label, long? Quantity, long Stamp,
    string Status, bool Changed)
{
    public bool Ready => Status=="完整";
}

public sealed record PlexAccount(string Label, long? Physical, long? Vault, long VaultTime,
    long? Total, double? Value, string Status);

public sealed record PlexReport(List<PlexPilot> Pilots, List<PlexAccount> Accounts, double? Price, long PriceTime)
{
    public PlexAccount? AccountFor(long pilot)
    {
        var label = Pilots.FirstOrDefault(p => p.Id == pilot)?.Label;
        return label == null ? null : Accounts.FirstOrDefault(a => string.Equals(a.Label, label, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed partial class CharacterStore
{
    public void AssignPlexAccount(long pilot, string? label)
    {
        label=label?.Trim();
        if (pilot<=0 || label is {Length:0 or >40} || label?.Any(char.IsControl)==true)
            throw new ArgumentException("请输入 1–40 字的本地标签。");
        using var conn=_db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText=label==null ? "DELETE FROM plex_members WHERE pilot=$id" : """
            INSERT INTO plex_members(pilot,label) VALUES($id,$name)
            ON CONFLICT(pilot) DO UPDATE SET label=excluded.label,confirmed_qty=NULL
            WHERE label<>excluded.label;
            """;
        cmd.Parameters.AddWithValue("$id",pilot);
        if(label!=null)cmd.Parameters.AddWithValue("$name",label);
        cmd.ExecuteNonQuery();
    }

    public PlexReport ReadPlexAccounts()
    {
        using var conn=_db.OpenConnection();
        using var tx=conn.BeginTransaction(deferred:true);
        using var cmd=conn.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            WITH pilots(id) AS (
                SELECT character_id FROM auth_tokens UNION SELECT character_id FROM characters
                UNION SELECT pilot FROM plex_members
            ), items AS (
                SELECT owner_id,quantity,count(*) OVER (PARTITION BY item_id) AS copies
                FROM assets WHERE type_id=44992 AND owner_type='character' AND quantity>0
            )
            SELECT id,coalesce(t.character_name,c.name),m.label,s.stamp,m.confirmed_qty,
                CASE WHEN t.character_id IS NULL OR t.needs_relogin=1
                      OR instr(' '||t.scopes||' ',' esi-assets.read_assets.v1 ')=0 THEN '未授权'
                     WHEN x.stamp IS NOT NULL THEN '已取消'
                     WHEN f.stamp IS NOT NULL THEN '同步失败'
                     WHEN s.stamp IS NULL THEN '未同步'
                     WHEN max(i.copies)>1 THEN '实例冲突'
                     ELSE '完整' END,
                coalesce(sum(i.quantity),0)
            FROM pilots
            LEFT JOIN characters c ON c.character_id=id
            LEFT JOIN auth_tokens t ON t.character_id=id
            LEFT JOIN plex_members m ON m.pilot=id
            LEFT JOIN snapshot_times s ON s.pilot=id AND s.module='assets'
            LEFT JOIN snapshot_times f ON f.pilot=id AND f.module='assets.failed'
            LEFT JOIN snapshot_times x ON x.pilot=id AND x.module='assets.cancelled'
            LEFT JOIN items i ON i.owner_id=id
            GROUP BY id ORDER BY 2;
            """;
        var people=new List<PlexPilot>();
        using(var r=cmd.ExecuteReader())
        {
            while(r.Read())
            {
                var id=r.GetInt64(0);
                long? qty=r.IsDBNull(3)?null:r.GetInt64(6);
                people.Add(new(id,r.IsDBNull(1)?$"角色 #{id}":r.GetString(1),r.IsDBNull(2)?null:r.GetString(2),
                    qty,r.IsDBNull(3)?0:r.GetInt64(3),r.GetString(5),r.IsDBNull(4)||qty!=r.GetInt64(4)));
            }
        }
        cmd.CommandText="SELECT price,updated_at FROM plex_quote";
        double? price=null;
        long stamp=0;
        using(var r=cmd.ExecuteReader())
            if(r.Read() && r.GetDouble(0)>0 && double.IsFinite(r.GetDouble(0)))
                (price,stamp)=(r.GetDouble(0),r.GetInt64(1));
        var vaults=new Dictionary<string,(long? Qty,long Stamp)>(StringComparer.OrdinalIgnoreCase);
        cmd.CommandText="SELECT label,qty,stamp FROM manual_vault";
        using(var r=cmd.ExecuteReader())
            while(r.Read())vaults[r.GetString(0)]=(r.GetInt64(1),r.GetInt64(2));
        var groups=people.Where(x=>x.Label!=null).ToLookup(x=>x.Label!,vaults.Comparer);
        foreach(var g in groups)vaults.TryAdd(g.Key,default);
        var accounts=new List<PlexAccount>();
        foreach(var (label,vault) in vaults.OrderBy(k=>k.Key))
        {
            var members=groups[label];
            long? physical=null,total=null;
            try
            {
                if(members.Any() && members.All(x=>x.Ready))
                    physical=members.Sum(x=>x.Quantity!.Value);
                total=checked(physical+vault.Qty);
            }
            catch(OverflowException)
            {
                accounts.Add(new(label,physical,vault.Qty,vault.Stamp,null,null,"数量超限"));
                continue;
            }
            var status=!members.Any()?"未关联角色":physical==null?"数据不完整":vault.Qty==null?"金库未填":
                members.Any(x=>x.Changed)?"金库待核对":"已核对";
            accounts.Add(new(label,physical,vault.Qty,vault.Stamp,total,total*price,status));
        }
        return new(people,accounts,price,stamp);
    }
}
