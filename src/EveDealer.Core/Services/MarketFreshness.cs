namespace EveDealer.Core.Services;

public enum QuoteState { Unknown, Current, Reference, Expired }

public static class MarketFreshness
{
    public static int CurrentSeconds(int region)=>region==10000002 ? 600 : 1800;

    public static QuoteState Hub(int region,long stamp,long now) =>
        Classify(stamp,now,CurrentSeconds(region),region==10000002 ? 3600 : 10800);

    public const int DailySeconds=86400;
    public static QuoteState Daily(long stamp,long now)=>Classify(stamp,now,DailySeconds,259200);

    private static QuoteState Classify(long stamp,long now,int normal,int limit)
    {
        if(stamp<=0 || stamp>now)return QuoteState.Unknown;
        var age=now-stamp;
        return age<=normal ? QuoteState.Current : age<=limit ? QuoteState.Reference : QuoteState.Expired;
    }

    public static bool HistoryCurrent(long fetched,long expires,long now)=>
        fetched>0 && fetched<=now && now<expires;

    public static bool CanReuseHistory(long fetched,long expires,DateTimeOffset now)=>
        now.ToUnixTimeSeconds()<expires && Daily(fetched,now.ToUnixTimeSeconds())==QuoteState.Current &&
        DateTimeOffset.FromUnixTimeSeconds(fetched).UtcDateTime.Date==now.UtcDateTime.Date;

    public static string Label(QuoteState state,long stamp)
    {
        if(state==QuoteState.Unknown)return "时间未知";
        var label=state==QuoteState.Current ? "有效" : state==QuoteState.Reference ? "已过期·仅参考" : "过期·仅追溯";
        return $"{label} {DateTimeOffset.FromUnixTimeSeconds(stamp):MM-dd HH:mm} UTC";
    }
}
