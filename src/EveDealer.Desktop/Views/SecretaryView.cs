using System.Windows;
using System.Windows.Controls;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 1:1 复刻原版 desktop/dealer_ui/secretary.py（数据中心 → 秘书商小助）：
/// 高安制造 / 改单卖货新手向导，含快捷模块跳转按钮、「复制全文」按钮与完整只读指南文本框。
/// </summary>
public sealed class SecretaryView : UserControl
{
    private const string GuideText = """
# 高安制造 / 改单卖货 · 新手向导

这不是自动交易脚本，也不保证收益。EVE 经济会变，先看成交量、成本和竞争，再决定是否下单。

## 一、先准备角色设置
1. 登录后打开「角色中心」，选好角色和页签，点「刷新当前模块」。启动和登录时只显示本地快照，需要一次更新各页时点「刷新所有模块」。
2. 设置里的「采购价来源」决定默认估值；需要分别控制材料和成品价时，在「设置 → 市场 → 市场与价源」填写材料/成品价源。
3. 有特定物品的合同/市场成交价时，可用「自定义价格」覆盖。

## 二、找目标：先看流动性，再看利润率
1. 打开「商品分析」，切到「制造」模式，看 30 天历史成交量、成交天数和利润。
2. 不要只看利润率：日成交很少的物品可能挂着卖不掉；利润高但成交天数少，要更谨慎。
3. 用搜索/分类过滤，优先选材料容易买到、成品有稳定买盘的 T1 装备、弹药或消耗品。
4. 在「价格 / 倒卖 / 跑商」模式交叉验证源星域和目标星域的价差、挂单深度和销售税。

## 三、核算成本
1. 在主窗口的「生产规划」里输入目标数量和蓝图 ME/TE，确认材料、组件、库存抵扣和任务费用。
2. 注意：组件是自己造还是直接买、反应物是否外购、运输/快递成本、蓝图拷贝和发明成本，都会改变真实利润。
3. 不确定时把成品/材料价格设成保守值，把销售税、中介费和库存占用算进去。
4. 蓝图研究等级不同，材料和时间会差很多；在「蓝图实物明细」核对实例 ID、ME/TE 和剩余流程。选中实物后点「加入生产规划」复算。

## 四、生产与上架
1. 先小批量试产，确认材料供应、产线占用和产出时间。
2. 上架前看目标星域当前最低卖单和近几天的成交，不要只照着历史最高价挂。
3. 预留改单费用和销售税；改单不是免费的，频繁压价会把利润吃掉。
4. 需要改单时小步调整，观察成交；不要一次把价格压到低于「成本 + 再上架费用」。

## 五、出货与复盘
1. 用「资产财富」看库存、订单、现金和历史快照，避免利润全压在卖不动的库存上。
2. 打开「军团总监」，选择军团和有相应职位的读取角色，再刷新当前模块。登录统一申请 34 项权限，可在「设置 → 角色授权」查看清单。
3. 用「宏观经济」看制造景气和采购价格指数，辅助判断现在是不是适合扩产。
4. 记录每批次的材料成本、产出、卖出价、税费和剩余库存；下一次用真实数据修正。

## 六、常见问题
* 只算材料不算税/中介费：利润会偏高。
* 材料按调整价、成品按最低卖单：不同口径混在一起，结论会失真。
* 忽略运输、时间、产线占用和资金占用：看起来赚钱，实际可能不划算。
* 追着最低卖单改价：容易把市场做成无利润竞争。

## 七、核对数据与恢复
1. 在「物品」按 Ctrl+F 搜索 34，核对 Type ID、报价来源和时间。缺价和过期报价都需要复核。
2. 在「备份与维护」点「立即备份」保存主库。旧工作台使用独立目录 data/csharp，可展开「旧工作台迁移与人工技能档」先只读对账，再选择要导入的公开行情。
3. 在「设置 → 数据与缓存」检查更新。有上一版程序备份时可回滚程序。若要恢复主库，另在「备份与维护」选主库备份，点「下次启动恢复」，关闭其他实例后重启。备份含私人数据，请留在本机。

提示：本页只是操作向导；所有数字以各个分析窗口当前使用的本地数据和设置为准。
""";

    private static readonly (string Label, string ModuleKey)[] ModuleButtons =
    [
        ("商品分析", "product-analysis"),
        ("角色中心", "pilot-hub"),
        ("资产财富", "asset-wealth"),
        ("军团总监", "corp-director"),
        ("宏观经济", "macro-economy"),
        ("自定义价格", "custom-prices"),
        ("物品", "物品"),
        ("蓝图实物明细", "instances"),
        ("生产规划", "生产规划"),
        ("备份与维护", "maintenance"),
        ("设置", "设置")
    ];

    private readonly IHostNavigator _host;
    private readonly TextBlock _statusText = new()
    {
        Text = "就绪",
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    public SecretaryView(DesktopServices _, IHostNavigator host)
    {
        _host = host;

        var root = new Grid { Margin = new Thickness(4) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 标题行（对齐 secretary.py L69-L73）
        var top = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(2, 4, 2, 4)
        };
        top.Children.Add(new TextBlock
        {
            Text = "高安制造 / 改单卖货",
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        });
        var subtitle = new TextBlock
        {
            Text = "  只读向导，不自动下单",
            VerticalAlignment = VerticalAlignment.Center
        };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        top.Children.Add(subtitle);
        Grid.SetRow(top, 0);
        root.Children.Add(top);

        // 按钮栏（对齐 secretary.py L74-L81）
        var buttonBar = new DockPanel
        {
            LastChildFill = true,
            Margin = new Thickness(0, 2, 0, 6)
        };

        var btnCopy = new Button
        {
            Content = "复制全文",
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        btnCopy.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        btnCopy.Click += (_, _) => CopyGuide();
        DockPanel.SetDock(btnCopy, Dock.Right);
        buttonBar.Children.Add(btnCopy);

        var navPanel = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var (label, moduleKey) in ModuleButtons)
        {
            var btn = new Button
            {
                Content = label,
                Margin = new Thickness(0, 0, 4, 2)
            };
            btn.Click += (_, _) => OpenModule(moduleKey, label);
            navPanel.Children.Add(btn);
        }
        buttonBar.Children.Add(navPanel);

        Grid.SetRow(buttonBar, 1);
        root.Children.Add(buttonBar);

        // 只读指南文本框（对齐 secretary.py L82-L90，配色使用 DynamicResource 以兼容深浅主题）
        var guide = new StackPanel();
        foreach (var section in GuideText.Split("## "))
        {
            var parts = section.Trim().Split('\n', 2);
            var body = new TextBox
            {
                Text = parts[1].Trim(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                BorderThickness = new(0), Background = System.Windows.Media.Brushes.Transparent
            };
            guide.Children.Add(new GroupBox { Header = parts[0].Trim('#', ' ', '\r'), Content = body, Margin = new(0, 0, 0, 8) });
        }
        var scroll = new ScrollViewer { Content = guide, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);
        BusinessWorkspace.Band(root, top, buttonBar);

        // 底部状态栏（对齐 secretary.py add_status_bar）
        var statusBorder = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(2, 4, 2, 0),
            Child = _statusText
        };
        statusBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetRow(statusBorder, 3);
        root.Children.Add(statusBorder);

        Content = root;
    }

    public void RefreshData()
    {
        _statusText.Text = "就绪";
    }

    private void OpenModule(string moduleKey, string label)
    {
        try
        {
            _host.NavigateTo(moduleKey);
            _statusText.Text = $"已跳转到「{label}」。";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打开模块失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CopyGuide()
    {
        try
        {
            Clipboard.SetText(GuideText.TrimEnd('\r', '\n'));
            _statusText.Text = "已复制向导全文到剪贴板。";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"复制失败：{ex.Message}";
        }
    }
}
