using System.Net.Http;
using System.Windows.Media.Imaging;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Dealer.TQ;
public sealed partial class Desk
{
    readonly Grid scene = new();
    public readonly WrapPanel Commands = new()
    {
        VerticalAlignment = VerticalAlignment.Center
    };
    public void FirstShown(Func<CancellationToken, Task> load)
    {
        bool started = false;
        Loaded += (_, _) =>
        {
            if (started || PresentationSource.FromVisual(this) == null)
                return;
            started = true;
            Run(load);
        };
    }

    public void Tool(string name, Func<UIElement> build) => Commands.Children.Add(Do(name, () => Drawer(name, build(), 0)));
    public void CloseSheet()
    {
        if (scene.Children.Count > 1)
            scene.Children.RemoveAt(scene.Children.Count - 1);
    }

    public void Drawer(string name, UIElement body, double width = 730, bool center = false)
    {
        var mask = new Grid
        {
            Background = Ink("#740A1624")
        };
        var panel = new Border
        {
            Background = Brushes.White,
            Padding = new(17),
            CornerRadius = new(8),
            HorizontalAlignment = width <= 0 ? HorizontalAlignment.Stretch : center ? HorizontalAlignment.Center : HorizontalAlignment.Right,
            Margin = center ? new(12, 26, 12, 26) : new(0)
        };
        if (width > 0)
            panel.Width = Math.Min(width, Math.Max(940, host.Width) - 25);
        var header = new DockPanel
        {
            Margin = new(0, 0, 0, 12)
        };
        var close = Do("关闭  ×", CloseSheet);
        SetDock(close, Dock.Right);
        header.Children.Add(close);
        if (width > 0)
        {
            var expand = Do("展开 / 还原", () =>
            {
                var full = double.IsNaN(panel.Width);
                panel.Width = full ? Math.Min(width, host.Width - 25) : double.NaN;
                panel.HorizontalAlignment = full ? (center ? HorizontalAlignment.Center : HorizontalAlignment.Right) : HorizontalAlignment.Stretch;
            });
            SetDock(expand, Dock.Right);
            header.Children.Add(expand);
        }

        header.Children.Add(Label(name, 17, "#1E3447", true));
        panel.Child = Stack(body, header);
        mask.Children.Add(panel);
        mask.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                CloseSheet();
                e.Handled = true;
            }
        };
        mask.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == mask)
                CloseSheet();
        };
        KeyboardNavigation.SetTabNavigation(mask, KeyboardNavigationMode.Cycle);
        scene.Children.Add(mask);
        close.Focus();
    }
}

public static class Panels
{
    public const string Blue = "#1263E8", Dark = "#1A2837", Green = "#119365", Red = "#D64358", Muted = "#637586";
    public static Border Card(UIElement body, int inset = 11, string color = "#FFFFFF") => new()
    {
        Child = body,
        Padding = new(inset),
        Margin = new(2, 3, 3, 4),
        CornerRadius = new(7),
        Background = Ink(color),
        BorderBrush = Ink("#DDE6EB"),
        BorderThickness = new(1)
    };
    public static StackPanel Col(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (var e in children)
            panel.Children.Add(e);
        return panel;
    }

    public static ScrollViewer Scroll(UIElement child) => new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Content = child,
        CanContentScroll = false
    };
    public static DockPanel WithFoot(UIElement content, UIElement footer)
    {
        var p = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        p.Children.Add(footer);
        p.Children.Add(content);
        return p;
    }

    public static DockPanel Between(UIElement body, UIElement right)
    {
        var p = new DockPanel();
        DockPanel.SetDock(right, Dock.Right);
        p.Children.Add(right);
        p.Children.Add(body);
        return p;
    }

    public static Grid Sidebar(UIElement main, UIElement side, int width)
    {
        var panel = Split(main, side);
        panel.ColumnDefinitions[0].Width = new(1, GridUnitType.Star);
        panel.ColumnDefinitions[1].Width = new(width);
        return panel;
    }

    public static Grid Strip(params UIElement[] parts)
    {
        var p = new Grid();
        foreach (var e in parts)
        {
            Grid.SetColumn(e, p.ColumnDefinitions.Count);
            p.ColumnDefinitions.Add(new());
            p.Children.Add(e);
        }

        return p;
    }

    public static TextBlock H(string title) => Label(title, 15, Dark, true);
    public static TextBlock Small(string text) => Label(text, 12, Muted);
    public static TextBlock Big(string text = "—", string hue = Dark) => Label(text, 22, hue, true);
    public static string Compact(decimal? n) => n == null ? "—" : Math.Abs(n.Value) >= 100000000 ? (n.Value / 100000000).ToString("0.##") + " 亿" : Math.Abs(n.Value) >= 10000 ? (n.Value / 10000).ToString("0.##") + " 万" : n.Value.ToString("#,##0.##");
    public static Border Metric(string title, TextBlock value, string caption = "") => Card(Col(Small(title), value, Small(caption)), 8);
    public static TextBox SearchBox(string tip, double width = 174)
    {
        var box = Field("", width, tip);
        box.Tag = tip;
        return box;
    }

    public static FrameworkElement Meter(decimal? amount, decimal maximum, string color = Blue)
    {
        var p = new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Value = maximum > 0 && amount.HasValue ? (double)Math.Clamp(amount.Value / maximum, 0, 1) : 0,
            Height = 6,
            Margin = new(7, 1, 8, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Ink(color),
            Background = Ink("#EBF1F6"),
            BorderThickness = new(0)
        };
        return p;
    }

    public static Button Link(string title, Action click)
    {
        var b = Btn(title, click);
        b.BorderThickness = new(0);
        b.Background = Brushes.White;
        b.Foreground = Ink(Blue);
        b.Padding = new(6, 1, 6, 1);
        b.MinHeight = 25;
        b.Margin = new(2);
        return b;
    }

    public static Grid Chips(string[] names, Action<int> click, int index = 0)
    {
        var btns = new List<Button>();
        void Paint()
        {
            for (int j = 0; j < btns.Count; j++)
            {
                bool on = j == index;
                btns[j].Background = on ? Ink(Blue) : Ink("#F0F4F7");
                btns[j].Foreground = on ? Brushes.White : Ink("#415669");
                btns[j].BorderBrush = on ? Ink(Blue) : Ink("#E5EBF1");
            }
        }

        var row = new WrapPanel();
        for (int j = 0; j < names.Length; j++)
        {
            int i = j;
            var b = Btn(names[j], () =>
            {
                index = i;
                Paint();
                click(i);
            });
            b.Padding = new(10, 3, 10, 3);
            b.Margin = new(1, 3, 1, 3);
            b.MinHeight = 30;
            btns.Add(b);
            row.Children.Add(b);
        }

        Paint();
        var g = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left
        };
        g.Children.Add(row);
        return g;
    }

    public static DataGrid Sheet()
    {
        var g = Table();
        g.AutoGenerateColumns = false;
        g.EnableColumnVirtualization = false;
        g.MinColumnWidth = 28;
        g.FontSize = 13;
        g.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        return g;
    }

    public static void TextCol(this DataGrid g, string label, string path, double width = 105, string? format = null)
    {
        var binding = new Binding(path)
        {
            Mode = BindingMode.OneWay,
            TargetNullValue = "—",
            StringFormat = format,
            ConverterCulture = CultureInfo.InvariantCulture
        };
        g.Columns.Add(new DataGridTextColumn { Header = label, Binding = binding, Width = Width(width), MinWidth = width < 0 ? 132 : 28, ElementStyle = new Style(typeof(TextBlock)) { Setters = { new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center), new Setter(TextBlock.MarginProperty, new Thickness(8, 0, 4, 0)), new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis) } } });
    }

    static DataGridLength Width(double value) => value < 0 ? new(-value, DataGridLengthUnitType.Star) : new(value);
    public static void Cell<T>(this DataGrid g, string title, double w, Func<T, FrameworkElement> make, string? sort = null) => g.Columns.Add(new CellColumn<T>(make) { Header = title, Width = Width(w), MinWidth = w < 0 ? 136 : 28, SortMemberPath = sort ?? "", CanUserSort = sort != null });
    sealed class CellColumn<T>(Func<T, FrameworkElement> make) : DataGridColumn
    {
        protected override FrameworkElement GenerateElement(DataGridCell cell, object row)
        {
            var b = new Border
            {
                Margin = new(4, 0, 4, 0)
            };
            void Render(object v) => b.Child = v is T x ? make(x) : null;
            b.DataContextChanged += (_, e) => Render(e.NewValue);
            Render(row);
            return b;
        }

        protected override FrameworkElement GenerateEditingElement(DataGridCell c, object v) => GenerateElement(c, v);
    }

    public static DockPanel TypeCell(Catalog db, int id, string? caption = null)
    {
        var p = new DockPanel
        {
            VerticalAlignment = VerticalAlignment.Center
        };
        if (id > 0)
            p.Children.Add(TypeImage(id));
        var title = Label(caption ?? db.Name(id), 13, Dark);
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.ToolTip = db.Items.TryGetValue(id, out var t) ? $"{t.Name} / {t.En} · {id}" : caption;
        p.Children.Add(title);
        return p;
    }

    static readonly HttpClient icons = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 262144
    };
    static readonly SemaphoreSlim iconGate = new(3);
    static readonly Dictionary<int, BitmapSource> images = [];
    public static bool OfflineImages { get; set; }
    public static Image TypeImage(int id, int size = 26)
    {
        var image = new Image
        {
            Width = size,
            Height = size,
            Margin = new(2, 0, 6, 0),
            Stretch = Stretch.Uniform
        };
        image.Loaded += async (_, _) =>
        {
            if (OfflineImages || id < 1 || !image.IsVisible || image.Source != null || PresentationSource.FromVisual(image) == null)
                return;
            await iconGate.WaitAsync();
            try
            {
                if (!image.IsVisible)
                    return;
                if (!images.TryGetValue(id, out var data))
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"https://images.evetech.net/types/{id}/icon?size=64&tenant=tranquility");
                    req.Headers.UserAgent.ParseAdd("EveDealer-TQ-Modules/2.0 (+https://github.com/zhp8059/EveDealer-Desktop-Releases)");
                    using var r = await icons.SendAsync(req);
                    if (!r.IsSuccessStatusCode)
                        return;
                    using var stream = await r.Content.ReadAsStreamAsync();
                    data = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    data.Freeze();
                    if (images.Count >= 500)
                        images.Clear();
                    images[id] = data;
                }

                image.Source = data;
            }
            catch (Exception)
            {
                image.ToolTip = "官方图标暂不可用";
            }
            finally
            {
                iconGate.Release();
            }
        };
        return image;
    }

    public static decimal? Weighted(Day[] data, int count = 30)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var past = data.Where(x => x.Date < today && x.Date >= today.AddDays(-count)).ToArray();
        decimal v = past.Sum(x => (decimal)x.Volume);
        return v > 0 ? past.Sum(x => x.Average * x.Volume) / v : null;
    }

    public static async Task<Dictionary<int, decimal?>> Rates(Context c, IEnumerable<int> ids, Hub hub, int basis, CancellationToken t)
    {
        var result = new Dictionary<int, decimal?>();
        var keys = ids.Distinct().ToArray();
        if (basis == 3)
        {
            foreach (int k in keys)
            {
                try
                {
                    result[k] = Weighted(await c.History(k, hub.Region, t));
                }
                catch (HttpRequestException e)when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    result[k] = null;
                }
            }
        }
        else if (basis == 4)
        {
            var prices = await c.Prices(t);
            foreach (var k in keys)
                result[k] = prices.GetValueOrDefault(k)?.AveragePrice;
        }
        else
            foreach (var(id, q)in await c.Books(keys, hub, t))
                result[id] = basis switch
                {
                    0 => q.Buy,
                    1 => q.Sell,
                    _ => q.Mid
                };
        return result;
    }

    public static string[] Sources => ["最高买单", "最低卖单", "买卖中间价", "30 天成交均价", "全服参考均价"];

    public static void Toggle<T>(this DataGrid g, string title, Func<T, bool> selected, Action<T, bool> change, Func<T, bool>? enabled = null, double width = 53)
    {
        g.Cell<T>(title, width, x =>
        {
            var b = Check("", selected(x));
            b.HorizontalAlignment = HorizontalAlignment.Center;
            b.IsEnabled = enabled?.Invoke(x) ?? true;
            b.Click += (_, _) => change(x, b.IsChecked == true);
            return b;
        });
    }


    public static void FixLines(Desk d,Catalog db,TextBox input,bool fit=false)
    {
        var grid=Table();
        var replacement=Field("",385);
        var original=input.Text;
        var issues=Manifest.Parse(db,original,fit).Issues;
        if(issues.Count==0) throw new ArgumentException("没有待修复的行。");
        grid.SelectionChanged+=(_,_)=>{
            if(grid.SelectedItem is not InvalidLine bad)return;
            replacement.Text=db.Find(bad.建议) is {} item ? Rename(bad.原文,item.Name) : bad.原文.TrimEnd();
        };
        grid.Show(issues);
        grid.SelectedIndex=0;
        void Apply(bool remove)
        {
            if(grid.SelectedItem is not InvalidLine bad || input.Text!=original)throw new ArgumentException("请重新选择问题行");
            var lines=original.Replace("\r","").Split('\n').ToList();
            if(remove)lines.RemoveAt(bad.行-1);
            else
            {
                var row=Manifest.Parse(db,replacement.Text,fit);
                if(row.Issues.Count!=0 || row.Items.Count==0)throw new ArgumentException("请核对名称和正整数数量");
                lines[bad.行-1]=replacement.Text;
            }
            input.Text=string.Join("\r\n",lines);
            d.CloseSheet();
            if(Manifest.Parse(db,input.Text,fit).Issues.Count>0)FixLines(d,db,input,fit);
        }
        d.Drawer("逐行纠错",Stack(grid,Small("可改整行，确认后保留其他行。"),Bar(replacement,d.Do("替换",()=>Apply(false),true),d.Do("移除",()=>Apply(true)))));
    }

    public static string Rename(string line,string name)
    {
        int tab=line.IndexOf('\t');
        if(tab>=0)return name+line[tab..].TrimEnd('\r');
        var suffix=System.Text.RegularExpressions.Regex.Match(line.TrimEnd(),@"\s+(?:[xX×*]\s*)?[0-9,]+$");
        return name+suffix.Value;
    }

    public static Dictionary<int, long> CheckedList(Catalog db, string text, bool fit = false, int max = 500)
    {
        var rows = Manifest.Parse(db, text, fit);
        if (rows.Issues.Count > 0)
            throw new ArgumentException("请检查第 " + string.Join("、", rows.Issues.Take(8).Select(x => x.行)) + " 行");
        if (rows.Items.Count == 0 || rows.Items.Count > max)
            throw new ArgumentException($"请输入 1 至 {max} 种物品");
        return rows.Items;
    }
}
