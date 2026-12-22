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

    static Marker Symbol(string name,string file) => Tint(name,file+"_32");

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

    // Decode only the structures present in this replay.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,Marker> Structures=new();
    static Marker Structure(string name,string file) =>
        Structures.GetOrAdd(file,static (key,label)=>Tint(label,key),name);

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
        4744 or 0 when type==81826 || group==4744=>Structure("昇威卫星钻探","auto_moon_miner_bracket_16px"),
        1657 or 0 when type==35832=>Structure("中型堡垒","citadelmedium"),
        1657 or 0 when type is 35833 or >=47512 and <=47516=>Structure("大型堡垒","citadellarge"),
        1657 or 0 when type is 35834 or 40340=>Structure("超大型堡垒","citadelextralarge"),
        1404 or 0 when type==35825=>Structure("中型工程复合体","engineeringcomplexmedium"),
        1404 or 0 when type==35826=>Structure("大型工程复合体","engineeringcomplexlarge"),
        1404 or 0 when type==35827=>Structure("超大型工程复合体","engineeringcomplexextralarge"),
        1406 or 0 when type==35835=>Structure("中型精炼厂","refinerymedium"),
        1406 or 0 when type==35836=>Structure("大型精炼厂","refinerylarge"),
        1876=>Structure("♦ 工程复合体","engineeringcomplexextralargenpc"),
        1924=>Structure("♦ 要塞","citadelextralarge"),
        4644=>Structure("海盗前线作战基地","fob_32"),
        2016=>Structure("昇威诱导干扰塔","cynosuraljammer"),
        2017=>Structure("昇威诱导信标","cynosuralbeacon"),
        1408=>Structure("昇威跳跃桥接","playerstargatesmall"),
        1404 or 1405 or 1406 or 1407 or 1409 or 1410 or 1657 or 2015 or 5198=>Structure("建筑","structure"),
        1003=>Structure("领土宣示设施","territorialclaimunit"),
        1004=>Structure("防御掩体","controlbunker"),
        1005=>Structure("主权干扰设施","sovereigntyblockadeunit"),
        1012=>Structure("主权中心","sov_hub_bracket_16px"),
        1025=>Structure("海关办公室","customsoffice"),
        1106=>Structure("轨道建设平台","constructionplatform"),
        4736=>Structure("轨道天钩","skyhook_bracket_16px"),
        4810=>Structure("雇佣兵巢穴","mercenary_den_bracket_16px"),
        311=>Structure("提炼阵列","mobilereprocessingarray"),
        363=>Structure("舰船维护阵列","shipmaintenancearray"),
        365=>Structure("控制塔","controltower"),
        397=>Structure("装配阵列","assemblyarray"),
        404=>Structure("筒仓","silo"),
        413=>Structure("实验室","mobilelab"),
        416=>Structure("卫星采集阵列","moonmining"),
        417=>Structure("导弹发射台","mobilesentrymissile"),
        426=>Structure("射弹炮台","mobilesentryprojectile"),
        430=>Structure("激光炮台","mobilesentrylaser"),
        438=>Structure("反应堆","mobilereactor"),
        439=>Structure("电子战炮台","batteryelectronicwarfare"),
        440=>Structure("感应抑阻炮台","batterysensordampening"),
        441=>Structure("停滞缠绕炮台","batterystasiswebification"),
        443=>Structure("跃迁扰频炮台","batterywarpscrambling"),
        444=>Structure("护盾增强阵列","shieldhardeningarray"),
        449=>Structure("混合炮台","mobilesentryhybrid"),
        471=>Structure("军团机库阵列","corphangararray"),
        707=>Structure("跳跃通道阵列","jumpportalarray"),
        837=>Structure("能量中和炮台","batteryenergyneutralizing"),
        838=>Structure("诱导力场发生阵列","cynosuralgeneratorarray"),
        839=>Structure("诱导干扰阵列","cynosuralsystemjammer"),
        1212=>Structure("个人机库","personalhangararray"),
        1282=>Structure("压缩阵列","compressionarray"),
        361=>Structure("机动跃迁扰断器","mobilewarpdisruptor"),
        1246=>Structure("移动式仓库","mobilestorage"),
        1247=>Structure("移动式虹吸装置","mobilesiphonunit"),
        1249=>Structure("移动式诱导抑制装置","mobilecynosuralinhibitor"),
        1250=>Structure("移动式牵引装置","mobiletractorunit"),
        1273=>Structure("遭遇战监测系统","encountersurveillancesystem"),
        1275=>Structure("移动式扫描抑制装置","mobilescaninhibitor"),
        1276=>Structure("移动式微型跳跃装置","mobilemicrojumpunit"),
        4093=>Structure("移动式诱导信标","cynosuralfield"),
        473 or 709 or 1297 or 1312 or 2005 or 4107 or 4137 or 4477 or 4499 or 4913=>Structure("建筑","structure"),
        2001 when type==48648=>Miner,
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
