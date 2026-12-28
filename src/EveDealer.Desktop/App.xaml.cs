using System.IO;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;

namespace EveDealer.Desktop;

public partial class App : Application
{
    internal static string ReleaseVersion { get; } = typeof(App).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(App).Assembly.GetName().Version?.ToString() ?? "未知";
    public static string VersionLabel { get; } = ReleaseVersion.Replace("-R", " R", StringComparison.Ordinal);

    public DesktopServices Services { get; private set; } = null!;

    private bool loweredPriority;
    private void SetBackgroundPriority(bool background)
    {
        Services?.Esi.SetBackground(background);
        if (background==loweredPriority) return;
        try
        {
            using var process=Process.GetCurrentProcess();
            var current=process.PriorityClass;
            if (background && current==ProcessPriorityClass.Normal)
            {
                process.PriorityClass=ProcessPriorityClass.BelowNormal;
                loweredPriority=true;
            }
            else if (!background)
            {
                if (current==ProcessPriorityClass.BelowNormal) process.PriorityClass=ProcessPriorityClass.Normal;
                loweredPriority=false;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Trace.WriteLine(ex.Message);
        }
    }

    // Do not collect exception messages, arguments, paths or credentials.
    readonly object eventGate = new();
    internal void RecordStage(string stage, Exception? error=null)
    {
        try
        {
            if(Services==null)return;
            var page=Dispatcher.CheckAccess() && MainWindow is MainWindow main?main.PageHost.Content?.GetType().Name:"worker";
            var detail=error==null ? "" : $" {error.GetType().FullName} 0x{error.HResult:X8}";
            lock(eventGate)
            {
                var dir=Directory.CreateDirectory(Path.Combine(Services.Config.DataDirectory,"logs"));
                var file=Path.Combine(dir.FullName,"runtime-events.log");
                if(File.Exists(file) && new FileInfo(file).Length>65536)File.Move(file,file+".previous",true);
                File.AppendAllText(file,$"{DateTimeOffset.UtcNow:O} {VersionLabel} CLR={Environment.Version} pid={Environment.ProcessId} thread={Environment.CurrentManagedThreadId} cpuSample={Thread.GetCurrentProcessorId()} {stage} {page}{detail}{Environment.NewLine}");
            }
        }
        catch(Exception) { /* Keep the original failure. */ }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException+=(_,args)=>{
            if(args.ExceptionObject is Exception ex)RecordStage("unhandled",ex);
        };
        DispatcherUnhandledException += (_, args) =>
        {
            RecordStage("dispatcher",args.Exception);
            if (e.Args.Contains("--verify-all-views"))
            {
                Console.Error.WriteLine(args.Exception);
                args.Handled = true;
                Shutdown(1);
                return;
            }
            MessageBox.Show(args.Exception.Message, "EVE 工具集未处理异常", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        try
        {
            var start = System.Diagnostics.Stopwatch.StartNew(); base.OnStartup(e);
            Activated+=(_,_)=>SetBackgroundPriority(false);
            Deactivated+=(_,_)=>SetBackgroundPriority(true);
            Services = new DesktopServices();
            ApplyTheme(Services.Config.DarkTheme);

            var main = new MainWindow(Services) { SuppressStartupAutomation = e.Args.Length > 0 && e.Args[0]!="--updated" };
            MainWindow = main;

            var verifyIdx = Array.IndexOf(e.Args, "--verify-all-views");
            if (verifyIdx >= 0)
            {
                var logPath = verifyIdx + 1 < e.Args.Length && !e.Args[verifyIdx + 1].StartsWith('-')
                    ? e.Args[verifyIdx + 1]
                    : Path.Combine(AppContext.BaseDirectory, "verify-views.log");
                RunAllViewsVerification(main, logPath, start);
                return;
            }

            main.Show();
            Installer.ConfirmStartup(e.Args);
        }
        catch (Exception ex)
        {
            RecordStage("startup",ex);
            if (e.Args.Contains("--verify-all-views")) Console.Error.WriteLine(ex);
            else MessageBox.Show(ex.Message, "EVE 工具集启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async void RunAllViewsVerification(MainWindow main, string logPath, System.Diagnostics.Stopwatch start)
    {
        string[] routes =
        [
            "home", "定向扫描", "萨沙入侵", "势力战争", "叛乱", "星图与跳跃", "战场复盘", "工业系数", "主权", "物品", "蓝图计算", "blueprint-library", "instances", "研究模拟", "生产规划",
            "batch", "工业项目", "refining", "smelting", "planets", "routes", "product-analysis", "利润排行",
            "价格对比", "appraisal", "contracts", "structure-market", "lp-store", "macro-economy", "custom-prices",
            "库存", "locations", "asset-wealth", "pilot-hub", "overview", "corp-director",
            "maintenance", "设置", "secretary"
        ];

        var skipped=routes.Where(r=>!main.IntelVisible && EveDealer.Desktop.MainWindow.Restricted(r)).ToArray();
        routes=routes.Except(skipped).ToArray();
        var lines = new List<string>();
        var originalDark = Services.Config.DarkTheme;
        var exitCode = 0;

        try
        {
            main.ShowInTaskbar = false;
            main.Opacity = 0;
            lines.Add($"VERIFY START {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            lines.Add($"VERSION={VersionLabel}");
            foreach(var route in skipped)lines.Add($"SKIP route={route} reason=restricted");
            var dbCheck=Services.Db.QuickCheck();
            lines.Add($"DB_QUICK_CHECK={dbCheck}");
            if(dbCheck!="ok")throw new InvalidDataException("数据库快速检查失败");
            lines.Add($"CLR={Environment.Version} logical={Environment.ProcessorCount}");
            lines.Add($"RUNTIME pid={Environment.ProcessId} serverGC={System.Runtime.GCSettings.IsServerGC} " +
                $"tiered={AppContext.GetData("System.Runtime.TieredCompilation")} pgo={AppContext.GetData("System.Runtime.TieredPGO")} " +
                $"heapLimit={AppContext.GetData("System.GC.HeapCount")} adaptation={AppContext.GetData("System.GC.DynamicAdaptationMode")}");
            // Preserve the last attempted step if a native failure prevents the final report.
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logPath))!);
            File.WriteAllLines(logPath, lines);
            void Step(string name) => File.AppendAllText(logPath, $"START {name}{Environment.NewLine}");
            Step("layout");
            main.Show();

            main.UpdateLayout(); lines.Add($"layout={start.Elapsed.TotalMilliseconds:F2} ms {main.ActualWidth}x{main.ActualHeight} dpi={System.Windows.Media.VisualTreeHelper.GetDpi(main).PixelsPerInchX}"); var samples = Environment.GetEnvironmentVariable("EVE_VERIFY_FIXTURES");
            if(main.IntelVisible && Environment.GetCommandLineArgs().Contains("--verify-public"))
            {
                foreach(var key in new[]{"势力战争","叛乱","萨沙入侵"})
                {
                    main.NavigateToImmediate(key);
                    lines.Add(await ((CombatView)main.PageHost.Content).VerifyPublicAsync());
                }
                main.NavigateToImmediate("home");
            }
            Step("inventory and partial snapshots");
            OverviewView.VerifyDetailFilters();
            lines.Add("PASS overview filter / sort / selection");
            PlannerView.VerifyShopping(main);
            lines.Add("PASS inventory distribution / scope / selection");
            lines.Add("PASS known zero / unknown / missing price");
            lines.Add("PASS inventory scope / location / depth / shortfall");
            var visited = new HashSet<object>();
            foreach (var r in routes)
            {
                Step(r == "物品" ? $"{r} thread={Environment.CurrentManagedThreadId} cpuSample={Thread.GetCurrentProcessorId()}" : r);
                var pauseBefore = GC.GetTotalPauseDuration();
                var bytesBefore = GC.GetTotalAllocatedBytes();
                start.Restart(); main.NavigateToImmediate(r);
                if (main.PageHost.Content is CombatView or PortalView && main.StatusText.Text != $"战况情报 · {r}")
                    throw new InvalidDataException($"情报页状态栏不符 {r}");
                if (r == "星图与跳跃") Step(r + " · 首次布局");
                main.UpdateLayout();
                if (main.PageHost.Content is null || (!visited.Add(main.PageHost.Content) && r is not ("appraisal" or "smelting")))
                    throw new InvalidDataException($"页面未切换到 {r}");
                if (main.PageHost.Content is UniverseView universe)
                {
                    var online=Environment.GetCommandLineArgs().Contains("--verify-public");
                    await universe.Load(online);
                    lines.Add($"INTEL {r} {universe.Report}");
                    if(online && universe.Report.StartsWith("刷新失败"))throw new InvalidDataException(universe.Report);
                }
                if (main.PageHost.Content is CombatView combat && !string.IsNullOrEmpty(samples))
                {
                    combat.VerifySamples(samples);
                    main.UpdateLayout();
                    if(r=="势力战争")
                    {
                        main.Detach(null,new RoutedEventArgs());
                        main.NavigateTo("叛乱");
                        main.NavigateTo("萨沙入侵");
                        Window.GetWindow(combat).Close();
                        main.UpdateLayout();
                        combat.CheckState();
                        lines.Add("PASS detach / reattach");
                    }
                    lines.Add($"SAMPLE PASS {r}");
                }
                if (main.PageHost.Content is PortalView portal && !string.IsNullOrEmpty(samples))
                {
                    Step(r + " · 样本验证");
                    portal.VerifySamples(samples, Step);
                    Step(r + " · 样本布局");
                    main.UpdateLayout();
                    lines.Add($"SAMPLE PASS {r}");
                }
                if (r == "星图与跳跃") Step(r + " · 已完成");
                if (routes.SkipWhile(route=>route!="物品").Contains(r))
                {
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
                    main.UpdateLayout();
                    if (main.PageHost.Content is not UserControl { Content: BusinessWorkspace workspace } ||
                        workspace.ActualWidth <= 0 || workspace.ActualHeight <= 0)
                        throw new InvalidDataException($"业务页面布局异常 {r}");
                    if (r == "蓝图计算") lines.Add($"FIRST blueprint ms={start.Elapsed.TotalMilliseconds:F2}");
                    if (r == "routes")
                    {
                        main.VerifyNavigation();
                        workspace.VerifyTable();
                    }
                    if (r is "蓝图计算" or "blueprint-library" or "研究模拟" or "生产规划" or "价格对比" or "macro-economy")
                    {
                        ResultPair? FindPair(DependencyObject node)
                        {
                            if (node is ResultPair pair) return pair;
                            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
                                if (FindPair(System.Windows.Media.VisualTreeHelper.GetChild(node, i)) is { } child) return child;
                            return null;
                        }
                        var results = FindPair(workspace) ?? throw new InvalidDataException($"缺少结果切换 {r}");
                        results.VerifyModes();
                        main.UpdateLayout();
                    }
                }
                var elapsedMs = start.Elapsed.TotalMilliseconds;
                var pauseMs = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;
                var allocated = GC.GetTotalAllocatedBytes() - bytesBefore;
                lines.Add($"OK route={r} ms={elapsedMs:F2} content={main.PageHost.Content.GetType().Name} pauseMs={pauseMs:F2} allocatedBytes={allocated}");
            }

            Step("shared tabs");
            main.NavigateToImmediate("refining");
            var shared = (AppraisalView)main.PageHost.Content;
            shared.SelectTab(1);
            main.Detach(null, new RoutedEventArgs());
            var first = Window.GetWindow(shared);
            if (first == main || shared.SelectedRoute != "appraisal") throw new InvalidDataException("拆窗丢失估价页");
            first.Width = 810;
            first.Height = 610;
            first.UpdateLayout();
            main.NavigateToImmediate("overview");
            var overview = (OverviewView)main.PageHost.Content;
            main.Detach(null, new RoutedEventArgs());
            var second = Window.GetWindow(overview);
            if (first == second || second == main) throw new InvalidDataException("多个浮窗冲突");
            first.WindowState = WindowState.Minimized;
            main.NavigateTo("refining");
            if (first.WindowState == WindowState.Minimized || shared.SelectedRoute != "refining" || Window.GetWindow(shared) != first ||
                main.PageHost.Content == shared) throw new InvalidDataException("精炼页未在原浮窗切换");
            main.NavigateTo("smelting");
            if (shared.SelectedRoute!="smelting" || Window.GetWindow(shared)!=first) throw new InvalidDataException("化矿切换失败");
            main.NavigateTo("appraisal");
            first.Close();
            if (main.PageHost.Content != shared || shared.SelectedRoute != "appraisal")
                throw new InvalidDataException("估价页合回失败");
            main.Detach(null, new RoutedEventArgs());
            var reopened = Window.GetWindow(shared);
            if (Math.Abs(reopened.Width - 810) > 2 || Math.Abs(reopened.Height - 610) > 2)
                throw new InvalidDataException($"浮窗尺寸丢失 {reopened.Width} x {reopened.Height}");
            main.WindowState = WindowState.Minimized;
            if (second.WindowState == WindowState.Minimized || !second.IsVisible)
                throw new InvalidDataException("主窗最小化影响独立浮窗");
            reopened.Close();
            if (main.WindowState == WindowState.Minimized) throw new InvalidDataException("合回未恢复主窗");
            second.Close();
            if (main.PageHost.Content != overview) throw new InvalidDataException("总览合回失败");
            lines.Add("PASS multi-window / shared tabs / remembered size");

            Step("workbench and themes");
            foreach(var r in routes.Take(5).Concat(["refining","planets"]))
            {
                start.Restart();
                main.NavigateTo(r);
                main.UpdateLayout();
                lines.Add($"repeat {r} ms={start.Elapsed.TotalMilliseconds:F2}");
            }
            var bench = new Dealer.Shell { Owner = main, ShowInTaskbar = false, Opacity = 0 };
            bench.Show();
            bench.UpdateLayout();
            if (bench.Content == null || Services.Icons.IndexedCount == 0) throw new InvalidDataException("工作台或图标缺失");
            lines.Add($"OK workbench icons={Services.Icons.IndexedCount}");
            bench.Close();
            ApplyTheme(false);
            main.UpdateLayout();
            lines.Add("OK theme=light");

            ApplyTheme(true);
            main.UpdateLayout();
            lines.Add("OK theme=dark");

            ApplyTheme(originalDark);
            Step("global search first navigation");
            var globalQueries=await main.VerifyFirstGlobalSearchAsync("691");
            if(globalQueries!=1)throw new InvalidDataException($"全局搜索首次导航重复查询：{globalQueries} 次（期望 1 次）");
            lines.Add($"PASS global search first navigation queries={globalQueries}");
            Step("global search while items page is floating");
            var floatingQueries=await main.VerifyFloatingItemsGlobalSearchAsync("691");
            if(floatingQueries!=1)throw new InvalidDataException($"浮动物品全局搜索查询次数：{floatingQueries} 次（期望 1 次）");
            lines.Add($"PASS floating global search queries={floatingQueries}");
            if(Environment.GetCommandLineArgs().Contains("--verify-idle"))
            {
                // Keep runtime warm-up CPU separate from sustained idle after navigating the full app.
                using var process=Process.GetCurrentProcess();
                foreach(var phase in new[]{"after-navigation","later","minimized"})
                {
                    if(phase=="later")await Task.Delay(4000);
                    if(phase=="minimized")
                    {
                        main.WindowState=WindowState.Minimized;
                        await Task.Delay(500);
                    }
                    process.Refresh();
                    var cpu=process.TotalProcessorTime;
                    start.Restart();
                    await Task.Delay(1500);
                    process.Refresh();
                    lines.Add($"IDLE phase={phase} elapsedMs={start.ElapsedMilliseconds} cpuMs={(process.TotalProcessorTime-cpu).TotalMilliseconds:F1} rssMiB={process.WorkingSet64/1048576}");
                }
            }
            lines.Add($"VERIFY PASS total={routes.Length}");
        }
        catch (Exception ex)
        {
            exitCode = 1;
            lines.Add($"VERIFY FAIL {ex}");
        }
        finally
        {
            Services.Config.DarkTheme = originalDark;
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(logPath));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllLines(logPath, lines);
            }
            catch(Exception ex)
            {
                exitCode=1;
                RecordStage("verify-log",ex);
            }
            Shutdown(exitCode);
        }
    }

    sealed class RowHeightOrigin(double height) { public double Height { get; }=height; }
    readonly ConditionalWeakTable<DataGrid,RowHeightOrigin> _rowHeightOrigins=new();

    void ApplyDensityToGrid(DataGrid grid)
    {
        if(!_rowHeightOrigins.TryGetValue(grid,out var origin))
        {
            double baseline=double.IsNaN(grid.RowHeight)||grid.RowHeight<=0?28:grid.RowHeight;
            origin=new RowHeightOrigin(baseline);
            _rowHeightOrigins.Add(grid,origin);
        }
        grid.RowHeight=Services.Config.CompactRows?Math.Max(20,origin.Height-6):origin.Height;
    }

    public void ApplyRowDensity(bool compact)
    {
        Services.Config.CompactRows=compact;
        foreach(Window window in Windows)
        {
            void Walk(DependencyObject node)
            {
                if(node is DataGrid grid)ApplyDensityToGrid(grid);
                int count=System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
                for(int i=0;i<count;i++)Walk(System.Windows.Media.VisualTreeHelper.GetChild(node,i));
            }
            Walk(window);
        }
    }

    private Style? _alignedDefault;
    private void ConfigureTable(object sender,RoutedEventArgs e)
    {
        if(sender is not DataGrid grid)return;
        ApplyDensityToGrid(grid);
        {
            void Align(DataGridColumn col)
            {
                if (col is not DataGridTextColumn text) return;
                bool standard = text.ElementStyle == DataGridTextColumn.DefaultElementStyle;
                if (standard && _alignedDefault != null)
                {
                    text.ElementStyle = _alignedDefault;
                    return;
                }
                if (text.ElementStyle?.Setters.OfType<Setter>().Any(s=>s.Property==FrameworkElement.VerticalAlignmentProperty && Equals(s.Value,VerticalAlignment.Center))==true &&
                    text.ElementStyle.Setters.OfType<Setter>().Any(s=>s.Property==TextBlock.TextAlignmentProperty && Equals(s.Value,TextAlignment.Center))==true) return;
                var style=new Style(typeof(TextBlock),text.ElementStyle);
                style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,TextAlignment.Center));
                style.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Stretch));
                style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center));
                style.Setters.Add(new Setter(FrameworkElement.MarginProperty,new Thickness(0)));
                style.Setters.Add(new Setter(TextBlock.PaddingProperty,new Thickness(4,1,4,1)));
                style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis));
                if (text.ElementStyle?.Setters.OfType<Setter>().Any(s=>s.Property==FrameworkElement.ToolTipProperty)!=true)
                    style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty,new System.Windows.Data.Binding("Text"){RelativeSource=System.Windows.Data.RelativeSource.Self}));
                if (standard) _alignedDefault = style;
                text.ElementStyle=style;
            }
            foreach(var col in grid.Columns) Align(col);
            grid.Columns.CollectionChanged -= AlignAdded;
            grid.Columns.CollectionChanged += AlignAdded;
            void AlignAdded(object? sender,System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
            {
                if (args.NewItems!=null) foreach(DataGridColumn col in args.NewItems) Align(col);
            }
        }
        for(DependencyObject? parent=grid;parent!=null;parent=System.Windows.Media.VisualTreeHelper.GetParent(parent))
            if(parent is BusinessWorkspace workspace){workspace.Observe(grid);break;}
        if(grid.ContextMenu!=null || !grid.IsReadOnly ||
            Window.GetWindow(grid) is not EveDealer.Desktop.MainWindow && Window.GetWindow(grid)?.Tag is not EveDealer.Desktop.MainWindow)return;
        grid.ContextMenu = TableMenu(grid);
    }

    internal static ContextMenu TableMenu(DataGrid grid)
    {
        var menu = new ContextMenu();
        menu.Opened += Populate;
        return menu;

        void Populate(object sender, RoutedEventArgs args)
        {
            menu.Opened -= Populate;
            PopulateTableMenu(grid, menu);
        }
    }

    private static void PopulateTableMenu(DataGrid grid, ContextMenu menu)
    {
        var widths=new Dictionary<string,DataGridLength>();
        if(grid.ClipboardCopyMode!=DataGridClipboardCopyMode.None)
            menu.Items.Add(new MenuItem{Header="复制选中内容",Command=ApplicationCommands.Copy,CommandTarget=grid,InputGestureText="Ctrl+C"});
        void Add(string title,Action action)
        {
            var item=new MenuItem{Header=title};
            item.Click+=(_,_)=>action();
            menu.Items.Add(item);
        }
        Add("定位到选中行",()=>{if(grid.SelectedItem!=null)grid.ScrollIntoView(grid.SelectedItem);});
        Add("按内容调整列宽",()=>{foreach(var column in grid.Columns)
            {
                if(column.Header!=null)widths.TryAdd(column.Header.ToString()!,column.Width);
                column.Width=DataGridLength.Auto;
            }});
        Add("恢复列宽",()=>{foreach(var column in grid.Columns)
            if(column.Header!=null && widths.TryGetValue(column.Header.ToString()!,out var width))column.Width=width;});
    }

    public void ApplyTheme(bool dark)
    {
        Services.Config.DarkTheme = dark;
        var uri = new Uri($"/EveDealer.Desktop;component/Themes/{(dark ? "Dark" : "Light")}Theme.xaml", UriKind.Relative);
        Resources.MergedDictionaries.Clear();
        var theme = new ResourceDictionary { Source = uri };
        // A class handler alone does not request WPF Loaded notifications on every table.
        var gridStyle = new Style(typeof(DataGrid), (Style)theme[typeof(DataGrid)]);
        gridStyle.Setters.Add(new EventSetter(FrameworkElement.LoadedEvent, new RoutedEventHandler(ConfigureTable)));
        theme[typeof(DataGrid)] = gridStyle;
        Resources.MergedDictionaries.Add(theme);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Services?.Dispose();
        base.OnExit(e);
    }
}
