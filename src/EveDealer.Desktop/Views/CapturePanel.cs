using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EveDealer.Desktop.Services;
using MaoshaPort.FactionWarfare;

namespace EveDealer.Desktop.Views;

internal sealed partial class CombatView
{
    static TextBlock Label(string text,double size=13,string brush="TextPrimaryBrush")
    {
        var label=new TextBlock{Text=text,FontSize=size,VerticalAlignment=VerticalAlignment.Center,
            FontWeight=size>=15?FontWeights.SemiBold:FontWeights.Normal,TextTrimming=TextTrimming.CharacterEllipsis};
        label.SetResourceReference(TextBlock.ForegroundProperty,brush);
        return label;
    }
    static Border SecurityBadge(double security)
    {
        var label=Label($"{Security(security):0.0}",12);
        label.Foreground=Brushes.White;
        return new Border{Background=(Brush)Palette.Instance.Convert(Security(security),typeof(Brush),null,System.Globalization.CultureInfo.CurrentCulture),
            Child=label,Padding=new(5,1,5,1),CornerRadius=new(3),Margin=new(0,0,5,0),VerticalAlignment=VerticalAlignment.Center};
    }
    static Border Emblem(long id)
    {
        var icon=CombatEmblems.Faction(id);
        var label=F(id);
        return new Border{ToolTip=label,Background=BadgeInk,Padding=new(2),CornerRadius=new(3),VerticalAlignment=VerticalAlignment.Center,
            Child=icon==null?new TextBlock{Text=label[..Math.Min(1,label.Length)],Foreground=Brushes.White}:
                new Image{Source=icon,Width=20,Height=20}};
    }
    void BuildWarTable(DockPanel root)
    {
        var title=new DockPanel{Margin=new(5,2,5,4)};
        DockPanel.SetDock(search,Dock.Right);
        title.Children.Add(search);
        DockPanel.SetDock(reset,Dock.Right);
        title.Children.Add(reset);
        title.Children.Add(Label("战区星系",16));
        title.Children.Add(matches);
        var left=new DockPanel{Margin=new(3)};
        DockPanel.SetDock(title,Dock.Top);
        left.Children.Add(title);
        DockPanel.SetDock(filters,Dock.Top);
        left.Children.Add(filters);
        left.Children.Add(grid);

        var header=new DockPanel{Margin=new(4,0,2,2)};
        var switches=Choices(span);
        DockPanel.SetDock(switches,Dock.Right);
        header.Children.Add(switches);
        header.Children.Add(Label("夺取记录",16));
        DockPanel.SetDock(header,Dock.Top);
        var panel=new DockPanel{Margin=new(5,2,4,3)};
        panel.Children.Add(header);
        panel.Children.Add(new ScrollViewer{Content=captures,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        capturePanel.Child=panel;
        capturePanel.BorderThickness=new(1);
        capturePanel.CornerRadius=new(4);
        capturePanel.SetResourceReference(Border.BorderBrushProperty,"WarFrameBrush");
        capturePanel.SetResourceReference(Border.BackgroundProperty,"PanelBgBrush");
        capturePanel.ToolTip="按本机观测时间倒序排列，离线期间未观测到的变更无法补录。";
        root.Children.Add(capturePanel);
        root.Children.Add(WarFrame(left,"点击列名可排序，星系支持中文、英文或编号筛选。"));
        DockDetails();
    }
    static Border CaptureRow(FwSystemFlip capture)
    {
        var row=new DockPanel{Margin=new(4,6,4,6)};
        var time=Label(capture.ObservedAt.LocalDateTime.ToString("MM-dd HH:mm"),12,"TextMutedBrush");
        time.Margin=new(0,0,10,0);
        row.Children.Add(time);
        var change=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,
            Children={Emblem(capture.FromFactionId),Label(" → ",13,"TextMutedBrush"),Emblem(capture.ToFactionId)}};
        DockPanel.SetDock(change,Dock.Right);
        row.Children.Add(change);
        var system=capture.System;
        var title=new DockPanel();
        if(system!=null)title.Children.Add(SecurityBadge(system.Security));
        var star=system?.Name.Resolve()??"—";
        var region=system?.Region.Resolve()??"—";
        title.Children.Add(Label(star));
        row.Children.Add(new StackPanel{Children={title,Label(region,12,"TextMutedBrush")}});
        var frame=new Border{Child=row,BorderThickness=new(0,1,0,0),
            ToolTip=$"本机观测 {capture.ObservedAt.LocalDateTime:g} · {star} · {region}\n{F(capture.FromFactionId)} → {F(capture.ToFactionId)}"};
        frame.SetResourceReference(Border.BorderBrushProperty,"BorderBrushMain");
        return frame;
    }
}
