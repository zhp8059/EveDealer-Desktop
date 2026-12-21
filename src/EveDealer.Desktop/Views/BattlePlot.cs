using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using EveDealer.Core.Services;
using MaoshaPort.Starmap;

namespace EveDealer.Desktop.Views;

// One visual per viewport. The timeline and labels are independent of the camera.
internal sealed class BattlePlot : FrameworkElement
{
    internal static readonly Brush[] Palette=[Brushes.LightSlateGray,Brushes.DeepSkyBlue,Brushes.Tomato,Brushes.MediumSpringGreen,Brushes.Violet,Brushes.Orange];
    static readonly Pen[] outlines=Palette.Select(b=>new Pen(b,2)).ToArray();
    static readonly Pen axis=new(Brushes.SlateGray,1);
    static readonly Brush space=new SolidColorBrush(Color.FromRgb(8,15,24));
    static readonly Pen line=new(Brushes.Turquoise,1.6);
    static readonly Typeface font=new("Microsoft YaHei UI");
    internal readonly Dictionary<int,ImageSource> Images=[];
    internal readonly Dictionary<int,StarSystem> Stars=[];
    internal readonly Dictionary<int,LossTimeline> Systems=[];
    internal readonly List<(int From,int To)> Gates=[];
    internal required BattleSides Sides;
    internal required BattleScope Scope;
    internal required Action<int,Loss?> Pick;
    internal required Func<Loss,string> Description;
    internal int Mode,FocusId;
    internal DateTimeOffset CursorUtc;
    internal LossTimeline Total=new([]);
    internal long Selected;
    readonly List<(Point Point,int Id,Loss? Kill)> hits=[];
    readonly HashSet<(int,int)> cells=[];
    readonly Dictionary<int,Point> nodes=[];
    readonly Dictionary<int,(BattlePoint Centre,double Radius)> bounds=[];
    double yaw=.2,pitch=.4,zoom=1;
    Point start,last;
    Vector pan;
    bool rotate;

    public BattlePlot()
    {
        ClipToBounds=true;
        Focusable=true;
        MouseDown+=(_,e)=>{
            if(e.ChangedButton is not (MouseButton.Left or MouseButton.Right))return;
            start=last=e.GetPosition(this);
            rotate=e.ChangedButton==MouseButton.Left;
            CaptureMouse();
        };
        MouseMove+=(_,e)=>{
            var at=e.GetPosition(this);
            if(!IsMouseCaptured)
            {
                var hit=Find(at);
                ToolTip=hit.Kill!=null?Description!(hit.Kill):hit.Id!=0?Stars[hit.Id].Name.Resolve():null;
                return;
            }
            if(Mode!=0)return;
            var delta=at-last;
            if(rotate){yaw+=delta.X*.009;pitch=Math.Clamp(pitch+delta.Y*.009,-1.57,1.57);}
            else pan+=delta;
            last=at;InvalidateVisual();
        };
        MouseUp+=(_,e)=>{
            if(!IsMouseCaptured)return;
            ReleaseMouseCapture();
            var at=e.GetPosition(this);
            if((at-start).Length<4 && Find(at) is {Id:>0} hit)Pick!(hit.Id,hit.Kill);
        };
        MouseWheel+=(_,e)=>{
            if(Mode!=0)return;
            var next=Math.Clamp(zoom*(e.Delta>0?1.25:.8),.25,100000);
            var offset=e.GetPosition(this)-new Point(ActualWidth/2,(ActualHeight-58)/2);
            pan=offset-(offset-pan)*(next/zoom);
            zoom=next;
            InvalidateVisual();e.Handled=true;
        };
        (Point Point,int Id,Loss? Kill) Find(Point at)
        {
            for(int i=hits.Count-1;i>=0;i--)if((hits[i].Point-at).LengthSquared<225)return hits[i];
            return default;
        }
    }

    internal void Reset(){yaw=.2;pitch=.4;zoom=1;pan=default;InvalidateVisual();}

    internal void Set(Loss[] filtered)
    {
        Total=new(filtered);
        Systems.Clear();bounds.Clear();
        foreach(int id in Scope.Systems)
        {
            var list=filtered.Where(k=>k.SystemId==id).ToArray();
            Systems[id]=new(list);
            var points=list.Select(k=>k.Position).OfType<BattlePoint>().ToArray();
            if(points.Length==0)continue;
            var c=new BattlePoint((points.Min(p=>p.X)+points.Max(p=>p.X))/2,
                (points.Min(p=>p.Y)+points.Max(p=>p.Y))/2,(points.Min(p=>p.Z)+points.Max(p=>p.Z))/2);
            bounds[id]=(c,Math.Max(1,Math.Sqrt(points.Max(p=>
                (p.X-c.X)*(p.X-c.X)+(p.Y-c.Y)*(p.Y-c.Y)+(p.Z-c.Z)*(p.Z-c.Z)))));
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        hits.Clear();
        double w=ActualWidth,h=ActualHeight-58;
        dc.DrawRectangle(space,null,new Rect(RenderSize));
        if(w<80 || h<40 || Systems.Count==0)return;
        void Text(string label,double x,double y,Brush? brush=null,double width=320)
        {
            var formatted=new FormattedText(label,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,font,11,
                brush??Brushes.Gainsboro,VisualTreeHelper.GetDpi(this).PixelsPerDip)
                {MaxTextWidth=Math.Max(1,width),MaxLineCount=1,Trimming=TextTrimming.CharacterEllipsis};
            dc.DrawText(formatted,new Point(x,y));
        }
        if(Mode==2)
        {
            var positions=Stars.Values.Select(s=>s.Position2d).ToArray();
            if(positions.Any(p=>p is not {Length:>=2} || !double.IsFinite(p[0]) || !double.IsFinite(p[1])))
            {Text("星图坐标缺失，请重新导入 SDE",10,10);return;}
            double minX=positions.Min(p=>p[0]),minY=positions.Min(p=>p[1]);
            double dx=positions.Max(p=>p[0])-minX,dy=positions.Max(p=>p[1])-minY;
            double scale=Math.Min((w-56)/Math.Max(.0001,dx),(h-40)/Math.Max(.0001,dy));
            foreach(var (id,star) in Stars)
                nodes[id]=new Point(w/2+(star.Position2d[0]-minX-dx/2)*scale,h/2+(star.Position2d[1]-minY-dy/2)*scale);
            foreach(var (a,b) in Gates)dc.DrawLine(axis,nodes[a],nodes[b]);
            foreach(var (id,p) in nodes)
            {
                var n=Systems[id].CountAt(CursorUtc);
                double r=Math.Min(16,5+Math.Log2(1+n));
                dc.DrawEllipse(n==0?Brushes.Gray:n<10?Brushes.DeepSkyBlue:Brushes.OrangeRed,axis,p,r,r);
                hits.Add((p,id,null));
                Text($"{Stars[id].Name.Resolve()} · {n}",Math.Clamp(p.X-30,0,Math.Max(0,w-114)),p.Y>h-34?p.Y-32:p.Y+12);
            }
        }
        else
        {
            int cols=Mode==0?1:(int)Math.Ceiling(Math.Sqrt(Stars.Count));
            double width=w/cols,height=h/(Mode==0?1:Math.Ceiling((double)Stars.Count/cols));
            int index=0;
            var (sy,cy)=Math.SinCos(yaw);
            var (sp,cp)=Math.SinCos(pitch);
            foreach(var (id,series) in Systems)
            {
                if(Mode==0 && id!=FocusId)continue;
                var box=new Rect(index%cols*width,index/cols*height,width,height);
                index++;
                dc.PushClip(new RectangleGeometry(box));
                dc.DrawRectangle(null,axis,box);
                int n=series.CountAt(CursorUtc),located=0;
                cells.Clear();
                double unit=0;
                if(bounds.TryGetValue(id,out var extent))
                {
                    unit=Math.Max(1,Math.Min(width,height)-70)/2/extent.Radius*(Mode==0?zoom:1);
                    var c=extent.Centre;
                    var mid=new Point(box.X+width/2,box.Y+height/2)+(Mode==0?pan:default);
                    var size=Mode==0?21:11;
                    for(int i=n-1;i>=0;i--)
                    {
                        var k=series.Items[i];
                        if(k.Position is not {} pos)continue;
                        located++;
                        double x=pos.X-c.X,z=pos.Z-c.Z;
                        var p=mid+new Vector(x*cy+z*sy,(z*cy-x*sy)*cp-(pos.Y-c.Y)*sp)*unit;
                        if(!box.Contains(p) || k.Id!=Selected && !cells.Add(((int)p.X/size,(int)p.Y/size)))continue;
                        int side=Sides.Side(k);
                        var rect=new Rect(p.X-size/2d,p.Y-size/2d,size,size);
                        dc.DrawRectangle(Brushes.Black,outlines[side],rect);
                        if(Images.TryGetValue(k.Victim.Ship,out var icon))dc.DrawImage(icon,rect);
                        else Text("?",p.X-3,p.Y-8);
                        if(Mode==0 && n<300)Text("●■▲◆✦★"[side].ToString(),rect.Right-4,rect.Top-9,Palette[side]);
                        if(k.Id==Selected)dc.DrawEllipse(null,new Pen(Brushes.White,2),p,size*.83,size*.83);
                        hits.Add((p,id,k));
                    }
                }
                Text($"{Stars[id].Name.Resolve()}  {n:N0} 条 · {(series.Known[n]==0?"估值未知":series.Values[n].ToString("N0")+" ISK")}",box.X+7,box.Y+4,Brushes.White,width-10);
                if(located==0)Text("暂无带坐标的损失",box.X+7,box.Y+height/2);
                if(Mode==0 && unit>0)
                {
                    dc.DrawLine(axis,new(10,h-27),new(70,h-27));
                    var centre=new Point(w-42,h-40);
                    dc.DrawLine(outlines[2],centre,centre+new Vector(cy,-sy*cp)*23);
                    dc.DrawLine(outlines[3],centre,centre+new Vector(0,-sp)*23);
                    dc.DrawLine(outlines[1],centre,centre+new Vector(sy,cy*cp)*23);
                    Text($"60 px ≈ {60/unit:N0} m    有坐标 {located}/{n} · 重叠点合并显示",9,h-21);
                }
                dc.Pop();
            }
        }
        var timeline=Mode==0?Systems[FocusId]:Total;
        double X(DateTimeOffset t)=>(t-Scope.From).TotalSeconds/(Scope.To-Scope.From).TotalSeconds*w;
        dc.DrawLine(axis,new(0,h),new(w,h));
        int count=timeline.CountAt(CursorUtc);
        double max=(double)Math.Max(1,timeline.Values[^1]);
        Point prev=new(0,h+35);
        // One vertical step per pixel column bounds drawing cost at large event counts.
        for(int i=0;i<count && timeline.Known[count]>0;)
        {
            double x=X(timeline.Items[i++].Time);
            while(i<count && X(timeline.Items[i].Time)<Math.Floor(x)+1)i++;
            var p=new Point(x,h+35-31*(double)timeline.Values[i]/max);
            dc.DrawLine(line,prev,new(x,prev.Y));dc.DrawLine(line,new(x,prev.Y),p);prev=p;
        }
        if(timeline.Known[count]>0)dc.DrawLine(line,prev,new(X(CursorUtc),prev.Y));
        else if(count>0)Text("暂无估值",6,h+9);
        dc.DrawLine(axis,new(X(CursorUtc),h),new(X(CursorUtc),h+37));
        Text($"{Scope.From:MM-dd HH:mm} UTC   ·   累计估值 {timeline.Known[count]}/{count}",6,h+38);
        if(w>370)Text($"{Scope.To:MM-dd HH:mm} UTC",w-114,h+38);
    }
}
