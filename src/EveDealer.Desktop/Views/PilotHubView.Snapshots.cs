using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using EveDealer.Core.Models;

namespace EveDealer.Desktop.Views;

internal sealed partial class PilotHubView
{
    internal static string State(IndustryJobRow j)=>j.Status switch
    {
        "ready"=>"可交付",
        "active" when DateTimeOffset.TryParse(j.EndDate,out var date) && date<=DateTimeOffset.UtcNow=>"可交付",
        "active" or "paused"=>"进行中",
        _=>"历史"
    };
    internal static string Activity(int id)=>id switch{1=>"制造",3=>"时间研究",4=>"材料研究",5=>"拷贝",7=>"逆向工程",8=>"发明",9 or 11=>"反应",_=>$"活动 {id}"};
    record Line(string A,string B,string Search,object?[] Cells,int Type=0,double? Value=null);

    internal static Style CenteredCell()
    {
        var cell=new Style(typeof(TextBlock),DataGridTextColumn.DefaultElementStyle);
        cell.Setters.Add(new Setter(MarginProperty,new Thickness(7,0,7,0)));
        cell.Setters.Add(new Setter(VerticalAlignmentProperty,VerticalAlignment.Center));
        cell.Setters.Add(new Setter(HorizontalAlignmentProperty,HorizontalAlignment.Stretch));
        cell.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,TextAlignment.Center));
        cell.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis));
        cell.Setters.Add(new Setter(ToolTipProperty,new Binding("Text"){RelativeSource=RelativeSource.Self}));
        return cell;
    }

    void Table(string summary,string[] columns,List<Line> rows,string[] first,string[] second,UIElement? extra=null,bool locations=false,ContentControl? target=null)
    {
        var root=new DockPanel();
        var top=new StackPanel();
        DockPanel.SetDock(top,Dock.Top);
        root.Children.Add(top);
        top.Children.Add(Text(summary,15,"SignalBrush"));
        if(extra!=null)
        {
            if(extra is Button)top.Children.Add(extra);
            else top.Children.Add(new Expander{Header=locations?"主要地点估值":page=="NPC 声望"?"吉他 4-4 中介费估算":"各角色槽位",IsExpanded=ActualHeight>=625,
                Content=locations?new ScrollViewer{Content=extra,MaxHeight=106,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}:extra});
        }
        var search=Search(page=="NPC 声望"?"名称、角色或对象 ID":"名称、角色或地点");
        if(page is "资产" or "蓝图" or "工业" or "市场订单" or "合同")
            Dealer.SystemSuggestions.Attach(search,s.Portal.Systems,mixed:true);
        var a=Options(first);
        var b=Options(second);
        var count=Text("");
        var current=0;
        var prev=new Button{Content="上一页",Margin=new(3)};
        var next=new Button{Content="下一页",Margin=new(3)};
        var tools=new WrapPanel{Children={a,b,Text("搜索"),search,prev,next,count}};
        if(first.Length==1)a.Visibility=Visibility.Collapsed;
        if(second.Length==1)b.Visibility=Visibility.Collapsed;
        top.Children.Add(tools);
        var grid=new DataGrid{IsReadOnly=true,AutoGenerateColumns=false,CanUserAddRows=false,CanUserDeleteRows=false,
            EnableRowVirtualization=true,EnableColumnVirtualization=true,HeadersVisibility=DataGridHeadersVisibility.Column,RowHeight=32,MinHeight=65};
        if(rows.Any(r=>r.Type>0))
        {
            grid.Columns.Add(new DataGridTemplateColumn{Width=36,CellTemplate=IconTemplate()});
            grid.LoadingRow+=(_,e)=>{if(e.Row.Item is Line r)e.Row.Tag=r.Type>0?s.GetIconImage(r.Type):null;};
        }
        var cell=CenteredCell();
        for(int n=0;n<columns.Length;n++)
        {
            var format=columns[n] switch
            {
                "单价" or "中心同向最优价（快照）" or "剩余 ISK" or "估值 ISK" or "费用 ISK" or "价格" or "报酬" or "抵押"
                    or "ISK / LP" or "按比率估值 ISK"=>"{0:#,##0.##}",
                "剩余" or "总量" or "数量" or "流程" or "剩余流程" or "忠诚点"=>"{0:N0}",
                "体积 m³" or "原始声望"=>"{0:#,##0.####}",
                _=>"{0}"
            };
            grid.Columns.Add(new DataGridTextColumn{Header=columns[n],ElementStyle=cell,Binding=new Binding($"Cells[{n}]"){
                TargetNullValue="—",StringFormat=format,ConverterCulture=System.Globalization.CultureInfo.InvariantCulture},CanUserSort=true,MaxWidth=390});
        }
        root.Children.Add(grid);
        const int limit=50;
        List<Line> filtered=rows;
        int sort=-1;
        bool reverse=false;
        void Display()
        {
            int pages=Math.Max(1,(filtered.Count+limit-1)/limit);
            current=Math.Clamp(current,0,pages-1);
            prev.IsEnabled=current>0; next.IsEnabled=current+1<pages;
            grid.ItemsSource=filtered.Skip(limit*current).Take(limit).ToList();
            count.Text=$"{filtered.Count:N0} 条   {current+1} / {pages}"+(locations?$"   已知 {filtered.Sum(x=>x.Value):N0} ISK":"");
        }
        CancellationTokenSource? filtering=null;
        bool resumeFilter=false;
        root.Unloaded+=(_,_)=>{resumeFilter=filtering!=null;filtering?.Cancel();};
        root.Loaded+=(_,_)=>{if(resumeFilter){resumeFilter=false;Filter();}};
        async void Filter()
        {
            filtering?.Cancel();
            using var stop=new CancellationTokenSource();
            filtering=stop;
            var token=stop.Token;
            string term=search.Text.Trim();
            string? left=a.SelectedIndex>0?a.SelectedItem as string:null;
            string? right=b.SelectedIndex>0?b.SelectedItem as string:null;
            int column=sort;
            bool descending=reverse;
            List<Line> Apply()
            {
                var source=rows.Where(x=>
                {
                    token.ThrowIfCancellationRequested();
                    return (left==null||x.A==left) && (right==null||x.B==right) && x.Search.Contains(term,StringComparison.OrdinalIgnoreCase);
                });
                if(column>=0)source=descending?source.OrderByDescending(x=>x.Cells[column]):source.OrderBy(x=>x.Cells[column]);
                return source.ToList();
            }
            try
            {
                if(rows.Count>1000)
                {
                    count.Text="正在筛选…";
                    await Task.Delay(120,token);
                    var result=await Task.Run(Apply,token);
                    token.ThrowIfCancellationRequested();
                    filtered=result;
                }
                else filtered=Apply();
                current=0;
                Display();
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(Exception){count.Text="筛选或排序失败，请重试。";}
            finally{if(filtering==stop)filtering=null;}
        }
        grid.Sorting+=(_,e)=>
        {
            e.Handled=true;
            int col=Array.IndexOf(columns,e.Column.Header as string);
            if(col<0)return;
            reverse=sort!=col||!reverse;sort=col;
            Filter();
            foreach(var other in grid.Columns)other.SortDirection=null;
            e.Column.SortDirection=reverse?System.ComponentModel.ListSortDirection.Descending:System.ComponentModel.ListSortDirection.Ascending;
        };
        prev.Click+=(_,_)=>{current--;Display();};
        next.Click+=(_,_)=>{current++;Display();};
        search.TextChanged+=(_,_)=>Filter();
        a.SelectionChanged+=(_,_)=>Filter();
        b.SelectionChanged+=(_,_)=>Filter();
        Display();
        (target??body).Content=root;
    }

    static DataTemplate IconTemplate()
    {
        var image=new FrameworkElementFactory(typeof(Image));
        image.SetBinding(Image.SourceProperty,new Binding("Tag"){RelativeSource=new RelativeSource(RelativeSourceMode.FindAncestor,typeof(DataGridRow),1)});
        return new DataTemplate{VisualTree=image};
    }
    static string[] OptionsFor(IEnumerable<string> values,string title)=>values.Distinct().Order().Prepend(title).ToArray();

    Action Snapshots(List<Person> people,long? selected,string tab,CancellationToken ct)
    {
        var store=s.Characters;
        var stamps=store.SnapshotTimes();
        var users=people.ToDictionary(x=>x.Id,x=>x.Name);
        string Name(long id)=>users.GetValueOrDefault(id,$"#{id}");
        var module=Module(tab);
        int available=people.Count(x=>stamps.ContainsKey((x.Id,module)));
        string known=$"已同步 {available}/{people.Count} 人";
        var rows=new List<Line>();
        if(tab=="资产")
        {
            var items=store.GetAssets(selected,"character");
            var ids=items.Select(x=>x.TypeId).Distinct().ToArray();
            using var conn=Open();
            using var cmd=conn.CreateCommand();
            cmd.CommandText="""
                SELECT t.type_id,COALESCE(NULLIF(t.name_zh,''),t.name_en),t.volume,
                       CASE WHEN p.average_price>0 THEN p.average_price WHEN p.adjusted_price>0 THEN p.adjusted_price END
                FROM active_item_types t LEFT JOIN market_prices p ON t.type_id=p.type_id
                WHERE t.type_id IN (SELECT value FROM json_each($ids))
                """;
            cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(ids));
            var prices=new Dictionary<int,double>();
            var names=new Dictionary<int,string>();
            var volume=new Dictionary<int,double>();
            using(var r=cmd.ExecuteReader())while(r.Read())
            {
                int id=r.GetInt32(0);
                names[id]=r.GetString(1); volume[id]=r.GetDouble(2);
                if(!r.IsDBNull(3))prices[id]=r.GetDouble(3);
            }
            var path=store.AssetPaths(items,[],names);
            foreach(var item in items)
            {
                ct.ThrowIfCancellationRequested();
                string name=names.GetValueOrDefault(item.TypeId,$"#{item.TypeId}")+item.BlueprintLabel;
                var loc=path("character",item.OwnerId,item.LocationId,item.LocationFlag).Display;
                double? price=!item.IsBlueprintCopy&&prices.TryGetValue(item.TypeId,out var v)?v:null;
                double? value=price*item.Quantity;
                string owner=Name(item.OwnerId);
                rows.Add(new(loc.Split(" / ",2)[0],owner,$"{owner} {name} {loc} {item.TypeId}",
                    [name,item.Quantity,MathRound(price),MathRound(value),volume.TryGetValue(item.TypeId,out var m)?Math.Round(m*item.Quantity,2):null,owner,loc],item.TypeId,value));
            }
            rows.Sort((l,r)=>Nullable.Compare(r.Value,l.Value));
            var places=rows.GroupBy(r=>r.A).Select(g=>(Name:g.Key,Value:g.Sum(x=>x.Value??0))).OrderByDescending(g=>g.Value).ToList();
            var stale=people.Count(u=>stamps.GetValueOrDefault((u.Id,"assets.failed"))>0);
            string header=$"{known}   ·   {places.Count} 处   ·   已知 {rows.Sum(x=>x.Value):N0} ISK   ·   未计价 {rows.Count(x=>x.Value==null)} 行（含拷贝图）"+(stale>0?$"   ·   {stale} 人最近同步失败，沿用快照":"");
            return ()=>
            {
                var graph=new WrapPanel();
                foreach(var p in places.Take(4))graph.Children.Add(Card(new StackPanel{Children={Text(p.Name),Text($"{p.Value:N0} ISK",14,"SignalBrush"),Bar(p.Value,places[0].Value)}},202));
                Table(header,["物品","数量","单价","估值 ISK","体积 m³","角色","地点 / 容器"],rows,
                    places.Select(x=>x.Name).Prepend("全部地点").ToArray(),OptionsFor(rows.Select(r=>r.B),"全部角色"),graph,true);
            };
        }
        if(tab=="蓝图")
        {
            var bp=store.GetBlueprints(selected,"character");
            var names=s.IndustryStore.ShipNames(bp.Select(x=>x.TypeId).Distinct().ToArray());
            var path=store.AssetPaths(store.GetAssets(selected,"character"),bp.Select(x=>x.LocationId),names);
            foreach(var x in bp)
            {
                var kind=x.Quantity==-2||x.Runs>=0?"拷贝图":"原图";
                var place=path("character",x.OwnerId,x.LocationId,x.LocationFlag).Display;
                var name=names.GetValueOrDefault(x.TypeId,$"#{x.TypeId}");
                rows.Add(new(kind,Name(x.OwnerId),$"{name} {x.TypeId} {Name(x.OwnerId)} {place}",
                    [name,kind,x.MaterialEfficiency,x.TimeEfficiency,kind=="原图"?null:x.Runs,Math.Max(1,x.Quantity),Name(x.OwnerId),place],x.TypeId));
            }
            return ()=>Table($"{known}   ·   原图 {rows.Count(r=>r.A=="原图")}   ·   拷贝图 {rows.Count(r=>r.A=="拷贝图")}",
                ["蓝图","类型","ME","TE","剩余流程","数量","持有人","位置"],rows,["全部蓝图","原图","拷贝图"],OptionsFor(rows.Select(x=>x.B),"全部角色"));
        }
        var slots=new List<(string Name,List<(string Label,int Count,int? Total)> Bars)>();
        var skills=people.ToDictionary(u=>u.Id,u=>store.GetSkills(u.Id).ToDictionary(k=>k.SkillId,k=>k.ActiveLevel));
        FrameworkElement Capacity()
        {
            var wrap=new WrapPanel();
            foreach(var slot in slots)
            {
                var panel=new StackPanel{Children={Text(slot.Name,15,"SignalBrush")}};
                foreach(var bar in slot.Bars)
                {
                    panel.Children.Add(Text($"{bar.Label}    {bar.Count} / {bar.Total?.ToString()??"未知"}"));
                    panel.Children.Add(Bar(bar.Count,bar.Total??0,bar.Count>=bar.Total?"SignalBrush":"ProgressBrush"));
                }
                wrap.Children.Add(Card(panel,186));
            }
            return new ScrollViewer{Content=wrap,MaxHeight=tab=="工业"?157:90,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        }
        if(tab=="工业")
        {
            var jobs=store.GetIndustryJobs(selected,"character");
            var types=s.IndustryStore.ShipNames(jobs.Select(x=>x.ProductTypeId??x.BlueprintTypeId).Distinct().ToArray());
            var places=store.GetUniverseNames(jobs.Select(x=>x.FacilityId));
            int today=0;
            foreach(var j in jobs)
            {
                var state=State(j);
                var type=j.ProductTypeId??j.BlueprintTypeId;
                var name=types.GetValueOrDefault(type,$"#{type}");
                var place=places.GetValueOrDefault(j.FacilityId,$"#{j.FacilityId}");
                DateTimeOffset? end=DateTimeOffset.TryParse(j.EndDate,out var dt)?dt:null;
                if(end?.UtcDateTime.Date==DateTime.UtcNow.Date && j.Status is "delivered" or "ready" or "active" && end<=DateTimeOffset.UtcNow)today++;
                rows.Add(new(state,Activity(j.ActivityId),$"{name} {type} {Name(j.OwnerId)} {place}",
                    [name,Activity(j.ActivityId),state=="可交付"?state:IndustryJobsView.GetStatusLabel(j.Status),j.Runs+j.RunNote,Name(j.OwnerId),j.CostKnown?j.Cost:null,place,When(end),j.Status=="active"?Left(end):"—"],type));
            }
            foreach(var u in people.Where(u=>stamps.ContainsKey((u.Id,module))))
            {
                var k=skills[u.Id];
                var occupied=jobs.Where(j=>j.OwnerId==u.Id && State(j)!="历史").ToArray();
                (string,int,int?) Slot(string label,int key,int advanced,params int[] acts)=>
                    (label,occupied.Count(x=>acts.Contains(x.ActivityId)),stamps.ContainsKey((u.Id,"skills"))?1+k.GetValueOrDefault(key)+k.GetValueOrDefault(advanced):null);
                slots.Add((u.Name,[Slot("制造",3387,24625,1),Slot("科研",3406,24624,3,4,5,7,8),Slot("反应",45748,45749,9,11)]));
            }
            return ()=>Table($"{known}   ·   进行中 {rows.Count(r=>r.A=="进行中")}   ·   可交付 {rows.Count(r=>r.A=="可交付")}   ·   今日到期 {today}（UTC）",
                ["产品 / 蓝图","活动","状态","流程","角色","费用 ISK","设施","结束 UTC","剩余"],rows,["全部任务","进行中","可交付","历史"],OptionsFor(rows.Select(x=>x.B),"全部活动"),Capacity());
        }
        var orders=store.GetCharacterOrders(selected).Where(x=>!x.IsCorporation).ToList();
        var itemsById=s.IndustryStore.ShipNames(orders.Select(x=>x.TypeId).Distinct().ToArray());
        var locations=store.GetUniverseNames(orders.Select(x=>x.LocationId));
        var benchmarks=new Dictionary<(int Region,int Type,bool Buy),double>();
        using(var conn=Open())
        using(var cmd=conn.CreateCommand())
        {
            // Hub snapshots are the only source here. Exclude the selected pilots' active orders.
            cmd.CommandText="""
                SELECT region_id,type_id,is_buy,CASE WHEN is_buy=1 THEN MAX(price) ELSE MIN(price) END
                FROM hub_orders
                WHERE region_id IN (SELECT value FROM json_each($regions))
                  AND type_id IN (SELECT value FROM json_each($types))
                  AND order_id NOT IN (SELECT value FROM json_each($mine)) AND qty>0
                GROUP BY region_id,type_id,is_buy
                """;
            var live=orders.Where(x=>x.State=="active").ToList();
            cmd.Parameters.AddWithValue("$regions",System.Text.Json.JsonSerializer.Serialize(live.Select(o=>o.RegionId).Distinct()));
            cmd.Parameters.AddWithValue("$types",System.Text.Json.JsonSerializer.Serialize(live.Select(o=>o.TypeId).Distinct()));
            cmd.Parameters.AddWithValue("$mine",System.Text.Json.JsonSerializer.Serialize(live.Select(o=>o.OrderId)));
            using var r=cmd.ExecuteReader();
            while(r.Read())benchmarks[(r.GetInt32(0),r.GetInt32(1),r.GetBoolean(2))]=r.GetDouble(3);
        }
        var active=orders.Where(o=>o.State=="active").ToLookup(o=>o.CharacterId);
        foreach(var u in people.Where(u=>stamps.ContainsKey((u.Id,module))))
        {
            var k=skills[u.Id];
            int capacity=5+4*k.GetValueOrDefault(3443)+8*k.GetValueOrDefault(3444)+16*k.GetValueOrDefault(16596)+32*k.GetValueOrDefault(18580);
            slots.Add((u.Name,[("个人订单",active[u.Id].Count(),stamps.ContainsKey((u.Id,"skills"))?capacity:null)]));
        }
        foreach(var o in orders)
        {
            var name=itemsById.GetValueOrDefault(o.TypeId,$"#{o.TypeId}");
            var place=locations.GetValueOrDefault(o.LocationId,$"#{o.LocationId}");
            var side=o.IsBuyOrder?"买入":"卖出";
            var state=o.State=="active"?"当前":"历史";
            var sum=o.Price*o.VolumeRemain;
            double? benchmark=state=="当前" && benchmarks.TryGetValue((o.RegionId,o.TypeId,o.IsBuyOrder),out var best)?best:null;
            var label=WealthView.StateLabel(o.State);
            rows.Add(new(state,side,$"{name} {o.TypeId} {Name(o.CharacterId)} {place} {label} {o.State}",
                [name,side,label,o.Price,benchmark,o.VolumeRemain,o.VolumeTotal,MathRound(sum),Name(o.CharacterId),place,
                 DateTimeOffset.TryParse(o.Issued,out var date)?When(date.AddDays(o.Duration)):"—"],o.TypeId,sum));
        }
        double Total(string side)=>rows.Where(r=>r.A=="当前"&&r.B==side).Sum(r=>r.Value??0);
        return ()=>Table($"{known}   ·   当前 {rows.Count(x=>x.A=="当前")} 单   ·   历史 {rows.Count(x=>x.A=="历史")} 单   ·   买入 {Total("买入"):N0}   ·   卖出 {Total("卖出"):N0} ISK",
            ["物品","方向","状态","单价","中心同向最优价（快照）","剩余","总量","剩余 ISK","角色","地点","到期 UTC"],rows,["全部状态","当前","历史"],["全部方向","买入","卖出"],Capacity());
    }

    static double? MathRound(double? n)=>n is {} amount ? Math.Round(amount,2) : null;
}
