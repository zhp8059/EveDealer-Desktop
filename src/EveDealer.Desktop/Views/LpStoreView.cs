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
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace EveDealer.Desktop.Views;

public sealed partial class LpStoreView : UserControl
{
    private readonly IHostNavigator _feeHost;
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
        _feeHost=host;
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
        if(_settings.FollowGlobalFees && _salesTaxBox.Tag as string==_salesTaxBox.Text && _brokerFeeBox.Tag as string==_brokerFeeBox.Text)
        {
            var p=SettingsView.Calculation(_services,_feeHost.ActiveCharacterId);
            if(_settings.SalesTax!=p.SalesTaxPercent/100 || _settings.BrokerFee!=p.BrokerFeePercent/100)
            {
                _settings.SalesTax=p.SalesTaxPercent/100;
                _settings.BrokerFee=p.BrokerFeePercent/100;
                ApplySettingsToControls();
                foreach(var corp in _corporations)corp.ShowRate(null);
            }
        }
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
    private long? _lpLimit;
    private bool _invalidLimit, _pricesEdited;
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
        void PricesEdited(object sender, RoutedEventArgs e)
        {
            if(_suppressEvents || _pricesEdited)return;
            _pricesEdited=true;
            _revision++;
            _computedRows=[];
            foreach(var corp in _corporations)corp.ShowRate(null);
            ShowBest();
            ApplyFilters();
            SetStatus("价格设置已更改，请保存并重算。");
        }
        _salesTaxBox.TextChanged+=PricesEdited;
        _brokerFeeBox.TextChanged+=PricesEdited;
        _outputModeCombo.SelectionChanged+=PricesEdited;
        _requiredModeCombo.SelectionChanged+=PricesEdited;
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
                row.UpdateDaily(default,nonMarket:true);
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
            void ApplyVolumes(Dictionary<int,VolumeSample> volumes)
            {
                foreach(var row in _computedRows)
                    if(!row.NonMarket && volumes.TryGetValue(row.TradedId,out var sample))
                        changed |= row.UpdateDaily(sample);
            }
            if(types.Length==0){DisplayChanges();HistoryStatus.Text=Summary("无可查询成交");return;}
            var volumes=await Task.Run(()=>{
                using var db=OpenRead(_services);
                return LoadVolume(db,region,types);
            },token);
            token.ThrowIfCancellationRequested();
            // A cancelled batch may already have committed some of its results.
            ApplyVolumes(volumes);
            var pending=types.Where(id=>!volumes[id].Fresh).ToHashSet();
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
                    catch(Exception ex) when(!cancel.IsCancellationRequested &&
                        (ex is HttpRequestException or IOException or InvalidDataException or JsonException or TimeoutException or OperationCanceledException ||
                         ex is EsiHttpException http && (int)http.StatusCode is not (420 or 429)))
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
                ApplyVolumes(volume);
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
        if(_pricesEdited || _invalidLimit)return;
        int revision=_revision,region=GetPriceRegionId();
        var limit=_lpLimit;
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
                if(!_corpGrid.IsDropDownOpen || _invalidLimit || revision!=_revision || limit!=_lpLimit)return;
                if(corp.Rate!="—")continue;
                var best=await Task.Run(()=>Top(EvaluateOffers(_services,_services.ExtendedStore.ListLpOffers(corp.CorporationId).ToList(),settings,region),limit));
                if(!_invalidLimit && revision==_revision && limit==_lpLimit)corp.ShowRate(best is {Recommended:true}?best.ProfitPerLp:null);
            }
        }
        catch(Exception ex) when(ex is not OutOfMemoryException and not AccessViolationException){SetStatus("军团预估比率暂不可用");}
    }

    private LpOfferComputedRow? Top(List<LpOfferComputedRow> rows,long? limit)
    {
        bool Eligible(LpOfferComputedRow r)=>(limit==null || r.LpCost<=limit) && !r.NonMarket && r.ProfitPerLp>0 && !_notTradable.ContainsKey(r.TradedId);
        return rows.FirstOrDefault(r=>Eligible(r) && r.Recommended)
            ?? rows.FirstOrDefault(r=>Eligible(r) && (r.Daily==null || r.Daily>=r.OutputCount));
    }

    private void ShowBest()
    {
        var top=_invalidLimit || _pricesEdited ? null : Top(_computedRows,_lpLimit);
        StoreCount.Text=$"{_computedRows.Count:N0} 项";
        BestTitle.Text=top switch { {Daily:null}=>"参考 ISK/LP · 缺成交", {Fresh:false}=>"参考 ISK/LP · 成交待核", _=>"最高 ISK/LP" };
        BestValue.Text=top?.ProfitPerLp?.ToString("N0")??"—";
        BestItem.Text=_pricesEdited?"请保存并重算":_invalidLimit?"请核对 LP 上限":top?.Name??(_computedRows.Count==0?"":
            _lpLimit.HasValue && _computedRows.All(r=>r.LpCost>_lpLimit)?"LP 上限不足":"暂无成交充足的正收益报价");
        if(_corpGrid.SelectedItem is LpCorpGridRow corp)corp.ShowRate(top is {Recommended:true}?top.ProfitPerLp:null);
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
                    if(loaded.FollowGlobalFees || !MarketFees.Valid(loaded.SalesTax*100,loaded.BrokerFee*100))
                    {
                        var p=SettingsView.Calculation(_services,_feeHost.ActiveCharacterId);
                        loaded.FollowGlobalFees=true;
                        loaded.SalesTax=p.SalesTaxPercent/100;
                        loaded.BrokerFee=p.BrokerFeePercent/100;
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // 忽略读取失败，使用原版默认设置
        }
        var fees=SettingsView.Calculation(_services,_feeHost.ActiveCharacterId);
        return new LpSettings{FollowGlobalFees=true,SalesTax=fees.SalesTaxPercent/100,BrokerFee=fees.BrokerFeePercent/100};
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
            if(_settings.FollowGlobalFees)SettingsView.SetFees(_services,_feeHost,_salesTaxBox,_brokerFeeBox);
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

        var salesRaw = _salesTaxBox.Text.Trim();
        var brokerRaw = _brokerFeeBox.Text.Trim();
        if (!double.TryParse(salesRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var salesPct) ||
            !double.TryParse(brokerRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var brokerPct))
        {
            error = "销售税和中介费必须是数字（百分数）。";
            return false;
        }

        if (!double.IsFinite(salesPct) || !double.IsFinite(brokerPct) || salesPct < 0 || salesPct + brokerPct >= 100 || brokerPct < 0)
        {
            error = "销售税/中介费应在 0 到 100 之间。";
            return false;
        }

        result = new LpSettings
        {
            OutputPriceMode = outOpt.Mode,
            RequiredPriceMode = reqOpt.Mode,
            FollowGlobalFees=_salesTaxBox.Tag as string==_salesTaxBox.Text && _brokerFeeBox.Tag as string==_brokerFeeBox.Text,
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

        _pricesEdited=false;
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
        if(_pricesEdited){SetStatus("价格设置已更改，请保存并重算。");return;}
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
            if(revision==_revision){_computedRows=[];ShowBest();ApplyFilters();SetStatus($"LP 估值失败 · {ex.Message}");}
        }
    }

    // Verified runs for CCP 24.02 offers and the Caldari Navy store previews.
    internal static int? LicensedRuns(LpOfferRow offer) => offer switch
    {
        {TypeId:98846,Quantity:1,IskCost:375000000,AkCost:0,CorporationId:1000084,LpCost:270000} or
        {TypeId:98846,Quantity:1,IskCost:375000000,AkCost:0,CorporationId:1000179,LpCost:150000} => 5,
        {CorporationId:1000035,AkCost:0} => (offer.OfferId,offer.TypeId,offer.Quantity,offer.LpCost,offer.IskCost) switch
        {
            (19399,17637,1,600000,0) or (4317,17637,1,500000,200000000) or (4318,17637,1,500000,0)
                or (19387,33154,1,250000,0) or (15783,33154,1,200000,100000000) or (4316,17635,1,150000,0) => 1,
            (4323,15932,5,168750,67500000) or (4324,15930,5,135000,54000000) or (4327,15926,5,101250,40500000) => 5,
            _=>null
        },
        _=>null
    };

    internal static (double Profit,double? Ratio) NetValue(double income,double redemption,double required,
        double materials,double? installation,long lp,long ak,bool verified)
    {
        var profit=income-redemption-required-materials-installation.GetValueOrDefault();
        return (profit,verified && installation.HasValue && double.IsFinite(profit) && lp>0 && ak==0 ? profit/lp : null);
    }

    internal static (double? Rate,string Item) BestRate(DesktopServices services, int corp, long balance, string output, string materials,long? pilot=null)
    {
        var cached=services.ExtendedStore.ListLpOffers(corp);
        if(cached.Count==0) return (null,"缺商店缓存");
        var offers=cached.Where(o=>o.LpCost>0 && o.LpCost<=balance).ToList();
        if(offers.Count==0) return (null,cached.Any(o=>o.LpCost>0)?"LP 余额不足":"无 LP 兑换项");
        offers.RemoveAll(o=>o.AkCost!=0);
        if(offers.Count==0) return (null,"另需 AK");
        var fees=SettingsView.Calculation(services,pilot);
        var row=EvaluateOffers(services,offers,new LpSettings{SalesTax=fees.SalesTaxPercent/100,BrokerFee=fees.BrokerFeePercent/100,OutputPriceMode=output,RequiredPriceMode=materials},10000002,includeVolume:false)
            .FirstOrDefault(x=>!x.NonMarket && x.MissingPrices.Count==0 && x.ProfitPerLp is >0);
        return row==null ? (null,"成本待核或无正收益") : (row.ProfitPerLp,$"{row.Name} · 按 LP 可兑 {balance/row.LpCost:N0} 次，余 {balance%row.LpCost:N0} LP");
    }

    private static SqliteConnection OpenRead(DesktopServices services)
    {
        var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=services.Config.DbPath,Mode=SqliteOpenMode.ReadOnly}.ToString());
        db.Open();
        return db;
    }

    private static List<LpOfferComputedRow> EvaluateOffers(DesktopServices _services, List<LpOfferRow> offers, LpSettings settings,int regionId,bool includeVolume=true)
    {
        var outputMode = NormalizeMode(settings.OutputPriceMode, "buy");
        var requiredMode = NormalizeMode(settings.RequiredPriceMode, "sell");
        if(!MarketFees.Valid(settings.SalesTax*100,settings.BrokerFee*100))throw new ArgumentException("销售税及经纪费无效。");
        var salesTax = settings.SalesTax;
        var brokerFee = Math.Clamp(settings.BrokerFee, 0.0, 1.0);

        // 自定义价格优先
        var customPrices = _services.ExtendedStore.GetCustomPriceMap();

        // 收集所有涉及的 type_id
        var offerTypeIds = offers.Where(o => o.TypeId > 0).Select(o => o.TypeId).Distinct().ToList();
        var reqByOffer = new Dictionary<(int,int), List<LpRequiredItemDto>>();
        var allIds = new HashSet<int>(offerTypeIds);

        foreach (var offer in offers)
        {
            var reqs = ParseRequiredItems(offer.RequiredItemsJson);
            if(reqs==null)continue;
            reqByOffer[(offer.CorporationId,offer.OfferId)] = reqs;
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
        HashSet<string> missing=new(StringComparer.Ordinal);
        HashSet<int> fallback=[];

        using var conn=OpenRead(_services);

        LoadTypeMeta(conn, allIds, typeMeta);

        // 找出蓝图类 (category_id == 9) 的制造配方
        var bpTypeIds = typeMeta.Values.Where(t => t.CategoryId == 9).Select(t => t.TypeId).ToList();
        string build=bpTypeIds.Count==0?"":_services.Db.GetSdeMeta("build_number","");
        double installation=0;
        IndustryIndex? index=null;
        if(bpTypeIds.Count>0)
        {
            var p=SettingsView.Calculation(_services);
            index=_services.IndustryStore.Index(enabled:p.IncludeJobCost);
            installation=index.Rate+(p.Facility+p.Alpha+p.Scc)/100;
        }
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
        var asks = outputMode=="sell" || requiredMode=="sell" ? _services.Db.LoadCurrentOrders(regionId,false,out _,allIds) : [];
        var bids = outputMode=="buy" || requiredMode=="buy" ? _services.Db.LoadCurrentOrders(regionId,true,out _,allIds) : [];

        (double UnitPrice, bool IsCustom) GetBasePrice(int typeId, string mode, long quantity, bool purchase)
        {
            if (customPrices.TryGetValue(typeId, out var cp) && cp > 0)
                return (cp, true);

            if(mode is "sell" or "buy")
            {
                var book=(mode=="sell"?asks:bids).GetValueOrDefault(typeId);
                if(book==null)fallback.Add(typeId);
                // 挂单只取报价，立即成交才需要匹配现有数量。
                else if(mode==(purchase?"buy":"sell") || quantity<=0)return (book[0].Price,false);
                else
                {
                    try
                    {
                        var depth=AppraisalService.MatchDepth(book,quantity);
                        if(depth.Covered==quantity)
                            return (purchase?depth.Highest!.Value:depth.Amount/quantity,false);
                        missing.Add($"{TypeName(typeId)} {(purchase?"卖盘":"买盘")}不足，覆盖 {depth.Covered}/{quantity}");
                    }
                    catch(OverflowException){missing.Add("订单金额溢出");}
                    return (0,false);
                }
            }
            marketPrices.TryGetValue(typeId, out var mp);
            double? unit = mode switch
            {
                "adjusted" => PositiveOrNull(mp.Adj) ?? PositiveOrNull(mp.Avg),
                _ => PositiveOrNull(mp.Avg) ?? PositiveOrNull(mp.Adj)
            };
            return (unit ?? 0.0, false);
        }

        (double Price, bool IsCustom) BuyPrice(int typeId,long demand)
        {
            var (basePrice, isCustom) = GetBasePrice(typeId,requiredMode,demand,true);
            if (requiredMode == "buy")
                basePrice *= 1.0 + brokerFee;
            return (basePrice, isCustom);
        }

        (double Price, bool IsCustom) SellPrice(int typeId,long quantity)
        {
            var (basePrice, isCustom) = GetBasePrice(typeId,outputMode,quantity,false);
            // 即时卖给买单也要缴销售税，只有新挂卖单才扣卖方经纪费。
            basePrice *= Math.Max(0.0, 1.0 - salesTax - (outputMode=="sell" ? brokerFee : 0));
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

            fallback.Clear();
            var quantity = Math.Max(0, offer.Quantity);
            var lpCost = Math.Max(0L, offer.LpCost);
            var iskCost = offer.IskCost;
            var akCost = Math.Max(0L, offer.AkCost);

            missing.Clear();
            var reqLines = new List<LpDetailLine>();
            double requiredCost = 0.0;

            if(!reqByOffer.TryGetValue((offer.CorporationId,offer.OfferId),out var reqs))
                missing.Add("兑换材料数据不完整");
            // 同一报价的交付物和制造用料共用一份盘口。
            var demand=reqs?.GroupBy(r=>r.TypeId).ToDictionary(g=>g.Key,g=>g.Sum(r=>(long)r.Quantity))??[];
            if(quantity==0 || iskCost<0 || offer.AkCost<0)missing.Add("报价数据异常");

            var isBlueprint = typeMeta.TryGetValue(offer.TypeId, out var offerMeta) && offerMeta.CategoryId == 9;
            if(offerMeta is null || offerMeta.CategoryId==0)missing.Add("物品类别待核");
            bpMaterialsMap.TryGetValue(offer.TypeId, out var bpMats);
            bpProductsMap.TryGetValue(offer.TypeId, out var bpProds);
            var hasManufacturing = isBlueprint && ((bpMats?.Count ?? 0) > 0 || (bpProds?.Count ?? 0) > 0);

            double income = 0.0;
            double manufacturingCost = 0.0;
            double? jobCost=0;
            if(offer.Quantity<=0 || offer.LpCost<0 || !double.IsFinite(iskCost) || iskCost<0 || offer.AkCost<0)
                missing.Add("报价数量或费用无效");
            var matLines = new List<LpDetailLine>();
            var prodLines = new List<LpDetailLine>();
            string kind;
            string quantityLabel;
            string valuationNote = "";
            bool offerUsedCustomPrice = false;

            if (isBlueprint && (bpMats is not {Count:>0} || bpProds is not {Count:>0}))
                missing.Add("制造配方不完整");
            if (isBlueprint)
            {
                int? licensed=LicensedRuns(offer);
                bool verified=_services.VerifiedLpCopies.TryGetValue((build,offer),out var confirmedRuns);
                var runs=licensed??(verified?confirmedRuns:Math.Max(1,quantity));
                if(!verified && !licensed.HasValue)missing.Add("授权流程待核");
                if(!index!.Reliable)missing.Add(index.Label);
                if(bpMats?.Any(x=>x.Quantity<=0)==true || bpProds?.Any(x=>x.Quantity<=0)==true)missing.Add("配方数量无效");
                if (bpMats is not null)
                {
                    foreach (var mat in bpMats)
                    {
                        var qty = IndustryEngine.CalcRequiredMaterial(mat.Quantity,runs,0,0,false);
                        demand[mat.TypeId]=checked(demand.GetValueOrDefault(mat.TypeId)+qty);
                        var (unitPrice, isCustom) = BuyPrice(mat.TypeId,demand[mat.TypeId]);
                        var cost = unitPrice * qty;
                        manufacturingCost += cost;
                        if(installation>0)
                        {
                            var adjusted=marketPrices.GetValueOrDefault(mat.TypeId).Adj;
                            jobCost=adjusted>0?jobCost+adjusted*mat.Quantity*runs*installation:null;
                        }
                        var name = TypeName(mat.TypeId);
                        matLines.Add(new LpDetailLine(mat.TypeId, name, qty, unitPrice, cost, isCustom));
                        if (unitPrice <= 0) missing.Add(name);
                    }
                }
                if (bpProds is not null)
                {
                    foreach (var prod in bpProds)
                    {
                        var qty = checked(Math.Max(0L, prod.Quantity) * runs);
                        var (unitPrice, isCustom) = SellPrice(prod.TypeId,qty);
                        var val = unitPrice * qty;
                        income += val;
                        var name = TypeName(prod.TypeId);
                        prodLines.Add(new LpDetailLine(prod.TypeId, name, qty, unitPrice, val, isCustom));
                        if (unitPrice <= 0) missing.Add(name);
                    }
                }
                kind = hasManufacturing?"蓝图":"蓝图(无配方)";
                quantity = runs;
                quantityLabel = licensed.HasValue || verified ? $"1 张 × {runs} 流程" : $"假设 {runs} 流程";
                var origin=licensed.HasValue?"已核对报价":verified?"本次手工核实":"暂按兑换数量估算流程";
                valuationNote = $"{origin} · {quantityLabel} · 拷贝 ME 0% / TE 0% · {index.Label}";
                if(!jobCost.HasValue)missing.Add("制造调整价缺失或过期");
            }
            else
            {
                var (unitPrice, isCustom) = SellPrice(offer.TypeId,quantity);
                offerUsedCustomPrice = isCustom;
                income = unitPrice * quantity;
                kind = "物品";
                quantityLabel = $"{quantity} 件";
                if (unitPrice <= 0) missing.Add(TypeName(offer.TypeId));
            }

            foreach(var req in reqs??[])
            {
                var (unitPrice,isCustom)=BuyPrice(req.TypeId,demand[req.TypeId]);
                var cost=unitPrice*req.Quantity;
                requiredCost+=cost;
                var name=TypeName(req.TypeId);
                reqLines.Add(new(req.TypeId,name,req.Quantity,unitPrice,cost,isCustom));
                if(unitPrice<=0)missing.Add(name);
            }
            if(fallback.Count>0)missing.Add("缺有效盘口，替代价仅参考 · "+string.Join("、",fallback.Select(TypeName)));
            var (profit,profitPerLp)=NetValue(income,iskCost,requiredCost,manufacturingCost,jobCost,lpCost,akCost,missing.Count==0);
            if(!double.IsFinite(profit))missing.Add("金额溢出");
            if(hasManufacturing && reqs!=null && matLines.Count>0 && prodLines.Count>0 &&
               reqLines.Concat(matLines).Concat(prodLines).All(x=>x.UnitPrice>0) && lpCost>0 && akCost==0 && double.IsFinite(profit))
            {
                valuationNote+=$" · 未扣安装费 {(income-manufacturingCost-requiredCost-iskCost)/lpCost:N2} ISK/LP";
                if(jobCost.HasValue)valuationNote+=$" · 含安装费试算 {profit/lpCost:N2} ISK/LP";
            }
            var product=prodLines.FirstOrDefault();
            var tradedId=product?.TypeId??offer.TypeId;
            // A blueprint can have no market group while its manufactured product is tradable.
            var nonMarket=(isBlueprint && product==null) || (typeMeta.TryGetValue(tradedId,out var output) && !output.Marketable);
            var ratioText = profitPerLp.HasValue
                ? profitPerLp.Value.ToString("N0")
                : missing.Count>0?"—":akCost>0?"AK":"无LP";

            var reqSummary = string.Join("，", reqLines.Select(x => $"{x.Name}×{x.Quantity}"));

            rows.Add(new LpOfferComputedRow
            {
                CorporationId = offer.CorporationId,
                OfferId = offer.OfferId,
                Offer=hasManufacturing?offer:null,Build=build,
                TypeId = offer.TypeId,
                Name = TypeName(offer.TypeId),
                Category = CategoryName(offerMeta?.CategoryId??0),
                TradedId=tradedId, OutputCount=product?.Quantity??(isBlueprint?0:quantity),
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
                JobCost=jobCost,
                ManufacturingCost = manufacturingCost+jobCost.GetValueOrDefault(),
                ManufacturingCostText = missing.Count==0?FormatCompact(manufacturingCost+jobCost.GetValueOrDefault()):"—",
                Income = income,
                IncomeText = missing.Count==0?FormatCompact(income):"—",
                Profit = profit,
                ProfitText = profitPerLp.HasValue?FormatCompact(profit):"—",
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

        if(includeVolume)
        {
            var volume=LoadVolume(conn,regionId,rows.Where(r=>!r.NonMarket).Select(r=>r.TradedId).Distinct());
            foreach(var row in rows)
                if(volume.TryGetValue(row.TradedId,out var sample))row.UpdateDaily(sample);
        }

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
                    SELECT p.blueprint_type_id, p.product_type_id, p.quantity
                    FROM sde_activity_products p
                    JOIN sde_blueprint_activities a USING (blueprint_type_id,activity)
                    JOIN sde_types t ON t.type_id=p.blueprint_type_id
                    WHERE p.activity='manufacturing' AND p.blueprint_type_id IN ({names})
                      AND t.published=1 AND a.time_seconds>0 AND COALESCE(p.probability,1)=1
                      AND EXISTS (SELECT 1 FROM sde_types outType WHERE outType.type_id=p.product_type_id AND outType.published=1)
                      AND NOT EXISTS (SELECT 1 FROM sde_activity_products other WHERE other.blueprint_type_id=p.blueprint_type_id
                                      AND other.activity=p.activity AND other.product_type_id<>p.product_type_id);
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

    private readonly record struct VolumeSample(double? Daily,bool Fresh);

    private static Dictionary<int,VolumeSample> LoadVolume(SqliteConnection conn,int regionId,IEnumerable<int> allIds)
    {
        var volume=new Dictionary<int,VolumeSample>();
        var now=DateTimeOffset.UtcNow;
        using var cmd=conn.CreateCommand();
        cmd.Parameters.AddWithValue("$region",regionId);
        cmd.Parameters.AddWithValue("$ids",JsonSerializer.Serialize(allIds));
        cmd.Parameters.AddWithValue("$today",now.UtcDateTime.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));
        cmd.CommandText="""
            SELECT i.value, AVG(h.volume), s.fetched, s.expires
            FROM json_each($ids) i
            LEFT JOIN market_history_sync s ON s.region_id=$region AND s.type_id=i.value
            LEFT JOIN market_history h ON h.region_id=$region AND h.type_id=i.value
                AND h.date>=date($today,'-30 days') AND h.date<$today AND h.volume>=0
            GROUP BY i.value
            """;
        using var reader=cmd.ExecuteReader();
        while(reader.Read())
            volume[reader.GetInt32(0)]=new(reader.IsDBNull(1)?null:reader.GetDouble(1),
                !reader.IsDBNull(2) && MarketFreshness.CanReuseHistory(reader.GetInt64(2),reader.GetInt64(3),now));
        return volume;
    }

    private static void LoadMarketPrices(SqliteConnection conn, IEnumerable<int> ids, Dictionary<int, (double? Avg, double? Adj)> target)
    {
        foreach (var chunk in ids.Where(id => id > 0).Distinct().Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var names = BuildInParams(cmd, chunk);
            cmd.CommandText = $"SELECT type_id, average_price, adjusted_price FROM current_market_prices WHERE type_id IN ({names});";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                target[r.GetInt32(0)] = (
                    r.IsDBNull(1) ? null : r.GetDouble(1),
                    r.IsDBNull(2) ? null : r.GetDouble(2));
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
        var invalid=false;
        if (_lpCapCheck.IsChecked == true)
        {
            var raw = _lpCapBox.Text.Trim();
            if (long.TryParse(raw, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var cap)
                && (!raw.Contains(',') || raw==cap.ToString("N0",CultureInfo.InvariantCulture)))
                lpCap=cap;
            else invalid=true;
        }

        if(_lpLimit!=lpCap || _invalidLimit!=invalid)
        {
            _lpLimit=lpCap;
            _invalidLimit=invalid;
            foreach(var corp in _corporations)corp.ShowRate(null);
            ShowBest();
        }
        if(invalid)
        {
            _visibleRows=[];
            Categories.Children.Clear();
            RenderOffers();
            SetStatus("LP 上限须为非负整数，例如 1000 或 1,000。");
            return;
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
            nameof(r.Profit) when !r.ProfitPerLp.HasValue=>null,
            nameof(r.RatioSortKey)=>r.ProfitPerLp,
            nameof(r.Cost) when r.CostText=="—"=>null,
            nameof(r.Income) when r.IncomeText=="—"=>null,
            _=>prop?.GetValue(r)
        };
        var known=filtered.OrderBy(r=>!r.ProfitPerLp.HasValue).ThenBy(r=>SortValue(r)==null);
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

    private void ConfirmTerms(object sender,RoutedEventArgs e)
    {
        if(_offerGrid.SelectedItem is not LpOfferComputedRow {Offer:{} offer} row)return;
        if(!int.TryParse(Licensed.Text,out var runs) || runs<=0 || LicensedRuns(offer).HasValue || offer.Quantity<=0)
        {
            CopyFeedback.Text="请核对本张拷贝的授权流程数";
            return;
        }
        _services.VerifiedLpCopies[(row.Build,offer)]=runs;
        ComputeOffers();
    }

    private void ClearTerms(object sender,RoutedEventArgs e)
    {
        if(_offerGrid.SelectedItem is not LpOfferComputedRow {Offer:{} offer} row)return;
        _services.VerifiedLpCopies.TryRemove((row.Build,offer),out _);
        ComputeOffers();
    }

    private void ShowSelectedDetail()
    {
        if(_offerGrid.SelectedItem is not LpOfferComputedRow row)return;
        _selectedOfferId=row.OfferId;
        CopyTerms.Visibility=Visibility.Collapsed;
        if(row.Offer is {} offer && LicensedRuns(offer)==null)
        {
            CopyTerms.Visibility=Visibility.Visible;
            CopyPrompt.Text="每次兑换按 1 张拷贝计算。请核实授权流程，确认仅本次运行有效。";
            Licensed.Text=_services.VerifiedLpCopies.TryGetValue((row.Build,offer),out var runs)?runs.ToString():"";
        }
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
        else if(row.Category!="蓝图")Add(new(row.TypeId,row.Name,row.Quantity,row.Income/Math.Max(1,row.Quantity),row.Income,row.OutputCustom),false);
        lines.Add(new(0,"LP 商店 ISK","","",FormatCompact(-row.IskCost),true,$"{row.IskCost:N2} ISK"));
        if(row.AkCost>0)lines.Add(new(0,"额外 AK","","",$"−{row.AkCost:N0}",true,"另需 AK，未折算为 ISK"));
        foreach(var item in row.RequiredItems)Add(item,true);
        if(row.BlueprintMaterials.Count>0)
        {
            lines.Add(new(0,$"制造材料 · {row.QuantityLabel}","","","",null,"按兑换流程数汇总",true));
            foreach(var item in row.BlueprintMaterials)Add(item,true);
            lines.Add(new(0,"制造安装费 · 试算","","",row.JobCost is double job?FormatCompact(-job):"待核",true,"按未减免材料调整价计费"));
        }
        DetailLines.ItemsSource=lines;
        CopyFeedback.Text="";
        var notes=new List<string>();
        if(row.AkCost>0)notes.Add("AK 成本未知");
        if(row.LpCost==0)notes.Add("未使用 LP");
        if(row.MissingPrices.Count>0)notes.Add("待核 · "+string.Join("、",row.MissingPrices));
        else if(row.Warning.Length>0)notes.Add(row.Warning);
        if(row.UsedCustomPrice)notes.Add("包含自定义价格");
        if(row.ValuationNote.Length>0)notes.Add(row.ValuationNote);
        if(_lpLimit is long cap && row.LpCost>0)
        {
            long count=cap/row.LpCost;
            if(row.RequiredItems.Count>0 && _host.ActiveCharacterId is long pilot)
            {
                var stock=_services.Characters.ProductionStock(pilot,"character",null);
                foreach(var g in row.RequiredItems.GroupBy(x=>x.TypeId))
                    count=Math.Min(count,stock.GetValueOrDefault(g.Key)/Math.Max(1,g.Sum(x=>x.Quantity)));
                notes.Add($"LP 与当前角色已同步机库交付物上限 {count:N0} 次（跨站需搬运，未核 ISK 和 AK）。");
            }
            else notes.Add($"仅按 LP 上限可兑 {count:N0} 次，未核交付物、ISK 和 AK。");
        }
        notes.Add($"产出按{FindModeOption(row.OutputMode,"buy")} · 材料按{FindModeOption(row.RequiredMode,"sell")}");
        if(row.OutputMode=="buy")notes.Add("即时出售按单次兑换的数量逐档匹配买单。");
        if(row.RequiredMode=="sell")notes.Add("即时采购合并同种交付物与材料，按覆盖全部数量的最高单价预算。");
        notes.Add($"销售税 {row.SalesTax:0.###%} · 出售经纪费 {(row.OutputMode=="sell"?row.BrokerFee:0):0.###%} · 采购经纪费 {(row.RequiredMode=="buy"?row.BrokerFee:0):0.###%}");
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
        "成本包括兑换 ISK、所需物品、蓝图材料及安装费。商店蓝图按 ME 0%、TE 0% 拷贝计算，流程待核时只列试算，不参加推荐。出售均扣销售税，挂卖单与挂买单采购另计经纪费。自定义价优先，缺盘口的替代价仅供参考。即时采购按整单预算，即时出售逐档计算，数量不足时排除推荐。缺价、另需 AK 或不花 LP 时不计算 ISK/LP。\n\n"+
        "成交自动更新，仅处理当前页缺失或已过期的商品，蓝图看制造产物。不可在市场交易的物品会跳过，不计入最高收益推荐。日均按近 30 个完整 UTC 日中有记录的日期计算。少表示日均不足 1 件，不稳表示日均不足一次兑换产量。横线表示缺数据。\n\n"+
        "最高比率在 LP 上限内优先取日均能消化一次兑换的正收益商品，搜索和分类只筛选表格。成交历史缺失、未核实或过期时仅列参考值，不计入军团推荐。单击查看详情并复制材料。",
        "忠诚点商店",MessageBoxButton.OK,MessageBoxImage.Information);

    private void SetStatus(string message)
    {
        _footerText.Text=message;
        if(Drawer.IsVisible)CopyFeedback.Text=message;
    }

    // ------------------------------------------------------------------
    // 辅助函数
    // ------------------------------------------------------------------
    private static List<LpRequiredItemDto>? ParseRequiredItems(string json)
    {
        try
        {
            var items=JsonSerializer.Deserialize<List<LpRequiredItemDto>>(json, JsonOptions);
            return items?.All(i=>i is { TypeId:>0, Quantity:>0 })==true ? items : null;
        }
        catch(JsonException) { return null; }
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
        public bool FollowGlobalFees {get;set;}
        public double SalesTax { get; set; } = 0.075;
        public double BrokerFee { get; set; } = 0.03;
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
        public LpOfferRow? Offer {get;init;}
        public string Build {get;init;}="";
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
        public double? JobCost {get;init;}
        public double ManufacturingCost { get; init; }
        public string ManufacturingCostText { get; init; } = "";
        public double Income { get; init; }
        public string IncomeText { get; init; } = "";
        public double Profit { get; init; }
        public string ProfitText { get; init; } = "";
        public string Category {get;init;}="";
        public double Cost=>RequiredCost+ManufacturingCost+IskCost;
        public string CostText=>MissingPrices.Count>0?"—":FormatCompact(Cost);
        public bool Loss=>ProfitPerLp<0;
        public int TradedId {get;init;}
        public long OutputCount {get;init;}
        public bool NonMarket {get;set;}
        public double? Daily {get;private set;}
        public bool Fresh {get;private set;}
        public bool Recommended=>Fresh && Daily>=OutputCount && !NonMarket && ProfitPerLp>0;
        public event PropertyChangedEventHandler? PropertyChanged;
        public bool UpdateDaily(VolumeSample sample,bool nonMarket=false)
        {
            if(Daily==sample.Daily && Fresh==sample.Fresh && NonMarket==nonMarket)return false;
            NonMarket=nonMarket;
            Daily=sample.Daily;
            Fresh=sample.Fresh;
            PropertyChanged?.Invoke(this,new(nameof(DailyText)));
            PropertyChanged?.Invoke(this,new(nameof(Warning)));
            return true;
        }
        public string DailyText=>NonMarket?"不可交易":Daily?.ToString("N0")??"—";
        public double Share {get;set;}
        public bool OutputCustom {get;init;}
        public string Title=>Category=="蓝图"?$"{Name} · {QuantityLabel}":Quantity>1?$"{Name} ×{Quantity:N0}":Name;
        public string Suffix=>Category=="蓝图"?QuantityLabel:Quantity>1?$"×{Quantity:N0}":"";
        public string EmptyMaterials=>RequiredItems.Count==0?"—":"";
        public string Warning=>AkCost>0?"需 AK":LpCost==0?"无 LP":MissingPrices.Any(x=>x.Contains("盘不足"))?"深度不足":MissingPrices.Count>0?(Kind.StartsWith("蓝图")?"待核":"缺价"):NonMarket?"不可交易":
            Daily==null?"缺成交 · 仅参考":Daily<1?"少 · 不稳":Daily<OutputCount?"成交不足":!Fresh?"成交待核 · 仅参考":"";
        public string Summary=>$"{Name} · {QuantityLabel} · {Category}\n{(MissingPrices.Count>0?"待核 "+string.Join("、",MissingPrices):$"成本 {Cost:N2} ISK · 收入 {Income:N2} ISK")}\n单击查看兑换详情";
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
