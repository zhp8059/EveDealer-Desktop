using System.Globalization;
using System.Windows;
using System.Windows.Media;
using MaoshaPort.Incursion;
using static EveDealer.Desktop.Services.CombatLossIndex;

namespace EveDealer.Desktop.Views;

internal sealed partial class CombatView
{
    // One drawing surface per plot. No timers or per-sample WPF elements.
    sealed class RaidChart : FrameworkElement
    {
        readonly IncursionHistoryPoint[] samples;
        readonly (DateTimeOffset Time,int Npc,int Pvp,int Unknown)[] bins;
        readonly bool trend;
        readonly DateTimeOffset? boss;
        readonly DateTimeOffset first,last;
        static readonly Brush Amber=Paint("#E49427");
        static readonly Typeface Font=new("Microsoft YaHei UI");

        internal RaidChart(IncursionDetail data,Breakdown? loss)
        {
            Height=178;
            trend=loss==null;
            boss=data.BossSeenAt;
            first=data.FirstSeenAt;
            last=data.EndedAt??data.UpdatedAt;
            samples=trend?data.History.OrderBy(p=>p.ObservedAt).ToArray():[];
            bins=loss==null?[]:loss.Hours.Count>0?
                loss.Hours.Select(x=>(x.Key,x.Value.Npc,x.Value.Pvp,x.Value.Count-x.Value.Npc-x.Value.Pvp)).ToArray():
                data.LossesHourly.OrderBy(x=>x.Hour).Select(x=>(x.Hour,x.NpcCount,Math.Max(0,x.Count-x.NpcCount),0)).ToArray();
            if(bins.Length>0)
            {
                if(bins[0].Time<first)first=bins[0].Time;
                if(bins[^1].Time.AddHours(1)>last)last=bins[^1].Time.AddHours(1);
            }
            if(samples.Length>0 && samples[^1].ObservedAt>last)last=samples[^1].ObservedAt;
            SetResourceReference(InkProperty,"TextMutedBrush");
            MouseMove+=(_,e)=>{
                var at=first.AddSeconds(Span*Math.Clamp((e.GetPosition(this).X-40)/WidthOfPlot,0,1));
                if(trend && samples.Length>0)
                {
                    var p=samples.MinBy(x=>Math.Abs((x.ObservedAt-at).TotalSeconds))!;
                    ToolTip=$"{p.ObservedAt.LocalDateTime:MM-dd HH:mm}   {IncursionInsights.StateLabel(p.State)}   {IncursionInsights.FormatInfluence(p.Influence)}";
                }
                else if(!trend && bins.Length>0)
                {
                    var b=bins.MinBy(x=>Math.Abs((x.Time.AddMinutes(30)-at).TotalSeconds));
                    ToolTip=$"{b.Time.LocalDateTime:MM-dd HH}:00   NPC {b.Npc}   PvP {b.Pvp}   未知 {b.Unknown}";
                }
            };
        }
        static readonly DependencyProperty InkProperty=DependencyProperty.Register("Ink",typeof(Brush),typeof(RaidChart),
            new FrameworkPropertyMetadata(Brushes.Gray,FrameworkPropertyMetadataOptions.AffectsRender));
        double Span=>Math.Max(1,(last-first).TotalSeconds);
        double WidthOfPlot=>Math.Max(1,ActualWidth-53);
        protected override void OnRender(DrawingContext dc)
        {
            if(ActualWidth<130)return;
            dc.DrawRectangle(Brushes.Transparent,null,new Rect(RenderSize));
            var ink=(Brush)GetValue(InkProperty);
            var dpi=VisualTreeHelper.GetDpi(this).PixelsPerDip;
            void Write(string text,double x,double y,bool center=false)
            {
                var label=new FormattedText(text,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,Font,11,ink,dpi);
                dc.DrawText(label,new Point(Math.Max(0,Math.Min(ActualWidth-label.Width,x-(center?label.Width*.5:0))),y));
            }
            if(trend && samples.Length==0 || !trend && bins.Length==0)
            {
                Write(trend?"暂无影响力观测记录":"暂无匹配的本机战报",ActualWidth/2,75,true);return;
            }
            double w=WidthOfPlot;
            double X(DateTimeOffset at)=>40+w*Math.Clamp((at-first).TotalSeconds/Span,0,1);
            var top=trend?100:Math.Max(1,bins.Max(b=>b.Npc+b.Pvp+b.Unknown));
            double Y(double n)=>148-132*Math.Clamp(n/top,0,1);
            var line=new Pen(Muted,.6);
            var ticks=trend?4:Math.Min(top,4);
            for(int i=0;i<=ticks;i++)
            {
                var n=Math.Round((double)i*top/ticks);
                double y=Y(n);
                dc.DrawLine(line,new Point(40,y),new Point(40+w,y));
                Write(n+(trend?"%":""),1,y-7);
            }
            int steps=Math.Clamp((int)(w/107),1,5);
            for(int i=0;i<=steps;i++)
            {
                var at=first.AddSeconds(Span*i/steps);
                Write(at.LocalDateTime.ToString(Span>86400?"MM-dd HH:mm":"HH:mm"),X(at),154,true);
            }
            if(trend)
            {
                var pen=new Pen(Cyan,1.6);
                Point At(IncursionHistoryPoint p)=>new(X(p.ObservedAt),Y(p.Influence*100));
                for(int i=0;i<samples.Length;i++)
                {
                    var p=samples[i];
                    var pos=At(p);
                    if(i==0 || (p.ObservedAt-samples[i-1].ObservedAt).TotalMinutes>30)
                    {
                        dc.DrawEllipse(Cyan,null,pos,2.7,2.7);
                        continue;
                    }
                    var prev=At(samples[i-1]);
                    dc.PushOpacity(.11);
                    dc.DrawRectangle(StageInk(samples[i-1].State),null,new Rect(prev.X,16,pos.X-prev.X,132));
                    dc.Pop();
                    dc.DrawLine(pen,prev,pos);
                }
                if(boss is {} at && at>=first && at<=last)
                {
                    var x=X(at);
                    dc.DrawLine(new Pen(Red,1){DashStyle=DashStyles.Dash},new(x,16),new(x,148));
                    var y=At(samples.MinBy(p=>Math.Abs((p.ObservedAt-at).TotalSeconds))!).Y;
                    dc.PushTransform(new RotateTransform(45,x,y));
                    dc.DrawRectangle(Red,null,new Rect(x-3,y-3,6,6));dc.Pop();
                }
            }
            else
            {
                var size=Math.Clamp(w*3600/Span*.78,1,22);
                foreach(var b in bins)
                {
                    var x=X(b.Time.AddMinutes(30))-size*.5;
                    int count=0;
                    void Bar(int n,Brush color)
                    {
                        if(n<=0)return;
                        dc.DrawRectangle(color,null,new Rect(x,Y(count+n),size,Y(count)-Y(count+n)));
                        count+=n;
                    }
                    Bar(b.Npc,Cyan);Bar(b.Pvp,Amber);Bar(b.Unknown,ink);
                }
            }
        }
    }
}
