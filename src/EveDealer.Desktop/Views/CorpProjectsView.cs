using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using static EveDealer.Core.Services.CorporationProjects;

namespace EveDealer.Desktop.Views;

internal sealed class CorpProjectsView:UserControl
{
    readonly DesktopServices services;
    readonly CorporationProjects api;
    readonly Func<(long? Viewer,long? Corporation,bool Projects,bool Freelance)> identity;
    (long? Viewer,long? Corporation,bool Projects,bool Freelance) bound;
    readonly Button projects=new(),freelance=new(),active=new(){Content="进行中"},all=new(){Content="全部"};
    readonly Button previous=new(){Content="上一页"},next=new(){Content="下一页"};
    readonly TextBlock page=new(){VerticalAlignment=VerticalAlignment.Center,Margin=new(6,0,6,0)};
    readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap,Margin=new(5)};
    readonly DataGrid grid=new(){AutoGenerateColumns=false,IsReadOnly=true,EnableRowVirtualization=true,CanUserAddRows=false,
        HeadersVisibility=DataGridHeadersVisibility.Column,RowHeight=52};
    readonly Item[]?[] lists=new Item[2][];
    readonly string[] messages=["",""];
    readonly Dictionary<(int,Guid),Item> details=[];
    CancellationTokenSource? pending;
    int tab,index;
    bool onlyActive=true;
    const int Size=20;

    internal CorpProjectsView(DesktopServices s,Func<(long?,long?,bool,bool)> identity)
    {
        this.identity=identity;
        services=s;
        api=new(s.Esi);
        var root=new DockPanel{Margin=new(5)};
        var bar=new WrapPanel();
        var refresh=new Button{Content="刷新项目"};
        foreach(var b in new[]{projects,freelance,active,all,refresh,previous,next})
        {
            b.Margin=new(2);
            b.Padding=new(10,5,10,5);
            bar.Children.Add(b);
        }
        bar.Children.Add(page);
        projects.Click+=(_,_)=>Filter(0,onlyActive);
        freelance.Click+=(_,_)=>Filter(1,onlyActive);
        active.Click+=(_,_)=>Filter(tab,true);
        all.Click+=(_,_)=>Filter(tab,false);
        previous.Click+=(_,_)=>{if(index>0){index--;_=ShowPage();}};
        next.Click+=(_,_)=>{index++;_=ShowPage();};
        refresh.Click+=(_,_)=>_=Reload();
        DockPanel.SetDock(bar,Dock.Top);
        DockPanel.SetDock(status,Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(status);
        root.Children.Add(grid);
        var cell=PilotHubView.CenteredCell();
        void Col(string title,string path,int width,bool stretch=false)=>grid.Columns.Add(new DataGridTextColumn{Header=title,
            CanUserSort=false,ElementStyle=cell,MinWidth=width,Width=stretch?new(1,DataGridLengthUnitType.Star):new(width),Binding=new Binding(path)});
        Col("名称","Name",150,true);
        Col("方向","Career",90);
        Col("类型","Kind",126);
        var stack=new FrameworkElementFactory(typeof(StackPanel));
        stack.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
        stack.SetValue(MarginProperty,new Thickness(8,0,8,0));
        var meter=new FrameworkElementFactory(typeof(ProgressBar));
        meter.SetValue(HeightProperty,5d);
        meter.SetResourceReference(ProgressBar.ForegroundProperty,"ProgressBrush");
        meter.SetBinding(ProgressBar.ValueProperty,new Binding("Percent"){Mode=BindingMode.OneWay});
        stack.AppendChild(meter);
        var value=new FrameworkElementFactory(typeof(TextBlock));
        value.SetBinding(TextBlock.TextProperty,new Binding("Quantity"));
        value.SetValue(TextBlock.TextAlignmentProperty,TextAlignment.Center);
        stack.AppendChild(value);
        grid.Columns.Add(new DataGridTemplateColumn{Header="进度",MinWidth=162,Width=new(1,DataGridLengthUnitType.Star),
            CellTemplate=new(){VisualTree=stack}});
        Col("剩余奖励 ISK","Remaining",137);
        Col("总奖励 ISK","Initial",137);
        Col("到期","Expiry",110);
        Col("状态","State",88);
        grid.LoadingRow+=(_,e)=>e.Row.ToolTip=(e.Row.Item as Row)?.Hint;
        Content=root;
        Loaded+=(_,_)=>{EnsurePilot(false);if(lists[tab]==null)_=Reload(false);else _=ShowPage();};
        Unloaded+=(_,_)=>pending?.Cancel();
        UpdateBar();
    }

    internal void EnsurePilot(bool refresh=true,bool reset=false)
    {
        var current=identity();
        var snapshot=services.Corporations.Find(current.Corporation,current.Viewer);
        var currentProjects=current.Projects?snapshot?.Projects:null;
        var currentFreelance=current.Freelance?snapshot?.Freelance:null;
        if(!reset && current==bound && currentProjects==lists[0] && currentFreelance==lists[1])return;
        pending?.Cancel();
        bound=current;
        lists[0]=currentProjects;
        lists[1]=currentFreelance;
        for(int i=0;i<2;i++)messages[i]=lists[i]==null?"":"本次会话快照";
        details.Clear();
        grid.ItemsSource=null;
        page.Text=status.Text="";
        index=0;
        UpdateBar();
        if(refresh&&IsLoaded){if(lists[tab]==null)_=Reload(false);else _=ShowPage();}
    }
    void Filter(int selected,bool current)
    {
        tab=selected;
        onlyActive=current;
        index=0;
        UpdateBar();
        if(lists[tab]==null && messages[tab]=="")_=Reload(false);else _=ShowPage();
    }
    static void Select(Button b,bool selected)
    {
        b.FontWeight=selected?FontWeights.Bold:FontWeights.Normal;
        if(selected)b.SetResourceReference(BackgroundProperty,"AccentBrush");else b.ClearValue(BackgroundProperty);
    }
    void UpdateBar()
    {
        string Count(int n)=>lists[n] is {} list?list.Count(x=>!onlyActive||x.state=="Active").ToString("N0"):"—";
        projects.Content="军团项目  "+Count(0);
        freelance.Content="自由职业  "+Count(1);
        Select(projects,tab==0);Select(freelance,tab==1);Select(active,onlyActive);Select(all,!onlyActive);
        previous.IsEnabled=next.IsEnabled=false;
    }

    static string Error(Exception ex)=>ex switch
    {
        EsiHttpException e when (int)e.StatusCode==403=>"无读取权限，请检查所选角色的军团职位与授权。",
        EsiHttpException e when (int)e.StatusCode==401=>"授权已失效，请重新登录。",
        EsiHttpException e=>$"ESI 请求失败（HTTP {(int)e.StatusCode}）",
        OperationCanceledException=>"ESI 请求超时。",_=>"读取失败，请检查网络或重新登录。"
    };
    internal async Task Reload(bool force=true)
    {
        EnsurePilot(false);
        pending?.Cancel();
        if(bound is not (long viewer,long corp,_,_)){status.Text="请选择已授权的军团角色。";return;}
        var check=bound;
        using var read=new CancellationTokenSource();
        pending=read;
        status.Text="正在并行读取军团项目和自由职业…";
        try
        {
            var token=check.Projects||check.Freelance
                ?await services.Sso.GetValidAccessTokenAsync(viewer,read.Token):"";
            async Task Load(int n,string scope)
            {
                if(!force && lists[n]!=null)return;
                if(!(n==0?check.Projects:check.Freelance))
                {
                    lists[n]=null;
                    messages[n]="缺少 "+scope+"，请选择含军团的档位重新登录。";
                    return;
                }
                try
                {
                    var items=await services.Corporations.ProjectsAsync(corp,viewer,n==1,token,read.Token);
                    if(check!=identity() || read.IsCancellationRequested)return;
                    lists[n]=items;
                    messages[n]=$"更新于 {DateTime.Now:MM-dd HH:mm:ss}";
                    foreach(var key in details.Keys.Where(k=>k.Item1==n).ToArray())details.Remove(key);
                }
                catch(Exception ex)when(!read.IsCancellationRequested)
                {
                    if(check!=identity())return;
                    if(ex is EsiHttpException http && (int)http.StatusCode is 401 or 403)
                    {
                        lists[n]=null;
                        services.Corporations.Forget(corp,viewer,n==0?CorporationRead.Projects:CorporationRead.Freelance);
                    }
                    messages[n]=Error(ex)+(lists[n]==null?"":" 已保留本次会话的列表。");
                }
            }
            read.Token.ThrowIfCancellationRequested();
            await Task.WhenAll(Load(0,ProjectsScope),Load(1,FreelanceScope));
            if(check!=identity() || read.IsCancellationRequested)return;
            pending=null;
            await ShowPage();
        }
        catch(Exception ex){if(!read.IsCancellationRequested)status.Text=Error(ex);}
        finally{if(pending==read)pending=null;}
    }

    internal record Row(string Name,string Career,string Kind,double Percent,string Quantity,string Remaining,string Initial,string Expiry,string State,string Hint);
    internal static Row Format(Item x,DateTimeOffset now)
    {
        string state=x.state switch{"Active"=>"进行中","Closed"=>"已关闭","Completed"=>"已完成","Expired"=>"已到期","Deleted"=>"已删除",_=>"未知"};
        var left=x.details?.expires-now;
        string expiry=left is not {} t?"—":x.state!="Active"?x.details!.expires!.Value.LocalDateTime.ToString("MM-dd HH:mm"):
            t<=TimeSpan.Zero?"已到期":t.TotalDays>=1?$"{t.Days} 天 {t.Hours} 时":$"{t.Hours} 时 {t.Minutes} 分";
        return new(x.name,x.Career,x.Kind,x.Percent,$"{x.progress.current:N0} / {x.progress.desired:N0}",
            x.reward?.remaining.ToString("#,##0.##")??"—",x.reward?.initial.ToString("#,##0.##")??"—",expiry,state,
            $"{x.name} · {state}\n{x.details?.description}\n{x.details?.expires?.LocalDateTime:yyyy-MM-dd HH:mm}".Trim());
    }
    async Task ShowPage()
    {
        pending?.Cancel();
        UpdateBar();
        var category=tab;
        var rows=(lists[category]??[]).Where(x=>!onlyActive||x.state=="Active").ToArray();
        int pages=Math.Max(1,(rows.Length+Size-1)/Size);
        index=Math.Clamp(index,0,pages-1);
        previous.IsEnabled=index>0;next.IsEnabled=index+1<pages;
        page.Text=$"{index+1} / {pages}";
        var slice=rows.Skip(index*Size).Take(Size).ToArray();
        void Render()=>grid.ItemsSource=slice.Select(x=>Format(details.GetValueOrDefault((category,x.id),x),DateTimeOffset.UtcNow)).ToArray();
        Render();
        status.Text=messages[category]+(rows.Length==0 && lists[category]!=null?" · 没有符合条件的项目":"");
        var missing=slice.Where(x=>x.details==null&&!details.ContainsKey((category,x.id))).ToArray();
        if(missing.Length==0 || bound is not (long viewer,long corp,_,_))return;
        using var read=new CancellationTokenSource();
        pending=read;
        var check=bound;
        try
        {
            var token=category==0?await services.Sso.GetValidAccessTokenAsync(viewer,read.Token):"";
            int failed=0;
            var loaded=new System.Collections.Concurrent.ConcurrentBag<Item>();
            await Parallel.ForEachAsync(missing,new ParallelOptions{MaxDegreeOfParallelism=3,CancellationToken=read.Token},async (x,ct)=>{
                try{loaded.Add(await api.DescribeAsync(corp,category==1,x,token,ct));}
                catch(Exception)when(!ct.IsCancellationRequested){Interlocked.Increment(ref failed);}
            });
            if(read.IsCancellationRequested || check!=identity())return;
            foreach(var x in loaded)details[(category,x.id)]=x;
            Render();
            if(failed>0)status.Text+=$" · {failed} 条详情未取得，仍显示列表数据";
        }
        catch(Exception ex){if(!read.IsCancellationRequested)status.Text=Error(ex);}
        finally{if(pending==read)pending=null;}
    }
}
