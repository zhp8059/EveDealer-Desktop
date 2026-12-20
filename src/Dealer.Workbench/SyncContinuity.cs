namespace Dealer;

// In-process handoff for a recently completed public-market sync when the workbench window is reopened.
internal static class SyncContinuity
{
    internal static readonly TimeSpan ReuseWindow=TimeSpan.FromMinutes(2);
    static readonly object Gate=new();
    static string? lastRoute;
    static DateTimeOffset lastCompleted;

    internal static void Record(string origin,string destination,DateTimeOffset completed)
    {
        lock(Gate)
        {
            lastRoute=origin+"\u001e"+destination;
            lastCompleted=completed;
        }
    }

    internal static bool TryReuse(string origin,string destination,DateTimeOffset now,out DateTimeOffset completed)
    {
        lock(Gate)
        {
            completed=lastCompleted;
            if(lastRoute!=origin+"\u001e"+destination)return false;
            var age=now-lastCompleted;
            return age>=TimeSpan.Zero && age<ReuseWindow;
        }
    }

    internal static void Clear()
    {
        lock(Gate){lastRoute=null;lastCompleted=default;}
    }

    internal static void ResetForTests()=>Clear();
}
