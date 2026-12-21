using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「工业制造 → 生产规划」页面（desktop/main.py 标签 8：生产规划）。
/// 支持目标产品搜索、多级展开（最大层数）、ME/TE 与流程数设置、实物蓝图绑定入口、
/// 抵扣已同步个人库存、批次清单管理（添加/删除/清空/汇总全部批次）及复制 EVE 多买清单。
/// </summary>
public sealed class PlannerView : UserControl
{
    private const double DefaultFacilityMaterialBonus = 0.0;
    private const double DefaultFacilityTimeBonus = 0.0;
    private const double DefaultSystemCostIndex = 5.0;
    private const double DefaultFacilityTax = 0.25;
    private const double DefaultSccTax = 4.0;
    private const double DefaultSalesTax = 1.5;
    private const double DefaultBrokerFee = 1.0;

    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    // 顶栏控件（对照 desktop/main.py pbar）
    private readonly TextBox _runsBox = new() { Text = "1", Width = 54 };
    private readonly Button _buildPlanButton = new() { Content = "生成计划", Margin = new Thickness(6, 0, 10, 0) };
    private readonly TextBox _targetQueryBox = new() { Width = 140 };
    private readonly Button _searchTargetButton = new() { Content = "搜索", Margin = new Thickness(4, 0, 4, 0) };
    private readonly ComboBox _targetCombo = new() { Width = 240 };
    private readonly TextBox _depthBox = new() { Text = "3", Width = 44 };
    private readonly TextBox _meBox = new() { Text = "10", Width = 40 };
    private readonly TextBox _teBox = new() { Text = "20", Width = 40 };
    private readonly ComboBox _scope = new(){Width=178,SelectedValuePath=nameof(ScopeOption.Key)};
    private readonly TextBox _location = new(){Width=105,ToolTip="留空统计所选范围内全部位置，或输入直接位置 ID"};
    private readonly CheckBox _missing = new(){Content="只看缺价或深度不足",VerticalAlignment=VerticalAlignment.Center};
    private IReadOnlyList<ExpandedPlanSnapshot> _shown=[];
    private bool _batch, _loadingScopes;    // 第二行控件（对照 desktop/main.py inst + 批次管理）
    private readonly Button _pickInstanceButton = new() { Content = "选择实物蓝图" };
    private readonly Button _clearInstanceButton = new() { Content = "解除指定", Margin = new Thickness(4, 0, 0, 0) };
    private readonly TextBlock _instanceLabel = new()
    {
        Text = "未指定实物", MaxWidth = 250, TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(8, 0, 12, 0)
    };
    private readonly Button _addBatchButton = new() { Content = "加入批量采购", Margin = new Thickness(6, 0, 0, 0) };
    private readonly Button _sumAllBatchButton = new() { Content = "汇总全部批次", Margin = new Thickness(6, 0, 0, 0) };
    private readonly Button _removePlanButton = new() { Content = "删除所选批次", Margin = new Thickness(6, 0, 0, 0) };
    private readonly Button _clearPlansButton = new() { Content = "清空批次", Margin = new Thickness(6, 0, 0, 0) };
    private readonly Button _copyMultibuyButton = new() { Content = "复制 EVE 多买", Margin = new Thickness(6, 0, 0, 0) };

    // 摘要标签（对照 desktop/main.py plan_summary）
    private readonly TextBlock _summaryText = new()
    {
        Text = "请在「目标产品」里搜索并选择产品，点击「生成计划」或「汇总全部批次」。",
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 6)
    };

    // 已保存的批次清单表
    private readonly DataGrid _planListGrid = new();

    // 购物清单表（对照 desktop/main.py plan_tree）
    private readonly DataGrid _shoppingGrid = new() { RowHeight = 28 };

    // 当前状态
    private ExpandedPlanSnapshot? _currentPlan;
    private readonly List<string> _multibuyLines = [];
    private string? _selectedInstanceNote;
    private int? _selectedInstanceBpTypeId;
    private int? _selectedInstanceMe;
    private int? _selectedInstanceTe;

    private sealed record TargetOption(int ProductTypeId, int BlueprintTypeId, string ProductName, string BlueprintName, string Activity)
    {
        public override string ToString() => $"{ProductName}（{ProductTypeId}）";
    }

    private sealed record ExpandedPlanSnapshot(
        int BlueprintTypeId,
        string BlueprintName,
        int ProductTypeId,
        string ProductName,
        string Activity,
        int Runs,
        int Me,
        int Te,
        int MaxDepth,
        long OutputQty,
        double MaterialCost,
        double JobCost,
        double ProductRevenueNet,
        double TotalTimeSeconds,
        Dictionary<int, long> BaseMaterials,
        List<string> Notes, double MaterialBonus=0, double TimeBonus=0);

    static readonly string[] Stages=["待核对","缺料","可启动","可交付","已交付"];
    public sealed record PlanBatchRowVm(
        long Id,
        int BlueprintTypeId,
        string BlueprintName,
        int Runs,
        int Me,
        int Te,
        ProductionPlanItem Plan, string ActivityLabel,
        string Note)
    {
        public string Stage=>Stages[Math.Clamp(Plan.Stage,0,Stages.Length-1)];
    }

    public sealed record ShoppingRowVm(
        int TypeId,
        string Name,
        long Needed,
        long InStock,
        long ToBuy,
        string UnitPriceText,
        string BuyCostText, double? Jita, double? Amarr, string Issue)
    {
        internal Func<int,BitmapImage?>? IconLoader {get;init;}
        public BitmapImage? Icon=>IconLoader?.Invoke(TypeId);
    }

    public PlannerView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        if (TryFindResource("PrimaryButtonStyle") is Style primaryStyle)
            _buildPlanButton.Style = primaryStyle;

        var root = new Grid { Margin = new Thickness(8) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 顶栏
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 实物蓝图 & 批次操作栏
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 摘要
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 购物清单

        var topBar = BuildTopBar();
        Grid.SetRow(topBar, 0);
        root.Children.Add(topBar);

        var secondBar = BuildActionBar();
        Grid.SetRow(secondBar, 1);
        root.Children.Add(secondBar);

        var summaryBorder = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 4, 0, 6),
            Child = _summaryText
        };
        summaryBorder.SetResourceReference(Border.BackgroundProperty, "AppBgBrush");
        summaryBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");
        Grid.SetRow(summaryBorder, 2);
        root.Children.Add(summaryBorder);

        BuildBatchListSection();
        BuildShoppingGridColumns();
        _planListGrid.ToolTip = "双击批次重新计算，或选择汇总全部批次";
        BusinessWorkspace.FitColumns(_shoppingGrid);
        var results = new ResultPair("生产批次", _planListGrid, "购物清单", _shoppingGrid, preferSecond: true);
        Grid.SetRow(results, 3);
        root.Children.Add(results);
        _removePlanButton.IsEnabled = false;
        void UpdateRemove(object? sender, EventArgs args) =>
            _removePlanButton.IsEnabled = _planListGrid.IsVisible && _planListGrid.SelectedItem is PlanBatchRowVm;
        _planListGrid.SelectionChanged += UpdateRemove;
        _planListGrid.IsVisibleChanged += (sender, _) => UpdateRemove(sender, EventArgs.Empty);

        BusinessWorkspace.Band(root, topBar, secondBar);
        Content = root;
    }

    private UIElement BuildTopBar()
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };

        bar.Children.Add(MakeLabel("目标产品"));
        _targetQueryBox.Margin = new Thickness(4, 0, 0, 2);
        _targetQueryBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) SearchPlanTargets();
        };
        bar.Children.Add(_targetQueryBox);

        _searchTargetButton.Click += (_, _) => SearchPlanTargets();
        bar.Children.Add(_searchTargetButton);

        _targetCombo.Margin = new Thickness(0, 0, 8, 2);
        _targetCombo.SelectionChanged += (_, _) => ClearSelectedInstance(silent: true);
        bar.Children.Add(_targetCombo);

        bar.Children.Add(MakeLabel("流程数"));
        _runsBox.Margin = new Thickness(4, 0, 8, 2);
        bar.Children.Add(_runsBox);

        _buildPlanButton.Click += (_, _) => BuildCurrentPlan();
        bar.Children.Add(_buildPlanButton);

        bar.Children.Add(MakeLabel("最大层数"));
        _depthBox.Margin = new Thickness(4, 0, 8, 2);
        bar.Children.Add(_depthBox);

        bar.Children.Add(MakeLabel("ME"));
        _meBox.Margin = new Thickness(4, 0, 6, 2);
        bar.Children.Add(_meBox);

        bar.Children.Add(MakeLabel("TE"));
        _teBox.Margin = new Thickness(4, 0, 4, 2);
        bar.Children.Add(_teBox);

        bar.Children.Add(MakeLabel("  库存范围 "));
        bar.Children.Add(_scope);
        bar.Children.Add(MakeLabel("  位置 ID "));
        bar.Children.Add(_location);
        _scope.SelectionChanged+=(_,_)=>{if(!_loadingScopes && _scope.SelectedIndex>=0)RecomputeActiveView();};
        _location.TextChanged+=(_,_)=>{
            _multibuyLines.Clear();
            _shoppingGrid.IsEnabled=false;
            _summaryText.Text="位置已变更，请按回车或点击重新核算。";
        };
        _location.KeyDown+=(_,e)=>{if(e.Key==Key.Enter)RecomputeActiveView();};
        var recalc=new Button{Content="重新核算",Margin=new Thickness(6,0,8,0)};
        recalc.Click+=(_,_)=>RefreshData();
        bar.Children.Add(recalc);
        _missing.Click+=(_,_)=>FilterQuotes();
        bar.Children.Add(_missing);
        BusinessWorkspace.PairFields(bar);
        return bar;
    }

    private UIElement BuildActionBar()
    {
        var dock = new WrapPanel { Margin = new Thickness(0, 2, 0, 2) };

        var left = new WrapPanel();
        _pickInstanceButton.Click += (_, _) => _host.NavigateTo("instances");
        _clearInstanceButton.Click += (_, _) => ClearSelectedInstance(silent: false);
        _instanceLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        left.Children.Add(_pickInstanceButton);
        left.Children.Add(_clearInstanceButton);
        _instanceLabel.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = _instanceLabel });
        left.Children.Add(_instanceLabel);
        dock.Children.Add(left);

        var right = new WrapPanel { Margin = new(0, 3, 0, 0) };
        _addBatchButton.Click += (_, _) => AddCurrentToBatch();
        _sumAllBatchButton.Click += (_, _) => SummarizeAllBatches();
        _removePlanButton.Click += (_, _) => RemoveSelectedBatch();
        _clearPlansButton.Click += (_, _) => ClearAllBatches();
        _copyMultibuyButton.Click += (_, _) => CopyMultibuy();

        right.Children.Add(_copyMultibuyButton);
        right.Children.Add(_sumAllBatchButton);
        var menu=new ContextMenu();
        void Command(string text,int move=0,int? stage=null)
        {
            var item=new MenuItem{Header=text};
            item.Click+=(_,_)=>{
                if(_planListGrid.SelectedItem is not PlanBatchRowVm row || !_planListGrid.IsVisible)
                {_summaryText.Text="先在生产批次表选中一项。";return;}
                try
                {
                    _services.IndustryStore.UpdatePlanDisplay(row.Id,move,stage);
                    _planListGrid.Items.SortDescriptions.Clear();
                    ReloadBatchList();
                    _planListGrid.SelectedItem=_planListGrid.Items.Cast<PlanBatchRowVm>().FirstOrDefault(p=>p.Id==row.Id);
                    _planListGrid.ScrollIntoView(_planListGrid.SelectedItem);
                    _summaryText.Text="已保存本地批次顺序与手动状态。汇总仍包含全部批次。";
                }
                catch(Exception ex){_summaryText.Text=ex.Message;}
            };
            menu.Items.Add(item);
        }
        Command("移至最前",int.MinValue);Command("上移一位",-1);Command("下移一位",1);Command("移至最后",int.MaxValue);
        menu.Items.Add(new Separator());
        for(int i=0;i<Stages.Length;i++)Command("标为"+Stages[i],stage:i);
        var arrange=new Button{Content="批次顺序与状态 ▾",Margin=new Thickness(6,0,0,0)};
        arrange.Click+=(_,_)=>{menu.PlacementTarget=arrange;menu.Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom;menu.IsOpen=true;};
        right.Children.Add(arrange);
        right.Children.Add(_removePlanButton);
        right.Children.Add(_clearPlansButton);
        right.Children.Add(_addBatchButton);
        dock.Children.Add(right);

        return dock;
    }

    private void BuildBatchListSection()
    {
        var rightAlign = CreateRightAlignStyle();

        _planListGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "ID",
            Binding = new Binding(nameof(PlanBatchRowVm.Id)),
            ElementStyle = rightAlign,
            Width = new DataGridLength(55)
        });
        _planListGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "蓝图 / 目标", MinWidth = 150,
            Binding = new Binding(nameof(PlanBatchRowVm.BlueprintName)),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });
        _planListGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "流程数",
            Binding = new Binding(nameof(PlanBatchRowVm.Runs)) { StringFormat = "N0" },
            ElementStyle = rightAlign,
            Width = new DataGridLength(80)
        });
        _planListGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "ME",
            Binding = new Binding(nameof(PlanBatchRowVm.Me)),
            ElementStyle = rightAlign,
            Width = new DataGridLength(55)
        });
        _planListGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "TE",
            Binding = new Binding(nameof(PlanBatchRowVm.Te)),
            ElementStyle = rightAlign,
            Width = new DataGridLength(55)
        });
        _planListGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "活动",
            Binding = new Binding(nameof(PlanBatchRowVm.ActivityLabel)),
            Width = new DataGridLength(75)
        });
        _planListGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "备注",
            Binding = new Binding(nameof(PlanBatchRowVm.Note)),
            Width = new DataGridLength(160)
        });

        var stageStyle=new Style(typeof(DataGridCell),Application.Current.TryFindResource(typeof(DataGridCell)) as Style);
        string[] colors=["","#FFE0D9","#FFE7AC","#CEF1CA","#D7E0EC"];
        for(int i=1;i<Stages.Length;i++)
        {
            var rule=new MultiDataTrigger();
            rule.Conditions.Add(new Condition(new Binding("Stage"),Stages[i]));
            rule.Conditions.Add(new Condition(new Binding("IsSelected"){RelativeSource=RelativeSource.Self},false));
            rule.Setters.Add(new Setter(BackgroundProperty,(Brush)new BrushConverter().ConvertFromString(colors[i])!));
            rule.Setters.Add(new Setter(ForegroundProperty,Brushes.Black));
            stageStyle.Triggers.Add(rule);
        }
        _planListGrid.Columns.Insert(2,new DataGridTextColumn{Header="手动状态",Binding=new Binding("Stage"),CellStyle=stageStyle,Width=94});
        _planListGrid.MouseDoubleClick += (_, _) =>
        {
            if (_planListGrid.SelectedItem is not PlanBatchRowVm row) return;
            _runsBox.Text = row.Runs.ToString(CultureInfo.InvariantCulture);
            _meBox.Text = row.Me.ToString(CultureInfo.InvariantCulture);
            _teBox.Text = row.Te.ToString(CultureInfo.InvariantCulture);
            BuildPlanByBlueprintId(row.BlueprintTypeId, row.BlueprintName, row.Runs, row.Me, row.Te, row.Plan.Activity,row.Plan.MaterialBonusPercent,row.Plan.TimeBonusPercent);
        };


    }

    private void BuildShoppingGridColumns()
    {
        var rightAlign = CreateRightAlignStyle();

        // 第 1 列：购物清单（图标 + 名称，1:1 对照原版 #0 购物清单）
        var nameCol = new DataGridTemplateColumn
        {
            Header = "物品名称", MinWidth = 155,
            SortMemberPath = nameof(ShoppingRowVm.Name),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        };
        var panelFactory = new FrameworkElementFactory(typeof(StackPanel));
        panelFactory.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        panelFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        panelFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);

        var imgFactory = new FrameworkElementFactory(typeof(Image));
        imgFactory.SetValue(FrameworkElement.WidthProperty, 22.0);
        imgFactory.SetValue(FrameworkElement.HeightProperty, 22.0);
        imgFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        imgFactory.SetBinding(Image.SourceProperty, new Binding(nameof(ShoppingRowVm.Icon)));
        panelFactory.AppendChild(imgFactory);

        var txtFactory = new FrameworkElementFactory(typeof(TextBlock));
        txtFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        txtFactory.SetBinding(TextBlock.TextProperty, new Binding(nameof(ShoppingRowVm.Name)));
        panelFactory.AppendChild(txtFactory);

        nameCol.CellTemplate = new DataTemplate { VisualTree = panelFactory };
        _shoppingGrid.MinColumnWidth = 84;
        _shoppingGrid.Columns.Add(nameCol);

        // 第 2 列：需要（对照原版 need）
        _shoppingGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "需要",
            Binding = new Binding(nameof(ShoppingRowVm.Needed)) { StringFormat = "N0" },
            ElementStyle = rightAlign,
            Width = new DataGridLength(110)
        });

        // 第 3 列：已有库存
        _shoppingGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "已有库存",
            Binding = new Binding(nameof(ShoppingRowVm.InStock)) { StringFormat = "N0" },
            ElementStyle = rightAlign,
            Width = new DataGridLength(110)
        });

        // 第 4 列：需采购（对照原版 buy）
        _shoppingGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "需采购",
            Binding = new Binding(nameof(ShoppingRowVm.ToBuy)) { StringFormat = "N0" },
            ElementStyle = rightAlign,
            Width = new DataGridLength(110)
        });

        foreach(var (title,property) in new[]{("吉他缺口成本",nameof(ShoppingRowVm.Jita)),("艾玛缺口成本",nameof(ShoppingRowVm.Amarr))})
            _shoppingGrid.Columns.Add(new DataGridTextColumn{
                Header=title, Width=124,ElementStyle=rightAlign,SortMemberPath=property,
                Binding=new Binding(property){StringFormat="N2",TargetNullValue="—"}});
        _shoppingGrid.Columns.Add(new DataGridTextColumn{Header="报价状态",Width=185,Binding=new Binding(nameof(ShoppingRowVm.Issue))});
        // 第 5 列：单价
        _shoppingGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "估算单价",
            Binding = new Binding(nameof(ShoppingRowVm.UnitPriceText)),
            ElementStyle = rightAlign,
            Width = new DataGridLength(120)
        });

        // 第 6 列：采购小计
        _shoppingGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "估算小计",
            Binding = new Binding(nameof(ShoppingRowVm.BuyCostText)),
            ElementStyle = rightAlign,
            Width = new DataGridLength(130)
        });
    }

    public void RefreshData()
    {
        var key=_scope.SelectedValue as string;
        var choices=ScopeOption.List(_services.Characters);
        _loadingScopes=true;
        _scope.ItemsSource=choices;
        _scope.SelectedValue=choices.Any(x=>x.Key==key)?key:"none";
        _loadingScopes=false;
        RecomputeActiveView();
        if (_targetCombo.Items.Count == 0)
            SearchPlanTargets();
        ReloadBatchList();
    }

    /// <summary>
    /// 允许外部页面（如蓝图实物明细）指定具体实物蓝图并直接刷新状态。
    /// </summary>
    public void SelectBlueprintInstance(int blueprintTypeId, string label, int me, int te)
    {
        _currentPlan=null;
        _shown=[];
        _shoppingGrid.ItemsSource=null;
        _multibuyLines.Clear();
        _summaryText.Text="已带入实物蓝图，请核对库存范围与流程数后生成计划。";
        _selectedInstanceBpTypeId = blueprintTypeId;
        _selectedInstanceNote = label;
        _selectedInstanceMe = me;
        _selectedInstanceTe = te;
        _meBox.Text = me.ToString(CultureInfo.InvariantCulture);
        _teBox.Text = te.ToString(CultureInfo.InvariantCulture);
        _instanceLabel.Text = $"已指定：{label}（ME {me} / TE {te}）";
    }

    private void ClearSelectedInstance(bool silent)
    {
        _selectedInstanceBpTypeId = null;
        _selectedInstanceNote = null;
        _selectedInstanceMe = null;
        _selectedInstanceTe = null;
        _instanceLabel.Text = "未指定实物";
        if (!silent)
        {
            _currentPlan = null;
            _shown=[]; _shoppingGrid.ItemsSource = null;
            _multibuyLines.Clear();
            _summaryText.Text = "已解除实物蓝图指定。";
        }
    }

    private void SearchPlanTargets()
    {
        var q = (_targetQueryBox.Text ?? string.Empty).Trim();
        var options = new List<TargetOption>();

        try
        {
            using var conn = OpenReadOnlyConnection();
            using var cmd = conn.CreateCommand();
            var sql = """
                SELECT DISTINCT ap.product_type_id,
                                ap.blueprint_type_id,
                                COALESCE(NULLIF(pt.name_zh, ''), NULLIF(pt.name_en, ''), 'Type #' || ap.product_type_id) AS prod_name,
                                COALESCE(NULLIF(bt.name_zh, ''), NULLIF(bt.name_en, ''), 'Blueprint #' || ap.blueprint_type_id) AS bp_name,
                                ap.activity
                FROM sde_activity_products ap
                LEFT JOIN sde_types pt ON pt.type_id = ap.product_type_id
                LEFT JOIN sde_types bt ON bt.type_id = ap.blueprint_type_id
                WHERE ap.activity IN ('manufacturing', 'reaction')
                """;
            if (!string.IsNullOrEmpty(q))
            {
                if (int.TryParse(q, out var id))
                {
                    sql += " AND (ap.product_type_id = $id OR ap.blueprint_type_id = $id OR pt.name_zh LIKE $like OR pt.name_en LIKE $like OR bt.name_zh LIKE $like OR bt.name_en LIKE $like)";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$like", $"%{q}%");
                }
                else
                {
                    sql += " AND (pt.name_zh LIKE $like OR pt.name_en LIKE $like OR bt.name_zh LIKE $like OR bt.name_en LIKE $like)";
                    cmd.Parameters.AddWithValue("$like", $"%{q}%");
                }
            }
            sql += " ORDER BY prod_name LIMIT 60;";
            cmd.CommandText = sql;

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                options.Add(new TargetOption(
                    r.GetInt32(0),
                    r.GetInt32(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.GetString(4)));
            }
        }
        catch (Exception ex)
        {
            _summaryText.Text = $"搜索目标产品失败：{ex.Message}";
            return;
        }

        _targetCombo.Items.Clear();
        foreach (var opt in options)
            _targetCombo.Items.Add(opt);

        if (_targetCombo.Items.Count > 0)
        {
            _targetCombo.SelectedIndex = 0;
        }
        else
        {
            _summaryText.Text = string.IsNullOrEmpty(q)
                ? "当前 SDE 中尚无制造配方数据，请先在「设置」中导入 SDE。"
                : $"没有匹配「{q}」的制造产品（试试别的关键词）。";
        }
    }

    private void ReloadBatchList()
    {
        try
        {
            var plans = _services.IndustryStore.ListProductionPlans();
            var rows = plans.Select(p => new PlanBatchRowVm(
                p.Id,
                p.BlueprintTypeId,
                p.BlueprintName,
                p.Runs,
                p.Me,
                p.Te,
                p, p.Activity.Equals("reaction", StringComparison.OrdinalIgnoreCase) ? "反应" : "制造",
                p.Note)).ToList();
            _planListGrid.ItemsSource = rows;
        }
        catch (Exception ex)
        {
            _summaryText.Text = $"读取批次清单失败：{ex.Message}";
        }
    }

    private void BuildCurrentPlan()
    {
        if (!TryParseInt(_runsBox.Text, 1, 1_000_000, out var runs))
        {
            _summaryText.Text = "流程数必须为正整数。";
            return;
        }
        if (!TryParseInt(_meBox.Text, 0, 10, out var me))
        {
            _summaryText.Text = "ME 必须在 0 到 10 之间。";
            return;
        }
        if (!TryParseInt(_teBox.Text, 0, 20, out var te))
        {
            _summaryText.Text = "TE 必须在 0 到 20 之间。";
            return;
        }

        if (_selectedInstanceBpTypeId.HasValue)
        {
            BuildPlanByBlueprintId(
                _selectedInstanceBpTypeId.Value,
                _selectedInstanceNote ?? $"Blueprint #{_selectedInstanceBpTypeId.Value}",
                runs,
                _selectedInstanceMe ?? me,
                _selectedInstanceTe ?? te);
            return;
        }

        if (_targetCombo.SelectedItem is not TargetOption target)
        {
            _summaryText.Text = "请在「目标产品」里搜索并选择一个产品。";
            return;
        }

        BuildPlanByBlueprintId(target.BlueprintTypeId, target.ProductName, runs, me, te, target.Activity);
    }

    private void BuildPlanByBlueprintId(int blueprintTypeId, string displayName, int runs, int me, int te, string? activityHint = null, double materialBonus=0, double timeBonus=0)
    {
        var maxDepth = TryParseInt(_depthBox.Text, 1, 10, out var d) ? d : 3;
        var regionId = _services.Config.DefaultOriginRegion;

        try
        {
            _shown=[];
            _currentPlan=null;
            _multibuyLines.Clear();
            var snapshot = ExpandMultiLevel(blueprintTypeId, activityHint, runs, me, te, maxDepth, regionId,materialBonus,timeBonus);
            if (snapshot is null)
            {
                _shoppingGrid.ItemsSource=null;
                _summaryText.Text = $"「{displayName}」没有制造配方，无法制定生产计划。";

                return;
            }

            _currentPlan = snapshot;
            RenderShoppingList([snapshot], isBatchAggregate: false);
        }
        catch (Exception ex)
        {
            _shoppingGrid.ItemsSource=null;
            _summaryText.Text = $"生成计划失败：{ex.Message}";
        }
    }

    private void RecomputeActiveView()
    {
        if(_shown.Count==0)return;
        try{RenderShoppingList(_shown,_batch);}
        catch(Exception ex){_summaryText.Text="核算失败 · "+ex.Message;}
    }

    internal static void VerifyShopping(IHostNavigator host)
    {
        var dir=System.IO.Directory.CreateTempSubdirectory("dealer-plan-");
        try
        {
            using var services=new DesktopServices(dir.FullName);
            var store=services.Characters;
            foreach(var pilot in new[]{101,102})
                store.UpsertCharacter(new(pilot,"P"+pilot,9001,"Corp",0,0,"[]",0,0,1));
            store.ReplaceAssets(101,"character",[new(101,"character",1,34,55,"station","Hangar",1,false,false),
                new(101,"character",4,34,55,"station","Hangar",2,false,false)]);
            store.ReplaceAssets(9001,"corporation",[new(9001,"corporation",2,34,56,"station","Hangar",6,false,false)]);
            services.Db.ReplaceGlobalPrices([new(34,4,4)]);
            store.ReplaceSkills(101,[new(101,3380,2,5,0)]);
            store.ReplaceSkills(102,[new(102,3380,4,5,0)]);
            var rows = OverviewView.BuildOverviewSnapshot(services).Rows;
            if (rows.Count != 3 || rows.Single(x => x.IsCorporation).AssetsValue != 24 ||
                rows.Single(x => x.OwnerId == 101) is not { AssetsValue: 12 } a || a.Skills[3380] != 2 ||
                rows.Single(x => x.OwnerId == 102) is not { AssetsValue: 0 } b || b.Skills[3380] != 4)
                throw new System.IO.InvalidDataException("角色或军团汇总错误");
            if (b.CashText != "—" || b.InventoryText != "—" || b.RunningText != "—" ||
                b.OrdersValueText != "—" || b.FreeText != "—" || b.HasValue)
                throw new System.IO.InvalidDataException("未同步数据被当成零值");
            store.ReplaceAssets(102,"character",[]);
            store.ReplaceIndustryJobs(102,"character",[]);
            store.ReplaceBlueprints(102,"character",[]);
            store.ReplaceCharacterOrders(102,true,[]);
            store.UpsertCharacter(new(102,"P102",9001,"Corp",0,0,"[]",0,0,1),walletSynced:true);
            var zero = OverviewView.BuildOverviewSnapshot(services).Rows.Single(x => x.OwnerId == 102);
            if (!zero.Complete || zero.TotalValueText != "0.00" || zero.CashText != "0.00" ||
                zero.InventoryText != "0.00" || zero.FreeText != "0" || zero.RunningText != "0" ||
                zero.OrdersValueText != "0.00" || zero.CapitalRatioText != "—")
                throw new System.IO.InvalidDataException("已同步零值或占用率错误");
            store.ReplaceAssets(102,"character",[new(102,"character",3,35,55,"station","Hangar",2,false,false)]);
            var unpriced = OverviewView.BuildOverviewSnapshot(services).Rows.Single(x => x.OwnerId == 102);
            if (unpriced.Complete || unpriced.MissingPrices != 1 || unpriced.InventoryText != "—")
                throw new System.IO.InvalidDataException("未标记缺价资产");
            store.ReplaceAssets(102,"character",[]);
            services.Db.ReplaceHubOrders(10000002,1,[new(10000002,1,34,false,4,3,1),new(10000002,2,34,false,5,5,1)]);
            services.Db.ReplaceHubOrders(10000043,1,[new(10000043,3,34,false,3,4,1)]);
            var view=new PlannerView(services,host);
            view.RefreshData();
            if(view._scope.Items.Count!=5)throw new System.IO.InvalidDataException("军团重复");
            view._scope.SelectedValue="char:101";
            view.RenderShoppingList([new(1,"BP",2,"Item","manufacturing",1,0,0,1,1,0,0,100,1,new(){{34,8}},[])],false);
            ShoppingRowVm Row()=> (ShoppingRowVm)view._shoppingGrid.Items[0];
            if(Row() is not {InStock:3,ToBuy:5,Jita:22,Amarr:null})throw new System.IO.InvalidDataException("角色库存或深度报价");
            view._scope.SelectedValue="corp:9001";
            if(Row() is not {InStock:6,ToBuy:2,Jita:8,Amarr:6})throw new System.IO.InvalidDataException("军团库存");
            view._location.Text="55";
            view.RefreshData();
            if(Row().ToBuy!=8)throw new System.IO.InvalidDataException("位置过滤");
            view._missing.IsChecked=true;
            view.FilterQuotes();
            if(view._shoppingGrid.Items.Count!=1)throw new System.IO.InvalidDataException("缺价筛选");
            InventoryView.VerifyDistribution(services, host);
            var owners = new ComboBox();
            ScopeOption.Bind(owners, services, 101);
            owners.SelectedItem = owners.Items.Cast<ScopeOption>().Single(o => o.Key == "corp:9001");
            store.UpsertCharacter(new(102,"P102",9002,"Corp2",0,0,"[]",0,0,1));
            ScopeOption.Bind(owners, services, 101, keepSelection: true);
            if (owners.SelectedItem is not ScopeOption { Key: "corp:9001" } ||
                !owners.Items.Cast<ScopeOption>().Any(o => o.Key == "corp:9002"))
                throw new System.IO.InvalidDataException("新增军团或保留筛选失败");
            store.UpsertCharacter(new(101,"P101",9002,"Corp2",0,0,"[]",0,0,1));
            ScopeOption.Bind(owners, services, 101, keepSelection: true);
            if (owners.SelectedItem is not ScopeOption { Key: "char:101" })
                throw new System.IO.InvalidDataException("失效军团未切回当前角色");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(true);
        }
    }

    private void FilterQuotes()
    {
        if(_shoppingGrid.ItemsSource!=null)
            _shoppingGrid.Items.Filter=_missing.IsChecked==true ? o=>((ShoppingRowVm)o).Issue!="":null;
    }
    private void AddCurrentToBatch()
    {
        if (_currentPlan is null)
        {
            _summaryText.Text = "请先生成生产计划。";
            return;
        }

        try
        {
            var item = new ProductionPlanItem(
                0,
                _currentPlan.BlueprintTypeId,
                _currentPlan.ProductName,
                _currentPlan.Runs,
                _currentPlan.Me,
                _currentPlan.Te,
                _currentPlan.MaterialBonus,
                _currentPlan.TimeBonus,
                _currentPlan.Activity,
                _selectedInstanceNote ?? $"最大层数 {_currentPlan.MaxDepth}");

            _services.IndustryStore.AddProductionPlan(item);
            ReloadBatchList();
            _summaryText.Text = $"已加入批次：{_currentPlan.ProductName} × {_currentPlan.Runs:N0} 流程（ME {_currentPlan.Me} / TE {_currentPlan.Te}）。";
        }
        catch (Exception ex)
        {
            _summaryText.Text = $"加入批次失败：{ex.Message}";
        }
    }

    private void RemoveSelectedBatch()
    {
        if (_planListGrid.SelectedItem is not PlanBatchRowVm row)
        {
            _summaryText.Text = "请先在上方批次清单中选中要删除的条目。";
            return;
        }

        try
        {
            _services.IndustryStore.DeleteProductionPlan(row.Id);
            ReloadBatchList();
            _summaryText.Text = $"已删除批次：{row.BlueprintName} × {row.Runs:N0}。";
        }
        catch (Exception ex)
        {
            _summaryText.Text = $"删除批次失败：{ex.Message}";
        }
    }

    private void ClearAllBatches()
    {
        try
        {
            _services.IndustryStore.ClearProductionPlans();
            ReloadBatchList();
            _currentPlan = null;
            _shown=[]; _shoppingGrid.ItemsSource = null;
            _multibuyLines.Clear();
            _summaryText.Text = "已清空全部生产规划批次。";
        }
        catch (Exception ex)
        {
            _summaryText.Text = $"清空批次失败：{ex.Message}";
        }
    }

    private void SummarizeAllBatches()
    {
        _currentPlan=null;
        _shown=[];
        _shoppingGrid.ItemsSource=null;
        _multibuyLines.Clear();
        var plans = _services.IndustryStore.ListProductionPlans();
        if (plans.Count == 0)
        {
            _summaryText.Text = "当前没有已加入的批次，请先生成计划并点击「加入批量采购」。";
            return;
        }

        var maxDepth = TryParseInt(_depthBox.Text, 1, 10, out var d) ? d : 3;
        var regionId = _services.Config.DefaultOriginRegion;
        var snapshots = new List<ExpandedPlanSnapshot>(plans.Count);

        try
        {
            foreach (var p in plans)
            {
                var snap = ExpandMultiLevel(p.BlueprintTypeId, p.Activity, p.Runs, p.Me, p.Te, maxDepth, regionId,p.MaterialBonusPercent,p.TimeBonusPercent);
                if (snap is not null)
                    snapshots.Add(snap);
            }

            if (snapshots.Count != plans.Count)
            {
                _summaryText.Text = "有批次缺少可用配方，已停止汇总，避免漏算材料。";
                return;
            }

            _currentPlan = null;
            RenderShoppingList(snapshots, isBatchAggregate: true);
        }
        catch (Exception ex)
        {
            _summaryText.Text = $"汇总全部批次失败：{ex.Message}";
        }
    }

    private void RenderShoppingList(IReadOnlyList<ExpandedPlanSnapshot> plans, bool isBatchAggregate)
    {
        _shown=plans;
        _batch=isBatchAggregate;
        var sorts=_shoppingGrid.Items.SortDescriptions.ToArray();
        _shoppingGrid.ItemsSource=null;
        _multibuyLines.Clear();
        var mergedMaterials = new Dictionary<int, long>();
        double totalJobCost = 0;
        double totalNetRevenue = 0;
        double totalTimeSeconds = 0;
        var notes = new List<string>();

        foreach (var p in plans)
        {
            totalJobCost += p.JobCost;
            totalNetRevenue += p.ProductRevenueNet;
            totalTimeSeconds += p.TotalTimeSeconds;
            foreach (var kv in p.BaseMaterials)
                mergedMaterials[kv.Key] = mergedMaterials.GetValueOrDefault(kv.Key) + kv.Value;
            notes.AddRange(p.Notes);
        }

        long? location=null;
        if(!string.IsNullOrWhiteSpace(_location.Text))
        {
            if(!long.TryParse(_location.Text,out var id)||id<=0){_summaryText.Text="位置 ID 必须为正整数";return;}
            location=id;
        }
        var stockByType=ScopeOption.LoadStockMap(_services.Characters,_scope.SelectedItem as ScopeOption,location);
        var stamps=_services.Db.GetHubStamps();
        string Stamp(int region)
        {
            if(!stamps.TryGetValue(region,out var stamp)||stamp<=0)return "未同步";
            return DateTimeOffset.FromUnixTimeSeconds(stamp).LocalDateTime.ToString("MM-dd HH:mm")+
                (DateTimeOffset.UtcNow.ToUnixTimeSeconds()-stamp>900?" 过期":"");
        }
        double? jitaTotal=0,amarrTotal=0;
        var regionId = _services.Config.DefaultOriginRegion;
        var typeIds = mergedMaterials.Keys.ToList();
        var names = LoadTypeNames(typeIds);
        var prices = LoadEffectivePrices(regionId, typeIds);

        var rows = new List<ShoppingRowVm>(mergedMaterials.Count);
        var asks=LoadAsks(typeIds);

        double totalMaterialCost = 0;
        double buyCost = 0;
        int missingPriceCount = 0;

        foreach (var kv in mergedMaterials.OrderByDescending(x => x.Value))
        {
            var tid = kv.Key;
            var need = kv.Value;
            var inStock = stockByType.GetValueOrDefault(tid);
            var toBuy = Math.Max(0, need - inStock);
            var name = names.TryGetValue(tid, out var n) ? n : $"Type #{tid}";
            var unitPrice = prices.TryGetValue(tid, out var p) ? p : 0;

            if (unitPrice <= 0)
            {
                missingPriceCount++;
            }
            else
            {
                totalMaterialCost += need * unitPrice;
                buyCost += toBuy * unitPrice;
            }

            if (toBuy > 0)
                _multibuyLines.Add($"{name} {toBuy}");

            var issues=new List<string>();
            double? Cost(int hub,string label)
            {
                if(toBuy==0)return 0;
                if(!asks.TryGetValue((hub,tid),out var levels)){issues.Add(label+"缺价");return null;}
                var cost=AppraisalService.WalkDepth(levels,toBuy);
                if(cost==null)issues.Add(label+"深度不足");
                return cost;
            }
            var jita=Cost(10000002,"吉他");
            var amarr=Cost(10000043,"艾玛");
            jitaTotal+=jita;
            amarrTotal+=amarr;
            if(unitPrice<=0)issues.Add("估算缺价");
            rows.Add(new ShoppingRowVm(
                tid,
                name,
                need,
                inStock,
                toBuy,
                unitPrice > 0 ? unitPrice.ToString("N2", CultureInfo.InvariantCulture) : "缺价",
                unitPrice > 0 ? (toBuy * unitPrice).ToString("N0", CultureInfo.InvariantCulture) : "缺价",jita,amarr,string.Join(" · ",issues)){IconLoader=_services.GetIconImage});
        }

        _shoppingGrid.IsEnabled=true;
        _shoppingGrid.ItemsSource = rows;
        foreach(var sort in sorts)_shoppingGrid.Items.SortDescriptions.Add(sort);
        FilterQuotes();

        var totalInvest = totalMaterialCost + totalJobCost;
        var cashNeed = buyCost + totalJobCost;
        var profit = totalNetRevenue - totalInvest;
        var roiText = totalInvest > 0 ? $"{profit / totalInvest * 100.0:F1}%" : "—";

        var header = isBatchAggregate
            ? $"批次汇总（{plans.Count} 个计划）"
            : $"计划：{plans[0].ProductName} × {plans[0].Runs:N0}（ME {plans[0].Me} / TE {plans[0].Te} · 层数 {plans[0].MaxDepth}）";

        static string Amount(double? amount)=>amount?.ToString("N2")??"报价不全";
        header+=$"\n缺口采购 · 吉他 {Amount(jitaTotal)} ISK（{Stamp(10000002)}）   艾玛 {Amount(amarrTotal)} ISK（{Stamp(10000043)}）   未含运费";
        if(plans.Any(x=>x.ProductRevenueNet<=0))
            _summaryText.Text=header+"\n产出缺价，暂停利润估算。";
        else if (missingPriceCount > 0)
        {
            _summaryText.Text = $"{header}    {missingPriceCount} 项材料缺价，请更新报价后再核算（当前购物清单 {rows.Count} 项）。";
        }
        else
        {
            var noteLine = notes.Count > 0 ? $"\n{string.Join("　", notes.Take(2))}" : string.Empty;
            _summaryText.Text =
                $"{header}\n" +
                $"估算（起点卖价，缺失时用均价）  总投入 {totalInvest:N0} ISK    材料 {totalMaterialCost:N0}    工单 {totalJobCost:N0}    需采购 {buyCost:N0}    现金需求 {cashNeed:N0}\n" +
                $"预计净收入 {totalNetRevenue:N0} ISK    预计利润 {profit:N0} ISK    ROI {roiText}    总工时 {totalTimeSeconds / 3600.0:F1}h" +
                noteLine;
        }
    }

    private void CopyMultibuy()
    {
        if (_multibuyLines.Count == 0)
        {
            _summaryText.Text = "当前没有需要采购的材料可复制。";
            return;
        }

        Clipboard.SetText(string.Join(Environment.NewLine, _multibuyLines));
        _summaryText.Text = $"已复制 {_multibuyLines.Count} 项 EVE 多买清单到剪贴板。";
    }

    /// <summary>
    /// 多级制造展开（对齐原版 app/planner.py multi_level）。
    /// </summary>
    private ExpandedPlanSnapshot? ExpandMultiLevel(
        int rootBlueprintTypeId,
        string? activityHint,
        int runs,
        int me,
        int te,
        int maxDepth,
        int regionId, double materialBonus, double timeBonus)
    {
        var act = string.IsNullOrWhiteSpace(activityHint) ? "manufacturing" : activityHint;
        var rootCalc = _services.Industry.CalculateBlueprint(
            rootBlueprintTypeId,
            act,
            runs,
            me,
            te,
            materialBonus,
            timeBonus,
            DefaultSystemCostIndex,
            DefaultFacilityTax,
            DefaultSccTax,
            DefaultSalesTax,
            DefaultBrokerFee,
            regionId);

        if (rootCalc is null && act == "manufacturing")
        {
            act = "reaction";
            rootCalc = _services.Industry.CalculateBlueprint(
                rootBlueprintTypeId,
                act,
                runs,
                me,
                te,
                materialBonus,
                timeBonus,
                DefaultSystemCostIndex,
                DefaultFacilityTax,
                DefaultSccTax,
                DefaultSalesTax,
                DefaultBrokerFee,
                regionId);
        }

        if (rootCalc is null) return null;

        var productBpMap = LoadProductBlueprintLookup();
        var baseMaterials = new Dictionary<int, long>();
        var notes = new List<string>();
        double totalJobCost = rootCalc.InstallFee;
        double totalTimeSeconds = rootCalc.TimeSeconds;

        var visiting = new HashSet<int> { rootCalc.ProductTypeId };

        void ExpandMaterials(IReadOnlyList<BlueprintMaterialLine> lines, int depth)
        {
            foreach (var mat in lines)
            {
                if (depth < maxDepth
                    && mat.HasBlueprint
                    && !visiting.Contains(mat.TypeId)
                    && productBpMap.TryGetValue(mat.TypeId, out var subBp))
                {
                    var subRuns = (int)Math.Ceiling(mat.RequiredQty / (double)Math.Max(1, subBp.QuantityPerRun));
                    var subMe = subBp.Activity == "reaction" ? 0 : me;
                    var subTe = subBp.Activity == "reaction" ? 0 : te;
                    var subCalc = _services.Industry.CalculateBlueprint(
                        subBp.BlueprintTypeId,
                        subBp.Activity,
                        subRuns,
                        subMe,
                        subTe,
                        DefaultFacilityMaterialBonus,
                        DefaultFacilityTimeBonus,
                        DefaultSystemCostIndex,
                        DefaultFacilityTax,
                        DefaultSccTax,
                        DefaultSalesTax,
                        DefaultBrokerFee,
                        regionId);

                    if (subCalc is not null)
                    {
                        totalJobCost += subCalc.InstallFee;
                        totalTimeSeconds += subCalc.TimeSeconds;
                        var surplus = subCalc.ProductQuantity - mat.RequiredQty;
                        if (surplus > 0 && notes.Count < 4)
                            notes.Add($"中间产物 {mat.Name} 盈余 {surplus:N0}");

                        visiting.Add(mat.TypeId);
                        ExpandMaterials(subCalc.Materials, depth + 1);
                        visiting.Remove(mat.TypeId);
                        continue;
                    }
                }

                baseMaterials[mat.TypeId] = baseMaterials.GetValueOrDefault(mat.TypeId) + mat.RequiredQty;
            }
        }

        ExpandMaterials(rootCalc.Materials, 1);

        return new ExpandedPlanSnapshot(
            rootBlueprintTypeId,
            rootCalc.BlueprintName,
            rootCalc.ProductTypeId,
            rootCalc.ProductName,
            act,
            runs,
            me,
            te,
            maxDepth,
            rootCalc.ProductQuantity,
            rootCalc.MaterialCost,
            totalJobCost,
            rootCalc.NetRevenue,
            totalTimeSeconds,
            baseMaterials,
            notes,materialBonus,timeBonus);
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

    private Dictionary<(int,int),List<OrderLevel>> LoadAsks(IEnumerable<int> ids)
    {
        var result=new Dictionary<(int,int),List<OrderLevel>>();
        using var db=OpenReadOnlyConnection();
        foreach(var chunk in ids.Chunk(400))
        {
            using var cmd=db.CreateCommand();
            var marks=string.Join(",",chunk.Select((_,i)=>"$p"+i));
            cmd.CommandText=$"""
                SELECT region_id,type_id,price,qty,min_volume FROM hub_orders
                WHERE region_id IN (10000002,10000043) AND type_id IN ({marks})
                AND is_buy=0 AND price>0 AND qty>0 ORDER BY price,min_volume
                """;
            for(int i=0;i<chunk.Length;i++)cmd.Parameters.AddWithValue("$p"+i,chunk[i]);
            using var r=cmd.ExecuteReader();
            while(r.Read())
            {
                var key=(r.GetInt32(0),r.GetInt32(1));
                if(!result.TryGetValue(key,out var levels))result[key]=levels=[];
                levels.Add(new(r.GetDouble(2),r.GetInt32(3),r.GetInt32(4)));
            }
        }
        return result;
    }

    private Dictionary<int, double> LoadEffectivePrices(int regionId, IReadOnlyCollection<int> typeIds)
    {
        var map = new Dictionary<int, double>();
        if (typeIds.Count == 0) return map;
        using var conn = OpenReadOnlyConnection();
        foreach (var chunk in typeIds.Distinct().Chunk(400))
        {
            var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT type_id, COALESCE(average_price, adjusted_price, 0) FROM market_prices WHERE type_id IN ({marks});";
                for (var i = 0; i < chunk.Length; i++)
                    cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var p = r.GetDouble(1);
                    if (p > 0) map[r.GetInt32(0)] = p;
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
                    if (p > 0) map[r.GetInt32(0)] = p;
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

    private static TextBlock MakeLabel(string text) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 2, 2)
    };

    private static Style CreateRightAlignStyle()
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        return style;
    }

    private static bool TryParseInt(string? raw, int min, int max, out int value)
    {
        if (int.TryParse((raw ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
            && value >= min && value <= max)
            return true;
        value = min;
        return false;
    }
}
