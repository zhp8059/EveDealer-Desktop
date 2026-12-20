using System.Diagnostics;

namespace EveDealer.Core.Services;

public sealed class MarketWriterBusyException : IOException
{
    public MarketWriterBusyException(string message,Exception? inner=null):base(message,inner){}
}

public sealed class MarketWriterLease : IDisposable
{
    public const string DefaultFileName="EveDealer-public-market-writer.lock";
    public static string DefaultPath=>Path.Combine(Path.GetTempPath(),DefaultFileName);
    readonly FileStream _stream;
    bool _disposed;

    MarketWriterLease(FileStream stream){_stream=stream;}

    public static MarketWriterLease Acquire(TimeSpan? wait=null,string? path=null)
    {
        string full=Path.GetFullPath(path??DefaultPath);
        var timeout=wait??TimeSpan.FromSeconds(5);
        if(timeout<TimeSpan.Zero)throw new ArgumentOutOfRangeException(nameof(wait));
        var sw=Stopwatch.StartNew();
        while(true)
        {
            try
            {
                string? directory=Path.GetDirectoryName(full);
                if(!string.IsNullOrEmpty(directory))Directory.CreateDirectory(directory);
                var stream=new FileStream(full,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,4096,FileOptions.None);
                try
                {
                    stream.SetLength(0);
                    using(var writer=new StreamWriter(stream,System.Text.Encoding.UTF8,1024,leaveOpen:true))
                    {
                        writer.WriteLine($"pid={Environment.ProcessId}");
                        writer.WriteLine($"utc={DateTimeOffset.UtcNow:O}");
                        writer.Flush();
                    }
                    stream.Flush(flushToDisk:false);
                    return new MarketWriterLease(stream);
                }
                catch{stream.Dispose();throw;}
            }
            catch(IOException) when(sw.Elapsed<timeout)
            {
                Thread.Sleep(40);
            }
            catch(IOException ex)
            {
                throw new MarketWriterBusyException("另一个 EVE Dealer 实例正在同步或导入公开行情，请等待其完成后再重试。",ex);
            }
            catch(UnauthorizedAccessException ex)
            {
                throw new IOException($"无法取得公开行情写入租约：{full}。请检查本机临时目录权限。",ex);
            }
        }
    }

    public void Dispose()
    {
        if(_disposed)return;
        _disposed=true;
        _stream.Dispose();
    }
}
