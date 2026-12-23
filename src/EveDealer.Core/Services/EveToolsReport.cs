using System.Globalization;
using System.Net;
using System.Text.Json;

namespace EveDealer.Core.Services;

// Only public report and killmail IDs cross this boundary. Never follow a URL supplied by a report.
public sealed class EveToolsReport
{
    const string Tools="https://br.evetools.org/br/";
    const string Scers="https://br.scers.cn/s/";
    const string Beacon="https://warbeacon.net/br/report/";
    public static string IdFromLink(string text)=>ParseLink(text).Id;

    static (string Site,string Id,string Endpoint) ParseLink(string text)
    {
        var url=text.Trim();
        if(url.EndsWith('/'))url=url[..^1];
        foreach(var prefix in new[]{Tools,Scers,"https://br.scers.cn/br/s/",Beacon})
        {
            if(!url.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))continue;
            var id=url[prefix.Length..].ToLowerInvariant();
            if(prefix==Beacon)
            {
                if(id.Length==36 && Guid.TryParseExact(id,"D",out _))
                    return ("WarBeacon",id,"https://warbeacon.net/api/br/report/"+id);
            }
            else if(id.All(Uri.IsHexDigit))
            {
                if(prefix==Tools && id.Length==24)
                    return ("EVE Tools",id,"https://br.evetools.org/newapi/br/composition/"+id);
                if(prefix!=Tools && id.Length is 8 or 16)
                    return ("SCERS",id,"https://scit.scers.cn:45161/api/public/battle_reports/share/"+id+"?lang=zh");
            }
        }
        throw new ArgumentException("请粘贴 EVE Tools、SCERS 或 WarBeacon 的单份公开战报 HTTPS 链接。");
    }

    internal sealed record Entry(long Id,string Hash,int System,DateTimeOffset Time,decimal? Price);
    internal readonly List<Entry> Records=[];
    internal readonly Dictionary<long,int> Teams=[];
    internal readonly HashSet<string> Issues=[];
    public string Id {get;}
    public BattleScope Scope {get;}

    public string Site {get;}="EVE Tools";
    public static Task<EveToolsReport> Fetch(string url,CancellationToken ct,IProgress<string>? progress=null,BattleSnapshot? cache=null) =>
        Fetch(url,new SocketsHttpHandler{UseCookies=false,AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.All},ct,progress,cache);

    static async Task<JsonDocument> Read(HttpClient client,string endpoint,CancellationToken ct)
    {
        using var response=await client.GetAsync(endpoint,ct);
        response.EnsureSuccessStatusCode();
        using var stream=await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream,cancellationToken:ct);
    }

    internal static async Task<EveToolsReport> Fetch(string url,HttpMessageHandler handler,CancellationToken ct,
        IProgress<string>? progress=null,BattleSnapshot? cache=null)
    {
        using var client=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(45),MaxResponseContentBufferSize=32*1024*1024};
        var (site,id,endpoint)=ParseLink(url);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("EveDealer/3.6.0 (desktop battle replay)");
        using var doc=await Read(client,endpoint,ct);
        if(site=="EVE Tools")return new(id,doc.RootElement,ct);
        var report=new EveToolsReport(site,id,doc.RootElement,ct);
        if(site=="WarBeacon")await report.FillHashes(client,cache,progress,ct);
        return report;
    }

    // WarBeacon omits hashes in its summary. Check each detail against the index before using it.
    async Task FillHashes(HttpClient client,BattleSnapshot? cache,IProgress<string>? progress,CancellationToken ct)
    {
        var known=cache?.Kills.ToDictionary(k=>k.Id);
        var rows=Records.Distinct().ToArray();
        int done=0;
        await Parallel.ForEachAsync(Enumerable.Range(0,rows.Length),
            new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=3},async (i,token)=>
        {
            var row=rows[i];
            try
            {
                if(BattleImport.HashValid(row.Hash))return;
                if(known!=null && known.TryGetValue(row.Id,out var old) && old.SystemId==row.System && old.Time==row.Time)
                {
                    rows[i]=row with {Hash=old.Hash};
                    return;
                }
                using var detail=await Read(client,"https://warbeacon.net/api/killmail/"+row.Id,token);
                var data=Get(detail.RootElement,"data");
                if(Get(detail.RootElement,"success").ValueKind==JsonValueKind.True &&
                    Number(data,"killmail_id")==row.Id && Number(data,"solar_system_id")==row.System &&
                    BattleImport.Time(data)==row.Time)
                    rows[i]=row with {Hash=Get(Get(data,"zkb"),"hash").ToString().ToLowerInvariant()};
            }
            catch(HttpRequestException e) when(e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) { }
            catch(JsonException) { }
            finally
            {
                var n=Interlocked.Increment(ref done);
                if(n%10==1 || n==rows.Length)progress?.Report($"核对 WarBeacon 详情 {n}/{rows.Length}");
            }
        });
        Records.Clear();
        foreach(var row in rows)
            if(BattleImport.HashValid(row.Hash))Records.Add(row);
            else {Rejected++;Issues.Add("WarBeacon 部分详情缺失或与战报不符");}
    }

    EveToolsReport(string site,string id,JsonElement root,CancellationToken ct)
    {
        Id=id;
        Site=site;
        bool wb=site=="WarBeacon";
        var data=Get(root,wb?"data":"report");
        var responseId=wb?Get(data,"uuid"):Get(root,"hash");
        var rows=Get(data,"killmails");
        if(!id.Equals(responseId.ToString(),StringComparison.OrdinalIgnoreCase) ||
           wb && Get(root,"success").ValueKind!=JsonValueKind.True ||
           rows.ValueKind!=JsonValueKind.Array || rows.GetArrayLength() is <1 or >BattleImport.Limit)
            throw new InvalidDataException("战报编号不符、格式无效或记录数不在 1–10,000 范围内。");

        var places=Get(data,wb?"locations":"systems");
        if(places.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("缺少战报星系。");
        var ranges=new List<(int System,DateTimeOffset From,DateTimeOffset To)>();
        foreach(var place in places.EnumerateArray())
        {
            var system=checked((int)Number(place,wb?"id":"system_id"));
            var from=Get(place,wb?"startTime":"start_time");
            var end=Get(place,wb?"endTime":"end_time");
            if(system<=0 || from.ValueKind!=JsonValueKind.String || end.ValueKind!=JsonValueKind.String ||
                !from.TryGetDateTimeOffset(out var start) || !end.TryGetDateTimeOffset(out var last) || last<start)
                throw new InvalidDataException("战报星系或时间无效。");
            ranges.Add((system,start.ToUniversalTime(),last.ToUniversalTime()));
        }
        if(ranges.Count is 0 or >256)throw new InvalidDataException("战报星系区间数超出范围。");
        var to=ranges.Max(r=>r.To);
        // SCERS can end at the exact timestamp of its last loss. Keep other windows unchanged.
        bool includesEnd=rows.EnumerateArray().Any(row=>BattleImport.Time(row)==to);
        Scope=new(ranges.Select(r=>r.System).Distinct().Order().ToArray(),ranges.Min(r=>r.From),includesEnd?to.AddSeconds(1):to);
        Scope.Check();
        foreach(var row in rows.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var mail=Number(row,"killmail_id");
            var system=Number(row,"solar_system_id");
            var hash=Get(row,"killmail_hash").ToString().ToLowerInvariant();
            if(mail<=0 || !wb && !BattleImport.HashValid(hash) || BattleImport.Time(row) is not {} at ||
               !ranges.Any(r=>system==r.System && at>=r.From && at<=r.To))
            {
                Rejected++;
                Issues.Add("战报记录缺少有效字段或超出星系时间段");
                continue;
            }
            var value=Get(row,wb?"total_value":"zkb_value");
            decimal? price=value.ValueKind==JsonValueKind.Number && value.TryGetDecimal(out var v) && v is >=0 and <=1e21m?v:null;
            Records.Add(new(mail,hash,(int)system,at,price));
        }
        if(Number(data,wb?"totalLosses":"kill_count") is var n && n>0 && n!=rows.GetArrayLength())
            Issues.Add("战报声明的邮件数与列表不符");
        var teams=Get(data,"teams");
        if(teams.ValueKind!=JsonValueKind.Array)return;
        int slot=0;
        foreach(var team in teams.EnumerateArray())
        {
            slot++;
            if(wb && team.ValueKind==JsonValueKind.Object)
            {
                foreach(var org in team.EnumerateObject())
                    if((org.Name.StartsWith("alliance_") || org.Name.StartsWith("corporation_")) &&
                       long.TryParse(org.Name.AsSpan(org.Name.IndexOf('_')+1),NumberStyles.None,CultureInfo.InvariantCulture,out var key))
                        Assign(key,slot);
            }
            else if(Get(team,"members") is {ValueKind:JsonValueKind.Array} members)
                foreach(var org in members.EnumerateArray())Assign(Number(org,"org_id"),slot);
        }
        if(!wb && Get(root,"team_ids") is {ValueKind:JsonValueKind.Array} ids &&
           Get(root,"org_team_map") is {ValueKind:JsonValueKind.Object} map)
        {
            var order=ids.EnumerateArray().Select(x=>x.ToString()).ToList();
            foreach(var org in map.EnumerateObject())
                if(long.TryParse(org.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var key) && key>0)
                {
                    int index=order.IndexOf(org.Value.ToString());
                    if(index>=0)Teams[key]=index<5?index+1:0;
                }
        }
    }

    void Assign(long org,int slot)
    {
        if(org>0 && !Teams.TryAdd(org,slot<=5?slot:0))Teams[org]=0;
    }

    static JsonElement Get(JsonElement item,string key)=>
        item.ValueKind==JsonValueKind.Object && item.TryGetProperty(key,out var value)?value:default;
    static long Number(JsonElement item,string key)=>
        long.TryParse(Get(item,key).ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out var n)?n:0;

    EveToolsReport(string id,JsonElement root,CancellationToken ct)
    {
        Id=id;
        var status=Get(root,"status").ToString();
        if(status=="processing")throw new InvalidDataException("EVE Tools 仍在生成战报，请稍后再试。");
        var groups=Get(root,"relateds");
        if(status!="success" || !id.Equals(Get(root,"id").ToString(),StringComparison.OrdinalIgnoreCase) ||
           groups.ValueKind!=JsonValueKind.Array || groups.GetArrayLength()==0)
            throw new InvalidDataException("战报内容为空、编号不符或公开格式已变更。");
        var systems=new HashSet<int>();
        long first=long.MaxValue,last=0;
        int count=0;
        foreach(var g in groups.EnumerateArray())
        {
            var star=checked((int)Number(g,"systemID"));
            var start=Number(g,"start");
            var end=Number(g,"end");
            var rows=Get(g,"kms");
            if(star<=0 || start<=0 || end<=start || end>253402300799 || rows.ValueKind!=JsonValueKind.Array)
                throw new InvalidDataException("战报缺少星系、时间段或邮件列表。");
            systems.Add(star);
            first=Math.Min(first,start);
            last=Math.Max(last,end);
            foreach(var row in rows.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                count++;
                var time=Number(row,"time");
                var system=Number(row,"system");
                if(system==0)system=Number(row,"sys");
                if(time<10000000000)time*=1000;
                var hash=Get(row,"hash").ToString().ToLowerInvariant();
                var mail=Number(row,"id");
                if(system!=star || time<start*1000 || time>=end*1000 ||
                   mail==0 || !BattleImport.HashValid(hash))
                {
                    Issues.Add("战报中存在缺少有效哈希、编号、星系或超出区间的邮件");
                    continue;
                }
                var value=Get(row,"totalValue");
                if(value.ValueKind==JsonValueKind.Undefined)value=Get(row,"sumV");
                decimal? price=value.ValueKind==JsonValueKind.Number && value.TryGetDecimal(out var v) && v is >=0 and <=1e21m?v:null;
                Records.Add(new(mail,hash,star,DateTimeOffset.FromUnixTimeMilliseconds(time),price));
            }
        }
        Scope=new(systems.Order().ToArray(),DateTimeOffset.FromUnixTimeSeconds(first),DateTimeOffset.FromUnixTimeSeconds(last));
        Scope.Check();
        if(Number(root,"kmsCount") is var n && n>0 && n!=count)Issues.Add("战报声明的邮件数与列表不符");
        Rejected=count-Records.Count;
        if(Get(root,"teams") is {ValueKind:JsonValueKind.Array} teams)
        {
            int slot=0;
            foreach(var team in teams.EnumerateArray())
            {
                slot++;
                if(team.ValueKind!=JsonValueKind.Array)continue;
                foreach(var member in team.EnumerateArray())
                    if(long.TryParse(member.ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out var org) && org>0)
                        Assign(org,slot);
            }
        }
    }
    internal int Rejected {get;private set;}

    public BattleSides Group(BattleSnapshot snapshot)
    {
        var sides=BattleSides.Infer(snapshot);
        foreach(var p in snapshot.Kills.SelectMany(x=>x.Attackers.Append(x.Victim)))
        {
            if(Teams.TryGetValue(p.Alliance,out var side) || Teams.TryGetValue(p.Corporation,out side))
                sides.Manual[p.Org]=side;
        }
        return sides;
    }
}
