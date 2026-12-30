namespace Dealer.TQ;
public sealed class Factories() : Module("factories", "我的工厂", "02 工业")
{
    internal record Capacity(long 角色,int 批量生产,int 高级量产,int 总线数,int 生产中,int 暂停,int 待交付,int 空闲);
    internal static string FacilityCheck(Structure row,DateTimeOffset now)
    {
        if(row.State is "armor_reinforce" or "hull_reinforce")return "暂停 · 增强中";
        if(row.State is "unanchored" or "anchoring" or "onlining_vulnerable" or "deploy_vulnerable" or "fitting_invulnerable" || row.UnanchorsAt!=null)return "暂停 · 部署或拆除中";
        if(row.FuelExpires<=now)return "暂停 · 燃料到期";
        var services=row.Services??[];
        var manufacturing=services.Where(x=>string.Equals(x.Name,"Manufacturing",StringComparison.OrdinalIgnoreCase)).ToArray();
        if(manufacturing.Any(x=>x.State=="online"))return "制造服务在线";
        if(manufacturing.Length>0 && manufacturing.All(x=>x.State is "cleanup" or "offline") ||
            services.Length>0 && services.All(x=>x.State is "cleanup" or "offline"))return "暂停 · 服务离线";
        return "制造状态待核实";
    }
    internal static string Rigs(Catalog db,long id,IEnumerable<Asset> assets)
    {
        var fitted=assets.Where(a=>a.LocationId==id && id>0 && a.Quantity==1 && a.LocationFlag is "RigSlot0" or "RigSlot1" or "RigSlot2")
            .DistinctBy(x=>x.ItemId).OrderBy(a=>a.LocationFlag).Select(a=>db.Name(a.TypeId)).ToArray();
        return fitted.Length==0?"未见安装记录":string.Join(" · ",fitted);
    }
    internal static decimal RigDiscount(decimal hull,decimal rig)
    {
        var result=100-(100-hull)*(100-rig)/100;
        if(result is <0 or >99)throw new ArgumentException("请核对总减免");
        return result;
    }
    internal static decimal? InstallEstimate(Catalog db,Structure row,decimal? index,decimal? value,decimal? fee,DateTimeOffset now)
    {
        if(value is not >0 || fee is not (>=0 and <=100) || index is not (>=0 and <=1) || FacilityCheck(row,now)!="制造服务在线")return null;
        if(FactoryProfile.Hull(db,row.TypeId)==null)return null;
        var profile=FactoryProfile.Default with {HullType=row.TypeId,附加费百分比=fee.Value};
        return value*profile.InstallationRate(db,index);
    }
    record Facility(string 建筑,string 星系,string 类型,string 制造检查,decimal? 制造指数百分比,decimal? 安装费试算,string 服务,string 已安装改装件,string 状态,DateTime? 燃料至UTC,DateTime? 拆除UTC,long 编号);
    public override Desk Create(Context c)
    {
        var d = new Desk(c, this, "指数来自欧服 ESI。选工程复合体可带入基础制造加成。改装件及附加费请按实际填写。制造方案可以在生产规划、选品中选用。");
        string[] activities = ["manufacturing", "reaction", "invention", "copying", "researching_material_efficiency", "researching_time_efficiency"];
        string[] labels = ["制造", "反应", "发明", "拷贝", "材料研究", "时间研究"];
        var name = Field("", 140);
        var sys = Field("吉他", 112);
        var kind = Pick(labels, 120);
        var material = Field("0", 64);
        var speed = Field("0", 64);
        var fees = Field("0", 64);
        var slots = Field("1", 52);
        var hulls=new[]{0,35825,35826,35827};
        var hull=Pick(hulls.Select(k=>k==0?"手动 / NPC 站":c.Db.Name(k)),146);
        var hint=Small("手动填写总减免和附加费");
        void ApplyHull()
        {
            if(hull.SelectedIndex<0)return;
            int type=hulls[hull.SelectedIndex];
            if(kind.SelectedIndex!=0 || FactoryProfile.Hull(c.Db,type) is not {} b)
            {
                if(type==0)material.Text=speed.Text="0";
                hint.Text="手动填写总减免和附加费";
                return;
            }
            material.Text=b.Material.ToString("0.##",CultureInfo.InvariantCulture);
            speed.Text=b.Time.ToString("0.##",CultureInfo.InvariantCulture);
            hint.Text=$"建筑基础 · 材料 −{b.Material:0.##}% · 时间 −{b.Time:0.##}% · 指数 ×{b.Cost:0.##}，不减附加费";
        }
        hull.SelectionChanged+=(_,_)=>ApplyHull();
        var plans = c.List<FactoryProfile>("factories");
        var grid = Table();
        var rates = Table();
        var lookup = Field("", 140);
        IndustryIndex[] data = [];
        void Refresh()
        {
            grid.Show(plans);
            var key = lookup.Text.Trim();
            var task = activities[kind.SelectedIndex];
            rates.Show(data.Where(x => c.Db.Systems.TryGetValue(x.SolarSystemId, out var s) && (key.Length == 0 || s.Name.Contains(key) || s.En.Contains(key, StringComparison.OrdinalIgnoreCase) || x.SolarSystemId.ToString() == key)).Select(x => new { 星系ID = x.SolarSystemId, 星系 = c.Db.Systems[x.SolarSystemId].Name, 安全等级 = c.Db.Systems[x.SolarSystemId].Security, 工序 = kind.SelectedItem, 指数百分比 = x.Rate(task) * 100 }).OrderBy(x => x.指数百分比 ?? decimal.MaxValue));
        }

        void Save()
        {
            var s = c.Db.SystemOf(sys.Text) ?? throw new ArgumentException("请填写星系全名或编号");
            if (string.IsNullOrWhiteSpace(name.Text) || name.Text.Trim().Length > 64)
                throw new ArgumentException("方案名称为 1 至 64 个字");
            var row = new FactoryProfile(name.Text.Trim(), s.Id, s.Name, activities[kind.SelectedIndex], Num(material, 0, 99), Num(speed, 0, 99), Num(fees, 0, 100), (int)CountOf(slots, 1, 256)){HullType=kind.SelectedIndex==0?hulls[Math.Max(0,hull.SelectedIndex)]:0};
            int i = plans.FindIndex(x => x.名称 == row.名称);
            if (i < 0)
                plans.Add(row);
            else
                plans[i] = row;
            Refresh();
            d.Say("已保存，同名方案更新，已生成的工单不变。");
        }

        grid.MouseDoubleClick += (_, _) =>
        {
            if (grid.SelectedItem is FactoryProfile x)
            {
                name.Text = x.名称;
                sys.Text = x.星系;
                kind.SelectedIndex=Array.IndexOf(activities,x.工序);
                hull.SelectedIndex=Math.Max(0,Array.IndexOf(hulls,x.HullType));
                material.Text = x.材料减免百分比.ToString(CultureInfo.InvariantCulture);
                speed.Text = x.时间减免百分比.ToString(CultureInfo.InvariantCulture);
                fees.Text = x.附加费百分比.ToString(CultureInfo.InvariantCulture);
                slots.Text = x.产线.ToString();

            }
        };
        kind.SelectionChanged += (_, _) =>{
            if(hull.SelectedIndex>0){material.Text="0";speed.Text="0";}
            hull.SelectedIndex=0;hull.IsEnabled=kind.SelectedIndex==0;Refresh();
        };
        d.Tool("军团设施",()=>{
            var facilities=Table();
            var filter=Field("",145,"过滤名称或星系");
            var value=Field("",110,"总 EIV");var charge=Field("",66,"手填有效附加费");
            decimal? estimate=null,percent=null;
            Structure[] items=[];
            ILookup<long,Asset>? assets=null;
            void ListFacilities(){
                var q=filter.Text.Trim();
                facilities.Show(items.Select(x=>new Facility(x.Name??x.StructureId.ToString(),c.Db.Systems.GetValueOrDefault(x.SystemId)?.Name??x.SystemId.ToString(),
                    c.Db.Name(x.TypeId),FacilityCheck(x,DateTimeOffset.UtcNow),data.FirstOrDefault(d=>d.SolarSystemId==x.SystemId)?.Rate("manufacturing")*100,InstallEstimate(c.Db,x,data.FirstOrDefault(r=>r.SolarSystemId==x.SystemId)?.Rate("manufacturing"),estimate,percent,DateTimeOffset.UtcNow),x.ServiceSummary,assets==null?"未读取":Rigs(c.Db,x.StructureId,assets[x.StructureId]),x.State,x.FuelExpires?.UtcDateTime,x.UnanchorsAt?.UtcDateTime,x.StructureId))
                    .Where(x=>q=="" || (x.建筑+" "+x.星系+" "+x.类型+" "+x.服务).Contains(q,StringComparison.OrdinalIgnoreCase)));
            }
            filter.TextChanged+=(_,_)=>ListFacilities();
            value.TextChanged+=(_,_)=>{estimate=null;ListFacilities();};charge.TextChanged+=(_,_)=>{percent=null;ListFacilities();};
            return Stack(facilities,Bar(d.Go("读取军团设施",async ct=>{
                items=[];assets=null;ListFacilities();
                var data=await Reports.Structures(c,ct);ct.ThrowIfCancellationRequested();
                items=data.OrderByDescending(x=>FactoryProfile.Hull(c.Db,x.TypeId)!=null).ThenBy(x=>x.Name).ToArray();
                ListFacilities();
            },true),d.Go("比较制造指数",async ct=>{
                if(items.Length==0)throw new ArgumentException("请先读取军团设施");
                data=await IndustryIndex.Read(c,ct);ct.ThrowIfCancellationRequested();
                ListFacilities();Refresh();
            }),d.Go("读取已安装改装件",async ct=>{
                if(items.Length==0)throw new ArgumentException("请先读取军团设施");
                assets=null;ListFacilities();
                var inventory=await Reports.Inventory(c,ct);ct.ThrowIfCancellationRequested();
                assets=inventory.Where(a=>a.LocationFlag is "RigSlot0" or "RigSlot1" or "RigSlot2").ToLookup(a=>a.LocationId);
                ListFacilities();
                d.Say("仅显示本军团资产中明确安装在改装槽的记录。无记录时无法确定是否安装。");
            }),filter,d.Do("带入制造参数",()=>{
                var key=(facilities.SelectedItem as Facility)?.编号;
                var row=items.SingleOrDefault(x=>x.StructureId==key)??throw new ArgumentException("请选择建筑");
                var state=FacilityCheck(row,DateTimeOffset.UtcNow);
                if(state.StartsWith("暂停"))throw new ArgumentException(state+"，请核实后再选择");
                if(!c.Db.Systems.ContainsKey(row.SystemId))throw new ArgumentException("星系资料不完整");
                kind.SelectedIndex=0;sys.Text=row.SystemId.ToString();name.Text=row.Name??row.StructureId.ToString();
                fees.Text="0";hull.SelectedIndex=Math.Max(0,Array.IndexOf(hulls,row.TypeId));ApplyHull();
                d.CloseSheet();d.Say("已带入建筑本体参数。请核实制造服务、权限、改装件和费率。");
            })),Bar("估算物品价值 EIV",value,"统一附加费 %",charge,d.Do("试算安装费",()=>{
                if(data.Length==0)throw new ArgumentException("请先比较制造指数");
                var v=Num(value,0.01m);percent=Num(charge,0,100);estimate=v;ListFacilities();
            }),d.Do("复制设施对照",()=>d.Copy(Reports.SerializeRows(facilities.Items)))),
                Small("仅当前军团。试算使用同一手填费率和总 EIV，仅计有指数且制造服务在线的已知工程复合体。不含未知加成，不覆盖保存的费率。"));
        });
        d.Tool("设施与试排",()=>{
            var id=Field("",164); var type=Field("",152);var runs=Field("1",64);
            var level=Field("0",46);var duration=Field("",80);var report=Table();
            return Stack(report,Bar("建筑 ID",id,d.Go("核验建筑",async t=>{
                var structure=await c.Api.Read<JsonElement>($"universe/structures/{CountOf(id,1,long.MaxValue)}",t,c.Active,"esi-universe.read_structures.v1");
                var x=structure.Data;
                var system=x.GetProperty("solar_system_id").GetInt32();
                if(!c.Db.Systems.TryGetValue(system,out var here))throw new ArgumentException("未知星系");
                sys.Text=system.ToString();name.Text=x.GetProperty("name").GetString();
                var key=x.TryGetProperty("type_id",out var structureType)?structureType.GetInt32():0;
                hull.SelectedIndex=kind.SelectedIndex==0?Math.Max(0,Array.IndexOf(hulls,key)):0;
                if(hull.SelectedIndex>0)ApplyHull();
                else { material.Text=speed.Text="0"; }
                fees.Text="0";
                d.Say($"{here.Name} · {c.Db.Name(key)} · "+(hull.SelectedIndex>0?"已带入基础制造加成":"无可确认加成，已清零")+"，请核实改装件并填写附加费。");
            }),d.Go("可用制造线",async t=>{
                var n=(await IndustryPlan.ReadCrew(c,c.Active,false,t)).空闲;
                if(n<1)throw new ArgumentException("没有空闲制造线");
                slots.Text=n.ToString();kind.SelectedIndex=0;
            })),Bar("产物 / 蓝图",type,"流程",runs,"当前研究等级",level,"手填每流程秒",duration,d.Do("工序试排",()=>{
                var item=Resolve(c.Db,type);
                var r=kind.SelectedIndex==1?c.Db.Reactions.GetValueOrDefault(item.Id):c.Db.Manufacturing.GetValueOrDefault(item.Id);
                var bp=r?.Id??item.Id;
                if(kind.SelectedIndex>=4 && duration.Text.Trim()==""){
                    int start=(int)CountOf(level,0,9),steps=(int)CountOf(runs,1,10-start);
                    var first=(kind.SelectedIndex==4?c.Db.ResearchME:c.Db.ResearchTE).GetValueOrDefault(bp);
                    if(first<=0||c.ResearchSeconds==null)throw new ArgumentException("缺少研究时间，请核对蓝图或手填每流程秒");
                    decimal hours=0,discount=1-Percent(speed);
                    var rows=Enumerable.Range(start+1,steps).Select(i=>{var t=c.ResearchSeconds(first,i)*discount/3600;hours+=t;return new{工序=kind.Text,等级=i,效率百分比=i*(kind.SelectedIndex==4?1:2),本级小时=t,累计小时=hours};}).ToList();
                    report.Show(rows);return;
                }
                var seconds=duration.Text.Trim()!=""?Num(duration,1):kind.SelectedIndex switch {0 or 1=>r?.Seconds??0,2=>c.Db.Inventions.GetValueOrDefault(bp)?.Seconds??0,3=>c.Db.CopySeconds.GetValueOrDefault(bp),_=>0};
                if(seconds<=0)throw new ArgumentException("该工序请填游戏内当前等级每流程秒数");
                var n=kind.SelectedIndex>=4?CountOf(runs,1,10-CountOf(level,0,9)):CountOf(runs);int lanes=kind.SelectedIndex>=4?1:(int)Math.Min(n,CountOf(slots,1,256));
                var factor=1-Percent(speed);
                report.Show(Enumerable.Range(0,lanes).Select(i=>new{工序=kind.Text,产线=i+1,流程=n/lanes+(i<n%lanes?1:0),结束小时=(n/lanes+(i<n%lanes?1:0))*seconds*factor/3600}));
            },true)),Small("使用当前编辑的工序、产线和时间减免。研究按当前等级 0–9 起逐级串行，TE 每 2% 为一级。手填秒数会覆盖自动工时。"));
        });
        d.Tool("角色产线",()=>{
            var table=Table();
            var status=Small("按已登录角色读取制造技能及工单。空闲线不含待交付和暂停占用。");
            return Stack(table,status,Bar(d.Go("核对全部角色",async ct=>{
                table.ItemsSource=null;
                var (rows,skipped)=await IndustryPlan.Roster(c,false,ct);
                table.Show(rows.Select(x=>new Capacity(x.Id,x.Skills.GetValueOrDefault(3387),x.Skills.GetValueOrDefault(24625),
                    x.总线数,x.Active.Count(j=>j.ActivityId==1 && j.Status=="active"),x.Active.Count(j=>j.ActivityId==1 && j.Status=="paused"),
                    x.Active.Count(j=>j.ActivityId==1 && j.Status=="ready"),x.空闲)));
                status.Text=$"已读取 {rows.Count} 名 · 共 {rows.Sum(x=>x.空闲)} 条空闲制造线"+skipped;
            }),d.Do("带入所选空闲线",()=>{
                var n=table.SelectedItems.OfType<Capacity>().Sum(x=>x.空闲);
                if(n is <1 or >256)throw new ArgumentException("请选择合计 1 至 256 条空闲线");
                kind.SelectedIndex=0;slots.Text=n.ToString();d.CloseSheet();
            },true)));
        });
        d.Tool("改装件减免",()=>{
            var me=Field("0",84);var te=Field("0",84);
            return Stack(Small("填入本产品在当前安等下的有效改装件减免。每次均从建筑本体重新计算，不重复叠加。请按产品分开保存方案。"),
                Bar("材料 %",me,"时间 %",te,d.Do("合并到当前制造方案",()=>{
                    if(kind.SelectedIndex!=0 || FactoryProfile.Hull(c.Db,hulls[Math.Max(0,hull.SelectedIndex)]) is not {} b)
                        throw new ArgumentException("请先选择工程复合体及制造工序");
                    decimal m=RigDiscount(b.Material,Num(me,0,99)),t=RigDiscount(b.Time,Num(te,0,99));
                    material.Text=m.ToString(CultureInfo.InvariantCulture);speed.Text=t.ToString(CultureInfo.InvariantCulture);
                    d.CloseSheet();d.Say($"含改装件 · 材料 −{m}% · 时间 −{t}% · 请按适用产品另存");
                },true)));
        });
        d.Body(Split(Stack(grid, Label("我的方案 · 双击编辑", 15, "#134C96", true)), Stack(rates, Bar("筛选星系", lookup, d.Do("筛选", Refresh), d.Go("读取全服工业指数", async ct =>
        {
            data = await IndustryIndex.Read(c, ct);
            Refresh();
        }, true))), .48, true), Bar("名称", name, "星系", sys, "工序", kind, "产线", slots), Bar("制造设施",hull,hint), Bar("材料减免 %", material, "时间减免 %", speed, "附加费 %", fees, d.Do("保存同名方案", Save, true), d.Do("移除", () =>
        {
            if (grid.SelectedItem is FactoryProfile x)
                plans.Remove(x);
            Refresh();
        }), d.Do("复制方案", () => d.Copy(Reports.SerializeRows(plans)))));
        Refresh();
        return d;
    }
}
