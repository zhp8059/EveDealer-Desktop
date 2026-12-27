using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using EveDealer.Core.Configuration;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using Microsoft.Win32;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 1:1 复刻原版 desktop/dealer_ui/maintenance.py（备份与维护）：
/// 仅负责数据库备份/恢复列表、目录打开、清理过期 HTTP 缓存、发布页、偏好导入导出与缓存状态；
/// SDE 与参数配置严格留在「设置」页。
/// </summary>
public sealed class MaintenanceView : UserControl
{


    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;
    private readonly string _backupDir;
    private readonly string _httpCacheDir;
    private readonly DataGrid _table = new();
    private readonly TextBlock _statsLabel = new() { Margin = new Thickness(0, 8, 0, 8) };

    public sealed record BackupRow(string FileName, string Reason, string SizeMb);

    public MaintenanceView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        _backupDir = Path.Combine(_services.Config.DataDirectory, "backups");
        _httpCacheDir = Path.Combine(_services.Config.DataDirectory, "cache");
        Directory.CreateDirectory(_backupDir);

        _statsLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var layout = new Grid { Margin = new Thickness(4) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });


        var desc = new TextBlock
        {
            Text = "升级、更新已有 SDE 和恢复前自动创建备份。备份含角色数据，仅供本机保管，切勿上传。\n不含程序配置与本机密钥。恢复前请关闭其他运行实例，恢复后可能需要重新授权。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 0, 0, 8)
        };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(desc, 1);
        layout.Children.Add(desc);

        // 顶部原有 5 按钮 + 本地只读对账入口
        var bar1 = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        bar1.Children.Add(Btn("立即备份", CreateBackupAsync, primary: true));
        var legacy = new WrapPanel();
        legacy.Children.Add(Btn("只读对账（与工作台个人库）", ShowReconciliationAsync));
        legacy.Children.Add(Btn("导入旧工作台公开行情", ImportLegacyPublicMarketAsync));
        legacy.Children.Add(Btn("旧工作台（兼容维护）", () => { _host.OpenLegacyWorkbench(); return Task.CompletedTask; }));
        legacy.Children.Add(Btn("导入旧路线收藏", ImportLegacyRoutePresetsAsync));
        legacy.Children.Add(Btn("备份旧工作台个人库", BackupLegacyPrivateDatabaseAsync));
        legacy.Children.Add(Btn("导入旧工作台参考价", ImportLegacyPricesAsync));
        legacy.Children.Add(Btn("导入人工技能档（试排）", ImportLegacySkillProfilesAsync));
        legacy.Children.Add(Btn("清除主程序人工技能档", DisableManualSkillProfiles));
        legacy.Children.Add(Btn("恢复人工技能档备份", RestoreManualSkillProfilesAsync));
        bar1.Children.Add(Btn("刷新列表", () => { RefreshList(); return Task.CompletedTask; }));
        bar1.Children.Add(Btn("打开目录", () =>
        {
            Directory.CreateDirectory(_backupDir);
            Process.Start(new ProcessStartInfo(_backupDir) { UseShellExecute = true });
            return Task.CompletedTask;
        }));
        bar1.Children.Add(Btn("下次启动恢复", () => { ScheduleRestore(); return Task.CompletedTask; }));
        bar1.Children.Add(Btn("取消恢复", () => { CancelRestore(); return Task.CompletedTask; }));
        Grid.SetRow(bar1, 2);
        layout.Children.Add(bar1);

        // 3 列表格（备份文件 / 原因 / 大小 MB，右对齐）
        var rightAlignStyle = new Style(typeof(TextBlock));
        rightAlignStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        rightAlignStyle.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right));

        _table.Columns.Add(new DataGridTextColumn { Header = "备份文件", Binding = new Binding(nameof(BackupRow.FileName)), Width = 360 });
        _table.Columns.Add(new DataGridTextColumn { Header = "原因", Binding = new Binding(nameof(BackupRow.Reason)), Width = 150 });
        _table.Columns.Add(new DataGridTextColumn
        {
            Header = "大小 MB",
            Binding = new Binding(nameof(BackupRow.SizeMb)),
            Width = 100,
            ElementStyle = rightAlignStyle
        });
        Grid.SetRow(_table, 3);
        layout.Children.Add(_table);

        Grid.SetRow(_statsLabel, 4);
        layout.Children.Add(_statsLabel);

        // 底部 4 按钮（顺序与文案 1:1 对齐 maintenance.py，共 9 个按钮）
        var bar2 = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        bar2.Children.Add(Btn("清理过期 HTTP 缓存", CleanExpiredHttpCacheAsync));
        bar2.Children.Add(Btn($"查看发布页 · 当前 {App.VersionLabel}", () =>
        {
            Process.Start(new ProcessStartInfo("https://github.com/zhp8059/eve-dealer-local/releases") { UseShellExecute = true });
            return Task.CompletedTask;
        }));
        bar2.Children.Add(Btn("导出本地偏好", () => { ExportPrefs(); return Task.CompletedTask; }));
        bar2.Children.Add(Btn("导入本地偏好", () => { ImportPrefs(); return Task.CompletedTask; }));
        Grid.SetRow(bar2, 5);
        layout.Children.Add(bar2);

        BusinessWorkspace.Band(layout, desc, bar1);
        var migration = new Expander { IsExpanded = false, Header = "旧工作台迁移与人工技能档", Content = legacy };
        Grid.SetRow(migration, 2);
        layout.Children.Add(migration);
        Content = layout;
        RefreshList();
    }

    public void RefreshList()
    {
        Directory.CreateDirectory(_backupDir);
        var files = new DirectoryInfo(_backupDir).GetFiles("*.db").OrderByDescending(f => f.Name).ToList();
        var rows = files.Select(f =>
        {
            var stem = Path.GetFileNameWithoutExtension(f.Name);
            var reason = stem.EndsWith("upgrade", StringComparison.OrdinalIgnoreCase) ? "升级前"
                : stem.EndsWith("before-restore", StringComparison.OrdinalIgnoreCase) ? "恢复前"
                : stem.EndsWith("manual", StringComparison.OrdinalIgnoreCase) ? "手动"
                : stem.EndsWith("sde", StringComparison.OrdinalIgnoreCase) ? "SDE 更新前"
                : stem.EndsWith("before-legacy-price-import", StringComparison.OrdinalIgnoreCase) ? "旧参考价导入前"
                : stem.EndsWith("before-legacy-market-import", StringComparison.OrdinalIgnoreCase) ? "旧行情导入前"
                : stem.StartsWith(LegacyDataBackupService.BackupPrefix, StringComparison.OrdinalIgnoreCase) ? "旧工作台备份"
                : "其他";
            return new BackupRow(f.Name, reason, (f.Length / 1048576.0).ToString("F2"));
        }).ToList();
        _table.ItemsSource = rows;

        var (cacheEntries, cacheBytes) = ReadHttpCacheStats();
        var pendingPath = Path.Combine(_backupDir, "pending.txt");
        var pendingText = File.Exists(pendingPath)
            ? "等待恢复 " + File.ReadAllText(pendingPath).Trim()
            : "未安排恢复";
        _statsLabel.Text = $"{_services.RestoreStatus}  HTTP 缓存 {cacheEntries} 条 · {cacheBytes / 1048576.0:F1} MB    {pendingText}";
    }

    private (int Entries, long Bytes) ReadHttpCacheStats()
    {
        if (!Directory.Exists(_httpCacheDir))
            return (0, 0);
        try
        {
            var files = new DirectoryInfo(_httpCacheDir).GetFiles("*", SearchOption.AllDirectories);
            long total = 0;
            foreach (var f in files) total += f.Length;
            return (files.Length, total);
        }
        catch
        {
            return (0, 0);
        }
    }

    private sealed record ReconciliationDisplayRow(string 模块, long 角色, long 记录ID, string 结论, string 主库快照, string 工作台快照, string 差异或限制);
    private sealed record ReconciliationCoverageRow(string 模块, long 角色, string 主库覆盖, string 主库时间, int 主库条数, string 工作台覆盖, string 工作台时间, int 工作台条数);

    private static string SnapshotTime(long? stamp) => stamp is > 0
        ? DateTimeOffset.FromUnixTimeSeconds(stamp.Value).LocalDateTime.ToString("MM-dd HH:mm:ss")
        : "—";

    private async Task ShowReconciliationAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择工作台 personal.db（只读核对，不会写入或迁移）",
            Filter = "工作台个人快照库|personal.db;*.db;*.sqlite;*.sqlite3|SQLite|*.db;*.sqlite;*.sqlite3"
        };
        var workbenchData = Path.Combine(AppContext.BaseDirectory, "data", "csharp");
        if (Directory.Exists(workbenchData)) dlg.InitialDirectory = workbenchData;
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            _statsLabel.Text = "正在只读核对主库与工作台个人库，不写入、不迁移…";
            var report = await Task.Run(() => Dealer.PersonalReconciliation.Compare(_services.Config.DbPath, dlg.FileName));
            ShowReconciliation(report);
            _statsLabel.Text = $"只读对账完成 · {report.Rows.Count} 条记录 · {report.Coverage.Count} 项角色×模块覆盖；未修改任一数据库。";
        }
        catch (Exception ex)
        {
            _statsLabel.Text = "只读对账未完成：" + ex.Message;
            MessageBox.Show(ex.Message, "只读对账未完成（原库未修改）", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ShowReconciliation(Dealer.ReconciliationReport report)
    {
        var window = new Window
        {
            Title = "只读对账预览 · 主库 ↔ 工作台 personal.db · 不迁移",
            Width = Math.Min(1280, SystemParameters.WorkArea.Width), Height = Math.Min(820, SystemParameters.WorkArea.Height),
            MinWidth = 760, MinHeight = 520, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        if (Window.GetWindow(this) is { } owner) window.Owner = owner;
        window.SetResourceReference(Window.BackgroundProperty, "AppBgBrush");
        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 2, 2, 8) };
        foreach (var s in report.Summaries)
            summary.Text += $"{s.Module}：一致 {s.Same} · 共同字段一致但有限制 {s.SameWithLimitations} · 有差异 {s.Different} · 仅主库 {s.OnlyMain} · 仅工作台 {s.OnlyWorkbench}\n";
        summary.Text += $"主库：{report.MainPath}\n工作台：{report.WorkbenchPath}";
        root.Children.Add(summary);

        var tabs = new TabControl { Margin = new Thickness(0, 0, 0, 8) };
        var rows = new DataGrid
        {
            IsReadOnly = true, AutoGenerateColumns = true, CanUserAddRows = false, CanUserDeleteRows = false,
            SelectionUnit = DataGridSelectionUnit.FullRow, RowHeight = 28,
            ItemsSource = report.Rows.Select(x => new ReconciliationDisplayRow(x.Module, x.Pilot, x.RecordId,
                Dealer.ReconciliationReport.ChangeLabel(x.Change), x.MainValue, x.WorkbenchValue, x.Detail)).ToList()
        };
        var coverage = new DataGrid
        {
            IsReadOnly = true, AutoGenerateColumns = true, CanUserAddRows = false, CanUserDeleteRows = false,
            SelectionUnit = DataGridSelectionUnit.FullRow, RowHeight = 28,
            ItemsSource = report.Coverage.Select(x => new ReconciliationCoverageRow(x.Module, x.Pilot,
                Dealer.ReconciliationReport.CoverageLabel(x.Main), SnapshotTime(x.MainStamp), x.MainRecords,
                Dealer.ReconciliationReport.CoverageLabel(x.Workbench), SnapshotTime(x.WorkbenchStamp), x.WorkbenchRecords)).ToList()
        };
        tabs.Items.Add(new TabItem { Header = $"逐记录对照（{report.Rows.Count}）", Content = rows });
        tabs.Items.Add(new TabItem { Header = $"角色×模块覆盖（{report.Coverage.Count}）", Content = coverage });
        Grid.SetRow(tabs, 1);
        root.Children.Add(tabs);

        var notes = new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
            Background = Brushes.Transparent, MaxHeight = 125, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = string.Join("\n", report.Notes.Select(x => "• " + x)) + "\n• 结论为只读预览，不含迁移、合并、覆盖或自动修复按钮。"
        };
        notes.SetResourceReference(TextBox.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(notes, 2);
        root.Children.Add(notes);
        window.Content = root;
        window.ShowDialog();
    }

    private async Task RestoreManualSkillProfilesAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择主程序人工技能档备份 JSON",
            InitialDirectory = _backupDir,
            Filter = "人工技能档备份 (manual-skill-profiles-*.json)|manual-skill-profiles-*.json|JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        string source = dialog.FileName;
        string destination = Path.Combine(_services.Config.DataDirectory, "manual-skill-profiles.json");
        string? previous = null; string? error = null;
        await _host.RunTaskAsync("恢复人工技能档备份", async (p, ct) =>
        {
            p.Report(("校验备份并先保存当前主档，再原子恢复人工技能等级…", 40));
            try { previous = await Task.Run(() => ManualSkillProfiles.Restore(source, destination, _backupDir), ct); }
            catch (Exception ex) { error = ex.Message; }
            p.Report((error is null ? "人工技能档备份恢复完成。" : "未能恢复人工技能档备份。", 100));
        });
        MessageBox.Show(error is null
            ? $"已从所选备份恢复主程序人工技能档；后续制造试排将使用恢复后的角色等级。\n恢复前主档备份：{previous ?? "无（此前无主档）"}\n旧工作台数据库/技能档和凭证未修改。"
            : "未能恢复人工技能档备份：" + error + "\n原主档保持不变。",
            "恢复人工技能档备份", MessageBoxButton.OK, error is null ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private Task DisableManualSkillProfiles()
    {
        string path = Path.Combine(_services.Config.DataDirectory, "manual-skill-profiles.json");
        try
        {
            string? backup = ManualSkillProfiles.Disable(path, _backupDir);
            MessageBox.Show(
                backup is null ? "主程序当前没有人工技能档；制造试排继续仅使用主库 ESI 有效技能。" :
                $"已备份并移除主程序人工技能档；后续多角色制造试排将恢复仅使用主库 ESI 有效技能。\n备份：{backup}\n旧工作台数据库、旧技能档与凭证均未修改。",
                "主程序人工技能档", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show("未能清除人工技能档：" + ex.Message, "主程序人工技能档", MessageBoxButton.OK, MessageBoxImage.Warning); }
        return Task.CompletedTask;
    }

    private async Task ImportLegacySkillProfilesAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择旧工作台 SQLite 库以只读提取人工技能等级（不含令牌/资产）",
            Filter = "SQLite 数据库 (*.db;*.sqlite;*.sqlite3)|*.db;*.sqlite;*.sqlite3|所有文件 (*.*)|*.*",
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        string source = dialog.FileName;
        string destination = Path.Combine(_services.Config.DataDirectory, "manual-skill-profiles.json");
        LegacyManualSkillImportReport? report = null;
        await _host.RunTaskAsync("导入人工技能档（仅试排）", async (p, ct) =>
        {
            p.Report(("只读提取旧 character_profiles 的人工等级与自动合并开关；原主档先备份…", 35));
            report = await Task.Run(() => ManualSkillProfiles.ImportLegacy(source, destination, _backupDir), ct);
            p.Report(($"导入完成：{report.Profiles} 个角色，{report.ManualLevels} 条人工等级。", 100));
        });
        if (report is null) return;
        if (File.Exists(report.BackupPath ?? "")) RefreshList();
        MessageBox.Show(
            $"已写入主程序独立人工技能档：{report.Profiles} 个角色，{report.ManualLevels} 条人工等级；其中 {report.ManualOnlyProfiles} 个角色设为仅用人工等级，其余与主库 ESI 有效技能合并。\n" +
            $"原主档备份：{report.BackupPath ?? "无旧主档或旧库无角色档，未写入"}\n\n仅用于多角色制造试排的工时/技能/槽位估算，不修改真实角色技能、不用于授权/财富/生产实际结果；人工等级可能过期。旧库只读，未复制令牌、钱包或资产到主库。",
            "人工技能档导入结果", MessageBoxButton.OK, report.Profiles > 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async Task ImportLegacyPricesAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择旧工作台全服平均价 prices.json（主库先备份）",
            Filter = "旧参考价缓存 (prices.json)|prices.json|JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        string source = dialog.FileName;
        LegacyPriceImportReport? report = null;
        await _host.RunTaskAsync("导入旧工作台参考价", async (p, ct) =>
        {
            p.Report(("校验旧全服平均价；主库需更新时先备份再单事务替换，保留源采集时间…", 35));
            report = await Task.Run(() => LegacyPriceImporter.Import(source, _services.Db, _backupDir), ct);
            p.Report((report.Status, 100));
        });
        if (report is null) return;
        RefreshList();
        MessageBox.Show($"{report.Status}\n\n主库快照时间（Unix）：{(report.Imported ? report.SourceFetchedUnix.ToString() : "未改变")}\n备份：{report.BackupPath ?? "未写入，无需备份"}\n\n旧文件只读未改。仅导入全服平均价；没有官方调整价/枢纽订单/历史时不会伪造；若主库有更新快照则拒绝倒退。",
            "旧工作台参考价导入结果", MessageBoxButton.OK, report.Imported ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async Task BackupLegacyPrivateDatabaseAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择旧工作台 SQLite 数据库进行只读完整备份（例如 personal.db）",
            Filter = "SQLite 数据库 (*.db;*.sqlite;*.sqlite3)|*.db;*.sqlite;*.sqlite3|所有文件 (*.*)|*.*",
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        string source = dialog.FileName;
        LegacyDataBackupResult? result = null;
        await _host.RunTaskAsync("备份旧工作台数据库", async (p, ct) =>
        {
            p.Report(("以只读SQLite在线备份到主程序本地备份目录，并校验新副本完整性；不导入、不上传…", 35));
            result = await Task.Run(() => LegacyDataBackupService.BackupSqlite(source, _backupDir), ct);
            p.Report(("旧工作台数据库备份副本已生成并通过完整性检查。", 100));
        });
        if (result is null) return;
        RefreshList();
        MessageBox.Show(
            $"旧库原文件未修改；已生成独立备份副本：\n{result.BackupPath}\n大小 {result.Bytes / 1048576.0:F2} MB，列表原因显示“旧工作台备份”。\n\n副本可能包含旧账户/令牌/资产等私人信息，仅保存在本机，切勿上传。本操作只做保留/备份，不把旧私人数据或令牌导入主库。",
            "旧工作台数据库备份完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task ImportLegacyRoutePresetsAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择旧工作台常用路线 routes.json（只读合并）",
            Filter = "旧路线收藏 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        string source = dialog.FileName;
        string destination = Path.Combine(_services.Config.DataDirectory, "logistics-routes.json");
        LegacyRoutePresetImportReport? report = null;
        await _host.RunTaskAsync("导入旧路线收藏", async (p, ct) =>
        {
            p.Report(("校验两边路线收藏；主收藏需新增时先备份再原子合并…", 40));
            report = await Task.Run(() => LegacyRoutePresetImporter.Import(source, destination, _backupDir), ct);
            p.Report(($"导入完成：新增 {report.Added} 条，重复 {report.AlreadyPresent} 条，主收藏共 {report.Total} 条。", 100));
        });
        if (report is null) return;
        MessageBox.Show(
            $"新增 {report.Added} 条，已有/源内重复未重复添加 {report.AlreadyPresent} 条；主程序收藏现有 {report.Total} 条。\n" +
            $"旧源文件保持只读，未修改。\n原主收藏备份：{report.BackupPath ?? "未新增，无需备份/写入"}",
            "旧路线收藏导入结果", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task ImportLegacyPublicMarketAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择旧工作台公开行情缓存 stations.db（只读盘点）",
            Filter = "旧公开行情缓存 (*.db;*.sqlite;*.sqlite3)|*.db;*.sqlite;*.sqlite3|所有文件 (*.*)|*.*",
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        string source = dialog.FileName;
        LegacyMarketInventory? inventory = null;
        await _host.RunTaskAsync("只读盘点旧公开行情", async (p, ct) =>
        {
            p.Report(("仅以只读方式识别公开行情表，不读取私人数据…", 30));
            inventory = await Task.Run(() => LegacyMarketInventoryReader.Read(source), ct);
            p.Report(($"盘点完成：识别 {inventory.Hubs.Count} 个枢纽快照。", 100));
        });
        if (inventory is null) return;
        var previewWindow = new Window
        {
            Title = "旧公开行情导入预览 · 选择要承接的枢纽",
            Width = 650, Height = 480, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this)
        };
        var previewPanel = new DockPanel { Margin = new Thickness(14) };
        var explanation = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
            Text = $"只读来源：{source}\n勾选要导入的枢纽。若主库较新，或两边时间、页数和订单数相同，则跳过。写入前先备份整个本地主库，再在单事务内只替换所选枢纽的公开订单与同步头；保留旧源时间戳。\n" +
                   "不导入成交历史/全服参考价，不修改旧库或私人数据。备份含主库授权与个人数据，仅保存在本机。请先停止旧工作台同步。"
        };
        DockPanel.SetDock(explanation, Dock.Top);
        previewPanel.Children.Add(explanation);
        var previewButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var accept = new Button { Content = "备份并导入所选枢纽", Padding = new Thickness(10, 4, 10, 4) };
        accept.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        var cancel = new Button { Content = "取消", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 0, 0, 0) };
        previewButtons.Children.Add(accept); previewButtons.Children.Add(cancel);
        DockPanel.SetDock(previewButtons, Dock.Bottom);
        previewPanel.Children.Add(previewButtons);
        var hubChoices = new StackPanel();
        var selectedBoxes = new List<(int Region, CheckBox Box)>();
        foreach (var hub in inventory.Hubs)
        {
            bool eligible = hub.State is LegacyMarketSnapshotState.Fresh or LegacyMarketSnapshotState.Expired;
            var box = new CheckBox
            {
                IsChecked = eligible, IsEnabled = eligible, Margin = new Thickness(0, 0, 0, 6),
                Content = $"{hub.Name} #{hub.RegionId} · {hub.StateLabel} · 订单 {hub.ActualOrders:N0}/{hub.RecordedOrders:N0} · 历史种类 {hub.HistoryTypes:N0}"
            };
            selectedBoxes.Add((hub.RegionId, box));
            hubChoices.Children.Add(box);
        }
        if (selectedBoxes.Count == 0) hubChoices.Children.Add(new TextBlock { Text = "旧库中没有可供选择的枢纽快照。" });
        previewPanel.Children.Add(new ScrollViewer { Content = hubChoices, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        previewWindow.Content = previewPanel;
        bool accepted = false;
        accept.Click += (_, _) =>
        {
            if (!selectedBoxes.Any(x => x.Box.IsChecked == true))
            {
                MessageBox.Show("请至少勾选一个有效或已过期且状态完整的枢纽；没有选择时不会写入或备份。", "旧公开行情导入", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            accepted = true;
            previewWindow.DialogResult = true;
        };
        cancel.Click += (_, _) => previewWindow.DialogResult = false;
        previewWindow.ShowDialog();
        if (!accepted) return;
        var selectedRegions = selectedBoxes.Where(x => x.Box.IsChecked == true).Select(x => x.Region).ToHashSet();
        LegacyMarketImportReport? report = null;
        await _host.RunTaskAsync("导入旧公开行情", async (p, ct) =>
        {
            p.Report(($"正在备份主库，随后事务导入所选 {selectedRegions.Count} 个枢纽的公开订单…", 30));
            report = await Task.Run(() => LegacyMarketImporter.Import(source, _services.Db, _backupDir, selectedRegions: selectedRegions, ct: ct), ct);
            p.Report(($"导入结束：{report.Imported.Count} 个枢纽，共 {report.TotalOrders:N0} 单。", 100));
        });
        if (report is null) return;
        RefreshList();
        string imported = report.Imported.Count == 0 ? "没有写入任何枢纽。" :
            string.Join("\n", report.Imported.Select(h => $"· {h.Name}：{h.Orders:N0} 单，原始快照时间 {DateTimeOffset.FromUnixTimeSeconds(h.StampUnix).LocalDateTime:yyyy-MM-dd HH:mm:ss}"));
        MessageBox.Show(
            $"导入枢纽：\n{imported}\n\n备份：{(report.BackupPath is null ? "未创建（未写入）" : report.BackupPath)}\n\n跳过/说明：\n{string.Join("\n", report.Skipped)}",
            "旧公开行情导入结果", MessageBoxButton.OK, report.Imported.Count > 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async Task CreateBackupAsync()
    {
        await _host.RunTaskAsync("正在备份数据库", async (p, ct) =>
        {
            p.Report(("正在执行 SQLite 在线备份与完整性校验...", 35));
            var path = await Task.Run(() => _services.Db.BackupToDirectory(_backupDir, "manual"), ct);
            p.Report(($"备份完成：{Path.GetFileName(path)}", 100));
        });
        RefreshList();
    }

    private async Task CleanExpiredHttpCacheAsync()
    {
        await _host.RunTaskAsync("清理过期缓存", async (p, ct) =>
        {
            p.Report(("正在扫描并清理过期 HTTP 缓存...", 30));
            var removed = await Task.Run(() =>
            {
                if (!Directory.Exists(_httpCacheDir)) return 0;
                var cutoff = DateTime.UtcNow.AddHours(-1);
                var count = 0;
                foreach (var f in new DirectoryInfo(_httpCacheDir).GetFiles("*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    if (f.LastWriteTimeUtc < cutoff)
                    {
                        try
                        {
                            f.Delete();
                            count++;
                        }
                        catch
                        {
                            // 忽略正在占用的临时缓存文件
                        }
                    }
                }
                return count;
            }, ct);
            p.Report(($"过期 HTTP 缓存清理完成，移除 {removed} 条。", 100));
        });
        RefreshList();
    }

    private void ScheduleRestore()
    {
        if (_table.SelectedItem is not BackupRow row)
        {
            MessageBox.Show("请先在列表中选择一份备份文件。", "提示");
            return;
        }
        if (row.FileName.StartsWith(LegacyDataBackupService.BackupPrefix, StringComparison.OrdinalIgnoreCase))
        {
            _statsLabel.Text = "这是旧工作台备份，请在旧工作台核对或还原到独立副本。主库恢复安排未改变。";
            return;
        }
        if (MessageBox.Show(
                $"下次正常启动时将用 {row.FileName} 替换本机数据库，当前库会先备份。确认恢复？",
                "安排恢复",
                MessageBoxButton.YesNo) == MessageBoxResult.Yes)
        {
            File.WriteAllText(Path.Combine(_backupDir, "pending.txt"), row.FileName);
            RefreshList();
        }
    }

    private void CancelRestore()
    {
        var pending = Path.Combine(_backupDir, "pending.txt");
        if (File.Exists(pending)) File.Delete(pending);
        RefreshList();
    }

    private void ExportPrefs()
    {
        var dlg = new SaveFileDialog { Filter = "偏好设置 (*.json)|*.json", FileName = "EVE-偏好.json" };
        if (dlg.ShowDialog() != true) return;

        var payload = new Dictionary<string, object?>
        {
            ["dark_ui"] = _services.Config.DarkTheme,
            ["origin_region"] = _services.Config.DefaultOriginRegion,
            ["destination_region"] = _services.Config.DefaultDestinationRegion
        };
        File.WriteAllText(
            dlg.FileName,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        _statsLabel.Text = "已导出主题、起点和终点星域，不含角色及授权";
    }

    internal static (bool Dark, int Origin, int Destination) ReadPreferences(string json, AppConfig config)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("不支持的偏好文件");

        var next = (Dark: config.DarkTheme, Origin: config.DefaultOriginRegion, Destination: config.DefaultDestinationRegion);
        var seen = new HashSet<string>();
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Name is "route_watch" or "favorite_ids" or "dash_hidden" or "dash_days" or "dash_chart") continue;
            if (!seen.Add(prop.Name)) throw new InvalidDataException($"重复偏好项 {prop.Name}");
            if (prop.Name == "dark_ui" && prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                next.Dark = prop.Value.GetBoolean();
            else if (prop.Name is "origin_region" or "destination_region" && prop.Value.ValueKind == JsonValueKind.Number &&
                     prop.Value.TryGetInt32(out var id) && AppConfig.Hubs.ContainsKey(id))
            {
                if (prop.Name == "origin_region") next.Origin = id;
                else next.Destination = id;
            }
            else throw new InvalidDataException($"不支持的偏好项或值 {prop.Name}");
        }
        if (seen.Count == 0) throw new InvalidDataException("文件中没有可导入的主题或星域。");
        return next;
    }

    private void ImportPrefs()
    {
        var dlg = new OpenFileDialog { Filter = "偏好设置 (*.json)|*.json" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var config = _services.Config;
            var next = ReadPreferences(File.ReadAllText(dlg.FileName), config);
            if (MessageBox.Show("只导入主题、起点和终点星域，忽略旧版工作台专用项。确认覆盖？", "导入偏好",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            var previous = (config.DarkTheme, config.DefaultOriginRegion, config.DefaultDestinationRegion);
            (config.DarkTheme, config.DefaultOriginRegion, config.DefaultDestinationRegion) = next;
            try { config.Save(_services.ConfigPath); }
            catch
            {
                (config.DarkTheme, config.DefaultOriginRegion, config.DefaultDestinationRegion) = previous;
                throw;
            }
            if (previous.DarkTheme != config.DarkTheme) ((App)Application.Current).ApplyTheme(config.DarkTheme);
            _statsLabel.Text = "已导入偏好，星域设置在重启后生效。";
        }
        catch (Exception ex)
        {
            _statsLabel.Text = "未导入：" + ex.Message;
        }
    }

    private static Button Btn(string text, Func<Task> onClick, bool primary = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 4) };
        if (primary) b.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        b.Click += async (_, _) => await onClick();
        return b;
    }
}
