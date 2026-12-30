using System.Globalization;
using System.Text.Json;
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
    private readonly Button _refreshCorpButton = new() { Content = "刷新当前模块", VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _refreshAllButton = new() { Content = "刷新所有模块", Margin = new Thickness(6,0,0,0) };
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

    private bool _loading;
    private long? _corpId;
    private long? _viewerCharacterId;
    private HashSet<string> _viewerScopes = new(StringComparer.OrdinalIgnoreCase);
    private List<CorpOption> _corpOptions = [];
    private Dictionary<long, CorpOption> _corpById = new();
    private List<FuelOption> _fuelOptions = [];
    private Dictionary<long, StructureRowVm> _structureById = new();

    private CorporationSession.Snapshot? Session=>_services.Corporations.Find(_corpId,_viewerCharacterId);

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
        void AddTab(TabItem tab, Func<Task> refresh)
        {
            tab.Tag = refresh;
            tabs.Items.Add(tab);
        }
        AddTab(BuildJobsTab(), () => RefreshSectionAsync(CorporationRead.Jobs, LoadJobs));
        AddTab(BuildStructuresTab(), () => RefreshSectionAsync(CorporationRead.Structures, LoadStructures));
        AddTab(BuildMiningTab(), () => RefreshSectionAsync(CorporationRead.Mining, LoadMining));
        AddTab(BuildWalletTab(), () => RefreshSectionAsync(CorporationRead.Wallet, LoadWallet));
        _departments = new(_services, Core.Services.PilotReads.Resource.Divisions, () => _viewerCharacterId, () => _corpId)
        { DivisionNames = InitWalletDivisions };
        _corpContracts = new(_services, Core.Services.PilotReads.Resource.CorpContracts, () => _viewerCharacterId, () => _corpId);
        AddTab(new TabItem { Header = "机库与钱包部门", Content = _departments }, _departments.ReadListAsync);
        AddTab(new TabItem { Header = "军团合同", Content = _corpContracts }, _corpContracts.ReadListAsync);
        _projects = new(_services, () => (_viewerCharacterId, _corpId,
            _viewerScopes.Contains(CorporationProjects.ProjectsScope), _viewerScopes.Contains(CorporationProjects.FreelanceScope)));
        AddTab(new TabItem { Header = "军团项目", Content = _projects }, _projects.Reload);
        async void Refresh(object sender, RoutedEventArgs e)
        {
            if (!_refreshCorpButton.IsEnabled || tabs.SelectedItem is not TabItem { Tag: Func<Task> refresh }) return;
            if (!_corpId.HasValue || !_viewerCharacterId.HasValue)
            {
                MessageBox.Show("请先选择军团和用于读取的角色。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _refreshCorpButton.IsEnabled = _refreshAllButton.IsEnabled = _miningRefreshButton.IsEnabled = _walletRefreshButton.IsEnabled = false;
            try
            {
                if (sender == _refreshAllButton) await RefreshAllAsync(_corpId.Value, _viewerCharacterId.Value);
                else await refresh();
            }
            finally { _refreshCorpButton.IsEnabled = _refreshAllButton.IsEnabled = _miningRefreshButton.IsEnabled = _walletRefreshButton.IsEnabled = true; }
        }
        _refreshCorpButton.Click += Refresh;
        _refreshAllButton.Click += Refresh;
        _miningRefreshButton.Click += Refresh;
        _walletRefreshButton.Click += Refresh;
        Grid.SetRow(tabs, 2);
        root.Children.Add(tabs);

        BusinessWorkspace.Band(root, topBar, _overviewText, _metrics);
        Content = root;

        InitWalletDivisions();
        WireEvents();
        Loaded+=(_,_)=>{_services.Corporations.ReaderChanged+=ReaderChanged;RefreshData();};
        Unloaded+=(_,_)=>_services.Corporations.ReaderChanged-=ReaderChanged;
    }

    private void ReaderChanged(long pilot)
    {
        Dispatcher.InvokeAsync(()=>{
            if(!IsLoaded)return;
            if(pilot==_viewerCharacterId)
            {
                _departments.Reset();
                _corpContracts.Reset();
                _projects.EnsurePilot(false,reset:true);
                InitWalletDivisions();
            }
            RefreshData();
        },System.Windows.Threading.DispatcherPriority.Send);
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
        _refreshAllButton.ToolTip = "用当前读取角色刷新所选军团的所有已授权模块，含库存、蓝图、七个钱包分区及两类项目。";
        bar.Children.Add(_refreshAllButton);

        _refreshCorpButton.ToolTip = "仅刷新当前标签。钱包只读取余额和所选分区明细，项目只读取当前分类。";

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
        var facHeader = MakeLabel("当前占用（含暂停和待交付）", new Thickness(0, 2, 0, 2));
        Grid.SetRow(facHeader, 0);
        topPanel.Children.Add(facHeader);

        AddTextColumn(_facilityGrid, "设施", nameof(FacilitySummaryVm.FacilityName), new DataGridLength(260), _leftCellStyle);
        AddTextColumn(_facilityGrid, "项目", nameof(FacilitySummaryVm.Jobs), new DataGridLength(65), _rightCellStyle, "N0");
        Meter(_facilityGrid, "任务占比", nameof(FacilitySummaryVm.Share));
        AddTextColumn(_facilityGrid, "制造流程", nameof(FacilitySummaryVm.Runs), new DataGridLength(80), _rightCellStyle, "N0");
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
        var catalog = new Button { Content = "服务燃料清单", Margin = new Thickness(8,0,0,0) };
        catalog.Click += (_,_) => ShowFuelCatalog();
        bar.Children.Add(catalog);

        _fuelSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        bar.Children.Add(_fuelSummaryText);

        Grid.SetRow(bar, 0);
        root.Children.Add(bar);

        AddTextColumn(_structureGrid, "建筑", nameof(StructureRowVm.Name), new DataGridLength(185), _leftCellStyle);
        AddTextColumn(_structureGrid, "类型", nameof(StructureRowVm.TypeName), new DataGridLength(130), _leftCellStyle);
        AddTextColumn(_structureGrid, "星系", nameof(StructureRowVm.SystemName), new DataGridLength(95), _leftCellStyle);
        AddTextColumn(_structureGrid, "状态", nameof(StructureRowVm.State), new DataGridLength(110), _centerCellStyle);
        AddTextColumn(_structureGrid, "燃料到期", nameof(StructureRowVm.FuelExpiresDisplay), new DataGridLength(125), _leftCellStyle);
        AddTextColumn(_structureGrid, "剩余", nameof(StructureRowVm.RemainingText), new DataGridLength(92), _rightCellStyle);
        AddTextColumn(_structureGrid, "在线服务", nameof(StructureRowVm.ServicesRatio), new DataGridLength(78), _centerCellStyle);
        Meter(_structureGrid, "服务在线率", nameof(StructureRowVm.OnlinePercent));
        AddTextColumn(_structureGrid, "燃料块/天", nameof(StructureRowVm.FuelPerDayDisplay), new DataGridLength(95), _rightCellStyle);
        AddTextColumn(_structureGrid, "岩浆气/天", nameof(StructureRowVm.GasDisplay), new DataGridLength(90), _rightCellStyle);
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
        AddTextColumn(_miningExtractionGrid, "卫星", nameof(MiningExtractionVm.MoonName), new DataGridLength(190), _leftCellStyle);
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

        AddTextColumn(_miningObserverGrid, "观察者 ID", nameof(MiningObserverVm.ObserverId), new DataGridLength(130), _leftCellStyle);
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
        AddTextColumn(_walletBalanceGrid, "明细状态", nameof(WalletBalanceVm.Status), new DataGridLength(175), _leftCellStyle);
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

    private void InitWalletDivisions(Core.Services.PilotReads.Divisions? names = null)
    {
        var selected=names==null?0:Math.Max(0,_walletDivisionCombo.SelectedIndex);
        _walletDivisionCombo.Items.Clear();
        for (var i = 1; i <= 7; i++)
            _walletDivisionCombo.Items.Add(new DivisionOption(i, names?.WalletName(i)??(i==1?"主账户":null)));
        _walletDivisionCombo.SelectedIndex = selected;
        if(names!=null)LoadWallet();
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

        _fuelCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            LoadStructures();
        };

        _structureGrid.SelectionChanged += (_, _) => ShowStructureDetail();
        _miningObserverGrid.SelectionChanged += (_, _) => ShowMiningDetail();

        _walletDivisionCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            LoadWalletDivision();
        };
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
                _overviewText.Text = "当前角色无可用军团。请在角色中心刷新总览或手动选择军团。";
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
            ClearAllViews();
            _departments.Reset();
            _corpContracts.Reset();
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
            chosen ??= entry.Viewers.OrderByDescending(v => CorporationRead.Full.Count(r => v.Scopes.Contains(r.Scope)))
                .ThenByDescending(v => v.RoleHint == "总监").FirstOrDefault();
            if (chosen is not null)
                _viewerCombo.SelectedItem = chosen;
        }
        finally
        {
            _loading = false;
        }

        OnViewerSelected();
    }

    private void OnViewerSelected()
    {
        var previousViewer = _viewerCharacterId;
        var previousScopes = _viewerScopes;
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
        if (_corpId is long corp && _viewerCharacterId is long pilot)
            _services.Corporations.Restore(corp,pilot);
        _departments.ApplySnapshot(_viewerScopes);
        _corpContracts.ApplySnapshot(_viewerScopes);
        _projects.EnsurePilot();
        UpdateScopeHints();
        if((previousViewer!=_viewerCharacterId || !previousScopes.SetEquals(_viewerScopes)) &&
           (!_viewerScopes.Contains(CorporationRead.Divisions.Scope) || Session?.Divisions==null))
            InitWalletDivisions();
        LoadOverview();
        LoadJobs();
        LoadWallet();
        LoadMining();
        LoadStructures();
    }

    private void UpdateScopeHints()
    {
        const string missing="未授权，请重新登录对应角色授权";
        _miningScopeText.Text="月矿 · "+(_viewerScopes.Contains(MiningScope)?"已授权":missing);
        _walletScopeText.Text="钱包 · "+(_viewerScopes.Contains(WalletScope)?"已授权":missing);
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
        void Metric(string label, string module, CorporationRead required)
        {
            var count = counts.GetInt64(_metrics.Children.Count);
            var stamped = times.TryGetValue((cid,"corp."+module),out var ts);
            var allowed = _viewerScopes.Contains(required.Scope);
            var value = !allowed ? "未授权" : stamped || count>0 ? count.ToString("N0") : "—";
            var panel = new StackPanel();
            panel.Children.Add(PilotHubView.Text(label,12,"TextMutedBrush"));
            panel.Children.Add(PilotHubView.Text(value,17));
            var card = PilotHubView.Card(panel);
            var status = stamped ? FormatTimestamp(ts) : value=="—" ? "未同步" : "本地记录，时间未知";
            if (times.ContainsKey((cid,"corp."+module+".failed"))) status += " · 上次失败，仅显示本地记录";
            card.ToolTip = $"{corpName} · {label} · " + (allowed ? status : "当前读取角色未授权");
            _metrics.Children.Add(card);
        }
        Metric("工业任务记录（含历史）","jobs",CorporationRead.Jobs);
        Metric("蓝图","blueprints",CorporationRead.Prints);
        Metric("库存条目","assets",CorporationRead.Assets);
        Metric("建筑记录","structures",CorporationRead.Structures);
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
        if (!_corpId.HasValue || !_viewerScopes.Contains(CorporationRead.Jobs.Scope))
        {
            _jobsSummaryText.Text = _corpId.HasValue ? "当前读取角色未授权，请切换读取角色或重新授权。" : "";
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
            var status = IndustryJobsView.NormalizeEffectiveStatus(j, now);
            var remainingText = status switch
            {
                "active" when remainingSec > 0 => FormatDuration(remainingSec.Value),
                "ready" when j.Status == "active" => "预计完成，待同步",
                "ready" => "待交付",
                "paused" => "已暂停",
                _ => "—"
            };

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
            jobRows.Add(new CorpJobRowVm(
                facId,
                status is "active" or "ready" or "paused",
                j.ActivityId,
                IndustryJobsView.GetStatusLabel(status),
                IndustryJobsView.GetActivityLabel(j.ActivityId)+j.RunNote,
                prodName,
                bpName,
                j.Runs,
                facName,
                remainingText,
                FormatWhen(endUtc),
                j.EndDate));
        }

        var current = jobRows.Where(j => j.OccupiesSlot).OrderBy(j => j.EndDateRaw).ToList();
        var facGroups = new Dictionary<string, (string Name, int Jobs, long Runs, Dictionary<string, int> Acts, Dictionary<string, int> Sts)>(StringComparer.Ordinal);
        foreach (var jr in current)
        {
            var key = jr.FacilityId > 0 ? jr.FacilityId.ToString(CultureInfo.InvariantCulture) : jr.FacilityName;
            if (!facGroups.TryGetValue(key, out var g))
            {
                g = (string.IsNullOrWhiteSpace(jr.FacilityName) ? "未知设施" : jr.FacilityName, 0, 0,
                    new Dictionary<string, int>(StringComparer.Ordinal),
                    new Dictionary<string, int>(StringComparer.Ordinal));
            }

            g.Jobs += 1;
            if(jr.ActivityId == 1)g.Runs += jr.Runs;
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
                g.Jobs * 100d / current.Count,
                g.Runs,
                string.Join("、", g.Acts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}×{kv.Value}")),
                string.Join("、", g.Sts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}×{kv.Value}"))))
            .OrderByDescending(r => r.Jobs)
            .ThenByDescending(r => r.Runs)
            .ThenBy(r => r.FacilityName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _facilityGrid.ItemsSource = summaryRows;
        _jobGrid.ItemsSource = current.Concat(jobRows.Where(j => !j.OccupiesSlot).OrderByDescending(j => j.EndDateRaw)).ToList();

        var totalRuns = summaryRows.Sum(r => r.Runs);
        var statusCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var j in current)
        {
            var st = string.IsNullOrWhiteSpace(j.StatusLabel) ? "未知" : j.StatusLabel;
            statusCounts[st] = statusCounts.TryGetValue(st, out var c) ? c + 1 : 1;
        }
        var statusText = statusCounts.Count == 0
            ? "无项目"
            : string.Join("、", statusCounts.Select(kv => $"{kv.Key}×{kv.Value}"));

        _jobsSummaryText.Text = $"本地快照 · 当前占用 {current.Count} 个 ｜ 设施 {summaryRows.Count} 个 ｜ 制造流程 {totalRuns} ｜ {statusText} ｜ 其他记录 {jobRows.Count-current.Count} 条";
    }

    private void LoadStructures()
    {
        if (!_corpId.HasValue || !_viewerScopes.Contains(CorporationRead.Structures.Scope))
        {
            _fuelSummaryText.Text = _corpId.HasValue ? "当前读取角色未授权，请切换读取角色或重新授权。" : "";
            _structureGrid.ItemsSource = null;
            _structureById.Clear();
            _structureDetailBox.Text = "";
            return;
        }

        var fuelOpt = _fuelCombo.SelectedItem as FuelOption;
        var fuelName = fuelOpt?.Name ?? "氮燃料块";
        var fuelPrice = fuelOpt?.Price ?? 0;

        var fuel=_services.IndustryStore.FuelAttributes();
        var raw = _services.ExtendedStore.ListCorpStructures(_corpId.Value);
        var gasPrice = raw.Any(s => s.TypeId == Metenox) ? LoadReferencePrices([81143]).GetValueOrDefault(81143) : 0;
        var typeIds = new HashSet<int>();
        var sysIds = new HashSet<int>();
        var fitted = FittedModules(_corpId.Value);

        foreach (var s in raw)
        {
            if (s.TypeId > 0) typeIds.Add(s.TypeId);
            if (s.SystemId > 0) sysIds.Add(s.SystemId);
        }

        var typeNames = LoadTypeNames(typeIds);
        var sysNames = LoadSystemNames(sysIds);
        var now = DateTimeOffset.UtcNow;

        var rows = new List<StructureRowVm>(raw.Count);
        foreach (var s in raw)
        {
            var svcs = ParseStructureServices(s.ServicesJson)
                .Select(svc => ResolveService(fuel,s.TypeId,svc,fitted.GetValueOrDefault(s.StructureId))).ToList();

            var onlineCount = svcs.Count(svc => string.Equals(svc.State, "online", StringComparison.OrdinalIgnoreCase));
            var expiresUtc = ParseIsoUtc(s.FuelExpires);
            var remainingSec = expiresUtc.HasValue ? (expiresUtc.Value - now).TotalSeconds : (double?)null;
            var remainingText = remainingSec.HasValue
                ? (remainingSec.Value > 0 ? FormatDuration(remainingSec.Value) : "已到期")
                : "-";

            var (fuelPerDay,once,gas)=FuelBudget(fuel,s.TypeId,svcs);
            double? costPerDay = fuelPerDay == 0 ? 0 : fuelPrice > 0 && (gas == 0 || gasPrice > 0)
                ? fuelPerDay * fuelPrice + gas * gasPrice : null;

            var name = string.IsNullOrWhiteSpace(s.Name) ? $"建筑 {s.StructureId}" : s.Name;
            var typeName = typeNames.TryGetValue(s.TypeId, out var tn) ? tn : "";
            var sysName = sysNames.TryGetValue(s.SystemId, out var sy) ? sy : "";

            rows.Add(new StructureRowVm(
                s.StructureId,
                name,
                typeName,
                sysName,
                StructureStateLabel(s.State),
                FormatWhen(expiresUtc),
                remainingSec,
                remainingText,
                onlineCount,
                svcs.Count,
                $"{onlineCount}/{svcs.Count}",
                fuelPerDay,
                fuelPerDay is {} f?FormatCompact(f):"未知",
                gas,
                gasPrice,
                costPerDay,
                costPerDay is {} c?FormatCompact(c):"未知",
                once,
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

        var totalFuel = rows.Sum(r => r.FuelPerDay)??0;
        var totalCost = rows.Sum(r => r.CostPerDay)??0;
        var gasTotal = rows.Sum(r => r.GasPerDay);
        var gasSummary = gasTotal > 0 ? $" ｜ 岩浆气 {gasTotal:N0}/天" : "";
        _fuelSummaryText.Text =
            $"本地快照 · {fuelName} ｜ 燃料已知 {rows.Count(r=>r.FuelPerDay.HasValue)}/{rows.Count} 栋 ｜ 燃料块 {(rows.Any(r=>r.FuelPerDay.HasValue)?FormatCompact(totalFuel):"未知")}/天{gasSummary} ｜ 费用小计（{rows.Count(r=>r.CostPerDay.HasValue)} 栋）{(rows.Any(r=>r.CostPerDay.HasValue)?FormatCompact(totalCost):"未知")} ISK/天";

        if (rows.Count > 0)
        {
            _structureGrid.SelectedIndex = 0;
            ShowStructureDetail();
        }
        else
        {
            _structureDetailBox.Text = "当前军团没有缓存的建筑数据。点击“刷新当前模块”读取军团建筑。";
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
            $"在线服务 {row.OnlineServiceCount}/{row.ServiceCount} ｜ {row.FuelTypeName} {row.FuelPerDayDisplay}/天 ｜ 费用 {row.CostPerDayDisplay} ISK/天"
        };

        if (row.FuelUnitPrice > 0)
            lines.Add($"当前所选燃料参考单价：{FormatIsk(row.FuelUnitPrice)} ISK/块");

        else if (row.FuelPerDay > 0) lines.Add("缺少燃料块参考价，暂无法计算费用。");
        if (row.GasPerDay > 0)
            lines.Add($"岩浆气 {row.GasPerDay:N0}/天 ｜ " + (row.GasUnitPrice > 0 ? $"参考单价 {FormatIsk(row.GasUnitPrice)} ISK，已计入日费用" : "缺少岩浆气参考价，暂无法计算总费用"));
        lines.Add($"在线模块一次性启动基数 {row.OnlineBase?.ToString("N0")??"未知"} 块，未并入日耗。到期时间以 ESI 为准。");

        if (row.Services.Count > 0)
        {
            lines.Add("服务装备：");
            foreach (var svc in row.Services)
            {
                var state = svc.State.ToLowerInvariant() switch { "online" => "在线", "offline" => "离线", "cleanup" => "清理中", _ => "状态未知" };
                lines.Add($"  • {svc.Name} ｜ {state} ｜ {svc.Usage}");
            }
            if (row.FuelPerDay == null) lines.Add("服务版本、状态、模块耗量或建筑加成资料不完整，未计入小计。");
        }
        else
        {
            lines.Add("没有记录到服务装备。");
        }

        _structureDetailBox.Text = string.Join(Environment.NewLine, lines);
    }

    private void LoadMining()
    {
        if (!_corpId.HasValue || !_viewerScopes.Contains(CorporationRead.Mining.Scope))
        {
            _miningSummaryText.Text = _corpId.HasValue ? "当前读取角色未授权，请切换读取角色或重新授权。" : "";
            _miningExtractionGrid.ItemsSource = null;
            _miningObserverGrid.ItemsSource = null;
            _miningDetailBox.Text = "";
            return;
        }

        var corpId = _corpId.Value;
        var dbExtractions = _services.ExtendedStore.ListCorpMiningExtractions(corpId);
        var session=Session?.Mining;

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
        if (session?.Names is {} names)
            foreach (var id in structIds)
                if (names.TryGetValue(id,out var name)) locNames.TryAdd(id,name);
        var moonNames = _services.Sde.MoonNames(moonIds);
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
                if (session is not null && session.ChunkSizes.TryGetValue($"{e.StructureId}/{e.ChunkArrivalTime}", out var cs))
                    chunkSize = cs;

                return new MiningExtractionVm(
                    sName,
                    mName,
                    FormatWhen(ParseIsoUtc(e.ExtractionStartTime)),
                    FormatWhen(chunkUtc),
                    FormatWhen(ParseIsoUtc(e.NaturalDecayTime)),
                    remText,
                    chunkSize.HasValue ? FormatIsk(chunkSize.Value, 0) : "未提供");
            })
            .ToList();

        var observerRows = new List<MiningObserverVm>();
        if (session is not null)
        {
            foreach (var o in session.Observers.OrderBy(x => x.ObserverId))
            {
                var ledgerRows = session.Ledger.GetValueOrDefault(o.ObserverId);
                var qty = ledgerRows?.Sum(r => r.Quantity);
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
                    ledgerRows?.Count,
                    qty.HasValue?FormatIsk(qty,0):"未知"));
            }
        }

        _miningExtractionGrid.ItemsSource = extractionRows;
        _miningObserverGrid.ItemsSource = observerRows;

        var fetchedTs = session is not null ? FormatTimestamp(session.FetchedAtUnix) : "-";
        var stamped=_services.Characters.SnapshotTimes().TryGetValue((corpId,"corp.mining"),out var extractionTime);
        var cycles=extractionRows.Count>0 || stamped
            ?extractionRows.Count.ToString():"未知";
        var cycleTime=stamped ? FormatTimestamp(extractionTime) : "时间未知";
        _miningSummaryText.Text = $"本地提取周期 {cycles} · {cycleTime} ｜ "+(session==null?"观察者未读取":
            $"观察者 {observerRows.Count} ｜ 更新 {fetchedTs} ｜ 读取错误 {session.Errors.Count}");

        if (observerRows.Count > 0)
        {
            _miningObserverGrid.SelectedIndex = 0;
            ShowMiningDetail();
        }
        else
        {
            _miningDetailBox.Text = "当前没有月矿观察者记录，可用具备权限的角色刷新当前模块。";
        }
    }

    private void ShowMiningDetail()
    {
        if (!_corpId.HasValue || _miningObserverGrid.SelectedItem is not MiningObserverVm obs)
            return;

        if (!_viewerScopes.Contains(MiningScope) || Session?.Mining is not {} session)
            return;

        session.Errors.TryGetValue(obs.ObserverId, out var err);
        if(!session.Ledger.TryGetValue(obs.ObserverId,out var ledger))
        {
            _miningDetailBox.Text=err??"未读取明细";
            return;
        }

        var charNames = _services.Characters.GetUniverseNames(ledger.Select(r => r.CharacterId));
        if (session.Names is {} names)
            foreach (var id in ledger.Select(r => r.CharacterId))
                if (names.TryGetValue(id,out var name)) charNames[id] = name;
        foreach (var pilot in _services.Characters.ListCharacters()) charNames[pilot.CharacterId] = pilot.Name;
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
            $"{obs.StructureName} ｜ 明细 {ledger.Count} 行 ｜ 合计 {FormatIsk(sums.Values.Sum(), 0)}"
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

        var session=_viewerScopes.Contains(WalletScope)?Session:null;
        var snapshot=session?.Balances??[];
        var total=snapshot.Sum(b=>Math.Max(b.Balance,0));
        var balances=new List<WalletBalanceVm>();
        for(int d=1;d<=7;d++)
        {
            var balance=snapshot.FirstOrDefault(x=>x.Division==d)?.Balance;
            var status=!_viewerScopes.Contains(WalletScope)?"未授权":DetailStatus(session,d);
            balances.Add(new(_walletDivisionCombo.Items[d-1].ToString()!,status,
                balance.HasValue?FormatIsk(balance):"未知",total>0 && balance>0?balance.Value*100/total:0));
        }
        _walletBalanceGrid.ItemsSource=balances;
        LoadWalletDivision();
    }

    private static string DetailStatus(CorporationSession.Snapshot? session,int division)
    {
        var cached=session?.Wallet.ContainsKey(division)==true;
        if(session?.WalletErrors.GetValueOrDefault(division) is {} error)
            return error+(cached?"，显示上次记录":"，明细未知");
        return cached?"已读取":"未读取";
    }

    private void LoadWalletDivision()
    {
        if (!_corpId.HasValue)return;
        var division = Math.Clamp((_walletDivisionCombo.SelectedItem as DivisionOption)?.Division ?? 1, 1, 7);
        var session=_viewerScopes.Contains(WalletScope)?Session:null;
        var balances=session?.Balances??[];
        var total=balances.Sum(b=>(decimal)b.Balance).ToString("N2",CultureInfo.InvariantCulture);
        var summary=balances.Count switch
        {
            7=>$"总余额 {total} ISK（7/7）",
            0=>session?.BalanceError??"余额未知",
            _=>$"已知余额 {total} ISK（{balances.Count}/7，总额未知）"
        };
        var cache=session?.Wallet.GetValueOrDefault(division);
        var journal = cache?.Journal ?? [];
        var transactions = cache?.Transactions ?? [];

        var typeIds = transactions.Where(t => t.TypeId > 0).Select(t => t.TypeId).Distinct().ToList();
        var typeNames = LoadTypeNames(typeIds);

        var journalRows = journal.Select(j => new WalletJournalVm(
            FormatWhen(j.date),
            j.Kind,
            j.amount?.ToString("N2",CultureInfo.InvariantCulture)??"未知",
            j.balance?.ToString("N2",CultureInfo.InvariantCulture)??"未知",
            Truncate(j.description ?? "", 80))).ToList();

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
        var status=_viewerScopes.Contains(WalletScope)?DetailStatus(session,division):"未授权";
        _walletSummaryText.Text=$"{summary} ｜ 分区 {division} · {status}"+
            (cache==null?"":$" ｜ 流水 {journal.Count} ｜ 交易 {transactions.Count} ｜ 更新 {fetchedTs}");
    }

    // ------------------------------------------------------------------
    // 刷新与交互动作
    // ------------------------------------------------------------------

    private async Task RefreshAllAsync(long corpId, long charId)
    {
        var reader = (_viewerCombo.SelectedItem as ViewerOption)?.Name;
        CorpDirectorSyncResult? syncResult = null;
        await _host.RunReadAsync("正在刷新军团数据…", async (progress, ct) =>
        {
            syncResult = await Task.Run(() => _services.Corporations.RefreshAsync(corpId,charId,progress,ct), ct);
        }, refreshSnapshots: true, resourceKey: $"corp:{corpId}");

        if (syncResult is { Updated: > 0 }) _services.NotifyHangarsChanged();
        if (_corpId!=corpId || _viewerCharacterId!=charId)return;
        if (syncResult is { Warnings.Count: > 0 })
        {
            var summary = $"{reader} 已更新 {syncResult.Updated}/{CorporationRead.Full.Count} 项。未授权项已跳过。\n\n"
                + string.Join("\n", syncResult.Warnings);
            MessageBox.Show(summary, "军团数据刷新结果", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async Task RefreshSectionAsync(CorporationRead module, Action load)
    {
        if (_corpId is not long corp || _viewerCharacterId is not long pilot) return;
        if (!_viewerScopes.Contains(module.Scope))
        {
            MessageBox.Show($"当前角色没有 {module.Scope}。\n请重新登录对应角色授权。",
                $"缺少{module.Label}授权", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var division = (_walletDivisionCombo.SelectedItem as DivisionOption)?.Division ?? 1;
        await _host.RunReadAsync($"正在刷新{module.Label}…", async (progress, ct) =>
        {
            var token = await _services.Sso.GetValidAccessTokenAsync(pilot, ct);
            await _services.Corporations.RefreshSectionAsync(corp, pilot, module, token, division, progress, ct);
        }, resourceKey: $"corp:{corp}:{module.Scope}");

        if (_corpId != corp || _viewerCharacterId != pilot) return;
        if (module == CorporationRead.Jobs || module == CorporationRead.Structures) LoadOverview();
        if (module == CorporationRead.Structures) { LoadJobs(); LoadMining(); }
        load();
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
            foreach (var (id,name) in _services.Extended.CachedStructureNames(_corpId.Value))
                map[id] = name;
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
                if (el.ValueKind != JsonValueKind.Object) return [];
                var name = el.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? "" : "";
                var state = el.TryGetProperty("state", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "" : "";
                var modId = el.TryGetProperty("module_type_id", out var mEl) && mEl.ValueKind == JsonValueKind.Number && mEl.TryGetInt32(out var mid) ? mid : 0;
                list.Add(new StructureServiceItem(name.Trim(), state.Trim(), modId));
            }
        }
        catch
        {
            // 忽略异常 JSON
        }

        return list;
    }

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
        long Runs,
        string Activities,
        string Statuses);

    private sealed record CorpJobRowVm(
        long FacilityId,
        bool OccupiesSlot,
        int ActivityId,
        string StatusLabel,
        string ActivityName,
        string ProductName,
        string BlueprintName,
        int Runs,
        string FacilityName,
        string RemainingText,
        string EndDateDisplay,
        string EndDateRaw);

    private void ShowFuelCatalog()
    {
        var data = _services.IndustryStore.FuelAttributes();
        var grid = CreateReadOnlyGrid();
        AddTextColumn(grid,"服务装备","Name",new DataGridLength(1,DataGridLengthUnitType.Star),_leftCellStyle);
        AddTextColumn(grid,"基础块/小时","Hour",new DataGridLength(110),_rightCellStyle,"N0");
        AddTextColumn(grid,"基础块/天","Day",new DataGridLength(110),_rightCellStyle,"N0");
        AddTextColumn(grid,"启动基数（块）","Start",new DataGridLength(130),_rightCellStyle,"N0");
        AddTextColumn(grid,"岩浆气/天","Gas",new DataGridLength(100),_rightCellStyle,"N0");
        grid.ItemsSource = ModuleNames.Select(pair => {
            var module = data.GetValueOrDefault(pair.Key);
            var hour = pair.Key == MetenoxDrill ? module.Hour ?? DrillHour : module.Hour;
            var start = pair.Key == MetenoxDrill ? module.Online ?? DrillStart : module.Online;
            return new { Name=pair.Value, Hour=hour, Day=hour*24, Start=start, Gas=pair.Key==MetenoxDrill ? GasPerDay : 0 };
        }).ToList();
        new Window { Owner=Window.GetWindow(this), Title="服务燃料清单 · 未应用建筑加成，启动消耗不计入日耗",
            WindowStartupLocation=WindowStartupLocation.CenterOwner, Width=760,Height=580,Content=grid }.ShowDialog();
    }

    private Dictionary<long,HashSet<int>> FittedModules(long corp)
    {
        Dictionary<long,HashSet<int>> slots = new();
        if (!_viewerScopes.Contains(CorporationRead.Assets.Scope) || _viewerCharacterId is not {} pilot) return slots;
        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT location_id,type_id FROM assets a
            JOIN stock_receipts r ON r.owner=a.owner_id AND r.kind=a.owner_type
            WHERE owner_id=$corp AND owner_type='corporation' AND r.viewer=$pilot
                AND r.incomplete=0 AND r.expires>unixepoch() AND location_flag GLOB 'ServiceSlot[0-7]'
                AND NOT EXISTS(SELECT 1 FROM snapshot_times WHERE pilot=$corp AND module='corp.assets.failed')
            """;
        cmd.Parameters.AddWithValue("$corp",corp);
        cmd.Parameters.AddWithValue("$pilot",pilot);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            if (!slots.TryGetValue(id,out var types)) slots[id] = types = [];
            types.Add(reader.GetInt32(1));
        }
        return slots;
    }

    internal static string StructureStateLabel(string? state) => state?.Trim().ToLowerInvariant() switch
    {
        "anchor_vulnerable" => "锚定可受攻击",
        "anchoring" => "锚定中",
        "armor_reinforce" => "装甲增强中",
        "armor_vulnerable" => "装甲可受攻击",
        "deploy_vulnerable" => "部署可受攻击",
        "fitting_invulnerable" => "装配无敌期",
        "hull_reinforce" => "结构增强中",
        "hull_vulnerable" => "结构可受攻击",
        "online_deprecated" or "online" => "在线",
        "offline" => "离线",
        "onlining_vulnerable" => "上线可受攻击",
        "shield_vulnerable" => "护盾可受攻击",
        "unanchored" => "未锚定",
        "unanchoring" => "解除锚定中",
        _ => "未知状态"
    };

    const int Metenox = 81826, MetenoxDrill = 82941, DrillHour = 5, DrillStart = 1000, GasPerDay = 24 * 150;
    static readonly Dictionary<int,string> ModuleNames = new()
    {
        [35878]="屹立制造厂 I", [35881]="屹立旗舰级船坞 I", [35877]="屹立超级旗舰级船坞 I",
        [35886]="屹立发明实验室 I", [35891]="屹立研究实验室 I", [45550]="屹立三岛研究实验室",
        [35913]="屹立通道发生器 I", [35912]="屹立诱导力场发生器 I", [35914]="屹立诱导系统干扰器 I",
        [35894]="屹立克隆中心 I", [35892]="屹立市场中心 I",
        [45537]="屹立复合反应堆 I", [45538]="屹立混合反应堆 I", [45539]="屹立生化反应堆 I",
        [35899]="屹立提炼设施 I", [45009]="屹立卫星钻探 I", [MetenoxDrill]="屹立梅特诺克斯卫星钻探"
    };

    static int BuiltIn(int structure) => structure switch
    {
        Metenox => MetenoxDrill, 35840 => 35912, 35841 => 35913, 37534 => 35914, _ => 0
    };

    internal static StructureServiceItem ResolveService(
        Dictionary<int,(int Group,double? Hour,double? Online,double? Bonus)> data,
        int structure, StructureServiceItem service, HashSet<int>? fitted)
    {
        var id = service.ModuleFor(structure,fitted);
        var label = ModuleNames.GetValueOrDefault(id) ?? (string.IsNullOrWhiteSpace(service.Name) ? $"未知服务 #{id}" : service.Name);
        string Rate(int module)
        {
            var usage = FuelBudget(data,structure,[service with { ModuleTypeId=module }]);
            return usage.Day is double blocks ? $"{blocks/24:N2} 块/小时 · {blocks:N2} 块/天" : "用量未知";
        }
        var candidates = service.Candidates(structure);
        string detail = id > 0 ? Rate(id) + (candidates.Length > 1 ? "（按已装配服务槽）" : "")
            : candidates.Length > 1 ? "版本待确认 · " + string.Join(" 或 ",candidates.Select(m => $"{ModuleNames[m]} {Rate(m)}"))
            : "未匹配服务模块";
        return service with { Name=label, ModuleTypeId=id, Usage=detail };
    }

    internal static (double? Day,double? Start,int? Gas) FuelBudget(
        Dictionary<int,(int Group,double? Hour,double? Online,double? Bonus)> data,
        int structure,List<StructureServiceItem> services)
    {
        if (services.Count == 0) return default;
        if (BuiltIn(structure) is > 0 and var builtIn)
        {
            if (services.Count != 1 || services[0].ModuleFor(structure) != builtIn) return default;
            if (services[0].State.Equals("offline",StringComparison.OrdinalIgnoreCase)) return (0,0,0);
            if (!services[0].State.Equals("online",StringComparison.OrdinalIgnoreCase)) return default;
            var module = data.GetValueOrDefault(builtIn);
            // The dedicated drill is unpublished and may not be in the local SDE type catalog.
            if (builtIn == MetenoxDrill) return (24 * (module.Hour ?? DrillHour),module.Online ?? DrillStart,GasPerDay);
            return module.Hour > 0 ? (24 * module.Hour,module.Online,0) : default;
        }
        if(!data.TryGetValue(structure,out var hull) || hull.Bonus==null ||
           hull.Group is not (1404 or 1406 or 1657))return default;
        double daily=0;
        double? start=0;
        foreach(var service in services)
        {
            if(service.State.Equals("offline",StringComparison.OrdinalIgnoreCase))continue;
            if(!service.State.Equals("online",StringComparison.OrdinalIgnoreCase))return default;
            if(!data.TryGetValue(service.ModuleFor(structure),out var module) || module.Hour is not >0)return default;
            // Faction Fortizars have additional service group bonuses in SDE effects 6759 and 6988.
            bool applies=module.Group switch
            {
                1415 => hull.Group == 1404 || structure is 47512 or 47513 or 47514 or 47515,
                1322 => hull.Group == 1406 || structure is 47512 or 47515 or 47516,
                1321 => hull.Group == 1657,
                _ => false
            };
            daily+=24*module.Hour.Value*(applies?1+hull.Bonus.Value/100:1);
            start+=module.Online;
        }
        return (daily,start,0);
    }

    internal sealed record StructureServiceItem(string Name, string State, int ModuleTypeId)
    {
        public string Usage { get; init; } = "";

        public int[] Candidates(int structure)
        {
            if (ModuleTypeId > 0) return [ModuleTypeId];
            if (BuiltIn(structure) is > 0 and var fixedId) return [fixedId];
            var name = Name.Trim().TrimEnd('*').TrimEnd();
            foreach (var (id,label) in ModuleNames)
                if (name == label) return [id];
            return name.Replace('（','(').Replace('）',')').Replace(" (","(").ToLowerInvariant() switch
            {
                "market" or "market hub" or "standup market hub i" or "市场" => [35892],
                "cloning" or "clone bay" or "cloning center" or "standup cloning center i" or "克隆" => [35894],
                "manufacturing" or "industry" or "制造" => [35878,35881,35877],
                "manufacturing(standard)" or "制造(标准)" or "standard manufacturing" or
                    "basic manufacturing" or "manufacturing(basic)" or "standup manufacturing plant i" => [35878],
                "research" or "research lab" or "研究" or "研究实验室" => [35891,45550],
                "standup research lab i" or "research(standard)" or "研究(标准)" => [35891],
                "hyasyoda research lab" or "standup hyasyoda research lab" or "research(hyasyoda)" or "研究(三岛)" => [45550],
                "invention" or "invention lab" or "standup invention lab i" or "发明" => [35886],
                "capital ship manufacturing" or "capital shipyard" or "manufacturing(capital)" or "制造(旗舰)" or
                    "capital manufacturing" or "standup capital shipyard i" => [35881],
                "supercapital ship manufacturing" or "supercapital shipyard" or "manufacturing(supercapital)" or "制造(超级旗舰)" or
                    "supercapital manufacturing" or "standup supercapital shipyard i" => [35877],
                "reprocessing" or "reprocessing plant" or "standup reprocessing facility i" or "提炼" => [35899],
                "moon drilling" or "moon mining" or "standup moon drill i" or "卫星钻探" => [45009],
                "composite reactions" or "standup composite reactor i" or "复合反应" => [45537],
                "hybrid reactions" or "standup hybrid reactor i" or "混合反应" => [45538],
                "biochemical reactions" or "standup biochemical reactor i" or "生化反应" => [45539],
                "conduit generator" or "standup conduit generator i" or "jump gate" or "jump bridge" or "通道发生器" => [35913],
                "cynosural field generator" or "standup cynosural field generator i" or "cyno beacon" or "诱导力场发生器" => [35912],
                "cynosural system jammer" or "standup cynosural system jammer i" or "cyno jammer" or "诱导系统干扰器" => [35914],
                _ => []
            };
        }

        public int ModuleFor(int structure, HashSet<int>? fitted = null)
        {
            var ids = Candidates(structure);
            if (ids.Length > 1 && fitted != null) ids = ids.Where(fitted.Contains).ToArray();
            return ids.Length == 1 ? ids[0] : 0;
        }
    }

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
        double? FuelPerDay,
        string FuelPerDayDisplay,
        int? GasPerDay,
        double GasUnitPrice,
        double? CostPerDay,
        string CostPerDayDisplay,
        double? OnlineBase,
        string FuelTypeName,
        double FuelUnitPrice,
        List<StructureServiceItem> Services)
    {
        public double OnlinePercent => ServiceCount>0 ? OnlineServiceCount * 100d / ServiceCount : 0;
        public string GasDisplay => GasPerDay > 0 ? GasPerDay.Value.ToString("N0") : GasPerDay == null && Services.Any(s => s.ModuleTypeId == MetenoxDrill) ? "未知" : "—";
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
        int? RowCount,
        string QuantityDisplay);

    private sealed record WalletBalanceVm(
        string Division,
        string Status,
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


}
