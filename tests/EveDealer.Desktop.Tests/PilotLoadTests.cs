using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using EveDealer.Core.Auth;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed partial class DashboardRefreshTests(Xunit.Abstractions.ITestOutputHelper output)
{
    sealed class PilotJobs : IEsiClient
    {
        public readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Active,Peak,Calls;
        public HttpClient RawHttpClient=>throw new NotSupportedException();
        public void Dispose(){}
        public Task<EsiResponse> PostAsync(string path,object payload,Dictionary<string,string>? query=null,
            string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)=>throw new NotSupportedException();

        public async Task<EsiResponse> GetAsync(string path,Dictionary<string,string>? query=null,
            string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        {
            var id=long.Parse(path.Split('/')[2]);
            Assert.Equal($"/characters/{id}/industry/jobs/",path);
            Assert.Equal($"pilot-{id}",bearerToken);
            lock(this){Calls++;Peak=Math.Max(Peak,++Active);}
            try
            {
                Started.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(15),ct);
                await Task.Delay(60,ct);
                var json=$$"""[{"job_id":{{id}},"installer_id":{{id}},"activity_id":1,"runs":1,"status":"active"}]""";
                return new(HttpStatusCode.OK,json,1,null,null,null,null);
            }
            finally {lock(this)Active--;}
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(20)]
    public Task PilotSyncDuringDetachedNavigation(int count)=>RunOnSta(()=>WithDashboard(async (_,s)=>
    {
        using var esi=new PilotJobs();
        var sync=new CharacterSyncService(esi,s.Sso,s.Db,s.Characters);
        var shell=new MainWindow(s){SuppressStartupAutomation=true,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        using var process=Process.GetCurrentProcess();
        try
        {
            shell.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source=new Uri("/EveDealer.Desktop;component/Themes/LightTheme.xaml",UriKind.Relative)
            });
            shell.Show();
            s.ExtendedStore.ReplaceSdeExtendedData([
                new(1,"水","Water",1800,20,20,"""[{"type_id":10,"quantity":3000}]""","[]"),
                new(2,"冷却剂","Coolant",3600,30,5,"""[{"type_id":20,"quantity":40}]""","[]")],[],[]);
            string[] routes=["蓝图计算","refining","planets"];
            foreach(var route in routes){shell.NavigateToImmediate(route);shell.UpdateLayout();}
            var planet=Assert.IsType<PlanetsView>(shell.PageHost.Content);
            var search=Field<TextBox>(planet,"_planSearchBox");
            var grid=Field<DataGrid>(planet,"_planGrid");
            DependencyObject parent=search;
            while(parent is not TabItem)
            {
                if(parent is Expander settings)settings.IsExpanded=true;
                parent=LogicalTreeHelper.GetParent(parent);
            }
            ((TabItem)parent).IsSelected=true;
            shell.UpdateLayout();
            Assert.True(search.IsVisible);
            Assert.False(grid.AutoGenerateColumns);
            Assert.Equal(11,grid.Columns.Count);
            for(int id=1;id<=count;id++)
                s.Db.SaveToken(new(id,$"P{id}","esi-industry.read_character_jobs.v1",TokenProtector.Protect("test"),
                    TokenProtector.Protect($"pilot-{id}"),DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),false));
            s.Esi.SetBackground(true);
            await Task.Delay(300);
            var cpu=process.TotalProcessorTime;
            var timer=Stopwatch.StartNew();
            await Task.Delay(1200);
            process.Refresh();
            output.WriteLine($"pilots={count} idleMs={timer.ElapsedMilliseconds} cpuMs={(process.TotalProcessorTime-cpu).TotalMilliseconds:F1} rssMiB={process.WorkingSet64/1048576} phase=after-open");
            using var cancel=new CancellationTokenSource();
            var aborted=sync.SyncIndustryAsync(s.Extended,null,cancel.Token);
            await esi.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>aborted);
            Assert.Equal(0,esi.Active);
            Assert.Empty(s.Characters.GetIndustryJobs());
            var before=esi.Calls;
            cpu=process.TotalProcessorTime;
            timer.Restart();
            var work=sync.SyncIndustryAsync(s.Extended,null,default);
            await WaitUntil(()=>Volatile.Read(ref esi.Active)>0,"等待角色同步");
            shell.Detach(null,new RoutedEventArgs());
            var floating=Window.GetWindow(search);
            Assert.NotSame(shell,floating);
            s.Esi.SetBackground(false);
            floating.Close();
            Assert.Same(shell,Window.GetWindow(search));
            var syncTime=Stopwatch.StartNew();
            Assert.Equal(11,grid.Columns.Count);
            esi.Resume.SetResult();
            var parts=new List<(string Stage,double Work,double Layout)>();
            int resets=0;
            var pages=new List<double>();
            var filters=new List<double>();
            for(int i=0;i<22;i++)
            {
                if(work.IsCompleted)syncTime.Stop();
                if(i==2){pages.Clear();filters.Clear();}
                var previous=grid.ItemsSource;
                foreach(var route in routes)
                {
                    var watch=Stopwatch.StartNew();
                    shell.NavigateToImmediate(route);
                    var assigned=watch.Elapsed.TotalMilliseconds;
                    shell.UpdateLayout();
                    pages.Add(watch.Elapsed.TotalMilliseconds);
                    if(i>=2)parts.Add((route,assigned,pages[^1]-assigned));
                }
                if(i>=2 && !ReferenceEquals(previous,grid.ItemsSource))resets++;
                var filter=Stopwatch.StartNew();
                search.Text=i%2==0?"Coolant":"无匹配";
                var filtered=filter.Elapsed.TotalMilliseconds;
                shell.UpdateLayout();
                filters.Add(filter.Elapsed.TotalMilliseconds);
                if(i>=2)parts.Add((i%2==0?"show":"empty",filtered,filters[^1]-filtered));
                Assert.Equal(i%2==0?1:0,grid.Items.Count);
                await Task.Yield();
            }
            Assert.Contains($"{count} 个角色",await work.WaitAsync(TimeSpan.FromSeconds(10)));
            process.Refresh();
            syncTime.Stop();
            static double P95(List<double> values)=>values.Order().ElementAt((int)Math.Ceiling(values.Count*.95)-1);
            output.WriteLine($"pilots={count} elapsedMs={timer.ElapsedMilliseconds} cpuMs={(process.TotalProcessorTime-cpu).TotalMilliseconds:F1} rssMiB={process.WorkingSet64/1048576} peakMiB={process.PeakWorkingSet64/1048576} requests={esi.Calls-before} peak={esi.Peak} pageP95={P95(pages):F2} filterP95={P95(filters):F2}");
            output.WriteLine($"syncObservedMs={syncTime.ElapsedMilliseconds} planRebinds={resets}");
            foreach(var group in parts.GroupBy(x=>x.Stage))
                output.WriteLine($"stage={group.Key} workP95={P95(group.Select(x=>x.Work).ToList()):F2} layoutP95={P95(group.Select(x=>x.Layout).ToList()):F2} totalP95={P95(group.Select(x=>x.Work+x.Layout).ToList()):F2}");
            Assert.InRange(esi.Peak,1,3);
            Assert.Equal(0,esi.Active);
            for(int id=1;id<=count;id++)
                Assert.Equal(id,Assert.Single(s.Characters.GetIndustryJobs(id,"character")).JobId);
            Assert.Contains($"复用 {count}",await sync.SyncIndustryAsync(s.Extended,null,default));
            Assert.Equal(count,esi.Calls-before);
            if(count==20)
            {
                await Task.Delay(4000);
                process.Refresh();
                cpu=process.TotalProcessorTime;
                timer.Restart();
                await Task.Delay(1200);
                process.Refresh();
                output.WriteLine($"pilots={count} idleMs={timer.ElapsedMilliseconds} cpuMs={(process.TotalProcessorTime-cpu).TotalMilliseconds:F1} rssMiB={process.WorkingSet64/1048576} phase=after-navigation");
                Assert.Equal(0,esi.Active);
                Assert.Equal(count,esi.Calls-before);
            }
        }
        finally {shell.Close();}
    }));
}
