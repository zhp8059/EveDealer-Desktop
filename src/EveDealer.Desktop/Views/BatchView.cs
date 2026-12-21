using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「工业制造 → 批量采购」页面（desktop/dealer_ui/batch.py、app/batch.py、desktop/dealer_ui/insights.py）。
/// 按完整配方合并批次计划、仅抵扣基础材料、核算现金需求/库存机会成本/工单/销售费用/净利/ROI/每槽时/保本额，
/// 并提供复制 EVE 多买、导出采购清单、分层成本与异地销售对比、当前角色排程报告。
/// </summary>
public sealed class BatchView : UserControl
{
    private const double DefaultSystemCostIndex = 5.0;
    private const double DefaultFacilityTax = 0.25;
    private const double DefaultSccTax = 4.0;
    private const double DefaultSalesTaxPercent = 1.5;
    private const double DefaultBrokerFeePercent = 1.0;
    private const double DefaultSlippagePercent = 1.0;
    private const int DefaultMaxDepth = 3;

    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    // 顶栏控件（对照 desktop/dealer_ui/batch.py bar）
    private readonly ComboBox _scopeCombo = new() { Width = 180 };
    private readonly TextBox _locationBox = new() { Width = 120 };
    private readonly TextBox _freightBox = new() { Text = "0", Width = 110 };
    private readonly Button _recalcButton = new() { Content = "重新核算", Margin = new Thickness(8, 0, 0, 0) };
    private readonly Button _removeButton = new() { Content = "移除所选", Margin = new Thickness(6, 0, 0, 0) };

    // 批次列表（对照 desktop/dealer_ui/batch.py listbox）
    private readonly ListBox _planListBox = new() { Height = 96, Margin = new Thickness(0, 6, 0, 6) };

    // 汇总结果标签（对照 desktop/dealer_ui/batch.py label）
    private readonly TextBlock _summaryText = new()
    {
        Text = "尚未加入计划",
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 2, 0, 6)
    };

    // 操作栏（对照 desktop/dealer_ui/batch.py actions）
    private readonly Button _copyButton = new() { Content = "复制 EVE 多买" };
    private readonly Button _exportButton = new() { Content = "导出采购清单", Margin = new Thickness(6, 0, 0, 0) };
    private readonly Button _compareButton = new() { Content = "分层成本与异地销售", Margin = new Thickness(6, 0, 0, 0) };
    private readonly Button _scheduleButton = new() { Content = "当前角色排程", Margin = new Thickness(6, 0, 0, 0) };

    // 合并材料表（对照 desktop/dealer_ui/batch.py table：材料/需求/抵扣/采购/单价/价源）
    private readonly DataGrid _table = new() { RowHeight = 28 };

    // 底部状态提示
    private readonly TextBlock _statusText = new()
    {
        Text = "",
        Margin = new Thickness(0, 4, 0, 0)
    };

    private bool _suppressInvalidation;
    private readonly List<ProductionPlanItem> _plans = [];
    private readonly List<string> _multibuyLines = [];

    private sealed record PlanListItem(ProductionPlanItem Plan)
    {
        public override string ToString() =>
            $"{Plan.BlueprintName} × {Plan.Runs:N0} 流程    ME {Plan.Me} / TE {Plan.Te}";
    }

    private sealed record ExpandedJob(
        int Depth,
        int BlueprintTypeId,
        string Activity,
        int ProductTypeId,
        string ProductName,
        int Runs,
        int Me,
        int Te,
        long QuantityProduced,
        double JobCost,
        double TimeSeconds,
        double FacilityMaterialBonusPercent,
        double FacilityTimeBonusPercent,
        IReadOnlyList<(int MaterialTypeId, long Quantity)> Materials);

    private sealed record ExpandedPlan(
        ProductionPlanItem Plan,
        int RootProductTypeId,
        string RootProductName,
        long RootQuantityProduced,
        Dictionary<int, long> BaseMaterials,
        List<ExpandedJob> Jobs);

    public sealed record BatchMaterialRowVm(
        int IconTypeId,
        string MaterialName,
        long Needed,
        long Deducted,
        long ToBuy,
        string UnitPriceText,
        string PriceSource)
    {
        internal Func<int,BitmapImage?>? IconLoader {get;init;}
        public BitmapImage? Icon=>IconLoader?.Invoke(IconTypeId);
    }

    public sealed record ShoppingTrialRow(ShoppingMaterial Material,string UnitPrice,string EstimatedPurchaseCost,string PriceSource);
    public sealed record ShoppingTransferRow(string Scope,string MaterialName,string FromSite,string ToSite,long Quantity);

    public BatchView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        if (TryFindResource("PrimaryButtonStyle") is Style primaryStyle)
            _recalcButton.Style = primaryStyle;

        var root = new Grid { Margin = new Thickness(8) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 说明
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 顶栏参数
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 批次列表
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 汇总指标
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 操作按钮
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 6列表格
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 底部状态

        // 0. 顶部说明（1:1 对照 batch.py）
        var intro = new TextBlock
        {
            Text = "批量采购    ·    先在生产规划中生成计划并加入批次。按完整配方合并，仅抵扣基础材料，工单费用沿用计划。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(intro, 0);
        root.Children.Add(intro);

        // 1. 参数控制栏
        var topBar = BuildControlBar();
        Grid.SetRow(topBar, 1);
        root.Children.Add(topBar);

        // 2. 批次列表
        _planListBox.SetResourceReference(Control.BackgroundProperty, "PanelBgBrush");
        _planListBox.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        _planListBox.SetResourceReference(Control.BorderBrushProperty, "BorderBrushMain");
        _planListBox.BorderThickness = new Thickness(1);
        Grid.SetRow(_planListBox, 2);
        root.Children.Add(_planListBox);

        // 3. 汇总指标
        var summaryBorder = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
            Child = _summaryText
        };
        summaryBorder.SetResourceReference(Border.BackgroundProperty, "AppBgBrush");
        summaryBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");
        Grid.SetRow(summaryBorder, 3);
        root.Children.Add(summaryBorder);

        // 4. 操作栏
        var actionsBar = BuildActionsBar();
        Grid.SetRow(actionsBar, 4);
        root.Children.Add(actionsBar);

        // 5. 6 列采购明细表
        BuildTableColumns();
        Grid.SetRow(_table, 5);
        root.Children.Add(_table);

        // 6. 底部状态提示
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_statusText, 6);
        root.Children.Add(_statusText);

        BusinessWorkspace.Band(root, intro, topBar);
        Content = root;
        RefreshData();
    }

    private UIElement BuildControlBar()
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };

        _scopeCombo.SelectionChanged += (_, _) => OnParameterChanged();
        bar.Children.Add(_scopeCombo);

        bar.Children.Add(MakeLabel("直属地点 ID（可空）", leftMargin: 8));
        _locationBox.TextChanged += (_, _) => OnParameterChanged();
        bar.Children.Add(_locationBox);

        bar.Children.Add(MakeLabel("总运费 ISK", leftMargin: 8));
        _freightBox.TextChanged += (_, _) => OnParameterChanged();
        bar.Children.Add(_freightBox);

        _recalcButton.Click += (_, _) => Calculate();
        _removeButton.Click += (_, _) => RemoveSelectedPlan();
        bar.Children.Add(_recalcButton);
        bar.Children.Add(_removeButton);

        return bar;
    }

    private UIElement BuildActionsBar()
    {
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };

        _copyButton.Click += (_, _) => CopyMultibuy();
        _exportButton.Click += (_, _) => ExportMultibuy();
        _compareButton.Click += (_, _) => ShowLayeredCompareDialog();
        _scheduleButton.Click += (_, _) => ShowCharacterScheduleDialog();

        actions.Children.Add(_copyButton);
        actions.Children.Add(_exportButton);
        actions.Children.Add(_compareButton);
        actions.Children.Add(_scheduleButton);
        var multiPilotButton = new Button { Content = "多角色排程", Margin = new Thickness(6, 0, 0, 0), ToolTip = "使用主程序已同步的角色、技能、物理蓝图与SDE，为展开后的制造工单匹配真实蓝图并安排多角色/槽位；反应工单和缺少物理蓝图的工单会明确列出。" };
        multiPilotButton.Click += (_, _) => ShowMultiPilotScheduleDialog();
        actions.Children.Add(multiPilotButton);

        return actions;
    }

    private void BuildTableColumns()
    {
        var rightAlign = CreateRightAlignStyle();

        // 1. 材料（230 / Star，带图标）
        var matCol = new DataGridTemplateColumn
        {
            Header = "材料",
            SortMemberPath = nameof(BatchMaterialRowVm.MaterialName),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        };
        var panelFactory = new FrameworkElementFactory(typeof(StackPanel));
        panelFactory.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        panelFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        panelFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);

        var imgFactory = new FrameworkElementFactory(typeof(Image));
        imgFactory.SetValue(FrameworkElement.WidthProperty, 20.0);
        imgFactory.SetValue(FrameworkElement.HeightProperty, 20.0);
        imgFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        imgFactory.SetBinding(Image.SourceProperty, new Binding(nameof(BatchMaterialRowVm.Icon)));
        panelFactory.AppendChild(imgFactory);

        var txtFactory = new FrameworkElementFactory(typeof(TextBlock));
        txtFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        txtFactory.SetBinding(TextBlock.TextProperty, new Binding(nameof(BatchMaterialRowVm.MaterialName)));
        panelFactory.AppendChild(txtFactory);

        matCol.CellTemplate = new DataTemplate { VisualTree = panelFactory };
        _table.Columns.Add(matCol);

        // 2. 需求（90）
        _table.Columns.Add(new DataGridTextColumn
        {
            Header = "需求",
            Binding = new Binding(nameof(BatchMaterialRowVm.Needed)) { StringFormat = "N0" },
            ElementStyle = rightAlign,
            Width = new DataGridLength(90)
        });

        // 3. 抵扣（90）
        _table.Columns.Add(new DataGridTextColumn
        {
            Header = "抵扣",
            Binding = new Binding(nameof(BatchMaterialRowVm.Deducted)) { StringFormat = "N0" },
            ElementStyle = rightAlign,
            Width = new DataGridLength(90)
        });

        // 4. 采购（90）
        _table.Columns.Add(new DataGridTextColumn
        {
            Header = "采购",
            Binding = new Binding(nameof(BatchMaterialRowVm.ToBuy)) { StringFormat = "N0" },
            ElementStyle = rightAlign,
            Width = new DataGridLength(90)
        });

        // 5. 单价（110）
        _table.Columns.Add(new DataGridTextColumn
        {
            Header = "单价",
            Binding = new Binding(nameof(BatchMaterialRowVm.UnitPriceText)),
            ElementStyle = rightAlign,
            Width = new DataGridLength(110)
        });

        // 6. 价源（140）
        _table.Columns.Add(new DataGridTextColumn
        {
            Header = "价源",
            Binding = new Binding(nameof(BatchMaterialRowVm.PriceSource)),
            Width = new DataGridLength(140)
        });
    }

    public void RefreshData()
    {
        LoadScopes();
        ReloadPlansFromStore();
        Calculate();
    }

    private void LoadScopes()
    {
        _suppressInvalidation = true;
        try
        {
            var prevKey = (_scopeCombo.SelectedItem as ScopeOption)?.Key ?? "none";
            var options = ScopeOption.List(_services.Characters);
            _scopeCombo.Items.Clear();
            foreach (var opt in options)
                _scopeCombo.Items.Add(opt);

            var idx = options.FindIndex(x => x.Key == prevKey);
            _scopeCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
        finally
        {
            _suppressInvalidation = false;
        }
    }

    private void ReloadPlansFromStore()
    {
        _plans.Clear();
        _planListBox.Items.Clear();

        try
        {
            foreach (var p in _services.IndustryStore.ListProductionPlans())
            {
                _plans.Add(p);
                _planListBox.Items.Add(new PlanListItem(p));
            }
        }
        catch (Exception ex)
        {
            _statusText.Text = $"读取批次失败：{ex.Message}";
        }
    }

    private void OnParameterChanged()
    {
        if (_suppressInvalidation) return;
        _table.ItemsSource = null;
        _multibuyLines.Clear();
        _summaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        _summaryText.Text = "参数已更改，请重新核算";
    }

    private void RemoveSelectedPlan()
    {
        if (_planListBox.SelectedItem is not PlanListItem item)
        {
            _statusText.Text = "请先在列表中选中一个批次计划";
            return;
        }

        try
        {
            _services.IndustryStore.DeleteProductionPlan(item.Plan.Id);
            ReloadPlansFromStore();
            Calculate();
            _statusText.Text = $"已移除：{item.Plan.BlueprintName}";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"移除失败：{ex.Message}";
        }
    }

    private void Calculate()
    {
        _table.ItemsSource = null;
        _multibuyLines.Clear();
        _summaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        if (_plans.Count == 0)
        {
            _summaryText.Text = "尚未加入计划";
            return;
        }

        if (!double.TryParse((_freightBox.Text ?? "0").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var freight) || freight < 0)
        {
            _summaryText.Text = "总运费 ISK 必须为非负数字";
            return;
        }

        long? locationFilter = null;
        var locRaw = (_locationBox.Text ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(locRaw))
        {
            if (!long.TryParse(locRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var locId))
            {
                _summaryText.Text = "直属地点 ID 必须为整数或留空";
                return;
            }
            locationFilter = locId;
        }

        try
        {
            var regionId = _services.Config.DefaultOriginRegion;
            var expanded = ExpandAllPlans(_plans, regionId);
            if (expanded.Count == 0)
            {
                _summaryText.Text = "当前批次中没有可展开的有效配方";
                return;
            }

            var mergedBase = new Dictionary<int, long>();
            var mergedProducts = new Dictionary<int, long>();
            double totalJobCost = 0;
            double totalSeconds = 0;

            foreach (var ep in expanded)
            {
                mergedProducts[ep.RootProductTypeId] = mergedProducts.GetValueOrDefault(ep.RootProductTypeId) + ep.RootQuantityProduced;
                foreach (var kv in ep.BaseMaterials)
                    mergedBase[kv.Key] = mergedBase.GetValueOrDefault(kv.Key) + kv.Value;
                foreach (var j in ep.Jobs)
                {
                    totalJobCost += j.JobCost;
                    totalSeconds += j.TimeSeconds;
                }
            }

            var stock = ScopeOption.LoadStockMap(_services.Characters, _scopeCombo.SelectedItem as ScopeOption, locationFilter);
            var allIds = mergedBase.Keys.Concat(mergedProducts.Keys).Distinct().ToList();
            var names = LoadTypeNames(allIds);
            var priceInfo = LoadPriceAndSourceMap(regionId, allIds);

            var rows = new List<BatchMaterialRowVm>(mergedBase.Count);
            var missing = new HashSet<int>();
            double cash = totalJobCost + freight;
            double full = totalJobCost + freight;

            foreach (var kv in mergedBase.OrderByDescending(x => x.Value))
            {
                var tid = kv.Key;
                var need = kv.Value;
                var used = Math.Min(need, stock.GetValueOrDefault(tid));
                var buy = Math.Max(0, need - used);
                var name = names.TryGetValue(tid, out var n) ? n : tid.ToString(CultureInfo.InvariantCulture);

                double unitPrice = 0;
                string source = "缺价";
                if (priceInfo.TryGetValue(tid, out var pi) && pi.Price > 0)
                {
                    unitPrice = pi.Price;
                    source = pi.Source;
                }
                else
                {
                    missing.Add(tid);
                }

                cash += buy * unitPrice;
                full += need * unitPrice;

                if (buy > 0)
                    _multibuyLines.Add($"{name} {buy}");

                rows.Add(new BatchMaterialRowVm(
                    tid,
                    name,
                    need,
                    used,
                    buy,
                    unitPrice > 0 ? unitPrice.ToString("N2", CultureInfo.InvariantCulture) : "缺价",
                    source){IconLoader=_services.GetIconImage});
            }

            _table.ItemsSource = rows;

            double sales = 0;
            foreach (var kv in mergedProducts)
            {
                if (priceInfo.TryGetValue(kv.Key, out var pi) && pi.Price > 0)
                    sales += kv.Value * pi.Price;
                else
                    missing.Add(kv.Key);
            }

            if (missing.Count > 0)
            {
                var missingNames = missing.OrderBy(x => x)
                    .Take(8)
                    .Select(t => names.TryGetValue(t, out var n) ? n : t.ToString(CultureInfo.InvariantCulture));
                _summaryText.Text = $"缺少报价，暂停利润估算 · {string.Join(", ", missingNames)}";
                return;
            }

            var feeRate = (DefaultSalesTaxPercent + DefaultBrokerFeePercent) / 100.0;
            var tax = sales * feeRate;
            var profit = sales * (1.0 - feeRate) - full;
            var hourlyText = totalSeconds > 0 ? (profit * 3600.0 / totalSeconds).ToString("N0", CultureInfo.InvariantCulture) : "—";
            var roiText = full > 0 ? $"{profit / full:P1}" : "—";
            var breakeven = (1.0 - feeRate) > 0 ? full / (1.0 - feeRate) : full;

            _summaryText.Text =
                $"现金需求 {cash:N0}    库存机会成本 {full - cash:N0}    工单 {totalJobCost:N0}    销售费用 {tax:N0}\n" +
                $"预计净利 {profit:N0}    ROI {roiText}    每槽时 {hourlyText}    保本销售额 {breakeven:N0}    缓存星域 {regionId}";
            _summaryText.SetResourceReference(TextBlock.ForegroundProperty, profit >= 0 ? "PositiveBrush" : "DangerBrush");
            _statusText.Text = $"已合并 {_plans.Count} 个计划，共 {rows.Count} 项基础材料。";
        }
        catch (Exception ex)
        {
            _summaryText.Text = $"核算失败：{ex.Message}";
        }
    }

    private void CopyMultibuy()
    {
        if (_multibuyLines.Count == 0)
        {
            _statusText.Text = "当前没有可复制的采购项";
            return;
        }
        Clipboard.SetText(string.Join(Environment.NewLine, _multibuyLines));
        _statusText.Text = $"已复制 {_multibuyLines.Count} 项";
    }

    private void ExportMultibuy()
    {
        if (_multibuyLines.Count == 0)
        {
            _statusText.Text = "当前没有可导出的采购项";
            return;
        }

        var dlg = new SaveFileDialog
        {
            DefaultExt = ".txt",
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            FileName = "采购清单.txt"
        };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllText(dlg.FileName, string.Join(Environment.NewLine, _multibuyLines));
            _statusText.Text = $"已导出采购清单：{dlg.FileName}";
        }
    }

    /// <summary>
    /// 1:1 复刻 desktop/dealer_ui/insights.py planning(schedule=False) 与 app/batch.py compare()。
    /// </summary>
    private void ShowLayeredCompareDialog()
    {
        if (_plans.Count == 0)
        {
            _statusText.Text = "请先加入生产计划";
            return;
        }

        try
        {
            var regionA = _services.Config.DefaultOriginRegion;
            var regionB = _services.Config.DefaultDestinationRegion;
            var expanded = ExpandAllPlans(_plans, regionA);
            var lines = BuildLayeredCompareLines(expanded, regionA, regionB);
            ShowReportWindow("分层成本与异地销售", lines);
        }
        catch (Exception ex)
        {
            _statusText.Text = $"生成对比失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 1:1 复刻 desktop/dealer_ui/insights.py planning(schedule=True) 与 app/dealer/insights.py schedule()。
    /// </summary>
    private void ShowCharacterScheduleDialog()
    {
        if (_plans.Count == 0)
        {
            _statusText.Text = "请先加入生产计划";
            return;
        }

        var chars = _services.Characters.ListCharacters();
        if (chars.Count == 0)
        {
            _statusText.Text = "请先登录并同步生产角色";
            return;
        }

        try
        {
            var ch = SelectScheduleCharacter(chars, _host.ActiveCharacterId) ?? chars[0];
            var expanded = ExpandAllPlans(_plans, _services.Config.DefaultOriginRegion);
            var lines = BuildScheduleLines(expanded, ch);
            ShowReportWindow("排程建议", lines);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private List<string> BuildLayeredCompareLines(IReadOnlyList<ExpandedPlan> expanded, int regionA, int regionB)
    {
        var lines = new List<string>
        {
            "按当前材料价源核算各层单价，含工单费。中间件按实际产量分摊。"
        };

        var allIds = new HashSet<int>();
        foreach (var ep in expanded)
        {
            foreach (var j in ep.Jobs)
            {
                allIds.Add(j.ProductTypeId);
                foreach (var m in j.Materials)
                    allIds.Add(m.MaterialTypeId);
            }
        }

        var prices = LoadPriceAndSourceMap(regionA, allIds);
        var productsQty = new Dictionary<int, long>();
        var productTotalCost = new Dictionary<int, double?>();

        foreach (var ep in expanded)
        {
            var madeUnitCost = new Dictionary<int, double?>();
            foreach (var j in ep.Jobs.OrderByDescending(x => x.Depth))
            {
                double? selfCost = null;
                bool allOk = true;
                double matSum = 0;
                foreach (var (mid, qty) in j.Materials)
                {
                    double? unit = madeUnitCost.TryGetValue(mid, out var made)
                        ? made
                        : (prices.TryGetValue(mid, out var pi) && pi.Price > 0 ? pi.Price : null);
                    if (!unit.HasValue || unit.Value <= 0)
                    {
                        allOk = false;
                        break;
                    }
                    matSum += unit.Value * qty;
                }

                if (allOk && j.QuantityProduced > 0)
                    selfCost = (matSum + j.JobCost) / j.QuantityProduced;

                madeUnitCost[j.ProductTypeId] = selfCost;
                var buyUnit = prices.TryGetValue(j.ProductTypeId, out var buyPi) && buyPi.Price > 0 ? (double?)buyPi.Price : null;

                var selfText = selfCost.HasValue ? selfCost.Value.ToString("N2", CultureInfo.InvariantCulture) : "缺价";
                var buyText = buyUnit.HasValue ? buyUnit.Value.ToString("N2", CultureInfo.InvariantCulture) : "缺价";
                lines.Add($"第 {j.Depth + 1} 层 · {j.ProductName}    自产 {selfText}    采购 {buyText}");

                if (j.Depth == 0)
                {
                    productsQty[j.ProductTypeId] = productsQty.GetValueOrDefault(j.ProductTypeId) + j.QuantityProduced;
                    if (!selfCost.HasValue)
                    {
                        productTotalCost[j.ProductTypeId] = null;
                    }
                    else if (!productTotalCost.TryGetValue(j.ProductTypeId, out var prev))
                    {
                        productTotalCost[j.ProductTypeId] = selfCost.Value * j.QuantityProduced;
                    }
                    else if (prev.HasValue)
                    {
                        productTotalCost[j.ProductTypeId] = prev.Value + selfCost.Value * j.QuantityProduced;
                    }
                }
            }
        }

        lines.Add(string.Empty);
        lines.Add("即时出售净利 · 逐档买单，含税与滑点，异地扣除单程运费");

        var stamps = _services.Db.GetHubStamps();
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var typeVolumes = LoadTypeMeta(productsQty.Keys);
        var freightTotal = double.TryParse((_freightBox.Text ?? "0").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f > 0 ? f : 0;

        int[] regions = regionA == regionB ? [regionA] : [regionA, regionB];
        foreach (var kv in productsQty)
        {
            var tid = kv.Key;
            var n = kv.Value;
            var (name, vol) = typeVolumes.TryGetValue(tid, out var meta) ? meta : ($"Type #{tid}", 0.0);
            var cost = productTotalCost.GetValueOrDefault(tid);

            foreach (var rid in regions)
            {
                var hubName = AppConfig.Hubs.TryGetValue(rid, out var hub) ? hub.Name : $"Region #{rid}";
                var label = $"{name} × {n:N0} · {hubName}";
                var hasFreshStamp = stamps.TryGetValue(rid, out var stamp) && (nowUnix - stamp) <= 900;

                if (!hasFreshStamp || !cost.HasValue || (rid == regionB && regionB != regionA && vol <= 0))
                {
                    lines.Add($"{label} · 成本、体积或有效报价不足（请先在「市场交易 → 跨星域即时成交 / 挂单估算」同步枢纽盘口）");
                    continue;
                }

                var buyOrders = _services.Db.GetTypeOrders(rid, tid, isBuy: true);
                long remaining = n;
                double revenue = 0;
                foreach (var ord in buyOrders)
                {
                    if (remaining < Math.Min(ord.Remaining, ord.MinVolume))
                        continue;
                    var take = Math.Min(ord.Remaining, remaining);
                    revenue += take * ord.Price;
                    remaining -= take;
                    if (remaining == 0) break;
                }

                if (remaining > 0)
                {
                    lines.Add($"{label} · 买单深度不足（缺口 {remaining:N0}）");
                }
                else
                {
                    var taxFactor = 1.0 - DefaultSalesTaxPercent / 100.0;
                    var slipFactor = 1.0 - DefaultSlippagePercent / 100.0;
                    var extraFreight = rid == regionB && regionB != regionA ? freightTotal : 0;
                    var net = revenue * taxFactor * slipFactor - cost.Value - extraFreight;
                    lines.Add($"{label} · {net:N2} ISK");
                }
            }
        }

        return lines;
    }

    private void ShowMultiPilotScheduleDialog()
    {
        if (_plans.Count == 0) { _statusText.Text = "请先加入生产计划"; return; }
        var expanded = ExpandAllPlans(_plans, _services.Config.DefaultOriginRegion);
        var jobs = expanded.SelectMany(e => e.Jobs).ToList();
        var reactions = jobs.Count(j => !j.Activity.Equals("manufacturing", StringComparison.OrdinalIgnoreCase));
        var manufacturing = jobs.Where(j => j.Activity.Equals("manufacturing", StringComparison.OrdinalIgnoreCase)).ToList();
        var notices = new List<string>();
        if (reactions > 0) notices.Add($"有 {reactions} 项反应工单未纳入本次仅制造排程。");
        IReadOnlyDictionary<long, ManualSkillProfile> manualSkills = new Dictionary<long, ManualSkillProfile>();
        string manualSkillsNote;
        try
        {
            manualSkills = ManualSkillProfiles.Read(System.IO.Path.Combine(_services.Config.DataDirectory, "manual-skill-profiles.json"));
            if (manualSkills.Count > 0)
            {
                manualSkillsNote = $"技能等级使用主程序人工档：{manualSkills.Count} 个角色覆盖，其中 {manualSkills.Values.Count(p => !p.UseEsiActiveSkills)} 个仅用人工等级、其余与主库 ESI 有效技能合并。";
                notices.Add(manualSkillsNote + "人工档来自显式导入或本地配置，可能过期；仅用于试排，不改变角色实际技能。");
            }
            else manualSkillsNote = "仅按主库 ESI 有效技能试排；未配置主程序人工技能档。";
        }
        catch (Exception ex)
        {
            manualSkills = new Dictionary<long, ManualSkillProfile>();
            manualSkillsNote = "主程序人工技能档无法读取，已回退为仅用主库 ESI 有效技能：" + ex.Message;
            notices.Add(manualSkillsNote);
        }
        var demands = manufacturing.Select(job => new MainScheduleDemand(
            $"{job.ProductName}（{job.Activity}）", job.BlueprintTypeId, job.Runs, (decimal)(1.0 - job.FacilityTimeBonusPercent / 100.0), (decimal)(1.0 - job.FacilityMaterialBonusPercent / 100.0))).ToList();
        MainScheduleAllocation allocation;
        try
        {
            var inventory = MainScheduleSnapshotLoader.Load(_services.Db, [], allBlueprints: true, manualSkills: manualSkills);
            allocation = MainScheduleAllocator.Allocate(inventory, demands);
        }
        catch (Exception ex)
        {
            allocation = new MainScheduleAllocation([], [$"无法匹配物理蓝图：{ex.Message}"]);
        }
        var orders = allocation.Orders.ToList();
        notices.AddRange(allocation.Notices);
        IReadOnlyList<ShoppingStockLocation> stockLocations = [];
        if (orders.Count > 0)
        {
            try { stockLocations = MainScheduleSnapshotLoader.LoadStockLocations(_services.Db, orders.Select(o => o.Scope)); }
            catch (Exception ex) { notices.Add("读取主库库存地点失败，无法做跨地点调入试算：" + ex.Message); }
        }
        IReadOnlyDictionary<long, string> locationLabels = new Dictionary<long, string>();
        try { locationLabels = MainScheduleSnapshotLoader.LoadLocationLabels(_services.Db, stockLocations.Select(x => x.SiteId)); }
        catch (Exception ex) { notices.Add("读取本地地点名称失败，将仅显示地点 ID：" + ex.Message); }
        string SiteLabel(long id) => locationLabels.TryGetValue(id, out var name) ? $"{name} (#{id})" : $"地点 #{id}";
        var siteOptions = new List<KeyValuePair<long?, string>> { new(null, "全部地点库存（不调拨）") };
        siteOptions.AddRange(stockLocations.Where(x => x.SiteId > 0).GroupBy(x => x.SiteId).OrderByDescending(g => g.Sum(x => x.Quantity)).ThenBy(g => g.Key)
            .Select(g => new KeyValuePair<long?, string>(g.Key, $"采购目的地：{SiteLabel(g.Key)} · 现有 {g.Sum(x => x.Quantity):N0} 件")));

        var window = new Window
        {
            Title = "多角色制造排程 · 主程序数据试排（不写库）",
            Width = 1050, Height = 610, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this)
        };
        var panel = new DockPanel { Margin = new Thickness(12) };
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var linked = new CheckBox { Content = "依赖排程并核对库存（主库全部地点，含在用）", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var shopping = new CheckBox { Content = "试算采购需求（库存+计划确定产出抵扣）", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var calculate = new Button { Content = "计算多角色排程" };
        calculate.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        var targetSite = new ComboBox { ItemsSource = siteOptions, DisplayMemberPath = "Value", SelectedIndex = 0, Width = 270, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), ToolTip = "用于采购试算：选择单一目的地时只扣该地点及其容器内库存，再从同一归属其他地点按可用量提出调拨建议。排程依赖核对仍使用全部地点库存。" };
        bar.Children.Add(linked); bar.Children.Add(shopping); bar.Children.Add(targetSite); bar.Children.Add(calculate);
        DockPanel.SetDock(bar, Dock.Top); panel.Children.Add(bar);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(status, Dock.Bottom); panel.Children.Add(status);
        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true };
        foreach (var (header, binding, format, width) in new[]
        {
            ("角色", nameof(ScheduledOperation.Pilot), "", 170), ("槽", nameof(ScheduledOperation.Slot), "", 48), ("蓝图", nameof(ScheduledOperation.BlueprintName), "", 190),
            ("物理实例", nameof(ScheduledOperation.InstanceId), "", 120), ("流程", nameof(ScheduledOperation.Runs), "N0", 64),
            ("开始", nameof(ScheduledOperation.Start), "", 108), ("完成", nameof(ScheduledOperation.Finish), "", 108),
            ("工时", nameof(ScheduledOperation.Duration), "", 108), ("前置实例", nameof(ScheduledOperation.Parents), "", 130)
        })
            grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(binding) { StringFormat = format }, Width = width });
        var shoppingGrid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true };
        foreach (var (header, binding, format, width) in new[]
        {
            ("材料", "Material.Name", "", 190), ("总需求", "Material.Needed", "N0", 90), ("库存抵扣", "Material.Stock", "N0", 90),
            ("计划产出抵扣", "Material.Planned", "N0", 105), ("仍需采购", "Material.Buy", "N0", 90),
            ("参考单价 ISK", nameof(ShoppingTrialRow.UnitPrice), "", 110), ("预计采购金额 ISK", nameof(ShoppingTrialRow.EstimatedPurchaseCost), "", 140), ("价源", nameof(ShoppingTrialRow.PriceSource), "", 110)
        })
            shoppingGrid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(binding) { StringFormat = format }, Width = width });
        var transferGrid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true };
        foreach (var (header, binding, format, width) in new[]
        {
            ("归属", nameof(ShoppingTransferRow.Scope), "", 110), ("材料", nameof(ShoppingTransferRow.MaterialName), "", 210), ("调出地点（本地名称/ID）", nameof(ShoppingTransferRow.FromSite), "", 230),
            ("目的地点（本地名称/ID）", nameof(ShoppingTransferRow.ToSite), "", 230), ("建议调拨数量", nameof(ShoppingTransferRow.Quantity), "N0", 120)
        })
            transferGrid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(binding) { StringFormat = format }, Width = width });
        IReadOnlyList<ShoppingMaterial> currentShopping = [];
        IReadOnlyList<ShoppingTransfer> currentTransfers = [];
        IReadOnlyDictionary<int, decimal> transferVolumes = new Dictionary<int, decimal>();
        var trialActions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var copyTrial = new Button { Content = "复制缺口 EVE 多买", Margin = new Thickness(0, 0, 6, 0), ToolTip = "只复制仍需采购的净缺口：材料名 空格 数量；不含库存已抵扣、计划产出或拟调拨数量。" };
        var exportTrial = new Button { Content = "导出缺口采购清单" };
        trialActions.Children.Add(copyTrial); trialActions.Children.Add(exportTrial);
        var haulBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        TextBox HaulField(string label, string value)
        {
            haulBar.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 3, 0) });
            var box = new TextBox { Text = value, Width = 82, VerticalAlignment = VerticalAlignment.Center }; haulBar.Children.Add(box); return box;
        }
        var haulCapacity = HaulField("货舱 m³", "10000"); var haulRate = HaulField("运费 ISK/m³", "0");
        var haulOutbound = HaulField("去程 ISK/趟", "0"); var haulInbound = HaulField("返程 ISK/趟", "0");
        var haulReturnLast = new CheckBox { Content = "每条路线末趟也返回", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        haulBar.Children.Add(haulReturnLast);
        var haulHint = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6), Text = "仅对当前调拨建议试算：按归属与起终点路线分组，单件体积降序装舱，趟数可能高于最优值；使用主库物品体积（packaged_volume 优先，否则 volume）。报价已含往返时请将固定费填0。不检查航线可达性、货柜/舰船容量、燃料、在途或市场运费。" };
        var haulReport = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        var haulPanel = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(haulBar, Dock.Top); haulPanel.Children.Add(haulBar);
        DockPanel.SetDock(haulHint, Dock.Top); haulPanel.Children.Add(haulHint);
        DockPanel.SetDock(haulReport, Dock.Top); haulPanel.Children.Add(haulReport);
        haulPanel.Children.Add(transferGrid);
        var shoppingPanel = new DockPanel();
        DockPanel.SetDock(trialActions, Dock.Top); shoppingPanel.Children.Add(trialActions);
        shoppingPanel.Children.Add(shoppingGrid);
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "多角色排程", Content = grid });
        tabs.Items.Add(new TabItem { Header = "采购需求（试算）", Content = shoppingPanel });
        tabs.Items.Add(new TabItem { Header = "调拨建议（试算）", Content = haulPanel });
        panel.Children.Add(tabs);
        window.Content = panel;
        void RefreshHaul()
        {
            if (currentTransfers.Count == 0) { haulReport.Text = "当前没有调拨建议可供运输试算。"; return; }
            static bool ReadDecimal(string text, out decimal value) => decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
            if (!ReadDecimal(haulCapacity.Text, out decimal limit) || !ReadDecimal(haulRate.Text, out decimal cubic) || !ReadDecimal(haulOutbound.Text, out decimal go) || !ReadDecimal(haulInbound.Text, out decimal back) || limit <= 0 || cubic < 0 || go < 0 || back < 0)
            { haulReport.Text = "请填写正数货舱容量与非负运费。"; return; }
            try
            {
                var estimate = HaulEstimator.Estimate(currentTransfers.Select(t => new HaulItem(t.Scope, t.MaterialName, t.TypeId, SiteLabel(t.FromSiteId), t.ToSiteId, t.Quantity)).ToList(), transferVolumes, new(limit, cubic, go, back, haulReturnLast.IsChecked == true));
                var lines = estimate.Routes.Select(route => route.Estimated
                    ? $"{route.Owner} · {route.From} → {SiteLabel(route.Destination)}：{route.Volume:N3} m³ · {route.Trips:N0} 趟 · 返程 {route.Returns:N0} 趟 · 运费 {route.Cost:N2} ISK（{string.Join("；", route.Items.Select(i => $"{i.Name} × {i.Quantity:N0} [类型 {i.TypeId}]"))}）"
                    : $"{route.Owner} · {route.From} → {SiteLabel(route.Destination)}：{route.Error}");
                haulReport.Text = estimate.Complete
                    ? $"合计 {estimate.TotalVolume:N3} m³ · {estimate.TotalTrips:N0} 趟 · 运费 {estimate.TotalCost:N2} ISK · 体积费 {estimate.TotalVolume * cubic:N2} + 去程固定费 {estimate.TotalTrips * go:N2} + 返程 {estimate.TotalReturns:N0} 趟 {estimate.TotalReturns * back:N2}\n" + string.Join("\n", lines)
                    : "部分路线无法估算，暂不汇总。\n" + string.Join("\n", lines);
            }
            catch (OverflowException) { haulReport.Text = "数值过大，请检查货舱和费率。"; }
            catch (Exception ex) { haulReport.Text = "无法估算运输：" + ex.Message; }
        }
        foreach (var box in new[] { haulCapacity, haulRate, haulOutbound, haulInbound }) box.TextChanged += (_, _) => RefreshHaul();
        haulReturnLast.Click += (_, _) => RefreshHaul();
        RefreshHaul();
        void Run()
        {
            if (orders.Count == 0)
            {
                grid.ItemsSource = null; shoppingGrid.ItemsSource = null; transferGrid.ItemsSource = null; currentShopping = []; currentTransfers = [];
                status.Text = "没有可排的制造工单。" + (notices.Count > 0 ? "\n" + string.Join("\n", notices) : "");
                return;
            }
            try
            {
                bool depend = linked.IsChecked == true;
                var snapshot = MainScheduleSnapshotLoader.Load(_services.Db, orders, useStock: true, manualSkills: manualSkills);
                var plan = ManufacturingScheduler.Build(snapshot, orders, dependencies: depend, useStock: depend);
                grid.ItemsSource = plan;
                string shoppingNote = "";
                if (shopping.IsChecked == true)
                {
                    try
                    {
                        long? destination = targetSite.SelectedItem is KeyValuePair<long?, string> option ? option.Key : null;
                        var shopSnapshot = destination.HasValue ? MainScheduleSnapshotLoader.Load(_services.Db, orders, useStock: true, site: destination, manualSkills: manualSkills) : snapshot;
                        var result = ManufacturingShoppingCalculator.CalculateWithTransfers(shopSnapshot, orders.Select(o => new ShoppingOrder(o.Scope, o.InstanceId, o.BlueprintTypeId, o.Runs, o.MaterialFactor)).ToList(), useStock: true, usePlannedOutput: true, destination.HasValue ? stockLocations : null, destination);
                        var rows = result.Materials;
                        currentShopping = rows;
                        var priceInfo = LoadPriceAndSourceMap(_services.Config.DefaultOriginRegion, rows.Select(r => r.TypeId).ToList());
                        var referencePrices = priceInfo.ToDictionary(pair => pair.Key, pair => new ShoppingReferencePrice(pair.Value.Price, pair.Value.Source));
                        var valued = ShoppingValuationCalculator.Value(rows, referencePrices);
                        double estimatedPurchase = valued.EstimatedPurchase; int missingPrice = valued.MissingPriceMaterials;
                        var trialRows = valued.Rows.Select(item => new ShoppingTrialRow(item.Material,
                            item.UnitPrice.HasValue ? item.UnitPrice.Value.ToString("N2", CultureInfo.InvariantCulture) : "缺价",
                            item.EstimatedPurchaseCost.HasValue ? item.EstimatedPurchaseCost.Value.ToString("N2", CultureInfo.InvariantCulture) : item.Material.Buy == 0 ? "0.00" : "—",
                            item.PriceSource)).ToList();
                        shoppingGrid.ItemsSource = trialRows;
                        transferGrid.ItemsSource = result.Transfers.Select(t => new ShoppingTransferRow(t.Scope, t.MaterialName, SiteLabel(t.FromSiteId), SiteLabel(t.ToSiteId), t.Quantity)).ToList();
                        currentTransfers = result.Transfers;
                        transferVolumes = currentTransfers.Count > 0 ? MainScheduleSnapshotLoader.LoadCargoVolumes(_services.Db, currentTransfers.Select(t => t.TypeId)) : new Dictionary<int, decimal>();
                        RefreshHaul();
                        string valuation = missingPrice > 0
                            ? $"其中 {missingPrice} 种需采购材料缺参考价，已估价部分 {estimatedPurchase.ToString("N2", CultureInfo.InvariantCulture)} ISK（不完整，不代表总采购额）"
                            : $"预计采购金额参考 {estimatedPurchase.ToString("N2", CultureInfo.InvariantCulture)} ISK（仅按主库默认起运枢纽卖一优先/全服参考价，不含税费、运费、折扣或滑点）";
                        shoppingNote = destination.HasValue
                            ? $" · 采购试算（目的地 #{destination}）：{rows.Count} 种材料，{rows.Count(r => r.Buy > 0)} 种仍需采购，合计 {rows.Sum(r => r.Buy):N0} 件；仅扣目的地及容器内库存、再按同归属其他地点库存给出 {result.Transfers.Count} 条调拨建议共 {result.Transfers.Sum(t => t.Quantity):N0} 件；{valuation}；不含运费、在途或外购。"
                            : $" · 采购试算（全部地点）：{rows.Count} 种材料，{rows.Count(r => r.Buy > 0)} 种仍需采购，合计 {rows.Sum(r => r.Buy):N0} 件；按全部地点库存与计划内确定产出抵扣，未选择单一目的地故不提出调拨；{valuation}；不含运费或外购在途。";
                    }
                    catch (Exception ex) { shoppingGrid.ItemsSource = null; transferGrid.ItemsSource = null; currentShopping = []; currentTransfers = []; transferVolumes = new Dictionary<int, decimal>(); RefreshHaul(); shoppingNote = " · 采购试算失败：" + ex.Message; }
                }
                else { shoppingGrid.ItemsSource = null; transferGrid.ItemsSource = null; currentShopping = []; currentTransfers = []; transferVolumes = new Dictionary<int, decimal>(); RefreshHaul(); }
                status.Text = $"已排 {plan.Count}/{orders.Count} 项" + (plan.Count > 0 ? $" · 预计总历时 {plan.Max(x => x.Finish)}" : "") +
                              (depend ? " · 已核对计划内确定中间产物及主库库存，未扣外购/运输，未检查军团职位。" : " · 未启用排程依赖/库存等待，未检查外购或军团职位。") + shoppingNote +
                              (notices.Count > 0 ? "\n" + string.Join("\n", notices) : "") + "\n" + manualSkillsNote + "\n试排不写库、不改变实际技能，不创建游戏内工业任务。";
            }
            catch (Exception ex)
            {
                grid.ItemsSource = null; shoppingGrid.ItemsSource = null; transferGrid.ItemsSource = null; currentShopping = []; currentTransfers = []; transferVolumes = new Dictionary<int, decimal>(); RefreshHaul();
                status.Text = "无法排程：" + ex.Message + (notices.Count > 0 ? "\n" + string.Join("\n", notices) : "");
            }
        }
        calculate.Click += (_, _) => Run();
        linked.Click += (_, _) => { status.Text = "条件改变，请重新计算。"; };
        shopping.Click += (_, _) => { status.Text = "条件改变，请重新计算。"; };
        targetSite.SelectionChanged += (_, _) => { status.Text = "库存目的地已改变，请重新计算。"; };
        copyTrial.Click += (_, _) =>
        {
            var lines = BuildTrialMultibuyLines(currentShopping);
            if (lines.Count == 0) { status.Text = "当前没有仍需采购的净缺口可供复制。"; return; }
            try { Clipboard.SetText(string.Join(Environment.NewLine, lines)); status.Text = $"已复制 {lines.Count} 项仍需采购缺口（仅材料名与数量）。"; }
            catch (System.Runtime.InteropServices.ExternalException ex) { status.Text = "剪贴板正忙，未能复制缺口采购项：" + ex.Message; }
        };
        exportTrial.Click += (_, _) =>
        {
            var lines = BuildTrialMultibuyLines(currentShopping);
            if (lines.Count == 0) { status.Text = "当前没有仍需采购的净缺口可供导出。"; return; }
            var dlg = new SaveFileDialog { DefaultExt = ".txt", Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*", FileName = "排程采购缺口.txt" };
            if (dlg.ShowDialog() != true) return;
            try { File.WriteAllText(dlg.FileName, string.Join(Environment.NewLine, lines)); status.Text = $"已导出 {lines.Count} 项仍需采购净缺口：{dlg.FileName}"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { status.Text = "无法导出采购缺口：" + ex.Message; }
        };
        Run();
        window.ShowDialog();
    }

    internal static List<string> BuildTrialMultibuyLines(IReadOnlyList<ShoppingMaterial> rows)
        => rows.Where(row => row.Buy > 0).Select(row => $"{row.Name} {row.Buy.ToString(CultureInfo.InvariantCulture)}").ToList();

    internal static CharacterProfileRecord? SelectScheduleCharacter(IReadOnlyList<CharacterProfileRecord> characters,long? activeCharacterId)
    {
        if(characters.Count==0)return null;
        if(activeCharacterId is long id && characters.FirstOrDefault(c=>c.CharacterId==id) is {} active)return active;
        return characters[0];
    }

    private List<string> BuildScheduleLines(IReadOnlyList<ExpandedPlan> expanded, CharacterProfileRecord character)
    {
        var cid = character.CharacterId;
        var skills = _services.Characters.GetSkills(cid)
            .ToDictionary(s => s.SkillId, s => s.ActiveLevel);

        var jobs = _services.Characters.GetIndustryJobs(cid, "character");
        var busyMfg = jobs.Count(j =>
            j.ActivityId == 1
            && (j.Status.Equals("active", StringComparison.OrdinalIgnoreCase)
                || j.Status.Equals("paused", StringComparison.OrdinalIgnoreCase)));

        // 基础 1 + Mass Production (3387) + Advanced Mass Production (24625) - 进行中制造槽
        var totalSlots = 1 + skills.GetValueOrDefault(3387) + skills.GetValueOrDefault(24625);
        var freeSlots = totalSlots - busyMfg;
        if (freeSlots <= 0)
            throw new InvalidOperationException($"角色 {character.Name} 当前没有空闲制造槽（总槽 {totalSlots}，占用 {busyMfg}）");

        var busyBpItemIds = jobs
            .Where(j => j.Status.Equals("active", StringComparison.OrdinalIgnoreCase)
                        || j.Status.Equals("ready", StringComparison.OrdinalIgnoreCase)
                        || j.Status.Equals("paused", StringComparison.OrdinalIgnoreCase))
            .Select(j => j.BlueprintId)
            .ToHashSet();

        var charBlueprints = _services.Characters.GetBlueprints(cid, "character");
        var skillReqMap = LoadSkillRequirements();

        var slotFreeSec = new double[freeSlots];
        var usedRuns = new Dictionary<long, int>();
        var bpReadySec = new Dictionary<long, double>();

        var lines = new List<string>
        {
            $"按角色 {character.Name}（空闲制造槽 {freeSlots}/{totalSlots}）的技能、可用蓝图和原计划工时估算。单个计划按依赖顺序串行。",
            string.Empty
        };

        foreach (var ep in expanded)
        {
            double depsSec = 0;
            foreach (var job in ep.Jobs.OrderByDescending(x => x.Depth))
            {
                if (!job.Activity.Equals("manufacturing", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("当前排程仅支持制造工单");

                if (skillReqMap.TryGetValue(job.BlueprintTypeId, out var reqs))
                {
                    foreach (var (skillId, reqLevel) in reqs)
                    {
                        if (skills.GetValueOrDefault(skillId) < reqLevel)
                            throw new InvalidOperationException($"技能 {skillId} 未满足 {reqLevel} 级，或尚未同步");
                    }
                }

                var candidates = charBlueprints
                    .Where(b => b.TypeId == job.BlueprintTypeId
                                && !busyBpItemIds.Contains(b.ItemId)
                                && b.MaterialEfficiency >= job.Me
                                && b.TimeEfficiency >= job.Te
                                && ((b.Quantity != -2 && b.Runs == -1)
                                    || (b.Runs >= usedRuns.GetValueOrDefault(b.ItemId) + job.Runs)))
                    .OrderBy(b => bpReadySec.GetValueOrDefault(b.ItemId))
                    .ThenBy(b => b.Runs)
                    .ThenBy(b => b.ItemId)
                    .ToList();

                if (candidates.Count == 0)
                    throw new InvalidOperationException($"{job.ProductName} 缺少可用蓝图或流程不足（要求 ME≥{job.Me}, TE≥{job.Te}）");

                var picked = candidates[0];
                usedRuns[picked.ItemId] = usedRuns.GetValueOrDefault(picked.ItemId) + job.Runs;

                int bestSlot = 0;
                for (var s = 1; s < freeSlots; s++)
                {
                    if (slotFreeSec[s] < slotFreeSec[bestSlot])
                        bestSlot = s;
                }

                var start = Math.Max(slotFreeSec[bestSlot], Math.Max(depsSec, bpReadySec.GetValueOrDefault(picked.ItemId)));
                var end = start + job.TimeSeconds;
                slotFreeSec[bestSlot] = end;
                bpReadySec[picked.ItemId] = end;
                depsSec = end;

                lines.Add($"槽 {bestSlot + 1} · {start / 3600.0:F2}–{end / 3600.0:F2} 小时 · {job.ProductName} × {job.Runs:N0} · 蓝图 {picked.ItemId}");
            }
        }

        return lines;
    }

    private void ShowReportWindow(string title, IReadOnlyList<string> lines)
    {
        var box = new TextBox
        {
            Text = string.Join(Environment.NewLine, lines),
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(12),
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            BorderThickness = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Top
        };
        box.SetResourceReference(Control.BackgroundProperty, "PanelBgBrush");
        box.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");

        var win = new Window
        {
            Title = title,
            Width = 760,
            Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            Content = box
        };
        win.SetResourceReference(Control.BackgroundProperty, "AppBgBrush");
        win.Show();
    }

    private List<ExpandedPlan> ExpandAllPlans(IReadOnlyList<ProductionPlanItem> plans, int regionId)
    {
        var productBpMap = LoadProductBlueprintLookup();
        var result = new List<ExpandedPlan>(plans.Count);

        foreach (var p in plans)
        {
            var act = string.IsNullOrWhiteSpace(p.Activity) ? "manufacturing" : p.Activity;
            var rootCalc = _services.Industry.CalculateBlueprint(
                p.BlueprintTypeId,
                act,
                p.Runs,
                p.Me,
                p.Te,
                p.MaterialBonusPercent,
                p.TimeBonusPercent,
                DefaultSystemCostIndex,
                DefaultFacilityTax,
                DefaultSccTax,
                DefaultSalesTaxPercent,
                DefaultBrokerFeePercent,
                regionId);

            if (rootCalc is null) continue;

            var baseMats = new Dictionary<int, long>();
            var jobs = new List<ExpandedJob>();
            var visiting = new HashSet<int> { rootCalc.ProductTypeId };

            void ExpandNode(int bpId, string nodeAct, int runs, int me, int te, double matBonus, double timeBonus, int depth, BlueprintCalcResult calc)
            {
                jobs.Add(new ExpandedJob(
                    depth,
                    bpId,
                    nodeAct,
                    calc.ProductTypeId,
                    calc.ProductName,
                    runs,
                    me,
                    te,
                    calc.ProductQuantity,
                    calc.InstallFee,
                    calc.TimeSeconds,
                    matBonus,
                    timeBonus,
                    calc.Materials.Select(m => (m.TypeId, m.RequiredQty)).ToList()));

                foreach (var mat in calc.Materials)
                {
                    if (depth + 1 < DefaultMaxDepth
                        && mat.HasBlueprint
                        && !visiting.Contains(mat.TypeId)
                        && productBpMap.TryGetValue(mat.TypeId, out var sub))
                    {
                        var subRuns = (int)Math.Ceiling(mat.RequiredQty / (double)Math.Max(1, sub.QuantityPerRun));
                        var subMe = sub.Activity == "reaction" ? 0 : me;
                        var subTe = sub.Activity == "reaction" ? 0 : te;
                        var subCalc = _services.Industry.CalculateBlueprint(
                            sub.BlueprintTypeId,
                            sub.Activity,
                            subRuns,
                            subMe,
                            subTe,
                            matBonus,
                            timeBonus,
                            DefaultSystemCostIndex,
                            DefaultFacilityTax,
                            DefaultSccTax,
                            DefaultSalesTaxPercent,
                            DefaultBrokerFeePercent,
                            regionId);
                        if (subCalc is not null)
                        {
                            visiting.Add(mat.TypeId);
                            ExpandNode(sub.BlueprintTypeId, sub.Activity, subRuns, subMe, subTe, matBonus, timeBonus, depth + 1, subCalc);
                            visiting.Remove(mat.TypeId);
                            continue;
                        }
                    }

                    baseMats[mat.TypeId] = baseMats.GetValueOrDefault(mat.TypeId) + mat.RequiredQty;
                }
            }

            ExpandNode(p.BlueprintTypeId, act, p.Runs, p.Me, p.Te, p.MaterialBonusPercent, p.TimeBonusPercent, 0, rootCalc);

            result.Add(new ExpandedPlan(
                p,
                rootCalc.ProductTypeId,
                rootCalc.ProductName,
                rootCalc.ProductQuantity,
                baseMats,
                jobs));
        }

        return result;
    }

    private Dictionary<int, (int BlueprintTypeId, string Activity, long QuantityPerRun)> LoadProductBlueprintLookup()
    {
        var map = new Dictionary<int, (int, string, long)>();
        using var conn = OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT product_type_id, blueprint_type_id, activity, quantity
            FROM sde_activity_products
            WHERE activity IN ('manufacturing', 'reaction')
            ORDER BY CASE activity WHEN 'manufacturing' THEN 0 ELSE 1 END, blueprint_type_id;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var prodId = r.GetInt32(0);
            if (!map.ContainsKey(prodId))
                map[prodId] = (r.GetInt32(1), r.GetString(2), Math.Max(1, r.GetInt64(3)));
        }
        return map;
    }

    private Dictionary<int, List<(int SkillId, int Level)>> LoadSkillRequirements()
    {
        var map = new Dictionary<int, List<(int, int)>>();
        using var conn = OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT blueprint_type_id, skill_type_id, level FROM sde_activity_skills WHERE activity = 'manufacturing';";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var bp = r.GetInt32(0);
            if (!map.TryGetValue(bp, out var list))
            {
                list = [];
                map[bp] = list;
            }
            list.Add((r.GetInt32(1), r.GetInt32(2)));
        }
        return map;
    }

    private Dictionary<int, string> LoadTypeNames(IReadOnlyCollection<int> typeIds)
    {
        var map = new Dictionary<int, string>();
        if (typeIds.Count == 0) return map;
        using var conn = OpenReadOnlyConnection();
        foreach (var chunk in typeIds.Distinct().Chunk(400))
        {
            using var cmd = conn.CreateCommand();
            var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
            cmd.CommandText = $"SELECT type_id, COALESCE(NULLIF(name_zh, ''), NULLIF(name_en, ''), 'Type #' || type_id) FROM sde_types WHERE type_id IN ({marks});";
            for (var i = 0; i < chunk.Length; i++)
                cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                map[r.GetInt32(0)] = r.GetString(1);
        }
        return map;
    }

    private Dictionary<int, (string Name, double Volume)> LoadTypeMeta(IEnumerable<int> typeIds)
    {
        var map = new Dictionary<int, (string, double)>();
        var list = typeIds.Distinct().ToList();
        if (list.Count == 0) return map;
        using var conn = OpenReadOnlyConnection();
        foreach (var chunk in list.Chunk(400))
        {
            using var cmd = conn.CreateCommand();
            var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
            cmd.CommandText = $"""
                SELECT type_id,
                       COALESCE(NULLIF(name_zh, ''), NULLIF(name_en, ''), 'Type #' || type_id),
                       CASE WHEN packaged_volume > 0 THEN packaged_volume ELSE COALESCE(volume, 0) END
                FROM sde_types
                WHERE type_id IN ({marks});
                """;
            for (var i = 0; i < chunk.Length; i++)
                cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                map[r.GetInt32(0)] = (r.GetString(1), r.GetDouble(2));
        }
        return map;
    }

    private Dictionary<int, (double Price, string Source)> LoadPriceAndSourceMap(int regionId, IReadOnlyCollection<int> typeIds)
    {
        var map = new Dictionary<int, (double, string)>();
        if (typeIds.Count == 0) return map;
        using var conn = OpenReadOnlyConnection();
        foreach (var chunk in typeIds.Distinct().Chunk(400))
        {
            var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT type_id, average_price, adjusted_price FROM market_prices WHERE type_id IN ({marks});";
                for (var i = 0; i < chunk.Length; i++)
                    cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var tid = r.GetInt32(0);
                    var avg = r.IsDBNull(1) ? 0 : r.GetDouble(1);
                    var adj = r.IsDBNull(2) ? 0 : r.GetDouble(2);
                    if (avg > 0) map[tid] = (avg, "全服均价");
                    else if (adj > 0) map[tid] = (adj, "官方估值");
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT type_id, MIN(price) FROM hub_orders WHERE region_id = $reg AND is_buy = 0 AND type_id IN ({marks}) GROUP BY type_id;";
                cmd.Parameters.AddWithValue("$reg", regionId);
                for (var i = 0; i < chunk.Length; i++)
                    cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var p = r.GetDouble(1);
                    if (p > 0) map[r.GetInt32(0)] = (p, "枢纽卖一");
                }
            }
        }
        return map;
    }

    private SqliteConnection OpenReadOnlyConnection()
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

    private static TextBlock MakeLabel(string text, double leftMargin = 0) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(leftMargin, 0, 4, 0)
    };

    private static Style CreateRightAlignStyle()
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        return style;
    }
}
