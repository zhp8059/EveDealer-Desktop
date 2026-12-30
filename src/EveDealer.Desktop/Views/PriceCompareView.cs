using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using HubQuote=EveDealer.Core.Storage.DealerDb.HubQuote;

namespace EveDealer.Desktop.Views;

/// <summary>
/// 严格 1:1 复刻原版 EVE-Dealer 2.5.0「市场贸易 → 价格对比」页面（desktop/main.py L737-767、L2774-2928）：
/// 顶部查询栏（物品名称输入框、查询盘口/跨站对比、近 30 天历史、刷新物价、对比当前列表）+
/// 五大贸易中心（吉他/艾玛/多迪谢/伦斯/赫克）跨站价格对比总表 +
/// 底部选中物品的五站明细对比表与全服均价/调整价/最优买卖站差价摘要。
/// </summary>
public sealed class PriceCompareView : UserControl
{
    private const int JitaRegion = 10000002;
    private const int AmarrRegion = 10000043;
    private const int DodixieRegion = 10000032;
    private const int RensRegion = 10000030;
    private const int HekRegion = 10000042;

    private static readonly int[] OrderedHubRegions =
    [
        JitaRegion, AmarrRegion, DodixieRegion, RensRegion, HekRegion
    ];

    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    private readonly TextBox _queryBox = new() { Width = 180, Text = "三钛合金" };
    private readonly Button _btnQuery = new() { Content = "查询盘口", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _btnHistory = new() { Content = "近 30 天历史", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _btnRefreshPrices = new() { Content = "刷新物价", Margin = new Thickness(0, 0, 6, 0) };
    private readonly Button _btnCompareList = new() { Content = "对比当前列表", Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _hintText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Text = "输入物品名称按回车，或点击「对比当前列表」查看五大贸易中心价格对比"
    };

    private readonly TextBlock _summaryTitle = new()
    {
        FontWeight = FontWeights.SemiBold,
        Text = "未选中物品"
    };
    private readonly TextBlock _summaryDetail = new()
    {
        Margin = new Thickness(0, 3, 0, 0),
        TextWrapping = TextWrapping.Wrap,
        Text = "输入物品名点击「查询盘口」或在下方表格选中任意物品查看五站本站发单的买一/卖一（不含站外覆盖买单及改价费）、全服均价/调整价与最优买卖站差价。"
    };
    private readonly TextBlock _historySummary = new()
    {
        Margin = new Thickness(0, 3, 0, 0),
        TextWrapping = TextWrapping.Wrap,
        Text = "近 30 天历史：点击「近 30 天历史」从 ESI 拉取最新成交统计。"
    };

    private readonly DataGrid _compareGrid = new()
    {
        IsReadOnly = true,
        AutoGenerateColumns = false,
        CanUserAddRows = false
    };
    private readonly DataGrid _hubGrid = new()
    {
        IsReadOnly = true,
        AutoGenerateColumns = false,
        CanUserAddRows = false,
        ToolTip = "吉他、艾玛、多迪谢、伦斯、赫克盘口明细"
    };
    private readonly TextBlock _footerText = new()
    {
        Margin = new Thickness(2, 6, 0, 0),
        Text = "价格对比：就绪"
    };

    private Dictionary<int, Dictionary<int, HubQuote>> _quoteCache = new();
    private readonly System.Windows.Threading.DispatcherTimer _expiry=new();
    private IReadOnlyList<ItemCatalogRow> _items=[];

    private int _quoteRequest;

    private sealed record ItemCompareRow(
        int TypeId,
        string Name,
        double AdjustedPrice,
        double AveragePrice,
        double JitaSell,
        double JitaBuy,
        double AmarrSell,
        double AmarrBuy,
        double DodixieSell,
        double DodixieBuy,
        double RensSell,
        double RensBuy,
        double HekSell,
        double HekBuy,
        string BestSellHub,
        double BestSellPrice,
        long PriceStamp,
        string BestBuyHub,
        double BestBuyPrice,
        double CrossSpread,
        double CrossSpreadPercent)
    {
        public string AdjustedText => FormatPrice(AdjustedPrice);
        public string AverageText => FormatPrice(AveragePrice);
        public string JitaText => FormatSellBuy(JitaSell, JitaBuy);
        public string AmarrText => FormatSellBuy(AmarrSell, AmarrBuy);
        public string DodixieText => FormatSellBuy(DodixieSell, DodixieBuy);
        public string RensText => FormatSellBuy(RensSell, RensBuy);
        public string HekText => FormatSellBuy(HekSell, HekBuy);
        public string BestSellText => BestSellPrice > 0 ? $"{BestSellHub} {FormatPrice(BestSellPrice)}" : "—";
        public string BestBuyText => BestBuyPrice > 0 ? $"{BestBuyHub} {FormatPrice(BestBuyPrice)}" : "—";
        public string SpreadText => CrossSpread != 0 ? CrossSpread.ToString("N2", CultureInfo.InvariantCulture) : "—";
        public string SpreadPctText => CrossSpreadPercent != 0 ? $"{CrossSpreadPercent.ToString("F1", CultureInfo.InvariantCulture)}%" : "—";
    }

    private sealed record HubDetailRow(
        int RegionId,
        string HubName,
        double BestSell,
        long SellVolume,
        double BestBuy,
        long BuyVolume,
        double Spread,
        double SpreadPercent,
        double VsAveragePercent,
        string Tag)
    {
        public string BestSellText => FormatPrice(BestSell);
        public string SellVolText => SellVolume > 0 ? SellVolume.ToString("N0", CultureInfo.InvariantCulture) : "—";
        public string BestBuyText => FormatPrice(BestBuy);
        public string BuyVolText => BuyVolume > 0 ? BuyVolume.ToString("N0", CultureInfo.InvariantCulture) : "—";
        public string SpreadText => Spread > 0 ? Spread.ToString("N2", CultureInfo.InvariantCulture) : "—";
        public string SpreadPctText => SpreadPercent > 0 ? $"{SpreadPercent.ToString("F1", CultureInfo.InvariantCulture)}%" : "—";
        public string VsAvgText => double.IsFinite(VsAveragePercent) && BestSell > 0
            ? $"{(VsAveragePercent >= 0 ? "+" : "")}{VsAveragePercent.ToString("F1", CultureInfo.InvariantCulture)}%"
            : "—";
    }

    public PriceCompareView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        _host = host;

        _btnQuery.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButtonStyle");
        _hintText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _summaryDetail.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _historySummary.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _footerText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        BusinessWorkspace.BindSearch(this, _queryBox);
        _queryBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) _ = QueryOrderbookAsync();
        };
        _btnQuery.Click += async (_, _) => await QueryOrderbookAsync();
        _btnHistory.Click += async (_, _) => await QueryHistoryAsync();
        _btnRefreshPrices.Click += async (_, _) => await RefreshGlobalPricesAsync();
        _btnCompareList.Click += async (_, _) => await CompareCurrentListAsync();

        var layout = new Grid { Margin = new Thickness(4) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 顶栏
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 摘要条
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 总表
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 底栏

        // Row 0: 工具栏（对齐 main.py L739-753）
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        bar.Children.Add(Lbl("物品名称 "));
        _queryBox.Margin = new Thickness(0, 0, 6, 0);
        bar.Children.Add(_queryBox);
        bar.Children.Add(_btnQuery);
        bar.Children.Add(_btnHistory);
        bar.Children.Add(_btnRefreshPrices);
        bar.Children.Add(_btnCompareList);
        bar.Children.Add(_hintText);
        Grid.SetRow(bar, 0);
        layout.Children.Add(bar);

        // Row 1: 选中物品跨站差价与全服均价摘要
        var summaryCard = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 0, 6)
        };
        summaryCard.SetResourceReference(Border.BackgroundProperty, "PanelBgBrush");
        summaryCard.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");
        var summaryStack = new StackPanel();
        summaryStack.Children.Add(_summaryTitle);
        summaryStack.Children.Add(_summaryDetail);
        summaryStack.Children.Add(_historySummary);
        summaryCard.Child = summaryStack;
        Grid.SetRow(summaryCard, 1);
        layout.Children.Add(summaryCard);

        // Row 2: 物品跨站对比总表
        var rightStyle = BuildRightAlignStyle();
        AddColumn(_compareGrid, "物品", nameof(ItemCompareRow.Name), 170, nameof(ItemCompareRow.Name), null);
        AddColumn(_compareGrid, "调整价", nameof(ItemCompareRow.AdjustedText), 92, nameof(ItemCompareRow.AdjustedPrice), rightStyle);
        AddColumn(_compareGrid, "平均价", nameof(ItemCompareRow.AverageText), 92, nameof(ItemCompareRow.AveragePrice), rightStyle);
        AddColumn(_compareGrid, "吉他 卖/买", nameof(ItemCompareRow.JitaText), 130, nameof(ItemCompareRow.JitaSell), rightStyle);
        AddColumn(_compareGrid, "艾玛 卖/买", nameof(ItemCompareRow.AmarrText), 130, nameof(ItemCompareRow.AmarrSell), rightStyle);
        AddColumn(_compareGrid, "多迪谢 卖/买", nameof(ItemCompareRow.DodixieText), 130, nameof(ItemCompareRow.DodixieSell), rightStyle);
        AddColumn(_compareGrid, "伦斯 卖/买", nameof(ItemCompareRow.RensText), 130, nameof(ItemCompareRow.RensSell), rightStyle);
        AddColumn(_compareGrid, "赫克 卖/买", nameof(ItemCompareRow.HekText), 130, nameof(ItemCompareRow.HekSell), rightStyle);
        AddColumn(_compareGrid, "最低卖站", nameof(ItemCompareRow.BestSellText), 115, nameof(ItemCompareRow.BestSellPrice), rightStyle);
        AddColumn(_compareGrid, "最高买站", nameof(ItemCompareRow.BestBuyText), 115, nameof(ItemCompareRow.BestBuyPrice), rightStyle);
        AddColumn(_compareGrid, "跨站价差", nameof(ItemCompareRow.SpreadText), 92, nameof(ItemCompareRow.CrossSpread), rightStyle);
        AddColumn(_compareGrid, "价差%", nameof(ItemCompareRow.SpreadPctText), 72, nameof(ItemCompareRow.CrossSpreadPercent), rightStyle);
        _compareGrid.SelectionChanged += (_, _) => UpdateSelectedHubDetails();



        // Row 3: 五大贸易中心明细表（吉他 / 艾玛 / 多迪谢 / 伦斯 / 赫克）

        AddColumn(_hubGrid, "贸易中心", nameof(HubDetailRow.HubName), 185, nameof(HubDetailRow.RegionId), null);
        AddColumn(_hubGrid, "最低卖单", nameof(HubDetailRow.BestSellText), 120, nameof(HubDetailRow.BestSell), rightStyle);
        AddColumn(_hubGrid, "卖单总量", nameof(HubDetailRow.SellVolText), 100, nameof(HubDetailRow.SellVolume), rightStyle);
        AddColumn(_hubGrid, "最高买单", nameof(HubDetailRow.BestBuyText), 120, nameof(HubDetailRow.BestBuy), rightStyle);
        AddColumn(_hubGrid, "买单总量", nameof(HubDetailRow.BuyVolText), 100, nameof(HubDetailRow.BuyVolume), rightStyle);
        AddColumn(_hubGrid, "本站价差", nameof(HubDetailRow.SpreadText), 110, nameof(HubDetailRow.Spread), rightStyle);
        AddColumn(_hubGrid, "价差%", nameof(HubDetailRow.SpreadPctText), 82, nameof(HubDetailRow.SpreadPercent), rightStyle);
        AddColumn(_hubGrid, "相对均价", nameof(HubDetailRow.VsAvgText), 90, nameof(HubDetailRow.VsAveragePercent), rightStyle);
        AddColumn(_hubGrid, "时效与来源", nameof(HubDetailRow.Tag), 330, nameof(HubDetailRow.Tag), null);
        BusinessWorkspace.FitColumns(_compareGrid);
        BusinessWorkspace.FitColumns(_hubGrid);
        var results = new ResultPair("价格总表", _compareGrid, "五大贸易中心盘口", _hubGrid);
        Grid.SetRow(results, 2);
        layout.Children.Add(results);

        Grid.SetRow(_footerText, 3);
        layout.Children.Add(_footerText);

        BusinessWorkspace.Band(layout, bar);
        Content = layout;
        _expiry.Tick+=(_,_)=>BindCompareRows(_items,_quoteCache);
        Unloaded+=(_,_)=>_expiry.Stop();
        Loaded+=(_,_)=>{if(_items.Count>0 && !_expiry.IsEnabled)BindCompareRows(_items,_quoteCache);};
    }

    public void RefreshData()=>_ = QueryOrderbookAsync();

    private async Task QueryOrderbookAsync()
    {
        var token = _queryBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            await CompareCurrentListAsync();
            return;
        }

        var request=++_quoteRequest;
        _historyRequest++;
        _hintText.Text = $"正在查询「{token}」的五站盘口…";
        try
        {
            var (items, quotes) = await Task.Run(() =>
            {
                var exact = _services.Db.FindItemByExactNameOrId(token);
                IReadOnlyList<ItemCatalogRow> matched = exact is not null
                    ? [exact]
                    : _services.Db.SearchItems(token, 50);
                var q = _services.Db.LoadHubQuotes(matched.Select(m => m.TypeId).ToList(),OrderedHubRegions);
                return (matched, q);
            });

            if(request!=_quoteRequest)return;
            if (items.Count == 0)
            {
                _hintText.Text = "没找到这个物品（请确认已导入 SDE 或尝试中文/英文名称、Type ID）";
                BindCompareRows([],new());
                return;
            }

            BindCompareRows(items, quotes);
            var first = items[0];
            _hintText.Text = items.Count == 1
                ? $"已查询 {first.DisplayName}（{first.TypeId}）五站本地盘口"
                : $"模糊匹配到 {items.Count} 个物品，已加载五站本地盘口";
            _footerText.Text = $"{items.Count} 个物品 · 仅有效盘口参与比价，过期值请看站点明细";
        }
        catch (Exception ex)
        {
            if(request!=_quoteRequest)return;
            _hintText.Text = $"查询失败：{ex.Message}";
        }
    }

    private async Task CompareCurrentListAsync()
    {
        var token = _queryBox.Text.Trim();
        var request=++_quoteRequest;
        _historyRequest++;
        _hintText.Text = "正在对比列表（最多 200 项）…";

        try
        {
            var (items, quotes) = await Task.Run(() =>
            {
                var matched = _services.Db.SearchItems(token, 200);
                var q = _services.Db.LoadHubQuotes(matched.Select(m => m.TypeId).ToList(),OrderedHubRegions);
                return (matched, q);
            });

            if(request!=_quoteRequest)return;
            if (items.Count == 0)
            {
                BindCompareRows([],new());
                _hintText.Text = "本地 SDE 中没有匹配的物品，请先在「设置」导入 SDE。";
                return;
            }

            BindCompareRows(items, quotes);
            _hintText.Text = $"已对比 {items.Count} 个物品（本地五站盘口 + 全服均价）";
            _footerText.Text = $"{items.Count} 个物品 · 仅有效盘口参与比价，过期值请看站点明细";
        }
        catch (Exception ex)
        {
            if(request!=_quoteRequest)return;
            _hintText.Text = $"对比失败：{ex.Message}";
        }
    }

    private async Task RefreshGlobalPricesAsync()
    {
        await _host.RunReadAsync("刷新全服物价", async (progress, ct) =>
        {
            progress.Report(("正在从 ESI 拉取全服参考价 /markets/prices/ …", 30));
            var count = await Task.Run(() => _services.MarketSync.SyncGlobalPricesAsync(ct), ct);
            progress.Report(($"全服参考价已刷新：{count:N0} 条", 100));
        }, resourceKey: "global-prices");
        await QueryOrderbookAsync();
    }

    private int _historyRequest;
    private async Task QueryHistoryAsync()
    {
        var request = ++_historyRequest;
        var target = ResolveSelectedOrQueriedItem();
        if (target is null)
        {
            _hintText.Text = "没找到这个物品（请先输入有效物品名或在表格中选中一行）";
            return;
        }

        var regionId = MarketSyncService.HistoryRegion(_services.Config.DefaultOriginRegion,target.TypeId);
        var hubName = regionId==19000001?"伊甸币全球市场":AppConfig.Hubs.TryGetValue(regionId, out var h) ? h.ShortName : $"星域 {regionId}";
        _hintText.Text = $"正在拉取 {target.DisplayName} 的近 30 天历史…";

        await _host.RunReadAsync($"近 30 天历史：{target.DisplayName}", async (progress, ct) =>
        {
            progress.Report(($"正在从 ESI 拉取 {hubName} 历史成交…", 35));
            var rows = await Task.Run(() => _services.MarketSync.SyncHistoryAsync(regionId, target.TypeId, ct), ct);
            progress.Report(($"历史成交拉取完成：{rows.Count} 天", 100));

            if (request != _historyRequest || ResolveSelectedOrQueriedItem()?.TypeId != target.TypeId) return;
            if(regionId!=MarketSyncService.HistoryRegion(_services.Config.DefaultOriginRegion,target.TypeId))return;
            var summaries = TradeEngine.SummarizeHistory(rows);
            var sum30 = summaries.FirstOrDefault(s => s.Days == 30);

            var avgText = sum30 is not null && sum30.WeightedAveragePrice > 0
                ? sum30.WeightedAveragePrice.ToString("N2", CultureInfo.InvariantCulture)
                : "—";
            var dailyText = sum30 is not null
                ? ProductAnalysisService.FormatCompact(sum30.DailyAverageVolume)
                : "—";

            var msg = $"{target.DisplayName}（{target.TypeId}）{hubName} 近 30 天：{sum30?.RecordedDays??0} 天有记录 · 30 天加权均价 {avgText} ISK · 完整 UTC 日均 {sum30?.TotalVolume/30.0:N1} · 记录日均 {dailyText}";
            _hintText.Text = msg;
            _historySummary.Text = $"近 30 天历史：{msg}";
        }, resourceKey: $"history:{regionId}:{target.TypeId}");
    }

    private ItemCatalogRow? ResolveSelectedOrQueriedItem()
    {
        if (_compareGrid.SelectedItem is ItemCompareRow selected)
        {
            return _services.Db.FindItemByExactNameOrId(selected.TypeId.ToString(CultureInfo.InvariantCulture));
        }

        var token = _queryBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(token)) return null;
        return _services.Db.FindItemByExactNameOrId(token)
            ?? _services.Db.SearchItems(token, 1).FirstOrDefault();
    }

    private void BindCompareRows(IReadOnlyList<ItemCatalogRow> items, Dictionary<int, Dictionary<int, HubQuote>> quotes)
    {
        _expiry.Stop();
        var selected=(_compareGrid.SelectedItem as ItemCompareRow)?.TypeId;
        _items=items;
        _quoteCache=quotes;
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var next=quotes.Values.SelectMany(m=>m).Select(q=>q.Value.Stamp+MarketFreshness.CurrentSeconds(q.Key)+1)
            .Where(t=>t>now).DefaultIfEmpty().Min();
        if(IsLoaded && next>now)
        {
            _expiry.Interval=TimeSpan.FromSeconds(Math.Min(1801,next-now));
            _expiry.Start();
        }
        var rows = new List<ItemCompareRow>(items.Count);
        foreach (var item in items)
        {
            quotes.TryGetValue(item.TypeId, out var hubMap);
            HubQuote Get(int reg) => hubMap is not null && hubMap.TryGetValue(reg, out var q) && MarketFreshness.Hub(reg,q.Stamp,now)==QuoteState.Current ? q : default;

            var jita = Get(JitaRegion);
            var amarr = Get(AmarrRegion);
            var dodixie = Get(DodixieRegion);
            var rens = Get(RensRegion);
            var hek = Get(HekRegion);

            string bestSellHub = "—";
            double bestSellPrice = 0;
            string bestBuyHub = "—";
            double bestBuyPrice = 0;

            foreach (var reg in OrderedHubRegions)
            {
                var q = Get(reg);
                var shortName = AppConfig.Hubs[reg].ShortName;
                if (q.Sell > 0 && (bestSellPrice <= 0 || q.Sell < bestSellPrice))
                {
                    bestSellPrice = q.Sell;
                    bestSellHub = shortName;
                }
                if (q.Buy > 0 && q.Buy > bestBuyPrice)
                {
                    bestBuyPrice = q.Buy;
                    bestBuyHub = shortName;
                }
            }

            // 跨站价差：最优买站买一 - 最优卖站卖一（正值代表跨站即时倒卖有价差）
            double crossSpread = (bestBuyPrice > 0 && bestSellPrice > 0) ? bestBuyPrice - bestSellPrice : 0;
            double crossSpreadPct = (bestSellPrice > 0 && crossSpread != 0) ? crossSpread / bestSellPrice * 100.0 : 0;

            rows.Add(new ItemCompareRow(
                item.TypeId,
                item.DisplayName,
                item.AdjustedPrice ?? 0,
                item.AveragePrice ?? 0,
                jita.Sell, jita.Buy,
                amarr.Sell, amarr.Buy,
                dodixie.Sell, dodixie.Buy,
                rens.Sell, rens.Buy,
                hek.Sell, hek.Buy,
                bestSellHub, bestSellPrice,item.PriceStamp,
                bestBuyHub, bestBuyPrice,
                crossSpread, crossSpreadPct));
        }

        _compareGrid.ItemsSource = rows;
        if (rows.Count > 0)
        {
            _compareGrid.SelectedIndex=Math.Max(0,rows.FindIndex(x=>x.TypeId==selected));
        }
        else
        {
            _hubGrid.ItemsSource = null;
            _summaryTitle.Text=_summaryDetail.Text=_historySummary.Text=_footerText.Text="";
        }
    }

    private void UpdateSelectedHubDetails()
    {
        if (_compareGrid.SelectedItem is not ItemCompareRow row) return;

        _quoteCache.TryGetValue(row.TypeId, out var hubMap);
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var global=MarketFreshness.Daily(row.PriceStamp,now);
        var avgRef=global==QuoteState.Current ? row.AveragePrice : 0;

        var hubRows = new List<HubDetailRow>(OrderedHubRegions.Length);
        foreach (var reg in OrderedHubRegions)
        {
            var hub = AppConfig.Hubs[reg];
            var q = hubMap is not null && hubMap.TryGetValue(reg, out var found) ? found : default;
            var spread = (q.Sell > 0 && q.Buy > 0) ? q.Sell - q.Buy : 0;
            var spreadPct = (q.Buy > 0 && spread > 0) ? spread / q.Buy * 100.0 : 0;
            var vsAvg = (avgRef > 0 && q.Sell > 0) ? (q.Sell - avgRef) / avgRef * 100.0 : double.NaN;

            var state=MarketFreshness.Hub(reg,q.Stamp,now);
            var tags = new List<string>{MarketFreshness.Label(state,q.Stamp)};
            if (state==QuoteState.Current && q.Sell > 0 && row.BestSellPrice > 0 && Math.Abs(q.Sell - row.BestSellPrice) < 1e-6)
                tags.Add("最低卖价");
            if (state==QuoteState.Current && q.Buy > 0 && row.BestBuyPrice > 0 && Math.Abs(q.Buy - row.BestBuyPrice) < 1e-6)
                tags.Add("最高买价");
            if (q.Sell <= 0 && q.Buy <= 0)
                tags.Add("无本地盘口");

            hubRows.Add(new HubDetailRow(
                reg,
                hub.Name,
                q.Sell,
                q.SellVolume,
                q.Buy,
                q.BuyVolume,
                spread,
                spreadPct,
                vsAvg,
                string.Join(" / ",tags)+$" · {reg}/{hub.StationId}"));
        }

        _hubGrid.ItemsSource = hubRows;

        _summaryTitle.Text = $"{row.Name}（Type ID: {row.TypeId}）";
        var spreadInfo = (row.BestSellPrice > 0 && row.BestBuyPrice > 0)
            ? $"最低卖站 {row.BestSellHub} ({FormatPrice(row.BestSellPrice)}) → 最高买站 {row.BestBuyHub} ({FormatPrice(row.BestBuyPrice)}) · 跨站差价 {row.SpreadText} ISK ({row.SpreadPctText})"
            : "有效期内的五站买卖单不足（请到「市场交易 → 跨星域即时成交 / 挂单估算」同步各贸易中心盘口）";
        _summaryDetail.Text = $"全服 {MarketFreshness.Label(global,row.PriceStamp)} · 调整价：{row.AdjustedText} ISK   |   全服平均价：{row.AverageText} ISK   |   {spreadInfo}";

        if(row.TypeId==44992)
        {
            var book=_services.Db.PlexBook();
            _hubGrid.ItemsSource=null;
            _summaryDetail.Text=$"伊甸币全球专用市场 · {MarketFreshness.Label(MarketFreshness.Hub(JitaRegion,book.Time,now),book.Time)} · 卖一 {FormatPrice(book.Sell??0)} · 买一 {FormatPrice(book.Buy??0)}";
        }
        // 显示本地缓存的近 30 天历史（如果有）
        var defaultReg = MarketSyncService.HistoryRegion(_services.Config.DefaultOriginRegion,row.TypeId);
        var cachedHistory = _services.Db.GetTypeHistory(defaultReg,row.TypeId,out var fetched,out var current);
        if (cachedHistory.Count > 0)
        {
            var hubName = defaultReg==19000001?"伊甸币全球市场":AppConfig.Hubs.TryGetValue(defaultReg, out var h) ? h.ShortName : $"星域 {defaultReg}";
            var state=MarketFreshness.Daily(fetched,now);
            if(!current && state==QuoteState.Current)state=QuoteState.Reference;
            var sum30 = TradeEngine.SummarizeHistory(cachedHistory).FirstOrDefault(s => s.Days == 30);
            var avgStr = sum30 is {WeightedAveragePrice:>0} ? sum30.WeightedAveragePrice.ToString("N2", CultureInfo.InvariantCulture) : "—";
            var volStr = sum30 is not null ? ProductAnalysisService.FormatCompact(sum30.DailyAverageVolume) : "—";
            _historySummary.Text = $"历史（{hubName}）· {MarketFreshness.Label(state,fetched)} · 近30天有 {sum30?.RecordedDays??0} 天记录 · 30 天加权均价 {avgStr} ISK · 完整 UTC 日均 {sum30?.TotalVolume/30.0:N1} · 记录日均 {volStr}";
        }
        else
        {
            _historySummary.Text = current ? "已核对，暂无成交记录" : "本地暂无有效历史，可点击「近 30 天历史」从 ESI 拉取。";
        }
    }

    private static void AddColumn(DataGrid grid, string header, string bindingPath, double width, string sortMember, Style? elementStyle)
    {
        var col = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(bindingPath),
            Width = width,
            SortMemberPath = sortMember
        };
        if (elementStyle is not null) col.ElementStyle = elementStyle;
        grid.Columns.Add(col);
    }

    private static Style BuildRightAlignStyle()
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(4, 0, 6, 0)));
        return style;
    }

    private static string FormatPrice(double value) =>
        value > 0 ? value.ToString("N2", CultureInfo.InvariantCulture) : "—";

    private static string FormatSellBuy(double sell, double buy)
    {
        if (sell <= 0 && buy <= 0) return "—";
        var s = sell > 0 ? ProductAnalysisService.FormatCompact(sell) : "—";
        var b = buy > 0 ? ProductAnalysisService.FormatCompact(buy) : "—";
        return $"{s} / {b}";
    }

    private static TextBlock Lbl(string text) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center };
}
