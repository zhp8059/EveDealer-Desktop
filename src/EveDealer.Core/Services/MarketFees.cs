namespace EveDealer.Core.Services;

public readonly record struct MarketFees(double Sales,double Broker)
{
    public static MarketFees Npc(int accounting,int relations,double faction=0,double corporation=0)
    {
        if(accounting is <0 or >5 || relations is <0 or >5 || !double.IsFinite(faction+corporation) ||
           Math.Abs(faction)>10 || Math.Abs(corporation)>10)throw new ArgumentOutOfRangeException(nameof(accounting));
        return new(7.5*(1-.11*accounting),3-.3*relations-.03*faction-.02*corporation);
    }

    public static bool Valid(double sales,double broker)=>sales>=0 && broker>=0 && sales+broker<100;
}
