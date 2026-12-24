using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Controls.Primitives;
using EveDealer.Core.Services;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using CorporationRead = EveDealer.Core.Services.CorporationRead;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

public sealed class CorpDirectorView : UserControl
{
    private const string MiningScope = "esi-industry.read_corporation_mining.v1";
    private const string WalletScope = "esi-wallet.read_corporation_wallets.v1";
    private const int DefaultFuelBlockTypeId = 4051;

    private static readonly string[] ExtraScopes = [MiningScope, WalletScope, CorporationProjects.ProjectsScope, CorporationProjects.FreelanceScope];

    private static readonly (int TypeId, string FallbackName)[] FuelBlockDefinitions =
    [
        (4051, "氮燃料块"),
        (4246, "氢燃料块"),
        (4247, "氦燃料块"),
        (4312, "氧燃料块")
    ];

    private readonly DesktopServices _services;
    private readonly PilotDataView _departments, _corpContracts;
    private readonly IHostNavigator _host;
    private readonly CorpProjectsView _projects;
    private readonly UniformGrid _metrics = new() { Columns = 4 };

    // 顶部栏控件
    private readonly ComboBox _corpCombo = new() { Width = 280, VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _viewerCombo = new() { Width = 180, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _refreshCorpButton = new() { Content = "刷新军团数据", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _overviewText = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(2, 4, 2, 4)
    };

    // 标签 1：产线占用
    private readonly TextBlock _jobsSummaryText = new() { Margin = new Thickness(2, 2, 2, 4) };
    private readonly DataGrid _facilityGrid = CreateReadOnlyGrid();
    private readonly DataGrid _jobGrid = CreateReadOnlyGrid();

    // 标签 2：建筑燃料
    private readonly ComboBox _fuelCombo = new() { Width = 190, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _fuelSummaryText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly DataGrid _structureGrid = CreateReadOnlyGrid();
    private readonly TextBox _structureDetailBox = CreateReadOnlyTextBox(150);

    // 标签 3：月矿周期
    private readonly TextBlock _miningSummaryText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _miningRefreshButton = new() { Content = "刷新月矿", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _miningScopeText = new() { Margin = new Thickness(2, 0, 2, 4) };
    private readonly DataGrid _miningExtractionGrid = CreateReadOnlyGrid();
    private readonly DataGrid _miningObserverGrid = CreateReadOnlyGrid();
    private readonly TextBox _miningDetailBox = CreateReadOnlyTextBox(110);

    // 标签 4：军团钱包
    private readonly ComboBox _walletDivisionCombo = new() { Width = 160, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _walletSummaryText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly Button _walletRefreshButton = new() { Content = "刷新钱包", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _walletScopeText = new() { Margin = new Thickness(2, 0, 2, 4) };
    private readonly DataGrid _walletBalanceGrid = CreateReadOnlyGrid();
    private readonly DataGrid _walletJournalGrid = CreateReadOnlyGrid();
    private readonly DataGrid _walletTransactionGrid = CreateReadOnlyGrid();

    // 标签 5：扩展授权
    private readonly TextBlock _extraStateText = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly TextBlock _copyFeedbackText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };

    // 状态与会话缓存
    private bool _loading;
    private long? _corpId;
    private long? _viewerCharacterId;
    private HashSet<string> _viewerScopes = new(StringComparer.OrdinalIgnoreCase);
    private List<CorpOption> _corpOptions = [];
    private Dictionary<long, CorpOption> _corpById = new();
    private List<FuelOption> _fuelOptions = [];
    private Dictionary<long, StructureRowVm> _structureById = new();

    private readonly Dictionary<long, MiningSessionCache> _miningCache = new();
    private readonly Dictionary<(long CorpId, int Division), WalletDivisionCache> _walletCache = new();

    private readonly Style _leftCellStyle;
    private readonly Style _rightCellStyle;
    private readonly Style _centerCellStyle;

    public CorpDirectorView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        _leftCellStyle = BuildTextAlignmentStyle(TextAlignment.Left, ellipsis: true);
        _rightCellStyle = BuildTextAlignmentStyle(TextAlignment.Right, ellipsis: false);
        _centerCellStyle = BuildTextAlignmentStyle(TextAlignment.Center, ellipsis: false);

        var root = new Grid { Margin = new Thickness(8) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var topBar = BuildTopBar();
        Grid.SetRow(topBar, 0);
        root.Children.Add(topBar);

        _overviewText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_overviewText, 1);
        root.Children.Add(_overviewText);

        var tabs = new TabControl { Margin = new Thickness(0, 2, 0, 0) };
        tabs.Items.Add(BuildJobsTab());
        tabs.Items.Add(BuildStructuresTab());
        tabs.Items.Add(BuildMiningTab());
        tabs.Items.Add(BuildWalletTab());
        _departments = new(_services, Core.Services.PilotReads.Resource.Divisions, () => _viewerCharacterId, () => _corpId)
        { DivisionNames = InitWalletDivisions };
        _corpContracts = new(_services, Core.Services.PilotReads.Resource.CorpContracts, () => _viewerCharacterId, () => _corpId);
        tabs.Items.Add(new TabItem { Header = "机库与钱包部门", Content = _departments });
        tabs.Items.Add(new TabItem { Header = "军团合同", Content = _corpContracts });
        _projects = new(_services, () => (_viewerCharacterId, _corpId,
            _viewerScopes.Contains(CorporationProjects.ProjectsScope), _viewerScopes.Contains(CorporationProjects.FreelanceScope)));
        tabs.Items.Add(new TabItem { Header = "军团项目", Content = _projects });
        tabs.Items.Add(BuildExtraTab());
        Grid.SetRow(tabs, 2);
        root.Children.Add(tabs);

        BusinessWorkspace.Band(root, topBar, _overviewText, _metrics);
        Content = root;

        InitWalletDivisions();
        WireEvents();
        SelectActive();
    }

    internal void SelectActive()
    {
        LoadCorpAndFuelOptions(_host.ActiveCharacterId);
    }

    public void RefreshData()
    {
        LoadCorpAndFuelOptions(_corpId.HasValue ? null : _host.ActiveCharacterId);
    }

    // ------------------------------------------------------------------
    // 界面构建
    // ------------------------------------------------------------------

    private UIElement BuildTopBar()
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };

        bar.Children.Add(MakeLabel("军团", new Thickness(0, 0, 4, 0)));
        bar.Children.Add(_corpCombo);

        bar.Children.Add(MakeLabel("读取角色", new Thickness(12, 0, 4, 0)));
        bar.Children.Add(_viewerCombo);

        _refreshCorpButton.Margin = new Thickness(12, 0, 0, 0);
        _refreshCorpButton.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        bar.Children.Add(_refreshCorpButton);

        _refreshCorpButton.ToolTip = "刷新工业任务、蓝图、库存和建筑。查看军团项目时也会刷新项目与自由职业。";

        return bar;
    }

    private TabItem BuildJobsTab()
    {
        var root = new Grid { Margin = new Thickness(6) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _jobsSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_jobsSummaryText, 0);
        root.Children.Add(_jobsSummaryText);

        var split = new Grid();
        split.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 120 });
        split.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        split.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 160 });

        // 上半区：设施汇总
        var topPanel = new Grid();
        topPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        topPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var facHeader = MakeLabel("设施汇总", new Thickness(0, 2, 0, 2));
        Grid.SetRow(facHeader, 0);
        topPanel.Children.Add(facHeader);

        AddTextColumn(_facilityGrid, "设施", nameof(FacilitySummaryVm.FacilityName), new DataGridLength(260), _leftCellStyle);
        AddTextColumn(_facilityGrid, "项目", nameof(FacilitySummaryVm.Jobs), new DataGridLength(65), _rightCellStyle, "N0");
        Meter(_facilityGrid, "任务占比", nameof(FacilitySummaryVm.Share));
        AddTextColumn(_facilityGrid, "总流程", nameof(FacilitySummaryVm.Runs), new DataGridLength(80), _rightCellStyle, "N0");
        AddTextColumn(_facilityGrid, "活动", nameof(FacilitySummaryVm.Activities), new DataGridLength(180), _leftCellStyle);
        AddTextColumn(_facilityGrid, "状态", nameof(FacilitySummaryVm.Statuses), new DataGridLength(1, DataGridLengthUnitType.Star), _leftCellStyle);

        Grid.SetRow(_facilityGrid, 1);
        topPanel.Children.Add(_facilityGrid);
        Grid.SetRow(topPanel, 0);
        split.Children.Add(topPanel);

        var splitter = MakeHorizontalSplitter();
        Grid.SetRow(splitter, 1);
        split.Children.Add(splitter);

        // 下半区：项目明细
        var bottomPanel = new Grid();
        bottomPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bottomPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var jobHeader = MakeLabel("项目明细", new Thickness(0, 2, 0, 2));
        Grid.SetRow(jobHeader, 0);
        bottomPanel.Children.Add(jobHeader);

        AddTextColumn(_jobGrid, "状态", nameof(CorpJobRowVm.StatusLabel), new DataGridLength(72), _centerCellStyle);
        AddTextColumn(_jobGrid, "活动", nameof(CorpJobRowVm.ActivityName), new DataGridLength(96), _leftCellStyle);
        AddTextColumn(_jobGrid, "产品", nameof(CorpJobRowVm.ProductName), new DataGridLength(175), _leftCellStyle);
        AddTextColumn(_jobGrid, "蓝图", nameof(CorpJobRowVm.BlueprintName), new DataGridLength(175), _leftCellStyle);
        AddTextColumn(_jobGrid, "流程", nameof(CorpJobRowVm.Runs), new DataGridLength(65), _rightCellStyle, "N0");
        AddTextColumn(_jobGrid, "设施", nameof(CorpJobRowVm.FacilityName), new DataGridLength(1, DataGridLengthUnitType.Star), _leftCellStyle);
        AddTextColumn(_jobGrid, "剩余", nameof(CorpJobRowVm.RemainingText), new DataGridLength(95), _rightCellStyle);
        AddTextColumn(_jobGrid, "完成时间", nameof(CorpJobRowVm.EndDateDisplay), new DataGridLength(125), _leftCellStyle);

        Grid.SetRow(_jobGrid, 1);
        bottomPanel.Children.Add(_jobGrid);
        Grid.SetRow(bottomPanel, 2);
        split.Children.Add(bottomPanel);

        Grid.SetRow(split, 1);
        root.Children.Add(split);

        return new TabItem { Header = "产线占用", Content = root };
    }

    private TabItem BuildStructuresTab()
    {
        var root = new Grid { Margin = new Thickness(6) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var fuelLabel = MakeLabel("燃料块", new Thickness(0, 0, 6, 0));
        DockPanel.SetDock(fuelLabel, Dock.Left);
        bar.Children.Add(fuelLabel);

        DockPanel.SetDock(_fuelCombo, Dock.Left);
        bar.Children.Add(_fuelCombo);

        _fuelSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        bar.Children.Add(_fuelSummaryText);

        Grid.SetRow(bar, 0);
        root.Children.Add(bar);

        AddTextColumn(_structureGrid, "建筑", nameof(StructureRowVm.Name), new DataGridLength(185), _leftCellStyle);
        AddTextColumn(_structureGrid, "类型", nameof(StructureRowVm.TypeName), new DataGridLength(130), _leftCellStyle);
        AddTextColumn(_structureGrid, "星系", nameof(StructureRowVm.SystemName), new DataGridLength(95), _leftCellStyle);
        AddTextColumn(_structureGrid, "状态", nameof(StructureRowVm.State), new DataGridLength(82), _centerCellStyle);
        AddTextColumn(_structureGrid, "燃料到期", nameof(StructureRowVm.FuelExpiresDisplay), new DataGridLength(125), _leftCellStyle);
        AddTextColumn(_structureGrid, "剩余", nameof(StructureRowVm.RemainingText), new DataGridLength(92), _rightCellStyle);
        AddTextColumn(_structureGrid, "在线服务", nameof(StructureRowVm.ServicesRatio), new DataGridLength(78), _centerCellStyle);
        Meter(_structureGrid, "服务在线率", nameof(StructureRowVm.OnlinePercent));
        AddTextColumn(_structureGrid, "燃料/天", nameof(StructureRowVm.FuelPerDayDisplay), new DataGridLength(90), _rightCellStyle);
        AddTextColumn(_structureGrid, "费用/天", nameof(StructureRowVm.CostPerDayDisplay), new DataGridLength(1, DataGridLengthUnitType.Star), _rightCellStyle);

        Grid.SetRow(_structureGrid, 1);
        root.Children.Add(_structureGrid);

        var detailGroup = new GroupBox
        {
            Header = "建筑详情",
            Margin = new Thickness(0, 6, 0, 0),
            Content = _structureDetailBox
        };
        Grid.SetRow(detailGroup, 2);
        root.Children.Add(detailGroup);

        return new TabItem { Header = "建筑燃料", Content = root };
    }

    private TabItem BuildMiningTab()
    {
        var root = new Grid { Margin = new Thickness(6) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
        DockPanel.SetDock(_miningRefreshButton, Dock.Right);
        bar.Children.Add(_miningRefreshButton);

        _miningSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        bar.Children.Add(_miningSummaryText);
        Grid.SetRow(bar, 0);
        root.Children.Add(bar);

        _miningScopeText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_miningScopeText, 1);
        root.Children.Add(_miningScopeText);

        var split = new Grid();
        split.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 120 });
        split.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        split.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 180 });

        // 上半区：提取周期
        var topPanel = new Grid();
        topPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        topPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var extHeader = MakeLabel("提取周期", new Thickness(0, 2, 0, 2));
        Grid.SetRow(extHeader, 0);
        topPanel.Children.Add(extHeader);

        AddTextColumn(_miningExtractionGrid, "建筑", nameof(MiningExtractionVm.StructureName), new DataGridLength(180), _leftCellStyle);
        AddTextColumn(_miningExtractionGrid, "卫星", nameof(MiningExtractionVm.MoonName), new DataGridLength(130), _leftCellStyle);
        AddTextColumn(_miningExtractionGrid, "提取开始", nameof(MiningExtractionVm.StartDisplay), new DataGridLength(125), _leftCellStyle);
        AddTextColumn(_miningExtractionGrid, "到达时间", nameof(MiningExtractionVm.ChunkDisplay), new DataGridLength(125), _leftCellStyle);
        AddTextColumn(_miningExtractionGrid, "自然衰减", nameof(MiningExtractionVm.DecayDisplay), new DataGridLength(125), _leftCellStyle);
        AddTextColumn(_miningExtractionGrid, "剩余", nameof(MiningExtractionVm.RemainingText), new DataGridLength(90), _rightCellStyle);
        AddTextColumn(_miningExtractionGrid, "块大小", nameof(MiningExtractionVm.ChunkSizeDisplay), new DataGridLength(1, DataGridLengthUnitType.Star), _rightCellStyle);

        Grid.SetRow(_miningExtractionGrid, 1);
        topPanel.Children.Add(_miningExtractionGrid);
        Grid.SetRow(topPanel, 0);
        split.Children.Add(topPanel);

        var splitter = MakeHorizontalSplitter();
        Grid.SetRow(splitter, 1);
        split.Children.Add(splitter);

        // 下半区：观察者 / 开采明细 + 详情框
        var bottomPanel = new Grid();
        bottomPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bottomPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        bottomPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var obsHeader = MakeLabel("观察者 / 开采明细", new Thickness(0, 2, 0, 2));
        Grid.SetRow(obsHeader, 0);
        bottomPanel.Children.Add(obsHeader);

        AddTextColumn(_miningObserverGrid, "观察者", nameof(MiningObserverVm.ObserverId), new DataGridLength(115), _leftCellStyle);
        AddTextColumn(_miningObserverGrid, "建筑", nameof(MiningObserverVm.StructureName), new DataGridLength(180), _leftCellStyle);
        AddTextColumn(_miningObserverGrid, "类型", nameof(MiningObserverVm.TypeLabel), new DataGridLength(85), _leftCellStyle);
        AddTextColumn(_miningObserverGrid, "最近更新", nameof(MiningObserverVm.LastUpdatedDisplay), new DataGridLength(125), _leftCellStyle);
        AddTextColumn(_miningObserverGrid, "明细行", nameof(MiningObserverVm.RowCount), new DataGridLength(72), _rightCellStyle, "N0");
        AddTextColumn(_miningObserverGrid, "开采数量", nameof(MiningObserverVm.QuantityDisplay), new DataGridLength(1, DataGridLengthUnitType.Star), _rightCellStyle);

        Grid.SetRow(_miningObserverGrid, 1);
        bottomPanel.Children.Add(_miningObserverGrid);

        _miningDetailBox.Margin = new Thickness(0, 4, 0, 0);
        Grid.SetRow(_miningDetailBox, 2);
        bottomPanel.Children.Add(_miningDetailBox);

        Grid.SetRow(bottomPanel, 2);
        split.Children.Add(bottomPanel);

        Grid.SetRow(split, 2);
        root.Children.Add(split);

        return new TabItem { Header = "月矿周期", Content = root };
    }

    private TabItem BuildWalletTab()
    {
        var root = new Grid { Margin = new Thickness(6) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // bar
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // scope
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 余额标题
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(112) }); // 余额表
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 日志标题
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 日志表
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 交易标题
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 交易表

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
        var divLabel = MakeLabel("钱包分区", new Thickness(0, 0, 6, 0));
        DockPanel.SetDock(divLabel, Dock.Left);
        bar.Children.Add(divLabel);

        DockPanel.SetDock(_walletDivisionCombo, Dock.Left);
        bar.Children.Add(_walletDivisionCombo);

        DockPanel.SetDock(_walletRefreshButton, Dock.Right);
        bar.Children.Add(_walletRefreshButton);

        _walletSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        bar.Children.Add(_walletSummaryText);
        Grid.SetRow(bar, 0);
        root.Children.Add(bar);

        _walletScopeText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_walletScopeText, 1);
        root.Children.Add(_walletScopeText);

        var balHeader = MakeLabel("余额", new Thickness(0, 4, 0, 2));
        Grid.SetRow(balHeader, 2);
        root.Children.Add(balHeader);

        AddTextColumn(_walletBalanceGrid, "分区", nameof(WalletBalanceVm.Division), new DataGridLength(190), _centerCellStyle);
        AddTextColumn(_walletBalanceGrid, "余额", nameof(WalletBalanceVm.BalanceDisplay), new DataGridLength(195), _rightCellStyle);
        Meter(_walletBalanceGrid, "正余额占比", nameof(WalletBalanceVm.Share));
        Grid.SetRow(_walletBalanceGrid, 3);
        root.Children.Add(_walletBalanceGrid);

        var jHeader = MakeLabel("日志", new Thickness(0, 6, 0, 2));
        Grid.SetRow(jHeader, 4);
        root.Children.Add(jHeader);

        AddTextColumn(_walletJournalGrid, "时间", nameof(WalletJournalVm.DateDisplay), new DataGridLength(125), _leftCellStyle);
        AddTextColumn(_walletJournalGrid, "类型", nameof(WalletJournalVm.RefType), new DataGridLength(135), _leftCellStyle);
        AddTextColumn(_walletJournalGrid, "金额", nameof(WalletJournalVm.AmountDisplay), new DataGridLength(120), _rightCellStyle);
        AddTextColumn(_walletJournalGrid, "余额", nameof(WalletJournalVm.BalanceDisplay), new DataGridLength(125), _rightCellStyle);
        AddTextColumn(_walletJournalGrid, "说明", nameof(WalletJournalVm.Description), new DataGridLength(1, DataGridLengthUnitType.Star), _leftCellStyle);
        Grid.SetRow(_walletJournalGrid, 5);
        root.Children.Add(_walletJournalGrid);

        var tHeader = MakeLabel("交易", new Thickness(0, 6, 0, 2));
        Grid.SetRow(tHeader, 6);
        root.Children.Add(tHeader);

        AddTextColumn(_walletTransactionGrid, "时间", nameof(WalletTransactionVm.DateDisplay), new DataGridLength(125), _leftCellStyle);
        AddTextColumn(_walletTransactionGrid, "物品", nameof(WalletTransactionVm.TypeName), new DataGridLength(190), _leftCellStyle);
        AddTextColumn(_walletTransactionGrid, "数量", nameof(WalletTransactionVm.QuantityDisplay), new DataGridLength(80), _rightCellStyle);
        AddTextColumn(_walletTransactionGrid, "买/卖", nameof(WalletTransactionVm.Side), new DataGridLength(60), _centerCellStyle);
        AddTextColumn(_walletTransactionGrid, "单价", nameof(WalletTransactionVm.UnitPriceDisplay), new DataGridLength(105), _rightCellStyle);
        AddTextColumn(_walletTransactionGrid, "总额", nameof(WalletTransactionVm.TotalDisplay), new DataGridLength(1, DataGridLengthUnitType.Star), _rightCellStyle);
        Grid.SetRow(_walletTransactionGrid, 7);
        root.Children.Add(_walletTransactionGrid);

        return new TabItem { Header = "军团钱包", Content = root };
    }

    private TabItem BuildExtraTab()
    {
        var panel = new StackPanel { Margin = new Thickness(14) };

        var desc = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 22,
            Text =
                "选择「个人 + 军团」或「个人 + 军团 + 角色中心」可读取月矿、军团钱包、合同、军团项目和自由职业。更换档位后请重新登录。\n\n" +
                "月矿页会读取提取周期、观察者及各观察者的开采明细；钱包页会读取分区余额、指定分区的日志和交易。" +
                "军团职位/角色权限仍然有效，缺少军职或只读权限时会提示。"
        };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        panel.Children.Add(desc);

        _extraStateText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        panel.Children.Add(_extraStateText);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var copyBtn = new Button { Content = "复制所需 scope 列表" };
        copyBtn.Click += OnCopyExtraScopesClick;
        btnRow.Children.Add(copyBtn);

        _copyFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "PositiveBrush");
        btnRow.Children.Add(_copyFeedbackText);
        panel.Children.Add(btnRow);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = panel
        };

        return new TabItem { Header = "扩展授权", Content = scroll };
    }

    private void InitWalletDivisions(Core.Services.PilotReads.Divisions? names = null)
    {
        var selected=names==null?0:Math.Max(0,_walletDivisionCombo.SelectedIndex);
        _walletDivisionCombo.Items.Clear();
        for (var i = 1; i <= 7; i++)
            _walletDivisionCombo.Items.Add(new DivisionOption(i, names?.WalletName(i)??(i==1?"主账户":null)));
        _walletDivisionCombo.SelectedIndex = selected;
        if(names!=null)LoadWallet();
    }

    private async Task ReadDivisionNames(long corpId,long pilot)
    {
        if(IsLoaded && _corpId==corpId && _viewerCharacterId==pilot &&
           _viewerScopes.Contains(Core.Services.PilotReads.Required(Core.Services.PilotReads.Resource.Divisions)))
            await _departments.ReadDivisions();
    }

    private void WireEvents()
    {
        _corpCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            if (_corpCombo.SelectedItem is CorpOption opt && opt.CorporationId > 0)
                SelectCorp(opt.CorporationId);
        };

        _viewerCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            OnViewerSelected();
        };

        _refreshCorpButton.Click += OnRefreshCorpDataClick;

        _fuelCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            LoadStructures();
        };

        _structureGrid.SelectionChanged += (_, _) => ShowStructureDetail();
        _miningObserverGrid.SelectionChanged += (_, _) => ShowMiningDetail();
        _miningRefreshButton.Click += OnRefreshMiningClick;

        _walletDivisionCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            LoadWalletDivision();
        };
        _walletRefreshButton.Click += OnRefreshWalletClick;
    }

    // ------------------------------------------------------------------
    // 初始化与选择逻辑
    // ------------------------------------------------------------------

    private void LoadCorpAndFuelOptions(long? pilot=null)
    {
        _loading = true;
        try
        {
            var prevCorpId = _corpId;
            var prevViewerId = pilot??_viewerCharacterId;
            var prevFuelId = (_fuelCombo.SelectedItem as FuelOption)?.TypeId;

            BuildCorpOptions();
            if (pilot.HasValue || prevViewerId.HasValue)
                prevCorpId = _corpOptions.FirstOrDefault(x => x.Viewers.Any(v => v.CharacterId == prevViewerId))?.CorporationId;
            BuildFuelOptions(prevFuelId);

            _corpCombo.Items.Clear();
            if (_corpOptions.Count == 0 || (prevViewerId.HasValue && !prevCorpId.HasValue))
            {
                if (_corpOptions.Count == 0)
                {
                    _corpCombo.Items.Add(new CorpOption(0, "（未加入军团）", []));
                    _corpCombo.SelectedIndex = 0;
                }
                foreach (var option in _corpOptions) _corpCombo.Items.Add(option);
                _corpId = null;
                _viewerCharacterId = null;
                _viewerScopes.Clear();
                _viewerCombo.Items.Clear();
                _overviewText.Visibility = Visibility.Visible;
                _overviewText.Text = "当前角色无可用军团。请刷新角色资料或手动选择军团。";
                ClearAllViews();
                InitWalletDivisions();
                _departments.EnsurePilot();
                _corpContracts.EnsurePilot();
                _projects.EnsurePilot();
                UpdateScopeHints();
                return;
            }

            foreach (var opt in _corpOptions)
                _corpCombo.Items.Add(opt);

            var targetCorpId = prevCorpId.HasValue && _corpById.ContainsKey(prevCorpId.Value)
                ? prevCorpId.Value
                : _corpOptions[0].CorporationId;

            var targetCorpOpt = _corpById[targetCorpId];
            _corpCombo.SelectedItem = targetCorpOpt;
            _loading = false;
            SelectCorp(targetCorpId, prevViewerId);
        }
        catch (Exception ex)
        {
            _metrics.Children.Clear();
            _overviewText.Visibility = Visibility.Visible;
            _overviewText.Text = $"读取军团/燃料列表失败：{ex.Message}";
        }
        finally
        {
            _loading = false;
        }
    }

    private void BuildCorpOptions()
    {
        var chars = _services.Characters.ListCharacters();
        var tokensById = _services.Db.ListPilots(signedInOnly:true)
            .ToDictionary(t => t.CharacterId, t => t);

        var grouped = new Dictionary<long, (string CorpName, List<ViewerOption> Viewers)>();
        foreach (var ch in chars)
        {
            if (ch.CorporationId <= 0) continue;
            if (!grouped.TryGetValue(ch.CorporationId, out var entry))
            {
                var cname = string.IsNullOrWhiteSpace(ch.CorporationName) ? $"军团 {ch.CorporationId}" : ch.CorporationName;
                entry = (cname, []);
                grouped[ch.CorporationId] = entry;
            }

            var scopes = tokensById.TryGetValue(ch.CharacterId, out var tok)
                ? ParseScopes(tok.Scopes)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var displayName = string.IsNullOrWhiteSpace(ch.Name) ? ch.CharacterId.ToString(CultureInfo.InvariantCulture) : ch.Name;
            var hint = tok.CharacterId <= 0 ? "未登录" : scopes.Contains("esi-characters.read_corporation_roles.v1")
                ? CorporationRead.RoleHint(ch.RolesJson) : "";
            entry.Viewers.Add(new ViewerOption(ch.CharacterId, displayName, scopes, hint));
        }

        _corpOptions = grouped
            .Select(kv => new CorpOption(
                kv.Key,
                kv.Value.CorpName,
                kv.Value.Viewers.OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToList()))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _corpById = _corpOptions.ToDictionary(c => c.CorporationId, c => c);
    }

    private void BuildFuelOptions(int? previousTypeId)
    {
        var ids = FuelBlockDefinitions.Select(d => d.TypeId).ToList();
        var names = LoadTypeNames(ids);
        var prices = LoadReferencePrices(ids);

        _fuelOptions = FuelBlockDefinitions
            .Select(d =>
            {
                var name = names.TryGetValue(d.TypeId, out var sdeName) && !string.IsNullOrWhiteSpace(sdeName)
                    ? sdeName
                    : d.FallbackName;
                var price = prices.TryGetValue(d.TypeId, out var p) ? p : 0;
                return new FuelOption(d.TypeId, name, price);
            })
            .OrderBy(f => f.Price <= 0 ? 1 : 0)
            .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _fuelCombo.Items.Clear();
        foreach (var opt in _fuelOptions)
            _fuelCombo.Items.Add(opt);

        var targetId = previousTypeId ?? DefaultFuelBlockTypeId;
        var selected = _fuelOptions.FirstOrDefault(f => f.TypeId == targetId) ?? _fuelOptions.FirstOrDefault();
        if (selected is not null)
            _fuelCombo.SelectedItem = selected;
    }

    private void SelectCorp(long corpId, long? preferredViewerId = null)
    {
        if (!_corpById.TryGetValue(corpId, out var entry))
            return;

        if (_corpId != corpId) InitWalletDivisions();
        _corpId = corpId;
        _loading = true;
        try
        {
            _viewerCombo.Items.Clear();
            foreach (var v in entry.Viewers)
                _viewerCombo.Items.Add(v);

            ViewerOption? chosen = null;
            if (preferredViewerId.HasValue)
                chosen = entry.Viewers.FirstOrDefault(v => v.CharacterId == preferredViewerId.Value);
            chosen ??= entry.Viewers.OrderByDescending(v => CorporationRead.All.Count(r => v.Scopes.Contains(r.Scope)))
                .ThenByDescending(v => v.RoleHint == "总监").FirstOrDefault();
            if (chosen is not null)
                _viewerCombo.SelectedItem = chosen;
        }
        finally
        {
            _loading = false;
        }

        OnViewerSelected();
        LoadOverview();
        LoadJobs();
        LoadStructures();
        LoadMining();
        LoadWallet();
    }

    private void OnViewerSelected()
    {
        var previousViewer = _viewerCharacterId;
        if (_viewerCombo.SelectedItem is ViewerOption v)
        {
            _viewerCharacterId = v.CharacterId;
            _viewerScopes = v.Scopes;
            _viewerCombo.ToolTip = v + "\n职位来自上次同步，以军团当前权限为准。";
        }
        else
        {
            _viewerCharacterId = null;
            _viewerScopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        if(previousViewer != _viewerCharacterId)
        {
            InitWalletDivisions();
            LoadWallet();
        }
        _departments.EnsurePilot();
        _corpContracts.EnsurePilot();
        _projects.EnsurePilot();
        UpdateScopeHints();
    }

    private void UpdateScopeHints()
    {
        var haveMining = _viewerScopes.Contains(MiningScope);
        var haveWallet = _viewerScopes.Contains(WalletScope);

        _miningScopeText.Text = $"月矿 scope：{(haveMining ? "已授权" : "未授权（需要扩展档位并重新登录）")}";
        _walletScopeText.Text = $"钱包 scope：{(haveWallet ? "已授权" : "未授权（需要扩展档位并重新登录）")}";

        if (!haveMining && !haveWallet)
        {
            _extraStateText.Text =
                "当前读取角色没有月矿/军团钱包扩展 scope。请在设置里选择含军团的档位重新登录。";
        }
        else if (haveMining && haveWallet)
        {
            _extraStateText.Text = "月矿和钱包已授权。月矿需要空间站管理员，钱包需要会计或初级会计。";
        }
        else
        {
            _extraStateText.Text =
                $"当前读取角色只有部分扩展 scope：月矿={(haveMining ? "有" : "无")}，钱包={(haveWallet ? "有" : "无")}。";
        }
        _extraStateText.Text += $"\n军团项目 {(_viewerScopes.Contains(CorporationProjects.ProjectsScope) ? "已授权" : "未授权")} · 自由职业 {(_viewerScopes.Contains(CorporationProjects.FreelanceScope) ? "已授权" : "未授权")}";
    }

    private void ClearAllViews()
    {
        _metrics.Children.Clear();
        _jobsSummaryText.Text = "";
        _facilityGrid.ItemsSource = null;
        _jobGrid.ItemsSource = null;

        _fuelSummaryText.Text = "";
        _structureGrid.ItemsSource = null;
        _structureById.Clear();
        _structureDetailBox.Text = "";

        _miningSummaryText.Text = "";
        _miningExtractionGrid.ItemsSource = null;
        _miningObserverGrid.ItemsSource = null;
        _miningDetailBox.Text = "";

        _walletSummaryText.Text = "";
        _walletBalanceGrid.ItemsSource = null;
        _walletJournalGrid.ItemsSource = null;
        _walletTransactionGrid.ItemsSource = null;
    }

    // ------------------------------------------------------------------
    // 数据加载与渲染
    // ------------------------------------------------------------------

    private void LoadOverview()
    {
        if (!_corpId.HasValue)
        {
            _overviewText.Text = "";
            return;
        }

        var cid = _corpId.Value;
        var corpName = _corpById.TryGetValue(cid, out var c) ? c.Name : cid.ToString(CultureInfo.InvariantCulture);
        _metrics.Children.Clear();
        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT count(*) FROM industry_jobs WHERE owner_type='corporation' AND owner_id=$id),
                   (SELECT count(*) FROM blueprints WHERE owner_type='corporation' AND owner_id=$id),
                   (SELECT count(*) FROM assets WHERE owner_type='corporation' AND owner_id=$id),
                   (SELECT count(*) FROM corp_structures WHERE corporation_id=$id)
            """;
        cmd.Parameters.AddWithValue("$id",cid);
        using var counts = cmd.ExecuteReader();
        counts.Read();
        var times = _services.Characters.SnapshotTimes();
        _overviewText.Visibility = Visibility.Collapsed;
        void Metric(string label, string module)
        {
            var count = counts.GetInt64(_metrics.Children.Count);
            var stamped = times.TryGetValue((cid,"corp."+module),out var ts);
            var value = stamped || count>0 || module=="structures" ? count.ToString("N0") : "—";
            var panel = new StackPanel();
            panel.Children.Add(PilotHubView.Text(label,12,"TextMutedBrush"));
            panel.Children.Add(PilotHubView.Text(value,17));
            var card = PilotHubView.Card(panel);
            card.ToolTip = $"{corpName} · {label} · " + (stamped ? FormatTimestamp(ts) : value=="—" ? "未同步" : "本地记录，时间未知");
            _metrics.Children.Add(card);
        }
        Metric("工业任务","jobs");
        Metric("蓝图","blueprints");
        Metric("库存条目","assets");
        Metric("建筑记录","structures");
    }

    private static void Meter(DataGrid grid,string label,string path)
    {
        var bar = new FrameworkElementFactory(typeof(ProgressBar));
        bar.SetValue(HeightProperty,6d);
        bar.SetValue(MarginProperty,new Thickness(9,0,9,0));
        bar.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
        bar.SetResourceReference(ProgressBar.ForegroundProperty,"ProgressBrush");
        bar.SetBinding(ProgressBar.ValueProperty,new Binding(path){Mode=BindingMode.OneWay});
        grid.Columns.Add(new DataGridTemplateColumn { Header=label, Width=new(124), SortMemberPath=path, CellTemplate=new(){VisualTree=bar} });
    }

    private void LoadJobs()
    {
        if (!_corpId.HasValue)
        {
            _jobsSummaryText.Text = "";
            _facilityGrid.ItemsSource = null;
            _jobGrid.ItemsSource = null;
            return;
        }

        var raw = _services.Characters.GetIndustryJobs(_corpId.Value, "corporation");
        var typeIds = new HashSet<int>();
        var locIds = new HashSet<long>();
        foreach (var j in raw)
        {
            if (j.BlueprintTypeId > 0) typeIds.Add(j.BlueprintTypeId);
            if (j.ProductTypeId.HasValue && j.ProductTypeId.Value > 0) typeIds.Add(j.ProductTypeId.Value);
            if (j.FacilityId > 0) locIds.Add(j.FacilityId);
            if (j.StationId > 0) locIds.Add(j.StationId);
        }

        var typeNames = LoadTypeNames(typeIds);
        var locNames = ResolveLocationNames(locIds);
        var now = DateTimeOffset.UtcNow;

        var jobRows = new List<CorpJobRowVm>(raw.Count);
        foreach (var j in raw)
        {
            var endUtc = ParseIsoUtc(j.EndDate);
            var remainingSec = endUtc.HasValue ? (endUtc.Value - now).TotalSeconds : (double?)null;
            var remainingText = remainingSec.HasValue
                ? (remainingSec.Value > 0 ? FormatDuration(remainingSec.Value) : "已到时间")
                : "-";

            var facId = j.FacilityId > 0 ? j.FacilityId : j.StationId;
            string facName;
            if (j.FacilityId > 0 && locNames.TryGetValue(j.FacilityId, out var fn1) && !string.IsNullOrWhiteSpace(fn1))
                facName = fn1;
            else if (j.StationId > 0 && locNames.TryGetValue(j.StationId, out var fn2) && !string.IsNullOrWhiteSpace(fn2))
                facName = fn2;
            else
                facName = $"建筑 {facId}（未解析）";

            var bpName = typeNames.TryGetValue(j.BlueprintTypeId, out var bn) ? bn : "";
            var prodName = j.ProductTypeId.HasValue && typeNames.TryGetValue(j.ProductTypeId.Value, out var pn) ? pn : "";
            var statusLabel = GetJobStatusLabel(j.Status);
            var activityName = GetActivityLabel(j.ActivityId);

            jobRows.Add(new CorpJobRowVm(
                facId,
                statusLabel,
                activityName,
                prodName,
                bpName,
                j.Runs,
                facName,
                remainingText,
                FormatWhen(endUtc),
                j.EndDate));
        }

        jobRows.Sort((a, b) => string.CompareOrdinal(a.EndDateRaw, b.EndDateRaw));

        // 设施汇总（1:1 复刻 app/dealer/corp.py facility_summary）
        var facGroups = new Dictionary<string, (string Name, int Jobs, int Runs, Dictionary<string, int> Acts, Dictionary<string, int> Sts)>(StringComparer.Ordinal);
        foreach (var jr in jobRows)
        {
            var key = jr.FacilityId > 0 ? jr.FacilityId.ToString(CultureInfo.InvariantCulture) : jr.FacilityName;
            if (!facGroups.TryGetValue(key, out var g))
            {
                g = (string.IsNullOrWhiteSpace(jr.FacilityName) ? "未知设施" : jr.FacilityName, 0, 0,
                    new Dictionary<string, int>(StringComparer.Ordinal),
                    new Dictionary<string, int>(StringComparer.Ordinal));
            }

            g.Jobs += 1;
            g.Runs += jr.Runs;
            var actKey = string.IsNullOrWhiteSpace(jr.ActivityName) ? "未知" : jr.ActivityName;
            var stKey = string.IsNullOrWhiteSpace(jr.StatusLabel) ? "未知" : jr.StatusLabel;
            g.Acts[actKey] = g.Acts.TryGetValue(actKey, out var ac) ? ac + 1 : 1;
            g.Sts[stKey] = g.Sts.TryGetValue(stKey, out var sc) ? sc + 1 : 1;
            facGroups[key] = g;
        }

        var summaryRows = facGroups.Values
            .Select(g => new FacilitySummaryVm(
                g.Name,
                g.Jobs,
                g.Jobs * 100d / Math.Max(jobRows.Count,1),
                g.Runs,
                string.Join("、", g.Acts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}×{kv.Value}")),
                string.Join("、", g.Sts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}×{kv.Value}"))))
            .OrderByDescending(r => r.Jobs)
            .ThenByDescending(r => r.Runs)
            .ThenBy(r => r.FacilityName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _facilityGrid.ItemsSource = summaryRows;
        _jobGrid.ItemsSource = jobRows;

        var totalRuns = jobRows.Sum(j => j.Runs);
        var statusCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var j in jobRows)
        {
            var st = string.IsNullOrWhiteSpace(j.StatusLabel) ? "未知" : j.StatusLabel;
            statusCounts[st] = statusCounts.TryGetValue(st, out var c) ? c + 1 : 1;
        }
        var statusText = statusCounts.Count == 0
            ? "无项目"
            : string.Join("、", statusCounts.Select(kv => $"{kv.Key}×{kv.Value}"));

        _jobsSummaryText.Text = $"项目 {jobRows.Count} 个 ｜ 设施 {summaryRows.Count} 个 ｜ 总流程 {totalRuns} ｜ {statusText}";
    }

    private void LoadStructures()
    {
        if (!_corpId.HasValue)
        {
            _fuelSummaryText.Text = "";
            _structureGrid.ItemsSource = null;
            _structureById.Clear();
            _structureDetailBox.Text = "";
            return;
        }

        var fuelOpt = _fuelCombo.SelectedItem as FuelOption;
        var fuelName = fuelOpt?.Name ?? "氮燃料块";
        var fuelPrice = fuelOpt?.Price ?? 0;

        var raw = _services.ExtendedStore.ListCorpStructures(_corpId.Value);
        var typeIds = new HashSet<int>();
        var sysIds = new HashSet<int>();
        var parsedServicesMap = new Dictionary<long, List<StructureServiceItem>>();

        foreach (var s in raw)
        {
            if (s.TypeId > 0) typeIds.Add(s.TypeId);
            if (s.SystemId > 0) sysIds.Add(s.SystemId);
            var svcs = ParseStructureServices(s.ServicesJson);
            parsedServicesMap[s.StructureId] = svcs;
            foreach (var svc in svcs)
            {
                if (svc.ModuleTypeId > 0) typeIds.Add(svc.ModuleTypeId);
            }
        }

        var typeNames = LoadTypeNames(typeIds);
        var sysNames = LoadSystemNames(sysIds);
        var now = DateTimeOffset.UtcNow;

        var rows = new List<StructureRowVm>(raw.Count);
        foreach (var s in raw)
        {
            var svcs = parsedServicesMap[s.StructureId]
                .Select(svc => svc with
                {
                    Name = !string.IsNullOrWhiteSpace(svc.Name)
                        ? svc.Name
                        : (svc.ModuleTypeId > 0 && typeNames.TryGetValue(svc.ModuleTypeId, out var sn) ? sn : "未知服务")
                })
                .ToList();

            var onlineCount = svcs.Count(svc => string.Equals(svc.State, "online", StringComparison.OrdinalIgnoreCase));
            var expiresUtc = ParseIsoUtc(s.FuelExpires);
            var remainingSec = expiresUtc.HasValue ? (expiresUtc.Value - now).TotalSeconds : (double?)null;
            var remainingText = remainingSec.HasValue
                ? (remainingSec.Value > 0 ? FormatDuration(remainingSec.Value) : "已到期")
                : "-";

            // 注：当前 C# 精简库未导入 SDE Dogma 能耗属性 2109/2339，因此燃料消耗暂无法按 SDE 精确计算，显式标注避免假数字。
            const double fuelPerDay = 0;
            const double costPerDay = 0;

            var name = string.IsNullOrWhiteSpace(s.Name) ? $"建筑 {s.StructureId}" : s.Name;
            var typeName = typeNames.TryGetValue(s.TypeId, out var tn) ? tn : "";
            var sysName = sysNames.TryGetValue(s.SystemId, out var sy) ? sy : "";

            rows.Add(new StructureRowVm(
                s.StructureId,
                name,
                typeName,
                sysName,
                s.State,
                FormatWhen(expiresUtc),
                remainingSec,
                remainingText,
                onlineCount,
                svcs.Count,
                $"{onlineCount}/{svcs.Count}",
                fuelPerDay,
                FormatCompact(fuelPerDay),
                costPerDay,
                FormatCompact(costPerDay),
                fuelName,
                fuelPrice,
                svcs));
        }

        rows = rows
            .OrderBy(r => r.RemainingSeconds.HasValue ? 0 : 1)
            .ThenBy(r => r.RemainingSeconds ?? 0)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _structureById = rows.ToDictionary(r => r.StructureId, r => r);
        _structureGrid.ItemsSource = rows;

        var totalFuel = rows.Sum(r => r.FuelPerDay);
        var totalCost = rows.Sum(r => r.CostPerDay);
        _fuelSummaryText.Text =
            $"{fuelName} ｜ 建筑 {rows.Count} ｜ 合计燃料 {FormatCompact(totalFuel)}/天 ｜ 估算费用 {FormatCompact(totalCost)}/天";

        if (rows.Count > 0)
        {
            _structureGrid.SelectedIndex = 0;
            ShowStructureDetail();
        }
        else
        {
            _structureDetailBox.Text = "当前军团没有缓存的建筑数据。点击“刷新军团数据”读取军团建筑。";
        }
    }

    private void ShowStructureDetail()
    {
        if (_structureGrid.SelectedItem is not StructureRowVm row)
            return;

        var lines = new List<string>
        {
            $"{row.Name} ｜ {(string.IsNullOrWhiteSpace(row.TypeName) ? "-" : row.TypeName)} ｜ {(string.IsNullOrWhiteSpace(row.SystemName) ? "-" : row.SystemName)} ｜ 状态：{(string.IsNullOrWhiteSpace(row.State) ? "-" : row.State)}",
            $"燃料到期：{row.FuelExpiresDisplay} ｜ 剩余：{row.RemainingText}",
            $"在线服务：{row.OnlineServiceCount}/{row.ServiceCount} ｜ 燃料：{row.FuelPerDayDisplay}/天 ｜ 费用：{row.CostPerDayDisplay}/天（{row.FuelTypeName}）"
        };

        if (row.FuelUnitPrice > 0)
            lines.Add($"当前所选燃料参考单价：{FormatIsk(row.FuelUnitPrice)} ISK/块");

        lines.Add("提示：当前本地库未导入 SDE 服务能耗属性（2109/2339），燃料/天与费用/天暂显示为 0.00，实际到期时间以 ESI 字段为准。");

        if (row.Services.Count > 0)
        {
            lines.Add("服务装备：");
            foreach (var svc in row.Services)
            {
                lines.Add($"  • {(string.IsNullOrWhiteSpace(svc.Name) ? "未知服务" : svc.Name)} ｜ {(string.IsNullOrWhiteSpace(svc.State) ? "未知" : svc.State)}");
            }
        }
        else
        {
            lines.Add("没有记录到服务装备。");
        }

        _structureDetailBox.Text = string.Join(Environment.NewLine, lines);
    }

    private void LoadMining()
    {
        if (!_corpId.HasValue)
        {
            _miningSummaryText.Text = "";
            _miningExtractionGrid.ItemsSource = null;
            _miningObserverGrid.ItemsSource = null;
            _miningDetailBox.Text = "";
            return;
        }

        var corpId = _corpId.Value;
        var dbExtractions = _services.ExtendedStore.ListCorpMiningExtractions(corpId);
        _miningCache.TryGetValue(corpId, out var session);

        var structIds = new HashSet<long>();
        var moonIds = new HashSet<int>();
        foreach (var e in dbExtractions)
        {
            if (e.StructureId > 0) structIds.Add(e.StructureId);
            if (e.MoonId > 0 && e.MoonId <= int.MaxValue) moonIds.Add((int)e.MoonId);
        }
        if (session is not null)
        {
            foreach (var o in session.Observers)
            {
                if (o.ObserverId > 0) structIds.Add(o.ObserverId);
            }
        }

        var locNames = ResolveLocationNames(structIds);
        var moonNames = LoadTypeNames(moonIds);
        var now = DateTimeOffset.UtcNow;

        var extractionRows = dbExtractions
            .OrderBy(e => e.ChunkArrivalTime, StringComparer.Ordinal)
            .Select(e =>
            {
                var chunkUtc = ParseIsoUtc(e.ChunkArrivalTime);
                var remSec = chunkUtc.HasValue ? (chunkUtc.Value - now).TotalSeconds : (double?)null;
                var remText = remSec.HasValue
                    ? (remSec.Value > 0 ? FormatDuration(remSec.Value) : "已到达")
                    : "-";
                var sName = locNames.TryGetValue(e.StructureId, out var sn) && !string.IsNullOrWhiteSpace(sn)
                    ? sn
                    : (e.StructureId > 0 ? $"建筑 {e.StructureId}" : "-");
                var mName = e.MoonId > 0 && e.MoonId <= int.MaxValue && moonNames.TryGetValue((int)e.MoonId, out var mn) && !string.IsNullOrWhiteSpace(mn)
                    ? mn
                    : (e.MoonId > 0 ? $"卫星 {e.MoonId}" : "-");
                double? chunkSize = null;
                if (session is not null && session.ChunkSizes.TryGetValue((e.StructureId, e.ChunkArrivalTime), out var cs))
                    chunkSize = cs;

                return new MiningExtractionVm(
                    sName,
                    mName,
                    FormatWhen(ParseIsoUtc(e.ExtractionStartTime)),
                    FormatWhen(chunkUtc),
                    FormatWhen(ParseIsoUtc(e.NaturalDecayTime)),
                    remText,
                    chunkSize.HasValue ? FormatIsk(chunkSize.Value, 0) : "-");
            })
            .ToList();

        var observerRows = new List<MiningObserverVm>();
        if (session is not null)
        {
            foreach (var o in session.Observers.OrderBy(x => x.ObserverId))
            {
                var ledgerRows = session.Ledger.TryGetValue(o.ObserverId, out var lr) ? lr : [];
                var qty = ledgerRows.Sum(r => r.Quantity);
                var sName = locNames.TryGetValue(o.ObserverId, out var sn) && !string.IsNullOrWhiteSpace(sn)
                    ? sn
                    : (o.ObserverId > 0 ? $"建筑 {o.ObserverId}" : "-");
                var typeLabel = string.Equals(o.ObserverType, "structure", StringComparison.OrdinalIgnoreCase)
                    ? "建筑"
                    : (string.IsNullOrWhiteSpace(o.ObserverType) ? "-" : o.ObserverType);

                observerRows.Add(new MiningObserverVm(
                    o.ObserverId,
                    sName,
                    typeLabel,
                    FormatWhen(ParseIsoUtc(o.LastUpdated)),
                    ledgerRows.Count,
                    FormatIsk(qty, 0)));
            }
        }

        _miningExtractionGrid.ItemsSource = extractionRows;
        _miningObserverGrid.ItemsSource = observerRows;

        var fetchedTs = session is not null ? FormatTimestamp(session.FetchedAtUnix) : "-";
        var errCount = session?.Errors.Count ?? 0;
        _miningSummaryText.Text =
            $"提取周期 {extractionRows.Count} ｜ 观察者 {observerRows.Count} ｜ 更新 {fetchedTs} ｜ 读取错误 {errCount}";

        if (observerRows.Count > 0)
        {
            _miningObserverGrid.SelectedIndex = 0;
            ShowMiningDetail();
        }
        else
        {
            _miningDetailBox.Text = "当前军团没有缓存的月矿观察者。请选择扩展授权角色后点击“刷新月矿”。";
        }
    }

    private void ShowMiningDetail()
    {
        if (!_corpId.HasValue || _miningObserverGrid.SelectedItem is not MiningObserverVm obs)
            return;

        if (!_miningCache.TryGetValue(_corpId.Value, out var session))
            return;

        var ledger = session.Ledger.TryGetValue(obs.ObserverId, out var lr) ? lr : [];
        session.Errors.TryGetValue(obs.ObserverId, out var err);

        var charNames = _services.Characters.ListCharacters()
            .ToDictionary(c => c.CharacterId, c => c.Name);
        var typeIds = ledger.Where(r => r.TypeId > 0).Select(r => r.TypeId).Distinct().ToList();
        var typeNames = LoadTypeNames(typeIds);

        var sums = new Dictionary<(long CharId, int TypeId), long>();
        foreach (var row in ledger)
        {
            var key = (row.CharacterId, row.TypeId);
            sums[key] = sums.TryGetValue(key, out var cur) ? cur + row.Quantity : row.Quantity;
        }

        var lines = new List<string>
        {
            $"观察者 {obs.ObserverId} ｜ 明细 {ledger.Count} 行 ｜ 合计 {FormatIsk(sums.Values.Sum(), 0)}"
        };
        if (!string.IsNullOrWhiteSpace(err))
            lines.Add($"明细读取失败：{err}");
        if (sums.Count == 0)
            lines.Add("没有这条观察者的开采明细。");

        foreach (var ((charId, typeId), quantity) in sums.OrderByDescending(kv => kv.Value))
        {
            var cName = charNames.TryGetValue(charId, out var cn) && !string.IsNullOrWhiteSpace(cn) ? cn : $"角色 {charId}";
            var tName = typeNames.TryGetValue(typeId, out var tn) && !string.IsNullOrWhiteSpace(tn) ? tn : $"物品 {typeId}";
            lines.Add($"  • {cName} ｜ {tName} ｜ {FormatIsk(quantity, 0)}");
        }

        _miningDetailBox.Text = string.Join(Environment.NewLine, lines);
    }

    private void LoadWallet()
    {
        if (!_corpId.HasValue)
        {
            _walletSummaryText.Text = "";
            _walletBalanceGrid.ItemsSource = null;
            _walletJournalGrid.ItemsSource = null;
            _walletTransactionGrid.ItemsSource = null;
            return;
        }

        var snapshot = _services.ExtendedStore.ListCorpWalletBalances(_corpId.Value);
        var total = snapshot.Sum(b=>Math.Max(b.Balance,0));
        var balances = snapshot
            .OrderBy(b => b.Division)
            .Select(b => new WalletBalanceVm(b.Division is >=1 and <=7
                ? _walletDivisionCombo.Items[b.Division-1].ToString()! : b.Division.ToString(), b.Balance, FormatIsk(b.Balance),
                total>0 ? Math.Max(b.Balance,0) * 100d / total : 0))
            .ToList();
        _walletBalanceGrid.ItemsSource = balances;

        LoadWalletDivision();
    }

    private void LoadWalletDivision()
    {
        if (!_corpId.HasValue)
            return;

        var corpId = _corpId.Value;
        var division = Math.Clamp((_walletDivisionCombo.SelectedItem as DivisionOption)?.Division ?? 1, 1, 7);
        var balances = _services.ExtendedStore.ListCorpWalletBalances(corpId);
        var total = balances.Sum(b => b.Balance);

        _walletCache.TryGetValue((corpId, division), out var cache);
        var journal = cache?.Journal ?? [];
        var transactions = cache?.Transactions ?? [];

        var typeIds = transactions.Where(t => t.TypeId > 0).Select(t => t.TypeId).Distinct().ToList();
        var typeNames = LoadTypeNames(typeIds);

        var journalRows = journal.Select(j => new WalletJournalVm(
            FormatWhen(ParseIsoUtc(j.Date)),
            j.RefType ?? "",
            FormatIsk(j.Amount),
            FormatIsk(j.Balance),
            Truncate(j.Description ?? "", 80))).ToList();

        var txRows = transactions.Select(t => new WalletTransactionVm(
            FormatWhen(ParseIsoUtc(t.Date)),
            typeNames.TryGetValue(t.TypeId, out var tn) && !string.IsNullOrWhiteSpace(tn) ? tn : $"物品 {t.TypeId}",
            FormatIsk(t.Quantity, 0),
            t.IsBuy ? "买入" : "卖出",
            FormatIsk(t.UnitPrice),
            FormatIsk(t.UnitPrice * t.Quantity))).ToList();

        _walletJournalGrid.ItemsSource = journalRows;
        _walletTransactionGrid.ItemsSource = txRows;

        var fetchedTs = cache is not null ? FormatTimestamp(cache.FetchedAtUnix) : "-";
        _walletSummaryText.Text =
            $"总余额 {FormatCompact(total)} ISK ｜ 分区 {division} ｜ 日志 {journal.Count} ｜ 交易 {transactions.Count} ｜ 更新 {fetchedTs}";
    }

    // ------------------------------------------------------------------
    // 刷新与交互动作
    // ------------------------------------------------------------------

    private async void OnRefreshCorpDataClick(object sender, RoutedEventArgs e)
    {
        if (!_corpId.HasValue || !_viewerCharacterId.HasValue)
        {
            MessageBox.Show("请先选择军团和用于读取的角色。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var reader = (_viewerCombo.SelectedItem as ViewerOption)?.Name;
        var corpId = _corpId.Value;
        var charId = _viewerCharacterId.Value;
        CorpDirectorSyncResult? syncResult = null;

        if (_projects.IsVisible) _ = _projects.Reload();
        _refreshCorpButton.IsEnabled = false;
        try
        {
            await _host.RunReadAsync("正在刷新军团数据…", async (progress, ct) =>
            {
                syncResult = await Task.Run(() => _services.Extended.SyncCorpDirectorDataAsync(charId, corpId, progress, ct), ct);
            }, refreshSnapshots: true, resourceKey: $"corp:{corpId}");

            if (syncResult is { Updated: > 0 }) await ReadDivisionNames(corpId,charId);
            if (syncResult is { Warnings.Count: > 0 })
            {
                var summary = $"{reader} 已更新 {syncResult.Updated}/{CorporationRead.All.Count} 项。未更新项保留上次数据。\n\n"
                    + string.Join("\n", syncResult.Warnings);
                MessageBox.Show(summary, "军团数据刷新结果", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            _refreshCorpButton.IsEnabled = true;
        }
    }

    private static async Task ReadSection(CorporationRead item, Func<Task> read)
    {
        try { await read(); }
        catch (EsiHttpException ex) when ((int)ex.StatusCode is 401 or 403)
        {
            throw new InvalidOperationException(item.Failure(ex));
        }
    }

    private async void OnRefreshMiningClick(object sender, RoutedEventArgs e)
    {
        if (!_corpId.HasValue || !_viewerCharacterId.HasValue)
        {
            MessageBox.Show("请先选择军团和用于读取的角色。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!_viewerScopes.Contains(MiningScope))
        {
            MessageBox.Show(
                $"当前角色没有 {MiningScope}。\n请在设置里选择含军团的档位重新登录。",
                "缺少月矿授权",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var corpId = _corpId.Value;
        var charId = _viewerCharacterId.Value;
        var errorCount = 0;

        _miningRefreshButton.IsEnabled = false;
        try
        {
            await _host.RunReadAsync("正在刷新军团月矿…", (progress, ct) => ReadSection(CorporationRead.Mining, async () =>
            {
                var token = await _services.Sso.GetValidAccessTokenAsync(charId, ct);

                progress.Report(("正在读取月矿提取周期...", 20));
                var extDtos = await _services.Extended.SyncExtractionsAsync(corpId, token, ct);

                var chunkSizes = new Dictionary<(long, string), double>();
                foreach (var m in extDtos)
                {
                    if (m.ChunkSize.HasValue)
                        chunkSizes[(m.StructureId, m.ChunkArrivalTime ?? "")] = m.ChunkSize.Value;
                }

                progress.Report(("正在读取月矿观察者...", 45));
                var obsResp = await _services.Esi.GetAsync($"/corporation/{corpId}/mining/observers/", bearerToken: token, ct: ct);
                var observers = EsiClient.Deserialize<List<EsiObserverDto>>(obsResp.Body);

                var ledger = new Dictionary<long, List<EsiMiningLedgerDto>>();
                var errors = new Dictionary<long, string>();
                int done = 0;
                await Parallel.ForEachAsync(observers, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 2 }, async (obs, tokenCt) =>
                {
                    try
                    {
                        var lResp = await _services.Esi.GetAsync(
                            $"/corporation/{corpId}/mining/observers/{obs.ObserverId}/",
                            bearerToken: token,
                            ct: tokenCt);
                        var rows = EsiClient.Deserialize<List<EsiMiningLedgerDto>>(lResp.Body);
                        lock (ledger) ledger[obs.ObserverId] = rows;
                    }
                    catch (EsiHttpException ex) when ((int)ex.StatusCode is 401 or 403 or 420 or 429) { throw; }
                    catch (Exception ex) when (!tokenCt.IsCancellationRequested)
                    {
                        lock (errors) errors[obs.ObserverId] = ex.Message;
                    }
                    var count = Interlocked.Increment(ref done);
                    progress.Report(($"读取观察者明细 {count}/{observers.Count}", 45 + 50.0 * count / observers.Count));
                });

                ct.ThrowIfCancellationRequested();
                _miningCache[corpId] = new MiningSessionCache(
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    observers,
                    ledger,
                    errors,
                    chunkSizes);

                errorCount = errors.Count;
                progress.Report(($"月矿已刷新：{extDtos.Count} 个提取周期、{observers.Count} 个观察者。", 100));
            }), resourceKey: $"corp-mining:{corpId}");

            LoadMining();
            if (errorCount > 0)
            {
                MessageBox.Show(
                    $"提取周期和观察者已读取，但有 {errorCount} 个观察者的开采明细读取失败；请查看月矿页的明细提示。",
                    "部分月矿明细读取失败",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        finally
        {
            _miningRefreshButton.IsEnabled = true;
        }
    }

    private async void OnRefreshWalletClick(object sender, RoutedEventArgs e)
    {
        if (!_corpId.HasValue || !_viewerCharacterId.HasValue)
        {
            MessageBox.Show("请先选择军团和用于读取的角色。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!_viewerScopes.Contains(WalletScope))
        {
            MessageBox.Show(
                $"当前角色没有 {WalletScope}。\n请在设置里选择含军团的档位重新登录。",
                "缺少军团钱包授权",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var corpId = _corpId.Value;
        var charId = _viewerCharacterId.Value;
        var division = Math.Clamp((_walletDivisionCombo.SelectedItem as DivisionOption)?.Division ?? 1, 1, 7);
        bool completed = false;

        _walletRefreshButton.IsEnabled = false;
        try
        {
            await _host.RunReadAsync("正在刷新军团钱包…", (progress, ct) => ReadSection(CorporationRead.Wallet, async () =>
            {
                var token = await _services.Sso.GetValidAccessTokenAsync(charId, ct);

                progress.Report(("正在读取军团钱包余额...", 25));
                await _services.Extended.SyncWalletAsync(corpId, token, ct);
                progress.Report(($"正在读取分区 {division} 日志和交易...", 55));
                var path = $"/corporations/{corpId}/wallets/{division}/";
                var responses = await Task.WhenAll(
                    _services.Esi.GetAsync(path + "journal/", bearerToken: token, ct: ct),
                    _services.Esi.GetAsync(path + "transactions/", bearerToken: token, ct: ct));
                var journal = EsiClient.Deserialize<List<EsiWalletJournalDto>>(responses[0].Body);
                var transactions = EsiClient.Deserialize<List<EsiWalletTransactionDto>>(responses[1].Body);

                ct.ThrowIfCancellationRequested();
                _walletCache[(corpId, division)] = new WalletDivisionCache(
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    journal,
                    transactions);

                completed = true;
                progress.Report(($"军团钱包已刷新：分区 {division}，{journal.Count} 条日志、{transactions.Count} 条交易。", 100));
            }), resourceKey: $"corp-wallet:{corpId}:{division}");

            LoadWallet();
            if (completed) await ReadDivisionNames(corpId,charId);
        }
        finally
        {
            _walletRefreshButton.IsEnabled = true;
        }
    }

    private void OnCopyExtraScopesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, ExtraScopes));
            _copyFeedbackText.Text = "已复制到剪贴板";
        }
        catch (Exception ex)
        {
            _copyFeedbackText.Text = $"复制失败：{ex.Message}";
        }
    }

    // ------------------------------------------------------------------
    // 数据库名称与价格查询（只读）
    // ------------------------------------------------------------------

    private Dictionary<int, string> LoadTypeNames(IReadOnlyCollection<int> typeIds)
    {
        var map = new Dictionary<int, string>();
        if (typeIds.Count == 0)
            return map;

        try
        {
            using var conn = OpenReadOnly();
            foreach (var chunk in typeIds.Distinct().Chunk(500))
            {
                using var cmd = conn.CreateCommand();
                var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
                cmd.CommandText = $"""
                    SELECT type_id, COALESCE(NULLIF(TRIM(name_zh), ''), NULLIF(TRIM(name_en), ''), '')
                    FROM sde_types
                    WHERE type_id IN ({marks});
                    """;
                for (var i = 0; i < chunk.Length; i++)
                    cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var name = r.IsDBNull(1) ? "" : r.GetString(1);
                    if (!string.IsNullOrWhiteSpace(name))
                        map[r.GetInt32(0)] = name;
                }
            }
        }
        catch
        {
            // 未导入 SDE 时回退到兜底名称
        }

        return map;
    }

    private Dictionary<int, string> LoadSystemNames(IReadOnlyCollection<int> systemIds)
    {
        var map = new Dictionary<int, string>();
        if (systemIds.Count == 0)
            return map;

        try
        {
            using var conn = OpenReadOnly();
            foreach (var chunk in systemIds.Distinct().Chunk(500))
            {
                using var cmd = conn.CreateCommand();
                var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
                cmd.CommandText = $"""
                    SELECT system_id, COALESCE(NULLIF(TRIM(name_zh), ''), NULLIF(TRIM(name_en), ''), '')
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
                        map[r.GetInt32(0)] = name;
                }
            }
        }
        catch
        {
            // 忽略星系表异常
        }

        return map;
    }

    private Dictionary<int, double> LoadReferencePrices(IReadOnlyCollection<int> typeIds)
    {
        var map = new Dictionary<int, double>();
        if (typeIds.Count == 0)
            return map;

        try
        {
            using var conn = OpenReadOnly();
            var marks = string.Join(",", typeIds.Select((_, i) => $"$p{i}"));
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT type_id, average_price, adjusted_price FROM market_prices WHERE type_id IN ({marks});";
                var idx = 0;
                foreach (var id in typeIds)
                    cmd.Parameters.AddWithValue($"$p{idx++}", id);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var avg = r.IsDBNull(1) ? 0 : r.GetDouble(1);
                    var adj = r.IsDBNull(2) ? 0 : r.GetDouble(2);
                    var best = avg > 0 ? avg : adj;
                    if (best > 0) map[r.GetInt32(0)] = best;
                }
            }

            var missing = typeIds.Where(id => !map.ContainsKey(id)).ToList();
            if (missing.Count > 0)
            {
                using var cmd = conn.CreateCommand();
                var m2 = string.Join(",", missing.Select((_, i) => $"$m{i}"));
                cmd.CommandText = $"SELECT type_id, MIN(price) FROM hub_orders WHERE region_id = 10000002 AND is_buy = 0 AND type_id IN ({m2}) GROUP BY type_id;";
                for (var i = 0; i < missing.Count; i++)
                    cmd.Parameters.AddWithValue($"$m{i}", missing[i]);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(1) && r.GetDouble(1) > 0)
                        map[r.GetInt32(0)] = r.GetDouble(1);
                }
            }
        }
        catch
        {
            // 忽略价格查询异常
        }

        return map;
    }

    private Dictionary<long, string> ResolveLocationNames(IReadOnlyCollection<long> locationIds)
    {
        var ids = locationIds.Where(id => id > 0).Distinct().ToList();
        var map = _services.Characters.GetUniverseNames(ids);

        if (_corpId.HasValue)
        {
            foreach (var s in _services.ExtendedStore.ListCorpStructures(_corpId.Value))
            {
                if (!map.ContainsKey(s.StructureId) && !string.IsNullOrWhiteSpace(s.Name))
                    map[s.StructureId] = s.Name;
            }
        }

        var missingSystems = ids
            .Where(id => !map.ContainsKey(id) && id <= int.MaxValue)
            .Select(id => (int)id)
            .ToList();
        if (missingSystems.Count > 0)
        {
            foreach (var (id, name) in LoadSystemNames(missingSystems))
            {
                if (!map.ContainsKey(id))
                    map[id] = name;
            }
        }

        return map;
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

    // ------------------------------------------------------------------
    // 控件工厂与格式化辅助
    // ------------------------------------------------------------------

    private static DataGrid CreateReadOnlyGrid() => new()
    {
        AutoGenerateColumns = false,
        IsReadOnly = true,
        CanUserAddRows = false,
        CanUserDeleteRows = false,
        SelectionMode = DataGridSelectionMode.Single,
        HeadersVisibility = DataGridHeadersVisibility.Column,
        GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        RowHeight = 26
    };

    private static TextBox CreateReadOnlyTextBox(double height)
    {
        var tb = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
            Height = height,
            Padding = new Thickness(6)
        };
        tb.SetResourceReference(TextBox.BackgroundProperty, "PanelBgBrush");
        tb.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryBrush");
        tb.SetResourceReference(TextBox.BorderBrushProperty, "BorderBrushMain");
        return tb;
    }

    private static TextBlock MakeLabel(string text, Thickness margin) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = margin
    };

    private static GridSplitter MakeHorizontalSplitter()
    {
        var splitter = new GridSplitter
        {
            Height = 4,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            ResizeDirection = GridResizeDirection.Rows
        };
        splitter.SetResourceReference(Control.BackgroundProperty, "BorderBrushMain");
        return splitter;
    }

    private static Style BuildTextAlignmentStyle(TextAlignment alignment, bool ellipsis)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, alignment));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        if (ellipsis)
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        return style;
    }

    private static void AddTextColumn(
        DataGrid grid,
        string header,
        string bindingPath,
        DataGridLength width,
        Style elementStyle,
        string? stringFormat = null)
    {
        var binding = new Binding(bindingPath);
        if (!string.IsNullOrEmpty(stringFormat))
            binding.StringFormat = stringFormat;

        grid.Columns.Add(new DataGridTextColumn
        {
            Header = header,
            Binding = binding,
            Width = width,
            ElementStyle = elementStyle
        });
    }

    private static HashSet<string> ParseScopes(string? scopes)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(scopes))
            return set;
        foreach (var part in scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            set.Add(part);
        return set;
    }

    private static List<StructureServiceItem> ParseStructureServices(string? json)
    {
        var list = new List<StructureServiceItem>();
        if (string.IsNullOrWhiteSpace(json))
            return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var name = el.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? "" : "";
                var state = el.TryGetProperty("state", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "" : "";
                var modId = el.TryGetProperty("module_type_id", out var mEl) && mEl.ValueKind == JsonValueKind.Number && mEl.TryGetInt32(out var mid) ? mid : 0;
                list.Add(new StructureServiceItem(name, state, modId));
            }
        }
        catch
        {
            // 忽略异常 JSON
        }

        return list;
    }

    private static string GetJobStatusLabel(string? status) => (status ?? "").Trim().ToLowerInvariant() switch
    {
        "active" => "进行中",
        "ready" => "可收取",
        "paused" => "已暂停",
        "delivered" => "已交付",
        var other => other
    };

    private static string GetActivityLabel(int activityId) => activityId switch
    {
        1 => "制造",
        3 => "时间效率研究",
        4 => "材料效率研究",
        5 => "拷贝",
        7 => "逆向工程",
        8 => "发明",
        9 => "反应",
        _ => activityId > 0 ? $"活动 {activityId}" : "未知"
    };

    private static DateTimeOffset? ParseIsoUtc(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            return dto;
        return null;
    }

    private static string FormatWhen(DateTimeOffset? dt) =>
        dt.HasValue ? dt.Value.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : "-";

    private static string FormatTimestamp(long? unix) =>
        unix.HasValue && unix.Value > 0
            ? DateTimeOffset.FromUnixTimeSeconds(unix.Value).ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
            : "-";

    private static string FormatDuration(double seconds)
    {
        var s = (long)Math.Max(0, Math.Floor(seconds));
        var d = s / 86400;
        var rem = s % 86400;
        var h = rem / 3600;
        rem %= 3600;
        var m = rem / 60;
        var sec = rem % 60;
        if (d > 0) return $"{d}天{h}小时";
        if (h > 0) return $"{h}小时{m}分";
        if (m > 0) return $"{m}分{sec}秒";
        return $"{sec}秒";
    }

    private static string FormatIsk(double? value, int digits = 2)
    {
        if (!value.HasValue) return "-";
        return value.Value.ToString($"N{digits}", CultureInfo.InvariantCulture);
    }

    private static string FormatCompact(double value)
    {
        var sign = value < 0 ? "-" : "";
        var abs = Math.Abs(value);
        return $"{sign}{abs:N2}";
    }

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..maxLen];

    // ------------------------------------------------------------------
    // 内部模型 / 下拉项 / ESI DTO
    // ------------------------------------------------------------------

    private sealed record ViewerOption(long CharacterId, string Name, HashSet<string> Scopes, string RoleHint)
    {
        public override string ToString() => RoleHint.Length > 0 ? $"{Name} · {RoleHint}" : Name;
    }

    private sealed record CorpOption(long CorporationId, string Name, List<ViewerOption> Viewers)
    {
        public override string ToString() => CorporationId > 0 ? $"{Name}（{CorporationId}）" : Name;
    }

    private sealed record FuelOption(int TypeId, string Name, double Price)
    {
        public override string ToString() => Name;
    }

    private sealed record DivisionOption(int Division, string? Name)
    {
        public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Division.ToString(CultureInfo.InvariantCulture) : $"{Division} · {Name}";
    }

    private sealed record FacilitySummaryVm(
        string FacilityName,
        int Jobs,
        double Share,
        int Runs,
        string Activities,
        string Statuses);

    private sealed record CorpJobRowVm(
        long FacilityId,
        string StatusLabel,
        string ActivityName,
        string ProductName,
        string BlueprintName,
        int Runs,
        string FacilityName,
        string RemainingText,
        string EndDateDisplay,
        string EndDateRaw);

    private sealed record StructureServiceItem(string Name, string State, int ModuleTypeId);

    private sealed record StructureRowVm(
        long StructureId,
        string Name,
        string TypeName,
        string SystemName,
        string State,
        string FuelExpiresDisplay,
        double? RemainingSeconds,
        string RemainingText,
        int OnlineServiceCount,
        int ServiceCount,
        string ServicesRatio,
        double FuelPerDay,
        string FuelPerDayDisplay,
        double CostPerDay,
        string CostPerDayDisplay,
        string FuelTypeName,
        double FuelUnitPrice,
        List<StructureServiceItem> Services)
    {
        public double OnlinePercent => ServiceCount>0 ? OnlineServiceCount * 100d / ServiceCount : 0;
    }

    private sealed record MiningExtractionVm(
        string StructureName,
        string MoonName,
        string StartDisplay,
        string ChunkDisplay,
        string DecayDisplay,
        string RemainingText,
        string ChunkSizeDisplay);

    private sealed record MiningObserverVm(
        long ObserverId,
        string StructureName,
        string TypeLabel,
        string LastUpdatedDisplay,
        int RowCount,
        string QuantityDisplay);

    private sealed record WalletBalanceVm(
        string Division,
        double Balance,
        string BalanceDisplay,
        double Share);

    private sealed record WalletJournalVm(
        string DateDisplay,
        string RefType,
        string AmountDisplay,
        string BalanceDisplay,
        string Description);

    private sealed record WalletTransactionVm(
        string DateDisplay,
        string TypeName,
        string QuantityDisplay,
        string Side,
        string UnitPriceDisplay,
        string TotalDisplay);

    private sealed record MiningSessionCache(
        long FetchedAtUnix,
        List<EsiObserverDto> Observers,
        Dictionary<long, List<EsiMiningLedgerDto>> Ledger,
        Dictionary<long, string> Errors,
        Dictionary<(long StructureId, string ChunkArrivalTime), double> ChunkSizes);

    private sealed record WalletDivisionCache(
        long FetchedAtUnix,
        List<EsiWalletJournalDto> Journal,
        List<EsiWalletTransactionDto> Transactions);

    private sealed class EsiObserverDto
    {
        [JsonPropertyName("observer_id")] public long ObserverId { get; set; }
        [JsonPropertyName("observer_type")] public string? ObserverType { get; set; }
        [JsonPropertyName("last_updated")] public string? LastUpdated { get; set; }
    }

    private sealed class EsiMiningLedgerDto
    {
        [JsonPropertyName("character_id")] public long CharacterId { get; set; }
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("quantity")] public long Quantity { get; set; }
    }

    private sealed class EsiWalletJournalDto
    {
        [JsonPropertyName("date")] public string? Date { get; set; }
        [JsonPropertyName("ref_type")] public string? RefType { get; set; }
        [JsonPropertyName("amount")] public double Amount { get; set; }
        [JsonPropertyName("balance")] public double Balance { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
    }

    private sealed class EsiWalletTransactionDto
    {
        [JsonPropertyName("date")] public string? Date { get; set; }
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("quantity")] public long Quantity { get; set; }
        [JsonPropertyName("is_buy")] public bool IsBuy { get; set; }
        [JsonPropertyName("unit_price")] public double UnitPrice { get; set; }
    }
}
