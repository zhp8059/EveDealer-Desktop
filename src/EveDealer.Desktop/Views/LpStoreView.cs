using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.ComponentModel;
using System.Net;
using System.Net.Http;
using EveDealer.Core.Configuration;
using EveDealer.Core.Networking;
using EveDealer.Core.Models;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

public sealed partial class LpStoreView : UserControl
{
    private readonly DesktopServices _services;
    private readonly IHostNavigator _host;

    // 状态
    private LpSettings _settings = new();
    private bool _suppressEvents;
    private readonly HashSet<int> _refreshing=[];
    private int? _currentCorpId;
    private int? _selectedOfferId;
    private List<LpCorpGridRow> _corporations = [];
    private readonly Dictionary<int, DateTime> _refreshedAt = new();
    private List<LpOfferRow> _offers = [];
    private List<LpOfferComputedRow> _computedRows = [];
    private List<LpOfferComputedRow> _visibleRows = [];

    private static readonly PriceModeOption[] PriceModeOptions =
    [
        new("sell", "卖单"),
        new("buy", "买单"),
        new("average", "平均价"),
        new("adjusted", "调整价")
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public LpStoreView(DesktopServices services, IHostNavigator host)
    {
        _services = services;
        FetchHistoryAsync=services.MarketSync.SyncHistoryAsync;
        _host = host;

        _settings = LoadSettings();
        InitializeComponent();
        _outputModeCombo.ItemsSource=_requiredModeCombo.ItemsSource=PriceModeOptions;
        ApplySettingsToControls();
        UpdatePriceRegionLabel();
        WireEvents();
    }

    public void RefreshData()
    {
        UpdatePriceRegionLabel();
        LoadNpcData();
        if (!_currentCorpId.HasValue && _corpGrid.Items.Count>0)
        {
            using var db=OpenRead(_services);
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT corporation_id FROM lp_offers ORDER BY rowid DESC LIMIT 1";
            if(cmd.ExecuteScalar() is long id && _corpGrid.Items.OfType<LpCorpGridRow>().FirstOrDefault(c=>c.CorporationId==id) is {} cached)
            {
                _corpGrid.SelectedItem=cached;
                return;
            }
        }
        if (_currentCorpId.HasValue)
        {
            _offers = _services.ExtendedStore.ListLpOffers(_currentCorpId.Value).ToList();
            UpdateOfferStateLabel(_currentCorpId.Value, _offers.Count);
            ComputeOffers();
        }
    }

    private string _category="全部";
    private int _page, _revision;
    private string _sortKey=nameof(LpOfferComputedRow.RatioSortKey);
    private bool _descending=true;
    private int Size=>PageSize.SelectedIndex switch {1=>100,2=>200,_=>50};

    private void WireEvents()
    {
        _offerLayout.ItemsSource=new[]{"收益概览","成本明细","全部列"};
        _offerLayout.SelectionChanged+=(_,_)=>{
            if(_offerLayout.SelectedIndex==0)
                BusinessWorkspace.ShowColumns(_offerGrid,"物品","所需物品","LP","ISK","成本","收入","利润","日均成交","ISK/LP");
            else if(_offerLayout.SelectedIndex==1)
                BusinessWorkspace.ShowColumns(_offerGrid,"物品","所需物品","LP","ISK","需求成本","制造成本","成本","AK");
            else BusinessWorkspace.ShowColumns(_offerGrid);
        };
        _offerLayout.SelectedIndex=0;
        PageSize.ItemsSource=new[]{"50 / 页","100 / 页","200 / 页"};
        PageSize.SelectedIndex=0;
        PageSize.SelectionChanged+=(_,_)=>{_page=0;RenderOffers();};
        Prev.Click+=(_,_)=>{_page--;RenderOffers();};
        Next.Click+=(_,_)=>{_page++;RenderOffers();};
        _offerGrid.Sorting+=(_,e)=>{
            e.Handled=true;
            _descending=_sortKey!=e.Column.SortMemberPath || !_descending;
            _sortKey=e.Column.SortMemberPath;
            ApplyFilters();
        };
        More.Click+=(_,_)=>{
            Settings.Visibility=Settings.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible;
            More.Content=Settings.Visibility==Visibility.Visible?"收起设置":"更多设置";
        };
        _offerGrid.AddHandler(Mouse.MouseUpEvent,new MouseButtonEventHandler((_,e)=>{
            if(e.ChangedButton!=MouseButton.Left || e.OriginalSource is not DependencyObject hit)return;
            if(ItemsControl.ContainerFromElement(_offerGrid,hit) is not DataGridRow row)return;
            _offerGrid.SelectedItem=row.Item;
            OpenDetail();
        }),true);
        _offerGrid.PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Enter){e.Handled=true;OpenDetail();}};
        _offerGrid.SelectionChanged+=(_,_)=>{
            if(!_suppressEvents && _offerGrid.SelectedItem is LpOfferComputedRow row)_selectedOfferId=row.OfferId;
        };
        Dismiss.Click+=(_,_)=>CloseDetail();
        Scrim.MouseLeftButtonDown+=(_,e)=>{e.Handled=true;CloseDetail();};
        PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape && Drawer.IsVisible){e.Handled=true;CloseDetail();}};
        _recalcBtn.Click+=(_,_)=>Recalculate();
        _helpBtn.Click+=(_,_)=>ShowHelp();
        _copyReqBtn.Click+=(_,_)=>CopyRequirements();
        _factionCombo.SelectionChanged+=(_,_)=>{
            if(_suppressEvents)return;
            if(_corpSearchBox.Text.Length>0)_corpSearchBox.Clear();
            else LoadCorps();
        };
        _corpSearchBox.TextChanged+=(_,_)=>{if(!_suppressEvents)LoadCorps();};
        _corpGrid.SelectionChanged+=(_,_)=>{if(!_suppressEvents)OnCorpSelected();};
        _corpGrid.DropDownOpened+=(_,_)=>PreviewRates();
        _refreshStoreBtn.Click+=async (_,_)=>await RefreshStoreAsync();
        IsVisibleChanged+=(_,_)=>ScheduleHistory();
        Unloaded+=(_,_)=>_history?.Cancel();
        _lpCapCheck.Click+=(_,_)=>ApplyFilters();
        _lpCapBox.TextChanged+=(_,_)=>{if(_lpCapCheck.IsChecked==true)ApplyFilters();};
        _offerSearchBox.TextChanged+=(_,_)=>ApplyFilters();
        foreach(var (button,box,mode) in new[]{(SellToBuy,_outputModeCombo,"buy"),(SellToSell,_outputModeCombo,"sell"),
            (CostBuy,_requiredModeCombo,"buy"),(CostSell,_requiredModeCombo,"sell")})
            button.Click+=(_,_)=>{box.SelectedItem=FindModeOption(mode,mode);Recalculate();};
        SyncModes();
    }

    private void SyncModes()
    {
        SellToBuy.IsChecked=_settings.OutputPriceMode=="buy";
        SellToSell.IsChecked=_settings.OutputPriceMode=="sell";
        CostBuy.IsChecked=_settings.RequiredPriceMode=="buy";
        CostSell.IsChecked=_settings.RequiredPriceMode=="sell";
    }

    private void ItemChanged(object sender,DependencyPropertyChangedEventArgs e)=>SetIcon((Image)sender,e.NewValue);
    private void ItemIcon(object sender,RoutedEventArgs e)=>SetIcon((Image)sender,((Image)sender).DataContext);
    private void SetIcon(Image image,object? row)
    {
        var id=row switch {LpOfferComputedRow offer=>offer.TypeId,LpDetailLine line=>line.TypeId,Detail item=>item.TypeId,_=>0};
        image.Source=id>0?_services.GetIconImage(id):null;
    }
    private void CorpChanged(object sender,DependencyPropertyChangedEventArgs e)=>SetLogo((Image)sender,e.NewValue);
    private void CorpLogo(object sender,RoutedEventArgs e)=>SetLogo((Image)sender,((Image)sender).DataContext);
    private async void SetLogo(Image image,object? row)
    {
        image.Source=null;
        if(!image.IsLoaded || row is not LpCorpGridRow corp)return;
        try
        {
            var logo=await CombatEmblems.Shared.Load(new(corp.CorporationId),!PublicIntel.Testing && !_services.Config.OfflineImages && _host!=null);
            if(image.DataContext==row && image.IsLoaded)image.Source=logo;
        }
        catch(Exception ex) when(ex is not OutOfMemoryException and not AccessViolationException)
        {
            System.Diagnostics.Debug.WriteLine($"军团徽标加载失败 {ex.GetType().Name}");
        }
    }

    private CancellationTokenSource? _history;
    // Cache explicit ESI rejections only for this view, without overwriting market history with a zero.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int,byte> _notTradable=new();
    internal Func<int,int,CancellationToken,Task> FetchHistoryAsync {get;init;}

    private bool ApplyMarketExclusions(IEnumerable<LpOfferComputedRow> rows)
    {
        if(_notTradable.IsEmpty)return false;
        bool changed=false;
        foreach(var row in rows)
            if(!row.NonMarket && _notTradable.ContainsKey(row.TradedId))
            {
                row.UpdateDaily(null,nonMarket:true);
                changed=true;
            }
        return changed;
    }

    private async void ScheduleHistory()
    {
        _history?.Cancel();
        HistoryStatus.Text="成交自动更新";
        if(!IsVisible || _host==null || PublicIntel.Testing || _currentCorpId is not int corp || _offerGrid.Items.Count==0)return;
        using var page=new CancellationTokenSource();
        _history=page;
        var token=page.Token;
        var region=GetPriceRegionId();
        try
        {
            await Task.Delay(450,token);
            var rows=_offerGrid.Items.OfType<LpOfferComputedRow>().ToArray();
            // A previous page may have been cancelled after ESI rejected a type but before the UI refreshed.
            var changed=ApplyMarketExclusions(_computedRows);
            var types=rows.Where(r=>!r.NonMarket && r.TradedId>0).Select(r=>r.TradedId).Distinct().ToArray();
            string Summary(string status)
            {
                var skipped=rows.Where(r=>r.NonMarket).Select(r=>r.TradedId).Distinct().Count();
                return skipped==0?status:$"{status} · 跳过 {skipped} 项";
            }
            void DisplayChanges()
            {
                if(!changed)return;
                ShowBest();
                if(_sortKey==nameof(LpOfferComputedRow.Daily) && !Drawer.IsVisible)
                    ApplyFilters(resetPage:false,refreshHistory:false);
            }
            void ApplyVolumes(HashSet<int> ids,Dictionary<int,double> volume)
            {
                foreach(var row in _computedRows)
                {
                    if(row.NonMarket || !ids.Contains(row.TradedId))continue;
                    double? value=volume.TryGetValue(row.TradedId,out var daily)?daily:null;
                    if(row.Daily==value)continue;
                    row.UpdateDaily(value);
                    changed=true;
                }
            }
            if(types.Length==0){DisplayChanges();HistoryStatus.Text=Summary("无可查询成交");return;}
            var (pending,cached,volumes)=await Task.Run(()=>{
                using var db=OpenRead(_services);
                using var cmd=db.CreateCommand();
                var ids=BuildInParams(cmd,types);
                cmd.CommandText=$"SELECT type_id FROM market_history_sync WHERE region_id=$region AND expires>$now AND type_id IN ({ids})";
                cmd.Parameters.AddWithValue("$region",region);
                cmd.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                var valid=new HashSet<int>();
                using(var reader=cmd.ExecuteReader())
                    while(reader.Read())valid.Add(reader.GetInt32(0));
                // A cancelled batch may already have committed some of its results.
                return (types.Except(valid).ToHashSet(),valid,LoadVolume(db,region,valid));
            },token);
            token.ThrowIfCancellationRequested();
            if(cached.Count>0)ApplyVolumes(cached,volumes);
            if(pending.Count==0){DisplayChanges();HistoryStatus.Text=Summary("成交已缓存");return;}
            if(changed)ShowBest();

            HistoryStatus.Text=$"自动更新成交 · {pending.Count} 项";
            int done=0,failed=0,rejected=0;
            await _host.RunReadAsync("忠诚点商店 · 自动更新成交",async (progress,ct)=>{
                using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,ct);
                await Parallel.ForEachAsync(pending,new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=linked.Token},async (id,cancel)=>{
                    try{await FetchHistoryAsync(region,id,cancel);}
                    catch(EsiHttpException ex) when(ex.StatusCode==HttpStatusCode.BadRequest &&
                        ex.ResponseBody.Contains("Type not tradable on market",StringComparison.OrdinalIgnoreCase))
                    {
                        _notTradable.TryAdd(id,0);
                        Interlocked.Increment(ref rejected);
                    }
                    catch(Exception ex) when(ex is HttpRequestException or InvalidDataException or JsonException or
                        EsiHttpException {StatusCode:HttpStatusCode.BadRequest or HttpStatusCode.NotFound} ||
                        ex is OperationCanceledException && !cancel.IsCancellationRequested)
                    { Interlocked.Increment(ref failed); }
                    var count=Interlocked.Increment(ref done);
                    progress.Report(($"更新成交 {count} / {pending.Count}",100d*count/pending.Count));
                });
            },resourceKey:$"lp-history:{corp}");
            token.ThrowIfCancellationRequested();
            if(rejected>0)changed|=ApplyMarketExclusions(_computedRows);
            if(done>failed+rejected)
            {
                var volume=await Task.Run(()=>{
                    using var db=OpenRead(_services);
                    return LoadVolume(db,region,pending);
                },token);
                token.ThrowIfCancellationRequested();
                ApplyVolumes(pending,volume);
            }
            DisplayChanges();
            var incomplete=pending.Count-done+failed;
            HistoryStatus.Text=Summary(incomplete>0?$"成交未更新 {incomplete} 项":done==rejected?"无可查询成交":"成交已更新");
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception ex) when(ex is not OutOfMemoryException and not AccessViolationException)
        {
            System.Diagnostics.Debug.WriteLine($"成交自动更新失败 {ex.GetType().Name}");
            if(!token.IsCancellationRequested)HistoryStatus.Text="成交未更新 · 保留缓存";
        }
        finally { if(_history==page)_history=null; }
    }

    // Only rank cached stores. Opening the selector must not download every NPC corporation.
    private async void PreviewRates()
    {
        int revision=_revision,region=GetPriceRegionId();
        var settings=_settings;
        try
        {
            var cached=await Task.Run(()=>{
                using var db=OpenRead(_services);
                using var cmd=db.CreateCommand();
                cmd.CommandText="SELECT DISTINCT corporation_id FROM lp_offers";
                using var reader=cmd.ExecuteReader();
                var result=new HashSet<int>();
                while(reader.Read())result.Add(reader.GetInt32(0));
                return result;
            });
            foreach(var corp in _corpGrid.Items.OfType<LpCorpGridRow>().Where(x=>cached.Contains(x.CorporationId)).ToArray())
            {
                if(!_corpGrid.IsDropDownOpen || revision!=_revision)return;
                if(corp.Rate!="—")continue;
                var best=await Task.Run(()=>Top(EvaluateOffers(_services,_services.ExtendedStore.ListLpOffers(corp.CorporationId).ToList(),settings,region)));
                if(revision==_revision)corp.ShowRate(best?.ProfitPerLp);
            }
        }
        catch(Exception ex) when(ex is not OutOfMemoryException and not AccessViolationException){SetStatus("军团预估比率暂不可用");}
    }

    private LpOfferComputedRow? Top(List<LpOfferComputedRow> rows)
    {
        bool Eligible(LpOfferComputedRow r)=>!r.NonMarket && r.ProfitPerLp>0 && !_notTradable.ContainsKey(r.TradedId);
        return rows.FirstOrDefault(r=>Eligible(r) && r.Daily>=r.OutputCount)
            ?? rows.FirstOrDefault(r=>Eligible(r) && r.Daily==null);
    }

    private void ShowBest()
    {
        var top=Top(_computedRows);
        StoreCount.Text=$"{_computedRows.Count:N0} 项";
        BestTitle.Text=top is {Daily:null}?"参考 ISK/LP · 缺成交":"最高 ISK/LP";
        BestValue.Text=top?.ProfitPerLp?.ToString("N0")??"—";
        BestItem.Text=top?.Name??(_computedRows.Count==0?"":"暂无成交充足的正收益报价");
        if(_corpGrid.SelectedItem is LpCorpGridRow corp)corp.ShowRate(top?.ProfitPerLp);
    }

    private string SettingsFilePath => Path.Combine(_services.Config.DataDirectory, "lp-settings.json");

    private LpSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var loaded = JsonSerializer.Deserialize<LpSettings>(File.ReadAllText(SettingsFilePath), JsonOptions);
                if (loaded is not null)
                {
                    loaded.OutputPriceMode = NormalizeMode(loaded.OutputPriceMode, "buy");
                    loaded.RequiredPriceMode = NormalizeMode(loaded.RequiredPriceMode, "sell");
                    loaded.SalesTax = Math.Clamp(loaded.SalesTax, 0.0, 1.0);
                    loaded.BrokerFee = Math.Clamp(loaded.BrokerFee, 0.0, 1.0);
                    return loaded;
                }
            }
        }
        catch
        {
            // 忽略读取失败，使用原版默认设置
        }
        return new LpSettings();
    }

    private void SaveSettings(LpSettings settings)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(SettingsFilePath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(SettingsFilePath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
    }

    private void ApplySettingsToControls()
    {
        _suppressEvents = true;
        try
        {
            _outputModeCombo.SelectedItem = FindModeOption(_settings.OutputPriceMode, "buy");
            _requiredModeCombo.SelectedItem = FindModeOption(_settings.RequiredPriceMode, "sell");
            _salesTaxBox.Text = (_settings.SalesTax * 100.0).ToString("0.000", CultureInfo.InvariantCulture);
            _brokerFeeBox.Text = (_settings.BrokerFee * 100.0).ToString("0.000", CultureInfo.InvariantCulture);
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private bool TryReadSettingsFromControls(out LpSettings result, out string error)
    {
        result = new LpSettings();
        error = "";

        if (_outputModeCombo.SelectedItem is not PriceModeOption outOpt)
        {
            error = "获得商品价格口径无效。";
            return false;
        }
        if (_requiredModeCombo.SelectedItem is not PriceModeOption reqOpt)
        {
            error = "所需物品价格口径无效。";
            return false;
        }

        var salesRaw = (_salesTaxBox.Text ?? "").Replace(",", "").Trim();
        var brokerRaw = (_brokerFeeBox.Text ?? "").Replace(",", "").Trim();
        if (salesRaw.Length == 0) salesRaw = "0";
        if (brokerRaw.Length == 0) brokerRaw = "0";

        if (!double.TryParse(salesRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var salesPct) ||
            !double.TryParse(brokerRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var brokerPct))
        {
            error = "销售税和中介费必须是数字（百分数）。";
            return false;
        }

        if (!double.IsFinite(salesPct) || !double.IsFinite(brokerPct) || salesPct < 0 || salesPct > 100 || brokerPct < 0 || brokerPct > 100)
        {
            error = "销售税/中介费应在 0 到 100 之间。";
            return false;
        }

        result = new LpSettings
        {
            OutputPriceMode = outOpt.Mode,
            RequiredPriceMode = reqOpt.Mode,
            SalesTax = salesPct / 100.0,
            BrokerFee = brokerPct / 100.0
        };
        return true;
    }

    private void Recalculate()
    {
        if (!TryReadSettingsFromControls(out var parsed, out var error))
        {
            MessageBox.Show(error, "价格设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _settings = parsed;
        SyncModes();
        foreach(var corp in _corporations)corp.ShowRate(null);
        try
        {
            SaveSettings(_settings);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "保存设置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ComputeOffers();
        SetStatus("价格设置已保存并使用当前报价重新计算。");
    }

    private int GetPriceRegionId() =>
        _services.Config.DefaultOriginRegion > 0 ? _services.Config.DefaultOriginRegion : 10000002;

    private void UpdatePriceRegionLabel()
    {
        var rid = GetPriceRegionId();
        var regionName = AppConfig.Hubs.TryGetValue(rid, out var hub) ? hub.Name : rid.ToString(CultureInfo.InvariantCulture);
        _priceRegionText.Text = $"参考价格星域：{regionName}（本地缓存）";
    }

    // ------------------------------------------------------------------
    // 军团与势力加载
    // ------------------------------------------------------------------
    private void LoadNpcData()
    {
        IReadOnlyList<SdeNpcCorpRow> allCorps;
        IReadOnlyList<SdeNpcFactionRow> allFactions;
        try
        {
            allCorps = _services.ExtendedStore.ListLpCorporations();
            allFactions = _services.ExtendedStore.ListNpcFactions();
        }
        catch (Exception ex)
        {
            SetStatus($"无法加载 NPC 军团/势力数据：{ex.Message}");
            return;
        }

        var factionNames=allFactions.ToDictionary(f=>f.FactionId,f=>PreferName(f.NameZh,f.NameEn,$"势力 {f.FactionId}"));
        _corporations=allCorps.Select(c=>new LpCorpGridRow(c,
                c.FactionId is int id ? factionNames.GetValueOrDefault(id,"") : ""))
            .OrderBy(r=>r.FactionName,StringComparer.OrdinalIgnoreCase)
            .ThenBy(r=>r.Name,StringComparer.OrdinalIgnoreCase)
            .ToList();

        var presentFactionIds = allCorps
            .Where(c => c.FactionId.HasValue)
            .Select(c => c.FactionId!.Value)
            .ToHashSet();

        var previousKey = (_factionCombo.SelectedItem as FactionOption)?.Key;

        var options = new List<FactionOption> { new(null, false, "全部势力") };
        var usedLabels = new HashSet<string>(StringComparer.Ordinal) { "全部势力" };

        foreach (var f in allFactions)
        {
            if (!presentFactionIds.Contains(f.FactionId)) continue;
            var label = factionNames[f.FactionId];
            if (!usedLabels.Add(label))
                label = $"{label} ({f.FactionId})";
            options.Add(new FactionOption(f.FactionId, false, label));
        }

        if (allCorps.Any(c => !c.FactionId.HasValue))
            options.Add(new FactionOption(0, true, "无势力"));

        _suppressEvents = true;
        try
        {
            _factionCombo.Items.Clear();
            FactionOption? toSelect = null;
            foreach (var opt in options)
            {
                _factionCombo.Items.Add(opt);
                if (previousKey is not null && opt.Key == previousKey)
                    toSelect = opt;
            }
            _factionCombo.SelectedItem = toSelect ?? options[0];
        }
        finally
        {
            _suppressEvents = false;
        }

        LoadCorps();

        if (allCorps.Count == 0)
            SetStatus("未找到 NPC 军团数据；请先在「设置」中更新/导入 SDE。");
        else if (!_currentCorpId.HasValue)
            SetStatus("选择军团后自动读取商店，单击商品查看兑换材料。");
    }

    private void LoadCorps()
    {
        var selectedCorpId = _currentCorpId;
        var factionOpt = _factionCombo.SelectedItem as FactionOption;
        var query = (_corpSearchBox.Text ?? "").Trim();

        var gridRows = _corporations.Where(row=>row.Matches(factionOpt,query)).ToList();

        _suppressEvents = true;
        try
        {
            _corpGrid.ItemsSource = gridRows;
            if (selectedCorpId.HasValue && gridRows.FirstOrDefault(c=>c.CorporationId==selectedCorpId) is {} existing)
            {
                _corpGrid.SelectedItem = existing;
                ShowBest();
            }
            else if (selectedCorpId.HasValue)
            {
                _currentCorpId = null;
                _revision++;
                _offers = [];
                _computedRows = [];
                _visibleRows = [];
                _selectedOfferId = null;
                ApplyFilters();
                ShowBest();
            }
        }
        finally
        {
            _suppressEvents = false;
        }

        _corpCountText.Text = $"{gridRows.Count} 家";
        _corpGrid.IsEnabled=gridRows.Count>0;
        _refreshStoreBtn.IsEnabled=_currentCorpId is int id && !_refreshing.Contains(id);
        if(!_currentCorpId.HasValue)
        {
            _currentCorpText.Text=gridRows.Count==0?"未找到匹配军团":"请选择军团";
            _currentCorpText.ToolTip=null;
            _offerStateText.Text=gridRows.Count==0?"请调整军团搜索条件":"选择军团后自动读取商店";
        }
    }

    // ------------------------------------------------------------------
    // 军团选择 / 商店同步
    // ------------------------------------------------------------------
    private void OnCorpSelected()
    {
        if (_corpGrid.SelectedItem is not LpCorpGridRow row) return;
        if (row.CorporationId == _currentCorpId) return;
        _refreshStoreBtn.IsEnabled=!_refreshing.Contains(row.CorporationId);

        _revision++;
        _currentCorpId = row.CorporationId;
        _selectedOfferId = null;
        _category="全部";
        _page=0;
        _currentCorpText.Text = row.Name;
        _currentCorpText.ToolTip = row.FactionName;
        _offers=[];
        _computedRows=[];
        ShowBest();
        if(_offerSearchBox.Text.Length>0)_offerSearchBox.Clear();
        else ApplyFilters();

        try
        {
            _offers = _services.ExtendedStore.ListLpOffers(row.CorporationId).ToList();
        }
        catch (Exception ex)
        {
            _offers = [];
            SetStatus($"读取本地 LP 报价失败：{ex.Message}");
        }

        if (_offers.Count > 0)
        {
            UpdateOfferStateLabel(row.CorporationId, _offers.Count);
            ComputeOffers();
        }
        else
        {
            _offerStateText.Text = "该军团尚未缓存 LP 商店，正在从 ESI 获取...";
            _ = RefreshStoreAsync();
        }
    }

    private void UpdateOfferStateLabel(int corporationId, int offerCount)
    {
        if (_refreshedAt.TryGetValue(corporationId, out var ts))
            _offerStateText.Text = $"报价 {offerCount} 条 ｜ 商店更新于 {ts:yyyy-MM-dd HH:mm}";
        else
            _offerStateText.Text = $"报价 {offerCount} 条 · 本地 ESI 缓存";
    }

    private async Task RefreshStoreAsync()
    {
        if (!_currentCorpId.HasValue)
        {
            SetStatus("请先选择一个军团。");
            return;
        }

        var cid = _currentCorpId.Value;
        if(!_refreshing.Add(cid))return;
        _refreshStoreBtn.IsEnabled=false;
        try
        {
            bool succeeded = false;
            await _host.RunReadAsync("正在读取 LP 商店报价...", async (progress, ct) =>
            {
                progress.Report(("正在从 ESI 获取 LP 商店报价...", 30));
                var syncedCount = await Task.Run(() => _services.Extended.SyncLpOffersAsync(cid, ct), ct);
                progress.Report(($"已同步 {syncedCount} 条 LP 报价", 100));
                succeeded = true;
            }, resourceKey: $"lp:{cid}");

            if (succeeded)
            {
                _refreshedAt[cid] = DateTime.Now;
                if (_currentCorpId == cid)
                {
                    _offers = _services.ExtendedStore.ListLpOffers(cid).ToList();
                    UpdateOfferStateLabel(cid,_offers.Count);
                    ComputeOffers();
                    SetStatus($"已刷新 LP 商店：{_offers.Count} 条报价。");
                }
            }
            else if (_currentCorpId == cid)
            {
                _offerStateText.Text = "刷新未完成或失败，请查看底栏提示。";
            }
        }
        catch (Exception ex)
        {
            if (_currentCorpId == cid)
            {
                _offerStateText.Text = $"刷新失败：{ex.Message}";
                SetStatus($"刷新 LP 商店失败：{ex.Message}");
            }
        }
        finally
        {
            _refreshing.Remove(cid);
            _refreshStoreBtn.IsEnabled=_currentCorpId is int id && !_refreshing.Contains(id);
        }
    }

    // ------------------------------------------------------------------
    // 估值计算（1:1 复刻 app/dealer/lp.py + 自定义价格优先）
    // ------------------------------------------------------------------
    private async void ComputeOffers()
    {
        var revision=++_revision;
        if (_offers.Count == 0)
        {
            _computedRows = [];
            ShowBest();
            ApplyFilters();
            return;
        }

        if (!TryReadSettingsFromControls(out var settings, out var error))
        {
            MessageBox.Show(error, "价格设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var offers=_offers;
            var region=GetPriceRegionId();
            var computed=await Task.Run(()=>EvaluateOffers(_services,offers,settings,region));
            if(revision!=_revision)return;
            _computedRows=computed;
            ApplyMarketExclusions(computed);
            ShowBest();
            ApplyFilters(resetPage:false);
        }
        catch(Exception ex) when(ex is not OutOfMemoryException and not AccessViolationException)
        {
            if(revision==_revision)SetStatus($"LP 估值失败 · {ex.Message}");
        }
    }

    internal static (double? Rate,string Item) BestRate(DesktopServices services, int corp, long balance, string output, string materials)
    {
        var offers = services.ExtendedStore.ListLpOffers(corp)
            .Where(o=>o.LpCost>0 && o.LpCost<=balance && o.AkCost==0).ToList();
        if(offers.Count==0) return (null,"缺商店缓存或余额不足");
        var row=EvaluateOffers(services,offers,new LpSettings{OutputPriceMode=output,RequiredPriceMode=materials},10000002)
            .FirstOrDefault(x=>!x.NonMarket && x.MissingPrices.Count==0 && x.ProfitPerLp is >0);
        return row==null ? (null,"缺价或无正收益") : (row.ProfitPerLp,row.Name);
    }

    private static SqliteConnection OpenRead(DesktopServices services)
    {
        var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=services.Config.DbPath,Mode=SqliteOpenMode.ReadOnly}.ToString());
        db.Open();
        return db;
    }

    private static List<LpOfferComputedRow> EvaluateOffers(DesktopServices _services, List<LpOfferRow> offers, LpSettings settings,int regionId)
    {
        var outputMode = NormalizeMode(settings.OutputPriceMode, "buy");
        var requiredMode = NormalizeMode(settings.RequiredPriceMode, "sell");
        var salesTax = Math.Clamp(settings.SalesTax, 0.0, 1.0);
        var brokerFee = Math.Clamp(settings.BrokerFee, 0.0, 1.0);

        // 自定义价格优先
        var customPrices = _services.ExtendedStore.GetCustomPriceMap();

        // 收集所有涉及的 type_id
        var offerTypeIds = offers.Where(o => o.TypeId > 0).Select(o => o.TypeId).Distinct().ToList();
        var reqByOffer = new Dictionary<int, List<LpRequiredItemDto>>();
        var allIds = new HashSet<int>(offerTypeIds);

        foreach (var offer in offers)
        {
            var reqs = ParseRequiredItems(offer.RequiredItemsJson);
            reqByOffer[offer.OfferId] = reqs;
            foreach (var r in reqs)
            {
                if (r.TypeId > 0) allIds.Add(r.TypeId);
            }
        }

        // 从本地 SQLite 读取类型信息、蓝图制造配方与市场价格
        var typeMeta = new Dictionary<int, TypeMeta>();
        var bpMaterialsMap = new Dictionary<int, List<BlueprintItemQty>>();
        var bpProductsMap = new Dictionary<int, List<BlueprintItemQty>>();
        var marketPrices = new Dictionary<int, (double? Avg, double? Adj)>();
        var hubSellMap = new Dictionary<int, double>();
        var hubBuyMap = new Dictionary<int, double>();

        using var conn=OpenRead(_services);

        LoadTypeMeta(conn, allIds, typeMeta);

        // 找出蓝图类 (category_id == 9) 的制造配方
        var bpTypeIds = typeMeta.Values.Where(t => t.CategoryId == 9).Select(t => t.TypeId).ToList();
        if (bpTypeIds.Count > 0)
        {
            LoadBlueprintManufacturing(conn, bpTypeIds, bpMaterialsMap, bpProductsMap);
            foreach (var list in bpMaterialsMap.Values)
            {
                foreach (var item in list) allIds.Add(item.TypeId);
            }
            foreach (var list in bpProductsMap.Values)
            {
                foreach (var item in list) allIds.Add(item.TypeId);
            }
            LoadTypeMeta(conn, allIds.Where(id => !typeMeta.ContainsKey(id)), typeMeta);
        }

        LoadMarketPrices(conn, allIds, marketPrices);
        if (outputMode is "sell" or "buy" || requiredMode is "sell" or "buy")
            LoadHubBestPrices(conn, regionId, allIds, hubSellMap, hubBuyMap);

        (double UnitPrice, bool IsCustom) GetBasePrice(int typeId, string mode)
        {
            if (customPrices.TryGetValue(typeId, out var cp) && cp > 0)
                return (cp, true);

            marketPrices.TryGetValue(typeId, out var mp);
            double? unit = mode switch
            {
                "sell" => PositiveOrNull(hubSellMap.GetValueOrDefault(typeId)) ?? PositiveOrNull(mp.Avg) ?? PositiveOrNull(mp.Adj),
                "buy" => PositiveOrNull(hubBuyMap.GetValueOrDefault(typeId)) ?? PositiveOrNull(mp.Avg) ?? PositiveOrNull(mp.Adj),
                "adjusted" => PositiveOrNull(mp.Adj) ?? PositiveOrNull(mp.Avg),
                _ => PositiveOrNull(mp.Avg) ?? PositiveOrNull(mp.Adj)
            };
            return (unit ?? 0.0, false);
        }

        (double Price, bool IsCustom) BuyPrice(int typeId)
        {
            var (basePrice, isCustom) = GetBasePrice(typeId, requiredMode);
            if (requiredMode == "buy")
                basePrice *= 1.0 + brokerFee;
            return (basePrice, isCustom);
        }

        (double Price, bool IsCustom) SellPrice(int typeId)
        {
            var (basePrice, isCustom) = GetBasePrice(typeId, outputMode);
            if (outputMode == "sell")
                basePrice *= Math.Max(0.0, 1.0 - salesTax - brokerFee);
            return (basePrice, isCustom);
        }

        string TypeName(int typeId) =>
            typeMeta.TryGetValue(typeId, out var meta) && !string.IsNullOrWhiteSpace(meta.Name)
                ? meta.Name
                : $"物品 {typeId}";

        var rows = new List<LpOfferComputedRow>(offers.Count);
        foreach (var offer in offers)
        {
            if (offer.TypeId <= 0) continue;

            var quantity = Math.Max(0, offer.Quantity);
            var lpCost = Math.Max(0L, offer.LpCost);
            var iskCost = offer.IskCost;
            var akCost = Math.Max(0L, offer.AkCost);

            var missing = new HashSet<string>(StringComparer.Ordinal);
            var reqLines = new List<LpDetailLine>();
            double requiredCost = 0.0;

            if (reqByOffer.TryGetValue(offer.OfferId, out var reqs))
            {
                foreach (var req in reqs)
                {
                    if (req.TypeId <= 0 || req.Quantity <= 0) continue;
                    var (unitPrice, isCustom) = BuyPrice(req.TypeId);
                    var cost = unitPrice * req.Quantity;
                    requiredCost += cost;
                    var name = TypeName(req.TypeId);
                    reqLines.Add(new LpDetailLine(req.TypeId, name, req.Quantity, unitPrice, cost, isCustom));
                    if (unitPrice <= 0) missing.Add(name);
                }
            }

            var isBlueprint = typeMeta.TryGetValue(offer.TypeId, out var offerMeta) && offerMeta.CategoryId == 9;
            bpMaterialsMap.TryGetValue(offer.TypeId, out var bpMats);
            bpProductsMap.TryGetValue(offer.TypeId, out var bpProds);
            var hasManufacturing = isBlueprint && ((bpMats?.Count ?? 0) > 0 || (bpProds?.Count ?? 0) > 0);

            double income = 0.0;
            double manufacturingCost = 0.0;
            var matLines = new List<LpDetailLine>();
            var prodLines = new List<LpDetailLine>();
            string kind;
            string quantityLabel;
            string valuationNote = "";
            bool offerUsedCustomPrice = false;

            if (hasManufacturing)
            {
                var runs = Math.Max(1, quantity);
                if (bpMats is not null)
                {
                    foreach (var mat in bpMats)
                    {
                        var qty = Math.Max(0L, mat.Quantity) * runs;
                        var (unitPrice, isCustom) = BuyPrice(mat.TypeId);
                        var cost = unitPrice * qty;
                        manufacturingCost += cost;
                        var name = TypeName(mat.TypeId);
                        matLines.Add(new LpDetailLine(mat.TypeId, name, qty, unitPrice, cost, isCustom));
                        if (unitPrice <= 0) missing.Add(name);
                    }
                }
                if (bpProds is not null)
                {
                    foreach (var prod in bpProds)
                    {
                        var qty = Math.Max(0L, prod.Quantity) * runs;
                        var (unitPrice, isCustom) = SellPrice(prod.TypeId);
                        var val = unitPrice * qty;
                        income += val;
                        var name = TypeName(prod.TypeId);
                        prodLines.Add(new LpDetailLine(prod.TypeId, name, qty, unitPrice, val, isCustom));
                        if (unitPrice <= 0) missing.Add(name);
                    }
                }
                kind = "蓝图";
                quantityLabel = $"{runs} 流程";
                valuationNote = "蓝图按制造后产品价值和直接材料成本估值";
            }
            else if (isBlueprint)
            {
                var (unitPrice, isCustom) = SellPrice(offer.TypeId);
                offerUsedCustomPrice = isCustom;
                income = unitPrice * quantity;
                kind = "蓝图(无配方)";
                quantityLabel = $"{quantity} 件";
                valuationNote = "蓝图没有制造配方，按蓝图自身市场价估值";
                if (unitPrice <= 0) missing.Add(TypeName(offer.TypeId));
            }
            else
            {
                var (unitPrice, isCustom) = SellPrice(offer.TypeId);
                offerUsedCustomPrice = isCustom;
                income = unitPrice * quantity;
                kind = "物品";
                quantityLabel = $"{quantity} 件";
                if (unitPrice <= 0) missing.Add(TypeName(offer.TypeId));
            }

            var profit = income - manufacturingCost - requiredCost - iskCost;
            var product=prodLines.FirstOrDefault();
            var tradedId=product?.TypeId??offer.TypeId;
            // A blueprint can have no market group while its manufactured product is tradable.
            var nonMarket=typeMeta.TryGetValue(tradedId,out var output) && !output.Marketable;
            double? profitPerLp = missing.Count==0 && lpCost>0 && akCost==0 ? profit/lpCost : null;
            var ratioText = profitPerLp.HasValue
                ? profitPerLp.Value.ToString("N0")
                : missing.Count>0?"—":akCost>0?"AK":"无LP";

            var reqSummary = string.Join("，", reqLines.Select(x => $"{x.Name}×{x.Quantity}"));

            rows.Add(new LpOfferComputedRow
            {
                CorporationId = offer.CorporationId,
                OfferId = offer.OfferId,
                TypeId = offer.TypeId,
                Name = TypeName(offer.TypeId),
                Category = CategoryName(offerMeta?.CategoryId??0),
                TradedId=tradedId, OutputCount=product?.Quantity??quantity,
                NonMarket=nonMarket,
                Kind = kind,
                Quantity = quantity,
                QuantityLabel = quantityLabel,
                LpCost = lpCost,
                LpCostText = lpCost.ToString("N0", CultureInfo.InvariantCulture),
                IskCost = iskCost,
                IskCostText = FormatCompact(iskCost),
                AkCost = akCost,
                AkCostText = akCost > 0 ? akCost.ToString(CultureInfo.InvariantCulture) : "",
                RequiredCost = requiredCost,
                RequiredCostText = FormatCompact(requiredCost),
                ManufacturingCost = manufacturingCost,
                ManufacturingCostText = FormatCompact(manufacturingCost),
                Income = income,
                IncomeText = missing.Count==0?FormatCompact(income):"—",
                Profit = profit,
                ProfitText = missing.Count==0 && akCost==0?FormatCompact(profit):"—",
                ProfitPerLp = profitPerLp,
                RatioText = ratioText,
                RatioSortKey = profitPerLp ?? double.NegativeInfinity,
                RequiredSummary = reqSummary,
                RequiredItems = reqLines,
                BlueprintMaterials = matLines,
                BlueprintProducts = prodLines,
                ValuationNote = valuationNote,
                OutputCustom = offerUsedCustomPrice,
                UsedCustomPrice = offerUsedCustomPrice || reqLines.Any(x => x.IsCustomPrice) || matLines.Any(x => x.IsCustomPrice) || prodLines.Any(x => x.IsCustomPrice),
                MissingPrices = missing.OrderBy(x => x, StringComparer.Ordinal).ToList(),
                OutputMode = outputMode,
                RequiredMode = requiredMode,
                SalesTax = salesTax,
                BrokerFee = brokerFee
            });
        }

        var volume=LoadVolume(conn,regionId,rows.Where(r=>!r.NonMarket).Select(r=>r.TradedId).Distinct());
        foreach(var row in rows)
            if(volume.TryGetValue(row.TradedId,out var daily))row.Daily=daily;

        // 排序规则对齐 lp.py：有 ISK/LP 比率者在前按降序，无比率者在后按利润降序
        rows.Sort((a, b) =>
        {
            var aHas = a.ProfitPerLp.HasValue;
            var bHas = b.ProfitPerLp.HasValue;
            if (aHas && bHas) return b.ProfitPerLp!.Value.CompareTo(a.ProfitPerLp!.Value);
            if (aHas != bHas) return aHas ? -1 : 1;
            return b.Profit.CompareTo(a.Profit);
        });

        var max=rows.FirstOrDefault()?.ProfitPerLp??0;
        if(max>0)foreach(var row in rows)row.Share=Math.Max(0,row.ProfitPerLp??0)/max;
        return rows;
    }

    private static void LoadTypeMeta(SqliteConnection conn, IEnumerable<int> ids, Dictionary<int, TypeMeta> target)
    {
        var list = ids.Where(id => id > 0).Distinct().ToList();
        foreach (var chunk in list.Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var names = new List<string>(chunk.Length);
            for (var i = 0; i < chunk.Length; i++)
            {
                var pName = $"$p{i}";
                names.Add(pName);
                cmd.Parameters.AddWithValue(pName, chunk[i]);
            }
            cmd.CommandText = $"""
                SELECT t.type_id,
                       COALESCE(NULLIF(t.name_zh, ''), NULLIF(t.name_en, ''), '物品 ' || t.type_id),
                       COALESCE(g.category_id, 0), t.published=1 AND t.market_group_id>0
                FROM sde_types t
                LEFT JOIN sde_groups g ON g.group_id = t.group_id
                WHERE t.type_id IN ({string.Join(",", names)});
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                target[r.GetInt32(0)] = new TypeMeta(r.GetInt32(0), r.GetString(1), r.GetInt32(2), !r.IsDBNull(3) && r.GetBoolean(3));
        }
    }

    private static void LoadBlueprintManufacturing(
        SqliteConnection conn,
        List<int> bpIds,
        Dictionary<int, List<BlueprintItemQty>> materials,
        Dictionary<int, List<BlueprintItemQty>> products)
    {
        foreach (var chunk in bpIds.Chunk(500))
        {
            using (var cmd = conn.CreateCommand())
            {
                var names = BuildInParams(cmd, chunk);
                cmd.CommandText = $"""
                    SELECT blueprint_type_id, material_type_id, quantity
                    FROM sde_activity_materials
                    WHERE activity = 'manufacturing' AND blueprint_type_id IN ({names});
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var bpId = r.GetInt32(0);
                    if (!materials.TryGetValue(bpId, out var list))
                    {
                        list = [];
                        materials[bpId] = list;
                    }
                    list.Add(new BlueprintItemQty(r.GetInt32(1), r.GetInt64(2)));
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                var names = BuildInParams(cmd, chunk);
                cmd.CommandText = $"""
                    SELECT blueprint_type_id, product_type_id, quantity
                    FROM sde_activity_products
                    WHERE activity = 'manufacturing' AND blueprint_type_id IN ({names});
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var bpId = r.GetInt32(0);
                    if (!products.TryGetValue(bpId, out var list))
                    {
                        list = [];
                        products[bpId] = list;
                    }
                    list.Add(new BlueprintItemQty(r.GetInt32(1), r.GetInt64(2)));
                }
            }
        }
    }

    private static Dictionary<int,double> LoadVolume(SqliteConnection conn,int regionId,IEnumerable<int> allIds)
    {
        var volume=new Dictionary<int,double>();
        foreach(var chunk in allIds.Chunk(500))
        {
            using var cmd=conn.CreateCommand();
            cmd.Parameters.AddWithValue("$region",regionId);
            var names=BuildInParams(cmd,chunk);
            cmd.CommandText=$"""
                SELECT type_id, AVG(volume) FROM market_history WHERE region_id=$region
                  AND date>=date('now','-30 days') AND date<date('now') AND volume>=0
                  AND type_id IN ({names}) GROUP BY type_id
                """;
            using var reader=cmd.ExecuteReader();
            while(reader.Read())volume[reader.GetInt32(0)]=reader.GetDouble(1);
        }
        return volume;
    }

    private static void LoadMarketPrices(SqliteConnection conn, IEnumerable<int> ids, Dictionary<int, (double? Avg, double? Adj)> target)
    {
        foreach (var chunk in ids.Where(id => id > 0).Distinct().Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var names = BuildInParams(cmd, chunk);
            cmd.CommandText = $"SELECT type_id, average_price, adjusted_price FROM market_prices WHERE type_id IN ({names});";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                target[r.GetInt32(0)] = (
                    r.IsDBNull(1) ? null : r.GetDouble(1),
                    r.IsDBNull(2) ? null : r.GetDouble(2));
            }
        }
    }

    private static void LoadHubBestPrices(
        SqliteConnection conn,
        int regionId,
        IEnumerable<int> ids,
        Dictionary<int, double> sellMap,
        Dictionary<int, double> buyMap)
    {
        foreach (var chunk in ids.Where(id => id > 0).Distinct().Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            cmd.Parameters.AddWithValue("$reg", regionId);
            var names = BuildInParams(cmd, chunk);
            cmd.CommandText = $"""
                SELECT type_id,
                       MIN(CASE WHEN is_buy = 0 AND price > 0 THEN price END) AS sell_min,
                       MAX(CASE WHEN is_buy = 1 AND price > 0 THEN price END) AS buy_max
                FROM hub_orders
                WHERE region_id = $reg AND type_id IN ({names})
                GROUP BY type_id;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var tid = r.GetInt32(0);
                if (!r.IsDBNull(1)) sellMap[tid] = r.GetDouble(1);
                if (!r.IsDBNull(2)) buyMap[tid] = r.GetDouble(2);
            }
        }
    }

    private static string BuildInParams(SqliteCommand cmd, int[] chunk)
    {
        var names = new List<string>(chunk.Length);
        for (var i = 0; i < chunk.Length; i++)
        {
            var pName = $"$p{i}";
            names.Add(pName);
            cmd.Parameters.AddWithValue(pName, chunk[i]);
        }
        return string.Join(",", names);
    }

    // ------------------------------------------------------------------
    // 筛选、渲染与详情
    // ------------------------------------------------------------------
    private void ApplyFilters(bool resetPage=true,bool refreshHistory=true)
    {
        long? lpCap = null;
        if (_computedRows.Count>0 && _lpCapCheck.IsChecked == true)
        {
            var raw = (_lpCapBox.Text ?? "").Replace(",", "").Trim();
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedCap) || !double.IsFinite(parsedCap) || parsedCap>=long.MaxValue)
            {
                SetStatus("LP 上限必须是数字。");
                return;
            }
            lpCap = Math.Max(0L, (long)Math.Floor(parsedCap));
        }

        var query = (_offerSearchBox.Text ?? "").Trim();
        var filtered = new List<LpOfferComputedRow>(_computedRows.Count);
        foreach (var row in _computedRows)
        {
            if (lpCap.HasValue && row.LpCost > lpCap.Value)
                continue;

            if (query.Length > 0)
            {
                var matched =
                    row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    row.Kind.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    row.RequiredItems.Any(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    row.BlueprintMaterials.Any(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    row.BlueprintProducts.Any(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
                if (!matched) continue;
            }

            filtered.Add(row);
        }

        if(resetPage)_page=0;
        var groups=filtered.GroupBy(x=>x.Category).OrderByDescending(g=>g.Count()).ToArray();
        if(!groups.Any(g=>g.Key==_category))_category="全部";
        Categories.Children.Clear();
        foreach(var (key,count) in groups.Select(g=>(g.Key,g.Count())).Prepend(("全部",filtered.Count)))
        {
            var button=new RadioButton{Content=$"{key}  {count:N0}",Style=(Style)FindResource("Segment"),
                GroupName="LpCategory",IsChecked=key==_category};
            button.Click+=(_,_)=>{_category=key;ApplyFilters();};
            Categories.Children.Add(button);
        }
        if(_category!="全部")filtered.RemoveAll(x=>x.Category!=_category);
        var prop=typeof(LpOfferComputedRow).GetProperty(_sortKey);
        object? SortValue(LpOfferComputedRow r)=>_sortKey switch
        {
            nameof(r.Profit) when r.MissingPrices.Count!=0 || r.AkCost>0=>null,
            nameof(r.RatioSortKey)=>r.ProfitPerLp,
            nameof(r.Cost) when r.CostText=="—"=>null,
            nameof(r.Income) when r.IncomeText=="—"=>null,
            _=>prop?.GetValue(r)
        };
        var known=filtered.OrderBy(r=>SortValue(r)==null);
        _visibleRows=(_descending?known.ThenByDescending(SortValue):known.ThenBy(SortValue)).ToList();
        RenderOffers(refreshHistory);
    }

    private void RenderOffers(bool refreshHistory=true)
    {
        var selectedId = _selectedOfferId;
        _suppressEvents = true;
        try
        {
            var pages=Math.Max(1,(_visibleRows.Count+Size-1)/Size);
            _page=Math.Clamp(_page,0,pages-1);
            Prev.IsEnabled=_page>0;
            Next.IsEnabled=_page<pages-1;
            PageLabel.Text=$"{_page+1} / {pages}";
            var page=_visibleRows.Skip(_page*Size).Take(Size).ToArray();
            _offerGrid.ItemsSource=page;
            foreach(var col in _offerGrid.Columns)col.SortDirection=col.SortMemberPath!=_sortKey?null:
                _descending?ListSortDirection.Descending:ListSortDirection.Ascending;
            var toSelect = selectedId.HasValue
                ? page.FirstOrDefault(r => r.OfferId == selectedId.Value)
                : null;
            if (toSelect is not null)
            {
                _offerGrid.SelectedItem = toSelect;
            }
            else
            {
                _selectedOfferId = null;
                Drawer.Visibility=Visibility.Collapsed;
                DetailLines.ItemsSource=null;
            }
        }
        finally
        {
            _suppressEvents = false;
        }

        if (Drawer.IsVisible)ShowSelectedDetail();
        if(refreshHistory)ScheduleHistory();

        SetStatus($"共 {_visibleRows.Count:N0} 条 · 商店 {_computedRows.Count:N0} 项 · 单击查看详情");
    }

    private sealed record Detail(int TypeId,string Name,string Count,string Unit,string Total,bool? Expense,string Note,bool Header=false);

    private void ShowSelectedDetail()
    {
        if(_offerGrid.SelectedItem is not LpOfferComputedRow row)return;
        _selectedOfferId=row.OfferId;
        var lines=new List<Detail>();
        void Add(LpDetailLine item,bool cost)
        {
            bool missing=item.UnitPrice<=0;
            var amount=cost?-item.Total:item.Total;
            var note=missing?$"{item.Name} · 缺价":$"{item.Name} × {item.Quantity:N0} · {item.UnitPrice:N2} ISK · 合计 {amount:N2} ISK";
            if(item.IsCustomPrice)note+=" · 自定义价";
            lines.Add(new(item.TypeId,item.Name,item.Quantity.ToString("N0"),missing?"—":FormatCompact(item.UnitPrice),
                missing?"—":FormatCompact(amount),missing?null:cost,note));
        }
        if(row.BlueprintProducts.Count>0)
            foreach(var item in row.BlueprintProducts)Add(item,false);
        else Add(new(row.TypeId,row.Name,row.Quantity,row.Income/Math.Max(1,row.Quantity),row.Income,row.OutputCustom),false);
        lines.Add(new(0,"LP 商店 ISK","","",FormatCompact(-row.IskCost),true,$"{row.IskCost:N2} ISK"));
        if(row.AkCost>0)lines.Add(new(0,"额外 AK","","",$"−{row.AkCost:N0}",true,"另需 AK，未折算为 ISK"));
        foreach(var item in row.RequiredItems)Add(item,true);
        if(row.BlueprintMaterials.Count>0)
        {
            lines.Add(new(0,$"制造材料 · {row.QuantityLabel}","","","",null,"按兑换流程数汇总",true));
            foreach(var item in row.BlueprintMaterials)Add(item,true);
        }
        DetailLines.ItemsSource=lines;
        CopyFeedback.Text="";
        var notes=new List<string>();
        if(row.MissingPrices.Count>0)notes.Add("缺价 · "+string.Join("、",row.MissingPrices));
        if(row.UsedCustomPrice)notes.Add("包含自定义价格");
        if(row.ValuationNote.Length>0)notes.Add(row.ValuationNote);
        notes.Add($"产出按{FindModeOption(row.OutputMode,"buy")} · 材料按{FindModeOption(row.RequiredMode,"sell")} · 税 {row.SalesTax:0.###%} · 经纪费 {row.BrokerFee:0.###%}");
        notes.Add($"报价 #{row.OfferId} · 近 30 个完整 UTC 日中有记录日期的平均成交量");
        DetailNotes.Text=string.Join("\n",notes);
    }

    private void OpenDetail()
    {
        if(_offerGrid.SelectedItem==null)return;
        ShowSelectedDetail();
        Drawer.Visibility=Visibility.Visible;
        DetailScroll.ScrollToTop();
        Dismiss.Focus();
    }

    private void CloseDetail()
    {
        Drawer.Visibility=Visibility.Collapsed;
        _offerGrid.Focus();
    }

    private void CopyRequirements()
    {
        if (_offerGrid.SelectedItem is not LpOfferComputedRow row)
        {
            SetStatus("请先选择一条 LP 报价。");
            return;
        }

        var lines = new List<string>();
        foreach (var item in row.RequiredItems)
            lines.Add($"{item.Name}\t{item.Quantity}");
        foreach (var item in row.BlueprintMaterials)
            lines.Add($"{item.Name}\t{item.Quantity}");

        if (lines.Count == 0)
        {
            SetStatus("该报价没有所需物品或制造材料。");
            return;
        }

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, lines));
            SetStatus($"已复制 {lines.Count} 条所需物品/材料到剪贴板。");
        }
        catch (Exception ex)
        {
            SetStatus($"复制失败：{ex.Message}");
        }
    }

    private void ShowHelp()=>MessageBox.Show(
        "左上先筛选势力，再选择军团。可按军团中英文名、缩写或编号搜索，未缓存的商店会从 ESI 加载。切换产出或材料的买卖单后自动重算。更多设置可调整税费、LP 上限与列。\n\n"+
        "成本包括兑换 ISK、所需物品与蓝图直接材料。收入已计税费，自定义价优先，买卖单缺失回退均价或调整价。缺价、另需 AK 或不花 LP 时不计算 ISK/LP。\n\n"+
        "成交自动更新，仅处理当前页缺失或已过期的商品，蓝图看制造产物。不可在市场交易的物品会跳过，不计入最高收益推荐。日均按近 30 个完整 UTC 日中有记录的日期计算。少表示日均不足 1 件，不稳表示日均不足一次兑换产量。横线表示缺数据。\n\n"+
        "最高比率优先取日均能消化一次兑换的正收益商品。缺成交历史时仅列参考值。单击查看详情并复制材料。",
        "忠诚点商店",MessageBoxButton.OK,MessageBoxImage.Information);

    private void SetStatus(string message)
    {
        _footerText.Text=message;
        if(Drawer.IsVisible)CopyFeedback.Text=message;
    }

    // ------------------------------------------------------------------
    // 辅助函数
    // ------------------------------------------------------------------
    private static List<LpRequiredItemDto> ParseRequiredItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<LpRequiredItemDto>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static string NormalizeMode(string? raw, string fallback)
    {
        var key = (raw ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            "jita_sell" or "sell" => "sell",
            "jita_buy" or "buy" => "buy",
            "average" => "average",
            "adjusted" => "adjusted",
            _ => fallback
        };
    }

    private static PriceModeOption FindModeOption(string? mode, string fallback)
    {
        var normalized = NormalizeMode(mode, fallback);
        return PriceModeOptions.FirstOrDefault(o => o.Mode == normalized) ?? PriceModeOptions[0];
    }

    private static double? PositiveOrNull(double? value) =>
        value.HasValue && value.Value > 0 ? value.Value : null;

    private static string PreferName(string? zh, string? en, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(zh)) return zh;
        if (!string.IsNullOrWhiteSpace(en)) return en;
        return fallback;
    }

    private static string FormatIsk(double value) =>
        value.ToString("#,0.00", CultureInfo.InvariantCulture);

    private static string FormatCompact(double value)=>Math.Abs(value) switch
    {
        >=1e9=>$"{value/1e9:0.##}b",>=1e6=>$"{value/1e6:0.##}m",>=1e3=>$"{value/1e3:0.##}k",_=>value.ToString("0.##")
    };

    internal static string CategoryName(int id)=>id switch
    {
        6=>"舰船",7 or 32 or 66=>"装备",8=>"弹药",9=>"蓝图",16=>"技能",18=>"无人机",20=>"植入体",_=>"常用物品"
    };

    private sealed class LpSettings
    {
        public string OutputPriceMode { get; set; } = "buy";
        public string RequiredPriceMode { get; set; } = "sell";
        public double SalesTax { get; set; } = 0.015;
        public double BrokerFee { get; set; } = 0.01;
    }

    private sealed class LpRequiredItemDto
    {
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("quantity")] public int Quantity { get; set; }
    }

    private sealed record PriceModeOption(string Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record FactionOption(int? FactionId, bool IsNoFaction, string Label)
    {
        public string Key => IsNoFaction ? "none" : (FactionId?.ToString(CultureInfo.InvariantCulture) ?? "all");
        public override string ToString() => Label;
    }

    private sealed record TypeMeta(int TypeId, string Name, int CategoryId, bool Marketable);
    private sealed record BlueprintItemQty(int TypeId, long Quantity);
    private sealed record LpDetailLine(int TypeId, string Name, long Quantity, double UnitPrice, double Total, bool IsCustomPrice);
    // WPF tracks selected items by hash. Changing a quote or a subscriber must not change the item's identity.
    private sealed class LpCorpGridRow(SdeNpcCorpRow corp, string factionName) : INotifyPropertyChanged
    {
        public int CorporationId => corp.CorporationId;
        public string Name {get;}=PreferName(corp.NameZh,corp.NameEn,$"军团 {corp.CorporationId}");
        public string FactionName {get;}=factionName;
        public bool Matches(FactionOption? faction,string query)
        {
            if(faction?.FactionId is int id && (faction.IsNoFaction ? corp.FactionId.HasValue : corp.FactionId!=id))
                return false;
            return query.Length==0 || corp.NameZh.Contains(query,StringComparison.OrdinalIgnoreCase)
                || corp.NameEn.Contains(query,StringComparison.OrdinalIgnoreCase)
                || corp.Ticker.Contains(query,StringComparison.OrdinalIgnoreCase)
                || CorporationId.ToString(CultureInfo.InvariantCulture)==query;
        }
        public string Monogram=>Name.Length>0?Name[..1]:"·";
        public string Rate { get; private set; }="—";
        public event PropertyChangedEventHandler? PropertyChanged;
        public void ShowRate(double? rate)
        {
            Rate=rate?.ToString("N0")??"—";
            PropertyChanged?.Invoke(this,new(nameof(Rate)));
        }
    }

    private sealed class LpOfferComputedRow : INotifyPropertyChanged
    {
        public int CorporationId { get; init; }
        public int OfferId { get; init; }
        public int TypeId { get; init; }
        public string Name { get; init; } = "";
        public string Kind { get; init; } = "";
        public int Quantity { get; init; }
        public string QuantityLabel { get; init; } = "";
        public long LpCost { get; init; }
        public string LpCostText { get; init; } = "";
        public double IskCost { get; init; }
        public string IskCostText { get; init; } = "";
        public long AkCost { get; init; }
        public string AkCostText { get; init; } = "";
        public double RequiredCost { get; init; }
        public string RequiredCostText { get; init; } = "";
        public double ManufacturingCost { get; init; }
        public string ManufacturingCostText { get; init; } = "";
        public double Income { get; init; }
        public string IncomeText { get; init; } = "";
        public double Profit { get; init; }
        public string ProfitText { get; init; } = "";
        public string Category {get;init;}="";
        public double Cost=>RequiredCost+ManufacturingCost+IskCost;
        public string CostText=>RequiredItems.Concat(BlueprintMaterials).Any(i=>i.UnitPrice<=0)?"—":FormatCompact(Cost);
        public bool Loss=>Profit<0 && MissingPrices.Count==0 && AkCost==0;
        public int TradedId {get;init;}
        public long OutputCount {get;init;}
        public bool NonMarket {get;set;}
        public double? Daily {get;set;}
        public event PropertyChangedEventHandler? PropertyChanged;
        public void UpdateDaily(double? value,bool nonMarket=false)
        {
            if(Daily==value && NonMarket==nonMarket)return;
            NonMarket=nonMarket;
            Daily=value;
            PropertyChanged?.Invoke(this,new(nameof(DailyText)));
            PropertyChanged?.Invoke(this,new(nameof(Warning)));
        }
        public string DailyText=>NonMarket?"不可交易":Daily?.ToString("N0")??"—";
        public double Share {get;set;}
        public bool OutputCustom {get;init;}
        public string Title=>Quantity>1?$"{Name} ×{Quantity:N0}":Name;
        public string Suffix=>(Quantity>1?$"×{Quantity:N0} ":"")+(Category=="蓝图"?"蓝图":"");
        public string EmptyMaterials=>RequiredItems.Count==0?"—":"";
        public string Warning=>MissingPrices.Count>0?"缺价":AkCost>0?"需 AK":Daily<1?"少 · 不稳":Daily<OutputCount?"不稳":"";
        public string Summary=>$"{Name} · {QuantityLabel} · {Category}\n{(MissingPrices.Count>0?"缺价 "+string.Join("、",MissingPrices):$"成本 {Cost:N2} ISK · 收入 {Income:N2} ISK")}\n单击查看兑换详情";
        public double? ProfitPerLp { get; init; }
        public string RatioText { get; init; } = "";
        public double RatioSortKey { get; init; }
        public string RequiredSummary { get; init; } = "";
        public List<LpDetailLine> RequiredItems { get; init; } = [];
        public List<LpDetailLine> BlueprintMaterials { get; init; } = [];
        public List<LpDetailLine> BlueprintProducts { get; init; } = [];
        public string ValuationNote { get; init; } = "";
        public bool UsedCustomPrice { get; init; }
        public List<string> MissingPrices { get; init; } = [];
        public string OutputMode { get; init; } = "buy";
        public string RequiredMode { get; init; } = "sell";
        public double SalesTax { get; init; }
        public double BrokerFee { get; init; }
    }
}
