namespace EveDealer.Core.Services;

public sealed record MainScheduleDemand(string Name,int BlueprintTypeId,int Runs,decimal FacilityTimeFactor=1m,decimal MaterialFactor=1m,int MinMe=0,int MinTe=0);
public sealed record MainScheduleAllocation(IReadOnlyList<ScheduleOrder> Orders,IReadOnlyList<string> Notices);

public static class MainScheduleAllocator
{
    public static MainScheduleAllocation Allocate(ScheduleSnapshot inventory,IReadOnlyList<MainScheduleDemand> demands)
    {
        ArgumentNullException.ThrowIfNull(inventory);ArgumentNullException.ThrowIfNull(demands);
        var remaining=new Dictionary<BlueprintKey,long>();
        foreach(var (key,bp) in inventory.Blueprints)
        {
            if(IsCopy(bp))remaining[key]=bp.RunsRemaining??-1;
            else remaining[key]=bp.Quantity is -1 or >0?int.MaxValue:-1;
        }
        var slots=inventory.Pilots.ToDictionary(p=>p.CharacterId,p=>p.FreeSlots.ToArray());
        var available=new Dictionary<BlueprintKey,long>();
        var byType=inventory.Blueprints.ToLookup(p=>p.Key.BlueprintTypeId);
        var orders=new List<ScheduleOrder>();
        var notices=new List<string>();
        foreach(var demand in demands)
        {
            if(demand.Runs<=0 || demand.FacilityTimeFactor is <=0 or >10)
                throw new ArgumentException("流程须为正整数，设施时间倍率须大于零且不超过 10。");
            if(!inventory.Recipes.TryGetValue(demand.BlueprintTypeId,out var recipe))
            {
                notices.Add($"{demand.Name} × {demand.Runs:N0} 流程：主SDE缺少制造配方。");
                continue;
            }
            var candidates=byType[demand.BlueprintTypeId].ToList();
            if(candidates.Count==0)
            {
                notices.Add($"{demand.Name} × {demand.Runs:N0} 流程：主库没有已同步的物理蓝图实例。");
                continue;
            }
            var missingSkills=new List<string>();
            (BlueprintKey Key,ScheduleBlueprint Blueprint,long Estimate,long Pilot,int Slot)? chosen=null;
            foreach(var (key,bp) in candidates)
            {
                bool copy=IsCopy(bp);
                if(copy && remaining.GetValueOrDefault(key)<demand.Runs)continue;
                if(!copy && remaining.GetValueOrDefault(key,-1)<0)continue;
                if(bp.HasUndeliveredJob || bp.TimeEfficiency is null or <0 or >20 || bp.BaseTimeSeconds is not >0 ||
                    bp.MaterialEfficiency is null or <0 or >10 || bp.MaterialEfficiency<demand.MinMe || bp.TimeEfficiency<demand.MinTe)continue;

                foreach(var pilot in inventory.Pilots)
                {
                    if(key.Scope!=$"char:{pilot.CharacterId}" && !(pilot.CorporationId>0 && key.Scope==$"corp:{pilot.CorporationId}"))continue;
                    var gaps=recipe.RequiredSkills.Where(s=>pilot.SkillLevels.GetValueOrDefault(s.SkillId)<s.RequiredLevel)
                        .Select(s=>$"{s.Name} #{s.SkillId} {(pilot.SkillLevels.TryGetValue(s.SkillId,out int actual)?actual.ToString():"未记录")} → {s.RequiredLevel} 级").ToList();
                    var free=slots[pilot.CharacterId];
                    if(free.Length==0)gaps.Add("无空闲制造槽");
                    if(gaps.Count>0)
                    {
                        missingSkills.Add($"{key.Scope}/{demand.Name}：{pilot.Name} #{pilot.CharacterId} "+string.Join("、",gaps));
                        continue;
                    }
                    long earliest=free.Min();
                    long from=Math.Max(earliest,available.GetValueOrDefault(key));
                    long finish=checked(from+ManufacturingScheduler.Duration(bp.BaseTimeSeconds.Value,demand.Runs,
                        bp.TimeEfficiency.Value,demand.FacilityTimeFactor,pilot.SkillLevels,recipe.RequiredSkills.Select(s=>s.SkillId)));
                    if(chosen is not {} best || finish<best.Estimate ||
                        finish==best.Estimate && (key.InstanceId<best.Key.InstanceId ||
                        key.InstanceId==best.Key.InstanceId && string.CompareOrdinal(key.Scope,best.Key.Scope)<0))
                        chosen=(key,bp,finish,pilot.CharacterId,Array.IndexOf(free,earliest));
                }
            }
            if(chosen is null)
            {
                notices.Add(missingSkills.Count>0
                    ? $"{demand.Name} × {demand.Runs:N0} 流程：没有满足技能及槽位条件的归属。{missingSkills[0]}"
                    : $"{demand.Name} × {demand.Runs:N0} 流程：没有剩余流程足够的有效物理蓝图。");
                continue;
            }
            var pick=chosen.Value;
            slots[pick.Pilot][pick.Slot]=available[pick.Key]=pick.Estimate;
            if(IsCopy(pick.Blueprint))remaining[pick.Key]-=demand.Runs;
            orders.Add(new(demand.Name,pick.Key.Scope,pick.Key.InstanceId,pick.Key.BlueprintTypeId,demand.Runs,demand.FacilityTimeFactor,demand.MaterialFactor));
        }
        return new(orders,notices);
    }

    static bool IsCopy(ScheduleBlueprint bp)=>bp.Quantity==-2 || bp.RunsRemaining>=0;
}
