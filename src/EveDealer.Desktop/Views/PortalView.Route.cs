using System.IO;
using EveDealer.Desktop.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MaoshaPort.Starmap;
using EveDealer.Core.Services;
using Dealer.TQ;
using static Dealer.TQ.Ui;
using static Dealer.TQ.Panels;

using static EveDealer.Core.Services.Ansiblex;
using RouteLink=EveDealer.Core.Services.Ansiblex.Link;

namespace EveDealer.Desktop.Views;

internal sealed partial class PortalView
{
    Context? routeData;
    List<RouteLink> bridges=[];
    List<Leg> legs=[];
    Dictionary<long,int> kills=[];
    DateTimeOffset expiry;
    int change, pilotGeneration;
    record Hull(string Name,decimal Cost,int Group)
    {
        public override string ToString()=>Name;
    }
    Hull[] fleet=[];
    long? CapitalId=>map==null?null:MatchSystem(map,Capital.Text)?.Id;
    decimal PercentNow=>(decimal)Charge.Value;
    bool Fresh=>expiry>DateTimeOffset.UtcNow;
    string Star(long id)=>map!.SystemsById[id].Name.Resolve();

    AllianceBridges.Result? discovered;
    bool refreshAlliance;
    CancellationTokenSource? scan;
    readonly System.Windows.Threading.DispatcherTimer bridgeTimer=new();
    bool CanSearch => host is MainWindow main && routeData?.User is {} p && p.Id==main.ActiveCharacterId &&
        main.PilotScopes() is var scopes && scopes.Contains(AllianceBridges.SearchScope) && scopes.Contains(AllianceBridges.DetailScope);

    void StoreCapital()
    {
        if(routeData==null || host is not MainWindow main)return;
        var id=CapitalId;
        if(id==null && !string.IsNullOrWhiteSpace(Capital.Text))return;
        var saved=routeData.List<long>("alliance-capital");
        if((saved.Count==0 && id==null) || (saved.Count==1 && saved[0]==id))return;
        saved.Clear();
        if(id is long value)saved.Add(value);
        status.Text=main.SaveTools(routeData)?(id==null?"已清除本角色首都":"已保存首都 · "+Star(id.Value)):"首都仅本次生效，无法写入本地存档";
    }

    RouteLink[] ManualLinks()=>discovered is {} fresh && fresh.Until>DateTimeOffset.UtcNow
        ? bridges.Where(b=>!fresh.Unavailable.ContainsKey(b.A)&&!fresh.Unavailable.ContainsKey(b.B)).ToArray()
        : bridges.ToArray();
    RouteLink[] Links()
    {
        if(discovered==null || discovered.Until<=DateTimeOffset.UtcNow)return bridges.ToArray();
        var manual=ManualLinks().SelectMany(x=>new[]{x.A,x.B}).ToHashSet();
        return [..ManualLinks(),..discovered.Pairs.Where(x=>!manual.Contains(x.A)&&!manual.Contains(x.B))];
    }

    void ShowBridges(AllianceBridges.Result row)
    {
        var before=Links();
        discovered=row;
        if(string.IsNullOrWhiteSpace(Capital.Text) && row.Capital is long id && map!.SystemsById.TryGetValue(id,out var cap))
            Capital.Text=SystemLabel(map,cap);
        bridgeTimer.Stop();
        bridgeTimer.Interval=TimeSpan.FromSeconds(Math.Max(1,(row.Until-DateTimeOffset.UtcNow).TotalSeconds));
        bridgeTimer.Start();
        if(before.Except(Links()).Any())Changed();
        else PaintLayers();
        BridgeStatus();
    }

    void BridgeStatus()
    {
        if(scan!=null)return;
        var text=$"手动 {bridges.Count} 对 · ";
        if(discovered is {} d && d.Until>DateTimeOffset.UtcNow)
        {
            int used=Links().Length-ManualLinks().Length;
            text=d.Label+"\n"+text+$"ESI {used} 对 · {d.Stage} · {d.Seconds:N1} 秒\n搜索 {d.Searches} · 详情 {d.Details} · 复用 {d.Reused}\n未配对 {d.Unresolved} 端 · 受限 {d.Denied} 座\n停用 {d.Unavailable.Count} 端 · {d.Health}";
            BridgeNote.ToolTip=$"搜索 {d.Searches} 次 · 建筑详情 {d.Details} 次，可在跳桥清单核对未配对原因";
            if(d.Pairs.Length>used)text+=$" · 手动优先 {d.Pairs.Length-used} 对";
            text+=$"\n快查可能漏桥，可逐星深查。按双端推断，{d.Until.LocalDateTime:HH:mm:ss} 到期。请在游戏内核对通行权和电量。";
        }
        else text+=CanSearch?"点击读取本联盟主权区内可见的跳桥":"请到设置 → 角色授权登录，核对建筑搜索和建筑详情权限";
        BridgeNote.Text=text;
    }

    async Task Discover(bool endpoints=false)
    {
        if(scan!=null){scan.Cancel();return;}
        if(routeData is not {} c || map is not {} index){BridgeNote.Text="请等待星图和角色加载完成";return;}
        BridgeStatus();
        if(!CanSearch)return;
        using var cancel=new CancellationTokenSource();
        scan=cancel;
        var ct=cancel.Token;
        refreshAlliance=false;
        ReadBridges.Content="停止读取";
        RouteBridges.IsEnabled=CrossBridges.IsEnabled=DeepBridges.IsEnabled=false;
        BridgeNote.ToolTip=null;
        string? failure=null;
        try
        {
            BridgeNote.Text=endpoints?"通过 ESI 搜索可见建筑…":"读取欧服主权和角色联盟…";
            var affiliation=endpoints?null:((MainWindow)host).BridgeOrigin(c.Active.Id,ct);
            var territory=endpoints?null:PublicIntel.Read<PublicIntel.Map>("sovereignty/systems").WaitAsync(ct);
            if(!endpoints)await Task.WhenAll(affiliation!,territory!);
            var origin=affiliation==null?null:await affiliation;
            if(origin!=null && discovered is {Alliance:>0} old && old.Alliance!=origin.Alliance){
                discovered=null;bridgeTimer.Stop();Changed();
            }
            var claims=territory==null?null:await territory;
            
            var result=await AllianceBridges.Read(c,index,claims,MatchSystem(index,Start.Text)?.Id,MatchSystem(index,End.Text)?.Id,
                text=>{if(scan==cancel)BridgeNote.Text=text;},ct,partial=>{
                    Apply(partial);
                }, origin,CrossBridges.IsChecked==true,fast:!endpoints && DeepBridges.IsChecked!=true,
                    corp:host is MainWindow main && main.PilotScopes().Contains(AllianceBridges.CorpScope));
            Apply(result);
            if(scan==cancel)refreshAlliance=result.Until>DateTimeOffset.UtcNow.AddSeconds(20) && !endpoints && DeepBridges.IsChecked!=true && (result.Pairs.Length>0||result.Unavailable.Count>0);

            void Apply(AllianceBridges.Result row)
            {
                ct.ThrowIfCancellationRequested();
                if(c!=routeData || index!=map || scan!=cancel)return;
                ShowBridges(row);
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){failure="已停止读取";}
        catch(Exception e){
            if(!endpoints && scan==cancel && discovered is {Alliance:>0} && e is InvalidDataException){
                discovered=null;bridgeTimer.Stop();Changed();
            }
            failure=PublicIntel.DisplayError(e);
        }
        finally
        {
            if(scan==cancel)
            {
                scan=null;
                if(host is MainWindow owner && c==routeData)owner.SaveTools(c);
                ReadBridges.Content="读取联盟跳桥";RouteBridges.IsEnabled=CrossBridges.IsEnabled=DeepBridges.IsEnabled=true;
                BridgeStatus();
                if(failure!=null)BridgeNote.Text=failure+"\n"+BridgeNote.Text;
            }
        }
    }

    internal void ResetRoutePilot()
    {
        refreshAlliance=false;
        pilotGeneration++;
        scan?.Cancel();scan=null;discovered=null;bridgeTimer.Stop();
        ReadBridges.Content="读取联盟跳桥";RouteBridges.IsEnabled=CrossBridges.IsEnabled=DeepBridges.IsEnabled=true;
        BridgeNote.Text="等待星图和角色载入";
        routeData=null;
        ClearSelection();Start.Text="吉他";End.Text="艾玛";Waypoints.Clear();Avoid.Clear();Fatigue.Text=Cooldown.Text="0";
        Course.Visibility=Visibility.Collapsed;Directions.Items.Clear();TripSummary.Text="";
        bridges=[];
        Capital.Clear();
        UseBridges.IsChecked=false;
        PopupPanel.Visibility=Visibility.Collapsed;
        SheetBody.Content=null;
        Charge.Value=100;
        GateHull.ItemsSource=null;
        ShipCount.Text="1";
        Changed();
        if(IsLoaded)BindPilot();
    }

    async void BindPilot()
    {
        if(host is not MainWindow main || routeData!=null || map==null)return;
        int gen=pilotGeneration;
        try
        {
            var c=await main.MapTools();
            if(gen!=pilotGeneration || routeData!=null)return;
            var types=c.Db.Items.Values.Where(x=>x.Category==6&&x.Listed)
                .Select(x=>(x,Cost:(c.Db.Attributes.GetValueOrDefault(x.Id)?.GetValueOrDefault(6364)??0)/1000m))
                .Where(x=>CanBridge(x.x.Group,x.Cost)).ToArray();
            fleet=types.GroupBy(x=>x.x.Group).Select(x=>new Hull(c.Db.Groups[x.Key],x.Max(y=>y.Cost),x.Key))
                .OrderBy(x=>x.Cost).ThenBy(x=>x.Name).ToArray();
            GateHull.ItemsSource=fleet;
            GateHull.SelectedItem=fleet.FirstOrDefault(x=>x.Group==25)??fleet.FirstOrDefault();
            routeData=c;
            bridges=c.List<RouteLink>("ansiblex-links");
            var id=c.List<long>("alliance-capital").FirstOrDefault();
            if(CapitalId!=null)StoreCapital();
            else if(map.SystemsById.TryGetValue(id,out var cap))Capital.Text=SystemLabel(map,cap);
            BridgeStatus();
            Changed();
        }
        catch(Exception e){status.Text="跳桥资料载入失败 · "+e.Message;}
    }

    void Changed()
    {
        ++change;
        legs=[];
        ClearGatePath();
        if(Modes.SelectedIndex==1)Course.Visibility=Visibility.Collapsed;
        CapText.Text=$"{Charge.Value:0}% · {PercentNow*Capacity/100:0.#} TJ";
        PaintLayers();
    }

    void RouteControls()
    {
        Jf.ItemsSource=Enumerable.Range(0,6); Jf.SelectedIndex=5;
        Jf.SelectionChanged+=(_,_)=>{UpdateRange();RefreshJump();};
        MixGates.Click+=(_,_)=>RefreshJump();
        foreach(var x in new[]{Fatigue,Cooldown})x.TextChanged+=(_,_)=>RefreshJump();
        GateOptions.Visibility=Visibility.Collapsed;
        foreach(var x in new[]{ShipCount,KillLimit})x.TextChanged+=(_,_)=>Changed();
        foreach(var x in new[]{CanWait,UseBridges,AvoidHot})x.Click+=(_,_)=>Changed();
        foreach(var x in new[]{BridgeLayer,CapitalLayer})x.Click+=(_,_)=>PaintLayers();
        GateHull.SelectionChanged+=(_,_)=>{
            UseBridges.IsEnabled=GateHull.SelectedItem is Hull;
            if(!UseBridges.IsEnabled)UseBridges.IsChecked=false;
            Changed();
        };
        Charge.ValueChanged+=(_,_)=>Changed();
        Capital.TextChanged+=(_,_)=>{
            StoreCapital();
            Changed();
        };
        Dealer.SystemSuggestions.Attach(Capital,api.Systems,includeRegion:true);
        SetCapital.Click+=(_,_)=>{
            if(selected==null){status.Text="先单击星系，或直接输入首都名称。";return;}
            Capital.Text=SystemLabel(map!,selected);
        };
        ReadHeat.Click+=async(_,_)=>await Request(ReadHeat,"刷新上小时击毁",ReadKills);
        HeatLayer.Click+=async(_,_)=>{
            if(HeatLayer.IsChecked==true && !Fresh)await Request(ReadHeat,"读取击毁热度",ReadKills);
            PaintLayers();
        };
        bridgeTimer.Tick+=async(_,_)=>{
            var refresh=refreshAlliance && scan==null && IsVisible && IsLoaded && AutoBridges.IsChecked==true &&
                DeepBridges.IsChecked!=true && CanSearch && discovered is {} d && d.Until>DateTimeOffset.UtcNow.AddSeconds(-60);
            bridgeTimer.Stop();discovered=null;BridgeStatus();Changed();
            if(refresh)await Discover();
        };
        LocateBridges.Click+=(_,_)=>{
            if(Modes.SelectedIndex==2){status.Text="请切换到浏览或星门路线";return;}
            var ids=Links().SelectMany(x=>new[]{x.A,x.B}).ToArray();
            if(ids.Length==0){status.Text="尚无双端确认的跳桥，可读取或手动登记";return;}
            BridgeLayer.IsChecked=true;
            FrameSystems(ids,true);
            if(Reach.Source!=null)UpdateRange();
        };
        BridgeList.Click+=(_,_)=>Manage();
        ReadBridges.Click+=async(_,_)=>await Discover();
        RouteBridges.Click+=async(_,_)=>await Discover(true);
        Unloaded+=(_,_)=>scan?.Cancel();
        UseBridges.Click+=async(_,_)=>{
            if(UseBridges.IsChecked==true){
                BridgeLayer.IsChecked=true;PaintLayers();
                if(scan==null && Links().Length==0)await Discover();
            }
            else if(UseBridges.IsChecked!=true)scan?.Cancel();
        };
        Estimate.Click+=(_,_)=>Estimator();
        CloseSheet.Click+=(_,_)=>{PopupPanel.Visibility=Visibility.Collapsed;SheetBody.Content=null;};
        HideCourse.Click+=(_,_)=>Course.Visibility=Visibility.Collapsed;
        Directions.SelectionChanged+=(_,_)=>{
            if(map!=null && Directions.SelectedItem is ListBoxItem {Tag:long id})Inspect(map.SystemsById[id],true);
        };
        UsePilot.Click+=async(_,_)=>await Request(UsePilot,"读取当前位置和舰船",async ct=>{
            var context=routeData??throw new InvalidDataException("请先加载角色");
            var position=await Reports.Self<Market.Position>(context,"location","esi-location.read_location.v1",ct);
            var vessel=await Reports.Self<PilotBriefing.Ship>(context,"ship","esi-location.read_ship_type.v1",ct);
            var fatigue=await Reports.Self<PilotBriefing.Fatigue>(context,"fatigue","esi-characters.read_fatigue.v1",ct);
            if(routeData!=context||map==null)return;
            if(!map.SystemsById.TryGetValue(position.SolarSystemId,out var system))throw new InvalidDataException("当前星系无可用星图坐标");
            var group=context.Db.Items.GetValueOrDefault(vessel.ship_type_id)?.Group;
            var hull=fleet.FirstOrDefault(x=>x.Group==group && (context.Db.Attributes.GetValueOrDefault(vessel.ship_type_id)?.GetValueOrDefault(6364)??0)>0);
            GateHull.SelectedItem=hull;
            int Minutes(DateTimeOffset? end)=>end==null?0:Math.Max(0,(int)Math.Ceiling((end.Value-DateTimeOffset.UtcNow).TotalMinutes));
            Fatigue.Text=Minutes(fatigue.jump_fatigue_expire_date).ToString();
            Cooldown.Text=Minutes(fatigue.jump_activation_expire_date).ToString();
            Start.Text=SystemLabel(map,system);
            var jump=(await api.Atlas()).Ships.Ships.FirstOrDefault(x=>x.TypeId==vessel.ship_type_id);
            if(routeData!=context)return;
            if(jump!=null && (hull==null || Modes.SelectedIndex==2))
            {
                ShipGroups.Text=jump.GroupName.Resolve();
                Ships.SelectedItem=Ships.Items.OfType<JumpShip>().FirstOrDefault(x=>x.TypeId==jump.TypeId);
                Modes.SelectedIndex=2;
            }
            else Modes.SelectedIndex=1;
            status.Text=hull==null?"当前舰船为战斗旗舰或缺过桥数据，已停用跳桥。":"已带入当前位置、船型与剩余计时，请核实技能。";
        });
        JumpExample.Click+=(_,_)=>{
            if(map==null||ShipGroups.Items.Count==0){status.Text="请先载入欧服星图和舰船。";return;}
            Waypoints.Text="GKP-YT";Avoid.Clear();Start.Text="4-HWWF";End.Text="J-CIJV";
            ShipGroups.Text="战略货舰";
            Ships.SelectedItem=Ships.Items.OfType<JumpShip>().FirstOrDefault(x=>x.TypeId==28844);
            MixGates.IsChecked=true;
            Jdc.SelectedIndex=Jfc.SelectedIndex=Jf.SelectedIndex=5;
            Cooldown.Text=Fatigue.Text="0";ShowRange.IsChecked=true;
            Modes.SelectedIndex=2;
            UpdateRange();RefreshJump();
            status.Text="录像示例 · 欧服本地算路，首都沿用当前设置";
        };
        FlipCourse.Click+=async(_,_)=>{
            (Start.Text,End.Text)=(End.Text,Start.Text);
            if(map!=null && Waypoints.Text.Trim()!="")
            {
                try{Waypoints.Text=string.Join(",",ListIds(Waypoints).Reverse());}
                catch(InvalidDataException e){status.Text=e.Message;return;}
            }
            if(Modes.SelectedIndex==1)await Request(Plan,"回程计算",Calculate);
        };
        CopyCourse.Click+=(_,_)=>{
            if(currentPath.Count==0){status.Text="请先规划路线";return;}
            try{Clipboard.SetText(string.Join("\n",currentPath.Select(Star)));status.Text="路线已复制";}catch(Exception ex){status.Text=ex.Message;}
        };
        Viewport.MouseRightButtonUp+=(_,e)=>{
            if(layer==null||map==null||Spatial.IsChecked==true)return;
            var p=e.GetPosition(plot);var pt=layer.Points.MinBy(x=>(x.Value-p).LengthSquared);
            if((plot.TranslatePoint(pt.Value,Viewport)-e.GetPosition(Viewport)).Length>16)return;
            var star=map.SystemsById[pt.Key];var label=SystemLabel(map,star);
            var menu=new ContextMenu();
            void Add(string text,TextBox box,bool append=false){
                var item=new MenuItem{Header=text+" · "+star.Name.Resolve()};
                item.Click+=(_,_)=>{
                    if(box!=Capital && Modes.SelectedIndex==0)Modes.SelectedIndex=1;
                    box.Text=append && box.Text.Trim()!=""?box.Text+","+label:label;
                };
                menu.Items.Add(item);
            }
            Add("设为起点",Start);Add("设为终点",End);Add("设为首都",Capital);Add("途经",Waypoints,true);Add("避开",Avoid,true);
            menu.IsOpen=true;e.Handled=true;
        };
        Loaded+=(_,_)=>BindPilot();
        Changed();
    }
    async Task ReadKills(CancellationToken ct)
    {
        using var esi=new Esi();
        var page=await esi.Read<Wormholes.Activity[]>("universe/system_kills",ct);
        ct.ThrowIfCancellationRequested();
        var next=new Dictionary<long,int>();
        foreach(var row in page.Data)
            if(row.SystemId<=0||row.ShipKills<0||!next.TryAdd(row.SystemId,row.ShipKills))throw new InvalidDataException("击毁快照异常");
        if(routeData!=null)Wormholes.Observe(routeData,page,DateTimeOffset.UtcNow);
        kills=next; expiry=page.Until;
        HeatLayer.IsChecked=true;
        HeatNote.Text=$"上小时舰损 · {next.Count} 星系 · 至 {expiry.UtcDateTime:HH:mm} UTC，未列出为未知";
        Changed();
    }

    void OpenPanel(string name,UIElement child)
    {
        SheetTitle.Text=name;SheetBody.Content=child;
        PopupPanel.Visibility=Visibility.Visible;
        Inspector.Visibility=Visibility.Collapsed;
    }
    void Manage()
    {
        if(routeData==null||map==null){status.Text="请等待星图与静态数据载入";return;}
        var table=Table();table.Height=208;
        var review=Table();review.Height=208;
        if(discovered is {} found && found.Until>DateTimeOffset.UtcNow)review.ItemsSource=found.Checks;
        var input=Lines(string.Join("\n",bridges.Select(x=>$"{x.A} {x.B} {x.APercent?.ToString()??"-"} {x.BPercent?.ToString()??"-"}")),108);
        var a=Field("",140);var b=Field("",140);
        foreach(var box in new[]{a,b}) Dealer.SystemSuggestions.Attach(box,api.Systems);
        string LabelOf(long id)=>map.SystemsById.TryGetValue(id,out var s)?s.Name.Resolve():id.ToString();
        int manualCount=0;
        RouteLink[] shown=[];
        void Refresh(){manualCount=ManualLinks().Length;shown=Links();table.ItemsSource=shown.Select((x,i)=>new{来源=i<manualCount?"手动":"ESI 推断",起点=LabelOf(x.A),终点=LabelOf(x.B),去程电量百分比=x.APercent,回程电量百分比=x.BPercent}).ToArray();}
        Refresh();
        SheetNote.Text="下表包含 ESI 推断配对。文本只编辑手动登记，每行输入两端星系名或 ID，可选两端电量百分比，或粘贴 A » B - 名称。手动端点优先。";
        OpenPanel("联盟跳桥 · 本地登记与 ESI 配对",Col(Bar(a,"⇄",b,Btn("追加",()=>{
            input.AppendText("\n"+Resolve(a.Text)+" "+Resolve(b.Text));a.Clear();b.Clear();
        })),input,Bar(Btn("应用清单",()=>{
            var edited=new List<RouteLink>();var occupied=new HashSet<long>();
            foreach(var line in input.Text.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            {
                var pasted=line.Contains('»') || line.Contains('«') || line.Contains(" - ") || line.Contains("->") || line.Contains(">>");
                var arr=pasted && AllianceBridges.Parse(line) is {} pair ? new[]{pair.A,pair.B} : line.Split([' ','\t',',','，','→','⇄',';'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
                if(arr.Length is <2 or >4)throw new ArgumentException("每行需要两端和可选电量");
                decimal? PercentAt(int i)=>arr.Length<=i||arr[i]=="-"?null:decimal.Parse(arr[i].TrimEnd('%'));
                var edge=new RouteLink(Resolve(arr[0]),Resolve(arr[1]),PercentAt(2),PercentAt(3));
                Validate(map,edge);
                if(pasted && AllianceBridges.Parse(line)!=null && edited.Any(x=>x.A==edge.B&&x.B==edge.A))continue;
                if(!occupied.Add(edge.A)||!occupied.Add(edge.B))throw new ArgumentException("已存在相同端点");
                edited.Add(edge);
            }
            bridges.Clear();bridges.AddRange(edited);Refresh();BridgeStatus();if(host is MainWindow main)main.SaveTools(routeData);BridgeLayer.IsChecked=true;Changed();
            SheetNote.Text=$"已登记 {bridges.Count} 对。每次修改后请重新计算路线。";
        },true),Btn("移除所选行",()=>{
            if(table.SelectedIndex<0)return;
            if(table.SelectedIndex>=manualCount){SheetNote.Text="ESI 推断只在当前会话生效，不在手动清单中。";return;}
            var id=bridges.IndexOf(shown[table.SelectedIndex]);input.Text=string.Join("\n",bridges.Where((_,i)=>i!=id).Select(x=>$"{x.A} {x.B} {x.APercent?.ToString()??"-"} {x.BPercent?.ToString()??"-"}"));
            SheetNote.Text="请检查文本，点应用清单确认移除。";
        })),Dealer.TQ.Ui.Tabs(("可用配对",table),("配对核对",review))));
        table.CanUserSortColumns=false;
    }
    void Estimator()
    {
        if(fleet.Length==0 || map==null){status.Text="请等待舰船目录载入";return;}
        var targets=Enumerable.Range(1,5).Select(n=>(Name:"目标落点 "+n+" 区",Zone:n,Power:(decimal?)null)).ToList();
        foreach(var x in Links())
            foreach(var (a,b,power) in new[]{(x.A,x.B,x.APercent),(x.B,x.A,x.BPercent)})
                if(map.SystemsById.ContainsKey(a)&&map.SystemsById.ContainsKey(b))
                    targets.Add(($"{Star(a)} → {Star(b)}",TargetZone(b),power));
        var target=Pick(targets.Select(t=>t.Name),227,4);
        var level=new Slider{Value=Charge.Value,Width=148,Minimum=0,Maximum=100,IsSnapToTickEnabled=true,TickFrequency=1,VerticalAlignment=VerticalAlignment.Center};
        var amount=Label("");var all=Check("全部船型");
        var cells=new System.Windows.Controls.Primitives.UniformGrid{Columns=2};
        var values=fleet.OrderBy(h=>h.Group switch {883=>1,513=>2,902=>3,_=>0}).Select(h=>(h,n:Field("0",42),info:Label("",12))).ToArray();
        var scroll=new ScrollViewer{Content=cells,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,MaxHeight=372};
        void Refresh()
        {
            var dest=targets[target.SelectedIndex];
            var zone=dest.Zone;
            var cap=Capacity*(decimal)level.Value/100;
            amount.Text=$"{level.Value:0}% · {cap:0.#} TJ";
            var chosen=new List<(decimal,int)>();
            foreach(var (h,n,info) in values)
            {
                var cost=h.Cost*Factor(zone);
                info.Text=cost==0?"免费 · 不限":$"{cost:0.#} TJ · 最多 {Math.Floor(cap/cost)}";
                if(!int.TryParse(n.Text,out var num)||num<0||num>10000){SheetNote.Text="数量应为 0–10000 的整数";return;}
                if(num>0)chosen.Add((h.Cost,num));
            }
            if(chosen.Count==0){SheetNote.Text="填写混编数量后估算。战斗旗舰和无耗电值的舰船已排除。";return;}
            try{
                var e=Fleet(chosen,zone,cap);
                SheetNote.Text=$"{zone} 区 · {chosen.Sum(x=>x.Item2)} 艘 · {e.Total:0.##} TJ · "+(e.Minutes==0?"预计可一次全部通过":$"预计等待 {e.Minutes:0.##} 分钟 · {e.Batches} 批")+" · 电量仅为试算";
            }catch(ArgumentException ex){SheetNote.Text=ex.Message;}
        }
        void DrawFleet(){
            cells.Children.Clear();
            foreach(var (h,n,info) in values)
            {
                if(all.IsChecked!=true && h.Group is not (513 or 883 or 902) && (h.Cost<4 || h.Cost==7 && h.Name!="突击护卫舰") && n.Text=="0")continue;
                if(n.Parent is Panel parent){cells.Children.Add(parent);continue;}
                Button Step(int delta){
                    var btn=Btn(delta>0?"+":"−",()=>{if(int.TryParse(n.Text,out int i))n.Text=Math.Clamp(i+delta,0,10000).ToString();});
                    btn.Padding=new(4,0,4,0);btn.Margin=new(1);btn.MinHeight=24;btn.MinWidth=22;
                    return btn;
                }
                var title=Label(h.Group==883?"旗舰级工业舰（长须鲸）":h.Name,12,"#16355A",true);var labels=Col(title,info);labels.Width=164;
                var row=new StackPanel{Orientation=Orientation.Horizontal,Margin=new(2,4,6,4)};
                n.ToolTip=h.Name+" 数量";row.Tag=h.Group;
                row.Children.Add(labels);row.Children.Add(Step(-1));row.Children.Add(n);row.Children.Add(Step(1));cells.Children.Add(row);
                n.TextChanged+=(_,_)=>Refresh();
            }
        }
        target.SelectionChanged+=(_,_)=>{level.Value=(double)(targets[target.SelectedIndex].Power??PercentNow);Refresh();};
        level.ValueChanged+=(_,_)=>Refresh();all.Click+=(_,_)=>DrawFleet();
        OpenPanel("过桥估算 · 混编舰队",Col(Bar(target,level,amount),scroll,Bar(all,Btn("清零",()=>{foreach(var x in values)x.n.Text="0";}),Btn("同步到路线电容",()=>Charge.Value=level.Value))));
        DrawFleet();Refresh();
    }

    int TargetZone(long b)=>CapitalId is long c?Zone(LocalNavigation.Distance(map!.SystemsById[c],map.SystemsById[b])):5;
    bool IsJump(int i)=>Modes.SelectedIndex==2 && i>0 && i<=plannedHops.Length && !plannedHops[i-1].Gate;
    bool IsBridge(int i)=>Modes.SelectedIndex==1 && i>0 && i<=legs.Count && legs[i-1].Zone>0;
    static Point ArcControl(Point from,Point to)
    {
        var v=to-from;
        var n=new Vector(-v.Y,v.X);
        if(n.Y>0 || n.Y==0 && n.X<0)n=-n;
        return from+v*.5+n*Math.Min(.35,22/Math.Max(1,v.Length));
    }
    static Point ArcPoint(Point from,Point to,double t)=>from+(to-from)*(t*t)+(ArcControl(from,to)-from)*(2*t*(1-t));
    static void Curve(DrawingContext dc,Point from,Point to,Brush color,double width)
    {
        var arc=new StreamGeometry();
        using(var p=arc.Open()){
            p.BeginFigure(from,false,false);
            p.QuadraticBezierTo(ArcControl(from,to),to,true,false);
        }
        arc.Freeze();
        var tint=((SolidColorBrush)color).Color;
        dc.DrawGeometry(null,new Pen(new SolidColorBrush(Color.FromArgb(63,tint.R,tint.G,tint.B)),width*3),arc);
        dc.DrawGeometry(null,new Pen(color,width),arc);
    }

    double RouteScale=>Math.Clamp(Camera.RenderTransform.Value.M11*Math.Min(Viewport.ActualWidth,Viewport.ActualHeight)/800,.35,60);
    double pulseSpacing;
    Window? routeWindow;

    void AnimateRoute(object? sender=null,EventArgs? e=null)
    {
        var moving=IsLoaded && IsVisible && !showingPreview && routeWindow?.WindowState!=WindowState.Minimized &&
            RouteLight.Data!=null && pulseSpacing>0 && SystemParameters.ClientAreaAnimation;
        void Sweep(System.Windows.Shapes.Path path,double width,double length,double alpha)
        {
            var offset=System.Windows.Shapes.Shape.StrokeDashOffsetProperty;
            path.BeginAnimation(offset,null);
            path.Visibility=moving?Visibility.Visible:Visibility.Hidden;
            if(!moving)return;
            var n=Math.Min(length,pulseSpacing*.25);
            path.StrokeThickness=width/RouteScale;
            path.StrokeDashArray=new DoubleCollection{n/width,(pulseSpacing-n)/width};
            path.Opacity=alpha;
            // Both highlights end at the same point. The colored line underneath is always solid.
            var start=(n-pulseSpacing*.4)/width;
            var motion=new System.Windows.Media.Animation.DoubleAnimation(start,start-pulseSpacing/width,
                TimeSpan.FromSeconds(Math.Clamp(pulseSpacing/56,1.05,2.4))){RepeatBehavior=System.Windows.Media.Animation.RepeatBehavior.Forever};
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(motion,24);
            path.BeginAnimation(offset,motion);
        }
        Sweep(RouteWake,2.5,11,.36);
        Sweep(RouteLight,1.85,3.6,.98);
    }

    void PlotCourse(DrawingContext dc,IReadOnlyList<long> ids)
    {
        var scale=RouteScale;
        var points=layer!.Points;
        var trace=new StreamGeometry();
        double length=0;
        dc.DrawRectangle(Ink("#63020810"),null,new Rect(0,0,800,800));
        using(var path=trace.Open()){
            bool start=true;
            for(int i=1;i<ids.Count;i++){
                if(!points.TryGetValue(ids[i-1],out var a)||!points.TryGetValue(ids[i],out var b)){start=true;continue;}
                if(start){path.BeginFigure(a,false,false);start=false;}
                if(IsJump(i)||IsBridge(i)){
                    Curve(dc,a,b,IsBridge(i)?Brushes.SpringGreen:Brushes.Gold,1.15/scale);
                    path.QuadraticBezierTo(ArcControl(a,b),b,true,true);
                }else{
                    dc.DrawLine(new Pen(Ink("#481DAEFF"),3/scale),a,b);
                    dc.DrawLine(new Pen(Brushes.LightSkyBlue,1.0/scale),a,b);
                    path.LineTo(b,true,true);
                }
                length+=(b-a).Length;
            }
        }
        trace.Freeze();
        foreach(var id in ids.Distinct()){
            if(!points.TryGetValue(id,out var p))continue;
            bool terminal=id==ids[0]||id==ids[^1];
            double r=(terminal?2.45:1.55)/scale;
            if(terminal)dc.DrawEllipse(null,new Pen(Brushes.White,.8/scale),p,4.65/scale,4.65/scale);
            dc.DrawEllipse(Brushes.White,new Pen(Brushes.Black,.75/scale),p,r,r);
        }
        pulseSpacing=length>0?Math.Clamp(length*scale,16,110):0;
        RouteWake.Data=RouteLight.Data=trace;
        AnimateRoute();
    }

    void PaintLayers()
    {
        if(layer==null||map==null){MapInk.Source=null;return;}
        var scene=new DrawingGroup();
        using var dc=scene.Open();
        dc.DrawRectangle(Brushes.Transparent,null,new Rect(0,0,800,800));
        dc.PushClip(new RectangleGeometry(new Rect(0,0,800,800)));
        double unit=1/RouteScale;
        var points=layer.Points;
        var flat=layer.Flat;
        double X(long id)=>flat&&map.SystemsById[id].Position.Length<3?map.SystemsById[id].Position2d[0]:map.SystemsById[id].Position[0];
        var left=layer.Scene.MinBy(x=>x.V.X);
        var right=layer.Scene.MaxBy(x=>x.V.X);
        var scale=layer.Scene.Length<2?0:(right.V.X-left.V.X)/(X(right.Id)-X(left.Id))*(9460000000000000d/9460730472580800d);
        var blocked=new List<Rect>();
        for(int i=1;i<currentPath.Count;i++)
            if(points.TryGetValue(currentPath[i-1],out var a) && points.TryGetValue(currentPath[i],out var b)){
                var arc=IsJump(i)||IsBridge(i);
                int steps=Math.Clamp((int)Math.Ceiling((b-a).Length/(10*unit)),1,64);
                for(int k=0;k<=steps;k++){
                    double f=(double)k/steps;var p=arc?ArcPoint(a,b,f):a+(b-a)*f;
                    blocked.Add(new Rect(p.X-3*unit,p.Y-3*unit,6*unit,6*unit));
                }
            }
        void Tag(Point p,string title,Brush ink)
        {
            var label=new FormattedText(title,System.Globalization.CultureInfo.CurrentCulture,FlowDirection.LeftToRight,new Typeface("Microsoft YaHei UI"),(currentPath.Count>1?12:11)*unit,ink,1);
            Rect area=new Rect(p.X-2*unit,p.Y-unit,label.Width+4*unit,label.Height+2*unit);
            var origin=p;
            for(int n=1;n<=12 && blocked.Any(area.IntersectsWith);n++){
                p.Y=origin.Y+(n%2==1?-1:1)*((n+1)/2)*(area.Height+unit);area.Y=p.Y-unit;
            }
            blocked.Add(area);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(224,9,19,31)),null,area,3*unit,3*unit);
            dc.DrawText(label,p);
        }
        void Ring(long id,double ly,Brush ink,string title)
        {
            if(!points.TryGetValue(id,out var pt)||!(scale>0)||!double.IsFinite(scale))return;
            var r=scale*ly;
            dc.DrawEllipse(null,new Pen(ink,.8*unit){DashStyle=ink==Brushes.Khaki?DashStyles.Dash:DashStyles.Solid},pt,r,r);
            Tag(new Point(pt.X+3*unit,pt.Y-r),title,ink);
        }
        if(HeatLayer.IsChecked==true && Fresh)
            foreach(var (key,k) in kills)
                if(k>0 && points.TryGetValue(key,out var xy)){
                    double radius=Math.Clamp(2+2*Math.Log2(1+k),3,20);
                    dc.DrawEllipse(Ink("#55EF4223"),null,xy,radius,radius);
                }
        var capitalMarker=CapitalLayer.IsChecked==true?CapitalId:null;
        if(Modes.SelectedIndex!=2 && BridgeLayer.IsChecked==true)
            foreach(var edge in Links())
                if(points.TryGetValue(edge.A,out var start)&&points.TryGetValue(edge.B,out var end)){
                    if(legs.Any(x=>x.Zone>0 && Modes.SelectedIndex==1 && (x.From==edge.A || x.From==edge.B)))continue;
                    Curve(dc,start,end,Brushes.SpringGreen,1.2*unit);
                    dc.DrawEllipse(Brushes.SpringGreen,null,start,2.2*unit,2.2*unit);
                    dc.DrawEllipse(Brushes.SpringGreen,null,end,2.2*unit,2.2*unit);
                    if(unit<.28 && currentPath.Count==0){
                        if(edge.A!=capitalMarker)Tag(new(start.X+5*unit,start.Y-18*unit),Star(edge.A),Brushes.SpringGreen);
                        if(edge.B!=capitalMarker)Tag(new(end.X+5*unit,end.Y-18*unit),Star(edge.B),Brushes.SpringGreen);
                    }
                }
        ZoneKey.Visibility=Visibility.Collapsed;
        if(capitalMarker is long c && points.TryGetValue(c,out var cap))
        {
            ZoneKey.Visibility=Visibility.Visible;CapitalName.Text="首都 · "+Star(c);
            Brush[] colors=[Brushes.MediumSpringGreen,Brushes.DeepSkyBlue,Brushes.Gold,Brushes.Coral];
            for(int i=0;i<4;i++)Ring(c,(i+1)*5,colors[i],$"{i+1} 区 · {(i+1)*5} ly");
            dc.DrawEllipse(Brushes.LightSkyBlue, new Pen(Brushes.White,unit),cap,3*unit,3*unit);
            if(!currentPath.Contains(c))Tag(new Point(cap.X+5*unit,cap.Y-18*unit),Star(c),Brushes.LightSkyBlue);
        }
        if(Modes.SelectedIndex==2 && ShowRange.IsChecked==true && Ships.SelectedItem is JumpShip ship && MatchSystem(map,Start.Text) is {} s)
        {
            var range=StarmapAnalyzer.GetDisplayedRangeLy(ship,Jdc.SelectedIndex);
            Ring(s.Id,range,Brushes.Khaki,$"{ship.Name.Resolve()} · {range:0.##} ly");
        }
        if(currentPath.Count>1)
        {
            for(int i=0;i<currentPath.Count;i++)
            {
                if(!points.TryGetValue(currentPath[i],out var pt))continue;
                if((IsJump(i)||IsBridge(i)) && points.TryGetValue(currentPath[i-1],out var a)){
                    var mid=ArcPoint(a,pt,.5);
                    Tag(new Point(mid.X-11*unit,mid.Y-16*unit),IsBridge(i)?$"桥 {legs[i-1].Cost:0.##} TJ":$"{plannedHops[i-1].DistanceLy:F2} ly",IsBridge(i)?Brushes.SpringGreen:Brushes.Gold);
                }
                if(i==0 || i==currentPath.Count-1 || currentPath.Count<=8)
                    Tag(new Point(pt.X+6*unit,pt.Y+(i%2==0?3:-18)*unit),(i==0?"起 ":i==currentPath.Count-1?"终 ":i+" ")+Star(currentPath[i]),Brushes.LightCyan);
            }
        }
        // Keep region text at screen scale. Route labels and the travel corridor have priority.
        var type=new Typeface("Microsoft YaHei UI");
        var labels=currentPath.Count>1?Ink("#8CACC4DC"):Brushes.LightSteelBlue;
        var back=Ink("#A005090F");
        foreach(var region in layer.Regions){
            string name=map.RegionName(region.Key);
            if(name.Length==0)continue;
            var text=new FormattedText(name,System.Globalization.CultureInfo.CurrentCulture,FlowDirection.LeftToRight,type,11.5*unit,labels,1);
            var center=new Point(region.Average(id=>points[id].X),region.Average(id=>points[id].Y));
            var area=new Rect(center.X-text.Width/2,center.Y-text.Height/2,text.Width+3*unit,text.Height+2*unit);
            if(area.Left<0 || area.Right>800 || blocked.Any(area.IntersectsWith))continue;
            blocked.Add(area);
            dc.DrawRectangle(back,null,area);dc.DrawText(text,area.TopLeft);
        }
        dc.Pop();dc.Close();scene.Freeze();MapInk.Source=new DrawingImage(scene);
        MapInk.Visibility=Visibility.Visible;
    }

    void FrameSystems(IReadOnlyList<long> ids,bool bridgesOnly=false)
    {
        if(layer!=null && Viewport.ActualWidth>550 && Viewport.ActualHeight>380)
        {
            var points=ids.Where(layer.Points.ContainsKey).Select(id=>layer.Points[id]).ToArray();
            if(points.Length>1)
            {
                Camera.RenderTransform=Transform.Identity;
                var center=new Point((points.Min(p=>p.X)+points.Max(p=>p.X))/2,(points.Min(p=>p.Y)+points.Max(p=>p.Y))/2);
                var pos=plot.TranslatePoint(center,Camera);
                var offset=VisualTreeHelper.GetOffset(Camera);
                var size=Math.Max(points.Max(p=>p.X)-points.Min(p=>p.X),points.Max(p=>p.Y)-points.Min(p=>p.Y));
                double scale=bridgesOnly?Math.Clamp(550/Math.Max(1,size),.65,12):Math.Clamp(440/Math.Max(1,size),1,2.6);
                var transform=Matrix.Identity;
                transform.Scale(scale,scale);
                transform.Translate((Viewport.ActualWidth-(bridgesOnly?0:230))/2-offset.X-scale*pos.X,Viewport.ActualHeight*.46-offset.Y-scale*pos.Y);
                Camera.RenderTransform=new MatrixTransform(transform);
            }
        }
        Draw(currentPath);
    }

    void DirectionsFor(IReadOnlyList<long> ids,string summary,Func<int,string> label)
    {
        Directions.Items.Clear();
        FrameSystems(ids);
        Trip.Text=$"{ids.Count-1} 步 · 逐跳明细";TripSummary.Text=summary;
        for(int i=0;i<ids.Count;i++)
        {
            var id=ids[i];
            string k=Fresh&&kills.TryGetValue(id,out var n)?n.ToString():"—";
            Directions.Items.Add(new ListBoxItem{Tag=id,Content=Col(Label($"{(i==0?"起":i)}　{Star(id)}　{map!.SystemsById[id].Security:F1}",13,"#154181",true),
                Label($"{(i==0?"起点":label(i-1))}　舰损 {k}",11))});
        }
        Course.Visibility=Visibility.Visible;
        Inspector.Visibility=Visibility.Collapsed;
    }
}
