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
    // Both IDs must belong to the same signed-in pilot, independent of the current selection.
    internal static bool IntelMember(long corp,long alliance)=>corp==98598862 && alliance==99003581;
    internal sealed record Affiliation(long character_id,long corporation_id,long alliance_id=0);
    long[] _intelPilots=[];
    long? _verifiedPilot;

    internal static async Task<long?> FindIntelMember(long[] pilots,Func<long[],Task<Affiliation[]>> lookup,
        Func<long,Task<bool>> signedIn,CancellationToken ct)
    {
        foreach(var batch in pilots.Chunk(1000))
        {
            ct.ThrowIfCancellationRequested();
            var affiliations=await lookup(batch);
            foreach(var member in affiliations)
            {
                ct.ThrowIfCancellationRequested();
                if(!IntelMember(member.corporation_id,member.alliance_id) || !batch.Contains(member.character_id))continue;
                try
                {
                    if(await signedIn(member.character_id))return member.character_id;
                }
                catch(Exception) when(!ct.IsCancellationRequested){ /* Another eligible pilot may still be signed in. */ }
            }
        }
        return null;
    }

    async void CheckIntel(bool force=false)
    {
        if(_closing || _awaitingUpdate || SuppressStartupAutomation)return;
        long[] pilots;
        try { pilots=_services.Db.ListPilots(signedInOnly:true).Select(p=>p.CharacterId).ToArray(); }
        catch(Microsoft.Data.Sqlite.SqliteException){pilots=[];}
        if(!force && pilots.SequenceEqual(_intelPilots))return;
        _intelPilots=pilots;
        _membership?.Cancel();
        _membership=null;
        if(pilots.Length==0){ShowIntel(false);return;}
        if(_verifiedPilot is long previous && !pilots.Contains(previous))ShowIntel(false);
        using var check=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _membership=check;
        long? verified=null;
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
        catch(Exception){verified=null;}
        finally
        {
            if(_membership==check)
            {
                _membership=null;
                _verifiedPilot=check.IsCancellationRequested?null:verified;
                if(!_closing)ShowIntel(_verifiedPilot.HasValue);
            }
        }
    }

    void ShowIntel(bool allowed)
    {
        IntelVisible=allowed;
        if(!allowed)_verifiedPilot=null;
        foreach(var top in NavTree.Items.OfType<TreeViewItem>())
            foreach(var item in top.Items.OfType<TreeViewItem>())
                if(item.Tag is string key && Restricted(key))
                    item.Visibility=allowed?Visibility.Visible:Visibility.Collapsed;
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
        foreach(var pair in _floating.Where(p=>Restricted(p.Key)).ToArray())pair.Value.Close();
        if(_currentRoute!=null && Restricted(_currentRoute))NavigateTo("home",false);
    }
}
