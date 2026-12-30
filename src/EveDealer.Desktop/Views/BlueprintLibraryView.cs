using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using EveDealer.Core.Models;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「工业制造 → 我的蓝图库」页面（desktop/dealer_ui/blueprint_library.py）：
/// 顶部说明与「生产规划优先使用我的蓝图库 ME/TE」开关 + 工具栏（原图/拷贝与位置、搜索蓝图、ESI 合并/覆盖导入、导出/导入 JSON）+
/// 搜索结果（蓝图）3 列表 + 我的蓝图库（含内联筛选）8 列表 + 底部「蓝图记录」表单（ME/TE/原图拷贝/流程/备注、保存/更新、删除、ME/TE 填入主界面）+ 状态栏。
/// </summary>
public sealed class BlueprintLibraryView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;
    private readonly string _prefsPath;

    // 顶部开关与工具栏
    private readonly CheckBox _useMyBlueprintsCheck = new()
    {
        Content = "生产规划优先使用我的蓝图库 ME/TE（未记录时回退主界面）",
        Margin = new Thickness(0, 2, 0, 6)
    };
    private readonly TextBox _queryBox = new() { Width = 240, Margin = new Thickness(4, 0, 6, 0) };

    // 搜索结果表格（3 列）
    private readonly DataGrid _searchGrid = new();

    // 我的蓝图库内联筛选与表格（8 列）
    private readonly TextBox _libraryFilterBox = new() { Width = 200, Margin = new Thickness(6, 0, 6, 0) };
    private readonly ComboBox _libraryKindFilterCombo = new() { Width = 120, Margin = new Thickness(0, 0, 6, 0) };
    private readonly TextBlock _libraryCountText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(8, 0, 0, 0)
    };
    private readonly DataGrid _libraryGrid = new();

    // 底部「蓝图记录」编辑表单
    private readonly TextBlock _selectedBlueprintText = new()
    {
        Text = "（尚未选择）",
        MinWidth = 220,
        MaxWidth = 340,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(4, 0, 10, 0)
    };
    private readonly ComboBox _kindEditCombo = new() { Width = 112, Margin = new Thickness(2, 0, 8, 0) };
    private readonly TextBox _meBox = new() { Width = 48, Text = "0", Margin = new Thickness(2, 0, 8, 0) };
    private readonly TextBox _teBox = new() { Width = 48, Text = "0", Margin = new Thickness(2, 0, 8, 0) };
    private readonly TextBox _runsBox = new() { Width = 64, Text = "-1", Margin = new Thickness(2, 0, 8, 0) };
    private readonly TextBox _noteBox = new() { Width = 200, Margin = new Thickness(2, 0, 8, 0) };

    // 底部状态栏
    private readonly TextBlock _statusText = new()
    {
        Text = "就绪",
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private readonly Dictionary<int, string> _sourceByTypeId = new();
    private List<MyBlueprintRecord> _allLibraryRecords = [];
    private int? _selectedTypeId;
    private string _selectedName = "";
    private bool _suppressKindChange;
    private bool _suppressPrefsSave;

    private sealed class ComboOption
    {
        public string Key { get; }
        public string Label { get; }

        public ComboOption(string key, string label)
        {
            Key = key;
            Label = label;
        }

        public override string ToString() => Label;
    }

    public sealed record SearchBlueprintRowVm(
        int TypeId,
        string Name,
        string NameEn);

    public sealed record LibraryRowVm(
        int TypeId,
        string Name,
        int Me,
        int Te,
        int Runs,
        string RunsDisplay,
        bool IsCopy,
        string SourceDisplay,
        string Note,
        string UpdatedDisplay, string Place);

    private sealed class BlueprintLibraryPrefs
    {
        [JsonPropertyName("use_my_blueprints")]
        public bool UseMyBlueprints { get; set; }

        [JsonPropertyName("sources")]
        public Dictionary<string, string>? Sources { get; set; }
    }

    private sealed class BlueprintLibraryExportEnvelope
    {
        [JsonPropertyName("version")]
        public string Version { get; set; } = "2.5.0";

        [JsonPropertyName("exported_at")]
        public string ExportedAt { get; set; } = "";

        [JsonPropertyName("use_my_blueprints")]
        public bool UseMyBlueprints { get; set; }

        [JsonPropertyName("blueprints")]
        public List<BlueprintJsonItem> Blueprints { get; set; } = [];
    }

    private sealed class BlueprintJsonItem
    {
        [JsonPropertyName("blueprint_type_id")]
        public int BlueprintTypeId { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("me")]
        public int Me { get; set; }

        [JsonPropertyName("te")]
        public int Te { get; set; }

        [JsonPropertyName("is_copy")]
        public bool IsCopy { get; set; }

        [JsonPropertyName("runs")]
        public int Runs { get; set; } = -1;

        [JsonPropertyName("source")]
        public string? Source { get; set; }

        [JsonPropertyName("note")]
        public string Note { get; set; } = "";

        [JsonPropertyName("updated_at")]
        public long UpdatedAtUnix { get; set; }
    }

    public BlueprintLibraryView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        _prefsPath = Path.Combine(_services.Config.DataDirectory, "blueprint-library-prefs.json");

        InitComboBoxes();
        LoadPrefs();
        BuildLayout();
        WireEvents();
    }

    public void RefreshData()
    {
        LoadLibrary();
    }

    private void InitComboBoxes()
    {
        _libraryKindFilterCombo.Items.Add(new ComboOption("all", "全部类型"));
        _libraryKindFilterCombo.Items.Add(new ComboOption("bpo", "原图 (BPO)"));
        _libraryKindFilterCombo.Items.Add(new ComboOption("bpc", "拷贝 (BPC)"));
        _libraryKindFilterCombo.SelectedIndex = 0;

        _kindEditCombo.Items.Add(new ComboOption("bpo", "原图 (BPO)"));
        _kindEditCombo.Items.Add(new ComboOption("bpc", "拷贝 (BPC)"));
        _kindEditCombo.SelectedIndex = 0;
    }

    private void BuildLayout()
    {
        var root = new Grid { Margin = new Thickness(8) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: 说明
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: 优先使用开关
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: 顶部操作栏
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(5, GridUnitType.Star) }); // 3: 搜索与蓝图库
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 4: 蓝图记录编辑表单
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 5: 底部状态栏

        // Row 0: 说明文字（严格对齐 blueprint_library.py）
        var intro = new TextBlock
        {
            Text = "我的蓝图库保存蓝图的 ME/TE/流程，不会随 ESI 缓存刷新而清空。"
                 + "打开下方“生产规划优先使用蓝图库”后，主界面生成生产计划时会按蓝图"
                 + "分别取 ME/TE；未记录的蓝图仍使用主界面的 ME/TE。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        };
        intro.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(intro, 0);
        root.Children.Add(intro);

        // Row 1: 优先使用开关
        Grid.SetRow(_useMyBlueprintsCheck, 1);
        root.Children.Add(_useMyBlueprintsCheck);

        // Row 2: 顶部工具栏（对照 top frame + JSON 导入导出）
        var topBar = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };

        var btnInstances = new Button
        {
            Content = "原图 / 拷贝与位置",
            Margin = new Thickness(0, 0, 10, 4)
        };
        btnInstances.Click += (_, _) => _host.NavigateTo("instances");
        topBar.Children.Add(btnInstances);

        topBar.Children.Add(new TextBlock
        {
            Text = "搜索蓝图",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 4)
        });
        _queryBox.Margin = new Thickness(4, 0, 6, 4);
        topBar.Children.Add(_queryBox);

        var btnSearch = new Button
        {
            Content = "搜索",
            Margin = new Thickness(0, 0, 10, 4)
        };
        btnSearch.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        btnSearch.Click += (_, _) => SearchBlueprints();
        topBar.Children.Add(btnSearch);

        var btnImportMerge = new Button
        {
            Content = "导入 ESI 蓝图（合并）",
            Margin = new Thickness(0, 0, 4, 4)
        };
        btnImportMerge.Click += (_, _) => ImportFromEsi(overwrite: false);
        topBar.Children.Add(btnImportMerge);

        var btnImportOverwrite = new Button
        {
            Content = "覆盖为 ESI 蓝图",
            Margin = new Thickness(0, 0, 10, 4)
        };
        btnImportOverwrite.Click += (_, _) => ImportFromEsi(overwrite: true);
        topBar.Children.Add(btnImportOverwrite);

        var btnExportJson = new Button
        {
            Content = "导出 JSON",
            Margin = new Thickness(0, 0, 4, 4)
        };
        btnExportJson.Click += (_, _) => ExportJson();
        topBar.Children.Add(btnExportJson);

        var btnImportJson = new Button
        {
            Content = "导入 JSON",
            Margin = new Thickness(0, 0, 0, 4)
        };
        btnImportJson.Click += (_, _) => ImportJson();
        topBar.Children.Add(btnImportJson);

        Grid.SetRow(topBar, 2);
        root.Children.Add(topBar);

        BuildSearchGridColumns();

        // 我的蓝图库标题 + 内联筛选栏
        var libraryHeaderBar = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        libraryHeaderBar.Children.Add(new TextBlock
        {
            Text = "我的蓝图库",
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 2)
        });
        libraryHeaderBar.Children.Add(new TextBlock
        {
            Text = "筛选",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 2)
        });
        _libraryFilterBox.Margin = new Thickness(4, 0, 6, 2);
        libraryHeaderBar.Children.Add(_libraryFilterBox);
        _libraryKindFilterCombo.Margin = new Thickness(0, 0, 6, 2);
        libraryHeaderBar.Children.Add(_libraryKindFilterCombo);

        var btnClearFilter = new Button
        {
            Content = "清空筛选",
            Margin = new Thickness(0, 0, 6, 2)
        };
        btnClearFilter.Click += (_, _) =>
        {
            _libraryFilterBox.Clear();
            _libraryKindFilterCombo.SelectedIndex = 0;
            ApplyLibraryFilter();
        };
        libraryHeaderBar.Children.Add(btnClearFilter);

        _libraryCountText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _libraryCountText.Margin = new Thickness(4, 0, 0, 2);
        libraryHeaderBar.Children.Add(_libraryCountText);



        // 我的蓝图库表格（8 列：类型 ID、蓝图名称、ME、TE、流程、来源、备注、更新时间）
        BusinessWorkspace.UseFlatRows(_libraryGrid);
        BuildLibraryGridColumns();
        var library = new DockPanel();
        DockPanel.SetDock(libraryHeaderBar, Dock.Top);
        library.Children.Add(libraryHeaderBar);
        _libraryGrid.MinColumnWidth = 54;
        System.Windows.Automation.AutomationProperties.SetName(_libraryGrid, "我的蓝图库");
        library.Children.Add(WithEmptyHint(_libraryGrid, "暂无匹配的记录。可搜索蓝图后添加，或从 ESI 缓存导入。"));
        _results = new ResultPair("蓝图搜索结果", WithEmptyHint(_searchGrid, "暂无搜索结果。请输入蓝图名称或类型 ID 后搜索。"), "我的蓝图库", library, preferSecond: true);
        Grid.SetRow(_results, 3);
        root.Children.Add(_results);

        // 底部「蓝图记录」编辑表单
        var formGroup = new Expander
        {
            Header = "编辑蓝图记录", IsExpanded = false,
            Margin = new Thickness(0, 0, 0, 6)
        };
        var formPanel = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };

        formPanel.Children.Add(new TextBlock
        {
            Text = "已选蓝图",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 4, 2)
        });
        _selectedBlueprintText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _selectedBlueprintText.Margin = new Thickness(0, 2, 10, 2);
        formPanel.Children.Add(_selectedBlueprintText);

        formPanel.Children.Add(new TextBlock
        {
            Text = "类型",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 4, 2)
        });
        _kindEditCombo.Margin = new Thickness(0, 2, 8, 2);
        formPanel.Children.Add(_kindEditCombo);

        formPanel.Children.Add(new TextBlock
        {
            Text = "ME",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 4, 2)
        });
        _meBox.Margin = new Thickness(0, 2, 8, 2);
        formPanel.Children.Add(_meBox);

        formPanel.Children.Add(new TextBlock
        {
            Text = "TE",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 4, 2)
        });
        _teBox.Margin = new Thickness(0, 2, 8, 2);
        formPanel.Children.Add(_teBox);

        formPanel.Children.Add(new TextBlock
        {
            Text = "流程",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 4, 2)
        });
        _runsBox.Margin = new Thickness(0, 2, 8, 2);
        formPanel.Children.Add(_runsBox);

        formPanel.Children.Add(new TextBlock
        {
            Text = "备注",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 4, 2)
        });
        _noteBox.Margin = new Thickness(0, 2, 8, 2);
        formPanel.Children.Add(_noteBox);

        var btnSave = new Button
        {
            Content = "保存 / 更新",
            Margin = new Thickness(0, 2, 4, 2)
        };
        btnSave.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        btnSave.Click += (_, _) => SaveCurrentBlueprint();
        formPanel.Children.Add(btnSave);

        var btnDelete = new Button
        {
            Content = "删除",
            Margin = new Thickness(0, 2, 4, 2)
        };
        btnDelete.Click += (_, _) => DeleteSelectedBlueprint();
        formPanel.Children.Add(btnDelete);

        var btnApplyMain = new Button
        {
            Content = "带入蓝图计算",
            Margin = new Thickness(0, 2, 0, 2)
        };
        btnApplyMain.Click += (_, _) => ApplyToMain();
        formPanel.Children.Add(btnApplyMain);

        BusinessWorkspace.PairFields(formPanel);
        formGroup.Content = formPanel;
        _searchGrid.MouseDoubleClick += (_, _) => formGroup.IsExpanded = true;
        _libraryGrid.MouseDoubleClick += (_, _) => formGroup.IsExpanded = true;
        formGroup.SizeChanged += (_, _) => root.MinHeight = 347 + formGroup.ActualHeight;
        Grid.SetRow(formGroup, 4);
        root.Children.Add(formGroup);

        // 底部状态栏
        var statusBorder = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4)
        };
        statusBorder.SetResourceReference(Border.BackgroundProperty, "PanelBgBrush");
        statusBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        statusBorder.Child = _statusText;
        Grid.SetRow(statusBorder, 5);
        root.Children.Add(statusBorder);

        BusinessWorkspace.Band(root, intro, _useMyBlueprintsCheck, topBar);
        Content = root;
    }

    private static Grid WithEmptyHint(DataGrid table, string text)
    {
        var hint = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        void ShowResults()
        {
            table.Visibility = table.HasItems ? Visibility.Visible : Visibility.Collapsed;
            hint.Visibility = table.HasItems ? Visibility.Collapsed : Visibility.Visible;
        }
        ShowResults();
        ((System.Collections.Specialized.INotifyCollectionChanged)table.Items).CollectionChanged += (_, _) => ShowResults();
        return new Grid { Children = { table, hint } };
    }

    private void BuildSearchGridColumns()
    {
        var cell = PilotHubView.CenteredCell();

        _searchGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "类型 ID",
            Binding = new Binding(nameof(SearchBlueprintRowVm.TypeId)),
            Width = 90,
            ElementStyle = cell
        });
        _searchGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "蓝图名称",
            Binding = new Binding(nameof(SearchBlueprintRowVm.Name)),
            Width = new DataGridLength(360),
            ElementStyle = cell
        });
        _searchGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "英文名",
            Binding = new Binding(nameof(SearchBlueprintRowVm.NameEn)),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            MinWidth = 240,
            ElementStyle = cell
        });
    }

    private void BuildLibraryGridColumns()
    {
        var cell = PilotHubView.CenteredCell();

        _libraryGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "类型 ID",
            Binding = new Binding(nameof(LibraryRowVm.TypeId)),
            Width = 80,
            ElementStyle = cell
        });
        _libraryGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "蓝图名称",
            Binding = new Binding(nameof(LibraryRowVm.Name)),
            Width = new DataGridLength(270),
            ElementStyle = cell
        });
        _libraryGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "ME",
            Binding = new Binding(nameof(LibraryRowVm.Me)),
            Width = 50,
            ElementStyle = cell
        });
        _libraryGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "TE",
            Binding = new Binding(nameof(LibraryRowVm.Te)),
            Width = 50,
            ElementStyle = cell
        });
        _libraryGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "流程",
            Binding = new Binding(nameof(LibraryRowVm.RunsDisplay)),
            SortMemberPath = nameof(LibraryRowVm.Runs),
            Width = 70,
            ElementStyle = cell
        });
        _libraryGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "来源",
            Binding = new Binding(nameof(LibraryRowVm.SourceDisplay)),
            Width = 100,
            ElementStyle = cell
        });
        _libraryGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "同类型实物位置", Binding = new Binding(nameof(LibraryRowVm.Place)), Width = 250, ElementStyle = cell
        });
        _libraryGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "备注",
            Binding = new Binding(nameof(LibraryRowVm.Note)),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            MinWidth = 180,
            ElementStyle = cell
        });
        _libraryGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "更新时间",
            Binding = new Binding(nameof(LibraryRowVm.UpdatedDisplay)),
            Width = 110,
            ElementStyle = cell
        });
    }

    private void WireEvents()
    {
        _useMyBlueprintsCheck.Checked += (_, _) => OnToggleUseMyBlueprints();
        _useMyBlueprintsCheck.Unchecked += (_, _) => OnToggleUseMyBlueprints();

        _queryBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                SearchBlueprints();
                e.Handled = true;
            }
        };

        _searchGrid.SelectionChanged += (_, _) => OnSearchSelected();
        _libraryGrid.SelectionChanged += (_, _) => OnLibrarySelected();

        BusinessWorkspace.BindSearch(this, _libraryFilterBox, clear: _libraryFilterBox.Clear);
        _libraryFilterBox.TextChanged += (_, _) => ApplyLibraryFilter();
        _libraryKindFilterCombo.SelectionChanged += (_, _) => ApplyLibraryFilter();

        _kindEditCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressKindChange) return;
            var isCopy = GetSelectedEditIsCopy();
            if (!isCopy)
            {
                _runsBox.Text = "-1";
            }
            else if (!int.TryParse(_runsBox.Text.Trim(), out var runs) || runs <= 0)
            {
                _runsBox.Text = "10";
            }
        };

        _runsBox.LostFocus += (_, _) =>
        {
            if (!int.TryParse(_runsBox.Text.Trim(), out var runs)) return;
            if (runs == -1)
                SetEditKind(isCopy: false);
            else if (runs > 0)
                SetEditKind(isCopy: true);
        };
    }

    private void OnToggleUseMyBlueprints()
    {
        if (_suppressPrefsSave) return;
        var enabled = _useMyBlueprintsCheck.IsChecked == true;
        try
        {
            SavePrefs();
            SetStatus($"生产规划蓝图库开关已保存：{(enabled ? "开启" : "关闭")}");
        }
        catch (Exception ex)
        {
            var msg = ex.Message.Length > 80 ? ex.Message[..80] : ex.Message;
            SetStatus($"写盘失败（本次运行内生效）：{msg}");
        }
    }

    private ResultPair _results = null!;

    private void SearchBlueprints()
    {
        _results.RevealFirst();
        var query = _queryBox.Text.Trim();
        _searchGrid.ItemsSource = null;
        if (string.IsNullOrEmpty(query))
        {
            SetStatus("请输入蓝图名称或类型 ID。");
            return;
        }

        List<SearchBlueprintRowVm> rows;
        try
        {
            rows = QuerySdeBlueprints(query, limit: 100);
        }
        catch (Exception ex)
        {
            var msg = ex.Message.Length > 100 ? ex.Message[..100] : ex.Message;
            SetStatus($"搜索蓝图失败：{msg}");
            return;
        }

        _searchGrid.ItemsSource = rows;
        SetStatus($"找到 {rows.Count} 个蓝图。");
        if (rows.Count > 0)
        {
            _searchGrid.SelectedIndex = 0;
            _searchGrid.ScrollIntoView(rows[0]);
        }
    }

    private List<SearchBlueprintRowVm> QuerySdeBlueprints(string query, int limit)
    {
        var result = new List<SearchBlueprintRowVm>();
        var seen = new HashSet<int>();

        using (var conn = OpenReadOnly())
        {
            using var cmd = conn.CreateCommand();
            if (int.TryParse(query, out var exactId))
            {
                cmd.CommandText = """
                    SELECT t.type_id,
                           COALESCE(NULLIF(t.name_zh, ''), NULLIF(t.name_en, ''), '类型 ' || t.type_id) AS name_display,
                           COALESCE(t.name_en, '') AS name_en
                    FROM sde_types t
                    INNER JOIN sde_groups g ON g.group_id = t.group_id
                    WHERE g.category_id = 9
                      AND (t.type_id = $id OR t.name_zh LIKE $like OR t.name_en LIKE $like)
                    ORDER BY CASE WHEN t.type_id = $id THEN 0 ELSE 1 END, t.type_id
                    LIMIT $lim;
                    """;
                cmd.Parameters.AddWithValue("$id", exactId);
                cmd.Parameters.AddWithValue("$like", $"%{query}%");
                cmd.Parameters.AddWithValue("$lim", limit);
            }
            else
            {
                cmd.CommandText = """
                    SELECT t.type_id,
                           COALESCE(NULLIF(t.name_zh, ''), NULLIF(t.name_en, ''), '类型 ' || t.type_id) AS name_display,
                           COALESCE(t.name_en, '') AS name_en
                    FROM sde_types t
                    INNER JOIN sde_groups g ON g.group_id = t.group_id
                    WHERE g.category_id = 9
                      AND (t.name_zh LIKE $like OR t.name_en LIKE $like)
                    ORDER BY t.published DESC, name_display
                    LIMIT $lim;
                    """;
                cmd.Parameters.AddWithValue("$like", $"%{query}%");
                cmd.Parameters.AddWithValue("$lim", limit);
            }

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var tid = r.GetInt32(0);
                if (seen.Add(tid))
                {
                    result.Add(new SearchBlueprintRowVm(
                        tid,
                        r.IsDBNull(1) ? "" : r.GetString(1),
                        r.IsDBNull(2) ? "" : r.GetString(2)));
                }
            }
        }

        // 若 sde_groups 未包含 category_id=9 或无命中，则回退查询 IndustryStore.SearchBlueprints
        if (result.Count == 0)
        {
            var fallback = _services.IndustryStore.SearchBlueprints(query, limit);
            if (fallback.Count > 0)
            {
                var enMap = LoadTypeNames(fallback.Select(x => x.BlueprintTypeId).Distinct().ToList());
                foreach (var (bpId, name, _) in fallback)
                {
                    if (!seen.Add(bpId)) continue;
                    var en = enMap.TryGetValue(bpId, out var pair) ? pair.NameEn : "";
                    result.Add(new SearchBlueprintRowVm(bpId, name, en));
                }
            }
        }

        return result;
    }

    private void OnSearchSelected()
    {
        if (_searchGrid.SelectedItem is not SearchBlueprintRowVm row) return;

        _selectedTypeId = row.TypeId;
        _selectedName = string.IsNullOrWhiteSpace(row.Name) ? $"类型 {row.TypeId}" : row.Name;

        var existing = _allLibraryRecords.FirstOrDefault(x => x.BlueprintTypeId == row.TypeId);
        if (existing is not null)
        {
            FillFormFromRecord(existing);
        }
        else
        {
            _selectedBlueprintText.Text = $"{_selectedName} ({row.TypeId})";
            _meBox.Text = "0";
            _teBox.Text = "0";
            SetEditKind(isCopy: false);
            _runsBox.Text = "-1";
            _noteBox.Text = "";
        }
    }

    private void OnLibrarySelected()
    {
        if (_libraryGrid.SelectedItem is not LibraryRowVm row) return;

        var existing = _allLibraryRecords.FirstOrDefault(x => x.BlueprintTypeId == row.TypeId);
        if (existing is null) return;

        _selectedTypeId = existing.BlueprintTypeId;
        _selectedName = string.IsNullOrWhiteSpace(existing.Name) ? $"类型 {existing.BlueprintTypeId}" : existing.Name;
        FillFormFromRecord(existing);
    }

    private void FillFormFromRecord(MyBlueprintRecord rec)
    {
        var displayName = string.IsNullOrWhiteSpace(rec.Name) ? $"类型 {rec.BlueprintTypeId}" : rec.Name;
        _selectedTypeId = rec.BlueprintTypeId;
        _selectedName = displayName;

        _selectedBlueprintText.Text = $"{displayName} ({rec.BlueprintTypeId})";
        _meBox.Text = rec.Me.ToString(CultureInfo.InvariantCulture);
        _teBox.Text = rec.Te.ToString(CultureInfo.InvariantCulture);
        SetEditKind(rec.IsCopy);
        _runsBox.Text = rec.Runs.ToString(CultureInfo.InvariantCulture);
        _noteBox.Text = rec.Note ?? "";
    }

    private void SaveCurrentBlueprint()
    {
        if (!_selectedTypeId.HasValue)
        {
            MessageBox.Show(
                "请先搜索并选择一个蓝图，或在蓝图库中选择一行。",
                "未选择蓝图",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (!TryParseIntLikePython(_meBox.Text, 0, out var rawMe) ||
            !TryParseIntLikePython(_teBox.Text, 0, out var rawTe) ||
            !TryParseIntLikePython(_runsBox.Text, -1, out var runs))
        {
            MessageBox.Show(
                "ME/TE/流程需要是整数。",
                "数值无效",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var me = Math.Clamp(rawMe, 0, 10);
        var te = Math.Clamp(rawTe, 0, 20);
        var isCopy = GetSelectedEditIsCopy();

        if (isCopy && runs <= 0)
        {
            MessageBox.Show(
                "拷贝蓝图 (BPC) 的流程必须填大于 0 的整数；若为原图 (BPO) 请切换类型为原图且流程填 -1。",
                "流程无效",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (!isCopy && runs != -1)
        {
            if (runs == 0 || runs < -1)
            {
                MessageBox.Show(
                    "BPO 流程填 -1；BPC 填大于 0 的流程数。",
                    "流程无效",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
            // 用户填写了正整数流程，按拷贝处理并同步下拉框
            isCopy = true;
            SetEditKind(isCopy: true);
        }

        var tid = _selectedTypeId.Value;
        var name = ResolveBlueprintName(tid, _selectedName);
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var record = new MyBlueprintRecord(
            tid,
            name,
            me,
            te,
            isCopy,
            isCopy ? runs : -1,
            _noteBox.Text.Trim(),
            nowUnix);

        _services.IndustryStore.UpsertMyBlueprint(record);
        _sourceByTypeId[tid] = "manual";
        TrySavePrefsQuietly();

        _meBox.Text = me.ToString(CultureInfo.InvariantCulture);
        _teBox.Text = te.ToString(CultureInfo.InvariantCulture);
        _runsBox.Text = record.Runs.ToString(CultureInfo.InvariantCulture);

        LoadLibrary();
        SelectLibraryRow(tid);
        SetStatus($"已保存蓝图 {tid}：ME{me} / TE{te} / {(isCopy ? $"BPC 流程 {record.Runs}" : "BPO 流程 -1")}");
    }

    private void DeleteSelectedBlueprint()
    {
        if (_libraryGrid.SelectedItem is not LibraryRowVm row)
        {
            SetStatus("请先在“我的蓝图库”表格中选择一行。");
            return;
        }

        var confirm = MessageBox.Show(
            $"从我的蓝图库删除蓝图 {row.TypeId}（{row.Name}）？\n（不会删除 ESI 缓存或 SDE）",
            "删除蓝图",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        _services.IndustryStore.DeleteMyBlueprint(row.TypeId);
        _sourceByTypeId.Remove(row.TypeId);
        TrySavePrefsQuietly();

        if (_selectedTypeId == row.TypeId)
        {
            _selectedTypeId = null;
            _selectedName = "";
            _selectedBlueprintText.Text = "（尚未选择）";
        }

        LoadLibrary();
        SetStatus($"已删除蓝图 {row.TypeId}");
    }

    private void ApplyToMain()
    {
        if (!_selectedTypeId.HasValue)
        {
            SetStatus("请先选择一个蓝图。");
            return;
        }

        var tid = _selectedTypeId.Value;
        var existing = _allLibraryRecords.FirstOrDefault(x => x.BlueprintTypeId == tid);
        if (existing is null)
        {
            SetStatus("这个蓝图还没有保存到我的蓝图库。");
            return;
        }

        var source=_sourceByTypeId.GetValueOrDefault(tid,"manual");
        _host.CalculateBlueprint(tid,$"蓝图库 · {source}",existing.Me,existing.Te,existing.IsCopy?existing.Runs:null);
        SetStatus($"已带入蓝图计算 · {existing.Name} · ME {existing.Me} / TE {existing.Te}");
    }

    private void ImportFromEsi(bool overwrite)
    {
        if (overwrite)
        {
            var confirm = MessageBox.Show(
                "会用 ESI 蓝图缓存中的最佳 ME/TE 覆盖同蓝图的手动记录。继续？",
                "覆盖蓝图库",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
        }

        IReadOnlyList<BlueprintInstanceRow> esiBlueprints;
        try
        {
            esiBlueprints = _services.Characters.GetBlueprints();
        }
        catch (Exception ex)
        {
            SetStatus($"读取 ESI 蓝图缓存失败：{ex.Message}");
            return;
        }

        if (esiBlueprints.Count == 0)
        {
            SetStatus("本地暂无已同步的 ESI 蓝图缓存，请先在顶栏登录 EVE 并点击“刷新数据”。");
            return;
        }

        var existingByTypeId = _services.IndustryStore.ListMyBlueprints()
            .ToDictionary(x => x.BlueprintTypeId);

        // 对照原版 test_blueprint_library.py：按 type_id 选取最佳 ME -> TE -> 原图优先 -> 流程最多
        var eligible=esiBlueprints.Where(b=>b.TypeId>0 && b.MaterialEfficiency is >=0 and <=10 &&
            b.TimeEfficiency is >=0 and <=20 && (b.Runs>0 || (b.Runs==-1 && (b.Quantity==-1 || b.Quantity>0)))).ToList();
        var bestByType = eligible
            .GroupBy(b => b.TypeId)
            .Select(g => g
                .OrderByDescending(b => b.MaterialEfficiency)
                .ThenByDescending(b => b.TimeEfficiency)
                .ThenByDescending(b => b.Runs == -1)
                .ThenByDescending(b => b.Runs)
                .First())
            .ToList();

        var namesMap = LoadTypeNames(bestByType.Select(x => x.TypeId).ToList());
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var imported = 0;
        var skipped = 0;

        foreach (var bp in bestByType)
        {
            if (!overwrite && existingByTypeId.ContainsKey(bp.TypeId))
            {
                skipped++;
                continue;
            }

            var isCopy = bp.Runs > 0;
            var runs = bp.Runs;
            var name = ResolveBlueprintNameFromMap(bp.TypeId, namesMap, existingByTypeId.TryGetValue(bp.TypeId, out var old) ? old.Name : null);
            var note = overwrite && existingByTypeId.TryGetValue(bp.TypeId, out var prev) ? prev.Note : "";

            _services.IndustryStore.UpsertMyBlueprint(new MyBlueprintRecord(
                bp.TypeId,
                name,
                Math.Clamp(bp.MaterialEfficiency, 0, 10),
                Math.Clamp(bp.TimeEfficiency, 0, 20),
                isCopy,
                runs,
                note,
                nowUnix));

            _sourceByTypeId[bp.TypeId] = "ESI";
            imported++;
        }

        TrySavePrefsQuietly();
        LoadLibrary();
        SetStatus($"ESI 导入完成：新增/更新 {imported}，跳过已有 {skipped}，无效参数 {esiBlueprints.Count-eligible.Count}（共扫描 {esiBlueprints.Count} 条 ESI 蓝图实例）。");
    }

    private void ExportJson()
    {
        var records = _services.IndustryStore.ListMyBlueprints();
        var dlg = new SaveFileDialog
        {
            Title = "导出我的蓝图库 JSON",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            FileName = $"my-blueprints-{DateTime.Now:yyyyMMdd-HHmmss}.json"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var payload = new BlueprintLibraryExportEnvelope
            {
                Version = "2.5.0",
                ExportedAt = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
                UseMyBlueprints = _useMyBlueprintsCheck.IsChecked == true,
                Blueprints = records.Select(r => new BlueprintJsonItem
                {
                    BlueprintTypeId = r.BlueprintTypeId,
                    Name = r.Name,
                    Me = r.Me,
                    Te = r.Te,
                    IsCopy = r.IsCopy,
                    Runs = r.Runs,
                    Source = _sourceByTypeId.TryGetValue(r.BlueprintTypeId, out var src) ? src : "manual",
                    Note = r.Note,
                    UpdatedAtUnix = r.UpdatedAtUnix
                }).ToList()
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(dlg.FileName, json);
            SetStatus($"已导出 {records.Count} 条蓝图记录至 {Path.GetFileName(dlg.FileName)}。");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出 JSON 失败：{ex.Message}", "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ImportJson()
    {
        var dlg = new OpenFileDialog
        {
            Title = "导入我的蓝图库 JSON",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var text = File.ReadAllText(dlg.FileName);
            List<BlueprintJsonItem>? items = null;

            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var trimmed = text.TrimStart();
            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                items = JsonSerializer.Deserialize<List<BlueprintJsonItem>>(text, opts);
            }
            else
            {
                var env = JsonSerializer.Deserialize<BlueprintLibraryExportEnvelope>(text, opts);
                items = env?.Blueprints;
            }

            if (items is null || items.Count == 0)
            {
                MessageBox.Show("所选 JSON 文件中未包含有效的蓝图记录。", "导入提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var modeChoice = MessageBox.Show(
                $"共解析到 {items.Count} 条蓝图记录。\n\n选择“是”：覆盖蓝图库中已存在的同类型蓝图；\n选择“否”：仅合并新增（跳过已有蓝图）；\n选择“取消”：中止导入。",
                "导入 JSON 模式",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);
            if (modeChoice == MessageBoxResult.Cancel) return;
            var overwrite = modeChoice == MessageBoxResult.Yes;

            var existingIds = _services.IndustryStore.ListMyBlueprints()
                .Select(x => x.BlueprintTypeId)
                .ToHashSet();
            var namesMap = LoadTypeNames(items.Where(x => x.BlueprintTypeId > 0).Select(x => x.BlueprintTypeId).Distinct().ToList());
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var imported = 0;
            var skipped = 0;
            foreach (var item in items)
            {
                if (item.BlueprintTypeId <= 0) continue;
                if (!overwrite && existingIds.Contains(item.BlueprintTypeId))
                {
                    skipped++;
                    continue;
                }

                var isCopy = item.IsCopy || item.Runs > 0;
                if(isCopy && item.Runs<=0){skipped++;continue;}
                var runs = isCopy ? item.Runs : -1;
                var name = ResolveBlueprintNameFromMap(item.BlueprintTypeId, namesMap, item.Name);
                var ts = item.UpdatedAtUnix > 0 ? item.UpdatedAtUnix : nowUnix;

                _services.IndustryStore.UpsertMyBlueprint(new MyBlueprintRecord(
                    item.BlueprintTypeId,
                    name,
                    Math.Clamp(item.Me, 0, 10),
                    Math.Clamp(item.Te, 0, 20),
                    isCopy,
                    runs,
                    item.Note ?? "",
                    ts));

                _sourceByTypeId[item.BlueprintTypeId] = string.IsNullOrWhiteSpace(item.Source) ? "JSON" : item.Source!;
                imported++;
            }

            TrySavePrefsQuietly();
            LoadLibrary();
            SetStatus($"JSON 导入完成：新增/更新 {imported}，跳过已有或无效流程 {skipped}。");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导入 JSON 失败：{ex.Message}", "导入失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LoadLibrary()
    {
        try
        {
            _allLibraryRecords = _services.IndustryStore.ListMyBlueprints().ToList();
        }
        catch (Exception ex)
        {
            _allLibraryRecords = [];
            SetStatus($"加载我的蓝图库失败：{ex.Message}");
            return;
        }

        locations = _allLibraryRecords.Count == 0 ? [] : ReadLocations();
        ApplyLibraryFilter();
    }

    private Dictionary<(int TypeId, bool Copy), string> ReadLocations()
    {
        var prints = _services.Characters.GetBlueprints();
        if (prints.Count == 0) return [];
        var boxes = _services.Characters.GetAssets(containersOnly: true);
        var places = _services.Characters.AssetPaths(boxes, prints.Select(b=>b.LocationId).Concat(boxes.Select(a=>a.ItemId)));
        return prints.GroupBy(b=>(b.TypeId,Copy:b.Quantity==-2 || b.Runs>=0))
            .ToDictionary(g=>g.Key,g=>string.Join("、",g.Select(b=>places(b.OwnerType,b.OwnerId,b.LocationId,b.LocationFlag).Display).Distinct()));
    }

    private Dictionary<(int TypeId,bool Copy),string> locations = new();

    private void ApplyLibraryFilter()
    {
        var query = _libraryFilterBox.Text.Trim();
        var kindKey = (_libraryKindFilterCombo.SelectedItem as ComboOption)?.Key ?? "all";

        var filtered = _allLibraryRecords.Where(rec =>
        {
            if (kindKey == "bpo" && rec.IsCopy) return false;
            if (kindKey == "bpc" && !rec.IsCopy) return false;

            if (!string.IsNullOrEmpty(query))
            {
                var matchId = rec.BlueprintTypeId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase);
                var matchName = (rec.Name ?? "").Contains(query, StringComparison.OrdinalIgnoreCase);
                var matchNote = (rec.Note ?? "").Contains(query, StringComparison.OrdinalIgnoreCase);
                if (!matchId && !matchName && !matchNote) return false;
            }

            return true;
        }).ToList();

        var vms = filtered.Select(rec =>
        {
            var src = _sourceByTypeId.TryGetValue(rec.BlueprintTypeId, out var s) ? s : "manual";
            var kindTag = rec.IsCopy ? "BPC" : "BPO";
            var sourceDisplay = $"{kindTag} · {src}";
            var updatedDisplay = rec.UpdatedAtUnix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(rec.UpdatedAtUnix).ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                : "-";
            var runsDisplay = rec.IsCopy ? rec.Runs.ToString(CultureInfo.InvariantCulture) : "无限";

            return new LibraryRowVm(
                rec.BlueprintTypeId,
                string.IsNullOrWhiteSpace(rec.Name) ? $"类型 {rec.BlueprintTypeId}" : rec.Name,
                rec.Me,
                rec.Te,
                rec.Runs,
                runsDisplay,
                rec.IsCopy,
                sourceDisplay,
                rec.Note ?? "",
                updatedDisplay,locations.GetValueOrDefault((rec.BlueprintTypeId,rec.IsCopy),"无对应实物缓存"));
        }).ToList();

        _libraryGrid.ItemsSource = vms;
        var bpoCount = _allLibraryRecords.Count(x => !x.IsCopy);
        var bpcCount = _allLibraryRecords.Count - bpoCount;
        _libraryCountText.Text = filtered.Count == _allLibraryRecords.Count
            ? $"共 {_allLibraryRecords.Count} 条（原图 {bpoCount} / 拷贝 {bpcCount}）"
            : $"显示 {filtered.Count} / 共 {_allLibraryRecords.Count} 条";
    }

    private void SelectLibraryRow(int typeId)
    {
        if (_libraryGrid.ItemsSource is not IEnumerable<LibraryRowVm> rows) return;
        var match = rows.FirstOrDefault(r => r.TypeId == typeId);
        if (match is null) return;
        _libraryGrid.SelectedItem = match;
        _libraryGrid.ScrollIntoView(match);
    }

    private bool GetSelectedEditIsCopy() =>
        (_kindEditCombo.SelectedItem as ComboOption)?.Key == "bpc";

    private void SetEditKind(bool isCopy)
    {
        _suppressKindChange = true;
        try
        {
            _kindEditCombo.SelectedIndex = isCopy ? 1 : 0;
        }
        finally
        {
            _suppressKindChange = false;
        }
    }

    private void SetStatus(string text)
    {
        _statusText.Text = text;
    }

    private void LoadPrefs()
    {
        _suppressPrefsSave = true;
        try
        {
            if (!File.Exists(_prefsPath))
            {
                _useMyBlueprintsCheck.IsChecked = false;
                return;
            }

            var prefs = JsonSerializer.Deserialize<BlueprintLibraryPrefs>(
                File.ReadAllText(_prefsPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (prefs is null) return;

            _useMyBlueprintsCheck.IsChecked = prefs.UseMyBlueprints;
            if (prefs.Sources is not null)
            {
                foreach (var (k, v) in prefs.Sources)
                {
                    if (int.TryParse(k, out var tid) && !string.IsNullOrWhiteSpace(v))
                        _sourceByTypeId[tid] = v;
                }
            }
        }
        catch
        {
            _useMyBlueprintsCheck.IsChecked = false;
        }
        finally
        {
            _suppressPrefsSave = false;
        }
    }

    private void SavePrefs()
    {
        var dir = Path.GetDirectoryName(_prefsPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var prefs = new BlueprintLibraryPrefs
        {
            UseMyBlueprints = _useMyBlueprintsCheck.IsChecked == true,
            Sources = _sourceByTypeId.ToDictionary(
                kv => kv.Key.ToString(CultureInfo.InvariantCulture),
                kv => kv.Value)
        };
        File.WriteAllText(_prefsPath, JsonSerializer.Serialize(prefs, new JsonSerializerOptions { WriteIndented = true }));
    }

    private void TrySavePrefsQuietly()
    {
        try
        {
            SavePrefs();
        }
        catch
        {
            // 忽略偏好写盘失败，不影响主流程
        }
    }

    private SqliteConnection OpenReadOnly()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = _services.Db.DbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Default,
            DefaultTimeout = 10
        }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        return conn;
    }

    private Dictionary<int, (string NameZh, string NameEn)> LoadTypeNames(IReadOnlyList<int> typeIds)
    {
        var map = new Dictionary<int, (string, string)>();
        if (typeIds.Count == 0) return map;

        try
        {
            using var conn = OpenReadOnly();
            foreach (var chunk in typeIds.Chunk(500))
            {
                using var cmd = conn.CreateCommand();
                var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
                cmd.CommandText = $"SELECT type_id, name_zh, name_en FROM sde_types WHERE type_id IN ({marks});";
                for (var i = 0; i < chunk.Length; i++)
                    cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    map[r.GetInt32(0)] = (
                        r.IsDBNull(1) ? "" : r.GetString(1),
                        r.IsDBNull(2) ? "" : r.GetString(2));
                }
            }
        }
        catch
        {
            // 未导入 SDE 时回退默认名称
        }

        return map;
    }

    private string ResolveBlueprintName(int typeId, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(fallback)) return fallback.Trim();
        var map = LoadTypeNames([typeId]);
        return ResolveBlueprintNameFromMap(typeId, map, fallback);
    }

    private static string ResolveBlueprintNameFromMap(
        int typeId,
        IReadOnlyDictionary<int, (string NameZh, string NameEn)> map,
        string? fallback)
    {
        if (map.TryGetValue(typeId, out var names))
        {
            if (!string.IsNullOrWhiteSpace(names.NameZh)) return names.NameZh;
            if (!string.IsNullOrWhiteSpace(names.NameEn)) return names.NameEn;
        }
        if (!string.IsNullOrWhiteSpace(fallback)) return fallback.Trim();
        return $"类型 {typeId}";
    }

    private static bool TryParseIntLikePython(string? text, int defaultValue, out int value)
    {
        var s = (text ?? "").Trim();
        if (string.IsNullOrEmpty(s))
        {
            value = defaultValue;
            return true;
        }

        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;

        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && !double.IsNaN(d) && !double.IsInfinity(d))
        {
            value = (int)d;
            return true;
        }

        value = defaultValue;
        return false;
    }

}
