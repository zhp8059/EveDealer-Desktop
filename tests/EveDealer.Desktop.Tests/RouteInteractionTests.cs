using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EveDealer.Desktop.Views;
using EveDealer.Core.Services;
using Xunit;

namespace EveDealer.Desktop.Tests;
public sealed partial class DashboardRefreshTests
{
    [Fact]
    public Task AnsiblexControlsAndFleet()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        IsolateModules(s,2);
        var shell=new MainWindow(s){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false,ShowActivated=false,Width=1570,Height=952};
        try
        {
            shell.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/EveDealer.Desktop;component/Themes/LightTheme.xaml",UriKind.Relative)});
            shell.Show();
            shell.RefreshCharactersDropdown(1);
            shell.NavigateToImmediate("星图与跳跃");
            var v=Assert.IsType<PortalView>(shell.PageHost.Content);
            var atlas=await s.Portal.Atlas();
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            typeof(PortalView).GetMethod("ApplyAtlas",flags)!.Invoke(v,[atlas]);
            await WaitUntil(()=>v.GateHull.Items.Count>10,"CCP 6364");
            var names=v.GateHull.Items.Cast<object>().Select(x=>x.ToString()).ToArray();
            Assert.Equal(names.Length,names.Distinct().Count());
            Assert.Contains("护卫舰",names);Assert.Contains("巡洋舰",names);Assert.Contains("战列舰",names);
            Assert.DoesNotContain("裂谷级",names);Assert.DoesNotContain("狂怒守卫者级",names);
            Assert.Equal("护卫舰",v.GateHull.SelectedItem.ToString());
            v.Modes.SelectedIndex=1;
            v.Capital.Text=v.Start.Text="4-HWWF";
            var saveFile=Path.Combine(s.Config.DataDirectory,"TQ","1.bin");
            Assert.True(File.Exists(saveFile));
            Assert.DoesNotContain("4-HWWF",File.ReadAllText(saveFile));v.End.Text="J-CIJV";
            shell.UpdateLayout();
            await (Task)typeof(PortalView).GetMethod("Calculate",flags)!.Invoke(v,[CancellationToken.None])!;
            Assert.True(v.Directions.Items.Count>2);Assert.True(v.ZoneKey.IsVisible);
            void Save(string label)
            {
                shell.UpdateLayout();
                if(Environment.GetEnvironmentVariable("TQ_TEST_SHOTS") is not string path)return;
                Directory.CreateDirectory(path);
                var body=(FrameworkElement)shell.Content;
                var pic=new RenderTargetBitmap((int)body.ActualWidth,(int)body.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);
                pic.Render(body);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(pic));
                using var file=File.Create(Path.Combine(path,label+".png"));png.Save(file);
            }
            Save("路线");
            Assert.NotNull(v.RouteLight.Data);
            if(Environment.GetEnvironmentVariable("TQ_TEST_SHOTS") is string testPath)
                File.WriteAllText(Path.Combine(testPath,"动态环境.txt"),"Windows 系统动画 "+SystemParameters.ClientAreaAnimation);

            if(SystemParameters.ClientAreaAnimation){
                var offset=v.RouteLight.StrokeDashOffset;
                await WaitUntil(()=>v.RouteLight.StrokeDashOffset!=offset,"路线亮点按航向移动");
                Assert.True(v.RouteLight.HasAnimatedProperties);
                await Task.Delay(330);Save("路线流光");
            }
            void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click(v.Estimate);Assert.True(v.PopupPanel.IsVisible);
            Save("过桥估算");
            static IEnumerable<T> Inside<T>(DependencyObject root) where T:DependencyObject{
                if(root is T match)yield return match;
                for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
                    foreach(var item in Inside<T>(VisualTreeHelper.GetChild(root,i)))yield return item;
            }
            void FleetOrder()=>Assert.Equal(new[]{883,513,902},Inside<StackPanel>(v.SheetBody).Select(x=>x.Tag).OfType<int>().TakeLast(3));
            FleetOrder();
            var all=Inside<CheckBox>(v.SheetBody).Single(x=>Equals(x.Content,"全部船型"));
            all.IsChecked=true;all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));shell.UpdateLayout();FleetOrder();
            Inside<ScrollViewer>(v.SheetBody).First().ScrollToEnd();shell.UpdateLayout();
            Save("过桥估算末尾");
            Click(v.CloseSheet);
            Click(v.JumpExample);
            Assert.Equal(28844,Assert.IsType<MaoshaPort.Starmap.JumpShip>(v.Ships.SelectedItem).TypeId);
            await WaitUntil(()=>v.Hops.Items.Count>=2,"跨区跳跃");
            Assert.NotNull(v.Reach.Source);
            var drawing=Assert.IsType<DrawingGroup>(Assert.IsType<DrawingImage>(v.plot.Source).Drawing);
            Assert.Equal(v.Hops.Items.Count,drawing.Children.OfType<GeometryDrawing>().Count(g=>g.Geometry is StreamGeometry && g.Pen?.Brush==Brushes.Gold));
            foreach(var name in new[]{"货舰","战略货舰","旗舰级工业舰"})Assert.Contains(name,names);
            foreach(var name in new[]{"泰坦","航空母舰","超级航母","无畏舰","枪骑兵级无畏舰","战力辅助舰","指挥航母"})Assert.DoesNotContain(name,names);
            if(Environment.GetEnvironmentVariable("TQ_TEST_SHOTS") is string dir)File.WriteAllLines(Path.Combine(dir,"星门船型.txt"),names!);
            Assert.Equal(30000859L,Assert.IsType<long>(Assert.IsType<ListBoxItem>(v.Directions.Items[1]).Tag));
            shell.UpdateLayout();
            Assert.True(v.FreighterSkill.IsVisible);
            Assert.Equal(v.Jfc.TranslatePoint(new Point(),v).X,v.Jf.TranslatePoint(new Point(),v).X,1);
            Assert.Equal(v.Jfc.ActualWidth,v.Jf.ActualWidth,1);
            Assert.True(v.Jf.TranslatePoint(new Point(),v).Y>v.Jfc.TranslatePoint(new Point(),v).Y);
            var full=v.RangeText.Text;v.Jf.SelectedIndex=0;Assert.NotEqual(full,v.RangeText.Text);
            v.Jf.SelectedIndex=5;Assert.Equal(full,v.RangeText.Text);
            await WaitUntil(()=>v.Hops.Items.Count>=2,"切换跳货技能");
            Save("旗舰");
            v.Cooldown.Text="6";v.Fatigue.Text="22";
            await WaitUntil(()=>v.Hops.Items.Count>=2,"起跳冷却");
            Assert.Contains("抵达疲劳",v.TripSummary.Text);
            v.Modes.SelectedIndex=1;
            v.Waypoints.Clear();
            var jumps=(List<Ansiblex.Link>)typeof(PortalView).GetField("bridges",flags)!.GetValue(v)!;
            var index=(MaoshaPort.Starmap.StarmapIndex)typeof(PortalView).GetField("map",flags)!.GetValue(v)!;
            var start=PortalView.MatchSystem(index,"4-HWWF")!;
            var dest=index.SystemsById.Values.Where(x=>x.Security<0 && LocalNavigation.Distance(start,x)<4.95 && !index.GetNeighbourIds(start.Id).Contains(x.Id)).MaxBy(x=>LocalNavigation.Distance(start,x))!;
            var row=new Services.AllianceBridges.Result(99,start.Id,[new(start.Id,dest.Id)],6,0,0,DateTimeOffset.UtcNow.AddMinutes(3),"模拟角色",0,6,2,[]);
            void Layer(bool on){
                v.BridgeLayer.IsChecked=on;
                v.BridgeLayer.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            }
            int Arcs()=>((DrawingGroup)((DrawingImage)v.MapInk.Source).Drawing).Children.OfType<DrawingGroup>().SelectMany(g=>g.Children).OfType<GeometryDrawing>().Count(g=>g.Pen?.Brush==Brushes.SpringGreen);
            Layer(true);
            typeof(PortalView).GetMethod("ShowBridges",flags)!.Invoke(v,[row]);
            Assert.Equal(1,Arcs());Layer(false);Assert.Equal(0,Arcs());
            Click(v.LocateBridges);Assert.Equal(1,Arcs());Save("定位跳桥");
            typeof(PortalView).GetMethod("Inspect",flags)!.Invoke(v,[dest,false]);
            shell.UpdateLayout();
            double Diameter()=>v.Marker.TransformToAncestor(v.Viewport).TransformBounds(new Rect(0,0,v.Marker.ActualWidth,v.Marker.ActualHeight)).Width;
            Assert.InRange(Diameter(),11.9,12.1);Save("选择星系");
            var savedTransform=v.Camera.RenderTransform;
            v.Camera.RenderTransform=Transform.Identity;
            typeof(PortalView).GetMethod("Draw",flags)!.Invoke(v,[Array.Empty<long>()]);
            shell.UpdateLayout();Assert.InRange(Diameter(),11.9,12.1);
            v.Camera.RenderTransform=savedTransform;
            typeof(PortalView).GetMethod("ClearSelection",flags)!.Invoke(v,null);
            typeof(PortalView).GetMethod("Draw",flags)!.Invoke(v,[Array.Empty<long>()]);
            var atlasImage=(DrawingGroup)((DrawingImage)v.plot.Source).Drawing;
            double scale=v.Camera.RenderTransform.Value.M11*Math.Min(v.Viewport.ActualWidth,v.Viewport.ActualHeight)/800;
            Assert.True(scale>2);
            Assert.InRange(((GeometryDrawing)atlasImage.Children[1]).Pen.Thickness*scale,.57,.59);
            typeof(PortalView).GetMethod("ShowBridges",flags)!.Invoke(v,[row with {Pairs=[]}]);
            Assert.Equal(0,Arcs());
            jumps.Add(new(start.Id,dest.Id));v.End.Text=dest.Name.Resolve();v.UseBridges.IsChecked=true;
            await (Task)typeof(PortalView).GetMethod("Calculate",flags)!.Invoke(v,[CancellationToken.None])!;
            drawing=Assert.IsType<DrawingGroup>(Assert.IsType<DrawingImage>(v.plot.Source).Drawing);
            var green=Assert.Single(drawing.Children.OfType<GeometryDrawing>(),g=>g.Geometry is StreamGeometry && g.Pen?.Brush==Brushes.SpringGreen);
            Assert.Empty(green.Pen.DashStyle.Dashes);
            Assert.InRange(green.Pen.Thickness*v.Camera.RenderTransform.Value.M11*Math.Min(v.Viewport.ActualWidth,v.Viewport.ActualHeight)/800,1.14,1.16);
            Assert.Same(v.RouteLight.Data,v.RouteWake.Data);Assert.Contains("跳桥 1",v.TripSummary.Text);Save("跳桥");
            v.Modes.SelectedIndex=2;
            Assert.False(v.UseBridges.IsChecked);Assert.False(v.BridgeLayer.IsEnabled);
            await WaitUntil(()=>v.Hops.Items.Count==1,"旗舰直接跳跃");
            drawing=Assert.IsType<DrawingGroup>(Assert.IsType<DrawingImage>(v.plot.Source).Drawing);
            Assert.DoesNotContain(drawing.Children.OfType<GeometryDrawing>(),g=>g.Pen?.Brush==Brushes.SpringGreen);
            Assert.Single(drawing.Children.OfType<GeometryDrawing>(),g=>g.Geometry is StreamGeometry && g.Pen?.Brush==Brushes.Gold);
            for(int j=0;j<v.ShipGroups.Items.Count;j++){
                v.ShipGroups.SelectedIndex=j;
                if(v.Ships.SelectedItem is MaoshaPort.Starmap.JumpShip {GroupId:547})break;
            }
            shell.UpdateLayout();
            Assert.False(v.FreighterSkill.IsVisible);
            Assert.True(v.MixGates.IsVisible);Save("航母技能");
            jumps.Clear();
            Click(v.BridgeList);
            Assert.Contains("联盟跳桥",v.SheetTitle.Text);Click(v.CloseSheet);
            shell.RefreshCharactersDropdown(2);
            Assert.Empty(v.Capital.Text);
            Assert.Null(v.RouteLight.Data);Assert.False(v.RouteLight.HasAnimatedProperties);
            shell.RefreshCharactersDropdown(1);
            Assert.StartsWith("4-HWWF",v.Capital.Text);
        }
        finally{shell.Close();}

        var reopened=new MainWindow(s){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            reopened.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/EveDealer.Desktop;component/Themes/LightTheme.xaml",UriKind.Relative)});
            reopened.Show();reopened.RefreshCharactersDropdown(1);reopened.NavigateToImmediate("星图与跳跃");
            var restored=Assert.IsType<PortalView>(reopened.PageHost.Content);
            typeof(PortalView).GetMethod("ApplyAtlas",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(restored,[await s.Portal.Atlas()]);
            await WaitUntil(()=>restored.GateHull.Items.Count>10,"重新启动的角色资料");
            Assert.StartsWith("4-HWWF",restored.Capital.Text);
            Assert.True(restored.ZoneKey.IsVisible);
            reopened.RefreshCharactersDropdown(2);
            Assert.Empty(restored.Capital.Text);
            var category=reopened.NavTree.Items.OfType<TreeViewItem>().Single(x=>x.Header is "战况情报");
            reopened.ApplyIntelAccess(new(1,true));
            Assert.False(reopened.IntelVisible);Assert.Equal(Visibility.Collapsed,category.Visibility);
            var safePage=reopened.PageHost.Content;
            Assert.NotSame(restored,safePage);
            foreach(var node in category.Items.OfType<TreeViewItem>())
            {
                Assert.Equal(Visibility.Collapsed,node.Visibility);
                reopened.NavigateToImmediate((string)node.Tag);Assert.Same(safePage,reopened.PageHost.Content);
            }
            reopened.ShowStar(30000142);Assert.Same(safePage,reopened.PageHost.Content);
            reopened.ApplyIntelAccess(new(1,false));
            Assert.Equal(Visibility.Visible,category.Visibility);Assert.True(reopened.IntelVisible);
            Assert.All(category.Items.OfType<TreeViewItem>(),item=>Assert.Equal(Visibility.Visible,item.Visibility));
            reopened.ApplyIntelAccess(default);
            reopened.NavigateToImmediate("星图与跳跃");Assert.Same(restored,reopened.PageHost.Content);
        }
        finally{reopened.Close();}
    }));
}
