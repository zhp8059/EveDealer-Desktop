using EveDealer.Core.Services;
using System.IO;

namespace EveDealer.Core.Storage;

public sealed partial class CharacterStore
{
    public (string Scope,long? Site) BlueprintScope(long pilot)
    {
        using var db=_db.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT scope,site FROM blueprint_stock_scope WHERE pilot=$pilot";
        cmd.Parameters.AddWithValue("$pilot",pilot);
        using var r=cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0),r.IsDBNull(1)?null:r.GetInt64(1)) : ($"char:{pilot}",null);
    }

    public void SaveBlueprintScope(long pilot,string scope,long? site)
    {
        using var db=_db.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="INSERT OR REPLACE INTO blueprint_stock_scope VALUES($pilot,$scope,$site)";
        cmd.Parameters.AddWithValue("$pilot",pilot);
        cmd.Parameters.AddWithValue("$scope",scope);
        cmd.Parameters.AddWithValue("$site",(object?)site??DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public sealed record StockBalance(Dictionary<int,long> Quantities,HashSet<long> Sites,string Status);

    // Read grants, timestamps and stock in the same SQLite snapshot, including confirmed empty inventories.
    public StockBalance ProcurementStock(string scope,long? site,long? pilot=null)
    {
        using var db=_db.OpenConnection();
        using var tx=db.BeginTransaction(deferred:true);
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            WITH pilots AS (
                SELECT a.character_id id,a.character_name name,c.corporation_id corp,c.corporation_name label,
                    ' '||a.scopes||' ' scopes,c.roles_json roles,a.needs_relogin=0 active
                FROM auth_tokens a LEFT JOIN characters c USING(character_id)
            ), owners(id,kind,label,module,allowed) AS (
                SELECT id,'character','角色 '||name,'assets',active AND instr(scopes,' esi-assets.read_assets.v1 ')>0
                FROM pilots WHERE $scope IN ('all','char:'||id)
                UNION ALL
                SELECT corp,'corporation','军团 '||coalesce(nullif(label,''),corp),'corp.assets',
                    max(active AND instr(scopes,' esi-assets.read_corporation_assets.v1 ')>0
                        AND (rc.viewer IS NULL OR rc.viewer=id)
                        AND CASE WHEN json_valid(roles) AND json_type(roles,'$.roles')='array'
                            THEN EXISTS(SELECT 1 FROM json_each(roles,'$.roles') WHERE value='Director') ELSE 1 END)
                FROM pilots LEFT JOIN stock_receipts rc ON rc.owner=corp AND rc.kind='corporation'
                WHERE corp>0 AND $scope IN ('all','corp:'||corp) GROUP BY corp
            )
            SELECT o.id,o.kind,o.label,o.allowed,s.stamp,f.stamp,b.incomplete,b.expires
            FROM owners o LEFT JOIN snapshot_times s ON s.pilot=o.id AND s.module=o.module
            LEFT JOIN snapshot_times f ON f.pilot=o.id AND f.module=o.module||'.failed'
            LEFT JOIN stock_receipts b ON b.owner=o.id AND b.kind=o.kind
            WHERE $pilot IS NULL OR EXISTS(SELECT 1 FROM pilots WHERE id=$pilot AND active)
            """;
        cmd.Parameters.AddWithValue("$scope",scope);
        cmd.Parameters.AddWithValue("$pilot",(object?)pilot??DBNull.Value);
        var owners=new List<(long Id,string Kind)>();
        long oldest=long.MaxValue;
        bool unknown=false;
        using(var r=cmd.ExecuteReader())
        while(r.Read())
        {
            string label=r.GetString(2);
            if(!r.GetBoolean(3))throw new InvalidDataException(label+" 缺少有效资产授权或职位，请核对后同步");
            if(!r.IsDBNull(5))throw new InvalidDataException(label+" 库存同步失败或已取消，请重新同步");
            if(r.IsDBNull(4) || r.IsDBNull(6) || r.GetBoolean(6))
                throw new InvalidDataException(label+" 库存未完整同步，请刷新资产");
            if(r.IsDBNull(7) || r.GetInt64(7)<=0)unknown=true;
            else if(r.GetInt64(7)<=DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                throw new InvalidDataException(label+" 库存已过期，请刷新资产");
            oldest=Math.Min(oldest,r.GetInt64(4));
            owners.Add((r.GetInt64(0),r.GetString(1)));
        }
        if(owners.Count==0)throw new InvalidDataException("角色或库存归属已失效，请重选");
        cmd.CommandText=MainScheduleSnapshotLoader.StockSql;
        cmd.Parameters.Clear();
        var owner=cmd.Parameters.Add("$owner",Microsoft.Data.Sqlite.SqliteType.Integer);
        var type=cmd.Parameters.Add("$type",Microsoft.Data.Sqlite.SqliteType.Text);
        cmd.Parameters.AddWithValue("$site",DBNull.Value);
        var quantities=new Dictionary<int,long>();
        var sites=new HashSet<long>();
        foreach(var (id,kind) in owners)
        {
            owner.Value=id;
            type.Value=kind;
            using var r=cmd.ExecuteReader();
            while(r.Read())
            {
                long location=r.GetInt64(1);
                sites.Add(location);
                if(site.HasValue && location!=site) continue;
                int item=r.GetInt32(0);
                quantities[item]=checked(quantities.GetValueOrDefault(item)+r.GetInt64(2));
            }
        }
        return new(quantities,sites,$"库存同步 {DateTimeOffset.FromUnixTimeSeconds(oldest).ToLocalTime():MM-dd HH:mm}"+
            (unknown?" · 有效期未知":"")+(site==null && sites.Count>1?" · 跨站需搬运":""));
    }
}
