global using PersonalSkills=Dealer.PersonalSnapshot<Dealer.SkillRow>;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

namespace Dealer;

internal sealed record SkillRow(int skill_id,[property:JsonRequired] int active_skill_level,
    [property:JsonRequired] int trained_skill_level,[property:JsonRequired] long skillpoints_in_skill):PersonalRow
{
    sealed record Sheet(SkillRow[] skills,[property:JsonRequired] long total_sp);

    internal static SkillRow[] Decode(byte[] body)
    {
        var sheet=JsonSerializer.Deserialize<Sheet>(body);
        if(sheet?.skills==null || sheet.total_sp<0 || (sheet.total_sp>0 && sheet.skills.Length==0))
            throw new InvalidDataException("技能响应不完整，已保留原快照。");
        return sheet.skills;
    }

    internal static int Manufacturing(Dictionary<int,int> levels)=>1+levels.GetValueOrDefault(3387)+levels.GetValueOrDefault(24625);

    internal static string Slots(Dictionary<int,int> levels,long pilot,long stamp,PersonalJobs? jobs,long now)
    {
        if(jobs!=null && jobs.character_id!=pilot)throw new InvalidDataException("技能与任务归属不一致。");
        string Time(long value)=>DateTimeOffset.FromUnixTimeSeconds(value).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
        var label=$"技能 {Time(stamp)}"+(stamp>now || now-stamp>=60?"（缓存期已过）":"");
        var reason=jobs==null?"任务未同步":JobRow.Stale(jobs.fetched_at,now)?"任务已过期":"";
        int manufacturing=0,research=0,reactions=0;
        if(jobs!=null && reason.Length==0)
            foreach(var job in jobs.assets.Where(j=>j.Occupies).DistinctBy(j=>j.job_id))
                switch(job.activity_id)
                {
                    case 1: manufacturing++;break;
                    case 3 or 4 or 5 or 7 or 8: research++;break;
                    case 9 or 11: reactions++;break;
                    default: reason="任务类型未知";break;
                }
        string Free(int total,int used)=>(reason.Length==0?Math.Max(0,total-used).ToString():"?")+"/"+total;
        return $"制造 {Free(Manufacturing(levels),manufacturing)} · 科研 {Free(1+levels.GetValueOrDefault(3406)+levels.GetValueOrDefault(24624),research)}"+
            $" · 反应 {Free(1+levels.GetValueOrDefault(45748)+levels.GetValueOrDefault(45749),reactions)} · {label}"+
            (jobs==null?"":$" · 任务 {Time(jobs.fetched_at)}")+(reason.Length==0?"":" · "+reason);
    }
}

public partial class Shell
{
    void PersonalTraining(object sender,RoutedEventArgs e)=>ShowPersonalInventory<SkillRow>();

    internal Window PersonalSkillWindow(Window owner,List<PersonalSkills> all,List<PersonalJobs> jobs,long selected)
    {
        var pilots=all.ToDictionary(x=>$"{x.name} · {x.character_id}");
        var levels=pilots.ToDictionary(p=>p.Key,p=>p.Value.assets.ToDictionary(s=>s.skill_id,s=>s.active_skill_level));
        var tasks=jobs.ToDictionary(x=>x.character_id);
        return SkillWindow(owner,levels,pilots.Single(p=>p.Value.character_id==selected).Key,name=>{
            var pilot=pilots[name];
            return SkillRow.Slots(levels[name],pilot.character_id,pilot.fetched_at,tasks.GetValueOrDefault(pilot.character_id),
                DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        });
    }
}
