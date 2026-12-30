using System.Globalization;
using System.Text.RegularExpressions;

namespace Dealer.TQ;
public record InvalidLine(int 行, string 原文, string 原因, string 建议);
public record Manifest(Dictionary<int, long> Items, List<InvalidLine> Issues)
{
    public static Manifest Parse(Catalog db, string text, bool fit = false)
    {
        if (text.Length > 500000)
            throw new ArgumentException("请分批导入。");
        static bool Modified(Item item)=>item.Category==7 && (item.En.Contains("Abyssal",StringComparison.OrdinalIgnoreCase) || item.Name.Contains("突变"));
        var items = new Dictionary<int, long>();
        var issues = new List<InvalidLine>();
        int i = 0;
        long eft=1;
        foreach (string source in text.Split('\n'))
        {
            i++;
            string line = source.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            long copies=1;
            if(fit){
                var header=Regex.Match(line,@"^(?:(\d+)\s*[x×]\s*)?(\[.+?,.*\])$",RegexOptions.IgnoreCase);
                if(header.Success){
                    eft=1;
                    if(header.Groups[1].Success && (!long.TryParse(header.Groups[1].Value,out eft) || eft is <1 or >1000000)){
                        eft=0;issues.Add(new(i,source,"EFT 套数超出范围","请填写 1 至 1000000 套"));continue;
                    }
                    line=header.Groups[2].Value;
                }
                var pack=Regex.Match(line,@"^(\d+)\s*[x×]\s*((?:<[^>]*fitting:|fitting:).*)$",RegexOptions.IgnoreCase);
                if(pack.Success){
                    if(!long.TryParse(pack.Groups[1].Value,out copies) || copies is <1 or >1000000){issues.Add(new(i,source,"套数超出范围","请填写 1 至 1000000 套"));continue;}
                    line=pack.Groups[2].Value;
                }
            }
            if(fit && line.StartsWith('<')){
                var rich=Regex.Match(line,@"^<(?:a\s+href=|url=)([""'])(showinfo:[0-9]+(?://[0-9]+)?|fitting:[0-9:;]+::)\1>([^<>]*)</(a|url)>(\s*(?:[xX×*]?\s*(?:\d+|\d{1,3}(?:,\d{3})+))?)$",RegexOptions.IgnoreCase);
                if(rich.Success && line.StartsWith("<"+rich.Groups[4].Value,StringComparison.OrdinalIgnoreCase))
                    line="<url="+rich.Groups[2].Value+">"+rich.Groups[3].Value+"</url>"+rich.Groups[5].Value;
            }
            if(fit){
                var tail=Regex.Match(line,@"^((?:<url=fitting:[0-9:;]+::>[^<>]*</url>|fitting:[0-9:;]+::))\s*[x×*]\s*(\d+)$",RegexOptions.IgnoreCase);
                if(tail.Success){
                    if(Regex.IsMatch(source.Trim(),@"^\d+\s*[x×]",RegexOptions.IgnoreCase) || !long.TryParse(tail.Groups[2].Value,out copies) || copies is <1 or >1000000){
                        issues.Add(new(i,source,"套数重复或超出范围","只在链接一端填写 1 至 1000000 套"));continue;
                    }
                    line=tail.Groups[1].Value;
                }
            }
            if(fit && line.StartsWith("<url=showinfo:",StringComparison.OrdinalIgnoreCase))
            {
                var itemLink=Regex.Match(line,@"^<url=showinfo:(\d+)(?://\d+)?>[^<>]*</url>(?:\s*[xX×*]?\s*(\d+|\d{1,3}(?:,\d{3})+))?$",RegexOptions.IgnoreCase);
                if(!itemLink.Success || !int.TryParse(itemLink.Groups[1].Value,out int type) || !db.Items.TryGetValue(type,out var linked)){
                    issues.Add(new(i,source,"物品链接不完整或类型未知","请核对 showinfo 类型 ID"));continue;
                }
                if(Modified(linked)){
                    issues.Add(new(i,source,"突变物品需人工核价","请单独核对属性和成交条件"));continue;
                }
                line=type+"\t"+(itemLink.Groups[2].Success?itemLink.Groups[2].Value:"1");
            }
            if(fit && line.StartsWith("<url=",StringComparison.OrdinalIgnoreCase))
            {
                var link=Regex.Match(line,@"^<url=(fitting:[0-9:;]+::)>[^<>]*</url>$",RegexOptions.IgnoreCase);
                if(!link.Success){issues.Add(new(i,source,"装配链接格式不正确","请复制完整 fitting 链接"));continue;}
                line=link.Groups[1].Value;
            }
            if(fit && line.EndsWith("::",StringComparison.Ordinal) && line.Contains(':'))
            {
                var data=line.StartsWith("fitting:",StringComparison.OrdinalIgnoreCase)?line[8..]:line;
                var parts=data[..^2].Split(':');
                var load=new Dictionary<int,long>();
                bool valid=parts.Length<=500;
                for(int j=0;valid && j<parts.Length;j++)
                {
                    var pair=parts[j].Split(';');
                    long n=1;
                    if(pair.Length!=(j==0?1:2)||!int.TryParse(pair[0],out int id)|| !db.Items.TryGetValue(id,out var item) ||
                        Modified(item) ||
                        (j==0?item.Category!=6:!long.TryParse(pair[1],out n)||n<=0))valid=false;
                    else load[id]=checked(load.GetValueOrDefault(id)+n);
                }
                if(!valid)issues.Add(new(i,source,"装配含无效舰船、物品、数量或需人工定价的突变件","请核对类型 ID 和数量"));
                else foreach(var (k,n) in load)items[k]=checked(items.GetValueOrDefault(k)+n*copies);
                continue;
            }
            if (fit && line.StartsWith('[') && line.EndsWith(']'))
            {
                if (!line.Contains(','))
                    continue;
                line = line[1..^1].Split(',')[0].Trim();
                if(db.Find(line)?.Category!=6){eft=0;issues.Add(new(i,source,"装配标题缺少已知舰体","请核对舰体名称"));continue;}
            }
            if(fit && (line.StartsWith("//") || line.StartsWith(";")))continue;
            if(fit)line=Regex.Replace(line,@"\s+/(?:offline|online)$","",RegexOptions.IgnoreCase).TrimEnd();
            int comma=fit && db.Find(line)==null?line.IndexOf(','):-1;
            if(comma<0 || comma+1==line.Length || (char.IsDigit(line[comma+1]) && comma>0 && char.IsDigit(line[comma-1])))ParseItem(line);
            else
            {
                ParseItem(line[..comma]);
                ParseItem(line[(comma+1)..]);
            }
            void ParseItem(string value)
            {
                string[] columns=value.Trim().Split('\t');
                string key=columns[0].Trim(),qty=columns.Length>1?columns[1].Trim():"1";
                if(columns.Length==1 && db.Find(key)==null)
                {
                    if(fit)key=Regex.Replace(key,@"\s+/(?:offline|online)$","",RegexOptions.IgnoreCase).TrimEnd();
                    var prefix=Regex.Match(key,@"^(\d[\d,]*)\s*[xX×]\s*(.+)$");
                    var suffix=Regex.Match(key,@"^(.+?)\s+(?:[xX*×]\s*)?([+-]?\d[\d,.]*)$");
                    if(fit && prefix.Success){key=prefix.Groups[2].Value.Trim();qty=prefix.Groups[1].Value;}
                    else if(suffix.Success && db.Find(key)==null){key=suffix.Groups[1].Value.Trim();qty=suffix.Groups[2].Value;}
                }
                if(!Regex.IsMatch(qty,@"^(?:\d+|\d{1,3}(?:,\d{3})+)$") || !long.TryParse(qty.Replace(",", ""),out var n) || n<=0)
                {
                    issues.Add(new(i,source,"数量必须为正整数",""));
                    return;
                }
                if(eft==0)return;
                if(n>long.MaxValue/eft){issues.Add(new(i,source,"总数量超出范围","请核对套数"));return;}
                Add(key,n*eft);
            }
            void Add(string name, long amount)
            {
                var item = db.Find(name);
                if (item == null)
                {
                    var suggestion = issues.Count < 20 ? db.Search(name).FirstOrDefault()?.Name : null;
                    issues.Add(new(i, source, "名称不明或重名", suggestion ?? "请用类型 ID"));
                    return;
                }

                if(fit && Modified(item)){
                    issues.Add(new(i,source,"突变物品需人工核价","请核对独立属性"));return;
                }
                items[item.Id] = checked(items.GetValueOrDefault(item.Id) + amount);
            }
        }

        return new(items, issues);
    }

    public static string Text(Catalog db, IEnumerable<KeyValuePair<int, long>> items) => string.Join("\r\n", items.Where(x => x.Value > 0).Select(x => $"{db.Name(x.Key)} {x.Value}"));
    public static decimal? Total(IEnumerable<decimal?> values)
    {
        decimal result = 0;
        bool any = false;
        foreach (var x in values)
        {
            if (!x.HasValue)
                return null;
            result += x.Value;
            any = true;
        }

        return any ? result : null;
    }
}

public record Asset(int TypeId, long Quantity, long LocationId, bool IsSingleton, string LocationFlag, long ItemId);
public static class Stock
{
    public static async Task<Asset[]> Assets(this Context c, CancellationToken ct) =>
        Stored(c.Db,await c.Api.All<Asset>($"characters/{c.Active.Id}/assets", ct, c.Active, "esi-assets.read_assets.v1"));

    public static Asset[] Stored(Catalog db, Asset[] rows)
    {
        var index = new Dictionary<long,Asset>();
        foreach (var row in rows)
            if(row.ItemId<=0 || !index.TryAdd(row.ItemId,row) && index[row.ItemId]!=row)
                throw new ArgumentException("资产分页重复或发生变动，请重新读取。");
        List<Asset> result=[];
        foreach(var a in index.Values)
        {
            if(a.IsSingleton || a.Quantity<=0 || !db.Items.ContainsKey(a.TypeId)) continue;
            var node=a;
            var visited=new HashSet<long>();
            while(node.LocationFlag is "Cargo" or "Unlocked" or "Locked")
            {
                if(!visited.Add(node.ItemId) || !index.TryGetValue(node.LocationId,out var parent)
                    || db.Items.GetValueOrDefault(parent.TypeId)?.Group is not (12 or 340 or 448 or 649)) break;
                node=parent;
            }
            if(node.LocationFlag=="Hangar" && node.LocationId>0 && !index.ContainsKey(node.LocationId))
                result.Add(a with {LocationId=node.LocationId,LocationFlag="Hangar"});
        }
        return result.ToArray();
    }

    public static string Eligibility(Catalog db,int id,long qty)
    {
        if(!db.Items.TryGetValue(id,out var item) || item.Portion<=0 || !db.Materials.TryGetValue(id,out var m)||m.Count==0)return "无精炼配方";
        return qty<item.Portion?$"不足一份（{item.Portion}）":"符合静态配方";
    }
    public static Dictionary<long,Dictionary<int,long>> Refinable(Catalog db,IEnumerable<Asset> rows) =>
        rows.GroupBy(x=>x.LocationId).ToDictionary(g=>g.Key,g=>g.GroupBy(x=>x.TypeId)
            .Where(y=>Eligibility(db,y.Key,y.Sum(a=>a.Quantity))=="符合静态配方")
            .ToDictionary(y=>y.Key,y=>y.Sum(a=>a.Quantity))).Where(x=>x.Value.Count>0).ToDictionary();
    public static async Task<string> Hangar(this Context c, Hub hub, bool ore, CancellationToken ct,bool processing=false)
    {
        var raw=await c.Assets(ct);
        var items=processing ? Refinable(c.Db,raw).GetValueOrDefault(hub.Station) ?? [] : raw.Where(x=>x.LocationId==hub.Station).GroupBy(x=>x.TypeId).ToDictionary(g=>g.Key,g=>g.Sum(x=>x.Quantity));
        return Manifest.Text(c.Db,items.Where(x=>!ore || c.Db.Items[x.Key].Category==25));
    }
}
