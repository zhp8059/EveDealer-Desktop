using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Resources;
using System.Windows.Media.Imaging;

namespace EveDealer.Desktop.Services;

// CCP serves NPC factions under corporations/{factionId}/logo.
// https://developers.eveonline.com/docs/services/image-server/
internal readonly record struct CombatLogo(long Id,bool Alliance=false)
{
    internal Uri Address=>new(FormattableString.Invariant(
        $"https://images.evetech.net/{(Alliance?"alliances":"corporations")}/{Id}/logo?size=64"));
}

internal sealed class CombatEmblems
{
    static readonly ResourceManager Resources=new("EveDealer.Desktop.Services.CombatLogos",typeof(CombatEmblems).Assembly);
    static readonly Lazy<IReadOnlyDictionary<long,BitmapSource>> Local=new(()=>
    {
        var result=new Dictionary<long,BitmapSource>();
        foreach(long id in new long[]{500001,500002,500003,500004,500010,500011,500019})
        {
            try
            {
                if(Resources.GetString($"Faction{id}",System.Globalization.CultureInfo.InvariantCulture) is {} bytes)
                    result[id]=Decode(Convert.FromBase64String(bytes));
            }
            catch(Exception ex) when(ex is MissingManifestResourceException or FormatException or IOException or InvalidDataException or NotSupportedException)
            {
                System.Diagnostics.Trace.WriteLine($"CCP emblem {id}: {ex.Message}");
            }
        }
        return result;
    });
    static readonly HttpClient Client=new(new SocketsHttpHandler
    {
        UseCookies=false,AllowAutoRedirect=false,MaxConnectionsPerServer=2,
        PooledConnectionLifetime=TimeSpan.FromMinutes(10)
    }){Timeout=TimeSpan.FromSeconds(6),MaxResponseContentBufferSize=256*1024};
    internal static readonly CombatEmblems Shared=new(Client,()=>DateTimeOffset.UtcNow);

    readonly HttpClient http;
    readonly Func<DateTimeOffset> clock;
    readonly SemaphoreSlim lanes=new(2);
    sealed class Entry
    {
        public readonly TaskCompletionSource<BitmapSource?> Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset Until=DateTimeOffset.MaxValue;
        public Task<BitmapSource?> Work=>Completion.Task;
    }
    readonly Dictionary<CombatLogo,Entry> cache=[];
    internal CombatEmblems(HttpClient http,Func<DateTimeOffset> clock)
    {
        this.http=http;
        this.clock=clock;
    }

    static BitmapSource Decode(byte[] data)
    {
        if(data.Length is <33 or >262144 || BinaryPrimitives.ReadUInt64BigEndian(data)!=0x89504E470D0A1A0AUL ||
            !data.AsSpan(12,4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16))!=64 ||
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20))!=64)
            throw new InvalidDataException("Unexpected CCP emblem format.");
        using var stream=new MemoryStream(data,writable:false);
        var image=new BitmapImage();
        image.BeginInit();
        image.CacheOption=BitmapCacheOption.OnLoad;
        image.CreateOptions=BitmapCreateOptions.IgnoreColorProfile;
        image.StreamSource=stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    internal static BitmapSource? Faction(long id)=>Local.Value.GetValueOrDefault(id);
    internal Task<BitmapSource?> Load(CombatLogo key,bool allowNetwork)
    {
        if(!key.Alliance && Local.Value.TryGetValue(key.Id,out var image))return Task.FromResult<BitmapSource?>(image);
        if(!allowNetwork || key.Id<=0)return Task.FromResult<BitmapSource?>(null);
        lock(cache)
        {
            var now=clock();
            if(cache.TryGetValue(key,out var old) && (!old.Work.IsCompleted || old.Until>now))return old.Work;
            if(cache.Count>=96)
            {
                var first=cache.Where(pair=>pair.Value.Work.IsCompleted).OrderBy(pair=>pair.Value.Until).FirstOrDefault();
                if(first.Value==null)return Task.FromResult<BitmapSource?>(null);
                cache.Remove(first.Key);
            }
            var entry=new Entry();
            cache[key]=entry;
            _=Complete(key,entry);
            return entry.Work;
        }
    }

    async Task Complete(CombatLogo key,Entry entry)
    {
        // Publish the expiry before waking any waiting cards. A failed image must be retryable.
        try
        {
            var image=await Fetch(key).ConfigureAwait(false);
            lock(cache)entry.Until=clock().AddMinutes(image==null?1:360);
            entry.Completion.SetResult(image);
        }
        catch(Exception ex)
        {
            lock(cache)cache.Remove(key);
            entry.Completion.SetException(ex);
        }
    }

    async Task<BitmapSource?> Fetch(CombatLogo key)
    {
        await lanes.WaitAsync().ConfigureAwait(false);
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,key.Address);
            request.Headers.UserAgent.ParseAdd("EveDealer/3.6.0");
            using var response=await http.SendAsync(request).ConfigureAwait(false);
            if(!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType!="image/png")return null;
            var data=await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return Decode(data);
        }
        catch(Exception ex)when(ex is IOException or InvalidDataException or FormatException or NotSupportedException or
            ArgumentException or HttpRequestException or OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Trace.WriteLine($"CCP emblem {key.Id}: {ex.GetType().Name}");
            return null;
        }
        finally{lanes.Release();}
    }
}
