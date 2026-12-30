using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「市场贸易 → 利润排行」页面（desktop/main.py L698-735、L2571-2770）：
/// 顶部扫描参数栏（排序方式、星域、搜索、ME/TE、销售税、中介费、上限、刷新盘口复选框、开始扫描按钮）+
/// 利润排行结果表（产物、产出量、材料成本、总成本、成品价、税后收入、净利润、ROI%、ISK/小时）+ 底部状态栏。
/// </summary>
public sealed class ProfitRankView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    private readonly ComboBox _sortCombo = new() { Width = 100 };
    private readonly ComboBox _regionCombo = new() { Width = 175 };
    private readonly TextBox _searchBox = new() { Width = 155 };
    private readonly TextBox _meBox = new() { Width = 44, Text = "0" };
    private readonly TextBox _teBox = new() { Width = 44, Text = "0" };
    private readonly TextBox _taxBox = new() { Width = 52, Text = "7.5" };
    private readonly TextBox _brokerBox = new() { Width = 52, Text = "3" };
    private readonly TextBox _limitBox = new() { Width = 56, Text = "200" };
    private readonly CheckBox _refreshCheck = new()
    {
        Content = "刷新盘口（更准但更慢）",
        IsChecked = false,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(8, 0, 10, 0)
    };
    private readonly Button _scanButton = new()
    {
        Content = "开始扫描",
        Margin = new Thickness(0, 0, 8, 0)
    };
    private readonly TextBlock _hintText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Text = "就绪（点击「开始扫描」计算制造利润排行）"
    };
    private readonly DataGrid _grid = new()
    {
        IsReadOnly = true,
        AutoGenerateColumns = false,
        CanUserAddRows = false
    };
    private readonly TextBlock _footerText = new()
    {
        Margin = new Thickness(2, 6, 0, 0),
        TextWrapping = TextWrapping.Wrap,
        Text = "利润排行：就绪"
    };

    private IReadOnlyList<ProfitRankRow> _rawRows = [];
    private int _scanVersion;
    private int _resultLimit=200;
    private (int Version,DateTime Day,long? Pilot)? _lastIndex;
    private SettingsView.ExtendedSettings? _scanFees;

    private enum RankSortKind
    {
        RoiPercent,
        Profit,
        TotalCost,
        IskPerHour
    }

    private sealed record SortOption(RankSortKind Kind, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record ProfitRankDisplayRow(
        int BlueprintTypeId,
        int ProductTypeId,
        string ProductName,
        long OutputQty,
        double MaterialCost,
        double TotalCost,
        double ProductPrice,
        double NetRevenue,
        double Profit,
        double RoiPercent,
        double IskPerHour)
    {
        public string OutputQtyText => OutputQty.ToString("N0", CultureInfo.InvariantCulture);
        public string MaterialCostText => MaterialCost.ToString("N0", CultureInfo.InvariantCulture);
        public string TotalCostText => TotalCost.ToString("N0", CultureInfo.InvariantCulture);
        public string ProductPriceText => ProductPrice.ToString("N2", CultureInfo.InvariantCulture);
        public string NetRevenueText => NetRevenue.ToString("N0", CultureInfo.InvariantCulture);
        public string ProfitText => Profit.ToString("N0", CultureInfo.InvariantCulture);
        public string RoiText => $"{RoiPercent.ToString("F1", CultureInfo.InvariantCulture)}%";
        public string IskPerHourText => IskPerHour.ToString("N0", CultureInfo.InvariantCulture);
    }

    internal void RefreshFees()=>SettingsView.SetFees(_services,_host,_taxBox,_brokerBox,false);

    public ProfitRankView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        SettingsView.SetFees(services,host,_taxBox,_brokerBox);
        Loaded+=(_,_)=>RefreshFees();

        _hintText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _footerText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _scanButton.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");

        _sortCombo.Items.Add(new SortOption(RankSortKind.RoiPercent, "利润率"));
        _sortCombo.Items.Add(new SortOption(RankSortKind.Profit, "利润"));
        _sortCombo.Items.Add(new SortOption(RankSortKind.TotalCost, "成本"));
        _sortCombo.Items.Add(new SortOption(RankSortKind.IskPerHour, "ISK/小时"));
        _sortCombo.SelectedIndex = 0;
        _sortCombo.SelectionChanged += (_, _) =>
        {
            if (_rawRows.Count > 0) ApplySortAndBind();
        };

        var hubs = AppConfig.Hubs.Values.ToList();
        foreach (var h in hubs) _regionCombo.Items.Add(h);
        _regionCombo.SelectedItem = hubs.FirstOrDefault(h => h.RegionId == _services.Config.DefaultOriginRegion)
            ?? hubs.FirstOrDefault();

        void Invalidate(object? sender,RoutedEventArgs args)
        {
            _scanVersion++;
            _rawRows=[];
            _grid.ItemsSource=null;
            _scanButton.IsEnabled=true;
            _hintText.Text="参数已变更，请重新扫描。";
            _footerText.Text="";
        }
        _regionCombo.SelectionChanged+=Invalidate;
        foreach(var box in new[]{_searchBox,_taxBox,_brokerBox,_meBox,_teBox,_limitBox})box.TextChanged+=Invalidate;
        BusinessWorkspace.BindSearch(this, _searchBox);
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) _ = ScanAsync(allowNetworkRefresh: true);
        };
        _scanButton.Click += async (_, _) => await ScanAsync(allowNetworkRefresh: true);

        var layout = new Grid { Margin = new Thickness(4) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶部参数栏
        var paramBox = new Expander { Header = "扫描参数", Margin = new Thickness(0, 0, 0, 6) };
        var paramStack = new StackPanel();

        var row1 = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        row1.Children.Add(Lbl("排序方式 "));
        row1.Children.Add(_sortCombo);
        row1.Children.Add(Lbl("  星域 "));
        row1.Children.Add(_regionCombo);
        row1.Children.Add(Lbl("  搜索 "));
        row1.Children.Add(_searchBox);
        row1.Children.Add(Lbl("  ME "));
        row1.Children.Add(_meBox);
        row1.Children.Add(Lbl("  TE "));
        row1.Children.Add(_teBox);
        paramStack.Children.Add(row1);

        var row2 = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        row2.Children.Add(Lbl("销售税 % "));
        row2.Children.Add(_taxBox);
        row2.Children.Add(Lbl("  中介费 % "));
        row2.Children.Add(_brokerBox);
        row2.Children.Add(Lbl("  上限 "));
        row2.Children.Add(_limitBox);
        row2.Children.Add(_refreshCheck);
        row2.Children.Add(_scanButton);
        row2.Children.Add(_hintText);
        paramStack.Children.Add(row2);

        paramBox.Content = paramStack;
        Grid.SetRow(paramBox, 0);
        layout.Children.Add(paramBox);

        // 结果表格
        var rightStyle = BuildRightAlignStyle();
        AddColumn("产物", nameof(ProfitRankDisplayRow.ProductName), 210, nameof(ProfitRankDisplayRow.ProductName), null);
        AddColumn("产出量", nameof(ProfitRankDisplayRow.OutputQtyText), 72, nameof(ProfitRankDisplayRow.OutputQty), rightStyle);
        AddColumn("材料成本", nameof(ProfitRankDisplayRow.MaterialCostText), 115, nameof(ProfitRankDisplayRow.MaterialCost), rightStyle);
        AddColumn("总成本", nameof(ProfitRankDisplayRow.TotalCostText), 115, nameof(ProfitRankDisplayRow.TotalCost), rightStyle);
        AddColumn("成品价", nameof(ProfitRankDisplayRow.ProductPriceText), 108, nameof(ProfitRankDisplayRow.ProductPrice), rightStyle);
        AddColumn("税后收入", nameof(ProfitRankDisplayRow.NetRevenueText), 115, nameof(ProfitRankDisplayRow.NetRevenue), rightStyle);
        AddColumn("净利润", nameof(ProfitRankDisplayRow.ProfitText), 115, nameof(ProfitRankDisplayRow.Profit), rightStyle);
        AddColumn("ROI%", nameof(ProfitRankDisplayRow.RoiText), 84, nameof(ProfitRankDisplayRow.RoiPercent), rightStyle);
        AddColumn("ISK/小时", nameof(ProfitRankDisplayRow.IskPerHourText), 115, nameof(ProfitRankDisplayRow.IskPerHour), rightStyle);

        Grid.SetRow(_grid, 1);
        layout.Children.Add(_grid);

        Grid.SetRow(_footerText, 2);
        layout.Children.Add(_footerText);

        Content = layout;
    }

    public void RefreshData()
    {
        var fees=SettingsView.Calculation(_services,_host.ActiveCharacterId);
        if (_rawRows.Count==0 || _lastIndex!=(_services.IndustryStore.CostVersion,DateTime.UtcNow.Date,_host.ActiveCharacterId)
            || _scanFees is not {} old || old.IncludeJobCost!=fees.IncludeJobCost
            || old.Facility!=fees.Facility || old.Scc!=fees.Scc || old.Alpha!=fees.Alpha
            || old.InputPrice!=fees.InputPrice || old.OutputPrice!=fees.OutputPrice)
        {
            _ = ScanAsync(allowNetworkRefresh: false);
        }
    }

    private async Task ScanAsync(bool allowNetworkRefresh)
    {
        if (!int.TryParse(_meBox.Text.Trim(), out var me) || !int.TryParse(_teBox.Text.Trim(), out var te))
        {
            _hintText.Text = "ME / TE 必须是整数";
            return;
        }
        if(me is <0 or >10 || te is <0 or >20){_hintText.Text="ME 应为 0 至 10，TE 应为 0 至 20";return;}

        var fees=SettingsView.Calculation(_services,_host.ActiveCharacterId);
        var skills=_host.ActiveCharacterId is long pilot?_services.Characters.GetSkills(pilot).ToDictionary(x=>x.SkillId,x=>x.ActiveLevel):null;
        var salesTax = ParseDouble(_taxBox.Text, double.NaN);
        var brokerFee = ParseDouble(_brokerBox.Text, double.NaN);
        if(!double.IsFinite(salesTax+brokerFee) || salesTax<0 || brokerFee<0 || salesTax+brokerFee>=100)
        {
            _hintText.Text="请检查销售税和中介费，合计须低于 100%。";
            return;
        }
        var limit = Math.Clamp((int)ParseDouble(_limitBox.Text, 200), 1, 2000);
        var query = _searchBox.Text.Trim();
        var hub = _regionCombo.SelectedItem as HubInfo ?? AppConfig.Hubs[10000002];
        var doRefresh = allowNetworkRefresh && _refreshCheck.IsChecked == true;

        var version = Interlocked.Increment(ref _scanVersion);
        _rawRows=[];
        _grid.ItemsSource=null;
        _lastIndex=(_services.IndustryStore.CostVersion,DateTime.UtcNow.Date,_host.ActiveCharacterId);
        _scanFees=fees;
        _footerText.Text="";
        _scanButton.IsEnabled = false;
        _hintText.Text = doRefresh ? $"正在刷新 {hub.ShortName} 盘口并扫描…" : "扫描中…";

        try
        {
            IReadOnlyList<ProfitRankRow> rows = [];
            if (doRefresh)
            {
                await _host.RunReadAsync($"利润排行：刷新 {hub.ShortName} 盘口并扫描", async (progress, ct) =>
                {
                    var p1 = new Progress<(string Message, double Percent)>(x => progress.Report((x.Message, x.Percent * 0.7)));
                    await Task.Run(() => _services.MarketSync.SyncHubOrdersAsync(hub.RegionId, 6, null, p1, ct), ct);
                    progress.Report(("正在计算制造利润排行…", 80));
                    rows = await Task.Run(
                        () => _services.Industry.ComputeProfitRanking(query, me, te, salesTax, brokerFee, hub.RegionId, int.MaxValue, ct,skills,fees.Facility+fees.Alpha,fees.Scc,fees.IncludeJobCost,materialMode:fees.InputPrice,productMode:fees.OutputPrice),
                        ct);
                    progress.Report(($"利润排行扫描完成：{rows.Count} 个产品", 100));
                }, resourceKey: $"hub:{hub.RegionId}");
            }
            else
            {
                rows = await Task.Run(() =>
                    _services.Industry.ComputeProfitRanking(query, me, te, salesTax, brokerFee, hub.RegionId, int.MaxValue, default,skills,fees.Facility+fees.Alpha,fees.Scc,fees.IncludeJobCost,materialMode:fees.InputPrice,productMode:fees.OutputPrice));
            }

            if (version != _scanVersion) return;

            _resultLimit = limit;
            _rawRows = rows;
            ApplySortAndBind();
        }
        catch (OperationCanceledException)
        {
            if (version == _scanVersion)
            {
                _hintText.Text = "已取消扫描";
            }
        }
        catch (Exception ex)
        {
            if (version == _scanVersion)
            {
                _hintText.Text = $"扫描失败：{PublicIntel.DisplayError(ex)}";
                _footerText.Text = $"利润排行失败：{PublicIntel.DisplayError(ex)}";
            }
        }
        finally
        {
            if (version == _scanVersion)
            {
                _scanButton.IsEnabled = true;
            }
        }
    }

    private void ApplySortAndBind()
    {
        var sortOpt = _sortCombo.SelectedItem as SortOption ?? new SortOption(RankSortKind.RoiPercent, "利润率");
        var hub = _regionCombo.SelectedItem as HubInfo ?? AppConfig.Hubs[10000002];

        IOrderedEnumerable<ProfitRankRow> ordered = sortOpt.Kind switch
        {
            RankSortKind.Profit => _rawRows.OrderByDescending(r => r.Profit),
            RankSortKind.TotalCost => _rawRows.OrderByDescending(r => r.TotalCost),
            RankSortKind.IskPerHour => _rawRows.OrderByDescending(r => r.IskPerHour),
            _ => _rawRows.OrderByDescending(r => r.RoiPercent)
        };

        var display = ordered.ThenBy(r=>r.BlueprintTypeId).Take(_resultLimit).Select(r => new ProfitRankDisplayRow(
            r.BlueprintTypeId,
            r.ProductTypeId,
            r.ProductName,
            r.OutputQty,
            r.MaterialCost,
            r.TotalCost,
            r.ProductPrice,
            r.NetRevenue,
            r.Profit,
            r.RoiPercent,
            r.IskPerHour)).ToList();

        _grid.ItemsSource = display;

        var fees=_scanFees??SettingsView.Calculation(_services,_host.ActiveCharacterId);
        var index=_services.IndustryStore.Index(enabled:fees.IncludeJobCost);
        if (display.Count == 0)
        {
            _hintText.Text = !index.Reliable?index.Label+" · 暂停排行，请刷新工业系数":"无可用候选（请检查配方、调整价、本站有效卖盘和供给量）";
            _footerText.Text = $"利润排行：0 个产品（星域：{hub.ShortName}）";
        }
        else
        {
            _hintText.Text = $"共 {_rawRows.Count:N0} 个可估算产品，显示前 {display.Count:N0} 个（按{sortOpt.Label}降序）";
            _footerText.Text = $"{index.Label} · {fees.JobTaxLabel} · 仅已发布且调整价齐全 · 利润排行：{display.Count:N0} 个产品（星域：{hub.ShortName} · ME {_meBox.Text.Trim()} / TE {_teBox.Text.Trim()} · 单流程，自动或卖一材料用本站整单预算，其他价源按设置试算，未计库存及运费）";
        }
    }

    private void AddColumn(string header, string bindingPath, double width, string sortMember, Style? elementStyle)
    {
        var col = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(bindingPath),
            Width = width,
            SortMemberPath = sortMember
        };
        if (elementStyle is not null) col.ElementStyle = elementStyle;
        _grid.Columns.Add(col);
    }

    private static Style BuildRightAlignStyle()
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(4, 0, 6, 0)));
        return style;
    }

    private static double ParseDouble(string? text, double fallback) =>
        double.TryParse((text ?? "").Replace(",", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : fallback;

    private static TextBlock Lbl(string text) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center };
}
