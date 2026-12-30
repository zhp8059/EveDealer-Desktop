using System.IO;
using System.Windows;
using System.Windows.Controls;
using Dealer.TQ;
using EveDealer.Core.Auth;
using Member = Dealer.TQ.Pilot;

namespace EveDealer.Desktop;

public partial class MainWindow
{
    static readonly Lazy<Task<Catalog>> toolCatalog = new(() => Task.Run(() => Catalog.Load()));
    static readonly Dictionary<string,Module> toolModules = Module.Discover().ToDictionary(m => "tq/" + m.Id);
    Context? tools;
    bool changingTools;
    string? toolFile;
    CancellationTokenSource? toolLifetime;

    async Task RestoreMonitors()
    {
        if(SuppressStartupAutomation || !IsLoaded || _closing || tools!=null || Environment.GetCommandLineArgs().Contains("--verify-all-views"))return;
        var owner=ActiveCharacterId;
        var path=Path.Combine(_services.Config.DataDirectory,"TQ",$"{owner??0}.bin");
        if(!File.Exists(path))return;
        try
        {
            await Task.Delay(5000);
            if(_closing || owner!=ActiveCharacterId || tools!=null || !await Task.Run(()=>Session.HasMonitor(TokenProtector.Unprotect(File.ReadAllText(path)),owner)))return;
            var db=await toolCatalog.Value;
            if(!_closing && owner==ActiveCharacterId && tools==null)EnsureTools(db,false);
        }
        catch(Exception){if(!_closing && owner==ActiveCharacterId && tools==null)StatusText.Text="暂未恢复订阅，请打开测试功能核对记录";}
    }

    async Task MonitorMarket(Context c,CancellationToken token)
    {
        using var clock=new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while(await clock.WaitForNextTickAsync(token))
            {
                var list=c.List<Market.Ping>("market-alarm");
                var hits=new List<string>();
                foreach(var alert in list.Where(x=>!x.暂停).ToArray())
                {
                    try
                    {
                        var q=await c.Book(alert.类型,new("",alert.星域,alert.站点),token);
                        if(tools==c && list.Contains(alert) && Market.CheckAlert(c.List<Market.AlertHit>("market-hits"),alert,q,DateTimeOffset.UtcNow))hits.Add(alert.物品);
                    }
                    catch(Exception ex) when(ex is System.Net.Http.HttpRequestException or InvalidDataException or InvalidOperationException or TaskCanceledException)
                    {
                        if(!token.IsCancellationRequested)StatusText.Text="行情提醒暂未完成，稍后重试";
                        if(ex is not System.Net.Http.HttpRequestException {StatusCode:System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound})break;
                    }
                }
                try{await Contracts.Maintain(c,token);}
                catch(Exception ex) when(ex is System.Net.Http.HttpRequestException or InvalidDataException or InvalidOperationException or ArgumentException or TaskCanceledException or System.Text.Json.JsonException)
                {
                    if(tools==c&&!token.IsCancellationRequested)StatusText.Text="合同订阅暂未更新，稍后重试";
                }
                if(tools==c && hits.Count>0){StatusText.Text="价格提醒 · "+string.Join("、",hits.Distinct());SaveTools(c);}
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) {}
        catch(Exception ex) { if(tools==c)StatusText.Text="行情提醒已暂停 · "+ex.Message; }
    }

    Member ToolPilot(long id, CancellationToken lifetime)
    {
        var profile = _services.Characters.ListCharacters(id).SingleOrDefault(x => x.CharacterId == id);
        return new(id, profile?.CorporationId ?? 0, async (scope, ct) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
            linked.Token.ThrowIfCancellationRequested();
            var saved = _services.Db.GetToken(id);
            if (saved == null || saved.CharacterId != id || saved.NeedsRelogin || !saved.Scopes.Split(' ').Contains(scope, StringComparer.Ordinal))
                throw new InvalidOperationException($"角色 {id} 缺少 {scope} 或授权已失效，请到设置 → 角色授权重新登录");
            var token = await _services.Sso.GetValidAccessTokenAsync(id, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return token;
        });
    }

    UserControl ToolPage(string key)
    {
        if (_viewCache.TryGetValue(key, out var page)) return page;
        var holder = new UserControl { Content = Dealer.TQ.Ui.Label("正在载入宁静静态数据…"), HorizontalContentAlignment=HorizontalAlignment.Stretch, VerticalContentAlignment=VerticalAlignment.Stretch };
        _viewCache.Add(key, holder);
        _loadedRoutes.Add(key);
        LoadTool(key, holder);
        return holder;
    }

    async void LoadTool(string key, UserControl holder)
    {
        try
        {
            var verify = Environment.GetCommandLineArgs().Contains("--verify-all-views");
            var db = verify ? toolCatalog.Value.GetAwaiter().GetResult() : await toolCatalog.Value;
            if (_closing || _viewCache.GetValueOrDefault(key) != holder) return;
            var active=EnsureTools(db,verify);
            var desk=toolModules[key].Create(active);
            holder.Content=desk;
        }
        catch(Exception ex) { holder.Content=Dealer.TQ.Ui.Label("页面载入失败 · "+ex.Message); }
    }

    Context EnsureTools(Catalog db,bool verify)
    {
        if (tools == null)
        {
            toolLifetime = new();
            var members = _services.Db.ListPilots().Select(p=>ToolPilot(p.CharacterId, toolLifetime.Token)).ToArray();
            var pilot = members.SingleOrDefault(p=>p.Id==ActiveCharacterId);
            Panels.OfflineImages = verify || _services.Config.OfflineImages;
            tools = new(db,new Esi(),pilot) { Save=SaveTools, ManufacturingTime=EveDealer.Core.Services.ManufacturingScheduler.SkillTime, ResearchSeconds=EveDealer.Core.Services.IndustryEngine.ResearchBaseSeconds, Members=members, GroupMeta=Views.ItemsView.GroupMeta, ItemIcon=_services.GetIconImage, ShowStar=ShowStar, AutoLoad=!verify };
            var path = Path.Combine(_services.Config.DataDirectory,"TQ", $"{pilot?.Id ?? 0}.bin");
            if (File.Exists(path))
            {
                try { tools.Restore(TokenProtector.Unprotect(File.ReadAllText(path))); }
                catch (Exception) { MessageBox.Show(this,"测试功能本地记录无法读取，原文件已保留。本次将不保存改动。","本地记录"); path=null; }
            }
            toolFile=path;
            if(!verify)_=MonitorMarket(tools,toolLifetime.Token);
        }
        return tools;
    }

    internal async Task<Context> MapTools()
    {
        var db=await toolCatalog.Value;
        if(_closing)throw new OperationCanceledException();
        return EnsureTools(db,Environment.GetCommandLineArgs().Contains("--verify-all-views"));
    }

    internal bool SaveTools(Context context)
    {
        if(context!=tools || toolFile==null)return false;
        string? tmp=null;
        try
        {
            var dir=Directory.CreateDirectory(Path.GetDirectoryName(toolFile)!);
            tmp=Path.Combine(dir.FullName,Path.GetRandomFileName());
            File.WriteAllText(tmp,TokenProtector.Protect(context.Snapshot()));
            File.Move(tmp,toolFile,true);
            return true;
        }
        catch(Exception ex)
        {
            MessageBox.Show("无法保存测试功能记录，原存档保留。"+ex.Message,"本地记录");
            return false;
        }
        finally { if(tmp!=null && File.Exists(tmp))try{File.Delete(tmp);}catch(IOException){}catch(UnauthorizedAccessException){} }
    }

    void CloseTools()
    {
        changingTools=true;
        foreach(var key in toolModules.Keys)
        {
            if(_floating.TryGetValue(key,out var win))win.Close();
            _viewCache.Remove(key);
            _loadedRoutes.Remove(key);
        }
        changingTools=false;
        toolLifetime?.Cancel();
        toolLifetime?.Dispose();
        toolLifetime=null;
        if(tools!=null)
        {
            tools.Api.Dispose();
            SaveTools(tools);
            tools=null;
            toolFile=null;
        }
        if(!_closing && _viewCache.GetValueOrDefault("星图与跳跃") is Views.PortalView portal)portal.ResetRoutePilot();
        if(!_closing && _currentRoute is string route && toolModules.ContainsKey(route))
            PageHost.Content=ToolPage(route);
    }
}
