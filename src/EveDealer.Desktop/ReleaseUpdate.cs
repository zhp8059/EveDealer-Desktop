using System.Diagnostics;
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
    const string Latest="https://api.github.com/repos/"+Repo+"/releases/latest";
    static readonly HttpClient Web=new(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false})
        {Timeout=TimeSpan.FromMinutes(12),MaxResponseContentBufferSize=2*1024*1024};
    static (Version Number,int Preview) Number(string version)
    {
        var match=Regex.Match(version,@"^v?(\d+\.\d+\.\d+)(?:-preview\.(\d+))?\z");
        if(!match.Success)throw new InvalidDataException("发布版本号格式不正确。");
        return (System.Version.Parse(match.Groups[1].Value),match.Groups[2].Success?int.Parse(match.Groups[2].Value):int.MaxValue);
    }
    internal static ReleaseUpdate? Parse(string json,string current)
    {
        using var response=JsonDocument.Parse(json);
        var release=response.RootElement;
        var tag=release.GetProperty("tag_name").GetString()!;
        if(release.GetProperty("draft").GetBoolean() || Number(tag).CompareTo(Number(current))<=0)return null;
        var version=tag.TrimStart('v');
        var name=$"EveDealer-{version}-win-x64.exe";
        var asset=release.GetProperty("assets").EnumerateArray().SingleOrDefault(x=>x.GetProperty("name").GetString()==name);
        if(asset.ValueKind==JsonValueKind.Undefined)throw new InvalidDataException($"发布页缺少 {name}");
        var digest=asset.GetProperty("digest").GetString();
        var size=asset.GetProperty("size").GetInt64();
        var url=$"https://github.com/{Repo}/releases/download/{tag}/{name}";
        if(size is <=0 or >536870912 || digest==null || !Regex.IsMatch(digest,@"^sha256:[0-9a-fA-F]{64}\z") ||
           asset.GetProperty("browser_download_url").GetString()!=url)
            throw new InvalidDataException("安装包地址、长度或 SHA-256 信息无效。");
        return new(version,new Uri(url),size,digest[7..].ToUpperInvariant());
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
        using var response=await Request(new Uri(Latest),HttpCompletionOption.ResponseContentRead,timeout.Token);
        if(response.StatusCode==HttpStatusCode.NotFound)throw new InvalidOperationException("没有可访问的公开正式发布，请确认仓库和最新发布状态。");
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync(timeout.Token),App.VersionLabel);
    }

    internal async Task Download(string path,IProgress<(string,double)> progress,CancellationToken ct)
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
            await using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true);
            await CopyChecked(input,output,progress,ct);
            return;
        }
        throw new InvalidDataException("下载重定向次数过多。");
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
