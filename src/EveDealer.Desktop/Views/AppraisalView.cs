using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

public sealed class AppraisalView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    // ------------------------------------------------------------------
    // 设施、植入体与矿石分组
    // ------------------------------------------------------------------
    private sealed record FacilityPresetOption(string Label, double? Percent)
    {
        public override string ToString() => Label;
    }

    private sealed record ImplantOption(string Key, string Label, double Multiplier)
    {
        public override string ToString() => Label;
    }

    private sealed record OreModeOption(string Label, string Mode)
    {
        public override string ToString() => Label;
    }

    private static readonly FacilityPresetOption[] FacilityPresets = BuildPresets().ToArray();

    private static IEnumerable<FacilityPresetOption> BuildPresets()
    {
        yield return new("50% · NPC 站 / 普通建筑无改装", 50);
        foreach (var (name, bonus) in new[] { ("塔塔拉", 5.5m), ("阿塔诺", 2m), ("普通建筑", 0m) })
        {
            foreach (var tier in new[] { 2, 1, 0 })
            foreach (var (area, space) in new[] { ("零安 / 虫洞", 1.12m), ("低安", 1.06m), ("高安", 1m) })
            {
                if (tier == 0 && (space != 1m || bonus == 0m)) continue;
                var rate = RefiningRates.Facility(bonus, tier, space);
                var rig = tier == 0 ? "无改装" : $"T{tier} · {area}";
                yield return new($"{rate:0.####}% · {name} · {rig}", (double)rate);
            }
        }
        yield return new("自定义 · 已含建筑和改装加成", null);
    }

    private static readonly ImplantOption[] ImplantOptions =
    [
        new("none", "无植入体", 1.0),
        new("RX-801", "RX-801 (+1%)", 1.01),
        new("RX-802", "RX-802 (+2%)", 1.02),
        new("RX-804", "RX-804 (+4%)", 1.04)
    ];

    private static readonly OreModeOption[] OreModes =
    [
        new("普通矿", "ore"),
        new("冰矿", "ice"),
        new("卫星矿", "moon"),
        new("全部小行星", "asteroids")
    ];

    // 原版 COMMON_MINERALS：七大矿物 + 莫尔石
    private static readonly (int TypeId, string FallbackName)[] CommonMinerals =
    [
        (34, "三钛合金"),
        (35, "类晶体胶矿"),
        (36, "类银超金属"),
        (37, "同位聚合体"),
        (38, "超新星诺克石"),
        (39, "晶状石英核岩"),
        (40, "超噬矿"),
        (11399, "莫尔石")
    ];

    // ------------------------------------------------------------------
    // 顶部「精炼设置」控件
    // ------------------------------------------------------------------
    private readonly ComboBox _presetCombo = new() { Width = 251, MaxDropDownHeight = 360 };
    private readonly TextBlock _ratePreview = new() { FontWeight = FontWeights.SemiBold };
    private readonly TextBox _facilityBox = new() { Width = 72, Text = "50" };
    private readonly TextBox _reprocessingBox = new() { Width = 40, Text = "5" };
    private readonly TextBox _efficiencyBox = new() { Width = 40, Text = "5" };
    private readonly TextBox _oreSkillBox = new() { Width = 40, Text = "5" };
    private readonly TextBox _gasBox = new(){Width=53,Text="95",ToolTip="压缩气体解压的实际净效率，按设施和技能手填"};
    private bool GasEfficiency(out decimal rate)=>decimal.TryParse(_gasBox.Text,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out rate) && rate is >=0 and <=100;
    private readonly TextBox _scrapmetalBox = new() { Width = 40, Text = "5" };
    private readonly ComboBox _implantCombo = new() { Width = 140 };
    private readonly CheckBox _npcStandingCheck = new() { Content = "NPC站声望修正", Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBox _npcStandingBox = new() { Width = 52, Text = "0" };
    private bool _updatingPreset;

    // ------------------------------------------------------------------
    // 标签页 & 状态栏
    // ------------------------------------------------------------------
    private readonly TabControl _tabs = new();
    private readonly TextBlock _statusText = new() { Margin = new Thickness(2, 4, 2, 0), Text = "就绪" };

    // ------------------------------------------------------------------
    // Tab 0：精炼配矿控件
    // ------------------------------------------------------------------
    private readonly TextBox _oreSearchBox = new() { Width = 140 };
    private readonly ComboBox _oreModeCombo = new() { Width = 96 };
    private readonly TextBlock _refiningNoticeText = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 4),
        Text = "同种矿石按完整份数合并计算，产出向下取整，余量保留。专精与改装按当前矿种设置。"
    };
    private readonly DataGrid _oreGrid = new();
    private readonly DataGrid _mixGrid = new();
    private readonly TextBlock _mixSummaryText = new() { Text = "尚未加入矿石。", TextWrapping = TextWrapping.Wrap };
    private readonly DataGrid _mixOutputGrid = new();

    // ------------------------------------------------------------------
    // Tab 1：物资估价控件
    // ------------------------------------------------------------------
    private readonly TextBox _discountBox = new() { Width = 56, Text = "1.0", ToolTip = "原始估价乘以折扣系数，例如 0.8 表示八折" };
    private readonly TextBox _freightPercent = new() { Width=52, Text="0", ToolTip="按原始估价计算附加费，与折扣价和基础运费相加" };
    private readonly TextBox _freightBox = new() { Width = 76, Text = "0" };
    private readonly CheckBox _refineOresCheck = new() { Content = "原矿精炼对比", ToolTip = "仅影响明细对比，报价按原物品计算", IsChecked = true, Margin = new Thickness(8, 0, 0, 0) };
    private readonly CheckBox _refineOtherCheck = new() { Content = "其他精炼对比", ToolTip = "对比非原矿物品的精炼价值，报价按原物品计算", IsChecked = false, Margin = new Thickness(8, 0, 0, 0) };
    private readonly Button _refreshPricesBtn = new() { Content = "刷新并估价", ToolTip = "刷新盘口并估价，可能需要较长时间", Margin = new Thickness(4, 0, 0, 0) };
    private readonly Expander _inputPanel = new() { Header = "清单输入    Ctrl + Enter 估价", IsExpanded = true };
    private readonly TextBox _appraisalInputBox = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.NoWrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalContentAlignment = VerticalAlignment.Top,
        Height = 80,
        FontFamily = new FontFamily("Consolas, Microsoft YaHei UI")
    };
    private readonly TextBlock _appraisalSummaryText = new() { Text = "尚未估价。", TextWrapping = TextWrapping.Wrap };
    private readonly Grid _appraisalTotals = new() { ToolTip = "最终价格 = 折扣价 + 基础运费 + 货值附加费。精炼仅供对比。" };
    private readonly TextBlock _appraisalUnresolvedText = new()
    {
        Text = "",
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
        Margin = new Thickness(0, 2, 0, 0)
    };
    private readonly DataGrid _appraisalGrid = new();

    // ------------------------------------------------------------------
    // 状态数据
    // ------------------------------------------------------------------
    private RefiningSettings _settings;
    private readonly Dictionary<int, long> _mix = [];
    private readonly Dictionary<int, long> _demand = [];

    private sealed record RefiningSettings
    {
        public double FacilityPercent { get; set; } = 50.0;
        public double Reprocessing { get; set; } = 5.0;
        public double Efficiency { get; set; } = 5.0;
        public double OreSkill { get; set; } = 5.0;
        public decimal Gas {get;set;}=95m;
        public double Scrapmetal { get; set; } = 5.0;
        public string Implant { get; set; } = "none";
        public bool UseNpcStanding { get; set; }
        public double NpcStanding { get; set; }
    }

    private sealed record OreRow(int TypeId, string Name, string GroupName, string YieldDisplay, int PortionSize);

    private sealed record MixRow(int TypeId, string Name, string QuantityDisplay, string BatchesDisplay, string LeftoverDisplay, string YieldDisplay);

    private sealed record MixOutputRow(
        int TypeId,
        string Name,
        string ProducedDisplay,
        string RequiredDisplay,
        string BalanceDisplay,
        string Status,
        string PriceDisplay,
        string ValueDisplay,
        string StatusTag);

    private sealed record AppraisalGridRow(
        int TypeId,
        string Name,
        string QuantityDisplay,
        string RawSellDisplay,
        string RawBuyDisplay,
        string RefinedSellDisplay,
        string RefinedBuyDisplay,
        string Method,
        string Recommendation,
        string PerM3Display,
        double SortKey);

    public AppraisalView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        _settings = LoadRefiningSettings(SettingsFilePath);

        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _refiningNoticeText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _appraisalUnresolvedText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var settingsBox = BuildSettingsPanel();
        settingsBox.IsExpanded = false;
        BusinessWorkspace.AlternatePanels(root, settingsBox, _inputPanel);
        Grid.SetRow(settingsBox, 0);
        root.Children.Add(settingsBox);

        _tabs.Items.Add(BuildRefiningTab());
        _tabs.Items.Add(BuildAppraisalTab());
        _tabs.Items.Add(BuildSmeltingTab());
        _tabs.SelectedIndex = 1; // 默认选中「物资估价」
        _tabs.SelectionChanged += (_,e) => { if (e.OriginalSource == _tabs) SetStatus(""); };
        Grid.SetRow(_tabs, 1);
        root.Children.Add(_tabs);

        Grid.SetRow(_statusText, 2);
        root.Children.Add(_statusText);

        System.Windows.Automation.AutomationProperties.SetName(_oreGrid, "矿种");
        System.Windows.Automation.AutomationProperties.SetName(_mixGrid, "配矿清单");
        System.Windows.Automation.AutomationProperties.SetName(_mixOutputGrid, "精炼产出");
        System.Windows.Automation.AutomationProperties.SetName(_appraisalGrid, "估价结果");
        Content = root;

        ApplySettingsToUi(_settings);
        RefreshOreList();
        RefreshMix();
    }

    private static readonly string[] TabRoutes = ["refining","appraisal","smelting"];
    internal static int RouteTab(string route) => Array.IndexOf(TabRoutes,route);
    internal string SelectedRoute => TabRoutes[_tabs.SelectedIndex];

    public void SelectTab(int index)
    {
        if (index >= 0 && index < _tabs.Items.Count)
            _tabs.SelectedIndex = index;
    }

    // ------------------------------------------------------------------
    // 顶部「精炼设置（技能 / 植入体 / 设施）」
    // ------------------------------------------------------------------
    private Expander BuildSettingsPanel()
    {
        foreach (var preset in FacilityPresets)
            _presetCombo.Items.Add(preset);
        _presetCombo.SelectionChanged += OnPresetSelected;
        _facilityBox.TextChanged += OnFacilityTextChanged;

        foreach (var imp in ImplantOptions)
            _implantCombo.Items.Add(imp);

        var box = new Expander
        {
            Header = _ratePreview,
            Margin = new Thickness(0, 0, 0, 6)
        };
        var stack = new StackPanel();

        var row1 = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        row1.Children.Add(MakeLabel("设施基础产率 "));
        row1.Children.Add(_presetCombo);
        _facilityBox.Margin = new Thickness(6, 0, 0, 0);
        row1.Children.Add(_facilityBox);
        row1.Children.Add(MakeLabel(" %   提炼学 "));
        row1.Children.Add(_reprocessingBox);
        row1.Children.Add(MakeLabel("   提炼效率 "));
        row1.Children.Add(_efficiencyBox);
        row1.Children.Add(MakeLabel("   矿石专精 "));
        row1.Children.Add(_oreSkillBox);
        row1.Children.Add(MakeLabel("   碎铁处理 "));
        row1.Children.Add(_scrapmetalBox);
        row1.Children.Add(MakeLabel("  气体解压 % "));row1.Children.Add(_gasBox);
        BusinessWorkspace.PairFields(row1);
        stack.Children.Add(row1);

        var row2 = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        row2.Children.Add(MakeLabel("植入体 "));
        row2.Children.Add(_implantCombo);
        row2.Children.Add(_npcStandingCheck);
        row2.Children.Add(MakeLabel("   声望 "));
        row2.Children.Add(_npcStandingBox);

        var btnApply = new Button { Content = "应用并保存", Margin = new Thickness(12, 0, 0, 0) };
        btnApply.Click += OnApplySettingsClick;
        row2.Children.Add(btnApply);

        var max = new Button { Content = "塔塔拉满配", Margin = new Thickness(6,0,0,0),
            ToolTip = "零安或虫洞 · T2 适用改装 · 三项矿石技能 V · RX-804。点击应用并保存后生效。" };
        max.Click += (_, _) =>
        {
            _presetCombo.SelectedIndex = 1;
            _facilityBox.Text = FormatCompactPercent(FacilityPresets[1].Percent!.Value);
            _reprocessingBox.Text = _efficiencyBox.Text = _oreSkillBox.Text = "5";
            _implantCombo.SelectedIndex = 3;
            _npcStandingCheck.IsChecked = false;
        };
        row2.Children.Add(max);
        _facilityBox.ToolTip = "设施基础产率已包含建筑、安等和改装。自定义时请勿重复计入技能和植入体。";
        _oreSkillBox.ToolTip = "按所处理矿石、冰矿或卫星矿对应的专精等级统一模拟。";
        _npcStandingCheck.ToolTip = "仅适用于基础产率不高于 50% 的 NPC 站，显示扣除站方份额后的净产率。";
        foreach (var field in new[] { _facilityBox, _reprocessingBox, _efficiencyBox, _oreSkillBox, _scrapmetalBox, _gasBox, _npcStandingBox })
            field.TextChanged += (_, _) => PreviewRates();
        _implantCombo.SelectionChanged += (_, _) => PreviewRates();
        _npcStandingCheck.Checked += (_, _) => PreviewRates();
        _npcStandingCheck.Unchecked += (_, _) => PreviewRates();
        stack.Children.Add(row2);

        box.Content = stack;
        return box;
    }

    private void OnPresetSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingPreset) return;
        if (_presetCombo.SelectedItem is FacilityPresetOption opt && opt.Percent.HasValue)
        {
            _updatingPreset = true;
            _facilityBox.Text = FormatCompactPercent(opt.Percent.Value);
            _updatingPreset = false;
        }
    }

    private void OnFacilityTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingPreset) return;
        if (!TryParseDouble(_facilityBox.Text, out var val)) return;
        _updatingPreset = true;
        var matched = FacilityPresets.FirstOrDefault(p => p.Percent.HasValue && Math.Abs(p.Percent.Value - val) < 0.0000001);
        _presetCombo.SelectedItem = matched ?? FacilityPresets[^1];
        _updatingPreset = false;
    }

    private void ApplySettingsToUi(RefiningSettings s)
    {
        _updatingPreset = true;
        _facilityBox.Text = FormatCompactPercent(s.FacilityPercent);
        var matched = FacilityPresets.FirstOrDefault(p => p.Percent.HasValue && Math.Abs(p.Percent.Value - s.FacilityPercent) < 0.0000001);
        _presetCombo.SelectedItem = matched ?? FacilityPresets[^1];
        _updatingPreset = false;

        _reprocessingBox.Text = FormatSkill(s.Reprocessing);
        _efficiencyBox.Text = FormatSkill(s.Efficiency);
        _oreSkillBox.Text = FormatSkill(s.OreSkill);
        _scrapmetalBox.Text = FormatSkill(s.Scrapmetal);
        _gasBox.Text=s.Gas.ToString(CultureInfo.InvariantCulture);

        var imp = ImplantOptions.FirstOrDefault(o => string.Equals(o.Key, s.Implant, StringComparison.OrdinalIgnoreCase))
                  ?? ImplantOptions[0];
        _implantCombo.SelectedItem = imp;

        _npcStandingCheck.IsChecked = s.UseNpcStanding;
        _npcStandingBox.Text = FormatSkill(s.NpcStanding);
        PreviewRates();
    }

    private bool TryReadSettingsFromUi(out RefiningSettings settings, out string error)
    {
        settings = new RefiningSettings();
        error = "";

        if (!TryReadRange(_facilityBox.Text, "设施基础产率", 0, 100, out var facility, out error)
            || !TryReadRange(_reprocessingBox.Text, "提炼学", 0, 5, out var repro, out error)
            || !TryReadRange(_efficiencyBox.Text, "提炼效率", 0, 5, out var eff, out error)
            || !TryReadRange(_oreSkillBox.Text, "矿石专精", 0, 5, out var oreSkill, out error)
            || !TryReadRange(_scrapmetalBox.Text, "碎铁处理", 0, 5, out var scrap, out error)
            || !TryReadRange(_npcStandingBox.Text, "NPC站声望", 0, 10, out var standing, out error))
        {
            return false;
        }

        if (new[] { repro, eff, oreSkill, scrap }.Any(level => level != Math.Truncate(level)))
        {
            error = "技能等级必须为 0 到 5 的整数。";
            return false;
        }
        var implantKey = (_implantCombo.SelectedItem as ImplantOption)?.Key ?? "none";
        if(!GasEfficiency(out var gas)){error="气体解压效率应在 0 至 100% 之间";return false;}
        settings = new RefiningSettings
        {
            Gas = gas,
            FacilityPercent = facility,
            Reprocessing = repro,
            Efficiency = eff,
            OreSkill = oreSkill,
            Scrapmetal = scrap,
            Implant = implantKey,
            UseNpcStanding = _npcStandingCheck.IsChecked == true,
            NpcStanding = standing
        };
        return true;
    }

    private void OnApplySettingsClick(object sender, RoutedEventArgs e)
    {
        if (!TryReadSettingsFromUi(out var parsed, out var err))
        {
            ShowError("精炼设置", err);
            return;
        }

        try
        {
            SaveRefiningSettings(parsed);
            _settings = parsed;
            PreviewRates();
        }
        catch (Exception ex)
        {
            ShowError("保存设置失败", ex.Message);
            return;
        }

        RefreshOreList();
        RefreshMix();
        SetStatus("精炼设置已保存。");
    }

    private void PreviewRates()
    {
        InvalidateQuote();
        if (!TryReadSettingsFromUi(out var s, out var error))
        {
            _ratePreview.Text = $"精炼设置    {error}";
            return;
        }
        var rates = Rates(s);
        var hint = s == _settings ? "" : "    ·    预览，保存后用于配矿和商品分析";
        _ratePreview.Text = $"精炼设置    矿石 {rates.Ore:F2}%    气体 {rates.Gas:F2}%    装备与舰船 {rates.Scrap:F2}%{hint}";
    }

    private static RefiningRates Rates(RefiningSettings s)
    {
        var implant = ImplantOptions.FirstOrDefault(i => i.Key.Equals(s.Implant, StringComparison.OrdinalIgnoreCase));
        return RefiningRates.Calculate((decimal)s.FacilityPercent, (int)s.Reprocessing, (int)s.Efficiency,
            (int)s.OreSkill, (int)s.Scrapmetal, (decimal)(implant?.Multiplier ?? 1.0),
            s.UseNpcStanding ? (decimal)s.NpcStanding : null) with { Gas=Math.Clamp(s.Gas,0,100) };
    }

    private static string SettingsPath(AppConfig config) => Path.Combine(config.DataDirectory, "refining-settings.json");
    private string SettingsFilePath => SettingsPath(_services.Config);
    internal static RefiningRates SavedRates(AppConfig config) => Rates(LoadRefiningSettings(SettingsPath(config)));

    private static RefiningSettings LoadRefiningSettings(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<RefiningSettings>(File.ReadAllText(path));
                if (s is { FacilityPercent: >= 0 and <= 100, NpcStanding: >= 0 and <= 10 } &&
                    new[] { s.Reprocessing, s.Efficiency, s.OreSkill, s.Scrapmetal }.All(v => v is >= 0 and <= 5 && v == Math.Truncate(v)))
                    return s;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.WriteLine(e.Message);
        }
        return new RefiningSettings();
    }

    private void SaveRefiningSettings(RefiningSettings s)
    {
        var path = SettingsFilePath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
    }

    // ------------------------------------------------------------------
    // Tab 0：精炼配矿（对照 _build_refining_tab）
    // ------------------------------------------------------------------
    private TabItem BuildRefiningTab()
    {
        var tab = new TabItem { Header = "精炼配矿" };
        var outer = new Grid { Margin = new Thickness(6) };
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid.SetRow(_refiningNoticeText, 0);
        outer.Children.Add(_refiningNoticeText);

        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 215 });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 385 });

        // 左侧：矿种搜索 + 矿种表 + 加入配矿
        var left = new Grid();
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var searchBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        _oreSearchBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) RefreshOreList(); };
        searchBar.Children.Add(_oreSearchBox);

        var btnSearch = new Button { Content = "搜索", Margin = new Thickness(4, 0, 4, 0) };
        btnSearch.Click += (_, _) => RefreshOreList();
        searchBar.Children.Add(btnSearch);

        foreach (var mode in OreModes) _oreModeCombo.Items.Add(mode);
        _oreModeCombo.SelectedIndex = 0;
        _oreModeCombo.SelectionChanged += (_, _) => RefreshOreList();
        searchBar.Children.Add(_oreModeCombo);
        Grid.SetRow(searchBar, 0);
        left.Children.Add(searchBar);

        _oreGrid.Columns.Add(MakeTextColumn("矿种", nameof(OreRow.Name), 140, rightAlign: false));
        _oreGrid.Columns.Add(MakeTextColumn("分组", nameof(OreRow.GroupName), 100, rightAlign: false));
        _oreGrid.Columns.Add(MakeTextColumn("精炼率", nameof(OreRow.YieldDisplay), 76, rightAlign: true));
        _oreGrid.Columns.Add(MakeTextColumn("每份", nameof(OreRow.PortionSize), 60, rightAlign: true));
        _oreGrid.MouseDoubleClick += (_, _) => AddSelectedOre();
        _oreGrid.KeyDown += (_, e) => { if (e.Key == Key.Enter) { AddSelectedOre(); e.Handled = true; } };
        BusinessWorkspace.FitColumns(_oreGrid);
        BusinessWorkspace.UseFlatRows(_oreGrid);
        VirtualizingPanel.SetCacheLength(_oreGrid, new VirtualizationCacheLength(0, 0.25));
        var oreCell = PilotHubView.CenteredCell();
        foreach (var column in _oreGrid.Columns.OfType<DataGridTextColumn>()) column.ElementStyle = oreCell;
        Grid.SetRow(_oreGrid, 1);
        left.Children.Add(_oreGrid);

        var btnAddOre = new Button { Content = "加入配矿 →", Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
        btnAddOre.Click += (_, _) => AddSelectedOre();
        Grid.SetRow(btnAddOre, 2);
        left.Children.Add(btnAddOre);

        Grid.SetColumn(left, 0);
        split.Children.Add(left);

        var splitter = new GridSplitter
        {
            Width = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        splitter.SetResourceReference(Control.BackgroundProperty, "BorderBrushMain");
        Grid.SetColumn(splitter, 1);
        split.Children.Add(splitter);

        // 右侧：配矿清单 + 估值 + 精炼产出与需求
        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.1, GridUnitType.Star) });

        var mixBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        mixBar.Children.Add(MakeLabel("配矿清单"));
        foreach (var (label, delta) in new[] { ("+1", 1L), ("+10", 10L), ("+100", 100L), ("+1000", 1000L) })
        {
            var d = delta;
            var btn = new Button { Content = label, Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(8, 3, 8, 3) };
            btn.Click += (_, _) => AdjustMix(d);
            mixBar.Children.Add(btn);
        }
        var btnSetQty = new Button { Content = "设置数量", Margin = new Thickness(4, 0, 0, 0) };
        btnSetQty.Click += (_, _) => SetMixQuantity();
        mixBar.Children.Add(btnSetQty);

        var btnRemove = new Button { Content = "移除", Margin = new Thickness(4, 0, 0, 0) };
        btnRemove.Click += (_, _) => RemoveMix();
        mixBar.Children.Add(btnRemove);

        var btnClearMix = new Button { Content = "清空", Margin = new Thickness(4, 0, 0, 0) };
        btnClearMix.Click += (_, _) => ClearMix();
        mixBar.Children.Add(btnClearMix);

        var btnDemand = new Button { Content = "需求表", Margin = new Thickness(10, 0, 0, 0) };
        btnDemand.Click += (_, _) => OpenDemandDialog();
        mixBar.Children.Add(btnDemand);

        var btnCopyMix = new Button { Content = "复制清单", Margin = new Thickness(4, 0, 0, 0) };
        btnCopyMix.Click += (_, _) => CopyMixToClipboard();
        mixBar.Children.Add(btnCopyMix);

        Grid.SetRow(mixBar, 0);
        right.Children.Add(mixBar);

        _mixGrid.Columns.Add(MakeTextColumn("矿石", nameof(MixRow.Name), 160, rightAlign: false));
        _mixGrid.Columns.Add(MakeTextColumn("数量", nameof(MixRow.QuantityDisplay), 85, rightAlign: true));
        _mixGrid.Columns.Add(MakeTextColumn("份数", nameof(MixRow.BatchesDisplay), 70, rightAlign: true));
        _mixGrid.Columns.Add(MakeTextColumn("余量", nameof(MixRow.LeftoverDisplay), 70, rightAlign: true));
        _mixGrid.Columns.Add(MakeTextColumn("精炼率", nameof(MixRow.YieldDisplay), 80, rightAlign: true));
        BusinessWorkspace.FitColumns(_mixGrid);
        Grid.SetRow(_mixGrid, 1);
        right.Children.Add(_mixGrid);

        var mixSummaryBox = new GroupBox
        {
            Header = "配矿估值（本地物价缓存）",
            Margin = new Thickness(0, 4, 0, 4),
            Content = _mixSummaryText
        };
        Grid.SetRow(mixSummaryBox, 2);
        right.Children.Add(mixSummaryBox);

        var outHeader = new TextBlock { Text = "精炼产出与需求", Margin = new Thickness(0, 2, 0, 2), FontWeight = FontWeights.SemiBold };
        Grid.SetRow(outHeader, 3);
        right.Children.Add(outHeader);

        _mixOutputGrid.Columns.Add(MakeTextColumn("矿物", nameof(MixOutputRow.Name), 140, rightAlign: false));
        _mixOutputGrid.Columns.Add(MakeTextColumn("产出", nameof(MixOutputRow.ProducedDisplay), 90, rightAlign: true));
        _mixOutputGrid.Columns.Add(MakeTextColumn("需求", nameof(MixOutputRow.RequiredDisplay), 90, rightAlign: true));
        _mixOutputGrid.Columns.Add(MakeTextColumn("差额", nameof(MixOutputRow.BalanceDisplay), 90, rightAlign: true));
        _mixOutputGrid.Columns.Add(MakeTextColumn("充裕度", nameof(MixOutputRow.Status), 78, rightAlign: false));
        _mixOutputGrid.Columns.Add(MakeTextColumn("卖价", nameof(MixOutputRow.PriceDisplay), 95, rightAlign: true));
        _mixOutputGrid.Columns.Add(MakeTextColumn("价值", nameof(MixOutputRow.ValueDisplay), 120, rightAlign: true));
        _mixOutputGrid.LoadingRow += OnMixOutputLoadingRow;
        BusinessWorkspace.FitColumns(_mixOutputGrid);
        Grid.SetRow(_mixOutputGrid, 4);
        right.Children.Add(_mixOutputGrid);

        Grid.SetColumn(right, 2);
        split.Children.Add(right);

        Grid.SetRow(split, 1);
        outer.Children.Add(split);

        tab.Content = outer;
        return tab;
    }

    private void OnMixOutputLoadingRow(object? sender, DataGridRowEventArgs e)
    {
        if (e.Row.Item is not MixOutputRow row) return;
        var brushKey = row.StatusTag switch
        {
            "short" => "DangerBrush",
            "covered" => "PositiveBrush",
            _ => "TextMutedBrush"
        };
        e.Row.SetResourceReference(Control.ForegroundProperty, brushKey);
    }

    private void RefreshOreList()
    {
        var mode = (_oreModeCombo.SelectedItem as OreModeOption)?.Mode ?? "ore";
        var query = _oreSearchBox.Text.Trim();
        var rate = Rates(_settings).Ore;
        bool Matches(int group)
        {
            var kind = group switch
            {
                465 or 903 => "ice",
                1884 or 1920 or 1921 or 1922 or 1923 => "moon",
                _ => "ore"
            };
            return mode == "asteroids" || kind == mode;
        }

        var selected = (_oreGrid.SelectedItem as OreRow)?.TypeId;
        var rows = _services.IndustryStore.RefinableOres()
            .Where(x => Matches(x.GroupId) && (query.Length == 0 || x.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                x.English.Contains(query, StringComparison.OrdinalIgnoreCase) || x.Group.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                x.TypeId.ToString() == query))
            .Select(x => new OreRow(x.TypeId, x.Name, x.Group, $"{rate:F2}%", x.Portion))
            .ToList();
        _oreGrid.ItemsSource = rows;
        if (selected != null) _oreGrid.SelectedItem = rows.FirstOrDefault(x => x.TypeId == selected);
    }

    private void AddSelectedOre()
    {
        if (_oreGrid.SelectedItem is not OreRow ore) return;
        var portion = Math.Max(1, ore.PortionSize);
        ChangeQuantity(ore.TypeId, portion);
    }

    private int? SelectedMixTypeId() => (_mixGrid.SelectedItem as MixRow)?.TypeId;

    private void AdjustMix(long delta)
    {
        var typeId = SelectedMixTypeId();
        if (!typeId.HasValue)
        {
            SetStatus("请先在配矿清单中选择一种矿石。");
            return;
        }
        ChangeQuantity(typeId.Value, delta);
    }

    private void ChangeQuantity(int id, long delta)
    {
        var current = _mix.GetValueOrDefault(id);
        if (delta > long.MaxValue - current) { SetStatus("矿石数量超出范围。"); return; }
        var next = current + delta;
        if (next <= 0) _mix.Remove(id);
        else _mix[id] = next;
        RefreshMix();
    }

    private void SetMixQuantity()
    {
        var typeId = SelectedMixTypeId();
        if (!typeId.HasValue)
        {
            SetStatus("请先在配矿清单中选择一种矿石。");
            return;
        }
        var current = _mix.GetValueOrDefault(typeId.Value);
        var input = ShowQuantityDialog("设置数量", "输入要精炼的矿石数量：", current.ToString(CultureInfo.InvariantCulture));
        if (input is null) return;

        if (!long.TryParse(input, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var qty) || qty < 0)
        {
            ShowError("输入错误", "数量必须是非负整数。");
            return;
        }
        if (qty <= 0) _mix.Remove(typeId.Value);
        else _mix[typeId.Value] = qty;
        RefreshMix();
    }

    private void RemoveMix()
    {
        var typeId = SelectedMixTypeId();
        if (!typeId.HasValue) return;
        _mix.Remove(typeId.Value);
        RefreshMix();
    }

    private void ClearMix()
    {
        _mix.Clear();
        RefreshMix();
    }

    private void CopyMixToClipboard()
    {
        if (_mix.Count == 0) return;
        var lines = new List<string>();
        foreach (var (tid, qty) in _mix)
        {
            if (qty <= 0) continue;
            var name = ResolveDisplayName(tid);
            lines.Add($"{name}\t{qty}");
        }
        TrySetClipboard(string.Join(Environment.NewLine, lines));
        SetStatus($"已复制 {lines.Count} 条配矿清单到剪贴板。");
    }

    private void OpenDemandDialog()
    {
        var dlg = BuildDemandDialog();
        var owner = Window.GetWindow(this);
        if (owner is not null) dlg.Owner = owner;
        if (dlg.ShowDialog() == true)
        {
            RefreshMix();
            SetStatus("需求表已更新。");
        }
    }

    private void RefreshMix()
    {
        try { CalculateMix(); }
        catch (OverflowException)
        {
            _mixGrid.ItemsSource = _mixOutputGrid.ItemsSource = null;
            _mixSummaryText.Text = "数量超出计算范围，请清空后重新输入。";
        }
    }

    private void CalculateMix()
    {
        var selectedId = SelectedMixTypeId();
        var regionId = _services.Config.DefaultOriginRegion;
        var rates = Rates(_settings);
        var prices = UnitPrices(regionId);
        var mixRows = new List<MixRow>();
        double inputSell = 0, inputBuy = 0, leftSell = 0, leftBuy = 0;
        bool complete = true;
        long totalLeftover = 0;
        var producedMap = new Dictionary<int, long>();
        var recipes = _services.IndustryStore.RefiningRecipes(_mix.Keys);

        foreach (var (tid, qty) in _mix)
        {
            if (qty <= 0) continue;
            var (sellUnit, buyUnit, quoted) = prices(tid);
            inputSell += qty * sellUnit;
            inputBuy += qty * buyUnit;
            complete &= quoted;
            if (!recipes.TryGetValue(tid, out var recipe) || !recipe.IsOre)
            {
                mixRows.Add(new MixRow(tid, ResolveDisplayName(tid), qty.ToString("N0"), "—", qty.ToString("N0"), "缺配方"));
                totalLeftover = checked(totalLeftover + qty);
                leftSell += qty * sellUnit;
                leftBuy += qty * buyUnit;
                complete = false;
                continue;
            }
            var (batches, leftover, rate, products) = recipe.Process(qty, rates);
            totalLeftover = checked(totalLeftover + leftover);
            leftSell += leftover * sellUnit;
            leftBuy += leftover * buyUnit;

            var name = ResolveDisplayName(tid);
            mixRows.Add(new MixRow(
                tid,
                name,
                qty.ToString("N0", CultureInfo.InvariantCulture),
                batches.ToString("N0", CultureInfo.InvariantCulture),
                leftover.ToString("N0", CultureInfo.InvariantCulture),
                $"{rate:F2}%"));

            foreach (var (matId, amount) in products)
                producedMap[matId] = checked(producedMap.GetValueOrDefault(matId) + amount);
        }

        _mixGrid.ItemsSource = mixRows;
        if (selectedId.HasValue)
        {
            var toSelect = mixRows.FirstOrDefault(r => r.TypeId == selectedId.Value);
            if (toSelect is not null) _mixGrid.SelectedItem = toSelect;
        }

        double outputSell = leftSell, outputBuy = leftBuy;
        foreach (var (matId, matQty) in producedMap)
        {
            var (ms, mb, quoted) = prices(matId);
            complete &= quoted;
            outputSell += matQty * ms;
            outputBuy += matQty * mb;
        }

        if (mixRows.Count == 0)
        {
            _mixSummaryText.Text = "尚未加入矿石。";
        }
        else if (recipes.Count == 0)
        {
            _mixSummaryText.Text =
                $"精炼前：卖 {FormatCompactIsk(inputSell)} / 买 {FormatCompactIsk(inputBuy)}\n" +
                $"精炼后：本地尚未导入 sde_type_materials，请到「设置」重新导入 SDE\n" +
                $"未精炼余量合计：{totalLeftover:N0} 件";
        }
        else
        {
            _mixSummaryText.Text =
                $"精炼前：卖 {FormatCompactIsk(inputSell)} / 买 {FormatCompactIsk(inputBuy)}\n" +
                $"精炼后含余料：卖 {FormatCompactIsk(outputSell)} / 买 {FormatCompactIsk(outputBuy)}  (差额 卖 {FormatCompactIsk(outputSell - inputSell)} / 买 {FormatCompactIsk(outputBuy - inputBuy)})\n" +
                $"产出矿物 {producedMap.Count} 种  |  余料 {totalLeftover:N0} 件，余料价值 卖 {FormatCompactIsk(leftSell)} / 买 {FormatCompactIsk(leftBuy)}" +
                (complete ? "" : "  ·  配方或报价不完整，仅供参考");
        }

        // 渲染产出与需求覆盖表
        var allOutIds = producedMap.Keys.Union(_demand.Keys).OrderBy(k => k).ToList();
        var outRows = new List<MixOutputRow>();
        foreach (var tid in allOutIds)
        {
            var produced = producedMap.TryGetValue(tid, out var p) ? p : 0L;
            var reqQty = _demand.TryGetValue(tid, out var d) ? d : 0L;
            if (produced <= 0 && reqQty <= 0) continue;
            var balance = produced - reqQty;
            var (sellUnit, _, _) = prices(tid);
            string tag, status;
            if (reqQty <= 0) { tag = "extra"; status = "产出"; }
            else if (balance < 0) { tag = "short"; status = "不足"; }
            else { tag = "covered"; status = "充足"; }
            outRows.Add(new MixOutputRow(
                tid,
                ResolveDisplayName(tid),
                produced.ToString("N0", CultureInfo.InvariantCulture),
                reqQty.ToString("N0", CultureInfo.InvariantCulture),
                balance.ToString("N0", CultureInfo.InvariantCulture),
                status,
                FormatIsk(sellUnit),
                FormatIsk(produced * sellUnit),
                tag));
        }
        _mixOutputGrid.ItemsSource = outRows;
    }

    // ------------------------------------------------------------------
    // Tab 1：物资估价（对照 _build_appraisal_tab）
    // ------------------------------------------------------------------
    private sealed record SmeltRow(ImageSource? 图标,string 类别,string 物品,long 数量,decimal? 买单价,decimal? 卖单价,decimal? 报价单价)
    {
        public decimal? 报价金额 => 报价单价*数量;
        public string 名称 => 类别 is "投入" or "产出" ? 物品 : $"{物品}（{类别}）";
        public string 明细 => $"{名称} × {数量:N0}\n买单 {买单价?.ToString("N2") ?? "缺价"} / 卖单 {卖单价?.ToString("N2") ?? "缺价"} ISK";
    }

    private TabItem BuildSmeltingTab()
    {
        var panel=new DockPanel { Margin=new Thickness(6) };
        var actions=new WrapPanel { Margin=new Thickness(0,0,0,6) };
        ComboBox Choice(string title,object[] choices,int selected,int width)
        {
            var box=new ComboBox { ItemsSource=choices,SelectedIndex=selected,Width=width,Margin=new Thickness(0,0,6,0),ToolTip=title };
            System.Windows.Automation.AutomationProperties.SetName(box,title);
            actions.Children.Add(box);
            return box;
        }
        var mode=Choice("估价、求购原料或出售产出",["估价","求购原料","出售产出","压缩"],0,105);
        var hubs=AppConfig.Hubs.Values.ToArray();
        var market=Choice("本地市场盘口",hubs.Select(h=>h.ShortName).ToArray(),Math.Max(0,Array.FindIndex(hubs,h=>h.RegionId==_services.Config.DefaultOriginRegion)),98);
        var side=Choice("按买价、中间价或卖价计算",["买价","中间价","卖价"],1,96);
        var basis=Choice("即时最优价，或各侧最优 5% 挂单量加权均价（向上取整）",["即时最优价","前 5% 加权均价"],0,140);
        actions.Children.Add(MakeLabel("化矿税 % "));
        var tax=new TextBox{Width=48,Text="0",ToolTip="按实际化矿产出的估值扣费，余料、未加工物品和压缩不计税"};
        actions.Children.Add(tax);
        var run=new Button { Content="计算化矿",Margin=new Thickness(0,0,6,0) };
        run.SetResourceReference(StyleProperty,"PrimaryButtonStyle");
        var input=new TextBox { AcceptsReturn=true,Height=76,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            ToolTip="每行输入名称或类型 ID 和数量，按 Ctrl+Enter 计算" };
        var use=new Button { Content="带入估价清单",Margin=new Thickness(0,0,6,0) };
        use.Click+=(_,_)=>input.Text=_appraisalInputBox.Text;
        var copy=new Button { Content="复制报价",IsEnabled=false };
        actions.Children.Add(run);actions.Children.Add(use);actions.Children.Add(copy);
        const string hint="每行输入矿石、装备或矿物和数量。按完整份数化矿，余料保留原物品。Ctrl+Enter 计算。";
        var note=new TextBlock { Text=hint,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,5) };
        var tables = new Grid();
        DataGrid Table(string title)
        {
            var grid = new DataGrid { AutoGenerateColumns=false,IsReadOnly=true,CanUserAddRows=false,
                HeadersVisibility=DataGridHeadersVisibility.Column,EnableRowVirtualization=true };
            System.Windows.Automation.AutomationProperties.SetName(grid,title);
            var cellText = new Style(typeof(TextBlock));
            cellText.Setters.Add(new Setter(ToolTipProperty,new Binding(nameof(SmeltRow.明细))));
            var cell=new FrameworkElementFactory(typeof(DockPanel));
            cell.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
            cell.SetValue(HorizontalAlignmentProperty,HorizontalAlignment.Stretch);
            cell.SetBinding(ToolTipProperty,new Binding(nameof(SmeltRow.明细)));
            var icon=new FrameworkElementFactory(typeof(Image));
            icon.SetValue(WidthProperty,19d);icon.SetValue(HeightProperty,19d);
            icon.SetValue(MarginProperty,new Thickness(3,0,5,0));
            icon.SetBinding(Image.SourceProperty,new Binding(nameof(SmeltRow.图标)));
            cell.AppendChild(icon);
            var name=new FrameworkElementFactory(typeof(TextBlock));
            name.SetValue(TextBlock.TextAlignmentProperty,TextAlignment.Left);
            name.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
            name.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);
            name.SetBinding(TextBlock.TextProperty,new Binding(nameof(SmeltRow.名称)));
            cell.AppendChild(name);
            grid.Columns.Add(new DataGridTemplateColumn{Header="物品",SortMemberPath="名称",MinWidth=140,
                Width=new DataGridLength(1,DataGridLengthUnitType.Star),CellTemplate=new DataTemplate{VisualTree=cell}});
            foreach (var (header,path,width) in new[] { ("数量","数量",75),("单价","报价单价",94),("金额 ISK","报价金额",117) })
                grid.Columns.Add(new DataGridTextColumn { Header=header, SortMemberPath=path, ElementStyle=cellText,
                    Width=width==0?new DataGridLength(1,DataGridLengthUnitType.Star):new DataGridLength(width),
                    MinWidth=width==0?92:56, Binding=new Binding(path) { TargetNullValue="缺价",
                        StringFormat=width==0?null:path=="数量"?"N0":"N2" } });
            var pane = new DockPanel { Margin=new Thickness(3,0,3,0) };
            var label = new TextBlock { Text=title, FontWeight=FontWeights.SemiBold, Margin=new Thickness(2,2,2,4) };
            DockPanel.SetDock(label,Dock.Top);
            pane.Children.Add(label);
            pane.Children.Add(grid);
            Grid.SetColumn(pane,tables.ColumnDefinitions.Count);
            tables.ColumnDefinitions.Add(new ColumnDefinition());
            tables.Children.Add(pane);
            return grid;
        }
        var inputs=Table("投入");
        var outputs=Table("产出（含余料）");
        foreach (FrameworkElement part in new FrameworkElement[]{actions,input,note})
        {
            DockPanel.SetDock(part,Dock.Top);
            panel.Children.Add(part);
        }
        panel.Children.Add(tables);
        string quote="";
        int version=0;
        void Clear()
        {
            version++;
            inputs.ItemsSource=outputs.ItemsSource=null;
            if (_tabs.SelectedIndex==2) SetStatus("");
            note.Text=hint;
            copy.IsEnabled=false;
        }
        input.TextChanged+=(_,_)=>Clear();
        tax.TextChanged+=(_,_)=>Clear();
        foreach(var box in new[]{_gasBox,_facilityBox,_reprocessingBox,_efficiencyBox,_oreSkillBox,_scrapmetalBox,_npcStandingBox})
            box.TextChanged+=(_,_)=>Clear();
        _implantCombo.SelectionChanged+=(_,_)=>Clear();
        _npcStandingCheck.Checked+=(_,_)=>Clear();
        _npcStandingCheck.Unchecked+=(_,_)=>Clear();
        mode.SelectionChanged+=(_,_)=>{tax.IsEnabled=mode.SelectedIndex!=3;run.Content=mode.SelectedIndex==3?"计算压缩":"计算化矿";};
        foreach (var choice in new[]{mode,market,side,basis}) choice.SelectionChanged+=(_,_)=>Clear();
        copy.Click+=(_,_)=>{
            try { Clipboard.SetText(quote); SetStatus("已复制本地报价"); }
            catch(Exception ex) { ShowError("复制报价",ex.Message); }
        };
        input.PreviewKeyDown+=(_,e)=>{
            if (e.Key!=Key.Enter || Keyboard.Modifiers!=ModifierKeys.Control || !run.IsEnabled) return;
            e.Handled=true;
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        run.Click+=async (_,_)=>{
            Clear();
            if (!TryReadSettingsFromUi(out var settings,out var error)) { note.Text=error; return; }
            var text=input.Text;
            if (string.IsNullOrWhiteSpace(text)) return;
            var rates=Rates(settings);
            var hub=hubs[market.SelectedIndex];
            var pricing=side.SelectedIndex switch { 0=>"Buy", 2=>"Sell", _=>"Split" };
            bool average=basis.SelectedIndex==1;
            bool compression=mode.SelectedIndex==3;
            if(!decimal.TryParse(compression?"0":tax.Text,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var taxRate) || taxRate is <0 or >100)
            {note.Text="化矿税应在 0 至 100% 之间";return;}
            int current=version;
            run.IsEnabled=false;
            note.Text="正在读取本地配方和盘口…";
            try
            {
                var (rows,skipped,stamp)=await Task.Run(()=>Smelt(text,rates,hub.RegionId,pricing,average,compression));
                if (current!=version) return;
                var before=rows.Where(r=>r.类别=="投入").ToList();
                var after=rows.Where(r=>r.类别!="投入").ToList();
                decimal? Total(List<SmeltRow> list,string price,bool net=true)
                {
                    if(list.Count==0 || skipped.Count>0)return null;
                    decimal? total=0;
                    foreach(var r in list)
                        total+=AppraisalService.QuoteUnit(r.买单价,r.卖单价,price)*r.数量*(net && r.类别=="产出"?1-taxRate/100:1);
                    return total;
                }
                string Money(decimal? value)=>value is decimal n?$"{n:N2} ISK":"不完整";
                var raw=Total(before,pricing);
                var processed=Total(after,pricing);
                var fee=Total(after,pricing,false)-processed;
                string Format(decimal? value)=>value?.ToString("N2")??"缺价";
                string Compare(string label,string key)
                {
                    var a=key==pricing?raw:Total(before,key);
                    var b=key==pricing?processed:Total(after,key);
                    string delta=a>0 && b.HasValue?((b.Value/a.Value-1)*100).ToString("+0.00;-0.00;0.00")+"%":"—";
                    return $"{label}   {Format(a)}  →  {Format(b)}  {delta}";
                }
                bool buying=mode.SelectedIndex==1;
                var selected=buying?before:after;
                var amount=buying?raw:processed;
                inputs.ItemsSource=before;
                outputs.ItemsSource=after;
                var time=stamp>0?DateTimeOffset.FromUnixTimeSeconds(stamp).LocalDateTime.ToString("yyyy-MM-dd HH:mm"):"无同步时间";
                var title=$"{mode.SelectedItem} · {hub.ShortName} · {side.SelectedItem} · {basis.SelectedItem} · {time}";
                var mid=Compare("中间价","Split");
                note.Text=$"{title} · "+(compression?"按 CCP SDE 1:1 压缩，未匹配物品原样保留":$"矿石 {rates.Ore:N2}% / 气体 {rates.Gas:N2}% / 装备 {rates.Scrap:N2}% · 化矿税 {taxRate:0.##}%（{Money(fee)}）")+
                    $"\n投入 → 税后产出（含余料）  {Compare("卖价","Sell")}　{mid}　{Compare("买价","Buy")}\n"+
                    $"投入 {Money(raw)}　产出含余料 {Money(processed)}　差额 {Money(processed-raw)}"+
                    (skipped.Count==0?"":$" · 未计入 {skipped.Count} 项 {string.Join("、",skipped.Take(3))}")+
                    (rows.Any(r=>r.报价金额==null)?" · 缺少所选盘口报价":"");
                if (_tabs.SelectedIndex==2) SetStatus($"化矿明细 · 投入 {before.Count:N0} 行 · 产出 {after.Count:N0} 行 · 悬停查看买卖单价");
                if (amount.HasValue)
                {
                    quote=title+Environment.NewLine+string.Join(Environment.NewLine,selected.Select(r=>$"{r.物品}\t{r.数量:N0}\t{r.报价单价:N2}\t{r.报价金额:N2}"))+
                        Environment.NewLine+(buying?"":$"化矿税 {taxRate:0.##}% · {Money(fee)}，")+"合计 "+Money(amount);
                    copy.IsEnabled=true;
                }
            }
            catch(Exception ex){ if(current==version) note.Text=ex.Message; }
            finally { run.IsEnabled=true; }
        };
        return new TabItem { Header="化矿计算",Content=panel };
    }

    private (List<SmeltRow>,List<string>,long) Smelt(string text,RefiningRates rates,int region,string side,bool average,bool compression)
    {
        var (merged, unresolved) = ReadManifest(text);
        var skipped = unresolved.Select(x => x.Name).ToList();
        var random=compression ? null : _services.IndustryStore.RandomOutputs(merged.Keys);
        var recipes=compression ? null : _services.IndustryStore.RefiningRecipes(merged.Keys);
        var pairs=compression?_services.IndustryStore.CompressibleTypes():null;
        if(pairs?.Count==0)throw new InvalidDataException("缺少压缩映射，请导入含 compressibleTypes 的官方 SDE。");
        var rows=new List<SmeltRow>();
        var products=new Dictionary<int,long>();
        var prices=new Dictionary<int,(decimal? Buy,decimal? Sell)>();
        void Add(string kind,int id,long qty)
        {
            if(qty<=0) return;
            if(!prices.TryGetValue(id,out var pair))
            {
                if (average)
                {
                    decimal? Price(bool buy)=>AppraisalService.QuotePrice(_services.Db.GetTypeOrders(region,id,buy),true);
                    pair=(Price(true),Price(false));
                }
                else
                {
                    var (sell,buy)=_services.Db.BestQuotes(region,id);
                    pair=((decimal?)buy,(decimal?)sell);
                }
                prices[id]=pair;
            }
            var name = merged.TryGetValue(id, out var source) ? source.Item.DisplayName : ResolveDisplayName(id);
            rows.Add(new(_services.GetIconImage(id),kind,name,qty,pair.Buy,pair.Sell,AppraisalService.QuoteUnit(pair.Buy,pair.Sell,side)));
        }
        foreach(var (id, entry) in merged) Add("投入",id,entry.Qty);
        foreach(var (id,entry) in merged)
        {
            long qty = entry.Qty;
            if(pairs!=null)
            {
                if(pairs.TryGetValue(id,out var compact))products[compact]=checked(products.GetValueOrDefault(compact)+qty);
                else Add("不压缩",id,qty);
                continue;
            }
            if(random!.TryGetValue(id,out var range))
            {
                skipped.Add($"{entry.Item.DisplayName} 随机产出，原始每批 {range}");
                continue;
            }
            if (!recipes!.TryGetValue(id,out var recipe)) { Add("原物品",id,qty); continue; }
            var result=recipe.Process(qty,rates);
            Add(result.Batches==0?"不足一份":"余料",id,result.Leftover);
            foreach(var (mat,n) in result.Products)
                products[mat]=checked(products.GetValueOrDefault(mat)+n);
        }
        foreach(var (id,qty) in products) Add("产出",id,qty);
        return (rows,skipped,_services.Db.GetHubStamps().GetValueOrDefault(region));
    }

    private TabItem BuildAppraisalTab()
    {
        var tab = new TabItem { Header = "物资估价" };
        var grid = new Grid { Margin = new Thickness(6) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 参数与按钮
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 粘贴提示
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 估价汇总 GroupBox
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 结果表

        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        bar.Children.Add(MakeLabel("折扣 "));
        bar.Children.Add(_discountBox);
        bar.Children.Add(MakeLabel(" 运费 ISK/m³ "));
        bar.Children.Add(_freightBox);
        bar.Children.Add(MakeLabel(" + 货值 % "));
        bar.Children.Add(_freightPercent);
        bar.Children.Add(_refineOresCheck);
        bar.Children.Add(_refineOtherCheck);

        var btnClipboard = new Button { Content = "剪贴板估价", ToolTip = "读取剪贴板并估价", Margin = new Thickness(6, 0, 0, 0) };
        btnClipboard.Click += (_, _) => ReadClipboardAndAppraise();
        bar.Children.Add(btnClipboard);

        var btnEval = new Button { Content = "估价", Margin = new Thickness(4, 0, 0, 0) };
        btnEval.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        btnEval.Click += (_, _) => RunAppraisal();
        bar.Children.Add(btnEval);

        var btnClear = new Button { Content = "清空", Margin = new Thickness(4, 0, 0, 0) };
        btnClear.Click += (_, _) => ClearAppraisal();
        bar.Children.Add(btnClear);

        _refreshPricesBtn.Click += async (_, _) => await RefreshPricesAndAppraiseAsync();
        bar.Children.Add(_refreshPricesBtn);

        var btnRouteAppraisal = new Button { Content = "跨星域估价", Margin = new Thickness(4, 0, 0, 0), ToolTip = "把当前清单按起点空间站卖单采购、终点空间站买单出售计算；只读本地缓存，不包含精炼或折扣设置。" };
        btnRouteAppraisal.Click += (_, _) => ShowRouteAppraisalDialog();
        bar.Children.Add(btnRouteAppraisal);

        Grid.SetRow(bar, 0);
        grid.Children.Add(bar);

        var pasteTip = new TextBlock
        {
            Text = "粘贴物品清单：每行通常为「名称<TAB>数量」，支持从游戏机库/合同/钱包交易日志复制。",
            Margin = new Thickness(2, 0, 0, 3)
        };
        pasteTip.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        var input = new StackPanel();
        input.Children.Add(pasteTip);
        input.Children.Add(_appraisalInputBox);
        _inputPanel.Content = input;
        _inputPanel.ToolTip = pasteTip.Text;
        grid.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Height < 380;
            pasteTip.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            _appraisalInputBox.Height = compact ? 56 : 80;
        };
        Grid.SetRow(_inputPanel, 1);
        grid.Children.Add(_inputPanel);
        _appraisalInputBox.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
            args.Handled = true;
            RunAppraisal();
        };

        foreach (var inputBox in new[] { _discountBox, _freightBox, _freightPercent, _appraisalInputBox })
            inputBox.TextChanged += (_, _) => InvalidateQuote();
        foreach (var check in new[] { _refineOresCheck, _refineOtherCheck })
        {
            check.Checked += (_, _) => InvalidateQuote();
            check.Unchecked += (_, _) => InvalidateQuote();
        }

        var summaryPanel = new StackPanel();
        for (int i = 0; i < 4; i++)
            _appraisalTotals.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 0 ? GridLength.Auto : new GridLength(1, GridUnitType.Star), MinWidth = 112 });
        summaryPanel.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _appraisalTotals
        });
        _appraisalUnresolvedText.TextWrapping = TextWrapping.NoWrap;
        _appraisalUnresolvedText.TextTrimming = TextTrimming.CharacterEllipsis;
        _appraisalUnresolvedText.SetBinding(ToolTipProperty, new Binding("Text") { Source = _appraisalUnresolvedText });
        summaryPanel.Children.Add(_appraisalUnresolvedText);
        var summaryBox = new GroupBox
        {
            Header = _appraisalSummaryText,
            Margin = new Thickness(0, 0, 0, 6),
            Content = summaryPanel
        };
        Grid.SetRow(summaryBox, 2);
        grid.Children.Add(summaryBox);

        // 严格对齐原版 refining_appraisal.py L406-416 的 9 列
        _appraisalGrid.Columns.Add(MakeTextColumn("物品", nameof(AppraisalGridRow.Name), 230, rightAlign: false));
        _appraisalGrid.Columns.Add(MakeTextColumn("数量", nameof(AppraisalGridRow.QuantityDisplay), 80, rightAlign: true));
        _appraisalGrid.Columns.Add(MakeTextColumn("原卖价", nameof(AppraisalGridRow.RawSellDisplay), 110, rightAlign: true));
        _appraisalGrid.Columns.Add(MakeTextColumn("原买价", nameof(AppraisalGridRow.RawBuyDisplay), 110, rightAlign: true));
        _appraisalGrid.Columns.Add(MakeTextColumn("精炼卖价", nameof(AppraisalGridRow.RefinedSellDisplay), 110, rightAlign: true));
        _appraisalGrid.Columns.Add(MakeTextColumn("精炼买价", nameof(AppraisalGridRow.RefinedBuyDisplay), 110, rightAlign: true));
        _appraisalGrid.Columns.Add(MakeTextColumn("方式", nameof(AppraisalGridRow.Method), 140, rightAlign: false));
        _appraisalGrid.Columns.Add(MakeTextColumn("建议", nameof(AppraisalGridRow.Recommendation), 110, rightAlign: false));
        _appraisalGrid.Columns.Add(MakeTextColumn("ISK/m³", nameof(AppraisalGridRow.PerM3Display), 100, rightAlign: true));
        _appraisalGrid.MouseDoubleClick += (_, _) => CopySelectedAppraisalName();

        BusinessWorkspace.FitColumns(_appraisalGrid);
        Grid.SetRow(_appraisalGrid, 3);
        grid.Children.Add(_appraisalGrid);

        tab.Content = grid;
        return tab;
    }

    private void ReadClipboardAndAppraise()
    {
        string text;
        try
        {
            text = Clipboard.GetText();
        }
        catch (Exception ex)
        {
            ShowError("剪贴板", $"无法读取剪贴板：{ex.Message}");
            return;
        }

        _inputPanel.IsExpanded = true;
        _appraisalInputBox.Text = text ?? "";
        RunAppraisal();
    }

    private void ShowRouteAppraisalDialog()
    {
        var text = _appraisalInputBox.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowInfo("物资估价", "请先在上方粘贴物品清单。");
            return;
        }
        var hubs = AppConfig.Hubs.Values.ToList();
        var win = new Window
        {
            Title = "跨星域快速估价 · 起点卖单 → 终点买单",
            Width = 920,
            Height = 540,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this)
        };
        var panel = new DockPanel { Margin = new Thickness(12) };
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        bar.Children.Add(new TextBlock { Text = "采购起点 ", VerticalAlignment = VerticalAlignment.Center });
        var originBox = new ComboBox { Width = 190, ItemsSource = hubs, DisplayMemberPath = nameof(HubInfo.Name) };
        originBox.SelectedItem = hubs.FirstOrDefault(h => h.RegionId == _services.Config.DefaultOriginRegion) ?? hubs[0];
        bar.Children.Add(originBox);
        bar.Children.Add(new TextBlock { Text = "  出售终点 ", VerticalAlignment = VerticalAlignment.Center });
        var destinationBox = new ComboBox { Width = 190, ItemsSource = hubs, DisplayMemberPath = nameof(HubInfo.Name) };
        destinationBox.SelectedItem = hubs.FirstOrDefault(h => h.RegionId == _services.Config.DefaultDestinationRegion) ?? hubs.Last();
        bar.Children.Add(destinationBox);
        var refresh = new Button { Content = "计算", Margin = new Thickness(8, 0, 0, 0) };
        bar.Children.Add(refresh);
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(summary, Dock.Top);
        panel.Children.Add(summary);
        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true };
        grid.Columns.Add(new DataGridTextColumn { Header = "物品", Binding = new Binding(nameof(RouteAppraisalLine.DisplayName)), Width = 190 });
        grid.Columns.Add(new DataGridTextColumn { Header = "数量", Binding = new Binding(nameof(RouteAppraisalLine.Quantity)) { StringFormat = "N0" }, Width = 80 });
        grid.Columns.Add(new DataGridTextColumn { Header = "体积 m³", Binding = new Binding(nameof(RouteAppraisalLine.TotalVolume)) { StringFormat = "N2", TargetNullValue = "—" }, Width = 94 });
        grid.Columns.Add(new DataGridTextColumn { Header = "起点采购额 ISK", Binding = new Binding(nameof(RouteAppraisalLine.PurchaseCost)) { StringFormat = "N2", TargetNullValue = "—" }, Width = 130 });
        grid.Columns.Add(new DataGridTextColumn { Header = "终点出售额 ISK", Binding = new Binding(nameof(RouteAppraisalLine.SaleProceeds)) { StringFormat = "N2", TargetNullValue = "—" }, Width = 130 });
        grid.Columns.Add(new DataGridTextColumn { Header = "说明", Binding = new Binding(nameof(RouteAppraisalLine.Status)), Width = 170 });
        panel.Children.Add(grid);
        win.Content = panel;
        string Station(MarketDepthStation station)
        {
            var state = station.Status switch
            {
                MarketDepthStatus.Expired => " · 已过期",
                MarketDepthStatus.InvalidTime => " · 快照时间异常",
                MarketDepthStatus.Missing => " · 无完整快照",
                _ => ""
            };
            var time = station.StampUnix > 0 ? " · " + DateTimeOffset.FromUnixTimeSeconds(station.StampUnix).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "";
            return station.Name + time + state;
        }
        string Amount(double? value) => value.HasValue ? value.Value.ToString("N2") + " ISK" : "数据不完整";
        void Render()
        {
            if (originBox.SelectedItem is not HubInfo origin || destinationBox.SelectedItem is not HubInfo dest) return;
            try
            {
                var result = _services.Appraisal.EvaluateRoute(text, origin.RegionId, dest.RegionId);
                grid.ItemsSource = result.Lines;
                summary.Text = $"起点 {Station(result.OriginStation)}    终点 {Station(result.DestinationStation)}\n" +
                               $"采购 {Amount(result.TotalPurchase)}    出售 {Amount(result.TotalSaleProceeds)}    毛差价 {Amount(result.GrossProfit)}    体积 {(result.TotalVolume.HasValue ? result.TotalVolume.Value.ToString("N2") + " m³" : "数据不完整")}\n" +
                               "仅按当前本地公开盘口逐档估算：采购用起点卖单、出售用终点买单，优先价优档并考虑各档起订；未扣税费、滑点和运费，不含精炼/折扣设置。";
            }
            catch (Exception ex)
            {
                grid.ItemsSource = null;
                summary.Text = "估价失败：" + ex.Message;
            }
        }
        refresh.Click += (_, _) => Render();
        originBox.SelectionChanged += (_, _) => { if (win.IsLoaded) Render(); };
        destinationBox.SelectionChanged += (_, _) => { if (win.IsLoaded) Render(); };
        Render();
        win.ShowDialog();
    }

    private void ClearAppraisal()
    {
        _inputPanel.IsExpanded = true;
        _appraisalInputBox.Clear();
        ResetQuote();
        SetStatus("已清空。");
    }

    private void InvalidateQuote()
    {
        if (_appraisalGrid.ItemsSource == null) return;
        ResetQuote();
        if (_tabs.SelectedIndex == 1) SetStatus("清单或报价参数已修改，请重新估价。");
    }

    private void ResetQuote()
    {
        _appraisalGrid.ItemsSource = null;
        _appraisalTotals.Children.Clear();
        _appraisalTotals.RowDefinitions.Clear();
        _appraisalSummaryText.Text = "尚未估价。";
        _appraisalUnresolvedText.Text = "";
        _appraisalUnresolvedText.Visibility = Visibility.Collapsed;
    }

    private void CopySelectedAppraisalName()
    {
        if (_appraisalGrid.SelectedItem is not AppraisalGridRow row) return;
        TrySetClipboard(row.Name);
        SetStatus($"已复制物品名称：{row.Name}");
    }

    private bool TryReadAppraisalOptions(out double discount, out double freight, out string error)
    {
        discount = 1.0;
        freight = 0.0;
        error = "";

        var rawDisc = _discountBox.Text.Replace(",", "").Trim();
        if (string.IsNullOrEmpty(rawDisc)) rawDisc = "1";
        if (!TryParseDouble(rawDisc, out discount))
        {
            error = "折扣必须是数字。";
            return false;
        }
        if (discount < 0 || discount > 10)
        {
            error = "折扣应在 0 到 10 之间。";
            return false;
        }

        var rawFreight = _freightBox.Text.Replace(",", "").Trim();
        if (string.IsNullOrEmpty(rawFreight)) rawFreight = "0";
        if (!TryParseDouble(rawFreight, out freight))
        {
            error = "运费必须是数字。";
            return false;
        }
        if (!double.IsFinite(freight) || freight < 0)
        {
            error = "运费不能为负数。";
            return false;
        }
        return true;
    }

    private void RunAppraisal()
    {
        ResetQuote();
        try { CalculateAppraisal(); }
        catch (Exception ex) { ResetQuote(); ShowError("物资估价",ex.Message); }
    }

    private (Dictionary<int,(ItemCatalogRow Item,long Qty)> Items, List<(string Name,long Qty)> Unknown) ReadManifest(string text)
    {
        var merged = new Dictionary<int,(ItemCatalogRow Item,long Qty)>();
        var unresolved = new List<(string,long)>();
        var lookup = new Dictionary<string, ItemCatalogRow?>();
        foreach (var (raw, qty) in AppraisalService.ParseInput(text))
        {
            var token = NormalizeItemName(raw);
            if (token.Length == 0 || qty <= 0) { unresolved.Add((raw,qty)); continue; }
            if (!lookup.TryGetValue(token, out var item))
                lookup[token] = item = _services.Db.FindItemByExactNameOrId(token);
            if (item == null) unresolved.Add((token,qty));
            else merged[item.TypeId] = (item, checked(merged.GetValueOrDefault(item.TypeId).Qty + qty));
        }
        return (merged, unresolved);
    }

    private void CalculateAppraisal()
    {
        if (!TryParseDouble(_freightPercent.Text,out var percent) || !double.IsFinite(percent) || percent is <0 or >100)
        {
            ShowError("运费","百分比请输入 0 至 100。");
            return;
        }
        if (!TryReadSettingsFromUi(out var parsedSettings, out var settingsErr))
        {
            ShowError("精炼设置", settingsErr);
            return;
        }

        if (!TryReadAppraisalOptions(out var discount, out var freight, out var optErr))
        {
            ShowError("估价设置", optErr);
            return;
        }

        var text = _appraisalInputBox.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowInfo("物资估价", "请先粘贴物品清单。");
            return;
        }

        var regionId = _services.Config.DefaultOriginRegion;
        var (merged, unresolved) = ReadManifest(text);
        var rows = new List<AppraisalGridRow>(merged.Count);
        var prices = UnitPrices(regionId);
        bool rawComplete = merged.Count > 0 && unresolved.Count == 0;
        decimal totalRawSell = 0, totalRawBuy = 0;
        double totalVolume = 0;
        long totalQty = 0;
        var rates = Rates(parsedSettings);
        var refineOres = _refineOresCheck.IsChecked == true;
        var refineOther = _refineOtherCheck.IsChecked == true;
        var randomRanges = _services.IndustryStore.RandomOutputs(refineOres || refineOther ? merged.Keys : []);
        var recipes = _services.IndustryStore.RefiningRecipes(refineOres || refineOther ? merged.Keys : []);
        bool volumeKnown = true;

        foreach (var (typeId, (item, qty)) in merged)
        {
            var (sellUnit, buyUnit, quoted) = prices(typeId);
            rawComplete &= quoted;
            var rawSell = qty * sellUnit;
            var rawBuy = qty * buyUnit;
            var volume = item.EffectiveVolume * qty;
            volumeKnown &= volume > 0 && double.IsFinite(volume);

            double? refSell = null, refBuy = null;
            recipes.TryGetValue(typeId, out var recipe);
            var methodText = "原物品";
            var advice = "";
            if(randomRanges.TryGetValue(typeId,out var range))
            {
                methodText="随机产出 · 未计入精炼";
                advice="原始每批 "+range;
            }
            else if (recipe != null && (recipe.IsOre ? refineOres : refineOther))
            {
                var (batches, leftover, rate, products) = recipe.Process(qty, rates);
                double rs = leftover * sellUnit, rb = leftover * buyUnit;
                bool comparable = quoted;
                foreach (var (mid, amount) in products)
                {
                    var (ms, mb, priced) = prices(mid);
                    comparable &= priced;
                    rs += amount * ms;
                    rb += amount * mb;
                }
                refSell = rs;
                refBuy = rb;
                var diff = rs - rawSell;
                methodText = $"{batches:N0} 批 · 余 {leftover:N0} · {rate:F2}%";
                advice = batches == 0 ? $"不足一份（{recipe.Portion}）" :
                    !comparable ? "报价不完整，仅供参考" :
                    diff > 0 ? $"建议精炼(+{FormatCompactIsk(diff)})" : $"建议直卖({FormatCompactIsk(diff)})";
            }

            totalRawSell += qty * (decimal)sellUnit;
            totalRawBuy += qty * (decimal)buyUnit;
            if (volume > 0 && double.IsFinite(volume)) totalVolume += volume;
            totalQty = checked(totalQty + qty);

            var perM3 = volume > 0 ? FormatIsk(rawSell / volume) : "—";
            rows.Add(new AppraisalGridRow(
                typeId,
                item.DisplayName,
                qty.ToString("N0", CultureInfo.InvariantCulture),
                FormatIsk(rawSell),
                FormatIsk(rawBuy),
                refSell.HasValue ? FormatIsk(refSell.Value) : "-",
                refBuy.HasValue ? FormatIsk(refBuy.Value) : "-",
                methodText,
                advice,
                perM3,
                rawSell));
        }

        rows.Sort((a, b) => b.SortKey.CompareTo(a.SortKey));
        _appraisalGrid.ItemsSource = rows;
        if (rows.Count > 0 && ActualHeight < 620) _inputPanel.IsExpanded = false;

        if (rows.Count > 0)
        {
            var cost = (decimal)AppraisalService.VolumeFreight(totalVolume, freight);
            _appraisalSummaryText.Text = $"估价汇总　{rows.Count:N0} 种 / {totalQty:N0} 件　{totalVolume:N2} m³　基础运费 {cost:N2} ISK"
                + (unresolved.Count > 0 ? "　仅计已识别物品" : "")
                + (rawComplete ? "" : "　报价不完整");
            if (!volumeKnown) _appraisalSummaryText.Text += "　部分体积未知";
            if (freight > 0 && !volumeKnown) _appraisalSummaryText.Text += "，无法核算最终运费";
            else ShowQuote(totalRawSell, totalRawBuy, (decimal)discount, cost, (decimal)percent, rawComplete);
        }

        if (unresolved.Count > 0)
        {
            var shown = unresolved.Take(20).Select(u => $"{u.Name}×{u.Qty}");
            var suffix = unresolved.Count > 20 ? " ..." : "";
            _appraisalUnresolvedText.Text = "未识别：" + string.Join("、", shown) + suffix;
            _appraisalUnresolvedText.Visibility = Visibility.Visible;
        }
        else
        {
            _appraisalUnresolvedText.Text = "";
            _appraisalUnresolvedText.Visibility = Visibility.Collapsed;
        }

        var refineHint = merged.Count > 0 && recipes.Count == 0 && (refineOres || refineOther)
            ? "（所选物品无本地精炼配方）"
            : "";
        var basis = parsedSettings == _settings ? "" : "（本次估价使用未保存的预览参数）";
        SetStatus($"估价完成：{rows.Count} 种物品，未识别 {unresolved.Count} 种。{basis}{refineHint}");
    }

    private void ShowQuote(decimal sell, decimal buy, decimal discount, decimal freight, decimal percent, bool complete)
    {
        var ask = AppraisalService.QuoteTotals(sell, discount, freight, percent);
        var bid = AppraisalService.QuoteTotals(buy, discount, freight, percent);
        var mid = AppraisalService.QuoteTotals((sell + buy) / 2m, discount, freight, percent);
        void Row(bool highlight, params string[] cells)
        {
            int row = _appraisalTotals.RowDefinitions.Count;
            _appraisalTotals.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int column = 0; column < cells.Length; column++)
            {
                var cell = new TextBlock
                {
                    Text = cells[column], TextAlignment = TextAlignment.Center, Padding = new Thickness(8, 2, 8, 2),
                    FontWeight = highlight ? FontWeights.SemiBold : FontWeights.Normal
                };
                if (highlight) cell.SetResourceReference(TextBlock.BackgroundProperty, "CardBgBrush");
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, column);
                _appraisalTotals.Children.Add(cell);
            }
        }
        static string Isk(decimal value) => value.ToString("N2", CultureInfo.InvariantCulture);
        string Middle(decimal value) => complete ? Isk(value) : "缺双边报价";
        Row(true, "价格项目", "卖价 (ISK)", "买价 (ISK)", "中间价 (ISK)");
        Row(false, "原始估价", Isk(ask.Original), Isk(bid.Original), Middle(mid.Original));
        Row(false, $"折扣价 × {discount:G29}", Isk(ask.Discounted), Isk(bid.Discounted), Middle(mid.Discounted));
        Row(false, $"货值附加费 {percent:G29}%", Isk(ask.Surcharge), Isk(bid.Surcharge), Middle(mid.Surcharge));
        Row(true, "最终价格", Isk(ask.Final), Isk(bid.Final), Middle(mid.Final));
    }

    private async Task RefreshPricesAndAppraiseAsync()
    {
        var text = _appraisalInputBox.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowInfo("物资估价", "请先粘贴物品清单。");
            return;
        }

        var regionId = _services.Config.DefaultOriginRegion;
        _refreshPricesBtn.IsEnabled = false;
        try
        {
            await _host.RunReadAsync("刷新盘口并估价", async (progress, ct) =>
            {
                progress.Report(("正在刷新全服均价与盘口...", 5));
                await Task.Run(async () =>
                {
                    var prices = _services.MarketSync.SyncGlobalPricesAsync(ct);
                    if (AppConfig.Hubs.ContainsKey(regionId))
                        await Task.WhenAll(prices, _services.MarketSync.SyncHubOrdersAsync(regionId, progress: progress, ct: ct));
                    else await prices;
                }, ct);
            }, resourceKey: $"appraisal:{regionId}");

            RunAppraisal();
        }
        finally
        {
            _refreshPricesBtn.IsEnabled = true;
        }
    }

    // ------------------------------------------------------------------
    // 需求表弹窗（对照 DemandDialog）
    // ------------------------------------------------------------------
    private Window BuildDemandDialog()
    {
        var win = new Window
        {
            Title = "精炼需求表",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.CanResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        win.SetResourceReference(Control.BackgroundProperty, "AppBgBrush");

        var ids = CommonMinerals.Select(m => m.TypeId).ToList();
        foreach (var tid in _demand.Keys.OrderBy(k => k))
        {
            if (!ids.Contains(tid)) ids.Add(tid);
        }

        var boxes = new Dictionary<int, TextBox>();
        var body = new StackPanel { Margin = new Thickness(12) };
        body.Children.Add(new TextBlock
        {
            Text = "需要精炼出的矿物数量（留空为 0）",
            Margin = new Thickness(0, 0, 0, 8)
        });

        var table = new Grid();
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });

        for (var i = 0; i < ids.Count; i++)
        {
            var tid = ids[i];
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var nameLbl = new TextBlock
            {
                Text = ResolveMineralName(tid),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 3, 10, 3)
            };
            Grid.SetRow(nameLbl, i);
            Grid.SetColumn(nameLbl, 0);
            table.Children.Add(nameLbl);

            var tb = new TextBox { Margin = new Thickness(0, 2, 0, 2) };
            if (_demand.TryGetValue(tid, out var qty) && qty > 0)
                tb.Text = qty.ToString(CultureInfo.InvariantCulture);
            Grid.SetRow(tb, i);
            Grid.SetColumn(tb, 1);
            table.Children.Add(tb);
            boxes[tid] = tb;
        }
        body.Children.Add(table);

        var btnBar = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var btnClip = new Button { Content = "从剪贴板导入" };
        btnClip.Click += (_, _) =>
        {
            string text;
            try { text = Clipboard.GetText(); }
            catch (Exception ex) { ShowError("剪贴板", $"无法读取剪贴板：{ex.Message}", win); return; }

            var matched = 0;
            var ignored = 0;
            foreach (var (rawName, qty) in AppraisalService.ParseInput(text))
            {
                if(qty<=0){ ignored++; continue; }
                var token = NormalizeItemName(rawName);
                var item = _services.Db.FindItemByExactNameOrId(token);
                var tid = item?.TypeId ?? MatchCommonMineralByFallbackName(token);
                if (tid.HasValue && boxes.TryGetValue(tid.Value, out var tb))
                {
                    tb.Text = qty.ToString(CultureInfo.InvariantCulture);
                    matched++;
                }
                else
                {
                    ignored++;
                }
            }
            MessageBox.Show(win, $"已识别 {matched} 行，忽略 {ignored} 行（不在需求表中的物品）。", "需求表", MessageBoxButton.OK, MessageBoxImage.Information);
        };
        DockPanel.SetDock(btnClip, Dock.Left);
        btnBar.Children.Add(btnClip);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = new Button { Content = "取消", Margin = new Thickness(0, 0, 6, 0) };
        btnCancel.Click += (_, _) => { win.DialogResult = false; win.Close(); };
        rightBtns.Children.Add(btnCancel);

        var btnSave = new Button { Content = "保存" };
        btnSave.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        btnSave.Click += (_, _) =>
        {
            var next = new Dictionary<int, long>();
            foreach (var (tid, tb) in boxes)
            {
                var raw = tb.Text.Replace(",", "").Trim();
                if (string.IsNullOrEmpty(raw)) continue;
                if (!TryParseDouble(raw, out var val))
                {
                    ShowError("需求表", $"数量必须是数字：{raw}", win);
                    return;
                }
                if (val < 0)
                {
                    ShowError("需求表", "数量不能为负数。", win);
                    return;
                }
                var q = (long)Math.Floor(val);
                if (q > 0) next[tid] = q;
            }
            _demand.Clear();
            foreach (var kv in next) _demand[kv.Key] = kv.Value;
            win.DialogResult = true;
            win.Close();
        };
        rightBtns.Children.Add(btnSave);
        btnBar.Children.Add(rightBtns);
        body.Children.Add(btnBar);

        var hint = new TextBlock
        {
            Text = "每行支持：矿物名称<TAB>数量。只识别上表中的物品。",
            Margin = new Thickness(0, 8, 0, 0)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        body.Children.Add(hint);

        win.Content = body;
        return win;
    }

    private string? ShowQuantityDialog(string title, string prompt, string initialValue)
    {
        var win = new Window
        {
            Title = title,
            Width = 320,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        win.SetResourceReference(Control.BackgroundProperty, "AppBgBrush");
        var owner = Window.GetWindow(this);
        if (owner is not null) win.Owner = owner;

        var box = new TextBox { Text = initialValue, Margin = new Thickness(0, 6, 0, 10) };
        var sp = new StackPanel { Margin = new Thickness(12) };
        sp.Children.Add(new TextBlock { Text = prompt });
        sp.Children.Add(box);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", Margin = new Thickness(0, 0, 6, 0) };
        cancel.Click += (_, _) => { win.DialogResult = false; win.Close(); };
        var ok = new Button { Content = "确定" };
        ok.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        ok.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(cancel);
        btns.Children.Add(ok);
        sp.Children.Add(btns);

        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { win.DialogResult = true; win.Close(); } };
        win.Content = sp;
        win.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };

        return win.ShowDialog() == true ? box.Text : null;
    }

    // ------------------------------------------------------------------
    // 定价与辅助函数（对齐 app/dealer/pricing.py & app/utils.py）
    // ------------------------------------------------------------------
    private Func<int,(double Sell,double Buy,bool Complete)> UnitPrices(int regionId)
    {
        Dictionary<int, double>? custom = null;
        var cache = new Dictionary<int,(double Sell,double Buy,bool Complete)>();
        return id =>
        {
            if (cache.TryGetValue(id,out var value)) return value;
            custom ??= _services.ExtendedStore.GetCustomPriceMap();
            if (custom.TryGetValue(id,out var price) && price>0) return (price,price,true);
            var (sell,buy) = _services.Db.BestQuotes(regionId,id);
            if (sell.HasValue && buy.HasValue) return cache[id] = (sell.Value,buy.Value,true);
            var item = _services.Db.FindItemByExactNameOrId(id.ToString(CultureInfo.InvariantCulture));
            var fallback = item?.AveragePrice is > 0 ? item.AveragePrice.Value : item?.AdjustedPrice ?? 0.0;
            return cache[id] = (sell ?? fallback,buy ?? fallback,false);
        };
    }

    private string ResolveDisplayName(int typeId)
    {
        var item = _services.Db.FindItemByExactNameOrId(typeId.ToString(CultureInfo.InvariantCulture));
        return item?.DisplayName ?? ResolveMineralName(typeId);
    }

    private string ResolveMineralName(int typeId)
    {
        var item = _services.Db.FindItemByExactNameOrId(typeId.ToString(CultureInfo.InvariantCulture));
        if (item is not null) return item.DisplayName;
        var common = CommonMinerals.FirstOrDefault(m => m.TypeId == typeId);
        return !string.IsNullOrEmpty(common.FallbackName) ? common.FallbackName : $"物品 {typeId}";
    }

    private static int? MatchCommonMineralByFallbackName(string name)
    {
        foreach (var (tid, fallback) in CommonMinerals)
        {
            if (string.Equals(fallback, name, StringComparison.OrdinalIgnoreCase))
                return tid;
        }
        return null;
    }

    private static string NormalizeItemName(string raw)
    {
        var s = (raw ?? "").Trim().Trim('\ufeff').Replace('\u00a0', ' ');
        while (s.EndsWith('*')) s = s[..^1].TrimEnd();
        return s;
    }

    private static string FormatIsk(double value) =>
        value.ToString("N2", CultureInfo.InvariantCulture);

    private static string FormatCompactIsk(double value)
    {
        var sign = value < 0 ? "-" : "";
        var abs = Math.Abs(value);
        return $"{sign}{abs.ToString("N2", CultureInfo.InvariantCulture)}";
    }

    private static string FormatCompactPercent(double value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string FormatSkill(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    private static bool TryParseDouble(string text, out double value)
    {
        var clean = (text ?? "").Replace(",", "").Trim();
        return double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
               && double.IsFinite(value);
    }

    private static bool TryReadRange(string raw, string label, double low, double high, out double value, out string error)
    {
        if (!TryParseDouble(raw, out value))
        {
            error = $"{label} 必须是数字。";
            return false;
        }
        if (value < low || value > high)
        {
            error = $"{label} 必须在 {low} 到 {high} 之间。";
            return false;
        }
        error = "";
        return true;
    }

    private static TextBlock MakeLabel(string text) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static DataGridTextColumn MakeTextColumn(string header, string bindingPath, double width, bool rightAlign)
    {
        var col = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(bindingPath),
            Width = width
        };
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(4,3,4,3)));
        if (rightAlign) style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        col.ElementStyle = style;
        return col;
    }

    private void SetStatus(string message) => _statusText.Text = message;

    private static void TrySetClipboard(string text)
    {
        try { Clipboard.SetText(text); }
        catch { /* 忽略剪贴板占用异常 */ }
    }

    private void ShowError(string title, string message, Window? explicitOwner = null)
    {
        var owner = explicitOwner ?? Window.GetWindow(this);
        if (owner is not null)
            MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        else
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void ShowInfo(string title, string message)
    {
        var owner = Window.GetWindow(this);
        if (owner is not null)
            MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        else
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
