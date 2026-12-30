using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Desktop.Services;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace EveDealer.Desktop.Views;

internal sealed class Procurement
{
    internal sealed record Quote(double? First,double? Filled,double? Budget,string Issue,long? Stamp=null)
    {
        public static Quote For(long needed,int hub,long stamp,long now,IReadOnlyList<OrderLevel> asks)
        {
            if(needed==0)return new(0,0,0,"");
            if(stamp<=0 && asks.Count==0)return new(null,null,null,"缺卖盘 · 时间未知");
            var state=MarketFreshness.Hub(hub,stamp,now);
            if(state!=QuoteState.Current)return new(null,null,null,MarketFreshness.Label(state,stamp));
            try
            {
                var depth=AppraisalService.MatchDepth(asks,needed);
                var issue=depth.Best==null?"缺卖盘":depth.Filled.HasValue?""
                    :$"可购 {depth.Covered:N0} 件共 {depth.Amount:N2}，缺 {needed-depth.Covered:N0}";
                return new(depth.Estimate,depth.Filled,depth.Budget,issue,stamp);
            }
            catch(OverflowException){return new(null,null,null,"金额溢出");}
        }
    }

    internal sealed record Line(int Id,string Name,long Need,long Held,long Buy,double? Unit,string Source,Quote Selected,
        double? Jita,double? Amarr,string Issue)
    {
        public double? Reference=>Buy==0?0:Unit*Buy;
    }

    public readonly List<Line> Lines=[];
    public string Summary {get;}
    public string QuoteSummary {get;}
    public IEnumerable<string> Multibuy()=>Lines.Where(x=>x.Buy>0).Select(x=>$"{x.Name} {x.Buy}");

    public Procurement(DesktopServices app,long? pilot,int region,IReadOnlyDictionary<int,long> needs,
        IReadOnlyDictionary<int,long> stock,IReadOnlyDictionary<int,long> products,double? jobs,double freight,double seconds,
        bool compare=false,long? at=null)
    {
        if(!double.IsFinite(freight) || freight<0)throw new ArgumentOutOfRangeException(nameof(freight));
        var fees=SettingsView.Calculation(app,pilot);
        var ids=needs.Keys.Union(products.Keys).ToArray();
        var hubs=compare?new[]{region,10000002,10000043}.Distinct().ToArray():[region];
        var now=at??DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var books=new Dictionary<(int,int),(long Stamp,List<OrderLevel> Asks)>();
        var bids=new Dictionary<int,List<OrderLevel>>();
        var info=new Dictionary<int,(string Name,double Avg,double Adj,double Manual,double Bid)>();
        // All levels and their per-item sync stamps come from the same SQLite snapshot.
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=app.Db.DbPath,Mode=SqliteOpenMode.ReadOnly}.ToString());
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT i.value,coalesce(nullif(t.name_zh,''),nullif(t.name_en,''),'Type #'||i.value),
                   m.average_price,m.adjusted_price,c.price,
                   (SELECT max(price) FROM hub_orders WHERE region_id=$r AND type_id=i.value AND is_buy=1)
            FROM json_each($ids) i LEFT JOIN sde_types t ON t.type_id=i.value
            LEFT JOIN market_prices m ON m.type_id=i.value AND m.updated_at>0 AND m.updated_at BETWEEN $minimum AND $now
            LEFT JOIN custom_prices c ON c.type_id=i.value;
            SELECT h.value,i.value,coalesce(f.stamp,s.stamp,0),o.price,o.qty,o.min_volume
            FROM json_each($hubs) h CROSS JOIN json_each($ids) i
            LEFT JOIN hub_item_sync f ON f.region_id=h.value AND f.type_id=i.value
            LEFT JOIN hub_sync s ON s.region_id=h.value
            LEFT JOIN hub_orders o ON o.region_id=h.value AND o.type_id=i.value AND o.is_buy=0
            ORDER BY o.price,o.min_volume,o.order_id;
            """;
        bool instant=fees.OutputPrice==IndustryEngine.Pricing.Buy;
        if(instant)
        {
            cmd.CommandText+="""
            SELECT type_id,price,qty,min_volume FROM hub_orders
            WHERE region_id=$r AND is_buy=1 AND type_id IN (SELECT value FROM json_each($sell))
            ORDER BY type_id,price DESC,min_volume,order_id;
            """;
            cmd.Parameters.AddWithValue("$sell",JsonSerializer.Serialize(products.Keys));
        }
        cmd.Parameters.AddWithValue("$ids",JsonSerializer.Serialize(ids));
        cmd.Parameters.AddWithValue("$hubs",JsonSerializer.Serialize(hubs));
        cmd.Parameters.AddWithValue("$r",region);
        cmd.Parameters.AddWithValue("$now",now);
        cmd.Parameters.AddWithValue("$minimum",now-MarketFreshness.DailySeconds);
        using var tx=db.BeginTransaction(deferred:true);
        cmd.Transaction=tx;
        using var r=cmd.ExecuteReader();
        double Value(int i)=>r.IsDBNull(i)?0:r.GetDouble(i);
        while(r.Read())info[r.GetInt32(0)]=(r.GetString(1),Value(2),Value(3),Value(4),Value(5));
        r.NextResult();
        while(r.Read())
        {
            var key=(r.GetInt32(0),r.GetInt32(1));
            if(!books.TryGetValue(key,out var book))books[key]=book=(r.GetInt64(2),[]);
            if(!r.IsDBNull(3))book.Asks.Add(new(r.GetDouble(3),r.GetInt64(4),r.GetInt64(5)));
        }
        if(instant && r.NextResult())
        while(r.Read())
        {
            var id=r.GetInt32(0);
            if(!bids.TryGetValue(id,out var book))bids[id]=book=[];
            book.Add(new(r.GetDouble(1),r.GetInt64(2),r.GetInt64(3)));
        }
        (double? Price,string Source) Price(int id,bool output)
        {
            var meta=info[id];
            var book=books[(region,id)];
            bool fresh=MarketFreshness.Hub(region,book.Stamp,now)==QuoteState.Current;
            double ask=fresh?book.Asks.FirstOrDefault()?.Price??0:0,bid=fresh?meta.Bid:0;
            var mode=output?fees.OutputPrice:fees.InputPrice;
            var (value,source)=meta.Manual>0?(meta.Manual,"手工价"):mode switch
            {
                IndustryEngine.Pricing.Buy=>(bid,"枢纽买一"),
                IndustryEngine.Pricing.Sell=>(ask,"枢纽卖一"),
                IndustryEngine.Pricing.Average=>(meta.Avg,"全服均价"),
                IndustryEngine.Pricing.Adjusted=>(meta.Adj,"官方估值"),
                IndustryEngine.Pricing.Custom=>(0d,"手工价"),
                _=>ask>0?(ask,"枢纽卖一"):meta.Avg>0?(meta.Avg,"全服均价"):(meta.Adj,"官方估值")
            };
            if(!output && mode==IndustryEngine.Pricing.Buy){value*=1+fees.BrokerFeePercent/100;source+="含挂单费";}
            return value>0 && double.IsFinite(value)?(value,source):(null,source+"缺有效价");
        }
        double? heldValue=0,first=0,filled=0,budget=0,reference=0,sales=0,jita=0,amarr=0;
        foreach(var (id,need) in needs.OrderByDescending(k=>k.Value))
        {
            long held=Math.Clamp(stock.GetValueOrDefault(id),0,need),buy=need-held;
            var (unit,source)=Price(id,false);
            if(held>0)heldValue+=held*unit;
            Quote Read(int hub)
            {
                var (stamp,asks)=books[(hub,id)];
                return Quote.For(buy,hub,stamp,now,asks);
            }
            var selected=Read(region);
            var j=compare && region!=10000002?Read(10000002):selected;
            var a=compare && region!=10000043?Read(10000043):selected;
            jita+=j.Filled;
            amarr+=a.Filled;
            first+=selected.First;
            filled+=selected.Filled;
            budget+=selected.Budget;
            var issues=new List<string>();
            if(selected.Issue!="")issues.Add("本站"+selected.Issue);
            if(compare && region!=10000002 && j.Issue!="")issues.Add("吉他"+j.Issue);
            if(compare && region!=10000043 && a.Issue!="")issues.Add("艾玛"+a.Issue);
            if(held>0 && !unit.HasValue)issues.Add("库存价值未知");
            var line=new Line(id,info[id].Name,need,held,buy,unit,source,selected,j.Filled,a.Filled,string.Join(" · ",issues));
            Lines.Add(line);
            reference+=line.Reference;
        }
        var risks=Lines.Where(x=>x.Selected.Issue!="").Select(x=>x.Name+" "+x.Selected.Issue).Take(3).ToList();
        foreach(var (id,qty) in products)
        {
            if(instant && info[id].Manual<=0)
            {
                var stamp=books[(region,id)].Stamp;
                var state=MarketFreshness.Hub(region,stamp,now);
                if(state!=QuoteState.Current)
                {
                    risks.Add($"{info[id].Name} 买盘{MarketFreshness.Label(state,stamp)}");
                    sales=null;
                    continue;
                }
                try
                {
                    var depth=AppraisalService.MatchDepth(bids.GetValueOrDefault(id)??[],qty);
                    if(depth.Filled==null)risks.Add($"{info[id].Name} 买盘不足，覆盖 {depth.Covered:N0}/{qty:N0}");
                    sales+=depth.Filled;
                }
                catch(OverflowException){sales=null;risks.Add("成品成交金额溢出");}
                continue;
            }
            var (value,source)=Price(id,true);
            if(fees.OutputPrice==IndustryEngine.Pricing.Auto && source is "全服均价" or "官方估值")value=null;
            sales+=value*qty;
        }
        var rate=(fees.SalesTaxPercent+(instant?0:fees.BrokerFeePercent))/100;
        var net=sales*(1-rate);
        var cash=budget+jobs+freight;
        var full=cash+heldValue;
        var profit=net-full;
        static bool Valid(double? value)=>value.HasValue && double.IsFinite(value.Value);
        static string Money(double? amount)=>Valid(amount)?amount!.Value.ToString("N2"):"—";
        var name=AppConfig.Hubs[region].ShortName;
        var stampMin=Lines.Min(x=>x.Selected.Stamp);
        Summary=$"{name} · 卖一估算 {Money(first)}　逐档采购 {Money(filled)}　整单预算 {Money(budget)} ISK";
        if(stampMin.HasValue)Summary+=$" · 最早 {DateTimeOffset.FromUnixTimeSeconds(stampMin.Value):MM-dd HH:mm} UTC";
        if(compare)Summary+=$"　分站逐档 吉他 {Money(jita)} / 艾玛 {Money(amarr)}";
        QuoteSummary=Summary;
        if(products.Count==0)return;
        Summary+=$"\n净采购按整单预算（设置价源试算 {Money(reference)}）　安装费 {Money(jobs)}　运费 {Money(freight)}　现金需求 {Money(cash)}"+
            $"　库存价值 {Money(heldValue)}　总投入 {Money(full)}";
        var units=products.Count==1?products.Values.Single():0;
        if(units>0 && Valid(full))Summary+=$"　产出 {units:N0} 件 · 单件成本 {Money(full/units)} ISK";
        if(instant)Summary+=" · 成品逐档即时出售，手工价优先";
        if(!Valid(jobs))risks.Add("指数或调整价待核，请检查价格时效");
        if(!Valid(heldValue))risks.Add("库存价值未知");
        if(!Valid(net) && !instant)risks.Add("产出缺有效价或金额溢出");
        if(!Valid(profit) && risks.Count==0)risks.Add("金额溢出");
        if(risks.Count>0)
            Summary+="\n暂停正式利润及采购建议 · "+string.Join(" · ",risks);
        else
            Summary+=$"\n净收入 {Money(net)}（已扣销售费 {Money(sales*rate)}）　正式利润 {Money(profit)}　ROI {(full>0?Money(profit/full*100)+"%":"—")}　每槽时 {Money(seconds>0?profit/seconds*3600:null)}　保本销售额 {Money(full/(1-rate))}";
    }
}
