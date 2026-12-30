using Microsoft.Win32;
using System.IO;
using System.Text;

namespace Dealer.TQ;
internal static class ExchangeFile
{
    // Paste inside the app. No URL registration, network request or file path is accepted.
    internal static string Link(string kind,string json)
    {
        var bytes=Encoding.UTF8.GetBytes(json);
        if(bytes.Length>120000)throw new ArgumentException("方案过长，请改用文件交换");
        return $"evedealer://{kind}/v1#"+System.Buffers.Text.Base64Url.EncodeToString(bytes);
    }
    internal static string Unwrap(string kind,string raw)
    {
        var text=raw.Trim();
        if(!text.StartsWith("evedealer:",StringComparison.OrdinalIgnoreCase))return text;
        var prefix=$"evedealer://{kind}/v1#";
        if(!text.StartsWith(prefix,StringComparison.Ordinal)||text.Length>160000+prefix.Length)
            throw new ArgumentException("链接类型或版本不匹配，或内容过长");
        try{
            return new UTF8Encoding(false,true).GetString(System.Buffers.Text.Base64Url.DecodeFromChars(text.AsSpan(prefix.Length)));
        }
        catch(Exception e) when(e is FormatException or DecoderFallbackException){
            throw new ArgumentException("分享链接不完整，请重新复制");
        }
    }

    internal static string? Open(int limit)
    {
        var dialog=new OpenFileDialog{Filter="JSON 文件|*.json",CheckFileExists=true};
        if(dialog.ShowDialog()!=true)return null;
        using var file=File.OpenRead(dialog.FileName);
        if(file.Length==0 || file.Length>limit*4L)throw new ArgumentException("文件为空或过大");
        using var reader=new StreamReader(file,new UTF8Encoding(false,true),false);
        var value=reader.ReadToEnd().TrimStart('\uFEFF');
        if(value.Length>limit)throw new ArgumentException("内容过长");
        return value;
    }

    internal static void Save(string title,string json)
    {
        var dialog=new SaveFileDialog{Filter="JSON 文件|*.json",FileName=title+".json",DefaultExt=".json",OverwritePrompt=true};
        if(dialog.ShowDialog()!=true)return;
        var tmp=Path.Combine(Path.GetDirectoryName(dialog.FileName)!,Path.GetRandomFileName());
        try
        {
            File.WriteAllText(tmp,json);
            File.Move(tmp,dialog.FileName,true);
        }
        finally {if(File.Exists(tmp))File.Delete(tmp);}
    }
}
