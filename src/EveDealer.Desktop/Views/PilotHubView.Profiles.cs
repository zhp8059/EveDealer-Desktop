using System.Windows;
using System.Windows.Controls;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

internal sealed partial class PilotHubView
{
    SqliteConnection Open()
    {
        var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=s.Db.DbPath,Mode=SqliteOpenMode.ReadOnly}.ToString());
        c.Open();
        return c;
    }

    record Skill(int Id,string Name,string Group);
    List<Skill> SkillBook()
    {
        using var c=Open();
        using var cmd=c.CreateCommand();
        cmd.CommandText="""
            SELECT type_id,COALESCE(NULLIF(t.name_zh,''),t.name_en),COALESCE(NULLIF(g.name_zh,''),g.name_en)
            FROM sde_types t JOIN sde_groups g ON t.group_id=g.group_id
            WHERE g.category_id=16 AND t.published=1 ORDER BY 3,2
            """;
        using var r=cmd.ExecuteReader();
        var result=new List<Skill>();
        while(r.Read())result.Add(new(r.GetInt32(0),r.GetString(1),r.GetString(2)));
        return result;
    }

    Action Profiles(List<Person> people,string tab,CancellationToken ct)
    {
        var stamps=s.Characters.SnapshotTimes();
        bool Known(Person u,string module)=>stamps.ContainsKey((u.Id,module));
        var skills=people.ToDictionary(u=>u.Id,u=>s.Characters.GetSkills(u.Id));
        var ids=people.SelectMany(p=>p.Info.Implants??[])
            .Concat(people.SelectMany(p=>p.Info.Locations?.jump_clones??[]).SelectMany(c=>c.implants??[]))
            .Concat(people.SelectMany(p=>p.Info.Queue??[]).Select(x=>x.skill_id))
            .Concat(people.Select(p=>p.Info.CurrentShip?.ship_type_id??0)).Distinct().ToArray();
        var types=s.IndustryStore.ShipNames(ids);
        string Type(int id)=>types.GetValueOrDefault(id,$"#{id}");
        var places=s.Characters.GetUniverseNames(people.SelectMany(p=>new[]{p.Profile.SolarSystemId,p.Profile.StationId,p.Info.Locations?.home_location?.location_id??0})
            .Concat(people.SelectMany(p=>p.Info.Locations?.jump_clones??[]).Select(c=>c.location_id)));
        string Place(long id)=>id<=0?"未知":places.GetValueOrDefault(id,$"#{id}");
        long? Points(Person u)=>u.Info.Sp?.total_sp??(Known(u,"skills")?skills[u.Id].Sum(x=>x.SkillPoints):null);
        ct.ThrowIfCancellationRequested();
        if(tab=="技能")
        {
            var book=SkillBook();
            return ()=>ShowSkills(people,skills,book,Type,u=>Known(u,"skills"));
        }
        if(tab=="植入体")
            return ()=>
            {
                var stack=new StackPanel();
                foreach(var u in people)
                {
                    var info=u.Info;
                    var loc=info.Locations;
                    stack.Children.Add(Text($"{u.Name}    医疗克隆 · {Place(loc?.home_location?.location_id??0)}",16,"SignalBrush"));
                    stack.Children.Add(Text($"上次克隆跳跃 {When(loc?.last_clone_jump_date)}   ·   上次跳跃 {When(info.Jump?.last_jump_date)}   ·   疲劳 {Jump(info.Jump)}   ·   冷却至 {When(info.Jump?.jump_activation_expire_date)} UTC"));
                    var clones=new WrapPanel();
                    void Add(string name,int[]? items)
                    {
                        var list=new StackPanel{Children={Text(name,15,"SignalBrush")}};
                        if(items is not {Length:>0})list.Children.Add(Text(items==null?"未读取":"无植入体"));
                        else foreach(var id in items)list.Children.Add(WithIcon(id,Type(id)));
                        clones.Children.Add(Card(list,300));
                    }
                    Add("当前身体",info.Implants);
                    foreach(var c in loc?.jump_clones??[])Add($"{c.name} · {Place(c.location_id)}",c.implants??[]);
                    stack.Children.Add(clones);
                }
                body.Content=Scroll(stack);
            };
        var current=people.Count==1 ? (long?)people[0].Id:null;
        var jobs=s.Characters.GetIndustryJobs(current,"character").ToLookup(j=>j.OwnerId);
        var orders=s.Characters.GetCharacterOrders(current,true).Where(o=>!o.IsCorporation).ToLookup(o=>o.CharacterId);
        var wallets=s.Characters.KnownWallets();
        var cash=people.Where(p=>wallets.ContainsKey(p.Id)).ToList();
        var sp=people.Select(Points).OfType<long>().ToList();
        return ()=>
        {
            var cards=new WrapPanel();
            cards.Loaded+=(_,_)=>cards.SetValue(BattleThumb.CatalogProperty,
                BattleReportImages.Create(s.Config.DataDirectory,!s.Config.OfflineImages && !shell.SuppressStartupAutomation));
            cards.Unloaded+=(_,_)=>{
                (cards.GetValue(BattleThumb.CatalogProperty) as BattleReportImages)?.Dispose();
                cards.ClearValue(BattleThumb.CatalogProperty);
            };
            var top=new WrapPanel();
            foreach(var (title,value) in new[]{
                ("角色",people.Count.ToString()),($"在线 · 已知 {people.Count(x=>x.Info.Status!=null)} 人",people.Any(x=>x.Info.Status!=null)?people.Count(x=>x.Info.Status?.online==true).ToString():"未知"),
                ($"钱包 ISK · 已知 {cash.Count} 人",cash.Count==0?"未知":cash.Sum(x=>wallets[x.Id].Balance).ToString("N2")),
                ($"技能点 · 已知 {sp.Count} 人",sp.Count==0?"未知":sp.Sum().ToString("N0"))})
                top.Children.Add(Card(new StackPanel{Children={Text(title,12,"TextMutedBrush"),Text(value,18,"SignalBrush")}},195));
            foreach(var u in people)
            {
                var i=u.Info;
                var head=new StackPanel{Children={Text($"{u.Name}  ·  {i.Status?.online switch{true=>"在线",false=>"离线",_=>"状态未知"}}",16,"SignalBrush"),Text(u.Profile.CorporationName)}};
                var header=new DockPanel();
                header.Children.Add(new BattleThumb{Id=u.Id,Width=50,Height=50,Margin=new(4),ToolTip=u.Name});
                header.Children.Add(head);
                var wallet=wallets.TryGetValue(u.Id,out var value)?value.Balance.ToString("N2")+" ISK":
                    !u.Has(PilotLedger.WalletScope)?"钱包未授权或登录失效":Known(u,"wallet.failed")?"钱包读取失败":"余额未知";
                var state=Known(u,"jobs")?$"{jobs[u.Id].Count(j=>State(j)=="进行中")} 进行中 · {jobs[u.Id].Count(j=>State(j)=="可交付")} 可交付":"未知";
                var queue=i.Queue?.OrderBy(x=>x.queue_position).FirstOrDefault();
                var panel=new StackPanel{Children={header,
                    Text($"{Place(u.Profile.SolarSystemId)}  /  {(i.CurrentShip is {} ship ? Type(ship.ship_type_id) : "舰船未知")}"),
                    Text(wallet,16),Text($"{Points(u)?.ToString("N0")??"未知"} SP   ·   未分配 {i.Sp?.unallocated_sp?.ToString("N0")??"—"}"),
                    Text(queue==null ? (i.Queue==null?"训练队列未读取":"队列为空") : $"{Type(queue.skill_id)} {queue.finished_level}  ·  {Left(queue.finish_date)}"),
                    Progress(queue),Text($"跳跃疲劳 {Jump(i.Jump)}   ·   跳跃克隆 {i.Locations?.jump_clones?.Length.ToString()??"—"}"),
                    Text($"工业 {state}   ·   订单 {(Known(u,"orders")?orders[u.Id].Count().ToString():"—")}"),
                    new WrapPanel{Children={ButtonOf("技能",()=>Select(u.Id,"技能")),ButtonOf("资产",()=>Select(u.Id,"资产")),ButtonOf("工业",()=>Select(u.Id,"工业")),
                        new TextBlock{Text=$"权限 {u.Scopes.Split(' ',StringSplitOptions.RemoveEmptyEntries).Length}",ToolTip=u.Scopes.Replace(' ','\n'),Margin=new(6),VerticalAlignment=VerticalAlignment.Center}}}}};
                cards.Children.Add(Card(panel,343));
            }
            body.Content=Scroll(new StackPanel{Children={top,cards}});
        };
    }

    static string Jump(PilotBriefing.Fatigue? j)=>j==null?"未知":j.jump_fatigue_expire_date is {} end && end>DateTimeOffset.UtcNow?Left(end):"无";
    static FrameworkElement Progress(PilotBriefing.Training? q)=>q?.start_date is {} start && q.finish_date is {} end?
        Bar((DateTimeOffset.UtcNow-start).TotalSeconds,(end-start).TotalSeconds):Bar(0,1);
    DockPanel WithIcon(int id,string label)
    {
        var line=new DockPanel();
        if(s.GetIconImage(id) is {} img)line.Children.Add(new Image{Source=img,Width=24,Height=24});
        line.Children.Add(Text(label));
        return line;
    }

    void ShowSkills(List<Person> people,Dictionary<long,IReadOnlyList<CharacterSkillRow>> skills,List<Skill> book,Func<int,string> type,Func<Person,bool> synced)
    {
        var selector=Options(people.Select(u=>u.Name).ToArray());
        var search=Search("技能名称或编号");
        var untrained=new CheckBox{Content="含未训练",VerticalAlignment=VerticalAlignment.Center,Margin=new(6)};
        var details=new StackPanel();
        var groups=new WrapPanel();
        var list=new StackPanel();
        string? group=null;
        void Draw()
        {
            details.Children.Clear();groups.Children.Clear();list.Children.Clear();
            var u=people[selector.SelectedIndex];
            var known=skills[u.Id].ToDictionary(x=>x.SkillId);
            var entries=book.Concat(known.Keys.Except(book.Select(x=>x.Id)).Select(id=>new Skill(id,$"#{id}","其余技能"))).ToArray();
            var i=u.Info;
            var sp=i.Sp?.total_sp??(synced(u)?known.Values.Sum(x=>x.SkillPoints):(long?)null);
            var trainedCount=synced(u)?known.Values.Count(x=>x.TrainedLevel>0).ToString():"未知";
            details.Children.Add(Text($"已训练 {trainedCount} 项   ·   {sp?.ToString("N0")??"未知"} SP   ·   可分配 {i.Sp?.unallocated_sp?.ToString("N0")??"未知"} SP",16,"SignalBrush"));
            if(i.Stats is {} a)details.Children.Add(Text($"智力 {a.intelligence}   记忆 {a.memory}   感知 {a.perception}   毅力 {a.willpower}   魅力 {a.charisma}   ·   额外重映射 {a.bonus_remaps??0}"));
            var queue=new StackPanel();
            foreach(var q in (i.Queue??[]).OrderBy(x=>x.queue_position))
                queue.Children.Add(Text($"{q.queue_position+1}.  {type(q.skill_id)}  →  {q.finished_level}    {When(q.finish_date)} UTC   {Left(q.finish_date)}"));
            details.Children.Add(new Expander{Header=i.Queue==null?"训练队列未读取":$"训练队列 · {queue.Children.Count} 项",IsExpanded=queue.Children.Count>0,Content=new ScrollViewer{Content=queue,MaxHeight=125,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}});
            var buckets=entries.GroupBy(x=>x.Group).ToArray();
            void Rows(string? chosen)
            {
                group=chosen;
                list.Children.Clear();
                var rows=new WrapPanel();
                foreach(var item in entries)
                {
                    var level=known.GetValueOrDefault(item.Id);
                    if(chosen!=null && chosen!=item.Group || untrained.IsChecked!=true && level==null ||
                        !(item.Name+" "+item.Id).Contains(search.Text.Trim(),StringComparison.OrdinalIgnoreCase))continue;
                    var value=Math.Clamp(level?.TrainedLevel??0,0,5);
                    var row=new StackPanel{Children={Text(item.Name),Text(new string('■',value)+new string('□',5-value)+$"   {(level?.SkillPoints??0):N0} SP",13,"SignalBrush")}};
                    row.ToolTip=$"已训练 {value}  ·  生效 {level?.ActiveLevel??0}";
                    rows.Children.Add(Card(row,224));
                }
                list.Children.Add(Text($"{group??"全部技能"} · {rows.Children.Count} 项",15,"SignalBrush"));
                list.Children.Add(rows);
            }
            foreach(var b in buckets)
            {
                int total=b.Count(), trained=b.Count(x=>known.GetValueOrDefault(x.Id)?.TrainedLevel>0);
                var button=ButtonOf($"{b.Key}   {trained}/{total}",()=>Rows(b.Key));
                groups.Children.Add(new StackPanel{Width=202,Children={button,Bar(trained,total)}});
            }
            Rows(search.Text.Length>0?null:group??buckets.OrderByDescending(b=>b.Count(x=>known.ContainsKey(x.Id))).FirstOrDefault()?.Key);
        }
        selector.SelectionChanged+=(_,_)=>{group=null;Draw();};
        search.TextChanged+=(_,_)=>Draw();
        untrained.Click+=(_,_)=>Draw();
        Draw();
        body.Content=Scroll(new StackPanel{Children={new WrapPanel{Children={selector,Text("搜索"),search,untrained}},details,groups,list}});
    }
}
