using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using EveDealer.Core.Services;
using Totals=EveDealer.Core.Services.BattleReports.Totals;

namespace EveDealer.Desktop.Views;

internal partial class BattleComparison : UserControl
{
    static readonly Brush LossTint=new SolidColorBrush(Color.FromArgb(32,235,64,64));
    static BattleComparison()=>LossTint.Freeze();
    sealed record Option(int Id,string Label);
    internal sealed record Entry(string Name,string Sub,string Number,string More,ImageSource? Icon,string Tip,
        decimal Ratio=0,bool Lost=false,int Depth=0,Loss? Event=null,string? Org=null,long PilotId=0,int ShipId=0)
    {
        public GridLength Filled=>new((double)Math.Clamp(Ratio,0,1),GridUnitType.Star);
        public GridLength Remaining=>new(1-Filled.Value,GridUnitType.Star);
        public Brush Tint=>Lost?LossTint:Brushes.Transparent;
        public Thickness Indent=>new(Depth*7,0,0,0);
    }
    internal sealed record Pair(Entry? A,Entry? B);
    sealed record Score(string Title,string Costs,string Damage,Brush Color,decimal? Efficiency)
    {
        public GridLength Filled=>new((double)(Efficiency??0),GridUnitType.Star);
        public GridLength Remaining=>new(1-Filled.Value,GridUnitType.Star);
    }
    readonly BattleReports report;
    readonly BattleSides sides;
    readonly Dictionary<long,string> names;
    readonly Dictionary<int,string> ships,groups,stars;
    readonly Dictionary<int,ImageSource> icons;
    readonly Dictionary<long,ImageSource?> logos;
    readonly int[] available;
    string query="";
    bool changing;
    Entry? selected;
    internal Loss? Target {get;private set;}
    internal string? MoveOrganization {get;private set;}

    internal BattleComparison(BattleReports report,BattleSides sides,Dictionary<long,string> names,
        Dictionary<int,string> ships,Dictionary<int,ImageSource> icons,Dictionary<int,string> groups,
        Dictionary<int,string> stars,Dictionary<long,ImageSource?> logos)
    {
        this.report=report;this.sides=sides;this.names=names;this.ships=ships;this.groups=groups;
        this.icons=icons;this.stars=stars;this.logos=logos;
        InitializeComponent();
        available=report.Teams.Keys.Where(id=>id>=0).OrderBy(id=>id==0?6:id).ToArray();
        LeftSide.ItemsSource=RightSide.ItemsSource=available.Select(i=>new Option(i,sides.Labels[i])).ToArray();
        LeftSide.DisplayMemberPath=RightSide.DisplayMemberPath="Label";
        LeftSide.SelectedIndex=available.Length>0?0:-1;
        RightSide.SelectedIndex=available.Length>1?1:-1;
        LeftSide.IsEnabled=RightSide.IsEnabled=available.Length>1;
        if(available.Length<2)ScoreB.Visibility=RightSide.Visibility=Visibility.Hidden;
        if(available.Length==0)ScoreA.Visibility=LeftSide.Visibility=Visibility.Hidden;
        foreach(var mode in new[]{Involved,Summary,Timeline,Damage,Composition})
            mode.Checked+=(_,_)=>ChangeMode();
        foreach(var box in new[]{LeftSide,RightSide,LeftGroup,RightGroup,LeftMetric,RightMetric})
            box.SelectionChanged+=(_,e)=>{
                if(changing)return;
                changing=true;
                if((box==LeftSide||box==RightSide) && LeftSide.SelectedIndex==RightSide.SelectedIndex && e.RemovedItems.Count>0)
                    (box==LeftSide?RightSide:LeftSide).SelectedItem=e.RemovedItems[0];
                changing=false;
                Render(changed:box);
            };
        foreach(var list in new[]{LeftRows,RightRows})
            list.SelectionChanged+=(_,_)=>{
                if(list.SelectedItem is not Entry entry)return;
                (list==LeftRows?RightRows:LeftRows).SelectedItem=null;
                SelectEntry(entry);
            };
        Rows.SelectionChanged+=(_,_)=>{
            if(Rows.SelectedItem is Pair p)SelectEntry(p.A??p.B);
        };
        Rows.PreviewKeyDown+=(_,e)=>{
            if(Rows.SelectedItem is not Pair row)return;
            if(e.Key==Key.Enter){Jump();e.Handled=true;}
            if(e.Key is Key.Left or Key.Right){SelectEntry(e.Key==Key.Left?row.A??row.B:row.B??row.A);e.Handled=true;}
        };
        Rows.PreviewMouseLeftButtonDown+=(_,e)=>{
            if(e.OriginalSource is FrameworkElement{DataContext:Entry row})
            {
                if(ItemsControl.ContainerFromElement(Rows,(DependencyObject)e.OriginalSource) is ListBoxItem item)
                    item.IsSelected=true;
                SelectEntry(row);
                if(e.ClickCount==2 && row.Event!=null){e.Handled=true;Jump();}
            }
        };
        Locate.Click+=(_,_)=>Jump();
        Reassign.Click+=(_,_)=>{MoveOrganization=selected?.Org??"";Window.GetWindow(this)?.Close();};
        ChangeMode();
    }

    void SelectEntry(Entry? e)
    {
        selected=e;
        Locate.IsEnabled=e?.Event!=null;
        Reassign.Content=e?.Org!=null?"改派所选组织":"势力划分";
        Detail.Text=e?.Tip??(Timeline.IsChecked==true?"按 UTC 秒排序，仅同秒并排 · 双击战损定位 3D，左右键切换同秒记录。":
            Summary.IsChecked==true?"两栏独立滚动 · 损失只列有战损的舰型，伤害只列有攻击记录的舰型，参战列出全部。":
            "两栏独立滚动 · 选择行查看详情 · 红底表示有战损 · 缺价时不计算效率。");
    }

    void Jump()
    {
        if(selected?.Event is not {} loss)return;
        Target=loss;
        Window.GetWindow(this)?.Close();
    }

    void ChangeMode()
    {
        changing=true;
        foreach(var group in new[]{LeftGroup,RightGroup})
        {
            group.ItemsSource=Composition.IsChecked==true?new[]{"联盟","军团","成员"}:new[]{"舰型","舰船组"};
            group.SelectedIndex=0;
            bool show=Summary.IsChecked==true||Composition.IsChecked==true;
            group.Visibility=show && available.Length>(group==LeftGroup?0:1)?Visibility.Visible:Visibility.Collapsed;
        }
        foreach(var metric in new[]{LeftMetric,RightMetric})
        {
            metric.ItemsSource=new[]{"损失","伤害","参战"};
            metric.SelectedIndex=0;
            metric.Visibility=Summary.IsChecked==true && available.Length>(metric==LeftMetric?0:1)?Visibility.Visible:Visibility.Collapsed;
        }
        changing=false;
        Render();
    }

    string Owner(long id)=>id>0?names.GetValueOrDefault(id)??$"#{id}":"—";
    string Ship(int id)=>id>0?ships.GetValueOrDefault(id)??$"#{id}":"未提供船型";
    static string Value(Totals r)=>r.Priced==r.Losses?r.Value.ToString("N0"):r.Priced==0?"未知":$"已知 {r.Value:N0}";
    internal static string Output(Totals r)=>r.MissingOut==0?r.Dealt.ToString("N0"):r.KnownOut==0?"未知":$"已知 {r.Dealt:N0}";
    internal static string Taken(Totals r)=>r.MissingIn==0?r.Taken.ToString("N0"):r.Losses==r.MissingIn?"未知":$"已知 {r.Taken:N0}";
    static decimal Share(Totals r,Totals team,bool damage)=>damage
        ?team.MissingOut==0 && team.Dealt>0?r.Dealt/team.Dealt:0
        :team.Losses==team.Priced && team.Value>0?r.Value/team.Value:0;
    static string Percent(Totals r,Totals team)=>team.MissingOut==0 && team.Dealt>0?Share(r,team,true).ToString("P1"):"—";
    Score? Header(int side,int other)
    {
        if(!report.Teams.TryGetValue(side,out var t))return null;
        var efficiency=other>=0?BattleReports.Efficiency(t,report.Teams[other]):null;
        return new($"{sides.Labels[side]}   {t.Pilots.Count:N0} 人    ·    损失 {t.Losses:N0} 条",
            $"损失 {Value(t)} ISK    效率 {efficiency?.ToString("P1")??"—"}",
            $"输出 {Output(t)}    其中对建筑 {(t.UnknownTarget?"未知":t.StructureDamage.ToString("N0"))}",
            BattlePlot.Palette[side],efficiency);
    }

    bool Match(string text)=>text.Contains(query,StringComparison.OrdinalIgnoreCase);
    IEnumerable<Entry> Entries(int side,int group,int metric)
    {
        if(side<0)yield break;
        var team=report.Teams[side];
        if(Summary.IsChecked==true)
        {
            var all=group==0?report.Fleet:report.Groups;
            bool damage=metric==1,attendance=metric==2;
            foreach(var ((_,type),r) in all.Where(p=>p.Key.Item1==side &&
                (attendance || (damage?p.Value.Participations>0:p.Value.Losses>0)))
                .OrderByDescending(p=>attendance?p.Value.Pilots.Count:damage?p.Value.Dealt:p.Value.Value)
                .ThenByDescending(p=>damage?p.Value.Participations:p.Value.Losses)
                .ThenByDescending(p=>p.Value.Pilots.Count).ThenBy(p=>p.Key.Item2))
            {
                string title=group==0?Ship(type):groups.GetValueOrDefault(type)??(type>0?$"舰船组 #{type}":"未知组");
                string tip=$"{title} · {type} · {r.Pilots.Count:N0} 人 · 损失 {r.Losses:N0} 条 · {Value(r)} ISK · 输出 {Output(r)}";
                if(!Match(tip))continue;
                string loss=r.Losses>0?$"损失 {r.Losses:N0} 条":"无战损";
                var ratio=attendance?(team.Pilots.Count==0?0:(decimal)r.Pilots.Count/team.Pilots.Count):Share(r,team,damage);
                yield return new(title,attendance?loss:$"{r.Pilots.Count:N0} 人 · {loss}",
                    attendance?$"{r.Pilots.Count:N0} 人":damage?Output(r):Value(r),
                    attendance?$"输出 {Output(r)}":damage?$"输出 {Percent(r,team)}":r.Priced<r.Losses?$"缺价 {r.Losses-r.Priced} 条 · ISK":"ISK",
                    group==0?icons.GetValueOrDefault(type):null,tip,ratio,r.Losses>0,ShipId:group==0?type:0);
            }
            yield break;
        }
        bool byDamage=Damage.IsChecked==true;
        var members=report.Members.Where(p=>p.Key.Side==side);
        if(Composition.IsChecked==true)
        {
            var filtered=members.Where(p=>query.Length==0 || Match($"{Owner(p.Key.Character)} {p.Key.Character} {Owner(p.Value.Corporation)} {Owner(p.Value.Alliance)}"));
            foreach(var alliance in filtered.GroupBy(p=>p.Value.Alliance).OrderByDescending(g=>g.Count()))
            {
                long aid=alliance.Key;
                string name=aid>0?Owner(aid):"无联盟";
                var share=(decimal)alliance.Count()/team.Pilots.Count;
                yield return new(name,"联盟",$"{alliance.Count():N0} 人",$"{share:P1}",logos.GetValueOrDefault(aid),
                    aid>0?$"{name} · 联盟 #{aid}":name,share,Org:aid>0?$"联盟 #{aid}":null);
                if(group<1)continue;
                foreach(var corp in alliance.GroupBy(p=>p.Value.Corporation).OrderByDescending(g=>g.Count()))
                {
                    long cid=corp.Key;
                    var corpShare=(decimal)corp.Count()/team.Pilots.Count;
                    yield return new(Owner(cid),"军团",$"{corp.Count():N0} 人",$"{corpShare:P1}",logos.GetValueOrDefault(cid),
                        $"{name} / {Owner(cid)} · 军团 #{cid}",corpShare,Depth:1,Org:aid>0?$"联盟 #{aid}":cid>0?$"军团 #{cid}":null);
                    if(group<2)continue;
                    foreach(var (k,r) in corp.OrderByDescending(p=>p.Value.Dealt))
                        yield return Pilot(k.Character,r,2);
                }
            }
            yield break;
        }
        foreach(var (key,r) in members.OrderByDescending(p=>byDamage?p.Value.Dealt:p.Value.Value)
            .ThenByDescending(p=>byDamage?p.Value.Participations:p.Value.Losses)
            .ThenByDescending(p=>byDamage?p.Value.Value:p.Value.Dealt).ThenBy(p=>p.Key.Character))
        {
            var row=Pilot(key.Character,r,0);
            if(Match(row.Tip))yield return row;
        }
        Entry Pilot(long id,Totals r,int depth)
        {
            int type=r.Ships.Count==0?0:r.Ships.Min();
            var ship=type>0?string.Join("、",r.Ships.Order().Select(Ship)):Ship(0);
            var owner=r.Alliance>0?r.Alliance:r.Corporation;
            string loss=Value(r);
            string damageText=Output(r);
            string tip=$"{Owner(id)} #{id} · {Owner(r.Alliance)} / {Owner(r.Corporation)} · {ship} · 输出 {damageText} · 承伤 {Taken(r)} · 参与 {r.Participations} · 损失 {r.Losses} 条，{loss} ISK";
            string subtitle=ship+(owner>0?$" · {Owner(owner)}":"");
            return new(Owner(id),subtitle,byDamage?damageText+" 输出":r.Losses==0?"无战损":loss+" ISK",
                byDamage?$"{Percent(r,team)} · 参与 {r.Participations}":$"输出 {damageText} · 参与 {r.Participations}",
                icons.GetValueOrDefault(type),tip,
                Share(r,team,byDamage),r.Losses>0,depth,Org:owner>0?r.Alliance>0?$"联盟 #{owner}":$"军团 #{owner}":null,
                PilotId:id,ShipId:type);
        }
    }

    // Timeline is sorted on import. Use two small, reusable buckets for one UTC second.
    IEnumerable<Pair> Events(int a,int b)
    {
        var left=new List<Entry>();
        var right=new List<Entry>();
        long second=long.MinValue;
        foreach(var (side,k) in report.Timeline)
        {
            if(side!=a && side!=b)continue;
            long at=k.Time.ToUnixTimeSeconds();
            if(at!=second)
            {
                foreach(var pair in Pairs())yield return pair;
                left.Clear();
                right.Clear();
                second=at;
            }
            var p=k.Victim;
            string ship=Ship(p.Ship),system=stars.GetValueOrDefault(k.SystemId)??$"#{k.SystemId}";
            string who=p.Character>0?Owner(p.Character):Owner(p.Corporation);
            string amount=k.Value?.ToString("N0")??"未知";
            var utc=k.Time.UtcDateTime;
            string tip=$"{utc:yyyy-MM-dd HH:mm:ss} UTC · {system} #{k.SystemId} · {who} · {ship} · {amount} ISK · 承伤 {(p.DamageKnown?p.Damage.ToString("N0"):"未知")} · 邮件 #{k.Id}";
            if(!Match(tip))continue;
            (side==a?left:right).Add(new Entry(who,$"{ship} · {system}",$"{utc:MM-dd HH:mm:ss}",amount+" ISK",
                icons.GetValueOrDefault(p.Ship),tip,Event:k,Org:p.Org!=""?p.Org:null,PilotId:p.Character,ShipId:p.Ship));
        }
        foreach(var pair in Pairs())yield return pair;

        IEnumerable<Pair> Pairs()
        {
            for(int i=0;i<Math.Max(left.Count,right.Count);i++)
                yield return new(i<left.Count?left[i]:null,i<right.Count?right[i]:null);
        }
    }

    internal void Render(string? search=null,ComboBox? changed=null)
    {
        if(search==query)
        {
            // The outer details tab was closed. Restore the top without rebuilding every entry.
            foreach(var list in new[]{Rows,LeftRows,RightRows})
            {
                if(list.Items.Count==0)continue;
                list.SelectedIndex=-1;
                list.ScrollIntoView(list.Items[0]);
            }
            SelectEntry(null);
            return;
        }
        if(search!=null)query=search;
        int a=LeftSide.SelectedIndex<0?-1:available[LeftSide.SelectedIndex];
        int b=RightSide.SelectedIndex<0?-1:available[RightSide.SelectedIndex];
        if(changed==null || changed==LeftSide || changed==RightSide)
        {
            ScoreA.Content=a>=0?Header(a,b):null;
            ScoreB.Content=b>=0?Header(b,a):null;
        }
        bool timeline=Timeline.IsChecked==true;
        Rows.Visibility=timeline?Visibility.Visible:Visibility.Collapsed;
        Independent.Visibility=timeline?Visibility.Collapsed:Visibility.Visible;
        if(timeline)
        {
            LeftRows.ItemsSource=RightRows.ItemsSource=null;
            Reset(Rows,Events(a,b).ToArray());
        }
        else
        {
            Rows.ItemsSource=null;
            if(changed!=RightGroup && changed!=RightMetric)
                SetSide(a,LeftRows,LeftGroup,LeftMetric,EmptyLeft);
            if(changed!=LeftGroup && changed!=LeftMetric)
                SetSide(b,RightRows,RightGroup,RightMetric,EmptyRight);
        }
        Empty.Visibility=timeline && Rows.Items.Count==0?Visibility.Visible:Visibility.Collapsed;
        SelectEntry((LeftRows.SelectedItem??RightRows.SelectedItem) as Entry);

        static void Reset(ListBox list,Array rows)
        {
            list.SelectedIndex=-1;
            list.ItemsSource=rows;
            if(rows.Length>0)list.ScrollIntoView(list.Items[0]);
        }
        void SetSide(int side,ListBox list,ComboBox group,ComboBox metric,TextBlock empty)
        {
            Reset(list,Entries(side,group.SelectedIndex,metric.SelectedIndex).ToArray());
            empty.Visibility=list.Items.Count==0?Visibility.Visible:Visibility.Collapsed;
            empty.Text=side<0?"没有可对照的阵营":query.Length!=0?"本方无匹配记录":
                Summary.IsChecked!=true?"本方无角色记录":metric.SelectedIndex==0?"本方无战损，可切换到“参战”":
                metric.SelectedIndex==1?"本方无攻击记录":"本方无舰型记录";
        }
    }
}
