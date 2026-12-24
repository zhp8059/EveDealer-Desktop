using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using EveDealer.Core.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class BattleComparisonTests
{
    static BattleSides Sides()=>new(1,Guid.Empty,new(){["联盟 #101"]=1,["军团 #22"]=2},[],[],
        ["未分类","第一方","第二方","第三方","第四方","第五方"]);

    static Loss[] Records()
    {
        var t=DateTimeOffset.UnixEpoch;
        var a=new Pilot(1,11,101,100,80);
        var b=new Pilot(2,22,0,200,40);
        return [
            new(1,"",t,42,300,a,null,[b,new(0,0,0,0,40)]),
            new(2,"",t.AddSeconds(20),42,600,b,null,[a with {Ship=101}]),
            new(3,"",t.AddSeconds(30),42,100,a,null,[b]),
            new(4,"",t.AddMinutes(2),42,1000,new(0,22,0,300,80),null,[a])
        ];
    }

    static BattleReports Read(BattleSides sides,Loss[] events)=>new(events,sides,shipGroups:
        new Dictionary<int,int>{{100,10},{101,10},{200,11},{300,12}},categories:
        new Dictionary<int,int>{{10,6},{11,6},{12,65}});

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
    }

    [Fact]
    public Task BoardFiltersDrillsAndPairsOnlyTheSameUtcMinute()=>OnSta(()=>{
        var sides=Sides();
        var board=new BattleComparison(Read(sides,Records()),sides,new(){{1,"阿甲"},{2,"乙乙"},{101,"联盟甲"}},
            new(){{100,"飞船"},{101,"飞船二"}},[],new(){{10,"护卫舰"}},new(){{42,"星域"}},[]);
        BattleComparison.Pair Pair(int i)=>(BattleComparison.Pair)board.Rows.Items[i];
        void Layout(double width)
        {
            board.Measure(new Size(width,570));
            board.Arrange(new Rect(0,0,width,570));
            board.UpdateLayout();
            Assert.True(board.Rows.ActualHeight>0);
        }
        Layout(980);
        Assert.Equal("阿甲",Pair(0).A!.Name);
        Assert.Equal(1,Pair(0).A!.PilotId);
        Assert.Equal(100,Pair(0).A!.ShipId);
        Assert.Equal("乙乙",Pair(0).B!.Name);
        Assert.True(VirtualizingPanel.GetIsVirtualizing(board.Rows));
        board.Summary.IsChecked=true;
        board.LeftGroup.SelectedIndex=1;
        board.LeftMetric.SelectedIndex=1;
        Layout(520);
        Assert.Equal("护卫舰",Pair(0).A!.Name);
        Assert.Equal(0,Pair(0).A!.ShipId);
        Assert.Equal(300,Pair(0).B!.ShipId);
        Assert.Equal("160",Pair(0).A!.Number);
        Assert.Equal(0,board.RightGroup.SelectedIndex);
        Assert.Equal(0,board.RightMetric.SelectedIndex);
        board.Timeline.IsChecked=true;
        Assert.Equal(3,board.Rows.Items.Count);
        Assert.Equal(1,Pair(0).A!.Event!.Id);
        Assert.Equal(2,Pair(0).B!.Event!.Id);
        Assert.Equal(2,Pair(0).B!.PilotId);
        Assert.Equal(200,Pair(0).B!.ShipId);
        Assert.Null(Pair(1).B);
        Assert.Null(Pair(2).A);
        board.Rows.SelectedIndex=2;
        Assert.True(board.Locate.IsEnabled);
        board.Composition.IsChecked=true;
        board.LeftGroup.SelectedIndex=2;
        Assert.Equal("联盟甲",Pair(0).A!.Name);
        Assert.Equal("联盟 #101",Pair(1).A!.Org);
        Assert.Equal("阿甲",Pair(2).A!.Name);
        Assert.Equal(100,Pair(2).A!.ShipId);
        board.Damage.IsChecked=true;
        board.LeftSide.SelectedIndex=1;
        Assert.Equal(0,board.RightSide.SelectedIndex);
        board.Render("阿甲");
        Assert.Null(Pair(0).A);
        Assert.Contains("160",Pair(0).B!.Number);
        Assert.Equal(100,Pair(0).B!.ShipId);
        board.Render("无此角色");
        Assert.Empty(board.Rows.Items);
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
