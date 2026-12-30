namespace Dealer.TQ;
public sealed partial class IndustryPlan
{
    public record Print(long ItemId,int TypeId,int Quantity,int Runs,int MaterialEfficiency,int TimeEfficiency,long LocationId);
    public record Assignment(long PilotId, long BlueprintId, int Remaining) { public int Free {get;init;}=1; public decimal TimeFactor {get;init;}=1; }
    public record Operation(string 工序, int 批次, string 目标, long 流程, int 产线, decimal 起始小时, decimal 完工小时, long? 角色, long? 实物);
    public static List<Project> SplitCopies(Project project,Recipe recipe,IEnumerable<Print> candidates,HashSet<long> busy,long pilot,int free,int nextId,bool planShortage=false)
    {
        if(project.Sent!=null || project.Closed is {Length:>0} || project.Movements is {Length:>0} || project.ReplyTo!=null)throw new ArgumentException("派工批次需保留唯一批号，不能拆分。");
        if(project.已开工!=0 || project.已交付!=0 || free<1 || pilot<=0)throw new ArgumentException("已推进的批次不能自动拆分，或没有空闲线");
        long left=project.计划量;
        var items=candidates.Where(p=>p.TypeId==recipe.Id&&p.ItemId>0&&!busy.Contains(p.ItemId)&&p.Quantity==-2&&p.Runs>0&&p.MaterialEfficiency is >=0 and <=10 && p.TimeEfficiency is >=0 and <=20)
            .DistinctBy(x=>x.ItemId).OrderByDescending(p=>p.MaterialEfficiency).ThenByDescending(p=>p.TimeEfficiency).ThenByDescending(p=>p.Runs);
        var result=new List<Project>();
        foreach(var print in items)
        {
            long quantity=Math.Min(left,print.Runs*recipe.Amount);
            result.Add(project with {Id=result.Count==0?project.Id:nextId++,计划量=quantity,MissingPrint=false,ME=print.MaterialEfficiency,TE=print.TimeEfficiency,
                Claim=pilot,Assigned=new(pilot,print.ItemId,print.Runs){Free=free}});
            left-=quantity;
            if(left==0)break;
        }
        if(left>0 && planShortage)
            result.Add(project with {Id=result.Count==0?project.Id:nextId,计划量=left,Claim=null,Assigned=null,MissingPrint=true});
        else if(left>0)throw new ArgumentException($"仍缺 {(left+recipe.Amount-1)/recipe.Amount} 流程，请先安排补拷贝或发明。原批次未改动。");
        return result;
    }

    public static Dictionary<int,long> Receive(Dictionary<int,long> stock,Dictionary<int,long> need,Dictionary<int,long> received)
    {
        if(received.Count==0 || received.Any(k=>k.Value<1 || k.Value>need.GetValueOrDefault(k.Key)))
            throw new ArgumentException("到货清单含非采购物品或超出剩余缺口，请核对是否重复登记");
        var next=stock.ToDictionary();
        foreach(var (id,n) in received)next[id]=checked(next.GetValueOrDefault(id)+n);
        return next;
    }

    public static Project ClaimTask(Project p,long pilot,bool release)
    {
        if(p.待开工<=0)throw new ArgumentException("没有待开工的本机余量。");
        if(pilot<=0 || p.已开工>0 || p.已交付>=p.计划量)throw new ArgumentException("在制或已交付任务不能改派");
        var current=p.Assigned?.PilotId??p.Claim;
        if(release && current!=pilot)throw new ArgumentException("请由当前任务角色释放");
        if(!release && current!=null)throw new ArgumentException("任务已领取，请先释放");
        return release?p with {Claim=null,Assigned=null}:p with {Claim=pilot};
    }

    public static Project Deliver(Project p,long amount)
    {
        if(amount<1||p.已开工<amount||p.已交付+amount>p.计划量)throw new ArgumentException("交付量应在当前在制数量内");
        return p with {已开工=p.已开工-amount,已交付=p.已交付+amount};
    }

    public static string Progress(IEnumerable<Project> batch,bool ready=false)
    {
        var targets=batch.ToArray();
        if(targets.Any(x=>x.MissingPrint))return "待补蓝图";
        if(targets.All(x=>x.已交付==x.计划量))return "已交付";
        if(targets.Any(x=>x.外派中>0))return "外派中";
        if(targets.All(x=>x.已交付+x.已开工==x.计划量))return "待交付";
        return targets.Any(x=>x.已开工>0||x.已交付>0)?"生产中":ready?"材料齐备":"待采购";
    }

    public record Costs(decimal Tax,decimal Freight,decimal? Copy,decimal? Invention,decimal Blueprint);
    public record Draft(string Stock,string Factory,string Lines,int Market)
    {
        public string? Opened {get;init;}
        public FactoryProfile? Reaction {get;init;}
        public FactoryProfile? Site {get;init;}
    }
    public static decimal SkillMultiplier(Catalog db,Invention recipe,Dictionary<int,int> levels)
    {
        var required=db.InventSkills.GetValueOrDefault(recipe.From) ?? [];
        var method=required.Keys.Where(i=>i is 21790 or 21791 or 23087 or 23121 or 52308 or 55025).ToArray();
        if(required.Count!=3 || method.Length!=1 || required.Any(x=>levels.GetValueOrDefault(x.Key)<x.Value || levels[x.Key]>5))
            throw new ArgumentException("非常规配方或发明技能不足，无法自动带入。");
        return 1+required.Keys.Where(i=>i!=method[0]).Sum(i=>levels[i])/30m+levels[method[0]]/40m;
    }

    internal record Crew(long Id, Dictionary<int,int> Skills, Job[] Active, Print[] Prints)
    {
        public int 总线数=>1+Skills.GetValueOrDefault(3387)+Skills.GetValueOrDefault(24625);
        public int 空闲=>Math.Max(0,总线数-Active.Count(j=>j.ActivityId==1));
    }
    internal static async Task<Crew> ReadCrew(Context c,Pilot who,bool prints,CancellationToken ct)
    {
        var pilot=new Context(c.Db,c.Api,who);
        var levels=await Training.Levels(pilot,ct);
        var jobs=await Reports.Self<Job[]>(pilot,"industry/jobs","esi-industry.read_character_jobs.v1",ct);
        var active=jobs.Where(x=>x.Status is "active" or "paused" or "ready").DistinctBy(x=>x.JobId).ToArray();
        return new(who.Id,levels,active,prints?await c.Api.All<Print>($"characters/{who.Id}/blueprints",ct,who,"esi-characters.read_blueprints.v1"):[]);
    }
    internal static async Task<(List<Crew> Rows,string Skipped)> Roster(Context c,bool prints,CancellationToken ct)
    {
        var rows=new List<Crew>();var failed=new List<long>();
        foreach(var who in c.Members.DistinctBy(x=>x.Id))
        {
            try{rows.Add(await ReadCrew(c,who,prints,ct));}
            catch(Exception e) when(e is InvalidOperationException or System.Net.Http.HttpRequestException && !ct.IsCancellationRequested)
            { failed.Add(who.Id); }
        }
        ct.ThrowIfCancellationRequested();
        if(rows.Count==0)throw new ArgumentException("未读到角色，请核对登录、技能及工单授权"+(prints?"和蓝图权限":""));
        return (rows,failed.Count==0?"":" · 未读取 "+string.Join("、",failed));
    }
    internal record Choice(int 批次,string 目标,long 待开工,long? 角色,long? 蓝图实物,long? 地点,int? 空闲线,int? ME,int? TE,string 说明);
    internal static Dictionary<Choice,Project> Suggest(Context c,Project[] batch,List<Crew> crew,HashSet<int> inventions)
    {
        var taken=batch.SelectMany(Owners).ToArray();
        var used=crew.SelectMany(x=>x.Active).Select(x=>x.BlueprintId).Concat(taken.Select(x=>x.BlueprintId)).ToHashSet();
        var load=crew.ToDictionary(x=>x.Id,x=>taken.Count(t=>t.PilotId==x.Id));
        var result=new Dictionary<Choice,Project>();
        foreach(var p in batch)
        {
            void Skip(string why)=>result.Add(new(p.Id,p.名称,p.待开工,p.Claim,null,null,null,null,null,why),p);
            if(p.Assigned!=null || p.待开工<=0 || p.已开工>0 || p.Sent!=null || inventions.Contains(p.Id))
            { Skip("保留原安排"); continue; }
            if(!c.Db.Manufacturing.TryGetValue(p.Product,out var r)){ Skip("无制造配方"); continue; }
            var requirements=c.Db.BuildSkills.GetValueOrDefault(p.Product)??[];
            var qualified=crew.Where(x=>(p.Claim==null || p.Claim==x.Id) && x.空闲>0 && requirements.All(y=>x.Skills.GetValueOrDefault(y.Key)>=y.Value)).ToArray();
            if(qualified.Length==0){ Skip("核对领取人、技能和产线");continue; }
            var pick=qualified.Select(x=>(Worker:x,Bp:BestPrint(r,p.待开工,x.Prints,used))).Where(x=>x.Bp!=null)
                .OrderByDescending(x=>x.Bp!.MaterialEfficiency).ThenByDescending(x=>x.Bp!.TimeEfficiency)
                .ThenBy(x=>(decimal)load[x.Worker.Id]/x.Worker.空闲).ThenBy(x=>x.Worker.Id).FirstOrDefault();
            if(pick.Bp is not {} b){ Skip("缺整批蓝图，可单批拆分"); continue; }
            var a=pick.Worker;
            var factor=c.ManufacturingTime?.Invoke(a.Skills,requirements.Keys)??1;
            result.Add(new(p.Id,p.名称,p.待开工,a.Id,b.ItemId,b.LocationId,a.空闲,b.MaterialEfficiency,b.TimeEfficiency,b.Quantity==-2?"拷贝":"原图"),
                p with {Assigned=new(a.Id,b.ItemId,b.Runs){Free=a.空闲,TimeFactor=factor},Claim=a.Id,ME=b.MaterialEfficiency,TE=b.TimeEfficiency,MissingPrint=false});
            used.Add(b.ItemId);load[a.Id]++;
        }
        return result;
    }
    public static Print? BestPrint(Recipe r,long units,IEnumerable<Print> owned,HashSet<long> busy)
    {
        var runs=(units+r.Amount-1)/r.Amount;
        return owned.Where(p=>p.TypeId==r.Id && p.ItemId>0 && !busy.Contains(p.ItemId) &&
            (p.Quantity==-1 || p.Quantity==-2 && p.Runs>=runs) && p.MaterialEfficiency is >=0 and <=10 && p.TimeEfficiency is >=0 and <=20)
            .OrderByDescending(x=>x.MaterialEfficiency).ThenByDescending(x=>x.TimeEfficiency).ThenByDescending(x=>x.Quantity).FirstOrDefault();
    }

    public static Project[] MatchJobs(Catalog db,IEnumerable<Project> targets,IEnumerable<Job> work,long owner)
    {
        var active=work.Where(x=>x.InstallerId==owner && x.ActivityId==1 && x.Status is "active" or "paused" or "ready" && x.Runs>0)
            .DistinctBy(x=>x.JobId).ToList();
        return targets.Select(p=>{
            if(p.Assigned is not {} a || a.PilotId!=owner)return p;
            var r=db.Manufacturing[p.Product];
            var found=active.Where(x=>x.BlueprintId==a.BlueprintId && x.BlueprintTypeId==r.Id && x.ProductTypeId==p.Product).ToArray();
            if(found.Length==0)return p;
            foreach(var j in found)active.Remove(j);
            var units=found.Sum(j=>checked(r.Amount*j.Runs));
            // A partial job feed must not put issued inventory back into the schedule.
            if(units<p.已开工 && p.Movements?.Any(m=>m.动作=="成品开工")==true)return p;
            if(units>p.计划量-p.已交付-p.外派中)throw new ArgumentException(p.名称+" 匹配数量超目标，请手工核对");
            return p with {已开工=units};
        }).ToArray();
    }

    internal record Delivery(long 工单号,int 批次,string 产品,long 件数,long 安装人,long 蓝图实物,DateTime 结束UTC);
    internal static Delivery[] DeliveredJobs(Catalog db,Project[] batch,IEnumerable<Job> jobs,IEnumerable<long> known)
    {
        var used=known.ToHashSet();
        var matches=new List<Delivery>();
        foreach(var item in jobs.GroupBy(x=>x.JobId)){
            var job=item.First();
            if(job.JobId<=0 || !used.Add(job.JobId) || job.ActivityId!=1 || job.Status!="delivered" || job.Runs<1 ||
                job.BlueprintId<=0 || job.InstallerId<=0 || job.EndDate==default || job.EndDate>DateTimeOffset.UtcNow || item.Any(x=>x!=job))continue;
            var owners=batch.Where(p=>p.Assigned is {} a && a.PilotId==job.InstallerId && a.BlueprintId==job.BlueprintId &&
                p.Product==job.ProductTypeId && db.Manufacturing.GetValueOrDefault(p.Product)?.Id==job.BlueprintTypeId).ToArray();
            if(owners.Length!=1)continue;
            var p=owners[0];long units=checked(job.Runs*db.Manufacturing[p.Product].Amount);
            if(units<=p.已开工)matches.Add(new(job.JobId,p.Id,p.名称,units,job.InstallerId,job.BlueprintId,job.EndDate.UtcDateTime));
        }
        return matches.OrderByDescending(x=>x.结束UTC).ToArray();
    }
    internal static Project[] ConfirmJobs(Project[] batch,Delivery[] selected,IEnumerable<long> known)
    {
        var ids=known.ToHashSet();
        if(selected.Length==0 || selected.Any(x=>x.件数<1 || !ids.Add(x.工单号)))throw new ArgumentException("请选择未重复登记的工单");
        var next=batch.ToArray();
        foreach(var g in selected.GroupBy(x=>x.批次)){
            int i=Array.FindIndex(next,x=>x.Id==g.Key);
            if(i<0 || next[i].Assigned is not {} a || g.Any(x=>x.安装人!=a.PilotId || x.蓝图实物!=a.BlueprintId))throw new ArgumentException("工单对应的批次或蓝图已经变更");
            next[i]=Deliver(next[i],g.Sum(x=>x.件数));
        }
        return next;
    }
    public record Movement(string 时间UTC,string 动作,int 产物,long 数量,Dictionary<int,long> 领用)
    {
        public decimal? 实付 {get;init;}
    }
    internal static decimal? Recorded(Project p)=>p.Movements is {Length:>0} rows ? rows.Aggregate((decimal?)0,(total,row)=>total+row.实付) : null;
    internal static Project FillPaid(Project p,int row,decimal amount)
    {
        if(p.Movements is not {} lines || row<0 || row>=lines.Length || lines[row].实付!=null || amount is <0 or >1000000000000000m)
            throw new ArgumentException("请选一条未记实付的记录并核对金额");
        var next=lines.ToArray();next[row]=next[row] with {实付=amount};
        return p with {Movements=next};
    }
    internal static decimal? Balance(Project p,decimal proceeds,decimal extra)
    {
        if(p.计划量<1 || p.已交付!=p.计划量 || p.外派中!=0 || p.已开工!=0 || proceeds<0 || extra<0)return null;
        var paid=p.Movements is {Length:>0}?Recorded(p):Orders(p).Sum(x=>x.Done)==p.已交付?0m:null;
        return proceeds-extra-paid-Payable(p);
    }
    internal static Dictionary<int,long> PickList(IEnumerable<PickStep> steps)=>steps.SelectMany(x=>x.领用)
        .GroupBy(x=>x.Key).ToDictionary(g=>g.Key,g=>g.Sum(x=>x.Value));
    internal static (Project[] Next,Dictionary<int,long> Stock) IssueSteps(Project[] batch,PickStep[] selected,Dictionary<int,long> stock,decimal? cost)
    {
        if(selected.Length==0 || selected.DistinctBy(x=>(x.批次,x.产物ID)).Count()!=selected.Length)
            throw new ArgumentException("请选择不重复的工序");
        if(selected.Length>1 && (cost.HasValue || selected.Any(x=>x.登记=="发明确认")))
            throw new ArgumentException("发明次数和单笔实付请逐项登记");
        if(cost is <0 or >1000000000000000m)throw new ArgumentException("请核对实付");
        if(PickList(selected).Any(x=>x.Value>stock.GetValueOrDefault(x.Key)))throw new ArgumentException("选中工序合计库存不足，未登记");
        var copy=batch.ToArray();
        foreach(var step in selected){
            int i=Array.FindIndex(copy,p=>p.Id==step.批次);
            if(i<0)throw new ArgumentException("批次已变更");
            (copy[i],stock)=Post(copy[i],step,stock);
            if(cost.HasValue){
                var log=copy[i].Movements!;
                log[^1]=log[^1] with {实付=cost};
            }
        }
        return (copy,stock);
    }
    internal record PickStep(int 批次,string 登记,string 产物,int 产物ID,long 数量,string 核对,Dictionary<int,long> 领用);
    internal static IEnumerable<PickStep> Steps(Catalog db,Project p,Result result,Invent? invention,long attempts)
    {
        if(p.待开工<=0)yield break;
        if(invention!=null){
            var recipe=db.Inventions[db.Manufacturing[p.Product].Id];
            var items=recipe.Inputs.ToDictionary(x=>x.Key,x=>checked(x.Value*attempts));
            if(invention.Id!=0)items[invention.Id]=checked(items.GetValueOrDefault(invention.Id)+attempts);
            long copies=Choices(db,p.Product,p.待开工,invention.Skill,[]).Single(x=>x.Id==invention.Id).所需蓝图;
            yield return new(p.Id,"发明确认",p.名称,p.Product,attempts,attempts<copies?$"须已取得 {copies} 张拷贝并填实际尝试数":"待核对",items);
        }
        foreach(var group in result.Jobs.Where(x=>x.批次==p.Id).GroupBy(x=>x.产物ID)){
            bool final=group.Key==p.Product;
            var inputs=result.Materials.Where(x=>x.批次==p.Id && x.用于==group.Key).ToArray();
            var reason=final && invention!=null?"先确认发明":inputs.Any(x=>x.自产>0 || x.计划产出抵扣>0)?"待子件入库":
                inputs.Any(x=>x.缺口>0)?"待到货":inputs.Length==0?"缺少材料明细":"待核对";
            yield return new(p.Id,final?"成品开工":group.First().工序+"入库",db.Name(group.Key),group.Key,
                final?p.待开工:group.Sum(x=>x.产出),reason,inputs.GroupBy(x=>x.ID).ToDictionary(g=>g.Key,g=>g.Sum(x=>x.需求)));
        }
    }
    internal static (Project Next,Dictionary<int,long> Stock) Post(Project p,PickStep step,Dictionary<int,long> stock)
    {
        if(step.批次!=p.Id || p.待开工<=0 || step.数量<1 || step.核对!="待核对" || step.领用.Count==0)
            throw new ArgumentException("当前工序尚未就绪，请检查缺料、前置工序和批次");
        var next=stock.ToDictionary();
        foreach(var (id,n) in step.领用){
            var left=next.GetValueOrDefault(id)-n;
            if(n<1 || left<0)throw new ArgumentException($"物品 {id} 库存不足，请重新核对");
            if(left==0)next.Remove(id);else next[id]=left;
        }
        if(step.登记=="成品开工"){
            if(step.数量!=p.待开工 || step.产物ID!=p.Product)throw new ArgumentException("目标或数量已变化，请重新试排");
            p=p with {已开工=checked(p.已开工+step.数量)};
        }
        else if(step.登记!="发明确认")next[step.产物ID]=checked(next.GetValueOrDefault(step.产物ID)+step.数量);
        return (p with {Movements=[..p.Movements??[],new(Ui.Utc(DateTimeOffset.UtcNow),step.登记,step.产物ID,step.数量,step.领用)]},next);
    }

    public record Ticket(Guid Key,long Quantity,long Done=0,decimal? UnitPrice=null)
    {
        public decimal? Due=>Done==0?0:UnitPrice*Done;
    }
    internal static Project CloseOrder(Project p)
    {
        if(p.Sent is not {} order)throw new ArgumentException("没有外派单");
        return p with {Sent=null,Closed=[..p.Closed??[],order]};
    }
    internal static IEnumerable<Ticket> Orders(Project p)=>p.Sent==null?p.Closed??[]:(p.Closed??[]).Append(p.Sent);
    internal static decimal? Payable(Project p)=>Orders(p).Aggregate((decimal?)0,(sum,x)=>sum+x.Due);
    internal record Receipt(Guid Key,int Product,long Quantity,long Delivered);

    internal static Project Issue(Project p,long? quantity=null,decimal? price=null,long perRun=1)
    {
        var count=quantity??p.待开工;
        if(count<1 || count>p.待开工 || perRun<1 || count%perRun!=0 || (p.待开工-count)%perRun!=0)
            throw new ArgumentException($"外派与留厂数量都须符合每流程 {perRun} 件，当前待开工 {p.待开工} 件");
        if(price is <0 or >1000000000000m)throw new ArgumentException("请核对外派单价");
        if(p.Claim!=null && p.已开工==0)throw new ArgumentException("任务已在本机领取，请先释放");
        if(p.Sent!=null || p.ReplyTo!=null)throw new ArgumentException("仅可派出未绑定派工单的待开工批次");
        return p with {Sent=new(Guid.NewGuid(),count,UnitPrice:price)};
    }

    internal static string ReturnLink(Project p)
    {
        if(p.ReplyTo is not Guid key || p.已交付<1 || p.已交付>p.计划量)
            throw new ArgumentException("从派工链接导入并登记交付后才能生成回执");
        return ExchangeFile.Link("receipt",JsonSerializer.Serialize(new Receipt(key,p.Product,p.计划量,p.已交付)));
    }

    internal static Project Accept(Project p,string link)
    {
        if(link.Length>2048 || !link.Trim().StartsWith("evedealer://receipt/v1#",StringComparison.Ordinal))
            throw new ArgumentException("请粘贴交付回执链接");
        var r=JsonSerializer.Deserialize<Receipt>(ExchangeFile.Unwrap("receipt",link));
        if(p.Sent is not {} order || r==null || r.Key!=order.Key || r.Product!=p.Product || r.Quantity!=order.Quantity ||
            r.Delivered<=order.Done || r.Delivered>order.Quantity)
            throw new ArgumentException("回执与任务不符、重复、未增加或项目较旧，请核对累计交付");
        long add=r.Delivered-order.Done;
        if(add>p.计划量-p.已开工-p.已交付)throw new ArgumentException("超出待开工数量，请核对本机进度");
        return p with {已交付=p.已交付+add,Sent=order with {Done=r.Delivered}};
    }

    internal static Campaign Dispatch(Project p,IEnumerable<KeyValuePair<int,Invent>> choices)
    {
        var remaining=p.Sent?.Quantity??(p.计划量-p.已开工-p.已交付);
        if(remaining<1)throw new ArgumentException("本批次没有待开工数量");
        var order=p with {计划量=remaining};
        var clean=Shared(new Campaign($"派工 {p.Id} · {p.名称} × {remaining}",[order],[],1,FactoryProfile.Default,"")
        {Inventions=choices.Where(x=>x.Key==p.Id).ToArray()});
        return clean with {Targets=[clean.Targets.Single() with {ReplyTo=p.Sent?.Key}]};
    }

    public static Campaign Shared(Campaign p) => p with
    {
        Stock=[], Expenses=null, 状态="待采购",Inventions=p.Inventions.Select(pair=>KeyValuePair.Create(pair.Key,pair.Value with {材料成本=null})).ToArray(), Targets=p.Targets.Select(x=>x with {已开工=0,已交付=0,Sent=null,Closed=null,Movements=null,ReplyTo=null,Claim=null,Assigned=null,Components=x.Components.ToDictionary(k=>k.Key,k=>k.Value with {Assigned=null})}).ToArray()
    };

    public static Campaign Import(Catalog db,string json)
    {
        json=ExchangeFile.Unwrap("plan",json);
        if(json.Length>200000)throw new ArgumentException("方案文本过长");
        var p=JsonSerializer.Deserialize<Campaign>(json) ?? throw new ArgumentException("方案为空");
        if(p.Targets==null || p.Targets.Length is 0 or >100 || p.Targets.Any(x=>x==null) || p.Targets.Select(x=>x.Id).Distinct().Count()!=p.Targets.Length ||
            p.Targets.Any(x=>x.Id<=0 || x.ReplyTo is Guid key && (p.Targets.Length!=1 || key==Guid.Empty) || x.计划量 is <1 or >1000000000000 || x.ME is <0 or >10 || x.TE is <0 or >20 ||
                !db.Manufacturing.ContainsKey(x.Product) || x.Components==null || x.Components.Count>500 ||
                x.Components.Any(k=>!db.Manufacturing.ContainsKey(k.Key) || k.Value is null or {ME:<0 or >10} or {TE:<0 or >20}) || x.外购==null || x.外购.Any(k=>!db.Items.ContainsKey(k))) ||
            p.Slots is <1 or >256 || string.IsNullOrWhiteSpace(p.名称) || p.名称.Length>100 || p.Factory==null ||
            p.Factory.工序!="manufacturing" || p.Factory.HullType!=0 && FactoryProfile.Hull(db,p.Factory.HullType)==null || p.Factory.附加费百分比 is <0 or >100 || p.Factory.时间减免百分比 is <0 or >=100 ||
            p.Factory.材料减免百分比 is <0 or >=100 || p.Factory.产线 is <1 or >256 || p.Inventions==null || p.Inventions.Length>p.Targets.Length ||
            p.Inventions.Any(i=>i.Value==null || !p.Targets.Any(x=>x.Id==i.Key)) || p.Inventions.DistinctBy(i=>i.Key).Count()!=p.Inventions.Length)
            throw new ArgumentException("请检查方案、数量和工厂参数");
        if(p.Process is {} machine && (machine.工序!="reaction" || machine.HullType!=0 || machine.产线 is <1 or >256 ||
           machine.材料减免百分比 is <0 or >=100 || machine.时间减免百分比 is <0 or >=100 || machine.附加费百分比 is <0 or >100))
            throw new ArgumentException("反应设施参数不合法");
        var clean=Shared(p);
        var inventions=clean.Inventions.Select(pair=>{
            var target=clean.Targets.Single(t=>t.Id==pair.Key);
            var inv=Choices(db,target.Product,target.计划量,pair.Value.Skill,[]).Single(x=>x.Id==pair.Value.Id && x.ME==target.ME && x.TE==target.TE);
            return KeyValuePair.Create(target.Id,inv);
        }).ToArray();
        return clean with {Targets=clean.Targets.Select(x=>x with {名称=db.Name(x.Product),ReplyTo=p.Targets.Length==1?p.Targets[0].ReplyTo:null}).ToArray(), Inventions=inventions};
    }
}
