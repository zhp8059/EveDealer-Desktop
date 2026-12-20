using System.IO;
using MaoshaPort;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Incursion;

namespace EveDealer.Desktop.Services;

// Narrow data boundary for the battle-status views. Tests supply deterministic cache/clock/source behavior without network.
internal interface ICombatGateway
{
    T? Cached<T>(string key) where T:class;
    Task Prime<T>(string key) where T:class;
    Task<T> Read<T>(string key,Func<Task<T>>? fetch=null) where T:class;
    Task<T> ReadDefault<T>(string key) where T:class;
    Task<FwOverview> FetchOverviewAsync();
    Task<FwSystemsResponse> FetchSystemsAsync();
    Task<FwFlipsResponse> FetchFlipsAsync(string range);
    Task<FwInsurgencyResponse> FetchInsurgencyAsync();
    Task<IncursionListResponse> FetchIncursionsAsync();
    Task<IncursionHistoryResponse> FetchHistoryAsync(string? before);
    Task<IncursionDetail> FetchDetailAsync(long id);
}

internal sealed class MaoshaCombatGateway : ICombatGateway
{
    readonly MaoshaClient api;
    internal MaoshaCombatGateway(MaoshaClient api)=>this.api=api;
    public T? Cached<T>(string key) where T:class=>PublicIntel.Cached<T>(key)?.Value;
    public async Task Prime<T>(string key) where T:class
    {
        if(Cached<T>(key)!=null)return;
        try{await PublicIntel.Read<T>(key,diskOnly:true);}catch(FileNotFoundException){}
    }
    public Task<T> Read<T>(string key,Func<Task<T>>? fetch=null) where T:class=>PublicIntel.Read(key,fetch);
    public Task<T> ReadDefault<T>(string key) where T:class=>PublicIntel.Read<T>(key);
    public Task<FwOverview> FetchOverviewAsync()=>api.FactionWarfare.GetOverviewAsync();
    public Task<FwSystemsResponse> FetchSystemsAsync()=>api.FactionWarfare.GetSystemsAsync();
    public Task<FwFlipsResponse> FetchFlipsAsync(string range)=>api.FactionWarfare.GetFlipsAsync(range);
    public Task<FwInsurgencyResponse> FetchInsurgencyAsync()=>api.FactionWarfare.GetInsurgencyAsync();
    public Task<IncursionListResponse> FetchIncursionsAsync()=>api.Incursions.GetCurrentAsync();
    public Task<IncursionHistoryResponse> FetchHistoryAsync(string? before)=>api.Incursions.GetHistoryAsync(before:before);
    public Task<IncursionDetail> FetchDetailAsync(long id)=>api.Incursions.GetDetailAsync(id);
}

internal sealed record CombatRuntime(Func<DateTimeOffset> Clock,Func<bool>? AutoVisible=null,bool AutomaticTimers=true,bool LoadLogos=true)
{
    internal static CombatRuntime Production()=>new(()=>DateTimeOffset.UtcNow,null,!PublicIntel.Testing,!PublicIntel.Testing);
    internal DateTime UtcNow()=>Clock().UtcDateTime;
}
