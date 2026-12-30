using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace EveDealer.Desktop.Views;

internal sealed class BusinessWorkspace : DockPanel
{
    internal static void BindSearch(UserControl page, TextBox input, Action? apply = null, Action? clear = null)
    {
        System.Windows.Automation.AutomationProperties.SetAcceleratorKey(input, "Ctrl+F");
        page.CommandBindings.Add(new CommandBinding(ApplicationCommands.Find, (_, e) =>
        {
            input.Focus();
            input.SelectAll();
            e.Handled = true;
        }, (_, e) => { e.CanExecute = input.IsVisible && input.IsEnabled; e.Handled = true; }));
        if (apply == null && clear == null) return;

        // Suggestions get first choice of Enter and Escape in PreviewKeyDown.
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && apply != null) apply();
            else if (e.Key == Key.Escape)
            {
                if (clear != null) clear();
                else { input.Clear(); apply!(); }
            }
            else return;
            e.Handled = true;
        };
    }

    internal static void RefreshRows<T>(DataGrid grid, List<T> rows, Func<T, int> key) where T : class
    {
        var selected = grid.SelectedItem as T;
        var source = grid.ItemsSource as List<T>;
        if (source != null && source.SequenceEqual(rows)) return;
        if (source != null && grid.Items.SortDescriptions.Count != 0)
        {
            // Refresh the sorted view once, without clearing and reapplying its sort descriptors.
            source.Clear();
            source.AddRange(rows);
            CollectionViewSource.GetDefaultView(source).Refresh();
        }
        else
            SetSortedSource(grid, rows);
        if (selected != null)
            grid.SelectedItem = rows.FirstOrDefault(row => key(row) == key(selected));
    }

    internal static void SetSortedSource(DataGrid grid, System.Collections.IEnumerable source)
    {
        // WPF clears sorting when replacing the items source.
        var sorts = grid.Items.SortDescriptions.ToArray();
        grid.ItemsSource = source;
        foreach (var sort in sorts)
        {
            grid.Items.SortDescriptions.Add(sort);
            if (grid.Columns.FirstOrDefault(c => c.SortMemberPath == sort.PropertyName) is { } column)
                column.SortDirection = sort.Direction;
        }
    }

    // These read-only lists have neither row headers nor expandable details.
    internal static void UseFlatRows(DataGrid grid)
    {
        grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.AppendChild(new FrameworkElementFactory(typeof(DataGridCellsPresenter)));
        var template = new ControlTemplate(typeof(DataGridRow)) { VisualTree = border };
        grid.LoadingRow += (_, e) => e.Row.Template = template;
    }

    // Related tasks are normal navigation, so detached pages and pending edits keep their original instance.
    static readonly Dictionary<string, (int Width, int Height, string Next, string Also)> Routes = new()
    {
        ["物品"] = (700, 450, "价格对比", "蓝图计算"),
        ["蓝图计算"] = (700, 420, "blueprint-library", "生产规划"),
        ["blueprint-library"] = (700, 420, "instances", "研究模拟"),
        ["instances"] = (640, 360, "blueprint-library", "生产规划"),
        ["研究模拟"] = (700, 420, "blueprint-library", "蓝图计算"),
        ["生产规划"] = (700, 420, "batch", "工业项目"),
        ["batch"] = (700, 420, "生产规划", "库存"),
        ["工业项目"] = (660, 360, "overview", "生产规划"),
        ["appraisal"] = (700, 420, "库存", "价格对比"),
        ["planets"] = (700, 450, "库存", "batch"),
        ["routes"] = (700, 420, "价格对比", "利润排行"),
        ["product-analysis"] = (700, 420, "蓝图计算", "价格对比"),
        ["利润排行"] = (700, 420, "routes", "product-analysis"),
        ["价格对比"] = (700, 420, "routes", "custom-prices"),
        ["structure-market"] = (940, 510, "价格对比", "contracts"),
        ["contracts"] = (700, 420, "价格对比", "appraisal"),
        ["lp-store"] = (700, 450, "价格对比", "custom-prices"),
        ["macro-economy"] = (700, 450, "product-analysis", "价格对比"),
        ["custom-prices"] = (690, 440, "物品", "价格对比"),
        ["库存"] = (660, 380, "locations", "asset-wealth"),
        ["locations"] = (670, 380, "库存", "asset-wealth"),
        ["asset-wealth"] = (700, 460, "库存", "overview"),
        ["pilot-hub"] = (420, 460, "overview", "设置"),
        ["overview"] = (700, 460, "pilot-hub", "工业项目"),
        ["corp-director"] = (700, 440, "overview", "库存"),
        ["maintenance"] = (680, 430, "设置", "home"),
        ["设置"] = (670, 360, "maintenance", "pilot-hub"),
        ["secretary"] = (520, 380, "生产规划", "routes")
    };

    readonly Button columns = new() { Content = "列设置  ▾", Visibility = Visibility.Collapsed, ToolTip = "单击表格后选择要显示的列" };
    readonly TextBlock count = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 10, 0) };
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DataGridColumn, object> hidden = new();
    readonly HashSet<DataGrid> tables = [];
    DataGrid? active;
    string emptyHint = "";

    internal static void Attach(string route, UserControl page, TreeView nav, IHostNavigator host)
    {
        if (!Routes.TryGetValue(route, out var spec)) return;
        var items = nav.Items.OfType<TreeViewItem>().SelectMany(group => group.Items.OfType<TreeViewItem>().Prepend(group))
            .Where(x => x.Tag is string).ToDictionary(x => (string)x.Tag);
        var item = items[route];
        var group = (TreeViewItem)item.Parent;
        var body = (FrameworkElement)page.Content;
        page.Content = null;
        var workspace = new BusinessWorkspace(body, spec.Width, spec.Height, group,
            route == "appraisal" ? "精炼与估价" : item.Header.ToString()!, items[spec.Next], items[spec.Also], host);
        workspace.emptyHint = route switch
        {
            "routes" => "选择路线后扫描",
            "product-analysis" => "设置市场后计算",
            "利润排行" => "设置参数后扫描",
            "库存" or "locations" or "instances" or "工业项目" => "检查筛选与角色同步",
            "maintenance" => "可创建本地备份",
            "研究模拟" or "蓝图计算" => "选择蓝图后计算",
            "生产规划" => "先添加生产目标",
            "blueprint-library" => "检查来源与筛选",
            "物品" => "检查 SDE 与筛选",
            _ => "当前表  0 行"
        };
        page.Content = workspace;
    }

    BusinessWorkspace(FrameworkElement content, int width, int height, TreeViewItem group, string title,
        TreeViewItem next, TreeViewItem also, IHostNavigator host)
    {
        var header = new DockPanel { Margin = new(4, 0, 4, 9), Height = 37 };
        SetDock(header, Dock.Top);
        Children.Add(header);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        SetDock(actions, Dock.Right);
        header.Children.Add(actions);
        var links = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var dest in new[] { next, also })
        {
            var link = new Button { Content = dest.Header + "  →", Margin = new(5, 0, 0, 0), ToolTip = "打开" + dest.Header };
            link.Click += (_, _) => host.NavigateTo((string)dest.Tag);
            links.Children.Add(link);
        }
        count.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        count.TextTrimming = TextTrimming.CharacterEllipsis;
        count.SetBinding(ToolTipProperty, new Binding("Text") { Source = count });
        actions.Children.Add(count);
        actions.Children.Add(columns);
        actions.Children.Add(links);
        columns.Click += (_, _) => OpenColumns();
        var section = new TextBlock { Text = group.Header.ToString(), VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 10, 0) };
        section.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        var icon = new TextBlock { Text = group.Uid, FontFamily = new("Segoe MDL2 Assets"), FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "SignalBrush");
        header.Children.Add(icon);
        header.Children.Add(section);
        var label = new TextBlock
        {
            Text = title, ToolTip = title,
            FontSize = 19,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        header.Children.Add(label);
        var viewport = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false
        };
        // Keep finite dimensions even in a narrow floating window. An infinite measure disables grid virtualization.
        var bounds = new Border { Child = content, Width = width, Height = height };
        bounds.SetBinding(MinHeightProperty, new Binding("MinHeight") { Source = content });
        viewport.Content = bounds;
        Children.Add(viewport);
        viewport.SizeChanged += (_, e) =>
        {
            var w = e.NewSize.Width;
            var h = e.NewSize.Height;
            bool vertical = h < height || (w < width && h < height + 18);
            bool horizontal = w < width || (vertical && w < width + 18);
            bounds.Width = Math.Max(width, w - (vertical ? 18 : 0));
            bounds.Height = Math.Max(height, h - (horizontal ? 18 : 0));
            count.MaxWidth = Math.Clamp(w * .30, 80, 320);
            links.Visibility = w >= 850 ? Visibility.Visible : Visibility.Collapsed;
            section.Visibility = w >= 550 ? Visibility.Visible : Visibility.Collapsed;
        };
        AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (e.OriginalSource is DependencyObject node && FindTable(node) is { } table) SelectTable(table);
        }), true);
        AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource is DependencyObject node && FindTable(node) is { } table) SelectTable(table);
        }), true);
    }

    static DataGrid? FindTable(DependencyObject? node)
    {
        while (node is Visual && node is not DataGrid) node = VisualTreeHelper.GetParent(node);
        return node as DataGrid;
    }

    internal void Observe(DataGrid table)
    {
        if (!tables.Add(table)) return;
        table.Unloaded += Forget;
        table.IsVisibleChanged += TableVisibility;
        if (table.IsVisible && active?.IsVisible != true) SelectTable(table);
    }

    void Forget(object sender, RoutedEventArgs args)
    {
        var table = (DataGrid)sender;
        table.Unloaded -= Forget;
        table.IsVisibleChanged -= TableVisibility;
        tables.Remove(table);
        if (active == table) SelectTable(tables.FirstOrDefault(t => t.IsVisible));
    }

    void TableVisibility(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not DataGrid table) return;
        if (table.IsVisible && active?.IsVisible != true) SelectTable(table);
        else if (!table.IsVisible && active == table) SelectTable(tables.FirstOrDefault(t => t.IsVisible));
    }

    void SelectTable(DataGrid? table)
    {
        if (active == table) return;
        active = table;
        columns.Visibility = table == null ? Visibility.Collapsed : Visibility.Visible;
        count.Visibility = columns.Visibility;
        if (table == null) BindingOperations.ClearBinding(count, TextBlock.TextProperty);
        else
        {
            string name = System.Windows.Automation.AutomationProperties.GetName(table);
            var caption = string.IsNullOrEmpty(name) ? "当前表" : name;
            var hint = string.IsNullOrEmpty(name) ? emptyHint :
                emptyHint == "当前表  0 行" ? caption + "  0 行" : caption + "  ·  " + emptyHint;
            count.SetBinding(TextBlock.TextProperty, new Binding("Items.Count")
            {
                Source = table, StringFormat = "{0:'" + caption + "  '#,0' 行';-#;'" + hint + "'}"
            });
        }
    }

    internal void VerifyTable()
    {
        if (active == null || !columns.IsVisible || string.IsNullOrWhiteSpace(count.Text))
            throw new InvalidOperationException("未关联交易结果表");
        var menu = CreateMenu(active);
        var toggle = (MenuItem)menu.Items[2];
        int before = active.Columns.Count(c => c.Visibility == Visibility.Visible);
        toggle.IsChecked = false;
        toggle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        if (active.Columns.Count(c => c.Visibility == Visibility.Visible) != before - 1)
            throw new InvalidOperationException("隐藏列失败");
        ((MenuItem)menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        if (active.Columns.Count(c => c.Visibility == Visibility.Visible) != before)
            throw new InvalidOperationException("恢复列失败");
    }

    void OpenColumns()
    {
        if (active is not { } table) return;
        CreateMenu(table).IsOpen = true;
    }

    static void SetVisible(DataGridColumn column, bool show)
    {
        if (show) hidden.Remove(column);
        else hidden.GetOrCreateValue(column);
        column.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    // Presets use the column menu's visibility state so the user can restore any field.
    internal static void ShowColumns(DataGrid table, params string[] names)
    {
        foreach (var column in table.Columns)
            SetVisible(column, names.Length == 0 || names.Contains(column.Header as string));
    }

    ContextMenu CreateMenu(DataGrid table)
    {
        var menu = new ContextMenu { PlacementTarget = columns, Placement = PlacementMode.Bottom };
        var restore = new MenuItem { Header = "显示已隐藏的列" };
        restore.Click += (_, _) =>
        {
            foreach (var c in table.Columns.Where(c => hidden.Remove(c))) c.Visibility = Visibility.Visible;
        };
        menu.Items.Add(restore);
        menu.Items.Add(new Separator());
        foreach (var column in table.Columns.OrderBy(x => x.DisplayIndex))
        {
            if (column.Header is not string name || name.Length == 0 || (column.Visibility != Visibility.Visible && !hidden.TryGetValue(column, out _))) continue;
            var item = new MenuItem { Header = name, IsCheckable = true, IsChecked = column.Visibility == Visibility.Visible, StaysOpenOnClick = true };
            item.Click += (_, _) =>
            {
                if (!item.IsChecked && table.Columns.Count(c => c.Visibility == Visibility.Visible) <= 1) { item.IsChecked = true; return; }
                SetVisible(column, item.IsChecked);
            };
            menu.Items.Add(item);
        }
        return menu;
    }

    // Keep headers legible and let the remaining space follow the original column proportions.
    internal static void FitColumns(DataGrid table)
    {
        foreach (var column in table.Columns)
        {
            var width = column.Width;
            if (!width.IsAbsolute || column.Header is not string title) continue;
            var heading = title.Sum(c => c > 127 ? 13 : 7) + 17;
            column.MinWidth = Math.Max(column.MinWidth, Math.Max(heading, width.Value * .60));
            column.Width = new DataGridLength(width.Value, DataGridLengthUnitType.Star);
            if (column is not DataGridTextColumn text) continue;
            var style = new Style(typeof(TextBlock), text.ElementStyle);
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            style.Setters.Add(new Setter(ToolTipProperty, new Binding("Text") { RelativeSource = RelativeSource.Self }));
            text.ElementStyle = style;
        }
    }

    // In a short viewport the most recently opened panel gets the available space.
    internal static void AlternatePanels(Grid root, Expander first, Expander second)
    {
        void Opened(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource != sender || root.ActualHeight is <= 0 or >= 590) return;
            (sender == first ? second : first).IsExpanded = false;
        }
        root.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Height < 590 && first.IsExpanded && second.IsExpanded)
            {
                if (second.IsKeyboardFocusWithin) first.IsExpanded = false;
                else second.IsExpanded = false;
            }
        };
        first.Expanded += Opened;
        second.Expanded += Opened;
    }

    // A label and its input must wrap as one unit.
    internal static void PairFields(WrapPanel bar)
    {
        for (int i = bar.Children.Count - 2; i >= 0; i--)
        {
            if (bar.Children[i] is not TextBlock label || bar.Children[i + 1] is not (TextBox or ComboBox)) continue;
            var input = bar.Children[i + 1];
            bar.Children.RemoveRange(i, 2);
            var pair = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 1, 0, 2) };
            pair.Children.Add(label);
            pair.Children.Add(input);
            bar.Children.Insert(i, pair);
        }
    }

    internal static void Band(Grid layout, params UIElement[] rows)
    {
        var stack = new StackPanel();
        var card = new Border { CornerRadius = new(5), Padding = new(9, 7, 9, 4), Margin = new(0, 0, 0, 7), Child = stack };
        card.SetResourceReference(Border.BackgroundProperty, "CardBgBrush");
        Grid.SetRow(card, Grid.GetRow(rows[0]));
        foreach (var row in rows)
        {
            layout.Children.Remove(row);
            stack.Children.Add(row);
        }
        layout.Children.Add(card);
    }
}
