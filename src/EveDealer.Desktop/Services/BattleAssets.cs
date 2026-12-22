using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;

namespace EveDealer.Desktop.Services;

internal static class BattleAssets
{
    record Owner(long id,string name);
    static readonly HttpClient Images=new(new SocketsHttpHandler{UseCookies=false,AllowAutoRedirect=false,MaxConnectionsPerServer=2})
        {Timeout=TimeSpan.FromSeconds(10),MaxResponseContentBufferSize=256*1024};

    internal static async Task Names(DesktopServices services,BattleSnapshot data,CancellationToken ct)
    {
        var ids=data.Kills.SelectMany(k=>k.Attackers.Append(k.Victim))
            .SelectMany(p=>new[]{p.Character,p.Corporation,p.Alliance}).Where(i=>i>0).Distinct().Take(10000).ToArray();
        foreach(var entry in services.Characters.GetUniverseNames(ids))data.Names[entry.Key]=entry.Value;
        foreach(var batch in ids.Where(id=>!data.Names.ContainsKey(id)).Chunk(500))
        {
            try
            {
                var r=await services.Esi.PostAsync("/universe/names/",batch,ct:ct);
                foreach(var entry in EsiClient.Deserialize<Owner[]>(r.Body))data.Names[entry.id]=entry.name;
            }
            catch(Exception e) when(!ct.IsCancellationRequested && e is EsiHttpException or HttpRequestException or
                OperationCanceledException or System.Text.Json.JsonException){break;}
        }
    }

    internal static async Task<(Dictionary<int,string> Names,Dictionary<int,ImageSource> Icons,Dictionary<int,int> Groups)> Ships(
        DesktopServices services,BattleSnapshot snapshot,string path,bool online,CancellationToken ct)
    {
        var types=snapshot.Kills.Select(k=>k.Victim.Ship).Concat(snapshot.Kills.SelectMany(k=>k.Attackers).Select(a=>a.Ship))
            .Where(id=>id>0).Distinct().ToArray();
        var groups=new Dictionary<int,int>();
        var names=services.IndustryStore.ShipNames(types,groups);
        var images=new Dictionary<int,ImageSource>();
        await Parallel.ForEachAsync(types.Take(256),new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=2},async (id,token)=>{
            string file=Path.Combine(path,id+".img");
            BitmapImage? bmp=null;
            try
            {
                bool local=File.Exists(file);
                if(local || online)
                {
                    if(local && new FileInfo(file).Length>256*1024)throw new InvalidDataException();
                    var bytes=local?await File.ReadAllBytesAsync(file,token):
                        await Images.GetByteArrayAsync($"https://images.evetech.net/types/{id}/render?size=64",token);
                    using var stream=new MemoryStream(bytes);
                    var image=new BitmapImage();
                    image.BeginInit();image.CacheOption=BitmapCacheOption.OnLoad;image.DecodePixelWidth=64;
                    image.StreamSource=stream;image.EndInit();image.Freeze();bmp=image;
                    if(!local)await File.WriteAllBytesAsync(file,bytes,token);
                }
            }
            catch(Exception ex) when(!token.IsCancellationRequested && ex is IOException or InvalidDataException or
                HttpRequestException or OperationCanceledException or NotSupportedException or FormatException or ArgumentException){}
            bmp??=services.GetIconImage(id);
            if(bmp!=null)lock(images)images[id]=bmp;
        });
        return (names,images,groups);
    }
}
