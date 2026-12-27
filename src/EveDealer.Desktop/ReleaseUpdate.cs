using System.IO.Compression;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveDealer.Desktop;

internal sealed record ReleaseUpdate(string Version, Uri Url, long Size, string Hash)
{
    const string Repo="zhp8059/EveDealer-Desktop-Releases";
    const string Feed="https://api.github.com/repos/"+Repo+"/releases";
    internal const string Releases="https://github.com/"+Repo+"/releases";
    internal Uri Page {get;private init;}=new(Releases);
    internal bool IsArchive=>Url.AbsolutePath.EndsWith(".zip",StringComparison.Ordinal);
    static bool IsPreview(string version)=>version.Contains("-preview.",StringComparison.Ordinal) || version.Contains("-R",StringComparison.Ordinal);
    static readonly HttpClient Web=new(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false})
        {Timeout=TimeSpan.FromMinutes(12),MaxResponseContentBufferSize=2*1024*1024};
    static (Version Number,int Stage,int Revision)? Number(string version)
    {
        var match=Regex.Match(version,@"^v?([0-9]+\.[0-9]+\.[0-9]+)(?:-(preview\.|R)([0-9]+))?\z");
        if(!match.Success || !System.Version.TryParse(match.Groups[1].Value,out var number))return null;
        if(!match.Groups[2].Success)return (number,2,0);
        return int.TryParse(match.Groups[3].Value,out int revision) ? (number,match.Groups[2].Value=="R" ? 1 : 0,revision) : null;
    }
    internal static ReleaseUpdate? Parse(string json,string current)
    {
        using var response=JsonDocument.Parse(json);
        var root=response.RootElement;
        var newest=Number(current)??throw new InvalidDataException("当前版本号格式不正确。");
        JsonElement release=default;
        string tag="";
        foreach(var entry in root.ValueKind==JsonValueKind.Array ? root.EnumerateArray().ToArray() : new[]{root})
        {
            if(entry.GetProperty("draft").GetBoolean())continue;
            var candidate=entry.GetProperty("tag_name").GetString()??"";
            if(!IsPreview(current) && (IsPreview(candidate) || entry.TryGetProperty("prerelease",out var pre) && pre.GetBoolean()))continue;
            if(Number(candidate) is not {} number || number.CompareTo(newest)<=0)continue;
            newest=number;
            release=entry;
            tag=candidate;
        }
        if(release.ValueKind==JsonValueKind.Undefined)return null;
        var version=tag.TrimStart('v');
        var prefix=$"EveDealer-{version}-win-x64";
        var assets=release.GetProperty("assets");
        JsonElement Find(string name)=>assets.EnumerateArray().SingleOrDefault(x=>x.GetProperty("name").GetString()==name);
        var asset=Find(prefix+".exe");
        if(asset.ValueKind==JsonValueKind.Undefined)asset=Find(prefix+".zip");
        if(asset.ValueKind==JsonValueKind.Undefined)throw new InvalidDataException($"发布页缺少 {prefix}.exe 或 .zip");
        var name=asset.GetProperty("name").GetString();
        var digest=asset.GetProperty("digest").GetString();
        var size=asset.GetProperty("size").GetInt64();
        var url=$"{Releases}/download/{tag}/{name}";
        if(size is <=0 or >536870912 || digest==null || !Regex.IsMatch(digest,@"^sha256:[0-9a-fA-F]{64}\z") ||
           asset.GetProperty("browser_download_url").GetString()!=url)
            throw new InvalidDataException("安装包地址、长度或 SHA-256 信息无效。");
        return new(version,new Uri(url),size,digest[7..].ToUpperInvariant()){Page=new Uri($"{Releases}/tag/{tag}")};
    }

    static async Task<HttpResponseMessage> Request(Uri url,HttpCompletionOption option,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,url);
        request.Headers.UserAgent.ParseAdd("EveDealer-Desktop");
        return await Web.SendAsync(request,option,ct).ConfigureAwait(false);
    }
    internal static async Task<ReleaseUpdate?> Check(CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var url=Feed+(IsPreview(App.ReleaseVersion)?"?per_page=30":"/latest");
        using var response=await Request(new Uri(url),HttpCompletionOption.ResponseContentRead,timeout.Token);
        if(response.StatusCode==HttpStatusCode.NotFound)throw new InvalidOperationException("没有可访问的公开发布，请确认发布渠道。");
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync(timeout.Token),App.ReleaseVersion);
    }

    internal async Task<string> Download(string path,IProgress<(string,double)> progress,CancellationToken ct)
    {
        var uri=Url;
        for(int i=0;i<4;i++)
        {
            using var response=await Request(uri,HttpCompletionOption.ResponseHeadersRead,ct);
            if((int)response.StatusCode is >=300 and <400 && response.Headers.Location is {} location)
            {
                if(!location.IsAbsoluteUri || location.Scheme!="https" || !location.IsDefaultPort || location.UserInfo!="" ||
                   !location.Host.EndsWith(".githubusercontent.com",StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("安装包的重定向地址不受信任。");
                uri=location;
                continue;
            }
            response.EnsureSuccessStatusCode();
            await using var input=await response.Content.ReadAsStreamAsync(ct);
            return await StagePackage(input,path,progress,ct);
        }
        throw new InvalidDataException("下载重定向次数过多。");
    }

    internal async Task<string> StagePackage(Stream input,string path,IProgress<(string,double)> progress,CancellationToken ct)
    {
        await using var output=new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,81920,true);
        if(!IsArchive)
        {
            await CopyChecked(input,output,progress,ct);
            return Hash;
        }

        await using var archive=new FileStream(path+".zip",FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,81920,
            FileOptions.Asynchronous|FileOptions.DeleteOnClose);
        await CopyChecked(input,archive,progress,ct);
        archive.Position=0;
        using var zip=new ZipArchive(archive,ZipArchiveMode.Read,true);
        if(zip.Entries.Count!=1 || zip.Entries[0].FullName!="EveDealer.Desktop.exe" ||
           zip.Entries[0].Length is <=0 or >536870912)
            throw new InvalidDataException("更新包必须仅包含一个 EveDealer.Desktop.exe。");
        var entry=zip.Entries[0];
        await using var exe=entry.Open();
        var buffer=new byte[81920];
        int read;
        while((read=await exe.ReadAsync(buffer,ct))>0)
        {
            if(output.Length+read>entry.Length)throw new InvalidDataException("程序超出声明长度。");
            await output.WriteAsync(buffer.AsMemory(0,read),ct);
        }
        if(output.Length!=entry.Length)throw new InvalidDataException("程序长度不符。");
        output.Position=0;
        return Convert.ToHexString(await SHA256.HashDataAsync(output,ct));
    }

    internal async Task CopyChecked(Stream input,Stream output,IProgress<(string,double)> progress,CancellationToken ct)
    {
        var buffer=new byte[81920];
        int last=-1;
        long count=0;
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int read;
        while((read=await input.ReadAsync(buffer,ct))>0)
        {
            count+=read;
            if(count>Size)throw new InvalidDataException("下载超出发布大小。");
            hash.AppendData(buffer,0,read);
            await output.WriteAsync(buffer.AsMemory(0,read),ct);
            int percent=(int)(count*100/Size);
            if(percent!=last)progress.Report(($"正在下载 {Version} · {percent}%",last=percent));
        }
        if(count!=Size || Convert.ToHexString(hash.GetHashAndReset())!=Hash)throw new InvalidDataException("安装包长度或 SHA-256 校验失败。");
    }
}
