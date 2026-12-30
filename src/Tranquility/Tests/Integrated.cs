using Dealer.TQ;
using System.Windows.Controls;
using System.Windows;
using System.Text.Json;
using P = Dealer.TQ.IndustryPlan;

internal static partial class Program
{
    static Asset[] HangarRows()=>
    [
        new(3293,1,60003760,true,"Hangar",1),new(3465,1,1,true,"Cargo",2),
        new(1230,80,2,false,"Cargo",3),new(1230,80,2,false,"Cargo",3),
        new(1230,20,60003760,false,"Hangar",4),new(2048,2,1,false,"Cargo",5),
        new(1230,250,60008494,false,"Hangar",6),new(34,999,60008494,false,"Hangar",7),
        new(1230,90,60011866,false,"Hangar",8),new(1230,100,1,false,"HiSlot0",9),
        new(3293,1,11,true,"Cargo",10),new(3293,1,10,true,"Cargo",11),
        new(1230,100,10,false,"Cargo",12),new(1230,500,99,false,"Cargo",13),
        new(587,1,60003760,true,"Hangar",14),new(1230,250,14,false,"Cargo",15)
    ];

    static void Integrated(Catalog db,string? folder)
    {
        using var api=new Esi(new Synthetic());
        var pilot=new Pilot(93,20,(_,_)=>Task.FromResult("synthetic"));
        var c=new Context(db,api,pilot){Members=[pilot],ResearchSeconds=(first,level)=>first*level};
        var raw=Stock.Stored(db,HangarRows());
        var group=Stock.Refinable(db,raw);
        Assert(raw.Length==6 && raw.Any(x=>x.TypeId==34),"nested containers keep manufacturing stock, reject ship, fit, orphan and cycle");
        Assert(group.Count==2 && group[60003760][1230]==100 && group[60003760][2048]==2 && group[60008494].Count==1,"aggregate before portion filter, reject duplicate asset page");
        try{Stock.Stored(db,[..HangarRows(),new(1230,9,60003760,false,"Hangar",4)]);throw new Exception("conflict");}
        catch(ArgumentException){Assert(true,"conflicting item id refused");}
        var d=new Refining().Create(c);Layout(d);Execute(d,"读取机库");
        Dictionary<int,long> Imported()=>Manifest.Parse(db,Children<TextBox>(d).Single(x=>x.AcceptsReturn && x.IsReadOnly).Text).Items;
        Assert(Imported().Count==1 && Imported()[1230]==350,"WPF automatic ore fill, two locations");
        var locations=Children<DataGrid>(d).First(g=>g.Columns.Any(x=>x.Header as string=="地点"));
        void Press(int row,int col)
        {
            var button=Children<Button>(locations.Columns[col].GetCellContent(locations.Items[row])!).Single();
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(d);
            if(d.Failed)throw new Exception(d.Message);
        }
        Press(0,1);Press(0,2);Press(0,2);Press(1,1);
        Assert(Imported()[1230]==350 && Imported()[2048]==2,"WPF ore + add all + repeat, independent sites");
        Screen(d,folder,"two-hangars");
        Execute(d,"移除此地");
        Assert(Imported().Count==1 && Imported()[1230]==250,"WPF remove location");
        Press(0,2);Execute(d,"离线精炼");
        long Trit()=>Children<DataGrid>(d).SelectMany(g=>g.Items.OfType<Refining.Output>()).Single(x=>x.Id==34).Quantity;
        var all=Trit();Execute(d,"仅选矿石");Assert(Trit()==960 && all>960,"WPF select ores after processing");
        Execute(d,"全选");Assert(Trit()==all,"WPF restore all processed inputs");
        Execute(d,"编辑清单");Execute(d,"读取机库");Assert(Imported()[1230]==350,"reread is idempotent");
        Assert(Processing.Implant([27169])==2 && Processing.Implant([27174])==3 && Processing.Implant([])==0,"current reprocessing implant mapping");
        Assert(Manifest.Parse(db,"2x Damage Control II /offline",true).Items[2048]==2 && Panels.Rename("abc\t5\tu","34")=="34\t5\tu","EFT and tabular repair");
        var r=db.Manufacturing[587];
        var p=new P.Project(1,587,"裂谷级",3,0,0,0,0,false,[]){Assigned=new(93,101,3)};
        P.Print[] prints=[new(100,r.Id,-2,1,10,20,99),new(101,r.Id,-2,3,9,14,99),new(102,r.Id,-1,-1,7,12,99)];
        Assert(P.BestPrint(r,3,prints,[])?.ItemId==101 && P.BestPrint(r,3,prints,[101])?.ItemId==102,"copy runs, original and busy print");
        Assert(P.Allocate(db,[p],[],4,true).Jobs.Count==1,"one assigned print cannot occupy concurrent lanes");
        var job=new Job(1,93,r.Id,587,2,"active",DateTimeOffset.UtcNow,1,101);
        var free9=p with {Assigned=null};
        var first9=new P.Crew(93,new(){[3380]=5,[3387]=1},[job],prints);
        var second9=new P.Crew(94,new(){[3380]=5},[],[prints[2] with {ItemId=105}]);
        var proposals9=P.Suggest(c,[free9,free9 with {Id=2},free9 with {Id=3,Claim=94},free9 with {Id=4},free9 with {Id=5,已开工=1}],
            [first9,second9],[4]);
        Assert(proposals9.Values.Select(x=>x.Assigned?.BlueprintId).SequenceEqual(new long?[]{102,105,null,null,null}),"batch assignment protects busy and short copies, workload, ownership, invention and started work");
        Assert(P.Suggest(c,[free9],[second9 with {Skills=[]},first9 with {Skills=new(){[3380]=5}}],[]).Values.Single().Assigned==null,"crew cannot bypass active skill or line limits");
        Assert(first9.空闲==1 && (first9 with {Active=[job with {Status="paused"},job with {Status="ready"}]}).空闲==0,"factory capacity counts pending delivery and paused manufacturing");
        var next=P.MatchJobs(db,[p,p with {Id=2}],[job,job,job with {JobId=2,InstallerId=999}],93);
        Assert(next[0].已开工==2 && next[1].已开工==0,"jobs match exact installer and print only once");
        var inv=db.Inventions[db.Manufacturing[db.Find("Golem")!.Id].Id];
        Assert(P.SkillMultiplier(db,inv,db.InventSkills[inv.From].Keys.ToDictionary(k=>k,k=>5))>1 && db.CopySeconds[inv.From]>0 && db.Reactions.Count>0,"CCP invention skills, copies and reactions");
        var saved=new P.Campaign("A",[p],new(){{34,100}},2,FactoryProfile.Default,"UTC");
        var clean=P.Import(db,JsonSerializer.Serialize(P.Shared(saved)));
        var part=P.Issue(p with {Assigned=null},2,125.50m);
        var toMake=P.Dispatch(part,[]).Targets.Single();
        Assert(part.待开工==1 && toMake.计划量==2 && toMake.Sent==null && P.Allocate(db,[part],[],1,true).Jobs.Last().产出==1,"partial delegation leaves only the local balance in manufacturing");
        var payable=P.Accept(part,P.ReturnLink(toMake with {已交付=1}));
        var closed=P.CloseOrder(payable);
        Assert(closed.待开工==2 && P.Payable(closed)==125.50m && P.Shared(saved with {Targets=[closed]}).Targets.Single().Closed==null,"receipt accrual survives close and is excluded from exchange");
        Assert(P.Payable(P.Accept(part with {Sent=part.Sent! with {UnitPrice=null}},P.ReturnLink(toMake with {已交付=1})))==null,"unpriced accepted dispatch payable stays unknown");
        foreach(var n in new[]{0L,2L,4L})try{P.Issue(p,n,1,2);throw new Exception("invalid lot");}catch(ArgumentException){Assert(true,"invalid dispatch amount or fractional run refused");}
        var sent=P.Issue(p);
        var partner=P.Import(db,ExchangeFile.Link("plan",JsonSerializer.Serialize(P.Dispatch(sent,[])))).Targets.Single();
        Assert(P.Allocate(db,[sent],[],1,true).Jobs.Count==0 && partner.ReplyTo==sent.Sent!.Key && partner.Sent==null && partner.Assigned==null,"delegated output not scheduled twice, dispatch carries no assignment");
        var receipt=P.ReturnLink(partner with {已交付=1});
        var once=P.Accept(sent,receipt);
        var twice=P.Accept(once,P.ReturnLink(partner with {已交付=3}));
        Assert(once.已交付==1 && once.外派中==2 && twice.已交付==3 && twice.外派中==0 && P.Shared(saved with {Targets=[partner]}).Targets[0].ReplyTo==null,"cumulative receipt increments, ordinary template strips return key");
        foreach(var test in new[]{once,P.Issue(p),sent with {Product=34},sent with {已开工=3}})
            try{P.Accept(test,receipt);throw new Exception("duplicate, wrong, stale or excessive receipt");}catch(ArgumentException){Assert(true,"invalid receipt refused");}
        var taskLink=ExchangeFile.Link("plan",JsonSerializer.Serialize(P.Dispatch(p with {已开工=1,已交付=1},[])));
        var dispatched=P.Import(db,taskLink);
        Assert(dispatched.Targets.Single() is {计划量:1,Assigned:null,已开工:0,已交付:0} && dispatched.Factory==FactoryProfile.Default && dispatched.Expenses==null,"local dispatch link strips assignments, costs and completed work");
        try{P.Import(db,ExchangeFile.Link("value","{}"));throw new Exception("wrong link type");}
        catch(ArgumentException){Assert(true,"cross-module link rejected");}
        try{P.Import(db,"evedealer://plan/v1#%");throw new Exception("damaged link");}
        catch(ArgumentException){Assert(true,"broken dispatch link refused");}
        Assert(clean.Stock.Count==0 && clean.Targets.Single().Assigned==null,"project export excludes character, prints and inventory");
        c.List<P.Campaign>("industry-execution").Add(saved);
        c.Watch("market").Add(44992);
        var contract=new Contracts().Create(c);Layout(contract);Execute(contract,"刷新");Execute(contract,"再核 30 份");
        var record=Contracts.Shelf(c).Single();
        Assert(Contracts.Unit(record)==5 && Contracts.Median([4,6,8,12])==7,"single item listing samples and median");
        Assert(Contracts.ParseId("contract:30000142//123")==123 && Contracts.ParseId("https://esi.evetech.net/contracts/public/items/123/")==123,"contract ID and official link parser");
        var offerLine=new Contracts.Content(3,34,2,true,false,null,null,null);
        Contracts.Content[] lot=[offerLine,offerLine with {TypeId=35}];
        Assert(Contracts.Includes(db,lot,"34;35","36",2)&&!Contracts.Includes(db,lot,"34","36；35",1)&&!Contracts.Includes(db,lot,"34","",3),"offer includes all quantities and rejects any exclusions");
        Assert(Contracts.Includes(db,lot,"34×2;35*1","",10) && !Contracts.Includes(db,lot,"34×3;35*1","",1),"shelf per-item quantities override shared minimum");
        Assert(Contracts.Premium(12,10)==20 && Contracts.Premium(null,10)==null && Contracts.Premium(12,0)==null,"BPC seller premium guards missing benchmarks");
        var clock8=DateTimeOffset.UtcNow;
        Assert(!Contracts.Live(record with {Seen=clock8.AddMinutes(1)},clock8) && !Contracts.Live(record with {Seen=clock8.AddHours(-1)},clock8) && Contracts.Live(record with {Seen=clock8},clock8),"shelf coverage excludes future or expired observations");
        Assert(Contracts.Rotation([1,2,3],[new(1,DateTimeOffset.UtcNow,1,1,1)]).SequenceEqual([2,3,1]),"contract scan prefers unchecked regions");
        Assert(Contracts.Risk([10,10,30]).Contains("两倍")&&Contracts.Risk([]).Contains("无")&&Contracts.HaulNet(80,3,10)==60&&Contracts.HaulNet(80,0,10)==null,"copy spread and unknown haul route");
        var bpc=new Contracts.Content(2,123,1,true,true,2,4,10);
        c.List<Contracts.Sample>("shelf").Add(record with {Lines=[bpc]});
        Assert(Contracts.Comparable(c,bpc).Length==1 && Contracts.Comparable(c,bpc with {Runs=9}).Length==0,"no mixing BPC runs");
        var request=offerLine with {IsIncluded=false,Quantity=1};
        Assert(Contracts.Includes(db,[request],"34","",1,false)&&!Contracts.Includes(db,[request],"34","",1)&&!Contracts.Includes(db,[request,offerLine],"34","",2,false),"shelf direction excludes opposite-side quantities");
        Assert(new Contracts.Sweep(1,DateTimeOffset.UtcNow,10,4,0).待核==6,"contract coverage backlog");
        Assert(Contracts.IndependentMedian(c,bpc,0,record.Offer.IssuerId)==null,"seller cannot set own independent comparison");
        var orgShelf=c.List<Contracts.Sample>("shelf");
        var orgRecord=record with {Lines=[bpc],Offer=record.Offer with {ContractId=504,IssuerId=88,IssuerCorporationId=444,ForCorporation=true,Price=10}};
        orgShelf.Add(orgRecord);orgShelf.Add(orgRecord with {Offer=orgRecord.Offer with {IssuerId=89,ContractId=505,Price=100}});
        Assert(Contracts.IndependentMedian(c,bpc,0,record.Offer.IssuerId)==10 && Contracts.IndependentMedian(c,bpc,0,record.Offer.IssuerId,444)==null,"BPC corporate agent listings count once and exclude own organization");
        Assert(Contracts.Filter(db,"34;36","",1,true,true)(lot) && !Contracts.Filter(db,"35","34",1,true,false,true)([request,lot[1]]),"shelf OR terms and bilateral exclusions");
        Assert(Contracts.Estimate(lot,true,new(){[34]=2,[35]=3})==10 && Contracts.Estimate(lot,true,new(){[34]=2})==null && Contracts.Estimate([bpc],true,new(){[123]=1})==null && Contracts.Estimate([request,offerLine],false,new(){[34]=3})==3,"shelf selected direction official average excludes copies and gaps");
        Assert(Contracts.Independent(c,bpc with {Runs=5},0,record.Offer.IssuerId,null,true).SequenceEqual([1m]) && !Contracts.Independent(c,bpc with {Runs=5},0,record.Offer.IssuerId).Any(),"separate cross-run normalized BPC asking comparison by independent seller");
        Assert(Contracts.Origin(db,record.Offer with {StartLocationId=60003760})==30000142 && Contracts.Origin(db,record.Offer with {StartLocationId=null})==null,"contract shelf verified station map link only");
        var savedQuery7=new Contracts.SavedQuery("军团",1,true,"34","",2,0,null,444,true,false);
        Assert(Contracts.SellerKey(orgRecord.Offer)==-444 && Contracts.SellerKey(orgRecord.Offer with {ForCorporation=false})==orgRecord.Offer.IssuerId,"issuer table separates individuals and corporate agents");
        Assert(savedQuery7.Seller(orgRecord.Offer) && !savedQuery7.Seller(orgRecord.Offer with {ForCorporation=false}) && JsonSerializer.Deserialize<Contracts.SavedQuery>(JsonSerializer.Serialize(savedQuery7))==savedQuery7,"saved shelf query and exact corporate issuer");
        Assert(Contracts.Independent(c,bpc,0,record.Offer.IssuerId).SequenceEqual([10m]),"one independent price per corporate seller");
        Assert(Contracts.Backlog([new(1,DateTimeOffset.UtcNow,10,2,0),new(2,DateTimeOffset.UtcNow,6,1,0)],[1,1,3])==8,"subscription backlog excludes other regions and duplicates");
        orgShelf.RemoveAll(x=>x.Offer.IssuerCorporationId==444);
        Assert(new Contracts.Sweep(1,DateTimeOffset.UtcNow,20,7,0) is {覆盖率:35} stats6 && stats6.预计轮次(12)==2,"coverage shows remaining detail sweeps");
        Execute(contract,"合同货架");Execute(contract,"补齐索引");
        var est=new Appraisal().Create(c);Layout(est);Execute(est,"合同号 / 链接");
        Children<TextBox>(est).Single(x=>x.Width==310).Text="123";Execute(est,"获取并估价");Assert(true,"WPF public contract to appraisal");
        var clone=new Context(db,api,pilot);clone.Restore(c.Snapshot());
        Assert(clone.List<P.Campaign>("industry-execution").Single().Stock[34]==100 && clone.Watch("market").Contains(44992) && Contracts.Shelf(clone).Any(),"reopen portfolio, watchlist and local shelf");
        try{new Context(db,api,pilot with {Id=12}).Restore(c.Snapshot());throw new Exception("owner");}
        catch(ArgumentException){Assert(true,"foreign pilot snapshot refused");}
        var hole=db.Holes.Single(h=>h.Code=="B274");
        Assert(Wormholes.Passes(hole,hole.MaxJump+1,0,1,0,0,0)==(0,0) && Wormholes.Passes(hole,1000,1,1,hole.Stable,2000,0)==(2,2),"jump limit, other ships and regeneration");
        var here=new Market.Position(30000142,60003760,null);
        var order=new Order(1,34,60003760,true,1,1,1,30000142,"station");
        Assert(Market.Reach(order,here,0,10000002,db)=="同站" && Market.Reach(order with{Range="2"},here,3,10000002,db)=="范围外","station and range buys");
        var pi=new Planetary().Create(c);Layout(pi);Execute(pi,"同步殖民地");Execute(pi,"编辑布局");Execute(pi,"保存本地布局");Execute(pi,"关闭  ×");Execute(pi,"联合编排");Execute(pi,"读取绑定角色");Execute(pi,"分配空槽");
        Assert(Children<DataGrid>(pi).Any(g=>g.Items.OfType<Planetary.Duty>().Any(x=>x.上限==5 && x.空位==4)),"WPF PI layout and trained pilot slots");
        Assert(Planetary.Connected(new([],[new(1,2),new(2,3)],[]),1,3) && !Planetary.Connected(new([],[],[]),1,3),"planet routes require connected links");
        var model=Planetary.Model(db,9838,1,.1m,[]) with {Profit=100,Daily=10};
        Assert(Planetary.Liquidity(model,[new(default,0,0,0,3000,0)],200)==(10,2),"PI thirty-day share and payback");
        var parallel = P.Allocate(db, [p, p with { Id = 2, Assigned = null }], [], 2, false);
        Assert(parallel.Jobs.Count == 2 && parallel.Jobs.All(x => x.开始小时 == 0), "independent production can start in parallel");
        var parts=P.SplitCopies(p with {Assigned=null},r,prints,[],93,1,2);
        Assert(parts.Count==2 && parts.Sum(x=>x.计划量)==3 && parts[0].ME==10 && parts[1].Assigned?.BlueprintId==101,"BPC allocation honors per-copy runs and ME");
        var ordered=P.Allocate(db,parts,[],4,true);
        Assert(ordered.Jobs.Count==2 && ordered.Jobs[1].开始小时>=ordered.Jobs[0].结束小时,"same installer shares one free line");
        try{P.SplitCopies(p,r,prints,[101],93,1,2);throw new Exception("short");}
        catch(ArgumentException){Assert(true,"short copies and busy prints cannot start a partial batch");}
        var missing=P.SplitCopies(p,r,prints,[101],93,1,2,true);
        Assert(missing.Count==2 && missing.Sum(x=>x.计划量)==3 && missing[1].计划量==2 && missing[1].Assigned==null && P.Progress(missing)=="待补蓝图","short copies become a separate blocked task");
        try{P.Allocate(db,missing,[],1,false);throw new Exception("missing prints cannot start");}
        catch(ArgumentException ex){Assert(ex.Message.Contains("补蓝图"),"no job before shortage is resolved");}
        var done=P.Deliver(p with {已开工=3},3);
        Assert(P.Progress([done])=="已交付"&&P.Allocate(db,[done],[],1,true).Jobs.Count==0,"delivered units are not rescheduled");
        Asset[] rigs=[new(34,1,100,true,"RigSlot1",401),new(35,1,101,true,"RigSlot0",402),new(35,1,100,true,"CorpSAG1",403)];
        Assert(Factories.Rigs(db,100,rigs)==db.Name(34) && Factories.Rigs(db,999,rigs)=="未见安装记录","facility rig slots only, excludes cargo and other buildings");
        Assert(Factories.RigDiscount(1,2)==2.98m && Factories.RigDiscount(20,10)==28m,"apply effective rig factors once against hull");
        var forte=FactoryProfile.Default with {HullType=35827,附加费百分比=2};
        Assert(FactoryProfile.Hull(db,35825)==(1m,15m,.97m) && FactoryProfile.Hull(db,35826)==(1m,20m,.96m) && FactoryProfile.Hull(db,35827)==(1m,30m,.95m),"CCP SDE manufacturing structure factors");
        Assert(forte.InstallationRate(db,.1m)==.115m && forte.InstallationRate(db,null)==null && FactoryProfile.Hull(db,587)==null,"structure cost reduces index only, no missing index fallback");
        var mini=new Catalog();
        mini.Manufacturing[5]=new(101,5,1,3600,new(){{4,3}},[]);
        mini.Reactions[4]=new(102,4,2,3600,new(){{3,5}},[]);
        var end=new P.Project(1,5,"Product",1,0,0,0,0,true,[]);
        var child=new Catalog();
        child.Manufacturing[5]=new(101,5,1,3600,new(){{4,1}},[]);
        child.Manufacturing[4]=new(102,4,1,3600,new(){{3,100}},[]);
        var tuned=P.Allocate(child,[end with {Components=new(){{4,new(10,20)}}}],[],1,false);
        Assert(tuned.Buy[3]==90 && tuned.Jobs.Last().结束小时==1.8m,"component blueprint efficiency and dependency finish");
        var ownedPart=end with {Components=new(){{4,new(10,20,new(9,123,-1){Free=3,TimeFactor=.75m})}}};
        var locked=P.Allocate(child,[ownedPart,ownedPart with {Id=2}],[],5,true);
        var componentJobs=locked.Jobs.Where(x=>x.实物==123).ToArray();
        Assert(componentJobs.Length==2 && componentJobs[0].结束小时==.6m && componentJobs[1].开始小时>=.6m,"one child print serializes work even on multiple installer lanes");
        var claim=P.ClaimTask(ownedPart,9,false);
        Assert(P.ClaimTask(claim,9,true).Claim==null && claim.Claim==9,"claim and release local task");
        try{P.ClaimTask(claim,10,false);throw new Exception("double claim");}catch(ArgumentException){Assert(true,"claim cannot displace owner");}
        var share=P.Shared(saved with {Targets=[claim]});
        Assert(share.Targets.Single().Claim==null && share.Targets.Single().Components[4].Assigned==null,"no child print or owner in exchange");
        var received=P.Receive(new(){{34,2}},new(){{34,4}},new(){{34,3}});
        Assert(received[34]==5,"partial purchase receipt");
        try{P.Receive(received,new(){{34,1}},new(){{34,2}});throw new Exception("over");}catch(ArgumentException){Assert(true,"duplicate receipt refused");}
        var reactor=FactoryProfile.Default with {工序="reaction"};
        var mixed=P.Allocate(mini,[end],[],1,false,null,reactor,new(){{1,4}});
        Assert(mixed.Jobs.Count==2 && mixed.Jobs[0].工序=="反应" && mixed.Jobs[1].开始小时==4 && mixed.Buy[3]==10,"reaction precedes build with a later invention release");
        Assert(P.Allocate(mini,[end with {外购=[4]}],[],2,true,null,reactor).Buy[4]==3,"forced purchase overrides reaction");
        Assert(Picker.NetMaterials([new(){{34,10}},new(){{34,20},{35,10}}],new(){{34,15},{35,20}}).Single().Value==15,"combined needs consume shared stock once");
        Assert(db.ResearchME[r.Id]>0 && db.ResearchTE[r.Id]>0,"both SDE research times present");
        var prod=new P().Create(c);Layout(prod);
        Screen(prod,folder,"production-project");
        var dashboard=Children<DataGrid>(prod).First(g=>g.Items.OfType<P.Campaign>().Any());
        var cell=dashboard.Columns.Last().GetCellContent(dashboard.Items[0])!;
        Children<Button>(cell).Last().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Layout(prod);
        Execute(prod,"关闭  ×");
        var targets=Children<DataGrid>(prod).Single(g=>g.Items.OfType<P.Project>().Any());
        targets.SelectedIndex=0;Execute(prod,"生产登记");
        Children<TextBox>(prod).Last(x=>x.Width==95).Text="3";
        Execute(prod,"登记进度");Execute(prod,"试排");Execute(prod,"更新项目");
        Assert(c.List<P.Campaign>("industry-execution").Single().状态=="已交付","WPF project updates delivery and status together");
        Execute(prod,"时间线");
        var tc=new Context(db,api,pilot){Members=[pilot]};
        tc.List<FactoryProfile>("factories").Add(reactor with {名称="试排反应线",产线=3});
        var t2=new P().Create(tc);Layout(t2);Execute(t2,"新建规划");
        Children<TextBox>(t2).First(x=>x.Width==144).Text="Golem";
        Execute(t2,"解码器");
        Children<DataGrid>(t2).Single(g=>g.Items.OfType<P.Invent>().Any()).SelectedIndex=0;
        Execute(t2,"应用所选");Execute(t2,"添加目标");
        Children<ComboBox>(t2).First(x=>x.Width==153).SelectedIndex=1;
        Execute(t2,"试排");Execute(t2,"时间线");
        var stages=Children<DataGrid>(t2).SelectMany(g=>g.Items.OfType<P.Operation>()).ToArray();
        Assert(new[]{"母版拷贝","发明","反应","制造"}.All(name=>stages.Any(x=>x.工序==name)) && stages.Single(x=>x.工序=="发明").完工小时<=stages.Last(x=>x.目标==db.Find("Golem")!.Name).起始小时,"WPF Golem copy, invention, reactions and manufacturing");
        Screen(t2,folder,"production-timeline");
        var goalGrid=Children<DataGrid>(t2).Single(g=>g.Items.OfType<P.Project>().Any());
        goalGrid.SelectedIndex=0;
        Execute(t2,"子件效率");Screen(t2,folder,"component-me-te");
        Execute(t2,"设置");Execute(t2,"应用并重算");
        Assert(tc.List<P.Project>("production").Single().Components.Count==1 && Children<DataGrid>(t2).Any(g=>g.Items.OfType<P.Operation>().Any()),"WPF component efficiency stored on batch");
        var group9=new Context(db,api,pilot){Members=[pilot]};
        group9.List<P.Project>("production").Add(free9);
        var preview9=new P().Create(group9);Layout(preview9);Execute(preview9,"继续规划");Execute(preview9,"批量指派");
        Execute(preview9,"选中可指派");Screen(preview9,folder,"production-assign");Execute(preview9,"采用所选并试排");
        Assert(group9.List<P.Project>("production").Single().Assigned?.BlueprintId==109 && Children<DataGrid>(preview9).Any(x=>x.Items.OfType<P.Operation>().Any()),"WPF selected assignment commits and reschedules");
        var lines9=new Factories().Create(group9);Layout(lines9);Execute(lines9,"角色产线");Execute(lines9,"核对全部角色");
        var lanes9=Children<DataGrid>(lines9).Single(g=>g.Columns.Any(x=>x.Header?.ToString()=="空闲"));
        lanes9.SelectAll();Execute(lines9,"带入所选空闲线");Assert(lanes9.Items.Count==1,"WPF factory crew availability");
        var emptyPrints=new Context(db,api,pilot);
        emptyPrints.List<P.Project>("production").Add(missing.Last());
        var gapView=new P().Create(emptyPrints);Layout(gapView);Execute(gapView,"继续规划");
        Children<DataGrid>(gapView).Single(g=>g.Items.OfType<P.Project>().Any()).SelectedIndex=0;
        Execute(gapView,"补蓝图");Screen(gapView,folder,"missing-print");
        Execute(gapView,"确认已自备全部流程");Execute(gapView,"试排");
        Assert(!emptyPrints.List<P.Project>("production").Single().MissingPrint && Children<DataGrid>(gapView).Any(g=>g.Items.OfType<P.TaskLine>().Any()),"WPF manual supply resumes blocked production");
        Execute(t2,"分组规划");Screen(t2,folder,"production-groups");
        Execute(t2,"采购");
        Assert(tc.List<P.Project>("production").Single().外购.Count==1,"WPF switch a reaction to purchase and rebuild groups");
        Execute(t2,"我的任务");
        var board=Children<DataGrid>(t2).Single(g=>g.Columns.Any(col=>col.Header?.ToString()=="待开工"));
        board.SelectedIndex=0;Execute(t2,"领取");Screen(t2,folder,"production-tasks");
        Assert(tc.List<P.Project>("production").Single().Claim==pilot.Id,"WPF task ownership from pilot selector");
        board.SelectedIndex=0;Execute(t2,"释放");Execute(t2,"关闭  ×");
        Execute(t2,"采购清单");
        Assert(Children<TextBox>(t2).Any(x=>x.Height==316 && x.Text.Length>0),"WPF T2 procurement retains unquoted inputs");
        Execute(t2,"填入完整缺口");Execute(t2,"确认到货并重算");Execute(t2,"转为生产项目");
        Children<TextBox>(t2).Single(x=>x.Width==228).Text="T2 测试交付";Execute(t2,"确认保存");
        Assert(tc.List<P.Campaign>("industry-execution").Single().状态=="材料齐备","WPF receive all and save ready production project");
        var reopened=new P().Create(tc);Layout(reopened);Execute(reopened,"继续规划");Execute(reopened,"试排");Execute(reopened,"采购清单");
        Assert(Children<TextBox>(reopened).Any(x=>x.Height==316&&x.Text.Length==0),"WPF reopen draft retains receipts and reaction profile");
        var startStock7=P.Allocate(db,[p],[],1,true).Buy;
        var startResult=P.Allocate(db,[p],startStock7,1,true);
        var pickStep=P.Steps(db,p,startResult,null,0).Single();
        var posted=P.Post(p,pickStep,startStock7);
        Assert(posted.Stock.Count==0 && startStock7.Count>0 && posted.Next.已开工==3 && posted.Next.Movements!.Length==1,"withdraw local materials only after confirmation, recording all final starts");
        Assert(P.Shared(saved with {Targets=[posted.Next]}).Targets.Single().Movements==null,"local movement history stripped on share");
        try{P.Post(posted.Next,pickStep,startStock7);throw new Exception("repeated picking");}catch(ArgumentException){Assert(true,"cannot start the same finished demand twice");}
        try{P.Post(p,pickStep,[]);throw new Exception("missing stock");}catch(ArgumentException){Assert(true,"stock cannot be overdrawn");}
        var workshop=new Context(db,api,pilot){Members=[pilot]};
        workshop.List<P.Project>("production").Add(p);
        var flowView=new P().Create(workshop);Layout(flowView);Execute(flowView,"继续规划");Execute(flowView,"试排");Execute(flowView,"采购清单");
        Execute(flowView,"填入完整缺口");Execute(flowView,"确认到货并重算");Execute(flowView,"领料与入库");
        var picks=Children<DataGrid>(flowView).Single(g=>g.Columns.Any(x=>x.Header?.ToString()=="登记"));
        picks.SelectedIndex=0;Screen(flowView,folder,"production-pick");
        Execute(flowView,"确认登记并重排");
        Assert(workshop.List<P.Project>("production").Single() is {已开工:3,待开工:0} && workshop.List<P.Draft>("industry-draft").Single().Stock.Trim()=="","WPF receive materials, issue to production and replan from consumed balance");
        var p8=p with {Id=2};
        var twice8=startStock7.ToDictionary(x=>x.Key,x=>2*x.Value);
        var choices8=new[]{pickStep,pickStep with {批次=2}};
        var both8=P.IssueSteps([p,p8],choices8,twice8,null);
        Assert(both8.Stock.Count==0 && both8.Next.Sum(x=>x.已开工)==6 && P.Recorded(both8.Next[0])==null && p.已开工==0,"multi-batch issue uses combined quantities and isolates inputs");
        try{P.IssueSteps([p,p8],choices8,startStock7,null);throw new Exception("group shortage");}
        catch(ArgumentException){Assert(p.Movements==null && startStock7.Count>0,"multi-batch shortage commits nothing");}
        var cost8=P.IssueSteps([p],[pickStep],startStock7,81.25m).Next.Single();
        var delivered9=both8.Next[0] with {已开工=0,已交付=3};
        var billed9=P.FillPaid(delivered9,0,80);
        Assert(P.Balance(delivered9,100,2)==null && P.Balance(billed9,100,2)==18 && P.Balance(cost8,100,2)==null,"closeout isolates missing or uncompleted spending");
        Assert(P.Balance(p with {已交付=3,Closed=[new(Guid.NewGuid(),3,3,11)]},45,1)==11 && P.Balance(p with {已交付=3},45,1)==null,"fully outsourced ledger uses accepted value without assuming zero local costs");
        Assert(P.Recorded(cost8)==81.25m && P.MatchJobs(db,[cost8],[job],93).Single().已开工==3,"local paid entry and partial feed do not reopen issued units");
        var wave8=new Context(db,api,pilot){Members=[pilot]};
        wave8.List<P.Project>("production").AddRange([p,p8 with {Assigned=null}]);
        var screen8=new P().Create(wave8);Layout(screen8);Execute(screen8,"继续规划");Execute(screen8,"试排");Execute(screen8,"采购清单");
        Execute(screen8,"填入完整缺口");Execute(screen8,"确认到货并重算");Execute(screen8,"我的任务");
        var assignments8=Children<DataGrid>(screen8).Single(g=>g.Columns.Any(x=>x.Header?.ToString()=="待开工"));
        assignments8.SelectedIndex=0;Execute(screen8,"核对领料");
        Assert(Children<DataGrid>(screen8).Single(g=>g.Columns.Any(x=>x.Header?.ToString()=="登记")).Items.Count==1,"task drilldown limits material review to selected batch");
        Execute(screen8,"关闭  ×");Execute(screen8,"领料与入库");Execute(screen8,"全选所列");Screen(screen8,folder,"production-wave");Execute(screen8,"确认登记并重排");
        Assert(wave8.List<P.Project>("production").Sum(x=>x.已开工)==6,"WPF issue selected batches and replan once");
        var closed8=job with {Status="delivered"};
        var jobs8=P.DeliveredJobs(db,[cost8],[closed8,closed8,closed8 with {JobId=10,Runs=1},closed8 with {JobId=7,InstallerId=92},job with {JobId=15}],[]);
        Assert(jobs8.Length==2 && P.ConfirmJobs([cost8],jobs8,[]).Single().已交付==3 && P.DeliveredJobs(db,[cost8,cost8 with {Id=2}],[closed8],[]).Length==0,"ESI delivery preview deduplicates jobs and excludes ambiguous print ownership");
        try{P.ConfirmJobs([cost8],jobs8,[1]);throw new Exception("duplicate work");}
        catch(ArgumentException){Assert(cost8.已开工==3,"delivery already confirmed rejected without progress change");}
        try{P.ConfirmJobs([cost8],[..jobs8,jobs8[0] with {工单号=16}],[]);throw new Exception("excess delivery");}
        catch(ArgumentException){Assert(cost8.已交付==0,"combined deliveries cannot exceed work in progress");}
        Execute(flowView,"集中核对交付");
        var jobsGrid8=Children<DataGrid>(flowView).Single(g=>g.Items.OfType<P.Delivery>().Any());jobsGrid8.SelectAll();Screen(flowView,folder,"production-close");
        Execute(flowView,"确认交付并重排");
        Assert(workshop.List<P.Project>("production").Single() is {已开工:0,已交付:3} && workshop.List<long>("pending-delivery-confirmations").Count==2,"WPF review delivered jobs moves issued quantity to completion without reissuing");
        var active7=tc.List<P.Project>("production").Single();
        var sched7=tc.List<P.Campaign>("industry-execution").Single();
        var invent7=sched7.Inventions.Single().Value;
        var invPlan=P.Allocate(db,[active7],sched7.Stock,sched7.Slots,true,sched7.Factory,sched7.Process);
        var invSteps=P.Steps(db,active7,invPlan,invent7,invent7.预期尝试).ToArray();
        Assert(invSteps[0].登记=="发明确认" && invSteps.Last().核对=="先确认发明" && P.Steps(db,active7,invPlan,invent7,0).First().核对!="待核对","T2 final blocked pending successful invention and actual attempt entry");
        var issued7=P.Post(active7,invSteps[0],sched7.Stock);
        var child7=invSteps.First(x=>x.登记.EndsWith("入库") && x.核对=="待核对");
        var completed7=P.Post(issued7.Next,child7,issued7.Stock);
        Assert(completed7.Stock[child7.产物ID]==issued7.Stock.GetValueOrDefault(child7.产物ID)+child7.数量 && completed7.Next.已开工==0,"T2 component input consumption and output before final start");
        var stepState=issued7;
        int stepCount=0;
        while(stepState.Next.待开工>0 && stepCount++<100){
            var remainingPlan=P.Allocate(db,[stepState.Next],stepState.Stock,sched7.Slots,true,sched7.Factory,sched7.Process);
            var readyStep=P.Steps(db,stepState.Next,remainingPlan,null,0).First(x=>x.核对=="待核对");
            stepState=P.Post(stepState.Next,readyStep,stepState.Stock);
        }
        Assert(stepState.Next.已开工==active7.待开工 && stepCount>1 && P.Deliver(stepState.Next,stepState.Next.已开工).已交付==active7.计划量,"T2 full loop from invention and reactions through material movements and final delivery");
        var plant7=new Structure(9,35826,30000142,"模拟","shield_vulnerable",null,null){Services=[new("Manufacturing","offline"),new("Other","online")]};
        var site8=plant7 with {TypeId=35825,Services=[new("Manufacturing","online")]};
        Assert(Factories.InstallEstimate(db,site8,.05m,1000m,2m,DateTimeOffset.UtcNow)==1000*(.05m*FactoryProfile.Hull(db,35825)!.Value.Cost+.02m)
            && Factories.InstallEstimate(db,site8,null,1000m,2m,DateTimeOffset.UtcNow)==null && Factories.InstallEstimate(db,plant7,.05m,1000m,2m,DateTimeOffset.UtcNow)==null,"facility total EIV quote requires index and verified manufacturing");
        Assert(Factories.FacilityCheck(plant7,DateTimeOffset.UtcNow).StartsWith("暂停") && Factories.FacilityCheck(plant7 with {Services=null},DateTimeOffset.UtcNow).Contains("待核实") && Factories.FacilityCheck(plant7 with {State="hull_reinforce"},DateTimeOffset.UtcNow).Contains("增强"),"production site readiness checks manufacturing service separately from unrelated services");
        var coordinator=new Context(db,api,pilot){Members=[pilot]};
        var outgoing=coordinator.List<P.Project>("production");
        outgoing.Add(p with {Assigned=null});
        var dispatchView=new P().Create(coordinator);Layout(dispatchView);Execute(dispatchView,"继续规划");Execute(dispatchView,"我的任务");
        var external=Children<DataGrid>(dispatchView).Single(g=>g.Columns.Any(col=>col.Header?.ToString()=="待开工"));
        external.SelectedIndex=0;Execute(dispatchView,"登记外派");
        var work=P.Import(db,JsonSerializer.Serialize(P.Dispatch(outgoing.Single(),[]))).Targets.Single();
        Children<TextBox>(dispatchView).Single(x=>x.Width==265).Text=P.ReturnLink(work with {已交付=2});
        Execute(dispatchView,"核对回执");Screen(dispatchView,folder,"production-receipt");
        Assert(outgoing.Single().已交付==0,"WPF checking receipt does not commit");
        Execute(dispatchView,"确认收货");
        Assert(outgoing.Single() is {已交付:2,外派中:1},"WPF accept two of three dispatched items");
        Execute(dispatchView,"关闭  ×");Execute(dispatchView,"试排");Execute(dispatchView,"我的任务");
        external=Children<DataGrid>(dispatchView).Single(g=>g.Columns.Any(col=>col.Header?.ToString()=="待开工"));
        external.SelectedIndex=0;Execute(dispatchView,"结束外派");Execute(dispatchView,"关闭  ×");Execute(dispatchView,"试排");
        Assert(outgoing.Single() is {已交付:2,外派中:0} && Children<DataGrid>(dispatchView).Any(g=>g.Items.OfType<P.TaskLine>().Any(x=>x.产出==1)),"WPF close dispatch replans only the balance");
        var finished9=new Context(db,api,pilot){Members=[pilot]};
        var done9=finished9.List<P.Project>("production");done9.Add(delivered9);
        var costView9=new P().Create(finished9);Layout(costView9);Execute(costView9,"继续规划");Execute(costView9,"我的任务");
        Children<DataGrid>(costView9).Single(g=>g.Columns.Any(col=>col.Header?.ToString()=="待开工")).SelectedIndex=0;
        Execute(costView9,"完工核算");
        var ledger9=Children<DataGrid>(costView9).Single(g=>g.Columns.Any(col=>col.Header?.ToString()=="实付"));
        ledger9.SelectedIndex=0;Children<TextBox>(costView9).Single(x=>System.Windows.Automation.AutomationProperties.GetName(x)=="所选记录实付").Text="80";Execute(costView9,"补记实付");
        Children<TextBox>(costView9).Single(x=>System.Windows.Automation.AutomationProperties.GetName(x)=="整批净回款").Text="100";Execute(costView9,"核算收支");
        Assert(P.Recorded(done9[0])==80 && Children<TextBlock>(costView9).Any(x=>x.Text.Contains("账面结余 20")),"WPF closeout fills missing actual cost and displays balance");
        Screen(costView9,folder,"production-closeout");
        var fe=new Factories().Create(c);Layout(fe);
        var hull=Children<ComboBox>(fe).Single(x=>x.Width==146);
        hull.SelectedIndex=1;Layout(fe);
        Assert(Children<TextBox>(fe).Any(x=>x.Width==64&&x.Text=="15"),"WPF load manufacturing hull time bonus");
        hull.SelectedIndex=0;Layout(fe);
        Assert(Children<TextBox>(fe).Where(x=>x.Width==64).All(x=>x.Text=="0"),"WPF remove hull before manual rates");
        Children<ComboBox>(fe).First(x=>x.Items.Cast<object>().Any(m=>m.ToString()=="材料研究")).SelectedIndex=4;
        Execute(fe,"设施与试排");
        Children<TextBox>(fe).Last(x=>x.Width==152).Text="587";
        Children<TextBox>(fe).Last(x=>x.Width==64).Text="2";
        Execute(fe,"工序试排");
        Assert(Children<DataGrid>(fe).Any(g=>g.Items.Count==2),"WPF research by level uses one blueprint");
        Execute(fe,"关闭  ×");Execute(fe,"军团设施");Execute(fe,"读取军团设施");
        var building=Children<DataGrid>(fe).Single(x=>x.Items.Count>0&&x.Items[0].ToString()!.Contains("模拟工程站"));
        Assert(building.Items[0].ToString()!.Contains("Manufacturing 在线") && building.Items[0].ToString()!.Contains("Other 离线"),"ESI corporation structure service states");
        building.SelectedIndex=0;Screen(fe,folder,"production-facilities");Execute(fe,"带入制造参数");
        Assert(hull.SelectedIndex==2 && Children<TextBox>(fe).Any(x=>x.Width==64&&x.Text=="20"),"verified facility applied to manufacturing editor");
        var multiFit7=Manifest.Parse(db,"3x <a href=\"fitting:587:2048;2::\">fit</a>\n0x fitting:587:2048;1::",true);
        Assert(multiFit7.Items[587]==3 && multiFit7.Items[2048]==6 && multiFit7.Issues.Count==1,"quoted multi-fit DNA scales hull and equipment only for valid counts");
        var fit9=Manifest.Parse(db,"<a href=\"fitting:587:2048;2::\">fit</a> ×3\nfitting:587:2048;1:: x2\n2x fitting:587:2048;1:: x2",true);
        Assert(fit9.Items[587]==5 && fit9.Items[2048]==8 && fit9.Issues.Count==1,"suffix quantities on rich and plain fits reject double counts");
        var dna=Manifest.Parse(db,"fitting:587:2048;1:2048;2::",true);
        Assert(dna.Issues.Count==0 && dna.Items.Count==2 && dna.Items[587]==1 && dna.Items[2048]==3,"DNA quantities aggregate");
        var linked=Manifest.Parse(db,"<url=fitting:587:2048;1::>Test</url>\nDamage Control II,Antimatter Charge S x1,000",true);
        Assert(linked.Issues.Count==0&&linked.Items[2048]==2&&linked.Items[db.Find("Antimatter Charge S")!.Id]==1000&&Manifest.Parse(db,"[34,not ship]",true).Issues.Count>0,"fitting URL and compact charge separator");
        var sharedEstimate=JsonSerializer.Deserialize<Appraisal.Valuation>(Appraisal.SharedValue(db,new("prior","cash","[Rifter,private title]\nDamage Control II",1,0,"85",true)))!;
        Assert(sharedEstimate.金额==""&&!sharedEstimate.清单.Contains("private")&&Manifest.Parse(db,sharedEstimate.清单,true).Items[587]==1&&sharedEstimate.比例=="85","share estimates without fitting labels or old prices");
        var payload=JsonSerializer.Serialize(sharedEstimate);
        Assert(ExchangeFile.Unwrap("value",ExchangeFile.Link("value",payload))==payload,"offline valuation link roundtrip");
        var invalidDna=Manifest.Parse(db,"587:2048;0::",true);
        Assert(invalidDna.Items.Count==0 && invalidDna.Issues.Count==1,"reject partial invalid DNA");
        var browse9=new Context(db,api,pilot){GroupMeta=id=>id==db.MarketGroup[34]?("Minerals",0):("",0),AutoLoad=false};
        browse9.Watch("market").Add(35);
        var view9=new Market().Create(browse9);Layout(view9);
        var filter9=Children<TextBox>(view9).Single(x=>System.Windows.Automation.AutomationProperties.GetName(x)=="筛选市场目录");
        var tree9=Children<TreeView>(view9).Single();
        string GroupName9(TreeViewItem t)=>System.Windows.Automation.AutomationProperties.GetName(t);
        var roots9=tree9.Items.OfType<TreeViewItem>().Select(GroupName9).ToArray();
        Assert(roots9.Length>12 && roots9[0]=="飞行员服务" && Children<Button>(view9).Any(x=>x.Content?.ToString()==db.Name(35)),"shared market catalog ordering and existing watchlist");
        filter9.Text="Minerals";Layout(view9);
        var minerals9=Children<TreeViewItem>(tree9).First(x=>GroupName9(x)=="矿物");minerals9.IsExpanded=true;Layout(view9);
        Assert(minerals9.Items.OfType<TreeViewItem>().Any(x=>x.Tag is 34),"catalog matches English grouping, expands ancestors and shows price leaves");
        filter9.Text="三钛合金";Layout(view9);Assert(tree9.Items.OfType<TreeViewItem>().Any(x=>x.Tag is 34),"Chinese item search includes selectable quotes");
        filter9.Text="35";Layout(view9);
        var leaf9=tree9.Items.OfType<TreeViewItem>().Single(x=>x.Tag is 35);
        leaf9.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,System.Windows.Input.MouseButton.Left){RoutedEvent=Control.MouseDoubleClickEvent});
        Layout(view9);
        Assert(Children<DataGrid>(view9).Any(x=>x.Items.Count>0) && Children<TextBlock>(view9).Any(x=>x.Text.Contains("ID 35")) && Children<Button>(view9).Any(x=>x.Content as string=="★ 已关注"),"Type ID double click loads quote and synchronizes the watch button");
        Execute(view9,"全部物品");var more9=tree9.Items.OfType<Button>().Single();more9.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert(tree9.Items.OfType<TreeViewItem>().Count()==160 && filter9.Text=="","market directory pages all items on demand");
        Execute(view9,"全部收起");Screen(view9,folder,"market-catalog");
        Assert(tree9.Items.OfType<TreeViewItem>().Select(GroupName9).SequenceEqual(roots9) && !tree9.Items.OfType<TreeViewItem>().Any(x=>x.IsExpanded) && browse9.Watch("market").SetEquals([35L]),"fold restores directory without clearing follows");
        var kit9=new Market.Set("防御","34 1"){Alias="Rifter A"};
        Assert(JsonSerializer.Deserialize<Market.Set>(JsonSerializer.Serialize(kit9))!.Matches("rifter") && !new Market.Set(kit9.Name,kit9.Content).Matches("rifter"),"local aliases searchable after reload and excluded from exported copy");
        Assert(Market.Npc(5,5,10,10)==(3.375m,1m) && Market.Npc(0,0,-10,-10)==(7.5m,3.5m),"NPC station skill and standing rate boundaries");
        var deltaSet=Market.SetDelta(db,"587 2\n34 1","587 1\n35 4");
        Assert(deltaSet[587]==-1 && deltaSet[34]==-1 && deltaSet[35]==4,"candidate additions and removals");
        var rules=Refining.ReadRules(db,"1230 85%\n34\t0");
        Assert(rules.Length==2 && rules[0].收购百分比==85 && rules[1].收购百分比==0,"buyback paste keeps refusal");
        try{Refining.ReadRules(db,"34 85\n34 90");throw new Exception("duplicate");}
        catch(ArgumentException){Assert(true,"duplicate import refused");}
        var lots=Refining.ReadRules(db,"1230 85%@100-200");
        Assert(Refining.Offer(lots,1230,100,99)==0 && Refining.Offer(lots,1230,100,100)==.85m && Refining.Offer(lots,1230,100,201)==0 &&
            Refining.ReadRules(db,"1230 "+lots[0].Terms).Single()==lots[0],"buyback batch boundaries and roundtrip");
        Assert(Refining.CompareRules(lots,rules).Select(x=>x.变化).SequenceEqual(["替换","新增"]) && Refining.CompareRules(lots,Refining.ReadRules(db,"1230 0")).Single().变化=="改为拒收","preview buyback replacement, added and rejected rules without applying");
        var fixedRule=Refining.ReadRules(db,"1230 =123.5@10-20").Single();
        Assert(Refining.ReadRules(db,"1230 "+fixedRule.Terms).Single()==fixedRule &&
            Refining.Simulate(db,new(1230,10,0,0,[]),[],0,0,0,fixedRule).Net[3]==1235 &&
            Refining.Simulate(db,new(1230,21,0,0,[]),[],0,0,0,fixedRule).Net[3]==null,"manual fixed buyback only for accepted lots without injecting market prices");
        try{Refining.ReadRules(db,"1230 =100%");throw new Exception("ambiguous fixed price");}catch(ArgumentException){Assert(true,"mixed price syntax refused");}
        var pack7=new Refining.Sale(1230,10,new(1230,10,0,0,[]),[100,null,130,null],[10,null,1,10]);
        var allocated8=Refining.SplitFee([10m,20m,null,30m],1);
        Assert(allocated8[0]==9.84m && allocated8[1]==19.67m && allocated8[2]==null && allocated8.Sum()==59m,"buyback expense split reconciles to whole and leaves unknowns");
        Assert(Refining.PackedNet(pack7,2)==110 && Refining.PackedNet(pack7 with {Volumes=[null,null,null,null]},2)==null,"compression charges by uncompressed volume and preserves missing sizes");
        Assert(Refining.Payout([120,null,60],10)==170 && Refining.Payout([null],10)==null,"refining fee charged once on accepted lots only");
        var eft8=Manifest.Parse(db,"3x [Rifter, Wing]\nDamage Control II x2\n\n[Empty High slot]\n[Rifter, B]\nDamage Control II",true);
        Assert(eft8.Issues.Count==0 && eft8.Items[587]==4 && eft8.Items[2048]==7,"EFT fleet multiplier resets at next heading");
        var bad8=Manifest.Parse(db,"0x [Rifter, Bad]\nDamage Control II\n[Rifter, A]",true);
        Assert(bad8.Items.Count==1 && bad8.Items[587]==1 && bad8.Issues.Count==1,"invalid EFT batch excluded until valid next fit");
        var gameLinks=Manifest.Parse(db,"<url=showinfo:2048//10001>错误显示名</url> ×1,500\n<url=showinfo:0>未知</url>",true);
        var rich6=Manifest.Parse(db,"<a href=\"showinfo:34//678\">test</a> x15\n<url='showinfo:35'>title</url> ×4\n<url=showinfo:34>bad</url> 1,,3",true);
        Assert(rich6.Items[34]==15 && rich6.Items[35]==4 && rich6.Issues.Count==1,"quoted rich item links and malformed grouping");
        Assert(gameLinks.Items[2048]==1500 && gameLinks.Issues.Count==1,"showinfo uses numeric ID, not the visible title or instance");
        var lossRow=Wormholes.LossSample(new(17,default,11,new(587,1,2,3,[new(34,0,2,1,[new(35,0,1,0,null)])])));
        var stamp=new DateTimeOffset(2026,1,1,12,0,0,TimeSpan.Zero);
        Assert(Wormholes.RecentEvidence("2025-12-25 12:00",stamp,7) && !Wormholes.RecentEvidence("2026-01-01 12:01",stamp,7) && !Wormholes.RecentEvidence("invalid",stamp,7),"manual evidence UTC boundary and future exclusion");
        Assert(Wormholes.ByHour([lossRow with {Time=stamp},lossRow with {Time=stamp.AddHours(-1)}],12).Length==1,"UTC detail hour filter");
        var trialInputs=new List<Wormholes.TrialInput>();
        foreach(int targetId in new[]{1,2,1})Wormholes.SaveInput(trialInputs,new(3,targetId,42,trialInputs.Count,1));
        Assert(trialInputs.Count==2 && trialInputs.Last().Base==2,"effect comparison inputs isolated by ordered systems and attribute");
        var leg=new Wormholes.Scan("A","XYZ","K162","B","2026-01-01 11:00","手动确认");
        Wormholes.Scan[] legs=[leg,leg with {星系="B",目标="C"},leg with {目标="C",最后确认UTC="2026-01-01 08:00"}];
        Assert(Wormholes.Chain(legs,"A","C",stamp,2).Length==2 && Wormholes.Chain(legs,"C","A",stamp,2).Length==0,"wormholes confirmed direction and cutoff");
        Assert(Wormholes.ApplyEffect(50,-20,1)==40 && Wormholes.ApplyEffect(50,null,2)==null && Wormholes.ApplyEffect(50,.5m,2)==25 && Wormholes.ApplyEffect(50,1,3)==51,"manual effect modes and unknown");
        Assert(Wormholes.Windowed([lossRow with {Time=stamp},lossRow with {Kill=3,Time=stamp.AddDays(-8)}],lossRow.System,stamp,7).Length==1,"wormhole activity time window");
        var compare7=new Wormholes.Trial(1,"test",10,"%",8,10);
        Assert(compare7.相对对照百分比==-20 && (compare7 with {对照结果=0}).相对对照百分比==null && (compare7 with {当前结果=null}).相对对照百分比==null,"effect differences preserve unknown and zero reference");
        Assert(Wormholes.Windowed([lossRow with {Time=stamp.AddDays(-2)},lossRow with {Kill=3,Time=stamp.AddDays(-5)}],lossRow.System,stamp,3).Length==1,"custom three-day wormhole activity");
        Assert(Wormholes.Neighbours(legs,"B").Count()==2 && Wormholes.Neighbours(legs,"A").Count()==1,"both directions of observed chain without inferred reverse exit");
        Assert(Wormholes.SharedDays([new("A","建筑记录","test","2026-01-01 12:00")],[lossRow with {Time=stamp},lossRow with {Time=stamp}])==1,"shared observation and loss days deduplicated in UTC");
        var slots=Wormholes.Hours(db,[lossRow with {Time=stamp},lossRow with {Time=stamp},lossRow with {Time=stamp.AddDays(-1),Kill=92}]);
        Assert(Wormholes.EffectHint("伤害倍增系数",1488,.78m).Contains("-22%") && Wormholes.EffectHint("未知",2000,1)=="按原值核对","interpreted multiplier and unknown anomaly attributes");
        Assert(Wormholes.Residence([new("A","建筑记录","a","2026-01-01 18:00"),new("A","建筑记录","b","2026-01-02 03:00")]).Contains("跨日") && Wormholes.Residence([new("A","军团活动","a","2026-01-01")])=="无建筑记录","separate observed structures by day without claiming residency");
        Assert(Wormholes.Pending([new(1,"a"),new(2,"b"),new(3,"c"),new(3,"c"),new(4,"d")],[lossRow with {Kill=4}],2).Select(x=>x.KillmailId).SequenceEqual([3L,2L]),"limited multi-pilot loss queue resumes newest unseen unique details");
        Assert(Wormholes.Difference(null,2)=="当前缺失" && Wormholes.Difference(0,0)=="相同" && Wormholes.Difference(-1,0)=="不同","effect diff preserves zero and missing sides");
        Assert(slots[12].工作日损失==2 && slots[12].周末损失==0 && slots[12].活跃周数==1,"wormhole weekday and weekly activity deduplicate across ISO year");
        Assert(Wormholes.Neighbours([leg,leg with {星系="B",目标="A",信号="C"}],"A",2,"k162").Single().信号=="C" && !Wormholes.Neighbours([leg],"A",1,"ABC").Any(),"directional source filter requires observed side and hole type");
        Assert(Wormholes.Direction(leg,legs)=="未观察" && Wormholes.Direction(leg,[leg with {星系="B",目标="A"}]).Contains("XYZ"),"observed reverse signature without implicit links");
        Assert(Wormholes.ActiveWeeks([stamp.UtcDateTime,stamp.AddDays(-1).UtcDateTime,stamp.AddDays(7).UtcDateTime])==2,"weekly observations use ISO year without duplicate weeks");
        Assert(slots.Length==24 && slots[12] is {样本:2,出现日:2,军团数:1},"hourly unique UTC days and kills");
        Assert(Wormholes.ConfirmedExits(legs,"A","K162")==0 && Wormholes.ConfirmedExits([leg with {类型="B274"}],"A","b274")==1,"only manually matched outbound types count");
        Dictionary<int,Price> pricesForLoss=new(){{34,new(34,1,null)},{35,new(35,3,null)}};
        Assert(lossRow.Alliance==2 && Wormholes.ContentsValue(lossRow.Destroyed,pricesForLoss)==5 && Wormholes.ContentsValue(lossRow.Dropped,pricesForLoss)==1 && Wormholes.ContentsValue(lossRow.Destroyed,[])==null,"kill sample containers and missing quotes");
        var schema=db.PI.Values.First();
        Planetary.Pin PinAt(long id,int? job)=>new(id,0,0,0,job,null,null,[],null,null);
        var routing=new Planetary.Layout([PinAt(1,schema.Id),PinAt(2,null)],[new(1,2)],[..schema.Inputs.Keys.Select(id=>new Planetary.Flow(2,1,id,1)),new(1,2,schema.Product,1)]);
        Assert(Planetary.RouteGaps(db,routing)==(0,0) && Planetary.RouteGaps(db,routing with {Routes=[new(2,1,schema.Product,1)]})==(schema.Inputs.Count,1),"PI routing follows material and direction");
        var startTime=DateTimeOffset.UtcNow;
        var pump=PinAt(3,null) with {ExtractorDetails=new(2389,3600,40),ExpiryTime=startTime.AddHours(1)};
        var port=PinAt(2,null) with {TypeId=db.Items.Values.First(x=>x.En.Contains("Launchpad",StringComparison.OrdinalIgnoreCase)).Id};
        var extractorOnly=new Planetary.Layout([pump,port],[new(3,2)],[new(3,2,2389,40)]);
        var outlook=Planetary.Review(db,new(123,93,30000142,"barren",1,startTime,2),extractorOnly,2,100,0,0,0,new(){{2389,10}},startTime);
        Assert(decimal.Round(outlook.预计周期净值??-1,2)==400&&decimal.Round(outlook.每日净值??-1,2)==200,"PI projected net stops at extractor expiry");
        Assert(outlook.最早维护小时==1 && outlook.建议维护UTC==startTime.UtcDateTime.AddHours(1),"PI exact first service time from extraction expiry");
        var owner=new Planetary.Colony(123,93,30000142,"barren",1,startTime,2);
        var overload=Planetary.Traffic(db,123,extractorOnly,999,[new(123,2,3,.01m)]).ToArray();
        var risky=Planetary.Review(db,owner,extractorOnly,2,100,0,0,0,new(){{2389,10}},startTime,overload);
        Assert(overload.Single().负载百分比>100 && risky.预计周期净值==null && risky.风险管线==1 && risky.建议=="先核对管线","custom link capacity overrides default and blocks PI valuation");
        Planetary.Shipment Supply(long planet,long n)=>new("Jita",planet,"PI",0,0,0,Math.Max(-n,0),Math.Max(n,0),null,null,null,null){TypeId=2389};
        var moved=Planetary.Transfers(db,[(owner,Supply(123,7)),(owner with {PlanetId=1},Supply(1,-4)),(owner with {PlanetId=2},Supply(2,-5)),(owner with {PlanetId=3,OwnerId=7},Supply(3,5))]).ToArray();
        Assert(Planetary.Loads([moved[0] with {体积=9},moved[0] with {体积=8}],10).Single().最少趟数==2 && Planetary.Loads([moved[0] with {体积=null}],10).Single().最少趟数==null,"PI loads grouped by endpoints, unknown size blocks trips");
        Assert(risky.最早维护小时==0 && risky.建议维护UTC==startTime.UtcDateTime,"PI unsafe route requires immediate review");
        var nets7=Planetary.Remaining([Supply(1,-4),Supply(2,-5)],moved);
        Assert(nets7.Sum(x=>x.仍需采购)==2 && nets7.Sum(x=>x.调入)==7,"transfer-adjusted PI purchasing leaves only unfilled demand");
        Assert(Planetary.Urgency(outlook with {提前提醒UTC=startTime.UtcDateTime},startTime.UtcDateTime)=="提醒期内" && Planetary.Urgency(risky,startTime.UtcDateTime)=="立即处理","PI maintenance queue separates warning and due");
        Assert(Planetary.CargoCost(db,new(1,"?",-1,5,2,3),3)==null && Planetary.CargoCost(db,new(1,"?",-1,5,5,0),3)==0,"PI inbound freight after transfer preserves unknown volume");
        var pickups9=Planetary.Pickups([moved[0] with {体积=6},moved[1] with {体积=4}],10).Single();
        Assert(pickups9 is {目的地数:2,分送趟数:2,合并趟数下限:1} && Planetary.Pickups([moved[0] with {体积=null}],10).Single().合并趟数下限==null,"multi-drop PI load bound and unknown volume");
        var ok8=new Planetary.Service(1,1,0,0,48,48,1,1,0,1,1,0,0,2,2);
        Assert(Planetary.FirstEvent(ok8 with {建议维护UTC=startTime.UtcDateTime,采集剩余小时=48})=="断料、满仓、采集到期","simultaneous PI direct warning reasons");
        Assert(Planetary.ChargeTrips(ok8,2).每日净值==-2 && Planetary.ChargeTrips(ok8 with {补货趟数=null},2).每日净值==null,"PI fixed trip charges include each direction and retain unknown");
        Assert(Planetary.Preferred([ok8,ok8 with {维护天数=3,每日净值=5},ok8 with {维护天数=2}])?.维护天数==2 && Planetary.Preferred([ok8 with {每日净值=null}])==null,"PI comparable plans exclude unsustainable intervals and missing net");
        Assert(Planetary.Alert(outlook,startTime,5)==startTime.UtcDateTime && Planetary.Alert(outlook,startTime,0)==outlook.建议维护UTC && Planetary.Alert(outlook with {建议维护UTC=null},startTime,2)==null,"PI notice lead clamps to now and preserves unknown timing");
        Assert(Planetary.Review(db,owner,extractorOnly,30,100,0,0,0,new(){{2389,10}},startTime).维护天数==30,"custom PI horizon through thirty days");
        Assert(moved.Sum(x=>x.数量)==7 && moved.All(x=>x.来源==123) && moved[0].目标==2,"same owner and system surplus matched once, largest shortage first");
        var chain=new Planetary.Layout([pump,PinAt(2,null),PinAt(1,65) with {Contents=[new(2389,40)]}],
            [new(3,2),new(2,1)],[new(3,1,2389,40,[2])]);
        Assert(Planetary.Traffic(db,123,chain,.01m).Count(x=>x.校验=="超过阈值")==2,"PI waypoint volume counted on both physical links");
        Assert(Planetary.Forecast(db,chain,startTime).Any(x=>x.编号==1 && x.库存==40 && x.断料小时==2),"PI expiry stops downstream inflow before shortage");
        var fit=Manifest.Parse(db,"[Rifter, training]\n[Empty High slot]\n2x Damage Control II, Antimatter Charge S x100 /offline",true);
        Assert(fit.Issues.Count==0 && fit.Items.Count==3 && fit.Items[587]==1 && fit.Items[db.Find("Damage Control II")!.Id]==2 && fit.Items[db.Find("Antimatter Charge S")!.Id]==100,"EFT module and charge counts stay distinct");
        Assert(Stock.Eligibility(db,1230,99).StartsWith("不足") && Stock.Eligibility(db,1230,100)=="符合静态配方" && Stock.Eligibility(db,34,200)=="无精炼配方","refining reason for small lots and missing recipes");
        Assert(Refining.Offer([new(1230,"ore",0)],1230,90)==0 && Refining.Offer([new(1230,"ore",80)],1230,90)==.8m,"buyback refusal and override");
        Execute(pi,"关闭  ×");Execute(pi,"维护核对");
        Screen(pi,folder,"pi-service");
        Assert(Children<DataGrid>(pi).Any(g=>g.Items.OfType<Planetary.Service>().Count()==3),"WPF maintenance comparison across three horizons");
        var now=DateTimeOffset.UtcNow;
        Wormholes.Observe(c,new([new(1,2,1,0)],1,now.AddMinutes(30)),now);
        Wormholes.Observe(c,new([new(1,2,1,0)],1,now.AddMinutes(30)),now);
        Assert(c.List<Wormholes.LossHour>("system-loss-samples").Count==1,"system kills with identical expiry not counted twice");
        Assert(Contracts.Comparable(c,bpc,record.Offer.ContractId).Length==0,"a BPC offer cannot price itself");
        c.List<int>("contract-watch").Add(10000002);
        Contracts.Maintain(c,default).GetAwaiter().GetResult();
        Assert(c.List<Contracts.Sweep>("contract-coverage").Single().有效合同==1 && !c.Scanning,"regional refresh tracks coverage");
        var hits=new List<Market.AlertHit>();var alarm=new Market.Ping(34,10000002,60003760,"Tritanium",1,null);
        var book=Quote.From([order],60003760);
        var watch9=new Context(db,api,pilot);var alerts9=watch9.List<Market.Ping>("market-alarm");
        alerts9.Add(alarm with {暂停=true});Assert(!Session.HasMonitor(watch9.Snapshot(),93),"do not load dormant market monitors");
        alerts9.Add(alarm);Assert(Session.HasMonitor(watch9.Snapshot(),93) && !Session.HasMonitor(watch9.Snapshot(),94),"restore saved active reminder for matching pilot only");
        alerts9.Clear();watch9.List<int>("contract-watch").Add(1);Assert(Session.HasMonitor(watch9.Snapshot(),93),"restore contracts independently of price alerts");
        Assert(Market.CheckAlert(hits,alarm,book,now) && !Market.CheckAlert(hits,alarm,book,now.AddMinutes(5)) && hits.Count==1,"same price alert is deduplicated");
        Assert(!Market.CheckAlert(hits,alarm with {暂停=true},book,now.AddDays(1))&&Market.CheckAlert(hits,alarm with {间隔分钟=10},book,now.AddMinutes(10)),"market alert pause and configurable interval");
        Market.MarkRead(hits,hits.Take(1));
        Assert(hits.Count==2 && hits[0].已读 && !hits[1].已读 && !Market.CheckAlert(hits,alarm,book,now.AddMinutes(11)),"mark subset read without resetting alert cooldown");
        var dual8=new List<Market.AlertHit>();var pair8=alarm with {卖单低于=10};
        Quote Both8(decimal ask)=>new(book.Bids,[order with {IsBuyOrder=false,Price=ask}]);
        Assert(Market.CheckAlert(dual8,pair8,Both8(8),now) && !Market.CheckAlert(dual8,pair8,Both8(11),now.AddMinutes(1)) &&
            Market.CheckAlert(dual8,pair8,Both8(8),now.AddMinutes(2)) && dual8.Last().条件=="卖单低于" &&
            !Market.CheckAlert(dual8,pair8,book,now.AddMinutes(3)),"bid and ask cool down and rearm independently");
        Assert(Market.MarginAt(12,10,100,.1m,.01m,2,1)==5 && Market.MarginAt(12,10,null,.1m,.01m,2,1)==null,"listing margin counts minimum and modification only once");
        var extra8=Market.MissingSet(db,"34 3\n35 4","34 5\n35 2\n36 4");
        Assert(extra8.Count==2 && extra8[34]==2 && extra8[36]==4,"positive loadout difference only for procurement");
        var reconfigured=hits.ToList();
        Assert(Market.CheckAlert(reconfigured,alarm with {买单到达=.9m},book,now.AddMinutes(11)) && reconfigured.Last().买入阈值==.9m,"changed threshold has independent reminder history");
        Assert(Market.Supplement(db,"34 2\n35 5","34 3\n36 1") is var kit7 && kit7[34]==3 && kit7[35]==5 && kit7[36]==1,"loadout supplement keeps higher quantities and unrelated lines");
        var emptyBook=new Quote([],[]);
        var outside=book with {Bids=[order with {Price=.5m}]};
        Assert(!Market.CheckAlert(hits,alarm,emptyBook,now.AddMinutes(12)) && !hits.Last().已回落 && !Market.CheckAlert(hits,alarm,outside,now.AddMinutes(13)) &&
            hits.Last().已回落 && Market.CheckAlert(hits,alarm,book,now.AddMinutes(14)),"known price departure re-arms alert before cooldown, empty book does not");
        Assert(Market.BreakEven(10,3,0,0)==3.34m,"round break even upward to cents");
        Assert(Market.Fingerprint(db,"# kit\n34 2\n35 4")==Market.Fingerprint(db,"35 4\n34 1\n34 1"),"matching loadouts ignore label order and duplicate lines");
        Assert(Market.BreakEven(90,2,0,.01m,6,4)==50 && Market.ListingNet(100,0,.01m,6,4)==90 && Market.ListingNet(null,0,.01m,0,0)==null,"broker minimum and explicit modification expense round trip");
        Assert(Market.BreakEven(90,2,.05m,.05m)==50&&Market.BreakEven(null,2,0,0)==null&&Market.BreakEven(10,1,.8m,.2m)==null,"listing break even needs full depth and positive net");
        var named=JsonSerializer.Serialize(new[]{new{Name="set",Content="34 2"},new{Name="set",Content="34 2"}});
        var queued=Market.Candidates(db,named,[]);
        Assert(Market.Batch(db,[queued[0],queued[0],"34 5","# A\n34 2"],["a"]).Length==1,"adopt named sets once, protect local names and leave unnamed candidates");
        Assert(queued.Length==1&&Market.Candidates(db,named,queued.ToList()).Length==0&&Manifest.Parse(db,queued[0]).Items[34]==2,"set candidates canonical roundtrip and duplicates");
        try{Market.Candidates(db,named.Replace("34 2","34 -1"),[]);throw new Exception("invalid set");}
        catch(ArgumentException){Assert(true,"invalid set batch refused");}
        var copy=new Context(db,api,pilot);copy.Restore(c.Snapshot());
        Assert(copy.List<P.Campaign>("industry-execution").Single().Targets.Single().已交付==3,"updated campaign survives role snapshot");
    }
}
