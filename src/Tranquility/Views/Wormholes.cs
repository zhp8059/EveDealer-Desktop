namespace Dealer.TQ;
public sealed partial class Wormholes
{
    internal static bool RecentEvidence(string utc,DateTimeOffset now,int days)=>
        DateTimeOffset.TryParseExact(utc,"yyyy-MM-dd HH:mm",System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal,out var seen) && seen<=now && seen>=now.AddDays(-days);
    internal static Sight[] ByHour(IEnumerable<Sight> rows,int hour)=>rows.Where(x=>hour<0||x.Time.UtcDateTime.Hour==hour).OrderByDescending(x=>x.Time).ToArray();
    internal record TrialInput(int Start,int Target,int Attribute,decimal Base,int Mode);
    internal static void SaveInput(List<TrialInput> list,TrialInput next)
    {
        list.RemoveAll(x=>x.Start==next.Start && x.Target==next.Target && x.Attribute==next.Attribute);
        list.Add(next);if(list.Count>256)list.RemoveRange(0,list.Count-256);
    }
    public static Scan[] Chain(IEnumerable<Scan> scans,string start,string end,DateTimeOffset now,int hours)
    {
        var links=scans.Where(x=>x.状态=="手动确认" && !string.IsNullOrWhiteSpace(x.目标) &&
            DateTimeOffset.TryParseExact(x.最后确认UTC,"yyyy-MM-dd HH:mm",System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal,out var seen) && seen<=now && seen>=now.AddHours(-hours))
            .OrderByDescending(x=>x.最后确认UTC).ToLookup(x=>x.星系);
        var queue=new Queue<string>();
        var prev=new Dictionary<string,Scan>();
        queue.Enqueue(start);
        while(queue.TryDequeue(out var at)){
            if(at==end){
                var route=new List<Scan>();
                while(at!=start){var leg=prev[at];route.Add(leg);at=leg.星系;}
                route.Reverse();return route.ToArray();
            }
            foreach(var leg in links[at])
                if(leg.目标!=start && prev.TryAdd(leg.目标,leg))queue.Enqueue(leg.目标);
        }
        return [];
    }
    public static Sight[] Windowed(IEnumerable<Sight> data,int id,DateTimeOffset now,int days)=>data
        .Where(x=>x.System==id && x.Time>=now.AddDays(-days) && x.Time<=now).DistinctBy(x=>x.Kill).ToArray();
    public static decimal? ApplyEffect(decimal value,decimal? amount,int mode)=>mode switch{
        1=>value*(1+amount/100),2=>value*amount,3=>value+amount,_=>null};
    public record Evidence(string 星系,string 观察类别,string 内容,string 时间UTC,long? 军团ID=null);
    internal static string EffectHint(string? name,int key,decimal value)
    {
        if(key is >=1465 and <=1468 or >=1489 and <=1492)return $"抗性修正参数 {value}% · 需核对基础抗性";
        if(key is 146 or 148 or 1966 || name?.EndsWith("系数",StringComparison.Ordinal)==true)
            return $"系数 ×{value} · 相对基值 {(value-1)*100:+0.##;-0.##;0}%";
        return "按原值核对";
    }
    internal static string Residence(IEnumerable<Evidence> group)
    {
        var dates=group.Where(x=>x.观察类别=="建筑记录").Select(x=>x.时间UTC.Split(' ')[0]).Distinct().Take(2).Count();
        return dates switch {2=>"跨日建筑记录 · 待核实",1=>"单日建筑记录",_=>"无建筑记录"};
    }
    internal static Kill[] Pending(IEnumerable<Kill> reports,IEnumerable<Sight> known,int limit)
    {
        var seen=known.Select(x=>x.Kill).ToHashSet();
        return reports.Where(x=>x.KillmailId>0 && seen.Add(x.KillmailId)).OrderByDescending(x=>x.KillmailId).Take(Math.Clamp(limit,1,100)).ToArray();
    }
    internal static int SharedDays(IEnumerable<Evidence> observations,IEnumerable<Sight> losses)
        =>observations.Select(x=>x.时间UTC.Split(' ')[0]).Intersect(losses.Select(x=>x.Time.UtcDateTime.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture))).Count();
    internal static IEnumerable<Scan> Neighbours(IEnumerable<Scan> records,string origin,int direction=0,string code="")
        =>records.Where(x=>x.状态=="手动确认" && !string.IsNullOrWhiteSpace(x.目标) && x.星系!=x.目标 &&
            (direction==1?x.星系==origin:direction==2?x.目标==origin:x.星系==origin||x.目标==origin) && x.类型.Contains(code.Trim(),StringComparison.OrdinalIgnoreCase)).OrderByDescending(x=>x.最后确认UTC).DistinctBy(x=>(x.星系,x.信号));
    internal static string Direction(Scan entry,IEnumerable<Scan> list)
    {
        var reverse=list.Where(x=>x.状态=="手动确认" && x.星系==entry.目标 && x.目标==entry.星系).ToArray();
        return reverse.Length switch{0=>"未观察",1=>"反向观察 "+reverse[0].信号,_=>"多条反向观察，待核对"};
    }
    internal static int ActiveWeeks(IEnumerable<DateTime> stamps)=>stamps.Select(x=>(System.Globalization.ISOWeek.GetYear(x),System.Globalization.ISOWeek.GetWeekOfYear(x))).Distinct().Count();
    internal static string Difference(decimal? a,decimal? b)=>a==null?"当前缺失":b==null?"对照缺失":a==b?"相同":"不同";
    internal record ActivitySlot(int 小时UTC,int 样本,int 出现日,int 军团数,int 建筑损失,int 活跃周数,int 工作日损失,int 周末损失);
    internal static ActivitySlot[] Hours(Catalog db,IEnumerable<Sight> rows)
    {
        var slots=rows.DistinctBy(x=>x.Kill).ToLookup(x=>x.Time.UtcDateTime.Hour);
        return Enumerable.Range(0,24).Select(h=>new ActivitySlot(h,slots[h].Count(),
            slots[h].Select(x=>x.Time.UtcDateTime.Date).Distinct().Count(),
            slots[h].Select(x=>x.Corp).OfType<long>().Distinct().Count(),
            slots[h].Count(x=>db.Items.GetValueOrDefault(x.Ship)?.Category==65),ActiveWeeks(slots[h].Select(x=>x.Time.UtcDateTime)),
            slots[h].Count(x=>x.Time.UtcDateTime.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)),slots[h].Count(x=>x.Time.UtcDateTime.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday))).ToArray();
    }
    internal record Trial(int 属性ID,string? 属性,decimal 基础值,string 算法,decimal? 当前结果,decimal? 对照结果)
    {
        public decimal? 结果差=>当前结果-对照结果;
        public decimal? 相对对照百分比=>结果差 is decimal n && 对照结果 is decimal b && b!=0?decimal.Round(n*100m/Math.Abs(b),2):null;
    }
    internal static int ConfirmedExits(IEnumerable<Scan> records,string system,string type)=>
        type.Equals("K162",StringComparison.OrdinalIgnoreCase)?0:records.Where(x=>x.星系==system && x.状态=="手动确认" &&
            string.Equals(type,x.类型,StringComparison.OrdinalIgnoreCase)).DistinctBy(x=>x.信号).Count();
    public record LossHour(DateTimeOffset Expiry,Dictionary<int,int> Ships);
    public static void Observe(Context c,Esi.Page<Activity[]> page,DateTimeOffset now)
    {
        if(page.Until<=now||page.Data.Length==0||page.Data.Any(x=>x.ShipKills<0||x.SystemId<=0)||page.Data.DistinctBy(x=>x.SystemId).Count()!=page.Data.Length)throw new ArgumentException("击毁快照已过期或无效");
        var list=c.List<LossHour>("system-loss-samples");
        list.RemoveAll(x=>x.Expiry<=now.AddHours(-23)||x.Expiry==page.Until);
        list.Add(new(page.Until,page.Data.ToDictionary(x=>x.SystemId,x=>x.ShipKills)));
        if(list.Count>24)list.RemoveRange(0,list.Count-24);
    }
    public static async Task<Activity[]> ReadLosses(Context c,CancellationToken ct)
    {
        var page=await c.Api.Read<Activity[]>("universe/system_kills",ct);
        Observe(c,page,DateTimeOffset.UtcNow);
        return page.Data;
    }
    record Vessel(int ShipTypeId);
    public record Sight(long Kill, int System, long? Corp, int Ship, DateTimeOffset Time)
    {
        public long? Alliance {get;init;}
        public Dictionary<int,long>? Destroyed {get;init;}
        public Dictionary<int,long>? Dropped {get;init;}
    }
    public static Sight LossSample(KillReport r)
    {
        var victim=r.Victim;
        var items=Organization.Flatten(victim.Items).ToArray();
        Dictionary<int,long>? Count(Func<LostItem,long?> qty)=>victim.Items==null?null:
            items.Where(x=>qty(x)>0).GroupBy(x=>x.ItemTypeId).ToDictionary(x=>x.Key,x=>x.Sum(y=>qty(y)??0));
        return new(r.KillmailId,r.SolarSystemId,victim.CorporationId,victim.ShipTypeId,r.KillmailTime)
            {Alliance=victim.AllianceId,Destroyed=Count(x=>x.QuantityDestroyed),Dropped=Count(x=>x.QuantityDropped)};
    }
    public static decimal? ContentsValue(Dictionary<int,long>? items,Dictionary<int,Price> prices)=>
        items==null?null:items.Count==0?0:Manifest.Total(items.Select(x=>prices.GetValueOrDefault(x.Key)?.AveragePrice*x.Value));
    public static (long Corp, int Days, int Losses)[] Frequency(IEnumerable<Sight> sample, int system, DateTimeOffset now) => sample.Where(x => x.System == system && x.Time <= now && x.Time >= now.AddDays(-90) && x.Corp != null).DistinctBy(x => x.Kill).GroupBy(x => x.Corp!.Value).Select(g => (g.Key, g.Select(x => x.Time.UtcDateTime.Date).Distinct().Count(), g.Count())).OrderByDescending(g => g.Item3).ToArray();
    public static (long Min,long Max) Passes(Hole h,decimal mass,decimal low,decimal high,decimal spent,decimal bonus,decimal tolerance)
    {
        if(mass<=0 || spent<0 || low<0 || high<low || high>1 || bonus<0 || tolerance is <0 or >1 || h.Stable<=0 || h.MaxJump<=0)
            throw new ArgumentException("请核对质量与洞型");
        if(mass>h.MaxJump)return (0,0);
        long N(decimal factor,decimal fraction)=>(long)Math.Floor(Math.Max(0,Math.Min(h.Stable*factor,h.Stable*factor*fraction-spent+bonus))/mass);
        return (N(1-tolerance,low),N(1+tolerance,high));
    }
    public override Desk Create(Context c)
    {
        var db = c.Db;
        var d = new Desk(c, this, "只使用宁静官方数据和本地手工扫描。官方未提供的固定洞、常驻军团与实时出口保留未知。");
        d.Tool("探针扫描 / 手填出口", () => Advanced(c));
        var q = Field("J104859", 182);
        var intel = Col();
        var planets = Sheet();
        var solar = Table();
        var recent = Bar();
        var records = Table();
        var corps = Table();var hourly=Table();
        var activity = Big();
        var detail = Col();
        var grid = Sheet();
        var scans = c.List<Scan>("wormholes");
        var log = c.List<string>("wh-recent");
        var sample = c.List<Sight>("wh-activity");
        var links = Table();
        SystemInfo? system = null;
        var target = Pick(db.Holes.Select(x => Class(x.Target)).Distinct().Order().Prepend("所有目标").ToArray(), 125);
        var code = SearchBox("洞口型号", 116);
        var ship = Field("裂谷级", 139);
        var mass = Field("", 111);
        var remain = Pick(new[] { "状态未知", "全新 · 标称", "超过一半", "10% 至一半", "不足 10%" }, 129);
        var pass = Check("仅可通过");
        var stats = Small("");
        var chart = Chart(104);
        var info = Stack(Tabs(("行星", planets), ("天象效果", solar), ("确认出口", links)), intel);
        planets.Cell<Planet>("类型", -1, x => TypeCell(db, x.Type));
        planets.TextCol("序号", "Index", 91);
        planets.TextCol("行星编号", "Id", 132);
        var window=Pick(Enumerable.Range(1,90).Select(i=>i+" 天").ToArray(),96,89);
        int Days()=>Math.Clamp(window.SelectedIndex+1,1,90);
        var hour=Pick(Enumerable.Range(0,24).Select(i=>$"{i:00} 时").Prepend("全部 UTC").ToArray(),108);
        hour.SelectionChanged+=(_,_)=>Recorded();
        window.SelectionChanged+=(_,_)=>Recorded();
        void Recorded()
        {
            if (system == null)
                return;
            var now = DateTimeOffset.UtcNow;
            var rows = Windowed(sample,system.Id,now,Days());
            var chosen=ByHour(rows,hour.SelectedIndex-1);
            records.Show(chosen.Select(x => new { 时间UTC = Utc(x.Time), 舰船 = db.Name(x.Ship), 联盟 = x.Alliance, 军团 = x.Corp, 击毁编号 = x.Kill }));
            corps.Show(Frequency(chosen, system.Id, now).Select(x => new { 军团 = x.Corp, 出现日 = x.Days, 舰船损失 = x.Losses }));
            var slices=Hours(db,rows);hourly.Show(slices);
            var stats=slices.Select(x=>x.样本).ToArray();
            chart.Children.Clear();
            var max = Math.Max(1, stats.Max());
            var step = Math.Max(300, chart.ActualWidth - 20) / 24;
            for (int i = 0; i < 24; i++)
            {
                Line(chart, 12 + step * i, 74, 12 + step * i, 74 - 60d * stats[i] / max, Blue, step * .6);
                if (i % 4 == 0)
                    Caption(chart, step * i, 73, $"{i:D2}");
            }
        }

        chart.SizeChanged += (_, _) => Recorded();
        var multi=Check("合并已绑定角色样本");
        var evidence=c.List<Evidence>("wh-log");
        d.Commands.Children.Add(d.Do("观测簿",()=>{
            var here=system??throw new ArgumentException("请先选择星系");
            var g=Table();var detail=Field("",260);
            var recent=Check($"仅近 {Days()} 天",true);
            var kind=Pick(new[]{"固定洞假设","入洞方向","出口方向","军团活动","建筑记录"},126);
            var side=Pick(new[]{"全部方向","从此出发","指向此地"},120);var code=Field("",100,"洞型");
            var summary=Table();var byCorp=Table();var fixedHoles=Table();var inbound=Table();var owner=Field("",115,"可选军团 ID");
            void Display(){
                var clock=DateTimeOffset.UtcNow;
                bool InWindow(string stamp)=>recent.IsChecked!=true||RecentEvidence(stamp,clock,Days());
                var rows=evidence.Where(x=>x.星系==here.Name && InWindow(x.时间UTC)).Reverse().ToArray();
                var exits=scans.Where(x=>InWindow(x.最后确认UTC) && !string.IsNullOrWhiteSpace(x.目标)).ToArray();
                g.Show(rows);
                inbound.Show(Neighbours(exits,here.Name,side.SelectedIndex,code.Text).Select(x=>new{方向=x.星系==here.Name?"从此出发":"指向此地",来源=x.星系,x.目标,x.信号,x.类型,x.最后确认UTC,反向=Direction(x,exits),
                    提示=x.类型.Equals("K162",StringComparison.OrdinalIgnoreCase)?"不推断另一端洞型":"仅确认所登记的方向"}));
                var losses=Windowed(sample,here.Id,DateTimeOffset.UtcNow,Days());
                byCorp.Show(rows.Where(x=>x.军团ID>0).GroupBy(x=>x.军团ID).Select(group=>{
                    var history=losses.Where(x=>x.Corp==group.Key).ToArray();
                    return new{军团=group.Key,驻留线索=Residence(group),本地观察日=group.Select(x=>x.时间UTC.Split(' ')[0]).Distinct().Count(),
                        观察周数=ActiveWeeks(group.Select(x=>DateTime.TryParse(x.时间UTC,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.AssumeUniversal|System.Globalization.DateTimeStyles.AdjustToUniversal,out var utc)?utc:(DateTime?)null).OfType<DateTime>()),战损周数=ActiveWeeks(history.Select(x=>x.Time.UtcDateTime)),
                        观察建筑次数=group.Count(x=>x.观察类别=="建筑记录"),最近观察UTC=group.Max(x=>x.时间UTC),
                        观察与战损同日数=SharedDays(group,history),窗口战损日=history.Select(x=>x.Time.UtcDateTime.Date).Distinct().Count(),建筑损失=history.Count(x=>db.Items.GetValueOrDefault(x.Ship)?.Category==65)};
                }));
                fixedHoles.Show(rows.Where(x=>x.观察类别=="固定洞假设").GroupBy(x=>x.内容.Trim().ToUpperInvariant()).Select(group=>{
                    var hole=db.Holes.FirstOrDefault(x=>x.Code==group.Key);
                    return new{洞型=group.Key,目标类别=hole==null?"未知":Class(hole.Target),观察日=group.Select(x=>x.时间UTC.Split(' ')[0]).Distinct().Count(),
                        手动确认出口数=ConfirmedExits(exits,here.Name,group.Key),最近观测UTC=group.Max(x=>x.时间UTC),出口目标=group.Key=="K162"?"—":string.Join("、",exits.Where(x=>x.星系==here.Name && x.状态=="手动确认" && x.类型.Equals(group.Key,StringComparison.OrdinalIgnoreCase)).Select(x=>x.目标).Distinct()),说明=group.Key=="K162"?"入口标记，方向未知":"仅历史对照，固定性未知"};
                }));
                summary.Show(rows.GroupBy(x=>(x.观察类别,内容:x.内容.Trim().ToUpperInvariant())).Select(set=>new{
                    set.Key.观察类别,内容=set.First().内容,独立观察日=set.Select(x=>x.时间UTC.Split(' ')[0]).Distinct().Count(),记录数=set.Count(),
                    首次UTC=set.Min(x=>x.时间UTC),最近UTC=set.Max(x=>x.时间UTC)}).OrderByDescending(x=>x.独立观察日));
            }
            Display();
            recent.Click+=(_,_)=>Display();side.SelectionChanged+=(_,_)=>Display();code.TextChanged+=(_,_)=>Display();
            d.Drawer(here.Name+" · 手工观测",Stack(Tabs(("观察记录",g),("按证据与日期",summary),("固定洞核对",fixedHoles),("双向记录",Stack(inbound,Bar(side,"洞型",code,d.Do("复制方向记录",()=>d.Copy(Reports.SerializeRows(inbound.Items)))))),("军团证据",byCorp)),Bar(recent,kind,detail,owner,d.Do("记录观察",()=>{
                var text=detail.Text.Trim();
                if(text.Length is 0 or >256)throw new ArgumentException("请输入最多 256 字的洞型、来源星系或证据");
                evidence.Add(new(here.Name,kind.Text,text,Utc(DateTimeOffset.UtcNow),owner.Text.Trim()==""?null:CountOf(owner,1,long.MaxValue)));detail.Clear();Display();
            }),d.Do("移除记录",()=>{if(g.SelectedItem is Evidence note)evidence.Remove(note);Display();})),Small("军团 ID 选填。按编号核对手工观察与窗口战损，关闭时间筛选可回看全部手工记录。固定洞假设请单填洞型。重复出现不代表固定洞或常驻。")),840);
        }));
        d.Commands.Children.Add(d.Do("天象对比",()=>{
            var here=system??throw new ArgumentException("请先选择星系");
            var unit=Pick(new[]{"仅原值","百分比加成","倍率","固定增量"},115);
            var basis=Field("100",76);var other=SearchBox("对照星系 ID 或名称");var grid=Table();
            var trial=Table();var changes=new Dictionary<int,Trial>();
            var inputs=c.List<TrialInput>("wh-trial-inputs");
            void Recalc(TrialInput x){
                decimal? Calc(int id)=>ApplyEffect(x.Base,db.Attributes.TryGetValue(db.Suns.GetValueOrDefault(id),out var a) && a.TryGetValue(x.Attribute,out var n)?n:null,x.Mode);
                changes[x.Attribute]=new(x.Attribute,db.EffectNames.GetValueOrDefault(x.Attribute),x.Base,unit.Items[x.Mode].ToString()!,Calc(x.Start),Calc(x.Target));
            }
            var diff=Check("只看差异");
            var tabs=Tabs(("原始属性",grid),("逐项试算",trial));int[] keys=[];
            diff.Click+=(_,_)=>{keys=[];grid.ItemsSource=null;d.Say("请点比较参数应用筛选");};
            other.TextChanged+=(_,_)=>{keys=[];changes.Clear();grid.ItemsSource=trial.ItemsSource=null;};
            d.Drawer(here.Name+" · 天象对比",Stack(tabs,Bar(other,"基础值",basis,unit,diff,d.Do("比较参数",()=>{
                var there=db.SystemOf(other.Text)??throw new ArgumentException("对照星系未知");
                var a=db.Attributes.GetValueOrDefault(db.Suns.GetValueOrDefault(here.Id))??[];
                var b=db.Attributes.GetValueOrDefault(db.Suns.GetValueOrDefault(there.Id))??[];
                if(a.Count==0||b.Count==0)throw new ArgumentException("缺少可对比的天象参数");
                var value=Num(basis,0,10000000000m);var mode=unit.SelectedIndex;
                grid.CanUserSortColumns=false;keys=a.Keys.Union(b.Keys).Where(k=>diff.IsChecked!=true || !a.ContainsKey(k) || !b.ContainsKey(k) || a[k]!=b[k]).Order().ToArray();tabs.SelectedIndex=0;
                changes.Clear();
                foreach(var x in inputs.Where(x=>x.Start==here.Id && x.Target==there.Id && x.Mode is >=1 and <=3 && keys.Contains(x.Attribute)))Recalc(x);
                trial.Show(changes.Values);
                grid.Show(keys.Select(k=>new{属性ID=k,属性=db.EffectNames.GetValueOrDefault(k),对照=Difference(a.ContainsKey(k)?a[k]:null,b.ContainsKey(k)?b[k]:null),当前星系=a.ContainsKey(k)?a[k]:(decimal?)null,对照星系=b.ContainsKey(k)?b[k]:(decimal?)null,原始差值=a.ContainsKey(k)&&b.ContainsKey(k)?a[k]-b[k]:(decimal?)null,
                    当前解读=a.TryGetValue(k,out var param)?EffectHint(db.EffectNames.GetValueOrDefault(k),k,param):null,当前试算=ApplyEffect(value,a.ContainsKey(k)?a[k]:null,mode),对照试算=ApplyEffect(value,b.ContainsKey(k)?b[k]:null,mode)}));
            }),d.Do("加入所选属性",()=>{
                if(grid.SelectedIndex<0 || grid.SelectedIndex>=keys.Length || unit.SelectedIndex==0)throw new ArgumentException("请选择原始属性行和计算方式");
                var k=keys[grid.SelectedIndex];var value=Num(basis,0,10000000000m);
                var input=new TrialInput(here.Id,db.SystemOf(other.Text)!.Id,k,value,unit.SelectedIndex);
                Recalc(input);SaveInput(inputs,input);
                trial.Show(changes.Values);tabs.SelectedIndex=1;
            }),d.Do("加入全部可比属性",()=>{
                var target=db.SystemOf(other.Text)??throw new ArgumentException("请指定对照星系");
                if(keys.Length==0 || unit.SelectedIndex<1)throw new ArgumentException("请先比较参数并选择计算方式");
                var value=Num(basis,0,10000000000m);
                var both=keys.Where(k=>db.Attributes.GetValueOrDefault(db.Suns.GetValueOrDefault(here.Id))?.ContainsKey(k)==true &&
                    db.Attributes.GetValueOrDefault(db.Suns.GetValueOrDefault(target.Id))?.ContainsKey(k)==true);
                foreach(var k in both){
                    var input=new TrialInput(here.Id,target.Id,k,value,unit.SelectedIndex);
                    Recalc(input);SaveInput(inputs,input);
                }
                trial.Show(changes.Values);tabs.SelectedIndex=1;
            }),d.Do("清空本组",()=>{
                var targetId=db.SystemOf(other.Text)?.Id??throw new ArgumentException("请指定对照星系");
                inputs.RemoveAll(x=>x.Start==here.Id && x.Target==targetId);changes.Clear();trial.ItemsSource=null;
            }),d.Do("复制试算",()=>d.Copy(Reports.SerializeRows(changes.Values)))),Small("按两地和属性保存试算参数，再次比较时按当前 SDE 重算。按 SDE 原始单位自行核实，缺项留空，未推算整舰叠加。")),980);
        }));
        var depth=Pick(new[]{20,50,100},76);
        async Task ReadSample(CancellationToken t)
        {
            if (system == null)
                throw new ArgumentException("请选择星系");
            var recent=new List<Kill>();
            Pilot[] pilots=multi.IsChecked==true?c.Members.Append(c.Active).DistinctBy(x=>x.Id).ToArray():[c.Active];
            foreach(var pilot in pilots)
                recent.AddRange(await c.Api.All<Kill>($"characters/{pilot.Id}/killmails/recent", t, pilot, "esi-killmails.read_killmails.v1"));
            int n = 0;
            var queue=Pending(recent,sample,(int)depth.SelectedItem);
            try{
                foreach(var k in queue)
                {
                    var r=await Reports.ReadLoss(c,k.KillmailId,k.KillmailHash,t);
                    sample.Add(LossSample(r));n++;
                    if(n%5==0)d.Say($"已补读 {n} / {queue.Length} 份去重战损");
                }
            }finally{Recorded();}
            d.Say($"本次补读 {n} 份个人击毁，按 {Days()} 天窗口筛选。只有样本覆盖，不能判定常驻军团。");
        }

        d.Commands.Children.Add(d.Do("本地洞链",()=>{
            var from=SearchBox("来源星系 / 洞型",170);var table=Table();
            void Refresh()=>table.Show(scans.Where(x=>x.星系.Contains(from.Text,StringComparison.OrdinalIgnoreCase)||x.目标.Contains(from.Text,StringComparison.OrdinalIgnoreCase)||x.类型.Contains(from.Text,StringComparison.OrdinalIgnoreCase)).Select(x=>new{来源=x.星系,x.信号,x.类型,出口=x.目标,x.状态,x.最后确认UTC,反向记录=Direction(x,scans)}));
            Refresh();from.TextChanged+=(_,_)=>Refresh();
            var route=Table();var hours=Field("6",48);var dest=SearchBox("目标星系",135);
            var tabs=Tabs(("观察记录",table),("已确认路径",route));
            var note=Small("仅按手动确认方向找最少跳数，不自动配对 K162。过洞前核对寿命与剩余质量。");
            d.Drawer("来源与出口 · 观察记录",Stack(tabs,Bar(from,"从 "+(system?.Name??"未选星系"),dest,"时限 h",hours,d.Do("查洞链",()=>{
                route.Show(Array.Empty<Scan>());
                var target=db.SystemOf(dest.Text)??throw new ArgumentException("请输入已知目标星系");
                if(system==null||target.Id==system.Id)throw new ArgumentException("请先选择不同的起点星系");
                var path=Chain(scans,system.Name,target.Name,DateTimeOffset.UtcNow,(int)CountOf(hours,1,48));
                route.Show(path);tabs.SelectedIndex=1;
                note.Text=path.Length==0?"时限内没有完整的已确认方向":$"{path.Length} 跳 · 按手动确认方向连接，请在游戏复核寿命与质量";
            })),note),940);
        }));
        d.Commands.Children.Add(d.Go("样本损失",async t=>{
            if(system==null)throw new ArgumentException("请选择星系");
            var prices=await c.Prices(t);
            var rows=Windowed(sample,system.Id,DateTimeOffset.UtcNow,Days());
            var grid=Table();
            grid.Show(rows.GroupBy(x=>x.Corp).Select(g=>new{军团=g.Key,活跃日=g.Select(x=>x.Time.UtcDateTime.Date).Distinct().Count(),战损=g.Count(),建筑样本=g.Count(x=>db.Items.GetValueOrDefault(x.Ship)?.Category==65),船体参考小计=Manifest.Total(g.Select(x=>prices.GetValueOrDefault(x.Ship)?.AveragePrice)),缺价数=g.Count(x=>prices.GetValueOrDefault(x.Ship)?.AveragePrice==null)}));
            var details=Table();
            details.Show(rows.OrderByDescending(x=>x.Time).Select(x=>{
                var hull=prices.GetValueOrDefault(x.Ship)?.AveragePrice;
                var destroyed=ContentsValue(x.Destroyed,prices);
                var dropped=ContentsValue(x.Dropped,prices);
                return new{击毁编号=x.Kill,联盟=x.Alliance,舰体=db.Name(x.Ship),舰体参考=hull,物资毁损=destroyed,物资掉落=dropped,总参考=hull+destroyed+dropped};
            }));
            d.Drawer($"{Days()} 天个人样本",Stack(Tabs(("逐笔参考",details),("舰体汇总",grid)),Small("按欧服当前均价估算。总参考含舰体、毁损和掉落，旧记录无明细或缺价留空。非实际成交或全星系损失。")),940);
        }));
        var right = Stack(Tabs(("战损样本", records), ("样本军团", corps),("逐时 UTC",hourly)), H("宁静星系活动"), activity, d.Go("查询上小时活动", async t =>
        {
            if (system == null)
                throw new ArgumentException("请选择一个星系");
            var a = (await ReadLosses(c,t)).FirstOrDefault(x => x.SystemId == system.Id);
            activity.Text = a == null ? "ESI 未列出" : $"舰船 {a.ShipKills}  ·  舱 {a.PodKills}  ·  NPC {a.NpcKills}";
        }), Small("未列出不代表安全。只统计个人样本。"), Bar(window,hour,multi), Bar("每次最多",depth,d.Go("补读战损",ReadSample)), H("活跃时段 · UTC"), chart);
        var gridInfo = Split(Card(info), Card(right), .615);
        grid.TextCol("洞口", "洞口", 78);
        grid.TextCol("目标", "目标", 93);
        grid.TextCol("单次上限 kg", "单次上限kg", 126, "#,##0");
        grid.TextCol("总质量 kg", "稳定总质量kg", 130, "#,##0");
        grid.TextCol("寿命 / 分", "寿命分钟", 95);
        grid.TextCol("通行判断", "通行判断", 149);
        decimal? Mass() => mass.Text.Trim() != "" ? Num(mass, 1) : db.Find(ship.Text)is { Category: 6 } vessel ? vessel.Mass : null;
        void SelectHole(Transit row)
        {
            detail.Children.Clear();
            var h = db.Holes.First(x => x.Code == row.洞口);
            detail.Children.Add(Bar(TypeImage(h.Type, 40), Big(h.Code), H("→ " + Class(h.Target))));
            detail.Children.Add(Strip(Metric("单次上限", Big(Compact(h.MaxJump)), "kg"), Metric("寿命", Big(Compact(h.Lifetime / 60m)), "小时")));
            detail.Children.Add(Label($"标称总质量   {h.Stable:N0} kg\n再生参数   {h.Regeneration:N0}\n输入质量   {Money(Mass())} kg"));
            detail.Children.Add(H(row.通行判断));
            detail.Children.Add(Meter(Mass(), h.MaxJump, Mass() > h.MaxJump ? Red : Green));
            detail.Children.Add(H("估计剩余通行   " + row.按剩余质量估算));
            detail.Children.Add(Small("按单船、标称总质量和手填区间估算，未计随机偏差、再生、推进模块和其他过船。K162 不推断对端。"));
            detail.Children.Add(d.Do("过船与再生试算",()=>{
                var boost=Field("0",108);var passed=Field("0",108);var recovered=Field("0",108);var dev=Field("0",55);
                var estimate=H("填入上次判断后的质量变化");
                d.Drawer(h.Code+" · 质量区间",Col(Bar("推进增重 kg",boost,"额外过船 kg",passed),Bar("手填再生 kg",recovered,"偏差 ± %",dev),
                    d.Do("估计通行",()=>{
                        var (min,max)=new[]{(0m,1m),(1m,1m),(.5m,1m),(.1m,.5m),(0m,.1m)}[remain.SelectedIndex];
                        var r=Passes(h,(Mass()??throw new ArgumentException("请核实舰船质量"))+Num(boost),min,max,Num(passed),Num(recovered),Percent(dev));
                        estimate.Text=$"估计 {r.Min} 至 {r.Max} 次，不保证实际安全通行。";
                    }),estimate),640,true);
            }));
            foreach (var s in scans.Where(x => x.类型 == h.Code))
                detail.Children.Add(Label($"{s.星系} → {s.目标} · {s.状态}"));
        }

        grid.SelectionChanged += (_, _) =>
        {
            if (grid.SelectedItem is Transit row)
                d.Run(_ =>
                {
                    SelectHole(row);
                    return Task.CompletedTask;
                });
        };
        void Filter()
        {
            var fraction = new[]
            {
                (0m, 1m),
                (1m, 1m),
                (.5m, 1m),
                (.1m, .5m),
                (0m, .1m)
            }[remain.SelectedIndex];
            var kg = Mass();
            var results = db.Holes.Where(x => x.Code.Contains(code.Text.Trim(), StringComparison.OrdinalIgnoreCase) && (target.SelectedIndex == 0 || Class(x.Target) == target.Text) && (pass.IsChecked != true || kg <= x.MaxJump)).OrderBy(x => x.Code).Select(x => CheckHole(x, kg, fraction.Item1, fraction.Item2)).ToArray();
            grid.Show(results);
            detail.Children.Clear();
            if (results.Length > 0)
            {
                grid.SelectedIndex = 0;
                SelectHole(results[0]);
            }

            stats.Text = $"{results.Length} / {db.Holes.Count}";
        }

        var finder = Stack(Sidebar(Card(grid), Card(Scroll(detail)), 353), Card(Col(Bar(code, target, "舰船", ship, "实测质量 kg", mass, remain, pass, d.Do("筛选", Filter, true)), Bar(stats, d.Go("使用当前舰船", async t =>
        {
            var x = await Reports.Self<Vessel>(c, "ship", "esi-location.read_ship_type.v1", t);
            ship.Text = db.Name(x.ShipTypeId);
            mass.Clear();
            Filter();
        }), d.Do("重置", () =>
        {
            target.SelectedIndex = 0;
            pass.IsChecked = false;
            code.Clear();
            mass.Clear();
            remain.SelectedIndex = 0;
            Filter();
        })))));
        var tabs = Tabs(("星系情报", gridInfo), ("洞口速查", finder));
        void Browse()
        {
            var key = q.Text.Trim();
            var s = db.SystemOf(key);
            if (s == null)
            {
                if (!db.Holes.Any(x => x.Code.Equals(key, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("输入 J 星系名、星系 ID 或洞口型号");
                code.Text = key;
                target.SelectedIndex = 0;
                pass.IsChecked = false;
                tabs.SelectedIndex = 1;
                Filter();
            }
            else
            {
                system = s;
                tabs.SelectedIndex = 0;
                intel.Children.Clear();
                activity.Text = "未读取";
                var bodies = db.Planets.GetValueOrDefault(s.Id) ?? [];
                planets.Show(bodies.OrderBy(p => p.Index));
                var sun = db.Suns.GetValueOrDefault(s.Id);
                solar.Show((db.Attributes.GetValueOrDefault(sun) ?? []).Select(x => new { 属性 = db.EffectNames.GetValueOrDefault(x.Key), 原始参数 = x.Value, 解读=EffectHint(db.EffectNames.GetValueOrDefault(x.Key),x.Key,x.Value), 属性ID = x.Key }));
                links.Show(scans.Where(x => x.星系 == s.Name));
                intel.Children.Add(Bar(Big(s.Name), H(Class(s.Class)), d.Do("复制名称", () => d.Copy(s.En))));
                intel.Children.Add(Strip(Metric("行星", Big(bodies.Count.ToString()), "颗"), Metric("确认信号", Big(scans.Count(x => x.星系 == s.Name && x.状态 == "手动确认").ToString()), "本地记录")));
                intel.Children.Add(H("天象效果"));
                intel.Children.Add(Label(sun > 0 ? db.Name(sun) : "无已知天象"));
                intel.Children.Add(Small("效果参数为宁静 SDE 原始值。固定洞无可靠官方对照，出口以本次探针记录为准。"));
                Recorded();
            }

            log.Remove(key);
            log.Insert(0, key);
            recent.Children.Clear();
            foreach (var old in log.Take(7))
                recent.Children.Add(d.Do(old, () =>
                {
                    q.Text = old;
                    Browse();
                }));
        }

        d.Body(tabs, Card(Bar("关键字", q, d.Do("查询", Browse, true), H("最近查询"), recent, d.Do("清空", () =>
        {
            log.Clear();
            recent.Children.Clear();
        })), 5));
        Filter();
        Browse();
        return d;
    }
}
