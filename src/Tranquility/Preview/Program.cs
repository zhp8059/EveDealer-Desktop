using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Dealer.TQ;
using static Dealer.TQ.Ui;
using System.Windows.Threading;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        var app = new Application();
        using var api = new Esi();
        var ctx = new Context(Catalog.Load(), api);
        var all = Module.Discover();
        var menu = new ListBox
        {
            BorderThickness = new(0),
            Background = Brushes.White,
            Foreground = Ink("#1A385C"),
            Padding = new(4),
            FontSize = 15,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        var body = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Margin = new(12)
        };
        var window = new Window
        {
            Title = "EVE Dealer  ·  宁静模块预览",
            Background = Ink("#EEF3F9"),
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            Width = Math.Min(1480, SystemParameters.WorkArea.Width * .96),
            Height = Math.Min(920, SystemParameters.WorkArea.Height * .94),
            MinWidth = 930,
            MinHeight = 600,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        var key = Field("", 152, "过滤功能");
        var side = Stack(menu, Label("EVE DEALER", 20, "#1654C6", true), Label("宁静  /  公开数据预览", 13), key);
        var frame = new DockPanel();
        var bar = new Border
        {
            Width = 202,
            Padding = new(10, 12, 8, 8),
            Background = Brushes.White,
            Child = side
        };
        DockPanel.SetDock(bar, Dock.Left);
        if (all.Length > 1)
            frame.Children.Add(bar);
        frame.Children.Add(body);
        void Filter()
        {
            menu.Items.Clear();
            foreach (var g in all.Where(m => m.Title.Contains(key.Text, StringComparison.OrdinalIgnoreCase) || m.Id.Contains(key.Text, StringComparison.OrdinalIgnoreCase)).GroupBy(m => m.Area))
            {
                menu.Items.Add(new ListBoxItem { Content = Label(g.Key, 12, "#57748F", true), IsEnabled = false, Padding = new(4, 5, 0, 1) });
                foreach (var m in g)
                    menu.Items.Add(new ListBoxItem { Content = m.Title, Tag = m, Padding = new(13, 7, 8, 7), ToolTip = m.Id });
            }
        }

        key.TextChanged += (_, _) => Filter();
        menu.SelectionChanged += (_, _) =>
        {
            if (menu.SelectedItem is ListBoxItem { Tag: Module m })
                try
                {
                    body.Content = m.Create(ctx);
                }
                catch (Exception ex)
                {
                    body.Content = Label(ex.Message);
                }
        };
        Filter();
        window.Content = frame;
        menu.SelectedItem = menu.Items.Cast<ListBoxItem>().FirstOrDefault(b => b.Tag is Module m && m.Id == (args.Length > 0 ? args[0] : all.Any(m => m.Id == "planetary") ? "planetary" : "industry_plan")) ?? menu.Items.Cast<ListBoxItem>().FirstOrDefault(b => b.Tag is Module);
        if (args.Contains("--self-test"))
        {
            int seen = 0;
            foreach (var entry in menu.Items.Cast<ListBoxItem>().Where(b => b.Tag is Module))
            {
                menu.SelectedItem = entry;
                if (body.Content is not Desk)
                {
                    Environment.ExitCode = 2;
                    return;
                }

                var size = new Size(1260, 805);
                frame.Measure(size);
                frame.Arrange(new Rect(size));
                frame.UpdateLayout();
                seen++;
            }

            Environment.ExitCode = seen > 0 && seen == all.Length ? 0 : 3;
            return;
        }

        app.Run(window);
    }
}
