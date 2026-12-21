using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using EveDealer.Core.Models;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「蓝图实物明细」页面（desktop/dealer_ui/holdings.py -> Holdings + app/holdings.py）。
/// </summary>
public sealed class HoldingsView : UserControl
{
    private const int PageSize = 100;

    private static readonly SolidColorBrush BpoBrush = FreezeBrush(0x40, 0x9e, 0xe0);
    private static readonly SolidColorBrush BpcBrush = FreezeBrush(0xdc, 0x87, 0x26);

    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    private readonly TextBox _queryBox = new() { Width = 220, Margin = new Thickness(6, 0, 6, 0) };
    private readonly ComboBox _ownerFilterCombo = new() { Width = 178, Margin = new Thickness(0, 0, 6, 0) };
    private readonly ComboBox _kindFilterCombo = new() { Width = 112, Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _btnFilter = new() { Content = "筛选", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _btnReload = new() { Content = "重读缓存", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _btnPlan = new() { Content = "加入生产规划" };

    private readonly Button _btnPrev = new() { Content = "上一页", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _btnNext = new() { Content = "下一页", Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock _summaryText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Text = "正在加载本地 ESI 缓存..."
    };

    private readonly DataGrid _grid = new();
    private readonly Button _btnCopyPlace = new() { Content = "复制位置", Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock _statusText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Text = "数据来自本地 ESI 缓存。如需更新请先刷新角色数据，再重读缓存。"
    };

    private List<BlueprintHoldingRow> _allRows = [];
    private List<BlueprintHoldingRow> _viewRows = [];
    private int _page;
    private string? _sortKey;
    private bool _sortDesc;
    private bool _isLoading, _reloadPending;

    private sealed class FilterOption
    {
        public string Key { get; }
        public string Label { get; }

        public FilterOption(string key, string label)
        {
            Key = key;
            Label = label;
        }

        public override string ToString() => Label;
    }

    public sealed class BlueprintHoldingRow
    {
        public string Scope { get; init; } = "";
        public string OwnerType { get; init; } = "";
        public long OwnerId { get; init; }
        public long ItemId { get; init; }
        public int TypeId { get; init; }
        public string Name { get; init; } = "";
        public string Owner { get; init; } = "";
        public string Kind { get; init; } = "";
        public int MaterialEfficiency { get; init; }
        public int TimeEfficiency { get; init; }
        public int Runs { get; init; }
        public string RunsDisplay { get; init; } = "—";
        public string JobStatus { get; init; } = "无已知占用";
        public string Place { get; init; } = "";
        public bool IsBusy { get; init; }
    }

    public HoldingsView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        InitFilters();
        BuildLayout();
        WireEvents();

        Loaded += (_, _) =>
        {
            if (_allRows.Count == 0 && !_isLoading)
                RefreshData();
        };
    }

    public void RefreshData()
    {
        _ = ReloadAsync();
    }

    internal void SelectActive()=>ScopeOption.Bind(_ownerFilterCombo,_services,_host.ActiveCharacterId);

    private void InitFilters()
    {
        SelectActive();

        _kindFilterCombo.Items.Add(new FilterOption("全部", "全部"));
        _kindFilterCombo.Items.Add(new FilterOption("原图 BPO", "原图 BPO"));
        _kindFilterCombo.Items.Add(new FilterOption("拷贝 BPC", "拷贝 BPC"));
        _kindFilterCombo.Items.Add(new FilterOption("未知", "未知"));
        _kindFilterCombo.SelectedIndex = 0;
    }

    private void BuildLayout()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: 顶部筛选栏（对照 desktop/dealer_ui/holdings.py）
        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 6), LastChildFill = true };

        _btnPlan.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        DockPanel.SetDock(_btnPlan, Dock.Right);
        topDock.Children.Add(_btnPlan);

        var leftBar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var searchLabel = new TextBlock
        {
            Text = "搜索名称、角色、军团、位置或 ID",
            VerticalAlignment = VerticalAlignment.Center
        };
        leftBar.Children.Add(searchLabel);
        leftBar.Children.Add(_queryBox);
        leftBar.Children.Add(_ownerFilterCombo);
        leftBar.Children.Add(_kindFilterCombo);
        leftBar.Children.Add(_btnFilter);
        leftBar.Children.Add(_btnReload);
        topDock.Children.Add(leftBar);

        Grid.SetRow(topDock, 0);
        root.Children.Add(topDock);

        // Row 1: 分页与统计栏
        var pagerBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        pagerBar.Children.Add(_btnPrev);
        pagerBar.Children.Add(_btnNext);
        _summaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        pagerBar.Children.Add(_summaryText);

        Grid.SetRow(pagerBar, 1);
        root.Children.Add(pagerBar);

        // Row 2: 蓝图表格（9 列与原版 holdings.py 完全一致）
        BuildColumns();
        _grid.LoadingRow += OnGridLoadingRow;
        Grid.SetRow(_grid, 2);
        root.Children.Add(_grid);

        // Row 3: 底部状态与复制位置栏
        var bottomBar = new DockPanel { Margin = new Thickness(0, 6, 0, 0), LastChildFill = true };
        DockPanel.SetDock(_btnCopyPlace, Dock.Left);
        bottomBar.Children.Add(_btnCopyPlace);

        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        bottomBar.Children.Add(_statusText);

        Grid.SetRow(bottomBar, 3);
        root.Children.Add(bottomBar);

        BusinessWorkspace.Band(root, topDock, pagerBar);
        Content = root;
    }

    private void BuildColumns()
    {
        _grid.Columns.Clear();
        _grid.Columns.Add(MakeColumn("物品名称", nameof(BlueprintHoldingRow.Name), 195));
        _grid.Columns.Add(MakeColumn("所属角色 / 军团", nameof(BlueprintHoldingRow.Owner), 145));
        _grid.Columns.Add(MakeColumn("类型", nameof(BlueprintHoldingRow.Kind), 90));
        _grid.Columns.Add(MakeColumn("ME", nameof(BlueprintHoldingRow.MaterialEfficiency), 48));
        _grid.Columns.Add(MakeColumn("TE", nameof(BlueprintHoldingRow.TimeEfficiency), 48));
        _grid.Columns.Add(MakeColumn("剩余流程", nameof(BlueprintHoldingRow.RunsDisplay), 85, sortPath: nameof(BlueprintHoldingRow.Runs)));
        _grid.Columns.Add(MakeColumn("工业状态", nameof(BlueprintHoldingRow.JobStatus), 106));
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "星系 / 位置 / 容器 / 机库",
            Binding = new Binding(nameof(BlueprintHoldingRow.Place)),
            SortMemberPath = nameof(BlueprintHoldingRow.Place),
            MinWidth = 236,
            Width = new DataGridLength(380, DataGridLengthUnitType.Star)
        });
        _grid.Columns.Add(MakeColumn("实例 ID", nameof(BlueprintHoldingRow.ItemId), 135));
    }

    private static DataGridTextColumn MakeColumn(string header, string bindingPath, double width, string? sortPath = null) =>
        new()
        {
            Header = header,
            Binding = new Binding(bindingPath),
            SortMemberPath = sortPath ?? bindingPath,
            Width = width
        };

    private void WireEvents()
    {
        _queryBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
                ApplyFilter();
        };
        _ownerFilterCombo.SelectionChanged += (_, _) => ApplyFilter();
        _kindFilterCombo.SelectionChanged += (_, _) => ApplyFilter();
        _btnFilter.Click += (_, _) => ApplyFilter();
        _btnReload.Click += (_, _) => RefreshData();
        _btnPrev.Click += (_, _) => ShowPage(_page - 1);
        _btnNext.Click += (_, _) => ShowPage(_page + 1);
        _btnPlan.Click += (_, _) => SendToPlan();
        _btnCopyPlace.Click += (_, _) => CopySelectedPlace();

        _grid.MouseDoubleClick += (_, _) => SendToPlan();
        _grid.Sorting += OnGridSorting;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                _queryBox.Focus();
                _queryBox.SelectAll();
                e.Handled = true;
            }
        };
    }

    private void OnGridLoadingRow(object? sender, DataGridRowEventArgs e)
    {
        if (e.Row.Item is BlueprintHoldingRow row)
        {
            if (row.Kind == "原图 BPO")
                e.Row.Foreground = BpoBrush;
            else if (row.Kind == "拷贝 BPC")
                e.Row.Foreground = BpcBrush;
            else
                e.Row.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        }
    }

    private void OnGridSorting(object? sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var key = e.Column.SortMemberPath;
        if (string.IsNullOrEmpty(key)) return;

        if (_sortKey == key)
            _sortDesc = !_sortDesc;
        else
        {
            _sortKey = key;
            _sortDesc = false;
        }

        foreach (var col in _grid.Columns)
            col.SortDirection = null;
        e.Column.SortDirection = _sortDesc ? ListSortDirection.Descending : ListSortDirection.Ascending;

        ApplySort();
        ShowPage(0);
    }

    private async Task ReloadAsync()
    {
        if (_isLoading) { _reloadPending = true; return; }
        _isLoading = true;
        _btnReload.IsEnabled = false;
        _statusText.Text = "正在定位蓝图资产...";

        try
        {
            var rows = await Task.Run(LoadBlueprintHoldings);
            if (_reloadPending) return;
            ScopeOption.Bind(_ownerFilterCombo, _services, _host.ActiveCharacterId, keepSelection: true);
            _allRows = rows;
            ApplyFilter();
            _statusText.Text = "数据来自本地 ESI 缓存。如需更新请先刷新角色数据，再重读缓存。";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"读取蓝图缓存失败：{ex.Message}";
        }
        finally
        {
            _isLoading = false;
            _btnReload.IsEnabled = true;
            if (_reloadPending)
            {
                _reloadPending = false;
                RefreshData();
            }
        }
    }

    private void ApplyFilter()
    {
        var query = _queryBox.Text.Trim();
        var owner = _ownerFilterCombo.SelectedItem as ScopeOption;
        var ownerMode=owner?.OwnerType;
        var kindMode = (_kindFilterCombo.SelectedItem as FilterOption)?.Key ?? "全部";

        _viewRows = _allRows.Where(r =>
        {
            if(owner?.OwnerId is long id && r.OwnerId!=id)return false;
            if (ownerMode == "character" && !IsCharacterOwner(r.OwnerType))
                return false;
            if (ownerMode == "corporation" && !IsCorporationOwner(r.OwnerType))
                return false;
            if (kindMode != "全部" && !string.Equals(r.Kind, kindMode, StringComparison.Ordinal))
                return false;

            if (string.IsNullOrEmpty(query))
                return true;

            return ContainsIgnoreCase(r.Name, query)
                   || ContainsIgnoreCase(r.Owner, query)
                   || ContainsIgnoreCase(r.Kind, query)
                   || ContainsIgnoreCase(r.JobStatus, query)
                   || ContainsIgnoreCase(r.Place, query)
                   || r.ItemId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || r.TypeId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || r.MaterialEfficiency.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || r.TimeEfficiency.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || ContainsIgnoreCase(r.RunsDisplay, query);
        }).ToList();

        if (!string.IsNullOrEmpty(_sortKey))
            ApplySort();

        ShowPage(0);
    }

    private void ApplySort()
    {
        if (string.IsNullOrEmpty(_sortKey) || _viewRows.Count <= 1) return;

        IOrderedEnumerable<BlueprintHoldingRow> ordered = _sortKey switch
        {
            nameof(BlueprintHoldingRow.Name) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                : _viewRows.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
            nameof(BlueprintHoldingRow.Owner) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.Owner, StringComparer.CurrentCultureIgnoreCase)
                : _viewRows.OrderBy(r => r.Owner, StringComparer.CurrentCultureIgnoreCase),
            nameof(BlueprintHoldingRow.Kind) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.Kind, StringComparer.CurrentCultureIgnoreCase)
                : _viewRows.OrderBy(r => r.Kind, StringComparer.CurrentCultureIgnoreCase),
            nameof(BlueprintHoldingRow.MaterialEfficiency) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.MaterialEfficiency)
                : _viewRows.OrderBy(r => r.MaterialEfficiency),
            nameof(BlueprintHoldingRow.TimeEfficiency) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.TimeEfficiency)
                : _viewRows.OrderBy(r => r.TimeEfficiency),
            nameof(BlueprintHoldingRow.Runs) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.Kind == "原图 BPO" ? int.MaxValue : r.Runs)
                : _viewRows.OrderBy(r => r.Kind == "原图 BPO" ? int.MaxValue : r.Runs),
            nameof(BlueprintHoldingRow.JobStatus) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.JobStatus, StringComparer.CurrentCultureIgnoreCase)
                : _viewRows.OrderBy(r => r.JobStatus, StringComparer.CurrentCultureIgnoreCase),
            nameof(BlueprintHoldingRow.Place) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.Place, StringComparer.CurrentCultureIgnoreCase)
                : _viewRows.OrderBy(r => r.Place, StringComparer.CurrentCultureIgnoreCase),
            nameof(BlueprintHoldingRow.ItemId) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.ItemId)
                : _viewRows.OrderBy(r => r.ItemId),
            _ => _viewRows.OrderBy(r => r.ItemId)
        };

        _viewRows = ordered.ToList();
    }

    private void ShowPage(int page)
    {
        var lastPage = Math.Max(0, (_viewRows.Count - 1) / PageSize);
        _page = Math.Clamp(page, 0, lastPage);
        var slice = _viewRows.Skip(_page * PageSize).Take(PageSize).ToList();
        _grid.ItemsSource = slice;

        _btnPrev.IsEnabled = _page > 0;
        _btnNext.IsEnabled = _page < lastPage && _viewRows.Count > 0;

        if (_viewRows.Count == 0)
        {
            _summaryText.Text = "没有匹配记录，请检查筛选条件和 ESI 同步状态";
        }
        else
        {
            var bpoCount = _viewRows.Count(r => r.Kind == "原图 BPO");
            var bpcCount = _viewRows.Count(r => r.Kind == "拷贝 BPC");
            var busyCount = _viewRows.Count(r => r.IsBusy);
            _summaryText.Text = $"第 {_page + 1} / {lastPage + 1} 页 · {_viewRows.Count:N0} 条记录（BPO {bpoCount:N0} / BPC {bpcCount:N0} / 工业占用 {busyCount:N0}）";
        }
    }

    private void CopySelectedPlace()
    {
        if (_grid.SelectedItem is not BlueprintHoldingRow row)
        {
            _statusText.Text = "请先在表格中选择一张蓝图。";
            return;
        }

        try
        {
            Clipboard.SetText(row.Place);
            _statusText.Text = $"已复制位置：{row.Place}";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"复制失败：{ex.Message}";
        }
    }

    private void SendToPlan()
    {
        if (_grid.SelectedItem is not BlueprintHoldingRow row)
        {
            _statusText.Text = "请选择一张蓝图";
            return;
        }

        _statusText.Text = $"已选择实物蓝图：{row.Kind} · {row.Name} · {row.Owner} · #{row.ItemId}（ME {row.MaterialEfficiency} / TE {row.TimeEfficiency}）";
        _host.PlanBlueprint(row.TypeId,$"{row.Owner} · {row.Name} #{row.ItemId}",row.MaterialEfficiency,row.TimeEfficiency);
    }

    private List<BlueprintHoldingRow> LoadBlueprintHoldings()
    {
        var blueprints = _services.Characters.GetBlueprints();
        if (blueprints.Count == 0)
            return [];

        var characters = _services.Characters.ListCharacters();
        var owners = BuildOwnerMap(characters);

        var assets = _services.Characters.GetAssets();
        var assetMap = new Dictionary<(string OwnerType, long OwnerId, long ItemId), AssetRow>(assets.Count);
        foreach (var a in assets)
            assetMap[(NormalizeOwnerType(a.OwnerType), a.OwnerId, a.ItemId)] = a;

        var jobs = _services.Characters.GetIndustryJobs();
        var busyJobs = new Dictionary<(string OwnerType, long OwnerId, long BlueprintId), string>();
        foreach (var j in jobs)
        {
            if (!IsActiveJobStatus(j.Status))
                continue;
            var key = (NormalizeOwnerType(j.OwnerType), j.OwnerId, j.BlueprintId);
            busyJobs[key] = FormatActivity(j.ActivityId, j.Status);
        }

        var typeIds = new HashSet<int>();
        foreach (var bp in blueprints)
            if (bp.TypeId > 0) typeIds.Add(bp.TypeId);
        foreach (var a in assets)
            if (a.TypeId > 0) typeIds.Add(a.TypeId);

        var typeNames = QueryTypeNames(typeIds);
        var containerNames = _services.Characters.GetUniverseNames(assets.Select(a=>a.LocationId));

        var temp = new List<(BlueprintInstanceRow Bp, string NormOwnerType, long RootId, List<string> Chain)>(blueprints.Count);
        var rootIds = new HashSet<long>();

        foreach (var bp in blueprints)
        {
            var normOwner = NormalizeOwnerType(bp.OwnerType);
            var lid = bp.LocationId;
            var chain = new List<string>();
            var seen = new HashSet<long>();

            while (assetMap.TryGetValue((normOwner, bp.OwnerId, lid), out var parent) && seen.Add(lid))
            {
                var pName = typeNames.TryGetValue(parent.TypeId, out var tn) ? tn : "容器";
                var pFlag = string.IsNullOrWhiteSpace(parent.LocationFlag) ? "—" : parent.LocationFlag;
                chain.Add($"{containerNames.GetValueOrDefault(lid,pName)} #{lid} · {EveDealer.Core.Storage.CharacterStore.Hangar(pFlag)}");
                lid = parent.LocationId;
            }

            if (lid > 0)
                rootIds.Add(lid);

            temp.Add((bp, normOwner, lid, chain));
        }

        var locationNames = ResolveLocationNames(rootIds);
        var systemNames = QuerySolarSystemNames(rootIds);

        var result = new List<BlueprintHoldingRow>(temp.Count);
        foreach (var (bp, normOwner, rootId, chain) in temp)
        {
            var kind = ResolveBlueprintKind(bp);
            var name = typeNames.TryGetValue(bp.TypeId, out var n) ? n : bp.TypeId.ToString();
            var owner = owners.TryGetValue((normOwner, bp.OwnerId), out var o)
                ? o
                : (normOwner == "corporation" ? $"军团 · #{bp.OwnerId}" : $"角色 #{bp.OwnerId}");
            var hasJob = busyJobs.TryGetValue((normOwner, bp.OwnerId, bp.ItemId), out var jobText);
            var place = BuildPlacePath(rootId, chain, bp.LocationFlag, locationNames, systemNames);

            result.Add(new BlueprintHoldingRow
            {
                Scope = $"{normOwner}:{bp.OwnerId}",
                OwnerType = normOwner,
                OwnerId = bp.OwnerId,
                ItemId = bp.ItemId,
                TypeId = bp.TypeId,
                Name = name,
                Owner = owner,
                Kind = kind,
                MaterialEfficiency = bp.MaterialEfficiency,
                TimeEfficiency = bp.TimeEfficiency,
                Runs = bp.Runs,
                RunsDisplay = kind == "原图 BPO" ? "无限" : (bp.Runs >= 0 ? bp.Runs.ToString() : "—"),
                JobStatus = hasJob && !string.IsNullOrEmpty(jobText) ? jobText : "无已知占用",
                Place = place,
                IsBusy = hasJob
            });
        }

        return result;
    }

    private static string ResolveBlueprintKind(BlueprintInstanceRow bp)
    {
        if (bp.Quantity == -2 || bp.Runs >= 0)
            return "拷贝 BPC";
        if (bp.Quantity == -1 || bp.Quantity > 0)
            return "原图 BPO";
        return "未知";
    }

    private static Dictionary<(string OwnerType, long OwnerId), string> BuildOwnerMap(IReadOnlyList<CharacterProfileRecord> characters)
    {
        var map = new Dictionary<(string OwnerType, long OwnerId), string>();
        foreach (var c in characters)
        {
            map[("character", c.CharacterId)] = c.Name;
            if (c.CorporationId > 0 && !string.IsNullOrWhiteSpace(c.CorporationName))
                map[("corporation", c.CorporationId)] = $"军团 · {c.CorporationName}";
        }
        return map;
    }

    private Dictionary<int, string> QueryTypeNames(HashSet<int> typeIds)
    {
        var map = new Dictionary<int, string>();
        if (typeIds.Count == 0) return map;

        using var conn = OpenReadOnly();
        foreach (var chunk in typeIds.Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
            cmd.CommandText = $"SELECT type_id, CASE WHEN name_zh != '' THEN name_zh ELSE name_en END FROM sde_types WHERE type_id IN ({marks});";
            for (var i = 0; i < chunk.Length; i++)
                cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                map[reader.GetInt32(0)] = reader.GetString(1);
        }

        var missing = typeIds.Where(id => !map.ContainsKey(id)).Select(id => (long)id).ToList();
        if (missing.Count > 0)
        {
            foreach (var kv in _services.Characters.GetUniverseNames(missing))
                map[(int)kv.Key] = kv.Value;
        }

        return map;
    }

    private Dictionary<long, string> ResolveLocationNames(HashSet<long> rootIds)
    {
        var map = new Dictionary<long, string>();
        if (rootIds.Count == 0) return map;

        foreach (var kv in _services.Characters.GetUniverseNames(rootIds))
            map[kv.Key] = kv.Value;

        return map;
    }

    private Dictionary<long, string> QuerySolarSystemNames(HashSet<long> rootIds)
    {
        var map = new Dictionary<long, string>();
        if (rootIds.Count == 0) return map;

        var candidates = rootIds.Where(id => id > 0 && id <= int.MaxValue).ToList();
        if (candidates.Count == 0) return map;

        using var conn = OpenReadOnly();
        foreach (var chunk in candidates.Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
            cmd.CommandText = $"SELECT system_id, CASE WHEN name_zh != '' THEN name_zh ELSE name_en END FROM sde_solar_systems WHERE system_id IN ({marks});";
            for (var i = 0; i < chunk.Length; i++)
                cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                map[reader.GetInt64(0)] = reader.GetString(1);
        }

        return map;
    }

    private static string BuildPlacePath(
        long rootId,
        List<string> chain,
        string locationFlag,
        Dictionary<long, string> locationNames,
        Dictionary<long, string> systemNames)
    {
        var parts = new List<string>(chain.Count + 3);

        var hasPlace = locationNames.TryGetValue(rootId, out var placeName) && !string.IsNullOrWhiteSpace(placeName);
        var hasSys = systemNames.TryGetValue(rootId, out var sysName) && !string.IsNullOrWhiteSpace(sysName);

        if (hasSys && (!hasPlace || !string.Equals(sysName, placeName, StringComparison.OrdinalIgnoreCase)))
            parts.Add(sysName!);

        if (hasPlace)
            parts.Add(placeName!);
        else if (hasSys)
        {
            // 已添加星系名作为根地点
        }
        else if (rootId > 0)
            parts.Add($"未缓存地点或容器 #{rootId}");
        else
            parts.Add("ESI 未提供地点");

        for (var i = chain.Count - 1; i >= 0; i--)
            parts.Add(chain[i]);

        if (!string.IsNullOrWhiteSpace(locationFlag))
            parts.Add(EveDealer.Core.Storage.CharacterStore.Hangar(locationFlag));

        return string.Join(" / ", parts);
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

    private static string NormalizeOwnerType(string ownerType) =>
        ownerType.Equals("corp", StringComparison.OrdinalIgnoreCase) || ownerType.Equals("corporation", StringComparison.OrdinalIgnoreCase)
            ? "corporation"
            : "character";

    private static bool IsCharacterOwner(string ownerType) =>
        ownerType.Equals("character", StringComparison.OrdinalIgnoreCase) || ownerType.Equals("char", StringComparison.OrdinalIgnoreCase);

    private static bool IsCorporationOwner(string ownerType) =>
        ownerType.Equals("corporation", StringComparison.OrdinalIgnoreCase) || ownerType.Equals("corp", StringComparison.OrdinalIgnoreCase);

    private static bool IsActiveJobStatus(string status) =>
        status.Equals("active", StringComparison.OrdinalIgnoreCase)
        || status.Equals("paused", StringComparison.OrdinalIgnoreCase)
        || status.Equals("ready", StringComparison.OrdinalIgnoreCase);

    private static string FormatActivity(int activityId, string status) => activityId switch
    {
        1 => "制造",
        3 => "TE 研究",
        4 => "ME 研究",
        5 => "拷贝",
        7 => "逆向工程",
        8 => "发明",
        9 or 11 => "反应",
        _ => string.IsNullOrWhiteSpace(status) ? "占用中" : status
    };

    private static bool ContainsIgnoreCase(string source, string value) =>
        !string.IsNullOrEmpty(source) && source.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
