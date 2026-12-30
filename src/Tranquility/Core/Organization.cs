namespace Dealer.TQ;
public record Alliance(string Name, string Ticker, long? ExecutorCorporationId, DateTimeOffset DateFounded);
public record Notice(long NotificationId, string Type, DateTimeOffset Timestamp, long SenderId, bool? IsRead);
public record FittedItem(int TypeId, string Flag, long Quantity);
public record SavedFit(int FittingId, int ShipTypeId, string Name, FittedItem[] Items);
public static class Organization
{
    public static async Task<long> AllianceId(Context c, CancellationToken ct) => (await Reports.Character(c, c.Active.Id, ct)).AllianceId ?? throw new InvalidOperationException("该角色没有可读取的联盟。");
    public static async Task<long[]> Members(Context c, CancellationToken t) => await Reports.Group<long[]>(c, "members", "esi-corporations.read_corporation_membership.v1", t);
    public static Task<Notice[]> Notices(Context c, CancellationToken t) => Reports.Self<Notice[]>(c, "notifications", "esi-characters.read_notifications.v1", t);
    public static async Task<System.Collections.IEnumerable> Titles(Context c, CancellationToken t)
    {
        var list = await Reports.Group<JsonElement[]>(c, "roles", "esi-corporations.read_corporation_membership.v1", t);
        return list.Select(x => new { 角色 = x.GetProperty("character_id").GetInt64(), 职位 = Values(x, "roles"), 总部 = Values(x, "roles_at_hq"), 基地 = Values(x, "roles_at_base"), 其他 = Values(x, "roles_at_other"), 可授予 = Values(x, "grantable_roles") }).ToArray();
        static string Values(JsonElement x, string key) => x.TryGetProperty(key, out var e) ? string.Join(", ", e.EnumerateArray().Select(y => y.GetString())) : "—";
    }

    public static Task<SavedFit[]> Fits(Context c, CancellationToken ct) => Reports.Self<SavedFit[]>(c, "fittings", "esi-fittings.read_fittings.v1", ct);
    public static Dictionary<int, long> Fit(Catalog db, string text, long copies = 1)
    {
        var m = Manifest.Parse(db, text, true);
        if (m.Issues.Count > 0)
            throw new ArgumentException("未识别行 " + string.Join("、", m.Issues.Take(8).Select(x => x.行)));
        if (m.Items.Count == 0 || copies <= 0)
            throw new ArgumentException("请输入装配或清单。");
        return m.Items.ToDictionary(x => x.Key, x => x.Value * copies);
    }

    public static Desk Library(Context c, Module m, bool member)
    {
        var d = new Desk(c, m, "本机标准装配库。通过欧服角色装配读取或手动导入，未同步给其他成员。");
        var title = Field("", 195);
        var text = Lines("", 170);
        var versions = c.List<Entry>("alliance-fit");
        var grid = Table();
        var saved = Table();
        var diff = Table();
        var tabs = Tabs(("本地版本", grid), ("个人装配", saved), ("物品差异", diff));
        void Refresh() => grid.Show(versions.AsEnumerable().Reverse());
        Refresh();
        grid.MouseDoubleClick += (_, _) =>
        {
            if (grid.SelectedItem is Entry v)
            {
                text.Text = v.内容;
                title.Text = v.对象;
            }
        };
        saved.MouseDoubleClick += (_, _) =>
        {
            if (saved.SelectedItem is SavedFit v)
            {
                title.Text = v.Name;
                text.Text = Manifest.Text(c.Db, Economy.Merge(v.Items.Select(x => new KeyValuePair<int, long>(x.TypeId, x.Quantity)).Append(new(v.ShipTypeId, 1))));
            }
        };
        var tools = Bar("方案", title, d.Go("读取个人装配", async t =>
        {
            saved.Show(await Fits(c, t));
            tabs.SelectedIndex = 1;
        }), d.Do("复制", () => d.Copy(text.Text)), d.Do("与所选版本比对", () =>
        {
            if (grid.SelectedItem is not Entry v)
                throw new ArgumentException("请选取本地版本");
            var a = Fit(c.Db, v.内容);
            var b = Fit(c.Db, text.Text);
            diff.Show(a.Keys.Union(b.Keys).Where(k => a.GetValueOrDefault(k) != b.GetValueOrDefault(k)).Select(k => new { 物品 = c.Db.Name(k), 版本数量 = a.GetValueOrDefault(k), 当前数量 = b.GetValueOrDefault(k) }));
            tabs.SelectedIndex = 2;
        }));
        if (!member)
            tools.Children.Add(d.Do("存为新版本", () =>
            {
                if (title.Text.Trim().Length == 0)
                    throw new ArgumentException("请填写名称");
                var items = Fit(c.Db, text.Text);
                versions.Add(new("v" + (versions.Count(x => x.对象 == title.Text.Trim()) + 1), title.Text.Trim(), text.Text, items.Values.Sum(), "本地", Utc(DateTimeOffset.UtcNow)));
                Refresh();
                tabs.SelectedIndex = 0;
            }, true));
        d.Body(tabs, tools, text, Label("双击已保存装配载入。个人装配和联盟模板互相独立。"));
        return d;
    }

    public static Desk Losses(Context c, Module m, string key, bool member)
    {
        var d = new Desk(c, m, "根据击毁 ID 及哈希读取欧服战损。审批与交付只在本地登记，不发起付款。");
        var id = Field("", 128);
        var hash = Field("", 345);
        var rows = Table();
        var claims = Table();
        var ledger = Table();
        var div = Field("1", 48);
        var tabs = Tabs(("损失物品", rows), ("本地申请", claims), ("军团转账核对", ledger));
        var list = c.List<Entry>("srp:" + key);
        var note = Label("输入击毁凭证，按需登记补损");
        KillReport? loaded = null;
        string manifest = "";
        void Update() => claims.Show(list);
        Update();
        void Move(string stage)
        {
            if (claims.SelectedItem is not Entry row)
                throw new ArgumentException("请先选中一项申请");
            if (stage == "已核对" && row.状态 != "已审核" || stage == "已审核" && row.状态 != "待审核" || stage == "退回" && row.状态 == "已核对")
                throw new ArgumentException("请核对申请状态");
            list[list.IndexOf(row)] = row with
            {
                状态 = stage,
                更新UTC = Utc(DateTimeOffset.UtcNow)
            };
            Update();
        }

        id.TextChanged += (_, _) =>
        {
            loaded = null;
            manifest = "";
            rows.ItemsSource = null;
            note.Text = "请读取击毁记录";
        };
        hash.TextChanged += (_, _) =>
        {
            loaded = null;
            manifest = "";
            rows.ItemsSource = null;
            note.Text = "请读取击毁记录";
        };
        var actions = Bar(d.Do("登记申请", () =>
        {
            var x = loaded ?? throw new ArgumentException("请先读取击毁记录");
            if (list.Any(l => l.编号 == x.KillmailId.ToString()))
                throw new ArgumentException("已有该击毁的申请");
            list.Add(new(x.KillmailId.ToString(), c.Db.Name(x.Victim.ShipTypeId), manifest, 1, "待审核", Utc(DateTimeOffset.UtcNow)));
            Update();
            tabs.SelectedIndex = 1;
        }), d.Do("复制毁损清单", () => d.Copy(manifest)), d.Do("复制登记", () => d.Copy(Reports.SerializeRows(list))));
        if (!member)
        {
            actions.Children.Add(d.Do("审核", () => Move("已审核")));
            actions.Children.Add(d.Do("退回", () => Move("退回")));
            actions.Children.Add(d.Do("标为已核对", () => Move("已核对")));
            actions.Children.Add(Label("分区"));
            actions.Children.Add(div);
            actions.Children.Add(d.Go("查转账备注", async ct =>
            {
                if (claims.SelectedItem is not Entry claim)
                    throw new ArgumentException("请先选择申请");
                ledger.Show((await Reports.Ledger(c, (int)CountOf(div, 1, 7), ct)).Where(x => x.Reason?.Contains(claim.编号) == true));
                tabs.SelectedIndex = 2;
                d.Say("备注命中仅用于核对，需确认实际收款人、金额和日期。");
            }));
        }

        d.Body(tabs, Bar("击毁 ID", id, "哈希", hash, d.Go("读取战损", async ct =>
        {
            loaded = null;
            manifest = "";
            var x = await Reports.ReadLoss(c, CountOf(id), hash.Text.Trim(), ct);
            var items = Flatten(x.Victim.Items).ToArray();
            rows.Show(items.Select(i => new { 物品 = c.Db.Name(i.ItemTypeId), 毁损 = i.QuantityDestroyed, 掉落 = i.QuantityDropped, 位置 = i.Flag }));
            manifest = Manifest.Text(c.Db, Economy.Merge(items.Select(i => new KeyValuePair<int, long>(i.ItemTypeId, i.QuantityDestroyed ?? 0)).Append(new(x.Victim.ShipTypeId, 1))));
            note.Text = $"#{x.KillmailId}   {c.Db.Name(x.Victim.ShipTypeId)}   {Utc(x.KillmailTime)} UTC · 只含船体和毁损项，掉落另核";
            tabs.SelectedIndex = 0;
            loaded = x;
        }, true)), note, actions);
        return d;
    }

    public static IEnumerable<LostItem> Flatten(LostItem[]? source)
    {
        foreach (var x in source ?? [])
        {
            yield return x;
            foreach (var inner in Flatten(x.Items))
                yield return inner;
        }
    }
}
