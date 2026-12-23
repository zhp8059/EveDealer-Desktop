namespace EveDealer.Core.Services;

// Equal requests share one result. Overlapping but unequal snapshots wait for earlier writers.
internal sealed class SharedRefresh<TKey,TResult>(Func<TKey,TKey,bool>? overlaps=null) where TKey:notnull
{
    private readonly Dictionary<TKey,(Task<TResult> Task,CancellationToken Owner)> active=[];

    public async Task<TResult> RunAsync(TKey key,Func<Task<TResult>> run,CancellationToken ct)
    {
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            TaskCompletionSource<TResult>? source=null;
            Task? previous=null;
            (Task<TResult> Task,CancellationToken Owner) work;
            lock(active)
            {
                if(!active.TryGetValue(key,out work))
                {
                    if(overlaps!=null && active.Count>0)
                        previous=Task.WhenAll(active.Where(p=>overlaps(key,p.Key)).Select(p=>p.Value.Task));
                    source=new(TaskCreationOptions.RunContinuationsAsynchronously);
                    active.Add(key,work=(source.Task,ct));
                }
            }
            if(source==null)
            {
                try { return await work.Task.WaitAsync(ct).ConfigureAwait(false); }
                catch(OperationCanceledException) when(!ct.IsCancellationRequested && work.Owner.IsCancellationRequested)
                {
                    // A cancelled owner must not cancel an independent caller.
                    continue;
                }
            }
            try
            {
                if(previous!=null)
                {
                    try { await previous.WaitAsync(ct).ConfigureAwait(false); }
                    catch(Exception) when(!ct.IsCancellationRequested) { /* Only ordering depends on the earlier request. */ }
                }
                ct.ThrowIfCancellationRequested();
                var result=await run().ConfigureAwait(false);
                lock(active)active.Remove(key);
                source.SetResult(result);
            }
            catch(Exception ex)
            {
                lock(active)active.Remove(key);
                if(ex is OperationCanceledException && ct.IsCancellationRequested)source.SetCanceled(ct);
                else source.SetException(ex);
            }
            return await source.Task.ConfigureAwait(false);
        }
    }
}
