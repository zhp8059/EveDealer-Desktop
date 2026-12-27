using System.Text.Json;
using System.Text.Json.Serialization;
using EveDealer.Core.Networking;

namespace EveDealer.Core.Services;

public sealed class CorporationProjects(EsiClient esi)
{
    public const string ProjectsScope="esi-corporations.read_projects.v1";
    public const string FreelanceScope="esi-corporations.read_freelance_jobs.v1";
    public sealed record Progress(long current,long desired);
    public sealed record Reward(decimal initial,decimal remaining);
    public sealed record Details(string? career,DateTimeOffset? expires,string? description);
    public sealed record Item(Guid id,string name,string state,Progress progress,Reward? reward=null,Details? details=null,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] JsonElement configuration=default,DateTimeOffset last_modified=default)
    {
        public double Percent=>progress.desired>0?Math.Clamp(100d*progress.current/progress.desired,0,100):0;
        public string Career=>details?.career switch
        {
            "Soldier of Fortune"=>"雇佣兵","Enforcer"=>"执法者","Industrialist"=>"工业家","Explorer"=>"探索者",
            null or "" or "Unspecified"=>"—",var value=>value
        };
        public string Kind
        {
            get
            {
                if(configuration.ValueKind!=JsonValueKind.Object)return "—";
                string? key=configuration.TryGetProperty("method",out var method)&&method.ValueKind==JsonValueKind.String
                    ?method.GetString():configuration.EnumerateObject().Select(x=>x.Name).FirstOrDefault();
                return key?.Replace("_","").ToLowerInvariant() switch
                {
                    "capturefwcomplex"=>"占领战区据点","defendfwcomplex"=>"防守战区据点","damageship"=>"伤害舰船",
                    "deliveritem"=>"交付物品","destroynpc"=>"击毁 NPC","destroyship"=>"击毁舰船",
                    "earnloyaltypoint"=>"赚取忠诚点","lostship" or "loseship"=>"损失舰船","manual"=>"手动",
                    "manufactureitem"=>"制造物品","minematerial"=>"开采矿物","remoteboostshield" or "boostshield"=>"遥修护盾",
                    "remoterepairarmor" or "repairarmor"=>"遥修装甲","salvagewreck"=>"打捞残骸","scansignature"=>"扫描信号",
                    "shipinsurance"=>"舰船保险","unknown" or null=>"—",_=>key
                };
            }
        }
    }
    sealed record Cursor(string? before);
    sealed record Page(Cursor? cursor,Item[]? projects,Item[]? freelance_jobs);

    public async Task<Item[]> ListAsync(long corp,bool freelance,string token,CancellationToken ct)
    {
        if(corp<=0 || string.IsNullOrWhiteSpace(token))throw new InvalidOperationException("请选择军团与有效读取角色。");
        string path=$"corporations/{corp}/"+(freelance?"freelance-jobs":"projects");
        var query=new Dictionary<string,string>{{"limit","100"},{"before","0"}};
        if(!freelance)query["state"]="All";
        var cursors=new HashSet<string>{"0"};
        var rows=new Dictionary<Guid,Item>();
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            var response=await esi.GetDatedAsync(path,query,token,ct).ConfigureAwait(false);
            var page=EsiClient.Deserialize<Page>(response.Body);
            var items=(freelance?page.freelance_jobs:page.projects)??throw new InvalidDataException("项目列表缺失");
            foreach(var item in items)
            {
                if(item==null || item.id==Guid.Empty || item.progress==null || string.IsNullOrWhiteSpace(item.name)
                    || string.IsNullOrWhiteSpace(item.state))throw new InvalidDataException("项目数据不完整");
                rows.TryAdd(item.id,item);
            }
            if(string.IsNullOrEmpty(page.cursor?.before))break;
            if(cursors.Count>=10000)throw new InvalidDataException("项目列表页数异常");
            if(!cursors.Add(page.cursor.before))throw new InvalidDataException("项目列表分页重复");
            query["before"]=page.cursor.before;
        }
        return rows.Values.OrderByDescending(x=>x.last_modified).ToArray();
    }

    public async Task<Item> DescribeAsync(long corp,bool freelance,Item row,string token,CancellationToken ct)
    {
        if(corp<=0 || row.id==Guid.Empty || (!freelance && string.IsNullOrWhiteSpace(token)))throw new InvalidOperationException("项目读取信息不完整。");
        string path=freelance?$"freelance-jobs/{row.id}":$"corporations/{corp}/projects/{row.id}";
        var response=await esi.GetDatedAsync(path,null,freelance?null:token,ct).ConfigureAwait(false);
        var item=EsiClient.Deserialize<Item>(response.Body);
        if(item.id!=row.id || item.details==null)throw new InvalidDataException("项目详情不匹配");
        return row with{details=item.details,configuration=item.configuration};
    }
}
