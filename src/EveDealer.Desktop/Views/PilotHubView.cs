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
    readonly Button fetch;
    CancellationTokenSource? pending;
    CancellationTokenSource? refreshing;
    record Batch(PilotLedger.Source[] Pilots,Dictionary<long,PilotBriefing> Info,
        PilotLedger.Reading[] Wallet,PilotLedger.Reading[] Mining,DateTime Stamp,string Note);
    Batch? batch;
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
        batch=null;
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
        fetch=ButtonOf("刷新所有角色数据",RefreshAll);
        fetch.ToolTip="刷新全部已登录角色的 15 个模块，筛选仅影响显示。邮件仅读取标题和标签。";
        picker.SelectionChanged+=(_,_)=>{ if(!binding && picker.SelectedItem is Choice item) { pilot=item.Id; LoadPage(); } };
        foreach(var tab in Pages) tabs.Children.Add(ButtonOf(tab,()=>Go(tab)));
        var login=ButtonOf("登录 EVE",async ()=>await host.LoginEveAsync(Window.GetWindow(this)??host));
        host.BindLoginButton(login);
        var controls=new WrapPanel{Children={picker,fetch,login}};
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
        // ReadAll rechecks the remaining pilots before binding. Keep their results on a login failure.
        Dispatcher.InvokeAsync(()=>{if(IsLoaded)ClearPrivatePages(cancelRefresh:false);},System.Windows.Threading.DispatcherPriority.Send);
    }

    internal void SelectActive(){if(pilot.HasValue)pilot=shell.ActiveCharacterId;LoadPage();}
    internal void RefreshData(){if(IsLoaded && pending==null && page is "总览" or "技能" or "资产" or "蓝图" or "工业" or "市场订单") LoadPage();}
    internal void Go(string tab){page=tab;LoadPage();}
    void Select(long id,string tab){pilot=id;Go(tab);}
    static bool Ledger(string tab)=>tab is "钱包" or "刷怪报表" or "账单" or "采矿记录";
    static string Module(string tab)=>tab switch{"资产"=>"assets","蓝图"=>"blueprints","工业"=>"jobs","市场订单"=>"orders",_=>""};

    async void RefreshAll()
    {
        if(refreshing!=null)return;
        using var request=new CancellationTokenSource();
        refreshing=request;
        var ct=request.Token;
        fetch.IsEnabled=false;
        fetch.Content="正在刷新全部角色…";
        notice.Text="正在同步个人快照、扩展信息、钱包和采矿记录…";
        try
        {
            var result=await Task.Run(()=>ReadAll(ct),ct);
            ct.ThrowIfCancellationRequested();
            saved.Clear();
            batch=result;
            LoadPage();
            if(result.Pilots.Length>0)shell.RefreshViews(true);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception e){notice.Text="刷新失败 · "+PublicIntel.DisplayError(e);}
        finally
        {
            refreshing=null;
            fetch.Content="刷新所有角色数据";
            fetch.IsEnabled=pending==null;
        }
    }

    async Task<Batch> ReadAll(CancellationToken ct)
    {
        var pilots=s.Db.ListPilots(true).Select(p=>new PilotLedger.Source(p.CharacterId,p.CharacterName,p.Scopes)).ToArray();
        if(pilots.Length==0)return new([],[],[],[],DateTime.UtcNow,"没有已登录的角色，请先登录或重新授权。");
        var info=pilots.ToDictionary(p=>p.Id,_=>new PilotBriefing());
        await Parallel.ForEachAsync(pilots,new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=ct},async (p,c)=>
        {
            var data=info[p.Id];
            var scopes=p.Scopes.Split(' ').ToHashSet();
            if(!scopes.Contains(PilotLedger.WalletScope))data.Missing.Add("钱包");
            if(!scopes.Contains("esi-assets.read_assets.v1"))data.Missing.Add("资产");
            if(!scopes.Contains("esi-characters.read_blueprints.v1"))data.Missing.Add("蓝图");
            if(!scopes.Contains("esi-industry.read_character_jobs.v1"))data.Missing.Add("工业");
            if(!scopes.Contains("esi-markets.read_character_orders.v1"))data.Missing.Add("市场订单");
            try
            {
                var sync=await s.CharacterSync.SyncCharacterAsync(p.Id,null,c);
                if(sync.Warnings.Count>0 || sync.SnapshotNotice!=null)data.Failed.Add("部分个人快照");
            }
            catch(Exception) when(!c.IsCancellationRequested){data.Failed.Add("个人快照");}
            await data.Read(s.Esi,p.Id,p.Scopes,()=>s.Sso.GetValidAccessTokenAsync(p.Id,c),"全部",c);
        });
        var ledger=new PilotLedger(s.Esi);
        var wallet=await ledger.Read(pilots,PilotLedger.Report.Wallet,s.Sso.GetValidAccessTokenAsync,ct);
        var mining=await ledger.Read(pilots,PilotLedger.Report.Mining,s.Sso.GetValidAccessTokenAsync,ct);
        var stamp=DateTime.UtcNow;
        var missing=info.Values.SelectMany(i=>i.Missing).Distinct().ToArray();
        var failed=info.Values.SelectMany(i=>i.Failed).Distinct().ToArray();
        var current=s.Db.ListPilots(true).Select(p=>new PilotLedger.Source(p.CharacterId,p.CharacterName,p.Scopes)).ToHashSet();
        var retained=pilots.Where(current.Contains).ToArray();
        var note=$"已登录角色 {retained.Length}/{pilots.Length} 人 · {stamp:MM-dd HH:mm:ss} UTC"
            +(retained.Length<pilots.Length?" · 授权有变动，请重新登录":"")
            +(missing.Length>0?" · 部分缺权限："+string.Join("、",missing):"")
            +(failed.Length>0?" · 未完整更新："+string.Join("、",failed):"")
            +(wallet.Any(r=>r.Missing.Length>0)?" · 钱包数据不完整":"")
            +(mining.Any(r=>r.Missing.Length>0)?" · 采矿数据不完整":"");
        return new(retained,retained.ToDictionary(p=>p.Id,p=>info[p.Id]),
            wallet.Where(r=>current.Contains(r.Pilot)).ToArray(),mining.Where(r=>current.Contains(r.Pilot)).ToArray(),stamp,note);
    }

    async void LoadPage(bool online=false,long? before=null)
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
            var snapshot=batch;
            var (users,choices,valid)=await Task.Run(()=>
            {
                var profiles=s.Characters.ListCharacters().ToDictionary(p=>p.CharacterId);
                var auth=s.Db.ListPilots(true).ToDictionary(p=>p.CharacterId);
                foreach(var a in auth.Values) profiles.TryAdd(a.CharacterId,new(a.CharacterId,a.CharacterName,0,"",0,0,"",0,0,0));
                var list=profiles.Values.OrderBy(p=>p.Name).ToList();
                bool valid=snapshot!=null && snapshot.Pilots.SequenceEqual(auth.Values.Select(a=>new PilotLedger.Source(a.CharacterId,a.CharacterName,a.Scopes)));
                var people=list.Where(p=>selected==null || p.CharacterId==selected)
                    .Select(p=>new Person(p,auth.GetValueOrDefault(p.CharacterId).Scopes??"",
                        valid && !online && snapshot!.Info.TryGetValue(p.CharacterId,out var info)?info:new())).ToList();
                return (people,list.Select(p=>new Choice(p.CharacterId,p.Name)).Prepend(new(null,"全部角色")).ToArray(),valid);
            },ct);
            ct.ThrowIfCancellationRequested();
            if(!valid && snapshot!=null){batch=snapshot=null;saved.Clear();}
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
                notice.Text="暂无角色。点击“添加角色”完成 EVE 登录，首次登录会自动同步。";
                body.Content=null;
                return;
            }
            if(!online && saved.TryGetValue(tab,out var previous))
            {
                body.Content=previous.View;
                notice.Text=previous.Note;
                return;
            }
            if(Ledger(tab))
            {
                var ledger=new PilotLedgerView(s,selected,tab);
                if(snapshot!=null)
                {
                    var data=ledger.Kind==PilotLedger.Report.Mining?snapshot.Mining:snapshot.Wallet;
                    var book=await Task.Run(()=>PilotLedgerView.LoadBook(s,selected,ledger.Kind,ct,data,snapshot.Stamp),ct);
                    ct.ThrowIfCancellationRequested();
                    ledger.Present(book);
                }
                notice.Text=snapshot?.Note??"可刷新全部角色，也可在下方单独读取当前范围。";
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
                    "合同" or "忠诚点" or "NPC 声望" or "邮件"=>await Private(users,tab,online || snapshot!=null,ct),
                    _=>Snapshots(users,selected,tab,ct)
                };
            },ct);
            ct.ThrowIfCancellationRequested();
            var missing=users.SelectMany(p=>p.Info.Missing).Distinct().ToArray();
            var failed=users.SelectMany(p=>p.Info.Failed).Distinct().ToArray();
            notice.Text=!online && snapshot!=null ? snapshot.Note : cached ? "个人快照 · 点击“刷新所有角色数据”同步 ESI，缺价不计入估值。" :
                !online ? "本地快照 · 点击“刷新所有角色数据”更新扩展信息，未读取的项目标为未知。" :
                $"读取时间 {DateTime.UtcNow:HH:mm:ss} UTC"+
                (missing.Length>0?$" · 部分角色缺少权限（{string.Join("、",missing)}），请重新登录对应角色授权。":"")+
                (failed.Length>0?$" · 部分读取失败（{string.Join("、",failed)}），请重试。":"");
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
