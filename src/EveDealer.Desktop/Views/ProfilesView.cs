using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 1:1 复刻原版 EVE-Dealer 2.5.0「角色管理 → 人物档案」页面（desktop/dealer_ui/profiles.py &amp; app/dealer/profiles.py）：
/// 角色选择、ESI 技能读取与手动等级覆盖、技能成长进度、商业植入体（槽 6/7/8）、加达里声望与 Jita NPC 站中介费估算。
/// 档案持久化至 data/character-profiles.json。
/// </summary>
public sealed class ProfilesView : UserControl
{
    // 只展示与商业计算相关的技能组，顺序与原版 COMMERCIAL_SKILL_GROUPS 完全一致
    private static readonly int[] CommercialSkillGroups = [274, 268, 270, 1218, 1241, 266, 278];

    private const int SkillIndustry = 3380;
    private const int SkillAdvancedIndustry = 3388;
    private const int SkillReactions = 45746;
    private const int SkillReprocessing = 3385;
    private const int SkillReprocessingEfficiency = 3389;
    private const int SkillScrapmetal = 12196;
    private const int SkillBrokerRelations = 3446;
    private const int SkillCommandCenter = 2505;

    private static readonly int[] OreSkillIds =
    [
        60377, 60378, 60379, 60380, 60381, 12189, 18025, 46152, 46153, 46154, 46155, 46156
    ];

    private static readonly IReadOnlyDictionary<string, string> SlotLabels = new Dictionary<string, string>
    {
        ["science"] = "科学植入体（槽 6，RR 研究时间）",
        ["manufacturing"] = "制造植入体（槽 7，MY 材料研究）",
        ["utility"] = "槽位 8（SC 科学 / BX 工业 / RX 精炼）"
    };

    private static readonly IReadOnlyDictionary<string, string[]> ImplantOptions = new Dictionary<string, string[]>
    {
        ["science"] = ["", "RR-601", "RR-603", "RR-605"],
        ["manufacturing"] = ["", "MY-701", "MY-703", "MY-705"],
        ["utility"] = ["", "SC-801", "SC-803", "SC-805", "BX-801", "BX-802", "BX-804", "RX-801", "RX-802", "RX-804"]
    };

    private static readonly IReadOnlyDictionary<string, string> ImplantLabels = new Dictionary<string, string>
    {
        [""] = "无植入体",
        ["RR-601"] = "RR-601（研究时间 +1%）",
        ["RR-603"] = "RR-603（研究时间 +3%）",
        ["RR-605"] = "RR-605（研究时间 +5%）",
        ["MY-701"] = "MY-701（材料研究 +1%）",
        ["MY-703"] = "MY-703（材料研究 +3%）",
        ["MY-705"] = "MY-705（材料研究 +5%）",
        ["SC-801"] = "SC-801（科学 +1%）",
        ["SC-803"] = "SC-803（科学 +3%）",
        ["SC-805"] = "SC-805（科学 +5%）",
        ["BX-801"] = "BX-801（工业 +1%）",
        ["BX-802"] = "BX-802（工业 +2%）",
        ["BX-804"] = "BX-804（工业 +4%）",
        ["RX-801"] = "RX-801（精炼 +1%）",
        ["RX-802"] = "RX-802（精炼 +2%）",
        ["RX-804"] = "RX-804（精炼 +4%）"
    };

    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;
    private readonly PilotDataView _standings;

    // 顶部角色栏控件
    private readonly ComboBox _characterCombo = new() { Width = 240 };
    private readonly TextBlock _charInfoText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 10, 0) };
    private readonly TextBlock _esiStateText = new() { VerticalAlignment = VerticalAlignment.Center, Text = "ESI 技能：未读取" };

    // 操作按钮栏
    private readonly Button _refreshEsiBtn = new() { Content = "刷新 ESI 技能", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _saveBtn = new() { Content = "保存档案", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _applyBtn = new() { Content = "应用到当前设置", Margin = new Thickness(0, 0, 12, 0) };

    // 「技能」页签控件
    private readonly CheckBox _autoSkillsCheck = new()
    {
        Content = "使用 ESI 技能（未手动覆盖的技能取 ESI 等级；关闭后只用手动等级）",
        IsChecked = true,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBox _skillSearchBox = new() { Width = 160, Margin = new Thickness(4, 0, 10, 0) };
    private readonly CheckBox _onlyTrainedCheck = new()
    {
        Content = "只显示已训练/有手动等级的技能",
        IsChecked = false,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly ComboBox _levelCombo = new() { Width = 54, Margin = new Thickness(4, 0, 6, 0) };
    private readonly TextBlock _skillSummaryText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    private readonly TextBlock _progressText = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 2, 4, 4) };
    private readonly DataGrid _skillGrid = new() { SelectionMode = DataGridSelectionMode.Extended };

    // 「植入体与声望」页签控件
    private readonly Dictionary<string, ComboBox> _implantCombos = new(StringComparer.Ordinal);
    private readonly TextBox _stateBox = new() { Width = 76, Margin = new Thickness(4, 0, 16, 0) };
    private readonly TextBox _navyBox = new() { Width = 76, Margin = new Thickness(4, 0, 0, 0) };
    private readonly TextBlock _brokerPreviewText = new() { Margin = new Thickness(0, 4, 0, 2) };

    // 页面底部状态栏
    private readonly TextBlock _statusText = new() { Margin = new Thickness(0, 4, 0, 0), Text = "人物档案：就绪" };

    // 运行时状态
    private readonly List<CharacterOption> _characterOptions = [];
    private readonly Dictionary<long, CharacterOption> _charById = new();
    private long? _characterId;
    private CharacterProfileData _profile = CreateDefaultProfile(null);
    private Dictionary<int, double> _esiLevels = new();
    private bool _esiLoaded;
    private string _esiSource = "";
    private bool _loading = true;
    private List<SkillCatalogRow> _allCommercialSkills = [];

    private string ProfilesFilePath => Path.Combine(_services.Config.DataDirectory, "character-profiles.json");

    public ProfilesView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        _charInfoText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _esiStateText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _skillSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _progressText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        _saveBtn.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 顶部角色选择栏
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 顶部操作按钮栏
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // TabControl
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 底部状态栏

        // 1. 顶部角色选择栏
        var topRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        topRow.Children.Add(MakeLabel("角色", new Thickness(0, 0, 6, 0)));
        _characterCombo.SelectionChanged += OnCharacterSelected;
        topRow.Children.Add(_characterCombo);
        topRow.Children.Add(_charInfoText);
        topRow.Children.Add(_esiStateText);
        Grid.SetRow(topRow, 0);
        root.Children.Add(topRow);

        // 2. 操作按钮栏
        var actionsRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        _refreshEsiBtn.Click += OnRefreshEsiClicked;
        _saveBtn.Click += (_, _) => ManualSave();
        _applyBtn.Click += (_, _) => ApplyToSettings();
        actionsRow.Children.Add(_refreshEsiBtn);
        actionsRow.Children.Add(_saveBtn);
        actionsRow.Children.Add(_applyBtn);

        var actionsHint = new TextBlock
        {
            Text = "技能覆盖会影响行业/研究时间；应用会把技能、精炼、行星指挥中心和 Jita 中介费写入配置。",
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        actionsHint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        actionsRow.Children.Add(actionsHint);
        Grid.SetRow(actionsRow, 1);
        root.Children.Add(actionsRow);

        // 3. 主页签（技能 / 植入体与声望）
        var tabs = new TabControl();
        tabs.Items.Add(BuildSkillsTab());
        tabs.Items.Add(BuildMetaTab());
        _standings = new(_services, Core.Services.PilotReads.Resource.Standings, () => _characterId);
        tabs.Items.Add(new TabItem { Header = "NPC 声望", Content = _standings });
        Grid.SetRow(tabs, 2);
        root.Children.Add(tabs);

        // 4. 页面状态栏
        Grid.SetRow(_statusText, 3);
        root.Children.Add(_statusText);

        BusinessWorkspace.Band(root, topRow, actionsRow);
        Content = root;
        SelectActive();
    }

    private TabItem BuildSkillsTab()
    {
        var grid = new Grid { Margin = new Thickness(6) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Row 1: 自动采用 ESI + 搜索 + 只显示已训练
        var row1 = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        _autoSkillsCheck.Click += (_, _) => OnAutoSkillsToggled();
        row1.Children.Add(_autoSkillsCheck);
        row1.Children.Add(MakeLabel("搜索", new Thickness(14, 0, 0, 0)));
        _skillSearchBox.TextChanged += (_, _) => RefreshSkillTable();
        _skillSearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) RefreshSkillTable();
        };
        row1.Children.Add(_skillSearchBox);
        _onlyTrainedCheck.Click += (_, _) => RefreshSkillTable();
        row1.Children.Add(_onlyTrainedCheck);
        Grid.SetRow(row1, 0);
        grid.Children.Add(row1);

        // Row 2: 手动等级选择 + 三个操作按钮 + 技能统计
        var row2 = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        row2.Children.Add(MakeLabel("手动等级", new Thickness(0, 0, 2, 0)));
        for (var lv = 0; lv <= 5; lv++)
            _levelCombo.Items.Add(lv.ToString(CultureInfo.InvariantCulture));
        _levelCombo.SelectedIndex = 5;
        row2.Children.Add(_levelCombo);

        var btnSet = new Button { Content = "设置所选", Margin = new Thickness(0, 0, 6, 0) };
        btnSet.Click += (_, _) => SetSelectedLevel();
        var btnClearSelected = new Button { Content = "清除所选覆盖", Margin = new Thickness(0, 0, 6, 0) };
        btnClearSelected.Click += (_, _) => ClearSelectedLevels();
        var btnClearAll = new Button { Content = "清除全部手动覆盖" };
        btnClearAll.Click += (_, _) => ClearAllLevels();

        row2.Children.Add(btnSet);
        row2.Children.Add(btnClearSelected);
        row2.Children.Add(btnClearAll);
        row2.Children.Add(_skillSummaryText);
        Grid.SetRow(row2, 1);
        grid.Children.Add(row2);

        // Row 3: 技能成长进度（各组平均等级）
        Grid.SetRow(_progressText, 2);
        grid.Children.Add(_progressText);

        // Row 4: 5 列技能表（与原版完全一致：技能组、技能、ESI、手动、生效）
        var centerStyle = new Style(typeof(TextBlock));
        centerStyle.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center));
        centerStyle.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));

        _skillGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "技能组",
            Binding = new Binding(nameof(SkillTableRow.GroupName)),
            Width = 140
        });
        _skillGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "技能",
            Binding = new Binding(nameof(SkillTableRow.Name)),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            MinWidth = 220
        });
        _skillGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "ESI",
            Binding = new Binding(nameof(SkillTableRow.EsiText)),
            Width = 80,
            ElementStyle = centerStyle
        });
        _skillGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "手动",
            Binding = new Binding(nameof(SkillTableRow.ManualText)),
            Width = 80,
            ElementStyle = centerStyle
        });
        _skillGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "生效",
            Binding = new Binding(nameof(SkillTableRow.EffectiveText)),
            Width = 80,
            ElementStyle = centerStyle
        });

        Grid.SetRow(_skillGrid, 3);
        grid.Children.Add(_skillGrid);

        return new TabItem { Header = "技能", Content = grid };
    }

    private TabItem BuildMetaTab()
    {
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var panel = new StackPanel { Margin = new Thickness(8) };

        var topInfo = new TextBlock
        {
            Text = "技能和植入体是人物档案的一部分。当前版本会在行业中读取技能覆盖；精炼/行星/商品分析的技能和税费写入配置后，需要重新打开或重新读取对应窗口。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        topInfo.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        panel.Children.Add(topInfo);

        // GroupBox 1: 商业植入体
        var implantBox = new GroupBox { Header = "商业植入体", Margin = new Thickness(0, 0, 0, 10) };
        var implantStack = new StackPanel { Margin = new Thickness(6) };

        foreach (var slot in new[] { "science", "manufacturing", "utility" })
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = SlotLabels[slot],
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(label, 0);
            row.Children.Add(label);

            var combo = new ComboBox { Width = 260 };
            foreach (var code in ImplantOptions[slot])
            {
                var display = ImplantLabels.TryGetValue(code, out var lbl) ? lbl : (string.IsNullOrEmpty(code) ? "无植入体" : code);
                combo.Items.Add(new ImplantOption(code, display));
            }
            combo.SelectedIndex = 0;
            combo.SelectionChanged += (_, _) => OnImplantChanged();
            Grid.SetColumn(combo, 1);
            row.Children.Add(combo);

            _implantCombos[slot] = combo;
            implantStack.Children.Add(row);
        }

        var implantNote = new TextBlock
        {
            Text = "槽位 6 的 RR 用于研究时间；槽位 7 的 MY 用于材料研究；槽位 8 的 RX 用于精炼。槽位 8 的 SC/BX 也会保存到档案，但当前版本还没有把 SC/BX 接入工业/科研模拟。研究模拟窗口里的 ME/TE 植入体在选择“应用到当前设置”时会同步更新。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        implantNote.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        implantStack.Children.Add(implantNote);

        implantBox.Content = implantStack;
        panel.Children.Add(implantBox);

        // GroupBox 2: 声望与 Jita 中介费
        var standingsBox = new GroupBox { Header = "声望与 Jita 中介费", Margin = new Thickness(0, 0, 0, 10) };
        var standingsStack = new StackPanel { Margin = new Thickness(6) };

        var standingRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        standingRow.Children.Add(MakeLabel("加达里合众国声望（关系学加成前）", new Thickness(0, 0, 4, 0)));
        standingRow.Children.Add(_stateBox);
        standingRow.Children.Add(MakeLabel("加达里海军声望（关系学加成前）", new Thickness(0, 0, 4, 0)));
        standingRow.Children.Add(_navyBox);

        _stateBox.TextChanged += (_, _) => UpdateBrokerPreview();
        _navyBox.TextChanged += (_, _) => UpdateBrokerPreview();
        _stateBox.LostFocus += (_, _) => ApplyStandingsQuietly();
        _navyBox.LostFocus += (_, _) => ApplyStandingsQuietly();
        _stateBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplyStandingsQuietly(); };
        _navyBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplyStandingsQuietly(); };

        standingsStack.Children.Add(standingRow);
        standingsStack.Children.Add(_brokerPreviewText);

        var formulaNote = new TextBlock
        {
            Text = "中介费估算公式（原版口径）：3% - 0.3% × 经纪人关系学等级 - 0.03% × 加达里合众国声望 - 0.02% × 加达里海军声望。声望值请填游戏里“关系学”加成前的数值；实际挂单中介费以游戏显示为准。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        formulaNote.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        standingsStack.Children.Add(formulaNote);

        standingsBox.Content = standingsStack;
        panel.Children.Add(standingsBox);

        // 底部说明文字
        var bottomNote = new TextBlock
        {
            Text = "应用到设置会写入：行业理论/高级工业理论/反应理论、提炼学/提炼效率/碎铁处理、一个用于所有矿种的“矿石专精”最高等级、精炼植入体、行星指挥中心升级理论、Jita 中介费（市场/LP/行星窗口共用的中介费字段）。声望还会写入精炼 NPC 站声望字段，但不会自动勾选“启用 NPC 站声望修正”。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 8)
        };
        bottomNote.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        panel.Children.Add(bottomNote);

        scroll.Content = panel;
        return new TabItem { Header = "植入体与声望", Content = scroll };
    }

    // =========================================================================
    // 公开刷新入口（导航切换或同步完成后调用）
    // =========================================================================
    internal void SelectActive()
    {
        if(_characterId.HasValue && _characterId!=_host.ActiveCharacterId)
            SaveProfile(strict:false,showStatus:false);
        _characterId=_host.ActiveCharacterId;
        RefreshData();
    }

    public void RefreshData()
    {
        var previousId = _characterId;
        _allCommercialSkills = LoadCommercialSkillsFromSde();

        var tokens = _services.Db.ListPilots();
        var syncedChars = _services.Characters.ListCharacters().ToDictionary(c => c.CharacterId);

        _characterOptions.Clear();
        _charById.Clear();

        var seenIds = new HashSet<long>();
        var rawEntries = new List<(long CharacterId, string Name, string CorpName, bool IsActive)>();

        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (!seenIds.Add(t.CharacterId)) continue;
            var corp = syncedChars.TryGetValue(t.CharacterId, out var c) ? c.CorporationName : "";
            rawEntries.Add((t.CharacterId, t.CharacterName, corp, t.CharacterId==_host.ActiveCharacterId));
        }

        foreach (var c in syncedChars.Values)
        {
            if (!seenIds.Add(c.CharacterId)) continue;
            rawEntries.Add((c.CharacterId, c.Name, c.CorporationName, c.CharacterId==_host.ActiveCharacterId));
        }

        var usedLabels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (cid, name, corp, isActive) in rawEntries)
        {
            var baseLabel = string.IsNullOrWhiteSpace(name) ? cid.ToString(CultureInfo.InvariantCulture) : name;
            if (!string.IsNullOrWhiteSpace(corp))
                baseLabel = $"{baseLabel}（{corp}）";
            if (!usedLabels.Add(baseLabel))
                baseLabel = $"{baseLabel} #{cid}";

            var opt = new CharacterOption(cid, name, corp, isActive, baseLabel);
            _characterOptions.Add(opt);
            _charById[cid] = opt;
        }

        _loading = true;
        _characterCombo.Items.Clear();

        if (_characterOptions.Count == 0)
        {
            _characterCombo.Items.Add(new CharacterOption(0, "（未登录）", "", false, "（未登录）"));
            _characterCombo.SelectedIndex = 0;
            _characterId = null;
            _standings.EnsurePilot();
            _profile = CreateDefaultProfile(null);
            _esiLevels = new Dictionary<int, double>();
            _esiLoaded = false;
            _esiSource = "";
            _loading = false;

            _charInfoText.Text = "还没有登录角色。请先在主界面登录 EVE。";
            _esiStateText.Text = "ESI 技能：未读取";
            _skillGrid.ItemsSource = null;
            _skillSummaryText.Text = "暂无角色";
            _progressText.Text = "";
            _brokerPreviewText.Text = "";
            SetStatus("没有可用角色；人物档案仍可查看，但需要先登录。");
            return;
        }

        foreach (var opt in _characterOptions)
            _characterCombo.Items.Add(opt);

        var targetIndex = 0;
        if (previousId.HasValue)
        {
            var idx = _characterOptions.FindIndex(c => c.CharacterId == previousId.Value);
            if (idx >= 0) targetIndex = idx;
        }

        _characterCombo.SelectedIndex = targetIndex;
        _loading = false;

        LoadCharacter(_characterOptions[targetIndex].CharacterId);
    }

    private void OnCharacterSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        if (_characterId.HasValue)
            SaveProfile(strict: false, showStatus: false);

        if (_characterCombo.SelectedItem is CharacterOption opt && opt.CharacterId > 0)
            LoadCharacter(opt.CharacterId);
    }

    private void LoadCharacter(long characterId)
    {
        _characterId = characterId;
        _standings.EnsurePilot();
        var storeFile = LoadProfilesStore();
        var key = characterId.ToString(CultureInfo.InvariantCulture);
        _profile = storeFile.Profiles.TryGetValue(key, out var existing)
            ? NormalizeProfile(existing, characterId)
            : CreateDefaultProfile(characterId);

        _loading = true;
        _autoSkillsCheck.IsChecked = _profile.AutoSkills;

        foreach (var (slot, combo) in _implantCombos)
        {
            var code = _profile.Implants.TryGetValue(slot, out var c) ? c : "";
            var idx = 0;
            for (var i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ImplantOption opt && string.Equals(opt.Code, code, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }
            combo.SelectedIndex = idx;
        }

        var caldariState = _profile.Standings.TryGetValue("caldari_state", out var st) ? st : 0.0;
        var caldariNavy = _profile.Standings.TryGetValue("caldari_navy", out var nv) ? nv : 0.0;
        _stateBox.Text = caldariState.ToString("0.00", CultureInfo.InvariantCulture);
        _navyBox.Text = caldariNavy.ToString("0.00", CultureInfo.InvariantCulture);
        _loading = false;

        // 读取本地已同步的 character_skills
        var syncedSkills = _services.Characters.GetSkills(characterId);
        if (syncedSkills.Count > 0)
        {
            _esiLevels = new Dictionary<int, double>();
            foreach (var sk in syncedSkills)
                _esiLevels[sk.SkillId] = Math.Clamp(sk.ActiveLevel, 0.0, 5.0);
            _esiLoaded = true;
            _esiSource = "缓存";
        }
        else
        {
            _esiLevels = new Dictionary<int, double>();
            _esiLoaded = false;
            _esiSource = "";
        }

        if (_charById.TryGetValue(characterId, out var info))
        {
            var corp = string.IsNullOrWhiteSpace(info.CorporationName) ? "-" : info.CorporationName;
            var activeText = info.IsActive ? "当前角色" : "非当前角色";
            _charInfoText.Text = $"{info.Name} ｜ {corp} ｜ {activeText}";
            SetStatus($"已载入 {info.Name} 的人物档案。");
        }
        else
        {
            _charInfoText.Text = $"{characterId} ｜ - ｜ 非当前角色";
            SetStatus($"已载入 {characterId} 的人物档案。");
        }

        UpdateEsiLabel();
        RefreshSkillTable();
        UpdateBrokerPreview();
    }

    private void UpdateEsiLabel()
    {
        _esiStateText.Text = _esiLoaded
            ? $"ESI 技能：已读取（{(string.IsNullOrWhiteSpace(_esiSource) ? "-" : _esiSource)}）"
            : "ESI 技能：未读取";
    }

    // =========================================================================
    // 技能表刷新与手动覆盖操作
    // =========================================================================
    private void RefreshSkillTable()
    {
        if (!_characterId.HasValue)
        {
            _skillGrid.ItemsSource = null;
            _skillSummaryText.Text = "暂无角色";
            _progressText.Text = "";
            return;
        }

        var selectedIds = GetSelectedSkillIds().ToHashSet();
        var query = (_skillSearchBox.Text ?? "").Trim();
        var onlyTrained = _onlyTrainedCheck.IsChecked == true;

        var effective = ComputeEffectiveSkills(_profile, _esiLevels);
        var manual = _profile.Skills;

        var rows = new List<SkillTableRow>();
        foreach (var sk in _allCommercialSkills)
        {
            if (!string.IsNullOrEmpty(query)
                && !sk.NameZh.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !sk.NameEn.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var hasEsi = _esiLevels.TryGetValue(sk.TypeId, out var esiVal);
            var hasManual = manual.TryGetValue(sk.TypeId, out var manualVal);
            var effVal = effective.TryGetValue(sk.TypeId, out var eVal) ? eVal : 0.0;

            if (onlyTrained && !((hasEsi && esiVal > 0) || hasManual || effVal > 0))
                continue;

            rows.Add(new SkillTableRow(
                sk.TypeId,
                sk.GroupName,
                sk.DisplayName,
                hasEsi ? FormatLevel(esiVal) : "—",
                hasManual ? FormatLevel(manualVal) : "—",
                FormatLevel(effVal)));
        }

        _skillGrid.ItemsSource = rows;

        if (selectedIds.Count > 0)
        {
            _skillGrid.SelectedItems.Clear();
            foreach (var r in rows)
            {
                if (selectedIds.Contains(r.TypeId))
                    _skillGrid.SelectedItems.Add(r);
            }
        }

        var modeText = _profile.AutoSkills ? "自动采用 ESI" : "只用手动等级";
        _skillSummaryText.Text = $"显示 {rows.Count} / 共 {_allCommercialSkills.Count} 个商业相关技能 ｜ 手动覆盖 {manual.Count} 项 ｜ {modeText}";

        if (_allCommercialSkills.Count == 0)
        {
            _progressText.Text = "提示：SDE 静态数据尚未导入，请先在「设置」页导入 SDE 以加载商业技能列表。";
        }
        else
        {
            var progressParts = ComputeGroupProgress(_allCommercialSkills, effective);
            _progressText.Text = progressParts.Count > 0
                ? "技能成长（各组平均等级）：" + string.Join(" ｜ ", progressParts)
                : "";
        }
    }

    private List<int> GetSelectedSkillIds()
    {
        var ids = new List<int>();
        foreach (var item in _skillGrid.SelectedItems)
        {
            if (item is SkillTableRow row)
                ids.Add(row.TypeId);
        }
        return ids;
    }

    private void SetSelectedLevel()
    {
        var ids = GetSelectedSkillIds();
        if (ids.Count == 0)
        {
            SetStatus("请先在技能表里选择一个或多个技能。");
            return;
        }

        var levelText = _levelCombo.SelectedItem?.ToString() ?? "5";
        if (!double.TryParse(levelText, NumberStyles.Float, CultureInfo.InvariantCulture, out var level))
        {
            SetStatus("手动等级无效。");
            return;
        }
        level = Math.Clamp(level, 0.0, 5.0);

        foreach (var id in ids)
            _profile.Skills[id] = level;

        SaveProfile(strict: false, showStatus: false);
        RefreshSkillTable();
        UpdateBrokerPreview();
        SetStatus($"已设置 {ids.Count} 项技能的手动等级为 {FormatLevel(level)}。");
    }

    private void ClearSelectedLevels()
    {
        var ids = GetSelectedSkillIds();
        if (ids.Count == 0)
        {
            SetStatus("请先选择要清除覆盖的技能。");
            return;
        }

        foreach (var id in ids)
            _profile.Skills.Remove(id);

        SaveProfile(strict: false, showStatus: false);
        RefreshSkillTable();
        UpdateBrokerPreview();
        SetStatus($"已清除 {ids.Count} 项技能的手动覆盖。");
    }

    private void ClearAllLevels()
    {
        if (_profile.Skills.Count == 0)
        {
            SetStatus("当前没有手动技能覆盖。");
            return;
        }

        var confirm = MessageBox.Show(
            "清除该角色的全部手动技能等级覆盖？",
            "清除技能覆盖",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        _profile.Skills.Clear();
        SaveProfile(strict: false, showStatus: false);
        RefreshSkillTable();
        UpdateBrokerPreview();
        SetStatus("已清除全部手动技能覆盖。");
    }

    private void OnAutoSkillsToggled()
    {
        if (_loading) return;
        _profile.AutoSkills = _autoSkillsCheck.IsChecked == true;
        SaveProfile(strict: false, showStatus: false);
        RefreshSkillTable();
        UpdateBrokerPreview();
        SetStatus($"技能模式：{(_profile.AutoSkills ? "自动采用 ESI + 手动覆盖" : "只用手动等级")}");
    }

    // =========================================================================
    // 植入体与声望
    // =========================================================================
    private Dictionary<string, string> ReadImplantsFromUi()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (slot, combo) in _implantCombos)
        {
            var code = combo.SelectedItem is ImplantOption opt ? opt.Code : "";
            result[slot] = ImplantOptions[slot].Contains(code) ? code : "";
        }
        return result;
    }

    private void OnImplantChanged()
    {
        if (_loading) return;
        _profile.Implants = ReadImplantsFromUi();
        SaveProfile(strict: false, showStatus: false);
        UpdateBrokerPreview();
        SetStatus("植入体已记录到人物档案。");
    }

    private Dictionary<string, double> ReadStandings(bool strict)
    {
        var standings = new Dictionary<string, double>(StringComparer.Ordinal);
        var entries = new (string Label, TextBox Box, string Key)[]
        {
            ("加达里合众国声望", _stateBox, "caldari_state"),
            ("加达里海军声望", _navyBox, "caldari_navy")
        };

        foreach (var (label, box, key) in entries)
        {
            var text = (box.Text ?? "").Trim().Replace(",", "");
            double val;
            if (string.IsNullOrEmpty(text))
            {
                val = 0.0;
            }
            else if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out val))
            {
                if (strict)
                    throw new FormatException($"{label}必须是数字。");
                val = _profile.Standings.TryGetValue(key, out var prev) ? prev : 0.0;
            }
            standings[key] = Math.Clamp(val, -10.0, 10.0);
        }

        return standings;
    }

    private void ApplyStandingsQuietly()
    {
        if (_loading || !_characterId.HasValue) return;
        try
        {
            var standings = ReadStandings(strict: true);
            _profile.Standings = standings;
            SaveProfile(strict: false, showStatus: false);
            UpdateBrokerPreview();
        }
        catch (FormatException ex)
        {
            SetStatus(ex.Message);
        }
    }

    private void UpdateBrokerPreview()
    {
        if (!_characterId.HasValue)
        {
            _brokerPreviewText.Text = "";
            return;
        }

        var standings = ReadStandings(strict: false);
        var skills = ComputeEffectiveSkills(_profile, _esiLevels);
        var fee = ComputeBrokerFeePercent(skills, standings);
        var brokerLv = skills.TryGetValue(SkillBrokerRelations, out var lv) ? lv : 0.0;
        var st = standings.TryGetValue("caldari_state", out var s) ? s : 0.0;
        var nv = standings.TryGetValue("caldari_navy", out var n) ? n : 0.0;

        _brokerPreviewText.Text =
            $"预计 Jita NPC 站挂单中介费：{fee:0.000}%　（经纪人关系学 {FormatLevel(brokerLv)} 级，合众国 {st:+0.00;-0.00;+0.00}，海军 {nv:+0.00;-0.00;+0.00}）";
    }

    // =========================================================================
    // 保存与应用到当前设置
    // =========================================================================
    private bool SaveProfile(bool strict, bool showStatus)
    {
        if (!_characterId.HasValue) return false;

        var cid = _characterId.Value;
        var standings = ReadStandings(strict: strict);
        var updated = new CharacterProfileData
        {
            CharacterId = cid,
            AutoSkills = _autoSkillsCheck.IsChecked == true,
            Skills = new Dictionary<int, double>(_profile.Skills),
            Standings = standings,
            Implants = ReadImplantsFromUi(),
            UpdatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        _profile = NormalizeProfile(updated, cid);

        var store = LoadProfilesStore();
        store.Profiles[cid.ToString(CultureInfo.InvariantCulture)] = _profile;
        SaveProfilesStore(store);

        if (showStatus)
            SetStatus("人物档案已保存。");
        return true;
    }

    private void ManualSave()
    {
        try
        {
            if (SaveProfile(strict: true, showStatus: true))
            {
                RefreshSkillTable();
                UpdateBrokerPreview();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "保存人物档案失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ApplyToSettings()
    {
        if (!_characterId.HasValue)
        {
            SetStatus("请先选择一个角色。");
            return;
        }

        var cid = _characterId.Value;
        if (_charById.TryGetValue(cid, out var info) && !info.IsActive)
        {
            var confirmActive = MessageBox.Show(
                "你正在把非当前角色的档案写入全局设置。\n" +
                "行业/研究技能覆盖仍由主界面顶部选中的当前角色决定；精炼、行星和商品分析等会采用本次写入的数值。\n\n" +
                "建议先在主界面把角色切换到该人物，或直接继续应用。是否继续？",
                "不是当前角色",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirmActive != MessageBoxResult.Yes) return;
        }

        try
        {
            if (!SaveProfile(strict: true, showStatus: false)) return;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "保存人物档案失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (_autoSkillsCheck.IsChecked == true && !_esiLoaded)
        {
            var confirmNoEsi = MessageBox.Show(
                "当前为“自动采用 ESI”模式，但还没有读取 ESI 技能。继续应用会把未手动覆盖的技能按 0 级计算。\n\n是否仍然应用？",
                "ESI 技能尚未读取",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirmNoEsi != MessageBoxResult.Yes) return;
        }

        try
        {
            var applied = BuildAppliedSettings(_profile, _esiLevels);
            var store = LoadProfilesStore();
            store.Profiles[cid.ToString(CultureInfo.InvariantCulture)] = _profile;
            store.AppliedSettings = applied;
            SaveProfilesStore(store);
            _services.Config.Save(_services.ConfigPath);

            RefreshSkillTable();
            UpdateBrokerPreview();
            SetStatus("人物档案已应用到当前计算设置。");

            var summary = string.Join(Environment.NewLine,
            [
                "已写入配置：",
                $"工业 {FormatLevel(applied.IndustrySkillLevel)} / 高级工业 {FormatLevel(applied.AdvancedIndustryLevel)} / 反应 {FormatLevel(applied.ReactionSkillLevel)}",
                $"精炼 {FormatLevel(applied.RefiningReprocessingLevel)} / 效率 {FormatLevel(applied.RefiningEfficiencyLevel)} / 碎铁 {FormatLevel(applied.RefiningScrapmetalLevel)} / 矿石专精 {FormatLevel(applied.RefiningOreLevel)}；植入体 {applied.RefiningImplant}",
                $"行星指挥中心升级理论 {applied.PlanetCcSkill}",
                $"Jita 中介费 {applied.MarketBrokerFee * 100.0:0.000}%（市场/LP/行星窗口共用字段）",
                "",
                "已打开的模块窗口需要重新打开或重新读取后才会使用新设置。",
                "SC/BX 植入体已记录在人物档案中，但当前版本的工业/科研计算还没有接入；RR/MY 植入体已同步保存到当前档案设置。"
            ]);
            MessageBox.Show(summary, "已应用人物档案", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "应用人物档案失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // =========================================================================
    // ESI 技能实时拉取
    // =========================================================================
    private async void OnRefreshEsiClicked(object sender, RoutedEventArgs e)
    {
        if (!_characterId.HasValue)
        {
            SetStatus("请先选择一个角色。");
            return;
        }

        var cid = _characterId.Value;
        var charName = _charById.TryGetValue(cid, out var info) ? info.Name : cid.ToString(CultureInfo.InvariantCulture);

        SetBusy(true);
        try
        {
            await _host.RunReadAsync($"正在读取 {charName} 的 ESI 技能", async (progress, ct) =>
            {
                progress.Report(($"正在拉取 {charName} 的 ESI 技能...", 30));
                var levels = await Task.Run(async () =>
                {
                    var accessToken = await _services.Sso.GetValidAccessTokenAsync(cid, ct);
                    var resp = await _services.Esi.GetAsync($"/characters/{cid}/skills/", bearerToken: accessToken, ct: ct);
                    var dto = EsiClient.Deserialize<EsiSkillsResponseDto>(resp.Body);
                    var rows = new List<CharacterSkillRow>();
                    var result = new Dictionary<int, double>();
                    foreach (var sk in dto.Skills ?? throw new System.IO.InvalidDataException("角色技能列表缺失。"))
                    {
                        rows.Add(new CharacterSkillRow(cid, sk.SkillId, sk.ActiveSkillLevel, sk.TrainedSkillLevel, sk.SkillpointsInSkill));
                        result[sk.SkillId] = Math.Clamp(sk.ActiveSkillLevel, 0.0, 5.0);
                    }
                    ct.ThrowIfCancellationRequested();
                    _services.Characters.ReplaceSkills(cid, rows);
                    return result;
                }, ct);
                progress.Report(($"已读取 {charName} 的 ESI 技能（共 {levels.Count} 项）", 100));

                if (_characterId == cid)
                {
                    _esiLevels = levels;
                    _esiLoaded = true;
                    _esiSource = "ESI";
                    UpdateEsiLabel();
                    RefreshSkillTable();
                    UpdateBrokerPreview();
                    SetStatus($"已读取 {charName} 的 ESI 技能。");
                }
            }, resourceKey: $"character:{cid}");
        }
        catch (Exception ex)
        {
            SetStatus($"读取 ESI 技能失败：{ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _refreshEsiBtn.IsEnabled = !busy;
        _saveBtn.IsEnabled = !busy;
        _applyBtn.IsEnabled = !busy;
    }

    // =========================================================================
    // 核心计算逻辑（与 app/dealer/profiles.py 1:1 对齐）
    // =========================================================================
    private static Dictionary<int, double> ComputeEffectiveSkills(
        CharacterProfileData profile,
        IReadOnlyDictionary<int, double> esiLevels)
    {
        var result = new Dictionary<int, double>();
        if (profile.AutoSkills)
        {
            foreach (var (sid, lv) in esiLevels)
                result[sid] = Math.Clamp(lv, 0.0, 5.0);
        }

        foreach (var (sid, lv) in profile.Skills)
            result[sid] = Math.Clamp(lv, 0.0, 5.0);

        return result;
    }

    private static double ComputeBrokerFeePercent(
        IReadOnlyDictionary<int, double> skills,
        IReadOnlyDictionary<string, double> standings)
    {
        var level = skills.TryGetValue(SkillBrokerRelations, out var lv) ? Math.Clamp(lv, 0.0, 5.0) : 0.0;
        var state = standings.TryGetValue("caldari_state", out var st) ? st : 0.0;
        var navy = standings.TryGetValue("caldari_navy", out var nv) ? nv : 0.0;
        var fee = 3.0 - level * 0.3 - state * 0.03 - navy * 0.02;
        return Math.Clamp(fee, 0.0, 3.0);
    }

    private static List<string> ComputeGroupProgress(
        IReadOnlyList<SkillCatalogRow> skills,
        IReadOnlyDictionary<int, double> effective)
    {
        var orderMap = CommercialSkillGroups
            .Select((gid, idx) => (gid, idx))
            .ToDictionary(x => x.gid, x => x.idx);

        var stats = new Dictionary<int, (string Name, int Count, double Total)>();
        foreach (var sk in skills)
        {
            if (!stats.TryGetValue(sk.GroupId, out var entry))
                entry = (sk.GroupName, 0, 0.0);

            var lv = effective.TryGetValue(sk.TypeId, out var val) ? val : 0.0;
            stats[sk.GroupId] = (entry.Name, entry.Count + 1, entry.Total + lv);
        }

        return stats
            .OrderBy(kv => orderMap.TryGetValue(kv.Key, out var idx) ? idx : 99)
            .Select(kv =>
            {
                var avg = kv.Value.Count > 0 ? kv.Value.Total / kv.Value.Count : 0.0;
                var pct = avg / 5.0 * 100.0;
                return $"{kv.Value.Name} {pct:0}%";
            })
            .ToList();
    }

    private static AppliedProfileSettings BuildAppliedSettings(
        CharacterProfileData profile,
        IReadOnlyDictionary<int, double> esiLevels)
    {
        var skills = ComputeEffectiveSkills(profile, esiLevels);
        double Lv(int sid) => skills.TryGetValue(sid, out var v) ? Math.Clamp(v, 0.0, 5.0) : 0.0;

        var oreMax = 0.0;
        foreach (var sid in OreSkillIds)
        {
            if (skills.TryGetValue(sid, out var v) && v > oreMax)
                oreMax = Math.Clamp(v, 0.0, 5.0);
        }

        var utility = profile.Implants.TryGetValue("utility", out var u) ? u : "";
        var refiningImplant = utility is "RX-801" or "RX-802" or "RX-804" ? utility : "none";
        var fee = ComputeBrokerFeePercent(skills, profile.Standings) / 100.0;
        var navy = profile.Standings.TryGetValue("caldari_navy", out var nv) ? Math.Clamp(nv, 0.0, 10.0) : 0.0;

        return new AppliedProfileSettings
        {
            CharacterId = profile.CharacterId,
            IndustrySkillLevel = Lv(SkillIndustry),
            AdvancedIndustryLevel = Lv(SkillAdvancedIndustry),
            ReactionSkillLevel = Lv(SkillReactions),
            RefiningReprocessingLevel = Lv(SkillReprocessing),
            RefiningEfficiencyLevel = Lv(SkillReprocessingEfficiency),
            RefiningScrapmetalLevel = Lv(SkillScrapmetal),
            RefiningOreLevel = oreMax,
            RefiningImplant = refiningImplant,
            ScienceImplant = profile.Implants.TryGetValue("science", out var sci) ? sci : "",
            ManufacturingImplant = profile.Implants.TryGetValue("manufacturing", out var mfg) ? mfg : "",
            PlanetCcSkill = (int)Math.Round(Lv(SkillCommandCenter)),
            RefiningNpcStanding = navy,
            MarketBrokerFee = fee,
            LpBrokerFee = fee,
            PlanetBrokerFee = fee,
            AppliedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
    }

    // =========================================================================
    // SDE 商业技能读取（只读查询 dealer.db 的 sde_types + sde_groups）
    // =========================================================================
    private List<SkillCatalogRow> LoadCommercialSkillsFromSde()
    {
        var list = new List<SkillCatalogRow>();
        if (!File.Exists(_services.Db.DbPath)) return list;

        try
        {
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = _services.Db.DbPath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString();

            using var conn = new SqliteConnection(connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            var groupList = string.Join(",", CommercialSkillGroups);
            cmd.CommandText = $"""
                SELECT t.type_id, t.name_zh, t.name_en, t.group_id,
                       COALESCE(NULLIF(g.name_zh, ''), NULLIF(g.name_en, ''), CAST(t.group_id AS TEXT))
                FROM sde_types t
                INNER JOIN sde_groups g ON g.group_id = t.group_id
                WHERE g.category_id = 16
                  AND t.published = 1
                  AND t.group_id IN ({groupList});
                """;

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new SkillCatalogRow(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3),
                    reader.GetString(4)));
            }
        }
        catch
        {
            return [];
        }

        var orderMap = CommercialSkillGroups
            .Select((gid, idx) => (gid, idx))
            .ToDictionary(x => x.gid, x => x.idx);

        list.Sort((a, b) =>
        {
            var oa = orderMap.TryGetValue(a.GroupId, out var ia) ? ia : 99;
            var ob = orderMap.TryGetValue(b.GroupId, out var ib) ? ib : 99;
            var cmp = oa.CompareTo(ob);
            if (cmp != 0) return cmp;
            cmp = string.Compare(a.GroupName, b.GroupName, StringComparison.Ordinal);
            if (cmp != 0) return cmp;
            return string.Compare(a.DisplayName, b.DisplayName, StringComparison.Ordinal);
        });

        return list;
    }

    // =========================================================================
    // JSON 持久化（data/character-profiles.json）
    // =========================================================================
    private ProfilesStoreDocument LoadProfilesStore()
    {
        try
        {
            if (File.Exists(ProfilesFilePath))
            {
                var json = File.ReadAllText(ProfilesFilePath);
                var doc = JsonSerializer.Deserialize<ProfilesStoreDocument>(json, JsonWriteOptions);
                if (doc is not null)
                {
                    doc.Profiles ??= new Dictionary<string, CharacterProfileData>(StringComparer.Ordinal);
                    return doc;
                }
            }
        }
        catch
        {
            // 文件损坏时退回空档案存储，避免阻塞界面
        }

        return new ProfilesStoreDocument();
    }

    private void SaveProfilesStore(ProfilesStoreDocument doc)
    {
        var dir = Path.GetDirectoryName(ProfilesFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(doc, JsonWriteOptions);
        File.WriteAllText(ProfilesFilePath, json);
    }

    private static CharacterProfileData CreateDefaultProfile(long? characterId) =>
        new()
        {
            CharacterId = characterId,
            AutoSkills = true,
            Skills = new Dictionary<int, double>(),
            Standings = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["caldari_state"] = 0.0,
                ["caldari_navy"] = 0.0
            },
            Implants = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["science"] = "",
                ["manufacturing"] = "",
                ["utility"] = ""
            },
            UpdatedAtUnix = 0
        };

    private static CharacterProfileData NormalizeProfile(CharacterProfileData? raw, long? fallbackCharId)
    {
        var p = raw ?? CreateDefaultProfile(fallbackCharId);
        var skills = new Dictionary<int, double>();
        if (p.Skills is not null)
        {
            foreach (var (sid, val) in p.Skills)
                skills[sid] = Math.Clamp(val, 0.0, 5.0);
        }

        var standings = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var key in new[] { "caldari_state", "caldari_navy" })
        {
            var val = p.Standings is not null && p.Standings.TryGetValue(key, out var v) ? v : 0.0;
            standings[key] = Math.Clamp(val, -10.0, 10.0);
        }

        var implants = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var slot in new[] { "science", "manufacturing", "utility" })
        {
            var val = p.Implants is not null && p.Implants.TryGetValue(slot, out var v) ? (v ?? "") : "";
            implants[slot] = ImplantOptions[slot].Contains(val) ? val : "";
        }

        return new CharacterProfileData
        {
            CharacterId = p.CharacterId ?? fallbackCharId,
            AutoSkills = p.AutoSkills,
            Skills = skills,
            Standings = standings,
            Implants = implants,
            UpdatedAtUnix = p.UpdatedAtUnix
        };
    }

    private static string FormatLevel(double value)
    {
        if (Math.Abs(value - Math.Round(value)) < 1e-6)
            return ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
        return value.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static TextBlock MakeLabel(string text, Thickness margin) =>
        new()
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = margin
        };

    private void SetStatus(string text) => _statusText.Text = text;

    // =========================================================================
    // 内部数据模型
    // =========================================================================
    private sealed record CharacterOption(long CharacterId, string Name, string CorporationName, bool IsActive, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record ImplantOption(string Code, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record SkillCatalogRow(int TypeId, string NameZh, string NameEn, int GroupId, string GroupName)
    {
        public string DisplayName => string.IsNullOrWhiteSpace(NameZh) ? NameEn : NameZh;
    }

    private sealed record SkillTableRow(
        int TypeId,
        string GroupName,
        string Name,
        string EsiText,
        string ManualText,
        string EffectiveText);

    private sealed class ProfilesStoreDocument
    {
        public Dictionary<string, CharacterProfileData> Profiles { get; set; } = new(StringComparer.Ordinal);
        public AppliedProfileSettings? AppliedSettings { get; set; }
    }

    private sealed class CharacterProfileData
    {
        public long? CharacterId { get; set; }
        public bool AutoSkills { get; set; } = true;
        public Dictionary<int, double> Skills { get; set; } = new();
        public Dictionary<string, double> Standings { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Implants { get; set; } = new(StringComparer.Ordinal);
        public long UpdatedAtUnix { get; set; }
    }

    private sealed class AppliedProfileSettings
    {
        public long? CharacterId { get; set; }
        public double IndustrySkillLevel { get; set; }
        public double AdvancedIndustryLevel { get; set; }
        public double ReactionSkillLevel { get; set; }
        public double RefiningReprocessingLevel { get; set; }
        public double RefiningEfficiencyLevel { get; set; }
        public double RefiningScrapmetalLevel { get; set; }
        public double RefiningOreLevel { get; set; }
        public string RefiningImplant { get; set; } = "none";
        public string ScienceImplant { get; set; } = "";
        public string ManufacturingImplant { get; set; } = "";
        public int PlanetCcSkill { get; set; }
        public double RefiningNpcStanding { get; set; }
        public double MarketBrokerFee { get; set; }
        public double LpBrokerFee { get; set; }
        public double PlanetBrokerFee { get; set; }
        public long AppliedAtUnix { get; set; }
    }

    private sealed class EsiSkillsResponseDto
    {
        [JsonPropertyName("skills")] public List<EsiSkillEntryDto>? Skills { get; set; }
    }

    private sealed class EsiSkillEntryDto
    {
        [JsonPropertyName("skill_id")] public int SkillId { get; set; }
        [JsonPropertyName("active_skill_level")] public int ActiveSkillLevel { get; set; }
        [JsonPropertyName("trained_skill_level")] public int TrainedSkillLevel { get; set; }
        [JsonPropertyName("skillpoints_in_skill")] public long SkillpointsInSkill { get; set; }
    }
}
