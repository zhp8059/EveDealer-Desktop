using EveDealer.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace EveDealer.Core.Services;

public enum LegacyMarketSnapshotState { Fresh, Expired, InvalidTime, CountMismatch, OneSided }
public sealed record LegacyMarketHubInventory(int RegionId,string Name,long StampUnix,int Pages,int RecordedOrders,int ActualOrders,bool HasBuys,bool HasSells,int HistoryTypes,int HistoryProvenance,int StateCode)
{
    public LegacyMarketSnapshotState State=>(LegacyMarketSnapshotState)StateCode;
    public string StateLabel=>State switch
    {
        LegacyMarketSnapshotState.Fresh=>"有效",
        LegacyMarketSnapshotState.Expired=>"已过期",
        LegacyMarketSnapshotState.InvalidTime=>"时间异常",
        LegacyMarketSnapshotState.CountMismatch=>"订单数不符",
        _=>"仅单边报价"
    };
}
public sealed record LegacyMarketInventory(IReadOnlyList<string> Tables,IReadOnlyList<LegacyMarketHubInventory> Hubs);

public static class LegacyMarketInventoryReader
{
    static readonly HashSet<string> AllowedTables=new(StringComparer.OrdinalIgnoreCase){"hub_orders","hub_sync","market_history","history_sync"};
    static readonly Dictionary<string,string[]> Expected=new(StringComparer.OrdinalIgnoreCase)
    {
        ["hub_orders"]=["region","type_id","buy","price","qty","minimum","order_id"],
        ["hub_sync"]=["region","stamp","pages","orders"],
        ["market_history"]=["region_id","type_id","date","volume","average"],
        ["history_sync"]=["region","type_id","fetched","expires"]
    };

    public static LegacyMarketInventory Read(string path,DateTimeOffset? at=null)
    {
        if(!File.Exists(path))throw new FileNotFoundException("未找到旧公开行情缓存。",path);
        var builder=new SqliteConnectionStringBuilder{DataSource=Path.GetFullPath(path),Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=3};
        using var db=new SqliteConnection(builder.ToString());db.Open();
        var tables=ValidateTables(db);
        var now=(at??DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var hubs=new List<LegacyMarketHubInventory>();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT region,stamp,pages,orders FROM hub_sync ORDER BY region";
        using(var r=cmd.ExecuteReader())
            while(r.Read())
            {
                int region=r.GetInt32(0);long stamp=r.IsDBNull(1)?0:r.GetInt64(1);int pages=r.IsDBNull(2)?0:r.GetInt32(2);int recorded=r.IsDBNull(3)?0:r.GetInt32(3);
                long actual,buys,sells;int history=0,provenance=0;
                using(var count=db.CreateCommand())
                {
                    count.Parameters.AddWithValue("$r",region);
                    count.CommandText="""
                        SELECT (SELECT count(*) FROM hub_orders WHERE region=$r),
                               EXISTS(SELECT 1 FROM hub_orders WHERE region=$r AND buy=1 AND qty>0),
                               EXISTS(SELECT 1 FROM hub_orders WHERE region=$r AND buy=0 AND qty>0)
                        """;
                    using var cr=count.ExecuteReader();cr.Read();actual=cr.GetInt64(0);buys=cr.GetInt64(1);sells=cr.GetInt64(2);
                    if(tables.Contains("market_history",StringComparer.OrdinalIgnoreCase))
                    {
                        cr.Close();count.CommandText="SELECT count(distinct type_id) FROM market_history WHERE region_id=$r AND volume>=0";history=Convert.ToInt32(count.ExecuteScalar());
                    }
                    if(tables.Contains("history_sync",StringComparer.OrdinalIgnoreCase))
                    {
                        count.CommandText="SELECT count(*) FROM history_sync WHERE region=$r";provenance=Convert.ToInt32(count.ExecuteScalar());
                    }
                }
                var state=stamp<=0 || stamp>now?LegacyMarketSnapshotState.InvalidTime:now-stamp>=900?LegacyMarketSnapshotState.Expired:recorded<=0 || recorded!=actual || actual<=0?LegacyMarketSnapshotState.CountMismatch:buys==0 || sells==0?LegacyMarketSnapshotState.OneSided:LegacyMarketSnapshotState.Fresh;
                string name=AppConfig.Hubs.TryGetValue(region,out var hub)?hub.Name:region.ToString();
                hubs.Add(new(region,name,stamp,pages,recorded,(int)actual,buys!=0,sells!=0,history,provenance,(int)state));
            }
        return new(tables,hubs);
    }

    internal static List<string> ValidateTables(SqliteConnection db, SqliteTransaction? tx=null)
    {
        using(var check=db.CreateCommand())
        {
            check.Transaction=tx;
            check.CommandText="PRAGMA quick_check(1)";
            if(check.ExecuteScalar() as string!="ok")throw new InvalidDataException("旧公开行情缓存未通过完整性检查；原文件未修改。");
        }
        var tables=new List<string>();
        using(var list=db.CreateCommand())
        {
            list.Transaction=tx;
            list.CommandText="SELECT type,name,tbl_name FROM sqlite_master WHERE substr(name,1,7)<>'sqlite_' ORDER BY type,name";
            using var r=list.ExecuteReader();
            while(r.Read())
            {
                string type=r.GetString(0),name=r.GetString(1),table=r.GetString(2);
                if(type=="table")
                {
                    if(!AllowedTables.Contains(name) || !Expected.ContainsKey(name))
                        throw new InvalidDataException($"不是可识别的旧公开行情缓存：包含未知表 {name}；拒绝读取并保留原文件。");
                    tables.Add(name);
                }
                else if(type=="index")
                {
                    if(!AllowedTables.Contains(table))throw new InvalidDataException($"旧公开行情缓存包含未知索引 {name}；拒绝读取。");
                }
                else throw new InvalidDataException($"旧公开行情缓存包含未识别对象 {type} {name}；拒绝读取。");
            }
        }
        if(!tables.Contains("hub_sync",StringComparer.OrdinalIgnoreCase) || !tables.Contains("hub_orders",StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("不是完整的旧公开行情缓存：缺少 hub_sync 或 hub_orders。");
        foreach(var table in tables)
        {
            var actual=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var info=db.CreateCommand();info.Transaction=tx;info.CommandText=$"PRAGMA table_info(\"{table}\")";
            using var r=info.ExecuteReader();while(r.Read())actual.Add(r.GetString(1));
            if(Expected[table].Any(column=>!actual.Contains(column)))throw new InvalidDataException($"旧公开行情缓存表 {table} 缺少预期列；拒绝读取。");
        }
        return tables;
    }

    public static IReadOnlyList<EveDealer.Core.Models.HubOrderRow> ReadOrders(string path,int region,long expectedStamp,int expectedCount)
    {
        var builder=new SqliteConnectionStringBuilder{DataSource=Path.GetFullPath(path),Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=3};
        using var db=new SqliteConnection(builder.ToString());db.Open();
        using var tx=db.BeginTransaction(deferred:true);
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.Parameters.AddWithValue("$r",region);
        cmd.CommandText="SELECT stamp,orders FROM hub_sync WHERE region=$r";
        using(var sync=cmd.ExecuteReader())
        {
            if(!sync.Read() || sync.IsDBNull(0) || sync.IsDBNull(1) || sync.GetInt64(0)!=expectedStamp || sync.GetInt32(1)!=expectedCount)
                throw new InvalidDataException("旧公开行情快照在盘点后发生变化，请重新盘点再导入；尚未写入主库。");
        }
        var rows=new List<EveDealer.Core.Models.HubOrderRow>(expectedCount);
        cmd.CommandText="SELECT order_id,type_id,buy,price,qty,minimum FROM hub_orders WHERE region=$r ORDER BY order_id";
        using(var r=cmd.ExecuteReader())
            while(r.Read())
            {
                long id=r.GetInt64(0);int type=r.GetInt32(1);int buy=r.GetInt32(2);double price=r.GetDouble(3);long qty=r.GetInt64(4),min=r.GetInt64(5);
                if(id<=0 || type<=0 || buy is not (0 or 1) || !double.IsFinite(price) || price<=0 || qty<=0 || qty>int.MaxValue || min<=0 || min>int.MaxValue)
                    throw new InvalidDataException($"旧公开订单 #{id} 数值无效；拒绝导入，原文件未修改。");
                rows.Add(new(region,id,type,buy==1,price,(int)qty,(int)min));
            }
        if(rows.Count!=expectedCount || rows.Select(x=>x.OrderId).Distinct().Count()!=rows.Count)
            throw new InvalidDataException("旧公开订单数量或订单ID唯一性与盘点不符；拒绝导入。");
        return rows;
    }
}
