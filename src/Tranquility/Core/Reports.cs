using System.Collections;
using System.Reflection;

namespace Dealer.TQ;
public record Structure(long StructureId, int TypeId, int SystemId, string? Name, string State, DateTimeOffset? FuelExpires, DateTimeOffset? UnanchorsAt)
{
    public record Service(string Name,string State);
    public DateTimeOffset? StateTimerEnd {get;init;}
    public Service[]? Services {get;init;}
    public string ServiceSummary=>Services is not {Length:>0}?"未知":string.Join(" · ",Services.Select(x=>x.Name+" "+(x.State switch {"online"=>"在线","offline"=>"离线","cleanup"=>"清理中",_=>"未知"})));
}
public record Corporation(long CorporationId, string Name, string Ticker, long? AllianceId, int MemberCount, long CeoId);
public record OrderEntry(long ContractId, string Type, string Status, string? Title, long IssuerId, long AcceptorId, decimal? Price, decimal? Reward, DateTimeOffset DateExpired);
public record Cargo(int TypeId, long Quantity, bool IsIncluded);
public record Journal(long Id, DateTimeOffset Date, decimal? Amount, decimal? Balance, string RefType, string? Reason, long? FirstPartyId, long? SecondPartyId);
public record Division(int DivisionId, decimal Balance);
public record UserBrief(string Name, long CorporationId, long? AllianceId, DateTimeOffset Birthday);
public record Job(long JobId, long InstallerId, int BlueprintTypeId, int? ProductTypeId, int Runs, string Status, DateTimeOffset EndDate,int ActivityId=1, long BlueprintId=0);
public record Fleet(long FleetId);
public record Member(long CharacterId, DateTimeOffset JoinTime, int ShipTypeId, int SolarSystemId, string Role);
public record Event(long EventId, DateTimeOffset? EventDate, string Title, string EventResponse);
public record Kill(long KillmailId, string KillmailHash);
public record Victim(int ShipTypeId, long? CorporationId, long? AllianceId, long? CharacterId, LostItem[]? Items);
public record LostItem(int ItemTypeId, int Flag, long? QuantityDestroyed, long? QuantityDropped, LostItem[]? Items);
public record KillReport(long KillmailId, DateTimeOffset KillmailTime, int SolarSystemId, Victim Victim);
public static class Reports
{
    public static long Corp(Context c) => c.Active.Corp > 0 ? c.Active.Corp : throw new InvalidOperationException("角色未关联军团");
    public static async Task<UserBrief> Character(Context c, long id, CancellationToken t) => (await c.Api.Read<UserBrief>($"characters/{id}", t)).Data;
    public static async Task<T> Self<T>(Context c, string path, string scope, CancellationToken t) => (await c.Api.Read<T>($"characters/{c.Active.Id}/{path}", t, c.Active, scope)).Data;
    public static async Task<T> Group<T>(Context c, string path, string scope, CancellationToken t) => (await c.Api.Read<T>($"corporations/{Corp(c)}/{path}", t, c.Active, scope)).Data;
    public static Task<T[]> CorpPages<T>(Context c, string path, string scope, CancellationToken t) => c.Api.All<T>($"corporations/{Corp(c)}/{path}", t, c.Active, scope);
    public static Task<Structure[]> Structures(Context c, CancellationToken t) => CorpPages<Structure>(c, "structures", "esi-corporations.read_structures.v1", t);
    public static Task<Asset[]> Inventory(Context c, CancellationToken t) => CorpPages<Asset>(c, "assets", "esi-assets.read_corporation_assets.v1", t);
    public static Task<Journal[]> Ledger(Context c, int division, CancellationToken t) => CorpPages<Journal>(c, $"wallets/{division}/journal", "esi-wallet.read_corporation_wallets.v1", t);
    public static async Task<Dictionary<int, decimal>> Balances(Context c, CancellationToken t) => (await Group<JsonElement[]>(c, "wallets", "esi-wallet.read_corporation_wallets.v1", t)).ToDictionary(x => x.GetProperty("division").GetInt32(), x => x.GetProperty("balance").GetDecimal());
    public static Task<OrderEntry[]> Contracts(Context c, CancellationToken t) => CorpPages<OrderEntry>(c, "contracts", "esi-contracts.read_corporation_contracts.v1", t);
    public static Task<Cargo[]> ContractItems(Context c, long id, CancellationToken t) => Group<Cargo[]>(c, $"contracts/{id}/items", "esi-contracts.read_corporation_contracts.v1", t);
    public static Task<Event[]> Calendar(Context c, CancellationToken t) => Self<Event[]>(c, "calendar", "esi-calendar.read_calendar_events.v1", t);
    public static async Task<Member[]> Roster(Context c, CancellationToken t)
    {
        const string scope = "esi-fleets.read_fleet.v1";
        var f = await Self<Fleet>(c, "fleet", scope, t);
        return (await c.Api.Read<Member[]>($"fleets/{f.FleetId}/members", t, c.Active, scope)).Data;
    }

    public static async Task<KillReport> ReadLoss(Context c, long id, string hash, CancellationToken t)
    {
        if (id < 1 || hash.Length != 40 || !hash.All(Uri.IsHexDigit))
            throw new ArgumentException("请填写有效的击毁 ID 和 40 位哈希。");
        return (await c.Api.Read<KillReport>($"killmails/{id}/{hash.ToLowerInvariant()}", t)).Data;
    }

    public static string SerializeRows(IEnumerable source)
    {
        var rows = source.Cast<object>().ToArray();
        if (rows.Length == 0)
            return "";
        var props = rows[0].GetType().GetProperties();
        string Clean(object? value) => (value?.ToString() ?? "").Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
        return string.Join("\t", props.Select(x => x.Name)) + "\r\n" + string.Join("\r\n", rows.Select(x => string.Join("\t", props.Select(p => Clean(p.GetValue(x))))));
    }

    public static Desk Report(Context c, Module m, string hint, Func<CancellationToken, Task<IEnumerable>> fetch, params UIElement[] fields)
    {
        var d = new Desk(c, m, hint);
        var grid = Table();
        var search = Field("", 190);
        var label = Label("尚未读取");
        void Filter()
        {
            var view = CollectionViewSource.GetDefaultView(grid.ItemsSource);
            if (view == null)
                return;
            string word = search.Text.Trim();
            view.Filter = word.Length == 0 ? null : x => x.GetType().GetProperties().Any(p => p.GetValue(x)?.ToString()?.Contains(word, StringComparison.OrdinalIgnoreCase) == true);
            label.Text = $"显示 {grid.Items.Count:N0} 行";
        }

        search.TextChanged += (_, _) => Filter();
        d.Body(grid, Label(hint), Bar(fields), Bar(d.Go("读取宁静数据", async ct =>
        {
            var rows = await fetch(ct);
            grid.ItemsSource = rows;
            Filter();
            d.Say("ESI 只读 · " + Utc(DateTimeOffset.UtcNow) + " UTC");
        }, true), "筛选", search, d.Do("复制筛选结果", () => d.Copy(SerializeRows(grid.Items))), label));
        return d;
    }
}

public sealed record Entry(string 编号, string 对象, string 内容, long 数量, string 状态, string 更新UTC);
// Session data is private to the host's character context. No remote changes.
public static class LocalBoard
{
    public static Desk Open(Context c, Module mod, string group, string purpose, string[] stages, string subject, string payload, Func<CancellationToken, Task<IEnumerable>>? reference = null, string refLabel = "读取游戏记录", Func<string, string, long, string>? validate = null, bool readOnly = false)
    {
        var d = new Desk(c, mod, "本地会话 · 记录不会提交至游戏、Wing 或外部平台。请在切换角色前导出。");
        var list = c.List<Entry>("board:" + group);
        var grid = Table();
        var external = Table();
        var logs = c.List<Entry>("history:" + group);
        var history = Table();
        var title = Field("", 176);
        var count = Field("1", 82);
        var body = Lines("", 84);
        var result = Label("未选记录");
        var tabs = Tabs(("本地清单", grid), ("变更记录", history), ("参考资料", external));
        void Refresh()
        {
            grid.Show(list);
            history.Show(logs.AsEnumerable().Reverse());
            result.Text = $"{list.Count} 条 · " + string.Join("   ", list.GroupBy(x => x.状态).Select(g => $"{g.Key} {g.Count()}"));
        }

        void Save(Entry row)
        {
            int n = list.FindIndex(e => e.编号 == row.编号);
            if (n < 0)
                list.Add(row);
            else
                list[n] = row;
            logs.Add(row);
            Refresh();
            tabs.SelectedIndex = 0;
        }

        void Move(int dir)
        {
            if (grid.SelectedItem is not Entry row)
                throw new ArgumentException("请先选择记录");
            var pos = Array.IndexOf(stages, row.状态) + dir;
            if (pos < 0 || pos >= stages.Length)
                throw new ArgumentException("没有可切换的下一状态");
            Save(row with { 状态 = stages[pos], 更新UTC = Utc(DateTimeOffset.UtcNow) });
        }

        var actions = Bar(d.Do("复制清单", () => d.Copy(Reports.SerializeRows(list))), d.Do("复制所选正文", () => d.Copy((grid.SelectedItem as Entry)?.内容 ?? "")));
        if (!readOnly)
        {
            actions.Children.Insert(0, d.Do("登记", () =>
            {
                var name = title.Text.Trim();
                var notes = body.Text.Trim();
                long n = CountOf(count);
                if (name.Length is 0 or > 200 || notes.Length is 0 or > 50000)
                    throw new ArgumentException("请输入对象及内容，单条最多 50000 字。");
                Save(new((list.Count + 1).ToString("D4"), name, validate?.Invoke(name, notes, n) ?? notes, n, stages[0], Utc(DateTimeOffset.UtcNow)));
            }, true));
            actions.Children.Add(d.Do("推进状态", () => Move(1)));
            actions.Children.Add(d.Do("退回", () => Move(-1)));
        }

        if (reference != null)
            actions.Children.Add(d.Go(refLabel, async ct =>
            {
                external.ItemsSource = await reference(ct);
                tabs.SelectedIndex = 2;
            }));
        var entry = Stack(body, Bar(subject, title, "数量", count, payload));
        if (readOnly)
            entry.Visibility = Visibility.Collapsed;
        d.Body(tabs, Label(purpose), Label("本地流程   " + string.Join("   →   ", stages), 13, "#1760AD", true), entry, actions, result);
        Refresh();
        return d;
    }
}
