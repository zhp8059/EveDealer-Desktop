using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using EveDealer.Desktop.Services;

namespace EveDealer.Desktop.Views;

// A report owns the requests. Recycling a row releases its interest even before a fetch finishes.
internal sealed class BattleReportImages(Func<BattleReportImages.Key,CancellationToken,Task<ImageSource?>> fetch) : DispatcherObject, IDisposable
{
    internal readonly record struct Key(long Id,bool Ship);
    sealed class Request(Key key)
    {
        public readonly Key Key=key;
        public readonly HashSet<BattleThumb> Targets=[];
        public CancellationTokenSource? Stop;
        public LinkedListNode<Request>? Node;
    }
    readonly Dictionary<Key,Request> pending=[];
    readonly LinkedList<Request> waiting=[],local=[];
    readonly Dictionary<Key,ImageSource> cache=[];
    readonly Queue<Key> order=[];
    int active,reading;
    Func<long,ImageSource?>? cachedPortrait;
    Func<Key,CancellationToken,Task<ImageSource?>>? checkLocal;
    bool scheduled,disposed;
    internal int MaxConcurrent {get;init;}=2;

    internal static BattleReportImages Create(string data,bool online,
        Func<int,bool,CancellationToken,Task<ImageSource?>>? ship=null,BattleAssets.PublicImages? cache=null)
    {
        var source=cache??BattleAssets.Cache;
        var path=System.IO.Path.Combine(data,"portraits");
        async Task<ImageSource?> Fetch(Key key,bool download,CancellationToken ct)
        {
            if(!key.Ship)return await source.Get(path,key.Id,"characters",download,ct);
            return ship==null?null:await ship(checked((int)key.Id),download,ct);
        }
        return new((key,ct)=>Fetch(key,online,ct))
        {
            cachedPortrait=id=>source.CachedPortrait(path,id),
            checkLocal=online?(key,ct)=>Fetch(key,false,ct):null,
            MaxConcurrent=online?BattleAssets.PublicImages.MaxDownloads:3
        };
    }

    internal void Retry()
    {
        if(disposed)return;
        foreach(var request in pending.Values)
            if(request.Stop==null && request.Node==null)request.Node=waiting.AddLast(request);
        Schedule();
    }

    internal void Attach(Key key,BattleThumb target)
    {
        if(disposed || key.Id<=0)return;
        if(cache.TryGetValue(key,out var image))
        {
            target.Source=image;
            return;
        }
        if(!key.Ship && cachedPortrait?.Invoke(key.Id) is {} face)
        {
            target.Source=face;
            return;
        }
        if(!pending.TryGetValue(key,out var request))
        {
            pending.Add(key,request=new(key));
            // Cached portraits must not queue behind network timeouts.
            request.Node=checkLocal!=null?local.AddLast(request):waiting.AddLast(request);
        }
        request.Targets.Add(target);
        Schedule();
    }

    void Schedule()
    {
        if(scheduled || (local.Count==0 && waiting.Count==0))return;
        scheduled=true;
        Dispatcher.InvokeAsync(Pump,DispatcherPriority.Background);
    }

    internal void Detach(Key key,BattleThumb target)
    {
        if(!pending.TryGetValue(key,out var request))return;
        request.Targets.Remove(target);
        if(request.Targets.Count!=0)return;
        pending.Remove(key);
        if(request.Node is {} node)node.List?.Remove(node);
        request.Stop?.Cancel();
    }

    void Pump()
    {
        scheduled=false;
        while(!disposed && reading<3 && local.First is {} disk)
        {
            local.RemoveFirst();
            reading++;
            Start(disk.Value,true);
        }
        while(!disposed && active<MaxConcurrent && waiting.First is {} node)
        {
            waiting.RemoveFirst();
            active++;
            Start(node.Value,false);
        }
    }

    void Start(Request request,bool lookup)
    {
        request.Node=null;
        request.Stop=new();
        _=Load(request.Key,request,request.Stop,lookup);
    }

    async Task Load(Key key,Request request,CancellationTokenSource stop,bool lookup)
    {
        var token=stop.Token;
        ImageSource? image=null;
        try
        {
            var read=lookup?checkLocal!:fetch;
            image=await Task.Run(()=>read(key,token),token);
        }
        catch(OperationCanceledException){}
        catch(Exception e) when(e is not OutOfMemoryException and not AccessViolationException)
        {
            System.Diagnostics.Debug.WriteLine($"BR 图像加载失败 · {e.GetType().Name}");
        }
        finally
        {
            if(lookup)reading--;else active--;
            request.Stop=null;
            stop.Dispose();
        }
        // Keep failed visible targets retryable. Never cache a null result.
        bool current=!disposed && !token.IsCancellationRequested && pending.GetValueOrDefault(key)==request;
        if(current && lookup && image==null)request.Node=waiting.AddLast(request);
        if(current && image!=null)
        {
            pending.Remove(key);
            if(cache.Count>=128)cache.Remove(order.Dequeue());
            cache[key]=image;
            order.Enqueue(key);
            foreach(var target in request.Targets)target.Source=image;
        }
        Pump();
    }

    public void Dispose()
    {
        disposed=true;
        foreach(var request in pending.Values)request.Stop?.Cancel();
        pending.Clear();waiting.Clear();local.Clear();cache.Clear();order.Clear();
    }
}

internal sealed class BattleThumb : Image
{
    internal static readonly DependencyProperty CatalogProperty=DependencyProperty.RegisterAttached("Catalog",
        typeof(BattleReportImages),typeof(BattleThumb),new FrameworkPropertyMetadata(null,FrameworkPropertyMetadataOptions.Inherits,Changed));
    public static readonly DependencyProperty IdProperty=DependencyProperty.Register(nameof(Id),typeof(long),typeof(BattleThumb),new PropertyMetadata(0L,Changed));
    public static readonly DependencyProperty ShipProperty=DependencyProperty.Register(nameof(Ship),typeof(bool),typeof(BattleThumb),new PropertyMetadata(false,Changed));
    public static readonly DependencyProperty PreviewProperty=DependencyProperty.Register(nameof(Preview),typeof(ImageSource),typeof(BattleThumb),new PropertyMetadata(null,Changed));
    public long Id {get=>(long)GetValue(IdProperty);set=>SetValue(IdProperty,value);}
    public bool Ship {get=>(bool)GetValue(ShipProperty);set=>SetValue(ShipProperty,value);}
    public ImageSource? Preview {get=>(ImageSource?)GetValue(PreviewProperty);set=>SetValue(PreviewProperty,value);}
    static readonly DrawingImage PilotStub=Stub("M12 1 A5 5 0 1 0 12.01 1 Z M2 23 Q2 13 12 13 Q22 13 22 23 Z");
    static readonly DrawingImage ShipStub=Stub("M12 1 L22 22 L12 16 L2 22 Z");
    BattleReportImages? current;
    BattleReportImages.Key key;
    bool mounted;
    ScrollViewer? viewport;
    bool inView;

    public BattleThumb()
    {
        Visibility=Visibility.Collapsed;
        Loaded+=(_,_)=>{
            if(mounted)return;
            mounted=true;
            for(DependencyObject? parent=VisualTreeHelper.GetParent(this);parent!=null;parent=VisualTreeHelper.GetParent(parent))
                if(parent is ScrollViewer viewer){viewport=viewer;viewer.ScrollChanged+=Scrolled;break;}
            Refresh();
        };
        IsVisibleChanged+=(_,_)=>{if(mounted)Refresh();};
        Unloaded+=(_,_)=>{
            mounted=false;
            if(viewport!=null)viewport.ScrollChanged-=Scrolled;
            viewport=null;
            Release();
            Source=null;
        };
    }

    bool VisibleInPanel()
    {
        if(!mounted)return false;
        if(PresentationSource.FromVisual(this)==null)return true;
        if(!IsVisible)return false;
        if(viewport==null || !viewport.IsAncestorOf(this))return true;
        var bounds=TransformToAncestor(viewport).TransformBounds(new Rect(RenderSize));
        return bounds.IntersectsWith(new Rect(viewport.RenderSize));
    }

    void Scrolled(object sender,ScrollChangedEventArgs e)
    {
        if(VisibleInPanel()!=inView)Refresh();
    }
    static DrawingImage Stub(string geometry)
    {
        var image=new DrawingImage(new GeometryDrawing(Brushes.SlateGray,null,Geometry.Parse(geometry)));
        image.Freeze();
        return image;
    }
    static void Changed(DependencyObject obj,DependencyPropertyChangedEventArgs e)
    {
        if(obj is BattleThumb thumb)thumb.Refresh();
    }

    void Release()
    {
        current?.Detach(key,this);
        current=null;
    }

    void Refresh()
    {
        Release();
        Visibility=Id>0 || Preview!=null ? Visibility.Visible : Visibility.Collapsed;
        Source=Preview??(Id>0?Ship?ShipStub:PilotStub:null);
        inView=VisibleInPanel();
        if(!inView || Id<=0 || Preview!=null)return;
        current=(BattleReportImages?)GetValue(CatalogProperty);
        key=new(Id,Ship);
        current?.Attach(key,this);
    }
}
