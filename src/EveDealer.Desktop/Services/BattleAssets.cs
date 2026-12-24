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
    static readonly HttpClient Images=new(new SocketsHttpHandler{UseCookies=false,AllowAutoRedirect=false,MaxConnectionsPerServer=PublicImages.MaxDownloads,PooledConnectionLifetime=TimeSpan.FromMinutes(10)})
        {Timeout=TimeSpan.FromSeconds(6),MaxResponseContentBufferSize=256*1024};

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

    internal static readonly PublicImages Cache=new(Images);
    internal sealed class PublicImages(HttpClient client)
    {
        const int Limit=256*1024;
        internal const int MaxDownloads=8;
        readonly SemaphoreSlim lanes=new(MaxDownloads);
        long resumeAt;
        readonly record struct Id(string File,string Kind);
        sealed class Job
        {
            internal readonly CancellationTokenSource Stop=new();
            internal Lazy<Task<BitmapImage?>> Result=null!;
            internal int Waiters;
        }
        readonly object gate=new();
        readonly Dictionary<(Id,bool Online),Job> jobs=[];
        readonly Dictionary<Id,BitmapImage> recent=[];
        readonly Queue<Id> order=[];

        static string FileName(string path,long id,string kind)=>
            Path.Combine(path,(kind=="types"?id:-id).ToString(System.Globalization.CultureInfo.InvariantCulture)+".img");

        internal BitmapImage? CachedPortrait(string path,long id)
        {
            var key=new Id(FileName(path,id,"characters"),"characters");
            lock(gate)return recent.GetValueOrDefault(key);
        }

        // Do not allow a cache-only request to start or join an online download.
        internal async Task<BitmapImage?> Get(string path,long id,string kind,bool online,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if(id<=0 || kind is not ("characters" or "types" or "alliances" or "corporations"))return null;
            string file=FileName(path,id,kind);
            var key=new Id(file,kind);
            Job job;
            lock(gate)
            {
                if(recent.TryGetValue(key,out var hit))return hit;
                if(!jobs.TryGetValue((key,online),out job!))
                {
                    jobs[(key,online)]=job=new();
                    // Start disk/network I/O outside the lock used by the UI memory lookup.
                    job.Result=new(()=>Read(file,id,kind,online,job.Stop.Token));
                }
                job.Waiters++;
            }
            try
            {
                var result=await job.Result.Value.WaitAsync(ct).ConfigureAwait(false);
                if(result!=null)lock(gate)
                {
                    if(recent.TryAdd(key,result))
                    {
                        order.Enqueue(key);
                        if(order.Count>256)recent.Remove(order.Dequeue());
                    }
                }
                return result;
            }
            finally
            {
                bool last;
                lock(gate)
                {
                    last=--job.Waiters==0;
                    if(last)jobs.Remove((key,online));
                }
                if(last)
                {
                    if(!job.Result.Value.IsCompleted)job.Stop.Cancel();
                    job.Stop.Dispose();
                }
            }
        }

        static bool Recoverable(Exception e)=>e is IOException or InvalidDataException or UnauthorizedAccessException or
            HttpRequestException or OperationCanceledException or NotSupportedException or FormatException or ArgumentException or
            System.Runtime.InteropServices.COMException;

        async Task<BitmapImage?> Read(string file,long id,string kind,bool online,CancellationToken token)
        {
            try
            {
                if(File.Exists(file))
                {
                    if(File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))return null;
                    if(new FileInfo(file).Length is >0 and <=Limit)
                        return Decode(await File.ReadAllBytesAsync(file,token).ConfigureAwait(false));
                }
            }
            catch(Exception e) when(!token.IsCancellationRequested && Recoverable(e)){}
            if(!online)return null;
            await lanes.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if(Environment.TickCount64<Interlocked.Read(ref resumeAt))return null;
                var variant=kind switch{"types"=>"render","characters"=>"portrait",_=>"logo"};
                using var request=new HttpRequestMessage(HttpMethod.Get,FormattableString.Invariant(
                    $"https://images.evetech.net/{kind}/{id}/{variant}?size=64"));
                request.Version=System.Net.HttpVersion.Version20;
                request.VersionPolicy=HttpVersionPolicy.RequestVersionOrLower;
                request.Headers.UserAgent.ParseAdd("EveDealer/3.6.0");
                using var response=await client.SendAsync(request,token).ConfigureAwait(false);
                if(response.StatusCode==System.Net.HttpStatusCode.TooManyRequests)
                {
                    var retry=response.Headers.RetryAfter;
                    var wait=retry?.Delta??(retry?.Date-DateTimeOffset.UtcNow)??TimeSpan.FromSeconds(15);
                    lock(gate)resumeAt=Math.Max(resumeAt,Environment.TickCount64+(long)Math.Clamp(wait.TotalMilliseconds,1000,3600000));
                }
                if(!response.IsSuccessStatusCode)return null;
                var bytes=await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                if(bytes.Length is 0 or >Limit)return null;
                var image=Decode(bytes);
                // A read-only data directory must not prevent showing a valid response.
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    var temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
                    try
                    {
                        await File.WriteAllBytesAsync(temp,bytes,token).ConfigureAwait(false);
                        File.Move(temp,file,true);
                    }
                    finally {File.Delete(temp);}
                }
                catch(Exception e) when(!token.IsCancellationRequested && Recoverable(e)){}
                return image;
            }
            catch(Exception e) when(!token.IsCancellationRequested && Recoverable(e)){return null;}
            finally {lanes.Release();}
        }
    }

    internal static async Task<BitmapImage?> ShipRender(string path,int type,bool online,CancellationToken ct)
    {
        // Preserve old snapshots, deduplicate new renders across reports.
        if(Guid.TryParseExact(Path.GetFileName(path),"N",out _) && Path.GetDirectoryName(path) is {} parent)
        {
            var legacy=await Cache.Get(path,type,"types",false,ct);
            if(legacy!=null)return legacy;
            path=Path.Combine(parent,"shared-ships");
        }
        return await Cache.Get(path,type,"types",online,ct);
    }

    internal static Task LoadLogos(Organization[] entries,string path,bool online,CancellationToken ct)=>
        Parallel.ForEachAsync(entries,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=2},async (org,token)=>
        {
            org.Logo??=await Cache.Get(path,org.Id,org.Alliance?"alliances":"corporations",online,token);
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
            var download=online && !services.Config.OfflineImages;
            await LoadLogos(download?rows.Take(32).ToArray():rows,path,download,ct);
            return rows;
        }
        var organizations=ReadOrganizations();
        var ships=Parallel.ForEachAsync(types.Take(256),new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=2},async (id,token)=>{
            var bmp=await ShipRender(path,id,false,token)??services.GetIconImage(id);
            if(bmp!=null)lock(images)images[id]=bmp;
        });
        await Task.WhenAll(organizations,ships);
        return (names,images,groups,await organizations);
    }
}
