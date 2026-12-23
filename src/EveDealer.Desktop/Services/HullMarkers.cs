using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EveDealer.Desktop.Services;

// CCP Brackets, Tranquility build 3857798. Keep the original alpha and shadow for every side.
internal static class HullMarkers
{
    internal static readonly SolidColorBrush[] Palette=[Brushes.LightSlateGray,Brushes.SkyBlue,Brushes.IndianRed,Brushes.MediumSpringGreen,Brushes.Violet,Brushes.Orange];
    internal sealed record Marker(string Name,ImageSource?[] Colors);

    internal static BitmapSource Bracket(string file)
    {
        using var stream=typeof(HullMarkers).Assembly.GetManifestResourceStream($"Brackets.{file}.png")
            ??throw new System.IO.InvalidDataException($"缺少内置图标 {file}");
        var frame=BitmapFrame.Create(stream,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
        var image=new FormatConvertedBitmap(frame,PixelFormats.Bgra32,null,0);
        image.Freeze();
        return image;
    }

    static Marker Tint(string name,string file)
    {
        var source=Bracket(file);
        var stride=source.PixelWidth*4;
        var pixels=new byte[stride*source.PixelHeight];
        var variants=new ImageSource[Palette.Length];
        for(int i=0;i<Palette.Length;i++)
        {
            source.CopyPixels(pixels,stride,0);
            var tint=Palette[i].Color;
            for(int p=0;p<pixels.Length;p+=4)
            {
                pixels[p]=(byte)(pixels[p]*tint.B/255);
                pixels[p+1]=(byte)(pixels[p+1]*tint.G/255);
                pixels[p+2]=(byte)(pixels[p+2]*tint.R/255);
            }
            var result=BitmapSource.Create(source.PixelWidth,source.PixelHeight,96,96,PixelFormats.Bgra32,null,pixels,stride);
            result.Freeze();
            variants[i]=result;
        }
        return new(name,variants);
    }

    sealed record Entry(string File,string Name,int[] Groups,int[] Types);
    static readonly Dictionary<int,Lazy<Marker>> ByType=new(),ByGroup=new();
    static readonly Marker Unknown=new("未分类",new ImageSource?[Palette.Length]);

    static HullMarkers()
    {
        using var stream=typeof(HullMarkers).Assembly.GetManifestResourceStream("bracket-map.json")!;
        foreach(var row in System.Text.Json.JsonSerializer.Deserialize<Entry[]>(stream)!)
        {
            var marker=new Lazy<Marker>(()=>Tint(row.Name,row.File));
            foreach(var type in row.Types)ByType.Add(type,marker);
            foreach(var group in row.Groups)ByGroup.Add(group,marker);
        }
    }

    // The type index includes CCP's group/category defaults even without a local SDE.
    internal static Marker For(int group,int type=0)=>
        type is 40658 or 41235 ? Unknown : // CCP 2383, explicitly no bracket even if the group has one.
        (ByType.GetValueOrDefault(type)??ByGroup.GetValueOrDefault(group))?.Value??Unknown;
}
