using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using EveDealer.Core.Models;
using EveDealer.Core.Storage;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 1:1 复刻原版 desktop/dealer_ui/overview.py（角色与军团总览）与 app/dealer/overview.py：
/// 顶部 4 按钮、说明文字、10 列角色与军团总览表（同一军团按军团 ID 去重仅汇总一次）、
/// 90 天净值趋势折线图、所选对象技能摘要、4 列待办与 72 小时燃料预警表及底部状态提示。
/// </summary>
public sealed class OverviewView : UserControl
{
    private const int SkillIndustry = 3380;
    private const int SkillMassProduction = 3387;
    private const int SkillAdvancedMassProduction = 24625;

    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    private readonly DataGrid _peopleGrid = new();
    private readonly Canvas _chartCanvas = new() { Height = 124, ClipToBounds = true };
    private readonly TextBlock _skillLabel = new() { Margin = new Thickness(2, 2, 0, 2) };
    private readonly DataGrid _todoGrid = new();
    private readonly TextBlock _statusLabel = new() { Margin = new Thickness(2, 6, 0, 0) };

    private IReadOnlyList<(string Date, double Value)> _chartPoints = [];
    private int _loadVersion;
    private int _detailVersion;
    private bool _bindingOwners;
    private string? _detailScope;
    private readonly TabControl _details=new();
    private readonly DataGrid _assets=new(){AutoGenerateColumns=true,IsReadOnly=true};
    private readonly DataGrid _jobs=new(){AutoGenerateColumns=true,IsReadOnly=true};
    private readonly DataGrid _skills=new(){AutoGenerateColumns=true,IsReadOnly=true};

    public sealed record OverviewRow(
        string Scope,
        long OwnerId,
        bool IsCorporation,
        string Name,
        string ScopeLabel,
        double TotalValue,
        double Cash,
        bool KnownCash,
        double AssetsValue,
        double OrdersEscrow,
        double OrdersValue,
        int RunningJobs,
        int FreeBlueprints, int Orders,
        bool KnownAssets, int MissingPrices, bool KnownJobs, bool KnownBlueprints, bool KnownOrders,
        IReadOnlyDictionary<int, int> Skills, long Plex = 0, double? PlexValue = null, bool AssetFailed = false)
    {
        public string VaultText { get; set; } = "—";
        public long? VaultQuantity { get; set; }
        public string PlexText => AssetFailed ? "同步未完成，见分组明细" : !KnownAssets ? "—" : Plex == 0 ? "0 枚" : $"{Plex:N0} 枚 / {PlexValue?.ToString("N2") ?? "缺价"}";
        public bool HasAssetValue => KnownAssets && (MissingPrices == 0 || AssetsValue > 0);
        public bool HasValue => HasAssetValue || KnownCash || KnownOrders;
        public bool Complete => !AssetFailed && KnownAssets && MissingPrices == 0 && (IsCorporation || KnownCash && KnownOrders);
        public string TotalValueText => HasValue ? TotalValue.ToString("N2", CultureInfo.InvariantCulture) : "—";
        public string InventoryText => HasAssetValue ? AssetsValue.ToString("N2", CultureInfo.InvariantCulture) : "—";
        public string CapitalRatioText => !IsCorporation && Complete && TotalValue > 0
            ? ((AssetsValue + OrdersValue) / TotalValue).ToString("P1", CultureInfo.InvariantCulture) : "—";
        public string Coverage
        {
            get
            {
                var gaps = new List<string>();
                if (AssetFailed) gaps.Add("资产未更新");
                if (!KnownAssets) gaps.Add("缺库存");
                if (MissingPrices > 0) gaps.Add($"{MissingPrices} 条缺价");
                if (!IsCorporation && !KnownCash) gaps.Add("缺钱包");
                if (!IsCorporation && !KnownOrders) gaps.Add("缺订单");
                return gaps.Count > 0 ? string.Join(" · ", gaps) : IsCorporation ? "仅军团库存" : "已覆盖";
            }
        }
        public string CashText => KnownCash ? Cash.ToString("N2", CultureInfo.InvariantCulture) : "—";
        public string OrdersValueText => KnownOrders ? OrdersValue.ToString("N2", CultureInfo.InvariantCulture) : "—";
        public string RunningText => KnownJobs ? RunningJobs.ToString(CultureInfo.InvariantCulture) : "—";
        public string FreeText => KnownBlueprints && (KnownJobs || FreeBlueprints == 0) ? FreeBlueprints.ToString(CultureInfo.InvariantCulture) : "—";
        public string IndustrySkillText => FormatSkill(SkillIndustry);
        public string MassProductionSkillText => FormatSkill(SkillMassProduction);
        public string AdvMassProductionSkillText => FormatSkill(SkillAdvancedMassProduction);

        private string FormatSkill(int skillId) =>
            Skills.TryGetValue(skillId, out var lv) ? lv.ToString(CultureInfo.InvariantCulture) : "—";
    }

    public sealed record TodoRow(string Owner, string Event, string Target, string LocalTimeText);

    private sealed record AssetDetail(string 物品, long 数量, string 估价状态, double? 单价, double? 估值, string 位置, string 分区, long 位置ID, int 类型ID, long 物品ID);
    private sealed record JobDetail(string 蓝图, string 活动, string 状态, int 流程, long 安装人, string 结束本机时间, long 任务ID, int 蓝图类型ID);
    private sealed record SkillDetail(string 技能, int 生效等级, int 训练等级, long 技能点, int 技能ID);

    private sealed class DetailPanel : DockPanel
    {
        private readonly DataGrid _grid;
        internal readonly TextBox Query = new() { MinWidth = 60 };
        private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,0,6,0) };

        internal DetailPanel(DataGrid grid, string label)
        {
            _grid = grid;
            var bar = new DockPanel { Margin = new Thickness(0,2,0,3) };
            var clear = new Button { Content = "清空", Padding = new Thickness(7,1,7,1) };
            clear.Click += (_, _) => { Query.Clear(); Query.Focus(); };
            DockPanel.SetDock(clear, Dock.Right);
            DockPanel.SetDock(_count, Dock.Right);
            bar.Children.Add(clear);
            bar.Children.Add(_count);
            bar.Children.Add(new Label { Content = "筛选", Target = Query, VerticalAlignment = VerticalAlignment.Center });
            Query.ToolTip = "按名称、ID 或状态查找，空格分隔多个条件。资产可输入「缺价」。Esc 清空";
            System.Windows.Automation.AutomationProperties.SetName(Query, label + "筛选");
            Query.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape && Query.Text.Length > 0) { Query.Clear(); e.Handled = true; } };
            Query.TextChanged += (_, _) => ApplyFilter();
            bar.Children.Add(Query);
            DockPanel.SetDock(bar, Dock.Top);
            Children.Add(bar);
            Children.Add(grid);
            ApplyFilter();
        }

        private static string SearchText(object row) => row switch
        {
            AssetDetail a => $"{a.物品} {a.类型ID} {a.物品ID} {a.估价状态} {a.位置} {a.分区} {a.位置ID}",
            JobDetail j => $"{j.蓝图} {j.蓝图类型ID} {j.任务ID} {j.活动} {j.状态} {j.安装人} {j.结束本机时间}",
            SkillDetail s => $"{s.技能} {s.技能ID} {s.生效等级} {s.训练等级} {s.技能点}",
            TodoRow t => $"{t.Owner} {t.Event} {t.Target} {t.LocalTimeText}",
            _ => ""
        };

        private void ApplyFilter()
        {
            var terms = Query.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            _grid.Items.Filter = terms.Length == 0 ? null : row =>
            {
                var text = SearchText(row);
                foreach (var term in terms)
                    if (!text.Contains(term, StringComparison.OrdinalIgnoreCase)) return false;
                return true;
            };
            var total = (_grid.ItemsSource as System.Collections.ICollection)?.Count ?? 0;
            _count.Text = $"{_grid.Items.Count} / {total}";
        }

        private static object? Key(object? row) => row switch
        {
            AssetDetail a => a.物品ID, JobDetail j => j.任务ID, SkillDetail s => s.技能ID, _ => row
        };

        internal void Bind(System.Collections.IEnumerable? rows)
        {
            var selected = Key(_grid.SelectedItem);
            BindSorted(_grid, rows);
            ApplyFilter();
            if (selected == null || rows == null) return;
            _grid.SelectedItem = _grid.Items.Cast<object>().FirstOrDefault(x => Equals(Key(x), selected));
            if (_grid.SelectedItem != null) _grid.ScrollIntoView(_grid.SelectedItem);
        }
    }

    private readonly Dictionary<DataGrid, DetailPanel> _panels = new();

    private static void BindSorted(DataGrid grid, System.Collections.IEnumerable? rows)
    {
        var sorts = grid.Items.SortDescriptions.ToArray();
        grid.ItemsSource = rows;
        if (rows == null || sorts.Length == 0) return;
        using (grid.Items.DeferRefresh())
        {
            grid.Items.SortDescriptions.Clear();
            foreach (var sort in sorts)
            {
                grid.Items.SortDescriptions.Add(sort);
                var column = grid.Columns.FirstOrDefault(c => c.SortMemberPath == sort.PropertyName);
                if (column != null) column.SortDirection = sort.Direction;
            }
        }
    }

    internal static void VerifyDetailFilters()
    {
        var grid = new DataGrid { IsReadOnly = true };
        var panel = new DetailPanel(grid, "资产");
        var a = new AssetDetail("Tritanium", 2, "缺价", null, null, "吉他", "物品机库", 600, 34, 101);
        var b = a with { 物品ID = 102, 数量 = 4 };
        panel.Bind(new[] { a, b, a with { 物品ID = 103, 估价状态 = "有价" } });
        panel.Query.Text = "TRIT  缺价 34";
        grid.Items.SortDescriptions.Add(new(nameof(AssetDetail.数量), System.ComponentModel.ListSortDirection.Descending));
        grid.SelectedItem = a;
        if (grid.Items.Count != 2 || !Equals(grid.Items[0], b)) throw new System.IO.InvalidDataException("资产组合筛选失败");
        panel.Bind(new[] { a with { 数量 = 7 }, b });
        if (grid.SelectedItem is not AssetDetail { 数量: 7 } || grid.SelectedIndex != 0) throw new System.IO.InvalidDataException("明细排序或选中项丢失");
        panel.Bind(null);
        panel.Bind(new[] { a with { 估价状态 = "有价" } });
        if (grid.Items.Count != 0 || grid.SelectedItem != null) throw new System.IO.InvalidDataException("换角筛选异常");
        panel.Query.Clear();
        if (grid.Items.Count != 1) throw new System.IO.InvalidDataException("清空筛选失败");

        void Check(object row, string query)
        {
            var table = new DataGrid { IsReadOnly = true };
            var tab = new DetailPanel(table, "测试");
            tab.Bind(new[] { row });
            tab.Query.Text = query;
            if (table.Items.Count != 1) throw new System.IO.InvalidDataException("筛选未命中 " + query);
            tab.Query.Text += " 不存在";
            if (table.Items.Count != 0) throw new System.IO.InvalidDataException("筛选误命中 " + query);
        }
        Check(new JobDetail("蓝图", "制造", "active", 3, 101, "", 456, 789), "ACTIVE 制造 789");
        Check(new SkillDetail("工业理论", 4, 5, 12000, 3380), "工业 3380");
        Check(new TodoRow("A01", "待核对交付", "矿石", ""), "a01 矿石");
    }

    private readonly TextBlock _accountLine = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2,0,0,4) };
    private PlexReport? _plexReport;

    private void ShowAccount()
    {
        var account = _peopleGrid.SelectedItem is OverviewRow { IsCorporation:false } row ? _plexReport?.AccountFor(row.OwnerId) : null;
        _accountLine.Text = account == null ? "— 表示未取得或不适用 · 拷贝图及缺价物品不计入估值 · 账号共享金库单列，未计入角色净值"
            : PlexWindow.AccountText(account, _plexReport?.Price);
    }

    private void UpdateVaults(CharacterStore store, PlexReport report)
    {
        if (store != _services.Characters) return;
        _plexReport = report;
        foreach (var row in _peopleGrid.Items.OfType<OverviewRow>().Where(r => !r.IsCorporation))
        {
            var account = report.AccountFor(row.OwnerId);
            row.VaultQuantity = account?.Vault;
            row.VaultText = account == null ? "未分组" : $"{account.Label} · {PlexWindow.VaultText(account,report.Price)}";
        }
        _peopleGrid.Items.Refresh();
        ShowAccount();
    }

    internal static string TodoTime(string? raw) =>
        DateTimeOffset.TryParse(raw,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.AssumeUniversal,out var dt)
        ?dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"):string.IsNullOrWhiteSpace(raw)?"—":raw;

    public OverviewView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        Loaded += (_,_) =>
        {
            PlexWindow.Changed += UpdateVaults;
            if (_peopleGrid.Items.Count>0) UpdateVaults(_services.Characters,_services.Characters.ReadPlexAccounts());
        };
        Unloaded += (_,_) => PlexWindow.Changed -= UpdateVaults;

        _assets.AutoGeneratingColumn += (_, e) =>
        {
            if (e.PropertyName is "单价" or "估值" && e.Column is DataGridTextColumn col)
                col.Binding = new Binding(e.PropertyName) { StringFormat = "N2" };
        };
        var layout = new Grid { Margin = new Thickness(4) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 顶部按钮栏
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 说明文字
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.2, GridUnitType.Star), MinHeight = 120 }); // 角色与军团总览表
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 90 天趋势折线图
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 技能摘要
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 待办标题
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.0, GridUnitType.Star), MinHeight = 100 }); // 待办表
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 页内状态提示

        // Row 0: 顶部 4 按钮（顺序与文案 1:1 对齐 overview.py）
        var bar = new WrapPanel();
        bar.Children.Add(MakeButton("重读缓存", () => RefreshData(), primary: true));
        bar.Children.Add(MakeButton("记录所选对象今日快照", () => _ = SaveSelectedSnapshotAsync()));
        bar.Children.Add(MakeButton("资产定位", () => _host.NavigateTo("locations")));
        bar.Children.Add(MakeButton("伊甸币分组与金库", () => {
            new PlexWindow(_services.Characters){Owner=Window.GetWindow(this)}.ShowDialog();
        }));
        bar.Children.Add(MakeButton("军团明细", () => _host.NavigateTo("corp-director")));
        Grid.SetRow(bar, 0);
        layout.Children.Add(bar);

        // Row 1: 说明文字
        var hint = _accountLine;
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(hint, 1);
        layout.Children.Add(hint);

        // Row 2: 角色与军团总览表
        ConfigureGrid(_peopleGrid);
        var rightAlign = CreateRightAlignStyle();
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "对象", Binding = new Binding(nameof(OverviewRow.Name)), Width = 140 });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "库存估值", SortMemberPath=nameof(OverviewRow.AssetsValue), Binding = new Binding(nameof(OverviewRow.InventoryText)), Width = 170, ElementStyle = rightAlign });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "已知估值", SortMemberPath=nameof(OverviewRow.TotalValue), Binding = new Binding(nameof(OverviewRow.TotalValueText)), Width = 170, ElementStyle = rightAlign });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "钱包 ISK", SortMemberPath=nameof(OverviewRow.Cash), Binding = new Binding(nameof(OverviewRow.CashText)), Width = 165, ElementStyle = rightAlign });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "共享金库 / ISK（账号单列）", SortMemberPath=nameof(OverviewRow.VaultQuantity), Binding = new Binding(nameof(OverviewRow.VaultText)), Width = 275 });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "实物伊甸币 / ISK（含在库存）", SortMemberPath=nameof(OverviewRow.Plex), Binding = new Binding(nameof(OverviewRow.PlexText)), Width = 235, ElementStyle = rightAlign });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "范围", Binding = new Binding(nameof(OverviewRow.ScopeLabel)), Width = 70 });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "估值范围", Binding = new Binding(nameof(OverviewRow.Coverage)), Width = 182 });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "卖单", SortMemberPath=nameof(OverviewRow.OrdersValue), Binding = new Binding(nameof(OverviewRow.OrdersValueText)), Width = 110, ElementStyle = rightAlign });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "生产中", SortMemberPath=nameof(OverviewRow.RunningJobs), Binding = new Binding(nameof(OverviewRow.RunningText)), Width = 68, ElementStyle = rightAlign });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "未见占用蓝图", SortMemberPath=nameof(OverviewRow.FreeBlueprints), Binding = new Binding(nameof(OverviewRow.FreeText)), Width = 106, ElementStyle = rightAlign });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "工业理论", Binding = new Binding(nameof(OverviewRow.IndustrySkillText)), Width = 76, ElementStyle = rightAlign });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "批量生产学", Binding = new Binding(nameof(OverviewRow.MassProductionSkillText)), Width = 85, ElementStyle = rightAlign });
        _peopleGrid.Columns.Add(new DataGridTextColumn { Header = "高级量产", Binding = new Binding(nameof(OverviewRow.AdvMassProductionSkillText)), Width = 76, ElementStyle = rightAlign });
        _peopleGrid.SelectionChanged += (_, _) => { if (!_bindingOwners) UpdateSelectionDetail(); };
        Grid.SetRow(_peopleGrid, 2);
        layout.Children.Add(_peopleGrid);

        // Row 3: 90 天净值趋势折线图
        var chartBorder = new Border
        {
            Margin = new Thickness(0, 6, 0, 4),
            BorderThickness = new Thickness(1),
            Child = _chartCanvas
        };
        chartBorder.SetResourceReference(Border.BackgroundProperty, "AppBgBrush");
        chartBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");
        _chartCanvas.SizeChanged += (_, _) => RedrawChart();
        Grid.SetRow(chartBorder, 3);
        layout.Children.Add(chartBorder);

        // Row 4: 所选对象技能摘要
        Grid.SetRow(_skillLabel, 4);
        layout.Children.Add(_skillLabel);

        // Row 5: 待办标题
        var todoTitle = new TextBlock
        {
            Text = "选中对象查看明细 · 待办汇总所有对象，时间已换算为本机时间",
            Margin = new Thickness(2, 6, 0, 4)
        };
        Grid.SetRow(todoTitle, 5);
        layout.Children.Add(todoTitle);

        // Row 6: 待办表格（4 列，与 overview.py 严格一致）
        ConfigureGrid(_todoGrid);
        _todoGrid.Columns.Add(new DataGridTextColumn { Header = "所属", Binding = new Binding(nameof(TodoRow.Owner)), Width = 148 });
        _todoGrid.Columns.Add(new DataGridTextColumn { Header = "事项", Binding = new Binding(nameof(TodoRow.Event)), Width = 160 });
        _todoGrid.Columns.Add(new DataGridTextColumn { Header = "对象", Binding = new Binding(nameof(TodoRow.Target)), Width = 260 });
        _todoGrid.Columns.Add(new DataGridTextColumn { Header = "时间（本机）", Binding = new Binding(nameof(TodoRow.LocalTimeText)), Width = 190 });
        foreach(var (label,grid) in new[]{("全部待办",_todoGrid),("资产",_assets),("工业任务",_jobs),("生效技能",_skills)})
        {
            var panel = new DetailPanel(grid, label);
            _panels.Add(grid, panel);
            _details.Items.Add(new TabItem { Header = label, Content = panel });
        }
        _details.SelectionChanged+=(_,e)=>{if(e.OriginalSource==_details)LoadDetails();};
        Grid.SetRow(_details,6);
        layout.Children.Add(_details);

        // Row 7: 页内状态栏
        _statusLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(_statusLabel, 7);
        layout.Children.Add(_statusLabel);

        _skillLabel.TextTrimming = _statusLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        _skillLabel.SetBinding(ToolTipProperty, new Binding("Text") { Source = _skillLabel });
        _statusLabel.SetBinding(ToolTipProperty, new Binding("Text") { Source = _statusLabel });
        layout.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Height < 620;
            chartBorder.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            todoTitle.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            _skillLabel.Visibility = e.NewSize.Height < 380 ? Visibility.Collapsed : Visibility.Visible;
            layout.RowDefinitions[2].MinHeight = compact ? 72 : 120;
            layout.RowDefinitions[6].MinHeight = compact ? 136 : 150;
            _statusLabel.Margin = compact ? new Thickness(0) : new Thickness(2, 6, 0, 0);
        };
        BusinessWorkspace.Band(layout, bar, hint);
        Content = layout;
    }

    internal void SelectActive()
    {
        _peopleGrid.SelectedItem=null;
        RefreshData();
    }

    public void RefreshData()
    {
        var version = Interlocked.Increment(ref _loadVersion);
        _statusLabel.Text = "正在汇总角色和军团...";

        _ = Task.Run(() => BuildOverviewSnapshot(_services)).ContinueWith(t =>
        {
            Dispatcher.Invoke(() =>
            {
                if (version != _loadVersion) return;
                if (t.IsFaulted)
                {
                    var msg = t.Exception?.GetBaseException().Message ?? "汇总失败";
                    _statusLabel.Text = $"汇总失败：{msg}";
                    return;
                }

                var (rows, notes) = t.Result;
                Render(rows, notes);
            });
        });
    }

    private void Render(IReadOnlyList<OverviewRow> rows, IReadOnlyList<TodoRow> notes)
    {
        var prevScope = (_peopleGrid.SelectedItem as OverviewRow)?.Scope ?? $"char:{_host.ActiveCharacterId}";

        _bindingOwners = true;
        try
        {
            BindSorted(_peopleGrid, rows);
            UpdateVaults(_services.Characters, _services.Characters.ReadPlexAccounts());
            _panels[_todoGrid].Bind(notes);
            _peopleGrid.SelectedItem = rows.FirstOrDefault(r => r.Scope == prevScope)
                ?? (_host.ActiveCharacterId == null ? rows.FirstOrDefault() : null);
        }
        finally { _bindingOwners = false; }
        UpdateSelectionDetail();
        if (_peopleGrid.SelectedItem == null)
            _statusLabel.Text = rows.Count == 0 ? "暂无账户数据，请登录并刷新角色数据" : "当前角色尚无资料，请刷新数据。";
    }

    private async void LoadDetails()
    {
        var version = ++_detailVersion;
        var tab = _details.SelectedIndex;
        var owner = _peopleGrid.SelectedItem as OverviewRow;
        if (_detailScope != owner?.Scope)
        {
            foreach (var detail in new[] { _assets, _jobs, _skills }) _panels[detail].Bind(null);
            _detailScope = owner?.Scope;
        }
        if (tab < 1 || owner == null)
        {
            _statusLabel.Text = $"{_peopleGrid.Items.Count} 个对象 · {(_todoGrid.ItemsSource as System.Collections.ICollection)?.Count ?? 0} 项待办";
            return;
        }
        var grid = tab == 1 ? _assets : tab == 2 ? _jobs : _skills;
        if (tab == 3 && owner.IsCorporation) { _statusLabel.Text = "技能按角色记录，请选择个人角色。"; return; }
        var previous = grid.ItemsSource as System.Collections.IList;
        var kind=owner.IsCorporation?"corporation":"character";
        var id=owner.OwnerId;
        _statusLabel.Text=$"正在读取 {owner.Name} 的本地数据…";
        try
        {
            var result=await Task.Run(()=>{
                var store=_services.Characters;
                var module=(owner.IsCorporation?"corp.":"")+(tab==1?"assets":tab==2?"jobs":"skills");
                var stamp=store.SnapshotTimes().GetValueOrDefault((id,module));
                var assets=tab==1?store.GetAssets(id,kind):[];
                var jobs=tab==2?store.GetIndustryJobs(id,kind):[];
                var skills=tab==3?store.GetSkills(id):[];
                var ids=assets.Select(x=>x.TypeId).Concat(jobs.Select(x=>x.BlueprintTypeId)).Concat(skills.Select(x=>x.SkillId));
                var names=new Dictionary<int,string>();
                var prices=new Dictionary<int,double>();
                using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=_services.Db.DbPath,Mode=SqliteOpenMode.ReadOnly}.ToString());
                db.Open();
                foreach(var chunk in ids.Distinct().Chunk(400))
                {
                    using var cmd=db.CreateCommand();
                    cmd.CommandText=$"SELECT type_id,COALESCE(NULLIF(name_zh,''),name_en,'') FROM sde_types WHERE type_id IN ({string.Join(',',chunk)})";
                    using (var reader=cmd.ExecuteReader())
                        while(reader.Read())names[reader.GetInt32(0)]=reader.GetString(1);
                    if (tab != 1) continue;
                    cmd.CommandText=$"SELECT type_id, COALESCE(average_price, adjusted_price, 0) FROM asset_prices WHERE type_id IN ({string.Join(',',chunk)})";
                    using var priceReader=cmd.ExecuteReader();
                    while (priceReader.Read())
                    {
                        var price = priceReader.GetDouble(1);
                        if (price > 0 && double.IsFinite(price)) prices[priceReader.GetInt32(0)] = price;
                    }
                }
                string Name(int type)=>names.GetValueOrDefault(type) is {Length:>0} name?name:$"#{type}";
                double? UnitPrice(int type) => prices.TryGetValue(type, out var price) ? price : null;
                var places=store.AssetPaths(assets,[],names);
                System.Collections.IList rows=tab switch{
                    1=>assets.Select(x=>new AssetDetail(Name(x.TypeId)+x.BlueprintLabel,x.Quantity,x.IsBlueprintCopy?"不估值":prices.ContainsKey(x.TypeId)?"有价":"缺价",x.IsBlueprintCopy?null:UnitPrice(x.TypeId),x.IsBlueprintCopy?0:UnitPrice(x.TypeId)*x.Quantity,places(x.OwnerType,x.OwnerId,x.LocationId,"").Display,EveDealer.Core.Storage.CharacterStore.Hangar(x.LocationFlag),x.LocationId,x.TypeId,x.ItemId)).ToList(),
                    2=>jobs.Select(x=>new JobDetail(Name(x.BlueprintTypeId),GetActivityName(x.ActivityId),x.Status,x.Runs,x.InstallerId,TodoTime(x.EndDate),x.JobId,x.BlueprintTypeId)).ToList(),
                    _=>skills.Select(x=>new SkillDetail(Name(x.SkillId),x.ActiveLevel,x.TrainedLevel,x.SkillPoints,x.SkillId)).ToList()
                };
                bool unchanged = previous != null && previous.Count == rows.Count &&
                    previous.Cast<object>().SequenceEqual(rows.Cast<object>());
                return (rows,stamp,unchanged);
            });
            if(version!=_detailVersion)return;
            if (!result.unchanged) _panels[grid].Bind(result.rows);
            var time=result.stamp>0?DateTimeOffset.FromUnixTimeSeconds(result.stamp).LocalDateTime.ToString("g"):
                result.rows.Count==0?"未同步":"时间未知";
            _statusLabel.Text=$"{owner.ScopeLabel} · {owner.Name}  #{id}   |   {result.rows.Count} 条   |   {time}";
        }
        catch(Exception e){if(version==_detailVersion)_statusLabel.Text="明细刷新失败，请勿依赖旧数据 · "+e.Message;}
    }

    private void UpdateSelectionDetail()
    {
        ShowAccount();
        LoadDetails();
        if (_peopleGrid.SelectedItem is not OverviewRow row)
        {
            _chartPoints = [];
            RedrawChart();
            _skillLabel.Text = "";
            return;
        }

        var snapshotKey = GetSnapshotOwnerId(row);
        var snaps = _services.Characters.GetWealthSnapshots(snapshotKey, days: 90);
        _chartPoints = snaps
            .Select(s => (s.DateUtc, s.TotalWealth))
            .TakeLast(90)
            .ToList();
        RedrawChart();

        if (!row.IsCorporation)
        {
            var parts = new[]
            {
                (SkillIndustry, "工业理论"),
                (SkillMassProduction, "批量生产学"),
                (SkillAdvancedMassProduction, "高级量产技术")
            }.Select(item =>
            {
                var lv = row.Skills.TryGetValue(item.Item1, out var v)
                    ? v.ToString(CultureInfo.InvariantCulture)
                    : "—";
                return $"{item.Item2} {lv}";
            });
            _skillLabel.Text = "个人档案与技能缓存    " + string.Join("    ", parts);
        }
        else
        {
            _skillLabel.Text = "军团 · 同一军团仅汇总一次";
        }
    }

    private async Task SaveSelectedSnapshotAsync()
    {
        if (_peopleGrid.SelectedItem is not OverviewRow row)
            return;

        if (!row.HasValue)
        {
            _statusLabel.Text = "没有可记录的估值，请先同步数据和物价。";
            return;
        }
        if (!row.Complete && MessageBox.Show(Window.GetWindow(this),
            $"{row.Name} 的估值不完整（{row.Coverage}）。只记录已知部分将覆盖该对象当天的净值快照。继续吗？",
            "记录部分估值", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        await _host.RunTaskAsync("记录快照", async (progress, ct) =>
        {
            progress.Report(($"正在记录 {row.Name} 今日净值快照...", 35));
            await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var snap = new WealthSnapshotRow(
                    GetSnapshotOwnerId(row),
                    DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    row.KnownCash ? row.Cash : 0.0,
                    row.AssetsValue,
                    row.OrdersEscrow,
                    row.OrdersValue,
                    row.TotalValue);
                _services.Characters.UpsertWealthSnapshot(snap);
            }, ct);
            progress.Report(($"已记录 {row.Name} 今日快照", 100));
        });

        UpdateSelectionDetail();
    }

    internal static (List<OverviewRow> Rows, List<TodoRow> Notes) BuildOverviewSnapshot(DesktopServices _services)
    {
        var nowUtc = DateTimeOffset.UtcNow;

        // 1. 收集所有角色与军团（同一军团按 corp:{id} 去重）
        var owners = new Dictionary<string, (long OwnerId, bool IsCorp, string Name)>(StringComparer.Ordinal);
        var charProfiles = new Dictionary<long, CharacterProfileRecord>();
        var skillsByScope = new Dictionary<string, IReadOnlyDictionary<int, int>>(StringComparer.Ordinal);
        var times = _services.Characters.SnapshotTimes();
        foreach (var token in _services.Db.ListPilots())
            owners[$"char:{token.CharacterId}"] = (token.CharacterId, false, token.CharacterName);

        foreach (var ch in _services.Characters.ListCharacters())
        {
            charProfiles[ch.CharacterId] = ch;
            var charKey = $"char:{ch.CharacterId}";
            owners[charKey] = (ch.CharacterId, false, string.IsNullOrWhiteSpace(ch.Name) ? charKey : ch.Name);

            if (ch.CorporationId > 0)
            {
                var corpKey = $"corp:{ch.CorporationId}";
                var corpName = string.IsNullOrWhiteSpace(ch.CorporationName) ? corpKey : ch.CorporationName;
                if (!owners.TryGetValue(corpKey, out var existing) || existing.Name == corpKey)
                    owners[corpKey] = (ch.CorporationId, true, corpName);
            }

            var skRows = _services.Characters.GetSkills(ch.CharacterId);
            if (skRows.Count > 0)
            {
                var map = new Dictionary<int, int>(skRows.Count);
                foreach (var s in skRows)
                    map[s.SkillId] = s.ActiveLevel;
                skillsByScope[charKey] = map;
            }
        }

        // 2. 读取资产、蓝图、工业任务、活跃订单与全服缓存价格
        var allAssets = _services.Characters.GetAssets();
        var allBlueprints = _services.Characters.GetBlueprints();
        var allJobs = _services.Characters.GetIndustryJobs();
        var activeOrders = _services.Characters.GetCharacterOrders(activeOnly: true).Where(o=>!o.IsCorporation).ToList();
        var priceMap = LoadMarketPriceMap(_services);

        foreach (var a in allAssets)
            EnsureOwner(owners, a.OwnerType, a.OwnerId);
        foreach (var b in allBlueprints)
            EnsureOwner(owners, b.OwnerType, b.OwnerId);
        foreach (var j in allJobs)
            EnsureOwner(owners, j.OwnerType, j.OwnerId);

        // 3. 统计工业任务：待核对交付提醒、进行中数量、被占用蓝图 ID
        var notices = new List<TodoRow>();
        var runningCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var busyBlueprints = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);

        foreach (var j in allJobs)
        {
            var status = (j.Status ?? "").Trim().ToLowerInvariant();
            if (status is not ("active" or "ready" or "paused"))
                continue;

            var scope = NormalizeScope(j.OwnerType, j.OwnerId);
            if (scope is null) continue;

            if (!busyBlueprints.TryGetValue(scope, out var busySet))
            {
                busySet = [];
                busyBlueprints[scope] = busySet;
            }
            busySet.Add(j.BlueprintId);

            var hrs = HoursUntil(j.EndDate, nowUtc);
            if (status == "ready" || (status == "active" && hrs.HasValue && hrs.Value <= 0))
            {
                var ownerName = owners.TryGetValue(scope, out var o) ? o.Name : scope;
                var target = $"{GetActivityName(j.ActivityId)} #{j.JobId}";
                var timeText = TodoTime(j.EndDate);
                notices.Add(new TodoRow(ownerName, "待核对交付", target, timeText));
            }
            else if (status == "active")
            {
                runningCount[scope] = runningCount.GetValueOrDefault(scope) + 1;
            }
        }

        // 4. 军团建筑 72 小时内燃料预警（若数据库存在 corp_structures 表）
        AppendCorpStructureFuelNotices(_services, owners, notices, nowUtc);

        // 5. 未见占用蓝图计数
        var freeBlueprintCount = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var b in allBlueprints)
        {
            var scope = NormalizeScope(b.OwnerType, b.OwnerId);
            if (scope is null) continue;

            if (busyBlueprints.TryGetValue(scope, out var busySet) && busySet.Contains(b.ItemId))
                continue;
            freeBlueprintCount[scope] = freeBlueprintCount.GetValueOrDefault(scope) + 1;
        }

        // 6. 按 scope 汇总资产估值
        var assetsValueByScope = new Dictionary<string, double>(StringComparer.Ordinal);
        var plex = new Dictionary<string,long>();
        var missingPrices = new Dictionary<string, int>();
        var jobOwners = allJobs.Select(j => NormalizeScope(j.OwnerType,j.OwnerId)).ToHashSet();
        var blueprintOwners = allBlueprints.Select(b => NormalizeScope(b.OwnerType,b.OwnerId)).ToHashSet();
        foreach (var a in allAssets)
        {
            if (a.Quantity <= 0) continue;
            var scope = NormalizeScope(a.OwnerType, a.OwnerId);
            if (scope is null) continue;

            if (a.IsBlueprintCopy) continue;
            if (a.TypeId == 44992) plex[scope] = plex.GetValueOrDefault(scope) + a.Quantity;
            if (priceMap.TryGetValue(a.TypeId, out var unitPrice) && double.IsFinite(unitPrice) && unitPrice > 0)
                assetsValueByScope[scope] = assetsValueByScope.GetValueOrDefault(scope) + unitPrice * a.Quantity;
            else
                missingPrices[scope] = missingPrices.GetValueOrDefault(scope) + 1;
        }

        // 7. 按角色汇总卖单与买单托管估值
        var sellOrdersByChar = new Dictionary<long, double>();
        var buyEscrowByChar = new Dictionary<long, double>();
        foreach (var o in activeOrders)
        {
            var val = o.Price * o.VolumeRemain;
            if (o.IsBuyOrder)
                buyEscrowByChar[o.CharacterId] = buyEscrowByChar.GetValueOrDefault(o.CharacterId) + val;
            else
                sellOrdersByChar[o.CharacterId] = sellOrdersByChar.GetValueOrDefault(o.CharacterId) + val;
        }

        // 8. 组装总览行（角色与军团分开估值，同一军团仅一行）
        var rows = new List<OverviewRow>(owners.Count);
        foreach (var (scope, meta) in owners)
        {
            var assetsVal = assetsValueByScope.GetValueOrDefault(scope);
            double cash = 0;
            bool knownCash = false;
            double sellVal = 0;
            double escrowVal = 0;

            if (!meta.IsCorp)
            {
                if (charProfiles.TryGetValue(meta.OwnerId, out var prof))
                {
                    cash = prof.WalletBalance;

                    knownCash = cash != 0 || times.ContainsKey((meta.OwnerId, "wallet"));
                }
                sellVal = sellOrdersByChar.GetValueOrDefault(meta.OwnerId);
                escrowVal = buyEscrowByChar.GetValueOrDefault(meta.OwnerId);
            }

            bool Synced(string module) => times.ContainsKey((meta.OwnerId, meta.IsCorp ? "corp." + module : module));
            var totalVal = assetsVal + sellVal + (knownCash ? cash : 0.0);
            var skills = skillsByScope.TryGetValue(scope, out var sk)
                ? sk
                : (IReadOnlyDictionary<int, int>)new Dictionary<int, int>();

            rows.Add(new OverviewRow(
                Scope: scope,
                OwnerId: meta.OwnerId,
                IsCorporation: meta.IsCorp,
                Name: meta.Name,
                ScopeLabel: meta.IsCorp ? "军团" : "角色",
                TotalValue: totalVal,
                Cash: cash,
                KnownCash: knownCash,
                AssetsValue: assetsVal,
                OrdersEscrow: escrowVal,
                OrdersValue: sellVal,
                RunningJobs: runningCount.GetValueOrDefault(scope),
                FreeBlueprints: freeBlueprintCount.GetValueOrDefault(scope),
                Orders: meta.IsCorp ? 0 : activeOrders.Count(o => o.CharacterId == meta.OwnerId),
                KnownAssets: Synced("assets") || assetsValueByScope.ContainsKey(scope) || missingPrices.ContainsKey(scope),
                MissingPrices: missingPrices.GetValueOrDefault(scope),
                KnownJobs: Synced("jobs") || jobOwners.Contains(scope),
                KnownBlueprints: Synced("blueprints") || blueprintOwners.Contains(scope),
                KnownOrders: !meta.IsCorp && (Synced("orders") || sellOrdersByChar.ContainsKey(meta.OwnerId) || buyEscrowByChar.ContainsKey(meta.OwnerId)),
                Skills: skills, AssetFailed: Synced("assets.failed") || Synced("assets.cancelled"), Plex: plex.GetValueOrDefault(scope),
                PlexValue: priceMap.TryGetValue(44992,out var ask) ? plex.GetValueOrDefault(scope)*ask : null));
        }

        return (rows, notices);
    }

    private static Dictionary<int, double> LoadMarketPriceMap(DesktopServices _services)
    {
        var map = new Dictionary<int, double>();
        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = _services.Db.DbPath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString();
            using var conn = new SqliteConnection(cs);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT type_id, COALESCE(average_price, adjusted_price, 0) FROM asset_prices;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                map[r.GetInt32(0)] = r.GetDouble(1);
        }
        catch
        {
            // 没有价格时只展示数量，并将对应记录标为缺价。
        }
        return map;
    }

    private static void AppendCorpStructureFuelNotices(DesktopServices _services,
        Dictionary<string, (long OwnerId, bool IsCorp, string Name)> owners,
        List<TodoRow> notices,
        DateTimeOffset nowUtc)
    {
        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = _services.Db.DbPath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString();
            using var conn = new SqliteConnection(cs);
            conn.Open();

            using (var chk = conn.CreateCommand())
            {
                chk.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='corp_structures' LIMIT 1;";
                if (chk.ExecuteScalar() is null) return;
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT corporation_id, name, structure_id, fuel_expires FROM corp_structures;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(0)) continue;
                var corpId = r.GetInt64(0);
                var name = r.IsDBNull(1) ? "" : r.GetString(1);
                var structureId = r.IsDBNull(2) ? 0L : r.GetInt64(2);
                var fuelExpires = r.IsDBNull(3) ? "" : r.GetString(3);

                var corpKey = $"corp:{corpId}";
                if (!owners.ContainsKey(corpKey))
                    owners[corpKey] = (corpId, true, corpKey);

                var h = HoursUntil(fuelExpires, nowUtc);
                if (h.HasValue && h.Value <= 72.0)
                {
                    var label = h.Value <= 0 ? "燃料到期" : $"燃料剩余 {h.Value:F1} 小时";
                    var target = string.IsNullOrWhiteSpace(name) ? structureId.ToString(CultureInfo.InvariantCulture) : name;
                    notices.Add(new TodoRow(owners[corpKey].Name, label, target, TodoTime(fuelExpires)));
                }
            }
        }
        catch
        {
            // 尚未建表或字段不匹配时静默跳过
        }
    }

    private void RedrawChart()
    {
        _chartCanvas.Children.Clear();

        var w = Math.Max(300.0, _chartCanvas.ActualWidth);
        var h = Math.Max(90.0, _chartCanvas.ActualHeight > 0 ? _chartCanvas.ActualHeight : _chartCanvas.Height);

        if (_chartPoints.Count == 0)
        {
            var empty = new TextBlock { Text = "当前周期暂无数据", FontSize = 12 };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Canvas.SetLeft(empty, 18);
            Canvas.SetTop(empty, 30);
            _chartCanvas.Children.Add(empty);
            return;
        }

        var hi = _chartPoints.Max(p => p.Value);
        var lo = _chartPoints.Min(p => p.Value);
        var span = hi > lo ? hi - lo : 1.0;

        var pts = new PointCollection(_chartPoints.Count);
        for (var i = 0; i < _chartPoints.Count; i++)
        {
            var x = 18.0 + (w - 36.0) * i / Math.Max(1, _chartPoints.Count - 1);
            var y = h - 28.0 - (h - 60.0) * (_chartPoints[i].Value - lo) / span;
            pts.Add(new Point(x, y));
        }

        if (pts.Count > 1)
        {
            var line = new Polyline
            {
                Points = pts,
                StrokeThickness = 2
            };
            line.SetResourceReference(Shape.StrokeProperty, "ProgressBrush");
            _chartCanvas.Children.Add(line);
        }

        var lastPt = pts[^1];
        var dot = new Ellipse { Width = 6, Height = 6 };
        dot.SetResourceReference(Shape.FillProperty, "ProgressBrush");
        Canvas.SetLeft(dot, lastPt.X - 3);
        Canvas.SetTop(dot, lastPt.Y - 3);
        _chartCanvas.Children.Add(dot);

        var lastVal = _chartPoints[^1].Value;
        var header = new TextBlock
        {
            Text = $"ISK    最新 {lastVal:N2}     最低 {lo:N2}     最高 {hi:N2}     {_chartPoints.Count} 个记录日",
            FontSize = 12
        };
        header.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Canvas.SetLeft(header, 18);
        Canvas.SetTop(header, 6);
        _chartCanvas.Children.Add(header);

        var leftDate = new TextBlock { Text = _chartPoints[0].Date, FontSize = 11 };
        leftDate.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Canvas.SetLeft(leftDate, 18);
        Canvas.SetTop(leftDate, h - 20);
        _chartCanvas.Children.Add(leftDate);

        var rightDate = new TextBlock { Text = _chartPoints[^1].Date, FontSize = 11 };
        rightDate.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        rightDate.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(rightDate, Math.Max(18, w - 18 - rightDate.DesiredSize.Width));
        Canvas.SetTop(rightDate, h - 20);
        _chartCanvas.Children.Add(rightDate);
    }

    private static long GetSnapshotOwnerId(OverviewRow row) =>
        row.IsCorporation ? -Math.Abs(row.OwnerId) : row.OwnerId;

    private static void EnsureOwner(
        Dictionary<string, (long OwnerId, bool IsCorp, string Name)> owners,
        string? ownerType,
        long ownerId)
    {
        var scope = NormalizeScope(ownerType, ownerId);
        if (scope is null || owners.ContainsKey(scope)) return;
        var isCorp = scope.StartsWith("corp:", StringComparison.Ordinal);
        owners[scope] = (ownerId, isCorp, scope);
    }

    private static string? NormalizeScope(string? ownerType, long ownerId)
    {
        if (ownerId <= 0) return null;
        var t = (ownerType ?? "").Trim().ToLowerInvariant();
        if (t is "character" or "char") return $"char:{ownerId}";
        if (t is "corporation" or "corp") return $"corp:{ownerId}";
        return null;
    }

    private static double? HoursUntil(string? isoUtc, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(isoUtc)) return null;
        if (DateTimeOffset.TryParse(
                isoUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dt))
        {
            return (dt - nowUtc).TotalHours;
        }
        return null;
    }

    private static string GetActivityName(int activityId) => activityId switch
    {
        1 => "制造",
        3 => "时间效率研究",
        4 => "材料效率研究",
        5 => "拷贝",
        7 => "逆向工程",
        8 => "发明",
        9 or 11 => "反应",
        _ => "工业"
    };

    private static void ConfigureGrid(DataGrid grid)
    {
        grid.IsReadOnly = true;
        grid.AutoGenerateColumns = false;
        grid.CanUserAddRows = false;
        grid.CanUserDeleteRows = false;
        grid.SelectionMode = DataGridSelectionMode.Single;
        grid.SelectionUnit = DataGridSelectionUnit.FullRow;
    }

    private static Style CreateRightAlignStyle()
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        style.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right));
        return style;
    }

    private static Button MakeButton(string text, Action onClick, bool primary = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0) };
        if (primary) b.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        b.Click += (_, _) => onClick();
        return b;
    }
}
