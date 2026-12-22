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

    static Marker Symbol(string name,string file)
    {
        var source=Bracket(file+"_32");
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

    // Local vector bracket for the drill, which has no matching ship class.
    static readonly Marker Drill=new("梅特诺克斯卫星钻探",Palette.Select(brush=>{
        var shape=Geometry.Parse("M1,5 L10,1 L19,5 L19,12 L10,20 L1,12 Z M5,7 H15 M10,7 V15 M7,12 L10,15 L13,12");
        var image=new DrawingImage(new GeometryDrawing(null,new Pen(brush,1.6),shape));
        image.Freeze();
        return (ImageSource)image;
    }).ToArray());

    static readonly Marker Frigate=Symbol("护卫舰","frigate"),Destroyer=Symbol("驱逐舰","destroyer"),
        Cruiser=Symbol("巡洋舰","cruiser"),Battlecruiser=Symbol("战列巡洋舰","battlecruiser"),
        Battleship=Symbol("战列舰","battleship"),Dread=Symbol("无畏舰","dreadnought"),
        Carrier=Symbol("航空母舰","carrier"),Super=Symbol("超级航母","supercarrier"),
        Titan=Symbol("泰坦","titan"),Support=Symbol("战力辅助舰","forceauxiliary"),
        Hauler=Symbol("工业运输舰","industrial"),Freighter=Symbol("货舰","freighter"),
        Command=Symbol("工业指挥舰","industrialcommand"),Mining=Symbol("采矿驳船","miningbarge"),
        Miner=Symbol("采矿护卫舰","miningfrigate"),MinerDestroyer=Symbol("采矿驱逐舰","miningdestroyer"),
        Pod=Symbol("太空舱","capsule"),Shuttle=Symbol("穿梭机","shuttle"),Rookie=Symbol("轻型护卫舰","rookie"),
        Unknown=new("未分类",new ImageSource?[Palette.Length]);

    internal static Marker For(int group,int type=0)=>group switch
    {
        4744=>Drill,
        0 when type==81826=>Drill,
        25 when type is 32880 or 89648=>Miner,
        420 when type is 89240 or 89647 or 91174=>MinerDestroyer,
        1283=>Miner,
        25 or 324 or 830 or 831 or 834 or 893 or 1527=>Frigate,
        420 or 541 or 1305 or 1534=>Destroyer,
        26 or 358 or 832 or 833 or 894 or 906 or 963 or 1972 or 5087=>Cruiser,
        419 or 540 or 1201 or 4902=>Battlecruiser,
        27 or 381 or 898 or 900=>Battleship,
        485 or 4594=>Dread,547 or 5120=>Carrier,659=>Super,30=>Titan,1538=>Support,
        28 or 380 or 1202=>Hauler,513 or 902=>Freighter,883 or 941=>Command,463 or 543=>Mining,
        29=>Pod,31 or 1022=>Shuttle,237=>Rookie,_=>Unknown
    };
}
