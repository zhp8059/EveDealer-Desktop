global using System.Windows;
global using System.Windows.Controls;
global using System.Windows.Media;
global using System.Windows.Data;
global using System.Globalization;
global using System.Text.Json;
global using static Dealer.TQ.Ui;
global using static Dealer.TQ.Panels;
using System.Windows.Automation;
using System.Windows.Documents;
using System.Collections;
using System.Windows.Input;
using System.Windows.Shapes;

namespace Dealer.TQ;
public abstract class Module(string id, string title, string area)
{
    public string Id => id;
    public string Title => title;
    public string Area => area;

    public abstract Desk Create(Context context);
    public override string ToString() => Title;
    public static Module[] Discover() => typeof(Module).Assembly.GetTypes().Where(t => !t.IsAbstract && typeof(Module).IsAssignableFrom(t)).Select(t => (Module)Activator.CreateInstance(t)!).OrderBy(m => m.Area).ThenBy(m => m.Title).ToArray();
}

public static class Ui
{
    public static Brush Ink(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    public static TextBlock Label(string text, double size = 14, string color = "#405670", bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = Ink(color),
        Margin = new(4, 5, 8, 5),
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal
    };
    public static TextBox Field(string value, double width = 130, string? tip = null)
    {
        var b = new TextBox
        {
            Text = value,
            Width = width,
            Height = 34,
            ToolTip = tip,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new(3, 4, 8, 4),
            Padding = new(7, 2, 5, 2),
            BorderBrush = Ink("#CCD8E7"),
            Background = Brushes.White,
            Foreground = Ink("#16314C")
        };
        AutomationProperties.SetName(b, tip ?? value);
        return b;
    }

    public static TextBox Lines(string value = "", double height = 116)
    {
        var b = Field(value, double.NaN, "清单文本");
        b.Height = height;
        b.AcceptsReturn = true;
        b.AcceptsTab = true;
        b.VerticalContentAlignment = VerticalAlignment.Top;
        b.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        b.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        b.Padding = new(10);
        return b;
    }

    public static ComboBox Pick(IEnumerable values, double width = 148, int index = 0)
    {
        var c = new ComboBox
        {
            ItemsSource = values,
            Width = width,
            Height = 34,
            Margin = new(3, 4, 8, 4),
            Padding = new(6, 5, 6, 3),
            SelectedIndex = index,
            Foreground = Ink("#193956")
        };
        return c;
    }

    public static CheckBox Check(string text, bool state = false) => new()
    {
        Content = text,
        IsChecked = state,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new(6, 5, 10, 5)
    };
    public static Button Btn(string text, Action action, bool primary = false)
    {
        var b = new Button
        {
            Content = text,
            MinHeight = 34,
            Cursor = Cursors.Hand,
            Padding = new(13, 4, 13, 4),
            Margin = new(3, 4, 5, 4),
            Background = Ink(primary ? "#1556CC" : "#F0F5FD"),
            BorderBrush = Ink(primary ? "#1556CC" : "#D3DFEE"),
            Foreground = primary ? Brushes.White : Ink("#164882")
        };
        b.Click += (_, _) =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "请检查输入");
            }
        };
        return b;
    }

    public static WrapPanel Bar(params object[] cells)
    {
        var b = new WrapPanel
        {
            Margin = new(0, 1, 0, 4)
        };
        string? last = null;
        foreach (var x in cells)
        {
            var leaf = x is string s ? Label(s) : (UIElement)x;
            if (x is string v)
                last = v;
            else if (last != null && leaf is TextBox or ComboBox)
            {
                AutomationProperties.SetName(leaf, last);
                last = null;
            }

            b.Children.Add(leaf);
        }

        return b;
    }

    public static UIElement Top(UIElement e)
    {
        DockPanel.SetDock(e, Dock.Top);
        return e;
    }

    public static DockPanel Stack(UIElement content, params UIElement[] top)
    {
        var p = new DockPanel();
        foreach (var x in top)
        {
            DockPanel.SetDock(x, Dock.Top);
            p.Children.Add(x);
        }

        p.Children.Add(content);
        return p;
    }

    public static Grid Split(UIElement first, UIElement second, double ratio = .35, bool down = false)
    {
        var p = new Grid();
        double[] cols = [ratio, 1 - ratio];
        foreach (var v in cols)
        {
            var w = new GridLength(v, GridUnitType.Star);
            if (down)
                p.RowDefinitions.Add(new() { Height = w });
            else
                p.ColumnDefinitions.Add(new() { Width = w });
        }

        if (down)
            Grid.SetRow(second, 1);
        else
            Grid.SetColumn(second, 1);
        p.Children.Add(first);
        p.Children.Add(second);
        return p;
    }

    public static TabControl Tabs(params (string Title, UIElement Body)[] entries)
    {
        var t = new TabControl
        {
            Margin = new(2, 6, 3, 4),
            BorderBrush = Ink("#D9E2EE"),
            Padding = new(5),
            Background = Brushes.White
        };
        foreach (var(title, body)in entries)
            t.Items.Add(new TabItem { Header = title, Content = body, Padding = new(14, 8, 14, 8), Foreground = Ink("#173D6B") });
        return t;
    }

    public static DataGrid Table()
    {
        var g = new DataGrid
        {
            AutoGenerateColumns = true,
            IsReadOnly = true,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            RowHeight = 36,
            ColumnHeaderHeight = 36,
            Margin = new(3, 4, 4, 4),
            SelectionMode = DataGridSelectionMode.Extended,
            EnableRowVirtualization = true,
            EnableColumnVirtualization = true,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            HorizontalGridLinesBrush = Ink("#E5EDF6"),
            AlternatingRowBackground = Ink("#FBFDFF"),
            Background = Brushes.White,
            Foreground = Ink("#183451"),
            BorderBrush = Ink("#DBE4F1"),
            MinColumnWidth = 84,
            MaxColumnWidth = 440,
            ClipboardCopyMode = DataGridClipboardCopyMode.IncludeHeader
        };
        g.AutoGeneratingColumn += (_, e) =>
        {
            if (e.Column is DataGridTextColumn c)
            {
                var t = Nullable.GetUnderlyingType(e.PropertyType) ?? e.PropertyType;
                if (c.Binding is Binding b)
                {
                    b.TargetNullValue = "—";
                    b.ConverterCulture = CultureInfo.InvariantCulture;
                    if (t == typeof(decimal) || t == typeof(double))
                        b.StringFormat = "#,##0.####";
                    else if (t == typeof(long))
                        b.StringFormat = "0";
                }

                c.ElementStyle = new Style(typeof(TextBlock))
                {
                    Setters =
                    {
                        new Setter(FrameworkElement.MarginProperty, new Thickness(9, 0, 9, 0)),
                        new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center),
                        new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis)
                    }
                };
            }
        };
        return g;
    }

    public static void Show<T>(this DataGrid grid, IEnumerable<T> values)
    {
        grid.ItemsSource = values.ToArray();
    }

    public static decimal Num(TextBox box, decimal min = 0, decimal max = 1000000000000000m)
    {
        if (!decimal.TryParse(box.Text.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
            throw new ArgumentException($"{AutomationProperties.GetName(box)} 请输入 {min} 至 {max} 之间的数字。");
        return n;
    }

    public static long CountOf(TextBox box, long min = 1, long max = 1000000000000L)
    {
        var n = Num(box, min, max);
        if (n % 1 != 0)
            throw new ArgumentException("请输入整数");
        return (long)n;
    }

    public static decimal Percent(TextBox box) => Num(box, 0, 100) / 100m;
    public static string Money(decimal? n) => n?.ToString("#,##0.00", CultureInfo.InvariantCulture) ?? "—";
    public static string Utc(DateTimeOffset date) => date.UtcDateTime.ToString("yyyy-MM-dd HH:mm");
    public static Item Resolve(Catalog db, TextBox box) => db.Find(box.Text) ?? throw new ArgumentException("请输入精确的中英文物品名或类型 ID。");
    public static Canvas Chart(double height = 165) => new()
    {
        Height = height,
        Background = Ink("#F5F9FF"),
        ClipToBounds = true,
        Margin = new(4)
    };
    public static void Line(Canvas c, double x, double y, double x2, double y2, string color, double width = 1) => c.Children.Add(new Line { X1 = x, Y1 = y, X2 = x2, Y2 = y2, Stroke = Ink(color), StrokeThickness = width });
    public static void Dot(Canvas c, double x, double y, string color, string tip, double size = 9)
    {
        var e = new Ellipse
        {
            Width = size,
            Height = size,
            Fill = Ink(color),
            ToolTip = tip
        };
        Canvas.SetLeft(e, x - size / 2);
        Canvas.SetTop(e, y - size / 2);
        c.Children.Add(e);
    }

    public static void Caption(Canvas c, double x, double y, string text, string color = "#405670")
    {
        var t = Label(text, 12, color, true);
        Canvas.SetLeft(t, x);
        Canvas.SetTop(t, y);
        c.Children.Add(t);
    }
}

public sealed partial class Desk : DockPanel
{
    readonly TextBlock note;
    internal string Message => note.Text;
    internal bool Busy => pending != null;
    internal bool Failed => note.Foreground is SolidColorBrush b && b.Color.R == 174;

    readonly Button cancel;
    readonly ContentControl host = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch
    };
    CancellationTokenSource? pending;
    public Desk(Context c, Module module, string hint)
    {
        using var styles = typeof(Desk).Assembly.GetManifestResourceStream("tq.theme")!;
        Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Load(styles);
        Background = Ink("#F3F7FD");
        LastChildFill = true;
        Margin = new(0);
        TextElement.SetFontSize(this, 14);
        TextElement.SetFontFamily(this, new FontFamily("Microsoft YaHei UI"));
        TextElement.SetForeground(this, Ink("#183451"));
        var title = new DockPanel();
        SetDock(Commands, Dock.Right);
        title.Children.Add(Commands);
        title.Children.Add(Bar(Label(module.Title, 20, "#142638", true), Label($"宁静  ·  SDE {c.Db.Build}", 12, "#657C90")));
        var head = new Border
        {
            Padding = new(12, 1, 8, 0),
            Margin = new(14, 10, 14, 0),
            CornerRadius = new(6),
            Background = new LinearGradientBrush(Color.FromRgb(230, 241, 255), Colors.White, 0),
            BorderBrush = Ink("#BCD2EF"),
            BorderThickness = new(1, 1, 1, 2),
            Child = title
        };
        SetDock(head, Dock.Top);
        Children.Add(head);
        note = Label(hint, 13, "#425B78");
        cancel = Btn("停止", () => pending?.Cancel());
        cancel.Visibility = Visibility.Collapsed;
        var bottom = new DockPanel
        {
            Background = Ink("#F1F6FD"),
            LastChildFill = true
        };
        SetDock(cancel, Dock.Right);
        bottom.Children.Add(cancel);
        note.Margin = new(17, 8, 10, 8);
        bottom.Children.Add(note);
        SetDock(bottom, Dock.Bottom);
        Children.Add(bottom);
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = host,
            Margin = new(14, 9, 14, 8),
            CanContentScroll = false
        };
        void Resize(double width, double height)
        {
            host.Width = Math.Max(1020, Math.Floor(width));
            host.Height = Math.Max(598, Math.Floor(height));
        }

        Resize(1020, 598);
        scroll.ScrollChanged += (_, e) =>
        {
            if (e.OriginalSource == scroll && (e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0))
                Resize(e.ViewportWidth, e.ViewportHeight);
        };
        Children.Add(scroll);
        Unloaded += (_, _) => pending?.Cancel();
    }

    public void Body(UIElement main, params UIElement[] rows)
    {
        scene.Children.Clear();
        scene.Children.Add(Stack(main, rows));
        host.Content = scene;
    }

    public void Say(string message, bool error = false)
    {
        note.Text = message;
        note.Foreground = Ink(error ? "#AE4026" : "#354F6A");
    }

    public void Copy(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("没有可复制的行");
        Clipboard.SetText(text);
        Say("已复制到剪贴板");
    }

    public Button Go(string name, Func<CancellationToken, Task> action, bool primary = false) => Btn(name, () => Run(action), primary);
    public Button Do(string name, Action action, bool primary = false) => Go(name, _ =>
    {
        action();
        return Task.CompletedTask;
    }, primary);
    public async void Run(Func<CancellationToken, Task> action)
    {
        if (pending != null)
            return;
        using var job = new CancellationTokenSource();
        pending = job;
        cancel.Visibility = Visibility.Visible;
        host.IsEnabled = false;
        Say("正在处理…");
        try
        {
            await action(job.Token);
            if (note.Text == "正在处理…")
                Say("已完成 · " + Utc(DateTimeOffset.UtcNow) + " UTC");
        }
        catch (OperationCanceledException)
        {
            Say("读取已停止或超时。请核对已加载范围。", true);
        }
        catch (Exception ex)
        {
            Say(ex.Message, true);
        }
        finally
        {
            pending = null;
            host.IsEnabled = true;
            cancel.Visibility = Visibility.Collapsed;
        }
    }
}
