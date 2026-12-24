using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Dealer;
using EveDealer.Core.Services;
using Xunit;

namespace Dealer.Workbench.Tests;

public sealed class SystemSuggestionTests
{
    static readonly SystemCatalog Catalog=new([
        new(30000142,"吉他","Jita",0.9){Region="伏尔戈"},
        new(30000240,"4-HWWF","4-HWWF",-0.47){Region="静寂谷"},
        new(30002187,"艾玛","Amarr",1),
        new(345,"6L78-1","6L78-1",-0.6),
        new(346,"相同名称","Zeta",null),
        new(347,"相同名称","Ijita",0.3),
        new(348,"吉他附近","Jitaxy",0.1)
    ]);

    [Fact]
    public void ExactPrefixSubstringAndDuplicateNamesUseUnambiguousLocalValues()
    {
        Assert.Equal(["吉他","吉他附近","347"],Catalog.Find("JiTA").Select(x=>x.Value));
        Assert.Equal("吉他",Catalog.Find("吉")[0].Value);
        Assert.Equal("吉他",Assert.Single(Catalog.Find("3000014")).Value);
        Assert.Equal("6L78-1",Assert.Single(Catalog.Find("6l781")).Value);
        Assert.Equal(2,Catalog.Find("相同").Length);
        Assert.Empty(Catalog.Find("   "));
        Assert.Empty(Catalog.Find("ZZX"));
        Assert.Throws<OperationCanceledException>(()=>Catalog.Find("吉",new CancellationToken(true)));
        var many=new SystemCatalog(Enumerable.Range(1,50).Select(i=>new LogisticsRouteSystem(i,"测试"+i,"Test"+i,0)));
        Assert.Equal(8,many.Find("Test").Length);
    }

    [Theory]
    [InlineData("吉他，  Am ; 6L78-1",6,"Am")]
    [InlineData("吉他、Am；6L78-1",4,"Am")]
    [InlineData("吉他,Am\r\n艾玛",5,"Am")]
    [InlineData("吉他，",3,"")]
    [InlineData("，吉他，",0,"")]
    public void FindsOnlyTheActiveSystem(string text,int caret,string expected)
    {
        var token=SystemSuggestions.Current(text,caret,true);
        Assert.Equal(expected,token.Query);
        Assert.Equal(expected,text.Substring(token.Start,token.Length));
    }

    [Fact]
    public Task KeyboardAcceptancePreservesNeighborsAndMixedSearchEnter()
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>
        {
            try
            {
                var box=new TextBox{Text="吉他，  Am ; 6L78-1",CaretIndex=6};
                var calls=0;
                var chooser=new SystemSuggestions(box,()=>Task.FromResult(Catalog),true,()=>calls++,null);
                var part=SystemSuggestions.Current(box.Text,box.CaretIndex,true);
                chooser.Show(part,Catalog.Find(part.Query));
                Assert.True(chooser.Handle(Key.Escape));
                Assert.Equal("吉他，  Am ; 6L78-1",box.Text);
                chooser.Show(part,Catalog.Find(part.Query));
                Assert.True(chooser.Handle(Key.Tab));
                Assert.Equal("吉他，  艾玛 ; 6L78-1",box.Text);
                Assert.Equal(7,box.CaretIndex);
                Assert.Equal(1,calls);
                box.Text="艾玛，4hww；吉他";
                var route=new SystemSuggestions(box,()=>Task.FromResult(Catalog),true,null,null,includeRegion:true);
                part=SystemSuggestions.Current(box.Text,5,true);
                box.CaretIndex=5;
                var stars=Catalog.Find(part.Query);
                Assert.Equal("4-HWWF · 静寂谷",Assert.Single(stars).Caption);
                route.Show(part,stars);
                Assert.True(route.Handle(Key.Enter));
                Assert.Equal("艾玛，4-HWWF · 静寂谷；吉他",box.Text);
                Assert.Equal(box.Text.IndexOf('；'),box.CaretIndex);
                var query=new TextBox{Text="ji"};
                var mixed=new SystemSuggestions(query,()=>Task.FromResult(Catalog),false,null,null,true);
                part=SystemSuggestions.Current(query.Text,0,false);
                mixed.Show(part,Catalog.Find("ji"));
                Assert.False(mixed.Handle(Key.Enter));
                Assert.Equal("ji",query.Text);
                mixed.Show(part,Catalog.Find("ji"));
                Assert.True(mixed.Handle(Key.Down));
                Assert.True(mixed.Handle(Key.Enter));
                Assert.Equal("吉他",query.Text);
                done.SetResult();
            }
            catch(Exception ex){done.SetException(ex);}
            finally{Dispatcher.CurrentDispatcher.InvokeShutdown();}
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
