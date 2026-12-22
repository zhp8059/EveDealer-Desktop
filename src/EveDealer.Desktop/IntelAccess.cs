using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using EveDealer.Desktop.Views;

namespace EveDealer.Desktop;

public partial class MainWindow
{
    internal bool IntelVisible {get;private set;}
    CancellationTokenSource? _membership;
    internal static bool Restricted(string key)=>key is "萨沙入侵" or "势力战争" or "叛乱" or "战场复盘" or "主权" or "工业系数";
    // CCP universe/ids: Chaos arbiter and Fraternity. must match on the same active pilot.
    internal static bool IntelMember(long corp,long alliance)=>corp==98598862 && alliance==99003581;

    async void CheckIntel()
    {
        _membership?.Cancel();
        var id=ActiveCharacterId;
        if(_closing)return;
        if(_verifiedPilot!=id || !id.HasValue)ShowIntel(false);
        if(!id.HasValue || _services.Db.GetToken(id) is not {NeedsRelogin:false}){ShowIntel(false);return;}
        using var check=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _membership=check;
        bool allowed=false;
        try
        {
            await _services.Sso.GetValidAccessTokenAsync(id.Value,check.Token);
            var response=await _services.Esi.GetAsync($"/characters/{id.Value}/",ct:check.Token);
            using var data=JsonDocument.Parse(response.Body);
            allowed=data.RootElement.TryGetProperty("alliance_id",out var a) &&
                IntelMember(data.RootElement.GetProperty("corporation_id").GetInt64(),a.GetInt64());
        }
        catch(Exception){allowed=false;}
        finally
        {
            if(_membership==check)
            {
                _membership=null;
                if(!_closing && id==ActiveCharacterId)ShowIntel(allowed);
            }
        }
    }

    long? _verifiedPilot;
    void ShowIntel(bool allowed)
    {
        IntelVisible=allowed;
        _verifiedPilot=allowed?ActiveCharacterId:null;
        foreach(var top in NavTree.Items.OfType<TreeViewItem>())
            foreach(var item in top.Items.OfType<TreeViewItem>())
                if(item.Tag is string key && Restricted(key))
                    item.Visibility=allowed?Visibility.Visible:Visibility.Collapsed;
        foreach(var dashboard in _viewCache.Values.OfType<DashboardView>())dashboard.ShowIntel(allowed);
        if(allowed)return;
        foreach(var pair in _floating.Where(p=>Restricted(p.Key)).ToArray())pair.Value.Close();
        if(_currentRoute!=null && Restricted(_currentRoute))NavigateTo("home",false);
    }
}
