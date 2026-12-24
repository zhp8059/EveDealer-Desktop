using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace EveDealer.Desktop.Views;

// A report owns the requests. Recycling a row releases its interest even before a fetch finishes.
internal sealed class BattleReportImages(Func<BattleReportImages.Key,CancellationToken,Task<ImageSource?>> fetch) : DispatcherObject, IDisposable
{
    internal readonly record struct Key(long Id,bool Ship);
    sealed class Request
    {
        public readonly HashSet<BattleThumb> Targets=[];
        public CancellationTokenSource? Stop;
    }
    readonly Dictionary<Key,Request> pending=[];
    readonly Dictionary<Key,ImageSource?> cache=[];
    readonly Queue<Key> order=[];
    int active;
    bool scheduled,disposed;

    internal void Attach(Key key,BattleThumb target)
    {
        if(disposed || key.Id<=0)return;
        if(cache.TryGetValue(key,out var image))
        {
            if(image!=null)target.Source=image;
            return;
        }
        if(!pending.TryGetValue(key,out var request))pending.Add(key,request=new());
        request.Targets.Add(target);
        if(scheduled || active>=2)return;
        scheduled=true;
        Dispatcher.InvokeAsync(Pump,DispatcherPriority.Background);
    }

    internal void Detach(Key key,BattleThumb target)
    {
        if(!pending.TryGetValue(key,out var request))return;
        request.Targets.Remove(target);
        if(request.Targets.Count!=0)return;
        pending.Remove(key);
        request.Stop?.Cancel();
    }

    void Pump()
    {
        scheduled=false;
        while(!disposed && active<2)
        {
            var (key,request)=pending.FirstOrDefault(p=>p.Value.Stop==null);
            if(request==null)return;
            request.Stop=new();
            active++;
            _=Load(key,request,request.Stop);
        }
    }

    async Task Load(Key key,Request request,CancellationTokenSource stop)
    {
        var token=stop.Token;
        ImageSource? image=null;
        try {image=await Task.Run(()=>fetch(key,token),token);}
        catch(OperationCanceledException){}
        catch(Exception e) when(e is not OutOfMemoryException and not AccessViolationException)
        {
            System.Diagnostics.Debug.WriteLine($"BR 图像加载失败 · {e.GetType().Name}");
        }
        finally
        {
            active--;
            stop.Dispose();
        }
        if(!disposed && !token.IsCancellationRequested)
        {
            pending.Remove(key);
            if(cache.Count>=128)cache.Remove(order.Dequeue());
            cache[key]=image;
            order.Enqueue(key);
            if(image!=null)foreach(var target in request.Targets)target.Source=image;
        }
        Pump();
    }

    public void Dispose()
    {
        disposed=true;
        foreach(var request in pending.Values)request.Stop?.Cancel();
        pending.Clear();cache.Clear();order.Clear();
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

    public BattleThumb()
    {
        Visibility=Visibility.Collapsed;
        Loaded+=(_,_)=>{mounted=true;Refresh();};
        Unloaded+=(_,_)=>{mounted=false;Release();};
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
        if(!mounted || Id<=0 || Preview!=null)return;
        current=(BattleReportImages?)GetValue(CatalogProperty);
        key=new(Id,Ship);
        current?.Attach(key,this);
    }
}
