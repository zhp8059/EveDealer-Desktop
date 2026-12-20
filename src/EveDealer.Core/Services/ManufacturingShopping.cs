namespace EveDealer.Core.Services;

public sealed record ShoppingOrder(string Scope,long InstanceId,int BlueprintTypeId,int Runs,decimal MaterialFactor=1m);
public sealed record ShoppingMaterial(int TypeId,string Name,long Needed,long Stock,long Planned,long Incoming=0)
{
    public long Buy=>Needed-Stock-Planned-Incoming;
}

public static class ManufacturingShoppingCalculator
{
    sealed class Demand(string name) { public string Name=name;public long Needed;public long Stock;public long Planned;public long Remaining=>Needed-Stock-Planned; }

    public static List<ShoppingMaterial> Calculate(ScheduleSnapshot inventory,IReadOnlyList<ShoppingOrder> orders,bool useStock=false,bool usePlannedOutput=false)
    {
        ArgumentNullException.ThrowIfNull(inventory);ArgumentNullException.ThrowIfNull(orders);
        var needs=new Dictionary<(string Scope,int TypeId),Demand>();
        var supply=new Dictionary<(string Scope,int TypeId),long>();
        var inputs=new Dictionary<(string Scope,int TypeId),HashSet<int>>();
        var seen=new HashSet<(string Scope,long InstanceId)>();
        foreach(var order in orders)
        {
            if(!seen.Add((order.Scope,order.InstanceId)))throw new ArgumentException("同一蓝图实例请合并流程后计算。");
            if(!inventory.Blueprints.TryGetValue(new BlueprintKey(order.Scope,order.BlueprintTypeId,order.InstanceId),out var blueprint))throw new ArgumentException($"找不到物理蓝图实例 #{order.InstanceId}。");
            if(blueprint.MaterialEfficiency is not int me)throw new ArgumentException($"{order.Scope} 蓝图 #{order.InstanceId} 缺少 ME。");
            if(!inventory.Recipes.TryGetValue(order.BlueprintTypeId,out var recipe))throw new ArgumentException($"主SDE缺少蓝图 #{order.BlueprintTypeId} 的配方。");
            var required=recipe.Materials.Select(m=>(m.TypeId,m.Name,Quantity:ManufacturingScheduler.MaterialQuantity(m.QuantityPerRun,order.Runs,me,order.MaterialFactor))).ToList();
            if(usePlannedOutput)
                foreach(var product in recipe.Products.Where(p=>p.Deterministic && p.QuantityPerRun>0))
                {
                    var key=(order.Scope,product.TypeId);
                    supply[key]=checked(supply.GetValueOrDefault(key)+checked(product.QuantityPerRun*order.Runs));
                    if(!inputs.TryGetValue(key,out var materials))inputs[key]=materials=[];
                    materials.UnionWith(required.Select(m=>m.TypeId));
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
        return needs.GroupBy(pair=>pair.Value).Select(group=>group.First()).GroupBy(pair=>pair.Key.TypeId)
            .Select(group=>new ShoppingMaterial(group.Key,group.First().Value.Name,checked(group.Sum(p=>p.Value.Needed)),checked(group.Sum(p=>p.Value.Stock)),checked(group.Sum(p=>p.Value.Planned)),0))
            .OrderBy(row=>row.TypeId).ToList();
    }
}
