using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EveDealer.Core.Models;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「工业制造 → 工业项目」页面（desktop/main.py jobs_tab &amp; app/inventory.py jobs_view &amp; app/planner.py active_job_timeline）：
/// 顶部操作与筛选栏（从 ESI 刷新、范围、状态、活动、时间线、重置筛选、缓存/登录提示）+
/// 工业项目明细表（物品名称含图标、蓝图、活动、流程、剩余时间/进度、状态、地点、安装者、费用、开始时间、结束时间）+
/// 底部统计汇总栏（总数、各状态计数、总费用、活动分布、最后结束时间）。
/// </summary>
public sealed class IndustryJobsView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    private readonly System.Windows.Threading.DispatcherTimer _clock=new(){Interval=TimeSpan.FromSeconds(30)};
    private List<IndustryJobRowVm> _rows=[];
    private bool _hasLogin;
    private readonly Button _refreshEsiButton = new() { Content = "从 ESI 刷新" };
    private readonly ComboBox _scopeCombo = new() { Width = 178 };
    private readonly ComboBox _statusCombo = new() { Width = 96 };
    private readonly ComboBox _activityCombo = new() { Width = 140 };
    private readonly Button _timelineButton = new() { Content = "时间线", Margin = new Thickness(8, 0, 0, 0) };
    private readonly Button _resetButton = new() { Content = "重置筛选", Margin = new Thickness(6, 0, 0, 0) };
    private readonly TextBlock _hintText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(10, 0, 0, 0),
        TextTrimming = TextTrimming.CharacterEllipsis,
        Text = ""
    };

    private readonly DataGrid _grid = new()
    {
        AutoGenerateColumns = false,
        IsReadOnly = true,
        CanUserAddRows = false,
        CanUserDeleteRows = false,
        SelectionMode = DataGridSelectionMode.Single,
        HeadersVisibility = DataGridHeadersVisibility.Column,
        GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        RowHeight = 28
    };

    private readonly TextBlock _summaryCountText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _summaryCostText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
    private readonly TextBlock _summaryActivityText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
    private readonly TextBlock _summaryEndText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };

    private readonly Dictionary<string, DataGridColumn> _columnsByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _columnBaseTitles = new(StringComparer.Ordinal)
    {
        ["product_name"] = "物品名称",
        ["blueprint_name"] = "蓝图",
        ["activity_name"] = "活动",
        ["runs"] = "流程",
        ["remaining"] = "剩余时间 / 进度",
        ["status_label"] = "状态",
        ["facility_name"] = "地点",
        ["installer_name"] = "安装者",
        ["cost"] = "费用",
        ["start_date"] = "开始时间",
        ["end_date"] = "结束时间"
    };

    private bool _suppressFilters;
    private bool _timelineMode;
    private string? _sortKey;
    private bool _sortDesc;

    private sealed record FilterOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record ActivityOption(int? ActivityId, string Label)
    {
        public override string ToString() => Label;
    }

    public sealed record IndustryJobRowVm(
        long JobId,
        int IconTypeId,
        string ProductName,
        string BlueprintName,
        int ActivityId,
        string ActivityName,
        int Runs,
        string RemainingAndProgress,
        double RemainingSortKey,
        string StatusCode,
        string StatusLabel,
        string FacilityName,
        string InstallerName,
        double Cost,
        string CostDisplay,
        string StartDateDisplay,
        DateTimeOffset? StartDateUtc,
        string EndDateDisplay,
        DateTimeOffset? EndDateUtc)
    {
        internal IndustryJobRow Source {get;init;}=null!;
        internal Func<int,BitmapImage?>? IconLoader {get;init;}
        public BitmapImage? Icon=>IconLoader?.Invoke(IconTypeId);
    }

    public IndustryJobsView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        InitFilters();

        var root = new Grid { Margin = new Thickness(8) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 1. 顶部筛选与操作栏（对照 main.py jbar）
        var topBar = BuildTopBar();
        Grid.SetRow(topBar, 0);
        root.Children.Add(topBar);

        // 2. 工业项目明细表（对照 main.py jobs_tree）
        BuildGridColumns();
        _grid.Sorting += OnGridSorting;
        Grid.SetRow(_grid, 1);
        root.Children.Add(_grid);

        // 3. 底部统计汇总栏
        var summaryBar = BuildSummaryBar();
        Grid.SetRow(summaryBar, 2);
        root.Children.Add(summaryBar);

        BusinessWorkspace.Band(root, topBar);
        Content = root;
        _clock.Tick+=(_,_)=>{
            if(Window.GetWindow(this) is {IsActive:true,WindowState:not WindowState.Minimized})
                UpdateProgress(DateTimeOffset.UtcNow);
        };
        IsVisibleChanged+=(_,_)=>{
            _clock.IsEnabled=IsVisible && _rows.Any(x=>x.StatusCode=="active");
            if(_clock.IsEnabled)UpdateProgress(DateTimeOffset.UtcNow);
        };
        Unloaded+=(_,_)=>_clock.Stop();
    }

    private void InitFilters()
    {
        _suppressFilters = true;
        try
        {

            _statusCombo.Items.Add(new FilterOption("all", "全部"));
            _statusCombo.Items.Add(new FilterOption("active", "进行中"));
            _statusCombo.Items.Add(new FilterOption("ready", "待交付"));
            _statusCombo.Items.Add(new FilterOption("paused", "已暂停"));
            _statusCombo.Items.Add(new FilterOption("delivered", "已交付"));
            _statusCombo.Items.Add(new FilterOption("cancelled", "已取消"));
            _statusCombo.Items.Add(new FilterOption("reverted", "已回退"));
            _statusCombo.SelectedIndex = 0;

            _activityCombo.Items.Add(new ActivityOption(null, "全部活动"));
            _activityCombo.Items.Add(new ActivityOption(1, "制造"));
            _activityCombo.Items.Add(new ActivityOption(4, "材料效率研究 (ME)"));
            _activityCombo.Items.Add(new ActivityOption(3, "时间效率研究 (TE)"));
            _activityCombo.Items.Add(new ActivityOption(5, "拷贝"));
            _activityCombo.Items.Add(new ActivityOption(8, "发明"));
            _activityCombo.Items.Add(new ActivityOption(9, "反应"));
            _activityCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressFilters = false;
        }
    }

    private UIElement BuildTopBar()
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };

        _refreshEsiButton.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        _refreshEsiButton.Click += OnRefreshFromEsiClick;
        bar.Children.Add(_refreshEsiButton);

        bar.Children.Add(CreateFieldLabel("范围", new Thickness(10, 0, 4, 0)));
        _scopeCombo.SelectionChanged += (_, _) => OnFilterChanged(reload:true);
        bar.Children.Add(_scopeCombo);

        bar.Children.Add(CreateFieldLabel("状态", new Thickness(10, 0, 4, 0)));
        _statusCombo.SelectionChanged += (_, _) => OnFilterChanged();
        bar.Children.Add(_statusCombo);

        bar.Children.Add(CreateFieldLabel("活动", new Thickness(10, 0, 4, 0)));
        _activityCombo.SelectionChanged += (_, _) => OnFilterChanged();
        bar.Children.Add(_activityCombo);

        _timelineButton.Click += (_, _) => ShowTimeline();
        bar.Children.Add(_timelineButton);

        _resetButton.Click += (_, _) => ResetFilters();
        bar.Children.Add(_resetButton);

        _hintText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        bar.Children.Add(_hintText);

        return bar;
    }

    private static TextBlock CreateFieldLabel(string text, Thickness margin) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = margin
    };

    private UIElement BuildSummaryBar()
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 6, 0, 0)
        };
        border.SetResourceReference(Border.BackgroundProperty, "PanelBgBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");

        _summaryCostText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        _summaryActivityText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _summaryEndText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var panel = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(_summaryCountText);
        panel.Children.Add(_summaryCostText);
        panel.Children.Add(_summaryActivityText);
        panel.Children.Add(_summaryEndText);

        border.Child = panel;
        return border;
    }

    private void BuildGridColumns()
    {
        var leftAlignStyle = new Style(typeof(TextBlock));
        leftAlignStyle.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        leftAlignStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));

        var rightAlignStyle = new Style(typeof(TextBlock));
        rightAlignStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        rightAlignStyle.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));

        var centerAlignStyle = new Style(typeof(TextBlock));
        centerAlignStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Center));
        centerAlignStyle.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));

        // 1. 物品名称（图标 + 名称，对应 main.py #0 树列）
        var productCol = new DataGridTemplateColumn
        {
            Header = _columnBaseTitles["product_name"],
            SortMemberPath = "product_name",
            CanUserSort = true,
            Width = new DataGridLength(210)
        };
        var rowPanel = new FrameworkElementFactory(typeof(DockPanel));
        rowPanel.SetValue(FrameworkElement.MarginProperty, new Thickness(5,0,4,0));
        rowPanel.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        rowPanel.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);

        var imgFactory = new FrameworkElementFactory(typeof(Image));
        imgFactory.SetBinding(Image.SourceProperty, new Binding(nameof(IndustryJobRowVm.Icon)));
        imgFactory.SetValue(FrameworkElement.WidthProperty, 20.0);
        imgFactory.SetValue(FrameworkElement.HeightProperty, 20.0);
        imgFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        imgFactory.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.HighQuality);
        rowPanel.AppendChild(imgFactory);

        var nameText = new FrameworkElementFactory(typeof(TextBlock));
        nameText.SetBinding(TextBlock.TextProperty, new Binding(nameof(IndustryJobRowVm.ProductName)));
        nameText.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        nameText.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        nameText.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Left);
        nameText.SetBinding(TextBlock.ForegroundProperty, new Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(DataGridCell), 1) });
        nameText.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(IndustryJobRowVm.ProductName)));
        rowPanel.AppendChild(nameText);

        productCol.CellTemplate = new DataTemplate { VisualTree = rowPanel };
        AddTrackedColumn("product_name", productCol);

        // 2. 蓝图
        AddTrackedColumn("blueprint_name", new DataGridTextColumn
        {
            Header = _columnBaseTitles["blueprint_name"],
            SortMemberPath = "blueprint_name",
            Binding = new Binding(nameof(IndustryJobRowVm.BlueprintName)),
            ElementStyle = leftAlignStyle,
            Width = new DataGridLength(180)
        });

        // 3. 活动
        AddTrackedColumn("activity_name", new DataGridTextColumn
        {
            Header = _columnBaseTitles["activity_name"],
            SortMemberPath = "activity_name",
            Binding = new Binding(nameof(IndustryJobRowVm.ActivityName)),
            ElementStyle = centerAlignStyle,
            Width = new DataGridLength(120)
        });

        // 4. 流程
        AddTrackedColumn("runs", new DataGridTextColumn
        {
            Header = _columnBaseTitles["runs"],
            SortMemberPath = "runs",
            Binding = new Binding(nameof(IndustryJobRowVm.Runs)) { StringFormat = "N0" },
            ElementStyle = rightAlignStyle,
            Width = new DataGridLength(64)
        });

        // 5. 剩余时间 / 进度
        AddTrackedColumn("remaining", new DataGridTextColumn
        {
            Header = _columnBaseTitles["remaining"],
            SortMemberPath = "remaining",
            Binding = new Binding(nameof(IndustryJobRowVm.RemainingAndProgress)),
            ElementStyle = leftAlignStyle,
            Width = new DataGridLength(145)
        });

        // 6. 状态
        AddTrackedColumn("status_label", new DataGridTextColumn
        {
            Header = _columnBaseTitles["status_label"],
            SortMemberPath = "status_label",
            Binding = new Binding(nameof(IndustryJobRowVm.StatusLabel)),
            ElementStyle = centerAlignStyle,
            Width = new DataGridLength(76)
        });

        // 7. 地点
        AddTrackedColumn("facility_name", new DataGridTextColumn
        {
            Header = _columnBaseTitles["facility_name"],
            SortMemberPath = "facility_name",
            Binding = new Binding(nameof(IndustryJobRowVm.FacilityName)),
            MinWidth = 144,
            ElementStyle = leftAlignStyle,
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });

        // 8. 安装者
        AddTrackedColumn("installer_name", new DataGridTextColumn
        {
            Header = _columnBaseTitles["installer_name"],
            SortMemberPath = "installer_name",
            Binding = new Binding(nameof(IndustryJobRowVm.InstallerName)),
            ElementStyle = leftAlignStyle,
            Width = new DataGridLength(115)
        });

        // 9. 费用
        AddTrackedColumn("cost", new DataGridTextColumn
        {
            Header = _columnBaseTitles["cost"],
            SortMemberPath = "cost",
            Binding = new Binding(nameof(IndustryJobRowVm.CostDisplay)),
            ElementStyle = rightAlignStyle,
            Width = new DataGridLength(108)
        });

        // 10. 开始时间
        AddTrackedColumn("start_date", new DataGridTextColumn
        {
            Header = _columnBaseTitles["start_date"],
            SortMemberPath = "start_date",
            Binding = new Binding(nameof(IndustryJobRowVm.StartDateDisplay)),
            ElementStyle = centerAlignStyle,
            Width = new DataGridLength(122)
        });

        // 11. 结束时间
        AddTrackedColumn("end_date", new DataGridTextColumn
        {
            Header = _columnBaseTitles["end_date"],
            SortMemberPath = "end_date",
            Binding = new Binding(nameof(IndustryJobRowVm.EndDateDisplay)),
            ElementStyle = centerAlignStyle,
            Width = new DataGridLength(122)
        });
    }

    private void AddTrackedColumn(string key, DataGridColumn column)
    {
        if (key is "cost" or "start_date" or "end_date") column.MinWidth = 125;
        else if (key is "status_label" or "runs") column.MinWidth = 55;
        else if (key is "activity_name" or "installer_name") column.MinWidth = 86;
        else if (key is "remaining" or "blueprint_name") column.MinWidth = 126;
        else if (key == "product_name") column.MinWidth = 154;
        _columnsByKey[key] = column;
        _grid.Columns.Add(column);
    }

    internal void SelectActive() => ReloadJobs(false);
    public void RefreshData() => ReloadJobs(true);

    private void ReloadJobs(bool keepSelection)
    {
        _suppressFilters = true;
        try { ScopeOption.Bind(_scopeCombo, _services, _host.ActiveCharacterId, keepSelection); }
        finally { _suppressFilters = false; }
        LoadJobs();
    }
    private void OnFilterChanged(bool reload=false)
    {
        if (_suppressFilters)
            return;
        _timelineMode = false;
        if(reload)LoadJobs(); else RenderJobs();
    }

    private void ResetFilters()
    {
        _suppressFilters = true;
        try
        {
            _scopeCombo.SelectedIndex = 0;
            _statusCombo.SelectedIndex = 0;
            _activityCombo.SelectedIndex = 0;
            _timelineMode = false;
            _sortKey = null;
            _sortDesc = false;
        }
        finally
        {
            _suppressFilters = false;
        }
        UpdateColumnSortHeaders();
        LoadJobs();
    }

    private void ShowTimeline()
    {
        _timelineMode = true;
        _sortKey = "end_date";
        _sortDesc = false;
        UpdateColumnSortHeaders();
        RenderJobs();
    }

    private void OnGridSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var key = e.Column.SortMemberPath;
        if (string.IsNullOrEmpty(key) || !_columnBaseTitles.ContainsKey(key))
            return;

        if (string.Equals(_sortKey, key, StringComparison.Ordinal))
        {
            if (!_sortDesc)
                _sortDesc = true;
            else
            {
                _sortKey = null;
                _sortDesc = false;
            }
        }
        else
        {
            _sortKey = key;
            _sortDesc = false;
        }

        UpdateColumnSortHeaders();
        RenderJobs();
    }

    private void UpdateColumnSortHeaders()
    {
        foreach (var (key, col) in _columnsByKey)
        {
            var baseTitle = _columnBaseTitles[key];
            if (string.Equals(_sortKey, key, StringComparison.Ordinal))
                col.Header = baseTitle + (_sortDesc ? " ▼" : " ▲");
            else
                col.Header = baseTitle;
        }
    }

    private void LoadJobs()
    {
        try
        {
            _clock.Stop();
            _rows=[];
            _grid.ItemsSource=null;
            if(_scopeCombo.SelectedItem is not ScopeOption scope)return;
            var filtered=_services.Characters.GetIndustryJobs(scope.OwnerId,scope.OwnerType);
        if(scope.OwnerType==null)
            filtered=filtered.GroupBy(j=>j.JobId).Select(g=>g.OrderBy(j=>j.Status=="unconfirmed")
                .ThenByDescending(j=>j.Status is "delivered" or "cancelled" or "reverted").ThenByDescending(j=>j.CostKnown).First()).ToArray();
            var nowUtc = DateTimeOffset.UtcNow;
            var typeIds = new HashSet<int>();
            var locationIds = new HashSet<long>();
            var installerIds = new HashSet<long>();
            foreach (var j in filtered)
            {
                if (j.BlueprintTypeId > 0) typeIds.Add(j.BlueprintTypeId);
                if (j.ProductTypeId.HasValue && j.ProductTypeId.Value > 0) typeIds.Add(j.ProductTypeId.Value);
                if (j.FacilityId > 0) locationIds.Add(j.FacilityId);
                if (j.StationId > 0) locationIds.Add(j.StationId);
                if (j.InstallerId > 0) installerIds.Add(j.InstallerId);
            }

            var typeNames = LoadTypeNames(typeIds);
            var locationNames = ResolveLocationNames(locationIds);
            var installerNames = ResolveInstallerNames(installerIds);

            var rows = new List<IndustryJobRowVm>(filtered.Count);
            foreach (var j in filtered)
            {
                var startUtc = ParseIsoUtc(j.StartDate);
                var endUtc = ParseIsoUtc(j.EndDate);
                var normStatus = NormalizeEffectiveStatus(j, nowUtc);

                var bpName = ResolveTypeName(j.BlueprintTypeId, typeNames);
                var prodName = j.ProductTypeId.HasValue && j.ProductTypeId.Value > 0
                    ? ResolveTypeName(j.ProductTypeId.Value, typeNames)
                    : bpName;

                var iconTypeId = j.ProductTypeId.HasValue && j.ProductTypeId.Value > 0
                    ? j.ProductTypeId.Value
                    : j.BlueprintTypeId;

                var (remainingText, remainingSort) = FormatRemainingAndProgress(j, normStatus, startUtc, endUtc, nowUtc);

                var facilityName = ResolveFacilityDisplay(j.FacilityId, j.StationId, locationNames);
                var installerName = installerNames.TryGetValue(j.InstallerId, out var inst) && !string.IsNullOrWhiteSpace(inst)
                    ? inst
                    : (j.InstallerId > 0 ? $"角色 #{j.InstallerId}" : "—");

                rows.Add(new IndustryJobRowVm(
                    j.JobId,
                    iconTypeId,
                    prodName,
                    bpName,
                    j.ActivityId,
                    GetActivityLabel(j.ActivityId)+j.RunNote,
                    j.Runs,
                    remainingText,
                    remainingSort,
                    normStatus,
                    GetStatusLabel(normStatus),
                    facilityName,
                    installerName,
                    j.Cost,
                    j.CostKnown?FormatIsk(j.Cost):"未知",
                    FormatDateTimeDisplay(startUtc, j.StartDate),
                    startUtc,
                    FormatDateTimeDisplay(endUtc, j.EndDate),
                    endUtc){Source=j,IconLoader=_services.GetIconImage});
            }

            _rows=rows;
            _hasLogin=_services.Db.ListPilots().Count>0;
            RenderJobs();
            _clock.IsEnabled=IsVisible && rows.Any(r=>r.StatusCode=="active");
        }
        catch (Exception ex)
        {
            _hintText.Text = $"读取工业项目失败：{ex.Message}";
        }
    }

    internal void UpdateProgress(DateTimeOffset now)
    {
        bool changed=false;
        for(int i=0;i<_rows.Count;i++)
        {
            var row=_rows[i];
            if(row.StatusCode!="active")continue;
            string status=NormalizeEffectiveStatus(row.Source,now);
            var (text,remaining)=FormatRemainingAndProgress(row.Source,status,row.StartDateUtc,row.EndDateUtc,now);
            if(text==row.RemainingAndProgress && status==row.StatusCode)continue;
            _rows[i]=row with {StatusCode=status,StatusLabel=GetStatusLabel(status),
                RemainingAndProgress=text,RemainingSortKey=remaining};
            changed=true;
        }
        if(changed)RenderJobs();
        if(!_rows.Any(r=>r.StatusCode=="active"))_clock.Stop();
    }

    private void RenderJobs()
    {
        if(_scopeCombo.SelectedItem is not ScopeOption scope || _statusCombo.SelectedItem is not FilterOption filter ||
            _activityCombo.SelectedItem is not ActivityOption activity)return;
        var selected=(_grid.SelectedItem as IndustryJobRowVm)?.JobId;
        var rows=ApplySorting(_rows.Where(r=>
            (activity.ActivityId==null || activity.ActivityId==r.ActivityId) &&
            (_timelineMode?r.StatusCode is "active" or "ready" or "paused":filter.Key=="all" || filter.Key==r.StatusCode)).ToList());
        _grid.ItemsSource=rows;
        if(selected.HasValue)_grid.SelectedItem=rows.FirstOrDefault(r=>r.JobId==selected);
        UpdateHintAndSummary(rows,scope,filter,activity);
    }

    private List<IndustryJobRowVm> ApplySorting(List<IndustryJobRowVm> rows)
    {
        if (string.IsNullOrEmpty(_sortKey))
        {
            if (_timelineMode)
            {
                return rows
                    .OrderBy(r => r.EndDateUtc ?? DateTimeOffset.MaxValue)
                    .ThenBy(r => r.JobId)
                    .ToList();
            }

            return rows
                .OrderBy(r => GetStatusSortOrder(r.StatusCode))
                .ThenBy(r => r.EndDateUtc ?? DateTimeOffset.MaxValue)
                .ThenBy(r => r.JobId)
                .ToList();
        }

        IOrderedEnumerable<IndustryJobRowVm> ordered = _sortKey switch
        {
            "product_name" => _sortDesc
                ? rows.OrderByDescending(r => r.ProductName, StringComparer.CurrentCultureIgnoreCase)
                : rows.OrderBy(r => r.ProductName, StringComparer.CurrentCultureIgnoreCase),
            "blueprint_name" => _sortDesc
                ? rows.OrderByDescending(r => r.BlueprintName, StringComparer.CurrentCultureIgnoreCase)
                : rows.OrderBy(r => r.BlueprintName, StringComparer.CurrentCultureIgnoreCase),
            "activity_name" => _sortDesc
                ? rows.OrderByDescending(r => r.ActivityName, StringComparer.CurrentCultureIgnoreCase)
                : rows.OrderBy(r => r.ActivityName, StringComparer.CurrentCultureIgnoreCase),
            "runs" => _sortDesc ? rows.OrderByDescending(r => r.Runs) : rows.OrderBy(r => r.Runs),
            "remaining" => _sortDesc ? rows.OrderByDescending(r => r.RemainingSortKey) : rows.OrderBy(r => r.RemainingSortKey),
            "status_label" => _sortDesc
                ? rows.OrderByDescending(r => GetStatusSortOrder(r.StatusCode))
                : rows.OrderBy(r => GetStatusSortOrder(r.StatusCode)),
            "facility_name" => _sortDesc
                ? rows.OrderByDescending(r => r.FacilityName, StringComparer.CurrentCultureIgnoreCase)
                : rows.OrderBy(r => r.FacilityName, StringComparer.CurrentCultureIgnoreCase),
            "installer_name" => _sortDesc
                ? rows.OrderByDescending(r => r.InstallerName, StringComparer.CurrentCultureIgnoreCase)
                : rows.OrderBy(r => r.InstallerName, StringComparer.CurrentCultureIgnoreCase),
            "cost" => _sortDesc ? rows.OrderByDescending(r => r.Cost) : rows.OrderBy(r => r.Cost),
            "start_date" => _sortDesc
                ? rows.OrderByDescending(r => r.StartDateUtc ?? DateTimeOffset.MinValue)
                : rows.OrderBy(r => r.StartDateUtc ?? DateTimeOffset.MaxValue),
            "end_date" => _sortDesc
                ? rows.OrderByDescending(r => r.EndDateUtc ?? DateTimeOffset.MinValue)
                : rows.OrderBy(r => r.EndDateUtc ?? DateTimeOffset.MaxValue),
            _ => rows.OrderBy(r => r.EndDateUtc ?? DateTimeOffset.MaxValue)
        };

        return ordered.ThenBy(r => r.JobId).ToList();
    }

    private void UpdateHintAndSummary(
        List<IndustryJobRowVm> rows,
        ScopeOption scope,
        FilterOption statusFilter,
        ActivityOption activityFilter)
    {
        var hasLogin = _hasLogin;
        var totalCount = rows.Count;
        var activeCount = 0;
        var readyCount = 0;
        var pausedCount = 0;
        int completedCount=0,cancelled=0,reverted=0,unknown=0;
        int missingCosts=rows.Count(r=>r.Source is {CostKnown:false});
        double totalCost = 0;
        DateTimeOffset? lastEndUtc = null;
        var byActivity = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var r in rows)
        {
            if(r.Source is not {CostKnown:false})totalCost += r.Cost;
            switch (r.StatusCode)
            {
                case "active": activeCount++; break;
                case "ready": readyCount++; break;
                case "paused": pausedCount++; break;
                case "delivered": completedCount++; break;
                case "cancelled": cancelled++; break;
                case "reverted": reverted++; break;
                default: unknown++; break;
            }

            if (r.StatusCode is "active" or "ready" or "paused" && r.EndDateUtc.HasValue)
            {
                if (!lastEndUtc.HasValue || r.EndDateUtc.Value > lastEndUtc.Value)
                    lastEndUtc = r.EndDateUtc.Value;
            }

            byActivity.TryGetValue(r.ActivityName, out var cnt);
            byActivity[r.ActivityName] = cnt + 1;
        }

        var lastEndDisplay = lastEndUtc.HasValue ? lastEndUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "—";

        if (_timelineMode)
        {
            _hintText.Text = $"时间线：{totalCount} 个未完成任务　总费用 {FormatIsk(totalCost)}{(missingCosts>0?$"（另有 {missingCosts} 笔费用未知）":"")}　最后结束 {lastEndDisplay}"
                + (hasLogin ? "" : "　（未登录：显示的是本地缓存）");
        }
        else
        {
            var filters = new List<string>();
            if (scope.Key != "all") filters.Add(scope.Label);
            if (statusFilter.Key != "all") filters.Add(statusFilter.Label);
            if (activityFilter.ActivityId.HasValue) filters.Add(activityFilter.Label);
            var filterSuffix = filters.Count == 0 ? "" : $"（筛选：{string.Join(" / ", filters)}）";
            _hintText.Text = $"已缓存 {totalCount} 个工业项目{filterSuffix}"
                + (hasLogin ? "" : "　（未登录：显示的是本地缓存）");
        }

        _summaryCountText.Text = $"共 {totalCount} 项（进行中 {activeCount} · 待交付 {readyCount} · 已暂停 {pausedCount} · 已交付 {completedCount} · 已取消 {cancelled} · 已回退 {reverted} · 其他 {unknown}）";
        _summaryCostText.Text = $"总费用：{FormatIsk(totalCost)}{(missingCosts>0?$"（另有 {missingCosts} 笔费用未知）":"")}";
        _summaryActivityText.Text = byActivity.Count == 0
            ? "活动分布：—"
            : "活动分布：" + string.Join(" · ", byActivity.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}"));
        _summaryEndText.Text = $"最后结束：{lastEndDisplay}";
    }

    private async void OnRefreshFromEsiClick(object sender, RoutedEventArgs e)
    {
        if (_scopeCombo.SelectedItem is ScopeOption { OwnerType: "corporation" })
        {
            MessageBox.Show("请在「军团总监 → 产线占用」选择有权限的角色，点击「刷新当前模块」。", "军团同步");
            return;
        }
        var targetCharacterId = ResolveRefreshCharacterId();
        if (!targetCharacterId.HasValue)
        {
            MessageBox.Show("请先点「登录 EVE」。", "未登录", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _refreshEsiButton.IsEnabled = false;
        try
        {
            var cid = targetCharacterId.Value;
            await _host.RunReadAsync("正在从 ESI 拉取（工业项目 / 蓝图 / 库存）…", async (progress, ct) =>
            {
                var summary = await Task.Run(() => _services.CharacterSync.SyncCharacterAsync(cid, progress, ct), ct);
                var msg = summary.Warnings.Count == 0
                    ? $"同步完成：{summary.CharacterName}（工业项目 {summary.JobsCount} 条）"
                    : $"同步完成（含 {summary.Warnings.Count} 项警告）：{string.Join("；", summary.Warnings.Take(3))}";
                progress.Report((summary.SnapshotNotice == null ? msg : $"{msg} · {summary.SnapshotNotice}", 100));
            }, refreshSnapshots: true, resourceKey: $"character:{cid}");
        }
        finally
        {
            _refreshEsiButton.IsEnabled = true;
        }
    }

    private long? ResolveRefreshCharacterId()
    {
        if(_scopeCombo.SelectedItem is ScopeOption {OwnerType:"character",OwnerId:long id})return id;
        return _host.ActiveCharacterId;
    }
    internal static string NormalizeEffectiveStatus(IndustryJobRow job, DateTimeOffset nowUtc)
    {
        var raw = (job.Status ?? "").Trim().ToLowerInvariant();
        if (raw == "active")
        {
            var endUtc = ParseIsoUtc(job.EndDate);
            if (endUtc.HasValue && endUtc.Value <= nowUtc)
                return "ready";
        }
        return string.IsNullOrEmpty(raw) ? "unknown" : raw;
    }

    private static int GetStatusSortOrder(string statusCode) => statusCode switch
    {
        "ready" => 0,
        "active" => 1,
        "paused" => 2,
        "delivered" => 3,
        "cancelled" => 4,
        "reverted" => 5,
        _ => 6
    };

    internal static string GetStatusLabel(string statusCode) => statusCode switch
    {
        "active" => "进行中",
        "ready" => "待交付",
        "unconfirmed"=>"本次未返回·待核对",
        "paused" => "已暂停",
        "delivered" => "已交付",
        "cancelled" => "已取消",
        "reverted" => "已回退",
        _ => string.IsNullOrWhiteSpace(statusCode) ? "未知" : statusCode
    };

    internal static string GetActivityLabel(int activityId) => activityId switch
    {
        1 => "制造",
        3 => "时间效率研究 (TE)",
        4 => "材料效率研究 (ME)",
        5 => "拷贝",
        7 => "逆向工程",
        8 => "发明",
        9 or 11 => "反应",
        _ => $"活动 #{activityId}"
    };

    private static (string Text, double SortSeconds) FormatRemainingAndProgress(
        IndustryJobRow job,
        string normalizedStatus,
        DateTimeOffset? startUtc,
        DateTimeOffset? endUtc,
        DateTimeOffset nowUtc)
    {
        if (normalizedStatus == "delivered")
            return ("已交付 (100%)", double.MaxValue);
        if (normalizedStatus == "cancelled")
            return ("已取消", double.MaxValue);
        if (normalizedStatus == "reverted")
            return ("已回退", double.MaxValue);
        if (normalizedStatus == "ready")
            return (job.Status.Equals("ready",StringComparison.OrdinalIgnoreCase)?"可交付 (100%)":"预计已结束 · 待同步",0);
        if(normalizedStatus=="paused")return ("暂停中 · 待同步",double.MaxValue);
        if(normalizedStatus!="active")return ("—",double.MaxValue);

        double totalSec = job.DurationSeconds;
        if (totalSec <= 0 && startUtc.HasValue && endUtc.HasValue)
            totalSec = (endUtc.Value - startUtc.Value).TotalSeconds;

        double? remainingSec = endUtc.HasValue ? (endUtc.Value - nowUtc).TotalSeconds : null;
        if (!remainingSec.HasValue)
            return ("—", double.MaxValue - 1);

        var clampedRem = Math.Max(0, remainingSec.Value);
        double pct = 0;
        if (totalSec > 0)
        {
            var elapsed = startUtc.HasValue ? (nowUtc - startUtc.Value).TotalSeconds : (totalSec - clampedRem);
            pct = Math.Clamp(elapsed / totalSec * 100.0, 0.0, 100.0);
        }

        var durText = FormatDuration(clampedRem);
        return ($"{durText} ({pct:0}%)", clampedRem);
    }

    /// <summary>
    /// 对照原版 app/utils.py fmt_duration：格式化为「X天Y小时」「X小时Y分」「X分Y秒」「X秒」。
    /// </summary>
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

    private static DateTimeOffset? ParseIsoUtc(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            return dto;
        return null;
    }

    private static string FormatDateTimeDisplay(DateTimeOffset? utc, string raw)
    {
        if (utc.HasValue)
            return utc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(raw) ? "—" : raw;
    }

    private static string FormatIsk(double value)
    {
        var abs = Math.Abs(value);
        return $"{value:N0} ISK";
    }

    private static string ResolveTypeName(int typeId, IReadOnlyDictionary<int, string> typeNames)
    {
        if (typeId <= 0)
            return "—";
        if (typeNames.TryGetValue(typeId, out var name) && !string.IsNullOrWhiteSpace(name))
            return name;
        return $"物品 #{typeId}";
    }

    private static string ResolveFacilityDisplay(long facilityId, long stationId, IReadOnlyDictionary<long, string> knownNames)
    {
        if (facilityId > 0 && knownNames.TryGetValue(facilityId, out var facName) && !string.IsNullOrWhiteSpace(facName))
            return facName;
        if (stationId > 0 && knownNames.TryGetValue(stationId, out var staName) && !string.IsNullOrWhiteSpace(staName))
            return staName;

        var id = facilityId > 0 ? facilityId : stationId;
        if (id <= 0)
            return "—";
        return id >= 1_000_000_000_000L ? $"建筑 {id}（未解析）" : $"设施 {id}（未解析）";
    }

    private Dictionary<int, string> LoadTypeNames(IReadOnlyCollection<int> typeIds)
    {
        var map = new Dictionary<int, string>();
        if (typeIds.Count == 0)
            return map;

        try
        {
            using var conn = OpenReadOnly();
            foreach (var chunk in typeIds.Chunk(500))
            {
                using var cmd = conn.CreateCommand();
                var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
                cmd.CommandText = $"""
                    SELECT type_id,
                           COALESCE(NULLIF(TRIM(name_zh), ''), NULLIF(TRIM(name_en), ''), '')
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
            // 未导入 SDE 时回退为「物品 #ID」
        }

        return map;
    }

    private Dictionary<long, string> ResolveLocationNames(IReadOnlyCollection<long> locationIds)
    {
        var ids = locationIds.Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<long, string>();

        var map = _services.Characters.GetUniverseNames(ids);
        var unresolved = ids.Where(id => !map.ContainsKey(id) && id <= int.MaxValue).ToList();
        if (unresolved.Count > 0)
        {
            try
            {
                using var conn = OpenReadOnly();
                foreach (var chunk in unresolved.Chunk(500))
                {
                    using var cmd = conn.CreateCommand();
                    var marks = string.Join(",", chunk.Select((_, i) => $"$p{i}"));
                    cmd.CommandText = $"""
                        SELECT system_id,
                               COALESCE(NULLIF(TRIM(name_zh), ''), NULLIF(TRIM(name_en), ''), '')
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
                            map[r.GetInt64(0)] = name;
                    }
                }
            }
            catch
            {
                // 忽略星系表查询异常
            }
        }

        return map;
    }

    private Dictionary<long, string> ResolveInstallerNames(IReadOnlyCollection<long> installerIds)
    {
        var map = new Dictionary<long, string>();
        if (installerIds.Count == 0)
            return map;

        try
        {
            foreach (var ch in _services.Characters.ListCharacters())
            {
                if (installerIds.Contains(ch.CharacterId) && !string.IsNullOrWhiteSpace(ch.Name))
                    map[ch.CharacterId] = ch.Name;
            }

            foreach (var tok in _services.Db.ListPilots())
            {
                if (installerIds.Contains(tok.CharacterId) && !map.ContainsKey(tok.CharacterId) && !string.IsNullOrWhiteSpace(tok.CharacterName))
                    map[tok.CharacterId] = tok.CharacterName;
            }

            var missing = installerIds.Where(id => !map.ContainsKey(id)).ToList();
            if (missing.Count > 0)
            {
                foreach (var (id, name) in _services.Characters.GetUniverseNames(missing))
                {
                    if (!string.IsNullOrWhiteSpace(name))
                        map[id] = name;
                }
            }
        }
        catch
        {
            // 忽略名称解析异常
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
}
