using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EveDealer.Core.Services;

namespace EveDealer.Desktop.Views;

internal sealed class BattleTimeline : FrameworkElement
{
    internal record Lane(int Side, bool Kills, Loss[] Events)
    {
        internal decimal Total => Events.Sum(k => k.Value ?? 0);
    }

    internal static Lane[] Series(IEnumerable<Loss> events,BattleSides sides,DateTimeOffset start,DateTimeOffset end,
        decimal minimum,int mode,int[] selected)
    {
        var bins=new Dictionary<(int Side,bool Kills),List<Loss>>();
        void Add(int side,bool kills,Loss loss)
        {
            if(!selected.Contains(side))return;
            if(!bins.TryGetValue((side,kills),out var items))bins[(side,kills)]=items=[];
            items.Add(loss);
        }
        foreach(var item in events)
        {
            if(item.Time<start || item.Time>=end || (item.Value??0)<minimum)continue;
            if(mode!=1)Add(sides.Side(item),false,item);
            if(mode!=0 && item.Attackers.FirstOrDefault(a=>a.FinalBlow==true) is {} finisher)
                Add(sides.Side(finisher.Org),true,item);
        }
        return bins.OrderBy(b=>b.Key).Select(b=>new Lane(b.Key.Side,b.Key.Kills,b.Value.ToArray())).ToArray();
    }

    const int left=156, right=58;
    internal static double Position(DateTimeOffset time,DateTimeOffset start,DateTimeOffset end,double width)
        =>left+(width-left-right)*((time-start)/(end-start));

    readonly List<(Rect Box,Loss Kill)> hits=[];
    readonly BattlePlot graph;
    double bottom=132;
    Lane[] lanes=[];
    DateTimeOffset from,to;
    private BattleTimeline(BattlePlot graph,Action<double> seek,Action<Loss> pick)
    {
        this.graph=graph;
        from=graph.Scope.From;to=graph.Scope.To;
        Width=1130;Height=175;
        MouseLeftButtonDown+=(_,e)=>{
            var p=e.GetPosition(this);
            if(p.X<left || p.X>ActualWidth-right)return;
            var loss=hits.LastOrDefault(h=>h.Box.Contains(p)).Kill;
            var at=loss?.Time??from.AddTicks((long)((p.X-left)/(ActualWidth-left-right)*(to-from).Ticks));
            seek(Math.BitIncrement((at-graph.Scope.From).Ticks/(double)(graph.Scope.To-graph.Scope.From).Ticks));
            if(loss!=null)pick(loss);
        };
        MouseMove+=(_,e)=>{
            var p=e.GetPosition(this);
            var hit=hits.LastOrDefault(h=>h.Box.Contains(p)).Kill;
            ToolTip=hit==null?null:graph.Description(hit);
        };
    }

    internal static FrameworkElement Panel(BattlePlot graph,Loss[] events,Action<double> seek,Action<Loss> pick,
        CheckBox options,TextBlock progress,out Action sync)
    {
        var chart=new BattleTimeline(graph,seek,pick);
        var layout=new StackPanel();
        // Move a separate visual so playback never rebuilds the event paths or hit boxes.
        var offset=new TranslateTransform();
        var marker=new Grid{Width=12,HorizontalAlignment=HorizontalAlignment.Left,RenderTransform=offset,IsHitTestVisible=false};
        marker.Children.Add(new Border{Width=3.5,Background=Brushes.Black,Opacity=.65});
        marker.Children.Add(new Border{Width=1.5,Background=Brushes.Gold});
        marker.Children.Add(new System.Windows.Shapes.Polygon{Points=new PointCollection{new(0,0),new(12,0),new(6,9)},Fill=Brushes.Gold});
        var scroll=new ScrollViewer{Content=new Grid{HorizontalAlignment=HorizontalAlignment.Left,Children={chart,marker}},
            HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Disabled};
        void Sync()
        {
            var at=graph.CursorUtc;
            var fraction=(at-graph.Scope.From)/(graph.Scope.To-graph.Scope.From);
            var outside=at<chart.from?" · 早于选区":at>chart.to?" · 晚于选区":"";
            progress.Text=$"3D 进度 {Math.Floor(fraction*1000)/10:0.0}%   {at.UtcDateTime:MM-dd HH:mm:ss} UTC{outside}";
            marker.Visibility=outside.Length==0?Visibility.Visible:Visibility.Hidden;
            if(outside.Length>0 || chart.ActualWidth<=left+right)return;
            double x=Position(at,chart.from,chart.to,chart.ActualWidth);
            offset.X=x-marker.Width/2;
            double viewport=scroll.ViewportWidth;
            if(viewport>0 && scroll.ScrollableWidth>0 &&
                (x<scroll.HorizontalOffset+8 || x>scroll.HorizontalOffset+viewport-8))
                scroll.ScrollToHorizontalOffset(Math.Max(0,x-viewport/2));
        }
        sync=Sync;
        scroll.ScrollChanged+=(_,e)=>{if(e.ViewportWidthChange!=0 || e.ExtentWidthChange!=0)Sync();};
        var bar=new WrapPanel{Margin=new(2)};
        var mode=new ComboBox{ItemsSource=new[]{"损失","击杀","两者"},SelectedIndex=0,Width=84};
        var zoom=new ComboBox{ItemsSource=new[]{"1×","2×","4×","8×"},SelectedIndex=0,Width=68};
        const string format="yyyy-MM-dd HH:mm:ss";
        var start=new TextBox{Width=155,Text=graph.Scope.From.UtcDateTime.ToString(format,CultureInfo.InvariantCulture)};
        var end=new TextBox{Width=155,Text=graph.Scope.To.UtcDateTime.ToString(format,CultureInfo.InvariantCulture)};
        var minimum=new TextBox{Width=62,Text="0"};
        var apply=new Button{Content="应用"};
        var note=new TextBlock{TextWrapping=TextWrapping.Wrap};
        var teams=graph.Sides.Labels.Select(label=>new CheckBox{Content=label,IsChecked=true,VerticalAlignment=VerticalAlignment.Center,Margin=new(4,0,4,0)}).ToArray();
        void Draw()
        {
            bool Parse(string text,out DateTimeOffset at)=>DateTimeOffset.TryParseExact(text.Trim(),format,CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out at);
            if(!Parse(start.Text,out var a)||!Parse(end.Text,out var b))
            { note.Text="请输入有效的 UTC 起止时间。";return; }
            // A slider trim can have subsecond precision absent from the input boxes.
            if(a.ToUnixTimeSeconds()==graph.Scope.From.ToUnixTimeSeconds())a=graph.Scope.From;
            if(b.ToUnixTimeSeconds()==graph.Scope.To.ToUnixTimeSeconds())b=graph.Scope.To;
            if(b<=a || a<graph.Scope.From || b>graph.Scope.To ||
                !decimal.TryParse(minimum.Text,out decimal min)|| min<0 || min>decimal.MaxValue/1000000)
            { note.Text="请输入区间内的 UTC 起止时间和非负最低估值，图表仍为上次结果。";return; }
            chart.from=a;chart.to=b;
            chart.lanes=Series(events,graph.Sides,a,b,min*1000000,mode.SelectedIndex,
                Enumerable.Range(0,teams.Length).Where(i=>teams[i].IsChecked==true).ToArray());
            chart.Height=chart.bottom+34+chart.lanes.Length*52;
            chart.Width=Math.Max(740,layout.ActualWidth-18)*(1<<zoom.SelectedIndex);
            chart.InvalidateVisual();
            Sync();
            note.Text=chart.lanes.Length==0?"当前条件没有匹配事件。":"累计估值 · 实线为损失，虚线为击杀（按最后一击归属）。缺价只标记事件，密集图标合并显示。点击定位。";
        }
        foreach(var box in teams){bar.Children.Add(box);box.Click+=(_,_)=>Draw();}
        void Label(string title)=>bar.Children.Add(new TextBlock{Text=title,VerticalAlignment=VerticalAlignment.Center,Margin=new(5,0,3,0)});
        bar.Children.Add(mode);Label("UTC");bar.Children.Add(start);Label("至");bar.Children.Add(end);
        Label("最低百万 ISK");bar.Children.Add(minimum);bar.Children.Add(apply);Label("横向");bar.Children.Add(zoom);
        apply.Click+=(_,_)=>Draw();
        mode.SelectionChanged+=(_,_)=>Draw();
        zoom.SelectionChanged+=(_,_)=>Draw();
        var settings=new StackPanel{Children={bar,note}};
        settings.SetBinding(VisibilityProperty,new System.Windows.Data.Binding("IsChecked"){Source=options,Converter=new BooleanToVisibilityConverter()});
        layout.Children.Add(settings);
        layout.Children.Add(scroll);
        layout.SizeChanged+=(_,e)=>{
            if(e.WidthChanged)chart.Width=Math.Max(740,e.NewSize.Width-18)*(1<<zoom.SelectedIndex);
        };
        Draw();
        var view=new ScrollViewer{Content=layout,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        view.SizeChanged+=(_,e)=>{
            chart.bottom=Math.Clamp(e.NewSize.Height-26,48,132);
            chart.Height=chart.bottom+34+chart.lanes.Length*52;
            chart.InvalidateVisual();
        };
        return view;
    }

    protected override void OnRender(DrawingContext dc)
    {
        hits.Clear();
        double w=ActualWidth-left-right;
        if(w<=0)return;
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(10,18,29)),null,new Rect(RenderSize));
        double scale=VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Text(string s,double x,double y,Brush color,double width=145)
        {
            var label=new FormattedText(s,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,new Typeface("Microsoft YaHei UI"),11,color,scale)
                {MaxTextWidth=width,MaxLineCount=1,Trimming=TextTrimming.CharacterEllipsis};
            dc.DrawText(label,new Point(x,y));
        }
        double X(Loss k)=>Position(k.Time,from,to,ActualWidth);
        decimal max=Math.Max(1m,lanes.Select(l=>l.Total).DefaultIfEmpty().Max());
        var grid=new Pen(new SolidColorBrush(Color.FromRgb(48,65,79)),1);
        int rows=bottom<100?2:4;
        for(int i=0;i<=rows;i++)
        {
            double y=bottom-(bottom-12)*i/rows;
            dc.DrawLine(grid,new(left,y),new(left+w,y));
            Text($"{max/rows*i:N0} ISK",6,y-7,Brushes.LightGray);
        }
        int ticks=Math.Max(2,(int)(w/116));
        for(int i=0;i<=ticks;i++)
        {
            double x=left+w*i/ticks;
            dc.DrawLine(grid,new(x,12),new(x,bottom));
            Text(from.AddTicks((to-from).Ticks*i/ticks).ToString("MM-dd HH:mm:ss"),x-43,bottom+4,Brushes.LightGray);
        }
        double top=bottom+30;
        foreach(var lane in lanes)
        {
            var color=BattlePlot.Palette[lane.Side];
            var pen=new Pen(color,1.6){DashStyle=lane.Kills?DashStyles.Dash:DashStyles.Solid};
            var path=new StreamGeometry();
            using(var ctx=path.Open())
            {
                ctx.BeginFigure(new(left,bottom),false,false);
                decimal total=0;
                double y=bottom;
                foreach(var item in lane.Events)
                {
                    total+=item.Value??0;
                    double x=X(item);
                    ctx.LineTo(new(x,y),true,false);
                    y=bottom-(bottom-12)*(double)(total/max);
                    ctx.LineTo(new(x,y),true,false);
                }
                ctx.LineTo(new(left+w,y),true,false);
            }
            dc.DrawGeometry(null,pen,path);
            dc.PushOpacity(.11);dc.DrawRectangle(color,null,new Rect(0,top,ActualWidth,50));dc.Pop();
            Text($"{graph.Sides.Labels[lane.Side]} · {(lane.Kills?"击杀":"损失")} {lane.Events.Length:N0}",6,top+7,color);
            Text($"{lane.Total:N0} ISK",6,top+26,Brushes.White);
            foreach(var bin in lane.Events.GroupBy(k=>(int)((X(k)-left)/24)))
            {
                var item=bin.First();
                var box=new Rect(left+bin.Key*24,top+5,22,22);
                if(graph.Images.TryGetValue(item.Victim.Ship,out var image))dc.DrawImage(image,box);
                else dc.DrawEllipse(color,null,new(box.X+11,box.Y+11),5,5);
                hits.Add((box,item));
                if(bin.Count()>1)Text($"×{bin.Count()}",box.X,top+27,color,36);
            }
            top+=52;
        }
    }
}
