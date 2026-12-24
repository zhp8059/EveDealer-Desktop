using System.Windows;
using System.Windows.Controls;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

internal sealed partial class PilotHubView
{
    async Task<Action> Private(List<Person> users,string tab,bool online,CancellationToken ct)
    {
        if(!online)
            return ()=>body.Content=Card(Text(tab switch{
                "邮件"=>"点击“读取本页”查看已授权的邮件。需要在角色中心档位勾选邮件正文，正文只在选中后读取。草稿和标记仅在本地使用。",
                "合同"=>"读取个人合同后可按方向、类型和状态查看。合同物品与竞价详情仍可从市场交易中的个人合同打开。",
                _=>"读取角色忠诚点后，使用本机 LP 商店缓存和市场价格估算兑换收益。"},15));
        IEnumerable<long> Keys(Person u)=>tab switch
        {
            "忠诚点"=>(u.Info.Lp??[]).Select(x=>(long)x.corporation_id),
            "合同"=>(u.Info.Contracts??[]).SelectMany(x=>new[]{x.issuer_id,x.assignee_id,x.acceptor_id,x.start_location_id,x.end_location_id}),
            _=>(u.Info.Mail??[]).Select(x=>x.from)
        };
        var keys=users.SelectMany(Keys).Where(id=>id>0).Distinct().ToArray();
        var names=await new PilotReads(s.Esi).ResolveNames(s.Characters,keys,ct);
        foreach(var u in users)names[u.Id]=u.Name;
        string Name(long id)=>id==0?"—":names.GetValueOrDefault(id,$"#{id}");
        if(tab=="邮件")
        {
            var mail=users.SelectMany(u=>(u.Info.Mail??[]).Select(x=>new Envelope(u,x,Name(x.from)))).OrderByDescending(x=>x.Mail.timestamp).ToList();
            return ()=>MailView(mail);
        }
        if(tab=="忠诚点")
        {
            var balances=users.SelectMany(u=>(u.Info.Lp??[]).Select(x=>(User:u.Name,Corp:x.corporation_id,Points:x.loyalty_points)))
                .OrderByDescending(x=>x.Points).ToList();
            return ()=>
            {
                var output=Options("成品 · 买单","成品 · 卖单");
                var materials=Options("材料 · 卖单","材料 · 买单");
                var tools=new WrapPanel{Children={output,materials,ButtonOf("LP 商店",()=>shell.NavigateTo("lp-store")),Text("吉他星域 · 缺价回退市场均价 / 调整价 · 税 1.5% 经纪费 1%")}};
                var panel=new DockPanel();
                DockPanel.SetDock(tools,Dock.Top);panel.Children.Add(tools);
                var display=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
                panel.Children.Add(display);
                body.Content=panel;
                int version=0;
                async void Revalue()
                {
                    int stamp=++version;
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
                                var (rate,item)=LpStoreView.BestRate(s,x.Corp,x.Points,sell,buy);
                                var name=Name(x.Corp);
                                result.Add(new(x.User,name,$"{name} {x.User} {item}",[name,x.User,x.Points,MathRound(rate),MathRound(rate*x.Points),item]));
                            }
                            return result;
                        });
                        if(version!=stamp||body.Content!=panel)return;
                        Table($"已读取 {users.Count(u=>u.Info.Lp!=null)}/{users.Count} 人    ·    {balances.Select(x=>x.Corp).Distinct().Count()} 家军团    ·    合计 {balances.Sum(x=>x.Points):N0} LP",
                            ["军团","角色","忠诚点","ISK / LP","按比率估值 ISK","最高正收益兑换项"],lines,OptionsFor(lines.Select(x=>x.A),"全部角色"),OptionsFor(lines.Select(x=>x.B),"全部军团"),target:display);
                    }
                    catch(Exception e){if(stamp==version)display.Content=Text(PublicIntel.DisplayError(e));}
                }
                panel.Unloaded+=(_,_)=>version++;
                output.SelectionChanged+=(_,_)=>Revalue();materials.SelectionChanged+=(_,_)=>Revalue();
                Revalue();
            };
        }
        var rows=new List<Line>();
        foreach(var group in users.SelectMany(u=>(u.Info.Contracts??[]).Select(c=>(User:u,C:c))).GroupBy(x=>x.C.contract_id).OrderByDescending(g=>g.First().C.date_issued))
        {
            var c=group.First().C;
            var type=c.type switch{"courier"=>"快递","item_exchange"=>"物品交换","auction"=>"拍卖",_=>c.type};
            var active=c.status is "outstanding" or "in_progress";
            var direction=group.Any(x=>x.User.Id==c.issuer_id)?"发出":group.Any(x=>x.User.Id==c.assignee_id || x.User.Id==c.acceptor_id)?"收到":"相关";
            var owner=string.Join("、",group.Select(x=>x.User.Name));
            var state=active?"进行中":"历史";
            rows.Add(new(state,type,$"{owner} {c.title} {c.contract_id} {Name(c.issuer_id)} {Name(c.assignee_id)} {Name(c.start_location_id)} {Name(c.end_location_id)} {direction}",
                [type,c.title??"—",direction,c.status,owner,Name(c.issuer_id),Name(c.assignee_id),c.price,c.reward,c.collateral,Name(c.start_location_id),Name(c.end_location_id),When(c.date_expired),c.contract_id]));
        }
        return ()=>Table($"已读取 {users.Count(x=>x.Info.Contracts!=null)}/{users.Count} 人   ·   进行中 {rows.Count(r=>r.A=="进行中")}   ·   历史 {rows.Count(r=>r.A=="历史")}   ·   搜索“发出”或“收到”可筛选方向",
            ["类型","标题","方向","状态","关联角色","发布人","受让人","价格","报酬","抵押","起点","终点","到期 UTC","编号"],
            rows,["全部状态","进行中","历史"],OptionsFor(rows.Select(x=>x.B),"全部类型"),ButtonOf("个人合同详情（全局所选角色）",()=>shell.NavigateTo("pilot-contracts")));
    }
}
