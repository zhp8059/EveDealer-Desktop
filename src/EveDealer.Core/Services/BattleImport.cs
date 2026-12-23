using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveDealer.Core.Networking;

namespace EveDealer.Core.Services;

public record BattlePoint(double X,double Y,double Z)
{
    public bool Valid => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z)
        && Math.Max(Math.Abs(X),Math.Max(Math.Abs(Y),Math.Abs(Z)))<1e20;
}

public record Pilot(long Character,long Corporation,long Alliance,int Ship,long Damage,bool? FinalBlow=null,int Weapon=0,bool DamageKnown=true)
{
    [JsonIgnore] public (bool Alliance,long Id) OrgId => Alliance>0 ? (true,Alliance) : (false,Corporation);
    [JsonIgnore] public string Org => Alliance>0 ? $"联盟 #{Alliance}" : Corporation>0 ? $"军团 #{Corporation}" : "";
}

public record Loss(long Id,string Hash,DateTimeOffset Time,int SystemId,decimal? Value,
    Pilot Victim,BattlePoint? Position,Pilot[] Attackers);

public record BattleScope(int[] Systems, DateTimeOffset From, DateTimeOffset To)
{
    public void Check()
    {
        if(Systems is not {Length:>=1 and <=16} || Systems.Any(id=>id<=0) || Systems.Distinct().Count()!=Systems.Length ||
           From>=To || To-From>TimeSpan.FromDays(31))
            throw new ArgumentException("请选择 1–16 个不同星系，UTC 起止区间最长 31 天。");
    }
    public bool Includes(int id,DateTimeOffset at) => Systems.Contains(id) && at>=From && at<To;
}

public sealed record BattleSnapshot(int Version,Guid Id,BattleScope Scope,string Source,Loss[] Kills,
    int Failed,string[] Issues,Dictionary<long,string> Names)
{
    public void Validate()
    {
        if(Scope==null || Kills==null || Issues==null || Names==null || string.IsNullOrWhiteSpace(Source))
            throw new InvalidDataException("快照缺少必要字段。");
        Scope.Check();
        if(Version!=1 || Id==Guid.Empty || Kills.Length>BattleImport.Limit || Failed<0 ||
           Issues.Any(i=>i==null) || Names.Values.Any(n=>n==null) ||
           Kills.Any(k=>k==null || k.Victim==null || k.Attackers==null || k.Id<=0 || !BattleImport.HashValid(k.Hash) || !Scope.Includes(k.SystemId,k.Time) ||
               k.Victim.Ship<=0 || k.Position is {Valid:false} || k.Value is <0 or >1e21m || k.Attackers.Any(a=>a==null)) ||
           Kills.DistinctBy(k=>k.Id).Count()!=Kills.Length || !Kills.SequenceEqual(Kills.OrderBy(k=>k.Time).ThenBy(k=>k.Id)))
            throw new InvalidDataException("快照版本或数据无效，文件保留。");
    }

    // Limit decompressed JSON on both paths so an oversized import never replaces a readable file.
    sealed class SnapshotStream(GZipStream zip,CancellationToken ct):Stream
    {
        long remaining=256L*1024*1024;
        void Consume(int count)
        {
            ct.ThrowIfCancellationRequested();
            if((remaining-=count)<0)throw new InvalidDataException("战报解压后超过 256 MiB，请分段导入。原文件保留。");
        }
        public override bool CanRead=>zip.CanRead;
        public override bool CanSeek=>false;
        public override bool CanWrite=>zip.CanWrite;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Flush()=>zip.Flush();
        public override void Write(byte[] buffer,int offset,int count)=>Write(buffer.AsSpan(offset,count));
        public override void Write(ReadOnlySpan<byte> buffer){Consume(buffer.Length);zip.Write(buffer);}
        public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
        public override int Read(Span<byte> buffer)
        {
            int n=zip.Read(buffer);
            Consume(n);
            return n;
        }
    }

    public static void Write<T>(string path,T data,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string next=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var file=File.Create(next))
            using(var zip=new GZipStream(file,CompressionLevel.Fastest))
            using(var stream=new SnapshotStream(zip,ct))
                JsonSerializer.Serialize(stream,data);
            ct.ThrowIfCancellationRequested();
            File.Move(next,path,true);
        }
        finally{File.Delete(next);}
    }

    // Version 1 writes Scope before Kills. Listing snapshots never materializes the loss arrays.
    public static BattleScope ReadScope(string path)
    {
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException("不读取重定向的战报文件。");
        using var file=File.OpenRead(path);
        using var zip=new GZipStream(file,CompressionMode.Decompress);
        Span<byte> header=stackalloc byte[4096];
        int length=zip.ReadAtLeast(header,header.Length,throwOnEndOfStream:false);
        var json=new Utf8JsonReader(header[..length],isFinalBlock:false,state:default);
        while(json.Read())
        {
            if(json.CurrentDepth!=1 || json.TokenType!=JsonTokenType.PropertyName || !json.ValueTextEquals("Scope"u8))continue;
            if(!json.Read() || JsonSerializer.Deserialize<BattleScope>(ref json) is not {} scope)break;
            scope.Check();
            return scope;
        }
        throw new InvalidDataException("快照缺少战斗时间或星系。");
    }

    public static T Read<T>(string path,CancellationToken ct=default) where T:class
    {
        ct.ThrowIfCancellationRequested();
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException("不读取重定向的战报文件。");
        using var file=File.OpenRead(path);
        using var zip=new GZipStream(file,CompressionMode.Decompress);
        using var stream=new SnapshotStream(zip,ct);
        var data=JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("空文件");
        if(data is BattleSnapshot snapshot)snapshot.Validate();
        return data;
    }
}

public sealed class BattleImport(IEsiClient esi)
{
    public const int Limit=10_000;
    private record Reference(long Id,string Hash,int? SystemId,DateTimeOffset? Time,decimal? Value);
    internal static bool HashValid(string? hash) => hash is {Length:40} && hash.All(Uri.IsHexDigit);
    private static JsonElement Field(JsonElement item,string key) =>
        item.ValueKind==JsonValueKind.Object && item.TryGetProperty(key,out var result)?result:default;
    private static long Number(JsonElement item,string key) =>
        long.TryParse(Field(item,key).ToString(),out var n) && n>0?n:0;
    internal static DateTimeOffset? Time(JsonElement item)
    {
        var text=Field(item,"killmail_time").ToString();
        return DateTimeOffset.TryParse(text,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal |
            DateTimeStyles.AdjustToUniversal,out var t)?t:null;
    }
    static Pilot Person(JsonElement item,bool victim)
    {
        if(item.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("人员数据缺失");
        var damageKey=victim?"damage_taken":"damage_done";
        var blow=Field(item,"final_blow");
        return new(Number(item,"character_id"),Number(item,"corporation_id"),Number(item,"alliance_id"),
            checked((int)Number(item,"ship_type_id")),Number(item,damageKey),
            blow.ValueKind is JsonValueKind.True or JsonValueKind.False?blow.GetBoolean():null,
            checked((int)Number(item,"weapon_type_id")),Field(item,damageKey) is {ValueKind:JsonValueKind.Number} raw &&
            raw.TryGetInt64(out var damage) && damage>=0);
    }
    static Loss Detail(Reference r,string body)
    {
        using var doc=JsonDocument.Parse(body);
        var item=doc.RootElement;
        var system=checked((int)Number(item,"solar_system_id"));
        var victim=Field(item,"victim");
        var ship=Person(victim,true);
        var attackers=Field(item,"attackers");
        if(Number(item,"killmail_id")!=r.Id || system<=0 || Time(item) is not {} at ||
           ship.Ship==0 || attackers.ValueKind!=JsonValueKind.Array || r.Time!=null && (r.Time!=at || r.SystemId!=system))
            throw new InvalidDataException("详情无效或与索引冲突");
        var p=Field(victim,"position");
        double Axis(string key)=>Field(p,key) is {ValueKind:JsonValueKind.Number} a && a.TryGetDouble(out var v)?v:double.NaN;
        var point=new BattlePoint(Axis("x"),Axis("y"),Axis("z"));
        return new(r.Id,r.Hash,at,system,r.Value,ship,point.Valid?point:null,
            attackers.EnumerateArray().Select(a=>Person(a,false)).ToArray());
    }

    public async Task<BattleSnapshot> Import(BattleScope scope,string? indexPath,long warId,
        BattleSnapshot? cache,IProgress<string>? progress,CancellationToken ct,KillboardIndex? online=null,EveToolsReport? report=null)
    {
        scope.Check();
        var refs=new Dictionary<long,Reference>();
        var conflicts=new HashSet<long>();
        var issues=new HashSet<string>();
        int failed=0;
        void Fail(string reason){failed++;if(issues.Count<12)issues.Add(reason);}
        void Add(Reference entry)
        {
            var id=entry.Id;
            if(conflicts.Contains(id))return;
            if(refs.TryGetValue(id,out var old))
            {
                if((old with {Value=entry.Value})!=entry || old.Value!=null && entry.Value!=null && old.Value!=entry.Value)
                {refs.Remove(id);conflicts.Add(id);Fail("重复索引冲突");}
                else if(old.Value==null)refs[id]=entry;
                return;
            }
            refs.Add(id,entry);
            if(refs.Count>Limit)throw new InvalidDataException("候选邮件超过 10,000 条，请缩小导入范围。");
        }
        void Page(JsonElement items,bool war)
        {
            if(items.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("索引须为 JSON 数组。");
            foreach(var item in items.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var id=Number(item,"killmail_id");
                var z=Field(item,"zkb");
                var hash=(war?Field(item,"killmail_hash"):Field(z,"hash")).ToString().ToLowerInvariant();
                var system=Number(item,"solar_system_id");
                var time=Time(item);
                if(id<=0 || !HashValid(hash) || !war && (system is <=0 or >int.MaxValue || time==null))
                {Fail("编号、哈希、时间或星系无效");continue;}
                if(!war && !scope.Includes((int)system,time!.Value) || conflicts.Contains(id))continue;
                decimal? value=decimal.TryParse(Field(z,"totalValue").ToString(),NumberStyles.Float,CultureInfo.InvariantCulture,out var price)
                    && price is >=0 and <=1e21m?price:null;
                Add(new(id,hash,war?null:(int)system,war?null:time,value));
            }
        }
        string source;
        if(report!=null)
        {
            scope=report.Scope;
            source=report.Site+" 战报 "+report.Id;
            issues.UnionWith(report.Issues);
            failed=report.Rejected;
            foreach(var row in report.Records)Add(new(row.Id,row.Hash,row.System,row.Time,row.Price));
            if(issues.Count>0 && failed==0)failed++;
        }
        else if(online!=null)
        {
            source="zKillboard 索引";
            await online.Enumerate(scope,a=>Page(a,false),Fail,progress,ct);
        }
        else if(indexPath!=null)
        {
            source="本地 KB 索引";
            using var stream=File.OpenRead(indexPath);
            if(stream.Length>64*1024*1024)throw new InvalidDataException("单份索引上限 64 MB，请拆分。");
            using var doc=await JsonDocument.ParseAsync(stream,cancellationToken:ct);
            Page(doc.RootElement,false);
        }
        else
        {
            if(warId<=0)throw new ArgumentException("需要指定战争 ID。");
            source=$"ESI 战争 #{warId}";
            int pages=1;
            for(int i=1;i<=pages;i++)
            {
                progress?.Report($"ESI 战争索引 {i}/{pages}");
                var response=await esi.GetAsync($"/wars/{warId}/killmails/",new(){["page"]=i.ToString()},ct:ct);
                if(response.XPages is not int n || n is <1 or >100 || i>1 && n!=pages)
                    throw new InvalidDataException("无法核对战争分页或超过 100 页。");
                pages=n;
                using var doc=JsonDocument.Parse(response.Body);
                Page(doc.RootElement,true);
            }
        }
        var previous=cache?.Kills.ToDictionary(k=>k.Id);
        var kills=new List<Loss>();
        int done=0;
        await Parallel.ForEachAsync(refs.Values,new ParallelOptions{MaxDegreeOfParallelism=3,CancellationToken=ct},async (r,token)=>{
            try
            {
                Loss kill;
                if(previous!=null && previous.TryGetValue(r.Id,out var old) && old.Hash==r.Hash &&
                   (r.Time==null || r.Time==old.Time && r.SystemId==old.SystemId))kill=old with {Value=r.Value};
                else kill=Detail(r,(await esi.GetAsync($"/killmails/{r.Id}/{r.Hash}/",ct:token)).Body);
                if(scope.Includes(kill.SystemId,kill.Time))lock(kills)kills.Add(kill);
            }
            catch(Exception ex) when(!token.IsCancellationRequested && ex is EsiHttpException or HttpRequestException
                or JsonException or InvalidDataException or OperationCanceledException or OverflowException)
            {
                lock(kills)Fail(ex switch{EsiHttpException h=>$"ESI HTTP {(int)h.StatusCode}",InvalidDataException=>ex.Message,
                    HttpRequestException or OperationCanceledException=>"请求失败",_=>"详情格式异常"});
            }
            var count=Interlocked.Increment(ref done);
            if(count%10==1 || count==refs.Count)progress?.Report($"核对 ESI 详情 {count:N0}/{refs.Count:N0}");
        });
        ct.ThrowIfCancellationRequested();
        if(scope.To>DateTimeOffset.UtcNow.AddMinutes(-5))issues.Add("最近约 5 分钟的记录可能有延迟");
        if(kills.Count==0)throw new InvalidDataException($"无符合范围的损失记录，失败 {failed}。{string.Join("、",issues)}");
        return new(1,Guid.NewGuid(),scope,source,kills.OrderBy(k=>k.Time).ThenBy(k=>k.Id).ToArray(),failed,issues.ToArray(),[]);
    }
}
