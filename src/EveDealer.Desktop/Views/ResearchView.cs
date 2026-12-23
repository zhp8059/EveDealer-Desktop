using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 1:1 复刻原版 EVE-Dealer 2.5.0「工业制造 → 研究模拟」页面（desktop/main.py 研究模拟标签页 + app/research.py + app/dealer/invention.py）：
/// 标签 1「ME / TE 研究模拟」：蓝图选择、ME/TE 等级范围、安等倍率、工业建筑、建筑改装件、ME/TE 大脑改装件、技能与税率、多设施方案对比表、逐级研究工时与费用明细表；
/// 标签 2「T2 发明解码器对比」：基础成功率、基础产出流程、材料与安装费、技能等级、目标制造流程、8 种官方解码器 + 不使用共 9 方案对比模拟。
/// </summary>
public sealed class ResearchView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    // ------------------------------------------------------------------
    // 下拉选项模型（全部重写 ToString()，防止 WPF 裸显）
    // ------------------------------------------------------------------
    private sealed record BlueprintOption(int BlueprintTypeId, string Name, string Activity)
    {
        public override string ToString() => $"{Name} (#{BlueprintTypeId})";
    }

    private sealed record SecurityOption(string Code, string Label, double Multiplier)
    {
        public override string ToString() => Label;
    }

    private sealed record StructureOption(string Key, string Label, double TimeFactor, bool IsNpc, bool IsAll)
    {
        public override string ToString() => Label;
    }

    private sealed record RigOption(string Key, string Label, double BaseTimeReduction)
    {
        public override string ToString() => Label;
    }

    private sealed record ImplantOption(int TypeId, string Label, double Bonus)
    {
        public override string ToString() => Label;
    }

    // ------------------------------------------------------------------
    // 视图行模型
    // ------------------------------------------------------------------
    private sealed record FacilityCompareRow(
        string FacilityLabel,
        string MeTimeText,
        string MeCostText,
        string TeTimeText,
        string TeCostText,
        double MeSeconds,
        double TeSeconds,
        double MeCost,
        double TeCost,
        ResearchSimResult? MeResult,
        ResearchSimResult? TeResult);

    private sealed record StepDetailRow(
        string Kind,
        string LevelRange,
        string TargetEfficiency,
        string BaseDurationText,
        string EffectiveDurationText,
        string CumulativeDurationText,
        string StepCostText,
        string CumulativeCostText);

    private sealed record InventionDisplayRow(
        string DecryptorName,
        string SuccessProbabilityText,
        int OutputRuns,
        string OutputMeText,
        string OutputTeText,
        string DecryptorPriceText,
        string AttemptCostText,
        string ExpectedCostPerBpcText,
        string ExpectedAttemptsText,
        string Attempts95Text,
        string Budget95Text,
        double SuccessProbability,
        double ExpectedCostPerBpc,
        double BudgetFor95Confidence);

    // ------------------------------------------------------------------
    // 原版预设选项（严格对齐 desktop/main.py 与 app/research.py）
    // ------------------------------------------------------------------
    private static readonly SecurityOption[] SecurityOptions =
    [
        new("highsec", "高安 ×1.0", 1.0),
        new("lowsec", "低安 ×1.9", 1.9),
        new("nullsec", "00 / 虫洞 ×2.1", 2.1)
    ];

    private static readonly StructureOption[] StructureOptions =
    [
        new("all", "全部有研究加成的建筑（对比）", 1.0, false, true),
        new("npc", "NPC 空间站（无建筑加成）", 1.0, true, false),
        new("raitaru", "莱塔卢 (Raitaru，研究时间 -15%)", 0.85, false, false),
        new("azbel", "阿兹贝尔 (Azbel，研究时间 -20%)", 0.80, false, false),
        new("sotiyo", "索迪约 (Sotiyo，研究时间 -30%)", 0.70, false, false)
    ];

    private static readonly RigOption[] RigOptions =
    [
        new("none", "（不选改装件）", 0.0),
        new("t1", "T1 研究时间改装件（基础 -20%）", 0.20),
        new("t2", "T2 研究时间改装件（基础 -24%）", 0.24)
    ];

    private static readonly ImplantOption[] MeImplantOptions =
    [
        new(0, "（不使用大脑改装件）", 0.0),
        new(27182, "载诺 守财奴 冶金学 MY-701（-1%）", 0.01),
        new(27176, "载诺 守财奴 冶金学 MY-703（-3%）", 0.03),
        new(27181, "载诺 守财奴 冶金学 MY-705（-5%）", 0.05)
    ];

    private static readonly ImplantOption[] TeImplantOptions =
    [
        new(0, "（不使用大脑改装件）", 0.0),
        new(27180, "载诺 守财奴 研究 RR-601（-1%）", 0.01),
        new(27177, "载诺 守财奴 研究 RR-603（-3%）", 0.03),
        new(27179, "载诺 守财奴 研究 RR-605（-5%）", 0.05)
    ];

    // ------------------------------------------------------------------
    // Tab 1：ME / TE 研究模拟控件
    // ------------------------------------------------------------------
    private readonly TextBlock _resTitle = new()
    {
        Text = "选中蓝图后点「模拟」（用它的蓝图原本）",
        FontSize = 14,
        FontWeight = FontWeights.Bold,
        Margin = new Thickness(0, 0, 0, 6)
    };

    private readonly TextBox _bpSearchBox = new() { Width = 170 };
    private readonly ComboBox _bpCombo = new() { Width = 280 };

    private readonly TextBox _fromMeBox = new() { Width = 46, Text = "0" };
    private readonly TextBox _toMeBox = new() { Width = 46, Text = "10" };
    private readonly TextBox _fromTeBox = new() { Width = 46, Text = "0" };
    private readonly TextBox _toTeBox = new() { Width = 46, Text = "10" };

    private readonly ComboBox _securityCombo = new() { Width = 132 };
    private readonly ComboBox _structureCombo = new() { Width = 235 };
    private readonly ComboBox _rigCombo = new() { Width = 215 };

    private readonly ComboBox _meImplantCombo = new() { Width = 240 };
    private readonly ComboBox _teImplantCombo = new() { Width = 240 };

    private readonly TextBox _metallurgyBox = new() { Width = 38, Text = "5" };
    private readonly TextBox _researchSkillBox = new() { Width = 38, Text = "5" };
    private readonly TextBox _advIndustryBox = new() { Width = 38, Text = "5" };
    private readonly TextBox _teIndexBox = new() { Width = 68, Text = "5.0" };
    private readonly TextBox _sysIndexBox = new() { Width = 54, Text = "5.0" };
    private readonly TextBox _facTaxBox = new() { Width = 54, Text = "0.25" };
    private readonly TextBox _sccTaxBox = new() { Width = 48, Text = "4.0" };

    private readonly TextBlock _resSummary = new()
    {
        Text = "请搜索或选择一张可研究蓝图，点击「模拟」查看多设施方案与逐级工时/安装费。",
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 6)
    };

    private readonly DataGrid _facilityGrid = new();
    private readonly DataGrid _stepGrid = new();
    private readonly TextBlock _stepHeader = new()
    {
        Text = "逐级研究工时与费用明细（选中上方设施方案可切换查看）",
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 6, 0, 4)
    };

    // ------------------------------------------------------------------
    // Tab 2：8 种解码器发明对比模拟控件
    // ------------------------------------------------------------------
    private readonly TextBox _invBaseProbBox = new() { Width = 62, Text = "34" };
    private readonly TextBox _invBaseRunsBox = new() { Width = 54, Text = "10" };
    private readonly TextBox _invAttemptCostBox = new() { Width = 100, Text = "500000" };
    private readonly TextBox _invEncSkillBox = new() { Width = 38, Text = "4" };
    private readonly TextBox _invSci1SkillBox = new() { Width = 38, Text = "4" };
    private readonly TextBox _invSci2SkillBox = new() { Width = 38, Text = "4" };
    private readonly TextBox _invTargetRunsBox = new() { Width = 62, Text = "10" };
    private readonly ComboBox _invHubCombo = new() { Width = 165 };

    private readonly TextBlock _invSummary = new()
    {
        Text = "点击「模拟发明对比」比较不使用解码器与 8 种官方解码器的成功率、产出 ME/TE/流程、期望单张成本及 95% 达标预算。",
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 6)
    };

    private readonly DataGrid _inventionGrid = new();

    private readonly TextBlock _inventionStatus = new() { Margin = new(2, 6, 2, 0), Opacity = 0.85 };
    private readonly TextBlock _footerText = new()
    {
        Text = "研究模拟：就绪",
        Margin = new Thickness(2, 6, 2, 0),
        Opacity = 0.85
    };

    public ResearchView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        InitCombos();

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem
        {
            Header = "ME / TE 研究模拟",
            Content = BuildResearchTab(root)
        });
        tabs.Items.Add(new TabItem
        {
            Header = "T2 发明解码器对比",
            Content = BuildInventionTab()
        });

        Grid.SetRow(tabs, 0);
        Grid.SetRow(_footerText, 1);
        root.Children.Add(tabs);
        root.Children.Add(_footerText);
        Grid.SetRow(_inventionStatus, 1);
        root.Children.Add(_inventionStatus);
        void UpdateStatus()
        {
            _footerText.Visibility = tabs.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            _inventionStatus.Visibility = tabs.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        tabs.SelectionChanged += (_, e) => { if (e.Source == tabs) UpdateStatus(); };
        UpdateStatus();

        Content = root;

        RefreshData();
    }

    public void RefreshData()
    {
        LoadBlueprints(_bpSearchBox.Text);
        RunInventionSimulation();
    }

    private void InitCombos()
    {
        foreach (var opt in SecurityOptions) _securityCombo.Items.Add(opt);
        _securityCombo.SelectedIndex = 0;

        foreach (var opt in StructureOptions) _structureCombo.Items.Add(opt);
        _structureCombo.SelectedIndex = 0;
        _structureCombo.SelectionChanged += (_, _) => UpdateRigComboState();

        foreach (var opt in RigOptions) _rigCombo.Items.Add(opt);
        _rigCombo.SelectedIndex = 0;

        foreach (var opt in MeImplantOptions) _meImplantCombo.Items.Add(opt);
        _meImplantCombo.SelectedIndex = 0;

        foreach (var opt in TeImplantOptions) _teImplantCombo.Items.Add(opt);
        _teImplantCombo.SelectedIndex = 0;

        foreach (var hub in AppConfig.Hubs.Values) _invHubCombo.Items.Add(hub);
        _invHubCombo.SelectedIndex = 0;
        for (var i = 0; i < _invHubCombo.Items.Count; i++)
        {
            if (_invHubCombo.Items[i] is HubInfo h && h.RegionId == _services.Config.DefaultOriginRegion)
            {
                _invHubCombo.SelectedIndex = i;
                break;
            }
        }

        UpdateRigComboState();
    }

    private UIElement BuildResearchTab(Grid root)
    {
        var grid = new Grid { Margin = new Thickness(8) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 标题
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 参数区
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 摘要
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 设施对比表

        Grid.SetRow(_resTitle, 0);
        grid.Children.Add(_resTitle);

        var paramBox = new Expander { Header = "研究参数与设施配置", Margin = new Thickness(0, 0, 0, 6) };
        var paramStack = new StackPanel();

        // 第 0 行：蓝图搜索与选择
        var rBp = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        rBp.Children.Add(Lbl("搜索蓝图 "));
        rBp.Children.Add(_bpSearchBox);
        _bpSearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) LoadBlueprints(_bpSearchBox.Text);
        };
        var btnSearchBp = new Button { Content = "筛选", Margin = new Thickness(6, 0, 10, 0) };
        btnSearchBp.Click += (_, _) => LoadBlueprints(_bpSearchBox.Text);
        rBp.Children.Add(btnSearchBp);
        rBp.Children.Add(Lbl("蓝图 "));
        rBp.Children.Add(_bpCombo);
        paramStack.Children.Add(rBp);

        // 第 1 行（对齐原版 rparams）：ME/TE 等级范围 + 模拟按钮
        var rParams = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        rParams.Children.Add(Lbl("ME 从 ")); rParams.Children.Add(_fromMeBox);
        rParams.Children.Add(Lbl("  到 ")); rParams.Children.Add(_toMeBox);
        rParams.Children.Add(Lbl("    TE 从 ")); rParams.Children.Add(_fromTeBox);
        rParams.Children.Add(Lbl("  到 ")); rParams.Children.Add(_toTeBox);

        var btnSim = new Button { Content = "模拟", Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(16, 4, 16, 4) };
        btnSim.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        btnSim.Click += (_, _) => RunResearchSimulation();
        rParams.Children.Add(btnSim);
        paramStack.Children.Add(rParams);

        // 第 2 行（对齐原版 rfacility）：安等倍率 + 工业建筑 + 建筑改装件
        var rFacility = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        rFacility.Children.Add(Lbl("安等倍率 ")); rFacility.Children.Add(_securityCombo);
        rFacility.Children.Add(Lbl("  工业建筑 ")); rFacility.Children.Add(_structureCombo);
        rFacility.Children.Add(Lbl("  建筑改装件 ")); rFacility.Children.Add(_rigCombo);
        var advanced = new StackPanel();
        BusinessWorkspace.PairFields(rFacility);
        advanced.Children.Add(rFacility);

        // 第 3 行（对齐原版 rimplant）：ME/TE 大脑改装件
        var rImplant = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        rImplant.Children.Add(Lbl("ME 大脑改装件 ")); rImplant.Children.Add(_meImplantCombo);
        rImplant.Children.Add(Lbl("  TE 大脑改装件 ")); rImplant.Children.Add(_teImplantCombo);
        BusinessWorkspace.PairFields(rImplant);
        advanced.Children.Add(rImplant);

        // 第 4 行：研究技能与费用参数
        var rSkill = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        rSkill.Children.Add(Lbl("冶金学 ")); rSkill.Children.Add(_metallurgyBox);
        rSkill.Children.Add(Lbl("  研究概论 ")); rSkill.Children.Add(_researchSkillBox);
        rSkill.Children.Add(Lbl("  高级工业理论 ")); rSkill.Children.Add(_advIndustryBox);
        rSkill.Children.Add(Lbl("  ME 指数 % ")); rSkill.Children.Add(_sysIndexBox);
        rSkill.Children.Add(Lbl("  TE 指数 % ")); rSkill.Children.Add(_teIndexBox);
        rSkill.Children.Add(Lbl("  设施税 % ")); rSkill.Children.Add(_facTaxBox);
        rSkill.Children.Add(Lbl("  SCC 税 % ")); rSkill.Children.Add(_sccTaxBox);
        BusinessWorkspace.PairFields(rSkill);
        advanced.Children.Add(rSkill);
        advanced.Children.Add(new IndustrySystemPicker(_services,_sysIndexBox,_teIndexBox));
        var settings = new Expander { Header = "设施、改装件、技能与税费", Content = advanced, IsExpanded = false };
        paramStack.Children.Add(settings);
        paramBox.SizeChanged += (_, _) => root.MinHeight = 210 + paramBox.ActualHeight;
        paramBox.IsVisibleChanged += (_, _) => root.MinHeight = paramBox.IsVisible ? 210 + paramBox.ActualHeight : 0;

        paramBox.Content = paramStack;
        Grid.SetRow(paramBox, 1);
        grid.Children.Add(paramBox);

        _resSummary.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_resSummary, 2);
        grid.Children.Add(_resSummary);

        // 设施方案对比表（对齐原版 res_rows）
        _facilityGrid.Columns.Add(MakeCol("设施", nameof(FacilityCompareRow.FacilityLabel), 300));
        _facilityGrid.Columns.Add(MakeCol("ME 研究用时", nameof(FacilityCompareRow.MeTimeText), 130, nameof(FacilityCompareRow.MeSeconds)));
        _facilityGrid.Columns.Add(MakeCol("ME 总费用 (ISK)", nameof(FacilityCompareRow.MeCostText), 140, nameof(FacilityCompareRow.MeCost)));
        _facilityGrid.Columns.Add(MakeCol("TE 研究用时", nameof(FacilityCompareRow.TeTimeText), 130, nameof(FacilityCompareRow.TeSeconds)));
        _facilityGrid.Columns.Add(MakeCol("TE 总费用 (ISK)", nameof(FacilityCompareRow.TeCostText), 140, nameof(FacilityCompareRow.TeCost)));
        _facilityGrid.SelectionChanged += (_, _) => RenderSelectedFacilitySteps();



        // 逐级研究工时与费用表
        _stepGrid.Columns.Add(MakeCol("研究类型", nameof(StepDetailRow.Kind), 90));
        _stepGrid.Columns.Add(MakeCol("等级变化", nameof(StepDetailRow.LevelRange), 90));
        _stepGrid.Columns.Add(MakeCol("目标效率", nameof(StepDetailRow.TargetEfficiency), 95));
        _stepGrid.Columns.Add(MakeCol("本级基础耗时", nameof(StepDetailRow.BaseDurationText), 120));
        _stepGrid.Columns.Add(MakeCol("本级折后耗时", nameof(StepDetailRow.EffectiveDurationText), 120));
        _stepGrid.Columns.Add(MakeCol("累计工时", nameof(StepDetailRow.CumulativeDurationText), 120));
        _stepGrid.Columns.Add(MakeCol("本级安装费 (ISK)", nameof(StepDetailRow.StepCostText), 135));
        _stepGrid.Columns.Add(MakeCol("累计费用 (ISK)", nameof(StepDetailRow.CumulativeCostText), 135));

        var steps = new DockPanel();
        DockPanel.SetDock(_stepHeader, Dock.Top);
        steps.Children.Add(_stepHeader);
        System.Windows.Automation.AutomationProperties.SetName(_stepGrid, "逐级明细");
        steps.Children.Add(_stepGrid);
        var results = new ResultPair("设施对比", _facilityGrid, "逐级明细", steps);
        Grid.SetRow(results, 3);
        grid.Children.Add(results);

        return grid;
    }

    private UIElement BuildInventionTab()
    {
        var grid = new Grid { Margin = new Thickness(8) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 参数区
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 摘要
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 9 方案对比表

        var paramBox = new Expander { Header = "T2 发明参数（不使用 + 8 种官方解码器对比）", Margin = new Thickness(0, 0, 0, 6) };
        var stack = new StackPanel();

        var r1 = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        r1.Children.Add(Lbl("基础成功率 % ")); r1.Children.Add(_invBaseProbBox);
        r1.Children.Add(Lbl("  基础产出流程 ")); r1.Children.Add(_invBaseRunsBox);
        r1.Children.Add(Lbl("  单次材料+安装费 (ISK) ")); r1.Children.Add(_invAttemptCostBox);
        r1.Children.Add(Lbl("  目标制造流程 ")); r1.Children.Add(_invTargetRunsBox);
        stack.Children.Add(r1);

        var r2 = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        r2.Children.Add(Lbl("加密技能 ")); r2.Children.Add(_invEncSkillBox);
        r2.Children.Add(Lbl("  科学技能1 ")); r2.Children.Add(_invSci1SkillBox);
        r2.Children.Add(Lbl("  科学技能2 ")); r2.Children.Add(_invSci2SkillBox);
        r2.Children.Add(Lbl("  解码器市价 ")); r2.Children.Add(_invHubCombo);

        var btnInvSim = new Button { Content = "模拟发明对比", Margin = new Thickness(10, 0, 6, 0), Padding = new Thickness(14, 4, 14, 4) };
        btnInvSim.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        btnInvSim.Click += (_, _) => RunInventionSimulation();
        r2.Children.Add(btnInvSim);

        var btnRefreshPrices = new Button { Content = "刷新解码器市价" };
        btnRefreshPrices.Click += async (_, _) => await RefreshDecryptorPricesAsync();
        r2.Children.Add(btnRefreshPrices);

        stack.Children.Add(r2);
        paramBox.Content = stack;
        Grid.SetRow(paramBox, 0);
        grid.Children.Add(paramBox);

        _invSummary.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_invSummary, 1);
        grid.Children.Add(_invSummary);

        _inventionGrid.Columns.Add(MakeCol("解码器", nameof(InventionDisplayRow.DecryptorName), 230));
        _inventionGrid.Columns.Add(MakeCol("成功率", nameof(InventionDisplayRow.SuccessProbabilityText), 80, nameof(InventionDisplayRow.SuccessProbability)));
        _inventionGrid.Columns.Add(MakeCol("产出流程", nameof(InventionDisplayRow.OutputRuns), 76));
        _inventionGrid.Columns.Add(MakeCol("产出 ME", nameof(InventionDisplayRow.OutputMeText), 74));
        _inventionGrid.Columns.Add(MakeCol("产出 TE", nameof(InventionDisplayRow.OutputTeText), 74));
        _inventionGrid.Columns.Add(MakeCol("解码器市价 (ISK)", nameof(InventionDisplayRow.DecryptorPriceText), 120));
        _inventionGrid.Columns.Add(MakeCol("单次尝试成本", nameof(InventionDisplayRow.AttemptCostText), 120));
        _inventionGrid.Columns.Add(MakeCol("期望单张成本", nameof(InventionDisplayRow.ExpectedCostPerBpcText), 125, nameof(InventionDisplayRow.ExpectedCostPerBpc)));
        _inventionGrid.Columns.Add(MakeCol("期望尝试次数", nameof(InventionDisplayRow.ExpectedAttemptsText), 96));
        _inventionGrid.Columns.Add(MakeCol("95% 达标次数", nameof(InventionDisplayRow.Attempts95Text), 96));
        _inventionGrid.Columns.Add(MakeCol("95% 达标预算 (ISK)", nameof(InventionDisplayRow.Budget95Text), 135, nameof(InventionDisplayRow.BudgetFor95Confidence)));

        Grid.SetRow(_inventionGrid, 2);
        grid.Children.Add(_inventionGrid);

        return grid;
    }

    private void UpdateRigComboState()
    {
        var isNpc = _structureCombo.SelectedItem is StructureOption s && s.IsNpc;
        _rigCombo.IsEnabled = !isNpc;
        if (isNpc) _rigCombo.SelectedIndex = 0;
    }

    private void LoadBlueprints(string? query)
    {
        var prevId = (_bpCombo.SelectedItem as BlueprintOption)?.BlueprintTypeId;
        var list = _services.IndustryStore.SearchBlueprints(query ?? "", 300)
            .Where(x => x.Activity.Equals("manufacturing", StringComparison.OrdinalIgnoreCase))
            .Select(x => new BlueprintOption(x.BlueprintTypeId, x.Name, x.Activity))
            .ToList();

        _bpCombo.Items.Clear();
        foreach (var item in list) _bpCombo.Items.Add(item);

        if (list.Count == 0)
        {
            _resTitle.Text = "未找到可研究蓝图（请先在「设置」中导入官方 SDE 数据）";
            return;
        }

        var selectedIdx = prevId.HasValue ? list.FindIndex(x => x.BlueprintTypeId == prevId.Value) : -1;
        _bpCombo.SelectedIndex = selectedIdx >= 0 ? selectedIdx : 0;
    }

    private void RunResearchSimulation()
    {
        if (_bpCombo.SelectedItem is not BlueprintOption bp)
        {
            _resTitle.Text = "请先在上方筛选并选中一张蓝图";
            _footerText.Text = "研究模拟：未选中蓝图";
            return;
        }

        var fromMe = Math.Clamp(ParseInt(_fromMeBox.Text, 0), 0, 10);
        var toMe = Math.Clamp(ParseInt(_toMeBox.Text, 10), 0, 10);
        var fromTe = Math.Clamp(ParseInt(_fromTeBox.Text, 0), 0, 10);
        var toTe = Math.Clamp(ParseInt(_toTeBox.Text, 10), 0, 10);

        if (toMe < fromMe) (fromMe, toMe) = (toMe, fromMe);
        if (toTe < fromTe) (fromTe, toTe) = (toTe, fromTe);

        var metallurgy = Math.Clamp(ParseInt(_metallurgyBox.Text, 5), 0, 5);
        var researchSkill = Math.Clamp(ParseInt(_researchSkillBox.Text, 5), 0, 5);
        var advIndustry = Math.Clamp(ParseInt(_advIndustryBox.Text, 5), 0, 5);

        var teIndex = Math.Max(0, ParseDouble(_teIndexBox.Text, 5.0));
        var sysIndex = Math.Max(0, ParseDouble(_sysIndexBox.Text, 5.0));
        var facTax = Math.Max(0, ParseDouble(_facTaxBox.Text, 0.25));
        var sccTax = Math.Max(0, ParseDouble(_sccTaxBox.Text, 4.0));

        var sec = _securityCombo.SelectedItem as SecurityOption ?? SecurityOptions[0];
        var structure = _structureCombo.SelectedItem as StructureOption ?? StructureOptions[0];
        var rig = _rigCombo.SelectedItem as RigOption ?? RigOptions[0];
        var meImplant = _meImplantCombo.SelectedItem as ImplantOption ?? MeImplantOptions[0];
        var teImplant = _teImplantCombo.SelectedItem as ImplantOption ?? TeImplantOptions[0];

        // 计算技能与大脑改装件倍率（EVE 官方相乘公式）
        var meSkillFactor = (1.0 - 0.05 * metallurgy) * (1.0 - 0.03 * advIndustry);
        var teSkillFactor = (1.0 - 0.05 * researchSkill) * (1.0 - 0.03 * advIndustry);
        var meImplantFactor = 1.0 - meImplant.Bonus;
        var teImplantFactor = 1.0 - teImplant.Bonus;

        // 估算该蓝图 1 流程的 EIV（用于研究任务安装费公式）
        var calc = _services.Industry.CalculateBlueprint(
            bp.BlueprintTypeId, "manufacturing", runs: 1, me: 0, te: 0,
            priceRegionId: _services.Config.DefaultOriginRegion);
        var eiv = calc?.Eiv ?? 0.0;

        // 构建待对比的设施方案列表（对齐原版 _research_facility_list）
        var candidates = new List<(string Label, double StructFactor, double RigReduction)>();
        if (structure.IsAll)
        {
            candidates.Add(("NPC 空间站（无建筑加成）", 1.0, 0.0));
            foreach (var s in StructureOptions.Where(x => !x.IsAll && !x.IsNpc))
            {
                candidates.Add((s.Label, s.TimeFactor, 0.0));
                if (rig.BaseTimeReduction > 0)
                    candidates.Add(($"{s.Label}（含 {rig.Label}）", s.TimeFactor, rig.BaseTimeReduction));
            }
        }
        else if (structure.IsNpc)
        {
            candidates.Add((structure.Label, 1.0, 0.0));
        }
        else
        {
            var label = rig.BaseTimeReduction > 0 ? $"{structure.Label}（含 {rig.Label}）" : structure.Label;
            candidates.Add((label, structure.TimeFactor, rig.BaseTimeReduction));
        }

        var rows = new List<FacilityCompareRow>();
        var anyData = false;

        foreach (var c in candidates)
        {
            var rigFactor = c.RigReduction > 0
                ? Math.Max(0.05, 1.0 - c.RigReduction * sec.Multiplier)
                : 1.0;

            var meMult = c.StructFactor * rigFactor * meSkillFactor * meImplantFactor;
            var teMult = c.StructFactor * rigFactor * teSkillFactor * teImplantFactor;

            ResearchSimResult? meRes = null;
            ResearchSimResult? teRes = null;

            if (fromMe < toMe)
                meRes = _services.Industry.SimulateResearch(bp.BlueprintTypeId, false, fromMe, toMe, meMult, eiv, sysIndex, sccTax, facTax);
            if (fromTe < toTe)
                teRes = _services.Industry.SimulateResearch(bp.BlueprintTypeId, true, fromTe, toTe, teMult, eiv, teIndex, sccTax, facTax);

            if (meRes is not null || teRes is not null) anyData = true;

            var meSec = meRes?.TotalSeconds ?? 0;
            var teSec = teRes?.TotalSeconds ?? 0;
            var meCost = meRes?.TotalCost ?? 0;
            var teCost = teRes?.TotalCost ?? 0;

            rows.Add(new FacilityCompareRow(
                c.Label,
                FormatDuration(meSec),
                FormatIsk(meCost),
                FormatDuration(teSec),
                FormatIsk(teCost),
                meSec,
                teSec,
                meCost,
                teCost,
                meRes,
                teRes));
        }

        if (!anyData && (fromMe < toMe || fromTe < toTe))
        {
            _resTitle.Text = $"这个蓝图没有可研究的数据：{bp.Name}";
            _facilityGrid.ItemsSource = null;
            _stepGrid.ItemsSource = null;
            _footerText.Text = "研究模拟：该蓝图无 SDE 研究活动记录";
            return;
        }

        var ordered = rows.OrderBy(r => r.MeSeconds + r.TeSeconds).ToList();
        _facilityGrid.ItemsSource = ordered;
        if (ordered.Count > 0) _facilityGrid.SelectedIndex = 0;

        var bestMe = ordered.Where(r => r.MeSeconds > 0).Select(r => r.MeSeconds).DefaultIfEmpty(0).Min();
        var bestTe = ordered.Where(r => r.TeSeconds > 0).Select(r => r.TeSeconds).DefaultIfEmpty(0).Min();
        var bestTotalCost = ordered.FirstOrDefault() is { } top ? top.MeCost + top.TeCost : 0;

        _resTitle.Text = $"研究模拟：{bp.Name}　（共 {ordered.Count} 种设施方案）";
        _resSummary.Text =
            $"最快：ME {FormatDuration(bestMe)}　TE {FormatDuration(bestTe)}　｜　估算 EIV：{FormatIsk(eiv)} ISK　｜　最快方案合计费用：{FormatIsk(bestTotalCost)} ISK\n" +
            $"参数：安等 {sec.Label} · 冶金学 {metallurgy} / 研究概论 {researchSkill} / 高级工业 {advIndustry} · ME {sysIndex:F2}% / TE {teIndex:F2}% + 设施税 {facTax:F2}% + SCC {sccTax:F2}%";

        _footerText.Text = $"研究模拟完成：{bp.Name}，共 {ordered.Count} 种设施方案";
    }

    private void RenderSelectedFacilitySteps()
    {
        if (_facilityGrid.SelectedItem is not FacilityCompareRow row)
        {
            _stepGrid.ItemsSource = null;
            _stepHeader.Text = "逐级研究工时与费用明细（选中上方设施方案可切换查看）";
            return;
        }

        var list = new List<StepDetailRow>();
        AppendSteps(list, row.MeResult, isTe: false);
        AppendSteps(list, row.TeResult, isTe: true);

        _stepGrid.ItemsSource = list;
        _stepHeader.Text = $"逐级研究工时与费用明细 — {row.FacilityLabel}（ME 合计 {row.MeTimeText} / {row.MeCostText} ISK；TE 合计 {row.TeTimeText} / {row.TeCostText} ISK）";
    }

    private static void AppendSteps(List<StepDetailRow> target, ResearchSimResult? sim, bool isTe)
    {
        if (sim is null) return;
        double cumSec = 0;
        double cumCost = 0;
        foreach (var s in sim.Steps)
        {
            cumSec += s.EffectiveSeconds;
            cumCost += s.JobCost;
            var effText = isTe ? $"TE {s.ToLevel * 2}%" : $"ME {s.ToLevel}%";
            target.Add(new StepDetailRow(
                sim.Kind,
                $"{s.FromLevel} → {s.ToLevel}",
                effText,
                FormatDuration(s.BaseSeconds),
                FormatDuration(s.EffectiveSeconds),
                FormatDuration(cumSec),
                FormatIsk(s.JobCost),
                FormatIsk(cumCost)));
        }
    }

    private void RunInventionSimulation()
    {
        var baseProbPercent = Math.Clamp(ParseDouble(_invBaseProbBox.Text, 34.0), 0.1, 100.0);
        var baseRuns = Math.Clamp(ParseInt(_invBaseRunsBox.Text, 10), 1, 10000);
        var attemptCost = Math.Max(0, ParseDouble(_invAttemptCostBox.Text, 500000.0));
        var encLvl = Math.Clamp(ParseInt(_invEncSkillBox.Text, 4), 0, 5);
        var sci1Lvl = Math.Clamp(ParseInt(_invSci1SkillBox.Text, 4), 0, 5);
        var sci2Lvl = Math.Clamp(ParseInt(_invSci2SkillBox.Text, 4), 0, 5);
        var targetRuns = Math.Clamp(ParseInt(_invTargetRunsBox.Text, 10), 1, 100000);

        // EVE 官方发明技能倍率：1 + 加密/40 + (科学1 + 科学2)/30
        var skillMult = 1.0 + encLvl / 40.0 + (sci1Lvl + sci2Lvl) / 30.0;

        var hub = _invHubCombo.SelectedItem as HubInfo ?? AppConfig.Hubs.Values.First();
        var prices = LoadDecryptorMarketPrices(hub.RegionId);

        var rawRows = IndustryEngine.SimulateInvention(
            baseProbPercent / 100.0,
            baseRuns,
            attemptCost,
            skillMult,
            targetRuns,
            prices);

        var display = rawRows.Select(r =>
        {
            var decPrice = r.DecryptorTypeId > 0 && prices.TryGetValue(r.DecryptorTypeId, out var p) ? p : 0;
            return new InventionDisplayRow(
                r.DecryptorName,
                $"{r.SuccessProbability:F2}%",
                r.OutputRuns,
                $"ME {r.OutputMe}%",
                $"TE {r.OutputTe}%",
                r.DecryptorTypeId == 0 ? "-" : FormatIsk(decPrice),
                FormatIsk(r.AttemptCost),
                FormatIsk(r.ExpectedCostPerBpc),
                $"{r.ExpectedAttemptsForTarget:F2} 次",
                r.AttemptsFor95Confidence > 0 ? $"{r.AttemptsFor95Confidence} 次" : ">10000",
                r.AttemptsFor95Confidence > 0 ? FormatIsk(r.BudgetFor95Confidence) : "-",
                r.SuccessProbability,
                r.ExpectedCostPerBpc,
                r.BudgetFor95Confidence);
        }).ToList();

        _inventionGrid.ItemsSource = display;

        var bestExp = rawRows.FirstOrDefault();
        var bestBudget95 = rawRows.Where(x => x.AttemptsFor95Confidence > 0)
            .OrderBy(x => x.BudgetFor95Confidence)
            .FirstOrDefault();
        var pricedCount = prices.Count;

        _invSummary.Text =
            $"技能倍率：×{skillMult:F4}（加密 {encLvl} / 科学 {sci1Lvl}+{sci2Lvl}）　｜　已加载 {hub.ShortName} 解码器卖价：{pricedCount}/8 种" +
            (pricedCount == 0 ? "（本地无盘口价，可点「刷新解码器市价」）" : "") +
            (bestExp is not null
                ? $"\n最低期望单张成本：{bestExp.DecryptorName}（{FormatIsk(bestExp.ExpectedCostPerBpc)} ISK，成功率 {bestExp.SuccessProbability:F2}%，产出 {bestExp.OutputRuns} 流程）"
                : "") +
            (bestBudget95 is not null
                ? $"　｜　最低 95% 预算：{bestBudget95.DecryptorName}（{bestBudget95.AttemptsFor95Confidence} 次 / {FormatIsk(bestBudget95.BudgetFor95Confidence)} ISK）"
                : "");

        _inventionStatus.Text = $"发明对比完成：共 {display.Count} 种解码器方案（按期望单张成本升序）";
    }

    private Dictionary<int, double> LoadDecryptorMarketPrices(int regionId)
    {
        var map = new Dictionary<int, double>();
        foreach (var d in IndustryEngine.Decryptors)
        {
            if (d.TypeId <= 0) continue;
            var orders = _services.Db.GetTypeOrders(regionId, d.TypeId, isBuy: false);
            if (orders.Count > 0 && orders[0].Price > 0)
                map[d.TypeId] = orders[0].Price;
        }
        return map;
    }

    private async Task RefreshDecryptorPricesAsync()
    {
        var hub = _invHubCombo.SelectedItem as HubInfo ?? AppConfig.Hubs.Values.First();
        await _host.RunReadAsync($"刷新 {hub.ShortName} 盘口（解码器市价）", async (p, ct) =>
        {
            var res = await Task.Run(() => _services.MarketSync.SyncHubOrdersAsync(hub.RegionId, 6, null, p, ct), ct);
            p.Report(($"{hub.ShortName} 盘口已更新：{res.StationOrderCount:N0} 条", 100));
        }, resourceKey: $"hub:{hub.RegionId}");
        RunInventionSimulation();
    }

    private static DataGridTextColumn MakeCol(string header, string bindingPath, double width, string? sortMember = null)
    {
        var col = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(bindingPath),
            Width = width
        };
        if (!string.IsNullOrEmpty(sortMember))
            col.SortMemberPath = sortMember;
        return col;
    }

    private static TextBlock Lbl(string text) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center };

    private static int ParseInt(string? text, int fallback) =>
        int.TryParse((text ?? "").Replace(",", "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v
            : fallback;

    private static double ParseDouble(string? text, double fallback) =>
        double.TryParse((text ?? "").Replace(",", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : fallback;

    private static string FormatDuration(double seconds)
    {
        if (seconds <= 0) return "-";
        if (seconds >= 86400) return $"{seconds / 86400.0:F1} 天";
        if (seconds >= 3600) return $"{seconds / 3600.0:F1} 小时";
        return $"{seconds / 60.0:F0} 分钟";
    }

    private static string FormatIsk(double value)
    {
        var abs = Math.Abs(value);
        return $"{value:N0}";
    }
}
