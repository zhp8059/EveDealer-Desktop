namespace EveDealer.Core.Services;

public sealed record ScheduleOrder(string BlueprintName,string Scope,long InstanceId,int BlueprintTypeId,int Runs,decimal FacilityTimeFactor=1m,decimal MaterialFactor=1m);
public sealed record SchedulePilot(long CharacterId,string Name,long CorporationId,IReadOnlyDictionary<int,int> SkillLevels,IReadOnlyList<long> FreeSlots);
public sealed record ScheduleBlueprint(long InstanceId,int BlueprintTypeId,int? MaterialEfficiency,int? TimeEfficiency,long? Quantity,long? RunsRemaining,bool HasUndeliveredJob,long? BaseTimeSeconds=null);
public readonly record struct BlueprintKey(string Scope,int BlueprintTypeId,long InstanceId);
public sealed record ScheduleProduct(int TypeId,bool Deterministic,long QuantityPerRun);
public sealed record ScheduleMaterial(int TypeId,string Name,long QuantityPerRun);
public sealed record ScheduleSkillRequirement(int SkillId,int RequiredLevel,string Name);
public sealed record ScheduleRecipe(int BlueprintTypeId,IReadOnlyList<ScheduleProduct> Products,IReadOnlyList<ScheduleMaterial> Materials,IReadOnlyList<ScheduleSkillRequirement> RequiredSkills);
public sealed record ScheduledOperation(string Pilot,int Slot,string BlueprintName,long InstanceId,int Runs,TimeSpan Start,TimeSpan Finish)
{
    public string Parents { get; init; }="";
    public TimeSpan Duration=>Finish-Start;
}
public sealed record SchedulePilotOption(string Pilot,int FreeSlots,TimeSpan? Duration,string Reason)
{
    public string Status=>Duration.HasValue?"可排程":"受限";
}

public sealed class ScheduleSnapshot
{
    public IReadOnlyList<SchedulePilot> Pilots { get; init; }=[];
    public IReadOnlyDictionary<BlueprintKey,ScheduleBlueprint> Blueprints { get; init; }=new Dictionary<BlueprintKey,ScheduleBlueprint>();
    public IReadOnlyDictionary<int,ScheduleRecipe> Recipes { get; init; }=new Dictionary<int,ScheduleRecipe>();
    public IReadOnlyDictionary<string,IReadOnlyDictionary<int,long>> StockByScope { get; init; }=new Dictionary<string,IReadOnlyDictionary<int,long>>();
}

public static class ManufacturingScheduler
{
    public static int ManufacturingSlots(IReadOnlyDictionary<int,int> skills)=>1+skills.GetValueOrDefault(3387)+skills.GetValueOrDefault(24625);

    // SDE typeDogma attribute 1982. Only skills required by this recipe contribute.
    public static decimal SkillTime(IReadOnlyDictionary<int,int> skills,IEnumerable<int> required)
    {
        decimal factor=(1-.04m*skills.GetValueOrDefault(3380))*(1-.03m*skills.GetValueOrDefault(3388));
        foreach(int id in required.Distinct())
        {
            decimal bonus=id switch
            {
                81896=>.02m,
                3395 or 3396 or 3397 or 3398 or 3400 or 11433 or >=11441 and <=11455
                    or 11529 or 52307 or 77725 or 81050=>.01m,
                _=>0m
            };
            factor*=1-bonus*skills.GetValueOrDefault(id);
        }
        return factor;
    }

    internal static long Duration(long baseSeconds,int runs,int te,decimal timeFactor,IReadOnlyDictionary<int,int> skills,IEnumerable<int>? required=null)
    {
        decimal seconds=(decimal)baseSeconds*runs*(1-te/100m)*timeFactor;
        return Math.Max(1,(long)decimal.Round(seconds*SkillTime(skills,required??[])));
    }

    public static List<ScheduledOperation> Build(ScheduleSnapshot snapshot,IReadOnlyList<ScheduleOrder> orders,
        bool dependencies=false,decimal materialFactor=1m,bool useStock=false,List<SchedulePilotOption>? options=null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentNullException.ThrowIfNull(orders);
        var pilots=snapshot.Pilots.Select(p=>new MutablePilot(p,p.FreeSlots.ToArray())).ToList();
        var jobs=orders.ToList();
        if(options!=null && jobs.Count!=1)throw new ArgumentException("请只选择一张蓝图。");
        var instances=new Dictionary<(string Scope,long InstanceId),(long Used,long Free)>();
        var plan=new List<ScheduledOperation>();
        var parents=jobs.Select(_=>new HashSet<int>()).ToArray();
        if(dependencies)ValidateDependencies(snapshot,jobs,parents,materialFactor,useStock);
        var completed=new Dictionary<int,long>();
        var pending=Enumerable.Range(0,jobs.Count).ToList();
        while(pending.Count>0)
        {
            var available=pending.Where(i=>parents[i].All(completed.ContainsKey)).ToArray();
            if(available.Length==0)throw new InvalidOperationException("制造配方依赖循环，请检查所选蓝图。");
            pending.RemoveAll(i=>parents[i].All(completed.ContainsKey));
            foreach(int index in available)PlanOne(index);
        }
        return plan;

        void PlanOne(int index)
        {
            var order=jobs[index];
            int runs=order.Runs;decimal factor=order.FacilityTimeFactor;
            string label=$"{order.BlueprintName} #{order.InstanceId}";
            if(runs<=0 || factor is <=0 or >10)throw new ArgumentException("流程须为正整数，设施时间倍率须大于零且不超过 10。");
            var instanceKey=(order.Scope,order.InstanceId);
            var (used,ready)=instances.GetValueOrDefault(instanceKey);
            foreach(int parent in parents[index])ready=Math.Max(ready,completed[parent]);
            if(!snapshot.Blueprints.TryGetValue(new BlueprintKey(order.Scope,order.BlueprintTypeId,order.InstanceId),out var blueprint))
                throw new InvalidOperationException(label+" 蓝图已变更或没有制造配方");
            if(blueprint.HasUndeliveredJob)throw new InvalidOperationException(label+" 有未交付项目");
            long quantity=blueprint.Quantity??0,left=blueprint.RunsRemaining??-1;
            if(quantity==-2 || left>=0)
            {
                if(used+runs>left)throw new InvalidOperationException(label+" 拷贝流程不足或未知");
            }
            else if(quantity!=-1 && quantity<=0)throw new InvalidOperationException(label+" 蓝图类型未知");
            if(blueprint.TimeEfficiency is null or <0 or >20)
                throw new InvalidOperationException(label+" 缺少有效 TE 或工时");
            if(!snapshot.Recipes.TryGetValue(order.BlueprintTypeId,out var recipe) || recipe.Products.Count==0)
                throw new InvalidOperationException(label+" 蓝图已变更或没有制造配方");
            long baseSeconds=blueprint.BaseTimeSeconds??0;
            if(baseSeconds<=0)throw new InvalidOperationException(label+" 缺少有效 TE 或工时");
            MutablePilot? chosen=null;
            long start=0,end=long.MaxValue;int slot=0;var reasons=new List<string>();
            foreach(var pilot in pilots)
            {
                if(order.Scope!=$"char:{pilot.Source.CharacterId}" && !(pilot.Source.CorporationId>0 && order.Scope==$"corp:{pilot.Source.CorporationId}"))continue;
                var skills=pilot.Source.SkillLevels;
                var missing=recipe.RequiredSkills.Where(s=>skills.GetValueOrDefault(s.SkillId)<s.RequiredLevel)
                    .Select(s=>$"{s.Name} #{s.SkillId} {(skills.TryGetValue(s.SkillId,out int actual)?actual.ToString():"未记录")} → {s.RequiredLevel} 级").ToList();
                if(pilot.Free.Length==0)missing.Add("无空闲制造槽");
                string name=$"{pilot.Source.Name} #{pilot.Source.CharacterId}";
                if(missing.Count>0)
                {
                    string reason=string.Join("、",missing);
                    reasons.Add(name+" "+reason);
                    options?.Add(new(name,pilot.Free.Length,null,reason));
                    continue;
                }
                long free=pilot.Free.Min();
                long from=Math.Max(free,ready);
                long finish=checked(from+Duration(baseSeconds,runs,blueprint.TimeEfficiency.Value,factor,skills,recipe.RequiredSkills.Select(s=>s.SkillId)));
                options?.Add(new(name,pilot.Free.Length,TimeSpan.FromSeconds(finish-from),"必需技能满足"));
                if(finish>=end)continue;
                chosen=pilot;slot=Array.IndexOf(pilot.Free,free);start=from;end=finish;
            }
            if(chosen is null && options is {Count:>0})return;
            if(chosen is null)throw new InvalidOperationException(label+" · "+(reasons.Count==0?"未找到所属角色或军团成员":string.Join(" / ",reasons)));
            chosen.Free[slot]=end;
            instances[instanceKey]=(used+runs,end);
            plan.Add(new($"{chosen.Source.Name} #{chosen.Source.CharacterId}",slot+1,order.BlueprintName,order.InstanceId,runs,TimeSpan.FromSeconds(start),TimeSpan.FromSeconds(end))
            {
                Parents=string.Join("、",parents[index].Select(i=>jobs[i].InstanceId))
            });
            completed[index]=end;
        }
    }

    static void ValidateDependencies(ScheduleSnapshot snapshot,IReadOnlyList<ScheduleOrder> jobs,HashSet<int>[] parents,decimal materialFactor,bool useStock)
    {
        var producers=new Dictionary<(string Scope,int TypeId),List<(int Job,long End)>>();
        var supply=new Dictionary<(string Scope,int TypeId),long>();
        var demand=new Dictionary<(string Scope,int TypeId),long>();
        var materials=jobs.Select(_=>new List<(int Type,long Start,long End)>()).ToArray();
        for(int i=0;i<jobs.Count;i++)
        {
            var order=jobs[i];
            if(!snapshot.Recipes.TryGetValue(order.BlueprintTypeId,out var recipe) || recipe.Products.Count==0)
                throw new InvalidOperationException(order.BlueprintName+" 蓝图已变更或没有制造配方");
            if(!snapshot.Blueprints.TryGetValue(new BlueprintKey(order.Scope,order.BlueprintTypeId,order.InstanceId),out var blueprint))
                throw new InvalidOperationException(order.BlueprintName+" 缺少有效 ME，请重新打开蓝图库。");
            if(order.Runs<=0 || materialFactor is <=0 or >10)
                throw new ArgumentException("流程必须为正整数，ME 为 0 到 10，设施倍率须大于 0 且不超过 10。");
            foreach(var product in recipe.Products)
            {
                if(!product.Deterministic || product.QuantityPerRun<=0)continue;
                int type=product.TypeId;
                var key=(order.Scope,type);
                supply[key]=checked(supply.GetValueOrDefault(key)+product.QuantityPerRun*order.Runs);
                if(!producers.TryGetValue(key,out var list))producers[key]=list=[];
                list.Add((i,supply[key]));
            }
            foreach(var material in recipe.Materials)
            {
                int type=material.TypeId;
                var key=(order.Scope,type);
                if(blueprint.MaterialEfficiency is null)throw new InvalidOperationException(order.BlueprintName+" 缺少有效 ME，请重新打开蓝图库。");
                long required=MaterialQuantity(material.QuantityPerRun,order.Runs,blueprint.MaterialEfficiency.Value,materialFactor*order.MaterialFactor);
                long start=demand.GetValueOrDefault(key);
                demand[key]=checked(start+required);
                materials[i].Add((type,start,demand[key]));
            }
        }
        // Consume each scope's stock first, then only wait for producers covering this order's range.
        long Stock((string Scope,int TypeId) key)=>useStock && snapshot.StockByScope.TryGetValue(key.Scope,out var balances)
            ? Math.Max(0,balances.GetValueOrDefault(key.TypeId)):0;
        for(int i=0;i<jobs.Count;i++)
            foreach(var (type,start,end) in materials[i])
            {
                var key=(jobs[i].Scope,type);
                if(!producers.TryGetValue(key,out var list))continue;
                long stock=Stock(key),previous=0;
                foreach(var producer in list)
                {
                    if(previous>=end-stock)break;
                    if(producer.End>start-stock)parents[i].Add(producer.Job);
                    previous=producer.End;
                }
            }
        foreach(var (key,required) in demand)
        {
            if(!supply.TryGetValue(key,out long made) || made>=required)continue;
            long stock=Stock(key);
            if(stock>=required-made)continue;
            string name=snapshot.Recipes.Values.SelectMany(r=>r.Materials).FirstOrDefault(m=>m.TypeId==key.TypeId)?.Name??$"物品 #{key.TypeId}";
            throw new InvalidOperationException($"{key.Scope} · {name} #{key.TypeId} 前置产量不足：需求 {required}，产出 {made}，库存抵扣 {stock}，缺少 {required-made-stock}。请增加前置流程或移除该前置工单改为外购。");
        }
    }

    public static long MaterialQuantity(long units,int runs,int me,decimal factor)
    {
        if(units<=0 || runs<=0 || me is <0 or >10 || factor is <=0 or >10)
            throw new ArgumentException("流程必须为正整数，ME 为 0 到 10，设施倍率须大于 0 且不超过 10。");
        // Round the job total to hundredths before ceiling, with at least one unit per run.
        var total=decimal.Round((decimal)units*runs*(1m-me/100m)*factor,2,MidpointRounding.AwayFromZero);
        return Math.Max(runs,checked((long)decimal.Ceiling(total)));
    }

    sealed class MutablePilot(SchedulePilot source,long[] free)
    {
        public SchedulePilot Source {get;}=source;
        public long[] Free {get;}=free;
    }
}
