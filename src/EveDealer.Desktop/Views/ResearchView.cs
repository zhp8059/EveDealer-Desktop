using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Storage;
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
        public double CostFactor => Key switch {"raitaru"=>.97,"azbel"=>.96,"sotiyo"=>.95,_=>1};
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
        double? MeCost,
        double? TeCost,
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
        string CumulativeCostText,string CumulativePtv);

    private sealed record InventionDisplayRow(
        string DecryptorName,
        string SuccessProbabilityText,
        int OutputRuns,
        string OutputMeText,
        string OutputTeText,
        string DecryptorPriceText,
        string AttemptCostText,
        string ExpectedCostPerBpcText,
        string PerRunText,string WholeCostText,
        string ExpectedAttemptsText,
        string Attempts95Text,
        string Budget95Text,
        double SuccessProbability,
        double? ExpectedCostPerBpc,
        double? BudgetFor95Confidence);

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
    private readonly ComboBox _teRigCombo = new(){Width=175};
    private (string Probability,string Runs,string Cost,IndustryIndex Index)? _autoInvention;
    private readonly ComboBox _invTarget = new(){Width=330,IsEditable=true,IsTextSearchEnabled=true};
    private readonly ComboBox _rigCombo = new() { Width = 215 };

    private readonly ComboBox _meImplantCombo = new() { Width = 240 };
    private readonly ComboBox _teImplantCombo = new() { Width = 240 };

    private readonly TextBox _metallurgyBox = new() { Width = 38, Text = "5" };
    private readonly TextBox _researchSkillBox = new() { Width = 38, Text = "5" };
    private readonly TextBox _advIndustryBox = new() { Width = 38, Text = "5" };
    private readonly TextBox _teIndexBox = new() { Width = 68, Text = "5.0" };
    private readonly TextBox _sysIndexBox = new() { Width = 54, Text = "5.0" };
    private readonly TextBox _facTaxBox = new() { Width = 54, Text = "0.25" };
    private readonly TextBox _sccTaxBox = new() { Width = 48, Text = "2.0" };

    private readonly TextBlock _resSummary = new()
    {
        Text = "请搜索或选择一张可研究蓝图，点击「模拟」查看多设施方案与逐级工时/安装费。",
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 6)
    };

    private readonly Style _cell = PilotHubView.CenteredCell();
    private readonly DataGrid _facilityGrid = new();
    private readonly DataGrid _stepGrid = new() { Visibility = Visibility.Collapsed, EnableColumnVirtualization = true };
    private readonly TextBlock _stepHeader = new()
    {
        Text = "逐级研究工时与费用明细（选中上方设施方案可切换查看）",
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 6, 0, 4)
    };

    // ------------------------------------------------------------------
    // Tab 2：8 种解码器发明对比模拟控件
    // ------------------------------------------------------------------
    private readonly TextBox _invPreviewFee = new()
    {
        Width=112, IsEnabled=false, ToolTip="填写当前目标一次发明的项目总费用（含税，不含耗材）。留空使用估算，切换目标或设施后清空。"
    };
    private readonly TextBox _invIndexBox = new() { Width = 122 };
    private IndustrySystemPicker? _invSystem;
    private int _pasteRevision;
    private int _targetVersion=-1;
    private (int Input,int Indices,int Market,int Sde) PasteVersion =>
        (_pasteRevision,_services.IndustryStore.CostVersion,_services.Db.MarketVersion,_services.Db.SdeVersion);
    private ((int,int,int,int) Version,Func<Task<InventionScreenshot.Quote>> Read)? _pendingPaste;
    private Task? _pasteWorker;
    private readonly Button _pasteScreenshot = new()
    {
        Content="粘贴截图 (Ctrl+V)", Margin=new Thickness(6,0,4,0),
        ToolTip="截全中文单次发明费用明细（从 EIV 到总费用）。本机识别后填入指数并清除旧安装费，仅供同星系、同时段试算。"
    };
    private readonly TextBox _invFacilityTax = new() { Width = 58, ToolTip = "留空沿用设置，填 0 表示免设施税" };
    private readonly TextBox _invTimeReduction = new() { Width = 56, Text = "0" };
    private readonly ComboBox _invStructure = new() { Width = 240, ItemsSource = StructureOptions.Skip(1), SelectedIndex = 0 };
    private readonly TextBox _invBaseProbBox = new() { Width = 62, Text = "34" };
    private readonly TextBox _invBaseRunsBox = new() { Width = 54, Text = "10" };
    private readonly TextBox _invAttemptCostBox = new() { Width = 145, Text = "500000" };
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

    private readonly DataGrid _inventionGrid = new() { IsReadOnly = true, AutoGenerateColumns = false, EnableColumnVirtualization = true };
    private readonly TabItem _invention = new() { Header = "T2 发明解码器对比" };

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
        var prefs=SettingsView.Calculation(services,host.ActiveCharacterId);
        SettingsView.SetJobRate(_facTaxBox,prefs.Facility,reset:true);
        SettingsView.SetJobRate(_sccTaxBox,prefs.IncludeJobTax?2:0,reset:true);
        _sccTaxBox.ToolTip="ME / TE 研究默认 2%，可手填。发明另按设置中的 SCC 费率计算。";
        void SetIndex(TextBox box,string activity)
        {
            var index=services.IndustryStore.Index(30000142,activity,prefs.IncludeJobCost);
            IndustrySystemPicker.ShowIndex(box,index);
        }
        SetIndex(_sysIndexBox,"researching_material_efficiency");
        SetIndex(_teIndexBox,"researching_time_efficiency");
        SetIndex(_invIndexBox,"invention");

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
        tabs.Items.Add(_invention);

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
        tabs.SelectionChanged += (_, e) =>
        {
            if (e.Source != tabs) return;
            UpdateStatus();
            _pasteRevision++;
            if (!_invention.IsSelected) return;
            _invention.Content ??= BuildInventionTab();
            RunInventionSimulation();
        };
        UpdateStatus();

        Content = root;

    }

    public void RefreshData()
    {
        LoadBlueprints(_bpSearchBox.Text);
        if (_invention.IsSelected) RunInventionSimulation();
    }

    private void InitCombos()
    {
        foreach (var opt in SecurityOptions) _securityCombo.Items.Add(opt);
        _securityCombo.SelectedIndex = 0;

        foreach (var opt in StructureOptions) _structureCombo.Items.Add(opt);
        _structureCombo.SelectedIndex = 0;
        _structureCombo.SelectionChanged += (_, _) => UpdateRigComboState();

        foreach (var opt in RigOptions){_rigCombo.Items.Add(opt);_teRigCombo.Items.Add(opt);}
        _teRigCombo.SelectedIndex=0;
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
        BusinessWorkspace.BindSearch(this, _bpSearchBox);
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
        rFacility.Children.Add(Lbl("  ME 改装 ")); rFacility.Children.Add(_rigCombo);
        rFacility.Children.Add(Lbl("  TE 改装 "));rFacility.Children.Add(_teRigCombo);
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
        _bpCombo.SelectionChanged+=(_,_)=>ClearResearch();
        foreach(var input in new[]{_fromMeBox,_toMeBox,_fromTeBox,_toTeBox,_metallurgyBox,_researchSkillBox,
            _advIndustryBox,_sysIndexBox,_teIndexBox,_facTaxBox,_sccTaxBox})
            input.TextChanged+=(_,_)=>ClearResearch();
        foreach(var combo in new[]{_securityCombo,_structureCombo,_rigCombo,_teRigCombo,_meImplantCombo,_teImplantCombo})
            combo.SelectionChanged+=(_,_)=>ClearResearch();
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
        _stepGrid.Columns.Add(MakeCol("累计 PTV (ISK)",nameof(StepDetailRow.CumulativePtv),150));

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

    private async void PasteScreenshot(KeyEventArgs? key=null)
    {
        try
        {
            var image=InventionScreenshot.Image(Clipboard.GetDataObject());
            if(image==null)
            {
                if(key==null)_inventionStatus.Text="剪贴板中没有图片，请先截取完整的发明费用浮窗。";
                return;
            }
            if(key!=null)key.Handled=true;
            await ApplyScreenshotAsync(()=>InventionScreenshot.RecognizeAsync(image));
        }
        catch(Exception ex) when(ex is not OutOfMemoryException and not AccessViolationException)
        {
            _pendingPaste=null;
            _pasteRevision++;
            _inventionStatus.Text="无法读取剪贴板图片，请重新截图后粘贴。";
        }
    }

    internal Task ApplyScreenshotAsync(Func<Task<InventionScreenshot.Quote>> recognize)
    {
        if(!_invention.IsSelected || _invSystem==null)return Task.CompletedTask;
        RefreshInventionTargets();
        _pasteRevision++;
        _pendingPaste=(PasteVersion,recognize);
        _pasteScreenshot.IsEnabled=false;
        _inventionStatus.Text=Recognizing;
        return _pasteWorker ??= Dispatcher.InvokeAsync(DrainPastesAsync).Task.Unwrap();
    }

    private const string Recognizing="正在本机识别最新发明费用截图…";

    private async Task DrainPastesAsync()
    {
        try
        {
            while(_pendingPaste is {} job)
            {
                _pendingPaste=null;
                bool Current()=>_invention.IsSelected && job.Version==PasteVersion;
                if(!Current())continue;
                InventionScreenshot.Quote quote;
                try { quote=await job.Read(); }
                catch(Exception ex) when(ex is not OutOfMemoryException and not AccessViolationException)
                {
                    if(Current())_inventionStatus.Text=ex is System.IO.InvalidDataException ? ex.Message :
                        "未能核对截图，原指数保留。请截全中文发明费用浮窗（从 EIV 到项目总费用）。";
                    continue;
                }
                if(Current())ApplyRecognizedQuote(quote);
            }
        }
        finally
        {
            _pasteWorker=null;
            _pasteScreenshot.IsEnabled=true;
            if(_inventionStatus.Text==Recognizing)_inventionStatus.Text="参数已改变，未采用截图。请核对后重新粘贴。";
        }

        void ApplyRecognizedQuote(InventionScreenshot.Quote quote)
        {
            if(_invSystem==null)return;
            bool MatchesBasis(IndustryStore.InventionTarget t)=>
                _services.IndustryStore.InventionBasis(t.Source,t.Target) is double basis &&
                Math.Round(basis,MidpointRounding.AwayFromZero)==(double)quote.Jcb;
            if(quote.SourceName!=null)
            {
                var matches=_invTarget.Items.Cast<IndustryStore.InventionTarget>()
                    .Where(t=>t.SourceName.Replace(" ","")==quote.SourceName && MatchesBasis(t))
                    .Take(2).ToArray();
                _invTarget.SelectedItem=matches.Length==1 ? matches[0] : null;
            }
            else if(_invTarget.SelectedItem is IndustryStore.InventionTarget prior && !MatchesBasis(prior))
            {
                _invTarget.SelectedItem=null;
            }
            var text=quote.Rate.ToString("0.##########",CultureInfo.InvariantCulture);
            _invSystem.ApplyScreenshotIndex(text);
            if(_invTarget.SelectedItem is not IndustryStore.InventionTarget target)
            {
                _invSummary.Text="请选择发明目标，核对建筑及税率后再模拟。";
                _inventionStatus.Text=$"已填入截图反推指数 {text}% · 无法唯一确定发明目标，请选择目标后模拟。";
                return;
            }
            if(RunInventionSimulation() is not double fee)return;
            var selection=quote.SourceName==null ? "沿用已选目标" : "已匹配";
            var delta=fee-(double)quote.Total;
            var check=delta==0 ? "安装费与截图一致" : $"截图 {quote.Total:N0} ISK，试算差额 {delta:+#,0;-#,0;0} ISK，请核对建筑和税率";
            _inventionStatus.Text=$"已填入截图反推指数 {text}% · {selection} {target.Name} · {check} · 仅限同星系、同时段试算";
        }
    }

    private void RefreshInventionTargets()
    {
        var version=_services.Db.SdeVersion;
        if(_targetVersion==version)return;
        var prior=_invTarget.SelectedItem as IndustryStore.InventionTarget;
        var targets=_services.IndustryStore.InventionTargets();
        _invTarget.ItemsSource=targets;
        _targetVersion=version;
        if(prior!=null)_invTarget.SelectedItem=targets.FirstOrDefault(t=>t.Source==prior.Source && t.Target==prior.Target);
    }

    private UIElement BuildInventionTab()
    {
        var grid = new Grid { Margin = new Thickness(8) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 参数区
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 摘要
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 9 方案对比表

        var paramBox = new Expander { IsExpanded=true,Header = "T2 发明参数（不使用 + 8 种官方解码器对比）", Margin = new Thickness(0, 0, 0, 6) };
        var stack = new StackPanel();

        var r1 = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        var select=new WrapPanel();
        select.Children.Add(Lbl("发明目标（可搜索） "));
        _invTarget.SetResourceReference(Control.TemplateProperty,"EditableList");
        _invTarget.AddHandler(TextBox.TextChangedEvent,new TextChangedEventHandler((_,_)=>_pasteRevision++));
        select.Children.Add(_invTarget);
        RefreshInventionTargets();
        foreach(var box in new[]{_invBaseProbBox,_invBaseRunsBox,_invAttemptCostBox,_invTargetRunsBox,_invEncSkillBox,_invSci1SkillBox,_invSci2SkillBox})
            box.TextChanged+=(_,_)=>{_pasteRevision++;_inventionGrid.ItemsSource=null;_invSummary.Text="参数已更改，请重新模拟";};
        bool refreshingIndex=false;
        void RefreshCost()
        {
            _pasteRevision++;
            _invAttemptCostBox.IsReadOnly=!string.IsNullOrWhiteSpace(_invPreviewFee.Text);
            _inventionGrid.ItemsSource=null;
            if(_invTarget.SelectedItem is not IndustryStore.InventionTarget target)return;
            var (cost,index,detail,_)=InventionCost(target);
            if(_invIndexBox.Tag is IndustryIndex old && old!=index)
            {
                refreshingIndex=true;
                try { IndustrySystemPicker.ShowIndex(_invIndexBox,index); }
                finally { refreshingIndex=false; }
            }
            _invAttemptCostBox.Text=cost;
            _autoInvention=((target.Probability*100)?.ToString("G",CultureInfo.InvariantCulture)??"",target.Runs.ToString(),cost,index);
            _invSummary.Text=detail;
            _inventionStatus.Text="请核对设施、指数与技能后模拟";
        }
        void ResetQuote()
        {
            if(_invPreviewFee.Text.Length>0)_invPreviewFee.Clear();
            else RefreshCost();
        }
        void ApplyTarget()
        {
            _inventionGrid.ItemsSource=null;
            _pasteRevision++;
            _invPreviewFee.IsEnabled=_invTarget.SelectedItem is IndustryStore.InventionTarget;
            _autoInvention=null;
            if(_invTarget.SelectedItem is not IndustryStore.InventionTarget t)
            {
                _invPreviewFee.Clear();
                _invBaseProbBox.Text=_invBaseRunsBox.Text=_invAttemptCostBox.Text="";
                _invSummary.Text="请选择目标或手工填写概率、流程和成本。";
                return;
            }
            _invBaseProbBox.Text=(t.Probability*100)?.ToString("G",CultureInfo.InvariantCulture)??"";
            _invBaseRunsBox.Text=t.Runs.ToString();
            _invAttemptCostBox.ToolTip="数据核心等耗材均价 + 所选目标的安装费，不含源图及解码器。可手填总成本试算。";
            if(_host.ActiveCharacterId is long pilot)
            {
                var levels=_services.Characters.GetSkills(pilot).ToDictionary(x=>x.SkillId,x=>x.ActiveLevel);
                var skills=_services.IndustryStore.ActivityInputs(t.Source,"invention").Where(x=>x.Skill).OrderByDescending(x=>x.Id is 3408 or 21790 or 21791 or 23087 or 23121 or 52308 or 55025).ToArray();
                var boxes=new[]{_invEncSkillBox,_invSci1SkillBox,_invSci2SkillBox};
                for(int i=0;i<boxes.Length;i++)boxes[i].Text=i<skills.Length?levels.GetValueOrDefault(skills[i].Id).ToString():"0";
            }
            ResetQuote();
        }
        _invTarget.SelectionChanged+=(_,_)=>ApplyTarget();
        _invHubCombo.SelectionChanged+=(_,_)=>{_pasteRevision++;_inventionGrid.ItemsSource=null;_invSummary.Text="站点已更改，请重新模拟";};
        var apply=new Button{Content="重读目标参数"};
        apply.Click+=(_,_)=>ApplyTarget();
        select.Children.Add(apply);
        stack.Children.Add(select);
        _invSystem=new IndustrySystemPicker(_services,_invIndexBox,invention:true);
        _invSystem.AddHandler(TextBox.TextChangedEvent,new TextChangedEventHandler((_,_)=>_pasteRevision++));
        stack.Children.Add(_invSystem);
        _pasteScreenshot.Click+=(_,_)=>PasteScreenshot();
        PreviewKeyDown+=(_,e)=>{
            if(_invention.IsSelected && e.Key==Key.V && Keyboard.Modifiers==ModifierKeys.Control && !e.IsRepeat)
                PasteScreenshot(e);
        };
        Unloaded+=(_,_)=>_pasteRevision++;
        var facility=new WrapPanel { Margin=new Thickness(0,2,0,6) };
        facility.Children.Add(Lbl("发明指数 % ")); facility.Children.Add(_invIndexBox);
        facility.Children.Add(_pasteScreenshot);
        facility.Children.Add(Lbl("  建筑 ")); facility.Children.Add(_invStructure);
        facility.Children.Add(Lbl("  设施税 %（空用设置） ")); facility.Children.Add(_invFacilityTax);
        facility.Children.Add(Lbl("  技能与植入体时间减免 % ")); facility.Children.Add(_invTimeReduction);
        BusinessWorkspace.PairFields(facility);
        stack.Children.Add(facility);
        _invStructure.SelectionChanged+=(_,_)=>ResetQuote();
        _invIndexBox.TextChanged+=(_,_)=>{if(!refreshingIndex)ResetQuote();};
        _invFacilityTax.TextChanged+=(_,_)=>ResetQuote();
        _invPreviewFee.TextChanged+=(_,_)=>RefreshCost();
        _invTimeReduction.TextChanged+=(_,_)=>{
            _pasteRevision++;
            if(_autoInvention?.Cost==_invAttemptCostBox.Text)RefreshCost();
            else {_inventionGrid.ItemsSource=null;_invSummary.Text="时间减免已改变，保留手填总成本。";}
        };
        if(_bpCombo.SelectedItem is BlueprintOption selected)
            _invTarget.SelectedItem=_invTarget.Items.Cast<IndustryStore.InventionTarget>().FirstOrDefault(x=>x.Source==selected.BlueprintTypeId);
        r1.Children.Add(Lbl("基础成功率 % ")); r1.Children.Add(_invBaseProbBox);
        r1.Children.Add(Lbl("  基础产出流程 ")); r1.Children.Add(_invBaseRunsBox);
        var previewLabel=Lbl("  游戏单次安装费（可选） ");
        System.Windows.Automation.AutomationProperties.SetLabeledBy(_invPreviewFee,previewLabel);
        r1.Children.Add(previewLabel); r1.Children.Add(_invPreviewFee);
        r1.Children.Add(Lbl("  单次材料+安装费 (ISK) ")); r1.Children.Add(_invAttemptCostBox);
        r1.Children.Add(Lbl("  目标制造流程 ")); r1.Children.Add(_invTargetRunsBox);
        BusinessWorkspace.PairFields(r1);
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

        BusinessWorkspace.PairFields(r2);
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
        _inventionGrid.Columns.Add(MakeCol("每流程摊销",nameof(InventionDisplayRow.PerRunText),110));
        _inventionGrid.Columns.Add(MakeCol("整张发明期望",nameof(InventionDisplayRow.WholeCostText),125));
        _inventionGrid.Columns.Add(MakeCol("期望尝试次数", nameof(InventionDisplayRow.ExpectedAttemptsText), 96));
        _inventionGrid.Columns.Add(MakeCol("95% 达标次数", nameof(InventionDisplayRow.Attempts95Text), 96));
        _inventionGrid.Columns.Add(MakeCol("95% 达标预算 (ISK)", nameof(InventionDisplayRow.Budget95Text), 135, nameof(InventionDisplayRow.BudgetFor95Confidence)));

        BusinessWorkspace.UseFlatRows(_inventionGrid);
        VirtualizingPanel.SetCacheLength(_inventionGrid, new VirtualizationCacheLength(0));
        Grid.SetRow(_inventionGrid, 2);
        grid.Children.Add(_inventionGrid);

        return grid;
    }

    private void UpdateRigComboState()
    {
        var isNpc = _structureCombo.SelectedItem is StructureOption s && s.IsNpc;
        _teRigCombo.IsEnabled=_rigCombo.IsEnabled = !isNpc;
        if (isNpc) _teRigCombo.SelectedIndex=_rigCombo.SelectedIndex = 0;
    }

    private void LoadBlueprints(string? query)
    {
        var prevId = (_bpCombo.SelectedItem as BlueprintOption)?.BlueprintTypeId;
        var list = _services.IndustryStore.SearchBlueprints(query ?? "", 300)
            .Where(x => x.Activity.Equals("manufacturing", StringComparison.OrdinalIgnoreCase))
            .Select(x => new BlueprintOption(x.BlueprintTypeId, x.Name, x.Activity))
            .ToList();

        _bpCombo.ItemsSource = list;

        if (list.Count == 0)
        {
            _resTitle.Text = "未找到可研究蓝图（请先在「设置」中导入官方 SDE 数据）";
            return;
        }

        var selectedIdx = prevId.HasValue ? list.FindIndex(x => x.BlueprintTypeId == prevId.Value) : -1;
        _bpCombo.SelectedIndex = selectedIdx >= 0 ? selectedIdx : 0;
    }

    private void ClearResearch()
    {
        _facilityGrid.ItemsSource=_stepGrid.ItemsSource=null;
        _resTitle.Text="请选择蓝图并运行研究模拟";
        _resSummary.Text=_footerText.Text="";
    }

    private void RunResearchSimulation()
    {
        ClearResearch();
        if (_bpCombo.SelectedItem is not BlueprintOption bp)
        {
            _resTitle.Text = "请先在上方筛选并选中一张蓝图";
            _footerText.Text = "研究模拟：未选中蓝图";
            return;
        }

        var fromMe=ParseInt(_fromMeBox.Text,-1);
        var toMe=ParseInt(_toMeBox.Text,-1);
        var fromTe=ParseInt(_fromTeBox.Text,-1);
        var toTe=ParseInt(_toTeBox.Text,-1);
        var metallurgy=ParseInt(_metallurgyBox.Text,-1);
        var researchSkill=ParseInt(_researchSkillBox.Text,-1);
        var advIndustry=ParseInt(_advIndustryBox.Text,-1);
        var preferences=SettingsView.Calculation(_services,_host.ActiveCharacterId);
        foreach(var box in new[]{_sysIndexBox,_teIndexBox})
        {
            if(box.Tag is not IndustryIndex last)continue;
            var index=_services.IndustryStore.Index(last.SystemId,last.Activity,preferences.IncludeJobCost);
            IndustrySystemPicker.ShowIndex(box,index);
        }
        static double Percent(TextBox box)=>box.Tag is IndustryIndex source
            ? 100*source.Rate : ParseDouble(box.Text,double.NaN);
        var teIndex=fromTe==toTe?0:Percent(_teIndexBox);
        var sysIndex=fromMe==toMe?0:Percent(_sysIndexBox);
        var meKnown=fromMe==toMe || _sysIndexBox.Tag is not IndustryIndex {Reliable:false};
        var teKnown=fromTe==toTe || _teIndexBox.Tag is not IndustryIndex {Reliable:false};
        SettingsView.SetJobRate(_facTaxBox,preferences.Facility);
        SettingsView.SetJobRate(_sccTaxBox,preferences.IncludeJobTax?2:0);
        var facTax=ParseDouble(_facTaxBox.Text,double.NaN);
        var sccTax=ParseDouble(_sccTaxBox.Text,double.NaN);
        if(facTax>10 || facTax+sccTax+preferences.Alpha>=100 || fromMe<0 || fromTe<0 || toMe>10 || toTe>10 || toMe<fromMe || toTe<fromTe ||
            new[]{metallurgy,researchSkill,advIndustry}.Any(x=>x is <0 or >5) ||
            new[]{teIndex,sysIndex,facTax,sccTax}.Any(x=>!double.IsFinite(x) || x is <0 or >100))
        {
            _resTitle.Text="请核对起止等级（0–10）、技能（0–5）和指数或税率（0–100%）";
            return;
        }

        var sec = _securityCombo.SelectedItem as SecurityOption ?? SecurityOptions[0];
        var structure = _structureCombo.SelectedItem as StructureOption ?? StructureOptions[0];
        var rig = _rigCombo.SelectedItem as RigOption ?? RigOptions[0];
        var teRig = _teRigCombo.SelectedItem as RigOption ?? RigOptions[0];
        var alpha=preferences.Alpha;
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
        var priced=calc is {HasAdjustedPrices:true};
        var eiv=priced?calc!.Eiv:0;
        var activities=_services.IndustryStore.ResearchActivities(bp.BlueprintTypeId);
        _resSummary.Text=string.Join("　",activities.Select(a=>a.Activity=="copying"
            ? $"SDE 复制基础工时 {a.Seconds} 秒/流程"
            : $"SDE 发明 #{a.Product} · {a.Seconds} 秒 · 基础概率 {a.Probability?.ToString("P2")??"未知"}"));

        // 构建待对比的设施方案列表（对齐原版 _research_facility_list）
        var candidates=new List<(string Label,double StructFactor,double Cost,double MeRig,double TeRig)>();
        foreach(var item in StructureOptions.Where(s=>!s.IsAll && (structure.IsAll || structure.Key==s.Key)))
        {
            double cost=item.CostFactor;
            if(structure.IsAll || item.IsNpc || rig.BaseTimeReduction+teRig.BaseTimeReduction==0)
                candidates.Add((item.Label,item.TimeFactor,cost,0,0));
            if(!item.IsNpc && rig.BaseTimeReduction+teRig.BaseTimeReduction>0)
                candidates.Add(($"{item.Label} · ME {rig.Key} / TE {teRig.Key}",item.TimeFactor,cost,rig.BaseTimeReduction,teRig.BaseTimeReduction));
        }
        var rows = new List<FacilityCompareRow>();

        foreach (var c in candidates)
        {
            double Sci(double index,double reduction)=>index*c.Cost*(1-reduction*.5*sec.Multiplier);
            var meMult=c.StructFactor*(1-c.MeRig*sec.Multiplier)*meSkillFactor*meImplantFactor;
            var teMult=c.StructFactor*(1-c.TeRig*sec.Multiplier)*teSkillFactor*teImplantFactor;

            ResearchSimResult? meRes = null;
            ResearchSimResult? teRes = null;

            if (fromMe < toMe)
                meRes = _services.Industry.SimulateResearch(bp.BlueprintTypeId, false, fromMe, toMe, meMult, eiv, Sci(sysIndex,c.MeRig), sccTax, facTax, alpha);
            if (fromTe < toTe)
                teRes = _services.Industry.SimulateResearch(bp.BlueprintTypeId, true, fromTe, toTe, teMult, eiv, Sci(teIndex,c.TeRig), sccTax, facTax, alpha);

            if((fromMe<toMe && meRes==null) || (fromTe<toTe && teRes==null))
            {
                _resTitle.Text=$"缺少{(fromMe<toMe && meRes==null?" ME":" TE")} 研究记录，请调整等级范围";
                return;
            }

            var meSec = meRes?.TotalSeconds ?? 0;
            var teSec = teRes?.TotalSeconds ?? 0;
            double? meCost=priced && meKnown ? meRes?.TotalCost??0 : null;
            double? teCost=priced && teKnown ? teRes?.TotalCost??0 : null;

            rows.Add(new FacilityCompareRow(
                c.Label,
                FormatDuration(meSec),
                meCost.HasValue?FormatIsk(meCost.Value):"—",
                FormatDuration(teSec),
                teCost.HasValue?FormatIsk(teCost.Value):"—",
                meSec,
                teSec,
                meCost,
                teCost,
                meRes,
                teRes));
        }

        var ordered = rows.OrderBy(r => r.MeSeconds + r.TeSeconds).ToList();
        _facilityGrid.ItemsSource = ordered;
        if (ordered.Count > 0) _facilityGrid.SelectedIndex = 0;

        var bestMe = ordered.Where(r => r.MeSeconds > 0).Select(r => r.MeSeconds).DefaultIfEmpty(0).Min();
        var bestTe = ordered.Where(r => r.TeSeconds > 0).Select(r => r.TeSeconds).DefaultIfEmpty(0).Min();
        var bestTotalCost = ordered.FirstOrDefault() is { } top ? top.MeCost + top.TeCost : 0;

        _resTitle.Text = $"研究模拟：{bp.Name}　（共 {ordered.Count} 种设施方案）";
        var fee=!priced ? "制造配方缺失或价格无效，EIV 和安装费待核"
            : $"调整价 EIV {FormatIsk(eiv)} · " + (bestTotalCost.HasValue
                ? $"最快方案安装费估算（不含耗材） {FormatIsk(bestTotalCost.Value)} ISK"
                : $"{(!meKnown && !teKnown?"ME / TE":meKnown?"TE":"ME")} 指数无效或过期，合计安装费待核");
        var meRate=fromMe==toMe?"未研究":meKnown?$"{sysIndex:G}%":"待核";
        var teRate=fromTe==toTe?"未研究":teKnown?$"{teIndex:G}%":"待核";
        _resSummary.Text=$"最快 ME {FormatDuration(bestMe)}　TE {FormatDuration(bestTe)}　｜　{fee}\n"+
            $"{(_sysIndexBox.Tag as IndustryIndex)?.Label??"ME 手工指数"} · {(_teIndexBox.Tag as IndustryIndex)?.Label??"TE 手工指数"} · {sec.Label} · 手工技能 冶金 {metallurgy} / 研究 {researchSkill} / 高级工业 {advIndustry} · ME {meRate} / TE {teRate} + 设施税 {facTax:G}% + Alpha {alpha:G}% + SCC {sccTax:G}%\n"+_resSummary.Text;

        var levels=_host.ActiveCharacterId is long pilot?_services.Characters.GetSkills(pilot).ToDictionary(s=>s.SkillId,s=>s.ActiveLevel):null;
        foreach(var (act,label,n) in new[]{("research_material","ME",toMe-fromMe),("research_time","TE",toTe-fromTe)})
        {
            if(n<=0)continue;
            var entries=_services.IndustryStore.ActivityInputs(bp.BlueprintTypeId,act);
            if(entries.Count==0)continue;
            _resSummary.Text+="\n"+label+" · "+string.Join("，",entries.Select(x=>x.Skill
                ? $"{x.Name} 需 {x.Units} 级（{(levels==null?"未核":levels.GetValueOrDefault(x.Id)>=x.Units?"满足":"不足")}）"
                : $"{x.Name} ×{x.Units}/级，{n} 级按均价估算 "+(x.Price is double price?FormatIsk(price*x.Units*n):"缺价")));
        }
        _resSummary.Text+="\n本级 PTV = EIV × 2% × 本级基础工时 ÷ 本图首级工时。安装费逐级分项取整，实际以游戏预览为准。";
        _footerText.Text = $"研究模拟完成：{bp.Name}，共 {ordered.Count} 种设施方案";
    }

    private void RenderSelectedFacilitySteps()
    {
        if (_facilityGrid.SelectedItem is not FacilityCompareRow row)
        {
            _stepGrid.ItemsSource = null;
            _stepGrid.Visibility = Visibility.Collapsed;
            _stepHeader.Text = "逐级研究工时与费用明细（选中上方设施方案可切换查看）";
            return;
        }

        var list = new List<StepDetailRow>();
        AppendSteps(list, row.MeResult, false,row.MeCost.HasValue);
        AppendSteps(list, row.TeResult, true,row.TeCost.HasValue);

        _stepGrid.ItemsSource = list;
        _stepGrid.Visibility = Visibility.Visible;
        _stepHeader.Text = $"逐级研究工时与费用明细 — {row.FacilityLabel}（ME 合计 {row.MeTimeText} / {row.MeCostText} ISK；TE 合计 {row.TeTimeText} / {row.TeCostText} ISK）";
    }

    private static void AppendSteps(List<StepDetailRow> target, ResearchSimResult? sim, bool isTe,bool priced)
    {
        if (sim is null) return;
        double cumSec = 0;
        double cumCost = 0, cumPtv = 0;
        foreach (var s in sim.Steps)
        {
            cumSec += s.EffectiveSeconds;
            cumCost += s.JobCost;
            cumPtv += s.Ptv;
            var effText = isTe ? $"TE {s.ToLevel * 2}%" : $"ME {s.ToLevel}%";
            target.Add(new StepDetailRow(
                sim.Kind,
                $"{s.FromLevel} → {s.ToLevel}",
                effText,
                $"{s.BaseSeconds:N3} 秒",
                FormatDuration(s.EffectiveSeconds),
                FormatDuration(cumSec),
                priced?FormatIsk(s.JobCost):"—",
                priced?FormatIsk(cumCost):"—",
                cumPtv>0?cumPtv.ToString("N0"):"—"));
        }
    }

    private (string Cost,IndustryIndex Index,string Detail,double? Fee) InventionCost(IndustryStore.InventionTarget target)
    {
        var p=SettingsView.Calculation(_services,_host.ActiveCharacterId);
        var percent=ParseDouble(_invIndexBox.Text,double.NaN);
        var index=_invIndexBox.Tag is IndustryIndex selected
            ? _services.IndustryStore.Index(selected.SystemId,"invention",p.IncludeJobCost)
            : new IndustryIndex(0,"invention",percent/100,null,"手工指数",percent is >=0 and <=100);
        var tax=string.IsNullOrWhiteSpace(_invFacilityTax.Text)?p.Facility:ParseDouble(_invFacilityTax.Text,double.NaN);
        var reduction=ParseDouble(_invTimeReduction.Text,double.NaN);
        if(_invSystem?.ScreenshotVersion is int version && version!=_services.IndustryStore.CostVersion)
            return ("",index,"星系指数已刷新，请重新粘贴发明费用截图或选择星系。",null);
        var label=_invSystem?.ScreenshotVersion!=null ? $"截图反推发明指数 {percent:G}%（仅试算）" :
            index.SystemId==0 ? (index.Reliable?$"手工发明指数 {percent:G}%":"发明指数无效") : index.Label;
        if(!(tax is >=0 and <=10) || tax+p.Scc+p.Alpha>=100 || !(reduction is >=0 and <100) ||
            _invStructure.SelectedItem is not StructureOption structure)
            return ("",index,label+" · 请核对设施税（0–10%）及时间减免",null);
        var time=FormatDuration(target.Seconds*structure.TimeFactor*(1-reduction/100));
        var detail=$"{label} · 单次 {time}（未计改装件）";
        var raw=_invPreviewFee.Text.Trim();
        var basis=_services.IndustryStore.InventionBasis(target.Source,target.Target);
        double? estimate=null;
        if(index.Reliable && basis.HasValue)
        {
            var fees=IndustryEngine.ScienceJobFees(basis.Value,index.Rate*structure.CostFactor,p.Scc/100,tax/100,p.Alpha/100);
            estimate=fees.Total;
            detail+=$" · 目标 EIV {basis/.02:N2} × 2% = JCB {basis:N2}"+
                $"\n分项取整（ISK）　星系费 {fees.SystemFee:N0}（建筑减免 {1-structure.CostFactor:P0}）"+
                $" · 设施税 {tax:G}% {fees.Facility:N0} · SCC {p.Scc:G}% {fees.Scc:N0} · Alpha {p.Alpha:G}% {fees.Alpha:N0}"+
                $" · 安装费约 {estimate:N0} ISK";
        }
        double fee;
        if(raw.Length>0)
        {
            if(!System.Text.RegularExpressions.Regex.IsMatch(raw,@"^(?:[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+)(?:\.[0-9]{1,2})?$") ||
               !decimal.TryParse(raw,NumberStyles.AllowThousands|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var amount))
                return ("",index,"请填写一次发明的含税安装费，例如 279,614，留空恢复估算。",null);
            fee=(double)amount;
            detail+=$" · 采用游戏预览 {fee:N2} ISK（含税，仅试算）";
            if(estimate.HasValue)detail+=$" · 预览减估算 {fee-estimate.Value:+#,0.##;-#,0.##;0} ISK";
        }
        else if(estimate.HasValue)fee=estimate.Value;
        else return ("",index,detail+" · 发明指数、目标配方或调整价待核，可填写游戏预览安装费",null);
        var inputs=_services.IndustryStore.ActivityInputs(target.Source,"invention").Where(x=>!x.Skill).ToArray();
        if(inputs.Length==0 || inputs.Any(x=>x.Price==null || x.Units<=0))
            return ("",index,detail+" · 耗材均价待核，无法合计",null);
        var materials=inputs.Sum(x=>x.Price!.Value*x.Units);
        var total=materials+fee;
        if(!double.IsFinite(total))return ("",index,"单次成本无效",null);
        return (total.ToString("G",CultureInfo.InvariantCulture),index,detail+$"\n耗材 {materials:N2} + 采用安装费 {fee:N2} = 单次合计 {total:N2} ISK（不含源图和解码器）",fee);
    }

    private double? RunInventionSimulation()
    {
        RefreshInventionTargets();
        var baseProbPercent=ParseDouble(_invBaseProbBox.Text,double.NaN);
        var baseRuns=ParseInt(_invBaseRunsBox.Text,0);
        var attemptCost=ParseDouble(_invAttemptCostBox.Text,double.NaN);
        var encLvl=ParseInt(_invEncSkillBox.Text,-1);
        var sci1Lvl=ParseInt(_invSci1SkillBox.Text,-1);
        var sci2Lvl=ParseInt(_invSci2SkillBox.Text,-1);
        var targetRuns=ParseInt(_invTargetRunsBox.Text,0);
        if(!double.IsFinite(baseProbPercent) || baseProbPercent is <=0 or >100 ||
            !double.IsFinite(attemptCost) || attemptCost<0 || baseRuns is <1 or >10000 || targetRuns is <1 or >100000 ||
            new[]{encLvl,sci1Lvl,sci2Lvl}.Any(x=>x is <0 or >5))
        {
            _inventionGrid.ItemsSource=null;
            _invSummary.Text=_invTarget.SelectedItem is IndustryStore.InventionTarget missing && _invAttemptCostBox.Text.Length==0
                ? InventionCost(missing).Detail : "单次成本或参数待核";
            _inventionStatus.Text="请核对发明概率、单次费用、流程数和技能等级";
            return null;
        }

        bool automatic=false;
        double? installationFee=null;
        string source="手工输入或示例";
        if(_autoInvention is {} auto && auto.Cost==_invAttemptCostBox.Text &&
           _invTarget.SelectedItem is IndustryStore.InventionTarget target)
        {
            var (cost,index,detail,fee)=InventionCost(target);
            if(index!=auto.Index || cost!=auto.Cost)
            {
                _inventionGrid.ItemsSource=null;
                _invPreviewFee.Clear();
                _autoInvention=null;
                _invAttemptCostBox.Clear();
                _invSummary.Text="成本或指数已变化，请重读目标参数";
                _inventionStatus.Text="旧试算已清除";
                return null;
            }
            installationFee=fee;
            var original=auto.Probability==_invBaseProbBox.Text && auto.Runs==_invBaseRunsBox.Text;
            automatic=original && index.Reliable && index.SystemId!=0 && !_invAttemptCostBox.IsReadOnly;
            source=detail+(original?"":" · 手工概率或流程，仅试算");
        }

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

        var preferred=SettingsView.Calculation(_services).InventionDecryptorTypeId;
        var display = rawRows.Select(r =>
        {
            var decPrice = r.DecryptorTypeId > 0 && prices.TryGetValue(r.DecryptorTypeId, out var p) ? p : 0;
            return new InventionDisplayRow(
                (preferred==r.DecryptorTypeId?"★ ":"")+r.DecryptorName,
                $"{r.SuccessProbability:F2}%",
                r.OutputRuns,
                $"ME {r.OutputMe}%",
                $"TE {r.OutputTe}%",
                r.DecryptorTypeId == 0 ? "-" : r.HasPrice?FormatIsk(decPrice):"缺价",
                r.HasPrice?FormatIsk(r.AttemptCost):"—",
                r.HasPrice?FormatIsk(r.ExpectedCostPerBpc):"—",
                r.HasPrice?FormatIsk(r.ExpectedPerRun):"—",r.HasPrice?FormatIsk(r.ExpectedWholeCost):"—",
                $"{r.ExpectedAttemptsForTarget:F2} 次",
                r.AttemptsFor95Confidence > 0 ? $"{r.AttemptsFor95Confidence} 次" : ">10000",
                r.HasPrice && r.AttemptsFor95Confidence > 0 ? FormatIsk(r.BudgetFor95Confidence) : "-",
                r.SuccessProbability,
                r.HasPrice?r.ExpectedCostPerBpc:null,
                r.HasPrice && r.AttemptsFor95Confidence>0?r.BudgetFor95Confidence:null);
        }).ToList();

        _inventionGrid.ItemsSource = display;

        var bestExp = automatic?rawRows.FirstOrDefault(x=>x.HasPrice):null;
        var bestBudget95 = rawRows.Where(x => automatic && x.HasPrice && x.AttemptsFor95Confidence > 0)
            .OrderBy(x => x.BudgetFor95Confidence)
            .FirstOrDefault();
        var pricedCount = prices.Count;

        _invSummary.Text =
            $"{(_invTarget.SelectedItem??"手工示例")} · {source} · 试算未计源图，整张期望不保证成功 · 缺价不参与比价 · 技能倍率：×{skillMult:F4}（加密 {encLvl} / 科学 {sci1Lvl}+{sci2Lvl}）　｜　已加载 {hub.ShortName} 解码器卖价：{pricedCount}/8 种" +
            (pricedCount == 0 ? "（本地无盘口价，可点「刷新解码器市价」）" : "") +
            (bestExp is not null
                ? $"\n最低期望单张成本（每流程 {FormatIsk(bestExp.ExpectedCostPerBpc/bestExp.OutputRuns)}，整单期望 {FormatIsk(bestExp.ExpectedAttemptsForTarget*bestExp.AttemptCost)}）：{bestExp.DecryptorName}（{FormatIsk(bestExp.ExpectedCostPerBpc)} ISK，成功率 {bestExp.SuccessProbability:F2}%，成功时 {bestExp.OutputRuns} 流程）"
                : "") +
            (bestBudget95 is not null
                ? $"　｜　最低 95% 预算：{bestBudget95.DecryptorName}（{bestBudget95.AttemptsFor95Confidence} 次 / {FormatIsk(bestBudget95.BudgetFor95Confidence)} ISK）"
                : "");

        _inventionStatus.Text = $"发明对比完成：共 {display.Count} 种解码器方案（按期望单张成本升序）";
        return installationFee;
    }

    private Dictionary<int, double> LoadDecryptorMarketPrices(int regionId)
    {
        var ids = IndustryEngine.Decryptors.Where(d => d.TypeId > 0).Select(d => d.TypeId).ToArray();
        return _services.Db.LoadHubQuotes(ids, [regionId])
            .Where(x => x.Value[regionId].Sell > 0 && MarketFreshness.Hub(regionId,x.Value[regionId].Stamp,DateTimeOffset.UtcNow.ToUnixTimeSeconds())==QuoteState.Current)
            .ToDictionary(x => x.Key, x => x.Value[regionId].Sell);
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

    private DataGridTextColumn MakeCol(string header, string bindingPath, double width, string? sortMember = null)
    {
        var col = new DataGridTextColumn
        {
            Header = header,
            ElementStyle = _cell,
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
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return (t.Days > 0 ? $"{t.Days} 天 " : "") + t.ToString(@"hh\:mm\:ss");
    }

    private static string FormatIsk(double value)
    {
        return $"{value:N2}";
    }
}
