using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using EveDealer.Core.Services;

namespace Dealer;

// The catalogue belongs to the current atlas or route graph, never to a static window.
internal sealed class SystemCatalog
{
    internal static string Label(string name,string region)=>string.IsNullOrWhiteSpace(region)?name:$"{name} · {region}";

    internal sealed record Entry(LogisticsRouteSystem Star,string Name,string Id,string Compact,string Value)
    {
        public string Caption=>Name.Equals(Star.English,StringComparison.OrdinalIgnoreCase)||Star.English.Length==0
            ? Label(Name,Star.Region) : $"{Label(Name,Star.Region)}   {Star.English}";
    }
    readonly Entry[] stars;
    internal Entry[] FirstPage()=>stars.Take(8).ToArray();

    internal SystemCatalog(IEnumerable<LogisticsRouteSystem> systems)
    {
        var source=systems.DistinctBy(s=>s.SystemId).ToArray();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicates=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var s in source)
            foreach(var name in new[]{s.Name,s.English}.Distinct(StringComparer.OrdinalIgnoreCase))
                if(!string.IsNullOrWhiteSpace(name) && !names.Add(name))duplicates.Add(name);
        stars=source.Select(s=>
        {
            var id=s.SystemId.ToString(CultureInfo.InvariantCulture);
            var name=string.IsNullOrWhiteSpace(s.Name)?s.English:s.Name;
            if(string.IsNullOrWhiteSpace(name))name=id;
            return new Entry(s,name,id,Compact(s.English),duplicates.Contains(name)?id:name);
        }).ToArray();
    }

    static string Compact(string text)=>text.Replace("-","").Replace(" ","");
    internal Entry[] Find(string query,CancellationToken ct=default)
    {
        const StringComparison cmp=StringComparison.OrdinalIgnoreCase;
        query=query.Trim();
        if(query.Length==0)return [];
        var compact=Compact(query);
        int Rank(Entry e)
        {
            if(e.Id==query || e.Name.Equals(query,cmp)||e.Star.English.Equals(query,cmp))return 0;
            if(e.Name.StartsWith(query,cmp)||e.Star.English.StartsWith(query,cmp)||e.Id.StartsWith(query,cmp))return 1;
            if(compact.Length>0 && e.Compact.StartsWith(compact,cmp))return 2;
            return e.Name.Contains(query,cmp)||e.Star.English.Contains(query,cmp)?3:4;
        }
        var matches=new List<(Entry Item,int Rank)>();
        foreach(var entry in stars)
        {
            ct.ThrowIfCancellationRequested();
            int rank=Rank(entry);
            if(rank<4)matches.Add((entry,rank));
        }
        return matches.OrderBy(x=>x.Rank).ThenBy(x=>x.Item.Star.English,StringComparer.OrdinalIgnoreCase)
            .ThenBy(x=>x.Item.Star.SystemId).Take(8).Select(x=>x.Item).ToArray();
    }
}

internal sealed class SystemSuggestions
{
    internal const string Separators=",，、;；\r\n";
    internal readonly record struct Token(int Start,int Length,string Query);
    internal static Token Current(string text,int caret,bool multiple)
    {
        int start=0,end=text.Length;
        if(multiple)
        {
            start=end=Math.Clamp(caret,0,text.Length);
            while(start>0 && !Separators.Contains(text[start-1]))start--;
            while(end<text.Length && !Separators.Contains(text[end]))end++;
        }
        while(start<end && char.IsWhiteSpace(text[start]))start++;
        while(end>start && char.IsWhiteSpace(text[end-1]))end--;
        return new(start,end-start,text[start..end]);
    }

    readonly TextBox input;
    internal record Candidate(string Caption,string Detail,string Value,int? TypeId=null);
    internal int? SelectedTypeId { get; private set; }
    readonly Func<Task<SystemCatalog>>? source;
    readonly Func<string,Candidate[]>? items;
    readonly bool multiple;
    readonly Action? accepted;
    readonly Func<bool>? enabled;
    readonly ListBox list=new(){Focusable=false,MaxHeight=276,MinWidth=255,BorderThickness=new(1)};
    readonly Popup popup;
    CancellationTokenSource? request;
    Window? owner;
    bool applying,composing;
    readonly bool mixed,includeRegion;
    Token token;

    internal static void Attach(TextBox input,Func<Task<SystemCatalog>> source,bool multiple=false,Action? accepted=null,Func<bool>? enabled=null,bool mixed=false,bool includeRegion=false)
        =>_=new SystemSuggestions(input,source,multiple,accepted,enabled,mixed,includeRegion);

    internal static void Route(TextBox from,TextBox to,TextBox avoid,IEnumerable<LogisticsRouteSystem> systems)
    {
        var catalog=new Lazy<Task<SystemCatalog>>(()=>Task.Run(()=>new SystemCatalog(systems)));
        Attach(from,()=>catalog.Value);
        Attach(to,()=>catalog.Value);
        Attach(avoid,()=>catalog.Value,true);
    }

    internal static void Attach(UIElement host,ComboBox combo,Func<Task<SystemCatalog>> source)
    {
        SystemSuggestions? current=null;
        combo.Loaded+=(_,_)=>{
            combo.ApplyTemplate();
            if(combo.Template?.FindName("PART_EditableTextBox",combo) is TextBox box && current?.input!=box)
                current=new SystemSuggestions(box,source,false,null,()=>!combo.IsDropDownOpen);
        };
        // The editable combo consumes arrow keys before its inner text box gets them.
        host.PreviewKeyDown+=(_,e)=>{
            if(combo.IsKeyboardFocusWithin && !combo.IsDropDownOpen)current?.KeyDown(combo,e);
        };
        combo.DropDownOpened+=(_,_)=>current?.Close();
    }

    internal SystemSuggestions(TextBox input,Func<Task<SystemCatalog>>? source,bool multiple,Action? accepted,Func<bool>? enabled,bool mixed=false,bool includeRegion=false,Func<string,Candidate[]>? items=null,string? listName=null)
    {
        this.input=input;
        this.source=source;
        this.items=items;
        this.multiple=multiple;
        this.accepted=accepted;
        this.enabled=enabled;
        this.mixed=mixed;
        this.includeRegion=includeRegion;
        popup=new Popup{PlacementTarget=input,Placement=PlacementMode.Bottom,VerticalOffset=2,
            Child=list,StaysOpen=true,Focusable=false,AllowsTransparency=true};
        if(input.TryFindResource("PanelBgBrush")!=null)
        {
            list.SetResourceReference(Control.BackgroundProperty,"PanelBgBrush");
            list.SetResourceReference(Control.ForegroundProperty,"TextPrimaryBrush");
            list.SetResourceReference(Control.BorderBrushProperty,"BorderBrushMain");
        }
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        System.Windows.Automation.AutomationProperties.SetName(list,listName??(items==null?"星系候选":source==null?"物品候选":"物品和星系候选"));
        if(includeRegion)input.AddHandler(ButtonBase.ClickEvent,new RoutedEventHandler((_,e)=>
        {
            e.Handled=true;
            if(popup.IsOpen){Close();return;}
            input.Focus();
            Schedule(browse:true);
        }));
        input.TextChanged+=(_,_)=>{
            if(!applying)SelectedTypeId=null;
            Schedule();
        };
        input.SelectionChanged+=(_,_)=>{
            if(multiple && popup.IsOpen && Current(input.Text,input.CaretIndex,true)!=token)Schedule();
        };
        TextCompositionManager.AddPreviewTextInputStartHandler(input,(_,_)=>{composing=true;Close();});
        TextCompositionManager.AddPreviewTextInputHandler(input,(_,_)=>composing=false);
        input.PreviewKeyDown+=KeyDown;
        input.LostKeyboardFocus+=(_,_)=>{composing=false;Close();};
        input.IsVisibleChanged+=(_,_)=>{if(!input.IsVisible)Close();};
        input.Unloaded+=(_,_)=>Close();
        list.PreviewMouseLeftButtonDown+=(_,e)=>{
            if(ItemsControl.ContainerFromElement(list,e.OriginalSource as DependencyObject) is ListBoxItem row)
            {
                e.Handled=true;
                Choose(row);
            }
        };
    }

    void Deactivate(object? sender,EventArgs args)=>Close();
    internal void Close()
    {
        request?.Cancel();
        request=null;
        popup.IsOpen=false;
        list.Items.Clear();
        if(owner!=null){owner.Deactivated-=Deactivate;owner.LocationChanged-=Deactivate;owner=null;}
    }
    async void Schedule(bool browse=false)
    {
        if(applying)return;
        Close();
        if(composing || !input.IsKeyboardFocusWithin || !input.IsVisible || enabled?.Invoke()==false)return;
        using var work=new CancellationTokenSource();
        request=work;
        try
        {
            // TextChanged may run before WPF updates the caret after a paste or IME commit.
            if(!browse)await Task.Delay(115,work.Token);
            var part=Current(input.Text,input.CaretIndex,multiple);
            var query=includeRegion?part.Query.Split('·',2)[0].Trim():part.Query;
            if(query.Length==0 && !browse)return;
            var rows=await Find(query,work.Token);
            if(work.IsCancellationRequested || enabled?.Invoke()==false || !input.IsKeyboardFocusWithin || !input.IsVisible ||
                Current(input.Text,input.CaretIndex,multiple)!=part || rows.Length==0)return;
            Show(part,rows);
        }
        catch(OperationCanceledException) when(work.IsCancellationRequested){}
        catch(Exception e) when(e is not OutOfMemoryException and not AccessViolationException)
        {
            if(!work.IsCancellationRequested)Close();
            System.Diagnostics.Debug.WriteLine($"本地联想不可用 {e.GetType().Name}");
        }
        finally{if(request==work)request=null;}
    }

    Candidate[] Candidates(SystemCatalog.Entry[] rows)=>rows.Select(star=>new Candidate(star.Caption,
        $"{star.Id}   ·   安等 {star.Star.Security?.ToString("0.0",CultureInfo.InvariantCulture)??"—"}",
        includeRegion?SystemCatalog.Label(star.Value,star.Star.Region):star.Value)).ToArray();

    internal async Task<Candidate[]> Find(string query,CancellationToken ct)
    {
        var rows=items==null ? Array.Empty<Candidate>() : await Task.Run(()=>items(query),ct);
        if(source==null)return rows;
        try
        {
            var catalogue=await source().WaitAsync(ct);
            var systems=Candidates(query.Length==0?catalogue.FirstPage():await Task.Run(()=>catalogue.Find(query,ct),ct));
            return rows.Length==0 ? systems : [..rows,..systems];
        }
        catch(Exception e) when(rows.Length>0 && e is not OperationCanceledException and not OutOfMemoryException and not AccessViolationException)
        {
            System.Diagnostics.Debug.WriteLine($"星系联想不可用 {e.GetType().Name}");
            return rows;
        }
    }

    internal void Show(Token part,SystemCatalog.Entry[] rows)=>Show(part,Candidates(rows));

    internal void Show(Token part,Candidate[] rows)
    {
        token=part;
        list.Width=Math.Clamp(input.ActualWidth,360,460);
        foreach(var star in rows)
        {
            var detail=star.Detail;
            var label=new DockPanel();
            var id=new TextBlock{Text=detail,FontSize=11,VerticalAlignment=VerticalAlignment.Center,Opacity=.85,Margin=new(8,0,0,0)};
            DockPanel.SetDock(id,Dock.Right);
            label.Children.Add(id);
            label.Children.Add(new TextBlock{Text=star.Caption,TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center});
            var row=new ListBoxItem{Content=label,Tag=star,Focusable=false,HorizontalContentAlignment=HorizontalAlignment.Stretch,
                Padding=new(6,5,6,5),ToolTip=$"{star.Caption}  ·  {detail}"};
            System.Windows.Automation.AutomationProperties.SetName(row,$"{star.Caption} {detail}");
            list.Items.Add(row);
        }
        list.SelectedIndex=mixed?-1:0;
        owner=Window.GetWindow(input);
        if(owner!=null){owner.Deactivated+=Deactivate;owner.LocationChanged+=Deactivate;}
        popup.IsOpen=true;
        if(list.SelectedItem!=null)list.ScrollIntoView(list.SelectedItem);
    }

    internal bool Handle(Key key)
    {
        if(key==Key.Escape && (popup.IsOpen||request!=null)){Close();return true;}
        if(composing)return false;
        if(key==Key.Enter && (!popup.IsOpen || list.SelectedIndex<0)){Close();return false;}
        if(!popup.IsOpen)return false;
        if(key is Key.Down or Key.Up)
        {
            list.SelectedIndex=list.SelectedIndex<0?(key==Key.Up?list.Items.Count-1:0):
                (list.SelectedIndex+(key==Key.Up?-1:1)+list.Items.Count)%list.Items.Count;
            list.ScrollIntoView(list.SelectedItem);
            return true;
        }
        if(key==Key.Tab && list.SelectedIndex<0)list.SelectedIndex=0;
        if(key is Key.Enter or Key.Tab && list.SelectedItem is ListBoxItem row)
        {
            Choose(row);
            return true;
        }
        return false;
    }
    void KeyDown(object sender,KeyEventArgs e)
    {
        if(Keyboard.Modifiers==ModifierKeys.None && Handle(e.Key))e.Handled=true;
    }
    void Choose(ListBoxItem row)
    {
        if(row.Tag is not Candidate star)return;
        Close();
        if(Current(input.Text,input.CaretIndex,multiple)!=token || enabled?.Invoke()==false)return;
        applying=true;
        try
        {
            input.Select(token.Start,token.Length);
            var value=star.Value;
            input.SelectedText=value;
            SelectedTypeId=star.TypeId;
            input.Select(token.Start+value.Length,0);
        }
        finally{applying=false;}
        accepted?.Invoke();
    }
}
