using System.Collections;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using static EveDealer.Core.Services.PilotReads;

namespace EveDealer.Desktop.Views;

// Switching readers cancels pending work and only binds snapshots for the new identity.
internal sealed class PilotDataView:UserControl
{
    readonly DesktopServices services;
    readonly Func<long?> pilot;
    readonly Func<long?>? corp;
    readonly Resource source;
    readonly PilotReads api;
    readonly Button refresh=new(){Content="从 ESI 读取"};
    readonly TextBox structure=new(){Width=158,ToolTip="可访问市场的建筑 ID"};
    readonly TextBox search=new(){Width=140};
    readonly ComboBox? contractStatus;
    readonly TextBlock? contractCount;
    readonly TextBlock note=new(){TextWrapping=TextWrapping.Wrap,Margin=new(3,6,3,6)};
    readonly DataGrid grid=Table();
    readonly TabControl details=new(){Visibility=Visibility.Collapsed};
    readonly List<Button> actions=[];
    CancellationTokenSource? request;
    (long? Pilot,long? Corp) bound;
    internal Action<Divisions>? DivisionNames;

    static DataGrid Table()
    {
        var cell=PilotHubView.CenteredCell();
        var table=new DataGrid{IsReadOnly=true,CanUserAddRows=false,AutoGenerateColumns=true,EnableRowVirtualization=true,
            EnableColumnVirtualization=true,SelectionMode=DataGridSelectionMode.Single};
        table.AutoGeneratingColumn+=(_,e)=>{
            if(e.Column is not DataGridTextColumn col)return;
            string? format=e.PropertyType==typeof(decimal) || e.PropertyType==typeof(decimal?)?"N2":
                e.PropertyType==typeof(DateTime) || e.PropertyType==typeof(DateTime?)?"yyyy-MM-dd HH:mm:ss":
                e.PropertyName is "数量" or "累计数量" or "挂单数"?"N0":null;
            col.Binding=new Binding(e.PropertyName){StringFormat=format,TargetNullValue="—",Mode=BindingMode.OneWay};
            col.MinWidth=format=="yyyy-MM-dd HH:mm:ss"?158:82;
            col.ElementStyle=cell;
        };
        return table;
    }
    public PilotDataView(DesktopServices s,Resource resource,Func<long?> viewer,Func<long?>? corporation=null)
    {
        services=s;source=resource;pilot=viewer;corp=corporation;api=new(s.Esi);
        var root=new DockPanel{Margin=new(6)};
        var bar=new WrapPanel();
        if(source==Resource.Market)
        {
            bar.Children.Add(new TextBlock{Text="建筑 ID ",VerticalAlignment=VerticalAlignment.Center});
            bar.Children.Add(structure);
            structure.TextChanged+=(_,_)=>Reset();
        }
        bar.Children.Add(refresh);
        refresh.Click+=async(_,_)=>await Read("列表");
        foreach(var key in source switch{Resource.PersonalContracts or Resource.CorpContracts=>new[]{"合同物品","拍卖出价"},
                 Resource.Colony=>new[]{"设施与路线"},_=>Array.Empty<string>()})
        {
            var button=new Button{Content=key,Margin=new(3,0,0,0)};
            button.Click+=async(_,_)=>await Read(key);
            actions.Add(button);bar.Children.Add(button);
        }
        if(source==Resource.CorpContracts)
        {
            contractStatus=new ComboBox{MinWidth=118,Margin=new(6,0,0,0),ToolTip="按军团合同状态筛选",
                ItemsSource=new[]{"全部状态"},SelectedIndex=0};
            System.Windows.Automation.AutomationProperties.SetName(contractStatus,"军团合同状态");
            contractStatus.SelectionChanged+=(_,_)=>Filter();
            bar.Children.Add(new TextBlock{Text="  状态",VerticalAlignment=VerticalAlignment.Center});
            bar.Children.Add(contractStatus);
            contractCount=new TextBlock{VerticalAlignment=VerticalAlignment.Center,Margin=new(6,0,0,0)};
            bar.Children.Add(contractCount);
        }
        bar.Children.Add(new TextBlock{Text="  筛选 ",VerticalAlignment=VerticalAlignment.Center});
        bar.Children.Add(search);
        if(source is Resource.PersonalContracts or Resource.CorpContracts)
            Dealer.SystemSuggestions.Attach(search,s.Portal.Systems,mixed:true);
        search.TextChanged+=(_,_)=>Filter();
        DockPanel.SetDock(bar,Dock.Top);root.Children.Add(bar);
        DockPanel.SetDock(note,Dock.Top);root.Children.Add(note);
        grid.SelectionChanged+=(_,_)=>{details.Visibility=Visibility.Collapsed;details.Items.Clear();};
        if(actions.Count>0)
        {
            grid.ToolTip=source==Resource.Colony?"双击或按 Enter 查看设施、路线与库存":"双击或按 Enter 查看合同物品";
            grid.MouseDoubleClick+=async(_,e)=>{
                if(e.OriginalSource is DependencyObject original && ItemsControl.ContainerFromElement(grid,original) is DataGridRow)
                    await Read((string)actions[0].Content);
            };
            grid.PreviewKeyDown+=async(_,e)=>{
                if(e.Key!=System.Windows.Input.Key.Enter || grid.SelectedItem==null)return;
                e.Handled=true;await Read((string)actions[0].Content);
            };
        }
        var split=new Grid();
        split.RowDefinitions.Add(new());
        split.RowDefinitions.Add(new(){Height=GridLength.Auto});
        Grid.SetRow(details,1);details.Height=188;
        split.Children.Add(grid);split.Children.Add(details);root.Children.Add(split);
        Content=root;
        Loaded+=(_,_)=>EnsurePilot();
        Unloaded+=(_,_)=>request?.Cancel();
        Reset();
    }

    object? applied;
    internal void ApplySnapshot(HashSet<string> scopes)
    {
        EnsurePilot();
        if(request!=null || bound is not (long id,long org))return;
        var snapshot=services.Corporations.Find(org,id);
        object? data=source==Resource.Divisions?snapshot?.Divisions:snapshot?.Contracts;
        if(!scopes.Contains(Required(source)) || data==null)
        {
            if(applied!=null)Reset();
            return;
        }
        if(ReferenceEquals(applied,data))return;
        details.Items.Clear();details.Visibility=Visibility.Collapsed;
        if(data is Divisions divisions)
        {
            BindRows(DepartmentRows(divisions));
            DivisionNames?.Invoke(divisions);
        }
        else if(data is CorporationSession.ContractsData contracts)
            BindRows(ContractRows(contracts.Items,contracts.Names,org,id));
        applied=data;
        note.Text=source==Resource.Divisions?"军团部门 · 本次会话快照":"军团合同 · 双击合同或按 Enter 查看物品";
    }
    static IEnumerable DepartmentRows(Divisions div)=>
        Enumerable.Range(1,7).Select(i=>new{部门=i,机库=div.HangarName(i),钱包=div.WalletName(i)}).ToArray();

    static IEnumerable ContractRows(List<Contract> list,Dictionary<long,string> parties,long? org,long id)
    {
        var who=org??id;
        string Label(long key)=>Entity(parties,key);
        return list.OrderByDescending(x=>x.date_issued).Select(x=>new{合同ID=x.contract_id,标题=x.title,
            关系=string.Join("、",new[]{(org.HasValue?x.for_corporation&&x.issuer_corporation_id==who:x.issuer_id==who)?"发布":null,x.acceptor_id==who?"接受":null,x.assignee_id==who?"指派":null}.OfType<string>()),
            类型=x.type switch{"auction"=>"拍卖","courier"=>"快递","item_exchange"=>"物品交换","loan"=>"贷款",_=>x.type},状态=Status(x.status),
            发布人=Label(x.issuer_id),发布军团=Label(x.issuer_corporation_id),接受者=Label(x.acceptor_id),指派人=Label(x.assignee_id),起点=Label(x.start_location_id),终点=Label(x.end_location_id),
            标价ISK=x.price,奖励ISK=x.reward,保证金ISK=x.collateral,一口价ISK=x.buyout,发布时间=x.date_issued.LocalDateTime,到期=x.date_expired.LocalDateTime,
            发布人ID=x.issuer_id,发布军团ID=x.issuer_corporation_id,接受者ID=x.acceptor_id,指派人ID=x.assignee_id,起点ID=x.start_location_id,终点ID=x.end_location_id}).ToArray();
    }
    internal void EnsurePilot(){if(bound!=(pilot(),corp?.Invoke()))Reset();}
    internal void Reset()
    {
        applied=null;
        request?.Cancel();
        var next=(pilot(),corp?.Invoke());
        if(bound!=next)
        {
            bound=next;
            grid.ItemsSource=null;
            if(contractStatus!=null){contractStatus.ItemsSource=new[]{"全部状态"};contractStatus.SelectedIndex=0;}
            search.Clear();
            structure.Clear();
        }
        grid.ItemsSource=null;details.Items.Clear();details.Visibility=Visibility.Collapsed;
        if(contractCount!=null)contractCount.Text="";
        note.Text=source==Resource.Market?"输入玩家建筑 ID，按物品、买卖方向和价格汇总剩余量与深度。需有建筑市场访问权限。":
            "读取当前角色获准查阅的数据，所有时间为本机时间。";
    }
    internal void BindRows(IEnumerable rows)
    {
        if(contractStatus!=null)
        {
            var selected=contractStatus.SelectedItem as string;
            grid.ItemsSource=null;
            var options=rows.Cast<object>().Select(ContractStatus).Distinct().Order().Prepend("全部状态").ToArray();
            contractStatus.ItemsSource=options;
            contractStatus.SelectedIndex=Math.Max(0,Array.IndexOf(options,selected));
        }
        grid.ItemsSource=rows;
        Filter();
    }
    static string ContractStatus(object row)=>row.GetType().GetProperty("状态")?.GetValue(row) as string??"未知";
    void Filter()
    {
        if(grid.ItemsSource==null)return;
        string key=search.Text.Trim();
        var view=CollectionViewSource.GetDefaultView(grid.ItemsSource);
        var state=contractStatus is {SelectedIndex:>0}?contractStatus.SelectedItem as string:null;
        view.Filter=key.Length==0 && state==null?null:x=>
            (state==null || ContractStatus(x)==state) && (key.Length==0 || x.ToString()?.Contains(key,StringComparison.OrdinalIgnoreCase)==true);
        if(contractCount!=null && grid.ItemsSource is ICollection rows)contractCount.Text=$"{grid.Items.Count:N0} / {rows.Count:N0} 条";
    }
    void Detail(string title,IEnumerable values)
    {
        var table=Table();table.ItemsSource=values;
        details.Items.Add(new TabItem{Header=title,Content=table});details.Visibility=Visibility.Visible;details.SelectedIndex=0;
    }
    long Selected(string field)
    {
        if(grid.SelectedItem is {} row && row.GetType().GetProperty(field)?.GetValue(row) is long id)return id;
        throw new InvalidOperationException("请先选择需要查看的记录。");
    }
    internal static async Task<string> Token(DesktopServices s,long id,Resource source,CancellationToken ct)
    {
        var saved=s.Db.GetToken(id);
        if(saved==null || !saved.Scopes.Split(' ').Contains(Required(source)))
            throw new InvalidOperationException("缺少 "+Required(source)+"。请在设置中选择对应档位并重新登录。");
        return await s.Sso.GetValidAccessTokenAsync(id,ct);
    }
    internal Task ReadDivisions()=>Read("列表");
    static string Entity(Dictionary<long,string> names,long key)=>key<=0?"—":names.GetValueOrDefault(key,key>int.MaxValue?$"建筑 #{key}":$"#{key}");
    internal static string Status(string value)=>value switch{
        "outstanding"=>"待接受","in_progress"=>"进行中","finished"=>"已完成","finished_issuer"=>"发布方已完成",
        "finished_contractor"=>"承接方已完成","cancelled"=>"已取消","rejected"=>"已拒绝","failed"=>"失败",
        "deleted"=>"已删除","reversed"=>"已撤回",_=>value};
    async Task Read(string action)
    {
        if(request!=null)return;
        EnsurePilot();
        var identity=bound;
        using var cts=new CancellationTokenSource();
        request=cts;
        var ct=cts.Token;
        refresh.IsEnabled=grid.IsEnabled=false;foreach(var b in actions)b.IsEnabled=false;
        try
        {
            var id=identity.Pilot??throw new InvalidOperationException("请先登录并选择角色。");
            if(corp!=null && identity.Corp==null)throw new InvalidOperationException("请先选择军团和读取角色。");
            var detail=action!="列表";
            long chosen=detail?Selected(source==Resource.Colony?"行星ID":"合同ID"):0;
            if(action=="拍卖出价" && grid.SelectedItem?.GetType().GetProperty("类型")?.GetValue(grid.SelectedItem)?.ToString()!="拍卖")
                throw new InvalidOperationException("请选择拍卖合同。");
            long.TryParse(structure.Text.Trim(),out long location);
            if(source==Resource.Market && location<=0)throw new InvalidOperationException("请输入正确的建筑 ID。");
            note.Text="读取中…";
            var token=await Token(services,id,source,ct);
            void Check(){ct.ThrowIfCancellationRequested();if(identity!=(pilot(),corp?.Invoke()))throw new OperationCanceledException();}
            var org=identity.Corp;
            var info="";
            IEnumerable? rows=null;
            var content=new List<(string,IEnumerable)>();
            Dictionary<int,string> Names(IEnumerable<int> ids)=>services.IndustryStore.ShipNames(ids.Distinct().ToArray());
            await Task.Run(async ()=>{
                switch(source)
                {
                    case Resource.PersonalContracts:
                    case Resource.CorpContracts:
                        if(action=="合同物品")
                        {
                            var items=await api.Items(id,org,chosen,token,ct);
                            var names=Names(items.Select(x=>x.type_id));
                            info=items.Length==0?"此合同未返回可见物品。":$"合同 {chosen} · 提供 {items.Count(x=>x.is_included)} 行，索取 {items.Count(x=>!x.is_included)} 行";
                            content.Add(($"合同 {chosen} · 物品",items.Select(x=>new{方向=x.is_included?"提供":"索取",物品=names.GetValueOrDefault(x.type_id,$"#{x.type_id}"),数量=x.quantity,
                                状态=x.raw_quantity==-2?"蓝图拷贝":x.is_singleton?"独立物品":"可堆叠",类型ID=x.type_id,记录ID=x.record_id}).ToArray()));
                        }
                        else if(action=="拍卖出价")
                        {
                            var bids=await api.Bids(id,org,chosen,token,ct);
                            var bidders=await api.ResolveNames(services.Characters,bids.Select(x=>x.bidder_id),ct);
                            content.Add(($"合同 {chosen} · 出价",bids.OrderByDescending(x=>x.amount).Select(x=>new{出价人=Entity(bidders,x.bidder_id),出价ISK=x.amount,时间=x.date_bid.LocalDateTime,出价人ID=x.bidder_id}).ToArray()));
                        }
                        else
                        {
                            if(org is long corporation)
                            {
                                var data=await services.Corporations.ContractsAsync(corporation,id,token,ct);
                                rows=ContractRows(data.Items,data.Names,org,id);
                            }
                            else
                            {
                                var list=await api.Contracts(id,null,token,ct);
                                var structures=services.Db.GetToken(id)?.Scopes.Split(' ').Contains("esi-universe.read_structures.v1")==true;
                                var parties=await api.ResolveNames(services.Characters,list.SelectMany(x=>new[]{x.issuer_id,x.issuer_corporation_id,x.acceptor_id,x.assignee_id,x.start_location_id,x.end_location_id}),ct,structures?token:null);
                                rows=ContractRows(list,parties,null,id);
                            }
                            info="双击合同或按 Enter 查看物品";
                        }
                        break;
                    case Resource.Market:
                        var depth=await api.Depth(location,token,ct);
                        var types=Names(depth.Select(x=>x.Type));
                        rows=depth.OrderBy(x=>x.Type).ThenBy(x=>x.Buy).Select(x=>new{商品=types.GetValueOrDefault(x.Type,$"#{x.Type}"),方向=x.Buy?"买单":"卖单",价格ISK=x.Price,数量=x.Quantity,累计数量=x.Cumulative,挂单数=x.Orders,类型ID=x.Type}).ToArray();
                        info="同方向按最优价格起累计，仅本建筑挂单";
                        break;
                    case Resource.Divisions:
                        var div=await services.Corporations.DivisionsAsync(org!.Value,id,token,ct);
                        rows=DepartmentRows(div);
                        await Dispatcher.InvokeAsync(()=>{Check();DivisionNames?.Invoke(div);services.NotifyHangarsChanged();});
                        break;
                    case Resource.Colony:
                        if(!detail)
                        {
                            var colonies=await api.Colonies(id,token,ct);
                            var systems=await api.ResolveNames(services.Characters,colonies.Select(x=>x.solar_system_id),ct);
                            var planets=colonies.Select(x=>checked((int)x.solar_system_id)).Distinct().SelectMany(services.Sde.Landmarks)
                                .Where(x=>x.Kind=="planet").ToDictionary(x=>(long)x.Id,x=>x.Label);
                            info="双击行星或按 Enter 查看设施、开采、路线与库存";
                            rows=colonies.Select(x=>new{星系=Entity(systems,x.solar_system_id),行星=planets.GetValueOrDefault(x.planet_id,$"#{x.planet_id}"),
                                类型=x.planet_type switch{"barren"=>"贫瘠","gas"=>"气体","ice"=>"冰体","lava"=>"熔岩","oceanic"=>"海洋","plasma"=>"等离子","storm"=>"风暴","temperate"=>"温和",_=>x.planet_type},
                                设施数=x.num_pins,指挥中心等级=x.upgrade_level,更新时间=x.last_update.LocalDateTime,行星ID=x.planet_id,星系ID=x.solar_system_id}).ToArray();
                        }
                        else
                        {
                            var layout=await api.Planet(id,chosen,token,ct);
                            var goods=layout.pins.SelectMany(p=>p.contents??[]).GroupBy(x=>x.type_id).ToList();
                            var names=Names(layout.pins.Select(p=>p.type_id).Concat(layout.routes.Select(r=>r.content_type_id)).Concat(goods.Select(g=>g.Key))
                                .Concat(layout.pins.Select(p=>p.extractor_details?.product_type_id??0)));
                            var formulas=services.ExtendedStore.ListPlanetSchematics().ToDictionary(x=>x.SchematicId,x=>string.IsNullOrWhiteSpace(x.NameZh)?x.NameEn:x.NameZh);
                            string Name(int t)=>names.GetValueOrDefault(t,$"#{t}");
                            var pins=layout.pins.ToDictionary(p=>p.pin_id,p=>$"{Name(p.type_id)} #{p.pin_id}");
                            string PinName(long key)=>pins.GetValueOrDefault(key,$"#{key}");
                            info=$"行星 {chosen} · {layout.pins.Length} 设施 · {layout.links.Length} 连接 · {layout.routes.Length} 路线";
                            content.Add(("设施与开采",layout.pins.Select(p=>new{设施=Name(p.type_id),配方=p.Recipe is int r?formulas.GetValueOrDefault(r,$"#{r}"):"—",
                                开采资源=p.extractor_details?.product_type_id is int product?Name(product):"—",周期秒=p.extractor_details?.cycle_time,每周期数量=p.extractor_details?.qty_per_cycle,
                                到期=p.expiry_time?.LocalDateTime,上次启动=p.last_cycle_start?.LocalDateTime,安装=p.install_time?.LocalDateTime,
                                库存=string.Join("、",(p.contents??[]).Select(x=>$"{Name(x.type_id)} × {x.amount:N0}")),设施ID=p.pin_id,纬度=p.latitude,经度=p.longitude}).ToArray()));
                            content.Add(("连接",layout.links.Select(l=>new{起点=PinName(l.source_pin_id),终点=PinName(l.destination_pin_id),等级=l.link_level}).ToArray()));
                            content.Add(("路线",layout.routes.Select(r=>new{物品=Name(r.content_type_id),数量=r.quantity,起点=PinName(r.source_pin_id),终点=PinName(r.destination_pin_id),途经=string.Join(" → ",(r.waypoints??[]).Select(PinName))}).ToArray()));
                            content.Add(("可用库存",goods.Select(g=>new{物品=Name(g.Key),数量=g.Sum(x=>x.amount),类型ID=g.Key}).ToArray()));
                        }
                        break;
                }
            },ct);
            Check();
            if(detail && chosen!=Selected(source==Resource.Colony?"行星ID":"合同ID"))throw new OperationCanceledException();
            if(rows!=null)BindRows(rows);
            if(rows!=null && org.HasValue)applied=source==Resource.Divisions?services.Corporations.Find(org,id)?.Divisions:services.Corporations.Find(org,id)?.Contracts;
            details.Items.Clear();foreach(var (title,items) in content)Detail(title,items);
            var count=contractCount==null?$" · {grid.Items.Count:N0} 条":"";
            note.Text=$"ESI · {DateTime.Now:MM-dd HH:mm:ss}{count}  {info}";
        }
        catch(OperationCanceledException){if(identity==bound)note.Text="读取已取消";}
        catch(Core.Networking.EsiHttpException e) when(source==Resource.Divisions && e.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
        {
            if(identity!=bound)return;
            grid.ItemsSource=null;
            if(bound is (long pilotId,long corpId))services.Corporations.Forget(corpId,pilotId,CorporationRead.Divisions);
            DivisionNames?.Invoke(new(null,null));
            services.NotifyHangarsChanged();
            note.Text="无权读取军团部门，已恢复默认名称。请检查授权和职位。";
        }
        catch(Exception e){note.Text="读取失败，未覆盖已有结果。"+e.Message;}
        finally{request=null;refresh.IsEnabled=grid.IsEnabled=true;foreach(var b in actions)b.IsEnabled=true;}
    }
}
