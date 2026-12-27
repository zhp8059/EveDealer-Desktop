using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

internal sealed partial class PilotHubView : UserControl
{
    internal static readonly string[] Pages = ["总览","技能","植入体","钱包","刷怪报表","账单","资产","蓝图","工业","市场订单","合同","采矿记录","忠诚点","NPC 声望","邮件"];
    readonly DesktopServices s;
    readonly MainWindow shell;
    readonly ComboBox picker = new(){ MinWidth=148, MaxWidth=235, Margin=new(3) };
    readonly WrapPanel tabs = new();
    readonly TextBlock notice = Text("");
    readonly ContentControl body = new(){ HorizontalContentAlignment=HorizontalAlignment.Stretch, VerticalContentAlignment=VerticalAlignment.Stretch };
    readonly Button fetch,fetchAll;
    CancellationTokenSource? pending;
    CancellationTokenSource? refreshing;
    string page = "总览";
    long? pilot;
    bool binding;
    // Keep at most one set of private pages for the current reader selection.
    readonly Dictionary<string,(object View,string Note)> saved=new();
    (long Id,string Name,string Scopes)[] readers=[];
    long? savedPilot;
    internal void ClearPrivatePages(bool cancelRefresh=true)
    {
        saved.Clear();
        if(cancelRefresh)refreshing?.Cancel();
        pending?.Cancel();
        body.Content=null;
        if(IsLoaded)LoadPage();
    }
    record Choice(long? Id,string Name) { public override string ToString()=>Name; }
    record Person(CharacterProfileRecord Profile,string Scopes,PilotBriefing Info)
    {
        public long Id=>Profile.CharacterId;
        public string Name=>Profile.Name;
        public bool Has(string scope)=>Scopes.Split(' ').Contains(scope);
    }

    internal PilotHubView(DesktopServices services, MainWindow host)
    {
        s=services;
        shell=host;
        fetch=ButtonOf("刷新当前模块",()=>Refresh(false));
        fetch.ToolTip="只刷新当前标签，范围由左侧角色选择框决定。";
        fetchAll=ButtonOf("刷新所有模块",()=>Refresh(true));
        fetchAll.ToolTip="刷新所选角色的全部已授权模块，邮件只读取标题和标签。";
        fetchAll.SetBinding(IsEnabledProperty,new System.Windows.Data.Binding(nameof(IsEnabled)){Source=fetch});
        picker.SelectionChanged+=(_,_)=>{ if(!binding && picker.SelectedItem is Choice item) { pilot=item.Id; LoadPage(); } };
        foreach(var tab in Pages) tabs.Children.Add(ButtonOf(tab,()=>Go(tab)));
        var login=ButtonOf("登录 EVE",async ()=>await host.LoginEveAsync(Window.GetWindow(this)??host));
        host.BindLoginButton(login);
        var controls=new WrapPanel{Children={picker,fetch,fetchAll,login}};
        var root=new DockPanel{Margin=new(6)};
        foreach(UIElement element in new UIElement[]{controls,tabs,notice})
        {
            DockPanel.SetDock(element,Dock.Top);
            root.Children.Add(element);
        }
        root.Children.Add(body);
        Content=root;
        Loaded+=(_,_)=>{s.Db.AuthorizationChanged+=AuthorizationChanged;LoadPage();};
        Unloaded+=(_,_)=>{s.Db.AuthorizationChanged-=AuthorizationChanged;refreshing?.Cancel();pending?.Cancel();body.Content=null;};
    }

    void AuthorizationChanged(long id)
    {
        Dispatcher.InvokeAsync(()=>{if(IsLoaded)ClearPrivatePages(cancelRefresh:false);},System.Windows.Threading.DispatcherPriority.Send);
    }

    internal void SelectActive(){if(pilot.HasValue)pilot=shell.ActiveCharacterId;LoadPage();}
    internal void RefreshData(){if(IsLoaded && pending==null && page is "总览" or "技能" or "资产" or "蓝图" or "工业" or "市场订单") LoadPage();}
    internal void Go(string tab){page=tab;LoadPage();}
    void Select(long id,string tab){pilot=id;Go(tab);}
    static bool Ledger(string tab)=>tab is "钱包" or "刷怪报表" or "账单" or "采矿记录";
    static string Module(string tab)=>tab switch{"资产"=>"assets","蓝图"=>"blueprints","工业"=>"jobs","市场订单"=>"orders",_=>""};

    async void Refresh(bool all)
    {
        if(refreshing!=null || pending!=null)return;
        var selected=pilot;
        var tab=page;
        using var request=new CancellationTokenSource();
        refreshing=request;
        var ct=request.Token;
        fetch.IsEnabled=false;
        var button=all?fetchAll:fetch;
        button.Content=all?"正在刷新所有模块…":$"正在刷新{tab}…";
        notice.Text=$"{(selected==null?"全部角色":"所选角色")} · {button.Content}";
        try
        {
            var result=await Task.Run(()=>RefreshModules(selected,all?null:tab,ct),ct);
            ct.ThrowIfCancellationRequested();
            if(all)saved.Clear();else saved.Remove(tab);
            if(selected==pilot && (all || tab==page))LoadPage(result:result);
            if(all || tab=="总览")shell.RefreshViews(true);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception e){if(selected==pilot && (all || tab==page))notice.Text="刷新失败 · "+PublicIntel.DisplayError(e);}
        finally
        {
            refreshing=null;
            button.Content=all?"刷新所有模块":"刷新当前模块";
            fetch.IsEnabled=pending==null;
        }
    }

    async Task<string> RefreshModules(long? selected,string? tab,CancellationToken ct)
    {
        var pilots=s.Db.ListPilots(true).Where(p=>selected==null || selected==p.CharacterId)
            .Select(p=>new PilotLedger.Source(p.CharacterId,p.CharacterName,p.Scopes)).ToArray();
        if(pilots.Length==0)return "当前范围没有已登录的角色，请先登录或重新授权。";
        var warnings=new System.Collections.Concurrent.ConcurrentBag<string>();
        bool all=tab==null;
        if(all || !Ledger(tab!))
        {
            await Parallel.ForEachAsync(pilots,new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=ct},async (p,c)=>
            {
                var module=all?"":Module(tab!);
                if(all || tab=="总览" || module!="")
                {
                    try
                    {
                        var sync=all?await s.CharacterSync.SyncCharacterAsync(p.Id,null,c)
                            :await s.CharacterSync.SyncModuleAsync(p.Id,tab=="总览"?"profile":module,c);
                        if(sync.Warnings.Count>0 || sync.SnapshotNotice!=null)warnings.Add("个人快照");
                    }
                    catch(Exception) when(!c.IsCancellationRequested){warnings.Add("个人快照");}
                }
                if(module!="")return;
                var info=new PilotBriefing();
                await info.Read(s.Esi,p.Id,p.Scopes,()=>s.Sso.GetValidAccessTokenAsync(p.Id,c),tab??"全部",c);
                if(s.Db.GetToken(p.Id) is not {NeedsRelogin:false} current || current.Scopes!=p.Scopes)
                {
                    warnings.Add("角色授权发生变化");
                    return;
                }
                if(tab=="技能" && info.Sp is {skills:null})info.Failed.Add("技能点");
                foreach(var name in info.Missing.Concat(info.Failed))warnings.Add(name);
                var points=info.Sp==null?null:info.Sp with {skills=null};
                void Save(string name,PilotBriefing data,params string[] parts)
                {
                    if(!all && tab!=name)return;
                    if(parts.Any(info.Missing.Contains))s.Characters.ForgetModule(p.Id,0,name);
                    if(parts.All(info.Missing.Contains) || parts.Any(info.Failed.Contains))return;
                    data.Updated=DateTime.UtcNow;
                    s.Characters.SaveModule(p.Id,0,name,data,c);
                }
                if(tab=="技能" && info.Sp?.skills is {} skills && info.Failed.Count==0)
                {
                    c.ThrowIfCancellationRequested();
                    s.Characters.ReplaceSkills(p.Id,skills.Select(x=>new CharacterSkillRow(p.Id,x.skill_id,x.active_skill_level,x.trained_skill_level,x.skillpoints_in_skill)).ToArray());
                }
                Save("总览",new(){Status=info.Status,CurrentShip=info.CurrentShip,Sp=points,Queue=info.Queue,Jump=info.Jump,Locations=info.Locations},
                    "在线","舰船","技能点","队列","跳跃疲劳","克隆");
                Save("技能",new(){Sp=points,Queue=info.Queue,Stats=info.Stats},"技能点","队列","属性");
                Save("植入体",new(){Jump=info.Jump,Locations=info.Locations,Implants=info.Implants},"跳跃疲劳","克隆","植入体");
                Save("合同",new(){Contracts=info.Contracts},"个人合同");
                Save("忠诚点",new(){Lp=info.Lp},"忠诚点");
                Save("NPC 声望",new(){Standings=info.Standings},"NPC 声望");
                Save("邮件",new(){Mail=info.Mail,Folders=info.Folders},"邮件","文件夹");
            });
        }
        async Task ReadLedger(PilotLedger.Report kind)
        {
            var rows=await PilotLedgerView.RefreshLedger(s,pilots,kind,ct,all);
            if(rows.Any(r=>r.Missing.Length>0))warnings.Add(kind==PilotLedger.Report.Mining?"采矿记录":"钱包流水");
        }
        if(all || tab=="钱包")await ReadLedger(PilotLedger.Report.Wallet);
        if(all || tab=="采矿记录")await ReadLedger(PilotLedger.Report.Mining);
        if(tab=="刷怪报表")await ReadLedger(PilotLedger.Report.Bounties);
        if(tab=="账单")await ReadLedger(PilotLedger.Report.Bills);
        return $"{tab??"所有模块"} · {pilots.Length} 个角色 · {DateTime.UtcNow:MM-dd HH:mm:ss} UTC"+
            (warnings.IsEmpty?" · 已刷新":" · 部分未授权或未更新，保留可用记录："+string.Join("、",warnings.Distinct()));
    }

    async void LoadPage(bool online=false,long? before=null,string? result=null)
    {
        pending?.Cancel();
        using var cts=new CancellationTokenSource();
        pending=cts;
        var ct=cts.Token;
        var tab=page;
        var selected=pilot;
        bool cached=Module(tab)!="";
        foreach(Button b in tabs.Children)
        {
            var active=(string)b.Content==tab;
            b.FontWeight=active ? FontWeights.Bold : FontWeights.Normal;
            if(active)b.SetResourceReference(BackgroundProperty,"AccentBrush");
            else b.ClearValue(BackgroundProperty);
        }
        fetch.IsEnabled=false;
        notice.Text=online?"正在并行读取…":"正在读取本地快照…";
        if(!online)body.Content=null;
        try
        {
            var (users,choices)=await Task.Run(()=>
            {
                var profiles=s.Characters.ListCharacters().ToDictionary(p=>p.CharacterId);
                var auth=s.Db.ListPilots(true).ToDictionary(p=>p.CharacterId);
                foreach(var a in auth.Values) profiles.TryAdd(a.CharacterId,new(a.CharacterId,a.CharacterName,0,"",0,0,"",0,0,0));
                var list=profiles.Values.OrderBy(p=>p.Name).ToList();
                var people=list.Where(p=>selected==null || p.CharacterId==selected)
                    .Select(p=>new Person(p,auth.GetValueOrDefault(p.CharacterId).Scopes??"",
                        !online && !cached && !Ledger(tab) && auth.ContainsKey(p.CharacterId)
                            ?s.Characters.ReadModule<PilotBriefing>(p.CharacterId,0,tab)??new():new())).ToList();
                return (people,list.Select(p=>new Choice(p.CharacterId,p.Name)).Prepend(new(null,"全部角色")).ToArray());
            },ct);
            ct.ThrowIfCancellationRequested();
            binding=true;
            picker.ItemsSource=choices;
            picker.SelectedItem=choices.FirstOrDefault(x=>x.Id==selected)??choices[0];
            binding=false;
            var current=users.Select(u=>(u.Id,u.Name,u.Scopes)).ToArray();
            if(savedPilot!=selected || !readers.SequenceEqual(current))
            {
                saved.Clear();
                savedPilot=selected;
                readers=current;
            }
            if(selected!=null && users.Count==0){pilot=null;LoadPage();return;}
            if(users.Count==0)
            {
                notice.Text="暂无角色。请登录 EVE，再点击“刷新当前模块”或“刷新所有模块”。";
                body.Content=null;
                return;
            }
            if(!online && result==null && saved.TryGetValue(tab,out var previous))
            {
                body.Content=previous.View;
                notice.Text=previous.Note;
                return;
            }
            if(Ledger(tab))
            {
                var ledger=new PilotLedgerView(s,selected,tab);
                var book=await Task.Run(()=>ledger.LocalBook(ct,resolveNames:result!=null),ct);
                ct.ThrowIfCancellationRequested();
                if(book!=null)ledger.Present(book);
                notice.Text=result??(book==null?"点击“刷新当前模块”读取当前范围。":$"本地快照 · 已读取 {book.Results.Length} 个角色");
                body.Content=ledger;
                saved[tab]=(body.Content,notice.Text);
                return;
            }
            Action render=await Task.Run(async ()=>
            {
                if(online && !cached)
                    await Parallel.ForEachAsync(users,new ParallelOptions{MaxDegreeOfParallelism=3,CancellationToken=ct},
                        async (u,c)=>await u.Info.Read(s.Esi,u.Id,u.Scopes,()=>s.Sso.GetValidAccessTokenAsync(u.Id,c),tab,c,before));
                ct.ThrowIfCancellationRequested();
                return tab switch
                {
                    "总览" or "技能" or "植入体"=>Profiles(users,tab,ct),
                    "合同" or "忠诚点" or "NPC 声望" or "邮件"=>await Private(users,tab,online || result!=null,ct),
                    _=>Snapshots(users,selected,tab,ct)
                };
            },ct);
            ct.ThrowIfCancellationRequested();
            var missing=users.SelectMany(p=>p.Info.Missing).Distinct().ToArray();
            var failed=users.SelectMany(p=>p.Info.Failed).Distinct().ToArray();
            notice.Text=result??(!online ? "本地快照 · 点击“刷新当前模块”更新本页，未读取的项目标为未知。" :
                $"读取时间 {DateTime.UtcNow:HH:mm:ss} UTC"+
                (missing.Length>0?$" · 部分角色缺少权限（{string.Join("、",missing)}），请重新登录对应角色授权。":"")+
                (failed.Length>0?$" · 部分读取失败（{string.Join("、",failed)}），请重试。":""));
            if(cached || tab=="技能")
            {
                var scope=tab switch
                {
                    "资产"=>"esi-assets.read_assets.v1","蓝图"=>"esi-characters.read_blueprints.v1",
                    "工业"=>"esi-industry.read_character_jobs.v1","市场订单"=>"esi-markets.read_character_orders.v1",
                    _=>"esi-skills.read_skills.v1"
                };
                var offline=users.Count(u=>!u.Has(scope));
                if(offline>0)notice.Text+=$" · {offline} 人未授权或登录失效，仅显示本地历史快照";
            }
            render();
            if(!cached && tab is not ("总览" or "技能") && body.Content!=null)
                saved[tab]=(body.Content,notice.Text);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception e){if(!ct.IsCancellationRequested)notice.Text="读取失败 · "+PublicIntel.DisplayError(e);}
        finally{if(pending==cts){pending=null;fetch.IsEnabled=refreshing==null;}}
    }

    internal static TextBlock Text(string text,double size=13,string brush="TextPrimaryBrush")
    {
        var t=new TextBlock{Text=text,FontSize=size,TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center,Margin=new(5,3,5,3)};
        t.SetResourceReference(TextBlock.ForegroundProperty,brush);
        if(size>=15)t.FontWeight=FontWeights.SemiBold;
        return t;
    }
    static Button ButtonOf(string name,Action action)
    {
        var b=new Button{Content=name,Margin=new(2),Padding=new(10,4,10,4)};
        b.Click+=(_,_)=>action();
        return b;
    }
    internal static Border Card(UIElement content,double width=double.NaN)
    {
        var card=new Border{Child=content,Width=width,Padding=new(7),Margin=new(4),CornerRadius=new(6),BorderThickness=new(1)};
        card.SetValue(TextBlock.TextAlignmentProperty,TextAlignment.Center);
        card.SetResourceReference(Border.BackgroundProperty,"CardBgBrush");
        card.SetResourceReference(Border.BorderBrushProperty,"BorderBrushMain");
        return card;
    }
    static ScrollViewer Scroll(UIElement child)=>new(){Content=child,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    static FrameworkElement Bar(double amount,double total,string color="ProgressBrush")
    {
        var ratio=total>0?Math.Clamp(amount/total,0,1):0;
        var grid=new Grid{Height=5,Margin=new(5,3,5,5)};
        grid.SetResourceReference(Panel.BackgroundProperty,"BorderBrushMain");
        grid.ColumnDefinitions.Add(new(){Width=new(ratio,GridUnitType.Star)});
        grid.ColumnDefinitions.Add(new(){Width=new(1-ratio,GridUnitType.Star)});
        var fill=new Border();
        fill.SetResourceReference(Border.BackgroundProperty,color);
        grid.Children.Add(fill);
        return grid;
    }
    static string When(DateTimeOffset? value)=>value?.UtcDateTime.ToString("yyyy-MM-dd HH:mm")??"—";
    static string Left(DateTimeOffset? value)
    {
        if(value==null)return "未知";
        var d=value.Value-DateTimeOffset.UtcNow;
        return d.TotalSeconds<=0?"已到期":$"{d.Days}天 {d.Hours}时 {d.Minutes}分";
    }
    static ComboBox Options(params string[] labels)=>new(){Margin=new(3),MinWidth=104,MaxWidth=280,ItemsSource=labels,SelectedIndex=0};
    static TextBox Search(string hint)=>new(){Width=168,Margin=new(3),ToolTip=hint,VerticalContentAlignment=VerticalAlignment.Center};
}
