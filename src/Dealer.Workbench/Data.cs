using Microsoft.Data.Sqlite;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace Dealer;

internal static class Icons
{
    static readonly ZipArchive Pack = new(typeof(Icons).Assembly.GetManifestResourceStream("icons.pack")!);
    static readonly Dictionary<int,string> Index = ReadIndex();
    static readonly Dictionary<string,BitmapImage> Cache = new();

    static Dictionary<int,string> ReadIndex()
    {
        using var stream = Pack.GetEntry("index.json")!.Open();
        return JsonSerializer.Deserialize<Dictionary<int,string>>(stream)!;
    }

    public static BitmapImage? Get(int id)
    {
        if (!Index.TryGetValue(id, out var key)) return null;
        if (Cache.TryGetValue(key, out var image)) return image;
        using var stream = Pack.GetEntry(key)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        buffer.Position = 0;
        image = new();
        image.BeginInit();
        image.StreamSource = buffer;
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        if (Cache.Count >= 512) Cache.Remove(Cache.Keys.First());
        return Cache[key] = image;
    }
}

internal record Snapshot(List<Deal> Deals, string Status);

internal static class Data
{
    internal static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 3
        }.ToString());
        db.Open();
        return db;
    }

    const long MaxCatalogBytes=128L*1024*1024;

    internal static Item[] ReadCatalog(Stream stream)
    {
        using var gz=new GZipStream(stream,CompressionMode.Decompress);
        byte[] prefix=new byte[CatalogBinaryMagic.Length];
        int got=0;
        while(got<prefix.Length)
        {
            int read=gz.Read(prefix,got,prefix.Length-got);
            if(read==0)break;
            got+=read;
        }
        Item[]? items;
        if(got==prefix.Length && prefix.AsSpan().SequenceEqual(CatalogBinaryMagic))
        {
            // Coalesce per-field reads before crossing into the native inflater.
            using var buffer=new BufferedStream(new BoundedCatalogStream(gz,MaxCatalogBytes-got),64*1024);
            items=ReadBinaryCatalog(buffer);
        }
        else
        {
            // Legacy JSON needs a contiguous UTF-8 document to avoid resuming a partial token across gzip reads.
            using var json=new MemoryStream();
            json.Write(prefix,0,got);
            byte[] chunk=new byte[65536];
            int count;
            while((count=gz.Read(chunk))>0)
            {
                if(json.Length+count>MaxCatalogBytes)throw new InvalidDataException("物品目录解压后超过 128 MiB");
                json.Write(chunk,0,count);
            }
            byte[] raw=json.GetBuffer();int length=(int)json.Length;
            try { items=JsonSerializer.Deserialize<Item[]>(raw.AsSpan(0,length)); }
            catch(NullReferenceException ex)
            {
                // Legacy JSON catalogs remain readable; a rare runtime reader fault enters the bounded rebuild path.
                throw new InvalidDataException("旧版物品目录 JSON 读取遇到解析器内部异常，请重建并复核临时库。",ex);
            }
        }
        // Official SDE includes the system placeholder with type ID 0.
        if(items==null || items.Length==0 || items.Any(x=>x==null || x.Id<0))
            throw new InvalidDataException("物品目录为空或包含无效记录。");
        return items;
    }

    sealed class BoundedCatalogStream(Stream inner,long limit):Stream
    {
        long consumed;
        public override bool CanRead=>true;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override void Flush(){}
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
        public override int Read(Span<byte> buffer)
        {
            if(buffer.Length==0)return 0;
            if(consumed>=limit)
            {
                if(inner.ReadByte()>=0)throw new InvalidDataException("物品目录解压后超过 128 MiB");
                return 0;
            }
            int allowed=(int)Math.Min(buffer.Length,limit-consumed);
            int read=inner.Read(buffer[..allowed]);
            consumed+=read;
            return read;
        }
    }

    static readonly byte[] CatalogBinaryMagic=Encoding.ASCII.GetBytes("EVCATALOG2\n");
    const int MaxCatalogItems=2_000_000;
    const int MaxCatalogStringBytes=1024*1024;
    static readonly UTF8Encoding CatalogUtf8=new(false,true);

    internal static void WriteCatalog(Stream output,Item[] items)
    {
        ArgumentNullException.ThrowIfNull(output);ArgumentNullException.ThrowIfNull(items);
        if(items.Length==0 || items.Length>MaxCatalogItems || items.Any(x=>x is null || x.Id<0 || x.Name is null || x.English is null || x.Group is null
            || CatalogUtf8.GetByteCount(x.Name)>MaxCatalogStringBytes || CatalogUtf8.GetByteCount(x.English)>MaxCatalogStringBytes || CatalogUtf8.GetByteCount(x.Group)>MaxCatalogStringBytes))
            throw new InvalidDataException("物品目录为空或包含无效记录。");
        output.Write(CatalogBinaryMagic);
        using var writer=new BinaryWriter(output,new UTF8Encoding(false,true),leaveOpen:true);
        writer.Write(items.Length);
        foreach(var item in items)
        {
            writer.Write(item.Id);writer.Write(item.Name);writer.Write(item.English);writer.Write(item.Group);writer.Write(item.Size);
            writer.Write(item.GroupId);writer.Write(item.CategoryId);writer.Write(item.Portion);
        }
        writer.Flush();
    }

    static Item[] ReadBinaryCatalog(Stream input)
    {
        try
        {
            using var reader=new BinaryReader(input,CatalogUtf8,leaveOpen:true);
            int count=reader.ReadInt32();
            if(count<1 || count>MaxCatalogItems)throw new InvalidDataException($"物品目录条数无效：{count}。");
            var items=new Item[count];
            for(int i=0;i<count;i++)
            {
                int id=reader.ReadInt32();
                string name=ReadCatalogString(input),english=ReadCatalogString(input),group=ReadCatalogString(input);
                decimal size=reader.ReadDecimal();
                int groupId=reader.ReadInt32(),categoryId=reader.ReadInt32(),portion=reader.ReadInt32();
                if(id<0)throw new InvalidDataException($"物品目录第 {i+1} 条记录编号无效。");
                items[i]=new Item(id,name,english,group,size){GroupId=groupId,CategoryId=categoryId,Portion=portion};
            }
            if(input.ReadByte()!=-1)throw new InvalidDataException("物品目录二进制载荷包含尾随数据。");
            return items;
        }
        catch(InvalidDataException ex) when(!ex.Message.StartsWith("物品目录",StringComparison.Ordinal))
        {
            throw new InvalidDataException("物品目录二进制载荷或压缩流损坏："+ex.Message,ex);
        }
        catch(InvalidDataException){throw;}
        catch(Exception ex) when(ex is IOException or DecoderFallbackException or ArgumentException or FormatException or OverflowException)
        {
            throw new InvalidDataException("物品目录二进制载荷损坏或截断："+ex.Message,ex);
        }
    }

    static string ReadCatalogString(Stream input)
    {
        int length=0,shift=0;bool complete=false;
        for(int i=0;i<5;i++)
        {
            int b=input.ReadByte();
            if(b<0)throw new EndOfStreamException("目录字符串长度不完整。");
            if(shift==28 && b>7)throw new InvalidDataException("物品目录字符串长度无效。");
            length|=(b&0x7F)<<shift;
            if((b&0x80)==0){complete=true;break;}
            shift+=7;
        }
        if(!complete || length<0 || length>MaxCatalogStringBytes)
            throw new InvalidDataException($"物品目录字符串长度无效：{length}。");
        Span<byte> bytes=length<=512?stackalloc byte[length]:new byte[length];
        input.ReadExactly(bytes);
        return CatalogUtf8.GetString(bytes);
    }

    public static Item[] Catalog(string? path)
    {
        if (path == null)
        {
            using var file = typeof(Data).Assembly.GetManifestResourceStream("catalog")!;
            return ReadCatalog(file);
        }
        using var db = Open(path);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT type_id,coalesce(nullif(t.name,''),t.name_en,cast(type_id as text)),
              coalesce(t.name_en,''),coalesce(g.name,''),coalesce(nullif(packaged_volume,0),volume,0)
            FROM types t LEFT JOIN groups g USING(group_id)
            """;
        using var r = cmd.ExecuteReader();
        List<Item> items = [];
        while (r.Read()) items.Add(new(r.GetInt32(0),r.GetString(1),r.GetString(2),r.GetString(3),(decimal)r.GetDouble(4)));
        if (items.Count == 0) throw new InvalidDataException("所选库没有物品，请先在原版导入 SDE。");
        return items.ToArray();
    }

    public static Snapshot Scan(string path, Item[] items, int a, int b, Limits limits, bool old, CancellationToken token, int strategy = 0, ListingPlan? listing = null)
    {
        try { return ScanCore(path, items, a, b, limits, old, token, strategy, listing); }
        catch (SqliteException ex) when (MarketCache.IsMissingMarketTable(ex, "hub_sync", "hub_orders", "market_history"))
        {
            return new([], "所选行情库缺少公开行情表（hub_sync/hub_orders/market_history），没有可用快照；原库未修改，请先同步到工作台公开缓存或改用完整的旧库。");
        }
    }

    static Snapshot ScanCore(string path, Item[] items, int a, int b, Limits limits, bool old, CancellationToken token,int strategy=0,ListingPlan? listing=null)
    {
        limits.Check();
        listing?.Check(limits);
        if(listing!=null && strategy!=0)throw new ArgumentException("挂单估算不参与即时装货。");
        if (a == b) throw new ArgumentException("请选两个不同的贸易中心。");
        using var db = Open(path);
        using var tx = db.BeginTransaction(deferred:true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT region, stamp, orders FROM hub_sync WHERE region IN ($a,$b)";
        cmd.Parameters.AddWithValue("$a",a);
        cmd.Parameters.AddWithValue("$b",b);
        Dictionary<int,long> stamps = [];
        Dictionary<int,long> counts = [];
        using (var r = cmd.ExecuteReader())
            while (r.Read()) { stamps[r.GetInt32(0)] = r.GetInt64(1); counts[r.GetInt32(0)] = r.GetInt64(2); }
        if (stamps.Count != 2) return new([], "缺少双站快照，请先同步所选路线，再重新计算。");
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if(stamps.Values.Any(t=>t<=0 || t>now))
            return new([], "快照时间异常，请检查系统时钟并重新同步。");
        var first = DateTimeOffset.FromUnixTimeSeconds(stamps[a]).ToLocalTime();
        var last = DateTimeOffset.FromUnixTimeSeconds(stamps[b]).ToLocalTime();
        long validUntil=stamps.Min(x=>x.Value+EveDealer.Core.Services.MarketFreshness.CurrentSeconds(x.Key));
        bool stale = now>validUntil;
        string status = $"{first:yyyy-MM-dd HH:mm} → {last:yyyy-MM-dd HH:mm}";
        if (Math.Abs((last-first).TotalMinutes)>5) status += " · 采集相差超过 5 分钟";
        if(strategy!=0 && (stale || Math.Abs((last-first).TotalMinutes)>5))
            return new([],status+" · 报价过期或两站不同步，请同步后再装货");
        if (stale && !old) return new([], status + " · 已过期，勾选历史回放后重新计算");
        if (stale) status = "已过期 · 仅供回放   " + status;
        Dictionary<int,List<Order>> Book(int region, bool buy)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$region", region);
            cmd.CommandText = "SELECT count(*) FROM hub_orders WHERE region=$region";
            if ((long)cmd.ExecuteScalar()! != counts[region] || counts[region] <= 0)
                throw new InvalidDataException("订单数量与快照不一致，请重新同步。");
            cmd.CommandText = $"""
                SELECT type_id,price,qty,minimum FROM hub_orders WHERE region=$region AND buy={(buy?1:0)}
                ORDER BY type_id,price {(buy?"DESC":"ASC")},minimum,order_id
                """;
            using var r = cmd.ExecuteReader();
            Dictionary<int,List<Order>> book = [];
            while (r.Read())
            {
                token.ThrowIfCancellationRequested();
                int id = r.GetInt32(0);
                var o = new Order((decimal)r.GetDouble(1),r.GetInt64(2),r.GetInt64(3));
                if (o.Price <= 0 || o.Qty <= 0 || o.Minimum <= 0) throw new InvalidDataException("订单数据无效。");
                if (!book.TryGetValue(id, out var list)) book[id] = list = [];
                list.Add(o);
            }
            return book;
        }
        var asks = Book(a,false);
        var bids = Book(b,listing==null);
        Dictionary<int,long> monthly = [];
        Dictionary<int,decimal> averages = [];
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$dest", b);
        HashSet<int>? validHistory=null;
        int skippedHistory=0;
        if(listing!=null)
        {
            cmd.CommandText="SELECT 1 FROM sqlite_master WHERE type='table' AND name='history_sync'";
            if(cmd.ExecuteScalar()!=null)
            {
                validHistory=[];
                cmd.CommandText="SELECT type_id FROM history_sync WHERE region=$dest AND fetched>0 AND fetched<=$now AND expires>fetched AND (expires>$now OR $replay)";
                cmd.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                cmd.Parameters.AddWithValue("$replay",old);
                using var history=cmd.ExecuteReader();
                while(history.Read())validHistory.Add(history.GetInt32(0));
            }
            else status+=" · 旧库成交历史时效未核验";
            if(old)status+=" · 回放允许过期成交历史";
        }
        cmd.CommandText = """
            SELECT type_id,SUM(volume*average)/NULLIF(SUM(volume),0),SUM(volume) FROM market_history
            WHERE region_id=$dest AND date >= date('now','-30 days') AND date < date('now') GROUP BY type_id
            """;
        using (var r = cmd.ExecuteReader())
            while (r.Read()) if (!r.IsDBNull(1))
            {
                int type=r.GetInt32(0);
                if(validHistory!=null && !validHistory.Contains(type))
                {
                    if(asks.ContainsKey(type) && bids.ContainsKey(type))skippedHistory++;
                    continue;
                }
                averages[type] = (decimal)r.GetDouble(1);
                monthly[r.GetInt32(0)] = r.GetInt64(2);
            }
        Deal? MatchAgain(Item item,Limits left,long after)
        {
            decimal avg=averages.GetValueOrDefault(item.Id);
            long volume=monthly.GetValueOrDefault(item.Id);
            var result=listing==null?Trade.Match(item,asks[item.Id],bids[item.Id],left,avg,after,token):
                listing.Estimate(item,asks[item.Id],bids[item.Id][0].Price,left,avg,volume);
            if(result==null || result.Net<left.MinNet || result.Roi<left.MinRoi/100m || result.Density<left.MinDensity)return null;
            return volume>0?result with {Daily=volume/30m}:result;
        }
        List<Deal> deals = [];
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (asks.ContainsKey(item.Id) && bids.ContainsKey(item.Id) && MatchAgain(item,limits,strategy==4?0:-1) is Deal deal)
                deals.Add(deal);
        }
        if(strategy!=0)
        {
            var load=strategy==4 ? Trade.Marginal(deals,limits,MatchAgain,token) :
                Trade.Load(deals,limits,strategy,(item,left)=>MatchAgain(item,left,-1),token);

            if(DateTimeOffset.UtcNow.ToUnixTimeSeconds()>validUntil)
                return new([],status+" · 计算期间报价已过期，请同步");
            return new(load,$"{status} · 整单投入 {load.Sum(d=>d.Cost):N2} ISK · 货舱 {load.Sum(d=>d.Space):N2} m³ · 预计净利润 {load.Sum(d=>d.Net):N2} ISK");
        }
        if(listing!=null)
        {
            int covered=monthly.Count(x=>x.Value>=30 && asks.ContainsKey(x.Key) && bids.ContainsKey(x.Key));
            status+=$" · 挂单估算 · 双站有报价且日均量达标 {covered:N0} 种";
            if(skippedHistory>0)status+=$" · 已排除成交历史过期或时间异常 {skippedHistory:N0} 种";
            if(covered==0 || skippedHistory>0)status+=" · 请选品并点击星域成交更新";
        }
        return new(deals.OrderByDescending(d=>d.Net).ThenBy(d=>d.Item.Id).ToList(),status);
    }
}
