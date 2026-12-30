using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Dealer.TQ;
using Xunit;

namespace EveDealer.Desktop.Tests;
public sealed partial class DashboardRefreshTests
{
    [Fact]
    public Task ToolWindowsRespectPilotRotationAndEncryptedLocalState()=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        IsolateModules(s,2);
        var shell=new MainWindow(s){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false};
        var field=typeof(MainWindow).GetField("tools",BindingFlags.NonPublic|BindingFlags.Instance)!;
        Context Current()=>(Context)field.GetValue(shell)!;
        try
        {
            shell.Show();
            shell.RefreshCharactersDropdown(1);
            shell.NavigateToImmediate("tq/refining");
            await WaitUntil(()=>shell.PageHost.Content is UserControl {Content:Desk},"精炼首开");
            var one=Current();
            Assert.Equal(1L,one.Active.Id);
            one.List<string>("fixture").Add("private-example");
            var page=(UserControl)shell.PageHost.Content;
            shell.Detach(null,new RoutedEventArgs());
            var floating=Window.GetWindow(page)!;
            shell.RefreshCharactersDropdown(2);
            Assert.False(floating.IsVisible);
            shell.NavigateToImmediate("tq/refining");
            await WaitUntil(()=>shell.PageHost.Content is UserControl {Content:Desk},"角色二");
            Assert.Equal(2L,Current().Active.Id);
            Assert.Empty(Current().List<string>("fixture"));
            Assert.DoesNotContain("private-example",File.ReadAllText(Path.Combine(s.Config.DataDirectory,"TQ","1.bin")));
            shell.RefreshCharactersDropdown(1);
            Assert.Equal("private-example",Assert.Single(Current().List<string>("fixture")));
            Assert.NotSame(one,Current());
            Assert.Null(shell.FindName("DarkThemeCheck"));
        }
        finally {shell.Close();}
    }));
}
