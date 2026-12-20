using System.IO;
using System.Windows;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;

namespace EveDealer.Desktop;

public partial class App : Application
{
    public DesktopServices Services { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, args) =>
        {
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
            base.OnStartup(e);
            Services = new DesktopServices();
            ApplyTheme(Services.Config.DarkTheme);

            var main = new MainWindow(Services);
            MainWindow = main;

            var verifyIdx = Array.IndexOf(e.Args, "--verify-all-views");
            if (verifyIdx >= 0)
            {
                var logPath = verifyIdx + 1 < e.Args.Length && !e.Args[verifyIdx + 1].StartsWith('-')
                    ? e.Args[verifyIdx + 1]
                    : Path.Combine(AppContext.BaseDirectory, "verify-views.log");
                RunAllViewsVerification(main, logPath);
                return;
            }

            main.Show();
        }
        catch (Exception ex)
        {
            if (e.Args.Contains("--verify-all-views")) Console.Error.WriteLine(ex);
            else MessageBox.Show(ex.Message, "EVE 工具集启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void RunAllViewsVerification(MainWindow main, string logPath)
    {
        string[] routes =
        [
            "home", "方向扫描", "萨沙入侵", "势力战争", "星图与跳跃", "物品", "蓝图计算", "blueprint-library", "instances", "研究模拟", "生产规划",
            "batch", "工业项目", "refining", "planets", "routes", "product-analysis", "利润排行",
            "价格对比", "appraisal", "contracts", "lp-store", "macro-economy", "custom-prices",
            "库存", "locations", "asset-wealth", "overview", "character-profile", "corp-director",
            "maintenance", "设置", "secretary"
        ];

        var lines = new List<string>();
        var originalDark = Services.Config.DarkTheme;
        var exitCode = 0;

        try
        {
            main.ShowInTaskbar = false;
            main.Opacity = 0;
            lines.Add($"VERIFY START {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            lines.Add($"DB_QUICK_CHECK={Services.Db.QuickCheck()}");
            main.Show();

            var samples = Environment.GetEnvironmentVariable("EVE_VERIFY_FIXTURES");
            var visited = new HashSet<object>();
            foreach (var r in routes)
            {
                main.NavigateToImmediate(r);
                main.UpdateLayout();
                if (main.PageHost.Content is null || (!visited.Add(main.PageHost.Content) && r != "appraisal"))
                    throw new InvalidDataException($"页面未切换到 {r}");
                if (main.PageHost.Content is PortalView portal && !string.IsNullOrEmpty(samples))
                {
                    portal.VerifySamples(samples);
                    main.UpdateLayout();
                    lines.Add($"SAMPLE PASS {r}");
                }
                lines.Add($"OK route={r} content={main.PageHost.Content.GetType().Name}");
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
            catch { }
            Shutdown(exitCode);
        }
    }

    public void ApplyTheme(bool dark)
    {
        Services.Config.DarkTheme = dark;
        var uri = new Uri(dark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml", UriKind.Relative);
        Resources.MergedDictionaries.Clear();
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = uri });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Services?.Dispose();
        base.OnExit(e);
    }
}
