using EveDealer.Core.Networking;
using System.Net;
using System.Text.RegularExpressions;

namespace EveDealer.Core.Services;

// Per-page snapshots never contain message bodies or access tokens.
public sealed class PilotBriefing
{
    public record Online(bool online);
    public record Ship(int ship_type_id, string? ship_name);
    public record Skill(int skill_id,int active_skill_level,int trained_skill_level,long skillpoints_in_skill);
    public record Points(long total_sp, long? unallocated_sp,Skill[]? skills=null);
    public record Attributes(int intelligence, int memory, int perception, int willpower, int charisma, int? bonus_remaps);
    public record Training(int skill_id, int queue_position, int finished_level, DateTimeOffset? start_date, DateTimeOffset? finish_date);
    public record Fatigue(DateTimeOffset? last_jump_date, DateTimeOffset? jump_fatigue_expire_date, DateTimeOffset? jump_activation_expire_date);
    public record Place(long location_id);
    public record Clone(long jump_clone_id, long location_id, int[]? implants, string? name);
    public record Clones(Place? home_location, Clone[]? jump_clones, DateTimeOffset? last_clone_jump_date, DateTimeOffset? last_station_change_date);
    public record Balance(int corporation_id, long loyalty_points);
    public record Recipient(long recipient_id,string recipient_type);
    public record Letter(long mail_id, long from, string? subject, DateTimeOffset timestamp, bool? is_read, int[]? labels, Recipient[]? recipients);
    public record Label(int label_id, string name, int? unread_count);
    public record Labels(Label[]? labels);
    public record Message(string? body);
    public const string MailScope = "esi-mail.read_mail.v1";
    public DateTime Updated;
    public Online? Status;
    public Ship? CurrentShip;
    public Points? Sp;
    public Attributes? Stats;
    public Training[]? Queue;
    public Fatigue? Jump;
    public Clones? Locations;
    public int[]? Implants;
    public Balance[]? Lp;
    public PilotReads.Standing[]? Standings;
    public List<PilotReads.Contract>? Contracts;
    public Letter[]? Mail;
    public Labels? Folders;
    public List<string> Missing { get; } = [];
    public List<string> Failed { get; } = [];

    public static string Plain(string? markup) =>
        WebUtility.HtmlDecode(Regex.Replace(markup ?? "", @"<[^>]*>", m =>
            Regex.IsMatch(m.Value, @"^<\s*(br\b|/p\b)", RegexOptions.IgnoreCase) ? "\n" : "",
            RegexOptions.NonBacktracking,TimeSpan.FromSeconds(1))).Trim();

    public static async Task<string> Body(IEsiClient esi, long pilot, long mail, string token, CancellationToken ct)
    {
        if (mail <= 0 || pilot <= 0) throw new InvalidDataException("信件编号无效");
        var response = await esi.GetAsync($"/characters/{pilot}/mail/{mail}/", bearerToken:token, ct:ct);
        return Plain(EsiClient.Deserialize<Message>(response.Body).body);
    }

    public async Task Read(IEsiClient esi, long pilot, string scopes, Func<Task<string>> getToken,
        string page, CancellationToken ct, long? before = null)
    {
        var allowed = scopes.Split(' ').ToHashSet(StringComparer.Ordinal);
        var token = new Lazy<Task<string>>(getToken);
        var reads=new List<Task>();
        async Task ReadOne<T>(Action<T?> assign, string path, string scope, string name) where T:class =>
            assign(await Get<T>(path,scope,name));
        async Task<T?> Get<T>(string path, string scope, string name, Dictionary<string,string>? query=null) where T:class
        {
            if(!allowed.Contains(scope)) { lock(Missing)Missing.Add(name); return null; }
            try
            {
                var response = await esi.GetAsync($"/characters/{pilot}/{path}/",query,await token.Value,ct:ct);
                return EsiClient.Deserialize<T>(response.Body);
            }
            catch(EsiHttpException ex) when(ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            { lock(Missing)Missing.Add(name); return null; }
            catch(Exception) when(!ct.IsCancellationRequested) { lock(Failed)Failed.Add(name); return null; }
        }
        bool all=page=="全部";
        if(all || page=="总览")
        {
            reads.Add(ReadOne<Online>(v=>Status=v,"online","esi-location.read_online.v1","在线"));
            reads.Add(ReadOne<Ship>(v=>CurrentShip=v,"ship","esi-location.read_ship_type.v1","舰船"));
        }
        if(all || page is "总览" or "技能")
        {
            reads.Add(ReadOne<Points>(v=>Sp=v,"skills","esi-skills.read_skills.v1","技能点"));
            reads.Add(ReadOne<Training[]>(v=>Queue=v,"skillqueue","esi-skills.read_skillqueue.v1","队列"));
            if(all || page=="技能") reads.Add(ReadOne<Attributes>(v=>Stats=v,"attributes","esi-skills.read_skills.v1","属性"));
        }
        if(all || page is "总览" or "植入体")
        {
            reads.Add(ReadOne<Fatigue>(v=>Jump=v,"fatigue","esi-characters.read_fatigue.v1","跳跃疲劳"));
            reads.Add(ReadOne<Clones>(v=>Locations=v,"clones","esi-clones.read_clones.v1","克隆"));
            if(all || page=="植入体") reads.Add(ReadOne<int[]>(v=>Implants=v,"implants","esi-clones.read_implants.v1","植入体"));
        }
        await Task.WhenAll(reads);
        ct.ThrowIfCancellationRequested();
        if(all || page=="NPC 声望") Standings=await Get<PilotReads.Standing[]>("standings",PilotReads.Required(PilotReads.Resource.Standings),"NPC 声望");
        if(all || page=="忠诚点") Lp=await Get<Balance[]>("loyalty/points","esi-characters.read_loyalty.v1","忠诚点");
        if(all || page=="合同")
        {
            if(!allowed.Contains(PilotReads.Required(PilotReads.Resource.PersonalContracts))) Missing.Add("个人合同");
            else try { Contracts=await new PilotReads(esi).Contracts(pilot,null,await token.Value,ct); }
            catch(EsiHttpException ex) when(ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            { Missing.Add("个人合同"); }
            catch(Exception) when(!ct.IsCancellationRequested) { Failed.Add("个人合同"); }
        }
        if(all || page=="邮件")
        {
            Mail=await Get<Letter[]>("mail",MailScope,"邮件",before is >0 ? new(){["last_mail_id"]=before.Value.ToString()} : null);
            if(Mail!=null) Folders=await Get<Labels>("mail/labels",MailScope,"文件夹");
        }
        ct.ThrowIfCancellationRequested();
    }
}
