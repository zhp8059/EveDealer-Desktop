using System.Text.RegularExpressions;

namespace Dealer.TQ;
public sealed partial class Wormholes() : Module("wormholes", "虫洞查询", "03 导航")
{
    public record Transit(string 洞口, string 目标, long 单次上限kg, long 稳定总质量kg, long 寿命分钟, long 再生参数, string 通行判断, string 按剩余质量估算);
    public record Activity(int SystemId, int ShipKills, int PodKills, int NpcKills);
    public record Recent(string 查询内容);
    public record Scan(string 星系, string 信号, string 类型, string 目标, string 最后确认UTC, string 状态);
    public static string Class(int n) => n switch
    {
        >= 1 and <= 6 => "C" + n,
        7 => "高安",
        8 => "低安",
        9 => "零安",
        12 => "席拉",
        13 => "C13",
        >= 14 and <= 18 => "漂泊者 " + n,
        25 => "波赫文",
        > 0 => "类别 " + n,
        _ => "未知"
    };
    public static Transit CheckHole(Hole h, decimal? mass, decimal lower, decimal upper)
    {
        if (mass <= 0 || lower < 0 || upper > 1 || lower > upper)
            throw new ArgumentException("请检查舰船质量与剩余区间。");
        string result = h.MaxJump <= 0 || mass == null ? "待核" : mass > h.MaxJump ? "超过单次上限" : "满足单次质量限制";
        string estimate = h.Stable <= 0 || mass == null || h.MaxJump <= 0 ? "未知" : mass > h.MaxJump ? "0" : $"{Math.Floor(h.Stable * lower / mass.Value):N0} – {Math.Floor(h.Stable * upper / mass.Value):N0} 次";
        return new(h.Code, Class(h.Target), h.MaxJump, h.Stable, h.Lifetime, h.Regeneration, result, estimate);
    }

    public static List<Scan> ReadScan(string system, string text, IEnumerable<Scan> previous, DateTimeOffset now)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in text.Split('\n'))
        {
            var m = Regex.Match(line.Trim(), @"^([A-Za-z]{3}-\d{3})(?:\s|$)");
            if (m.Success && (line.Contains("虫洞") || line.Contains("wormhole", StringComparison.OrdinalIgnoreCase) || m.Groups[1].Value.Length == line.Trim().Length))
                set.Add(m.Groups[1].Value.ToUpperInvariant());
        }

        if (set.Count == 0)
            throw new ArgumentException("没有识别到虫洞信号。请粘贴探针结果或每行填写一个 ABC-123。");
        var result = previous.Where(x => x.星系 != system || !set.Contains(x.信号)).Select(x => x.星系 == system ? x with { 状态 = "本次未出现 · 待复核" } : x).ToList();
        foreach (var sig in set)
        {
            var old = previous.FirstOrDefault(x => x.星系 == system && x.信号 == sig);
            result.Add(new(system, sig, old?.类型 ?? "未知", old?.目标 ?? "未知", Utc(now), "已扫描 · 出口需复核"));
        }

        return result;
    }

    internal Desk Advanced(Context c)
    {
        var d = new Desk(c, this, "使用宁静静态库。洞口型号只能说明目标类别，不代表当前有连接。");
        var db = c.Db;
        var q = Field("J104859", 170);
        var filter = Field("", 116);
        var hull = Field("裂谷级", 134);
        var mass = Field("", 124);
        var band = Pick(new[] { "全新 · 标称", "多于一半", "10% 到一半", "低于 10%", "未知" }, 135, 4);
        var grid = Table();
        var systems = Table();
        var recent = Table();
        var sightings = Table();
        var log = c.List<Scan>("wormholes");
        var seen = c.List<string>("wh-recent");
        var detail = Label("", 16, "#114B91", true);
        var activity = Label("活动记录仅显示 ESI 对应星系的实际返回值。");
        var input = Lines("", 114);
        var dest = Field("", 130);
        var code = Field("", 90);
        var ships = Table();
        var tabs = Tabs(("星系情报", Stack(systems, detail, activity)), ("洞口速查", grid), ("舰船质量", ships), ("扫描记录", Stack(sightings, input)), ("最近查询", recent));
        void ScanRows() => sightings.Show(log);
        ScanRows();
        void Browse()
        {
            string key = q.Text.Trim();
            var s = db.SystemOf(key);
            string target = filter.Text.Trim();
            var range = band.SelectedIndex switch
            {
                0 => (1m, 1m),
                1 => (.5m, 1m),
                2 => (.1m, .5m),
                3 => (0m, .1m),
                _ => (0m, 1m)};
            decimal? kg = mass.Text.Trim() != "" ? Num(mass, 1) : db.Find(hull.Text)is { Category: 6 } ship ? ship.Mass : null;
            var hole = db.Holes.Find(h => h.Code.Equals(key, StringComparison.OrdinalIgnoreCase));
            var hits = db.Holes.Where(h => (target.Length == 0 || Class(h.Target).Contains(target, StringComparison.OrdinalIgnoreCase)) && (s != null || key == "" || h.Code.Contains(key, StringComparison.OrdinalIgnoreCase))).OrderBy(h => h.Code).ToArray();
            grid.Show(hits.Select(h => CheckHole(h, kg, range.Item1, range.Item2)));
            var matches = db.Systems.Values.Where(x => s != null ? x.Id == s.Id : x.Id >= 31000000 && (x.En.Contains(key, StringComparison.OrdinalIgnoreCase) || x.Name.Contains(key, StringComparison.OrdinalIgnoreCase))).Take(300);
            systems.Show(matches.Select(x => new { 星系 = x.Name, 英文 = x.En, 类别 = Class(x.Class), 天象 = db.Suns.TryGetValue(x.Id, out var sun) ? db.Name(sun) : "无已知天象", 星域 = db.Regions.GetValueOrDefault(x.Region), 编号 = x.Id }));
            detail.Text = s != null ? $"{s.Name}   ·   {Class(s.Class)}   ·   " + (db.Suns.TryGetValue(s.Id, out int effect) ? db.Name(effect) : "无已知天象") : "支持 J 星系名、星系 ID 和洞口编号";
            activity.Text = "未查询活动。未提供的固定连接与实时出口不推断。";
            ships.Show(db.Items.Values.Where(x => x.Category == 6 && x.Listed && x.Mass > 0 && (x.Name.Contains(hull.Text) || x.En.Contains(hull.Text, StringComparison.OrdinalIgnoreCase))).Take(150).Select(x => new { 舰船 = x.Name, 英文 = x.En, 空船质量kg = x.Mass, 类型ID = x.Id }));
            tabs.SelectedIndex = s != null || key.StartsWith("J", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            if (key != "" && (s != null || hole != null))
            {
                seen.Remove(key);
                seen.Insert(0, key);
                recent.Show(seen.Take(30).Select(x => new Recent(x)));
            }

            d.Say(key.Equals("K162", StringComparison.OrdinalIgnoreCase) ? "K162 为出口标记，仅凭该编号无法判断入口参数。" : $"匹配 {hits.Length} 种洞口   ·   舰船质量 {Money(kg)} kg   ·   估算不保证剩余次数，未计其他通过者、质量波动或装配变化。");
        }

        void Scan()
        {
            var s = db.SystemOf(q.Text) ?? throw new ArgumentException("请先指定扫描所在星系");
            var rows = ReadScan(s.Name, input.Text, log, DateTimeOffset.UtcNow);
            log.Clear();
            log.AddRange(rows);
            ScanRows();
            tabs.SelectedIndex = 3;
        }

        recent.MouseDoubleClick += (_, _) =>
        {
            if (recent.SelectedItem is Recent r)
            {
                q.Text = r.查询内容;
                d.Run(_ =>
                {
                    Browse();
                    return Task.CompletedTask;
                });
            }
        };
        var panel = (DockPanel)((TabItem)tabs.Items[3]).Content;
        panel.Children.Insert(0, Top(Bar(d.Do("解析下方扫描结果", Scan), "洞口", code, "出口星系", dest, d.Do("更新选中信号", () =>
        {
            if (sightings.SelectedItem is not Scan r)
                throw new ArgumentException("请选一条扫描记录");
            var to = db.SystemOf(dest.Text) ?? throw new ArgumentException("未知出口");
            if (!db.Holes.Any(x => x.Code.Equals(code.Text.Trim(), StringComparison.OrdinalIgnoreCase)) && code.Text.Trim().ToUpperInvariant() != "K162")
                throw new ArgumentException("未知洞口类型");
            log[log.IndexOf(r)] = r with
            {
                目标 = to.Name,
                类型 = code.Text.ToUpperInvariant(),
                状态 = "手动确认",
                最后确认UTC = Utc(DateTimeOffset.UtcNow)
            };
            ScanRows();
        }), d.Do("复制记录", () => d.Copy(string.Join("\n", log.Select(x => $"{x.星系}\t{x.信号}\t{x.类型}\t{x.目标}\t{x.最后确认UTC}\t{x.状态}")))))));
        d.Body(tabs, Bar("星系 / 洞口", q, "目标类别", filter, d.Do("查询", Browse, true), d.Do("全部洞口", () =>
        {
            q.Clear();
            filter.Clear();
            Browse();
        }), d.Go("星系活动", async ct =>
        {
            Browse();
            var s = db.SystemOf(q.Text) ?? throw new ArgumentException("请输入准确星系名");
            var x = (await c.Api.Read<Activity[]>("universe/system_kills", ct)).Data.FirstOrDefault(a => a.SystemId == s.Id);
            activity.Text = x == null ? "ESI 未列出该星系，不能据此判定为安全。" : $"ESI 上一小时 · 舰船 {x.ShipKills}   逃生舱 {x.PodKills}   NPC {x.NpcKills}";
        }), d.Do("复制名称", () => d.Copy(db.SystemOf(q.Text)?.En ?? q.Text))), Bar("舰船", hull, "实测质量 kg", mass, "剩余", band, d.Do("通行测算", () =>
        {
            Browse();
            tabs.SelectedIndex = 1;
        }), d.Do("查舰船", () =>
        {
            Browse();
            tabs.SelectedIndex = 2;
        }), d.Do("清空历史", () =>
        {
            seen.Clear();
            recent.ItemsSource = null;
        })));
        Browse();
        return d;
    }
}
