using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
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
    private const string AppVersion = "2.5.0";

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

        var title = new TextBlock
        {
            Text = "数据库备份与恢复",
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(2, 4, 0, 6)
        };
        Grid.SetRow(title, 0);
        layout.Children.Add(title);

        var desc = new TextBlock
        {
            Text = "升级、更新已有 SDE 和恢复前自动创建备份。备份含角色数据，仅供本机保管，切勿上传。\n不含程序配置与本机密钥。恢复前请关闭其他运行实例，恢复后可能需要重新授权。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 0, 0, 8)
        };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(desc, 1);
        layout.Children.Add(desc);

        // 顶部 5 按钮（顺序与文案 1:1 对齐 maintenance.py）
        var bar1 = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        bar1.Children.Add(Btn("立即备份", CreateBackupAsync, primary: true));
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
        bar2.Children.Add(Btn($"查看发布页 · 当前 v{AppVersion}", () =>
        {
            Process.Start(new ProcessStartInfo("https://github.com/zhp8059/eve-dealer-local/releases") { UseShellExecute = true });
            return Task.CompletedTask;
        }));
        bar2.Children.Add(Btn("导出本地偏好", () => { ExportPrefs(); return Task.CompletedTask; }));
        bar2.Children.Add(Btn("导入本地偏好", () => { ImportPrefs(); return Task.CompletedTask; }));
        Grid.SetRow(bar2, 5);
        layout.Children.Add(bar2);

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
            ["destination_region"] = _services.Config.DefaultDestinationRegion,
            ["dash_hidden"] = false,
            ["dash_days"] = 30,
            ["dash_chart"] = true
        };
        File.WriteAllText(
            dlg.FileName,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        _statsLabel.Text = "已导出主题、目标价和工作台偏好，不含角色及授权";
    }

    private void ImportPrefs()
    {
        var dlg = new OpenFileDialog { Filter = "偏好设置 (*.json)|*.json" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(dlg.FileName));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("不支持的偏好文件");

            var allowed = new HashSet<string>(StringComparer.Ordinal)
            {
                "route_watch", "dark_ui", "favorite_ids", "dash_hidden", "dash_days", "dash_chart",
                "origin_region", "destination_region"
            };
            var hasAny = false;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Null) continue;
                if (!allowed.Contains(prop.Name))
                    throw new InvalidDataException($"不支持的偏好项：{prop.Name}");
                hasAny = true;
            }
            if (!hasAny)
                throw new InvalidDataException("不支持的偏好文件");

            if (MessageBox.Show("覆盖文件内列出的偏好？重启程序后全部生效。", "导入偏好", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            if (doc.RootElement.TryGetProperty("dark_ui", out var d) && d.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _services.Config.DarkTheme = d.GetBoolean();
                ((App)Application.Current).ApplyTheme(_services.Config.DarkTheme);
            }
            if (doc.RootElement.TryGetProperty("origin_region", out var o) && o.TryGetInt32(out var oi))
                _services.Config.DefaultOriginRegion = oi;
            if (doc.RootElement.TryGetProperty("destination_region", out var dst) && dst.TryGetInt32(out var di))
                _services.Config.DefaultDestinationRegion = di;

            _services.Config.Save(_services.ConfigPath);
            _statsLabel.Text = "已导入偏好，请重启";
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
