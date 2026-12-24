using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class BattleImageRecoveryTests
{
    sealed class Handler(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> send):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)=>send(req,ct);
    }

    static HttpResponseMessage Good()
    {
        using var input=typeof(BattleView).Assembly.GetManifestResourceStream("Brackets.stargate.png")!;
        using var output=new MemoryStream();
        input.CopyTo(output);
        return new(HttpStatusCode.OK){Content=new ByteArrayContent(output.ToArray())};
    }

    [Fact]
    public async Task RepeatedVisibleProfilesShareOneAnonymousRequestButCancelIndependently()
    {
        var folder=Directory.CreateTempSubdirectory("portraits-");
        try
        {
            var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls=0;
            using var client=new HttpClient(new Handler(async (req,ct)=>{
                Assert.Equal("https://images.evetech.net/characters/1/portrait?size=64",req.RequestUri!.AbsoluteUri);
                Assert.Null(req.Headers.Authorization);
                Assert.False(req.Headers.Contains("Cookie"));
                Interlocked.Increment(ref calls);
                await gate.Task.WaitAsync(ct);
                return Good();
            }));
            var cache=new BattleAssets.PublicImages(client);
            using var cancel=new CancellationTokenSource();
            var first=cache.Get(folder.FullName,1,"characters",true,cancel.Token);
            var second=cache.Get(folder.FullName,1,"characters",true,default);
            Assert.Null(await cache.Get(folder.FullName,1,"characters",false,default));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>first);
            gate.SetResult();
            var image=await second;
            Assert.True(image?.IsFrozen);
            Assert.Same(image,await cache.Get(folder.FullName,1,"characters",false,default));
            Assert.NotNull(await new BattleAssets.PublicImages(client).Get(folder.FullName,1,"characters",false,default));
            Assert.Equal(1,calls);
        }
        finally{folder.Delete(true);}
    }

    [Fact]
    public async Task CorruptCacheAndTransientFailureAreRecoverableAndCannotChangeHost()
    {
        var folder=Directory.CreateTempSubdirectory("ships-");
        try
        {
            int calls=0;
            using var client=new HttpClient(new Handler((req,ct)=>{
                Assert.Equal("https://images.evetech.net/types/587/render?size=64",req.RequestUri!.AbsoluteUri);
                return Task.FromResult(++calls==1?new HttpResponseMessage(HttpStatusCode.BadGateway):Good());
            }));
            var cache=new BattleAssets.PublicImages(client);
            File.WriteAllText(Path.Combine(folder.FullName,"587.img"),"damaged");
            Task<System.Windows.Media.Imaging.BitmapImage?> Read(bool online)=>cache.Get(folder.FullName,587,"types",online,default);
            Assert.Null(await cache.Get(folder.FullName,1,"../other",true,default));
            Assert.Null(await cache.Get(folder.FullName,0,"types",true,default));
            Assert.Null(await Read(false));
            Assert.Null(await Read(true));
            Assert.NotNull(await Read(true));
            Assert.Equal(2,calls);
            Assert.Single(folder.GetFiles());
        }
        finally{folder.Delete(true);}
    }

    [Fact]
    public Task FailedVisibleImageRetriesWithoutRebindingOrReopening()
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{
            try
            {
                var image=new DrawingImage();
                image.Freeze();
                int calls=0;
                using var pictures=new BattleReportImages((key,ct)=>Task.FromResult<ImageSource?>(Interlocked.Increment(ref calls)==1?null:image));
                var panel=new StackPanel();
                var target=new BattleThumb{Id=1};
                panel.SetValue(BattleThumb.CatalogProperty,pictures);
                panel.Children.Add(target);
                target.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                var frame=new DispatcherFrame();
                var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(15)};
                var stopwatch=System.Diagnostics.Stopwatch.StartNew();
                timer.Tick+=(_,_)=>{
                    if(target.Source==image || stopwatch.Elapsed.TotalSeconds>3)frame.Continue=false;
                    else pictures.Retry();
                };
                timer.Start();
                Dispatcher.PushFrame(frame);
                timer.Stop();
                Assert.Same(image,target.Source);
                Assert.Equal(2,calls);
                done.SetResult();
            }
            catch(Exception ex){done.SetException(ex);}
            finally{Dispatcher.CurrentDispatcher.InvokeShutdown();}
        }){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(8));
    }
}
