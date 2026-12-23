using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using MaoshaPort.Starmap;

namespace EveDealer.Desktop.Views;

// The map has its own retained visual so camera input doesn't invalidate the timeline.
internal sealed class BattlePlot : FrameworkElement
{
    internal static readonly Brush[] Palette=HullMarkers.Palette;
    static readonly Pen[] outlines=Palette.Select(b=>new Pen(b,2)).ToArray();
    static readonly Pen axis=new(Brushes.SlateGray,1);
    static readonly Brush space=new SolidColorBrush(Color.FromRgb(7,13,17));
    static readonly Pen line=new(Brushes.Turquoise,1.6);
    static readonly Typeface font=new("Microsoft YaHei UI");
    internal readonly Dictionary<int,ImageSource> Images=[];
    internal readonly Dictionary<int,int> Groups=[];
    internal const bool DefaultShowPlane=true;
    internal bool ShowPlane=DefaultShowPlane;
    internal int Scenery;
    internal Dictionary<int,BattleLandmark[]> Landmarks=[];
    sealed class Reference(BattleLandmark mark,Point anchor,Point centre)
    {
        internal readonly BattleLandmark Mark=mark;
        internal readonly Point Origin=anchor,Display=centre;
        internal int Count=1;
        internal Rect Tag=Rect.Empty;
        internal bool IconOnRight;
    }
    readonly List<Reference> references=[];
    static readonly Vector[] offsets=[new(),new(0,-25),new(25,0),new(0,25),new(-25,0),new(25,-25),new(-25,25),new(-25,-25),new(25,25)];
    static readonly int[] labelOffsets=[-27,12,-44,29];
    internal Loss[][] Clusters {get;private set;}=[];
    internal int Cluster {get;private set;}=-1;
    internal Action<int>? ChooseCluster;
    readonly Dictionary<long,int> membership=[];
    (BattlePoint Centre,double Radius)[] areas=[];
    (BattlePoint Centre,double Radius) full;
    readonly List<(Point Point,int Index)> locator=[];
    readonly record struct Projected(double Depth,int Index,Point Point):IComparable<Projected>
    {
        public int CompareTo(Projected other)=>Depth!=other.Depth?Depth.CompareTo(other.Depth):Index.CompareTo(other.Index);
    }
    readonly List<Projected> projected=[];
    const int CellSize=16;
    int[] occupiedCells=[], previousHit=[];
    int hitColumns,hitRows;
    static (BattlePoint Centre,double Radius) Extent(BattlePoint[] points)
    {
        var c=new BattlePoint((points.Min(p=>p.X)+points.Max(p=>p.X))/2,
            (points.Min(p=>p.Y)+points.Max(p=>p.Y))/2,(points.Min(p=>p.Z)+points.Max(p=>p.Z))/2);
        return (c,Math.Max(4*FocusMetres,Math.Sqrt(points.Max(p=>DistanceSquared(p,c)))));
    }

    static double DistanceSquared(BattlePoint p,BattlePoint c)=>
        (p.X-c.X)*(p.X-c.X)+(p.Y-c.Y)*(p.Y-c.Y)+(p.Z-c.Z)*(p.Z-c.Z);

    internal string AreaLabel(int index)
    {
        if(index<0)return "全部战场";
        string name=$"战场 {index+1} · {Clusters[index].Length:N0} 条";
        if(Scenery!=2 && index<5 && Landmarks.GetValueOrDefault(FocusId) is {Length:>0} marks)
            name+=" · "+marks.MinBy(m=>DistanceSquared(m.Position,areas[index].Centre))!.Label;
        return name;
    }

    internal int ClusterOf(long id)=>membership.GetValueOrDefault(id,-1);
    internal void ShowCluster(int index)
    {
        if(index< -1 || index>=areas.Length)return;
        Cluster=index;
        bounds[FocusId]=index<0?full:areas[index];
        Reset();
    }

    void Locator(DrawingContext dc,double width,double height)
    {
        var centre=new Point(width-64,height-66);
        var anchors=Landmarks.GetValueOrDefault(FocusId)??[];
        var origin=anchors.FirstOrDefault(m=>m.Kind=="sun")?.Position??new BattlePoint(0,0,0);
        Vector Xz(BattlePoint p)=>new(p.X-origin.X,origin.Z-p.Z);
        var radius=areas.Max(a=>Xz(a.Centre).Length);
        foreach(var m in anchors)
            if(m.Kind is "planet" or "stargate")radius=Math.Max(radius,Xz(m.Position).Length);
        double scale=49/Math.Log(2+radius/1e8);
        Point Map(BattlePoint p)
        {
            var v=Xz(p);
            double d=v.Length;
            return d==0?centre:centre+v*(scale*Math.Log(1+d/1e8)/d);
        }
        dc.DrawEllipse(space,gridLine,centre,56,56);
        dc.DrawEllipse(null,gridLine,centre,30,30);
        dc.DrawEllipse(Brushes.Khaki,null,centre,2,2);
        foreach(var mark in anchors)
            if(mark.Kind is "planet" or "stargate")dc.DrawEllipse(Brushes.SlateGray,null,Map(mark.Position),1.5,1.5);
        for(int i=0;i<areas.Length;i++)
        {
            var p=Map(areas[i].Centre);
            locator.Add((p,i));
            dc.DrawEllipse(Brushes.IndianRed,null,p,2.5,2.5);
        }
        if(Cluster>=0)dc.DrawEllipse(null,selectedRing,locator[Cluster].Point,6,6);
    }

    readonly List<Rect> labels=[];
    static readonly Dictionary<string,(string Label,ImageSource Image)> symbols=new(){
        ["sun"]=("恒星",HullMarkers.Bracket("sun")),["planet"]=("行星",HullMarkers.Bracket("planet")),
        ["stargate"]=("星门",HullMarkers.Bracket("stargate")),
        ["moon"]=("卫星",HullMarkers.Bracket("moon")),["station"]=("空间站",HullMarkers.Bracket("station"))};
    static readonly Pen gridLine=new(new SolidColorBrush(Color.FromRgb(19,34,41)),.75);
    static readonly Pen selectedRing=new(Brushes.White,1);
    internal HullMarkers.Marker Marker(int type)=>HullMarkers.For(Groups.GetValueOrDefault(type),type);
    internal ImageSource? Icon(int type,int side)=>Mode==0?Marker(type).Colors[side]:Images.GetValueOrDefault(type);
    internal readonly Dictionary<int,StarSystem> Stars=[];
    internal readonly Dictionary<int,LossTimeline> Systems=[];
    internal readonly List<(int From,int To)> Gates=[];
    internal required BattleSides Sides;
    internal required BattleScope Scope;
    internal required Action<int,Loss?> Pick;
    internal required Func<Loss,string> Description;
    internal int Mode,FocusId,HeatSide=-1;
    internal bool HeatValue;
    internal required Action<double> Seek;
    readonly Dictionary<int,Dictionary<int,LossTimeline>> teams=[];
    readonly Dictionary<int,string> nodeHints=[];
    internal DateTimeOffset CursorUtc;
    internal LossTimeline Total=new([]);
    internal long Selected;
    readonly List<(Point Point,int Id,Loss? Kill)> hits=[];
    readonly Dictionary<(int,int),Point> cells=[];
    (ImageSource? Icon,int Pixels,int Field)[] brackets=[];
    (LossTimeline Series,Rect Box,Point Mid,BattlePoint Centre,double Unit,double Yaw,double Pitch,double Roll,int Cluster)? projection;
    int projectedThrough;
    readonly Dictionary<int,Point> nodes=[];
    readonly Dictionary<int,(BattlePoint Centre,double Radius)> bounds=[];
    double yaw=0,pitch=1.05,roll,zoom=1;
    Point start,last;
    Vector pan;
    bool rotate;
    MouseButton? dragButton;
    bool dragged, cameraPending;
    readonly DrawingVisual map = new();
    readonly DrawingVisual hover=new();
    Loss? hovered;
    protected override int VisualChildrenCount => 2;
    protected override Visual GetVisualChild(int index) => index switch{0=>map,1=>hover,_=>throw new ArgumentOutOfRangeException(nameof(index))};

    void Hover(Loss? loss,Point p=default)
    {
        if(hovered==loss)return;
        hovered=loss;
        using var dc=hover.RenderOpen();
        if(loss==null || Mode!=0)return;
        var width=IconSize(loss)*2;
        if(Icon(loss.Victim.Ship,Sides.Side(loss)) is {} icon)
            dc.DrawImage(icon,new Rect(p.X-width/2,p.Y-width/2,width,width));
        dc.DrawEllipse(null,selectedRing,p,width*.55,width*.55);
    }

    static int IconSize(Loss k)=>k.Value>=10_000_000_000m?32:16;

    static BattlePlot()
    {
        foreach(var pen in outlines)pen.Freeze();
        axis.Freeze();line.Freeze();space.Freeze();shade.Freeze();
        selectedRing.Freeze();gridLine.Freeze();
    }

    public BattlePlot()
    {
        AddVisualChild(map);
        AddVisualChild(hover);
        RenderOptions.SetBitmapScalingMode(map,BitmapScalingMode.NearestNeighbor);
        RenderOptions.SetBitmapScalingMode(hover,BitmapScalingMode.NearestNeighbor);
        ClipToBounds=true;
        Focusable=true;
        Unloaded+=(_,_)=>{
            CancelCameraFrame();
            Hover(null);
            using var empty=map.RenderOpen();
            hits.Clear();hits.TrimExcess();
            projected.Clear();projected.TrimExcess();
            occupiedCells=previousHit=[];
            hitColumns=0;
            projection=null;
            captions.Clear();
            mapDirty=true;
        };
        Loaded+=(_,_)=>{if(mapDirty)InvalidateVisual();};
        LostMouseCapture+=(_,_)=>{dragButton=null; if(cameraPending) Redraw();};
        System.Windows.Automation.AutomationProperties.SetName(this,"战场复盘 · 损失点、阵营时间线、星门热度与累计估值曲线");
        MouseDown+=(_,e)=>{
            if(dragButton!=null || e.ChangedButton is not (MouseButton.Left or MouseButton.Right))return;
            start=last=e.GetPosition(this);
            if(start.Y>=ActualHeight-58 && ActualWidth>0){Seek!(start.X/ActualWidth);e.Handled=true;return;}
            int field=Locate(start);
            if(e.ChangedButton==MouseButton.Left && field>=0){ChooseCluster?.Invoke(field);e.Handled=true;return;}
            rotate=e.ChangedButton==MouseButton.Left;
            dragged=false;
            ToolTip=null;
            if(CaptureMouse()){dragButton=e.ChangedButton;e.Handled=true;}
        };
        MouseMove+=(_,e)=>{
            var at=e.GetPosition(this);
            if(!IsMouseCaptured)
            {
                int target=Locate(at);
                if(target>=0){ToolTip=AreaLabel(target);Hover(null);return;}
                var hit=Find(at);
                if(hit.Kill!=null && hovered==hit.Kill && ToolTip!=null)return;
                Hover(hit.Kill,hit.Point);
                ToolTip=hit.Kill!=null?Description!(hit.Kill):hit.Id!=0?nodeHints.GetValueOrDefault(hit.Id):null;
                if(ToolTip==null && Mode==0)
                    foreach(var item in references)
                        if(item.Tag.Contains(at) || (item.Display-at).LengthSquared<=121)
                        {
                            var mark=item.Mark;
                            ToolTip=$"{mark.Label}  #{mark.Id}"+(item.Count>1?$"\n此处有 {item.Count} 个{symbols[mark.Kind].Label}，滚轮放大可分开查看":"");
                            break;
                        }
                return;
            }
            MoveCamera(at);
            e.Handled=true;
        };
        MouseUp+=(_,e)=>{
            if(!IsMouseCaptured || dragButton!=e.ChangedButton)return;
            var at=e.GetPosition(this);
            MoveCamera(at);
            ReleaseMouseCapture();
            if(!dragged && (at-start).LengthSquared<16 && Find(at) is {Id:>0} hit)Pick!(hit.Id,hit.Kill);
            e.Handled=true;
        };
        MouseWheel+=(_,e)=>{
            if(Mode==1)return;
            var next=Math.Clamp(zoom*(e.Delta>0?1.25:.8),.25,Mode==0?1e14:1000);
            var offset=e.GetPosition(this)-new Point(ActualWidth/2,(ActualHeight-58)/2);
            pan=offset-(offset-pan)*(next/zoom);
            zoom=next;
            QueueCameraFrame();e.Handled=true;
        };
        MouseLeave+=(_,_)=>Hover(null);
        int Locate(Point at)
        {
            double best=49;
            int result=-1;
            foreach(var spot in locator)
            {
                var d=(spot.Point-at).LengthSquared;
                if(d<best || d==best && result==Cluster){result=spot.Index;best=d;}
            }
            return result;
        }
    }

    internal (Point Point,int Id,Loss? Kill) Find(Point at)
    {
        double best=225;
        int nearest=-1;
        void Consider(int i)
        {
            var d=(hits[i].Point-at).LengthSquared;
            if(d<best || d==best && i>nearest){best=d;nearest=i;}
        }
        if(hitColumns==0)
        {
            for(int i=0;i<hits.Count;i++)Consider(i);
        }
        else
        {
            // The 15 px pick radius fits in the current cell and its eight neighbours.
            int col=(int)Math.Floor(at.X/CellSize), row=(int)Math.Floor(at.Y/CellSize);
            for(int y=Math.Max(0,row-1);y<=Math.Min(hitRows-1,row+1);y++)
                for(int x=Math.Max(0,col-1);x<=Math.Min(hitColumns-1,col+1);x++)
                    for(int h=occupiedCells[y*hitColumns+x];h!=0;h=previousHit[h-1])
                        Consider(h-1);
        }
        return nearest<0?default:hits[nearest];
    }

    void MoveCamera(Point at)
    {
        if (Mode==1 || at==last) return;
        var delta=at-last;
        dragged |= (at-start).LengthSquared>=16;
        if(rotate && Mode==0)
        {
            if((Keyboard.Modifiers&ModifierKeys.Shift)!=0)roll=Math.IEEERemainder(roll+delta.X*.009,Math.Tau);
            else {yaw=Math.IEEERemainder(yaw+delta.X*.009,Math.Tau);pitch=Math.IEEERemainder(pitch+delta.Y*.009,Math.Tau);}
        }
        else pan+=delta;
        last=at;
        QueueCameraFrame();
    }

    // Integrate every input delta, submit just the final camera state of each WPF frame.
    void QueueCameraFrame()
    {
        if (cameraPending) return;
        cameraPending=true;
        CompositionTarget.Rendering+=CameraFrame;
    }

    void CancelCameraFrame()
    {
        if(!cameraPending)return;
        CompositionTarget.Rendering-=CameraFrame;
        cameraPending=false;
    }

    void CameraFrame(object? sender,EventArgs e)
    {
        CancelCameraFrame();
        if (!IsVisible || RenderSize!=mapSize || mapDirty) {Redraw();return;}
        PaintMap(ActualWidth,ActualHeight-58);
    }

    BattlePoint? pivot;
    const double FocusMetres=10_000;
    internal void Reset(){yaw=0;pitch=1.05;roll=0;zoom=1;pan=default;pivot=null;Redraw();}

    internal void FocusLoss()
    {
        int field=ClusterOf(Selected);
        if(Cluster>=0 && field>=0 && field!=Cluster)ChooseCluster?.Invoke(field);
        if(Mode!=0 ||
           Systems[FocusId].Items.FirstOrDefault(k=>k.Id==Selected)?.Position is not {} p)return;
        FocusPosition(p);
    }

    internal void FocusPosition(BattlePoint p)
    {
        if(!bounds.TryGetValue(FocusId,out var extent))return;
        pivot=p;
        pan=default;
        var fit=Math.Max(1,Math.Min(ActualWidth,ActualHeight-58)-70)/2/extent.Radius;
        zoom=Math.Clamp(36/(fit*FocusMetres),.25,1e14);
        Redraw();
    }

    // Keep the grid legible at oblique angles without letting edge-on projections dictate the scale.
    internal static double GridMetres(double pixelsPerMetre,double normal)
    {
        double goal=36/(pixelsPerMetre*Math.Sqrt(Math.Clamp(Math.Abs(normal),.15,1)));
        if(!double.IsFinite(goal) || goal<=1)return 1;
        var decade=Math.Pow(10,Math.Floor(Math.Log10(goal)));
        return decade*((goal/decade) switch{<1.5=>1,<3.5=>2,<7.5=>5,_=>10});
    }

    void Plane(DrawingContext dc,Point origin,Vector x,Vector z,Vector depth,double unit,Rect box)
    {
        double determinant=Vector.CrossProduct(x,z);
        double metres=GridMetres(unit,determinant);
        double spacing=unit*metres;
        var a=x*spacing;
        var b=z*spacing;
        var cross=Vector.CrossProduct(a,b);
        var centre=new Point(box.Width/2,box.Height/2);
        if(Math.Abs(determinant)>.025)
        {
            // Invert the camera projection at the screen centre before picking visible grid lines.
            var shift=centre-origin;
            double ix=Vector.CrossProduct(shift,b)/cross;
            double iz=Vector.CrossProduct(a,shift)/cross;
            var divisor=1+(ix*depth.X+iz*depth.Y)*spacing;
            if(divisor>.05){ix/=divisor;iz/=divisor;}
            ix=Math.Round(ix);iz=Math.Round(iz);
            int range=(int)Math.Clamp(Math.Ceiling(box.Width/spacing),8,24);
            var grid=new StreamGeometry();
            using(var lines=grid.Open())
            {
                void Segment(double x0,double z0,double x1,double z1)
                {
                    double w0=1-(x0*depth.X+z0*depth.Y)*spacing,w1=1-(x1*depth.X+z1*depth.Y)*spacing;
                    const double near=.25;
                    if(w0<near && w1<near)return;
                    var p=a*x0+b*z0;
                    var q=a*x1+b*z1;
                    if(w0<near){p+=(q-p)*((near-w0)/(w1-w0));w0=near;}
                    if(w1<near){q+=(p-q)*((near-w1)/(w0-w1));w1=near;}
                    lines.BeginFigure(origin+p/w0,false,false);
                    lines.LineTo(origin+q/w1,true,false);
                }
                for(int i=-range;i<=range;i++)
                {
                    Segment(ix-range,iz+i,ix+range,iz+i);
                    Segment(ix+i,iz-range,ix+i,iz+range);
                }
            }
            grid.Freeze();
            dc.DrawGeometry(null,gridLine,grid);
        }
        var distance=metres>=1e10?$"{metres/149597870700d:N3} AU":metres>=1000?$"{metres/1000:N0} km":$"{metres:N0} m";
        var caption=$"XZ 透视网格 · {distance}/格";
        Label(dc,caption,Math.Max(6,box.Width-230),5,Brushes.LightSteelBlue,224);
    }

    internal void Set(Loss[] filtered)
    {
        eventLanes=chartDrawing=null;
        Total=new(filtered);
        brackets=[];
        projection=null;
        Clusters=[];
        areas=[];
        Cluster=-1;
        membership.Clear();
        Systems.Clear();bounds.Clear();teams.Clear();
        foreach(int id in Scope.Systems)
        {
            var list=filtered.Where(k=>k.SystemId==id).ToArray();
            Systems[id]=new(list);
            if(Mode==2)continue;
            if(Mode==1)teams[id]=list.GroupBy(Sides.Side).ToDictionary(g=>g.Key,g=>new LossTimeline(g.ToArray()));
            var points=list.Select(k=>k.Position).OfType<BattlePoint>().ToArray();
            if(Mode==0 && Scenery!=2 && (Scenery==1 || points.Length==0) && Landmarks.TryGetValue(id,out var anchors))
                points=[..points,..anchors.Select(m=>m.Position)];
            if(points.Length==0)continue;
            bounds[id]=Extent(points);
            if(Mode!=0 || id!=FocusId || Scenery==1)continue;
            full=bounds[id];
            Clusters=BattleClusters.Split(list);
            areas=Clusters.Select(group=>Extent(group.Select(k=>k.Position!).ToArray())).ToArray();
            for(int i=0;i<Clusters.Length;i++)
                foreach(var k in Clusters[i])membership.Add(k.Id,i);
            if(areas.Length>0){Cluster=0;bounds[id]=areas[0];}
        }
        if(Mode==0 && Systems.TryGetValue(FocusId,out var visible))
            brackets=visible.Items.Select(k=>(Icon(k.Victim.Ship,Sides.Side(k)),IconSize(k),ClusterOf(k.Id))).ToArray();
        Reset();
    }

    DrawingGroup? chartDrawing,eventLanes;
    bool mapDirty=true;
    Point chartEnd;
    Size mapSize;
    int drawnCount=-1;
    long fadeStep;
    internal void Redraw(){CancelCameraFrame();mapDirty=true;InvalidateVisual();}

    void PaintMap(double w,double h)
    {
        hitColumns=0;
        hits.Clear();references.Clear();labels.Clear();locator.Clear();Hover(null);
        using var pen=map.RenderOpen();
        if(w<80 || h<40 || Systems.Count==0)return;
        pen.PushClip(new RectangleGeometry(new Rect(0,0,w,h)));
        DrawMap(pen,w,h);
        pen.Pop();
        mapDirty=false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w=ActualWidth,h=ActualHeight-58;
        dc.DrawRectangle(space,null,new Rect(RenderSize));
        if(w<80 || h<40 || Systems.Count==0){mapDirty=true;PaintMap(w,h);return;}
        var timeline=Mode==0?Systems[FocusId]:Total;
        int count=timeline.CountAt(CursorUtc);
        if(mapSize!=RenderSize)eventLanes=null;
        if(mapSize!=RenderSize || drawnCount!=count)chartDrawing=null;
        // Opacity stops changing 15 minutes after the last visible loss.
        long step=Mode==0 && count>0 && (CursorUtc-timeline.Items[count-1].Time).TotalSeconds<900
            ? CursorUtc.ToUnixTimeSeconds()/30 : long.MinValue;
        if(mapDirty || cameraPending || chartDrawing==null || Mode==0 && step!=fadeStep)
        {
            CancelCameraFrame();
            mapSize=RenderSize;
            drawnCount=count;
            fadeStep=step;
            PaintMap(w,h);
        }
        if(chartDrawing==null)
        {
            chartDrawing=new DrawingGroup();
            using var chart=chartDrawing.Open();
            DrawTimeline(chart,timeline,count,w,h);
        }
        if(Mode==0 && timeline.Items.Length>0)
        {
            eventLanes??=DrawEvents(timeline,w,h);
            dc.DrawDrawing(eventLanes);
        }
        dc.DrawDrawing(chartDrawing);
        double x=(CursorUtc-Scope.From)/(Scope.To-Scope.From)*w;
        if(Mode==0)
        {
            dc.DrawRectangle(shade,null,new Rect(x,h,Math.Max(0,w-x),37));
            dc.DrawLine(selectedRing,new(x,h),new(x,h+37));
        }
        else
        {
            if(timeline.Known[count]>0)dc.DrawLine(line,chartEnd,new(x,chartEnd.Y));
            dc.DrawLine(axis,new(x,h),new(x,h+37));
        }
    }

    readonly Dictionary<(string Label,Brush Color,double Width,double Dpi),DrawingGroup> captions=[];
    void Label(DrawingContext dc,string label,double x,double y,Brush? brush=null,double width=320,bool center=false)
    {
        var color=brush??Brushes.Gainsboro;
        double dpi=VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var key=(label,color,width,dpi);
        if(!captions.TryGetValue(key,out var caption))
        {
            if(captions.Count>=64)captions.Clear();
            var formatted=new FormattedText(label,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,font,11,color,dpi)
                {MaxTextWidth=Math.Max(1,width),MaxLineCount=1,Trimming=TextTrimming.CharacterEllipsis};
            caption=new DrawingGroup();
            using(var ctx=caption.Open())ctx.DrawText(formatted,new Point());
            caption.Freeze();
            captions.Add(key,caption);
        }
        dc.PushTransform(new TranslateTransform(center?x+(width-caption.Bounds.Width)/2:x,y));
        dc.DrawDrawing(caption);
        dc.Pop();
    }

    void DrawMap(DrawingContext dc,double w,double h)
    {
        void Text(string label,double x,double y,Brush? brush=null,double width=320)=>Label(dc,label,x,y,brush,width);
        if(Mode==2)
        {
            var positions=Stars.Values.Select(s=>s.Position2d).ToArray();
            if(positions.Any(p=>p is not {Length:>=2} || !double.IsFinite(p[0]) || !double.IsFinite(p[1])))
            {Text("星图坐标缺失，请重新导入 SDE",10,10);return;}
            double minX=positions.Min(p=>p[0]),minY=positions.Min(p=>p[1]);
            double dx=positions.Max(p=>p[0])-minX,dy=positions.Max(p=>p[1])-minY;
            double scale=Math.Max(0,Math.Min((w-68)/Math.Max(.0001,dx),(h-90)/Math.Max(.0001,dy)))*zoom;
            foreach(var (id,star) in Stars)
                nodes[id]=new Point(w/2+(star.Position2d[0]-minX-dx/2)*scale,h/2+(star.Position2d[1]-minY-dy/2)*scale)+pan;
            foreach(var (a,b) in Gates)dc.DrawLine(axis,nodes[a],nodes[b]);
            decimal Metric(LossTimeline series)
            {
                var n=series.CountAt(CursorUtc);
                return HeatValue?series.Values[n]:n;
            }
            decimal peak=Systems.Values.Max(Metric);
            var label=HeatValue?"已知损失 ISK":"损失条数";
            var group=HeatSide<0?"全部":Sides.Labels[HeatSide];
            var maxLabel=HeatValue && Total.Known[Total.CountAt(CursorUtc)]==0?"未知":peak.ToString("N0");
            Text($"{group} · {label} · 最大 {maxLabel} · 截至下方 UTC 游标",5,1,Brushes.White,w-8);
            Text("SDE 星系地图 · 连线为星门 · 不含星系内损失点",5,h-17,Brushes.LightSteelBlue,w-8);
            foreach(var (id,p) in nodes)
            {
                var series=Systems[id];
                var n=series.CountAt(CursorUtc);
                var weight=peak>0?Math.Sqrt((double)(Metric(series)/peak)):0;
                var money=series.Known[n]>0?series.Values[n].ToString("N2")+" ISK":"估值未知";
                nodeHints[id]=$"{Stars[id].Name.Resolve()} #{id} · {n:N0} 条 · {money} · 估值覆盖 {series.Known[n]:N0}/{n:N0} · 区间缺坐标 {series.MissingPosition}";
                double r=4+weight*12;
                var color=n==0 || HeatValue && series.Known[n]==0?Brushes.Gray:HeatSide>=0?Palette[HeatSide]:
                    weight<.4?Brushes.DeepSkyBlue:weight<.8?Brushes.Gold:Brushes.OrangeRed;
                dc.DrawEllipse(color,axis,p,r,r);
                hits.Add((p,id,null));
                if(p.X>=0 && p.X<=w && p.Y>=0 && p.Y<=h)
                    Text($"{Stars[id].Name.Resolve()} · {(HeatValue?money:n.ToString("N0"))}",Math.Clamp(p.X-30,0,Math.Max(0,w-150)),p.Y>h-50?p.Y-33:p.Y+r+1);
            }
        }
        else
        {
            int cols=Mode==0?1:(int)Math.Ceiling(Math.Sqrt(Stars.Count));
            double width=w/cols,height=h/(Mode==0?1:Math.Ceiling((double)Stars.Count/cols));
            int index=0;
            var (sy,cy)=Math.SinCos(yaw);
            var (sp,cp)=Math.SinCos(pitch);
            var (sr,cr)=Math.SinCos(roll);
            var ax=new Vector(cr*cy,-cr*sy*cp-sr*sp);
            var ay=new Vector(-sr*cy,sr*sy*cp-cr*sp);
            var az=new Vector(-sy,-cy*cp);
            foreach(var (id,series) in Systems)
            {
                if(Mode==0 && id!=FocusId)continue;
                var box=new Rect(index%cols*width,index/cols*height,width,height);
                index++;
                dc.PushClip(new RectangleGeometry(box));
                if(Mode!=0)dc.DrawRectangle(null,axis,box);
                int n=series.CountAt(CursorUtc),located=0;
                string? nearest=null;
                cells.Clear();
                double unit=0;
                if(bounds.TryGetValue(id,out var extent))
                {
                    unit=Math.Max(1,Math.Min(width,height)-70)/2/extent.Radius*(Mode==0?zoom:1);
                    var c=Mode==0?pivot??extent.Centre:extent.Centre;
                    var mid=new Point(box.X+width/2,box.Y+height/2)+(Mode==0?pan:default);
                    // Keep focal length proportional to zoom so cursor-anchored zoom still scales linearly.
                    var focal=Mode==0?zoom*height*2.2:double.PositiveInfinity;
                    var depth=new Vector((-sr*cp-cr*sy*sp)/focal,-cy*sp/focal);
                    var depthY=(-cr*cp+sr*sy*sp)/focal;
                    Point Project(BattlePoint pos)
                    {
                        double x=pos.X-c.X,y=pos.Y-c.Y,z=pos.Z-c.Z;
                        var divisor=1-(x*depth.X+y*depthY+z*depth.Y)*unit;
                        return divisor<.25?new Point(-1,-1):mid+(ax*x+ay*y+az*z)*(unit/divisor);
                    }
                    if(Mode==0 && ShowPlane)
                    {
                        Plane(dc,mid,ax,az,depth,unit,box);
                    }
                    int size=Mode==0?CellSize:13;
                    (int,int) Cell(Point p)=>((int)Math.Floor(p.X/size),(int)Math.Floor(p.Y/size));
                    // Index only the current viewport. The cell stores a one-based index in hits.
                    int columns=(int)(width/size)+1, rows=(int)(height/size)+1;
                    bool dense=Mode==0 && (long)columns*rows<=262144;
                    if(dense)
                    {
                        hitColumns=columns;
                        hitRows=rows;
                        if(previousHit.Length<series.Items.Length)previousHit=new int[series.Items.Length];
                        if(occupiedCells.Length<columns*rows)occupiedCells=new int[columns*rows];
                        else Array.Clear(occupiedCells,0,columns*rows);
                    }
                    bool NearLoss(Point p)
                    {
                        var (col,row)=Cell(p);
                        for(int x=Math.Max(0,col-1);x<=Math.Min(columns-1,col+1);x++)
                            for(int y=Math.Max(0,row-1);y<=Math.Min(rows-1,row+1);y++)
                            {
                                Point point;
                                if(dense)
                                {
                                    int hit=occupiedCells[y*columns+x];
                                    if(hit==0)continue;
                                    point=hits[hit-1].Point;
                                }
                                else if(!cells.TryGetValue((x,y),out point))continue;
                                if(Math.Abs(point.X-p.X)<size-.01 && Math.Abs(point.Y-p.Y)<size-.01)return true;
                            }
                        return false;
                    }

                    // Keep the per-point loop separate from the larger label layout method.
                    DrawLosses();
                    void DrawLosses()
                    {
                        var camera=(series,box,mid,c,unit,yaw,pitch,roll,Cluster);
                        bool reuse=Mode==0 && projection==camera;
                        if(!reuse)
                        {
                            projected.Clear();
                            projectedThrough=0;
                            projection=Mode==0?camera:null;
                        }
                        // During playback, project a short lookahead only once the camera has stopped.
                        if(projectedThrough<n)
                        {
                            int limit=reuse?Math.Min(series.Items.Length,n+256):n;
                            for(int step=projectedThrough;step<limit;step++)
                            {
                                int i=Mode==0?step:n-1-step;
                                var k=series.Items[i];
                                if(k.Position is not {} pos || Cluster>=0 && brackets[i].Field!=Cluster)continue;
                                var p=Project(pos);
                                if(!box.Contains(p))continue;
                                if(Mode==1 && k.Id!=Selected && !cells.TryAdd(Cell(p),p))continue;
                                double z=(pos.X-c.X)*depth.X+(pos.Y-c.Y)*depthY+(pos.Z-c.Z)*depth.Y;
                                projected.Add(new(z,i,p));
                            }
                            projectedThrough=limit;
                            if(Mode==0)
                                projected.Sort();
                        }
                        located=n;
                        if(series.MissingPosition!=0)
                            for(int i=0;i<n;i++)if(series.Items[i].Position==null)located--;
                        Point? selected=null;
                        foreach(var (_,i,p) in projected)
                        {
                            if(i>=n)continue;
                            var k=series.Items[i];
                            int pixels=Mode==0?brackets[i].Pixels:size;
                            var rect=new Rect(p.X-pixels/2d,p.Y-pixels/2d,pixels,pixels);
                            if(Mode==1)dc.DrawRectangle(Brushes.Black,outlines[Sides.Side(k)],rect);
                            else
                            {
                                if(dense)
                                {
                                    int cell=(int)(p.Y/size)*columns+(int)(p.X/size);
                                    previousHit[hits.Count]=occupiedCells[cell];
                                    occupiedCells[cell]=hits.Count+1;
                                }
                                else cells[Cell(p)]=p;
                                dc.PushOpacity(k.Id==Selected?1:1-.25*Math.Clamp((CursorUtc-k.Time).TotalSeconds/900,0,1));
                            }
                            if((Mode==0?brackets[i].Icon:Images.GetValueOrDefault(k.Victim.Ship)) is {} icon)dc.DrawImage(icon,rect);
                            else Text("?",p.X-3,p.Y-8);
                            if(Mode==0)dc.Pop();
                            if(k.Id==Selected)selected=p;
                            hits.Add((p,id,k));
                        }
                        if(selected is {} atPoint)dc.DrawEllipse(null,selectedRing,atPoint,size*.7,size*.7);
                    }

                    if(Mode==0 && Scenery!=2)
                    {
                        double Distance(BattlePoint d)=>Math.Sqrt(DistanceSquared(d,c));
                        string Caption(BattleLandmark mark)
                        {
                            var metres=Distance(mark.Position);
                            var distance=metres>=1e9?$"{metres/149597870700d:N2} AU":$"{metres/1000:N0} km";
                            return $"{mark.Label} · {distance}";
                        }
                        var anchors=Landmarks.GetValueOrDefault(id)??[];
                        foreach(var mark in anchors)
                        {
                            var p=Project(mark.Position);
                            if(!box.Contains(p) || !symbols.ContainsKey(mark.Kind))continue;
                            if(mark.Kind is "stargate" or "station")AddNamed(mark,p);
                            else AddReference(mark,p);
                        }
                        if(anchors.Length>0)
                            nearest=Caption(anchors.MinBy(m=>Distance(m.Position))!);
                        foreach(var item in references)
                        {
                            var at=item.Display;
                            if(!item.Tag.IsEmpty)
                            {
                                var rect=item.Tag;
                                dc.DrawRoundedRectangle(space,gridLine,rect,3,3);
                                Label(dc,item.Mark.Label,rect.Left+(item.IconOnRight?4:21),rect.Top+1,
                                    item.Mark.Kind=="stargate"?Brushes.PaleTurquoise:Brushes.Wheat,rect.Width-25);
                                dc.DrawImage(symbols[item.Mark.Kind].Image,new Rect(at.X-8,at.Y-8,16,16));
                                continue;
                            }
                            dc.DrawImage(symbols[item.Mark.Kind].Image,new Rect(at.X-10,at.Y-10,20,20));
                            if(labels.Count>=24)continue;
                            var name=Caption(item.Mark)+(item.Count>1?$" +{item.Count-1}":"");
                            double span=Math.Min(width-8,Math.Min(310,name.Length*9+12));
                            foreach(var dy in labelOffsets)
                            {
                                var rect=new Rect(Math.Clamp(at.X-span/2,4,width-span-4),at.Y+dy,span,16);
                                if(rect.Top<40 || rect.Bottom>height-30)continue;
                                bool blocked=false;
                                foreach(var label in labels)
                                    if(label.IntersectsWith(rect)){blocked=true;break;}
                                foreach(var other in references)
                                    if(rect.IntersectsWith(new Rect(other.Display.X-10,other.Display.Y-10,20,20))){blocked=true;break;}
                                for(double x=rect.Left+5;!blocked && x<rect.Right;x+=12)
                                    blocked=NearLoss(new Point(x,rect.Top+8));
                                if(blocked)continue;
                                labels.Add(rect);
                                Label(dc,name,rect.Left,rect.Top,Brushes.LightSteelBlue,span,true);
                                break;
                            }
                        }

                        void AddNamed(BattleLandmark mark,Point anchor)
                        {
                            // Keep separate callouts even at the same projection. Prefer the nearest clear row.
                            int rows=(int)((height-76)/20);
                            if(rows<=0)return;
                            bool inset=Scenery==0 && areas.Length>1 && width>=480 && height>=255;
                            double span=Math.Min(width-12,Math.Min(350,32+mark.Label.Sum(ch=>ch>127?11.5:7.1)));
                            int first=Math.Clamp((int)((anchor.Y-44)/20),0,rows-1);
                            Rect fallback=Rect.Empty;
                            bool preferLeft=anchor.X<width/2;
                            for(int step=0;step<rows*2;step++)
                            {
                                int row=first+(step%2==0?step/2:-(step+1)/2);
                                if(row<0 || row>=rows)continue;
                                double top=44+row*20;
                                for(int side=0;side<2;side++)
                                {
                                    bool left=preferLeft^(side==1);
                                    double x=Math.Clamp(anchor.X+(left?10-span:-10),6,width-span-6);
                                    var rect=new Rect(x,top,span,18);
                                    double margin=inset?125:ShowPlane?68:0;
                                    if(rect.Right>width-margin && rect.Bottom>height-margin)continue;
                                    bool occupied=false;
                                    foreach(var label in labels)if(label.IntersectsWith(rect)){occupied=true;break;}
                                    if(occupied)continue;
                                    if(side==0 && fallback.IsEmpty)fallback=rect;
                                    for(double px=x+6;px<rect.Right;px+=10)
                                        if(NearLoss(new Point(px,top+9))){occupied=true;break;}
                                    if(occupied)continue;
                                    Place(rect,left);
                                    return;
                                }
                            }
                            if(!fallback.IsEmpty)Place(fallback,preferLeft);

                            void Place(Rect rect,bool left)
                            {
                                labels.Add(rect);
                                var icon=new Point(left?rect.Right-10:rect.Left+10,rect.Top+9);
                                references.Add(new(mark,anchor,icon){Tag=rect,IconOnRight=left});
                            }
                        }

                        void AddReference(BattleLandmark mark,Point anchor)
                        {
                            // Only the remaining celestial kinds may be grouped.
                            foreach(var other in references)
                                if(other.Mark.Kind==mark.Kind && (other.Origin-anchor).LengthSquared<400){other.Count++;return;}
                            foreach(var offset in offsets)
                            {
                                var p=anchor+offset;
                                if(p.Y<29 || p.Y>height-30 || p.X<10 || p.X>width-10 || p.Y<48 && p.X<295)continue;
                                bool overlap=false;
                                foreach(var other in references)if((other.Display-p).LengthSquared<400){overlap=true;break;}
                                foreach(var label in labels)if(label.Contains(p)){overlap=true;break;}
                                if(overlap || NearLoss(p))continue;
                                references.Add(new(mark,anchor,p));
                                return;
                            }
                        }
                    }
                }
                if(Mode==0 && Scenery!=2)
                {
                    if(!Landmarks.TryGetValue(id,out var marks) || marks.Length==0)
                        Text("暂无天体位置，请更新 SDE",7,23);
                    else
                        Text($"最近参照 · {nearest}"+(references.Count==0?"  |  切换星系全景查看":""),7,23,Brushes.LightSteelBlue,width-14);
                }
                Text($"{Stars[id].Name.Resolve()}  {n:N0} 条 · {(series.Known[n]==0?"估值未知":series.Values[n].ToString("N0")+" ISK")}",box.X+7,box.Y+4,Brushes.White,Mode==0 && ShowPlane ? width-245 : width-10);
                if(Mode==1)
                {
                    int offset=5;
                    foreach(var (slot,group) in teams[id].OrderBy(p=>p.Key))
                    {
                        int losses=group.CountAt(CursorUtc);
                        if(losses==0)continue;
                        Text($"{"●■▲◆✦★"[slot]} {losses}",box.X+offset,box.Bottom-18,Palette[slot],50);
                        offset+=44;
                    }
                    hits.Insert(0,(new Point(box.X+12,box.Y+10),id,null));
                    nodeHints[id]=$"{Stars[id].Name.Resolve()} · 星系内坐标，各自适配 · 已估 {series.Known[n]}/{n} · 缺坐标 {n-located}";
                }
                if(located==0)Text("暂无带坐标的损失",box.X+7,box.Y+height/2);
                if(Mode==0 && unit>0)
                {
                    if(ShowPlane)dc.DrawLine(axis,new(10,h-27),new(70,h-27));
                    bool inset=Scenery==0 && areas.Length>1 && w>=480 && h>=255;
                    if(inset)Locator(dc,w,h);
                    else if(ShowPlane)
                    {
                        var centre=new Point(w-42,h-40);
                        dc.DrawLine(outlines[2],centre,centre+ax*23);
                        dc.DrawLine(outlines[3],centre,centre+ay*23);
                        dc.DrawLine(outlines[1],centre,centre+az*23);
                    }
                    var scale=60/unit;
                    var distance=scale>=1e9?$"{scale/149597870700d:N2} AU":scale>=1000?$"{scale/1000:N1} km":$"{scale:N1} m";
                    var location=Cluster>=0?$"战场 {Cluster+1}/{areas.Length}":"全景";
                    Text($"{location} · 画面 {hits.Count}/{n} · 缺坐标 {n-located}"+(ShowPlane?$"   |   60 px ≈ {distance}":""),9,h-21,null,w-(inset?131:ShowPlane?85:14));
                }
                dc.Pop();
            }
        }
    }

    static readonly Brush shade=new SolidColorBrush(Color.FromArgb(165,7,13,17));

    DrawingGroup DrawEvents(LossTimeline timeline,double w,double h)
    {
        var drawing=new DrawingGroup();
        var lanes=timeline.Items.GroupBy(Sides.Side).OrderBy(g=>g.Key).ToArray();
        using(var dc=drawing.Open())
        {
            for(int i=0;i<lanes.Length;i++)
            {
                var lane=lanes[i];
                double y=h+37*(i+.5)/lanes.Length;
                dc.DrawLine(gridLine,new(0,y),new(w,y));
                int last=-1;
                foreach(var loss in lane)
                {
                    int x=(int)((loss.Time-Scope.From)/(Scope.To-Scope.From)*w);
                    if(x==last && IconSize(loss)==16)continue;
                    last=x;
                    double radius=IconSize(loss)==32?3:1.45;
                    dc.DrawEllipse(Palette[lane.Key],null,new(x,y),radius,radius);
                }
            }
        }
        drawing.Freeze();
        return drawing;
    }

    void DrawTimeline(DrawingContext dc,LossTimeline timeline,int count,double w,double h)
    {
        double X(DateTimeOffset t)=>(t-Scope.From).TotalSeconds/(Scope.To-Scope.From).TotalSeconds*w;
        dc.DrawLine(axis,new(0,h),new(w,h));
        Label(dc,$"{Scope.From:MM-dd HH:mm} UTC   ·   {(Mode==0?"各方战损":"累计 ISK")} {count}/{timeline.Items.Length}",6,h+38,null,w>370?w-126:w-8);
        if(w>370)Label(dc,$"{Scope.To:MM-dd HH:mm} UTC",w-114,h+38,null,114);
        if(Mode==0)return;
        double max=(double)Math.Max(1,timeline.Values[^1]);
        Point prev=new(0,h+35);
        // One vertical step per pixel column bounds drawing cost at large event counts.
        var steps=new StreamGeometry();
        using(var path=steps.Open())
        {
            path.BeginFigure(prev,false,false);
            for(int i=0;i<count && timeline.Known[count]>0;)
        {
                double x=X(timeline.Items[i++].Time);
                double nextColumn=Math.Floor(x)+1;
                while(i<count && X(timeline.Items[i].Time)<nextColumn)i++;
                path.LineTo(new(x,prev.Y),true,false);
                prev=new Point(x,h+35-31*(double)timeline.Values[i]/max);
                path.LineTo(prev,true,false);
            }
        }
        chartEnd=prev;
        steps.Freeze();
        if(timeline.Known[count]>0)dc.DrawGeometry(null,line,steps);
        else if(count>0)Label(dc,"暂无估值",6,h+9,null,120);

    }
}
