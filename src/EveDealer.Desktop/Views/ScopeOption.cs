using System.Globalization;
using EveDealer.Desktop.Services;
using EveDealer.Core.Models;
using EveDealer.Core.Storage;

namespace EveDealer.Desktop.Views;

internal sealed record ScopeOption(string Key, string Label, long? OwnerId, string? OwnerType)
    {
        public override string ToString() => Label;

    internal static void Bind(System.Windows.Controls.ComboBox box,DesktopServices services,long? pilot, bool keepSelection = false)
    {
        List<ScopeOption> options;
        try
        {
            options=List(services.Characters).Where(x=>x.OwnerId.HasValue).ToList();
            foreach(var t in services.Db.ListPilots())
                if(!options.Any(x=>x.Key==$"char:{t.CharacterId}"))
                    options.Add(new($"char:{t.CharacterId}",$"角色：{t.CharacterName}",t.CharacterId,"character"));
        }
        catch
        {
            // A failed pilot switch must not leave the previous pilot available for refresh.
            box.ItemsSource=null;
            throw;
        }
        options.InsertRange(0,[new("all","全部归属",null,null),new("character","全部个人",null,"character"),
            new("corporation","全部军团",null,"corporation")]);
        var key = keepSelection ? (box.SelectedItem as ScopeOption)?.Key : null;
        if (box.ItemsSource is not List<ScopeOption> old || !old.SequenceEqual(options))
            box.ItemsSource = options;
        else
            options = old;
        box.SelectedItem = options.Find(x => x.Key == key) ?? options.Find(x => x.Key == $"char:{pilot}") ?? options[0];
    }

    internal string AssetStatus(List<CharacterStore.AssetStamp> stamps)
    {
        var selected=stamps.Where(s=>(OwnerType==null || s.Kind==OwnerType) &&
            (!OwnerId.HasValue || s.OwnerId==OwnerId)).ToArray();
        var oldest=selected.Min(s=>s.Updated>0 ? (long?)s.Updated : null);
        var time=oldest.HasValue ? DateTimeOffset.FromUnixTimeSeconds(oldest.Value).ToLocalTime().ToString("MM-dd HH:mm") : "暂无同步时间";
        var text=selected.Length>1 ? $"库存快照 · 最早 {time}" : $"库存快照 · {time}";
        void Note(string label,int count)
        {
            if(count>0)text+=" · "+label+(selected.Length>1?$" {count}":"");
        }
        Note("上次取消",selected.Count(s=>s.Cancelled));
        Note("上次失败",selected.Count(s=>s.Failed && !s.Cancelled));
        Note("不完整",selected.Count(s=>s.Incomplete));
        if(selected.Any(s=>s.Failed || s.Cancelled))text+=" · 仅显示本地记录";
        return text;
    }

    internal async Task RefreshAsync(DesktopServices services,IHostNavigator host,bool inventory)
    {
        var label=inventory?"库存":"工业任务";
        var key=OwnerType switch
        {
            "character" when OwnerId.HasValue => $"character:{OwnerId}",
            "corporation" => $"corp-assets:{OwnerId}",
            _ => $"{label}:{Key}"
        };
        await host.RunReadAsync($"刷新{label} · {Label}",async (progress,ct)=>
        {
            var messages=new List<string>();
            if(OwnerType!="corporation")
            {
                var grant=inventory?"esi-assets.read_assets.v1":"esi-industry.read_character_jobs.v1";
                var pilots=services.Db.ListPilots(true).Where(p=>!OwnerId.HasValue || p.CharacterId==OwnerId).ToArray();
                var readers=pilots.Where(p=>p.Scopes.Split(' ').Contains(grant)).ToArray();
                int done=0,errors=0;
                var gate=new object();
                var options=new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=ct};
                await Parallel.ForEachAsync(readers,options,async (reader,token)=>
                {
                    try
                    {
                        var result=await services.CharacterSync.SyncModuleAsync(reader.CharacterId,inventory?"assets":"jobs",token);
                        if(result.Warnings.Count!=0)Interlocked.Increment(ref errors);
                    }
                    catch(Exception) when(!token.IsCancellationRequested){Interlocked.Increment(ref errors);}
                    lock(gate)
                    {
                        done++;
                        progress.Report(($"{label} · 个人 {done}/{readers.Length}",(Key=="all" && inventory?80d:100d)*done/readers.Length));
                    }
                });
                messages.Add(readers.Length==0 ? "没有已登录且具备授权的角色" :
                    $"已处理 {done} 个角色"+(errors==0?"":$" · {errors} 个角色有错误或警告，请核对快照"));
                if(pilots.Length>readers.Length)messages.Add($"未授权跳过 {pilots.Length-readers.Length} 个角色");
            }
            ct.ThrowIfCancellationRequested();
            if(inventory && OwnerType!="character")
            {
                try { messages.Add(await services.CharacterSync.SyncCorporationAssetsAsync(OwnerId,ct)); }
                catch(InvalidOperationException ex) when(!ct.IsCancellationRequested){messages.Add("军团库存未更新 · "+ex.Message);}
            }
            if(!inventory && OwnerType==null)messages.Add("军团任务请在军团总览选择读取角色刷新");
            progress.Report(($"{Label} · "+string.Join(" · ",messages),100));
        },refreshSnapshots:true,resourceKey:key);
    }

    internal static List<ScopeOption> List(CharacterStore store)
    {
            var options = new List<ScopeOption>
            {
                new("none", "不抵扣", null, null)
            };

            var chars = store.ListCharacters();
            var seenChar = new HashSet<long>();
            var seenCorp = new HashSet<long>();

            if (chars.Count > 0)
                options.Add(new("all", "全部机库和未锁容器（跨站需搬运）", null, "all"));

            foreach (var ch in chars)
            {
                if (seenChar.Add(ch.CharacterId))
                {
                    var name = string.IsNullOrWhiteSpace(ch.Name) ? ch.CharacterId.ToString(CultureInfo.InvariantCulture) : ch.Name;
                    options.Add(new($"char:{ch.CharacterId}", $"角色：{name}", ch.CharacterId, "character"));
                }
                if (ch.CorporationId > 0 && seenCorp.Add(ch.CorporationId))
                {
                    var corp = string.IsNullOrWhiteSpace(ch.CorporationName) ? ch.CorporationId.ToString(CultureInfo.InvariantCulture) : ch.CorporationName;
                    options.Add(new($"corp:{ch.CorporationId}", $"军团：{corp}", ch.CorporationId, "corporation"));
                }
            }


        return options;
    }

    internal static Dictionary<int, long> LoadStockMap(CharacterStore store, ScopeOption? scope, long? locationFilter)
    {
        var map = new Dictionary<int, long>();
        if (scope is null || scope.Key == "none") return map;

        return store.ProcurementStock(scope.Key,locationFilter).Quantities;
    }


}
