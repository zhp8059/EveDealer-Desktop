using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EveDealer.Core.Models;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「资产管理 → 库存」页面（desktop/main.py inv_tab &amp; app/inventory.py）：
/// 顶部筛选栏（查看范围、搜索框、读取库存、从 ESI 刷新、清空搜索）+
/// 分页提示栏（上一页、下一页、页码/行数/总体积/筛选提示）+
/// 7 列库存汇总表（物品、数量、堆叠数、代表位置、总体积 m³、包装 m³、类型 ID），支持跨页列头排序与图标展示。
/// </summary>
public sealed class InventoryView : UserControl
{
    private const int PageSize = 100;

    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    private readonly ComboBox _scopeCombo = new() { Width = 200 };
    private readonly TextBox _searchBox = new() { Width = 200 };
    private readonly Button _readButton = new() { Content = "读取库存", Margin = new Thickness(4, 0, 0, 0) };
    private readonly Button _refreshEsiButton = new() { Content = "从 ESI 刷新", Margin = new Thickness(4, 0, 0, 0) };
    private readonly Button _clearButton = new() { Content = "清空搜索", Margin = new Thickness(4, 0, 0, 0) };

    private readonly Button _prevButton = new() { Content = "上一页", IsEnabled = false };
    private readonly Button _nextButton = new() { Content = "下一页", Margin = new Thickness(4, 0, 0, 0), IsEnabled = false };
    private readonly TextBlock _hintText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(8, 0, 0, 0),
        Text = ""
    };

    private readonly DataGrid _grid = new()
    {
        RowHeight = 28
    };

    private readonly Dictionary<string, DataGridColumn> _columnsByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _columnBaseTitles = new(StringComparer.Ordinal)
    {
        ["name"] = "物品",
        ["quantity"] = "数量",
        ["stacks"] = "堆叠数",
        ["location_name"] = "代表位置",
        ["total_volume"] = "总体积 m³",
        ["packaged_volume"] = "包装 m³",
        ["type_id"] = "类型 ID"
    };

    private readonly List<(string Key, bool Descending)> _sortKeys = [];
    private int _page;
    private bool _suppressScopeSelection;

    private sealed record ScopeOption(string Key, string Label, long? OwnerId, string? OwnerType)
    {
        public override string ToString() => Label;
    }

    private sealed record TypeMeta(string NameZh, string NameEn, double Volume, double PackagedVolume);

    private sealed record GroupedAsset(
        int TypeId,
        string Name,
        string NameEn,
        long Quantity,
        int Stacks,
        long LocationId,
        double Volume,
        double PackagedVolume,
        double TotalVolume,
        string LocationName);

    public sealed record InventoryRowVm(
        BitmapImage? Icon,
        string Name,
        long Quantity,
        int Stacks,
        string LocationName,
        double TotalVolume,
        double PackagedVolume,
        int TypeId);

    public InventoryView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                _searchBox.Focus();
                _searchBox.SelectAll();
                e.Handled = true;
            }
        };

        var root = new Grid { Margin = new Thickness(8) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 1. 顶部筛选栏（对照 main.py bar2）
        var filterBar = BuildFilterBar();
        Grid.SetRow(filterBar, 0);
        root.Children.Add(filterBar);

        // 2. 分页与汇总提示栏（对照 main.py pager）
        var pagerBar = BuildPagerBar();
        Grid.SetRow(pagerBar, 1);
        root.Children.Add(pagerBar);

        // 3. 库存明细表格（对照 main.py inv_tree）
        BuildGridColumns();
        _grid.Sorting += OnGridSorting;
        Grid.SetRow(_grid, 2);
        root.Children.Add(_grid);

        Content = root;
        SelectActive();
    }

    private UIElement BuildFilterBar()
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };

        bar.Children.Add(new TextBlock
        {
            Text = "查看范围",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        });

        _scopeCombo.Margin = new Thickness(0, 0, 10, 0);
        _scopeCombo.SelectionChanged += (_, _) =>
        {
            if (!_suppressScopeSelection)
                LoadInventory(0);
        };
        bar.Children.Add(_scopeCombo);

        bar.Children.Add(new TextBlock
        {
            Text = "搜索",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        });

        _searchBox.Margin = new Thickness(0, 0, 4, 0);
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                LoadInventory(0);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                _searchBox.Clear();
                LoadInventory(0);
                e.Handled = true;
            }
        };
        bar.Children.Add(_searchBox);

        _readButton.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        _readButton.Click += (_, _) =>
        {
            LoadScopes();
            LoadInventory(0);
        };
        bar.Children.Add(_readButton);

        _refreshEsiButton.Click += OnRefreshFromEsiClick;
        bar.Children.Add(_refreshEsiButton);

        _clearButton.Click += (_, _) =>
        {
            _searchBox.Clear();
            LoadInventory(0);
        };
        bar.Children.Add(_clearButton);

        return bar;
    }

    private UIElement BuildPagerBar()
    {
        var pager = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 6)
        };

        _prevButton.Click += (_, _) => LoadInventory(Math.Max(0, _page - 1));
        _nextButton.Click += (_, _) => LoadInventory(_page + 1);

        pager.Children.Add(_prevButton);
        pager.Children.Add(_nextButton);
        pager.Children.Add(_hintText);
        return pager;
    }

    private void BuildGridColumns()
    {
        var rightAlignStyle = new Style(typeof(TextBlock));
        rightAlignStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        rightAlignStyle.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));

        var leftAlignStyle = new Style(typeof(TextBlock));
        leftAlignStyle.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        leftAlignStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));

        // 1. 物品（图标 + 名称，对应 main.py #0 树列）
        var nameCol = new DataGridTemplateColumn
        {
            Header = _columnBaseTitles["name"],
            SortMemberPath = "name",
            CanUserSort = true,
            Width = new DataGridLength(240)
        };
        var rowPanel = new FrameworkElementFactory(typeof(StackPanel));
        rowPanel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        rowPanel.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

        var imgFactory = new FrameworkElementFactory(typeof(Image));
        imgFactory.SetBinding(Image.SourceProperty, new Binding(nameof(InventoryRowVm.Icon)));
        imgFactory.SetValue(FrameworkElement.WidthProperty, 20.0);
        imgFactory.SetValue(FrameworkElement.HeightProperty, 20.0);
        imgFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        imgFactory.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.HighQuality);
        rowPanel.AppendChild(imgFactory);

        var nameText = new FrameworkElementFactory(typeof(TextBlock));
        nameText.SetBinding(TextBlock.TextProperty, new Binding(nameof(InventoryRowVm.Name)));
        nameText.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        nameText.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        rowPanel.AppendChild(nameText);

        nameCol.CellTemplate = new DataTemplate { VisualTree = rowPanel };
        AddTrackedColumn("name", nameCol);

        // 2. 数量
        AddTrackedColumn("quantity", new DataGridTextColumn
        {
            Header = _columnBaseTitles["quantity"],
            SortMemberPath = "quantity",
            Binding = new Binding(nameof(InventoryRowVm.Quantity)) { StringFormat = "N0" },
            ElementStyle = rightAlignStyle,
            Width = new DataGridLength(110)
        });

        // 3. 堆叠数
        AddTrackedColumn("stacks", new DataGridTextColumn
        {
            Header = _columnBaseTitles["stacks"],
            SortMemberPath = "stacks",
            Binding = new Binding(nameof(InventoryRowVm.Stacks)) { StringFormat = "N0" },
            ElementStyle = rightAlignStyle,
            Width = new DataGridLength(80)
        });

        // 4. 代表位置
        AddTrackedColumn("location_name", new DataGridTextColumn
        {
            Header = _columnBaseTitles["location_name"],
            SortMemberPath = "location_name",
            Binding = new Binding(nameof(InventoryRowVm.LocationName)),
            ElementStyle = leftAlignStyle,
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });

        // 5. 总体积 m³
        AddTrackedColumn("total_volume", new DataGridTextColumn
        {
            Header = _columnBaseTitles["total_volume"],
            SortMemberPath = "total_volume",
            Binding = new Binding(nameof(InventoryRowVm.TotalVolume)) { StringFormat = "N2" },
            ElementStyle = rightAlignStyle,
            Width = new DataGridLength(120)
        });

        // 6. 包装 m³
        AddTrackedColumn("packaged_volume", new DataGridTextColumn
        {
            Header = _columnBaseTitles["packaged_volume"],
            SortMemberPath = "packaged_volume",
            Binding = new Binding(nameof(InventoryRowVm.PackagedVolume)) { StringFormat = "N2" },
            ElementStyle = rightAlignStyle,
            Width = new DataGridLength(100)
        });

        // 7. 类型 ID
        AddTrackedColumn("type_id", new DataGridTextColumn
        {
            Header = _columnBaseTitles["type_id"],
            SortMemberPath = "type_id",
            Binding = new Binding(nameof(InventoryRowVm.TypeId)),
            ElementStyle = rightAlignStyle,
            Width = new DataGridLength(90)
        });
    }

    private void AddTrackedColumn(string key, DataGridColumn column)
    {
        _columnsByKey[key] = column;
        _grid.Columns.Add(column);
    }

    public void RefreshData()
    {
        LoadScopes();
        LoadInventory(0);
    }

    internal void SelectActive()
    {
        LoadScopes(_host.ActiveCharacterId);
        LoadInventory(0);
    }

    private void LoadScopes(long? pilot=null)
    {
        var previousKey = pilot.HasValue?$"char:{pilot}":(_scopeCombo.SelectedItem as ScopeOption)?.Key ?? "all";
        var options = new List<ScopeOption>
        {
            new("all", "全部", null, null)
        };

        try
        {
            var chars = _services.Characters.ListCharacters();
            var seenCharIds = new HashSet<long>();
            var seenCorpIds = new HashSet<long>();

            foreach (var ch in chars)
            {
                if (seenCharIds.Add(ch.CharacterId))
                {
                    var label = $"角色：{(string.IsNullOrWhiteSpace(ch.Name) ? ch.CharacterId.ToString(CultureInfo.InvariantCulture) : ch.Name)}";
                    options.Add(new ScopeOption($"char:{ch.CharacterId}", label, ch.CharacterId, "character"));
                }

                if (ch.CorporationId > 0 && seenCorpIds.Add(ch.CorporationId))
                {
                    var corpName = string.IsNullOrWhiteSpace(ch.CorporationName)
                        ? ch.CorporationId.ToString(CultureInfo.InvariantCulture)
                        : ch.CorporationName;
                    options.Add(new ScopeOption($"corp:{ch.CorporationId}", $"军团：{corpName}", ch.CorporationId, "corporation"));
                }
            }

            // 若有已登录但尚未同步过资料的角色，也补入候选列表
            var tokens = _services.Db.GetStats().Tokens;
            foreach (var tok in tokens)
            {
                if (seenCharIds.Add(tok.CharacterId))
                {
                    var label = $"角色：{(string.IsNullOrWhiteSpace(tok.CharacterName) ? tok.CharacterId.ToString(CultureInfo.InvariantCulture) : tok.CharacterName)}";
                    options.Add(new ScopeOption($"char:{tok.CharacterId}", label, tok.CharacterId, "character"));
                }
            }
        }
        catch
        {
            // 数据库读取失败时保留「全部」选项
        }

        _suppressScopeSelection = true;
        try
        {
            _scopeCombo.Items.Clear();
            var selectedIdx = 0;
            for (var i = 0; i < options.Count; i++)
            {
                _scopeCombo.Items.Add(options[i]);
                if (string.Equals(options[i].Key, previousKey, StringComparison.Ordinal))
                    selectedIdx = i;
            }
            _scopeCombo.SelectedIndex = selectedIdx;
        }
        finally
        {
            _suppressScopeSelection = false;
        }
    }

    private void OnGridSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var key = e.Column.SortMemberPath;
        if (string.IsNullOrEmpty(key) || !_columnBaseTitles.ContainsKey(key))
            return;

        var append = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        bool? last = null;
        foreach (var (k, desc) in _sortKeys)
        {
            if (string.Equals(k, key, StringComparison.Ordinal))
            {
                last = desc;
                break;
            }
        }

        if (append)
            _sortKeys.RemoveAll(x => string.Equals(x.Key, key, StringComparison.Ordinal));
        else
            _sortKeys.Clear();

        // 对照 main.py inventory_sort：None -> ASC(false) -> DESC(true) -> 取消
        if (last != true)
            _sortKeys.Add((key, last == false));

        UpdateColumnSortHeaders();
        LoadInventory(0);
    }

    private void UpdateColumnSortHeaders()
    {
        var dirMap = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (k, desc) in _sortKeys)
            dirMap[k] = desc;

        foreach (var (key, col) in _columnsByKey)
        {
            var baseTitle = _columnBaseTitles[key];
            if (dirMap.TryGetValue(key, out var desc))
                col.Header = baseTitle + (desc ? " ▼" : " ▲");
            else
                col.Header = baseTitle;
        }
    }

    private void LoadInventory(int page = 0)
    {
        if (page < 0) page = 0;
        var scope = _scopeCombo.SelectedItem as ScopeOption ?? new ScopeOption("all", "全部", null, null);
        var query = (_searchBox.Text ?? "").Trim();

        try
        {
            IReadOnlyList<AssetRow> rawAssets = scope.Key == "all"
                ? _services.Characters.GetAssets(null, null)
                : _services.Characters.GetAssets(scope.OwnerId, scope.OwnerType);

            var typeIds = rawAssets.Select(a => a.TypeId).Distinct().ToList();
            var typeMap = LoadTypeMetadata(typeIds);

            var grouped = new List<GroupedAsset>();
            var needAllLocations = _sortKeys.Any(k => string.Equals(k.Key, "location_name", StringComparison.Ordinal));

            var byType = rawAssets.GroupBy(a => a.TypeId);
            foreach (var g in byType)
            {
                var tid = g.Key;
                typeMap.TryGetValue(tid, out var meta);
                var nameZh = meta?.NameZh ?? "";
                var nameEn = meta?.NameEn ?? "";
                var displayName = !string.IsNullOrWhiteSpace(nameZh)
                    ? nameZh
                    : (!string.IsNullOrWhiteSpace(nameEn) ? nameEn : $"物品 #{tid}");

                if (!string.IsNullOrEmpty(query))
                {
                    var match = displayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || nameEn.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || tid.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase);
                    if (!match)
                        continue;
                }

                long qty = 0;
                int stacks = 0;
                long maxLocId = 0;
                foreach (var a in g)
                {
                    qty += a.Quantity;
                    stacks++;
                    if (a.LocationId > maxLocId)
                        maxLocId = a.LocationId;
                }

                var vol = meta?.Volume ?? 0;
                var pkgVol = meta?.PackagedVolume ?? 0;
                var totalVol = vol * qty;

                grouped.Add(new GroupedAsset(
                    tid,
                    displayName,
                    nameEn,
                    qty,
                    stacks,
                    maxLocId,
                    vol,
                    pkgVol,
                    totalVol,
                    ""));
            }

            // 按位置排序时需先解析所有位置名；否则仅解析本页位置名以提升速度
            Dictionary<long, string> locNames;
            if (needAllLocations)
            {
                locNames = ResolveLocationNames(grouped.Select(x => x.LocationId));
                for (var i = 0; i < grouped.Count; i++)
                {
                    var item = grouped[i];
                    grouped[i] = item with { LocationName = FormatLocationName(item.LocationId, locNames) };
                }
            }

            var sorted = ApplySorting(grouped);
            var slice = sorted.Skip(page * PageSize).Take(PageSize + 1).ToList();

            _page = page;
            _prevButton.IsEnabled = page > 0;
            _nextButton.IsEnabled = slice.Count > PageSize;

            var pageItems = slice.Take(PageSize).ToList();
            if (!needAllLocations)
            {
                locNames = ResolveLocationNames(pageItems.Select(x => x.LocationId));
                for (var i = 0; i < pageItems.Count; i++)
                {
                    var item = pageItems[i];
                    pageItems[i] = item with { LocationName = FormatLocationName(item.LocationId, locNames) };
                }
            }

            var vms = new List<InventoryRowVm>(pageItems.Count);
            double pageTotalVol = 0;
            foreach (var r in pageItems)
            {
                pageTotalVol += r.TotalVolume;
                vms.Add(new InventoryRowVm(
                    _services.GetIconImage(r.TypeId),
                    r.Name,
                    r.Quantity,
                    r.Stacks,
                    r.LocationName,
                    r.TotalVolume,
                    r.PackagedVolume,
                    r.TypeId));
            }

            _grid.ItemsSource = vms;
            UpdateColumnSortHeaders();

            var filterSuffix = string.IsNullOrEmpty(query) ? "" : $"　筛选：「{query}」";
            _hintText.Text = $"第 {page + 1} 页 · 本页 {pageItems.Count} 行 · 体积 {Math.Round(pageTotalVol, 2):0.##} m³{filterSuffix}";
        }
        catch (Exception ex)
        {
            _hintText.Text = $"读取库存失败：{ex.Message}";
        }
    }

    private List<GroupedAsset> ApplySorting(List<GroupedAsset> items)
    {
        if (_sortKeys.Count == 0)
        {
            return items
                .OrderByDescending(x => x.Quantity)
                .ThenBy(x => x.TypeId)
                .ToList();
        }

        IOrderedEnumerable<GroupedAsset>? ordered = null;
        for (var i = 0; i < _sortKeys.Count; i++)
        {
            var (key, desc) = _sortKeys[i];
            if (i == 0)
            {
                ordered = key switch
                {
                    "name" => desc
                        ? items.OrderByDescending(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                        : items.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase),
                    "quantity" => desc ? items.OrderByDescending(x => x.Quantity) : items.OrderBy(x => x.Quantity),
                    "stacks" => desc ? items.OrderByDescending(x => x.Stacks) : items.OrderBy(x => x.Stacks),
                    "location_name" => desc
                        ? items.OrderByDescending(x => x.LocationName, StringComparer.CurrentCultureIgnoreCase)
                        : items.OrderBy(x => x.LocationName, StringComparer.CurrentCultureIgnoreCase),
                    "total_volume" => desc ? items.OrderByDescending(x => x.TotalVolume) : items.OrderBy(x => x.TotalVolume),
                    "packaged_volume" => desc ? items.OrderByDescending(x => x.PackagedVolume) : items.OrderBy(x => x.PackagedVolume),
                    "type_id" => desc ? items.OrderByDescending(x => x.TypeId) : items.OrderBy(x => x.TypeId),
                    _ => items.OrderByDescending(x => x.Quantity)
                };
            }
            else if (ordered is not null)
            {
                ordered = key switch
                {
                    "name" => desc
                        ? ordered.ThenByDescending(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                        : ordered.ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase),
                    "quantity" => desc ? ordered.ThenByDescending(x => x.Quantity) : ordered.ThenBy(x => x.Quantity),
                    "stacks" => desc ? ordered.ThenByDescending(x => x.Stacks) : ordered.ThenBy(x => x.Stacks),
                    "location_name" => desc
                        ? ordered.ThenByDescending(x => x.LocationName, StringComparer.CurrentCultureIgnoreCase)
                        : ordered.ThenBy(x => x.LocationName, StringComparer.CurrentCultureIgnoreCase),
                    "total_volume" => desc ? ordered.ThenByDescending(x => x.TotalVolume) : ordered.ThenBy(x => x.TotalVolume),
                    "packaged_volume" => desc ? ordered.ThenByDescending(x => x.PackagedVolume) : ordered.ThenBy(x => x.PackagedVolume),
                    "type_id" => desc ? ordered.ThenByDescending(x => x.TypeId) : ordered.ThenBy(x => x.TypeId),
                    _ => ordered
                };
            }
        }

        return ordered is not null ? ordered.ThenBy(x => x.TypeId).ToList() : items;
    }

    private Dictionary<int, TypeMeta> LoadTypeMetadata(IReadOnlyList<int> typeIds)
    {
        var map = new Dictionary<int, TypeMeta>();
        if (typeIds.Count == 0) return map;

        try
        {
            using var conn = OpenReadOnly();
            foreach (var chunk in typeIds.Chunk(500))
            {
                using var cmd = conn.CreateCommand();
                var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
                cmd.CommandText = $"SELECT type_id, name_zh, name_en, volume, packaged_volume FROM sde_types WHERE type_id IN ({marks});";
                for (var i = 0; i < chunk.Length; i++)
                    cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    map[r.GetInt32(0)] = new TypeMeta(
                        r.IsDBNull(1) ? "" : r.GetString(1),
                        r.IsDBNull(2) ? "" : r.GetString(2),
                        r.IsDBNull(3) ? 0.0 : r.GetDouble(3),
                        r.IsDBNull(4) ? 0.0 : r.GetDouble(4));
                }
            }
        }
        catch
        {
            // 未导入 SDE 或读取失败时回退为「物品 #ID」
        }

        return map;
    }

    private Dictionary<long, string> ResolveLocationNames(IEnumerable<long> locationIds)
    {
        var ids = locationIds.Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<long, string>();

        var map = _services.Characters.GetUniverseNames(ids);
        var unresolved = ids.Where(id => !map.ContainsKey(id) && id <= int.MaxValue).ToList();
        if (unresolved.Count > 0)
        {
            try
            {
                using var conn = OpenReadOnly();
                foreach (var chunk in unresolved.Chunk(500))
                {
                    using var cmd = conn.CreateCommand();
                    var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
                    cmd.CommandText = $"""
                        SELECT system_id,
                               COALESCE(NULLIF(TRIM(name_zh), ''), NULLIF(TRIM(name_en), ''), '')
                        FROM sde_solar_systems
                        WHERE system_id IN ({marks});
                        """;
                    for (var i = 0; i < chunk.Length; i++)
                        cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);

                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var name = r.IsDBNull(1) ? "" : r.GetString(1);
                        if (!string.IsNullOrWhiteSpace(name))
                            map[r.GetInt64(0)] = name;
                    }
                }
            }
            catch
            {
                // 忽略星系表查询异常
            }
        }

        return map;
    }

    private static string FormatLocationName(long locationId, IReadOnlyDictionary<long, string> knownNames)
    {
        if (locationId <= 0)
            return "—";
        if (knownNames.TryGetValue(locationId, out var name) && !string.IsNullOrWhiteSpace(name))
            return name;
        if (locationId >= 1_000_000_000_000L)
            return $"建筑 {locationId}（未解析）";
        return $"位置 {locationId}（未解析，可能是集装箱内的物品）";
    }

    private async void OnRefreshFromEsiClick(object sender, RoutedEventArgs e)
    {
        if (_scopeCombo.SelectedItem is ScopeOption { OwnerType: "corporation" })
        {
            MessageBox.Show("请在「军团总监」中选择有权限的角色并刷新军团数据。", "军团同步");
            return;
        }
        var targetCharacterId = ResolveRefreshCharacterId();
        if (!targetCharacterId.HasValue)
        {
            MessageBox.Show("请先点「登录 EVE」。", "未登录", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _refreshEsiButton.IsEnabled = false;
        try
        {
            var cid = targetCharacterId.Value;
            await _host.RunTaskAsync("正在从 ESI 拉取（工业项目 / 蓝图 / 库存）…", async (progress, ct) =>
            {
                var summary = await _services.CharacterSync.SyncCharacterAsync(cid, progress, ct);
                var msg = summary.Warnings.Count == 0
                    ? $"同步完成：{summary.CharacterName}（资产 {summary.AssetsCount} 条）"
                    : $"同步完成（含 {summary.Warnings.Count} 项警告）：{string.Join("；", summary.Warnings.Take(3))}";
                progress.Report((summary.SnapshotNotice == null ? msg : $"{msg} · {summary.SnapshotNotice}", 100));
            }, refreshSnapshots: true);
        }
        finally
        {
            _refreshEsiButton.IsEnabled = true;
        }
    }

    private long? ResolveRefreshCharacterId()
    {
        if (_scopeCombo.SelectedItem is ScopeOption { OwnerType: "character", OwnerId: long selectedCid })
            return selectedCid;

        return _host.ActiveCharacterId;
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
}
