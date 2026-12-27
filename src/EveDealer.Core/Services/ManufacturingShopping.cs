namespace EveDealer.Core.Services;

public sealed record ShoppingOrder(string Scope,long InstanceId,int BlueprintTypeId,int Runs,decimal MaterialFactor=1m);
public sealed record ShoppingMaterial(int TypeId,string Name,long Needed,long Stock,long Planned,long Incoming=0)
{
    public long Buy=>Needed-Stock-Planned-Incoming;
}

public sealed record ShoppingStockLocation(string Scope,int TypeId,long SiteId,long Quantity)
{
    public long Assembled {get;init;}
}
public sealed record ShoppingTransfer(string Scope,string MaterialName,int TypeId,long FromSiteId,long ToSiteId,long Quantity);
public sealed record ManufacturingShoppingResult(IReadOnlyList<ShoppingMaterial> Materials,IReadOnlyList<ShoppingTransfer> Transfers);

public static class ManufacturingShoppingCalculator
{
    sealed class Demand(string name) { public string Name=name;public long Needed;public long Stock;public long Planned;public long Incoming;public long Remaining=>Needed-Stock-Planned-Incoming; }

    public static List<ShoppingMaterial> Calculate(ScheduleSnapshot inventory,IReadOnlyList<ShoppingOrder> orders,bool useStock=false,bool usePlannedOutput=false)
        =>CalculateWithTransfers(inventory,orders,useStock,usePlannedOutput).Materials.ToList();

    public static ManufacturingShoppingResult CalculateWithTransfers(ScheduleSnapshot inventory,IReadOnlyList<ShoppingOrder> orders,bool useStock=false,bool usePlannedOutput=false,IReadOnlyList<ShoppingStockLocation>? otherLocations=null,long? targetSite=null,bool sequentialJobs=false)
    {
        if(otherLocations is not null && (!useStock || targetSite is not >0))throw new ArgumentException("调拨模拟需要启用库存抵扣并指定正数库存目的地。");
        ArgumentNullException.ThrowIfNull(inventory);ArgumentNullException.ThrowIfNull(orders);
        var needs=new Dictionary<(string Scope,int TypeId),Demand>();
        var supply=new Dictionary<(string Scope,int TypeId),long>();
        var inputs=new Dictionary<(string Scope,int TypeId),HashSet<int>>();
        var used=new Dictionary<(string Scope,long InstanceId),long>();
        foreach(var order in orders)
        {
            var instance=(order.Scope,order.InstanceId);
            if(!sequentialJobs && used.ContainsKey(instance))throw new ArgumentException("同一蓝图实例请合并流程后计算。");
            if(order.Runs<=0)throw new ArgumentException("流程须为正整数。");
            used[instance]=checked(used.GetValueOrDefault(instance)+order.Runs);
            if(!inventory.Blueprints.TryGetValue(new BlueprintKey(order.Scope,order.BlueprintTypeId,order.InstanceId),out var blueprint))throw new ArgumentException($"找不到物理蓝图实例 #{order.InstanceId}。");
            if(blueprint.HasUndeliveredJob)throw new ArgumentException($"蓝图 #{order.InstanceId} 仍有未交付任务。");
            if((blueprint.Quantity==-2 || blueprint.RunsRemaining>=0) && used[instance]>(blueprint.RunsRemaining??-1))
                throw new ArgumentException($"蓝图 #{order.InstanceId} 拷贝流程不足或未知。");
            if(blueprint.MaterialEfficiency is not int me)throw new ArgumentException($"{order.Scope} 蓝图 #{order.InstanceId} 缺少 ME。");
            if(!inventory.Recipes.TryGetValue(order.BlueprintTypeId,out var recipe))throw new ArgumentException($"主SDE缺少蓝图 #{order.BlueprintTypeId} 的配方。");
            var required=recipe.Materials.Select(m=>(m.TypeId,m.Name,Quantity:ManufacturingScheduler.MaterialQuantity(m.QuantityPerRun,order.Runs,me,order.MaterialFactor))).ToList();
            if(usePlannedOutput)
                foreach(var product in recipe.Products.Where(p=>p.Deterministic && p.QuantityPerRun>0))
                {
                    var key=(order.Scope,product.TypeId);
                    supply[key]=checked(supply.GetValueOrDefault(key)+checked(product.QuantityPerRun*order.Runs));
                    if(!inputs.TryGetValue(key,out var recipeInputs))inputs[key]=recipeInputs=[];
                    recipeInputs.UnionWith(required.Select(m=>m.TypeId));
                }
            foreach(var (type,name,quantity) in required)
            {
                var key=(order.Scope,type);
                if(!needs.TryGetValue(key,out var demand))needs[key]=demand=new Demand(name);
                demand.Needed=checked(demand.Needed+quantity);
            }
        }
        if(useStock)
            foreach(var (key,demand) in needs)
            {
                long available=inventory.StockByScope.TryGetValue(key.Scope,out var balances)?balances.GetValueOrDefault(key.TypeId):0;
                demand.Stock=Math.Min(demand.Needed,Math.Max(0,available));
            }
        while(inputs.Count>0)
        {
            var ready=inputs.Keys.Where(key=>!inputs[key].Any(typeId=>inputs.ContainsKey((key.Scope,typeId)))).ToArray();
            if(ready.Length==0)throw new InvalidOperationException("计划产出存在循环依赖，请调整工单或关闭计划抵扣。");
            foreach(var key in ready)
            {
                inputs.Remove(key);
                if(needs.TryGetValue(key,out var demand))demand.Planned=Math.Min(demand.Remaining,supply.GetValueOrDefault(key));
            }
        }
        var transfers=new List<ShoppingTransfer>();
        if(otherLocations is not null)
        {
            var sources=otherLocations.Where(location=>location.Quantity>0 && location.SiteId>0 && location.SiteId!=targetSite && needs.ContainsKey((location.Scope,location.TypeId)))
                .GroupBy(location=>(location.Scope,location.TypeId,location.SiteId))
                .Select(group=>new {Scope=group.Key.Scope,TypeId=group.Key.TypeId,SiteId=group.Key.SiteId,Available=checked(group.Sum(x=>x.Quantity))})
                .OrderByDescending(source=>source.Available).ThenBy(source=>source.SiteId).ToList();
            foreach(var source in sources)
            {
                var demand=needs[(source.Scope,source.TypeId)];
                long take=Math.Min(demand.Remaining,source.Available);
                if(take<=0)continue;
                demand.Incoming=checked(demand.Incoming+take);
                transfers.Add(new(source.Scope,demand.Name,source.TypeId,source.SiteId,targetSite!.Value,take));
            }
        }
        var materials=needs.GroupBy(pair=>pair.Key.TypeId)
            .Select(group=>new ShoppingMaterial(group.Key,group.First().Value.Name,checked(group.Sum(p=>p.Value.Needed)),checked(group.Sum(p=>p.Value.Stock)),checked(group.Sum(p=>p.Value.Planned)),checked(group.Sum(p=>p.Value.Incoming))))
            .OrderBy(row=>row.TypeId).ToList();
        return new(materials,transfers);
    }
}
