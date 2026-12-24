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
    string page = "总览";
    long? pilot;
    bool binding;
    // Keep at most one set of private pages for the current reader selection.
    readonly Dictionary<string,(object View,string Note)> saved=new();
    (long Id,string Name,string Scopes)[] readers=[];
    long? savedPilot;
    internal void ClearPrivatePages()
    {
        saved.Clear();
        pending?.Cancel();
        body.Content=null;
        if(IsLoaded)LoadPage();
    }
    record Choice(long? Id,string Name) { public override string ToString()=>Name; }
    record Person(CharacterProfileRecord Profile,string Scopes,PilotBriefing Info)
    {
        public long Id=>Profile.CharacterId;
        public string Name=>Profile.Name;
    }

    internal PilotHubView(DesktopServices services, MainWindow host)
    {
        s=services;
        shell=host;
        fetch=ButtonOf("读取本页",()=>LoadPage(true));
        picker.SelectionChanged+=(_,_)=>{ if(!binding && picker.SelectedItem is Choice item) { pilot=item.Id; LoadPage(); } };
        foreach(var tab in Pages) tabs.Children.Add(ButtonOf(tab,()=>Go(tab)));
        var controls=new WrapPanel{Children={picker,fetch,
            ButtonOf("＋ 添加角色",async ()=>await host.LoginEveAsync(Window.GetWindow(this)??host))}};
        var root=new DockPanel{Margin=new(6)};
        foreach(UIElement element in new UIElement[]{controls,tabs,notice})
        {
            DockPanel.SetDock(element,Dock.Top);
            root.Children.Add(element);
        }
        root.Children.Add(body);
        Content=root;
        Loaded+=(_,_)=>LoadPage();
        Unloaded+=(_,_)=>{pending?.Cancel();body.Content=null;};
    }

    internal void SelectActive(){if(pilot.HasValue)pilot=shell.ActiveCharacterId;LoadPage();}
    internal void RefreshData(){if(IsLoaded && pending==null && page is "总览" or "技能" or "资产" or "蓝图" or "工业" or "市场订单") LoadPage();}
    internal void Go(string tab){page=tab;LoadPage();}
    void Select(long id,string tab){pilot=id;Go(tab);}
    static bool Ledger(string tab)=>tab is "钱包" or "刷怪报表" or "账单" or "采矿记录";
    static string Module(string tab)=>tab switch{"资产"=>"assets","蓝图"=>"blueprints","工业"=>"jobs","市场订单"=>"orders",_=>""};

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
        fetch.Content=cached?"重读快照":"读取本页";
        fetch.Visibility=Ledger(tab)?Visibility.Collapsed:Visibility.Visible;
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
                    .Select(p=>new Person(p,auth.GetValueOrDefault(p.CharacterId).Scopes??"",new())).ToList();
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
                notice.Text="按需读取已授权角色，切换页面时停止请求。";
                body.Content=new PilotLedgerView(s,selected,tab);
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
                    "合同" or "忠诚点" or "NPC 声望" or "邮件"=>await Private(users,tab,online,ct),
                    _=>Snapshots(users,selected,tab,ct)
                };
            },ct);
            ct.ThrowIfCancellationRequested();
            var missing=users.SelectMany(p=>p.Info.Missing).Distinct().ToArray();
            var failed=users.SelectMany(p=>p.Info.Failed).Distinct().ToArray();
            notice.Text=cached ? "个人快照 · 使用顶部“刷新数据”同步 ESI，缺价不计入估值。" :
                !online ? "本地快照 · 点击“读取本页”更新扩展信息，未读取的项目标为未知。" :
                $"读取时间 {DateTime.UtcNow:HH:mm:ss} UTC"+
                (missing.Length>0?$" · 部分角色缺少权限（{string.Join("、",missing)}），可在设置中选择含角色中心的档位重新授权。":"")+
                (failed.Length>0?$" · 部分读取失败（{string.Join("、",failed)}），请重试。":"");
            render();
            if(!cached && tab is not ("总览" or "技能") && body.Content!=null)
                saved[tab]=(body.Content,notice.Text);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception e){if(!ct.IsCancellationRequested)notice.Text="读取失败 · "+PublicIntel.DisplayError(e);}
        finally{if(pending==cts){pending=null;fetch.IsEnabled=true;}}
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
