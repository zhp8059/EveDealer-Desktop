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

    static HttpResponseMessage Good()=>new(HttpStatusCode.OK){Content=new ByteArrayContent(Sample())};

    static byte[] Sample()
    {
        using var input=typeof(BattleView).Assembly.GetManifestResourceStream("Brackets.stargate.png")!;
        using var output=new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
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
    public async Task RateLimitPausesOnlyNetworkAndKeepsLocalImagesAvailable()
    {
        var folder=Directory.CreateTempSubdirectory("portrait-limit-");
        try
        {
            int calls=0;
            using var client=new HttpClient(new Handler((req,ct)=>{
                Assert.Equal(HttpVersion.Version20,req.Version);
                Interlocked.Increment(ref calls);
                var response=new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter=new(TimeSpan.FromSeconds(60));
                return Task.FromResult(response);
            }));
            var cache=new BattleAssets.PublicImages(client);
            Assert.Null(await cache.Get(folder.FullName,1,"characters",true,default));
            Assert.Null(await cache.Get(folder.FullName,2,"characters",true,default));
            File.WriteAllBytes(Path.Combine(folder.FullName,"-3.img"),Sample());
            Assert.NotNull(await cache.Get(folder.FullName,3,"characters",true,default));
            Assert.Equal(1,calls);
        }
        finally{folder.Delete(true);}
    }

    [Fact]
    public Task LocalPortraitBypassesBlockedDownloadsAndRecyclingCancelsOldRow()=>OnSta(()=>
    {
        var folder=Directory.CreateTempSubdirectory("portrait-mixed-");
        try
        {
            var path=folder.CreateSubdirectory("portraits").FullName;
            File.WriteAllBytes(Path.Combine(path,"-42.img"),Sample());
            var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls=0,stopped=0;
            using var client=new HttpClient(new Handler(async (req,ct)=>{
                Interlocked.Increment(ref calls);
                try{await gate.Task.WaitAsync(ct);}
                catch(OperationCanceledException){Interlocked.Increment(ref stopped);throw;}
                return Good();
            }));
            var cache=new BattleAssets.PublicImages(client);
            using var pictures=BattleReportImages.Create(folder.FullName,true,cache:cache);
            var panel=new StackPanel();
            panel.SetValue(BattleThumb.CatalogProperty,pictures);
            BattleThumb Add(long id)
            {
                var t=new BattleThumb{Id=id};
                panel.Children.Add(t);
                t.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                return t;
            }
            int limit=BattleAssets.PublicImages.MaxDownloads;
            var rows=Enumerable.Range(1,limit).Select(i=>Add(i)).ToList();
            WaitUntil(()=>calls==limit);
            var extra=Add(41);
            var disk=Add(42);
            WaitUntil(()=>disk.Source is System.Windows.Media.Imaging.BitmapImage);
            Assert.Equal(limit,calls);
            using var offline=BattleReportImages.Create(folder.FullName,false,cache:cache);
            var copy=new BattleThumb();
            offline.Attach(new(42,false),copy);
            Assert.Same(disk.Source,copy.Source);
            rows[0].Id=42;
            Assert.Same(disk.Source,rows[0].Source);
            WaitUntil(()=>stopped==1 && calls==limit+1);
            gate.SetResult();
            WaitUntil(()=>extra.Source is System.Windows.Media.Imaging.BitmapImage &&
                rows.Skip(1).All(t=>t.Source is System.Windows.Media.Imaging.BitmapImage));
            Assert.Same(disk.Source,rows[0].Source);
        }
        finally{folder.Delete(true);}
    });

    static void WaitUntil(Func<bool> ready,Action? retry=null)
    {
        var frame=new DispatcherFrame();
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(10)};
        var stopwatch=System.Diagnostics.Stopwatch.StartNew();
        timer.Tick+=(_,_)=>{
            if(ready() || stopwatch.Elapsed.TotalSeconds>4)frame.Continue=false;
            else retry?.Invoke();
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        Assert.True(ready());
    }

    [Fact]
    public Task FailedVisibleImageRetriesWithoutRebindingOrReopening()=>OnSta(()=>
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
        WaitUntil(()=>target.Source==image,pictures.Retry);
        Assert.Equal(2,calls);
    });

    static Task OnSta(Action body)
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{
            try
            {
                body();
                done.SetResult();
            }
            catch(Exception ex){done.SetException(ex);}
            finally{Dispatcher.CurrentDispatcher.InvokeShutdown();}
        }){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(16));
    }
}
