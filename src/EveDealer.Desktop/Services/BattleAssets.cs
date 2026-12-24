using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;

namespace EveDealer.Desktop.Services;

internal static class BattleAssets
{
    record Owner(long id,string name);
    static readonly HttpClient Images=new(new SocketsHttpHandler{UseCookies=false,AllowAutoRedirect=false,MaxConnectionsPerServer=2})
        {Timeout=TimeSpan.FromSeconds(10),MaxResponseContentBufferSize=256*1024};

    internal static async Task Names(IEsiClient esi,CharacterStore store,BattleSnapshot data,CancellationToken ct)
    {
        var ids=new HashSet<long>();
        void Add(long id){if(id>0 && ids.Count<10000)ids.Add(id);}
        foreach(var loss in data.Kills)
        {
            ct.ThrowIfCancellationRequested();
            foreach(var p in loss.Attackers.Append(loss.Victim))
            {
                Add(p.Character);Add(p.Corporation);Add(p.Alliance);
                if(ids.Count==10000)break;
            }
            if(ids.Count==10000)break;
        }
        foreach(var entry in store.GetUniverseNames(ids))data.Names[entry.Key]=entry.Value;
        async Task<Owner[]?> TryFetch(long[] batch)
        {
            try
            {
                var response=await esi.PostAsync("/universe/names/",batch,ct:ct);
                var requested=batch.ToHashSet();
                return EsiClient.Deserialize<Owner[]>(response.Body)
                    .Where(entry=>requested.Contains(entry.id) && !string.IsNullOrWhiteSpace(entry.name)).ToArray();
            }
            catch(Exception e) when(!ct.IsCancellationRequested && e is EsiHttpException or HttpRequestException or
                OperationCanceledException or System.Text.Json.JsonException){return null;}
        }
        foreach(var pair in ids.Where(id=>!data.Names.ContainsKey(id)).Chunk(500).Chunk(2))
        {
            var results=await Task.WhenAll(pair.Select(TryFetch));
            foreach(var batch in results)
                if(batch!=null)foreach(var entry in batch)data.Names[entry.id]=entry.name;
            if(results.Any(b=>b==null))break;
        }
    }

    internal sealed record Organization(long Id,bool Alliance,string Key,int Count,string Text)
    {
        public ImageSource? Logo {get;set;}
        public string Initial=>Logo!=null?"":Alliance?"盟":"团";
    }

    internal static Organization[] Organizations(BattleSnapshot snapshot)
    {
        var pilots=new Dictionary<(bool Alliance,long Id),(string Key,HashSet<long> Members)>();
        foreach(var loss in snapshot.Kills)
        foreach(var pilot in loss.Attackers.Append(loss.Victim))
        {
            var id=pilot.OrgId;
            if(id.Id<=0)continue;
            if(!pilots.TryGetValue(id,out var entry))pilots[id]=entry=(pilot.Org,[]);
            if(pilot.Character>0)entry.Members.Add(pilot.Character);
        }
        return pilots.Select(pair=>{
            var (alliance,id)=pair.Key;
            int count=pair.Value.Members.Count;
            return new Organization(id,alliance,pair.Value.Key,count,$"({count}) {snapshot.Names.GetValueOrDefault(id,"#"+id)}");
        }).OrderByDescending(o=>o.Count).ThenBy(o=>o.Key).ToArray();
    }

    static BitmapImage Decode(byte[] bytes)
    {
        using var stream=new MemoryStream(bytes);
        var image=new BitmapImage();
        image.BeginInit();image.CacheOption=BitmapCacheOption.OnLoad;image.DecodePixelWidth=64;
        image.StreamSource=stream;image.EndInit();image.Freeze();
        return image;
    }

    internal static Task<BitmapImage?> Portrait(string data,long pilot,bool online,CancellationToken ct)
    {
        var path=Path.Combine(data,"portraits");
        if(online)Directory.CreateDirectory(path);
        return ReadImage(path,pilot,"characters",online,ct);
    }

    internal static Task<BitmapImage?> ShipRender(string path,int type,bool online,CancellationToken ct)=>
        ReadImage(path,type,"types",online,ct);

    static async Task<BitmapImage?> ReadImage(string path,long id,string kind,bool online,CancellationToken token)
    {
        bool ship=kind=="types";
        string file=Path.Combine(path,(ship?id:-id)+".img");
        static bool Recoverable(Exception e)=>e is IOException or InvalidDataException or UnauthorizedAccessException or
            HttpRequestException or OperationCanceledException or NotSupportedException or FormatException or ArgumentException or
            System.Runtime.InteropServices.COMException;
        try
        {
            if(File.Exists(file))
            {
                if(File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))return null;
                if(new FileInfo(file).Length is >0 and <=256*1024)
                    return Decode(await File.ReadAllBytesAsync(file,token));
            }
        }
        catch(Exception e) when(!token.IsCancellationRequested && Recoverable(e)){}
        if(!online)return null;
        BitmapImage? result=null;
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,$"https://images.evetech.net/{kind}/{id}/{(ship?"render":kind=="characters"?"portrait":"logo")}?size=64");
            request.Headers.UserAgent.ParseAdd("EveDealer/3.6.0");
            using var response=await Images.SendAsync(request,token);
            response.EnsureSuccessStatusCode();
            var bytes=await response.Content.ReadAsByteArrayAsync(token);
            result=Decode(bytes);
            // Only replace a damaged cache entry once the new image has decoded.
            string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp,bytes,token);
                File.Move(temp,file,true);
            }
            finally {File.Delete(temp);}
        }
        catch(Exception e) when(!token.IsCancellationRequested && Recoverable(e)){}
        return result;
    }

    internal static Task LoadLogos(Organization[] entries,string path,bool online,CancellationToken ct)=>
        Parallel.ForEachAsync(entries,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=2},async (org,token)=>
        {
            org.Logo??=await ReadImage(path,org.Id,org.Alliance?"alliances":"corporations",online,token);
        });

    internal static async Task<(Dictionary<int,string> Names,Dictionary<int,ImageSource> Icons,Dictionary<int,int> Groups,Organization[] Organizations)> Ships(
        DesktopServices services,BattleSnapshot snapshot,string path,bool online,CancellationToken ct)
    {
        var types=snapshot.Kills.Select(k=>k.Victim.Ship).Concat(snapshot.Kills.SelectMany(k=>k.Attackers).Select(a=>a.Ship))
            .Where(id=>id>0).Distinct().ToArray();
        var groups=new Dictionary<int,int>();
        var names=services.IndustryStore.ShipNames(types,groups);
        var images=new Dictionary<int,ImageSource>();
        async Task<Organization[]> ReadOrganizations()
        {
            if(online)await Names(services.Esi,services.Characters,snapshot,ct);
            var rows=Organizations(snapshot);
            await LoadLogos(online?rows.Take(32).ToArray():rows,path,online,ct);
            return rows;
        }
        var organizations=ReadOrganizations();
        var ships=Parallel.ForEachAsync(types.Take(256),new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=2},async (id,token)=>{
            var bmp=await ReadImage(path,id,"types",online,token)??services.GetIconImage(id);
            if(bmp!=null)lock(images)images[id]=bmp;
        });
        await Task.WhenAll(organizations,ships);
        return (names,images,groups,await organizations);
    }
}
