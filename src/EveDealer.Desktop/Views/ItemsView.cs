using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Text.Json;
using System.Globalization;
using EveDealer.Core.Models;
using EveDealer.Desktop.Services;
using EveDealer.Core.Services;
using EveDealer.Core.Configuration;
using HubQuote=EveDealer.Core.Storage.DealerDb.HubQuote;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

public sealed class ItemsView : UserControl
{
    private const int JitaRegionId = 10000002;
    private const int AmarrRegionId = 10000043;
    private const int MaxRows = 300;
    private readonly TextBox _filter = new() { ToolTip="按中英文筛选市场目录", Margin=new(0,0,0,6) };
    private List<MarketNode> _roots=[];
    private int _catalogVersion=-1;
    private int _page;
    private readonly Button _previous = new() { Content="上一页", Visibility=Visibility.Collapsed, Margin=new(6,0,2,0) };
    private readonly Button _next = new() { Content="下一页", Visibility=Visibility.Collapsed };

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
        AutoGenerateColumns = false, IsReadOnly = true, EnableColumnVirtualization = true, RowHeight = 32
    };

    // 右侧下方：物品详情面板
    private readonly GroupBox _detailBox = new()
    {
        Header = "物品详情", Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(10, 8, 10, 8)
    };
    private readonly TextBlock _emptyDetail = new()
    {
        Text = "选中一行查看物品属性、打包体积和市场报价。\n按 Ctrl+F 可按名称、分组或 Type ID 搜索。",
        TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
    };
    private Grid? _details;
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

    private MarketNode? _selectedNode;
    private bool _suppressTreeSelection;
    private ItemVm? _currentItem;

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
        internal long PriceStamp {get;init;}
        internal Func<int,BitmapImage?>? IconLoader {get;init;}
        public BitmapImage? Icon=>IconLoader?.Invoke(TypeId);
        public override string ToString() => $"{TypeId} {NameZh} {NameEn}";
    }

    private readonly TextBlock _source=new(){TextWrapping=TextWrapping.Wrap,Opacity=.85};

    private Task<(int Version,List<MarketNode> Groups,List<ItemVm> Items)>? _firstPage;
    private int _firstMarket;

    internal static ItemsView OpenCatalog(DesktopServices services,IHostNavigator host)
    {
        // Overlap the first local read with WPF construction. Direct global search never reads this page.
        var market=services.Db.MarketVersion;
        var load=Task.Run(()=>(services.Db.SdeVersion,ReadCatalog(services),Search(services,"",MaxRows)));
        return new ItemsView(services,host){_firstPage=load,_firstMarket=market};
    }

    public ItemsView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        VirtualizingStackPanel.SetIsVirtualizing(_categoryTree,true);
        VirtualizingStackPanel.SetVirtualizationMode(_categoryTree,VirtualizationMode.Recycling);
        VirtualizingPanel.SetCacheLength(_categoryTree, new VirtualizationCacheLength(0));
        ScrollViewer.SetCanContentScroll(_categoryTree,true);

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
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(292), MinWidth = 200 });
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

    }

    private UIElement BuildLeftTreePane()
    {
        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var fold=new Button { Content="全部收起",Padding=new(6,2,6,2),Margin=new(0,0,0,5) };
        fold.Click+=(_,_)=>{
            _filter.Clear();
            foreach(var row in _categoryTree.Items.OfType<TreeViewItem>())row.IsExpanded=false;
        };
        var all=new Button { Content="全部物品",ToolTip="返回全部市场物品",Padding=new(6,2,6,2),Margin=new(0,0,4,5) };
        all.Click+=(_,_)=>{
            _filter.Clear();
            if(_categoryTree.SelectedItem is TreeViewItem selected)selected.IsSelected=false;
            _selectedNode=null;
            ClearSearch();
        };
        var title=new DockPanel { Children={fold,all,new TextBlock {Text="市场目录",FontWeight=FontWeights.SemiBold,Margin=new(4)}} };
        DockPanel.SetDock(fold,Dock.Right);
        DockPanel.SetDock(all,Dock.Right);
        var label=new Label{Content="筛选",Target=_filter,Padding=new(2,4,6,2)};
        label.SetResourceReference(Control.ForegroundProperty,"TextPrimaryBrush");
        var header=new StackPanel {Children={title,new DockPanel{Children={label,_filter}}}};
        _filter.TextChanged+=(_,_)=>ShowGroups();
        Grid.SetRow(header, 0);
        leftGrid.Children.Add(header);

        _categoryTree.SetResourceReference(Control.BackgroundProperty, "PanelBgBrush");
        _categoryTree.SetResourceReference(Control.BorderBrushProperty, "BorderBrushMain");
        ScrollViewer.SetHorizontalScrollBarVisibility(_categoryTree,ScrollBarVisibility.Disabled);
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
            Text = "全库搜索（中英文名、分组、Type ID）",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });

        _searchBox.ToolTip="Ctrl+F 全库搜索 · ↑↓ 选择 · Enter 确认 · Esc 返回原分组和页码";
        AttachSuggestions(_searchBox,_services,ExecuteSearch);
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
                await host.RunReadAsync("刷新物品价格",(progress,ct)=>Task.Run(async ()=>{
                    progress.Report(("更新全服均价与调整价…",5));
                    var prices=_services.MarketSync.SyncGlobalPricesAsync(ct);
                    if(id==44992)
                        await Task.WhenAll(prices,_services.MarketSync.SyncPlexAsync(ct,force:true));
                    else if(id is >0)
                        await Task.WhenAll(prices,
                            _services.MarketSync.SyncHubOrdersAsync(JitaRegionId,2,ct:ct,typeId:id),
                            _services.MarketSync.SyncHubOrdersAsync(AmarrRegionId,2,ct:ct,typeId:id));
                    int count=await prices;
                    progress.Report(($"物价已更新 · 全服 {count:N0} 项"+(id==null?"":$" · 物品 #{id}"),100));
                },ct), resourceKey: $"item-price:{id}");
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
        _previous.Click+=(_,_)=>{if(_selectedNode!=null && _page>0)LoadItemsForNode(_selectedNode,_page-1);};
        _next.Click+=(_,_)=>{if(_selectedNode!=null)LoadItemsForNode(_selectedNode,_page+1);};
        bar.Children.Add(_previous);
        bar.Children.Add(_next);
        Grid.SetRow(bar, 0);
        rightGrid.Children.Add(bar);

        // 2. 分组/搜索结果标题栏（对齐 main.py self.title_label）
        Grid.SetRow(_titleLabel, 1);
        _titleLabel.TextWrapping=TextWrapping.Wrap;
        rightGrid.Children.Add(_titleLabel);

        // 3. 物品列表 DataGrid
        BusinessWorkspace.UseFlatRows(_grid);
        // Prefetch a few rows ahead without retaining a second set behind the viewport.
        VirtualizingPanel.SetCacheLength(_grid, new VirtualizationCacheLength(0, 0.25));
        BuildItemsGridColumns();
        var cell=PilotHubView.CenteredCell();
        foreach(var column in _grid.Columns.OfType<DataGridTextColumn>())column.ElementStyle=cell;
        _grid.SelectionChanged += (_, _) => UpdateDetailPanel(_grid.SelectedItem as ItemVm);
        Grid.SetRow(_grid, 2);
        rightGrid.Children.Add(_grid);

        // 4. 底部内嵌「物品详情」面板（禁止双击跳转自造页）
        // Keep the table viewport stable while the first selection builds the detail controls.
        _detailBox.MinHeight = 208;
        _emptyDetail.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _detailBox.Content = _emptyDetail;
        Grid.SetRow(_detailBox, 3);
        rightGrid.Children.Add(_detailBox);

        return rightGrid;
    }

    private void BuildItemsGridColumns()
    {
        static Binding Value(string name) => new(name) { Mode = BindingMode.OneTime };
        var identity = new FrameworkElementFactory(typeof(StackPanel));
        identity.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        identity.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        var imgFactory = new FrameworkElementFactory(typeof(Image));
        imgFactory.SetBinding(Image.SourceProperty, Value(nameof(ItemVm.Icon)));
        imgFactory.SetValue(FrameworkElement.WidthProperty, 24.0);
        imgFactory.SetValue(FrameworkElement.HeightProperty, 24.0);
        imgFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        imgFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        imgFactory.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.HighQuality);
        identity.AppendChild(imgFactory);
        var id = new FrameworkElementFactory(typeof(TextBlock));
        id.SetBinding(TextBlock.TextProperty, Value(nameof(ItemVm.TypeId)));
        id.SetValue(MarginProperty, new Thickness(6,0,0,0));
        id.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        identity.AppendChild(id);
        _grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = "Type ID", Width = 121, SortMemberPath = nameof(ItemVm.TypeId),
            ClipboardContentBinding = new Binding(nameof(ItemVm.TypeId)),
            CellTemplate = new DataTemplate { VisualTree = identity }
        });
        _grid.Columns.Add(new DataGridTextColumn { Header = "中文名", Binding = Value(nameof(ItemVm.NameZh)), Width = 220 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "英文名", Binding = Value(nameof(ItemVm.NameEn)), Width = 220 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "所属分组", Binding = Value(nameof(ItemVm.GroupName)), Width = 160 });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "体积 (m³)",
            Binding = new Binding(nameof(ItemVm.EffectiveVolume)) { Mode = BindingMode.OneTime, StringFormat = "N2" },
            Width = 100
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "全服均价 (ISK)",
            Binding = new Binding(nameof(ItemVm.AveragePrice)) { Mode = BindingMode.OneTime, StringFormat = "N2", TargetNullValue = "—" },
            Width = 135
        });
    }

    private Grid BuildDetailPanel()
    {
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
        infoStack.Children.Add(_source);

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

        return outer;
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
        _firstPage=null;
        LoadTreeRoots();
        _searchBox.Text = query ?? "";
        ExecuteSearch();
    }

    internal async void ShowCatalog()
    {
        if(_firstPage is {IsCompleted:false} first)
        {
            _titleLabel.Text="正在读取本地市场目录…";
            try { await first; }
            catch(Exception ex) when(ex is SqliteException or JsonException) { /* RefreshList retries through the normal query path. */ }
            if(_firstPage!=first)return;
        }
        RefreshList();
    }

    public void RefreshList()
    {
        if(_firstPage is {} first)
        {
            _firstPage=null;
            try
            {
                var page=first.GetAwaiter().GetResult();
                if(_selectedNode==null && _searchBox.Text.Length==0 && _firstMarket==_services.Db.MarketVersion &&
                    page.Version==_services.Db.SdeVersion)
                {
                    _roots=page.Groups;
                    _catalogVersion=page.Version;
                    ShowGroups();
                    BindDefault(page.Items);
                    return;
                }
            }
            catch(Exception ex) when(ex is SqliteException or JsonException) { /* Retry using the normal per-query error displays. */ }
        }
        LoadTreeRoots();

        var q = (_searchBox.Text ?? "").Trim();
        if (!string.IsNullOrEmpty(q))
        {
            ExecuteSearch();
        }
        else if (_selectedNode is not null)
        {
            LoadItemsForNode(_selectedNode,_page);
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

        if (!_searching) _beforeSearch = _currentItem?.TypeId;
        _searching = true;
        _searchQueryCount++;
        List<ItemVm> items;
        try {items=Search(_services,query,MaxRows);}
        catch(SqliteException){BindItems([]);_titleLabel.Text="物品查询失败，请检查本地数据库后重试。";_countText.Text="";return;}
        BindItems(items);
        if(items.Count==1 || (items.Count>0 && items[0].TypeId.ToString()==query))_grid.SelectedIndex=0;

        _titleLabel.Text = items.Count > 0
            ? $"搜索「{query}」· 找到 {items.Count:N0} 个物品（显示最多 {MaxRows} 个）"
            : $"搜索「{query}」· 没有找到物品";
        _countText.Text = items.Count == 0
            ? "未匹配到物品"
            : $"显示 {items.Count:N0} 条（上限 {MaxRows} 条）";
    }

    private int? _beforeSearch;
    private bool _searching;

    private void ClearSearch()
    {
        var restore=_searching?_beforeSearch:null;
        _searching=false;
        _searchBox.Clear();
        if (_selectedNode is not null)
        {
            LoadItemsForNode(_selectedNode,_page);
        }
        else
        {
            LoadDefaultItems();
        }
        if(restore.HasValue && _grid.Items.Cast<ItemVm>().FirstOrDefault(row=>row.TypeId==restore) is {} item)
        {
            _grid.SelectedItem=item;
            _grid.ScrollIntoView(item);
        }
    }

    private sealed class MarketNode(SdeMarketGroup group)
    {
        public SdeMarketGroup Group { get; } = group;
        public List<MarketNode> Children { get; } = [];
        public List<int> MarketIds { get; } = [];
        public int Count;
        public int Sample;
        public int RootId = group.Id;
        public string Path = group.Name;
        public bool Matches(string query) =>
            Group.Name.Contains(query,StringComparison.OrdinalIgnoreCase) ||
            Group.English.Contains(query,StringComparison.OrdinalIgnoreCase);
    }

    // Upgrades can have a complete type database but no market hierarchy until the next SDE import.
    private static readonly Lazy<SdeMarketGroup[]> BuiltInGroups=new(() =>
    {
        using var stream=typeof(ItemsView).Assembly.GetManifestResourceStream("market-groups.json")!;
        return JsonSerializer.Deserialize<SdeMarketGroup[]>(stream)!;
    });

    private static List<MarketNode> ReadCatalog(DesktopServices services)
    {
        var stored=services.Db.GetSdeMeta("market_groups");
        var groups=stored.Length==0 ? BuiltInGroups.Value : JsonSerializer.Deserialize<SdeMarketGroup[]>(stored);
        var nodes=new Dictionary<int,MarketNode>();
        foreach(var group in groups ?? throw new JsonException())
            if(group is null || group.Id<=0 || string.IsNullOrWhiteSpace(group.Name) || !nodes.TryAdd(group.Id,new MarketNode(group)))
                throw new JsonException("市场分组无效。");
        using var conn=OpenReadOnly(services);
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT market_group_id,COUNT(*),MIN(type_id) FROM catalog_item_types
            WHERE market_group_id>0 GROUP BY market_group_id
            """;
        using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            int id=rows.GetInt32(0), count=rows.GetInt32(1), sample=rows.GetInt32(2);
            if(!nodes.TryGetValue(id,out var node))
            {
                // Keep items from newer SDE versions reachable when only the bundled tree is available.
                nodes.TryAdd(-1,new(new(-1,0,"其他市场分组","Other",0)));
                nodes[id]=node=new(new(id,-1,$"市场分组 #{id}","",0));
            }
            for(int depth=0; ; depth++)
            {
                node.MarketIds.Add(id);
                node.Count+=count;
                if(node.Sample==0)node.Sample=sample;
                if(node.Group.ParentId==0)break;
                if(depth>=64 || !nodes.TryGetValue(node.Group.ParentId,out node))
                    throw new JsonException("市场目录层级无效。");
            }
        }

        var roots=new List<MarketNode>();
        var chinese=StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"),true);
        var populated=nodes.Values.Where(n=>n.Count>0)
            .OrderBy(n=>char.IsAsciiLetterOrDigit(n.Group.Name.FirstOrDefault()) ? 0 : 1)
            .ThenBy(n=>n.Group.Name,chinese).ThenBy(n=>n.Group.Id);
        foreach(var node in populated)
        {
            var parent=node.Group.ParentId;
            (parent==0 ? roots : nodes[parent].Children).Add(node);
            while(parent!=0)
            {
                var ancestor=nodes[parent].Group;
                node.RootId=ancestor.Id;
                node.Path=ancestor.Name+" / "+node.Path;
                parent=ancestor.ParentId;
            }
        }
        return roots;
    }

    private void LoadTreeRoots()
    {
        int version=_services.Db.SdeVersion;
        if(_catalogVersion==version && _roots.Count>0)return;
        _selectedNode=null;
        try
        {
            _roots=ReadCatalog(_services);
            _catalogVersion=version;
            ShowGroups();
        }
        catch(Exception ex) when(ex is SqliteException or JsonException)
        {
            _catalogVersion=-1;
            _roots=[];
            _categoryTree.ItemsSource=new[] { "目录读取失败，请重新导入 SDE" };
        }
    }

    private static readonly Geometry SkinIcon=(Geometry)Geometry.Parse("M4 0 H16 L12 6 H0 Z M5 8 H13 L15 5 H18 L14 11 H3 Z").GetAsFrozen();
    private static readonly Geometry FolderIcon=(Geometry)Geometry.Parse("M0 2 H6 L8 4 H16 V14 H0 Z").GetAsFrozen();

    private FrameworkElement MarketIcon(MarketNode node)
    {
        var type=node.Group.IconType;
        var icon=type>0 ? _services.GetIconImage(type) : null;
        if(node.Group.Id!=1659 && node.RootId!=1954)icon??=_services.GetIconImage(node.Sample);
        if(icon!=null)return new Image{Width=14,Height=14,Source=icon,Stretch=Stretch.Uniform};
        // The local item pack does not include individual ship SKINs.
        var glyph=new System.Windows.Shapes.Path {Width=13,Height=12,Stretch=Stretch.Uniform,
            Data=node.RootId==1954 ? SkinIcon : FolderIcon};
        glyph.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,"TextMutedBrush");
        return glyph;
    }

    private void ShowGroups()
    {
        var query=_filter.Text.Trim();
        _suppressTreeSelection=true;
        try
        {
            if(_roots.Count==0)
            {
                _categoryTree.ItemsSource=new[]{"暂无市场目录，请在设置中更新 SDE"};
                return;
            }
            var matched=new HashSet<MarketNode>();
            TreeViewItem? selection=null;
            bool Keep(MarketNode node)
            {
                bool keep=node.Matches(query);
                if(!keep)foreach(var child in node.Children)keep|=Keep(child);
                if(keep)matched.Add(node);
                return keep;
            }
            TreeViewItem Row(MarketNode node,bool filtering)
            {
                var group=node.Group;
                var image=MarketIcon(node);
                image.Margin=new(0,0,5,0);
                var header=new DockPanel {LastChildFill=true,Background=Brushes.Transparent};
                header.Children.Add(image);
                var label=new TextBlock {Text=group.Name,VerticalAlignment=VerticalAlignment.Center,
                    TextTrimming=TextTrimming.CharacterEllipsis};
                header.Children.Add(label);
                var row=new TreeViewItem {Header=header,Tag=node,ToolTip=$"{node.Path}  ·  {node.Count:N0} 个物品",
                    Padding=new(2,2,4,2),HorizontalContentAlignment=HorizontalAlignment.Stretch};
                row.Selected+=(_,e)=>{if(e.OriginalSource==row)label.SetResourceReference(TextBlock.ForegroundProperty,SystemColors.HighlightTextBrushKey);};
                row.Unselected+=(_,e)=>{if(e.OriginalSource==row)label.ClearValue(TextBlock.ForegroundProperty);};
                System.Windows.Automation.AutomationProperties.SetName(row,group.Name);
                header.PreviewMouseLeftButtonDown+=(_,e)=>{
                    e.Handled=true;
                    if(e.ClickCount!=1)return;
                    bool reselect=row.IsSelected;
                    row.Focus();
                    row.IsSelected=true;
                    if(reselect && _searchBox.Text.Length>0)ClearSearch();
                    if(row.HasItems)row.IsExpanded=!row.IsExpanded;
                };
                if(node==_selectedNode)selection=row;
                bool expand=filtering && !node.Matches(query);
                bool restorePath=query.Length==0 && _selectedNode!=null && _selectedNode!=node &&
                    node.MarketIds.Contains(_selectedNode.MarketIds[0]);
                if(node.Children.Count>0)
                {
                    row.Items.Add("…");
                    row.Expanded+=(_,e)=>{
                        if(e.OriginalSource!=row || row.Items[0] is not string)return;
                        row.Items.Clear();
                        foreach(var child in node.Children)
                            if(!expand || matched.Contains(child))row.Items.Add(Row(child,expand));
                    };
                    row.Collapsed+=(_,e)=>{
                        if(e.OriginalSource!=row)return;
                        row.Items.Clear();
                        row.Items.Add("…");
                    };
                    row.IsExpanded=expand || restorePath;
                }
                return row;
            }
            var roots=_roots.Where(n=>query.Length==0 || Keep(n)).Select(n=>Row(n,query.Length>0)).ToList();
            _categoryTree.ItemsSource=roots.Count==0 ? new[]{"没有匹配的市场目录"} : roots;
            if(selection!=null)selection.IsSelected=true;
        }
        finally{_suppressTreeSelection=false;}
    }

    private void OnTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_suppressTreeSelection || e.NewValue is not TreeViewItem { Tag: MarketNode node })return;
        _selectedNode=node;
        _searching=false;
        _searchBox.Clear();
        LoadItemsForNode(node);
    }

    private void LoadItemsForNode(MarketNode node,int page=0)
    {
        _page=Math.Clamp(page,0,(node.Count-1)/MaxRows);
        int offset=_page*MaxRows;
        List<ItemVm> items;
        try {items=Search(_services,"",MaxRows,node.MarketIds,offset);}
        catch(SqliteException){BindItems([]);_titleLabel.Text="市场分组读取失败，请重试。";_countText.Text="";return;}
        BindItems(items);
        _titleLabel.Text=$"{node.Path} · 共 {node.Count:N0} 个物品";
        _countText.Text=items.Count==0 ? "该分组暂无物品" : $"显示 {offset+1:N0}–{offset+items.Count:N0} 条";
        if(node.Count>MaxRows)
        {
            _previous.Visibility=_next.Visibility=Visibility.Visible;
            _previous.IsEnabled=_page>0;
            _next.IsEnabled=offset+items.Count<node.Count;
        }
    }

    private void LoadDefaultItems()
    {
        List<ItemVm> items;
        try {items=Search(_services,"",MaxRows);}
        catch(SqliteException){BindItems([]);_titleLabel.Text="市场目录读取失败，请检查本地数据库后重试。";_countText.Text="";return;}
        BindDefault(items);
    }

    private void BindDefault(List<ItemVm> items)
    {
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
        _previous.Visibility=_next.Visibility=Visibility.Collapsed;
        var prevId = _currentItem?.TypeId;
        var sorts=_grid.Items.SortDescriptions.ToArray();
        _grid.ItemsSource = items;
        foreach(var sort in sorts)_grid.Items.SortDescriptions.Add(sort);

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
        if (vm is null)
        {
            _detailIcon.Source = null;
            _detailBox.Content = _emptyDetail;
            return;
        }

        _details ??= BuildDetailPanel();
        _detailBox.Content = _details;
        _hubCards.Visibility=vm.TypeId==44992?Visibility.Collapsed:Visibility.Visible;
        _plexCard.Visibility=vm.TypeId==44992?Visibility.Visible:Visibility.Collapsed;
        _copyHint.Text = "";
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
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _source.Text="全服 · "+MarketFreshness.Label(MarketFreshness.Daily(vm.PriceStamp,now),vm.PriceStamp);
        if(_services.ExtendedStore.GetCustomPrice(vm.TypeId) is double custom)
            _source.Text+=$"    手动估价 {custom:N2} ISK（不替代盘口）";

        if(vm.TypeId==44992)
        {
            var book=_services.Db.PlexBook();
            _plexSell.Text=PlexQuote("卖一",book.Sell);
            _plexBuy.Text=PlexQuote("买一",book.Buy);
            _plexSell.TextWrapping=_plexBuy.TextWrapping=TextWrapping.Wrap;
            _plexCard.ToolTip="按当前单价乘以 500 估算，未计订单深度和税费。";
            _plexTime.Text=MarketFreshness.Label(MarketFreshness.Hub(JitaRegionId,book.Time,now),book.Time);
            return;
        }
        try
        {
            var quotes=_services.Db.LoadHubQuotes([vm.TypeId],[JitaRegionId,AmarrRegionId],detail:true)[vm.TypeId];
            RenderHubSnapshot(quotes[JitaRegionId],JitaRegionId,_jitaSellText,_jitaBuyText,_jitaMetaText);
            RenderHubSnapshot(quotes[AmarrRegionId],AmarrRegionId,_amarrSellText,_amarrBuyText,_amarrMetaText);
        }
        catch(SqliteException)
        {
            _jitaSellText.Text=_jitaBuyText.Text=_amarrSellText.Text=_amarrBuyText.Text="—";
            _jitaMetaText.Text=_amarrMetaText.Text="盘口读取失败";
        }
    }

    private static void RenderHubSnapshot(HubQuote snap,int region, TextBlock sellBlock, TextBlock buyBlock, TextBlock metaBlock)
    {
        if (snap.Stamp<=0 && snap.SellCount+snap.BuyCount==0)
        {
            sellBlock.Text = "卖一：—";
            buyBlock.Text = "买一：—";
            metaBlock.Text = "尚未同步盘口";
            return;
        }

        sellBlock.Text = snap.Sell>0
            ? $"卖一：{FormatIskShort(snap.Sell)}  （同价 {snap.BestSellVolume:N0} · 全盘 {snap.SellVolume:N0} · {snap.SellCount} 单）"
            : "卖一：当前无卖单";
        buyBlock.Text = snap.Buy>0
            ? $"买一：{FormatIskShort(snap.Buy)}  （同价 {snap.BestBuyVolume:N0} · 全盘 {snap.BuyVolume:N0} · {snap.BuyCount} 单）"
            : "买一：当前无买单";
        metaBlock.Text=MarketFreshness.Label(MarketFreshness.Hub(region,snap.Stamp,DateTimeOffset.UtcNow.ToUnixTimeSeconds()),snap.Stamp);
        metaBlock.ToolTip=$"星域 {region} · 站点 {AppConfig.Hubs[region].StationId} · 仅本站发单，成交还受最小数量限制";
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

    internal static string PlexQuote(string side,double? price)=>price is >0 && double.IsFinite(price.Value)
        ? $"{side}：{price:N2} ISK    ·    月卡（500 枚）：{price.Value*500:N2} ISK"
        : $"{side}：暂无数据    ·    月卡（500 枚）：—";

    internal static Dealer.SystemSuggestions AttachSuggestions(TextBox input,DesktopServices services,Action accepted,
        Func<bool>? enabled=null,ComboBox? assetScope=null,Func<Task<Dealer.SystemCatalog>>? systems=null)
    {
        // Read the selection on the dispatcher. The query itself runs on a worker.
        var scope=assetScope?.SelectedItem as ScopeOption;
        var suggestions=new Dealer.SystemSuggestions(input,systems,false,accepted,enabled,mixed:true,items:q=>
        {
            var selected=scope;
            if(assetScope!=null && selected==null)return [];
            return Search(services,q,8,scope:selected).Select(x=>
            {
                var name=string.IsNullOrWhiteSpace(x.NameZh)?x.NameEn:x.NameZh;
                var caption=string.IsNullOrWhiteSpace(x.NameEn)||name==x.NameEn?name:$"{name}   {x.NameEn}";
                return new Dealer.SystemSuggestions.Candidate(caption,$"ID {x.TypeId}",
                    selected==null || string.IsNullOrWhiteSpace(name)?x.TypeId.ToString():name,x.TypeId);
            }).ToArray();
        });
        if(assetScope!=null)assetScope.SelectionChanged+=(_,_)=>
        {
            suggestions.Close();
            scope=assetScope.SelectedItem as ScopeOption;
        };
        return suggestions;
    }

    internal static List<ItemVm> Search(DesktopServices services,string query,int limit,
        IReadOnlyList<int>? marketIds=null,int offset=0,ScopeOption? scope=null)
    {
        using var conn=OpenReadOnly(services);
        using var cmd=conn.CreateCommand();
        cmd.CommandText=$"""
            SELECT t.type_id,t.name_zh,t.name_en,COALESCE(NULLIF(g.name_zh,''),g.name_en,''),
                   COALESCE(NULLIF(c.name_zh,''),c.name_en,''),t.volume,t.packaged_volume,
                   CASE WHEN t.packaged_volume>0 THEN t.packaged_volume ELSE t.volume END,
                   p.average_price,p.adjusted_price,p.updated_at
            FROM {(scope==null?"catalog_item_types":"sde_types")} t
            LEFT JOIN sde_groups g ON g.group_id=t.group_id
            LEFT JOIN sde_categories c ON c.category_id=g.category_id
            LEFT JOIN market_prices p ON p.type_id=t.type_id
            """;
        cmd.Parameters.AddWithValue("$lim",limit);
        if(marketIds!=null)
        {
            cmd.CommandText+=" WHERE t.market_group_id>0 AND t.market_group_id IN (SELECT value FROM json_each($ids))"+
                " ORDER BY t.name_zh,t.type_id LIMIT $lim OFFSET $offset";
            cmd.Parameters.AddWithValue("$ids",JsonSerializer.Serialize(marketIds));
            cmd.Parameters.AddWithValue("$offset",offset);
            return ReadItemVms(cmd,services);
        }
        if(query.Length==0)
        {
            cmd.CommandText+=" WHERE t.market_group_id>0 ORDER BY t.type_id LIMIT $lim";
            return ReadItemVms(cmd,services);
        }
        cmd.CommandText+=" WHERE ";
        if(scope!=null)
        {
            cmd.CommandText+="t.type_id IN (SELECT type_id FROM assets WHERE type_id<>29668";
            if(scope.OwnerType!=null)
            {
                cmd.CommandText+=" AND owner_type=$kind";
                cmd.Parameters.AddWithValue("$kind",scope.OwnerType);
            }
            if(scope.OwnerId is long idOwner)
            {
                cmd.CommandText+=" AND owner_id=$owner";
                cmd.Parameters.AddWithValue("$owner",idOwner);
            }
            cmd.CommandText+=") AND ";
        }
        cmd.CommandText+="""
            (t.type_id=$id OR CAST(t.type_id AS TEXT) LIKE $prefix OR
                   t.name_zh LIKE $like OR t.name_en LIKE $like OR g.name_zh LIKE $like OR
                   g.name_en LIKE $like OR c.name_zh LIKE $like OR c.name_en LIKE $like)
            ORDER BY CASE WHEN t.type_id=$id THEN 0 WHEN t.name_zh=$q OR t.name_en=$q COLLATE NOCASE THEN 1
                     WHEN t.name_zh LIKE $prefix OR t.name_en LIKE $prefix OR CAST(t.type_id AS TEXT) LIKE $prefix THEN 2
                     ELSE 3 END,t.type_id LIMIT $lim
            """;
        cmd.Parameters.AddWithValue("$q",query);
        cmd.Parameters.AddWithValue("$id",int.TryParse(query,out var id)?id:-1);
        cmd.Parameters.AddWithValue("$prefix",query+"%");
        cmd.Parameters.AddWithValue("$like","%"+query+"%");
        return ReadItemVms(cmd,services);
    }

    private static List<ItemVm> ReadItemVms(SqliteCommand cmd,DesktopServices services)
    {
        var list = new List<ItemVm>();
        Func<int,BitmapImage?> loader=services.GetIconImage;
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
                r.IsDBNull(9) ? null : r.GetDouble(9)){IconLoader=loader,PriceStamp=r.IsDBNull(10)?0:r.GetInt64(10)});
        }
        return list;
    }

    private static SqliteConnection OpenReadOnly(DesktopServices services)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = services.Db.DbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Default,
            DefaultTimeout = 10
        }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        return conn;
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
