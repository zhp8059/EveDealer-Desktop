using System.Windows;
using System.Windows.Controls;

namespace EveDealer.Desktop.Views;

// Both panes stay mounted so changing the layout preserves the selected row and the scroll position.
internal sealed class ResultPair : DockPanel
{
    bool automatic = true;
    readonly RadioButton both = new();
    readonly RadioButton primary = new();
    readonly RadioButton secondary = new();

    internal ResultPair(string firstName, FrameworkElement first, string secondName, FrameworkElement second,
        bool sideBySide = false, bool preferSecond = false, int firstWeight = 3, int splitWidth = 880)
    {
        var choices = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 3, 0, 6) };
        SetDock(choices, Dock.Top);
        Children.Add(choices);
        var body = new Grid();
        Children.Add(body);
        var divider = new GridSplitter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            ResizeDirection = sideBySide ? GridResizeDirection.Columns : GridResizeDirection.Rows,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext, ShowsPreview = true, ToolTip = "拖动调整两个区域的大小"
        };
        divider.SetResourceReference(BackgroundProperty, "BorderBrushMain");
        if (sideBySide)
        {
            body.ColumnDefinitions.Add(new() { Width = new(firstWeight, GridUnitType.Star), MinWidth = 220 });
            body.ColumnDefinitions.Add(new() { Width = new(5) });
            body.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MinWidth = 160 });
            Grid.SetColumn(divider, 1);
        }
        else
        {
            body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star), MinHeight = 54 });
            body.RowDefinitions.Add(new() { Height = new(5) });
            body.RowDefinitions.Add(new() { Height = new(1.4, GridUnitType.Star), MinHeight = 54 });
            Grid.SetRow(divider, 1);
        }
        System.Windows.Automation.AutomationProperties.SetName(first, firstName);
        System.Windows.Automation.AutomationProperties.SetName(second, secondName);
        body.Children.Add(first);
        body.Children.Add(divider);
        body.Children.Add(second);

        void Show(object sender, RoutedEventArgs args)
        {
            bool split = sender == both;
            first.Visibility = sender == secondary ? Visibility.Collapsed : Visibility.Visible;
            second.Visibility = sender == primary ? Visibility.Collapsed : Visibility.Visible;
            divider.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
            foreach (var pane in new[] { first, second })
            {
                int index = split && pane == second ? 2 : 0;
                int span = split ? 1 : 3;
                if (sideBySide) { Grid.SetColumn(pane, index); Grid.SetColumnSpan(pane, span); }
                else { Grid.SetRow(pane, index); Grid.SetRowSpan(pane, span); }
            }
        }

        both.Content = sideBySide ? "左右对照" : "上下对照";
        primary.Content = firstName;
        secondary.Content = secondName;
        foreach (var option in new[] { both, primary, secondary })
        {
            option.SetResourceReference(StyleProperty, "ResultMode");
            option.Click += (_, _) => automatic = false;
            option.Checked += Show;
            choices.Children.Add(option);
        }
        // Give the second pane its own cell before the first measure. SizeChanged handles compact layouts.
        both.IsChecked = true;
        SizeChanged += (_, args) =>
        {
            if (!automatic) return;
            bool narrow = sideBySide ? args.NewSize.Width < splitWidth : args.NewSize.Height < 285;
            (narrow ? (preferSecond ? secondary : primary) : both).IsChecked = true;
        };
    }

    internal void RevealFirst()
    {
        if (secondary.IsChecked != true) return;
        automatic = false;
        primary.IsChecked = true;
    }

    internal void VerifyModes()
    {
        var body = (Grid)Children[1];
        var initial = both.IsChecked == true ? both : primary.IsChecked == true ? primary : secondary;
        foreach (var choice in new[] { primary, secondary, both })
        {
            choice.IsChecked = true;
            UpdateLayout();
            if (body.Children[0].IsVisible != (choice != secondary) ||
                body.Children[2].IsVisible != (choice != primary) ||
                body.Children[1].IsVisible != (choice == both))
                throw new InvalidOperationException("结果区切换异常");
        }
        initial.IsChecked = true;
    }
}
