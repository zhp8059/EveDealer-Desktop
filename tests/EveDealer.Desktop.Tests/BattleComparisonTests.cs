using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EveDealer.Core.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class BattleComparisonTests
{
    static BattleSides Sides()=>new(1,Guid.Empty,new(){["联盟 #101"]=1,["联盟 #102"]=2},[],[],
        ["未分类","第一方","第二方","第三方","第四方","第五方"]);

    static Loss[] Records()
    {
        var t=DateTimeOffset.UnixEpoch;
        var a=new Pilot(1,11,101,100,80);
        var b=new Pilot(2,22,102,200,40);
        return [
            new(1,"",t,42,300,a,null,[b,new(0,0,0,0,40)]),
            new(2,"",t.AddSeconds(20),42,600,b,null,[a with {Ship=101}]),
            new(3,"",t.AddSeconds(30),42,100,a,null,[b]),
            new(4,"",t.AddMinutes(2),42,1000,new(0,22,102,300,80),null,[a])
        ];
    }

    static BattleReports Read(BattleSides sides,Loss[] events)=>new(events,sides,shipGroups:
        new Dictionary<int,int>{{100,10},{101,10},{200,11},{300,12}},categories:
        new Dictionary<int,int>{{10,6},{11,6},{12,65}});

    [Fact]
    public void SnapshotRejectsDuplicateAndOutOfScopeLossesBeforeTotals()
    {
        var rows=Records().Select(k=>k with{Hash=new string('a',40)}).ToArray();
        var scope=new BattleScope([42],rows[0].Time,rows[^1].Time.AddSeconds(1));
        var snapshot=new BattleSnapshot(1,Guid.NewGuid(),scope,"fixture",rows,0,[],[]);
        snapshot.Validate();
        foreach(var extra in new[]{rows[^1],rows[^1] with{Id=5,SystemId=43},rows[^1] with{Id=5,Time=scope.To}})
            Assert.Throws<System.IO.InvalidDataException>(()=>(snapshot with{Kills=[..rows,extra]}).Validate());
        var report=Read(Sides(),rows);
        Assert.Equal(4,report.Timeline.Count);
        Assert.Equal(400m,report.Teams[1].Value);
        Assert.Equal(1600m,report.Teams[2].Value);
        Assert.Equal(2000m,report.Total.Value);
    }

    [Fact]
    public void GroupingDeduplicatesReshipsAndKeepsUnknownDataSeparate()
    {
        var sides=Sides();
        var events=Records();
        var report=Read(sides,events);
        Assert.Equal(2,report.Members.Count);
        Assert.Single(report.Groups[(1,10)].Pilots);
        Assert.Equal(2,report.Groups[(1,10)].Ships.Count);
        Assert.Equal(160,report.Groups[(1,10)].Dealt);
        Assert.Equal(80,report.Teams[1].StructureDamage);
        Assert.Equal(40,report.Teams[-1].Dealt);
        Assert.Equal(0.8m,BattleReports.Efficiency(report.Teams[1],report.Teams[2]));
        sides.Overrides[1]=2;
        events[3]=events[3] with {Value=null,Attackers=[new(1,11,101,100,0,DamageKnown:false)]};
        report=Read(sides,events);
        Assert.Equal(2,report.People.Count);
        Assert.Equal(3,report.Members.Count);
        Assert.Equal(1,report.Members[(2,1)].Losses);
        Assert.Null(BattleReports.Efficiency(report.Teams[1],report.Teams[2]));
        Assert.True(report.Teams[1].UnknownTarget);
        Assert.Equal("已知 80",BattleComparison.Output(report.Teams[1]));
        Assert.Equal("未知",BattleComparison.Output(report.Fleet[(1,100)]));
        events[0]=events[0] with {Victim=events[0].Victim with {DamageKnown=false},
            Attackers=[new(2,22,102,200,0,DamageKnown:false)]};
        report=Read(sides,events);
        Assert.False(report.Teams[2].UnknownTarget);
        Assert.Equal("已知 40",BattleComparison.Output(report.Teams[2]));
        Assert.Equal("未知",BattleComparison.Taken(report.Members[(2,1)]));
        Assert.Equal("已知 120",BattleComparison.Taken(report.Teams[2]));
    }

    [Fact]
    public Task BoardFiltersDrillsAndPairsOnlyTheSameUtcSecond()=>OnSta(()=>{
        var sides=Sides();
        var board=new BattleComparison(Read(sides,Records()),sides,new(){{1,"阿甲"},{2,"乙乙"},{101,"联盟甲"}},
            new(){{100,"飞船"},{101,"飞船二"}},[],new(){{10,"护卫舰"}},new(){{42,"星域"}},[]);
        BattleComparison.Pair Pair(int i)=>(BattleComparison.Pair)board.Rows.Items[i];
        BattleComparison.Entry Left(int i)=>Pair(i).A!;
        BattleComparison.Entry Right(int i)=>Pair(i).B!;
        void Layout(double width)
        {
            board.Measure(new Size(width,570));
            board.Arrange(new Rect(0,0,width,570));
            board.UpdateLayout();
            Assert.True(board.Rows.ActualHeight>0);
        }
        Layout(980);
        Assert.Equal("阿甲",Left(0).Name);
        Assert.Equal(1,Left(0).PilotId);
        Assert.Equal(100,Left(0).ShipId);
        Assert.Equal("乙乙",Right(0).Name);
        Assert.True(VirtualizingPanel.GetIsVirtualizing(board.Rows));
        Assert.Single(Visuals<ListBox>(board));
        var rightCell=Visuals<TextBlock>(board.Rows).First(t=>t.Text=="乙乙");
        rightCell.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,0,MouseButton.Left)
            {RoutedEvent=Mouse.PreviewMouseDownEvent});
        Assert.Equal(Right(0).Tip,board.Detail.Text);
        board.Summary.IsChecked=true;
        Assert.Equal(2,board.Rows.Items.Count);
        Assert.Null(Pair(1).A);
        Assert.NotNull(Pair(1).B);
        Assert.Equal("400",Left(0).Number);
        board.LeftMetric.SelectedIndex=2;
        Assert.Equal(2,board.Rows.Items.Count);
        Assert.Equal(101,Left(1).ShipId);
        Assert.Equal("无战损",Left(1).Sub);
        board.LeftGroup.SelectedIndex=1;
        board.LeftMetric.SelectedIndex=1;
        Layout(520);
        Assert.Equal("护卫舰",Left(0).Name);
        Assert.Equal(0,Left(0).ShipId);
        Assert.Equal(300,Right(0).ShipId);
        Assert.Equal("160",Left(0).Number);
        Assert.Equal(0,board.RightGroup.SelectedIndex);
        Assert.Equal(0,board.RightMetric.SelectedIndex);
        board.Timeline.IsChecked=true;
        Assert.Equal(4,board.Rows.Items.Count);
        Assert.Equal(1,Pair(0).A!.Event!.Id);
        Assert.Null(Pair(0).B);
        Assert.Null(Pair(1).A);
        Assert.Equal(2,Pair(1).B!.Event!.Id);
        Assert.Equal(2,Pair(1).B!.PilotId);
        Assert.Equal(200,Pair(1).B!.ShipId);
        Assert.Null(Pair(2).B);
        Assert.Null(Pair(3).A);
        board.Rows.SelectedIndex=1;
        Assert.True(board.Locate.IsEnabled);
        board.Locate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(2,board.Target!.Id);
        board.Composition.IsChecked=true;
        Assert.Equal(2,board.LeftGroup.Items.Count);
        board.LeftGroup.SelectedIndex=1;
        Assert.Equal("联盟甲",Left(0).Name);
        Assert.Equal("联盟 #101",Left(1).Org);
        Assert.Equal("阿甲",Left(1).Name);
        Assert.Equal(100,Left(1).ShipId);
        board.Damage.IsChecked=true;
        board.LeftSide.SelectedIndex=1;
        Assert.Equal(0,board.RightSide.SelectedIndex);
        board.Render("阿甲");
        Assert.Null(Pair(0).A);
        Assert.Equal(Visibility.Visible,board.EmptyLeft.Visibility);
        Assert.Contains("160",Right(0).Number);
        Assert.Equal(100,Right(0).ShipId);
        board.Render("无此角色");
        Assert.Empty(board.Rows.Items);
        Assert.Equal(Visibility.Visible,board.EmptyRight.Visibility);
    });

    [Fact]
    public Task SameSecondBurstsAreLosslessAcrossTimeZonesAndFilters()=>OnSta(()=>{
        var sides=Sides();
        var (a,b)=(Records()[0],Records()[1]);
        var start=DateTimeOffset.UnixEpoch.AddHours(13);
        var events=Enumerable.Range(1,750).Select(i=>a with{Id=i,Time=start.AddSeconds(12)})
            .Concat(Enumerable.Range(751,60).Select(i=>b with{Id=i,Time=start.AddSeconds(12).ToOffset(TimeSpan.FromHours(8))}))
            .Append(b with {Id=811,Time=start.AddSeconds(1)})
            .Append(a with {Id=812,Time=start.AddSeconds(33)}).Reverse().ToArray();
        var board=new BattleComparison(Read(sides,events),sides,[],[],[],[],[],[]);
        board.Timeline.IsChecked=true;
        var rows=board.Rows.Items.Cast<BattleComparison.Pair>().ToArray();
        Assert.Equal(752,rows.Length);
        Assert.Equal(811,rows[0].B!.Event!.Id);
        Assert.Null(rows[0].A);
        Assert.Equal(1,rows[1].A!.Event!.Id);
        Assert.Equal(751,rows[1].B!.Event!.Id);
        Assert.Equal(rows[1].A!.Number,rows[1].B!.Number);
        Assert.Contains("13:00:12",rows[1].A!.Number);
        Assert.Equal(812,rows[^1].A!.Event!.Id);
        Assert.Equal(812,rows.SelectMany(row=>new[]{row.A,row.B}).Where(r=>r!=null).Select(r=>r!.Event!.Id).Distinct().Count());
        board.Render("邮件 #810");
        var only=Assert.Single(board.Rows.Items.Cast<BattleComparison.Pair>());
        Assert.Null(only.A);
        Assert.Equal(810,only.B!.Event!.Id);
    });

    static IEnumerable<T> Visuals<T>(DependencyObject root) where T:DependencyObject
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
        {
            var child=VisualTreeHelper.GetChild(root,i);
            if(child is T node)yield return node;
            foreach(var descendant in Visuals<T>(child))yield return descendant;
        }
    }

    [Fact]
    public Task UnevenFleetsShareOneVirtualizedViewportAndKeepEveryLoss()=>OnSta(()=>{
        var sides=Sides();
        var (a,b)=(Records()[0],Records()[1]);
        var events=Enumerable.Range(1,130).Select(i=>a with{Id=i,Victim=a.Victim with{Ship=1500+i},Value=i==1?null:i-2})
            .Append(b with{Id=131}).ToArray();
        var board=new BattleComparison(Read(sides,events),sides,[],[],[],[],[],[]);
        board.Summary.IsChecked=true;
        board.Measure(new Size(740,510));board.Arrange(new Rect(0,0,740,510));board.UpdateLayout();
        var list=board.Rows;
        var viewer=Assert.Single(Visuals<ScrollViewer>(list));
        Assert.Single(Visuals<ScrollBar>(list),x=>x.Orientation==Orientation.Vertical && x.Visibility==Visibility.Visible);
        Assert.Equal(VirtualizationMode.Recycling,VirtualizingPanel.GetVirtualizationMode(list));
        var rows=list.Items.Cast<BattleComparison.Pair>().ToArray();
        Assert.Equal(130,rows.Length);
        Assert.Equal("128",rows[0].A!.Number);
        Assert.Equal("未知",rows.Single(r=>r.A!.ShipId==1501).A!.Number);
        Assert.Equal("0",rows.Single(r=>r.A!.ShipId==1502).A!.Number);
        Assert.NotNull(rows[0].B);
        Assert.All(rows.Skip(1),r=>Assert.Null(r.B));
        foreach(var entry in new[]{rows[0].A,rows[0].B})
        {
            var cell=Visuals<TextBlock>(list).First(t=>ReferenceEquals(t.DataContext,entry));
            cell.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice,0,-120){RoutedEvent=Mouse.MouseWheelEvent});
            board.UpdateLayout();
            Assert.True(viewer.VerticalOffset>0);
            viewer.ScrollToTop();
            board.UpdateLayout();
        }
        viewer.ScrollToBottom();board.UpdateLayout();
        Assert.NotNull(list.ItemContainerGenerator.ContainerFromIndex(129));
        Assert.True(viewer.VerticalOffset>100);
        Assert.Equal(viewer.ScrollableHeight,viewer.VerticalOffset);
        Assert.True(Visuals<ListBoxItem>(list).Count()<30);
        board.Render("#1630");board.UpdateLayout();
        var only=Assert.Single(list.Items.Cast<BattleComparison.Pair>());
        Assert.Equal(1630,only.A!.ShipId);
        Assert.Null(only.B);
        Assert.Equal(0,viewer.VerticalOffset);
        board.Render("");
        board.LeftSide.SelectedIndex=1;
        board.UpdateLayout();
        Assert.Equal(130,list.Items.Count);
        var last=(BattleComparison.Pair)list.Items[129];
        Assert.Null(last.A);
        Assert.NotNull(last.B);
        list.ScrollIntoView(last);board.UpdateLayout();
        Assert.NotNull(list.ItemContainerGenerator.ContainerFromIndex(129));
    });

    [Fact]
    public Task VisiblePicturesShareWorkAndCancelWhenRecycled()=>OnSta(()=>{
        var face=new DrawingImage();face.Freeze();
        var ship=new DrawingImage();ship.Freeze();
        int started=0,cancelled=0;
        var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pictures=new BattleReportImages(async (key,ct)=>{
            Interlocked.Increment(ref started);
            try {await resume.Task.WaitAsync(ct);}
            catch(OperationCanceledException) when(ct.IsCancellationRequested)
            {
                Interlocked.Increment(ref cancelled);
                throw;
            }
            return key.Ship?ship:face;
        });
        var panel=new StackPanel();
        panel.SetValue(BattleThumb.CatalogProperty,pictures);
        BattleThumb Add(long id,bool hull=false)
        {
            var image=new BattleThumb{Id=id,Ship=hull};
            panel.Children.Add(image);
            image.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            return image;
        }
        void WaitUntil(Func<bool> condition)
        {
            var frame=new DispatcherFrame();
            var timeout=System.Diagnostics.Stopwatch.StartNew();
            var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(5)};
            timer.Tick+=(_,_)=>{if(condition()||timeout.Elapsed.TotalSeconds>3)frame.Continue=false;};
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
            Assert.True(condition(),$"started={started}, cancelled={cancelled}");
        }
        var first=Add(1);
        var duplicate=Add(1);
        var hull=Add(1,true);
        var next=Add(2);
        Assert.Equal(Visibility.Collapsed,Add(0).Visibility);
        WaitUntil(()=>started==2);
        first.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Assert.Equal(0,cancelled);
        duplicate.Id=2;
        WaitUntil(()=>cancelled==1 && started==3);
        resume.SetResult();
        WaitUntil(()=>next.Source==face && duplicate.Source==face && hull.Source==ship);
        Assert.NotSame(face,first.Source);
        Assert.Same(face,Add(2).Source);
        Assert.Equal(3,started);
    });

    static Task OnSta(Action body)
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{
            try {body();done.SetResult();}
            catch(Exception ex){done.SetException(ex);}
            finally {Dispatcher.CurrentDispatcher.InvokeShutdown();}
        }){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
