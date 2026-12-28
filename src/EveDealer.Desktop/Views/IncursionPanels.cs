using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using EveDealer.Desktop.Services;
using MaoshaPort.Incursion;
using static MaoshaPort.Incursion.IncursionInsights;
using static EveDealer.Desktop.Services.CombatLossIndex;

namespace EveDealer.Desktop.Views;

internal sealed partial class CombatView
{
    TabControl? invasionTabs;
    Action<long>? showSystem;
    CancellationTokenSource? loadingRaid;
    string raidStatus="";
    sealed record RaidPage(long Id,DataGrid Systems);

    void BuildRaidTabs(DockPanel root,IHostNavigator host)
    {
        Content=null;
        invasionTabs=new TabControl();
        invasionTabs.Items.Add(new TabItem{Header="当前入侵",Content=root});
        invasionTabs.SelectedIndex=0;
        Content=invasionTabs;
        showSystem=id=>{if(host is MainWindow window)window.ShowStar(id);else host.NavigateTo("星图与跳跃");};
        Unloaded+=(_,_)=>loadingRaid?.Cancel();
    }

    static Brush StageInk(string state)=>state switch
    {
        "established"=>Green,"mobilizing"=>Paint("#DA7333"),"withdrawing"=>Red,_=>Muted
    };
    static UniformGrid Metrics(params (string Key,string Value)[] values)
    {
        var fields=new UniformGrid{Rows=1,Columns=values.Length};
        foreach(var (key,value) in values)
        {
            var field=new StackPanel{Margin=new(3,3,3,1)};
            var name=Label(key,12,"TextMutedBrush");
            var number=Label(value,15);
            number.ToolTip=value;
            name.TextAlignment=number.TextAlignment=TextAlignment.Center;
            field.Children.Add(name);
            field.Children.Add(new Viewbox{Child=number,StretchDirection=StretchDirection.DownOnly,Height=22});
            fields.Children.Add(field);
        }
        return fields;
    }
    internal async Task Detail(long id)
    {
        if(invasionTabs==null)return;
        loadingRaid?.Cancel();
        using var read=new CancellationTokenSource();
        loadingRaid=read;
        var version=++detailVersion;
        const string loading="加载入侵详情…";
        if(status.Text!=loading)raidStatus=status.Text;
        status.Text=loading;
        try
        {
            var data=gateway is CcpCombatGateway?await gateway.FetchDetailAsync(id):
                await gateway.Read("incursion_detail:"+id,()=>gateway.FetchDetailAsync(id));
            read.Token.ThrowIfCancellationRequested();
            var now=runtime.Clock();
            var totals=new Breakdown();
            int skipped=0;
            async Task<string[]> OwnerNames()
            {
                if(data.EndedAt!=null)
                {
                    await ResolveObservedAlliances(data.Systems.Select(x=>x.Sov).Append(data.Sov));
                    read.Token.ThrowIfCancellationRequested();
                }
                return await Task.WhenAll(data.Systems.Select(x=>OwnerLabel(x.System.Id,x.Sov,data.EndedAt)));
            }
            var owners=OwnerNames();
            if(gateway is CcpCombatGateway ccp)
                (totals,skipped)=await ccp.ReadIncursionLosses(data,now,read.Token);
            var names=await owners;
            read.Token.ThrowIfCancellationRequested();
            var tab=invasionTabs.Items.OfType<TabItem>().FirstOrDefault(t=>t.Tag is RaidPage p && p.Id==id);
            var page=new RaidPage(id,Table());
            var panel=RaidDetails(data,page,names,totals,skipped,now);
            if(tab==null)
            {
                tab=new TabItem();
                var close=Btn("×",()=>invasionTabs.Items.Remove(tab));
                close.Padding=new(5,0,5,0);
                close.ToolTip="关闭详情";
                tab.Header=new StackPanel{Orientation=Orientation.Horizontal,Children={Label(data.Staging.Name.Resolve()+" · "+id),close}};
                invasionTabs.Items.Add(tab);
            }
            tab.Tag=page;
            tab.Content=panel;
            invasionTabs.SelectedItem=tab;
        }
        catch(OperationCanceledException)when(read.IsCancellationRequested){}
        catch(Exception e){if(version==detailVersion)status.Text=PublicIntel.DisplayError(e);}
        finally
        {
            if(loadingRaid==read)
            {
                loadingRaid=null;
                if(status.Text==loading)status.Text=raidStatus;
            }
        }
    }

    FrameworkElement RaidDetails(IncursionDetail data,RaidPage page,string[] owners,Breakdown losses,int skipped,DateTimeOffset now)
    {
        var state=EffectiveState(data);
        bool ended=data.EndedAt!=null;
        var until=data.EndedAt??now;
        string period=ended?"观测期":"24h";
        var panel=new StackPanel{Margin=new(5)};
        var head=new WrapPanel{Margin=new(4,2,0,4)};
        head.Children.Add(SecurityBadge(data.Staging.Security));
        head.Children.Add(Label(data.Staging.Name.Resolve()+(data.BossSeenAt!=null || data.HasBoss?"  ◇ 母舰":"")+"   ",19,"SignalBrush"));
        head.Children.Add(Label($"{data.Constellation.Name.Resolve()} · {data.Region.Name.Resolve()}    "));
        int staging=data.Systems.FindIndex(s=>s.Staging);
        head.Children.Add(Label("主权  "+(staging<0?ObservedName(data.Sov)??"未知":owners[staging])+"    "));
        head.Children.Add(Emblem(500019));
        head.Children.Add(Label("  萨沙共和国    "));
        head.Children.Add(Btn("星图",()=>showSystem?.Invoke(data.Staging.Id)));
        head.Children.Add(Btn("重读详情",()=>_=Detail(page.Id)));
        head.Children.Add(Btn("返回列表",()=>invasionTabs!.SelectedIndex=0));
        panel.Children.Add(head);
        string Number(int count)=>count>0?count.ToString("N0"):"—";
        var total=losses.Total;
        var recent=ended?data.LossesTotal:data.Losses24h;
        var money=total.Priced>0?total.Value.ToString("N0"):data.LossesTotal.Value>0?data.LossesTotal.Value.ToString("N0"):"—";
        var stats=Metrics(("状态",StateLabel(state)),("影响力",FormatInfluence(data.Influence)),
            ("星系",data.Systems.Count.ToString()),("持续",FormatDuration(data,until)),
            ("损失 "+period,Number(losses.Recent.Count>0?losses.Recent.Count:recent.Count)),("已知 ISK 总计",money));
        var ratio=Math.Clamp(data.Influence,0,1);
        panel.Children.Add(WarFrame(new StackPanel{Margin=new(6),Children={stats,Segments(6,(ratio,Cyan,"影响力"),(1-ratio,Red,"剩余比例"))}},"时间为本机观测，仅合计已知估值"));
        var stages=new StackPanel();
        void Stage(string caption,DateTimeOffset? time,Brush ink)
        {
            var row=new DockPanel{Margin=new(2,6,2,6)};
            var mark=Label(caption=="母舰"?"◇  ":"●  ");
            mark.Foreground=time==null?Muted:ink;
            row.Children.Add(mark);
            row.Children.Add(Label(caption));
            var stamp=Label(time==null?"—":time.Value.LocalDateTime.ToString("yyyy-MM-dd HH:mm"));
            stamp.HorizontalAlignment=HorizontalAlignment.Right;
            row.Children.Add(stamp);
            stages.Children.Add(row);
        }
        Stage(data.SpawnObserved?"出现":"首次观测",data.FirstSeenAt,Green);
        Stage("动员",data.MobilizingAt,StageInk("mobilizing"));
        Stage("母舰",data.BossSeenAt,Red);
        Stage("撤退",data.WithdrawingAt,Red);
        Stage("发现结束",data.EndedAt,Muted);
        var grid=page.Systems;
        grid.AutoGeneratingColumn+=(_,e)=>
        {
            if(e.Column is DataGridTextColumn col)
            {
                col.ElementStyle=PilotHubView.CenteredCell();
                col.MinWidth=e.PropertyName switch{"主权"=>105,"星系"=>83,"ISK"=>115,_=>46};
                if(col.Binding is System.Windows.Data.Binding binding){binding.TargetNullValue="—";if(e.PropertyName=="ISK")binding.StringFormat="N0";}
            }
        };
        grid.HeadersVisibility=DataGridHeadersVisibility.Column;
        grid.Height=Math.Clamp(48+data.Systems.Count*31,118,360);
        grid.ItemsSource=data.Systems.Select((x,i)=>
        {
            var local=losses.Systems.GetValueOrDefault(x.System.Id);
            var other=x.Losses24h;
            int? count=local.Count>0?local.Count:other.Count>0?other.Count:null;
            int? npc=local.Count>0?local.Npc:count!=null?other.NpcCount:null;
            int? pvp=local.Count>0?local.Pvp:count-npc;
            return new{安等=Security(x.System.Security),星系=x.System.Name.Resolve(),集结=x.Staging?"◆":"",主权=owners[i],
                损失=count,NPC=npc,PvP=pvp,未知=count-npc-pvp,
                ISK=local.Priced>0?(double?)local.Value:other.Value>0?other.Value:null,编号=x.System.Id};
        }).OrderByDescending(x=>x.集结).ThenByDescending(x=>x.损失).ToArray();
        grid.MouseDoubleClick+=(_,e)=>{
            if(e.OriginalSource is DependencyObject hit && ItemsControl.ContainerFromElement(grid,hit) is DataGridRow row &&
                row.Item.GetType().GetProperty("编号")?.GetValue(row.Item) is long star)showSystem?.Invoke(star);
        };
        static Border Section(string title,UIElement content,string tip)
        {
            var box=new DockPanel{Margin=new(9)};
            var heading=Label(title,15);
            DockPanel.SetDock(heading,Dock.Top);
            box.Children.Add(heading);
            box.Children.Add(content);
            return WarFrame(box,tip);
        }
        var charts=new Grid();
        charts.ColumnDefinitions.Add(new(){Width=new(3,GridUnitType.Star)});
        charts.ColumnDefinitions.Add(new(){Width=new(2,GridUnitType.Star)});
        for(int i=0;i<4;i++)charts.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var influence=Section("影响力   ·   已建立 / 动员中 / 撤退中",new RaidChart(data,null),"按本机观测时刻绘制，红色菱形标记首次观测到母舰的时间。");
        var timeline=Section("阶段",stages,"本机时间，未观测到的阶段显示 —");
        var systems=Section($"受影响星系   {data.Systems.Count}   ·   {period}",grid,"双击星系在星图定位。损失按最后一击分类。");
        var damage=Section("每小时损失   ·   NPC / PvP / 未知",new RaidChart(data,losses),"按最后一击分类，灰色为未能确定。");
        charts.Children.Add(influence);charts.Children.Add(timeline);charts.Children.Add(systems);charts.Children.Add(damage);
        bool? compact=null;
        charts.SizeChanged+=(_,e)=>{
            bool small=e.NewSize.Width<930;
            if(small==compact)return;
            compact=small;
            stats.Columns=small?3:6;
            stats.Rows=small?2:1;
            for(int i=0;i<4;i++)
            {
                var child=charts.Children[i];
                Grid.SetColumnSpan(child,small?2:1);
                Grid.SetRow(child,small?i:i/2);
                Grid.SetColumn(child,small?0:i%2);
            }
        };
        panel.Children.Add(charts);
        var note=Label("本机观测 · 时间为本地时间。只统计受影响星系内已导入的战报，无法确认与入侵的因果关系。— 表示未观测或缺少样本。"+
            (total.Count>total.Priced?$" 缺价 {total.Count-total.Priced} 条。":"")+(skipped>0?$" 跳过 {skipped} 份战报。":""),12,"TextMutedBrush");
        note.TextWrapping=TextWrapping.Wrap;
        panel.Children.Add(note);
        return new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    }
}
