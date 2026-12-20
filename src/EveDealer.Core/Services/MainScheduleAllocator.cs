namespace EveDealer.Core.Services;

public sealed record MainScheduleDemand(string Name,int BlueprintTypeId,int Runs,decimal FacilityTimeFactor=1m,decimal MaterialFactor=1m);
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
            var candidates=inventory.Blueprints.Where(pair=>pair.Value.BlueprintTypeId==demand.BlueprintTypeId).ToList();
            if(candidates.Count==0)
            {
                notices.Add($"{demand.Name} × {demand.Runs:N0} 流程：主库没有已同步的物理蓝图实例。");
                continue;
            }
            var missingSkills=new List<string>();
            (BlueprintKey Key,ScheduleBlueprint Blueprint,long Estimate)? chosen=null;
            foreach(var (key,bp) in candidates)
            {
                bool copy=IsCopy(bp);
                if(copy && remaining.GetValueOrDefault(key)<demand.Runs)continue;
                if(!copy && remaining.GetValueOrDefault(key,-1)<0)continue;
                if(bp.HasUndeliveredJob || bp.TimeEfficiency is null or <0 or >20 || bp.BaseTimeSeconds is not >0 || bp.Quantity==-2 && !copy)continue;
                long? bestEstimate=null;
                foreach(var pilot in inventory.Pilots)
                {
                    if(key.Scope!=$"char:{pilot.CharacterId}" && !(pilot.CorporationId>0 && key.Scope==$"corp:{pilot.CorporationId}"))continue;
                    var gaps=recipe.RequiredSkills.Where(s=>pilot.SkillLevels.GetValueOrDefault(s.SkillId)<s.RequiredLevel)
                        .Select(s=>$"{s.Name} #{s.SkillId} {(pilot.SkillLevels.TryGetValue(s.SkillId,out int actual)?actual.ToString():"未记录")} → {s.RequiredLevel} 级").ToList();
                    if(gaps.Count>0)
                    {
                        missingSkills.Add($"{key.Scope}/{demand.Name}：{pilot.Name} #{pilot.CharacterId} "+string.Join("、",gaps));
                        continue;
                    }
                    decimal seconds=(decimal)bp.BaseTimeSeconds!.Value*demand.Runs*(1-bp.TimeEfficiency.Value/100m)*demand.FacilityTimeFactor;
                    decimal duration=seconds*(1-.04m*pilot.SkillLevels.GetValueOrDefault(3380))*(1-.03m*pilot.SkillLevels.GetValueOrDefault(3388));
                    long estimate=Math.Max(1,(long)decimal.Round(duration));
                    if(!bestEstimate.HasValue || estimate<bestEstimate.Value)bestEstimate=estimate;
                }
                if(bestEstimate.HasValue && (!chosen.HasValue || bestEstimate<chosen.Value.Estimate || bestEstimate==chosen.Value.Estimate && (key.InstanceId<chosen.Value.Key.InstanceId || key.InstanceId==chosen.Value.Key.InstanceId && string.CompareOrdinal(key.Scope,chosen.Value.Key.Scope)<0)))
                    chosen=(key,bp,bestEstimate.Value);
            }
            if(chosen is null)
            {
                notices.Add(missingSkills.Count>0
                    ? $"{demand.Name} × {demand.Runs:N0} 流程：没有技能满足的归属。{missingSkills[0]}"
                    : $"{demand.Name} × {demand.Runs:N0} 流程：没有剩余流程足够的有效物理蓝图。");
                continue;
            }
            var pick=chosen.Value;
            if(IsCopy(pick.Blueprint))remaining[pick.Key]-=demand.Runs;
            orders.Add(new(demand.Name,pick.Key.Scope,pick.Key.InstanceId,pick.Key.BlueprintTypeId,demand.Runs,demand.FacilityTimeFactor,demand.MaterialFactor));
        }
        return new(orders,notices);
    }

    static bool IsCopy(ScheduleBlueprint bp)=>bp.Quantity==-2 || bp.RunsRemaining>=0;
}
