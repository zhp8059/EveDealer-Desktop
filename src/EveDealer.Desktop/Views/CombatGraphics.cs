using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using EveDealer.Desktop.Services;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Incursion;
using static MaoshaPort.FactionWarfare.FactionWarfareInsights;
using static MaoshaPort.Incursion.IncursionInsights;

namespace EveDealer.Desktop.Views;

internal sealed partial class CombatView
{
    readonly UniformGrid comparisons=new(){Columns=2}, factions=new(){Columns=4};
    static readonly Brush Cyan=Paint("#16BBD2"), Red=Paint("#E15460"), Green=Paint("#27BA83"), Blue=Paint("#39A6EB");
    static readonly Brush Muted=Paint("#60798B99");
    static Brush Paint(string hex)
    {
        var brush=new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
    static Brush FactionBrush(long id)=>Paint(FactionColor(id));

    readonly TextBlock reportStatus=new(){Margin=new Thickness(3),VerticalAlignment=VerticalAlignment.Center};
    Dictionary<long,CombatLossIndex.Total> reports=[];
    CancellationTokenSource? reportRead;
    FwOverview? currentOverview;

    int? KillCount(long key,int fallback)=>reports.TryGetValue(key,out var metric)?metric.Count:fallback>0?fallback:null;
    double? KnownValue(long key,double fallback)
    {
        if(reports.TryGetValue(key,out var metric))return metric.Priced>0?(double)metric.Value:null;
        return fallback>0?fallback:null;
    }
    string ControlKills(FwFactionSummary faction)
    {
        var known=war?.Systems.Where(s=>s.OccupierFactionId==faction.FactionId)
            .Sum(s=>reports.GetValueOrDefault(s.System.Id).Count)??0;
        int kills=known>0?known:faction.Kills24h;
        return kills>0?kills.ToString("N0"):"—";
    }
    async Task ReadReports(CcpCombatGateway ccp)
    {
        if(reportRead!=null){reportRead.Cancel();return;}
        long[] systems=war?.Systems.Select(s=>s.System.Id).ToArray()??[];
        long[] invasions=(liveInvasions?.Items.Select(s=>s.Id)??[]).Concat(history?.Items.Select(s=>s.Id)??[]).ToArray();
        if(systems.Length+invasions.Length==0){reportStatus.Text="请先加载星系或入侵";return;}
        using var read=new CancellationTokenSource();
        reportRead=read;
        var now=runtime.Clock();
        var page=historyStart;
        reportStatus.Text="本机统计中 · 再点取消";
        try
        {
            var result=await ccp.ReadLocalLosses(systems,invasions,now,read.Token);
            read.Token.ThrowIfCancellationRequested();
            if(page!=historyStart){reportStatus.Text="页面已切换，请重新统计";return;}
            reports=result.Totals;
            var unpriced=reports.Values.Sum(x=>x.Count-x.Priced);
            reportStatus.Text=(reports.Count==0?"本机无匹配样本":$"本机样本 · {now.LocalDateTime:HH:mm}")+
                (unpriced>0?$" · 缺价 {unpriced}":"")+(result.Skipped>0?$" · 跳过 {result.Skipped}":"");
            reportStatus.ToolTip="仅统计本机导入的星系损失。ISK 仅合计已知估值。战区按当前占领方分组，入侵按影响星系统计，不推断击杀原因。";
            overviewSignature=incursionSignature=null;
            if(war!=null)ShowWar(war);
            if(currentOverview!=null)Overview(currentOverview);
            if(liveInvasions!=null)ShowIncursions(liveInvasions);
            if(history!=null)ShowHistory(history,historyStart);
        }
        catch(OperationCanceledException){reportStatus.Text="已取消，保留原统计";}
        catch(Exception e){reportStatus.Text="统计失败";reportStatus.ToolTip=PublicIntel.DisplayError(e);}
        finally{reportRead=null;}
    }

    static double Security(double value)=>MaoshaPort.Common.GameFormat.NormalizeSecurity(value);
    void StretchCard(Button card)
    {
        // Both themes center the content presenter. Reserve the button's padding and the panel margins.
        if(card.Content is FrameworkElement panel && double.IsFinite(cards.ItemWidth))
            panel.Width=Math.Max(130,cards.ItemWidth-32-panel.Margin.Left-panel.Margin.Right);
    }
    void FillColumns()
    {
        if(grid.ActualWidth<=0)return;
        var columns=grid.Columns.Where(c=>c.Visibility==Visibility.Visible).ToArray();
        double required=columns.Sum(c=>c.MinWidth);
        double free=Math.Max(0,grid.ActualWidth-required-SystemParameters.VerticalScrollBarWidth-5);
        if(required<=0)return;
        foreach(var c in columns)
        {
            var width=Math.Floor(c.MinWidth+free*c.MinWidth/required);
            if(c.Width.UnitType!=DataGridLengthUnitType.Pixel || c.Width.Value!=width)c.Width=new DataGridLength(width);
        }
    }

    void DockDetails()
    {
        if(route!="势力战争")return;
        bool wide=ActualWidth>=1100;
        DockPanel.SetDock(capturePanel,wide?Dock.Right:Dock.Bottom);
        capturePanel.Width=wide?Math.Clamp(ActualWidth*.22,296,380):double.NaN;
        capturePanel.MaxHeight=wide?double.PositiveInfinity:Math.Clamp(ActualHeight*.21,84,192);
        capturePanel.Margin=wide?new(6,3,3,3):new(3);
    }

    static void Highlight(Button button,bool selected)
    {
        button.SetResourceReference(BorderBrushProperty,selected?"SignalBrush":"BorderBrushMain");
        button.FontWeight=selected?FontWeights.Bold:FontWeights.Normal;
        button.BorderThickness=new Thickness(1,1,1,selected?3:1);
    }

    static WrapPanel Choices(ComboBox choice)
    {
        var panel=new WrapPanel{Margin=new Thickness(0,2,7,2)};
        panel.SetBinding(IsEnabledProperty,new Binding(nameof(IsEnabled)){Source=choice});
        panel.SetBinding(ToolTipProperty,new Binding(nameof(ToolTip)){Source=choice});
        for(int i=0;i<choice.Items.Count;i++)
        {
            int index=i;
            var b=Btn(choice.Items[i].ToString()!,()=>choice.SelectedIndex=index);
            b.Margin=new Thickness(1,0,1,0);
            b.Padding=new Thickness(7,3,7,3);
            panel.Children.Add(b);
        }
        void Update()
        {
            for(int i=0;i<panel.Children.Count;i++)Highlight((Button)panel.Children[i],choice.SelectedIndex==i);
        }
        choice.SelectionChanged+=(_,_)=>Update();
        Update();
        return panel;
    }

    WrapPanel SortChoices()
    {
        var panel=new WrapPanel{Margin=new Thickness(0,2,7,2)};
        (string Title,string Key)[] columns=route=="叛乱"
            ? [("腐蚀","腐蚀百分比"),("镇压","镇压百分比"),("名称","星系")]
            : [("进度","进度百分比"),("24h 变化","变化24h"),("击杀","击杀24h"),("名称","星系")];
        panel.Children.Add(new TextBlock{Text="排序  ",VerticalAlignment=VerticalAlignment.Center});
        void Update()
        {
            var sorts=grid.Items.SortDescriptions;
            var selected=sorts.Count==0?columns[0].Key:sorts[0].PropertyName;
            var ascending=sorts.Count>0 && sorts[0].Direction==ListSortDirection.Ascending;
            foreach(var b in panel.Children.OfType<Button>())
            {
                var (title,key)=columns[(int)b.Tag!];
                Highlight(b,key==selected);
                b.Content=title+(key==selected?(ascending?" ↑":" ↓"):"");
            }
        }
        for(int i=0;i<columns.Length;i++)
        {
            var (title,key)=columns[i];
            var b=Btn(title,()=>
            {
                if(grid.ItemsSource==null)return;
                var sorts=grid.Items.SortDescriptions;
                var ascending=key=="星系";
                if(sorts.Count>0 && sorts[0].PropertyName==key)ascending=sorts[0].Direction==ListSortDirection.Descending;
                else if(sorts.Count==0 && key==columns[0].Key)ascending=true;
                using(grid.Items.DeferRefresh())
                {
                    sorts.Clear();
                    SortRows(key,ascending?ListSortDirection.Ascending:ListSortDirection.Descending);
                }
                foreach(var col in grid.Columns)
                    col.SortDirection=col.SortMemberPath==key?sorts[0].Direction:null;
                FindScroll(grid)?.ScrollToTop();
                Update();
            });
            b.Tag=i;
            b.Padding=new Thickness(7,3,7,3);
            b.Margin=new Thickness(1,0,1,0);
            b.ToolTip="按"+title+"排序，再次点击反向";
            panel.Children.Add(b);
        }
        grid.Sorting+=(_,_)=>Dispatcher.InvokeAsync(Update);
        Update();
        return panel;
    }

    static Grid Segments(double height,params (double Width,Brush Color,string Hint)[] segments)
    {
        var bar=new Grid{Height=height,Margin=new Thickness(0,4,0,4),Background=Muted};
        foreach(var (width,brush,hint) in segments)
        {
            if(!(width>0) || !double.IsFinite(width))continue;
            bar.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(width,GridUnitType.Star)});
            var part=new Border{Background=brush,ToolTip=hint,Margin=new Thickness(0,0,1,0)};
            Grid.SetColumn(part,bar.ColumnDefinitions.Count-1);
            bar.Children.Add(part);
        }
        return bar;
    }

    static Grid Heading(string left,string middle,string right)
    {
        var row=new Grid();
        foreach(var (text,alignment) in new[]{(left,HorizontalAlignment.Left),(middle,HorizontalAlignment.Center),(right,HorizontalAlignment.Right)})
            row.Children.Add(new TextBlock{Text=text,HorizontalAlignment=alignment,VerticalAlignment=VerticalAlignment.Center,
                FontSize=alignment==HorizontalAlignment.Center?16:13,FontWeight=FontWeights.SemiBold});
        return row;
    }

    static Border WarFrame(UIElement content,string hint)
    {
        var frame=new Border{Child=content,Margin=new(3),CornerRadius=new(5),BorderThickness=new(1.5),
            SnapsToDevicePixels=true,ToolTip=hint};
        frame.SetResourceReference(Border.BorderBrushProperty,"WarFrameBrush");
        frame.SetResourceReference(Border.BackgroundProperty,"PanelBgBrush");
        return frame;
    }

    static Border Comparison(FwFront front)
    {
        var panel=new StackPanel{Margin=new Thickness(9,4,9,4)};
        panel.Children.Add(Heading(F(front.AFactionId),$"{front.AHeld}  :  {front.BHeld}",F(front.BFactionId)));
        var sections=BuildFrontSegments(front).Select(segment=>
        {
            var ink=FactionBrush(segment.FactionId).Clone();
            if(segment.Contested)ink.Opacity=.48;
            ink.Freeze();
            return ((double)segment.Count,(Brush)ink,$"{F(segment.FactionId)} · {(segment.Contested?"争夺中":"其余")} {segment.Count}");
        });
        panel.Children.Add(Segments(9,sections.ToArray()));
        panel.Children.Add(Heading($"争夺 {front.AContested}",$"24h 易手 {front.Flips24h}",$"争夺 {front.BContested}"));
        return WarFrame(panel,"亮色表示其余控制星系，浅色表示争夺中。易手仅计本机观测。");
    }

    StackPanel FactionSummary(FwFactionSummary x)
    {
        var caption=Card(F(x.FactionId),English(x.FactionId),logo:Logo(x.FactionId));
        var header=(StackPanel)caption.Children[0];
        header.Children.Insert(0,new Border{Width=3,Background=FactionBrush(x.FactionId),Margin=new(0,0,6,0)});
        var held=new StackPanel{Margin=new(5),VerticalAlignment=VerticalAlignment.Center};
        held.Children.Add(new TextBlock{Text=x.Held.ToString(),FontSize=22,FontFamily=new FontFamily("Consolas"),TextAlignment=TextAlignment.Right});
        var label=new TextBlock{Text="控制",FontSize=11,TextAlignment=TextAlignment.Right};
        label.SetResourceReference(TextBlock.ForegroundProperty,"TextMutedBrush");
        held.Children.Add(label);
        DockPanel.SetDock(held,Dock.Right);
        var panel=new StackPanel();
        panel.Children.Add(new DockPanel{Children={held,caption}});
        var strip=Segments(5,(x.Front,Paint(LineColor("front")),$"前线 {x.Front}"),
            (x.Command,Paint(LineColor("command")),$"指挥 {x.Command}"),(x.Rear,Paint(LineColor("rear")),$"后方 {x.Rear}"));
        strip.Margin=new(7,0,7,6);
        panel.Children.Add(strip);
        var cells=new UniformGrid{Rows=1,Columns=5};
        void Cell(string title,string value,string hint,string ink="TextPrimaryBrush")
        {
            var name=new TextBlock{Text=title,FontSize=11,TextAlignment=TextAlignment.Right};
            name.SetResourceReference(TextBlock.ForegroundProperty,"TextMutedBrush");
            var number=new TextBlock{Text=value,FontSize=17,FontFamily=new FontFamily("Consolas"),TextAlignment=TextAlignment.Right};
            number.SetResourceReference(TextBlock.ForegroundProperty,ink);
            Viewbox Fit(TextBlock text)=>new(){Child=text,StretchDirection=StretchDirection.DownOnly,HorizontalAlignment=HorizontalAlignment.Right};
            var cell=new Border{ToolTip=hint,BorderThickness=new(cells.Children.Count==0?0:1,1,0,0),Padding=new(2,5,5,4),
                Child=new StackPanel{Children={Fit(name),Fit(number)}}};
            cell.SetResourceReference(Border.BorderBrushProperty,"BorderBrushMain");
            cells.Children.Add(cell);
        }
        Cell("前线",x.Front.ToString(),"与敌对占领区相邻的星系，按本机星门图推算");
        Cell("争夺",x.Contested.ToString(),"处于争夺中的星系");
        Cell("≥80%",x.Critical.ToString(),"争夺进度达到或超过 80% 的星系","DangerBrush");
        Cell("24h 夺取",$"+{x.Captured24h}","近 24 小时本机观测到的夺取次数","PositiveBrush");
        Cell("击杀 24h",ControlKills(x),"当前控制区近 24 小时击杀，点击“统计本机战报”计算已导入记录。无记录时显示 —。");
        panel.Children.Add(cells);
        return panel;
    }

    StackPanel InvasionPanel(IncursionSummary item,string body,CombatLogo logo)
    {
        var box=Card($"{Security(item.Staging.Security):0.0}   {item.Staging.Name.Resolve()}",body,logo:logo);
        var influence=Math.Clamp(item.Influence,0,1);
        var meter=Label(FormatInfluence(influence),24,"SignalBrush");
        var state=Label(MaoshaPort.Incursion.IncursionInsights.StateLabel(item.State),15);
        state.Foreground=StageInk(item.State);
        var line=new DockPanel();
        DockPanel.SetDock(state,Dock.Right);
        line.Children.Add(state);
        line.Children.Add(meter);
        box.Children.Add(line);
        box.Children.Add(Segments(5,(influence,Cyan,"影响力"),(1-influence,Red,"未达比例")));
        var loss=item.Losses24h;
        box.Children.Add(Metrics(("损失 24h",KillCount(item.Id,loss.Count)?.ToString("N0")??"—"),
            ("ISK 24h",KnownValue(item.Id,loss.Value)?.ToString("N0")??"—")));
        box.ToolTip=$"本机首次观测 {item.FirstSeenAt.LocalDateTime:g}   ·   单击查看受影响星系";
        return box;
    }

    bool VisualColumn(DataGridAutoGeneratingColumnEventArgs e)
    {
        var name=e.PropertyName;
        var width=name switch
        {
            "占领者" or "拥有者"=>136, "状态" when route=="势力战争"=>86,
            "星系"=>128, "安等"=>52, "战线"=>64, "进度百分比"=>135,
            "腐蚀百分比" or "镇压百分比"=>110, "腐蚀变化24h" or "镇压变化24h"=>98, "变化24h"=>84,
            "击杀24h"=>79, "损失"=>64, "ISK"=>148, _=>0
        };
        if(width==0)return false;
        e.Column=new IntelColumn(name)
        {
            Header=name.Replace("百分比",""),
            Binding=new Binding(name),
            SortMemberPath=name,MinWidth=width*.86,
            Width=new DataGridLength(width,DataGridLengthUnitType.Star)
        };
        return true;
    }

    // Recycled rows rebind all graphic values. No animations, per-cell timers or image assets.
    sealed class IntelColumn(string key):DataGridTextColumn
    {
        protected override FrameworkElement GenerateElement(DataGridCell cell,object dataItem)
        {
            var text=new TextBlock{VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis,
                Margin=new Thickness(4,0,4,0)};
            void Bind(string format)=>text.SetBinding(TextBlock.TextProperty,new Binding(key){StringFormat=format,TargetNullValue="—"});
            switch(key)
            {
                case "占领者":
                case "拥有者":
                    var faction=new DockPanel{Margin=new Thickness(3,0,0,0)};
                    var badgeIcon=new Image{Height=19,Width=19};
                    badgeIcon.SetBinding(Image.SourceProperty,new Binding(key){Converter=Palette.Instance,ConverterParameter="icon"});
                    faction.Children.Add(new Border{Background=BadgeInk,CornerRadius=new(3),VerticalAlignment=VerticalAlignment.Center,Child=badgeIcon});
                    Bind("{0}");
                    text.SetBinding(FrameworkElement.ToolTipProperty,new Binding(key));
                    faction.Children.Add(text);
                    return faction;
                case "星系":
                    var system=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
                    Bind("{0}");
                    text.FontWeight=FontWeights.SemiBold;
                    system.Children.Add(text);
                    var area=new TextBlock{FontSize=11,Margin=new Thickness(4,0,4,0),TextTrimming=TextTrimming.CharacterEllipsis};
                    area.SetResourceReference(TextBlock.ForegroundProperty,"TextMutedBrush");
                    area.SetBinding(TextBlock.TextProperty,new MultiBinding
                    {
                        StringFormat="{0} · {1}",Bindings={new Binding("星座"),new Binding("星域")}
                    });
                    area.SetBinding(FrameworkElement.ToolTipProperty,new Binding("Text"){Source=area});
                    system.Children.Add(area);
                    system.SetBinding(FrameworkElement.ToolTipProperty,new Binding("英文"));
                    return system;
                case "状态":
                case "安等":
                case "战线":
                    var badge=new Border{CornerRadius=new CornerRadius(3),Child=text,VerticalAlignment=VerticalAlignment.Center,
                        HorizontalAlignment=HorizontalAlignment.Center,Padding=new Thickness(0,2,0,2)};
                    text.FontSize=12;
                    text.Foreground=Brushes.White;
                    text.FontWeight=FontWeights.SemiBold;
                    badge.SetBinding(Border.BackgroundProperty,new Binding(key){Converter=Palette.Instance});
                    Bind(key=="安等"?"{0:0.0}":"{0}");
                    return badge;
                case "腐蚀百分比":
                case "镇压百分比":
                case "进度百分比":
                    var panel=new DockPanel{Margin=new Thickness(3,0,3,0)};
                    bool ring=key!="进度百分比";
                    var meter=new Meter(ring){Height=ring?31:7,VerticalAlignment=VerticalAlignment.Center};
                    meter.SetBinding(Meter.ValueProperty,new Binding(key));
                    if(ring)
                    {
                        meter.Ink=key=="腐蚀百分比"?Green:Blue;
                        var icon=new Grid{Width=32};
                        icon.Children.Add(meter);
                        var level=new TextBlock{HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,
                            FontSize=12,FontWeight=FontWeights.Bold};
                        level.SetBinding(TextBlock.TextProperty,new Binding(key.Replace("百分比","等级")));
                        icon.Children.Add(level);
                        panel.Children.Add(icon);
                        text.SetBinding(TextBlock.TextProperty,new MultiBinding
                        {
                            StringFormat="{0} / 5\n{1:0.##}%",Bindings={new Binding(key.Replace("百分比","等级")),new Binding(key)}
                        });
                        text.FontSize=12;
                        panel.Children.Add(text);
                    }
                    else
                    {
                        meter.SetBinding(Meter.InkProperty,new Binding("占领者"){Converter=Palette.Instance});
                        Bind("{0:0.#}%");
                        text.FontSize=12;
                        DockPanel.SetDock(text,Dock.Right);
                        panel.Children.Add(text);
                        panel.Children.Add(meter);
                    }
                    panel.SetBinding(FrameworkElement.ToolTipProperty,new Binding(key){StringFormat="{0:0.##}%"});
                    return panel;
                default:
                    var change=key.Contains("变化");
                    Bind(change?"{0:+0.##;-0.##;0}":"{0:N0}");
                    text.TextAlignment=TextAlignment.Center;
                    if(change)
                    {
                        var colored=new Style(typeof(TextBlock));
                        foreach(var (sign,resource) in new[]{(1,key=="变化24h"?"DangerBrush":"PositiveBrush"),(-1,key=="变化24h"?"PositiveBrush":"DangerBrush")})
                        {
                            var trigger=new DataTrigger{Binding=new Binding(key){Converter=Palette.Instance,ConverterParameter="sign"},Value=sign};
                            trigger.Setters.Add(new Setter(TextBlock.ForegroundProperty,new DynamicResourceExtension(resource)));
                            colored.Triggers.Add(trigger);
                        }
                        colored.Setters.Add(new Setter(TextBlock.ForegroundProperty,new DynamicResourceExtension("TextPrimaryBrush")));
                        text.Style=colored;
                    }
                    text.SetBinding(FrameworkElement.ToolTipProperty,new Binding("Text"){Source=text});
                    return text;
            }
        }
    }

    sealed class Palette:IValueConverter
    {
        public static readonly Palette Instance=new();
        static readonly Brush High=Paint("#147660"),Low=Paint("#99560A"),Null=Paint("#9E3543"),Grey=Paint("#556173");
        static readonly Brush[] Sides=[FactionBrush(500001),FactionBrush(500002),FactionBrush(500003),FactionBrush(500004)];
        public object Convert(object? value,Type type,object? parameter,CultureInfo culture)=>value switch
        {
            string name when parameter is "icon"=>CombatEmblems.Faction(name switch
            {
                "加达里合众国"=>500001,"米玛塔尔共和国"=>500002,"艾玛帝国"=>500003,"盖伦特联邦"=>500004,
                "天使企业联合体"=>500011,"古斯塔斯海盗"=>500010,_=>0
            })??DependencyProperty.UnsetValue,
            double s when parameter is "sign"=>Math.Sign(s),
            double s=>s>=.5?High:s>0?Low:Null,
            "前线" or "可夺取"=>Null,"指挥" or "争夺中"=>Low,"已夺取"=>High,"后方"=>Grey,
            "加达里合众国"=>Sides[0],"米玛塔尔共和国"=>Sides[1],"艾玛帝国"=>Sides[2],"盖伦特联邦"=>Sides[3],
            _=>parameter is "sign"?0:Grey
        };
        public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)=>Binding.DoNothing;
    }

    sealed class Meter(bool ring):FrameworkElement
    {
        public static readonly DependencyProperty ValueProperty=DependencyProperty.Register(nameof(Value),typeof(double),typeof(Meter),
            new FrameworkPropertyMetadata(0d,FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty InkProperty=DependencyProperty.Register(nameof(Ink),typeof(Brush),typeof(Meter),
            new FrameworkPropertyMetadata(Cyan,FrameworkPropertyMetadataOptions.AffectsRender));
        public double Value{get=>(double)GetValue(ValueProperty);set=>SetValue(ValueProperty,value);}
        public Brush Ink{get=>(Brush)GetValue(InkProperty);set=>SetValue(InkProperty,value);}
        protected override void OnRender(DrawingContext dc)
        {
            var p=double.IsFinite(Value)?Math.Clamp(Value/100,0,1):0;
            if(!ring)
            {
                dc.DrawRoundedRectangle(Muted,null,new Rect(RenderSize),2,2);
                dc.DrawRoundedRectangle(Ink,null,new Rect(0,0,ActualWidth*p,ActualHeight),2,2);
                return;
            }
            var center=new Point(ActualWidth/2,ActualHeight/2);
            var r=Math.Min(center.X,center.Y)-2;
            if(r<=0)return;
            dc.DrawEllipse(null,new Pen(Muted,3),center,r,r);
            if(p<=0)return;
            var pen=new Pen(Ink,3);
            if(p>=1){dc.DrawEllipse(null,pen,center,r,r);return;}
            var arc=new StreamGeometry();
            using(var path=arc.Open())
            {
                path.BeginFigure(new Point(center.X,center.Y-r),false,false);
                path.ArcTo(new Point(center.X+r*Math.Sin(Math.Tau*p),center.Y-r*Math.Cos(Math.Tau*p)),
                    new Size(r,r),0,p>.5,SweepDirection.Clockwise,true,false);
            }
            arc.Freeze();
            dc.DrawGeometry(null,pen,arc);
        }
    }
}
