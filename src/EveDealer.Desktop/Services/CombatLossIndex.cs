using System.IO;
using System.Text.Json;
using EveDealer.Core.Services;

namespace EveDealer.Desktop.Services;

// Per-request aggregation only. Never include local combat reports in public HTTP caches.
internal static class CombatLossIndex
{
    internal sealed record Period(long Key,long[] Systems,DateTimeOffset From,DateTimeOffset Until);
    internal readonly record struct Total(int Count,int Priced,decimal Value);
    internal sealed record Result(Dictionary<long,Total> Totals,int Skipped);
    // Skip pilots, fitting and positions, which can dominate snapshot allocations.
    sealed record Row(long Id,DateTimeOffset Time,int SystemId,decimal? Value);
    sealed record Report(int Version,Guid Id,Row[] Kills);

    internal static Result Read(string directory,IEnumerable<Period> periods,CancellationToken token)
    {
        var windows=periods.SelectMany(w=>w.Systems.Distinct().Select(id=>(id,w))).ToLookup(x=>x.id,x=>x.w);
        var totals=new Dictionary<long,Total>();
        var seen=new Dictionary<long,Row>();
        int skipped=0;
        if(windows.Count==0 || !Directory.Exists(directory))return new(totals,0);
        if(File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))return new(totals,1);
        foreach(var dir in Directory.EnumerateDirectories(directory))
        {
            token.ThrowIfCancellationRequested();
            if(!Guid.TryParseExact(Path.GetFileName(dir),"N",out var id))continue;
            try
            {
                if(File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)){skipped++;continue;}
                var path=Path.Combine(dir,"loss.gz");
                var scope=BattleSnapshot.ReadScope(path);
                if(!scope.Systems.Any(s=>windows[s].Any(w=>w.From<scope.To && w.Until>=scope.From)))continue;
                var report=BattleSnapshot.Read<Report>(path,token);
                if(report.Version!=1 || report.Id!=id || report.Kills is null || report.Kills.Length>BattleImport.Limit ||
                    report.Kills.Any(k=>k is null || k.Id<=0 || k.Value<0 || !scope.Includes(k.SystemId,k.Time)))
                {skipped++;continue;}
                foreach(var loss in report.Kills)
                {
                    if(!windows[loss.SystemId].Any(w=>loss.Time>=w.From && loss.Time<w.Until))continue;
                    if(seen.TryGetValue(loss.Id,out var existing))
                    {
                        if(existing.Value!=null || loss.Value==null || existing.Time!=loss.Time || existing.SystemId!=loss.SystemId)continue;
                    }
                    seen[loss.Id]=loss;
                }
            }
            catch(Exception e)when(e is IOException or InvalidDataException or JsonException or ArgumentException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }
        foreach(var loss in seen.Values)
        {
            token.ThrowIfCancellationRequested();
            foreach(var window in windows[loss.SystemId])
            {
                if(loss.Time<window.From || loss.Time>=window.Until)continue;
                var old=totals.GetValueOrDefault(window.Key);
                totals[window.Key]=new(old.Count+1,old.Priced+(loss.Value.HasValue?1:0),old.Value+loss.Value.GetValueOrDefault());
            }
        }
        return new(totals,skipped);
    }
}
