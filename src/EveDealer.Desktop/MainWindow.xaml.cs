using MaoshaPort.Auth;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EveDealer.Core.Configuration;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using EveDealer.Desktop.Views;

namespace EveDealer.Desktop;

public interface IHostNavigator
{
    long? ActiveCharacterId { get; }
    Task RunTaskAsync(string title, Func<IProgress<(string Message, double Percent)>, CancellationToken, Task> work, bool refreshSnapshots = false);
    Task RunReadAsync(string title, Func<IProgress<(string Message, double Percent)>, CancellationToken, Task> work, bool refreshSnapshots = false, string? resourceKey = null)
        => RunTaskAsync(title, work, refreshSnapshots);
    void NavigateTo(string routeKey);
    void PlanBlueprint(int typeId,string label,int me,int te);
    void PlanBlueprint(int typeId,string label,int me,int te,int? runs)=>PlanBlueprint(typeId,label,me,te);
    void CalculateBlueprint(int typeId,string source,int me,int te,int? copyRuns) => NavigateTo("蓝图计算");
    void UpdateRouteBadge(int originRegion, int destRegion);
    void OpenLegacyWorkbench() { }
}

public partial class MainWindow : Window, IHostNavigator
{
    private readonly DesktopServices _services;
    private readonly Dictionary<string, UserControl> _viewCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedRoutes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action> _pendingPilot = new(StringComparer.Ordinal);
    private readonly Stack<string> _history = new();
    private string? _currentRoute;
    private bool _isInitializing = true;
    private int _navVersion;
    private volatile Task? _startupPrices;
    private readonly System.Collections.ObjectModel.ObservableCollection<Operation> _operations = new();
    private sealed class Operation(string title, CancellationTokenSource cancel, bool startup, bool login, string? key)
    {
        public readonly CancellationTokenSource Cancel = cancel;
        public readonly bool Startup = startup, Login = login, Exclusive = !startup && !login && key == null;
        public bool Waiting;
        public readonly string? Key = key;
        public readonly TaskCompletionSource? Ready = key == null ? null : new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (string Message, double Percent) Progress = (title, 0);
        public string? Detail;
        public string Title { get; } = title;
        public override string ToString() => Title;
    }

    public MainWindow(DesktopServices services)
    {
        _services = services;
        InitializeComponent();
        LoginButton.ToolTip = AppConfig.LoginNotice;
        ItemsView.AttachSuggestions(GlobalSearchBox,services,ExecuteGlobalSearch);
        TaskSelector.ItemsSource = _operations;
        SizeChanged += (_, args) => FitWindow(args.NewSize);

        if (services.RestoreStatus is string status) TaskLabel.Text = status;
        DarkThemeCheck.IsChecked = _services.Config.DarkTheme;
        CompactRowsCheck.IsChecked = _services.Config.CompactRows;
        RefreshCharactersDropdown();
        observations.Tick+=SampleIntel;
        UpdateRouteBadge(_services.Config.DefaultOriginRegion, _services.Config.DefaultDestinationRegion);

        CharacterCombo.SelectionChanged+=(_,_)=>{
            if(!_bindingCharacters && CharacterCombo.SelectedIndex>=0) CharacterChanged();
        };
        _isInitializing = false;
        SelectNavByTag("home");
        NavigateTo("home", recordHistory: false, selectTreeItem: false, immediate: false);
        Activated += (_, _) =>
        {
            if (checkAgain && !checking) RefreshDbStatus();
            QueuePending(this,_currentRoute);
        };
        Loaded += async (_, _) =>
        {
            if(SuppressStartupAutomation){RefreshDbStatus();return;}
            await StartAfterUpdateAsync(ReleaseUpdate.Check,release=>UpdateAsync(false,release),async ()=>
            {
                CheckIntel();
                if(!await TryRunStartupMarketSyncAsync())RefreshDbStatus();
            });
        };
    }

    internal bool SuppressStartupAutomation { get; set; }

    internal async Task<bool> TryRunStartupMarketSyncAsync()
    {
        if (SuppressStartupAutomation || _closing || !StartupMarketSync.ReadAutoSyncPreference(_services.Config.DataDirectory))
            return false;
        if (_awaitingUpdate || _operations.Any(op => op.Startup || op.Exclusive)) return false;
        await RunWorkAsync("启动自动同步行情、角色、军团与今日净值", async (p, ct) =>
        {
            var app=Application.Current as App;
            await Task.Run(() => StartupMarketSync.RunStartupAsync(_services.MarketSync, _services.Sde,
                _services.Db, _services.Config.DataDirectory, p, ct,
                (quotes,stage,token) => {
                    _startupPrices=quotes;
                    return _services.CharacterSync.SyncSignedInAsync(_services.Extended,null,quotes,stage,token,_services.Corporations);
                },stage=>app?.RecordStage(stage)), ct);
        }, refreshSnapshots: true, startup:true);
        return true;
    }

    private async Task LoginPricesAsync(CancellationToken ct)
    {
        if (_startupPrices is { IsCanceled:false, IsFaulted:false } startup)
        {
            try { await startup.WaitAsync(ct); return; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        try
        {
            var quotes = _services.MarketSync.SyncPlexAsync(ct);
            var global = StartupMarketSync.FreshAt(_services.Db.GetGlobalPricesUpdatedAt(),DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                ? Task.CompletedTask : _services.MarketSync.SyncGlobalPricesAsync(ct);
            await Task.WhenAll(quotes,global);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* The snapshot reports gaps in cached prices. */ }
    }

    private T GetOrCreateView<T>(string key, Func<T> factory) where T : UserControl
    {
        if (_viewCache.TryGetValue(key, out var existing) && existing is T typed)
            return typed;
        var created = factory();
        BusinessWorkspace.Attach(key,created,NavTree,this);
        _viewCache[key] = created;
        return created;
    }

    internal void ShowStar(long id)
    {
        const string key="星图与跳跃";
        NavigateToImmediate(key);
        if(_viewCache.GetValueOrDefault(key) is PortalView portal)portal.FocusStar(id);
    }

    private readonly Dictionary<string,Window> _floating = new();
    private readonly Dictionary<string, Size> _floatingSizes = new();
    private static string WindowKey(string route) => route is "refining" or "smelting" ? "appraisal" : route;
    private bool _closing;
    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        observations.Stop();
        _updateCheck.Cancel();
        _membership?.Cancel();
        foreach (var op in _operations.ToArray()) op.Cancel.Cancel();
        foreach (var window in _floating.Values.ToArray()) window.Close();
        base.OnClosed(e);
    }

    internal void Detach(object? sender, RoutedEventArgs e)
    {
        if (_currentRoute is not string route || PageHost.Content is not UserControl page) return;
        if (route == "home") { StatusText.Text = "先打开要拆出的业务页面"; return; }
        if (!_loadedRoutes.Contains(route) && page is not AppraisalView) NavigateToImmediate(route);
        var key = WindowKey(route);
        var size = _floatingSizes.GetValueOrDefault(key, new Size(960, 760));
        var title = page is AppraisalView ? "精炼配矿、化矿计算与物资估价" : (NavTree.SelectedItem as TreeViewItem)?.Header as string ?? route;
        var window = new Window { Title = $"EVE  ·  {title}", Width=size.Width, Height=size.Height, MinWidth=460, MinHeight=420,
            Tag=this, ShowInTaskbar=ShowInTaskbar, Opacity=Opacity };
        var panel = new DockPanel();
        var back = new Button { Content="↙  合回主窗", HorizontalAlignment=HorizontalAlignment.Right, Margin=new Thickness(6) };
        DockPanel.SetDock(back,Dock.Top);
        panel.Children.Add(back);
        back.Click += (_,_) => window.Close();
        window.SetResourceReference(BackgroundProperty, "AppBgBrush");
        window.Closing += (_, _) =>
        {
            var bounds = window.RestoreBounds;
            if (!_closing && !bounds.IsEmpty && bounds.Width >= window.MinWidth && bounds.Height >= window.MinHeight)
                _floatingSizes[key] = bounds.Size;
        };
        window.Activated+=(_,_)=>QueuePending(window,key);
        window.Closed += (_,_) => {
            panel.Children.Remove(page);
            _floating.Remove(key);
            if(_pendingViews.Remove(key))_loadedRoutes.Remove(route);
            if (_closing) return;
            NavigateTo(page is AppraisalView tabs ? tabs.SelectedRoute : route);
            if (WindowState == WindowState.Minimized) WindowState=WindowState.Normal;
            Activate();
        };
        _floating.Add(key,window);
        PageHost.Content=null;
        PageHost.UpdateLayout();
        panel.Children.Add(page);
        window.Content=panel;
        window.PreviewKeyDown+=(_,args)=>{
            if(args.Key==Key.D && Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift))
            {args.Handled=true;if (!args.IsRepeat) window.Close();}
        };
        window.Show();
        NavigateTo("home",false);
    }

    private Dealer.Shell? _workbench;

    public void OpenLegacyWorkbench() => OnWorkbench(this, new RoutedEventArgs());

    private void OnWorkbench(object sender, RoutedEventArgs e)
    {
        if (_workbench == null)
        {
            _workbench = Dealer.Shell.Create(_services.Config);
            _workbench.Owner = this;
            _workbench.Closed += (_,_) => _workbench = null;
            _workbench.Show();
        }
        else
        {
            if (_workbench.WindowState == WindowState.Minimized) _workbench.WindowState = WindowState.Normal;
            _workbench.Activate();
        }
    }

    private sealed record Pilot(long? Id,string Label)
    {
        public override string ToString()=>Label;
    }
    private bool _bindingCharacters;
    public long? ActiveCharacterId => (CharacterCombo.SelectedItem as Pilot)?.Id;

    internal void RefreshCharactersDropdown(long? preferred=null,bool refreshIntel=false)
    {
        var old=ActiveCharacterId;
        var pilots=_services.Db.ListPilots().Select(t=>new Pilot(t.CharacterId,$"{t.CharacterName} ({t.CharacterId})")).ToList();
        if(pilots.Count==0)pilots.Add(new(null,"（未登录）"));
        _bindingCharacters=true;
        try
        {
            if(CharacterCombo.ItemsSource is List<Pilot> previous && previous.SequenceEqual(pilots))
                pilots=previous;
            else CharacterCombo.ItemsSource=pilots;
            CharacterCombo.SelectedItem=pilots.Find(x=>x.Id==(preferred??old))??pilots[0];
        }
        finally{_bindingCharacters=false;}
        if(_isInitializing){ShowIntel(false);return;}
        CheckIntel(refreshIntel || preferred.HasValue);
        if(old!=ActiveCharacterId)CharacterChanged();
    }

    internal void ClearPilotPages()
    {
        if(_viewCache.GetValueOrDefault("pilot-hub") is PilotHubView hub)hub.ClearPrivatePages();
    }

    private void CharacterChanged()
    {
        foreach (var (route, view) in _viewCache.ToArray())
        {
            Action? select = view switch
            {
                PilotDataView privateView => privateView.EnsurePilot,
                PlanetsView pi => pi.SelectActive,
                DashboardView dash => dash.RefreshStats,
                BlueprintCalcView calc => ()=>{calc.RefreshFees();calc.RefreshData();},
                PlannerView planner => planner.RefreshData,
                BatchView batch => batch.RefreshData,
                TradeView trade => trade.RefreshFees,
                ProfitRankView rank => rank.RefreshFees,
                ProductAnalysisView analysis => analysis.RefreshFees,
                LpStoreView lp => lp.RefreshData,
                ContractsView contracts => contracts.RefreshData,
                OverviewView overview => overview.SelectActive,
                PilotHubView hub => hub.SelectActive,
                WealthView wealth => wealth.SelectActive,
                InventoryView inventory => inventory.SelectActive,
                CorpDirectorView corp => corp.SelectActive,
                IndustryJobsView jobs => jobs.SelectActive,
                AssetsLocationView locations => locations.SelectActive,
                HoldingsView holdings => holdings.SelectActive,
                _ => null
            };
            if (select == null) continue;
            if (route == _currentRoute || _floating.ContainsKey(route))
                select();
            else
                _pendingPilot[route] = select;
        }
    }
    private bool checking, checkAgain;
    private async void RefreshDbStatus()
    {
        if (_closing) return;
        if (checking || !IsActive)
        {
            checkAgain=true;
            if (!checking) DbStatusLabel.Text="等待数据库检查";
            return;
        }
        checking=true;
        string check;
        do
        {
            checkAgain=false;
            try { check=await Task.Run(_services.Db.QuickCheck); }
            catch(Exception ex) { check=PublicIntel.DisplayError(ex); }
        } while (checkAgain && !_closing && IsActive);
        checking=false;
        if (_closing) return;
        _services.LastDbCheck=$"{check} · {DateTime.Now:HH:mm:ss}";
        if (_viewCache.TryGetValue("设置",out var page) && page is SettingsView {IsVisible:true} settings)
            settings.DisplayIntegrity(_services.LastDbCheck);
        DbStatusLabel.ToolTip=_services.LastDbCheck;
        DbStatusLabel.Text = check.Equals("ok", StringComparison.OrdinalIgnoreCase) ? "数据库正常" : $"数据库异常：{check}";
    }

    private void OnCompactRowsChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        ((App)Application.Current).ApplyRowDensity(CompactRowsCheck.IsChecked == true);
    }

    private void OnThemeCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        ((App)Application.Current).ApplyTheme(DarkThemeCheck.IsChecked == true);
    }

    bool narrow, shortWindow;

    void FitWindow(Size size)
    {
        bool compact = size.Width < 1150;
        if (compact != narrow)
        {
            narrow = compact;
            NavColumn.Width = new GridLength(narrow ? 0 : 210);
            NavTools.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
            ShowNavigation(false);
        }
        bool shortLayout = size.Height < 720;
        Brand.Width = compact ? 148 : shortLayout ? 164 : 204;
        Brand.Height = compact ? 40 : shortLayout ? 44 : 55;
        if (shortLayout == shortWindow) return;
        shortWindow = shortLayout;
        HeaderRow.Height = new GridLength(shortWindow ? 50 : 64);
        TopBar.Padding = shortWindow ? new Thickness(10, 2, 10, 2) : new Thickness(14, 4, 14, 4);
        TaskRow.Height = new GridLength(shortWindow ? 0 : 28);
        Grid.SetRow(TaskBar, shortWindow ? 3 : 2);
        TaskBar.HorizontalAlignment = shortWindow ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        TaskBar.Width = shortWindow ? 380 : double.NaN;
        TaskSelector.Width = shortWindow ? 115 : 162;
        TaskLabel.MaxWidth = shortWindow ? 210 : double.PositiveInfinity;
        StatusBar.Margin = new Thickness(shortWindow ? 380 : 0, 0, 0, 0);
    }

    void ShowNavigation(bool open)
    {
        bool restoreFocus = narrow && !open && Navigation.IsKeyboardFocusWithin;
        Navigation.Visibility = !narrow || open ? Visibility.Visible : Visibility.Collapsed;
        NavShade.Visibility = narrow && open ? Visibility.Visible : Visibility.Collapsed;
        if (open && NavTree.SelectedItem is TreeViewItem current)
        {
            Navigation.UpdateLayout();
            current.BringIntoView();
            current.Focus();
        }
        else if (restoreFocus) MenuButton.Focus();
    }

    internal void VerifyNavigation()
    {
        if (!narrow) return;
        var before = PageHost.Content;
        var width = PageHost.ActualWidth;
        MenuButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UpdateLayout();
        if (!Navigation.IsVisible || !NavShade.IsVisible || width != PageHost.ActualWidth)
            throw new InvalidDataException("窄窗导航遮罩异常");
        MenuButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UpdateLayout();
        if (Navigation.IsVisible || NavShade.IsVisible || PageHost.Content != before)
            throw new InvalidDataException("窄窗导航关闭后页面发生变化");
    }

    void ToggleNavigation(object sender, RoutedEventArgs e)
    {
        ShowNavigation(!Navigation.IsVisible);
        e.Handled = true;
    }

    void FinishNavigation(object sender, MouseButtonEventArgs e)
    {
        if (!narrow) return;
        for (var node = e.OriginalSource as DependencyObject; node is System.Windows.Media.Visual; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not TreeViewItem item) continue;
            if (item.Tag is string) ShowNavigation(false);
            break;
        }
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (_awaitingUpdate) return;
        if (narrow && e.Key == Key.B && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (!e.IsRepeat) ToggleNavigation(sender, e);
            e.Handled = true;
        }
        else if (narrow && Navigation.IsVisible && (e.Key == Key.Escape ||
                 e.Key == Key.Enter && Keyboard.FocusedElement is TreeViewItem { Tag: string }))
        {
            ShowNavigation(false);
            MenuButton.Focus();
            e.Handled = true;
        }
        else if(e.Key==Key.L && Keyboard.Modifiers==ModifierKeys.Control)
        {
            if (narrow) ShowNavigation(false);
            GlobalSearchBox.Focus(); GlobalSearchBox.SelectAll(); e.Handled=true;
        }
        else if(e.Key==Key.D && Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift))
        {
            if(!e.IsRepeat)Detach(sender,e);
            e.Handled=true;
        }
        else if(e.SystemKey==Key.Home && Keyboard.Modifiers==ModifierKeys.Alt)
        {
            NavigateTo("home");e.Handled=true;
        }
        else if ((e.Key==Key.System?e.SystemKey:e.Key) == Key.Left && (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt)
        {
            OnNavigateBack(sender, e);
            e.Handled = true;
        }
    }

    private void OnGlobalSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ExecuteGlobalSearch();
    }

    private void OnGlobalSearchClick(object sender, RoutedEventArgs e) => ExecuteGlobalSearch();

    private void ExecuteGlobalSearch()
    {
        var itemsView = GetOrCreateView("物品", () => new ItemsView(_services, this));
        itemsView.SearchWith(GlobalSearchBox.Text.Trim());
        // SearchWith already populated the page. Mark it loaded so navigation does not schedule a second RefreshList query.
        _loadedRoutes.Add("物品");
        SelectNavByTag("物品");
        NavigateTo("物品");
    }

    internal async Task<int> VerifyFirstGlobalSearchAsync(string query)
    {
        _viewCache.Remove("物品");
        _loadedRoutes.Remove("物品");
        GlobalSearchBox.Text=query;
        ExecuteGlobalSearch();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Task.Delay(80);
        if(_viewCache.TryGetValue("物品",out var view) && view is ItemsView items)return items.SearchQueryCount;
        throw new InvalidDataException("全局搜索未打开物品页");
    }

    internal async Task<int> VerifyFloatingItemsGlobalSearchAsync(string query)
    {
        if(_floating.ContainsKey("物品"))throw new InvalidDataException("浮动物品探针已存在");
        NavigateToImmediate("物品");
        if(PageHost.Content is not ItemsView items || !ReferenceEquals(items,_viewCache.GetValueOrDefault("物品")))
            throw new InvalidDataException("浮动物品搜索验证前未打开物品页");
        Detach(null,new RoutedEventArgs());
        if(!_floating.TryGetValue("物品",out var floating) || floating.Content is not DockPanel panel || !panel.Children.Contains(items))
            throw new InvalidDataException("物品页未进入独立浮窗");
        int before=items.SearchQueryCount;
        GlobalSearchBox.Text=query;
        ExecuteGlobalSearch();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Task.Delay(80);
        int executed=items.SearchQueryCount-before;
        if(!floating.IsVisible || !_floating.ContainsKey("物品"))throw new InvalidDataException("浮动物品窗口未保持打开");
        floating.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if(!ReferenceEquals(PageHost.Content,items))throw new InvalidDataException("浮动物品窗口关闭后未合回原实例");
        return executed;
    }

    internal void BindLoginButton(Button button)
    {
        button.SetBinding(ContentControl.ContentProperty, new System.Windows.Data.Binding("Content") { Source = LoginButton });
        button.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("IsEnabled") { Source = LoginButton });
        button.ToolTip = AppConfig.LoginNotice;
    }

    internal void SetLoginStage(CancellationToken token, EveLoginStage stage)
    {
        if (_closing || token.IsCancellationRequested ||
            _operations.FirstOrDefault(op => op.Login && op.Cancel.Token == token) is not {} login) return;
        login.Waiting = stage == EveLoginStage.Waiting;
        LoginButton.Content = login.Waiting ? "取消登录" : "验证中";
        LoginButton.IsEnabled = login.Waiting;
        login.Progress = stage switch
        {
            EveLoginStage.Waiting => ("等待网页授权（5 分钟）· 已关网页可点「取消登录」后重试", 20),
            EveLoginStage.Exchange => ("已收到回调，正在换取令牌…", 25),
            _ => ("正在验证 EVE 身份…", 30)
        };
        if (TaskSelector.SelectedItem == login) ShowTask(login);
    }

    private async void OnLoginEve(object sender, RoutedEventArgs e) => await LoginEveAsync(this);

    internal Task LoginEveAsync(Window owner)
    {
        if (_operations.FirstOrDefault(op => op.Login && op.Waiting) is {} waiting)
        {
            TaskSelector.SelectedItem = waiting;
            OnCancelTask(this, new RoutedEventArgs());
            return Task.CompletedTask;
        }
        return RunWorkAsync("EVE SSO 登录", async (p, ct) =>
        {
            var app=Application.Current as App;
            app?.RecordStage("login certificate begin");
            p.Report(("正在检查授权范围和本机 HTTPS 证书…", 5));
            if(!await SettingsView.PrepareLoginAsync(_services,owner,ct))throw new OperationCanceledException();
            ct.ThrowIfCancellationRequested();
            app?.RecordStage("login certificate verified");
            p.Report(("正在获取 EVE 登录配置…", 15));
            var rec = await Task.Run(() => _services.Sso.LoginInteractiveAsync(ct, stage =>
            {
                app?.RecordStage($"login {stage}");
                Dispatcher.InvokeAsync(() => SetLoginStage(ct, stage));
            }), ct);
            LoginButton.Content = "同步中";
            app?.RecordStage("login sync begin");
            RefreshCharactersDropdown(rec.CharacterId);
            ClearPilotPages();
            p.Report(($"已登录 {rec.CharacterName} · 正在同步角色与今日净值", 35));
            string result;
            try
            {
                result = await Task.Run(async () =>
                {
                    var prices=LoginPricesAsync(ct);
                    var sync=_services.CharacterSync.SyncSignedInAsync(_services.Extended,rec.CharacterId,prices,p,ct);
                    await Task.WhenAll(prices,sync);
                    return await sync;
                },ct);
            }
            catch(Exception) when(!ct.IsCancellationRequested)
            {
                throw new InvalidDataException("登录成功，授权已保存。首次同步未完成，请点击「刷新数据」重试。");
            }
            app?.RecordStage("login sync end");
            SetTaskDetail(ct,result);
            p.Report(($"已登录 {rec.CharacterName} · {result}",100));
        }, refreshSnapshots:true, login:true);
    }

    private async void OnRefreshData(object sender, RoutedEventArgs e)
    {
        if (!RefreshDataButton.IsEnabled) return;
        RefreshDataButton.IsEnabled = false;
        try { await RunReadAsync("刷新数据", RefreshAllAsync, refreshSnapshots:true); }
        finally { RefreshDataButton.IsEnabled = true; }
    }

    private async Task RefreshAllAsync(IProgress<(string Message, double Percent)> p, CancellationToken ct)
    {
        var report=await Task.Run(async () =>
        {
            var notes=new List<string>();
            var (done,total)=await _services.CharacterSync.SyncPilotsAsync(notes,p,ct,_services.MarketSync);
            var message=$"刷新结束 · 已处理 {done}/{total} 个角色";
            if(notes.Count>0) message+=$" · {notes.Count} 项提示 · {notes[0]}";
            return (message,notes);
        },ct);
        SetTaskDetail(ct,string.Join(Environment.NewLine,report.notes));
        p.Report((report.message,100));
    }

    private void OnOpenSyncDetails(object sender, RoutedEventArgs e)
    {
        SelectNavByTag("设置");
        NavigateTo("设置");
    }

    private void OnNavigateBack(object sender, RoutedEventArgs e)
    {
        if (_history.Count == 0) return;
        var prev = _history.Pop();

        NavigateTo(prev, recordHistory: false);
    }

    private void OnNavTreePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject dep) return;
        // 如果点击的是折叠箭头 ToggleButton 本身，交给 WPF 默认处理
        DependencyObject? cur = dep;
        while (cur is not null && cur is not TreeViewItem)
        {
            if (cur is System.Windows.Controls.Primitives.ToggleButton)
                return;
            cur = VisualTreeHelper.GetParent(cur);
        }

        if (cur is TreeViewItem tvi && tvi.HasItems && tvi.Tag is null)
        {
            tvi.IsExpanded = !tvi.IsExpanded;
            e.Handled = true;
        }
    }

    private void OnNavSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_isInitializing) return;
        if (e.NewValue is TreeViewItem item && item.Tag is string tag)
            NavigateTo(tag, recordHistory: true, selectTreeItem: false, immediate: false);
    }

    public void CalculateBlueprint(int typeId,string source,int me,int te,int? copyRuns)
    {
        NavigateToImmediate("蓝图计算");
        if(_viewCache["蓝图计算"] is BlueprintCalcView calculator)
            calculator.UseBlueprint(typeId,source,me,te,copyRuns);
    }

    public void PlanBlueprint(int typeId,string label,int me,int te)=>PlanBlueprint(typeId,label,me,te,null);

    public void PlanBlueprint(int typeId,string label,int me,int te,int? runs)
    {
        NavigateToImmediate("生产规划");
        if(_viewCache["生产规划"] is PlannerView planner)planner.SelectBlueprintInstance(typeId,label,me,te,runs);
    }

    public void NavigateTo(string routeKey)
    {
        NavigateTo(routeKey, recordHistory: true, selectTreeItem: true, immediate: false);
    }

    public void NavigateToImmediate(string routeKey)
    {
        NavigateTo(routeKey, recordHistory: true, selectTreeItem: true, immediate: true);
    }

    private void NavigateTo(string routeKey, bool recordHistory, bool selectTreeItem = true, bool immediate = false)
    {
        if(routeKey=="pilot-contracts")
        {
            NavigateTo("pilot-hub",recordHistory,selectTreeItem,immediate:true);
            if(_viewCache.GetValueOrDefault("pilot-hub") is PilotHubView hub)hub.Go("合同");
            return;
        }
        if (routeKey=="character-profile")routeKey="pilot-hub";
        if (Restricted(routeKey) && !IntelVisible){SelectNavByTag(_currentRoute??"home");return;}
        if (_floating.TryGetValue(WindowKey(routeKey), out var floating))
        {
            if (routeKey is "refining" or "smelting" or "appraisal" && _viewCache["appraisal"] is AppraisalView tabs)
                tabs.SelectTab(AppraisalView.RouteTab(routeKey));
            if (floating.WindowState == WindowState.Minimized) floating.WindowState = WindowState.Normal;
            floating.Activate();
            SelectNavByTag(_currentRoute ?? "home");
            return;
        }
        if (selectTreeItem)
            SelectNavByTag(routeKey);

        if (recordHistory && !string.IsNullOrEmpty(_currentRoute) && _currentRoute != routeKey)
            _history.Push(_currentRoute);
        if(_currentRoute is {} old && old!=routeKey && !_floating.ContainsKey(old) && _pendingViews.Remove(old))
            _loadedRoutes.Remove(old);
        _currentRoute = routeKey;

        var version = ++_navVersion;
        var needsRefresh = immediate || !_loadedRoutes.Contains(routeKey);
        Action? deferredRefresh = null;

        void Schedule(Action refresh)
        {
            if (_pendingPilot.Remove(routeKey, out var select))
            {
                select();
                // These two selectors only filter existing rows. Sync may have invalidated the rows too.
                if (PageHost.Content is not (AssetsLocationView or HoldingsView))
                {
                    _loadedRoutes.Add(routeKey);
                    return;
                }
            }
            if (!needsRefresh) return;
            void Run() { _pendingViews.Remove(routeKey); refresh(); _loadedRoutes.Add(routeKey); }
            if (immediate) Run();
            else deferredRefresh = Run;
        }

        switch (routeKey)
        {
            case "战场复盘":
                PageHost.Content = GetOrCreateView(routeKey, () => new BattleView(_services));
                StatusText.Text = "战况情报 · 战场复盘";
                break;
            case "工业系数":
            case "主权":
                PageHost.Content = GetOrCreateView(routeKey, () => new UniverseView(_services,routeKey=="主权",routeKey=="主权"?this:null));
                StatusText.Text = $"战况情报 · {routeKey}";
                break;
            case "叛乱":
            case "萨沙入侵":
            case "势力战争":
                PageHost.Content = GetOrCreateView(routeKey, () => new CombatView(_services.Portal, this, routeKey));
                StatusText.Text = $"战况情报 · {routeKey}";
                break;
            case "定向扫描":
            case "星图与跳跃":
                PageHost.Content = GetOrCreateView(routeKey, () => new PortalView(_services.Portal, this, routeKey));
                StatusText.Text = $"战况情报 · {routeKey}";
                break;
            case "home":
                var dash = GetOrCreateView("home", () => new DashboardView(_services, this));
                PageHost.Content = dash;
                StatusText.Text = "功能模块：综合驾驶舱";
                Schedule(dash.RefreshAfterSync);
                break;
            case "物品":
                var items = GetOrCreateView("物品", () => ItemsView.OpenCatalog(_services, this));
                PageHost.Content = items;
                StatusText.Text = "物品数据库";
                Schedule(immediate?items.RefreshList:items.ShowCatalog);
                break;
            case "蓝图计算":
                var bpCalc = GetOrCreateView("蓝图计算", () => new BlueprintCalcView(_services, this));
                PageHost.Content = bpCalc;
                StatusText.Text = "工业生产：蓝图计算";
                Schedule(bpCalc.RefreshData);
                break;
            case "blueprint-library":
                var bpLib = GetOrCreateView("blueprint-library", () => new BlueprintLibraryView(_services, this));
                PageHost.Content = bpLib;
                StatusText.Text = "功能模块：我的蓝图库";
                Schedule(bpLib.RefreshData);
                break;
            case "instances":
                var holdings = GetOrCreateView("instances", () => new HoldingsView(_services, this));
                PageHost.Content = holdings;
                StatusText.Text = "功能模块：蓝图实物明细";
                Schedule(holdings.RefreshData);
                break;
            case "研究模拟":
                var research = GetOrCreateView("研究模拟", () => new ResearchView(_services, this));
                PageHost.Content = research;
                StatusText.Text = "工业生产：研究模拟";
                Schedule(research.RefreshData);
                break;
            case "生产规划":
                var planner = GetOrCreateView("生产规划", () => new PlannerView(_services, this));
                PageHost.Content = planner;
                StatusText.Text = "工业生产：生产规划";
                Schedule(planner.RefreshData);
                break;
            case "batch":
                var batch = GetOrCreateView("batch", () => new BatchView(_services, this));
                PageHost.Content = batch;
                StatusText.Text = "功能模块：批量采购";
                Schedule(batch.RefreshData);
                break;
            case "工业项目":
                var jobs = GetOrCreateView("工业项目", () => new IndustryJobsView(_services, this));
                PageHost.Content = jobs;
                StatusText.Text = "工业生产：工业项目";
                Schedule(jobs.RefreshData);
                break;
            case "refining":
            case "smelting":
            case "appraisal":
                var appraisal = GetOrCreateView("appraisal", () => new AppraisalView(_services, this));
                appraisal.SelectTab(AppraisalView.RouteTab(routeKey));
                PageHost.Content = appraisal;
                StatusText.Text = routeKey switch { "refining"=>"功能模块：精炼配矿", "smelting"=>"功能模块：化矿计算", _=>"功能模块：物资估价" };
                break;
            case "planets":
                var planets = GetOrCreateView("planets", () => new PlanetsView(_services, this));
                PageHost.Content = planets;
                StatusText.Text = "功能模块：行星开发";
                Schedule(planets.RefreshData);
                break;
            case "routes":
                var trade = GetOrCreateView("routes", () => new TradeView(_services, this));
                PageHost.Content = trade;
                StatusText.Text = "功能模块：跨星域机会";
                break;
            case "product-analysis":
                var pa = GetOrCreateView("product-analysis", () => new ProductAnalysisView(_services, this));
                PageHost.Content = pa;
                StatusText.Text = "功能模块：商品分析";
                Schedule(() =>
                {
                    pa.RefreshCategories();
                    if (immediate) pa.Calculate();
                    else _ = pa.CalculateAsync();
                });
                break;
            case "利润排行":
                var profitRank = GetOrCreateView("利润排行", () => new ProfitRankView(_services, this));
                PageHost.Content = profitRank;
                StatusText.Text = "市场交易：利润排行";
                Schedule(profitRank.RefreshData);
                break;
            case "价格对比":
                var priceCmp = GetOrCreateView("价格对比", () => new PriceCompareView(_services, this));
                PageHost.Content = priceCmp;
                StatusText.Text = "市场交易：价格对比";
                Schedule(priceCmp.RefreshData);
                break;
            case "structure-market":
                var personal = GetOrCreateView(routeKey, () => new PilotDataView(_services,
                    PilotReads.Resource.Market, () => ActiveCharacterId));
                personal.EnsurePilot();
                PageHost.Content = personal;
                StatusText.Text = "市场交易 · 建筑市场";
                break;
            case "contracts":
                var contracts = GetOrCreateView("contracts", () => new ContractsView(_services, this));
                PageHost.Content = contracts;
                StatusText.Text = "功能模块：合同分析";
                Schedule(contracts.RefreshData);
                break;
            case "lp-store":
                var lp = GetOrCreateView("lp-store", () => new LpStoreView(_services, this));
                PageHost.Content = lp;
                StatusText.Text = "功能模块：忠诚点商店";
                Schedule(lp.RefreshData);
                break;
            case "macro-economy":
                var macro = GetOrCreateView("macro-economy", () => new MacroView(_services, this));
                PageHost.Content = macro;
                StatusText.Text = "功能模块：宏观经济";
                Schedule(macro.RefreshData);
                break;
            case "custom-prices":
                var customPrices = GetOrCreateView("custom-prices", () => new CustomPricesView(_services, this));
                PageHost.Content = customPrices;
                StatusText.Text = "功能模块：自定义价格";
                Schedule(customPrices.RefreshData);
                break;
            case "库存":
                var inv = GetOrCreateView("库存", () => new InventoryView(_services, this));
                PageHost.Content = inv;
                StatusText.Text = "资产管理：库存";
                Schedule(inv.RefreshData);
                break;
            case "locations":
                var loc = GetOrCreateView("locations", () => new AssetsLocationView(_services, this));
                PageHost.Content = loc;
                StatusText.Text = "功能模块：资产定位";
                Schedule(loc.RefreshData);
                break;
            case "asset-wealth":
                var wealth = GetOrCreateView("asset-wealth", () => new WealthView(_services, this));
                PageHost.Content = wealth;
                StatusText.Text = "功能模块：资产财富";
                Schedule(wealth.RefreshData);
                break;
            case "pilot-hub":
                PageHost.Content = GetOrCreateView("pilot-hub", () => new PilotHubView(_services, this));
                StatusText.Text = "角色管理 · 角色中心";
                break;
            case "overview":
                var ov = GetOrCreateView("overview", () => new OverviewView(_services, this));
                PageHost.Content = ov;
                StatusText.Text = "功能模块：角色与军团总览";
                Schedule(ov.RefreshData);
                break;
            case "corp-director":
                var corp = GetOrCreateView("corp-director", () => new CorpDirectorView(_services, this));
                PageHost.Content = corp;
                StatusText.Text = "功能模块：军团总监";
                Schedule(corp.RefreshData);
                break;
            case "maintenance":
                var maint = GetOrCreateView("maintenance", () => new MaintenanceView(_services, this));
                PageHost.Content = maint;
                StatusText.Text = "功能模块：备份与维护";
                Schedule(maint.RefreshList);
                break;
            case "设置":
                var settings = GetOrCreateView("设置", () => new SettingsView(_services, this));
                PageHost.Content = settings;
                StatusText.Text = "设置";
                Schedule(settings.RefreshStats);
                break;
            case "secretary":
                var secretary = GetOrCreateView("secretary", () => new SecretaryView(_services, this));
                PageHost.Content = secretary;
                StatusText.Text = "功能模块：秘书商小助";
                Schedule(secretary.RefreshData);
                break;
            default:
                StatusText.Text = $"未知路由：{routeKey}";
                break;
        }

        if (deferredRefresh is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_closing || _navVersion != version) return;
                deferredRefresh();
            });
        }
    }

    public void UpdateRouteBadge(int originRegion, int destRegion)
    {
        var a = AppConfig.Hubs.TryGetValue(originRegion, out var ha) ? ha.Name : originRegion.ToString();
        var b = AppConfig.Hubs.TryGetValue(destRegion, out var hb) ? hb.Name : destRegion.ToString();
        StatusText.Text = $"{a}  →  {b}";
    }

    private void SelectNavByTag(string tag)
    {
        bool TrySelect(ItemsControl parent)
        {
            foreach (var obj in parent.Items)
            {
                if (obj is TreeViewItem tvi)
                {
                    if (tvi.Tag is string s && s == tag)
                    {
                        var prev = _isInitializing;
                        _isInitializing = true;
                        tvi.IsSelected = true;
                        tvi.BringIntoView();
                        _isInitializing = prev;
                        return true;
                    }
                    if (TrySelect(tvi))
                    {
                        tvi.IsExpanded = true;
                        return true;
                    }
                }
            }
            return false;
        }
        TrySelect(NavTree);
    }

    public Task RunTaskAsync(string title, Func<IProgress<(string Message, double Percent)>, CancellationToken, Task> work, bool refreshSnapshots = false)
        => RunWorkAsync(title,work,refreshSnapshots);

    public Task RunReadAsync(string title, Func<IProgress<(string Message, double Percent)>, CancellationToken, Task> work, bool refreshSnapshots = false, string? resourceKey = null)
        => RunWorkAsync(title, work, refreshSnapshots, resourceKey:resourceKey ?? title);

    // Dispatcher-owned queue. Waiting for a busy resource never holds a read slot.
    private void StartReads()
    {
        if (_closing) return;
        int slots = 3 - _operations.Count(op => op.Ready?.Task.IsCompletedSuccessfully == true);
        foreach (var op in _operations)
        {
            if (slots == 0) break;
            if (op.Ready == null || op.Ready.Task.IsCompleted || op.Cancel.IsCancellationRequested) continue;
            if (_operations.Any(other => other.Key == op.Key && other.Ready?.Task.IsCompletedSuccessfully == true)) continue;
            op.Progress = (op.Title, 0);
            op.Ready.SetResult();
            slots--;
        }
    }

    private void OnTaskSelected(object sender, SelectionChangedEventArgs e)
    {
        if (TaskSelector.SelectedItem is Operation op) ShowTask(op);
    }

    private void ShowTask(Operation op)
    {
        TaskLabel.Text = op.Progress.Message;
        TaskLabel.ToolTip = string.IsNullOrEmpty(op.Detail) ? op.Progress.Message : op.Detail;
        GlobalProgress.Value = Math.Clamp(op.Progress.Percent, 0, 100);
        CancelTaskButton.IsEnabled = !op.Cancel.IsCancellationRequested;
    }

    private void SetTaskDetail(CancellationToken ct, string detail)
    {
        if (_operations.FirstOrDefault(op => op.Cancel.Token == ct) is {} current) current.Detail = detail;
    }

    internal async Task RunWorkAsync(string title, Func<IProgress<(string Message, double Percent)>, CancellationToken, Task> work,
        bool refreshSnapshots, bool startup=false, bool login=false, string? resourceKey=null)
    {
        if (_closing) return;
        if (login && _operations.FirstOrDefault(op => op.Login) is {} existing)
        {
            TaskSelector.SelectedItem = existing;
            return;
        }
        using var active = new CancellationTokenSource();
        var operation = new Operation(title, active, startup, login, resourceKey);
        if ((operation.Exclusive && _operations.Count != 0) || _operations.Any(op => op.Exclusive))
        {
            MessageBox.Show("维护或更新需要独占运行，请等待当前任务完成或先取消。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _operations.Add(operation);
        if (login) { LoginButton.Content = "准备登录"; LoginButton.IsEnabled = false; }
        StartReads();
        if (operation.Ready?.Task.IsCompleted == false) operation.Progress = ("排队中 · " + title, 0);
        TaskSelector.Visibility = _operations.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        TaskSelector.SelectedItem = operation;

        bool VisibleTask() => TaskSelector.SelectedItem == operation;
        long lastPaint=Environment.TickCount64-1000;
        var progress = new TaskProgress(Dispatcher,p =>
        {
            if (active.IsCancellationRequested || _closing || !_operations.Contains(operation)) return;
            operation.Progress = p;
            if (!VisibleTask()) return;
            if (!IsActive && p.Percent is >0 and <100 && !login &&
                (WindowState==WindowState.Minimized || Environment.TickCount64-lastPaint<1000)) return;
            lastPaint=Environment.TickCount64;
            ShowTask(operation);
        });

        bool started = false;
        try
        {
            if (operation.Ready != null) await operation.Ready.Task.WaitAsync(active.Token);
            active.Token.ThrowIfCancellationRequested();
            started = true;
            if (VisibleTask()) ShowTask(operation);
            await work(progress, active.Token);
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            active.Token.ThrowIfCancellationRequested();
            if (VisibleTask()) GlobalProgress.Value = 100;
        }
        catch (OperationCanceledException)
        {
            if (VisibleTask()) { TaskLabel.Text = "已取消"; TaskLabel.ToolTip = null; GlobalProgress.Value = 0; }
        }
        catch (Exception ex)
        {
            if (login && Application.Current is App app)
                app.RecordStage("login failed", ex);
            var message = PublicIntel.DisplayError(ex);
            if (VisibleTask()) { TaskLabel.Text = $"失败：{message}"; TaskLabel.ToolTip = message; }
            if (!_closing) MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (login && Application.Current is App app) app.RecordStage("login exit");
            if (login) { LoginButton.Content = "登录 EVE"; LoginButton.IsEnabled = true; }
            if (startup) _startupPrices = null;
            _operations.Remove(operation);
            StartReads();
            TaskSelector.Visibility = _operations.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (TaskSelector.SelectedItem == null) TaskSelector.SelectedItem = _operations.LastOrDefault();
            if (_operations.Count == 0) CancelTaskButton.IsEnabled = false;
            if (started && !_closing)
            {
                if(refreshSnapshots && !login)RefreshDbStatus();
                if(refreshSnapshots || operation.Exclusive)
                    RefreshCharactersDropdown(refreshIntel:refreshSnapshots && !startup && !login);
                RefreshViews(refreshSnapshots);
            }
        }
    }

    private void OnCancelTask(object sender, RoutedEventArgs e)
    {
        if (TaskSelector.SelectedItem is not Operation op) return;
        CancelTaskButton.IsEnabled = false;
        op.Progress = ("正在取消 · " + op.Title, op.Progress.Percent);
        TaskLabel.Text = op.Progress.Message;
        if (op.Login) { op.Waiting = false; LoginButton.IsEnabled = false; LoginButton.Content = "取消中"; }
        op.Cancel.Cancel();
    }

    // A worker can report hundreds of pages before WPF has painted one frame.
    internal sealed class TaskProgress(Dispatcher dispatcher,Action<(string Message,double Percent)> show)
        : IProgress<(string Message,double Percent)>
    {
        readonly object gate=new();
        (string Message,double Percent) latest;
        bool queued;
        public void Report((string Message,double Percent) value)
        {
            lock(gate)
            {
                latest=value;
                if(queued)return;
                queued=true;
            }
            dispatcher.BeginInvoke(DispatcherPriority.Normal,()=>
            {
                (string,double) current;
                lock(gate){current=latest;queued=false;}
                show(current);
            });
        }
    }

    readonly Dictionary<string,Action> _pendingViews=[];
    readonly HashSet<(Window,string)> _queuedViews=[];

    internal void RefreshViews(bool refreshSnapshots)
    {
        _loadedRoutes.Clear();
        if(_currentRoute!=null)_loadedRoutes.Add(_currentRoute);
        void Mark(Window owner,string? route)
        {
            if(route==null || !_viewCache.TryGetValue(route,out var view))return;
            if(!refreshSnapshots && view is not (DashboardView or SettingsView or MaintenanceView))return;
            // The dashboard already resumes interrupted work from its own activation handler.
            if(view is DashboardView dash && !owner.IsActive)
            {
                _pendingViews.Remove(route);
                dash.RefreshAfterSync();
                return;
            }
            var refresh=SnapshotAction(view);
            if(refresh==null)return;
            _pendingViews[route]=refresh;
            QueuePending(owner,route);
        }
        Mark(this,_currentRoute);
        foreach(var (route,owner) in _floating)Mark(owner,route);
    }

    static Action? SnapshotAction(UserControl view) => view switch
    {
        ContractsView contracts => contracts.RefreshData,
        OverviewView overview => overview.RefreshData,
        PilotHubView hub => hub.RefreshData,
        InventoryView inventory => inventory.RefreshData,
        IndustryJobsView jobs => jobs.RefreshData,
        AssetsLocationView locations => locations.RefreshData,
        HoldingsView holdings => holdings.RefreshData,
        BlueprintCalcView calc => ()=>{calc.RefreshFees();calc.RefreshData();},
        BatchView batch => batch.RefreshData,
        BlueprintLibraryView library => library.RefreshData,
        PlannerView planner => planner.RefreshData,
        WealthView wealth => wealth.RefreshData,
        CorpDirectorView corp => corp.RefreshData,
        DashboardView dash => dash.RefreshAfterSync,
        SettingsView settings => settings.RefreshStats,
        MaintenanceView maintenance => maintenance.RefreshList,
        _=>null
    };

    // A detached window has its own focus. Never wake the other windows to drain this one.
    void QueuePending(Window owner,string? route)
    {
        if(route==null || !_pendingViews.ContainsKey(route) || !owner.IsActive || !_queuedViews.Add((owner,route)))return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background,()=>
        {
            _queuedViews.Remove((owner,route));
            if(_closing || !owner.IsActive || owner.WindowState==WindowState.Minimized ||
               !_viewCache.TryGetValue(route,out var view) || Window.GetWindow(view)!=owner ||
               !_pendingViews.Remove(route,out var refresh))return;
            refresh();
            _loadedRoutes.Add(route);
        });
    }
}
