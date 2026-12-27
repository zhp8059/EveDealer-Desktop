using System.Windows;
using System.Windows.Controls;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

internal sealed partial class PilotHubView
{
    Action StandingTable(List<Person> users,Func<long,string> name,CancellationToken ct)
    {
        var lines=new List<Line>();
        var summary=new List<(string Pilot,string Estimate)>();
        var stamps=s.Characters.SnapshotTimes();
        foreach(var u in users)
        {
            ct.ThrowIfCancellationRequested();
            if(u.Info.Standings is not {} values)
            {
                summary.Add((u.Name,!u.Has(PilotReads.Required(PilotReads.Resource.Standings)) || u.Info.Missing.Contains("NPC 声望")?"未授权":"读取失败"));
                continue;
            }
            string estimate="缺少技能快照";
            if(stamps.ContainsKey((u.Id,"skills")))
            {
                int level=s.Characters.GetSkills(u.Id).FirstOrDefault(x=>x.SkillId==3446)?.ActiveLevel??0;
                estimate=$"经纪人关系学 {level} 级 · {PilotReads.JitaRate(values,level):0.####}%";
            }
            summary.Add((u.Name,estimate));
            foreach(var x in values.OrderByDescending(x=>x.standing))
            {
                var kind=x.from_type switch{"agent"=>"代理人","npc_corp"=>"NPC 军团","faction"=>"势力",_=>"其他"};
                var label=x.from_id switch{1000035=>"加达里海军",500001=>"加达里合众国",_=>name(x.from_id)};
                lines.Add(new(u.Name,kind,$"{u.Name} {kind} {label} {x.from_id} {x.standing}",
                    [label,x.standing,kind,u.Name,x.from_id]));
            }
        }
        return ()=>
        {
            var cards=new WrapPanel();
            foreach(var item in summary)
                cards.Children.Add(Card(new StackPanel{Children={Text(item.Pilot,15,"SignalBrush"),Text(item.Estimate)}},220));
            Table($"已读取 {users.Count(u=>u.Info.Standings!=null)}/{users.Count} 人   ·   原始声望 {lines.Count:N0} 条",
                ["名称","原始声望","类别","角色","对象 ID"],lines,OptionsFor(lines.Select(x=>x.A),"全部角色"),
                OptionsFor(lines.Select(x=>x.B),"全部类别"),
                new ScrollViewer{Content=cards,MaxHeight=154,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        };
    }

    async Task<Action> Private(List<Person> users,string tab,bool online,CancellationToken ct)
    {
        if(!online && !users.Any(u=>u.Info.Updated!=default))
            return ()=>body.Content=Card(Text(tab switch{
                "NPC 声望"=>"点击“刷新当前模块”查看势力、NPC 军团和代理人的原始声望，以及吉他 4-4 中介费估算。可选择单个角色或全部角色。",
                "邮件"=>"点击“刷新当前模块”查看已授权的邮件。旧授权未含邮件权限时需重新登录，正文只在选中后读取。草稿和标记仅在本地使用。",
                "合同"=>"点击“刷新当前模块”汇总个人合同。双击查看物品，选中拍卖可查看出价。",
                _=>"读取角色忠诚点后，使用本机 LP 商店缓存和市场价格估算兑换收益。"},15));
        var label=tab=="合同"?"个人合同":tab;
        bool Available(Person u)=>tab switch
        {
            "NPC 声望"=>u.Info.Standings!=null,"忠诚点"=>u.Info.Lp!=null,
            "合同"=>u.Info.Contracts!=null,_=>u.Info.Mail!=null
        };
        if(tab!="NPC 声望" && !users.Any(Available))
        {
            var denied=users.Count(u=>u.Scopes.Length==0 || u.Info.Missing.Contains(label));
            return ()=>body.Content=Card(Text($"{tab} · 未授权或登录失效 {denied} 人 · 读取失败 {users.Count-denied} 人 · 数据未知",15));
        }
        IEnumerable<long> Keys(Person u)=>tab switch
        {
            "NPC 声望"=>(u.Info.Standings??[]).Select(x=>x.from_id),
            "忠诚点"=>(u.Info.Lp??[]).Select(x=>(long)x.corporation_id),
            "合同"=>(u.Info.Contracts??[]).SelectMany(x=>new[]{x.issuer_id,x.issuer_corporation_id,x.assignee_id,x.acceptor_id,x.start_location_id,x.end_location_id}),
            _=>(u.Info.Mail??[]).Select(x=>x.from)
        };
        var keys=users.SelectMany(Keys).Where(id=>id>0).Distinct().ToArray();
        var reads=new PilotReads(s.Esi);
        var names=online?await reads.ResolveNames(s.Characters,keys,ct):s.Characters.GetUniverseNames(keys);
        if(online && tab=="合同")
        {
            foreach(var u in users.Where(u=>u.Info.Contracts!=null && u.Scopes.Split(' ').Contains("esi-universe.read_structures.v1")))
            {
                var missing=u.Info.Contracts!.SelectMany(x=>new[]{x.start_location_id,x.end_location_id})
                    .Where(id=>id>int.MaxValue&&!names.ContainsKey(id)).Distinct().ToArray();
                if(missing.Length==0)continue;
                try
                {
                    var token=await s.Sso.GetValidAccessTokenAsync(u.Id,ct);
                    foreach(var pair in await reads.ResolveNames(s.Characters,missing,ct,token))names[pair.Key]=pair.Value;
                }
                catch(Exception)when(!ct.IsCancellationRequested){u.Info.Failed.Add("建筑名称");}
            }
        }
        foreach(var u in users)names[u.Id]=u.Name;
        string Name(long id)=>id==0?"—":names.GetValueOrDefault(id,$"#{id}");
        if(tab=="NPC 声望")return StandingTable(users,Name,ct);
        if(tab=="邮件")
        {
            var mail=users.SelectMany(u=>(u.Info.Mail??[]).Select(x=>new Envelope(u,x,Name(x.from)))).OrderByDescending(x=>x.Mail.timestamp).ToList();
            return ()=>MailView(mail);
        }
        if(tab=="忠诚点")
        {
            var balances=users.SelectMany(u=>(u.Info.Lp??[]).Select(x=>(User:u.Name,Pilot:u.Id,Corp:x.corporation_id,Points:x.loyalty_points)))
                .OrderByDescending(x=>x.Points).ToList();
            return ()=>
            {
                var output=Options("成品 · 买单","成品 · 卖单");
                var materials=Options("材料 · 卖单","材料 · 买单");
                var tools=new WrapPanel{Children={output,materials,ButtonOf("LP 商店",()=>shell.NavigateTo("lp-store")),Text("吉他星域 · 自定义价优先 · 税费按全局设置或角色技能，NPC 中立声望 · 按单次净收益估算余额，不筛历史成交量，未核多次兑换深度")}};
                var panel=new DockPanel();
                DockPanel.SetDock(tools,Dock.Top);panel.Children.Add(tools);
                var display=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
                panel.Children.Add(display);
                body.Content=panel;
                int version=0;
                bool valuing=false;
                async void Revalue()
                {
                    int stamp=++version;
                    valuing=true;
                    var sell=output.SelectedIndex==0?"buy":"sell";
                    var buy=materials.SelectedIndex==0?"sell":"buy";
                    display.Content=Text("正在计算可兑换商品…");
                    try
                    {
                        var lines=await Task.Run(()=>
                        {
                            var result=new List<Line>();
                            foreach(var x in balances)
                            {
                                if(stamp!=Volatile.Read(ref version))break;
                                var (rate,item)=LpStoreView.BestRate(s,x.Corp,x.Points,sell,buy,x.Pilot);
                                var name=Name(x.Corp);
                                result.Add(new(x.User,name,$"{name} {x.User} {item}",[name,x.User,x.Points,MathRound(rate),MathRound(rate*x.Points),item]));
                            }
                            return result;
                        });
                        if(version!=stamp||body.Content!=panel)return;
                        Table($"已读取 {users.Count(u=>u.Info.Lp!=null)}/{users.Count} 人    ·    {balances.Select(x=>x.Corp).Distinct().Count()} 家军团    ·    合计 {balances.Sum(x=>x.Points):N0} LP",
                            ["军团","角色","忠诚点","ISK / LP","按比率估值 ISK","余额内最高正收益项（不筛成交）"],lines,OptionsFor(lines.Select(x=>x.A),"全部角色"),OptionsFor(lines.Select(x=>x.B),"全部军团"),target:display);
                    }
                    catch(Exception e){if(stamp==version)display.Content=Text(PublicIntel.DisplayError(e));}
                    finally{if(stamp==version)valuing=false;}
                }
                panel.Unloaded+=(_,_)=>version++;
                panel.Loaded+=(_,_)=>{if(version>1 && valuing)Revalue();};
                output.SelectionChanged+=(_,_)=>Revalue();materials.SelectionChanged+=(_,_)=>Revalue();
                Revalue();
            };
        }
        var entries=users.SelectMany(u=>(u.Info.Contracts??[]).Select(c=>(u.Id,u.Name,Contract:c))).ToArray();
        var rows=PilotDataView.ContractRows(entries,names,null);
        var summary=$"已读取 {users.Count(x=>x.Info.Contracts!=null)}/{users.Count} 人   ·   同一合同按编号合并   ·   双击或按 Enter 查看物品";
        return ()=>
        {
            var view=new PilotDataView(s,PilotReads.Resource.PersonalContracts,()=>pilot);
            view.BindPersonal(rows,summary);
            body.Content=view;
        };
    }
}
