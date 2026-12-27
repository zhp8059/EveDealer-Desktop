using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using EveDealer.Core.Configuration;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using Microsoft.Win32;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 1:1 复刻原版 desktop/main.py 的「设置」页（L769–L1005）：
/// 五大分页签：「数据与缓存」「市场」「工业与发明」「角色授权」「日志与关于」。
/// </summary>
public sealed class SettingsView : UserControl
{
    private const string AboutText =
        "EVE工具集 · 欧服本地版\n\n" +
        "本地桌面程序（.NET 10 + WPF），不再需要常驻的本地网页服务：\n" +
        "计算、研究模拟、市场浏览全部在本进程内完成；首次登录仍需浏览器完成 EVE SSO。\n\n" +
        "数据来源\n" +
        "  · 静态数据（SDE）：CCP 官方 JSONL 导出，下载后单事务导入本地 SQLite\n" +
        "  · 市场价格：EVE ESI（Tranquility / 欧服）\n" +
        "  · 战斗报表和角色中心默认向 CCP images.evetech.net 请求公开 ID 对应的头像和图标，可在图标缓存设置中关闭。物品图标也使用 icons.pack 和本地缓存。\n\n" +
        "声明\n" +
        "  本项目是非官方第三方工具，与 CCP hf 无隶属关系。\n" +
        "  EVE Online 是 CCP hf 的注册商标。计算过程与公式说明见项目 docs/ 目录。\n" +
        "  本版本基于 MIT 许可的 eve-industry-calculator 内核重构，许可证见 LICENSE / NOTICE.md。\n\n" +
        "隐私\n" +
        "  登录使用 EVE 官方 SSO（PKCE，公开客户端）；令牌经 Windows DPAPI 加密保存在本机 data/ 目录，\n" +
        "不会提供给第三方。仅在战场复盘中手动选择 zKillboard 并点击导入，才向该站发送星系 ID、年月与页码。\n从链接导入只向对应战报站点（br.evetools.org、scit.scers.cn 或 warbeacon.net）发送战报编号，WarBeacon 还会按公开击毁编号查询详情。启动时向 GitHub 查询公开更新，点击下载后获取安装程序。以上网站可见 IP。资产、钱包和备份等本地文件可能包含隐私，请勿分享整个数据目录。";

    private static readonly string[] ExtendedCorpScopes =
    [
        "esi-industry.read_corporation_mining.v1",
        "esi-wallet.read_corporation_wallets.v1"
    ];

    private sealed record ChoiceItem(string Code, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record RegionItem(string Key, int RegionId, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record DecryptorItem(int TypeId, string Name)
    {
        public override string ToString() => Name;
    }

    internal sealed class ExtendedSettings
    {
        public string RegionKey { get; set; } = "the_forge";
        public int RegionId { get; set; } = 10000002;
        public string PriceSource { get; set; } = "jita_sell";
        public string MaterialPriceSource { get; set; } = "";
        public string ProductPriceSource { get; set; } = "";
        public string MarketScope { get; set; } = "products";
        public bool? AutomaticFees { get; set; }
        public double SalesTaxPercent { get; set; } = 7.5;
        public double BrokerFeePercent { get; set; } = 3.0;
        public bool AutoSyncOnStartup { get; set; } = true;

        internal double Facility=>IncludeJobTax && TryParseRate(JobTaxRate??"",out var n) && n<=.10?n*100:IncludeJobTax?.25:0;
        internal double Alpha=>IncludeJobTax && TryParseRate(AlphaCloneTax??"",out var n) && n<=.0025?n*100:0;
        internal double Scc=>IncludeJobTax && TryParseRate(SccSurcharge??"",out var n) && n<1?n*100:IncludeJobTax?4:0;
        internal IndustryEngine.Pricing InputPrice=>(IndustryEngine.Pricing)PriceIndex(MaterialPriceSource);
        internal IndustryEngine.Pricing OutputPrice=>(IndustryEngine.Pricing)PriceIndex(ProductPriceSource);
        internal int PriceIndex(string code)=>(string.IsNullOrEmpty(code)?PriceSource:code) switch
        { "jita_sell"=>1,"jita_buy"=>3,"average"=>4,"adjusted"=>5,"custom"=>6,_=>0 };
        public string SccSurcharge { get; set; } = "0.04";
        public string JobTaxRate { get; set; } = "0.0025";
        public string AlphaCloneTax { get; set; } = "0";
        public string Rounding { get; set; } = "ceil";
        public bool IncludeJobCost { get; set; } = true;
        public bool IncludeJobTax { get; set; } = true;
        public int InventionDecryptorTypeId { get; set; }

        public bool LoginConfigured {get;set;}
        public string ScopeTier { get; set; } = "character";
    }

    public sealed record CharRow(
        long CharacterId,
        string CharacterName,
        string Corp,
        string LinkState,
        string ScopeSummary,
        string Encryption,
        string MissingScopes,
        string LastUsed);

    private static readonly RegionItem[] RegionChoices =
    [
        new("the_forge", 10000002, "The Forge（吉他 Jita）"),
        new("domain", 10000043, "Domain（艾玛 Amarr）"),
        new("sinq_laison", 10000032, "Sinq Laison（多迪谢 Dodixie）"),
        new("heimatar", 10000030, "Heimatar（伦斯 Rens）"),
        new("metropolis", 10000042, "Metropolis（赫克 Hek）"),
        new("vale_of_the_silent", 10000003, "Vale of the Silent（欧服工业带）"),
        new("lonetrek", 10000016, "Lonetrek（欧服工业带）"),
        new("the_citadel", 10000033, "The Citadel（欧服工业带）")
    ];

    private static readonly ChoiceItem[] PrimaryPriceSources =
    [
        new("auto","自动"),
        new("adjusted", "调整价"),
        new("jita_sell", "吉他卖单"),
        new("jita_buy", "吉他买单"),
        new("average", "平均价"),
        new("custom", "自定义价格")
    ];

    private static readonly ChoiceItem[] OptionalPriceSources =
    [
        new("", "跟随采购价来源"),
        new("auto","自动"),
        new("adjusted", "调整价"),
        new("jita_sell", "吉他卖单"),
        new("jita_buy", "吉他买单"),
        new("average", "平均价"),
        new("custom", "自定义价格")
    ];

    private static readonly ChoiceItem[] MarketScopeChoices =
    [
        new("products", "仅成品"),
        new("all", "全部物品")
    ];

    private static readonly ChoiceItem[] RoundingChoices =
    [
        new("ceil", "向上取整"),
        new("floor", "向下取整"),
        new("round", "四舍五入")
    ];

    private static readonly DecryptorItem[] DecryptorChoices =
    [
        new(0, "不使用"),
        new(34201, "加速装置解码器"),
        new(34202, "获取装置解码器"),
        new(34203, "放大装置解码器"),
        new(34204, "等价装置解码器"),
        new(34205, "处理装置解码器"),
        new(34206, "对称装置解码器"),
        new(34207, "优化的获取装置解码器"),
        new(34208, "优化的放大装置解码器")
    ];

    private static readonly ChoiceItem[] ScopeTierChoices =
    [
        new("character","个人基础（8 项）"),
        new("all","个人 + 军团（23 项，含军团项目和自由职业）"),
        new("personal_full","个人 + 角色中心（21 项，含钱包、技能队列、克隆、采矿、LP）"),
        new("combined","个人 + 军团 + 角色中心（31 项，含军团项目和自由职业）")
    ];

    // Keep an existing narrow grant intact until its owner explicitly chooses another tier.
    static ChoiceItem[] Choices(string saved)
    {
        var legacy=saved switch
        {
            "pilot_read"=>"角色中心只读", "pilot_mail"=>"角色中心与邮件", "personal_plus"=>"个人扩展",
            "corporation"=>"个人基础与军团", "corp_wallet"=>"个人基础、军团与个人钱包",
            "wallet"=>"个人基础与钱包", "corporation_extended"=>"个人、军团与月矿",
            _=>null
        };
        return legacy==null ? ScopeTierChoices : [..ScopeTierChoices,new(saved,$"保留原档 · {legacy}（{GetScopesForTier(saved).Count} 项）")];
    }
    static bool WithMail(string tier)=>tier is "combined_mail" or "personal_full_mail";
    static string BaseTier(string tier)=>WithMail(tier)?tier[..^5]:tier;
    static string SelectedTier(ComboBox box,CheckBox mail)
    {
        string value=(box.SelectedItem as ChoiceItem)?.Code??"character";
        return mail.IsChecked==true && value is "combined" or "personal_full" ? value+"_mail" : value;
    }
    static CheckBox MailOption()=>new(){Content="同时读取邮件正文（+1 项）",VerticalAlignment=VerticalAlignment.Center,Margin=new(6)};
    static void OfferMail(ComboBox box,CheckBox mail)
    {
        mail.Visibility=(box.SelectedItem as ChoiceItem)?.Code is "combined" or "personal_full"?Visibility.Visible:Visibility.Collapsed;
        if(mail.Visibility!=Visibility.Visible)mail.IsChecked=false;
    }

    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;
    private readonly string _prefsPath;
    private ExtendedSettings _prefs;
    private bool _isLoadingPrefs;
    private CancellationTokenSource? _sdeCts;

    // Tab 1: 数据与缓存
    private readonly TextBlock _dbInfo = new() { Margin = new Thickness(0, 2, 0, 6), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _sdeInfo = new() { Margin = new Thickness(0, 2, 0, 6), TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _sdeBar = new() { Width = 420, Height = 16, Minimum = 0, Maximum = 100, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 12) };
    private readonly TextBlock _priceInfo = new() { Margin = new Thickness(0, 2, 0, 6), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _iconInfo = new() { Margin = new Thickness(0, 2, 0, 6), TextWrapping = TextWrapping.Wrap };

    // Tab 2: 市场
    private readonly ComboBox _regionBox = new() { Width = 230, Margin = new Thickness(0, 0, 12, 0) };
    private readonly ComboBox _priceSourceBox = new() { Width = 120, Margin = new Thickness(0, 0, 12, 0) };
    private readonly ComboBox _marketScopeBox = new() { Width = 105, Margin = new Thickness(0, 0, 12, 0) };
    private readonly ComboBox _materialPriceSourceBox = new() { Width = 145, Margin = new Thickness(0, 0, 12, 0) };
    private readonly ComboBox _productPriceSourceBox = new() { Width = 145, Margin = new Thickness(0, 0, 12, 0) };
    private readonly CheckBox _autoFees = new(){Content="按当前角色有效技能（NPC 中立）",Margin=new Thickness(0,0,12,0),ToolTip="无技能快照按 0 级。玩家建筑或指定声望费率请取消勾选并手填。"};
    private readonly TextBox _salesTaxBox = new() { Width = 70, Margin = new Thickness(0, 0, 12, 0) };
    private readonly TextBox _brokerFeeBox = new() { Width = 70, Margin = new Thickness(0, 0, 12, 0) };
    private readonly CheckBox _autoSyncCheck = new() { Content = "启动检查 SDE，同步吉他、伊甸币、已登录角色、军团数据及今日净值", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _marketInfo = new() { Margin = new Thickness(0, 6, 0, 12), TextWrapping = TextWrapping.Wrap };

    // Tab 3: 工业与发明
    private readonly TextBox _sccBox = new() { Width = 90 };
    private readonly TextBox _jobTaxBox = new() { Width = 90 };
    private readonly TextBox _alphaTaxBox = new() { Width = 90 };
    private readonly ComboBox _roundingBox = new() { Width = 115 };
    private readonly CheckBox _includeJobCostCheck = new() { Content = "计入任务费用", VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _includeJobTaxCheck = new() { Content = "计入 SCC / 税", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _paramInfo = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox _decryptorBox = new() { Width = 220, Margin = new Thickness(6, 0, 8, 0) };
    private readonly TextBlock _inventionInfo = new() { Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };

    // Tab 4: 角色授权
    private readonly TextBlock _tokenInfo = new() { Margin = new Thickness(0, 2, 0, 6), TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _clientIdBox = new() { Width = 260, Margin = new Thickness(6, 0, 12, 0) };
    private readonly TextBox _callbackUrlBox = new() { Width = 260, Margin = new Thickness(6, 0, 10, 0) };
    private readonly CheckBox _includeMail=MailOption();
    private readonly ComboBox _scopeTierBox = new() { Width = 374, Margin = new Thickness(6, 0, 8, 0) };
    private readonly DataGrid _charGrid = new() { Height = 155, Margin = new Thickness(0, 4, 0, 6) };
    private readonly TextBlock _cacheInfo = new() { Margin = new Thickness(0, 2, 0, 8), TextWrapping = TextWrapping.Wrap };

    // Tab 5: 日志与关于
    private readonly TextBlock _logInfo = new() { Margin = new Thickness(0, 2, 0, 6), TextWrapping = TextWrapping.Wrap };

    public SettingsView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;
        _prefsPath = PreferencesPath(_services.Config);
        _prefs = LoadExtendedSettings(_services.Config);

        _marketInfo.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _paramInfo.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _inventionInfo.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _cacheInfo.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "数据与缓存", Content = new ScrollViewer { Content = BuildDataAndCacheTab(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
        tabs.Items.Add(new TabItem { Header = "市场", Content = new ScrollViewer { Content = BuildMarketTab(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
        tabs.Items.Add(new TabItem { Header = "工业与发明", Content = new ScrollViewer { Content = BuildIndustryAndInventionTab(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
        tabs.Items.Add(new TabItem { Header = "角色授权", Content = new ScrollViewer { Content = BuildAuthTab(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
        tabs.Items.Add(new TabItem { Header = "日志与关于", Content = new ScrollViewer { Content = BuildLogAndAboutTab(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });

        Content = tabs;
        ApplyPrefsToControls();
    }

    private UIElement BuildDataAndCacheTab()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };

        if (_host is MainWindow shell)
        {
            var rollback = Btn("回滚上一版", () => shell.UpdateAsync(true));
            if (!File.Exists(Installer.Backup)) rollback.Visibility = Visibility.Collapsed;
            panel.Children.Add(SectionTitle("应用更新 · " + App.VersionLabel));
            panel.Children.Add(new WrapPanel { Children = {
                Btn("检查更新", () => shell.UpdateAsync(false)),
                rollback,
                new TextBlock { Text="启动检查 GitHub Releases · 确认后下载、校验 SHA-256 并重启",
                    VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap } } });
        }
        panel.Children.Add(SectionTitle("数据库"));
        panel.Children.Add(_dbInfo);
        var dbBtns = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        dbBtns.Children.Add(Btn("重建数据库（数据可重新获取）", RebuildDatabaseAsync));
        dbBtns.Children.Add(Btn("自动同步与行情详情", () => { ShowSyncDetails(); return Task.CompletedTask; }));
        panel.Children.Add(dbBtns);

        panel.Children.Add(SectionTitle("静态数据（SDE）"));
        panel.Children.Add(_sdeInfo);
        var sdeBtns = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        sdeBtns.Children.Add(Btn("检查并更新 SDE", () => RunSdeWorkAsync(force: false), primary: true));
        sdeBtns.Children.Add(Btn("强制重新导入", () => RunSdeWorkAsync(force: true)));
        sdeBtns.Children.Add(Btn("从本地 SDE 包导入", ImportLocalSdeAsync));
        sdeBtns.Children.Add(Btn("取消", () => { CancelSde(); return Task.CompletedTask; }));
        panel.Children.Add(sdeBtns);
        panel.Children.Add(_sdeBar);

        panel.Children.Add(SectionTitle("物价"));
        panel.Children.Add(_priceInfo);
        var priceBtns = new WrapPanel { Margin = new Thickness(0, 2, 0, 12) };
        priceBtns.Children.Add(Btn("刷新物价（基础范围）", async () =>
        {
            await _host.RunReadAsync("刷新物价（基础范围）", async (p, ct) =>
            {
                p.Report(("拉取 /markets/prices/ ...", 25));
                var cnt = await Task.Run(() => _services.MarketSync.SyncGlobalPricesAsync(ct), ct);
                p.Report(($"物价已刷新：{cnt:N0} 条", 100));
            }, resourceKey: "global-prices");
            RefreshStats();
        }));
        panel.Children.Add(priceBtns);

        panel.Children.Add(SectionTitle("图标缓存"));
        panel.Children.Add(_iconInfo);
        var offlineImages=new CheckBox{Content="战斗报表、角色中心、战况、主权和 LP 商店仅使用本地图像",IsChecked=_services.Config.OfflineImages,
            ToolTip="默认向 CCP 图像服务按公开 ID 补齐头像、徽标和舰图，不携带角色令牌。再次打开页面时应用。",Margin=new(0,3,0,6)};
        offlineImages.Click+=(_,_)=>{
            bool previous=_services.Config.OfflineImages;
            _services.Config.OfflineImages=offlineImages.IsChecked==true;
            try{_services.Config.Save(_services.ConfigPath);}
            catch(Exception ex){offlineImages.IsChecked=_services.Config.OfflineImages=previous;_iconInfo.Text="图像设置保存失败 · "+PublicIntel.DisplayError(ex);}
        };
        panel.Children.Add(offlineImages);
        var iconBtns = new WrapPanel { Margin = new Thickness(0, 2, 0, 12) };
        iconBtns.Children.Add(Btn("预取常用物品图标（后台）", PrefetchIconsAsync));
        panel.Children.Add(iconBtns);

        return panel;
    }

    private UIElement BuildMarketTab()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(SectionTitle("市场与价源"));

        foreach (var r in RegionChoices) _regionBox.Items.Add(r);
        foreach (var p in PrimaryPriceSources) _priceSourceBox.Items.Add(p);
        foreach (var s in MarketScopeChoices) _marketScopeBox.Items.Add(s);
        foreach (var p in OptionalPriceSources)
        {
            _materialPriceSourceBox.Items.Add(p);
            _productPriceSourceBox.Items.Add(p);
        }

        var row0 = new WrapPanel { Margin = new Thickness(0, 4, 0, 8), VerticalAlignment = VerticalAlignment.Center };
        row0.Children.Add(FieldLabel("市场星域"));
        row0.Children.Add(_regionBox);
        row0.Children.Add(FieldLabel("采购价来源"));
        row0.Children.Add(_priceSourceBox);
        row0.Children.Add(FieldLabel("盘口查询范围"));
        row0.Children.Add(_marketScopeBox);
        row0.Children.Add(Btn("保存", () => { SaveMarketSettings(); return Task.CompletedTask; }, primary: true));
        panel.Children.Add(row0);

        var row1 = new WrapPanel { Margin = new Thickness(0, 0, 0, 8), VerticalAlignment = VerticalAlignment.Center };
        row1.Children.Add(FieldLabel("材料价源"));
        row1.Children.Add(_materialPriceSourceBox);
        row1.Children.Add(FieldLabel("成品价源"));
        row1.Children.Add(_productPriceSourceBox);
        row1.Children.Add(MutedHint("留空=跟随采购价来源；自定义价格始终优先"));
        panel.Children.Add(row1);

        var row2 = new WrapPanel { Margin = new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        row2.Children.Add(FieldLabel("销售税 (%)"));
        row2.Children.Add(_salesTaxBox);
        row2.Children.Add(FieldLabel("中介费 (%)"));
        row2.Children.Add(_brokerFeeBox);
        row2.Children.Add(_autoFees);
        row2.Children.Add(_autoSyncCheck);
        panel.Children.Add(row2);

        panel.Children.Add(_marketInfo);
        return panel;
    }

    private UIElement BuildIndustryAndInventionTab()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(SectionTitle("工业计算参数 · 可输入 4% 或 0.04"));

        var paramGrid = new Grid { Margin = new Thickness(0, 4, 0, 12) };
        for (var c = 0; c < 6; c++)
            paramGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var r = 0; r < 4; r++)
            paramGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        AddParamCell(paramGrid, 0, "SCC 附加费", _sccBox, "制造/反应/发明 4%，ME/TE 单独默认 2%");
        AddParamCell(paramGrid, 2, "设施税率", _jobTaxBox, "NPC 空间站 0.25%，玩家建筑上限 10%");
        AddParamCell(paramGrid, 4, "Alpha 角色加成", _alphaTaxBox, "Alpha 额外 0.25%，Omega 填 0");

        _roundingBox.Items.Add(RoundingChoices[0]);
        _roundingBox.IsEnabled=false;
        _roundingBox.ToolTip="SDE 配方按整单向上取整，旧偏好保留。";

        var roundLbl = new TextBlock { Text = "材料取整", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 8, 6, 0) };
        Grid.SetRow(roundLbl, 2);
        Grid.SetColumn(roundLbl, 0);
        paramGrid.Children.Add(roundLbl);

        _roundingBox.Margin = new Thickness(0, 8, 14, 0);
        Grid.SetRow(_roundingBox, 2);
        Grid.SetColumn(_roundingBox, 1);
        paramGrid.Children.Add(_roundingBox);

        _includeJobCostCheck.Margin = new Thickness(0, 8, 14, 0);
        Grid.SetRow(_includeJobCostCheck, 2);
        Grid.SetColumn(_includeJobCostCheck, 2);
        Grid.SetColumnSpan(_includeJobCostCheck, 2);
        paramGrid.Children.Add(_includeJobCostCheck);

        _includeJobTaxCheck.Margin = new Thickness(0, 8, 0, 0);
        Grid.SetRow(_includeJobTaxCheck, 2);
        Grid.SetColumn(_includeJobTaxCheck, 4);
        Grid.SetColumnSpan(_includeJobTaxCheck, 2);
        paramGrid.Children.Add(_includeJobTaxCheck);

        var saveParamBtn = Btn("保存计算参数", () => { SaveIndustryParams(); return Task.CompletedTask; }, primary: true);
        saveParamBtn.Margin = new Thickness(0, 10, 6, 0);
        Grid.SetRow(saveParamBtn, 3);
        Grid.SetColumn(saveParamBtn, 0);
        Grid.SetColumnSpan(saveParamBtn, 2);
        paramGrid.Children.Add(saveParamBtn);

        _paramInfo.Margin = new Thickness(4, 10, 0, 0);
        Grid.SetRow(_paramInfo, 3);
        Grid.SetColumn(_paramInfo, 2);
        Grid.SetColumnSpan(_paramInfo, 4);
        paramGrid.Children.Add(_paramInfo);

        panel.Children.Add(paramGrid);

        panel.Children.Add(SectionTitle("发明"));
        foreach (var d in DecryptorChoices) _decryptorBox.Items.Add(d);

        var invRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 4), VerticalAlignment = VerticalAlignment.Center };
        invRow.Children.Add(FieldLabel("发明解码器"));
        invRow.Children.Add(_decryptorBox);
        invRow.Children.Add(Btn("保存发明设置", () => { SaveInventionSettings(); return Task.CompletedTask; }));
        invRow.Children.Add(MutedHint("合同分析的发明成本会使用所选解码器；仍需自行考虑 T1 拷贝成本"));
        panel.Children.Add(invRow);
        panel.Children.Add(_inventionInfo);

        return panel;
    }

    private UIElement BuildAuthTab()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };

        panel.Children.Add(SectionTitle("登录与令牌"));
        panel.Children.Add(_tokenInfo);

        var clientRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        clientRow.Children.Add(FieldLabel("Client ID（留空用内置）"));
        clientRow.Children.Add(_clientIdBox);
        clientRow.Children.Add(FieldLabel("回调地址（留空用默认）"));
        clientRow.Children.Add(_callbackUrlBox);
        clientRow.Children.Add(Btn("保存授权配置", () => { SaveClientConfig(); return Task.CompletedTask; }));
        var certificates = new WrapPanel();
        certificates.Children.Add(Btn("检查登录证书", () =>
            Dealer.LoginCertificatePrompt.CheckAsync(_services.Config, Window.GetWindow(this))));
        certificates.Children.Add(Btn("修复登录证书", () =>
            Dealer.LoginCertificatePrompt.EnsureAsync(_services.Config, Window.GetWindow(this), repair: true)));
        certificates.Children.Add(MutedHint("本机专用 · 确认后才信任 · 无需安装 .NET SDK"));
        panel.Children.Add(certificates);
        panel.Children.Add(new Expander{Header="自定义 Client ID 与回调地址",Content=clientRow});
        panel.Children.Add(MutedHint("EVE SSO · PKCE · 内置配置无需填写，仅支持 HTTPS 本机回调。"));

        foreach(var tier in Choices(_prefs.ScopeTier))_scopeTierBox.Items.Add(tier);
        _includeMail.Click+=(_,_)=>SaveScopeTier();
        _scopeTierBox.SelectionChanged += (_, _) =>
        {
            OfferMail(_scopeTierBox,_includeMail);
            if (!_isLoadingPrefs) SaveScopeTier();
        };

        var scopeRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 10), VerticalAlignment = VerticalAlignment.Center };
        scopeRow.Children.Add(FieldLabel("登录授权档位"));
        scopeRow.Children.Add(_scopeTierBox);
        scopeRow.Children.Add(_includeMail);
        scopeRow.Children.Add(Btn("查看授权清单",()=>{ShowScopes();return Task.CompletedTask;}));
        scopeRow.Children.Add(MutedHint("更换档位后需为对应角色重新登录。行星管理权限仅用于读取，军团访问仍需相应职位。"));
        panel.Children.Add(scopeRow);

        panel.Children.Add(SectionTitle("角色与缓存"));

        _charGrid.Columns.Add(new DataGridTextColumn { Header = "角色", Binding = new Binding(nameof(CharRow.CharacterName)), Width = 165 });
        _charGrid.Columns.Add(new DataGridTextColumn { Header = "军团", Binding = new Binding(nameof(CharRow.Corp)), Width = 135 });
        _charGrid.Columns.Add(new DataGridTextColumn { Header = "关联状态", Binding = new Binding(nameof(CharRow.LinkState)), Width = 80 });
        _charGrid.Columns.Add(new DataGridTextColumn { Header = "授权范围", Binding = new Binding(nameof(CharRow.ScopeSummary)), Width = 85 });
        _charGrid.Columns.Add(new DataGridTextColumn { Header = "令牌加密", Binding = new Binding(nameof(CharRow.Encryption)), Width = 95 });
        _charGrid.Columns.Add(new DataGridTextColumn { Header = "缺失 scope", Binding = new Binding(nameof(CharRow.MissingScopes)), Width = 90 });
        _charGrid.Columns.Add(new DataGridTextColumn { Header = "上次使用", Binding = new Binding(nameof(CharRow.LastUsed)), Width = 135 });
        panel.Children.Add(_charGrid);

        var cbar1 = new WrapPanel { Margin = new Thickness(0, 4, 0, 4) };
        cbar1.Children.Add(Btn("登录 EVE", LoginEveAsync, primary: true));
        cbar1.Children.Add(Btn("刷新数据", CharRefreshDataAsync));
        cbar1.Children.Add(Btn("职位检查", CharRolesAsync));
        cbar1.Children.Add(Btn("技能", CharSkillsAsync));
        cbar1.Children.Add(Btn("移除", () => { CharRemove(); return Task.CompletedTask; }));
        panel.Children.Add(cbar1);

        var cbar2 = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        cbar2.Children.Add(Btn("清空 ESI 响应缓存", () => { ClearEsiCache(); return Task.CompletedTask; }));
        cbar2.Children.Add(Btn("刷新系统成本指数", RefreshCostIndicesAsync));
        cbar2.Children.Add(Btn("查看环境自检", () => { ShowSelfTest(); return Task.CompletedTask; }));
        panel.Children.Add(cbar2);

        panel.Children.Add(_cacheInfo);
        return panel;
    }

    private UIElement BuildLogAndAboutTab()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };

        panel.Children.Add(SectionTitle("日志 / 报错信息"));
        panel.Children.Add(_logInfo);
        var logBtns = new WrapPanel { Margin = new Thickness(0, 2, 0, 14) };
        logBtns.Children.Add(Btn("打开日志文件夹（分享前请先检查隐私）", () =>
        {
            var logDir = Path.Combine(_services.Config.DataDirectory, "logs");
            Directory.CreateDirectory(logDir);
            Process.Start(new ProcessStartInfo(logDir) { UseShellExecute = true });
            return Task.CompletedTask;
        }));
        panel.Children.Add(logBtns);

        panel.Children.Add(SectionTitle("关于"));
        var aboutBox = new TextBox
        {
            Text = AboutText,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 250,
            Padding = new Thickness(10, 8, 10, 8)
        };
        panel.Children.Add(aboutBox);

        return panel;
    }

    private string _dbSize="", _dbCounts="";
    internal void DisplayIntegrity(string result)
    {
        var path=_services.Db.DbPath;
        _dbInfo.Text=$"路径：{path}（{_dbSize} MB）   |   完整性：{result}\n{_dbCounts}";
        var logDir=Path.Combine(_services.Config.DataDirectory,"logs");
        _logInfo.Text=$"数据库路径：{path}\n日志目录：{logDir}\n完整性检查：{result}";
    }

    public void RefreshStats()
    {
        var s = _services.Db.GetStats(_services.LastDbCheck);
        var dbSizeMb = File.Exists(s.DbPath) ? new FileInfo(s.DbPath).Length / 1048576.0 : 0.0;
        _dbSize=dbSizeMb.ToString("F2");
        _dbCounts=
            $"物品 {s.SdeTypesCount:N0} · 分组 {s.SdeGroupsCount:N0} · 均价 {s.GlobalPricesCount:N0} · 订单 {s.HubOrdersCount:N0} · 历史 {s.MarketHistoryCount:N0}";

        _sdeInfo.Text = $"当前构建号：{s.SdeBuild}   |   物品数：{s.SdeTypesCount:N0}   |   分组数：{s.SdeGroupsCount:N0}";
        _priceInfo.Text = $"全服参考价缓存：{s.GlobalPricesCount:N0} 条（GET /markets/prices/）   |   站内订单快照：{s.HubOrdersCount:N0} 条";

        var localIconsDir = Path.Combine(_services.Config.DataDirectory, "icons");
        var localIconFiles = Directory.Exists(localIconsDir)
            ? Directory.EnumerateFiles(localIconsDir, "*.png").Count()
            : 0;
        _iconInfo.Text = _services.Icons.IsLoaded
            ? $"离线图标包已加载：{_services.Icons.IndexedCount:N0} 项（icons.pack）   |   本地散图缓存：{localIconFiles:N0} 张"
            : $"未找到 icons.pack（将 icons.pack 放置于程序旁即可离线显示物品图标）   |   本地散图缓存：{localIconFiles:N0} 张";

        var clientSource = string.IsNullOrWhiteSpace(_services.Config.ClientId) ? "内置" : "自定义";
        var tierScopes = GetScopesForTier(_prefs.ScopeTier);
        var auditClean = AppConfig.AuditScopes(tierScopes).Count == 0 ? tierScopes.Contains("esi-planets.manage_planets.v1")?"含行星管理权限，应用仅读取":"只读审计通过" : "存在写权限警告";
        _tokenInfo.Text =
             $"登录配置：{clientSource}   |   HTTPS 本机回调\n" +
            $"加密方式：Windows DPAPI   |   当前档位：{tierScopes.Count} 项权限（{auditClean}）";

        DisplayIntegrity(s.QuickCheck);

        var requiredScopes = GetScopesForTier(_prefs.ScopeTier);
        _charGrid.ItemsSource = s.Tokens.Select(t =>
        {
            var granted = (t.Scopes ?? "")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missingCount = requiredScopes.Count(req => !granted.Contains(req));
            var lastUsed = DateTimeOffset.FromUnixTimeSeconds(t.ExpiresAtUnix).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            return new CharRow(
                t.CharacterId,
                $"{t.CharacterName} ({t.CharacterId})",
                "—",
                t.NeedsRelogin ? "需重登" : "正常",
                $"{granted.Count} 项",
                "Windows DPAPI",
                missingCount == 0 ? "无" : $"缺 {missingCount} 项",
                lastUsed);
        }).ToList();
    }

    private void ApplyPrefsToControls()
    {
        _isLoadingPrefs = true;
        try
        {
            SelectRegion(_prefs.RegionId);
            SelectChoice(_priceSourceBox, _prefs.PriceSource, "jita_sell");
            SelectChoice(_marketScopeBox, _prefs.MarketScope, "products");
            SelectChoice(_materialPriceSourceBox, _prefs.MaterialPriceSource, "");
            SelectChoice(_productPriceSourceBox, _prefs.ProductPriceSource, "");
            _salesTaxBox.Text = _prefs.SalesTaxPercent.ToString("G", CultureInfo.InvariantCulture);
            _brokerFeeBox.Text = _prefs.BrokerFeePercent.ToString("G", CultureInfo.InvariantCulture);
            _autoFees.IsChecked = _prefs.AutomaticFees==true;
        _autoSyncCheck.IsChecked = _prefs.AutoSyncOnStartup;

            _sccBox.Text = _prefs.SccSurcharge;
            _jobTaxBox.Text = _prefs.JobTaxRate;
            _alphaTaxBox.Text = _prefs.AlphaCloneTax;
            SelectChoice(_roundingBox, _prefs.Rounding, "ceil");
            _includeJobCostCheck.IsChecked = _prefs.IncludeJobCost;
            _includeJobTaxCheck.IsChecked = _prefs.IncludeJobTax;
            SelectDecryptor(_prefs.InventionDecryptorTypeId);

            _clientIdBox.Text = _services.Config.ClientId;
            _callbackUrlBox.Text = _services.Config.CallbackUrl;
            SelectChoice(_scopeTierBox,BaseTier(_prefs.ScopeTier),"character");
            _includeMail.IsChecked=WithMail(_prefs.ScopeTier);
            OfferMail(_scopeTierBox,_includeMail);
        }
        finally
        {
            _isLoadingPrefs = false;
        }
    }

    private async Task RunSdeWorkAsync(bool force)
    {
        _sdeCts?.Cancel();
        _sdeCts?.Dispose();
        _sdeCts = new CancellationTokenSource();
        var localCts = _sdeCts;
        _sdeBar.Value = 0;

        try
        {
            await _host.RunReadAsync(force ? "强制重新导入 SDE" : "检查并更新 SDE", async (p, hostCt) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(hostCt, localCts.Token);
                var progress = new Progress<(string Message, double Percent)>(update =>
                {
                    p.Report(update);
                    Dispatcher.Invoke(() =>
                    {
                        _sdeBar.Value = Math.Clamp(update.Percent, 0, 100);
                        _sdeInfo.Text = update.Message;
                    });
                });

                var cache = Path.Combine(_services.Config.DataDirectory, "sde");
                Directory.CreateDirectory(cache);

                if (force)
                {
                    var cachedZip = new DirectoryInfo(cache)
                        .GetFiles("sde-*.zip")
                        .OrderByDescending(f => f.LastWriteTimeUtc)
                        .FirstOrDefault();
                    if (cachedZip is not null)
                    {
                        await _services.Sde.ImportFromZipAsync(cachedZip.FullName, null, progress, linked.Token);
                    }
                    else
                    {
                        await _services.Sde.DownloadAndImportLatestAsync(cache, progress, linked.Token);
                    }
                }
                else
                {
                    await _services.Sde.DownloadAndImportLatestAsync(cache, progress, linked.Token);
                }
                _services.Portal.InvalidateAtlas();
            }, resourceKey: "sde");
        }
        finally
        {
            if (ReferenceEquals(_sdeCts, localCts))
                _sdeCts = null;
            localCts.Dispose();
            RefreshStats();
        }
    }

    private async Task ImportLocalSdeAsync()
    {
        var dlg = new OpenFileDialog { Filter = "CCP SDE JSONL ZIP (*.zip)|*.zip" };
        if (dlg.ShowDialog() != true) return;

        _sdeCts?.Cancel();
        _sdeCts?.Dispose();
        _sdeCts = new CancellationTokenSource();
        var localCts = _sdeCts;
        _sdeBar.Value = 0;

        try
        {
            await _host.RunTaskAsync("从本地 SDE 包导入", async (p, hostCt) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(hostCt, localCts.Token);
                var progress = new Progress<(string Message, double Percent)>(update =>
                {
                    p.Report(update);
                    Dispatcher.Invoke(() =>
                    {
                        _sdeBar.Value = Math.Clamp(update.Percent, 0, 100);
                        _sdeInfo.Text = update.Message;
                    });
                });
                await _services.Sde.ImportFromZipAsync(dlg.FileName, null, progress, linked.Token);
                _services.Portal.InvalidateAtlas();
            });
        }
        finally
        {
            if (ReferenceEquals(_sdeCts, localCts))
                _sdeCts = null;
            localCts.Dispose();
            RefreshStats();
        }
    }

    private void CancelSde()
    {
        if (_sdeCts is not null && !_sdeCts.IsCancellationRequested)
        {
            _sdeCts.Cancel();
            _sdeInfo.Text = "已请求取消 SDE 任务...";
        }
    }

    private async Task RebuildDatabaseAsync()
    {
        if (MessageBox.Show(
                "重建前会先自动备份当前数据库，然后需要重启程序以完成重建。是否先创建安全备份？",
                "重建数据库",
                MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;

        await _host.RunTaskAsync("备份当前数据库", async (p, ct) =>
        {
            p.Report(("正在创建重建前安全备份...", 30));
            var backupDir = Path.Combine(_services.Config.DataDirectory, "backups");
            var path = await Task.Run(() => _services.Db.BackupToDirectory(backupDir, "before-restore"), ct);
            p.Report(($"已备份至 {Path.GetFileName(path)}，可前往「备份与维护」或关闭程序后删除 dealer.db 重建。", 100));
        });
        RefreshStats();
    }

    private void ShowSyncDetails()
    {
        var s = _services.Db.GetStats(_services.LastDbCheck);
        var sb = new StringBuilder();
        sb.AppendLine($"数据库状态：{s.QuickCheck}");
        sb.AppendLine($"启动检查 SDE，同步行情、已登录角色、军团数据及今日净值：{(_prefs.AutoSyncOnStartup ? "已开启" : "已关闭")}");
        sb.AppendLine($"全服参考价：{s.GlobalPricesCount:N0} 条   |   历史记录：{s.MarketHistoryCount:N0} 条");
        sb.AppendLine();
        sb.AppendLine("各枢纽订单同步状态：");
        if (s.HubSyncs.Count == 0)
        {
            sb.AppendLine("  （尚未同步任何枢纽订单）");
        }
        else
        {
            foreach (var h in s.HubSyncs)
            {
                var name = AppConfig.Hubs.TryGetValue(h.RegionId, out var hub) ? hub.Name : $"星域 {h.RegionId}";
                var ts = DateTimeOffset.FromUnixTimeSeconds(h.StampUnix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                sb.AppendLine($"  · {name}：{h.OrderCount:N0} 条（{h.Pages} 页，更新于 {ts}）");
            }
        }
        MessageBox.Show(sb.ToString(), "自动同步与行情详情");
    }

    private async Task PrefetchIconsAsync()
    {
        await _host.RunReadAsync("预取常用物品图标", async (p, ct) =>
        {
            if (!_services.Icons.IsLoaded)
            {
                p.Report(("未检测到离线 icons.pack，请将 icons.pack 放置在程序目录旁。", 100));
                return;
            }
            p.Report(("正在预热常用物品图标缓存...", 40));
            int[] commonIds = [34, 35, 36, 37, 38, 39, 40, 11399, 44992, 587, 588, 589, 590, 24690, 24692, 24694, 24696];
            var loaded = 0;
            await Task.Run(() =>
            {
                foreach (var id in commonIds)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_services.GetIconImage(id) is not null) loaded++;
                }
            }, ct);
            p.Report(($"图标索引已就绪（共 {_services.Icons.IndexedCount:N0} 项，预热命中 {loaded} 项）。", 100));
        }, resourceKey: "icons");
        RefreshStats();
    }

    private void SaveMarketSettings()
    {
        var region = _regionBox.SelectedItem as RegionItem ?? RegionChoices[0];
        var priceSrc = _priceSourceBox.SelectedItem as ChoiceItem ?? PrimaryPriceSources[1];
        var scope = _marketScopeBox.SelectedItem as ChoiceItem ?? MarketScopeChoices[0];
        var matSrc = _materialPriceSourceBox.SelectedItem as ChoiceItem ?? OptionalPriceSources[0];
        var prodSrc = _productPriceSourceBox.SelectedItem as ChoiceItem ?? OptionalPriceSources[0];

        if (!double.TryParse(_salesTaxBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var salesTax) || salesTax < 0 || salesTax > 50)
        {
            _marketInfo.Text = "销售税请输入 0~50 之间的有效数字。";
            return;
        }
        if (!double.TryParse(_brokerFeeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var brokerFee) || brokerFee < 0 || brokerFee > 50)
        {
            _marketInfo.Text = "中介费请输入 0~50 之间的有效数字。";
            return;
        }

        if(!MarketFees.Valid(salesTax,brokerFee)){_marketInfo.Text="税费必须有限且合计小于 100%";return;}
        _prefs.AutomaticFees=_autoFees.IsChecked==true;
        _prefs.RegionKey = region.Key;
        _prefs.RegionId = region.RegionId;
        _prefs.PriceSource = priceSrc.Code;
        _prefs.MarketScope = scope.Code;
        _prefs.MaterialPriceSource = matSrc.Code;
        _prefs.ProductPriceSource = prodSrc.Code;
        _prefs.SalesTaxPercent = salesTax;
        _prefs.BrokerFeePercent = brokerFee;
        _prefs.AutoSyncOnStartup = _autoSyncCheck.IsChecked == true;
        SaveExtendedSettings();

        if (AppConfig.Hubs.ContainsKey(region.RegionId))
        {
            _services.Config.DefaultOriginRegion = region.RegionId;
            _services.Config.Save(_services.ConfigPath);
            _host.UpdateRouteBadge(_services.Config.DefaultOriginRegion, _services.Config.DefaultDestinationRegion);
        }

        _marketInfo.Text =
            $"已保存　星域：{region.Name}　价源：{priceSrc.Label}　材料：{(string.IsNullOrEmpty(matSrc.Code) ? "跟随" : matSrc.Label)}　" +
            $"成品：{(string.IsNullOrEmpty(prodSrc.Code) ? "跟随" : prodSrc.Label)}　范围：{scope.Label}　销售税 {salesTax:G}% / 中介费 {brokerFee:G}%";
    }

    private void SaveIndustryParams()
    {
        if (!TryParseRate(_sccBox.Text, out var scc) ||
            !TryParseRate(_jobTaxBox.Text, out var jobTax) ||
            !TryParseRate(_alphaTaxBox.Text, out var alphaTax) || jobTax>.10 || alphaTax>.0025 || scc+jobTax+alphaTax>=1)
        {
            _paramInfo.Text = "费率填 4% 或 0.04，设施税最高 10%，Alpha 最高 0.25%，合计须小于 100%。";
            return;
        }

        _prefs.SccSurcharge = scc.ToString("G", CultureInfo.InvariantCulture);
        _prefs.JobTaxRate = jobTax.ToString("G", CultureInfo.InvariantCulture);
        _prefs.AlphaCloneTax = alphaTax.ToString("G", CultureInfo.InvariantCulture);
        // 材料按整单向上取整，保留旧版导入的取整偏好。
        _prefs.IncludeJobCost = _includeJobCostCheck.IsChecked == true;
        _prefs.IncludeJobTax = _includeJobTaxCheck.IsChecked == true;
        SaveExtendedSettings();

        _paramInfo.Text =
            $"已保存：SCC {scc * 100:0.##}% · 设施税 {jobTax * 100:0.##}% · Alpha {alphaTax * 100:0.##}% · 取整 {(_roundingBox.SelectedItem as ChoiceItem)?.Label}";
    }

    private void SaveInventionSettings()
    {
        var dec = _decryptorBox.SelectedItem as DecryptorItem ?? DecryptorChoices[0];
        _prefs.InventionDecryptorTypeId = dec.TypeId;
        SaveExtendedSettings();
        _inventionInfo.Text = $"发明解码器已保存：{dec.Name}（type_id {dec.TypeId}）";
    }

    private void SaveClientConfig()
    {
        _services.Config.ClientId = _clientIdBox.Text.Trim();
        _services.Config.CallbackUrl = _callbackUrlBox.Text.Trim();
        _services.Config.Save(_services.ConfigPath);
        _cacheInfo.Text = "Client ID 与回调地址已保存，下次登录 EVE 时生效。";
        RefreshStats();
    }

    void ShowScopes()
    {
        var all=GetScopesForTier(_prefs.ScopeTier);
        var report=new StringBuilder();
        report.AppendLine("本地清单仅反映角色上次登录时授予的权限。军团数据另需游戏内职位。");
        if(_charGrid.SelectedItem is CharRow row)
        {
            var saved=_services.Db.ListPilots().FirstOrDefault(p=>p.CharacterId==row.CharacterId);
            var missing=all.Except((saved.Scopes??"").Split(' ')).Order().ToList();
            report.AppendLine($"\n{row.CharacterName} · 当前档位缺 {missing.Count} 项"+(missing.Count>0?"，请重新登录该角色":""));
            foreach(var scope in missing)report.AppendLine(scope);
        }
        else report.AppendLine("请先选中一个角色以核对已授予的权限。");
        report.AppendLine($"\n当前档位共 {all.Count} 项");
        foreach(var scope in all.Order())report.AppendLine(scope);
        var text=new TextBox{Text=report.ToString(),IsReadOnly=true,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,Margin=new(10)};
        new Window{Owner=Window.GetWindow(this),Title="授权清单 · 可选中复制",Content=text,
            Width=Math.Min(520,SystemParameters.WorkArea.Width),Height=Math.Min(580,SystemParameters.WorkArea.Height),
            WindowStartupLocation=WindowStartupLocation.CenterOwner}.ShowDialog();
    }

    private void SaveScopeTier()
    {
        if (_scopeTierBox.SelectedItem is not ChoiceItem) return;
        var value=SelectedTier(_scopeTierBox,_includeMail);
        if(value==_prefs.ScopeTier)return;
        _prefs.LoginConfigured=true;
        _prefs.ScopeTier=value;
        SaveExtendedSettings();
        _cacheInfo.Text=$"已保存 {GetScopesForTier(value).Count} 项权限 · 角色重新登录后生效";
        RefreshStats();
    }

    private async Task LoginEveAsync()
    {
        if (_host is not MainWindow shell) throw new InvalidOperationException("请从主窗口登录。");
        await shell.LoginEveAsync(Window.GetWindow(this) ?? shell);
        _prefs=LoadExtendedSettings(_services.Config);
        RefreshStats();
    }

    private async Task CharRefreshDataAsync()
    {
        if (_charGrid.SelectedItem is not CharRow row)
        {
            _cacheInfo.Text = "请先在上表选中一个角色";
            return;
        }
        await _host.RunReadAsync($"刷新角色 {row.CharacterName} 数据", async (p, ct) =>
        {
            p.Report(("正在校验令牌并刷新角色公开信息...", 35));
            var token = await _services.Sso.GetValidAccessTokenAsync(row.CharacterId, ct);
            var resp = await _services.Esi.GetAsync($"/characters/{row.CharacterId}/", bearerToken: token, ct: ct);
            p.Report(($"角色 {row.CharacterName} 数据已刷新（HTTP {(int)resp.StatusCode}）", 100));
            Dispatcher.Invoke(() => _cacheInfo.Text = $"角色 {row.CharacterName} 令牌与基本信息已刷新。");
        }, resourceKey: $"profile:{row.CharacterId}");
        RefreshStats();
    }

    private async Task CharRolesAsync()
    {
        if (_charGrid.SelectedItem is not CharRow row)
        {
            _cacheInfo.Text = "请先在上表选中一个角色";
            return;
        }
        await _host.RunReadAsync("职位检查", async (p, ct) =>
        {
            p.Report(("正在读取军团职位...", 40));
            var token = await _services.Sso.GetValidAccessTokenAsync(row.CharacterId, ct);
            var resp = await _services.Esi.GetAsync($"/characters/{row.CharacterId}/roles/", bearerToken: token, ct: ct);
            var preview = resp.Body.Length > 220 ? resp.Body[..220] + "…" : resp.Body;
            Dispatcher.Invoke(() => _cacheInfo.Text = $"职位检查（角色 {row.CharacterId}）：{preview}");
            p.Report(("职位检查完成", 100));
        }, resourceKey: $"roles:{row.CharacterId}");
    }

    private async Task CharSkillsAsync()
    {
        if (_charGrid.SelectedItem is not CharRow row)
        {
            _cacheInfo.Text = "请先在上表选中一个角色";
            return;
        }
        await _host.RunReadAsync("读取角色技能", async (p, ct) =>
        {
            p.Report(("正在读取技能信息...", 40));
            var token = await _services.Sso.GetValidAccessTokenAsync(row.CharacterId, ct);
            var resp = await _services.Esi.GetAsync($"/characters/{row.CharacterId}/skills/", bearerToken: token, ct: ct);
            using var doc = JsonDocument.Parse(resp.Body);
            var totalSp = doc.RootElement.TryGetProperty("total_sp", out var spEl) ? spEl.GetInt64() : 0;
            var skillCount = doc.RootElement.TryGetProperty("skills", out var skEl) && skEl.ValueKind == JsonValueKind.Array
                ? skEl.GetArrayLength()
                : 0;
            Dispatcher.Invoke(() => _cacheInfo.Text = $"技能（角色 {row.CharacterId}）：总技能点 {totalSp:N0} SP，已学技能 {skillCount} 项");
            p.Report(("技能读取完成", 100));
        }, resourceKey: $"skills:{row.CharacterId}");
    }

    private void CharRemove()
    {
        if (_charGrid.SelectedItem is not CharRow row)
        {
            _cacheInfo.Text = "请先在上表选中一个角色";
            return;
        }
        if (MessageBox.Show(
                $"从本机移除角色 {row.CharacterName}？\n（只是删掉本地令牌，游戏内授权需另行撤销）",
                "移除角色",
                MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;

        _services.Db.DeleteToken(row.CharacterId);
        if(_host is MainWindow shell){shell.RefreshCharactersDropdown();shell.ClearPilotPages();}
        _cacheInfo.Text = $"已移除角色 {row.CharacterName}";
        RefreshStats();
    }

    private void ClearEsiCache()
    {
        var cacheDir = Path.Combine(_services.Config.DataDirectory, "cache");
        var removed = 0;
        if (Directory.Exists(cacheDir))
        {
            foreach (var f in new DirectoryInfo(cacheDir).GetFiles("*", SearchOption.AllDirectories))
            {
                try
                {
                    f.Delete();
                    removed++;
                }
                catch
                {
                    // 忽略占用文件
                }
            }
        }
        _cacheInfo.Text = $"已清空 ESI 响应缓存：{removed} 条（下次请求会重新拉取）";
    }

    private async Task RefreshCostIndicesAsync()
    {
        _cacheInfo.Text = "正在刷新系统成本指数...";
        await _host.RunReadAsync("刷新系统成本指数", async (p, ct) =>
        {
            p.Report(("正在拉取 /industry/systems/ ...", 35));
            int count;
            try { count=await Task.Run(()=>_services.Industry.SyncCostIndicesAsync(ct),ct); }
            catch { _cacheInfo.Text="未完成更新，保留上次工业系数。"; throw; }
            _cacheInfo.Text=$"已更新 {count:N0} 个星系的工业系数与每日趋势。";
            p.Report(($"系统成本指数已刷新：{count:N0} 个星系", 100));
        }, resourceKey: "cost-indices");
    }

    private async void ShowSelfTest()
    {
        EveDealer.Core.Models.DatabaseStats s;
        try
        {
            s=await Task.Run(()=>_services.Db.GetStats());
            _services.LastDbCheck=$"{s.QuickCheck} · {DateTime.Now:HH:mm:ss}";
            RefreshStats();
        }
        catch(Exception ex){MessageBox.Show(PublicIntel.DisplayError(ex),"数据库自检失败");return;}
        var scopes = GetScopesForTier(_prefs.ScopeTier);
        var risky = AppConfig.AuditScopes(scopes);
        var sb = new StringBuilder();
        sb.AppendLine("EVE工具集 · 环境自检报告");
        sb.AppendLine("----------------------------------------");
        sb.AppendLine($"数据库路径：{s.DbPath}");
        sb.AppendLine($"数据库完整性：{s.QuickCheck}");
        sb.AppendLine($"SDE 构建号：{s.SdeBuild}（物品 {s.SdeTypesCount:N0} / 分组 {s.SdeGroupsCount:N0}）");
        sb.AppendLine($"离线图标包：{(_services.Icons.IsLoaded ? $"已加载（{_services.Icons.IndexedCount:N0} 项）" : "未找到 icons.pack")}");
        sb.AppendLine($"登录配置：{(string.IsNullOrWhiteSpace(_services.Config.ClientId) ? "内置" : "自定义")}");

        sb.AppendLine($"授权档位：{_prefs.ScopeTier}（{scopes.Count} 项 scope）");
        sb.AppendLine($"只读 Scope 审计：{(risky.Count == 0 ? "通过（行星管理权限仅用于读取）" : "异常：" + string.Join(", ", risky))}");
        sb.AppendLine($"已保存角色令牌：{s.Tokens.Count} 个（Windows DPAPI）");
        MessageBox.Show(sb.ToString(), "环境自检");
    }

    internal static IReadOnlyList<string> GetScopesForTier(string? tier) =>
        (tier ?? "character").Trim().ToLowerInvariant() switch
        {
            "character" => AppConfig.CharacterScopes,
            "combined"=>GetScopesForTier("all").Union(GetScopesForTier("pilot_read")).ToArray(),
            "personal_full"=>GetScopesForTier("personal_plus").Union(GetScopesForTier("pilot_read")).ToArray(),
            "combined_mail"=>[..GetScopesForTier("combined"), "esi-mail.read_mail.v1"],
            "personal_full_mail"=>[..GetScopesForTier("personal_full"), "esi-mail.read_mail.v1"],
            "pilot_read" => [..GetScopesForTier("wallet"), "esi-contracts.read_character_contracts.v1",
                "esi-skills.read_skillqueue.v1", "esi-clones.read_clones.v1", "esi-clones.read_implants.v1",
                "esi-characters.read_fatigue.v1", "esi-location.read_online.v1", "esi-location.read_ship_type.v1",
                "esi-characters.read_loyalty.v1", "esi-industry.read_character_mining.v1"],
            "pilot_mail" => [..GetScopesForTier("pilot_read"), "esi-mail.read_mail.v1"],
            "personal_plus"=>[..AppConfig.CharacterScopes,"esi-wallet.read_character_wallet.v1","esi-planets.manage_planets.v1",
                "esi-markets.structure_markets.v1","esi-characters.read_standings.v1","esi-contracts.read_character_contracts.v1"],
            "all"=>[..GetScopesForTier("personal_plus"),..AppConfig.CorporationScopes,..ExtendedCorpScopes,"esi-contracts.read_corporation_contracts.v1",
                EveDealer.Core.Services.CorporationProjects.ProjectsScope,EveDealer.Core.Services.CorporationProjects.FreelanceScope],
            "corp_wallet" => [.. AppConfig.CharacterScopes, .. AppConfig.CorporationScopes, "esi-wallet.read_character_wallet.v1"],
            "wallet" => [.. AppConfig.CharacterScopes, "esi-wallet.read_character_wallet.v1"],
            "corporation_extended" => [.. AppConfig.CharacterScopes, .. AppConfig.CorporationScopes, .. ExtendedCorpScopes],
            "corporation" => [.. AppConfig.CharacterScopes, .. AppConfig.CorporationScopes],
            _ => AppConfig.CharacterScopes
        };

    private static bool TryParseRate(string raw, out double value)
    {
        var text = raw.Trim();
        var isPct = text.EndsWith('%');
        if (isPct) text = text[..^1].Trim();
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value) || value < 0)
            return false;
        if (isPct) value /= 100.0;
        return value <= 1.0;
    }

    private void SelectRegion(int regionId)
    {
        foreach (var item in _regionBox.Items)
        {
            if (item is RegionItem r && r.RegionId == regionId)
            {
                _regionBox.SelectedItem = item;
                return;
            }
        }
        if (_regionBox.Items.Count > 0) _regionBox.SelectedIndex = 0;
    }

    private static void SelectChoice(ComboBox box, string code, string fallbackCode)
    {
        foreach (var item in box.Items)
        {
            if (item is ChoiceItem c && c.Code.Equals(code, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
        foreach (var item in box.Items)
        {
            if (item is ChoiceItem c && c.Code.Equals(fallbackCode, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private void SelectDecryptor(int typeId)
    {
        foreach (var item in _decryptorBox.Items)
        {
            if (item is DecryptorItem d && d.TypeId == typeId)
            {
                _decryptorBox.SelectedItem = item;
                return;
            }
        }
        if (_decryptorBox.Items.Count > 0) _decryptorBox.SelectedIndex = 0;
    }

    private static string PreferencesPath(AppConfig config) => Path.Combine(config.DataDirectory, "settings-prefs.json");

    internal static async Task<bool> PrepareLoginAsync(DesktopServices services,Window? owner,CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !PrepareLogin(services,owner)) return false;
        var config=services.Config;
        var scopes=ToolbarLoginScopes(config);
        EveDealer.Core.Auth.SsoAuthService.Options(config.ResolveClientId(),config.ResolveCallbackUrl(),scopes);
        return await Dealer.LoginCertificatePrompt.EnsureAsync(config,owner,ct:ct);
    }

    static bool PrepareLogin(DesktopServices services,Window? owner)
    {
        var config=services.Config;
        var prefs=LoadExtendedSettings(config);
        if(prefs.LoginConfigured || services.Db.ListPilots().Count>0)return true;
        var choices=Choices(prefs.ScopeTier);
        var tier=new ComboBox{ItemsSource=choices,SelectedItem=choices.FirstOrDefault(t=>t.Code==BaseTier(prefs.ScopeTier))??choices[0]};
        var mail=MailOption();
        mail.IsChecked=WithMail(prefs.ScopeTier);
        var custom=new CheckBox{Content="使用自己的 Client ID 和 HTTPS 本机回调",IsChecked=config.ClientId.Length>0,Margin=new(0,12,0,6)};
        var client=new TextBox{Text=config.ClientId};
        var callback=new TextBox{Text=config.CallbackUrl};
        var fields=new StackPanel{Children={new TextBlock{Text="Client ID"},client,new TextBlock{Text="回调地址"},callback}};
        void Toggle()=>fields.Visibility=custom.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
        Toggle();
        var info=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new(0,6,0,6)};
        void Hint()
        {
            OfferMail(tier,mail);
            var scopes=GetScopesForTier(SelectedTier(tier,mail));
            info.Text=$"本次请求 {scopes.Count} 项。"+
                (scopes.Contains("esi-wallet.read_character_wallet.v1")?"含个人钱包。":"净值不含个人钱包。")+
                (custom.IsChecked==true?"自定义客户端需在开发者后台启用所选权限。":"")+
                (scopes.Contains("esi-planets.manage_planets.v1")?"行星管理权限仅用于读取。":"")+
                (scopes.Contains("esi-assets.read_corporation_assets.v1")?"军团数据另需相应职位。":"");
        }
        custom.Click+=(_,_)=>{Toggle();Hint();};
        tier.SelectionChanged+=(_,_)=>Hint();mail.Click+=(_,_)=>Hint();Hint();
        var ok=new Button{Content="继续检查证书",IsDefault=true};
        var cancel=new Button{Content="取消",IsCancel=true,Margin=new(8,0,0,0)};
        var next=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new(0,0,0,14),
            Text="无需安装 SDK。若缺少 HTTPS 回调证书，将单独询问是否信任。随后在浏览器授权，返回后自动同步该角色和今日净值。"};
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Children={ok,cancel}};
        var dlg=new Window{Owner=owner,Title="首次登录 · 选择授权范围",Width=Math.Min(530,SystemParameters.WorkArea.Width),
            MaxHeight=SystemParameters.WorkArea.Height,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Content=new ScrollViewer{VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
                Content=new StackPanel{Margin=new(16),Children={tier,mail,custom,fields,info,next,actions}}}};
        dlg.SetResourceReference(Window.BackgroundProperty,"AppBgBrush");
        ok.Click+=(_,_)=>{
            var choice=SelectedTier(tier,mail);
            bool own=custom.IsChecked==true;
            if(own)try{EveDealer.Core.Auth.SsoAuthService.Options(client.Text.Trim(),callback.Text.Trim(),GetScopesForTier(choice));}
            catch(InvalidDataException ex){info.Text=ex.Message;return;}
            prefs.ScopeTier=choice;prefs.LoginConfigured=true;
            config.ClientId=own?client.Text.Trim():"";config.CallbackUrl=own?callback.Text.Trim():"";
            try{config.Save(services.ConfigPath);File.WriteAllText(PreferencesPath(config),JsonSerializer.Serialize(prefs));dlg.DialogResult=true;}
            catch(Exception ex){info.Text=ex.Message;}
        };
        return dlg.ShowDialog()==true;
    }

    internal static IReadOnlyList<string> ToolbarLoginScopes(AppConfig config)
    {
        if(!File.Exists(PreferencesPath(config)))return AppConfig.CharacterScopes;
        var tier = LoadExtendedSettings(config).ScopeTier??"character";
        return Choices(tier).Any(x=>x.Code==BaseTier(tier))?GetScopesForTier(tier):AppConfig.CharacterScopes;
    }

    internal static ExtendedSettings Calculation(DesktopServices services,long? pilot=null)
    {
        var p=LoadExtendedSettings(services.Config);
        if(p.AutomaticFees==true || !MarketFees.Valid(p.SalesTaxPercent,p.BrokerFeePercent))
        {
            var skills=pilot.HasValue?services.Characters.GetSkills(pilot.Value):[];
            var fees=MarketFees.Npc(skills.FirstOrDefault(s=>s.SkillId==16622)?.ActiveLevel??0,
                skills.FirstOrDefault(s=>s.SkillId==3446)?.ActiveLevel??0);
            p.SalesTaxPercent=fees.Sales;
            p.BrokerFeePercent=fees.Broker;
        }
        return p;
    }
    internal static void SetFees(DesktopServices services,IHostNavigator host,TextBox sales,TextBox broker,bool reset=true)
    {
        if(!reset && (sales.Tag as string!=sales.Text || broker.Tag as string!=broker.Text))return;
        var p=Calculation(services,host?.ActiveCharacterId);
        sales.Text=p.SalesTaxPercent.ToString("0.######",CultureInfo.InvariantCulture);
        broker.Text=p.BrokerFeePercent.ToString("0.######",CultureInfo.InvariantCulture);
        sales.Tag=sales.Text;
        broker.Tag=broker.Text;
        sales.ToolTip=broker.ToolTip=(p.AutomaticFees==true?"按有效技能，缺技能按 0 级，NPC 中立声望":"沿用全局手工设置")+"。本页可覆盖，玩家建筑请手填实际费率。";
    }

    private static ExtendedSettings LoadExtendedSettings(AppConfig config)
    {
        try
        {
            var path = PreferencesPath(config);
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<ExtendedSettings>(File.ReadAllText(path));
                if (loaded is not null)
                {
                    // Legacy files store manual percentages without an automatic-mode flag.
                    using var doc=JsonDocument.Parse(File.ReadAllText(path));
                    loaded.AutomaticFees??=!(doc.RootElement.TryGetProperty("SalesTaxPercent",out _) || doc.RootElement.TryGetProperty("BrokerFeePercent",out _));
                    return loaded;
                }
            }
        }
        catch
        {
            // 损坏时回退默认值
        }
        return new ExtendedSettings { RegionId = config.DefaultOriginRegion, AutomaticFees=true, PriceSource="auto" };
    }

    private void SaveExtendedSettings()
    {
        Directory.CreateDirectory(_services.Config.DataDirectory);
        File.WriteAllText(_prefsPath, JsonSerializer.Serialize(_prefs, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void AddParamCell(Grid grid, int startCol, string label, TextBox box, string hint)
    {
        var lbl = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        Grid.SetRow(lbl, 0);
        Grid.SetColumn(lbl, startCol);
        grid.Children.Add(lbl);

        box.Margin = new Thickness(0, 0, 14, 0);
        Grid.SetRow(box, 0);
        Grid.SetColumn(box, startCol + 1);
        grid.Children.Add(box);

        var hintBlock = new TextBlock { Text = hint, FontSize = 11, Margin = new Thickness(0, 2, 14, 4) };
        hintBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(hintBlock, 1);
        Grid.SetColumn(hintBlock, startCol);
        Grid.SetColumnSpan(hintBlock, 2);
        grid.Children.Add(hintBlock);
    }

    private static Border SectionTitle(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold };
        var band = new Border { Child = label, Padding = new(10, 6, 10, 6), Margin = new(0, 0, 0, 8), BorderThickness = new(3, 0, 0, 0) };
        band.SetResourceReference(Border.BackgroundProperty, "CardBgBrush");
        band.SetResourceReference(Border.BorderBrushProperty, "SignalBrush");
        return band;
    }

    private static TextBlock FieldLabel(string text) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };

    private static TextBlock MutedHint(string text)
    {
        var tb = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        return tb;
    }

    private static Button Btn(string text, Func<Task> onClick, bool primary = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 4) };
        if (primary) b.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        b.Click += async (_, _) => await onClick();
        return b;
    }
}
