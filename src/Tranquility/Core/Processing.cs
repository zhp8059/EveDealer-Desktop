namespace Dealer.TQ;
public sealed class Processing(Context c)
{
    readonly ComboBox facility = Pick(new[] { "塔塔拉", "阿塔诺", "普通设施", "NPC 空间站" }, 152);
    readonly ComboBox space = Pick(new[] { "高安", "低安", "零安 / 虫洞" }, 120, 2);
    readonly ComboBox rig = Pick(new[] { "未安装", "一级", "二级" }, 95, 2);
    readonly ComboBox levels = Pick(new[] { "技能全 5 级", "技能全 4 级", "技能全 3 级", "技能全 0 级", "角色有效技能" }, 155);
    readonly ComboBox implant = Pick(new[] { "无植入", "1 %", "2 %", "4 %", "读取当前植入体" }, 106);
    readonly TextBox ore = Field("80", 64), scrap = Field("50", 64), gas = Field("95", 64), tax = Field("0", 65);
    bool manual = true;
    Dictionary<int, int>? skills;
    public string Summary => manual ? "手填产率" : facility.Text + " · " + space.Text;

    public UIElement Build(Action changed)
    {
        var row1 = Bar("建筑", facility, space);
        var row2 = Bar("改装件", rig, implant);
        var row3 = Bar("角色", levels);
        var rates = Bar("矿石", ore, "装备", scrap, "气云", gas);
        void Draw()
        {
            row1.IsEnabled = row2.IsEnabled = row3.IsEnabled = !manual;
            rates.IsEnabled = manual;
        }

        var mode = Chips(["按设置计算", "手动填写精炼率"], i =>
        {
            manual = i == 1;
            Draw();
            changed();
        }, 1);
        Draw();
        foreach (var box in new[]
        {
            facility,
            space,
            rig,
            levels,
            implant
        }

        )
            box.SelectionChanged += (_, _) => changed();
        foreach (var field in new[]
        {
            ore,
            scrap,
            gas,
            tax
        }

        )
            field.TextChanged += (_, _) => changed();
        return Col(Bar("精炼", mode), row1, row2, row3, Bar("精炼税 %", tax, Small("从产率中扣除")), rates);
    }

    public async Task Ready(CancellationToken t)
    {
        if (!manual && levels.SelectedIndex == 4)
             skills = await Training.Levels(c, t);
        if(!manual && implant.SelectedIndex==4)
            observed=Implant((await c.Api.Read<int[]>($"characters/{c.Active.Id}/implants",t,c.Active,"esi-clones.read_implants.v1")).Data);
    }

    int observed;
    public static int Implant(IEnumerable<int> ids) => ids.Select(id=>id switch {27175=>1,27169=>2,27174=>3,_=>0}).DefaultIfEmpty().Max();
    public decimal Yield(Item x)
    {
        int L(int k) => levels.SelectedIndex == 4 ? (skills ?? throw new ArgumentException("需要角色有效技能")).GetValueOrDefault(k) : new[]
        {
            5,
            4,
            3,
            0
        }[levels.SelectedIndex];
        decimal y;
        if (x.Group == 4168)
            y = Percent(gas);
        else if (manual)
            y = Percent(x.Category == 25 ? ore : scrap);
        else if (x.Category != 25)
            y = .5m * (1 + .02m * L(12196));
        else
        {
            int key = (int)(c.Db.Attributes.GetValueOrDefault(x.Id)?.GetValueOrDefault(790) ?? 0);
            if (levels.SelectedIndex == 4 && key == 0)
                throw new ArgumentException(x.Name + " 无专项技能映射，请手填产率");
            var basis = facility.SelectedIndex == 3 || rig.SelectedIndex == 0 ? .50m : (rig.SelectedIndex == 1 ? .51m : .53m) * new[]
            {
                1m,
                1.06m,
                1.12m
            }[space.SelectedIndex];
            y = basis * new[]
            {
                1.04m,
                1.02m,
                1m,
                1m
            }[facility.SelectedIndex] * (1 + .03m * L(3385)) * (1 + .02m * L(3389)) * (1 + .02m * L(key)) * new[]
            {
                1m,
                1.01m,
                1.02m,
                1.04m
            }[implant.SelectedIndex==4 ? observed : implant.SelectedIndex];
        }

        return Math.Min(1, y) * (1 - Percent(tax));
    }

    public static decimal? Sum(Dictionary<int, long> items, Dictionary<int, decimal?> rates) => Manifest.Total(items.Select(k => rates.GetValueOrDefault(k.Key) * k.Value));
}
