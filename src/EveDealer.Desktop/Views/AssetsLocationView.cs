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

    private readonly DataGrid _grid = new();
    private readonly Button _btnCopyPlace = new() { Content = "复制位置", Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock _statusText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Text = "数据来自本地 ESI 缓存。如需更新请先刷新角色数据，再重读缓存。"
    };

    private List<AssetLocationRow> _allRows = [];
    private List<AssetLocationRow> _viewRows = [];
    private int _page;
    private string? _sortKey;
    private bool _sortDesc;
    private bool _isLoading, _reloadPending;

    private readonly IHostNavigator _host;
    public sealed class AssetLocationRow
    {
        public string Scope { get; init; } = "";
        public string OwnerType { get; init; } = "";
        public long OwnerId { get; init; }
        public long ItemId { get; init; }
        public int TypeId { get; init; }
        public string Name { get; init; } = "";
        public string Owner { get; init; } = "";
        public long Quantity { get; init; }
        public string Place { get; init; } = "";
    }

    public AssetsLocationView(DesktopServices services, IHostNavigator host)
    {
        _host=host;
        _services = services;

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
            Header = "星系 / 位置 / 容器 / 机库",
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
        _queryBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
                ApplyFilter();
        };
        _ownerFilterCombo.SelectionChanged += (_, _) => ApplyFilter();
        _btnFilter.Click += (_, _) => ApplyFilter();
        _btnReload.Click += (_, _) => RefreshData();
        _btnPrev.Click += (_, _) => ShowPage(_page - 1);
        _btnNext.Click += (_, _) => ShowPage(_page + 1);
        _btnCopyPlace.Click += (_, _) => CopySelectedPlace();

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
            var rows = await Task.Run(LoadAssetLocations);
            if (_reloadPending) return;
            ScopeOption.Bind(_ownerFilterCombo, _services, _host.ActiveCharacterId, keepSelection: true);
            _allRows = rows;
            ApplyFilter();
            _statusText.Text = "数据来自本地 ESI 缓存。如需更新请先刷新角色数据，再重读缓存。";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"读取资产缓存失败：{ex.Message}";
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

        _viewRows = _allRows.Where(r =>
        {
            if(owner?.OwnerId is long id && r.OwnerId!=id)return false;
            if (ownerMode == "character" && !IsCharacterOwner(r.OwnerType))
                return false;
            if (ownerMode == "corporation" && !IsCorporationOwner(r.OwnerType))
                return false;

            if (string.IsNullOrEmpty(query))
                return true;

            return ContainsIgnoreCase(r.Name, query)
                   || ContainsIgnoreCase(r.Owner, query)
                   || ContainsIgnoreCase(r.Place, query)
                   || r.Quantity.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || r.ItemId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                   || r.TypeId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        if (!string.IsNullOrEmpty(_sortKey))
            ApplySort();

        ShowPage(0);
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
            var totalQty = _viewRows.Sum(r => r.Quantity);
            _summaryText.Text = $"第 {_page + 1} / {lastPage + 1} 页 · {_viewRows.Count:N0} 条记录（总数量 {totalQty:N0}）";
        }
    }

    private void CopySelectedPlace()
    {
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
            _statusText.Text = $"复制失败：{ex.Message}";
        }
    }

    private List<AssetLocationRow> LoadAssetLocations()
    {
        var assets = _services.Characters.GetAssets();
        if (assets.Count == 0)
            return [];

        var characters = _services.Characters.ListCharacters();
        var owners = BuildOwnerMap(characters);

        var assetMap = new Dictionary<(string OwnerType, long OwnerId, long ItemId), AssetRow>(assets.Count);
        var typeIds = new HashSet<int>();
        foreach (var a in assets)
        {
            assetMap[(NormalizeOwnerType(a.OwnerType), a.OwnerId, a.ItemId)] = a;
            if (a.TypeId > 0)
                typeIds.Add(a.TypeId);
        }

        var typeNames = QueryTypeNames(typeIds);
        var containerNames = _services.Characters.GetUniverseNames(assets.Select(a=>a.LocationId));

        var temp = new List<(AssetRow Asset, string NormOwnerType, long RootId, List<string> Chain)>(assets.Count);
        var rootIds = new HashSet<long>();

        foreach (var a in assets)
        {
            var normOwner = NormalizeOwnerType(a.OwnerType);
            var lid = a.LocationId;
            var chain = new List<string>();
            var seen = new HashSet<long>();

            while (assetMap.TryGetValue((normOwner, a.OwnerId, lid), out var parent) && seen.Add(lid))
            {
                var pName = typeNames.TryGetValue(parent.TypeId, out var tn) ? tn : "容器";
                var pFlag = string.IsNullOrWhiteSpace(parent.LocationFlag) ? "—" : parent.LocationFlag;
                chain.Add($"{containerNames.GetValueOrDefault(lid,pName)} #{lid} · {EveDealer.Core.Storage.CharacterStore.Hangar(pFlag)}");
                lid = parent.LocationId;
            }

            if (lid > 0)
                rootIds.Add(lid);

            temp.Add((a, normOwner, lid, chain));
        }

        var locationNames = ResolveLocationNames(rootIds);
        var systemNames = QuerySolarSystemNames(rootIds);

        var result = new List<AssetLocationRow>(temp.Count);
        foreach (var (a, normOwner, rootId, chain) in temp)
        {
            var name = typeNames.TryGetValue(a.TypeId, out var n) ? n : a.TypeId.ToString();
            var owner = owners.TryGetValue((normOwner, a.OwnerId), out var o)
                ? o
                : (normOwner == "corporation" ? $"军团 · #{a.OwnerId}" : $"角色 #{a.OwnerId}");
            var place = BuildPlacePath(rootId, chain, a.LocationFlag, locationNames, systemNames);

            result.Add(new AssetLocationRow
            {
                Scope = $"{normOwner}:{a.OwnerId}",
                OwnerType = normOwner,
                OwnerId = a.OwnerId,
                ItemId = a.ItemId,
                TypeId = a.TypeId,
                Name = name + a.BlueprintLabel,
                Owner = owner,
                Quantity = a.Quantity,
                Place = place
            });
        }

        return result;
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

    private static bool ContainsIgnoreCase(string source, string value) =>
        !string.IsNullOrEmpty(source) && source.Contains(value, StringComparison.OrdinalIgnoreCase);
}
