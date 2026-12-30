using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using EveDealer.Core.Models;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「资产定位」页面（desktop/dealer_ui/holdings.py -> Assets + app/holdings.py）。
/// </summary>
public sealed class AssetsLocationView : UserControl
{
    private const int PageSize = 100;

    private readonly DesktopServices _services;

    private readonly TextBox _queryBox = new() { Width = 240, Margin = new Thickness(6, 0, 6, 0) };
    private readonly ComboBox _ownerFilterCombo = new() { Width = 178, Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _btnFilter = new() { Content = "筛选", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _btnReload = new() { Content = "重读缓存" };

    private readonly Button _btnPrev = new() { Content = "上一页", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _btnNext = new() { Content = "下一页", Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock _summaryText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Text = "正在加载本地 ESI 缓存..."
    };

    private readonly DataGrid _grid = new() { IsReadOnly = true, AutoGenerateColumns = false };
    private readonly Button _btnCopyPlace = new() { Content = "复制位置", IsEnabled = false, Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock _statusText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Text = "数据来自本地 ESI 缓存。如需更新请先刷新角色数据，再重读缓存。"
    };

    private List<EveDealer.Core.Storage.CharacterStore.AssetStamp> _stamps = [];
    private List<AssetLocationRow>? _allRows = [];
    private List<AssetLocationRow> _viewRows = [];
    private int _page;
    private long _totalQty;
    private string? _sortKey;
    private bool _sortDesc;
    private bool _isLoading, _reloadPending;

    private readonly IHostNavigator _host;
    private readonly Dealer.SystemSuggestions _suggestions;
    public sealed class AssetLocationRow
    {
        public string OwnerType { get; init; } = "";
        public long OwnerId { get; init; }
        public long ItemId { get; init; }
        public int TypeId { get; init; }
        public string Name { get; init; } = "";
        public string Owner { get; init; } = "";
        public long Quantity { get; init; }
        public string Place { get; init; } = "";
        public string PlaceDetails { get; init; } = "";
    }

    public AssetsLocationView(DesktopServices services, IHostNavigator host)
    {
        _host=host;
        _services = services;

        _suggestions = ItemsView.AttachSuggestions(_queryBox, services, ApplyFilter,
            assetScope: _ownerFilterCombo, systems: services.Portal.Systems);
        InitFilters();
        BuildLayout();
        WireEvents();

        Loaded += (_, _) =>
        {
            if (_allRows is not { Count: > 0 } && !_isLoading)
                RefreshData();
        };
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
        SelectActive();
    }

    private void BuildLayout()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: 顶部筛选栏（对照 desktop/dealer_ui/holdings.py -> Assets）
        var topBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        var searchLabel = new TextBlock
        {
            Text = "搜索名称、角色、军团、位置或 ID",
            VerticalAlignment = VerticalAlignment.Center
        };
        topBar.Children.Add(searchLabel);
        topBar.Children.Add(_queryBox);
        topBar.Children.Add(_ownerFilterCombo);
        topBar.Children.Add(_btnFilter);
        topBar.Children.Add(_btnReload);

        Grid.SetRow(topBar, 0);
        root.Children.Add(topBar);

        // Row 1: 分页与统计栏
        var pagerBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        pagerBar.Children.Add(_btnPrev);
        pagerBar.Children.Add(_btnNext);
        _summaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        pagerBar.Children.Add(_summaryText);

        Grid.SetRow(pagerBar, 1);
        root.Children.Add(pagerBar);

        // Row 2: 资产表格（5 列与原版 holdings.py -> Assets 完全一致）
        BuildColumns();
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

        BusinessWorkspace.Band(root, topBar, pagerBar);
        Content = root;
    }

    private void BuildColumns()
    {
        _grid.Columns.Clear();
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "物品名称",
            Binding = new Binding(nameof(AssetLocationRow.Name)),
            SortMemberPath = nameof(AssetLocationRow.Name),
            Width = 195
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "所属角色 / 军团",
            Binding = new Binding(nameof(AssetLocationRow.Owner)),
            SortMemberPath = nameof(AssetLocationRow.Owner),
            Width = 145
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "数量",
            Binding = new Binding(nameof(AssetLocationRow.Quantity)) { StringFormat = "N0" },
            SortMemberPath = nameof(AssetLocationRow.Quantity),
            Width = 84
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "星系 / 位置 / 机库 / 容器",
            ElementStyle = new Style(typeof(TextBlock))
            {
                Setters = { new Setter(ToolTipProperty,new Binding(nameof(AssetLocationRow.PlaceDetails))) }
            },
            Binding = new Binding(nameof(AssetLocationRow.Place)),
            SortMemberPath = nameof(AssetLocationRow.Place),
            MinWidth = 236,
            Width = new DataGridLength(380, DataGridLengthUnitType.Star)
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "实例 ID",
            Binding = new Binding(nameof(AssetLocationRow.ItemId)),
            SortMemberPath = nameof(AssetLocationRow.ItemId),
            Width = 135
        });
    }

    private void WireEvents()
    {
        BusinessWorkspace.BindSearch(this, _queryBox, ApplyFilter);
        _ownerFilterCombo.SelectionChanged += (_, _) => ApplyFilter();
        _btnFilter.Click += (_, _) => ApplyFilter();
        _btnReload.Click += (_, _) => RefreshData();
        _btnPrev.Click += (_, _) => ShowPage(_page - 1);
        _btnNext.Click += (_, _) => ShowPage(_page + 1);
        _btnCopyPlace.Click += (_, _) => CopySelectedPlace();
        _grid.SelectionChanged += (_,_) =>
        {
            _btnCopyPlace.IsEnabled = _grid.SelectedItem is AssetLocationRow;
            ShowStatus();
        };

        _grid.Sorting += OnGridSorting;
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
        _statusText.Text = "正在定位资产...";

        try
        {
            var (rows,stamps) = await Task.Run(LoadAssetLocations);
            if (_reloadPending) return;
            ScopeOption.Bind(_ownerFilterCombo, _services, _host.ActiveCharacterId, keepSelection: true);
            _allRows = rows;
            _stamps = stamps;
            ApplyFilter();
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
        _stamps=[];
        _viewRows=[];
        _totalQty=0;
        ShowPage(0);
        _statusText.ToolTip=null;
        _statusText.Text=$"读取资产缓存失败：{PublicIntel.DisplayError(ex)}";
    }

    private void ShowStatus()
    {
        if(_allRows==null)return;
        var row = _grid.SelectedItem as AssetLocationRow;
        _statusText.ToolTip = row?.PlaceDetails;
        _statusText.Text = _ownerFilterCombo.SelectedItem is ScopeOption owner
            ? owner.AssetStatus(_stamps)+" · "+(row?.Place ?? "可在库存页按范围刷新")
            : "请选择归属";
    }

    private void ApplyFilter()
    {
        if(_allRows==null)return;
        var query = _queryBox.Text.Trim();
        var owner = _ownerFilterCombo.SelectedItem as ScopeOption;
        if(owner==null)
        {
            _viewRows=[];
            _totalQty=0;
            ShowPage(0);
            _statusText.Text="请选择归属";
            return;
        }

        var ownerMode=owner.OwnerType;

        bool numeric=query.Any(char.IsDigit) && query.All(char.IsDigit);
        _viewRows = query.Length==0 && ownerMode==null && owner.OwnerId==null ? _allRows : _allRows.Where(r =>
        {
            if(owner.OwnerId is long id && r.OwnerId!=id)return false;
            if (ownerMode == "character" && !IsCharacterOwner(r.OwnerType))
                return false;
            if (ownerMode == "corporation" && !IsCorporationOwner(r.OwnerType))
                return false;

            if (_suggestions.SelectedTypeId is int typeId) return r.TypeId == typeId;
            if (string.IsNullOrEmpty(query))
                return true;

            return ContainsIgnoreCase(r.Name, query)
                   || ContainsIgnoreCase(r.Owner, query)
                   || ContainsIgnoreCase(r.Place, query)
                   || ContainsIgnoreCase(r.PlaceDetails, query)
                   || numeric && (r.Quantity.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || r.ItemId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || r.TypeId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase));
        }).ToList();

        _totalQty = _viewRows.Sum(r => r.Quantity);
        if (!string.IsNullOrEmpty(_sortKey))
            ApplySort();

        ShowPage(0);
        ShowStatus();
    }

    private void ApplySort()
    {
        if (string.IsNullOrEmpty(_sortKey) || _viewRows.Count <= 1) return;

        IOrderedEnumerable<AssetLocationRow> ordered = _sortKey switch
        {
            nameof(AssetLocationRow.Name) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                : _viewRows.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
            nameof(AssetLocationRow.Owner) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.Owner, StringComparer.CurrentCultureIgnoreCase)
                : _viewRows.OrderBy(r => r.Owner, StringComparer.CurrentCultureIgnoreCase),
            nameof(AssetLocationRow.Quantity) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.Quantity)
                : _viewRows.OrderBy(r => r.Quantity),
            nameof(AssetLocationRow.Place) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.Place, StringComparer.CurrentCultureIgnoreCase)
                : _viewRows.OrderBy(r => r.Place, StringComparer.CurrentCultureIgnoreCase),
            nameof(AssetLocationRow.ItemId) => _sortDesc
                ? _viewRows.OrderByDescending(r => r.ItemId)
                : _viewRows.OrderBy(r => r.ItemId),
            _ => _viewRows.OrderBy(r => r.ItemId)
        };

        _viewRows = ordered.ThenBy(r=>r.ItemId).ThenBy(r=>r.OwnerType,StringComparer.Ordinal).ThenBy(r=>r.OwnerId).ToList();
    }

    private void ShowPage(int page)
    {
        var lastPage = Math.Max(0, (_viewRows.Count - 1) / PageSize);
        _page = Math.Clamp(page, 0, lastPage);
        var slice = _viewRows.Skip(_page * PageSize).Take(PageSize).ToList();
        _grid.ItemsSource = slice;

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
            _summaryText.Text = $"第 {_page + 1} / {lastPage + 1} 页 · {_viewRows.Count:N0} 条记录（总数量 {_totalQty:N0}）";
        }
    }

    private void CopySelectedPlace()
    {
        if(_allRows==null)return;
        if (_grid.SelectedItem is not AssetLocationRow row)
        {
            _statusText.Text = "请先在表格中选择一条资产记录。";
            return;
        }

        try
        {
            Clipboard.SetText(row.Place);
            _statusText.Text = $"已复制位置：{row.Place}";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"复制失败：{PublicIntel.DisplayError(ex)}";
        }
    }

    private (List<AssetLocationRow> Rows,List<EveDealer.Core.Storage.CharacterStore.AssetStamp> Stamps) LoadAssetLocations()
    {
        var (assets,stamps) = _services.Characters.GetAssetSnapshot();
        if (assets.Count == 0)
            return ([],stamps);

        var characters = _services.Characters.ListCharacters();
        var owners = BuildOwnerMap(characters);

        var typeIds = assets.Select(a=>a.TypeId).Where(id=>id>0).ToHashSet();
        var typeNames = QueryTypeNames(typeIds);
        var path = _services.Characters.AssetPaths(assets,[],typeNames,concise:true);
        var result = new List<AssetLocationRow>(assets.Count);
        foreach (var a in assets)
        {
            var normOwner = NormalizeOwnerType(a.OwnerType);
            var name = typeNames.TryGetValue(a.TypeId, out var n) ? n : a.TypeId.ToString();
            if (!owners.TryGetValue((normOwner, a.OwnerId), out var owner))
                owners[(normOwner,a.OwnerId)] = owner = normOwner == "corporation" ? $"军团 · #{a.OwnerId}" : $"角色 #{a.OwnerId}";
            var place = path(a.OwnerType,a.OwnerId,a.LocationId,a.LocationFlag);

            result.Add(new AssetLocationRow
            {
                OwnerType = normOwner,
                OwnerId = a.OwnerId,
                ItemId = a.ItemId,
                TypeId = a.TypeId,
                Name = name + a.BlueprintLabel,
                Owner = owner,
                Quantity = a.Quantity,
                PlaceDetails = place.Details,
                Place = place.Display
            });
        }

        return (result,stamps);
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

    private static bool ContainsIgnoreCase(string source, string value) =>
        !string.IsNullOrEmpty(source) && source.Contains(value, StringComparison.OrdinalIgnoreCase);
}
