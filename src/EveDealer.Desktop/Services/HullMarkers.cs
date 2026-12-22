using System.Windows;
using System.Windows.Media;

namespace EveDealer.Desktop.Services;

// Reuse one vector marker per hull class. Never infer hull size from a localized ship name.
internal static class HullMarkers
{
    internal static readonly Brush[] Palette=[Brushes.LightSlateGray,Brushes.DeepSkyBlue,Brushes.Tomato,Brushes.MediumSpringGreen,Brushes.Violet,Brushes.Orange];
    internal sealed record Marker(string Name,ImageSource[] Colors);
    static Marker Symbol(string name,string path)
    {
        var shape=Geometry.Parse(path);
        shape.Freeze();
        var variants=new ImageSource[Palette.Length];
        for(int i=0;i<Palette.Length;i++)
        {
            var drawing=new DrawingGroup();
            using(var dc=drawing.Open())
            {
                dc.DrawRectangle(Brushes.Transparent,null,new Rect(0,0,20,20));
                dc.DrawGeometry(Palette[i],null,shape);
            }
            var result=new DrawingImage(drawing);
            result.Freeze();
            variants[i]=result;
        }
        return new(name,variants);
    }
    static readonly Marker Frigate=Symbol("护卫舰","M2,14 L10,5 18,14 10,10 Z");
    static readonly Marker Destroyer=Symbol("驱逐舰","M2,12 L10,3 18,12 10,8 Z M4,17 L10,11 16,17 10,15 Z");
    static readonly Marker Cruiser=Symbol("巡洋舰","M2,11 L10,3 18,11 10,8 Z M4,12 H16 V16 H4 Z");
    static readonly Marker Battlecruiser=Symbol("战列巡洋舰","M2,9 L10,2 18,9 10,7 Z M3,10 H17 V13 H3 Z M5,15 H15 V18 H5 Z");
    static readonly Marker Battleship=Symbol("战列舰","M2,6 L10,2 18,6 V14 L10,18 2,14 Z M6,8 V12 L10,14 14,12 V8 L10,6 Z");
    static readonly Marker Dread=Symbol("无畏舰","M1,6 L7,3 V17 L1,14 Z M9,1 H11 V19 H9 Z M13,3 L19,6 V14 L13,17 Z");
    static readonly Marker Carrier=Symbol("航空母舰","M1,4 H5 V16 H1 Z M7,6 L13,3 V17 L7,14 Z M15,4 H19 V16 H15 Z");
    static readonly Marker Super=Symbol("超级航母","M1,3 H5 V17 H1 Z M7,4 L10,1 13,4 V16 L10,19 7,16 Z M15,3 H19 V17 H15 Z");
    static readonly Marker Titan=Symbol("泰坦","M1,6 L10,1 19,6 V14 L10,19 1,14 Z M4,7 V13 H7 V7 Z M13,7 V13 H16 V7 Z");
    static readonly Marker Support=Symbol("战力辅助舰","M7,2 H13 V7 H18 V13 H13 V18 H7 V13 H2 V7 H7 Z");
    static readonly Marker Hauler=Symbol("工业运输舰","M2,5 H18 V15 H2 Z M5,8 V12 H15 V8 Z");
    static readonly Marker Freighter=Symbol("大型工业舰","M1,4 H19 V16 H1 Z M4,7 V13 H7 V7 Z M9,7 V13 H11 V7 Z M13,7 V13 H16 V7 Z");
    static readonly Marker Mining=Symbol("采矿舰","M2,3 H6 V10 L10,14 14,10 V3 H18 V12 L10,19 2,12 Z");
    static readonly Marker Small=Symbol("轻型舰艇","M3,10 L10,5 17,10 10,15 Z M7,10 L10,12 13,10 10,8 Z");
    static readonly Marker Pod=Symbol("太空舱","M10,3 A5,7 0 1 0 10,17 A5,7 0 1 0 10,3 Z");
    static readonly Marker Unknown=Symbol("未分类","M2,4 L4,2 18,16 16,18 Z M16,2 L18,4 4,18 2,16 Z");
    internal static Marker For(int id)=>id switch
    {
        25 or 324 or 830 or 831 or 834 or 893 or 1283 or 1527=>Frigate,
        420 or 541 or 1305 or 1534=>Destroyer,
        26 or 358 or 832 or 833 or 894 or 906 or 963 or 1972=>Cruiser,
        419 or 540 or 1201=>Battlecruiser,
        27 or 381 or 898 or 900=>Battleship,
        485 or 4594=>Dread,547 or 5120=>Carrier,659=>Super,30=>Titan,1538=>Support,
        28 or 380 or 1202=>Hauler,513 or 883 or 902 or 941=>Freighter,463 or 543=>Mining,
        29=>Pod,31 or 237 or 5087=>Small,_=>Unknown
    };
}
