using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EveDealer.Desktop.Views;
using static EveDealer.Core.Services.PilotLedger;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class PilotLedgerViewTests
{
    static IEnumerable<T> Children<T>(DependencyObject element) where T:DependencyObject
    {
        if(element is T t)yield return t;
        foreach(var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>())
            foreach(var nested in Children<T>(child))yield return nested;
    }

    [Fact]
    public Task FourReportsRenderOfflineAndKeepPrivateRowsIsolated()=>OnSta(()=>
    {
        var now=new DateTime(2026,11,30,13,30,0,DateTimeKind.Utc);
        var row=new Journal(1,now,"bounty_prizes",100,160,2,1,"赏金","111:3",2.5m,300,"system_id");
        var tax=row with {id=2,ref_type="transaction_tax",amount=-10,balance=null,tax=null,reason=null};
        var trade=new Trade(3,now,701,5,11,3,100,true,true);
        var ore=new Ore(DateOnly.FromDateTime(now),300,5,101);
        var source=new Source(1,"模拟角色",WalletScope);
        var reading=new Reading(source,160,[row,tax],[trade],[ore],[]);
        var book=new PilotLedgerView.Book(now,[reading],[new(source.Name,row,"甲","乙","甲星系"),new(source.Name,tax,"丙","丁","—")],
            [new(source.Name,trade,"矿物","甲","空间站")],[new(source.Name,ore,"冰","冰矿","甲星系",303,202,250)],
            new(){{now.Date.AddDays(-1),50},{now.Date,160}},new(80,50),new());
        foreach(var name in new[]{"钱包","账单","刷怪报表","采矿记录"})
        {
            // No service instance or credentials are needed to display a completed response.
            var page=new PilotLedgerView(null!,1,name);
            Assert.Empty(Children<DataGrid>(page));
            page.Present(book);
            void Layout(int width)
            {
                page.Measure(new Size(width,650));
                page.Arrange(new Rect(0,0,width,650));
                page.UpdateLayout();
                var surface=new RenderTargetBitmap(width,650,96,96,PixelFormats.Pbgra32);
                surface.Render(page);
                Assert.NotEmpty(Children<DataGrid>(page));
            }
            void Click(string label)=>Children<Button>(page).First(x=>Equals(x.Content,label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(1050);
            switch(name)
            {
                case "钱包":
                    Assert.Equal(2,Children<DataGrid>(page).Single().Items.Count);
                    Assert.Contains(Children<TextBlock>(page),x=>x.Text.Contains("无法核对"));
                    var toolbar=Children<WrapPanel>(page).Single(p=>p.Children.OfType<TextBox>().Any());
                    var controls=Children<Control>(toolbar).Where(x=>x is ComboBox or TextBox or Button).ToArray();
                    Assert.Equal(7,controls.Length);
                    var centers=controls.Select(c=>c.TranslatePoint(new Point(0,c.ActualHeight/2),toolbar).Y).ToArray();
                    Assert.InRange(centers.Max()-centers.Min(),0,1);
                    Click("1 年");
                    Click("交易");
                    Assert.Single(Children<DataGrid>(page).Single().Items.Cast<object>());
                    Children<TextBox>(page).Single().Text="无匹配项";
                    Click("搜索");
                    Assert.Empty(Children<DataGrid>(page).Single().Items);
                    Click("清空");
                    break;
                case "采矿记录":
                    Click("精炼");
                    Click("体积 m³");
                    Click("按星系");
                    Click("明细");
                    Assert.Contains(Children<DataGrid>(page).Single().Columns,c=>Equals(c.Header,"估价 ISK"));
                    break;
                default:
                    Click("年");
                    Click("上一期");
                    Assert.Empty(Children<DataGrid>(page));
                    Click("本期");
                    Assert.Equal(name=="账单"?2:1,Children<DataGrid>(page).Last().Items.Count);
                    break;
            }
            Layout(420);
            page.Present(book with {Results=[]});
            Assert.Empty(Children<DataGrid>(page));
        }
    });

    [Fact]
    public async Task WalletBookFiltersByCurrentReaderAndRequiresCompleteDailyBalances()
    {
        var dir=System.IO.Directory.CreateTempSubdirectory();
        try
        {
            using var s=new EveDealer.Desktop.Services.DesktopServices(dir.FullName);
            var day=new DateTime(2026,12,11,0,0,0,DateTimeKind.Utc);
            var first=new Journal(1,day.AddSeconds(-1),"player_donation",1,100,null,null,"",null,null,null,null);
            var last=first with {id=2,date=day,amount=-100,balance=0};
            Reading[] snapshot=[
                new(new(1,"A",WalletScope),0,[first,last],[],[],[]),
                new(new(2,"B",WalletScope),101,[first,last with {amount=1,balance=101}],[],[],[])];
            foreach(var r in snapshot)s.Db.SaveToken(new(r.Pilot.Id,r.Pilot.Name,WalletScope,"","",0,false));
            Task<PilotLedgerView.Book> Read(long? id)=>PilotLedgerView.LoadBook(s,id,Report.Wallet,default,snapshot,day);
            var all=await Read(null);
            Assert.Equal(4,all.Flows.Length);
            Assert.Equal(200,all.Balances[day.AddDays(-1)]);
            Assert.Equal(101,all.Balances[day]);
            Assert.True(all.Checks[1]!.Matches);
            Assert.Equal(-100,all.Checks[1]!.Net);
            Assert.Equal(1,all.Checks[2]!.Net);
            Assert.Equal(0,(await Read(1)).Balances[day]);
            s.Db.SaveToken(new(2,"B","publicData","","",0,false));
            var after=await Read(null);
            Assert.Equal("A",Assert.Single(after.Results).Pilot.Name);
            Assert.Empty(after.Balances);
            Assert.Empty((await Read(2)).Flows);
        }
        finally {dir.Delete(true);}
    }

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
        return done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
