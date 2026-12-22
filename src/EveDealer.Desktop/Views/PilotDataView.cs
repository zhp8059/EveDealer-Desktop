using System.Collections;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using static EveDealer.Core.Services.PilotReads;

namespace EveDealer.Desktop.Views;

// Private rows live only in the current viewer's page. Changing pilot cancels and clears the previous request.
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
    readonly TextBlock note=new(){TextWrapping=TextWrapping.Wrap,Margin=new(3,6,3,6)};
    readonly DataGrid grid=Table();
    readonly TabControl details=new(){Visibility=Visibility.Collapsed};
    readonly List<Button> actions=[];
    CancellationTokenSource? request;
    (long? Pilot,long? Corp) bound;
    internal Action<Divisions>? DivisionNames;

    static DataGrid Table()
    {
        var table=new DataGrid{IsReadOnly=true,CanUserAddRows=false,AutoGenerateColumns=true,EnableRowVirtualization=true,
            EnableColumnVirtualization=true,SelectionMode=DataGridSelectionMode.Single};
        table.AutoGeneratingColumn+=(_,e)=>{
            if(e.Column is not DataGridTextColumn col)return;
            string? format=e.PropertyType==typeof(decimal) || e.PropertyType==typeof(decimal?)?"N2":
                e.PropertyType==typeof(DateTime) || e.PropertyType==typeof(DateTime?)?"yyyy-MM-dd HH:mm:ss":
                e.PropertyName is "数量" or "累计数量" or "挂单数"?"N0":null;
            col.Binding=new Binding(e.PropertyName){StringFormat=format,TargetNullValue="—",Mode=BindingMode.OneWay};
            col.MinWidth=82;
            var style=new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,TextAlignment.Center));
            style.Setters.Add(new Setter(VerticalAlignmentProperty,VerticalAlignment.Center));
            col.ElementStyle=style;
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
        bar.Children.Add(new TextBlock{Text="  筛选 ",VerticalAlignment=VerticalAlignment.Center});
        bar.Children.Add(search);
        search.TextChanged+=(_,_)=>Filter();
        DockPanel.SetDock(bar,Dock.Top);root.Children.Add(bar);
        DockPanel.SetDock(note,Dock.Top);root.Children.Add(note);
        grid.SelectionChanged+=(_,_)=>{details.Visibility=Visibility.Collapsed;details.Items.Clear();};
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

    internal void EnsurePilot(){if(bound!=(pilot(),corp?.Invoke()))Reset();}
    internal void Reset()
    {
        request?.Cancel();
        var next=(pilot(),corp?.Invoke());
        if(bound!=next)
        {
            bound=next;
            grid.ItemsSource=null;
            search.Clear();
            structure.Clear();
        }
        grid.ItemsSource=null;details.Items.Clear();details.Visibility=Visibility.Collapsed;
        note.Text=source==Resource.Market?"输入玩家建筑 ID，按物品、买卖方向和价格汇总剩余量与深度。需有建筑市场访问权限。":
            "读取当前角色获准查阅的数据，所有时间为本机时间。"+(source==Resource.Standings?"吉他中介费按原始声望计算。":"");
    }
    void Filter()
    {
        if(grid.ItemsSource==null)return;
        string key=search.Text.Trim();
        var view=CollectionViewSource.GetDefaultView(grid.ItemsSource);
        view.Filter=key.Length==0?null:x=>x.ToString()?.Contains(key,StringComparison.OrdinalIgnoreCase)==true;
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
                            content.Add(($"合同 {chosen} · 物品",items.Select(x=>new{方向=x.is_included?"提供":"索取",物品=names.GetValueOrDefault(x.type_id,$"#{x.type_id}"),数量=x.quantity,蓝图=x.raw_quantity==-2?"拷贝":x.raw_quantity==-1?"原件":"—",类型ID=x.type_id}).ToArray()));
                        }
                        else if(action=="拍卖出价")
                        {
                            var bids=await api.Bids(id,org,chosen,token,ct);
                            content.Add(($"合同 {chosen} · 出价",bids.OrderByDescending(x=>x.amount).Select(x=>new{出价人=x.bidder_id,出价ISK=x.amount,时间=x.date_bid.LocalDateTime}).ToArray()));
                        }
                        else
                        {
                            var list=await api.Contracts(id,org,token,ct);
                            var who=org??id;
                            rows=list.OrderByDescending(x=>x.date_issued).Select(x=>new{合同ID=x.contract_id,标题=x.title,
                                关系=string.Join("、",new[]{(org.HasValue?x.for_corporation&&x.issuer_corporation_id==who:x.issuer_id==who)?"发布":null,x.acceptor_id==who?"接受":null,x.assignee_id==who?"指派":null}.OfType<string>()),
                                类型=x.type switch{"auction"=>"拍卖","courier"=>"快递","item_exchange"=>"物品交换",_=>x.type},状态=x.status,
                                标价ISK=x.price,奖励ISK=x.reward,保证金ISK=x.collateral,一口价ISK=x.buyout,发布时间=x.date_issued.LocalDateTime,到期=x.date_expired.LocalDateTime,
                                发布人=x.issuer_id,发布军团=x.issuer_corporation_id,接受者=x.acceptor_id,指派人=x.assignee_id,起点=x.start_location_id,终点=x.end_location_id}).ToArray();
                        }
                        break;
                    case Resource.Market:
                        var depth=await api.Depth(location,token,ct);
                        var types=Names(depth.Select(x=>x.Type));
                        rows=depth.OrderBy(x=>x.Type).ThenBy(x=>x.Buy).Select(x=>new{商品=types.GetValueOrDefault(x.Type,$"#{x.Type}"),方向=x.Buy?"买单":"卖单",价格ISK=x.Price,数量=x.Quantity,累计数量=x.Cumulative,挂单数=x.Orders,类型ID=x.Type}).ToArray();
                        info="同方向按最优价格起累计，仅本建筑挂单";
                        break;
                    case Resource.Divisions:
                        var div=await api.Departments(org!.Value,token,ct);
                        rows=Enumerable.Range(1,7).Select(i=>new{部门=i,机库=div.hangar?.FirstOrDefault(x=>x.division==i)?.name??$"机库 {i}",钱包=div.wallet?.FirstOrDefault(x=>x.division==i)?.name??$"钱包 {i}"}).ToArray();
                        await Dispatcher.InvokeAsync(()=>{Check();DivisionNames?.Invoke(div);});
                        break;
                    case Resource.Standings:
                        var standings=await api.Standings(id,token,ct);
                        var skills=services.Characters.GetSkills(id);
                        var level=skills.FirstOrDefault(x=>x.SkillId==3446)?.ActiveLevel??0;
                        info=skills.Count==0?"缺少技能快照，刷新角色后可计算吉他费率":$"经纪人关系学 {level} 级 · 吉他 4-4 中介费 {JitaRate(standings,level):0.####}%";
                        var owners=services.Characters.GetUniverseNames(standings.Select(x=>x.from_id));
                        rows=standings.OrderByDescending(x=>x.standing).Select(x=>new{类别=x.from_type switch{"agent"=>"代理人","npc_corp"=>"NPC 军团","faction"=>"势力",_=>x.from_type},
                            名称=x.from_id switch{1000035=>"加达里海军",500001=>"加达里合众国",_=>owners.GetValueOrDefault(x.from_id,$"#{x.from_id}")},原始声望=x.standing.ToString("0.####"),对象ID=x.from_id}).ToArray();
                        break;
                    case Resource.Colony:
                        if(!detail)
                        {
                            var colonies=await api.Colonies(id,token,ct);
                            rows=colonies.Select(x=>new{行星ID=x.planet_id,类型=x.planet_type,星系ID=x.solar_system_id,设施数=x.num_pins,指挥中心等级=x.upgrade_level,更新时间=x.last_update.LocalDateTime}).ToArray();
                        }
                        else
                        {
                            var layout=await api.Planet(id,chosen,token,ct);
                            var goods=layout.pins.SelectMany(p=>p.contents??[]).GroupBy(x=>x.type_id).ToList();
                            var names=Names(layout.pins.Select(p=>p.type_id).Concat(layout.routes.Select(r=>r.content_type_id)).Concat(goods.Select(g=>g.Key)));
                            string Name(int t)=>names.GetValueOrDefault(t,$"#{t}");
                            content.Add(("设施",layout.pins.Select(p=>new{设施ID=p.pin_id,设施=Name(p.type_id),配方ID=p.schematic_id,纬度=p.latitude,经度=p.longitude,到期=p.expiry_time?.LocalDateTime}).ToArray()));
                            content.Add(("连接",layout.links.Select(l=>new{起点=l.source_pin_id,终点=l.destination_pin_id,等级=l.link_level}).ToArray()));
                            content.Add(("路线",layout.routes.Select(r=>new{物品=Name(r.content_type_id),数量=r.quantity,起点=r.source_pin_id,终点=r.destination_pin_id,途经=string.Join(" → ",r.waypoints??[])}).ToArray()));
                            content.Add(("可用库存",goods.Select(g=>new{物品=Name(g.Key),数量=g.Sum(x=>x.amount),类型ID=g.Key}).ToArray()));
                        }
                        break;
                }
            },ct);
            Check();
            if(detail && chosen!=Selected(source==Resource.Colony?"行星ID":"合同ID"))throw new OperationCanceledException();
            if(rows!=null){grid.ItemsSource=rows;Filter();}
            details.Items.Clear();foreach(var (title,items) in content)Detail(title,items);
            note.Text=$"ESI · {DateTime.Now:MM-dd HH:mm:ss} · {grid.Items.Count:N0} 条  {info}";
        }
        catch(OperationCanceledException){if(identity==bound)note.Text="读取已取消";}
        catch(Exception e){note.Text="读取失败，未覆盖已有结果。"+e.Message;}
        finally{request=null;refresh.IsEnabled=grid.IsEnabled=true;foreach(var b in actions)b.IsEnabled=true;}
    }
}
