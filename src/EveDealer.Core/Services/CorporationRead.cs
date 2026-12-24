using System.Net;
using System.Text.Json;
using EveDealer.Core.Networking;

namespace EveDealer.Core.Services;

// OAuth scopes authorize the client. Only ESI can confirm the pilot's current corporation roles.
public sealed record CorporationRead(string Label,string Scope,string Role)
{
    public static readonly CorporationRead Structures=new("军团建筑","esi-corporations.read_structures.v1","空间站管理员");
    public static readonly CorporationRead Assets=new("军团库存","esi-assets.read_corporation_assets.v1","总监");
    public static readonly CorporationRead Prints=new("军团蓝图","esi-corporations.read_blueprints.v1","总监");
    public static readonly CorporationRead Jobs=new("军团工业任务","esi-industry.read_corporation_jobs.v1","工厂管理员");
    public static readonly CorporationRead Wallet=new("军团钱包","esi-wallet.read_corporation_wallets.v1","会计或初级会计");
    public static readonly CorporationRead Mining=new("军团月矿","esi-industry.read_corporation_mining.v1","空间站管理员");
    public static readonly IReadOnlyList<CorporationRead> All=[Structures,Assets,Prints,Jobs,Wallet,Mining];

    public static readonly CorporationRead Divisions=new("机库与钱包部门",PilotReads.Required(PilotReads.Resource.Divisions),"总监");
    public static readonly CorporationRead Contracts=new("军团合同",PilotReads.Required(PilotReads.Resource.CorpContracts),"合同经理");
    public static readonly CorporationRead Projects=new("军团项目",CorporationProjects.ProjectsScope,"项目读取权限");
    public static readonly CorporationRead Freelance=new("自由职业",CorporationProjects.FreelanceScope,"自由职业读取权限");
    public static readonly IReadOnlyList<CorporationRead> Full=[..All,Divisions,Contracts,Projects,Freelance];

    public static bool IsRoleDenied(EsiHttpException ex)=>ex.StatusCode==HttpStatusCode.Forbidden &&
        ex.ResponseBody.Contains("required role",StringComparison.OrdinalIgnoreCase);

    public string Failure(EsiHttpException ex)=>ex.StatusCode switch
    {
        HttpStatusCode.Forbidden when IsRoleDenied(ex)=>$"{Label}需要军团职位「{Role}」，请切换读取角色。",
        HttpStatusCode.Forbidden=>$"{Label}访问被拒绝，请检查授权、军团归属和职位。",
        HttpStatusCode.Unauthorized=>$"{Label}登录已失效，请重新登录。",
        _=>$"{Label}请求失败（HTTP {(int)ex.StatusCode}）。"
    };

    public static string RoleHint(string json)
    {
        try
        {
            using var doc=JsonDocument.Parse(json);
            if(doc.RootElement.ValueKind!=JsonValueKind.Object ||
               !doc.RootElement.TryGetProperty("roles",out var list) || list.ValueKind!=JsonValueKind.Array)return "";
            var roles=list.EnumerateArray().Where(r=>r.ValueKind==JsonValueKind.String)
                .Select(r=>r.GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if(roles.Contains("Director"))return "总监";
            var hints=new List<string>();
            if(roles.Contains("Station_Manager"))hints.Add("空间站管理员");
            if(roles.Contains("Factory_Manager"))hints.Add("工厂管理员");
            if(roles.Contains("Accountant"))hints.Add("会计");
            else if(roles.Contains("Junior_Accountant"))hints.Add("初级会计");
            return hints.Count==0?"未见相关职位":string.Join("、",hints);
        }
        catch(JsonException){return "";}
    }
}
