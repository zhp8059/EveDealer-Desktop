using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 1:1 复刻原版 desktop/dealer_ui/custom_prices.py（市场贸易 → 自定义价格）：
/// 按物品 type_id 覆盖采购/成品单价，优先于所有价源；数据持久化于 ExtendedStore (custom_prices 表)。
/// </summary>
public sealed class CustomPricesView : UserControl
{
    private readonly DesktopServices _services;

    private readonly TextBox _queryBox = new() { Width = 280, VerticalAlignment = VerticalAlignment.Center };
    private readonly DataGrid _searchGrid = new();
    private readonly TextBlock _selectedText = new()
    {
        Text = "（尚未选择）",
        VerticalAlignment = VerticalAlignment.Center,
        MinWidth = 220,
        MaxWidth = 340,
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly TextBox _priceBox = new() { Width = 140, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _noteBox = new() { Width = 180, VerticalAlignment = VerticalAlignment.Center };
    private readonly DataGrid _priceGrid = new();
    private readonly TextBlock _statusText = new()
    {
        Text = "就绪",
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private int? _selectedTypeId;
    private string _selectedName = "";

    public sealed record SearchResultRow(int TypeId, string Name, string NameEn);

    public sealed record CustomPriceVm(int TypeId, string Name, double Price, string PriceText, string Note);

    public CustomPricesView(DesktopServices services, IHostNavigator _)
    {
        _services = services;

        var root = new Grid { Margin = new Thickness(4) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 140 });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.2, GridUnitType.Star), MinHeight = 160 });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶部说明（对齐 custom_prices.py L25-L30）
        var desc = new TextBlock
        {
            Text = "手动价按物品 ID 保存在本机，参与工业、规划和宏观制造估价。五站盘口、采购指数和作业调整价保持公共来源。移除后下次计算恢复公共报价。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 4, 2, 6)
        };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(desc, 0);
        root.Children.Add(desc);

        // 搜索栏（对齐 custom_prices.py L32-L41）
        var searchRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        searchRow.Children.Add(new TextBlock
        {
            Text = "搜索物品",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 6, 0)
        });

        _queryBox.Margin = new Thickness(0, 0, 6, 0);
        BusinessWorkspace.BindSearch(this, _queryBox);
        _queryBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ExecuteSearch();
                e.Handled = true;
            }
        };
        searchRow.Children.Add(_queryBox);

        var btnSearch = new Button
        {
            Content = "搜索",
            Margin = new Thickness(0, 0, 10, 0)
        };
        btnSearch.Click += (_, _) => ExecuteSearch();
        searchRow.Children.Add(btnSearch);

        var searchHint = new TextBlock
        {
            Text = "支持中文名、英文名或 type_id；例如 三钛合金 / Tritanium / 34",
            VerticalAlignment = VerticalAlignment.Center
        };
        searchHint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        searchRow.Children.Add(searchHint);

        Grid.SetRow(searchRow, 1);
        root.Children.Add(searchRow);

        var rightAlignStyle = new Style(typeof(TextBlock));
        rightAlignStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        rightAlignStyle.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right));

        // 搜索结果表格（对齐 custom_prices.py L43-L49）
        _searchGrid.Margin = new Thickness(0, 0, 0, 6);
        _searchGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "Type ID",
            Binding = new Binding(nameof(SearchResultRow.TypeId)),
            Width = 90,
            ElementStyle = rightAlignStyle
        });
        _searchGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "物品",
            Binding = new Binding(nameof(SearchResultRow.Name)),
            Width = 300
        });
        _searchGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "英文名",
            Binding = new Binding(nameof(SearchResultRow.NameEn)),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });
        _searchGrid.SelectionChanged += (_, _) => OnSearchSelect();
        Grid.SetRow(_searchGrid, 2);
        root.Children.Add(_searchGrid);

        // 价格与备注编辑栏（对齐 custom_prices.py L51-L63 + ExtendedStore note 字段）
        var priceRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 8) };
        priceRow.Children.Add(new TextBlock
        {
            Text = "已选物品",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 6, 0)
        });
        _selectedText.Margin = new Thickness(0, 0, 12, 0);
        _selectedText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        priceRow.Children.Add(_selectedText);

        priceRow.Children.Add(new TextBlock
        {
            Text = "单价 ISK",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        _priceBox.Margin = new Thickness(0, 0, 10, 0);
        _priceBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                SetPrice();
                e.Handled = true;
            }
        };
        priceRow.Children.Add(_priceBox);

        priceRow.Children.Add(new TextBlock
        {
            Text = "备注",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        _noteBox.Margin = new Thickness(0, 0, 8, 0);
        _noteBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                SetPrice();
                e.Handled = true;
            }
        };
        priceRow.Children.Add(_noteBox);

        var btnSet = new Button
        {
            Content = "设置 / 更新",
            Margin = new Thickness(0, 0, 6, 0)
        };
        btnSet.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        btnSet.Click += (_, _) => SetPrice();
        priceRow.Children.Add(btnSet);

        var btnRemove = new Button
        {
            Content = "移除所选自定义价"
        };
        btnRemove.Click += (_, _) => RemoveSelected();
        priceRow.Children.Add(btnRemove);

        Grid.SetRow(priceRow, 3);
        root.Children.Add(priceRow);

        // 下方表格标题（对齐 custom_prices.py L65）
        var listHeader = new TextBlock
        {
            Text = "当前自定义价格",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(2, 4, 0, 4)
        };
        Grid.SetRow(listHeader, 4);
        root.Children.Add(listHeader);

        // 当前自定义价格表格（对齐 custom_prices.py L66-L71 + 备注列）
        _priceGrid.Margin = new Thickness(0, 0, 0, 6);
        _priceGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "Type ID",
            Binding = new Binding(nameof(CustomPriceVm.TypeId)),
            Width = 90,
            ElementStyle = rightAlignStyle
        });
        _priceGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "物品",
            Binding = new Binding(nameof(CustomPriceVm.Name)),
            Width = 300
        });
        _priceGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "自定义单价 ISK",
            Binding = new Binding(nameof(CustomPriceVm.PriceText)),
            SortMemberPath = nameof(CustomPriceVm.Price),
            Width = 180,
            ElementStyle = rightAlignStyle
        });
        _priceGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "备注",
            Binding = new Binding(nameof(CustomPriceVm.Note)),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });
        Grid.SetRow(_priceGrid, 5);
        root.Children.Add(_priceGrid);

        // 底部状态栏（对齐 custom_prices.py add_status_bar）
        var statusBorder = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(2, 4, 2, 0),
            Child = _statusText
        };
        statusBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(statusBorder, 6);
        root.Children.Add(statusBorder);

        BusinessWorkspace.Band(root, desc, searchRow);
        Content = root;
        RefreshData();
    }

    public void RefreshData()
    {
        LoadPrices();
    }

    private void ExecuteSearch()
    {
        var query = (_queryBox.Text ?? "").Trim();
        _searchGrid.ItemsSource = null;

        if (string.IsNullOrEmpty(query))
        {
            SetStatus("请输入物品名称或 type_id。");
            return;
        }

        try
        {
            var items = _services.Db.SearchItems(query, limit: 80).ToList();
            if (items.Count == 0 && int.TryParse(query, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                var exact = _services.Db.FindItemByExactNameOrId(query);
                if (exact is not null)
                    items.Add(exact);
            }

            var rows = items.Select(x => new SearchResultRow(
                x.TypeId,
                x.NameZh,
                x.NameEn)).ToList();

            _searchGrid.ItemsSource = rows;
            SetStatus($"找到 {rows.Count} 个物品。");

            if (rows.Count > 0)
            {
                _searchGrid.SelectedIndex = 0;
                _searchGrid.ScrollIntoView(rows[0]);
                OnSearchSelect();
            }
        }
        catch (Exception ex)
        {
            var msg = ex.Message.Length > 100 ? ex.Message[..100] : ex.Message;
            SetStatus($"搜索失败：{msg}");
        }
    }

    private void OnSearchSelect()
    {
        if (_searchGrid.SelectedItem is not SearchResultRow row)
            return;

        _selectedTypeId = row.TypeId;
        var displayName = !string.IsNullOrWhiteSpace(row.Name)
            ? row.Name
            : (!string.IsNullOrWhiteSpace(row.NameEn) ? row.NameEn : $"类型 {row.TypeId}");
        _selectedName = displayName;
        _selectedText.Text = $"{displayName} ({row.TypeId})";

        var existing = _services.ExtendedStore.ListCustomPrices()
            .FirstOrDefault(p => p.TypeId == row.TypeId);
        if (existing is not null)
        {
            _priceBox.Text = existing.Price.ToString("G", CultureInfo.InvariantCulture);
            _noteBox.Text = existing.Note;
        }
        else
        {
            _noteBox.Text = "";
        }
    }

    private void SetPrice()
    {
        if (!_selectedTypeId.HasValue || _selectedTypeId.Value <= 0)
        {
            MessageBox.Show("请先从搜索结果中选择一个物品。", "未选择物品", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var raw = (_priceBox.Text ?? "").Trim().Replace(",", "");
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var price)
            || double.IsNaN(price)
            || double.IsInfinity(price)
            || price <= 0)
        {
            MessageBox.Show("请输入大于 0 的数字。", "价格无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var tid = _selectedTypeId.Value;
        var name = string.IsNullOrWhiteSpace(_selectedName) ? $"类型 {tid}" : _selectedName;
        var note = (_noteBox.Text ?? "").Trim();

        try
        {
            _services.ExtendedStore.UpsertCustomPrice(tid, name, price, note);
            LoadPrices();
            SetStatus($"已设置自定义价格：{tid} = {FormatIsk(price)} ISK");
        }
        catch (Exception ex)
        {
            var msg = ex.Message.Length > 100 ? ex.Message[..100] : ex.Message;
            SetStatus($"写入失败：{msg}");
            MessageBox.Show(ex.Message, "保存失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RemoveSelected()
    {
        if (_priceGrid.SelectedItem is not CustomPriceVm row)
        {
            MessageBox.Show("请先在下方表格中选择一条自定义价格。", "未选择", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            _services.ExtendedStore.DeleteCustomPrice(row.TypeId);
            LoadPrices();
            SetStatus($"已移除自定义价格：{row.TypeId}");
        }
        catch (Exception ex)
        {
            var msg = ex.Message.Length > 100 ? ex.Message[..100] : ex.Message;
            SetStatus($"移除失败：{msg}");
            MessageBox.Show(ex.Message, "移除失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LoadPrices()
    {
        try
        {
            var list = _services.ExtendedStore.ListCustomPrices();
            var rows = list
                .OrderBy(r => r.TypeId)
                .Select(r => new CustomPriceVm(
                    r.TypeId,
                    string.IsNullOrWhiteSpace(r.Name) ? $"类型 {r.TypeId}" : r.Name,
                    r.Price,
                    FormatIsk(r.Price),
                    r.Note))
                .ToList();
            _priceGrid.ItemsSource = rows;
            SetStatus($"当前共 {rows.Count} 条自定义价格。");
        }
        catch (Exception ex)
        {
            _priceGrid.ItemsSource = null;
            var msg = ex.Message.Length > 100 ? ex.Message[..100] : ex.Message;
            SetStatus($"加载自定义价格失败：{msg}");
        }
    }

    private void SetStatus(string message) => _statusText.Text = message;

    private static string FormatIsk(double value) => value.ToString("N2", CultureInfo.InvariantCulture);
}
