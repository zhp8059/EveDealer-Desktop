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

/// <summary>
/// 1:1 复刻原版 desktop/dealer_ui/refining_appraisal.py（RefiningSettingsPanel + RefiningAppraisalWindow）：
/// 顶部「精炼设置（技能 / 植入体 / 设施）」+ 中间双标签页（精炼配矿 / 物资估价，默认选中物资估价）+ 底部状态提示行。
/// </summary>
public sealed class AppraisalView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    // ------------------------------------------------------------------
    // 常量（严格对齐 app/dealer/refining.py）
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

    private static readonly FacilityPresetOption[] FacilityPresets =
    [
        new("50.00% - NPC站 / 无改装高安堡垒", 50.0),
        new("52.00% - AGC 1级 / M站0级 / T1改高安堡垒", 52.0),
        new("54.00% - AGC 2级 / M站1级 / T2改高安堡垒", 54.0),
        new("57.00% - AGC 3级 / M站2级", 57.0),
        new("60.00% - M站3级", 60.0),
        new("55.12% - T1改低安堡垒", 55.12),
        new("58.24% - T1改00堡垒", 58.24),
        new("57.24% - T2改低安堡垒", 57.24),
        new("60.48% - T2改00堡垒", 60.48),
        new("自定义", null)
    ];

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
    private readonly ComboBox _presetCombo = new() { Width = 290 };
    private readonly TextBox _facilityBox = new() { Width = 58, Text = "50" };
    private readonly TextBox _reprocessingBox = new() { Width = 40, Text = "5" };
    private readonly TextBox _efficiencyBox = new() { Width = 40, Text = "5" };
    private readonly TextBox _oreSkillBox = new() { Width = 40, Text = "5" };
    private readonly TextBox _scrapmetalBox = new() { Width = 40, Text = "5" };
    private readonly ComboBox _implantCombo = new() { Width = 140 };
    private readonly CheckBox _npcStandingCheck = new() { Content = "NPC站声望修正", Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBox _npcStandingBox = new() { Width = 52, Text = "0" };
    private bool _updatingPreset;

    // ------------------------------------------------------------------
    // 双标签页 & 状态栏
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
        Text = "按完整份数计算，每份产出向下取整。缺少配方时，请在设置中重新导入 SDE。"
    };
    private readonly DataGrid _oreGrid = new();
    private readonly DataGrid _mixGrid = new();
    private readonly TextBlock _mixSummaryText = new() { Text = "尚未加入矿石。", TextWrapping = TextWrapping.Wrap };
    private readonly DataGrid _mixOutputGrid = new();

    // ------------------------------------------------------------------
    // Tab 1：物资估价控件
    // ------------------------------------------------------------------
    private readonly TextBox _discountBox = new() { Width = 56, Text = "1.0" };
    private readonly TextBox _freightBox = new() { Width = 90, Text = "0" };
    private readonly CheckBox _refineOresCheck = new() { Content = "原矿都精炼", IsChecked = true, Margin = new Thickness(8, 0, 0, 0) };
    private readonly CheckBox _refineOtherCheck = new() { Content = "其它可精炼物品也精炼", IsChecked = false, Margin = new Thickness(8, 0, 0, 0) };
    private readonly Button _refreshPricesBtn = new() { Content = "刷新盘口并估价(慢)", Margin = new Thickness(4, 0, 0, 0) };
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
    private readonly Dictionary<int, OreRow> _oreIndex = [];
    private readonly Dictionary<int, long> _demand = [];

    private sealed class RefiningSettings
    {
        public double FacilityPercent { get; set; } = 50.0;
        public double Reprocessing { get; set; } = 5.0;
        public double Efficiency { get; set; } = 5.0;
        public double OreSkill { get; set; } = 5.0;
        public double Scrapmetal { get; set; } = 5.0;
        public string Implant { get; set; } = "none";
        public bool UseNpcStanding { get; set; }
        public double NpcStanding { get; set; }
    }

    private sealed record OreRow(int TypeId, string Name, string GroupName, string YieldDisplay, int PortionSize, double YieldFraction);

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
        _settings = LoadRefiningSettings();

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
        _tabs.SelectedIndex = 1; // 默认选中「物资估价」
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

    internal string SelectedRoute => _tabs.SelectedIndex == 0 ? "refining" : "appraisal";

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
            Header = "精炼设置（技能 / 植入体 / 设施）",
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

        var tip = new TextBlock
        {
            Text = "设施产率已含建筑/安等/改装件；声望修正仅在设施 50% 时生效。",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        tip.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        row2.Children.Add(tip);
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
        var matched = FacilityPresets.FirstOrDefault(p => p.Percent.HasValue && Math.Abs(p.Percent.Value - val) < 0.005);
        _presetCombo.SelectedItem = matched ?? FacilityPresets[^1];
        _updatingPreset = false;
    }

    private void ApplySettingsToUi(RefiningSettings s)
    {
        _updatingPreset = true;
        _facilityBox.Text = FormatCompactPercent(s.FacilityPercent);
        var matched = FacilityPresets.FirstOrDefault(p => p.Percent.HasValue && Math.Abs(p.Percent.Value - s.FacilityPercent) < 0.005);
        _presetCombo.SelectedItem = matched ?? FacilityPresets[^1];
        _updatingPreset = false;

        _reprocessingBox.Text = FormatSkill(s.Reprocessing);
        _efficiencyBox.Text = FormatSkill(s.Efficiency);
        _oreSkillBox.Text = FormatSkill(s.OreSkill);
        _scrapmetalBox.Text = FormatSkill(s.Scrapmetal);

        var imp = ImplantOptions.FirstOrDefault(o => string.Equals(o.Key, s.Implant, StringComparison.OrdinalIgnoreCase))
                  ?? ImplantOptions[0];
        _implantCombo.SelectedItem = imp;

        _npcStandingCheck.IsChecked = s.UseNpcStanding;
        _npcStandingBox.Text = FormatSkill(s.NpcStanding);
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

        var implantKey = (_implantCombo.SelectedItem as ImplantOption)?.Key ?? "none";
        settings = new RefiningSettings
        {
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

        _settings = parsed;
        try
        {
            SaveRefiningSettings(_settings);
        }
        catch (Exception ex)
        {
            ShowError("保存设置失败", ex.Message);
            return;
        }

        RefreshOreList();
        RefreshMix();
        SetStatus($"精炼设置已保存（当前矿石综合精炼率：{ComputeYieldFraction(isOre: true, _settings) * 100:F2}%）。");
    }

    private double ComputeYieldFraction(bool isOre, RefiningSettings s)
    {
        var basePct = Math.Clamp(s.FacilityPercent, 0.0, 100.0);
        var standingFactor = 1.0;
        if (s.UseNpcStanding && Math.Abs(basePct - 50.0) < 0.01)
        {
            standingFactor = 1.0 - Math.Max(0.0, 5.0 - Math.Clamp(s.NpcStanding, 0.0, 10.0) * 0.75) / 100.0;
            standingFactor = Math.Clamp(standingFactor, 0.95, 1.0);
        }

        var specific = isOre ? s.OreSkill : s.Scrapmetal;
        var implantMult = ImplantOptions.FirstOrDefault(i => i.Key == s.Implant)?.Multiplier ?? 1.0;
        var factor = (basePct / 100.0)
                     * standingFactor
                     * (1.0 + s.Reprocessing * 0.03)
                     * (1.0 + s.Efficiency * 0.02)
                     * (1.0 + specific * 0.02)
                     * implantMult;
        return Math.Clamp(factor, 0.0, 1.0);
    }

    private string SettingsFilePath => Path.Combine(_services.Config.DataDirectory, "refining-settings.json");

    private RefiningSettings LoadRefiningSettings()
    {
        try
        {
            var path = SettingsFilePath;
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<RefiningSettings>(File.ReadAllText(path));
                if (loaded is not null) return loaded;
            }
        }
        catch
        {
            // 忽略损坏配置，回退默认值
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
        var yieldFrac = ComputeYieldFraction(isOre: true, _settings);
        var yieldStr = $"{yieldFrac * 100:F2}%";

        var rows = new List<OreRow>();
        _oreIndex.Clear();

        try
        {
            // 若用户输入了搜索词，则从本地 SDE 物品目录检索；否则按矿种模式匹配常见矿石关键字
            var searchTerms = string.IsNullOrEmpty(query)
                ? mode switch
                {
                    "ice" => new[] { "冰" },
                    "moon" => new[] { "卫星" },
                    _ => new[] { "矿石", "凡晶石", "灼烧岩", "干焦岩", "斜长岩", "水硼砂", "奥贝尔石", "杰斯贝矿", "希莫非特", "同位原矿", "片麻岩", "黑赭石", "灰岩", "克洛基石", "双多特石", "艾克诺岩", "基腹断岩" }
                }
                : new[] { query };

            var seen = new HashSet<int>();
            foreach (var term in searchTerms)
            {
                foreach (var item in _services.Db.SearchItems(term, 120))
                {
                    if (!seen.Add(item.TypeId)) continue;
                    var portion = mode == "ice" ? 1 : 100;
                    var ore = new OreRow(item.TypeId, item.DisplayName, item.GroupName, yieldStr, portion, yieldFrac);
                    rows.Add(ore);
                    _oreIndex[item.TypeId] = ore;
                    if (rows.Count >= 500) break;
                }
                if (rows.Count >= 500) break;
            }
        }
        catch
        {
            // SDE 未导入时保持空表不崩溃
        }

        _oreGrid.ItemsSource = rows;
    }

    private void AddSelectedOre()
    {
        if (_oreGrid.SelectedItem is not OreRow ore) return;
        var portion = Math.Max(1, ore.PortionSize);
        _mix[ore.TypeId] = _mix.GetValueOrDefault(ore.TypeId) + portion;
        RefreshMix();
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
        var next = Math.Max(0, _mix.GetValueOrDefault(typeId.Value) + delta);
        if (next <= 0) _mix.Remove(typeId.Value);
        else _mix[typeId.Value] = next;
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

        if (!TryParseDouble(input, out var parsed) || parsed < 0)
        {
            ShowError("输入错误", "数量必须是非负数字。");
            return;
        }

        var qty = (long)Math.Floor(parsed);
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
        var selectedId = SelectedMixTypeId();
        var regionId = _services.Config.DefaultOriginRegion;
        var yieldFrac = ComputeYieldFraction(isOre: true, _settings);

        var mixRows = new List<MixRow>();
        double inputSell = 0, inputBuy = 0;
        long totalLeftover = 0;
        var producedMap = new Dictionary<int, long>();
        var typeMaterialsCache = LoadTypeMaterialsMap();

        foreach (var (tid, qty) in _mix)
        {
            if (qty <= 0) continue;
            var portion = _oreIndex.TryGetValue(tid, out var ore) ? Math.Max(1, ore.PortionSize) : GetPortionSize(tid);
            var batches = qty / portion;
            var leftover = qty - batches * portion;
            totalLeftover += leftover;

            var name = ore?.Name ?? ResolveDisplayName(tid);
            mixRows.Add(new MixRow(
                tid,
                name,
                qty.ToString("N0", CultureInfo.InvariantCulture),
                batches.ToString("N0", CultureInfo.InvariantCulture),
                leftover.ToString("N0", CultureInfo.InvariantCulture),
                $"{yieldFrac * 100:F2}%"));

            var (sellUnit, buyUnit) = GetUnitPrices(regionId, tid);
            inputSell += qty * sellUnit;
            inputBuy += qty * buyUnit;

            if (batches > 0 && typeMaterialsCache.TryGetValue(tid, out var mats))
            {
                foreach (var (matId, baseQty) in mats)
                {
                    var perBatch = (long)Math.Floor(baseQty * yieldFrac);
                    var totalMat = perBatch * batches;
                    if (totalMat > 0)
                        producedMap[matId] = producedMap.TryGetValue(matId, out var prev) ? prev + totalMat : totalMat;
                }
            }
        }

        _mixGrid.ItemsSource = mixRows;
        if (selectedId.HasValue)
        {
            var toSelect = mixRows.FirstOrDefault(r => r.TypeId == selectedId.Value);
            if (toSelect is not null) _mixGrid.SelectedItem = toSelect;
        }

        double outputSell = 0, outputBuy = 0;
        foreach (var (matId, matQty) in producedMap)
        {
            var (ms, mb) = GetUnitPrices(regionId, matId);
            outputSell += matQty * ms;
            outputBuy += matQty * mb;
        }

        if (mixRows.Count == 0)
        {
            _mixSummaryText.Text = "尚未加入矿石。";
        }
        else if (typeMaterialsCache.Count == 0)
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
                $"精炼后：卖 {FormatCompactIsk(outputSell)} / 买 {FormatCompactIsk(outputBuy)}  (差额 卖 {FormatCompactIsk(outputSell - inputSell)} / 买 {FormatCompactIsk(outputBuy - inputBuy)})\n" +
                $"产出矿物 {producedMap.Count} 种  |  未精炼余量合计：{totalLeftover:N0} 件";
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
            var (sellUnit, _) = GetUnitPrices(regionId, tid);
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
        bar.Children.Add(MakeLabel("   运费(ISK) "));
        bar.Children.Add(_freightBox);
        bar.Children.Add(_refineOresCheck);
        bar.Children.Add(_refineOtherCheck);

        var btnClipboard = new Button { Content = "读取剪贴板并估价", Margin = new Thickness(12, 0, 0, 0) };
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

        var btnRouteAppraisal = new Button { Content = "跨星域快速估价", Margin = new Thickness(4, 0, 0, 0), ToolTip = "把当前清单按起点空间站卖单采购、终点空间站买单出售计算；只读本地缓存，不包含精炼或折扣设置。" };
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
        Grid.SetRow(_inputPanel, 1);
        grid.Children.Add(_inputPanel);
        _appraisalInputBox.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
            args.Handled = true;
            RunAppraisal();
        };

        var summaryPanel = new StackPanel();
        summaryPanel.Children.Add(_appraisalSummaryText);
        summaryPanel.Children.Add(_appraisalUnresolvedText);
        var summaryBox = new GroupBox
        {
            Header = "估价汇总（先按原物品，再按所选精炼选项计算采用值）",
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
        _appraisalGrid.ItemsSource = null;
        _appraisalSummaryText.Text = "尚未估价。";
        _appraisalUnresolvedText.Text = "";
        _appraisalUnresolvedText.Visibility = Visibility.Collapsed;
        SetStatus("已清空。");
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
        if (freight < 0)
        {
            error = "运费不能为负数。";
            return false;
        }
        return true;
    }

    private void RunAppraisal()
    {
        if (!TryReadSettingsFromUi(out var parsedSettings, out var settingsErr))
        {
            ShowError("精炼设置", settingsErr);
            return;
        }
        _settings = parsedSettings;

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
        var parsed = AppraisalService.ParseInput(text);

        var merged = new Dictionary<int, (ItemCatalogRow Item, long Qty)>();
        var unresolved = new List<(string Name, long Qty)>();

        foreach (var (rawToken, qty) in parsed)
        {
            var token = NormalizeItemName(rawToken);
            if (string.IsNullOrEmpty(token) || qty <= 0) continue;

            var item = _services.Db.FindItemByExactNameOrId(token);
            if (item is null)
            {
                unresolved.Add((token, qty));
                continue;
            }

            if (merged.TryGetValue(item.TypeId, out var prev))
                merged[item.TypeId] = (prev.Item, prev.Qty + qty);
            else
                merged[item.TypeId] = (item, qty);
        }

        var rows = new List<AppraisalGridRow>(merged.Count);
        double totalRawSell = 0, totalRawBuy = 0;
        double totalChosenSell = 0, totalChosenBuy = 0;
        double totalVolume = 0;
        long totalQty = 0;
        var typeMaterialsCache = LoadTypeMaterialsMap();
        var refineOres = _refineOresCheck.IsChecked == true;
        var refineOther = _refineOtherCheck.IsChecked == true;

        foreach (var (typeId, (item, qty)) in merged)
        {
            var (sellUnit, buyUnit) = GetUnitPrices(regionId, typeId, item);
            var rawSell = qty * sellUnit;
            var rawBuy = qty * buyUnit;
            var volume = item.EffectiveVolume * qty;

            double? refSell = null, refBuy = null;
            var isOre = _oreIndex.ContainsKey(typeId);
            var canRefine = typeMaterialsCache.TryGetValue(typeId, out var mats) && mats.Count > 0;
            var shouldRefine = canRefine && ((isOre && refineOres) || (!isOre && refineOther));

            if (canRefine)
            {
                var portion = Math.Max(1, _oreIndex.TryGetValue(typeId, out var oInfo) ? oInfo.PortionSize : GetPortionSize(typeId));
                var batches = qty / portion;
                var leftover = qty - batches * portion;
                var y = ComputeYieldFraction(isOre, _settings);
                double rs = leftover * sellUnit, rb = leftover * buyUnit;
                if (batches > 0)
                {
                    foreach (var (mid, baseQty) in mats!)
                    {
                        var outQty = (long)Math.Floor(baseQty * y) * batches;
                        if (outQty <= 0) continue;
                        var (ms, mb) = GetUnitPrices(regionId, mid);
                        rs += outQty * ms;
                        rb += outQty * mb;
                    }
                }
                refSell = rs;
                refBuy = rb;
            }

            var useRefined = shouldRefine && refSell.HasValue;
            var chosenSell = useRefined ? refSell!.Value : rawSell;
            var chosenBuy = useRefined ? refBuy!.Value : rawBuy;
            var methodText = useRefined ? "精炼" : "原物品";
            var advice = "";
            if (refSell.HasValue)
            {
                var diff = refSell.Value - rawSell;
                advice = diff > 0 ? $"建议精炼(+{FormatCompactIsk(diff)})" : $"建议直卖({FormatCompactIsk(diff)})";
            }

            totalRawSell += rawSell;
            totalRawBuy += rawBuy;
            totalChosenSell += chosenSell;
            totalChosenBuy += chosenBuy;
            totalVolume += volume;
            totalQty += qty;

            var perM3 = volume > 0 ? chosenSell / volume : 0.0;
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
                FormatIsk(perM3),
                chosenSell * discount));
        }

        rows.Sort((a, b) => b.SortKey.CompareTo(a.SortKey));
        _appraisalGrid.ItemsSource = rows;
        if (rows.Count > 0 && ActualHeight < 620) _inputPanel.IsExpanded = false;

        var discSell = totalChosenSell * discount;
        var discBuy = totalChosenBuy * discount;
        var netSell = discSell - freight;
        var netBuy = discBuy - freight;

        _appraisalSummaryText.Text =
            $"原物品：卖 {FormatCompactIsk(totalRawSell)} / 买 {FormatCompactIsk(totalRawBuy)}\n" +
            $"采用估值（折扣 {discount:F2}）：卖 {FormatCompactIsk(discSell)} / 买 {FormatCompactIsk(discBuy)}\n" +
            $"净额（运费 {FormatIsk(freight)}）：卖 {FormatCompactIsk(netSell)} / 买 {FormatCompactIsk(netBuy)}\n" +
            $"物品 {rows.Count} 种 / 数量 {totalQty:N0} / 总体积 {totalVolume:N2} m³";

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

        var refineHint = typeMaterialsCache.Count == 0 && (refineOres || refineOther)
            ? "（本地尚未导入 sde_type_materials，请先到「设置」重新导入 SDE）"
            : "";
        SetStatus($"估价完成：{rows.Count} 种物品，未识别 {unresolved.Count} 种。{refineHint}");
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
            await _host.RunTaskAsync("刷新盘口并估价", async (progress, ct) =>
            {
                progress.Report(("正在刷新全服均价...", 15));
                await _services.MarketSync.SyncGlobalPricesAsync(ct);

                if (AppConfig.Hubs.ContainsKey(regionId))
                {
                    await _services.MarketSync.SyncHubOrdersAsync(
                        regionId,
                        progress: new Progress<(string Message, double Percent)>(p =>
                            progress.Report((p.Message, 15 + p.Percent * 0.85))),
                        ct: ct);
                }
            });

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
    private (double SellUnit, double BuyUnit) GetUnitPrices(int regionId, int typeId, ItemCatalogRow? cachedItem = null)
    {
        var customMap = _services.ExtendedStore.GetCustomPriceMap();
        if (customMap.TryGetValue(typeId, out var cp) && cp > 0)
            return (cp, cp);

        var sellOrders = _services.Db.GetTypeOrders(regionId, typeId, isBuy: false);
        var buyOrders = _services.Db.GetTypeOrders(regionId, typeId, isBuy: true);

        double? sell = sellOrders.Count > 0 ? sellOrders[0].Price : null;
        double? buy = buyOrders.Count > 0 ? buyOrders[0].Price : null;

        if (!sell.HasValue || !buy.HasValue)
        {
            var item = cachedItem ?? _services.Db.FindItemByExactNameOrId(typeId.ToString(CultureInfo.InvariantCulture));
            var fallback = item?.AveragePrice ?? item?.AdjustedPrice ?? 0.0;
            sell ??= fallback;
            buy ??= fallback;
        }

        return (sell.Value, buy.Value);
    }

    private Dictionary<int, List<(int MaterialId, int Qty)>> LoadTypeMaterialsMap()
    {
        var map = new Dictionary<int, List<(int, int)>>();
        try
        {
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                {
                    DataSource = _services.Db.DbPath,
                    Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly
                }.ToString());
            conn.Open();
            using var chk = conn.CreateCommand();
            chk.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='sde_type_materials';";
            if (Convert.ToInt64(chk.ExecuteScalar()) == 0) return map;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT type_id, material_type_id, quantity FROM sde_type_materials;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var tid = r.GetInt32(0);
                if (!map.TryGetValue(tid, out var list))
                {
                    list = [];
                    map[tid] = list;
                }
                list.Add((r.GetInt32(1), r.GetInt32(2)));
            }
        }
        catch { }
        return map;
    }

    private int GetPortionSize(int typeId)
    {
        try
        {
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                {
                    DataSource = _services.Db.DbPath,
                    Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly
                }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(portion_size, 1) FROM sde_types WHERE type_id = $id;";
            cmd.Parameters.AddWithValue("$id", typeId);
            var v = cmd.ExecuteScalar();
            return v is null || v is DBNull ? 1 : Math.Max(1, Convert.ToInt32(v));
        }
        catch { return 1; }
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
        if (abs >= 1e12) return $"{sign}{abs / 1e12:F2} 万亿";
        if (abs >= 1e8) return $"{sign}{abs / 1e8:F2} 亿";
        if (abs >= 1e4) return $"{sign}{abs / 1e4:F2} 万";
        return $"{sign}{abs.ToString("N2", CultureInfo.InvariantCulture)}";
    }

    private static string FormatCompactPercent(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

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
        if (rightAlign)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
            col.ElementStyle = style;
        }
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
