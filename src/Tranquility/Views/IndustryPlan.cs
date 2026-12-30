namespace Dealer.TQ;
public sealed partial class IndustryPlan
{
    public record Invent(int Id, string 解码器, int ME, int TE, int 每张流程, long 所需蓝图, decimal 概率百分比, long 预期尝试, decimal 小时, decimal? 材料成本)
    {
        public int Product { get; init; }
        public decimal Skill { get; init; }
    }

    public static Invent[] Choices(Catalog db, int product, long quantity, decimal skill, Dictionary<int, decimal?> prices)
    {
        if (quantity < 1 || skill <= 0 || skill > 5)
            throw new ArgumentException("检查产量和发明技能倍率");
        var b = db.Manufacturing[product];
        if (!db.Inventions.TryGetValue(b.Id, out var invention))
            return[];
        long demand = (quantity + b.Amount - 1) / b.Amount;
        var material = Processing.Sum(invention.Inputs, prices);
        return db.Attributes.Where(x => db.Items[x.Key].Group == 1304 && db.Items[x.Key].Listed && x.Value.ContainsKey(1112)).Select(x => x.Key).Order().Prepend(0).Select(id =>
        {
            var a = db.Attributes.GetValueOrDefault(id) ?? [];
            int runs = invention.Runs + (int)a.GetValueOrDefault(1124);
            var prob = Math.Min(1, invention.Probability * skill * a.GetValueOrDefault(1112, 1));
            if (prob <= 0 || runs <= 0)
                throw new InvalidOperationException("发明数据无效");
            var needed = (demand + runs - 1) / runs;
            var attempts = (long)Math.Ceiling(needed / prob);
            return new Invent(id, id == 0 ? "不用解码器" : db.Name(id), 2 + (int)a.GetValueOrDefault(1113), 4 + (int)a.GetValueOrDefault(1114), runs, needed, prob * 100, attempts, invention.Seconds * (decimal)attempts / 3600, attempts * (material + (id == 0 ? 0 : prices.GetValueOrDefault(id))))
            {
                Product = product,
                Skill = skill
            };
        }).ToArray();
    }

    public record Work(int Batch, string 产品, long 计划, int ME, int TE, string 阶段);
    public record Campaign(string 名称, Project[] Targets, Dictionary<int, long> Stock, int Slots, FactoryProfile Factory, string 建立时间)
    {
        public KeyValuePair<int, Invent>[] Inventions { get; init; } = [];
        public string 状态 { get; set; } = "待采购";
        public FactoryProfile? Process {get;init;}
        public Costs? Expenses {get;init;}

        public override string ToString() => 名称 + "   ·   " + 状态;
    }

    public override Desk Create(Context c)
    {
        var db = c.Db;
        var d = new Desk(c, this, "本地生产项目，支持规划、库存分配、采购和执行记录。集成版按角色在本机保存，不向游戏提交作业。");
        var projects = c.List<Project>("production");
        var saved = c.List<Campaign>("industry-presets");
        var plans = c.List<Campaign>("industry-execution");
        var choices = c.List<KeyValuePair<int, Invent>>("industry-decryptors");
        var view = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var actions = Bar();
        var target = Field("裂谷级", 144);
        var lots = Field("1", 52);
        var lines = Field("1", 46);
        var me = Field("0", 41);
        var te = Field("0", 41);
        var make = Check("组件自产", true);
        var stock = Lines("", 154);
        var locked = Field("", 155, "固定外购物品，用逗号分隔");
        var site = Pick(FactoryProfile.Manufacturing(c).ToArray(), 136);
        var trade = Pick(Hub.All, 142, c.HomeIndex);
        var tasks = Sheet();
        var jobs = Table();
        var needs = Table();
        var changes = Table();
        var purchase = Sheet();
        var flowTree = new TreeView
        {
            BorderThickness = new(0)
        };
        var estimate = Col();
        var warnings = Col();
        var status = Small("");
        var chain=Pick(new object[]{"外购反应材料"},153);
        Result? last = null;
        Campaign? opened=null;
        var completed=c.List<long>("confirmed-production-jobs");
        var confirmations=c.List<long>("pending-delivery-confirmations");
        var stage=Table();
        void Record()
        {
            var batch=tasks.SelectedItem as Project??throw new ArgumentException("先选择要登记的批次");
            if(batch.MissingPrint)throw new ArgumentException("待补蓝图，确认取得后才能登记开工");
            var started=Field(batch.已开工.ToString(),95);var delivered=Field(batch.已交付.ToString(),95);
            var recent=Table();
            void Commit(Project next)
            {
                var i=projects.IndexOf(batch);
                if(i<0||next.已交付+next.已开工+next.外派中>next.计划量 || next.已交付<Orders(next).Sum(x=>x.Done))throw new ArgumentException("在制与交付超出目标、交付低于外派验收或批次已更新");
                projects[i]=next;Invalidate();d.CloseSheet();tasks.SelectedItem=next;
                d.Say($"已在本地登记，当前状态 {Progress(projects)}，请重新试排并更新项目或转为生产项目保存。");
            }
            d.Drawer("生产登记 · "+batch.名称,Stack(recent,Bar("在制",started,"已交付",delivered,d.Do("登记进度",()=>Commit(batch with {已开工=CountOf(started,0),已交付=CountOf(delivered,0)}),true)),
                Bar(d.Do("在制全部转交付",()=>Commit(Deliver(batch,batch.已开工))),d.Go("核对已交付工单",async ct=>{
                    var assigned=batch.Assigned??throw new ArgumentException("此批次需要先指派蓝图实物");
                    var member=c.Members.SingleOrDefault(x=>x.Id==assigned.PilotId)??throw new ArgumentException("请重新绑定角色");
                    var query=await Reports.Self<Job[]>(new(db,c.Api,member),"industry/jobs?include_completed=true","esi-industry.read_character_jobs.v1",ct);
                    recent.Show(query.Where(x=>x.ActivityId==1&&x.Status=="delivered"&&x.InstallerId==assigned.PilotId&&x.BlueprintId==assigned.BlueprintId&&x.ProductTypeId==batch.Product&&x.BlueprintTypeId==db.Manufacturing[batch.Product].Id&&!(completed.Contains(x.JobId)||confirmations.Contains(x.JobId))).DistinctBy(x=>x.JobId));
                }),d.Do("确认所选交付",()=>{
                    if(recent.SelectedItem is not Job j||(completed.Contains(j.JobId)||confirmations.Contains(j.JobId))||j.Runs<1)throw new ArgumentException("请选择未登记的工单");
                    long n=j.Runs*db.Manufacturing[batch.Product].Amount;
                    var next=batch with {已开工=Math.Max(0,batch.已开工-n),已交付=batch.已交付+n};
                    Commit(next);confirmations.Add(j.JobId);
                })),Small("请核对工单号与日期，避免把旧批次归到本项目。同步只读取，保存生产项目后按工单号去重。")),940);
        }

        void UpdateOpened()
        {
            if(opened==null || !plans.Contains(opened) || last==null)throw new ArgumentException("请打开现有生产项目并重新试排");
            var updated=opened with {Stock=Stock(),Factory=Factory(),Slots=(int)CountOf(lines,1,256),Targets=projects.ToArray(),Inventions=choices.ToArray(),状态=Progress(projects,last.Buy.Count==0),Process=chain.SelectedItem as FactoryProfile,Expenses=Fees()};
            plans[plans.IndexOf(opened)]=updated;opened=updated;
            completed.AddRange(confirmations);confirmations.Clear();
            Remember();
            d.Say("已更新本机项目 · "+updated.名称+" · "+updated.状态);
        }
        var grouped=Col();
        var tabs = Tabs(("按工序", jobs), ("树形", flowTree), ("结果", purchase), ("库存分配", needs), ("重算差异", changes),("工序时间线",stage),("分组规划",Scroll(grouped)));
        var prior = new Dictionary<int, long>();
        Invent? selected = null;
        var draft=c.List<Draft>("industry-draft");
        var autosave=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(2)};
        var saveState=Small("");
        bool restoring=true;
        autosave.Tick+=(_,_)=>{
            autosave.Stop();
            if(c.Save!=null)saveState.Text=c.Save(c)?"草稿已保存":"草稿未写入";
        };
        d.Unloaded+=(_,_)=>{if(autosave.IsEnabled){autosave.Stop();c.Save?.Invoke(c);}};
        void Remember()
        {
            if(restoring || site.SelectedItem is not FactoryProfile f || view.Content==null)return;
            draft.Clear();draft.Add(new(stock.Text,f.名称,lines.Text,trade.SelectedIndex)
                {Opened=opened?.名称,Reaction=chain.SelectedItem as FactoryProfile,Site=f});
            if(c.Save==null)return;
            autosave.Stop();saveState.Text="草稿待保存";autosave.Start();
        }
        var costs=c.List<Costs>("industry-costs");
        Costs Fees()=>costs.FirstOrDefault() ?? new(0,0,null,null,0);
        void Options()
        {
            var pars=Fees();
            TextBox Number(decimal? v)=>Field(v?.ToString(CultureInfo.InvariantCulture)??"",110);
            var tax=Number(pars.Tax); var freight=Number(pars.Freight);
            var copy=Number(pars.Copy); var inv=Number(pars.Invention); var bp=Number(pars.Blueprint);
            decimal? Optional(TextBox v)=>string.IsNullOrWhiteSpace(v.Text)?null:Num(v);
            d.Drawer("成本参数",Col(Bar("销售税 %",tax,"运费 ISK/m³",freight),Bar("每次母版拷贝 ISK",copy,"每次发明安装 ISK",inv),Bar("其他蓝图总成本 ISK",bp),
                Small("输入游戏内费用。发明按每次尝试一份拷贝，留空则不报完整差额。运输按采购和成品体积合计。"),
                d.Do("应用成本",()=>{
                    var result=new Costs(Num(tax,0,100),Num(freight),Optional(copy),Optional(inv),Num(bp));
                    costs.Clear(); costs.Add(result); Invalidate();d.CloseSheet();
                },true)),660,true);
        }

        void SupplyPrint()
        {
            var p=tasks.SelectedItem as Project??throw new ArgumentException("选择待补蓝图的批次");
            if(!p.MissingPrint)throw new ArgumentException("此批次没有待补缺口。请在角色与蓝图中匹配实物。");
            var r=db.Manufacturing[p.Product];
            var runs=(p.计划量+r.Amount-1)/r.Amount;
            var m=Field(p.ME.ToString(),65);var time=Field(p.TE.ToString(),65);
            var text=db.CopySeconds.TryGetValue(r.Id,out var seconds)?$"自有原图拷贝基础工时 {seconds*runs/3600m:N2} 小时，未计技能及设施。":"无直接拷贝工时。";
            d.Drawer("补蓝图 · "+p.名称,Col(H($"{db.Name(r.Id)} × {runs} 流程"),Small(text),
                Bar(d.Do("重新匹配角色蓝图",()=>{d.CloseSheet();Assign();}),
                    d.Do("复制需求",()=>d.Copy(db.Name(r.Id)+" × "+runs+" 流程"))),
                Small(db.Inventions.ContainsKey(r.Id)?"可从发明方案应用解码器，再更新所选目标，自动计入前置工序。":"可在获得足够流程后手动确认。"),
                Bar("ME",m,"TE",time,d.Do("确认已自备全部流程",()=>{
                    var next=p with {ME=(int)CountOf(m,0,10),TE=(int)CountOf(time,0,20),MissingPrint=false};
                    projects[projects.IndexOf(p)]=next;Invalidate();tasks.SelectedItem=next;d.CloseSheet();
                },true))),620,true);
        }

        void Parts()
        {
            var p=tasks.SelectedItem as Project??throw new ArgumentException("请先选择展开自产的批次");
            if(!p.自产)throw new ArgumentException("本批次未展开自产");
            var children=new HashSet<int>();
            void Collect(int product)
            {
                foreach(var id in db.Manufacturing[product].Inputs.Keys)
                    if(id!=p.Product && !p.外购.Contains(id) && db.Manufacturing.ContainsKey(id) && children.Add(id))Collect(id);
            }
            Collect(p.Product);
            if(children.Count==0)throw new ArgumentException("没有可自产的制造子件");
            var grid=Table();grid.Height=250;
            var current=p.Components.Where(x=>children.Contains(x.Key)).ToDictionary();
            void Show()=>grid.Show(children.Select(id=>new{子件=db.Name(id),ID=id,ME=current.GetValueOrDefault(id)?.ME??0,TE=current.GetValueOrDefault(id)?.TE??0,
                角色=current.GetValueOrDefault(id)?.Assigned?.PilotId,原图=current.GetValueOrDefault(id)?.Assigned?.BlueprintId,空闲线=current.GetValueOrDefault(id)?.Assigned?.Free}));
            Show();
            var part=Pick(children.OrderBy(db.Name).Select(id=>db.Name(id)),220);
            var m=Field("0",50);var time=Field("0",50);
            var pilots=Pick(c.Members.Select(x=>x.Id),158);
            var bind=Check("核技能并锁定原图",true);
            d.Drawer("子件效率 · "+p.名称,Col(grid,Bar(part,"ME",m,"TE",time,d.Do("设置",()=>{
                var id=children.Single(x=>db.Name(x)==(string)part.SelectedItem);
                current[id]=new((int)CountOf(m,0,10),(int)CountOf(time,0,20));Show();
            })),Bar(pilots,bind,d.Go("带入角色原图效率",async ct=>{
                var member=c.Members.SingleOrDefault(x=>x.Id==(long?)pilots.SelectedItem)??throw new ArgumentException("请先选择角色");
                var owned=await c.Api.All<Print>($"characters/{member.Id}/blueprints",ct,member,"esi-characters.read_blueprints.v1");
                if((long?)pilots.SelectedItem!=member.Id)throw new ArgumentException("角色已变更，请重读");
                var actor=new Context(db,c.Api,member);
                var levels=bind.IsChecked==true?await Training.Levels(actor,ct):[];
                var work=bind.IsChecked==true?await Reports.Self<Job[]>(actor,"industry/jobs","esi-industry.read_character_jobs.v1",ct):[];
                var active=work.Where(j=>j.Status is "active" or "paused" or "ready").ToArray();
                var free=new Crew(member.Id,levels,active,owned).空闲;
                if(free<1)throw new ArgumentException("角色没有空闲制造线");
                var busy=active.Select(j=>j.BlueprintId).Concat(projects.Where(x=>x.Assigned!=null).Select(x=>x.Assigned!.BlueprintId)).ToHashSet();
                var originals=owned.Where(x=>x.Quantity==-1).ToLookup(x=>x.TypeId);
                int n=0;
                if((long?)pilots.SelectedItem!=member.Id)throw new ArgumentException("角色已变更，请重读");
                foreach(var id in children)
                {
                    var r=db.Manufacturing[id];
                    var skills=db.BuildSkills.GetValueOrDefault(id)??[];
                    if(bind.IsChecked==true && skills.Any(k=>levels.GetValueOrDefault(k.Key)<k.Value))continue;
                    if(BestPrint(r,1,originals[r.Id],busy) is not {} b)continue;
                    current[id]=new(b.MaterialEfficiency,b.TimeEfficiency,bind.IsChecked==true?
                        new(member.Id,b.ItemId,-1){Free=free,TimeFactor=c.ManufacturingTime?.Invoke(levels,skills.Keys)??1}:null);
                    n++;
                }
                Show();d.Say($"已带入 {n} 种原图，{children.Count-n} 种未匹配，保留原设置");
            }),d.Do("全部归零",()=>{current.Clear();Show();}),d.Go("应用并重算",async ct=>{
                var next=p with {Components=current};projects[projects.IndexOf(p)]=next;Invalidate();tasks.SelectedItem=next;d.CloseSheet();
                await Compute(false,ct);
            },true)),Small("锁定时检查技能、在制占用与可用制造线。同一张原图按顺序使用。手填效率解除该行锁定，未设置按 0 / 0。")),920,true);
        }

        void Closeout(Project p)
        {
            var grid=Table();grid.CanUserSortColumns=false;
            var paid=Field("",120);var proceeds=Field("",136);var extra=Field("0",120);
            System.Windows.Automation.AutomationProperties.SetName(paid,"所选记录实付");
            System.Windows.Automation.AutomationProperties.SetName(proceeds,"整批净回款");
            var note=Small("");var summary=Small("");
            void Paint()
            {
                grid.Show((p.Movements??[]).Select(m=>new{m.时间UTC,m.动作,产物=db.Name(m.产物),m.数量,m.实付}));
                note.Text=$"已交付 {p.已交付} / {p.计划量} · 本机实付 {Money(Recorded(p))} · 外派应付 {Money(Payable(p))} · 缺实付 {p.Movements?.Count(x=>x.实付==null)??0} 笔";
                summary.Text="";
            }
            Paint();proceeds.TextChanged+=(_,_)=>summary.Text="";extra.TextChanged+=(_,_)=>summary.Text="";
            d.Drawer($"完工核算 · 批次 {p.Id} · {p.名称}",Stack(grid,note,
                Bar("所选记录实付",paid,d.Do("补记实付",()=>{
                    int i=projects.IndexOf(p);if(i<0)throw new ArgumentException("批次已变化，请重新选择");
                    p=FillPaid(p,grid.SelectedIndex,Num(paid));projects[i]=p;paid.Clear();Remember();tasks.Show(projects);Paint();
                })),Bar("整批净回款",proceeds,"其他支出",extra,d.Do("核算收支",()=>{
                    var net=Balance(p,Num(proceeds),Num(extra));
                    summary.Text=net==null?"尚未全部交付，或缺本机实付、外派单价。":$"账面结余 {Money(net)} ISK · 每件 {Money(net/p.计划量)} ISK";
                },true)),summary,Small("补记只写入空白记录。净回款和其他支出仅供本次试算，请计入未登记的采购及安装费用，避免重复扣减。")),860);
        }

        void Board()
        {
            var grid=Table();
            var roster=Pick(c.Members.Select(x=>x.Id).Distinct().ToArray(),156);
            var filter=Pick(new[]{"全部任务","可领取","我的任务","在制","已交付","外派中","收到派工","可领料","待到货","待发明"},126);
            var tip=Small("材料缺口来自最近一次试排。仅在本机领取，指派实物后再核对 ESI 工单。");
            var rows=Array.Empty<Project>();
            void Show()
            {
                long? pilot=roster.SelectedItem as long?;
                var available=last==null?null:Stock();
                string Stage(Project p){
                    if(p.待开工==0)return "—";
                    if(p.MissingPrint)return "待补蓝图";
                    if(last==null)return "待试排";
                    var invention=choices.FirstOrDefault(x=>x.Key==p.Id).Value;
                    var steps=Steps(db,p,last,invention,0).ToArray();
                    if(steps.Any(s=>s.核对=="待核对" && s.领用.All(k=>k.Value<=available!.GetValueOrDefault(k.Key))))return "可领料";
                    return invention!=null?"待发明":"待到货";
                }
                var states=projects.ToDictionary(x=>x.Id,Stage);
                rows=projects.Where(x=>filter.SelectedIndex switch{
                    1=>x.待开工>0 && x.Claim==null && x.Assigned==null && x.已开工==0 && x.已交付<x.计划量,
                    2=>pilot!=null && (x.Assigned?.PilotId??x.Claim)==pilot,
                    3=>x.已开工>0,4=>x.已交付==x.计划量,5=>x.外派中>0,6=>x.ReplyTo!=null,7 or 8 or 9=>states[x.Id]==filter.SelectedItem?.ToString(),_=>true}).ToArray();
                grid.Show(rows.Select(x=>new{批次=x.Id,目标=x.名称,工序=states[x.Id],任务=x.已交付==x.计划量?"已交付":x.外派中>0?"外派中":x.已开工>0?"在制":x.MissingPrint?"待补蓝图":x.Assigned!=null?"已指派":x.Claim!=null?"已领取":"可领取",
                    角色=x.Assigned?.PilotId??x.Claim,蓝图=x.Assigned?.BlueprintId,x.待开工,外派待收=x.外派中,本单验收=x.Sent?.Done,外派单价=x.Sent?.UnitPrice,累计应付=Payable(x),已登记实付=Recorded(x),来源=x.ReplyTo==null?"本机":"派工",在制=x.已开工,已交付=x.已交付,
                    制造缺料种类=last?.Materials.Where(y=>y.批次==x.Id && y.缺口>0).Select(y=>y.ID).Distinct().Count(),
                    预计完工小时=last?.Jobs.Where(y=>y.批次==x.Id).Select(y=>(decimal?)y.结束小时).Max()}));
            }
            grid.CanUserSortColumns=false;
            roster.SelectionChanged+=(_,_)=>Show();filter.SelectionChanged+=(_,_)=>Show();Show();
            Project PickRow()=>grid.SelectedIndex>=0 && grid.SelectedIndex<rows.Length?rows[grid.SelectedIndex]:throw new ArgumentException("请选择任务");
            void Change(bool release){
                var p=PickRow();var pilot=roster.SelectedItem as long? ?? throw new ArgumentException("请选择已绑定角色");
                var next=ClaimTask(p,pilot,release);
                projects[projects.IndexOf(p)]=next;
                if(p.Assigned!=null)Invalidate();else {tasks.Show(projects);Remember();}
                Show();tip.Text=release?"已释放，原实物指派已清除。":"已领取。匹配蓝图并试排后可更新项目。";
            }
            string Order(Project p){
                if(last==null)throw new ArgumentException("请先试排");
                var ops=last.Jobs.Where(x=>x.批次==p.Id).OrderBy(x=>x.开始小时);
                return string.Join("\n",ops.Select(x=>$"批次 {p.Id}  {x.工序}  {x.产物} × {x.流程} 流程  产线 {x.产线}  {x.开始小时:N2}–{x.结束小时:N2} h"));
            }
            var quantity=Field("",90,"件数，空为全部待开工");var price=Field("",112,"单价，空为未知");
            var receipt=Field("",265,"粘贴对方的交付回执");
            void Replace(Project before,Project after){
                projects[projects.IndexOf(before)]=after;Invalidate();Show();
                grid.SelectedIndex=Array.IndexOf(rows,after);
            }
            Project PreviewReceipt(){
                var before=PickRow();var after=Accept(before,receipt.Text);
                tip.Text=$"{before.名称} · 对方累计 {after.Sent!.Done} 件，本次增加 {after.已交付-before.已交付} 件。本次应付 {((after.已交付-before.已交付)*after.Sent.UnitPrice)?.ToString("N2")??"未知"} ISK。请核对实物及来源，回执不证明已交货。";
                return after;
            }
            Project? reviewed=null;string reviewedText="";
            receipt.TextChanged+=(_,_)=>reviewed=null;
            d.Drawer("我的任务 · 本机派工",Stack(grid,Bar("角色",roster,filter,d.Do("领取",()=>Change(false),true),d.Do("释放",()=>Change(true)),
                d.Do("指派蓝图",()=>{tasks.SelectedItem=PickRow();d.CloseSheet();Assign();}),
                d.Do("登记交付",()=>{tasks.SelectedItem=PickRow();d.CloseSheet();Record();})),
                Bar(d.Do("完工核算",()=>{var p=PickRow();d.CloseSheet();Closeout(p);}),d.Do("核对领料",()=>{var p=PickRow();if(last==null)throw new ArgumentException("请先试排");d.CloseSheet();Workshop(p.Id);}),d.Do("查看采购",()=>{if(last==null)throw new ArgumentException("请先试排");d.CloseSheet();Purchase();}),d.Do("复制所选工序",()=>d.Copy(Order(PickRow()))),d.Do("复制筛选工序",()=>d.Copy(string.Join("\n",rows.Select(Order)))),
                d.Do("复制派工链接",()=>{
                    var selected=PickRow();
                    if(selected.Sent is {Done:>0} || selected.ReplyTo!=null)throw new ArgumentException("已收货或已承接的批次不能重发");
                    var order=Dispatch(selected,choices);
                    d.Copy(ExchangeFile.Link("plan",JsonSerializer.Serialize(order)));
                    tip.Text=selected.Sent==null?"普通派工仅复制目标。需跟踪交付请先登记外派，再复制链接。":"已复制外派单。对方从方案交换导入，登记交付后复制回执。勿重复派给多人。";
                }),d.Go("核对军团工单",async ct=>{
                    var jobs=await Reports.CorpPages<Job>(c,"industry/jobs","esi-industry.read_corporation_jobs.v1",ct);
                    var assignments=projects.Where(p=>p.Assigned!=null).Select(x=>x.Assigned!.PilotId).Distinct().ToArray();
                    var next=projects.ToArray();
                    foreach(var id in assignments)next=MatchJobs(db,next,jobs,id);
                    ct.ThrowIfCancellationRequested();
                    var changes=next.Count(x=>!projects.Contains(x));
                    if(changes>0){projects.Clear();projects.AddRange(next);Invalidate();Show();}
                    tip.Text=$"当前军团共 {jobs.Length} 条工单，按安装人、实物、配方及产物更新 {changes} 批。无匹配保留原值。";
                  })),Bar("外派件数",quantity,"单价 ISK",price,d.Do("登记外派",()=>{
                    var p=PickRow();var issued=Issue(p,quantity.Text.Trim()==""?null:CountOf(quantity),price.Text.Trim()==""?null:Num(price),db.Manufacturing[p.Product].Amount);
                    _=ExchangeFile.Link("plan",JsonSerializer.Serialize(Dispatch(issued,choices)));
                    Replace(p,issued);
                    quantity.Clear();price.Clear();
                    tip.Text=$"已外派 {issued.外派中} 件，本机待开工 {issued.待开工} 件。请复制派工链接。单价和应付只留在本机，不计入试排利润。";
                }),d.Do("结束外派",()=>{
                    var p=PickRow();if(p.Sent==null)throw new ArgumentException("没有外派单");
                    Replace(p,CloseOrder(p));tip.Text="已保留验收量，余量回到本机。请自行通知接收方。";
                }),d.Do("复制对账单",()=>{
                    var lines=rows.SelectMany(x=>Orders(x).Select(o=>$"{x.Id}\t{x.名称}\t{(o==x.Sent?"跟踪中":"已结束")}\t{o.Quantity}\t{o.Done}\t{o.UnitPrice?.ToString()??"未知"}\t{o.Due?.ToString()??"未知"}")).ToArray();
                    if(lines.Length==0)throw new ArgumentException("当前筛选下无外派记录");
                    d.Copy("批次\t产品\t状态\t外派\t验收\t单价\t应付 ISK\n"+string.Join("\n",lines));
                })),Bar(d.Do("复制交付回执",()=>d.Copy(ReturnLink(PickRow()))),receipt,d.Do("核对回执",()=>{
                    _=PreviewReceipt();reviewed=PickRow();reviewedText=receipt.Text;
                }),d.Do("确认收货",()=>{
                    var p=PickRow();if(p!=reviewed || receipt.Text!=reviewedText)throw new ArgumentException("请先核对当前批次回执");
                    Replace(p,PreviewReceipt());receipt.Clear();tip.Text="已登记增量，试排后更新本机项目。";
                },true)),tip),1040);
        }

        void Assign()
        {
            var p=tasks.SelectedItem as Project ?? throw new ArgumentException("请先选中批次");
            var ids=c.Members.Select(x=>x.Id).ToArray();
            var who=Pick(ids,174,Math.Max(0,Array.IndexOf(ids,p.Assigned?.PilotId??p.Claim??c.User?.Id??0)));
            var result=Table();
            var info=Small("读取所选角色的蓝图、有效技能和在制工单。仅在本地指派，不提交作业。");
            Print? found=null;List<Project>? split=null;
            int free=0;decimal timeFactor=1;
            who.SelectionChanged+=(_,_)=>{found=null;split=null;result.ItemsSource=null;info.Text="请重新匹配";};
            d.Drawer("指派 · "+p.名称,Stack(result,Bar("角色 ID",who,d.Go("匹配蓝图",async ct=>{
                found=null;split=null;
                var member=c.Members.SingleOrDefault(x=>x.Id==(long?)who.SelectedItem)??throw new ArgumentException("请登录角色");
                if(p.Claim!=null && p.Claim!=member.Id)throw new ArgumentException("此任务已被其他角色领取，请先在我的任务中释放");
                var crew=await ReadCrew(c,member,true,ct);
                var levels=crew.Skills;
                var used=crew.Active.Select(x=>x.BlueprintId).Concat(projects.Where(x=>x.Id!=p.Id).SelectMany(Owners).Select(x=>x.BlueprintId)).ToHashSet();
                var r=db.Manufacturing[p.Product];
                var available=crew.Prints.Where(x=>x.TypeId==r.Id).ToArray();
                result.Show(available.Select(x=>new{蓝图=x.ItemId,类型=x.Quantity==-2?"拷贝":"原图",剩余流程=x.Runs,ME=x.MaterialEfficiency,TE=x.TimeEfficiency,地点=x.LocationId,已占用=used.Contains(x.ItemId)}));
                free=crew.空闲;
                var missing=(db.BuildSkills.GetValueOrDefault(p.Product)??[]).Where(x=>levels.GetValueOrDefault(x.Key)<x.Value).Select(x=>db.Name(x.Key)).ToArray();
                if(missing.Length>0 || free<1)throw new ArgumentException("空闲线 "+Math.Max(0,free)+" · 缺技能 "+string.Join("、",missing));
                var units=p.待开工;
                if(units<1)throw new ArgumentException("没有待排产量");
                timeFactor=c.ManufacturingTime?.Invoke(levels,(db.BuildSkills.GetValueOrDefault(p.Product)??[]).Keys)??1;
                found=BestPrint(r,units,available,used);
                if((long?)who.SelectedItem!=member.Id){found=null;throw new ArgumentException("切换角色后请重新匹配");}
                if(found==null)
                {
                    split=SplitCopies(p,r,available,used,member.Id,free,checked(projects.Max(x=>x.Id)+1),planShortage:true);
                    split=split.Select(x=>x.Assigned is {} a?x with {Assigned=a with {TimeFactor=timeFactor}}:x).ToList();
                    var gap=split.FirstOrDefault(x=>x.MissingPrint);
                    info.Text=$"可匹配 {split.Count(x=>!x.MissingPrint)} 张拷贝，空闲 {free} 线。"+
                        (gap==null?"按实物 ME / TE 分批。":$"还缺 {(gap.计划量+r.Amount-1)/r.Amount} 流程。采用后单列「待补蓝图」，取得前暂停排产。");
                    return;
                }
                info.Text=found==null?$"无单张可用蓝图，需补足 {(units+r.Amount-1)/r.Amount} 流程。请核对拷贝或发明。":$"推荐 {found.ItemId} · ME {found.MaterialEfficiency} / TE {found.TimeEfficiency} · 空闲 {free} 线。实物单线排产，请核对地点。";
            }),d.Do("采用匹配",()=>{
                if(split!=null && who.SelectedItem is long owner && split.All(x=>x.MissingPrint || x.Assigned?.PilotId==owner))
                {
                    if(projects.Count-1+split.Count>100)throw new ArgumentException("拆分后超过 100 批，请缩小本次生产目标");
                    var at=projects.IndexOf(p);if(at<0)throw new ArgumentException("批次已变动，请重新匹配");projects.RemoveAt(at);projects.InsertRange(at,split);
                    choices.RemoveAll(x=>x.Key==p.Id);Invalidate();d.CloseSheet();tasks.SelectedItem=split.Last();return;
                }
                if(found==null || who.SelectedItem is not long id)throw new ArgumentException("尚无可用匹配");
                var next=p with {Claim=id,MissingPrint=false,ME=found.MaterialEfficiency,TE=found.TimeEfficiency,Assigned=new(id,found.ItemId,found.Runs){Free=free,TimeFactor=timeFactor}};
                projects[projects.IndexOf(p)]=next; choices.RemoveAll(k=>k.Key==p.Id);
                Invalidate(); tasks.SelectedItem=next; d.CloseSheet();
            },true)), info),860);
        }

        async Task AutoAssign(CancellationToken ct)
        {
            var before=projects.ToArray();var plans=choices.ToArray();
            if(before.Length==0)throw new ArgumentException("请先添加生产目标");
            var (crew,skipped)=await Roster(c,true,ct);
            var rows=Suggest(c,before,crew,plans.Select(x=>x.Key).ToHashSet());
            var grid=Table();grid.Show(rows.Keys);
            var n=rows.Keys.Count(x=>x.蓝图实物!=null);
            void SelectAll(){grid.UnselectAll();foreach(var x in rows.Keys.Where(x=>x.蓝图实物!=null))grid.SelectedItems.Add(x);}
            var tip=Small($"已核对 {crew.Count} 名角色 · 可指派 {n} / {before.Length} 批"+skipped);
            d.Drawer("批量指派",Stack(grid,tip,Small("按 ME、TE 和负荷优先。核实蓝图所在地点后选择批次，已有安排会保留。只更新本机计划。"),
                Bar(d.Do("选中可指派",SelectAll),d.Go("采用所选并试排",async t=>{
                    var selected=grid.SelectedItems.OfType<Choice>().Where(x=>x.蓝图实物!=null).ToArray();
                    if(selected.Length==0)throw new ArgumentException("请选择有蓝图实物的批次");
                    if(!projects.SequenceEqual(before) || !choices.SequenceEqual(plans))throw new ArgumentException("安排已变化，请重新匹配");
                    foreach(var row in selected)projects[Array.FindIndex(before,x=>x.Id==row.批次)]=rows[row];
                    d.CloseSheet();await Compute(false,t);
                },true))),1060);
        }

        async Task DeliveryReview(CancellationToken ct)
        {
            var before=projects.ToArray();
            var ids=before.Where(p=>p.已开工>0 && p.Assigned!=null).Select(p=>p.Assigned!.PilotId).Distinct().ToArray();
            if(ids.Length==0)throw new ArgumentException("请先为在制批次指派角色和蓝图实物");
            var history=new List<Job>();
            foreach(var id in ids){
                var member=c.Members.SingleOrDefault(x=>x.Id==id)??throw new ArgumentException("请先核对角色绑定");
                var jobs=await Reports.Self<Job[]>(new(db,c.Api,member),"industry/jobs?include_completed=true","esi-industry.read_character_jobs.v1",ct);
                history.AddRange(jobs.Where(x=>x.InstallerId==id));
            }
            ct.ThrowIfCancellationRequested();
            if(!projects.SequenceEqual(before))throw new ArgumentException("项目已变更，请重新核对");
            var matches=DeliveredJobs(db,before,history,completed.Concat(confirmations));
            var table=Table();table.Show(matches);
            var note=Small($"可核对 {matches.Length} 份已交付制造工单 · 请选择属于本项目的工单");
            Delivery[] Selection()=>table.SelectedItems.OfType<Delivery>().ToArray();
            table.SelectionChanged+=(_,_)=>{var rows=Selection();note.Text=$"已选 {rows.Length} 份 · 共 {rows.Sum(x=>x.件数)} 件。请逐项核对结束日期和工单号。";};
            d.Drawer("集中核对交付 · 角色工单",Stack(table,Bar(note,d.Go("确认交付并重排",async t=>{
                if(!projects.SequenceEqual(before))throw new ArgumentException("批次已变化，请重新读取工单");
                var selected=Selection();var next=ConfirmJobs(before,selected,completed.Concat(confirmations));
                t.ThrowIfCancellationRequested();
                projects.Clear();projects.AddRange(next);confirmations.AddRange(selected.Select(x=>x.工单号));
                d.CloseSheet();Invalidate();await Compute(false,t);
                d.Say($"已转交付 {selected.Sum(x=>x.件数)} 件 · {Progress(projects)}。请更新项目保存记录。");
            },true)),Small("仅列出安装人、蓝图实物、配方及产品唯一匹配且件数不超过在制的工单。旧批次可能共用蓝图，请核对后多选。仅登记本机进度，材料不再扣除。")),985);
        }

        async Task SyncJobs(CancellationToken ct)
        {
            var before=projects.ToArray();var next=before;
            if(!next.Any(x=>x.Assigned!=null))throw new ArgumentException("请先为批次指派蓝图实物");
            foreach(var id in next.Where(x=>x.Assigned!=null).Select(x=>x.Assigned!.PilotId).Distinct())
            {
                var member=c.Members.SingleOrDefault(x=>x.Id==id)??throw new ArgumentException("角色已解绑，请重新指派");
                var current=await Reports.Self<Job[]>(new(db,c.Api,member),"industry/jobs","esi-industry.read_character_jobs.v1",ct);
                next=MatchJobs(db,next,current,id);
            }
            ct.ThrowIfCancellationRequested();
            if(!projects.SequenceEqual(before))throw new ArgumentException("同步期间项目已变化，请重新读取");
            projects.Clear(); projects.AddRange(next); Invalidate();
            d.Say("已按角色和实物更新匹配批次，在制 "+next.Sum(x=>x.已开工)+" 件。未匹配量保持不变，交付请手工核对。");
        }

        void Share()
        {
            var entries=Pick(saved.Concat(plans).ToArray(),320);
            var text=Lines("",230);
            d.Drawer("本地方案交换",Col(Bar(entries,d.Do("生成文本",()=>{
                var chosen=entries.SelectedItem as Campaign??throw new ArgumentException("请先保存方案");
                text.Text=JsonSerializer.Serialize(Shared(chosen));
            }),d.Do("复制方案链接",()=>{
                var chosen=entries.SelectedItem as Campaign??throw new ArgumentException("请先选择方案");
                d.Copy(ExchangeFile.Link("plan",JsonSerializer.Serialize(Shared(chosen))));
            })),Small("保留方案名称、配方、工厂和发明选择。已移除库存、实物、指派及进度。复制或导出前请检查工厂名称与星系。收到链接可直接粘贴到下方并导入，链接可解码，请只发给可信对象。"),text,
                Bar(d.Do("复制文本",()=>d.Copy(text.Text)),d.Do("导出方案文件",()=>{
                    var chosen=entries.SelectedItem as Campaign??throw new ArgumentException("请先选择方案");
                    ExchangeFile.Save("生产方案",JsonSerializer.Serialize(Shared(chosen)));
                }),d.Do("读取方案文件",()=>{if(ExchangeFile.Open(200000) is string raw){_=Import(db,raw);text.Text=raw;}}),d.Do("导入到方案",()=>{
                    var entry=Import(db,text.Text);
                    if(saved.Any(x=>x.名称==entry.名称))throw new ArgumentException("同名方案已存在");
                    saved.Add(entry);Remember();d.CloseSheet();Home();
                },true))),760,true);
        }

        void Invalidate()
        {
            Remember();
            if (last != null)
                prior = last.Buy;
            last = null;
            stage.ItemsSource = jobs.ItemsSource = needs.ItemsSource = purchase.ItemsSource = changes.ItemsSource = null;
            flowTree.Items.Clear();grouped.Children.Clear();
            warnings.Children.Clear();
            estimate.Children.Clear();
            estimate.Children.Add(Small("参数变更后请重新核算"));
            tasks.Show(projects);
        }

        Dictionary<int, long> Stock() => stock.Text.Trim() == "" ? [] : CheckedList(db, stock.Text);
        FactoryProfile Factory() => (FactoryProfile)site.SelectedItem;
        site.SelectionChanged += (_, _) =>
        {
            if (site.SelectedItem is FactoryProfile f)
            {
                lines.Text = f.产线.ToString();
                Invalidate();
            }
        };
        stock.TextChanged += (_, _) => Invalidate();
        trade.SelectionChanged += (_, _) => Invalidate();
        lines.TextChanged += (_, _) => Invalidate();
        target.TextChanged += (_, _) => selected = null;
        d.Tool("多批次排程与优先级", () => {var page=Advanced(c);page.Unloaded+=(_,_)=>Invalidate();return page;});
        void SetTarget(Project x)
        {
            target.Text = x.名称;
            var recipe = db.Manufacturing[x.Product];
            lots.Text = ((x.计划量 + recipe.Amount - 1) / recipe.Amount).ToString();
            me.Text = x.ME.ToString();
            te.Text = x.TE.ToString();
            make.IsChecked = x.自产;
            locked.Text = string.Join(",", x.外购);
            selected = choices.FirstOrDefault(p => p.Key == x.Id && p.Value.Product == x.Product).Value;
        }

        void Add(bool update)
        {
            var obj = Resolve(db, target);
            if (!db.Manufacturing.TryGetValue(obj.Id, out var r))
                throw new ArgumentException("未找到单产物制造蓝图");
            var old = update ? tasks.SelectedItem as Project ?? throw new ArgumentException("先选择目标") : null;
            int seq = old?.Id ?? (projects.Select(x => x.Id).DefaultIfEmpty(0).Max() + 1);
            var exclude = locked.Text.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries).Select(k => db.Find(k)?.Id ?? throw new ArgumentException("未知外购物品 " + k)).ToHashSet();
            var next = new Project(seq, obj.Id, obj.Name, r.Amount * CountOf(lots), old?.已开工 ?? 0, old?.已交付 ?? 0, (int)CountOf(me, 0, 10), (int)CountOf(te, 0, 20), make.IsChecked == true, exclude);
            if (next.已开工 + next.已交付 > next.计划量 || old != null && old.Product != obj.Id && old.已开工 + old.已交付 > 0)
                throw new ArgumentException("有在制或已交付数量，请在多批次页先核对");
            if (update)
            {
                if((old!.Sent!=null || old.Closed is {Length:>0} || old.Movements is {Length:>0} || old.ReplyTo!=null) && (old.Product!=next.Product || old.计划量!=next.计划量))
                    throw new ArgumentException("已有派工或领料记录，不能变更产品或数量");
                if(old.Product==next.Product)next=next with {Sent=old.Sent,Closed=old.Closed,Movements=old.Movements,ReplyTo=old.ReplyTo,Claim=old.Claim,Components=old.Components,MissingPrint=old.MissingPrint &&
                    !(selected!=null && selected.Product==next.Product && selected.ME==next.ME && selected.TE==next.TE)};
                if (selected==null && next.Product==old!.Product && old.ME==next.ME && old.TE==next.TE) next=next with {Assigned=old.Assigned};
                projects[projects.IndexOf(old!)] = next;
            }
            else
                projects.Add(next);
            choices.RemoveAll(k => k.Key == seq);
            if (selected != null && selected.Product == next.Product && selected.ME == next.ME && selected.TE == next.TE)
                choices.Add(new(seq, Choices(db, next.Product, next.计划量, selected.Skill, []).Single(x => x.Id == selected.Id)));
            Invalidate();
            tasks.SelectedItem = next;
        }

        void InventionList()
        {
            var x = Resolve(db, target);
            if (!db.Manufacturing.TryGetValue(x.Id, out var r) || !db.Inventions.TryGetValue(r.Id, out var inv))
                throw new ArgumentException("该成品没有可用发明配方");
            var mult = Field((selected?.Skill ?? 1m).ToString(CultureInfo.InvariantCulture), 56);
            var g = Table();
            var n = CountOf(lots) * r.Amount;
            mult.TextChanged += (_, _) => g.ItemsSource = null;
            void Show(Dictionary<int, decimal?> rate) => g.Show(Choices(db, x.Id, n, Num(mult, .1m, 5), rate));
            Show([]);
            d.Drawer(x.Name + " · 材料效率和时间效率", Stack(g, Bar("已含技能的成功率倍率", mult, d.Go("带入技能",async ct=>{mult.Text=SkillMultiplier(db,inv,await Training.Levels(c,ct)).ToString(CultureInfo.InvariantCulture);Show([]);}), d.Do("重算", () => Show([])), d.Go("读取发明材料价", async t =>
            {
                var ids = Choices(db, x.Id, n, Num(mult, .1m, 5), []).Where(o => o.Id > 0).Select(o => o.Id);
                Show(await Rates(c, inv.Inputs.Keys.Concat(ids), (Hub)trade.SelectedItem, 1, t));
            }), d.Do("应用所选", () =>
            {
                selected = g.SelectedItem as Invent ?? throw new ArgumentException("请选择解码器");
                me.Text = selected.ME.ToString();
                te.Text = selected.TE.ToString();
                d.CloseSheet();
                d.Say("已带入参数，添加或更新目标后生效。");
            }, true)), Small("预期尝试按所需张数 ÷ 成功率向上取整。材料成本不含母版拷贝和安装费用，非成功保证。")), 976, true);
        }

        void Inventory()
        {
            var manualStock = Lines(stock.Text, 154);
            manualStock.TextChanged += (_, _) => stock.Text = manualStock.Text;
            var locations = Sheet();
            var marked = new HashSet<long>();
            Asset[] raw = [];
            var filter = SearchBox("搜索位置或星系", 185);
            void Display()
            {
                var q = filter.Text.Trim();
                locations.Show(raw.GroupBy(x => x.LocationId).Select(g => new Place(g.Key, db.Systems.GetValueOrDefault(db.Stations.GetValueOrDefault(g.Key))?.Name ?? "未知建筑", g.Count())).Where(x => x.位置.ToString().Contains(q) || x.星系.Contains(q)));
            }

            locations.Toggle<Place>("用", x => marked.Contains(x.位置), (x, v) =>
            {
                if (v)
                    marked.Add(x.位置);
                else
                    marked.Remove(x.位置);
            });
            locations.TextCol("星系", "星系", -1);
            locations.TextCol("位置", "位置", 150);
            locations.TextCol("堆叠数", "堆叠数", 94);
            filter.TextChanged += (_, _) => Display();
            d.Drawer("库存来源", Stack(locations, Bar(filter, d.Go("读取角色机库", async ct =>
            {
                marked.Clear();
                raw = (await c.Assets(ct)).Where(x => !x.IsSingleton && x.LocationFlag == "Hangar" && x.Quantity > 0).ToArray();
                Display();
            }), d.Do("用选中位置覆盖清单", () =>
            {
                if (marked.Count == 0)
                    throw new ArgumentException("请先选择位置");
                manualStock.Text = Manifest.Text(db, raw.Where(x => marked.Contains(x.LocationId)).GroupBy(x => x.TypeId).ToDictionary(g => g.Key, g => g.Sum(v => v.Quantity)));
                d.CloseSheet();
            })), H("可用库存 · 可直接编辑"), manualStock));
        }

        void Workshop(int? only=null)
        {
            var run=last??throw new ArgumentException("请先试排");
            var list=Table();var items=Table();var ledger=Table();
            var tries=Field("0",66,"实际发明尝试次数");var info=Small("");
            list.CanUserSortColumns=false;
            PickStep[] rows=[],reviewed=[];
            var cost=Field("",110,"可选，单工序实际新增成本");
            var ready=Check("只看可领料");
            void Display(){
                long n=CountOf(tries,0,1000000);
                var available=Stock();
                var scope=projects.Where(p=>only==null || p.Id==only).ToArray();
                rows=scope.SelectMany(p=>Steps(db,p,run,choices.FirstOrDefault(x=>x.Key==p.Id).Value,n))
                    .Where(x=>ready.IsChecked!=true || x.核对=="待核对" && x.领用.All(k=>k.Value<=available.GetValueOrDefault(k.Key))).ToArray();
                list.Show(rows.Select(x=>new{x.批次,x.登记,x.产物,x.数量,材料种类=x.领用.Count,状态=x.核对=="待核对" && x.领用.Any(k=>k.Value>available.GetValueOrDefault(k.Key))?"缺料":x.核对}));
                ledger.Show(scope.SelectMany(p=>(p.Movements??[]).Select(m=>new{批次=p.Id,m.时间UTC,m.动作,目标=db.Name(m.产物),m.数量,m.实付,领用=string.Join("、",m.领用.Select(k=>db.Name(k.Key)+" × "+k.Value))})));
                info.Text=rows.Length==0?"当前筛选下无工序。交付请到生产登记。":"Ctrl 或 Shift 多选合并领料。发明和有实付金额的工序请逐项登记，留空表示未知。";
            }
            void ResetPick(){reviewed=[];items.ItemsSource=null;cost.Clear();}
            tries.TextChanged+=(_,_)=>{ResetPick();list.ItemsSource=null;info.Text="请刷新工序";};
            list.SelectionChanged+=(_,_)=>{
                ResetPick();
                if(list.SelectedItems.Count==0)return;
                reviewed=list.SelectedItems.Cast<object>().Select(v=>rows[list.Items.IndexOf(v)]).ToArray();
                var used=PickList(reviewed);var stockNow=Stock();
                items.Show(used.Select(k=>new{材料=db.Name(k.Key),库存=stockNow.GetValueOrDefault(k.Key),本次扣除=k.Value,结余=stockNow.GetValueOrDefault(k.Key)-k.Value}));
                if(reviewed.Length>1){
                    var missing=used.Count(k=>k.Value>stockNow.GetValueOrDefault(k.Key));
                    info.Text=$"选中 {reviewed.Length} 道工序，合计 {used.Count} 种材料，缺 {missing} 种。"+(reviewed.Any(v=>v.核对!="待核对" || v.登记=="发明确认")?"含未就绪或发明工序，请分开登记。":"确认后整组扣料。");
                    return;
                }
                var x=reviewed[0];
                info.Text=x.核对=="待核对"?x.登记 switch{
                    "成品开工"=>"核对已实际投入生产的材料。登记后仅增加在制数量，交付请另行确认。",
                    "发明确认"=>"仅在已取得足够成功拷贝时确认。扣除实际尝试消耗，保留 ME 和 TE，取消后续发明预算。",
                    _=>"核对整组实物产出。将扣除输入材料，子件与反应产出并入草稿库存。"
                }:x.核对;
            };
            Display();
            ready.Click+=(_,_)=>{ResetPick();Display();};
            var work=Split(list,items,.52);
            d.Drawer("领料与入库 · 本地登记",Stack(Tabs(("工序与用料",work),("领料记录",Stack(ledger,Bar(d.Do("复制领料记录",()=>d.Copy(Reports.SerializeRows(ledger.Items))),Small("只记本次新增实付，勿重复计入自产子件。实付不参与剩余预算。"))))),
                Bar(ready,d.Do("全选所列",list.SelectAll),d.Do("清空选择",list.UnselectAll),"本次实付 ISK",cost),
                Bar("实际发明次数",tries,d.Do("刷新工序",Display),d.Do("复制领料单",()=>{
                    if(reviewed.Length==0)throw new ArgumentException("请选择工序");
                    d.Copy(Manifest.Text(db,PickList(reviewed)));
                }),d.Go("确认登记并重排",async ct=>{
                    if(run!=last || reviewed.Length==0)throw new ArgumentException("请先选择当前试排的工序");
                    var changed=IssueSteps(projects.ToArray(),reviewed,Stock(),string.IsNullOrWhiteSpace(cost.Text)?null:Num(cost));
                    var text=Manifest.Text(db,changed.Stock);
                    ct.ThrowIfCancellationRequested();
                    var saved=reviewed;reviewed=[];
                    projects.Clear();projects.AddRange(changed.Next);
                    foreach(var x in saved.Where(x=>x.登记=="发明确认"))choices.RemoveAll(k=>k.Key==x.批次);
                    stock.Text=text;Invalidate();d.CloseSheet();
                    await Compute(false,ct);d.Say($"已登记 {saved.Length} 道工序。请更新原项目保存库存和进度。");
                },true)),info,Small("仅在游戏内已完成对应操作后登记。材料只扣草稿库存，已同步的进度或已刷新为事后余额的机库请勿重复登记。")),1030);
        }

        void Purchase()
        {
            if (last == null)
                throw new ArgumentException("请先试排");
            var a = Lines(Manifest.Text(db, last.Buy), 316);
            a.IsReadOnly=true;
            var delivered=Lines("",100);
            d.Drawer("采购清单",Col(Small("按库存一次抵扣，缺价行保留。可在下方贴入已实际收到的部分或全部材料。"),a,
                Bar(d.Do("复制多买",()=>d.Copy(a.Text),true),d.Do("填入完整缺口",()=>delivered.Text=Manifest.Text(db,last.Buy))),
                delivered,d.Go("确认到货并重算",async ct=>{
                    var received=CheckedList(db,delivered.Text);
                    var next=Receive(Stock(),last.Buy,received);
                    stock.Text=Manifest.Text(db,next);d.CloseSheet();await Compute(false,ct);
                    tabs.SelectedIndex=2;d.Say("到货已并入草稿库存。重新读取机库时请勿再次叠加相同物资。");
                },true)),670,true);
        }

        void Remove(Project x)
        {
            projects.Remove(x);
            choices.RemoveAll(k => k.Key == x.Id);
            Invalidate();
        }

        tasks.Cell<Project>("生产目标", -1, x => TypeCell(db, x.Product));
        tasks.TextCol("数量", "计划量", 80);
        tasks.TextCol("外派中","外派中",65);
        tasks.TextCol("在制", "已开工", 65);
        tasks.TextCol("已交付", "已交付", 70);
        tasks.TextCol("ME", "ME", 52);
        tasks.TextCol("TE", "TE", 52);
        tasks.Cell<Project>("蓝图 / 发明", 168, x => Small(choices.FirstOrDefault(p => p.Key == x.Id && p.Value.Product == x.Product).Value?.解码器 ?? (x.MissingPrint?"待补蓝图":x.Assigned==null?"自备蓝图":"角色 "+x.Assigned.PilotId)));
        tasks.Cell<Project>("取得方式", 102, x => Small(x.自产 ? "展开自产" : "外购组件"));
        tasks.Cell<Project>("操作", 83, x => Link("移除", () => Remove(x)));
        tasks.Height = 121;
        tasks.SelectionChanged += (_, _) =>
        {
            if (tasks.SelectedItem is Project row)
                SetTarget(row);
        };
        purchase.Cell<Supply>("材料", -1, x => TypeCell(db, x.Id));
        purchase.TextCol("净需求", "Count", 80);
        purchase.TextCol("卖一", "Single", 103, "#,##0.##");
        purchase.TextCol("逐档", "Depth", 113, "#,##0.##");
        purchase.TextCol("整单预算", "Budget", 138, "#,##0.##");
        async Task Compute(bool online, CancellationToken t)
        {
            if (projects.Count == 0)
                throw new ArgumentException("请添加生产目标");
            if(projects.Count>100)throw new ArgumentException("单个方案最多 100 批，请分开计算");
            Invalidate();
            var available = Stock();
            var site = Factory();
            var reactor=chain.SelectedItem as FactoryProfile;
            var operations=new List<Operation>();
            var release=new Dictionary<int,decimal>();
            decimal scienceReady=0;
            var inputs = new Dictionary<int, long>();
            decimal extraHours = 0;
            decimal? copyHours=0;
            long attempts=0;
            foreach (var p in projects)
            {
                var invention = choices.FirstOrDefault(x => x.Key == p.Id).Value;
                if (invention == null || invention.Product != p.Product || invention.ME != p.ME || invention.TE != p.TE || p.计划量 <= p.已开工 + p.已交付 + p.外派中 || !db.Inventions.TryGetValue(db.Manufacturing[p.Product].Id, out var recipe))
                    continue;
                invention = Choices(db, p.Product, p.计划量 - p.已开工 - p.已交付 - p.外派中, invention.Skill, []).Single(x => x.Id == invention.Id);

                attempts+=invention.预期尝试;
                if(!db.CopySeconds.TryGetValue(recipe.From,out var seconds))throw new ArgumentException("缺母版拷贝时间，无法排定发明前置工序");
                decimal Duration(string activity,decimal hours){
                    var f=c.List<FactoryProfile>("factories").LastOrDefault(x=>x.工序==activity);
                    return hours*(1-(f?.时间减免百分比??0)/100);
                }
                var copying=Duration("copying",(decimal)seconds*invention.预期尝试/3600);
                var inventing=Duration("invention",invention.小时);
                extraHours+=inventing;
                copyHours+=copying;
                operations.Add(new("母版拷贝",p.Id,db.Name(recipe.From),invention.预期尝试,1,scienceReady,scienceReady+copying,null,null));
                scienceReady+=copying;
                operations.Add(new("发明",p.Id,p.名称,invention.预期尝试,1,scienceReady,scienceReady+inventing,null,null));
                scienceReady+=inventing;
                release[p.Id]=scienceReady;
                foreach (var v in recipe.Inputs)
                    inputs[v.Key] = inputs.GetValueOrDefault(v.Key) + v.Value * invention.预期尝试;
                if (invention.Id != 0)
                    inputs[invention.Id] = inputs.GetValueOrDefault(invention.Id) + invention.预期尝试;
            }

            var plan=Allocate(db,projects,available,(int)CountOf(lines,1,256),true,site,reactor,release);
            var buy=plan.Buy.ToDictionary();
            operations.AddRange(plan.Jobs.Select(j=>new Operation(j.工序,j.批次,j.产物,j.流程,j.产线,j.开始小时,j.结束小时,j.角色,j.实物)));
            stage.Show(operations.OrderBy(x=>x.起始小时));
            foreach (var p in inputs)
            {
                var left = Math.Max(0, available.GetValueOrDefault(p.Key) - plan.Materials.Where(x => x.ID == p.Key).Sum(x => x.库存抵扣));
                var add = Math.Max(0, p.Value - left);
                if (add > 0)
                    buy[p.Key] = buy.GetValueOrDefault(p.Key) + add;
            }

            last = plan with
            {
                Buy = buy
            };
            jobs.Show(plan.Jobs);
            needs.Show(plan.Materials);
            changes.Show(prior.Keys.Union(buy.Keys).Where(k => prior.GetValueOrDefault(k) != buy.GetValueOrDefault(k)).Select(k => new { 材料 = db.Name(k), 上次 = prior.GetValueOrDefault(k), 本次 = buy.GetValueOrDefault(k) }));
            foreach (var p in projects)
            {
                var root = new TreeViewItem
                {
                    Header = TypeCell(db, p.Product),
                    IsExpanded = true
                };
                var parents = new TreeViewItem[14];
                parents[0] = root;
                foreach (var m in plan.Materials.Where(v => v.批次 == p.Id))
                {
                    var branch = new TreeViewItem
                    {
                        Header = TypeCell(db, m.ID, $"{m.材料}    需要 {m.需求}    库存 {m.库存抵扣}    余料 {m.计划产出抵扣}    自产 {m.自产}    待购 {m.缺口}"),
                        IsExpanded = m.层级 == 0
                    };
                    parents[m.层级].Items.Add(branch);
                    parents[m.层级 + 1] = branch;
                }

                flowTree.Items.Add(root);
            }

            var products = plan.Jobs.Where(j => j.产物ID == projects.First(p => p.Id == j.批次).Product).GroupBy(x => x.产物ID).ToDictionary(g => g.Key, g => g.Sum(x => x.产出));
            var finish = plan.Jobs.Select(x => x.结束小时).DefaultIfEmpty(0).Max();
            warnings.Children.Add(H("核对事项"));
            if(projects.Any(p=>p.外派中>0))warnings.Children.Add(Small("外派部分未计本机用料、成本和工时。请在我的任务核对回执。"));
            warnings.Children.Add(Small($"蓝图和产线须核实。{inputs.Count} 种发明投入已合并采购。手填库存视为已持有，差额不是利润。"));
            warnings.Children.Add(H("工期构成"));
            warnings.Children.Add(Bar("总工期", H(finish.ToString("N2") + " 小时")));
            var steps=operations.GroupBy(j=>j.工序=="制造"?(projects.First(x=>x.Id==j.批次).名称==j.目标?"最终组装":"组件制造"):j.工序)
                .Select(g=>(Kind:g.Key,Count:g.Count(),Hours:g.Sum(o=>o.完工小时-o.起始小时))).ToArray();
            foreach(var step in steps)
            {
                warnings.Children.Add(Bar(step.Kind,Small($"{step.Count} 项 · {step.Hours:N1} 线时")));
                warnings.Children.Add(Meter(step.Hours,steps.Max(x=>x.Hours)));
            }
            warnings.Children.Add(Small("线时合计可并行，总工期按最后完工时间计算。"));
            foreach(var project in projects)
            {
                var batch=plan.Jobs.Where(x=>x.批次==project.Id).ToLookup(x=>x.产物ID);
                var material=plan.Materials.Where(x=>x.批次==project.Id).ToLookup(x=>x.ID);
                var phases=operations.Where(x=>x.批次==project.Id && x.工序 is "母版拷贝" or "发明").ToArray();
                grouped.Children.Add(Bar(H($"批次 {project.Id}   {project.名称} × {project.计划量:N0}"),Small(site.名称)));
                foreach(var phase in phases)
                    grouped.Children.Add(Bar(phase.工序,phase.目标,Small($"{phase.流程:N0} 流程  ·  {phase.完工小时-phase.起始小时:N2} 小时")));
                int Group(int id){
                    if(id==project.Product)return 3;
                    if(project.自产 && db.Manufacturing.ContainsKey(id))return 2;
                    if(project.自产 && reactor!=null && db.Reactions.TryGetValue(id,out var r))
                        return r.Inputs.Keys.Any(db.Reactions.ContainsKey)?1:0;
                    return 4;
                }
                FrameworkElement ItemRow(int id){
                    var group=Group(id);
                    var demand=material[id];
                    var made=batch[id];
                    var sourcing=group<3&&!project.外购.Contains(id);
                    var title=TypeCell(db,id);title.Width=180;
                    var mode=group<3?Chips(["自产","采购"],i=>{
                        if(sourcing==(i==0))return;
                        d.Run(async ct=>{
                            var exclude=project.外购.ToHashSet();
                            if(i==1)exclude.Add(id);else exclude.Remove(id);
                            var next=project with {外购=exclude};
                            projects[projects.IndexOf(project)]=next;
                            await Compute(online,ct);tasks.SelectedItem=next;tabs.SelectedIndex=6;
                        });
                    },sourcing?0:1):(FrameworkElement)Label(group==3?"成品":"直接采购",13,Muted);
                    mode.Width=114;
                    var qty=Small(made.Any()?$"{made.Sum(x=>x.流程):N0} 流程 · {made.Count()} 作业":$"待购 {demand.Sum(x=>x.缺口):N0}");
                    qty.Width=140;
                    var hours=made.Sum(x=>x.结束小时-x.开始小时);
                    var time=Label(made.Any()?$"{hours:N2} 线时":"—",13,Blue);time.Width=110;
                    var factory=Small(group<2?reactor!.名称:group<4?site.名称:"");
                    var detail=group==3? $"外派待收 {project.外派中:N0}   ·   在制 {project.已开工:N0}   ·   已交付 {project.已交付:N0}":
                        $"需求 {demand.Sum(x=>x.需求):N0}   ·   库存 {demand.Sum(x=>x.库存抵扣):N0}   ·   余料 {demand.Sum(x=>x.计划产出抵扣):N0}   ·   自产 {demand.Sum(x=>x.自产):N0}   ·   待购 {demand.Sum(x=>x.缺口):N0}";
                    var line=Bar(title,mode,qty,time,factory);
                    line.ToolTip=detail;
                    return new Expander{Header=line,Content=Small(detail)};
                }
                string[] names=["基础反应","高级反应","组件制造","最终组装","直接采购"];
                foreach(var section in material.Select(g=>g.Key).Append(project.Product).GroupBy(Group).OrderBy(g=>g.Key)){
                    var ids=section.ToArray();
                    var rows=Col();
                    foreach(var id in ids.Take(5))rows.Children.Add(ItemRow(id));
                    if(ids.Length>5){
                        var more=new Expander{Header=$"展开其余 {ids.Length-5} 种",Margin=new(18,3,0,4)};
                        more.Expanded+=(_,_)=>more.Content??=Col(ids.Skip(5).Select(ItemRow).ToArray());
                        rows.Children.Add(more);
                    }
                    var work=ids.SelectMany(id=>batch[id]).ToArray();
                    var header=Bar(H(names[section.Key]),Small($"{ids.Length} 种   ·   {work.Length} 作业   ·   {work.Sum(x=>x.结束小时-x.开始小时):N2} 线时"));
                    grouped.Children.Add(Card(new Expander{Header=header,IsExpanded=true,Content=rows},5,"#F5F8FD"));
                }
            }
            grouped.Children.Add(Bar(d.Do("查看采购清单",Purchase,true),Small($"含发明材料共 {buy.Count} 种待购，展开行可查看库存分配。")));

            warnings.Children.Add(Small($"母版拷贝 {copyHours:0.##} 小时 · 科研单线，按最新保存的对应工序减免估算"));
            purchase.Show(buy.Select(x => new Supply(x.Key, x.Value, null, null, null)));
            var market = (Hub)trade.SelectedItem;
            var used=plan.Materials.GroupBy(x=>x.ID).ToDictionary(g=>g.Key,g=>g.Sum(x=>x.库存抵扣));
            foreach(var (key,q) in inputs)
                used[key]=Math.Min(available.GetValueOrDefault(key),used.GetValueOrDefault(key)+q);
            used=used.Where(x=>x.Value>0).ToDictionary();
            var prices=online?await c.Books(buy.Keys.Concat(products.Keys).Concat(used.Keys),market,t):[];
            decimal? held=used.Count==0 ? 0 : Manifest.Total(used.Select(x=>prices.TryGetValue(x.Key,out var q)?Quote.Match(q.Asks,x.Value+buy.GetValueOrDefault(x.Key)).Budget-(buy.ContainsKey(x.Key)?Quote.Match(q.Asks,buy[x.Key]).Budget:0):null));

            var linesOut = buy.Select(x =>
            {
                var q = prices.GetValueOrDefault(x.Key);
                var fill = q == null ? null : Quote.Match(q.Asks, x.Value);
                return new Supply(x.Key, x.Value, q?.Sell * x.Value, fill?.Complete, fill?.Budget);
            }).ToArray();
            purchase.Show(linesOut);
            decimal? budget = buy.Count == 0 ? 0 : Manifest.Total(linesOut.Select(x => x.Budget));
            var gross = Economy.Value(products, prices, 3);
            decimal? setup = null;
            if (online && site.星系ID > 0)
            {
                var indexes=await IndustryIndex.Read(c,t);
                var refs=await c.Prices(t);
                decimal? JobFee(TaskLine j)
                {
                    bool reaction=j.工序=="反应";
                    var chosen=reaction?reactor!:site;
                    var rate=indexes.SingleOrDefault(x=>x.SolarSystemId==chosen.星系ID)?.Rate(chosen.工序);
                    var recipe=(reaction?db.Reactions:db.Manufacturing)[j.产物ID];
                    return Manifest.Total(recipe.Inputs.Select(k=>refs.GetValueOrDefault(k.Key)?.AdjustedPrice*k.Value*j.流程))*chosen.InstallationRate(db,rate);
                }
                setup=Manifest.Total(plan.Jobs.Select(JobFee));
            }

            var cost=Fees();
            var freight=cost.Freight==0?0:cost.Freight*((buy.Count==0?0:Economy.Volume(db,buy))+Economy.Volume(db,products));
            decimal? blueprint=cost.Blueprint+(attempts>0?(cost.Copy+cost.Invention)*attempts:0);
            var delta=gross*(1-cost.Tax/100)-budget-setup-freight-blueprint-held;
            estimate.Children.Clear();
            estimate.Children.Add(Strip(Metric("即售估值",Big(Compact(gross)),"税 "+cost.Tax+"%"),Metric("净采购预算",Big(Compact(budget)),buy.Count+" 种"),Metric("制造安装费",Big(Compact(setup)),site.名称),Metric("情景差额",Big(Compact(delta)),"含库存重置成本")));
            warnings.Children.Add(H("收支构成"));
            foreach(var (title,value) in new (string,decimal?)[]{("即售收入",gross),("采购",-budget),("安装",-setup),("交易税",-gross*cost.Tax/100),("库存重置",-held),("运输",-freight),("蓝图与发明",-blueprint),("情景差额",delta)})
                warnings.Children.Add(Bar(title,Small(Money(value))));
            warnings.Children.Add(H("成本明细"));
            warnings.Children.Add(Small($"库存 {Money(held)} · 运费 {Money(freight)} · 蓝图与发明 {Money(blueprint)} · 尝试 {attempts} 次 · 母版拷贝 {Money(copyHours)} 小时"));
            tabs.SelectedIndex=online?2:0;
            d.Say("整单预算及库存按合并需求计算。拷贝和发明费用取成本参数，未核实工厂、指数、调整价或深度不足时差额留空。");

        }

        void Save(bool adopt)
        {
            if (projects.Count == 0 || last == null)
                throw new ArgumentException("请先生成排程");
            var name = Field("", 228);
            var outList = adopt ? plans : saved;
            d.Drawer(adopt ? "保存为生产项目" : "另存为方案", Col(Bar("名称", name), H("生产目标"), Label(string.Join("   ", projects.Select(x => x.名称 + " × " + x.计划量))), Small("本机保存。生产项目可分阶段标记采购、开工和交付。"), d.Do("确认保存", () =>
            {
                if (string.IsNullOrWhiteSpace(name.Text) || outList.Any(x => x.名称 == name.Text.Trim()))
                    throw new ArgumentException("名称不能为空或重复");
                var row = new Campaign(name.Text.Trim(), projects.ToArray(), Stock(), (int)CountOf(lines, 1, 256), Factory(), Utc(DateTimeOffset.UtcNow))
                {
                    Inventions = choices.ToArray(),Process=chain.SelectedItem as FactoryProfile,Expenses=Fees(),状态=Progress(projects,last.Buy.Count==0)
                };
                outList.Add(row);
                d.CloseSheet();
                if (adopt){completed.AddRange(confirmations);confirmations.Clear();opened=row;Remember();Home();}
                else Remember();
            }, true)), 590, true);
        }

        void Load(Campaign p)
        {
            confirmations.Clear();opened=plans.Contains(p)?p:null;
            costs.Clear();if(p.Expenses!=null)costs.Add(p.Expenses);
            projects.Clear();
            projects.AddRange(p.Targets);
            choices.Clear();
            choices.AddRange(p.Inventions);
            stock.Text = Manifest.Text(db, p.Stock);
            site.ItemsSource = FactoryProfile.Manufacturing(c).Append(p.Factory).Distinct().ToArray();
            site.SelectedItem = p.Factory;
            lines.Text = p.Slots.ToString();
            Edit();
            if(p.Process==null)chain.SelectedIndex=0;else {chain.ItemsSource=chain.Items.Cast<object>().Append(p.Process).Distinct().ToArray();chain.SelectedItem=p.Process;}
        }

        var parameters=Card(Col(Bar("产品", target, "总流程", lots, "ME", me, "TE", te, make, d.Do("解码器", InventionList), d.Do("添加目标", () => Add(false), true), d.Do("更新所选", () => Add(true))), Bar("固定外购", locked, "工厂", site, "产线", lines, trade,chain, d.Do("库存来源", Inventory), d.Go("试排", ct => Compute(false, ct)), d.Go("重算报价", ct => Compute(true, ct), true)), tasks));
        var expand=new Expander{Header="生产目标与参数",Content=parameters,IsExpanded=true};
        var editor=Stack(Sidebar(Card(tabs), Card(Scroll(warnings)), 306),expand,estimate);
        tabs.SelectionChanged+=(_,e)=>{
            if(e.OriginalSource!=tabs)return;
            expand.IsExpanded=tabs.SelectedIndex is not (5 or 6);
            estimate.Visibility=expand.IsExpanded?Visibility.Visible:Visibility.Collapsed;
        };
        chain.SelectionChanged+=(_,_)=>Invalidate();
        void Edit()
        {
            var selectedChain=chain.SelectedItem as FactoryProfile;
            chain.ItemsSource=c.List<FactoryProfile>("factories").Where(x=>x.工序=="reaction").Cast<object>().Concat(selectedChain==null?[]:[selectedChain]).Distinct().Prepend("外购反应材料").ToArray();
            chain.SelectedItem=selectedChain;if(chain.SelectedIndex<0)chain.SelectedIndex=0;
            var f = Factory();
            var all = FactoryProfile.Manufacturing(c).Append(f).Distinct().ToArray();
            var slots = lines.Text;
            site.ItemsSource = all;
            site.SelectedItem = f;
            lines.Text = slots;
            actions.Children.Clear();
            actions.Children.Add(Bar(d.Do("‹ 退出规划", Home), H("生产规划"),saveState, d.Do("角色与蓝图",Assign),d.Go("批量指派",AutoAssign),d.Go("同步工单",SyncJobs),d.Go("集中核对交付",DeliveryReview),d.Do("成本参数",Options), d.Do("采购清单", Purchase), d.Do("另存为方案", () => Save(false)), d.Do("转为生产项目", () => Save(true), true)));
            actions.Children.Add(Bar(d.Do("我的任务",Board,true),d.Do("领料与入库",()=>Workshop()),d.Do("生产登记",Record),d.Do("补蓝图",SupplyPrint),d.Do("子件效率",Parts),d.Do("分组规划",()=>tabs.SelectedIndex=6),d.Do("时间线",()=>tabs.SelectedItem=tabs.Items[5]),d.Do("复制工序",()=>{if(last==null)throw new ArgumentException("请先试排");d.Copy(Reports.SerializeRows(stage.Items.OfType<Operation>()));})));
            if(opened!=null)actions.Children.Add(Bar(Small("当前项目 · "+opened.名称),d.Do("更新项目",UpdateOpened,true)));
            view.Content = editor;
            Invalidate();
        }

        void Home()
        {
            var dashboard = Sheet();
            var templates = Sheet();
            void Show(DataGrid g, List<Campaign> list, bool project)
            {
                g.TextCol("名称", "名称", -1);
                g.Cell<Campaign>("生产目标", 236, x => Small(string.Join("、", x.Targets.Select(t => t.名称))));
                g.TextCol("产线", "Slots", 70);
                g.Cell<Campaign>("工厂", 155, x => Small(x.Factory.名称));
                g.TextCol("状态", "状态", 100);
                g.TextCol("建立时间 UTC", "建立时间", 162);
                g.Cell<Campaign>("操作", 150, x => Bar(Link("打开", () => Load(x)), Link(project ? "推进" : "移除", () =>
                {
                    if(project){
                        Load(x);
                        tasks.SelectedItem=projects.FirstOrDefault(b=>b.已交付<b.计划量)??projects.First();
                        Record();return;
                    }
                    list.Remove(x);
                    g.Show(list);
                })));
                g.Show(list);
            }

            Show(dashboard, plans, true);
            Show(templates, saved, false);
            actions.Children.Clear();
            actions.Children.Add(Bar(H("个人"),d.Do("方案交换",Share), d.Do("继续规划", Edit), d.Do("新建规划", () =>
            {
                if (projects.Count > 0)
                {
                    d.Drawer("保留现有草稿", Col(Small("如需保留请先继续规划并另存为方案。清空只影响当前草稿。"), d.Do("清空草稿并新建", () =>
                    {
                        confirmations.Clear();opened=null;projects.Clear();
                        choices.Clear();
                        stock.Clear();
                        d.CloseSheet();
                        Edit();
                    })), 525, true);
                }
                else
                    Edit();
            }, true)));
            var selection = new Picker{Adopt=(items,factory,efficiency,market)=>{
                if(projects.Count+items.Length>100)throw new ArgumentException("单个方案最多 100 批");
                var id=projects.Select(x=>x.Id).DefaultIfEmpty(0).Max()+1;
                foreach(var item in items)projects.Add(new(id++,item.ID,item.产品,item.产量,0,0,efficiency,0,true,[]));
                Edit();site.SelectedItem=factory;trade.SelectedItem=market;Invalidate();
                d.Say($"已追加 {items.Length} 个目标，请核对自产、库存和成本后试排。");
            }}.Create(c);
            var factories = new Factories().Create(c);
            var nav = Tabs(("项目", dashboard), ("方案", templates), ("选品", selection), ("我的工厂", factories));
            nav.SelectionChanged += (_, e) =>
            {
                if (e.OriginalSource == nav)
                {
                    var old = site.SelectedItem;
                    site.ItemsSource = FactoryProfile.Manufacturing(c).Append(old as FactoryProfile??FactoryProfile.Default).Distinct().ToArray();
                    site.SelectedItem = old;
                    if (site.SelectedIndex < 0)
                        site.SelectedIndex = 0;
                }
            };
            view.Content = Card(nav);
            var oldFactory=site.SelectedItem; var oldLines=lines.Text;
            site.ItemsSource=FactoryProfile.Manufacturing(c).Append(oldFactory as FactoryProfile??FactoryProfile.Default).Distinct().ToArray();
            site.SelectedItem=oldFactory??FactoryProfile.Default;
            if(site.SelectedIndex<0)site.SelectedIndex=0;
            lines.Text=oldLines;
        }

        d.Body(view, Card(actions, 5));
        var restore=draft.FirstOrDefault();
        Home();
        if(restore!=null){
            var selectedSite=restore.Site??FactoryProfile.Manufacturing(c).FirstOrDefault(x=>x.名称==restore.Factory)??FactoryProfile.Default;
            site.ItemsSource=FactoryProfile.Manufacturing(c).Append(selectedSite).Distinct().ToArray();site.SelectedItem=selectedSite;
            if(restore.Reaction is {} reaction){chain.ItemsSource=new object[]{"外购反应材料",reaction};chain.SelectedItem=reaction;}
            stock.Text=restore.Stock;lines.Text=restore.Lines;trade.SelectedIndex=Math.Clamp(restore.Market,0,Hub.All.Length-1);
            opened=plans.FirstOrDefault(x=>x.名称==restore.Opened);
            saveState.Text="已恢复草稿";
        }
        restoring=false;
        return d;
    }

    public record Place(long 位置, string 星系, int 堆叠数);
    public record Supply(int Id, long Count, decimal? Single, decimal? Depth, decimal? Budget);
}
