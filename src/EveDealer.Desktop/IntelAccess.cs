using System.IO;
using EveDealer.Core.Networking;
using System.Windows;
using System.Windows.Controls;
using EveDealer.Desktop.Views;

namespace EveDealer.Desktop;

public partial class MainWindow
{
    internal bool OfflineImages=>_services.Config.OfflineImages;
    internal bool IntelVisible {get;private set;}
    internal Task? StartupSovereignty {get;private set;}
    readonly System.Windows.Threading.DispatcherTimer observations=new(System.Windows.Threading.DispatcherPriority.ApplicationIdle)
        {Interval=TimeSpan.FromMinutes(10)};
    bool sampling;
    async void SampleIntel(object? sender,EventArgs args)
    {
        if(sender==observations){if(_membership==null)CheckIntel(true);return;}
        if(sampling || _awaitingUpdate || _closing || !IntelVisible || SuppressStartupAutomation || !IsLoaded)return;
        sampling=true;
        try { await SampleIntelAsync(_services.Portal); }
        finally { sampling=false; }
    }
    internal static Task SampleIntelAsync(Services.ICombatGateway api)
    {
        async Task Collect<T>(string key,Func<Task<T>> fetch) where T:class
        {
            try { await api.Read(key,fetch); }
            catch(Exception ex){System.Diagnostics.Trace.WriteLine(key+" · "+Services.PublicIntel.DisplayError(ex));}
        }
        return Task.WhenAll(Collect("fw_systems",api.FetchSystemsAsync),
            Collect("fw_insurgency",api.FetchInsurgencyAsync),Collect("incursions",api.FetchIncursionsAsync));
    }
    CancellationTokenSource? _membership;
    internal static bool Restricted(string key)=>key is "萨沙入侵" or "势力战争" or "叛乱" or "战场复盘" or "主权" or "工业系数";
    internal static bool IntelMember(long alliance)=>alliance==99003581;
    // Goonswarm Federation and The Initiative. take precedence over any qualifying login.
    internal static bool ExcludedAlliance(long id)=>id is 1354830081 or 1900696668;
    internal async Task<Services.AllianceBridges.Origin> BridgeOrigin(long pilot,CancellationToken ct)
    {
        if(CharacterCombo.SelectedItem is not Pilot p || p.Id!=pilot)
            throw new InvalidDataException("当前角色已改变，请重新读取");
        var response=await _services.Esi.PostAsync("/characters/affiliation/",new[]{pilot},ct:ct);
        ct.ThrowIfCancellationRequested();
        if(ActiveCharacterId!=pilot)throw new InvalidDataException("当前角色已改变，请重新读取");
        return Services.AllianceBridges.Resolve(pilot,p.Label,EsiClient.Deserialize<Affiliation[]>(response.Body));
    }

    internal sealed record Affiliation(long character_id,long alliance_id=0);
    internal readonly record struct IntelDecision(long? Pilot,bool Blocked);
    long[] _intelPilots=[];
    internal bool IntelBlocked {get;private set;}
    bool HiddenIntel(string route)=>Restricted(route)?!IntelVisible:IntelBlocked && route is "定向扫描" or "星图与跳跃";

    internal static async Task<IntelDecision> FindIntelMember(long[] pilots,Func<long[],Task<Affiliation[]>> lookup,
        Func<long,Task<bool>> signedIn,CancellationToken ct)
    {
        var candidates=new List<long>();
        foreach(var batch in pilots.Distinct().Chunk(1000))
        {
            ct.ThrowIfCancellationRequested();
            var expected=batch.ToHashSet();
            foreach(var member in await lookup(batch))
            {
                ct.ThrowIfCancellationRequested();
                if(!expected.Remove(member.character_id))
                {
                    if(batch.Contains(member.character_id))throw new System.IO.InvalidDataException("联盟资料重复");
                    continue;
                }
                if(ExcludedAlliance(member.alliance_id))return new(null,true);
                if(IntelMember(member.alliance_id))candidates.Add(member.character_id);
            }
            if(expected.Count>0)throw new System.IO.InvalidDataException("联盟资料未返回完整");
        }
        foreach(var pilot in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try { if(await signedIn(pilot))return new(pilot,false); }
            catch(Exception) when(!ct.IsCancellationRequested){ /* Try another eligible pilot. */ }
        }
        ct.ThrowIfCancellationRequested();
        return default;
    }

    internal void ApplyIntelAccess(IntelDecision decision)
    {
        IntelBlocked=decision.Blocked;
        ShowIntel(!IntelBlocked && decision.Pilot.HasValue);
    }

    async void CheckIntel(bool force=false)
    {
        if(_closing || _awaitingUpdate || SuppressStartupAutomation)return;
        long[] pilots;
        try { pilots=_services.Db.ListPilots(signedInOnly:true).Select(p=>p.CharacterId).ToArray(); }
        catch(Microsoft.Data.Sqlite.SqliteException)
        {
            _membership?.Cancel();_membership=null;
            ApplyIntelAccess(new(null,true));StatusText.Text="无法核对已登录角色，战况情报已暂停";
            _intelPilots=[];observations.Start();return;
        }
        var changed=!pilots.SequenceEqual(_intelPilots);
        if(!force && !changed && !(IntelBlocked && pilots.Length==0))return;
        _intelPilots=pilots;
        _membership?.Cancel();
        _membership=null;
        if(pilots.Length==0){ApplyIntelAccess(default);return;}
        if(changed)ApplyIntelAccess(new(null,true));
        using var check=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _membership=check;
        IntelDecision verified=default;
        bool failed=false;
        try
        {
            verified=await FindIntelMember(pilots,async batch=>
            {
                var response=await _services.Esi.PostAsync("/characters/affiliation/",batch,ct:check.Token);
                return EsiClient.Deserialize<Affiliation[]>(response.Body);
            },async id=>
            {
                await _services.Sso.GetValidAccessTokenAsync(id,check.Token);
                return _services.Db.GetToken(id) is { NeedsRelogin:false };
            },check.Token);
        }
        catch(Exception){failed=true;}
        finally
        {
            if(_membership==check)
            {
                _membership=null;
                if(!_closing)
                {
                    failed|=check.IsCancellationRequested;
                    bool resume=observations.IsEnabled;
                    ApplyIntelAccess(failed?new(null,true):verified);
                    if(resume && IntelVisible)SampleIntel(null,EventArgs.Empty);
                    if(failed)StatusText.Text="联盟资料核对未完成，战况情报已暂停，将自动重试";
                    else if(verified.Blocked)StatusText.Text="已登录角色中存在受限联盟成员，战况情报已屏蔽";
                    if(!observations.IsEnabled)observations.Start();
                }
            }
        }
    }

    void ShowIntel(bool allowed)
    {
        allowed&=!IntelBlocked;
        IntelVisible=allowed;
        foreach(var top in NavTree.Items.OfType<TreeViewItem>())
        {
            if(top.Header is not "战况情报")continue;
            top.Visibility=IntelBlocked?Visibility.Collapsed:Visibility.Visible;
            foreach(var item in top.Items.OfType<TreeViewItem>())
                if(item.Tag is string key)item.Visibility=HiddenIntel(key)?Visibility.Collapsed:Visibility.Visible;
        }
        foreach(var dashboard in _viewCache.Values.OfType<DashboardView>())dashboard.ShowIntel(allowed);
        if(allowed)
        {
            if(!SuppressStartupAutomation && !_awaitingUpdate && !_closing && !Services.PublicIntel.Testing)
            {
                StartupSovereignty??=UniverseView.RefreshSovereignty(_services);
                if(IsLoaded && !observations.IsEnabled)
                {
                    observations.Start();
                    SampleIntel(null,EventArgs.Empty);
                }
            }
            return;
        }
        observations.Stop();
        if(_viewCache.GetValueOrDefault("战场复盘") is BattleView battle)battle.CloseReport();
        foreach(var pair in _floating.Where(p=>HiddenIntel(p.Key)).ToArray())pair.Value.Close();
        if(_currentRoute!=null && HiddenIntel(_currentRoute))NavigateTo("home",false);
    }
}
