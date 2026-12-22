using System.Globalization;
using System.Net;
using System.Text.Json;

namespace EveDealer.Core.Services;

// Only the public report ID crosses this boundary. Never follow a URL supplied by a report.
public sealed class EveToolsReport
{
    const string Prefix="https://br.evetools.org/br/";
    public static string IdFromLink(string text)
    {
        var url=text.Trim();
        if(url.EndsWith('/'))url=url[..^1];
        if(!url.StartsWith(Prefix,StringComparison.OrdinalIgnoreCase) || url.Length!=Prefix.Length+24 ||
           !url[Prefix.Length..].All(Uri.IsHexDigit))
            throw new ArgumentException("请粘贴完整战报链接 https://br.evetools.org/br/ 加 24 位战报编号。");
        return url[Prefix.Length..].ToLowerInvariant();
    }

    internal sealed record Entry(long Id,string Hash,int System,DateTimeOffset Time,decimal? Price);
    internal readonly List<Entry> Records=[];
    internal readonly Dictionary<long,int> Teams=[];
    internal readonly HashSet<string> Issues=[];
    public string Id {get;}
    public BattleScope Scope {get;}

    public static Task<EveToolsReport> Fetch(string url,CancellationToken ct) =>
        Fetch(url,new SocketsHttpHandler{UseCookies=false,AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.All},ct);

    internal static async Task<EveToolsReport> Fetch(string url,HttpMessageHandler handler,CancellationToken ct)
    {
        using var client=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(45),MaxResponseContentBufferSize=32*1024*1024};
        var id=IdFromLink(url);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("EveDealer/3.6.0 (desktop battle replay)");
        using var response=await client.GetAsync("https://br.evetools.org/newapi/br/composition/"+id,ct);
        response.EnsureSuccessStatusCode();
        using var stream=await response.Content.ReadAsStreamAsync(ct);
        using var doc=await JsonDocument.ParseAsync(stream,cancellationToken:ct);
        return new(id,doc.RootElement,ct);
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
                        if(!Teams.TryAdd(org,slot<=5?slot:0))Teams[org]=0;
            }
        }
    }
    internal int Rejected {get;}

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
