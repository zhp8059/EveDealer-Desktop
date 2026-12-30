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
    private readonly Button _btnPlan = new() { Content = "加入生产规划", IsEnabled = false };

    private readonly Button _btnPrev = new() { Content = "上一页", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _btnNext = new() { Content = "下一页", Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock _summaryText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Text = "正在加载本地 ESI 缓存..."
    };

    private readonly DataGrid _grid = new() { IsReadOnly = true, AutoGenerateColumns = false, Visibility = Visibility.Collapsed };
    private readonly Button _btnCopyPlace = new() { Content = "复制位置", IsEnabled = false, Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock _statusText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Text = "数据来自本地 ESI 缓存。如需更新请先刷新角色数据，再重读缓存。"
    };

    private List<BlueprintHoldingRow>? _allRows = [];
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
        public string OwnerType { get; init; } = "";
        public long OwnerId { get; init; }
        public long ItemId { get; init; }
        public int TypeId { get; init; }
        public string Name { get; init; } = "";
        public string Owner { get; init; } = "";
        public string Kind { get; init; } = "";
        public long Copies {get;init;}=1;
        public int MaterialEfficiency { get; init; }
        public int TimeEfficiency { get; init; }
        public int Runs { get; init; }
        public string RunsDisplay { get; init; } = "—";
        public string JobStatus { get; init; } = "无已知占用";
        public string Place { get; init; } = "";
        public string PlaceDetails { get; init; } = "";
        public bool IsBusy { get; init; }
    }

    public HoldingsView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        InitFilters();
        BuildLayout();
        WireEvents();
    }

    public void RefreshData()
    {
        _ = ReloadAsync();
    }

    internal void SelectActive()
    {
        try { ScopeOption.Bind(_ownerFilterCombo,_services,_host.ActiveCharacterId); }
        catch (Exception ex)
        {
            if(_isLoading)_reloadPending=true;
            ReadFailed(ex);
            return;
        }
        if(_allRows==null && !_isLoading)RefreshData();
    }

    private void InitFilters()
    {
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
        var calculate=new Button {Content="带入蓝图计算",Margin=new(0,0,6,0)};
        calculate.Click+=(_,_)=>{
            if(_grid.SelectedItem is not BlueprintHoldingRow row){_statusText.Text="请选择一张蓝图";return;}
            _host.CalculateBlueprint(row.TypeId,$"实物 · {row.Owner} #{row.ItemId}",row.MaterialEfficiency,row.TimeEfficiency,
                row.Kind=="原图 BPO"?null:row.Runs);
        };
        DockPanel.SetDock(calculate,Dock.Right);
        topDock.Children.Add(calculate);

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
        BusinessWorkspace.UseFlatRows(_grid);
        VirtualizingPanel.SetCacheLength(_grid, new VirtualizationCacheLength(0.5));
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
            Header = "星系 / 位置 / 机库 / 容器",
            ElementStyle = new Style(typeof(TextBlock))
            {
                Setters = { new Setter(ToolTipProperty,new Binding(nameof(BlueprintHoldingRow.PlaceDetails))) }
            },
            Binding = new Binding(nameof(BlueprintHoldingRow.Place)) { Mode = BindingMode.OneTime },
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
            Binding = new Binding(bindingPath) { Mode = BindingMode.OneTime },
            SortMemberPath = sortPath ?? bindingPath,
            MinWidth = header is "ME" or "TE" ? 44 : Math.Min(95,width),
            Width = width
        };

    private void WireEvents()
    {
        Dealer.SystemSuggestions.Attach(_queryBox,_services.Portal.Systems,accepted:ApplyFilter,mixed:true);
        BusinessWorkspace.BindSearch(this, _queryBox, ApplyFilter);
        _ownerFilterCombo.SelectionChanged += (_, _) => ApplyFilter();
        _kindFilterCombo.SelectionChanged += (_, _) => ApplyFilter();
        _btnFilter.Click += (_, _) => ApplyFilter();
        _btnReload.Click += (_, _) => RefreshData();
        _btnPrev.Click += (_, _) => ShowPage(_page - 1);
        _btnNext.Click += (_, _) => ShowPage(_page + 1);
        _btnPlan.Click += (_, _) => SendToPlan();
        _btnCopyPlace.Click += (_, _) => CopySelectedPlace();
        _grid.SelectionChanged += (_,_) =>
        {
            var row = _grid.SelectedItem as BlueprintHoldingRow;
            _btnCopyPlace.IsEnabled = _btnPlan.IsEnabled = row != null;
            if(_allRows==null)return;
            _statusText.Text = row?.Place ?? "选择物品查看完整位置。";
            _statusText.ToolTip = row?.PlaceDetails;
        };

        _grid.MouseDoubleClick += (_, _) => SendToPlan();
        _grid.Sorting += OnGridSorting;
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
            ScopeOption.Bind(_ownerFilterCombo, _services, _host.ActiveCharacterId, keepSelection: true);
            var rows = await Task.Run(LoadBlueprintHoldings);
            if (_reloadPending) return;
            _allRows = rows;
            ApplyFilter();
            _grid.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception ex)
        {
            ReadFailed(ex);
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

    private void ReadFailed(Exception ex)
    {
        _allRows=null;
        _viewRows=[];
        ShowPage(0);
        _grid.Visibility=Visibility.Collapsed;
        _statusText.ToolTip=null;
        _statusText.Text=$"读取蓝图缓存失败：{PublicIntel.DisplayError(ex)}";
    }

    private void ApplyFilter()
    {
        if(_allRows==null)return;
        var query = _queryBox.Text.Trim();
        var owner = _ownerFilterCombo.SelectedItem as ScopeOption;
        if(owner==null)
        {
            _viewRows=[];
            ShowPage(0);
            _statusText.Text="请选择归属";
            return;
        }
        var ownerMode=owner.OwnerType;
        var kindMode = (_kindFilterCombo.SelectedItem as FilterOption)?.Key ?? "全部";

        _viewRows = _allRows.Where(r =>
        {
            if(owner.OwnerId is long id && r.OwnerId!=id)return false;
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
                   || ContainsIgnoreCase(r.PlaceDetails, query)
                   || r.ItemId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || r.TypeId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || r.MaterialEfficiency.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || r.TimeEfficiency.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || ContainsIgnoreCase(r.RunsDisplay, query);
        }).ToList();

        if (!string.IsNullOrEmpty(_sortKey))
            ApplySort();

        ShowPage(0);
        _statusText.Text = "数据来自本地 ESI 缓存。如需更新请先刷新角色数据，再重读缓存。";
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
        _grid.ItemsSource = _viewRows.Count <= PageSize
            ? _viewRows : _viewRows.Skip(_page * PageSize).Take(PageSize).ToList();

        _btnPrev.IsEnabled = _page > 0;
        _btnNext.IsEnabled = _page < lastPage && _viewRows.Count > 0;

        if (_allRows == null || _ownerFilterCombo.SelectedItem == null)
        {
            _summaryText.Text = _allRows == null ? "暂时无法读取，请重读缓存" : "请选择归属";
        }
        else if (_viewRows.Count == 0)
        {
            _summaryText.Text = "没有匹配记录，请检查筛选条件和 ESI 同步状态";
        }
        else
        {
            var bpoCount = _viewRows.Count(r => r.Kind == "原图 BPO");
            var bpcCount = _viewRows.Count(r => r.Kind == "拷贝 BPC");
            var busyCount = _viewRows.Count(r => r.IsBusy);
            _summaryText.Text = $"第 {_page + 1} / {lastPage + 1} 页 · {_viewRows.Count:N0} 条记录（BPO {bpoCount:N0} 栈 / {_viewRows.Where(r=>r.Kind=="原图 BPO").Sum(r=>r.Copies):N0} 张，拆堆同步后可分别排程 / BPC {bpcCount:N0} / 工业占用 {busyCount:N0}）";
        }
    }

    private void CopySelectedPlace()
    {
        if(_allRows==null)return;
        if (_grid.SelectedItem is not BlueprintHoldingRow row)
        {
            _statusText.Text = "请先在表格中选择一张蓝图。";
            return;
        }

        try
        {
            Clipboard.SetText(row.PlaceDetails);
            _statusText.Text = $"已复制位置：{row.Place}";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"复制失败：{PublicIntel.DisplayError(ex)}";
        }
    }

    private void SendToPlan()
    {
        if(_allRows==null)return;
        if (_grid.SelectedItem is not BlueprintHoldingRow row)
        {
            _statusText.Text = "请选择一张蓝图";
            return;
        }

        _statusText.Text = $"已选择实物蓝图：{row.Kind} · {row.Name} · {row.Owner} · #{row.ItemId}（ME {row.MaterialEfficiency} / TE {row.TimeEfficiency}）";
        _host.PlanBlueprint(row.TypeId,$"{row.Owner} · {row.Name} #{row.ItemId}",row.MaterialEfficiency,row.TimeEfficiency,row.Kind=="原图 BPO"?null:row.Runs);
    }

    private List<BlueprintHoldingRow> LoadBlueprintHoldings()
    {
        var blueprints = _services.Characters.GetBlueprints();
        if (blueprints.Count == 0)
            return [];

        var characters = _services.Characters.ListCharacters();
        var owners = BuildOwnerMap(characters);

        var assets = _services.Characters.GetAssets(containersOnly: true);
        var jobs = _services.Characters.GetIndustryJobs();
        var busyJobs = new Dictionary<(string OwnerType, long OwnerId, long BlueprintId), string>();
        foreach (var j in jobs)
        {
            if (!IsActiveJobStatus(j.Status))
                continue;
            var key = (NormalizeOwnerType(j.OwnerType), j.OwnerId, j.BlueprintId);
            busyJobs[key] = FormatActivity(j.ActivityId, j.Status);
        }

        var typeIds = blueprints.Select(b => b.TypeId).Concat(assets.Select(a => a.TypeId)).Where(id => id > 0).ToHashSet();
        var typeNames = QueryTypeNames(typeIds);
        var path = _services.Characters.AssetPaths(assets, blueprints.Select(b => b.LocationId).Concat(assets.Select(a => a.ItemId)), typeNames);
        var result = new List<BlueprintHoldingRow>(blueprints.Count);
        foreach (var bp in blueprints)
        {
            var normOwner = NormalizeOwnerType(bp.OwnerType);
            var kind = ResolveBlueprintKind(bp);
            var name = typeNames.TryGetValue(bp.TypeId, out var n) ? n : bp.TypeId.ToString();
            var owner = owners.TryGetValue((normOwner, bp.OwnerId), out var o)
                ? o
                : (normOwner == "corporation" ? $"军团 · #{bp.OwnerId}" : $"角色 #{bp.OwnerId}");
            var hasJob = busyJobs.TryGetValue((normOwner, bp.OwnerId, bp.ItemId), out var jobText);
            var place = path(bp.OwnerType,bp.OwnerId,bp.LocationId,bp.LocationFlag);

            result.Add(new BlueprintHoldingRow
            {
                OwnerType = normOwner,
                OwnerId = bp.OwnerId,
                ItemId = bp.ItemId,
                TypeId = bp.TypeId,
                Name = name,
                Owner = owner,
                Kind = kind,
                Copies=Math.Max(1,bp.Quantity),
                MaterialEfficiency = bp.MaterialEfficiency,
                TimeEfficiency = bp.TimeEfficiency,
                Runs = bp.Runs,
                RunsDisplay = kind == "原图 BPO" ? "无限" : (bp.Runs >= 0 ? bp.Runs.ToString() : "—"),
                JobStatus = hasJob && !string.IsNullOrEmpty(jobText) ? jobText : "无已知占用",
                PlaceDetails = place.Details,
                Place = place.Display,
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
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT type_id, CASE WHEN name_zh != '' THEN name_zh ELSE name_en END
            FROM sde_types WHERE type_id IN (SELECT value FROM json_each($ids))
            """;
        cmd.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(typeIds));
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                map[reader.GetInt32(0)] = reader.GetString(1);

        var missing = typeIds.Where(id => !map.ContainsKey(id)).Select(id => (long)id).ToList();
        if (missing.Count > 0)
        {
            foreach (var kv in _services.Characters.GetUniverseNames(missing))
                map[(int)kv.Key] = kv.Value;
        }

        return map;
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
