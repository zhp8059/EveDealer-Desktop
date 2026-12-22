using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「物品数据库 → 物品」页面（desktop/main.py）：
/// 左侧可展开市场分类/分组树（未导入 SDE 时显示原版指引）+ 右侧上方搜索栏与物品列表 + 右侧下方内嵌「物品详情」面板（禁止双击跳转自造页）。
/// </summary>
public sealed class ItemsView : UserControl
{
    private const int JitaRegionId = 10000002;
    private const int AmarrRegionId = 10000043;
    private const int MaxRows = 300;
    private static readonly object LazyDummyTag = new();

    private readonly DesktopServices _services;

    // 左侧：市场分类/分组树
    private readonly TreeView _categoryTree = new()
    {
        BorderThickness = new Thickness(1),
        Padding = new Thickness(2)
    };

    // 右侧上方：搜索栏、标题栏、物品列表
    int _searchQueryCount;
    internal int SearchQueryCount=>_searchQueryCount;
    private readonly TextBox _searchBox = new() { Width = 280 };
    private readonly TextBlock _countText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(10, 0, 0, 0),
        Opacity = 0.8
    };
    private readonly TextBlock _titleLabel = new()
    {
        Text = "选择左侧分组或按 Ctrl+F 搜索，选中物品查看下方详情",
        Margin = new Thickness(0, 0, 0, 6),
        FontWeight = FontWeights.SemiBold
    };
    private readonly DataGrid _grid = new()
    {
        RowHeight = 32
    };

    // 右侧下方：物品详情面板
    private readonly Image _detailIcon = new()
    {
        Width = 64,
        Height = 64,
        Stretch = Stretch.Uniform
    };
    private readonly TextBlock _detailNameZh = new()
    {
        Text = "未选中物品",
        FontSize = 15,
        FontWeight = FontWeights.Bold,
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly TextBlock _detailNameEn = new()
    {
        Text = "选择物品查看属性与吉他、艾玛盘口。伊甸币显示全球专用市场。",
        FontSize = 12,
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly TextBlock _copyHint = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(8, 0, 0, 0),
        FontSize = 11
    };
    private readonly Button _btnCopyName = new() { Content = "复制名称", IsEnabled = false, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 3, 8, 3) };
    private readonly Button _btnCopyEn = new() { Content = "复制英文名", IsEnabled = false, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 3, 8, 3) };
    private readonly Button _btnCopyId = new() { Content = "复制 ID", IsEnabled = false, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 3, 8, 3) };

    private readonly TextBlock _valTypeId = new() { Text = "—" };
    private readonly TextBlock _valCategoryGroup = new() { Text = "—", TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _valVolume = new() { Text = "—" };
    private readonly TextBlock _valAvgPrice = new() { Text = "—" };
    private readonly TextBlock _valAdjPrice = new() { Text = "—" };

    private readonly TextBlock _plexSell=new(),_plexBuy=new(),_plexTime=new();
    private Border _plexCard=null!;
    private Grid _hubCards=null!;
    private readonly TextBlock _jitaSellText = new() { Text = "卖一：—" };
    private readonly TextBlock _jitaBuyText = new() { Text = "买一：—" };
    private readonly TextBlock _jitaMetaText = new() { Text = "尚未同步盘口", FontSize = 11 };

    private readonly TextBlock _amarrSellText = new() { Text = "卖一：—" };
    private readonly TextBlock _amarrBuyText = new() { Text = "买一：—" };
    private readonly TextBlock _amarrMetaText = new() { Text = "尚未同步盘口", FontSize = 11 };

    private long _lastLoadedTypeCount = -1;
    private TreeNodeTag? _selectedNode;
    private bool _suppressTreeSelection;
    private ItemVm? _currentItem;

    private enum TreeNodeKind
    {
        All,
        Category,
        Group
    }

    private sealed record TreeNodeTag(
        TreeNodeKind Kind,
        int Id,
        string DisplayName,
        int ItemCount,
        string? ParentCategoryName = null);

    public sealed record ItemVm(
        int TypeId,
        string NameZh,
        string NameEn,
        string GroupName,
        string CategoryName,
        double Volume,
        double PackagedVolume,
        double EffectiveVolume,
        double? AveragePrice,
        double? AdjustedPrice)
    {
        internal Func<int,BitmapImage?>? IconLoader {get;init;}
        public BitmapImage? Icon=>IconLoader?.Invoke(TypeId);
    }

    private sealed record HubSnapshot(
        bool HasSynced,
        double? LowestSell,
        long SellQty,
        int SellCount,
        double? HighestBuy,
        long BuyQty,
        int BuyCount);

    public ItemsView(DesktopServices services, IHostNavigator host)
    {
        _services = services;

        // 快捷键：Ctrl+F 聚焦搜索框（对齐 desktop/main.py L306-L310）
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                _searchBox.Focus();
                _searchBox.SelectAll();
                e.Handled = true;
            }
        };

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230), MinWidth = 200 });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 420 });

        // ===== 左侧：市场目录树 =====
        var leftPanel = new Border { Child = BuildLeftTreePane(), Padding = new(6), CornerRadius = new(5) };
        leftPanel.SetResourceReference(Border.BackgroundProperty, "CardBgBrush");
        Grid.SetColumn(leftPanel, 0);
        root.Children.Add(leftPanel);

        // ===== 中间可拖拽分割条 =====
        var splitter = new GridSplitter
        {
            Width = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ShowsPreview = false,
            Background = Brushes.Transparent
        };
        Grid.SetColumn(splitter, 1);
        root.Children.Add(splitter);

        // ===== 右侧：上方物品列表 + 下方物品详情 =====
        var rightPanel = BuildRightPane(host);
        Grid.SetColumn(rightPanel, 2);
        root.Children.Add(rightPanel);

        Content = root;
        LoadTreeRoots(force: true);
    }

    private UIElement BuildLeftTreePane()
    {
        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new TextBlock
        {
            Text = "市场目录    ·    Ctrl+F 搜索中英文",
            Margin = new Thickness(2, 2, 2, 6),
            FontWeight = FontWeights.SemiBold
        };
        Grid.SetRow(header, 0);
        leftGrid.Children.Add(header);

        _categoryTree.SetResourceReference(Control.BackgroundProperty, "PanelBgBrush");
        _categoryTree.SetResourceReference(Control.BorderBrushProperty, "BorderBrushMain");
        _categoryTree.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "NavTreeItemStyle");
        _categoryTree.SelectedItemChanged += OnTreeSelectedItemChanged;
        Grid.SetRow(_categoryTree, 1);
        leftGrid.Children.Add(_categoryTree);

        return leftGrid;
    }

    private UIElement BuildRightPane(IHostNavigator host)
    {
        var rightGrid = new Grid();
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 180 });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 1. 搜索栏
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        bar.Children.Add(new TextBlock
        {
            Text = "搜索（中/英文名、分组、Type ID）：",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });

        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ExecuteSearch();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                ClearSearch();
                e.Handled = true;
            }
        };
        bar.Children.Add(_searchBox);

        var btnSearch = new Button { Content = "搜索", Margin = new Thickness(6, 0, 0, 0) };
        btnSearch.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        btnSearch.Click += (_, _) => ExecuteSearch();
        bar.Children.Add(btnSearch);

        var btnClear = new Button { Content = "×", Width = 28, ToolTip = "清空搜索并回到当前分组", Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(4) };
        btnClear.Click += (_, _) => ClearSearch();
        bar.Children.Add(btnClear);

        var refresh=new Button{Content="刷新价格",Margin=new Thickness(6,0,0,0),
            ToolTip="更新全服均价和调整价。选中物品时同时更新吉他与艾玛的该物品订单，伊甸币使用全球市场。"};
        refresh.Click+=async (_,_)=>{
            int? id=(_grid.SelectedItem as ItemVm)?.TypeId;
            refresh.IsEnabled=false;
            try
            {
                await host.RunTaskAsync("刷新物品价格",(progress,ct)=>Task.Run(async ()=>{
                    progress.Report(("更新全服均价与调整价…",5));
                    int count=await _services.MarketSync.SyncGlobalPricesAsync(ct);
                    if(id==44992)
                    {
                        progress.Report(("更新伊甸币全球市场…",60));
                        await _services.MarketSync.SyncPlexAsync(ct,force:true);
                    }
                    else if(id is >0)
                    {
                        foreach(var region in new[]{JitaRegionId,AmarrRegionId})
                        {
                            progress.Report((region==JitaRegionId?"更新吉他单品报价…":"更新艾玛单品报价…",region==JitaRegionId?50:75));
                            await _services.MarketSync.SyncHubOrdersAsync(region,2,ct:ct,typeId:id);
                        }
                    }
                    progress.Report(($"物价已更新 · 全服 {count:N0} 项"+(id==null?"":$" · 物品 #{id}"),100));
                },ct));
            }
            finally
            {
                refresh.IsEnabled=true;
                var selected=(_grid.SelectedItem as ItemVm)?.TypeId;
                RefreshList();
                if(selected!=null && _grid.Items.OfType<ItemVm>().FirstOrDefault(x=>x.TypeId==selected) is {} row)
                {
                    _grid.SelectedItem=row;
                    _grid.ScrollIntoView(row);
                }
            }
        };
        bar.Children.Add(refresh);
        bar.Children.Add(_countText);
        Grid.SetRow(bar, 0);
        rightGrid.Children.Add(bar);

        // 2. 分组/搜索结果标题栏（对齐 main.py self.title_label）
        Grid.SetRow(_titleLabel, 1);
        rightGrid.Children.Add(_titleLabel);

        // 3. 物品列表 DataGrid
        BuildItemsGridColumns();
        _grid.SelectionChanged += (_, _) => UpdateDetailPanel(_grid.SelectedItem as ItemVm);
        Grid.SetRow(_grid, 2);
        rightGrid.Children.Add(_grid);

        // 4. 底部内嵌「物品详情」面板（禁止双击跳转自造页）
        var detailBox = BuildDetailPanel();
        Grid.SetRow(detailBox, 3);
        rightGrid.Children.Add(detailBox);

        return rightGrid;
    }

    private void BuildItemsGridColumns()
    {
        var iconCol = new DataGridTemplateColumn { Header = "", Width = 36, CanUserSort = false };
        var imgFactory = new FrameworkElementFactory(typeof(Image));
        imgFactory.SetBinding(Image.SourceProperty, new Binding(nameof(ItemVm.Icon)));
        imgFactory.SetValue(FrameworkElement.WidthProperty, 24.0);
        imgFactory.SetValue(FrameworkElement.HeightProperty, 24.0);
        imgFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        imgFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        imgFactory.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.HighQuality);
        iconCol.CellTemplate = new DataTemplate { VisualTree = imgFactory };
        _grid.Columns.Add(iconCol);

        _grid.Columns.Add(new DataGridTextColumn { Header = "Type ID", Binding = new Binding(nameof(ItemVm.TypeId)), Width = 85 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "中文名", Binding = new Binding(nameof(ItemVm.NameZh)), Width = 220 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "英文名", Binding = new Binding(nameof(ItemVm.NameEn)), Width = 220 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "所属分组", Binding = new Binding(nameof(ItemVm.GroupName)), Width = 160 });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "体积 (m³)",
            Binding = new Binding(nameof(ItemVm.EffectiveVolume)) { StringFormat = "N2" },
            Width = 100
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "全服均价 (ISK)",
            Binding = new Binding(nameof(ItemVm.AveragePrice)) { StringFormat = "N2", TargetNullValue = "—" },
            Width = 135
        });
    }

    private GroupBox BuildDetailPanel()
    {
        var box = new GroupBox
        {
            Header = "物品详情",
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(10, 8, 10, 8)
        };

        var outer = new Grid();
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 左侧大图图标
        RenderOptions.SetBitmapScalingMode(_detailIcon, BitmapScalingMode.HighQuality);
        var iconFrame = new Border
        {
            Width = 72,
            Height = 72,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Child = _detailIcon
        };
        iconFrame.SetResourceReference(Border.BackgroundProperty, "PanelBgBrush");
        iconFrame.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");
        Grid.SetColumn(iconFrame, 0);
        outer.Children.Add(iconFrame);

        // 右侧信息区
        var infoStack = new StackPanel();
        Grid.SetColumn(infoStack, 1);
        outer.Children.Add(infoStack);

        // 标题行 + 复制按钮
        var titleRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
        var btnBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        _copyHint.SetResourceReference(TextBlock.ForegroundProperty, "PositiveBrush");
        _btnCopyName.Click += (_, _) => CopyCurrentText(_currentItem?.NameZh is { Length: > 0 } zh ? zh : _currentItem?.NameEn, "已复制名称");
        _btnCopyEn.Click += (_, _) => CopyCurrentText(_currentItem?.NameEn, "已复制英文名");
        _btnCopyId.Click += (_, _) => CopyCurrentText(_currentItem?.TypeId.ToString(), "已复制 Type ID");
        btnBar.Children.Add(_copyHint);
        btnBar.Children.Add(_btnCopyName);
        btnBar.Children.Add(_btnCopyEn);
        btnBar.Children.Add(_btnCopyId);
        DockPanel.SetDock(btnBar, Dock.Right);
        titleRow.Children.Add(btnBar);

        var nameStack = new StackPanel();
        _detailNameEn.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        nameStack.Children.Add(_detailNameZh);
        nameStack.Children.Add(_detailNameEn);
        titleRow.Children.Add(nameStack);
        infoStack.Children.Add(titleRow);

        // 基础属性行
        var propsGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        propsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        propsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        propsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        propsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        propsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        AddPropCell(propsGrid, 0, 0, "Type ID：", _valTypeId);
        AddPropCell(propsGrid, 0, 1, "分类 / 分组：", _valCategoryGroup);
        AddPropCell(propsGrid, 0, 2, "体积 / 打包：", _valVolume);
        var prices = new Grid();
        prices.ColumnDefinitions.Add(new ColumnDefinition());
        prices.ColumnDefinitions.Add(new ColumnDefinition());
        AddPropCell(prices, 0, 0, "全服平均价：", _valAvgPrice);
        AddPropCell(prices, 0, 1, "全服调整价：", _valAdjPrice);
        Grid.SetRow(prices, 1);
        Grid.SetColumnSpan(prices, 3);
        propsGrid.Children.Add(prices);
        infoStack.Children.Add(propsGrid);

        // 吉他 / 艾玛 本地盘口快照
        var hubGrid = new Grid();
        hubGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hubGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        hubGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var jitaCard = BuildHubCard("吉他 (Jita IV-4)", _jitaSellText, _jitaBuyText, _jitaMetaText);
        Grid.SetColumn(jitaCard, 0);
        hubGrid.Children.Add(jitaCard);

        var amarrCard = BuildHubCard("艾玛 (Amarr VIII)", _amarrSellText, _amarrBuyText, _amarrMetaText);
        Grid.SetColumn(amarrCard, 2);
        hubGrid.Children.Add(amarrCard);

        _hubCards=hubGrid;
        _plexCard=BuildHubCard("伊甸币全球专用市场",_plexSell,_plexBuy,_plexTime);
        _plexCard.Visibility=Visibility.Collapsed;
        infoStack.Children.Add(hubGrid);
        infoStack.Children.Add(_plexCard);

        box.Content = outer;
        return box;
    }

    private static void AddPropCell(Grid grid, int row, int col, string label, TextBlock valueBlock)
    {
        var sp = new WrapPanel { Margin = new Thickness(0, 2, 10, 2) };
        var lbl = new TextBlock { Text = label };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        sp.Children.Add(lbl);
        sp.Children.Add(valueBlock);
        Grid.SetRow(sp, row);
        Grid.SetColumn(sp, col);
        grid.Children.Add(sp);
    }

    private static Border BuildHubCard(string title, TextBlock sellText, TextBlock buyText, TextBlock metaText)
    {
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6)
        };
        card.SetResourceReference(Border.BackgroundProperty, "PanelBgBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");

        var sp = new StackPanel();
        var headerRow = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 3) };
        var titleLbl = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold };
        metaText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        metaText.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(titleLbl, Dock.Left);
        DockPanel.SetDock(metaText, Dock.Right);
        headerRow.Children.Add(titleLbl);
        headerRow.Children.Add(metaText);
        sp.Children.Add(headerRow);

        sp.Children.Add(sellText);
        sp.Children.Add(buyText);
        card.Child = sp;
        return card;
    }

    public void SearchWith(string query)
    {
        _searchBox.Text = query ?? "";
        ExecuteSearch();
    }

    public void RefreshList()
    {
        LoadTreeRoots(force: false);

        var q = (_searchBox.Text ?? "").Trim();
        if (!string.IsNullOrEmpty(q))
        {
            ExecuteSearch();
        }
        else if (_selectedNode is not null)
        {
            LoadItemsForNode(_selectedNode);
        }
        else
        {
            LoadDefaultItems();
        }
    }

    private void ExecuteSearch()
    {
        var query = (_searchBox.Text ?? "").Trim();
        if (string.IsNullOrEmpty(query))
        {
            ClearSearch();
            return;
        }

        _searchQueryCount++;
        var items = QueryItemsBySearch(query, MaxRows);
        BindItems(items);

        _titleLabel.Text = items.Count > 0
            ? $"搜索「{query}」· 找到 {items.Count:N0} 个物品（显示最多 {MaxRows} 个）"
            : $"搜索「{query}」· 没有找到物品";
        _countText.Text = items.Count == 0
            ? "未匹配到物品"
            : $"显示 {items.Count:N0} 条（上限 {MaxRows} 条）";
    }

    private void ClearSearch()
    {
        _searchBox.Clear();
        if (_selectedNode is not null)
        {
            LoadItemsForNode(_selectedNode);
        }
        else
        {
            LoadDefaultItems();
        }
    }

    private void LoadTreeRoots(bool force)
    {
        long typeCount;
        long catCount;
        long groupCount;
        try
        {
            using var conn = OpenReadOnly();
            typeCount = ExecuteScalarLong(conn, "SELECT COUNT(*) FROM active_item_types;");
            catCount = ExecuteScalarLong(conn, "SELECT COUNT(*) FROM sde_categories;");
            groupCount = ExecuteScalarLong(conn, "SELECT COUNT(*) FROM sde_groups;");
        }
        catch
        {
            typeCount = 0;
            catCount = 0;
            groupCount = 0;
        }

        if (!force && typeCount == _lastLoadedTypeCount && _categoryTree.Items.Count > 0)
            return;

        _lastLoadedTypeCount = typeCount;
        _suppressTreeSelection = true;
        try
        {
            _categoryTree.Items.Clear();
            _selectedNode = null;

            if (typeCount == 0 && catCount == 0 && groupCount == 0)
            {
                // 对齐原版 desktop/main.py load_roots() L1048-L1055
                var emptyRoot = new TreeViewItem
                {
                    Header = "（还没有 SDE 数据）",
                    IsExpanded = true
                };
                emptyRoot.Items.Add(new TreeViewItem
                {
                    Header = "→ 到「设置」点「检查并更新 SDE」"
                });
                _categoryTree.Items.Add(emptyRoot);
                return;
            }

            using var conn = OpenReadOnly();
            var publishedCount = (int)ExecuteScalarLong(conn, "SELECT COUNT(*) FROM active_item_types WHERE published = 1;");
            var allTag = new TreeNodeTag(TreeNodeKind.All, 0, "全部物品", publishedCount);
            _categoryTree.Items.Add(new TreeViewItem
            {
                Header = $"全部物品 ({publishedCount:N0})",
                Tag = allTag
            });

            if (catCount > 0)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT c.category_id,
                           COALESCE(NULLIF(TRIM(c.name_zh), ''), NULLIF(TRIM(c.name_en), ''), '分类 #' || c.category_id) AS display_name,
                           COUNT(t.type_id) AS item_count
                    FROM sde_categories c
                    LEFT JOIN sde_groups g ON g.category_id = c.category_id
                    LEFT JOIN sde_types t ON t.group_id = g.group_id AND t.published = 1
                    GROUP BY c.category_id, c.name_zh, c.name_en
                    HAVING COUNT(t.type_id) > 0
                    ORDER BY display_name;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var cid = r.GetInt32(0);
                    var name = r.GetString(1);
                    var cnt = r.GetInt32(2);
                    var catNode = new TreeViewItem
                    {
                        Header = $"{name} ({cnt:N0})",
                        Tag = new TreeNodeTag(TreeNodeKind.Category, cid, name, cnt)
                    };
                    catNode.Items.Add(new TreeViewItem { Header = "…", Tag = LazyDummyTag });
                    catNode.Expanded += OnCategoryNodeExpanded;
                    _categoryTree.Items.Add(catNode);
                }
            }
            else
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT g.group_id,
                           COALESCE(NULLIF(TRIM(g.name_zh), ''), NULLIF(TRIM(g.name_en), ''), '分组 #' || g.group_id) AS display_name,
                           COUNT(t.type_id) AS item_count
                    FROM sde_groups g
                    LEFT JOIN sde_types t ON t.group_id = g.group_id AND t.published = 1
                    GROUP BY g.group_id, g.name_zh, g.name_en
                    HAVING COUNT(t.type_id) > 0
                    ORDER BY display_name;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var gid = r.GetInt32(0);
                    var name = r.GetString(1);
                    var cnt = r.GetInt32(2);
                    _categoryTree.Items.Add(new TreeViewItem
                    {
                        Header = $"{name} ({cnt:N0})",
                        Tag = new TreeNodeTag(TreeNodeKind.Group, gid, name, cnt)
                    });
                }
            }
        }
        catch
        {
            // 数据库读取异常时保持界面不崩溃
        }
        finally
        {
            _suppressTreeSelection = false;
        }
    }

    private void OnCategoryNodeExpanded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeViewItem catItem || catItem.Tag is not TreeNodeTag tag || tag.Kind != TreeNodeKind.Category)
            return;
        if (catItem.Items.Count != 1 || catItem.Items[0] is not TreeViewItem first || !ReferenceEquals(first.Tag, LazyDummyTag))
            return;

        catItem.Items.Clear();
        try
        {
            using var conn = OpenReadOnly();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT g.group_id,
                       COALESCE(NULLIF(TRIM(g.name_zh), ''), NULLIF(TRIM(g.name_en), ''), '分组 #' || g.group_id) AS display_name,
                       COUNT(t.type_id) AS item_count
                FROM sde_groups g
                LEFT JOIN sde_types t ON t.group_id = g.group_id AND t.published = 1
                WHERE g.category_id = $cid
                GROUP BY g.group_id, g.name_zh, g.name_en
                HAVING COUNT(t.type_id) > 0
                ORDER BY display_name;
                """;
            cmd.Parameters.AddWithValue("$cid", tag.Id);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var gid = r.GetInt32(0);
                var name = r.GetString(1);
                var cnt = r.GetInt32(2);
                catItem.Items.Add(new TreeViewItem
                {
                    Header = $"{name} ({cnt:N0})",
                    Tag = new TreeNodeTag(TreeNodeKind.Group, gid, name, cnt, tag.DisplayName)
                });
            }
        }
        catch
        {
            // 忽略单次展开失败
        }
    }

    private void OnTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_suppressTreeSelection) return;
        if (e.NewValue is not TreeViewItem tvi || tvi.Tag is not TreeNodeTag tag)
            return;

        _selectedNode = tag;
        // 回到分类浏览时清掉搜索词（对齐 desktop/main.py L1097-L1099）
        if (!string.IsNullOrEmpty(_searchBox.Text))
            _searchBox.Clear();

        LoadItemsForNode(tag);
    }

    private void LoadItemsForNode(TreeNodeTag node)
    {
        if (node.Kind == TreeNodeKind.All)
        {
            LoadDefaultItems();
            return;
        }

        var items = node.Kind == TreeNodeKind.Group
            ? QueryItemsByGroup(node.Id, MaxRows)
            : QueryItemsByCategory(node.Id, MaxRows);

        BindItems(items);

        var pathTitle = string.IsNullOrEmpty(node.ParentCategoryName)
            ? node.DisplayName
            : $"{node.ParentCategoryName} / {node.DisplayName}";

        _titleLabel.Text = node.ItemCount > items.Count
            ? $"{pathTitle} · 共 {node.ItemCount:N0} 个物品（显示前 {items.Count:N0} 个）"
            : $"{pathTitle} · 共 {items.Count:N0} 个物品";
        _countText.Text = items.Count == 0
            ? "该分组暂无物品"
            : $"显示 {items.Count:N0} 条（上限 {MaxRows} 条）";
    }

    private void LoadDefaultItems()
    {
        var items = QueryItemsBySearch("", MaxRows);
        BindItems(items);

        if (items.Count == 0)
        {
            _titleLabel.Text = "暂无 SDE 物品数据：请到「设置与维护 → 设置」下载并导入最新 SDE";
            _countText.Text = "暂无数据（请到「设置与维护 → 设置」导入 SDE）";
        }
        else
        {
            _titleLabel.Text = "选择左侧分组或按 Ctrl+F 搜索，选中物品查看下方详情";
            _countText.Text = $"显示 {items.Count:N0} 条（上限 {MaxRows} 条）";
        }
    }

    private void BindItems(List<ItemVm> items)
    {
        var prevId = _currentItem?.TypeId;
        _grid.ItemsSource = items;

        if (items.Count == 0)
        {
            UpdateDetailPanel(null);
            return;
        }

        var keep = prevId.HasValue ? items.FirstOrDefault(x => x.TypeId == prevId.Value) : null;
        if (keep is not null)
        {
            _grid.SelectedItem = keep;
        }
        else
        {
            UpdateDetailPanel(null);
        }
    }

    private void UpdateDetailPanel(ItemVm? vm)
    {
        _currentItem = vm;
        _hubCards.Visibility=vm?.TypeId==44992?Visibility.Collapsed:Visibility.Visible;
        _plexCard.Visibility=vm?.TypeId==44992?Visibility.Visible:Visibility.Collapsed;
        _copyHint.Text = "";

        if (vm is null)
        {
            _detailIcon.Source = null;
            _detailNameZh.Text = "未选中物品";
            _detailNameEn.Text = "选择物品查看属性与吉他、艾玛盘口。伊甸币显示全球专用市场。";
            _btnCopyName.IsEnabled = false;
            _btnCopyEn.IsEnabled = false;
            _btnCopyId.IsEnabled = false;
            _valTypeId.Text = "—";
            _valCategoryGroup.Text = "—";
            _valVolume.Text = "—";
            _valAvgPrice.Text = "—";
            _valAdjPrice.Text = "—";
            _jitaSellText.Text = "卖一：—";
            _jitaBuyText.Text = "买一：—";
            _jitaMetaText.Text = "未选中";
            _amarrSellText.Text = "卖一：—";
            _amarrBuyText.Text = "买一：—";
            _amarrMetaText.Text = "未选中";
            return;
        }

        _detailIcon.Source = vm.Icon;
        _detailNameZh.Text = string.IsNullOrWhiteSpace(vm.NameZh) ? vm.NameEn : vm.NameZh;
        _detailNameEn.Text = string.IsNullOrWhiteSpace(vm.NameEn) ? "—" : vm.NameEn;
        _btnCopyName.IsEnabled = true;
        _btnCopyEn.IsEnabled = !string.IsNullOrWhiteSpace(vm.NameEn);
        _btnCopyId.IsEnabled = true;

        _valTypeId.Text = vm.TypeId.ToString();
        _valCategoryGroup.Text = string.IsNullOrWhiteSpace(vm.CategoryName)
            ? (string.IsNullOrWhiteSpace(vm.GroupName) ? "—" : vm.GroupName)
            : $"{vm.CategoryName} / {vm.GroupName}";

        _valVolume.Text = vm.PackagedVolume > 0 && Math.Abs(vm.PackagedVolume - vm.Volume) > 0.0001
            ? $"{vm.Volume:N2} m³ / 打包 {vm.PackagedVolume:N2} m³"
            : $"{vm.EffectiveVolume:N2} m³";

        _valAvgPrice.Text = FormatIskWithShort(vm.AveragePrice);
        _valAdjPrice.Text = FormatIskWithShort(vm.AdjustedPrice);

        if(vm.TypeId==44992)
        {
            var book=_services.Db.PlexBook();
            _plexSell.Text=book.Sell is double sell?$"卖一：{sell:N2} ISK":"卖一：暂无数据";
            _plexBuy.Text=book.Buy is double buy?$"买一：{buy:N2} ISK":"买一：暂无数据";
            _plexTime.Text=book.Time>0?DateTimeOffset.FromUnixTimeSeconds(book.Time).ToLocalTime().ToString("MM-dd HH:mm"):"未同步";
            return;
        }
        var (jita, amarr) = QueryHubSnapshots(vm.TypeId);
        RenderHubSnapshot(jita, _jitaSellText, _jitaBuyText, _jitaMetaText);
        RenderHubSnapshot(amarr, _amarrSellText, _amarrBuyText, _amarrMetaText);
    }

    private static void RenderHubSnapshot(HubSnapshot snap, TextBlock sellBlock, TextBlock buyBlock, TextBlock metaBlock)
    {
        if (!snap.HasSynced)
        {
            sellBlock.Text = "卖一：—";
            buyBlock.Text = "买一：—";
            metaBlock.Text = "尚未同步盘口";
            return;
        }

        sellBlock.Text = snap.LowestSell.HasValue
            ? $"卖一：{FormatIskShort(snap.LowestSell.Value)}  （余 {snap.SellQty:N0} · {snap.SellCount} 单）"
            : "卖一：当前无卖单";
        buyBlock.Text = snap.HighestBuy.HasValue
            ? $"买一：{FormatIskShort(snap.HighestBuy.Value)}  （求 {snap.BuyQty:N0} · {snap.BuyCount} 单）"
            : "买一：当前无买单";
        metaBlock.Text = $"本地盘口 · 共 {snap.SellCount + snap.BuyCount} 单";
    }

    private void CopyCurrentText(string? text, string hint)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            Clipboard.SetText(text);
            _copyHint.Text = hint;
        }
        catch
        {
            _copyHint.Text = "剪贴板忙";
        }
    }

    private List<ItemVm> QueryItemsBySearch(string query, int limit)
    {
        try
        {
            using var conn = OpenReadOnly();
            using var cmd = conn.CreateCommand();
            var trimmed = (query ?? "").Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                cmd.CommandText = """
                    SELECT t.type_id, t.name_zh, t.name_en,
                           COALESCE(NULLIF(TRIM(g.name_zh), ''), NULLIF(TRIM(g.name_en), ''), ''),
                           COALESCE(NULLIF(TRIM(c.name_zh), ''), NULLIF(TRIM(c.name_en), ''), ''),
                           t.volume, t.packaged_volume,
                           CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE t.volume END,
                           p.average_price, p.adjusted_price
                    FROM active_item_types t
                    LEFT JOIN sde_groups g ON g.group_id = t.group_id
                    LEFT JOIN sde_categories c ON c.category_id = g.category_id
                    LEFT JOIN market_prices p ON p.type_id = t.type_id
                    WHERE t.published = 1
                    ORDER BY t.type_id
                    LIMIT $lim;
                    """;
                cmd.Parameters.AddWithValue("$lim", limit);
            }
            else if (int.TryParse(trimmed, out var exactId))
            {
                cmd.CommandText = """
                    SELECT t.type_id, t.name_zh, t.name_en,
                           COALESCE(NULLIF(TRIM(g.name_zh), ''), NULLIF(TRIM(g.name_en), ''), ''),
                           COALESCE(NULLIF(TRIM(c.name_zh), ''), NULLIF(TRIM(c.name_en), ''), ''),
                           t.volume, t.packaged_volume,
                           CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE t.volume END,
                           p.average_price, p.adjusted_price
                    FROM active_item_types t
                    LEFT JOIN sde_groups g ON g.group_id = t.group_id
                    LEFT JOIN sde_categories c ON c.category_id = g.category_id
                    LEFT JOIN market_prices p ON p.type_id = t.type_id
                    WHERE t.type_id = $id OR t.name_zh LIKE $like OR t.name_en LIKE $like
                    ORDER BY CASE WHEN t.type_id = $id THEN 0 ELSE 1 END, t.published DESC, t.type_id
                    LIMIT $lim;
                    """;
                cmd.Parameters.AddWithValue("$id", exactId);
                cmd.Parameters.AddWithValue("$like", $"%{trimmed}%");
                cmd.Parameters.AddWithValue("$lim", limit);
            }
            else
            {
                cmd.CommandText = """
                    SELECT t.type_id, t.name_zh, t.name_en,
                           COALESCE(NULLIF(TRIM(g.name_zh), ''), NULLIF(TRIM(g.name_en), ''), ''),
                           COALESCE(NULLIF(TRIM(c.name_zh), ''), NULLIF(TRIM(c.name_en), ''), ''),
                           t.volume, t.packaged_volume,
                           CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE t.volume END,
                           p.average_price, p.adjusted_price
                    FROM active_item_types t
                    LEFT JOIN sde_groups g ON g.group_id = t.group_id
                    LEFT JOIN sde_categories c ON c.category_id = g.category_id
                    LEFT JOIN market_prices p ON p.type_id = t.type_id
                    WHERE t.name_zh LIKE $like OR t.name_en LIKE $like
                       OR g.name_zh LIKE $like OR g.name_en LIKE $like
                       OR c.name_zh LIKE $like OR c.name_en LIKE $like
                    ORDER BY t.published DESC, t.type_id
                    LIMIT $lim;
                    """;
                cmd.Parameters.AddWithValue("$like", $"%{trimmed}%");
                cmd.Parameters.AddWithValue("$lim", limit);
            }

            return ReadItemVms(cmd);
        }
        catch
        {
            return [];
        }
    }

    private List<ItemVm> QueryItemsByCategory(int categoryId, int limit)
    {
        try
        {
            using var conn = OpenReadOnly();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT t.type_id, t.name_zh, t.name_en,
                       COALESCE(NULLIF(TRIM(g.name_zh), ''), NULLIF(TRIM(g.name_en), ''), ''),
                       COALESCE(NULLIF(TRIM(c.name_zh), ''), NULLIF(TRIM(c.name_en), ''), ''),
                       t.volume, t.packaged_volume,
                       CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE t.volume END,
                       p.average_price, p.adjusted_price
                FROM active_item_types t
                INNER JOIN sde_groups g ON g.group_id = t.group_id
                LEFT JOIN sde_categories c ON c.category_id = g.category_id
                LEFT JOIN market_prices p ON p.type_id = t.type_id
                WHERE t.published = 1 AND g.category_id = $cid
                ORDER BY g.name_zh, t.name_zh, t.type_id
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$cid", categoryId);
            cmd.Parameters.AddWithValue("$lim", limit);
            return ReadItemVms(cmd);
        }
        catch
        {
            return [];
        }
    }

    private List<ItemVm> QueryItemsByGroup(int groupId, int limit)
    {
        try
        {
            using var conn = OpenReadOnly();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT t.type_id, t.name_zh, t.name_en,
                       COALESCE(NULLIF(TRIM(g.name_zh), ''), NULLIF(TRIM(g.name_en), ''), ''),
                       COALESCE(NULLIF(TRIM(c.name_zh), ''), NULLIF(TRIM(c.name_en), ''), ''),
                       t.volume, t.packaged_volume,
                       CASE WHEN t.packaged_volume > 0 THEN t.packaged_volume ELSE t.volume END,
                       p.average_price, p.adjusted_price
                FROM active_item_types t
                LEFT JOIN sde_groups g ON g.group_id = t.group_id
                LEFT JOIN sde_categories c ON c.category_id = g.category_id
                LEFT JOIN market_prices p ON p.type_id = t.type_id
                WHERE t.published = 1 AND t.group_id = $gid
                ORDER BY t.name_zh, t.type_id
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$gid", groupId);
            cmd.Parameters.AddWithValue("$lim", limit);
            return ReadItemVms(cmd);
        }
        catch
        {
            return [];
        }
    }

    private List<ItemVm> ReadItemVms(SqliteCommand cmd)
    {
        var list = new List<ItemVm>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var typeId = r.GetInt32(0);
            list.Add(new ItemVm(
                typeId,
                r.GetString(1),
                r.GetString(2),
                r.GetString(3),
                r.GetString(4),
                r.GetDouble(5),
                r.GetDouble(6),
                r.GetDouble(7),
                r.IsDBNull(8) ? null : r.GetDouble(8),
                r.IsDBNull(9) ? null : r.GetDouble(9)){IconLoader=_services.GetIconImage});
        }
        return list;
    }

    private (HubSnapshot Jita, HubSnapshot Amarr) QueryHubSnapshots(int typeId)
    {
        var empty = new HubSnapshot(false, null, 0, 0, null, 0, 0);
        try
        {
            using var conn = OpenReadOnly();

            var synced = new HashSet<int>();
            using (var syncCmd = conn.CreateCommand())
            {
                syncCmd.CommandText = "SELECT region_id FROM hub_sync WHERE region_id IN ($jita, $amarr);";
                syncCmd.Parameters.AddWithValue("$jita", JitaRegionId);
                syncCmd.Parameters.AddWithValue("$amarr", AmarrRegionId);
                using var sr = syncCmd.ExecuteReader();
                while (sr.Read()) synced.Add(sr.GetInt32(0));
            }

            var sellMap = new Dictionary<int, (double Price, long Qty, int Count)>();
            var buyMap = new Dictionary<int, (double Price, long Qty, int Count)>();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT region_id, is_buy, MIN(price), MAX(price), SUM(qty), COUNT(*)
                    FROM hub_orders
                    WHERE type_id = $tid AND region_id IN ($jita, $amarr)
                    GROUP BY region_id, is_buy;
                    """;
                cmd.Parameters.AddWithValue("$tid", typeId);
                cmd.Parameters.AddWithValue("$jita", JitaRegionId);
                cmd.Parameters.AddWithValue("$amarr", AmarrRegionId);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var reg = r.GetInt32(0);
                    var isBuy = r.GetInt32(1) != 0;
                    var minP = r.GetDouble(2);
                    var maxP = r.GetDouble(3);
                    var qty = r.GetInt64(4);
                    var cnt = r.GetInt32(5);
                    if (isBuy)
                        buyMap[reg] = (maxP, qty, cnt);
                    else
                        sellMap[reg] = (minP, qty, cnt);
                }
            }

            HubSnapshot Build(int reg)
            {
                var hasSell = sellMap.TryGetValue(reg, out var s);
                var hasBuy = buyMap.TryGetValue(reg, out var b);
                var hasSynced = synced.Contains(reg) || hasSell || hasBuy;
                return new HubSnapshot(
                    hasSynced,
                    hasSell ? s.Price : null,
                    hasSell ? s.Qty : 0,
                    hasSell ? s.Count : 0,
                    hasBuy ? b.Price : null,
                    hasBuy ? b.Qty : 0,
                    hasBuy ? b.Count : 0);
            }

            return (Build(JitaRegionId), Build(AmarrRegionId));
        }
        catch
        {
            return (empty, empty);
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

    private static long ExecuteScalarLong(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var val = cmd.ExecuteScalar();
        return val is null || val is DBNull ? 0L : Convert.ToInt64(val);
    }

    private static string FormatIskWithShort(double? value)
    {
        if (!value.HasValue || value.Value <= 0) return "—";
        var v = value.Value;
        return FormatIskShort(v);
    }

    private static string FormatIskShort(double value)
    {
        var abs = Math.Abs(value);
        return $"{value:N2} ISK";
    }
}
