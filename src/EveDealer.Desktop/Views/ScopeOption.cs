using System.Globalization;
using EveDealer.Desktop.Services;
using EveDealer.Core.Models;
using EveDealer.Core.Storage;

namespace EveDealer.Desktop.Views;

internal sealed record ScopeOption(string Key, string Label, long? OwnerId, string? OwnerType)
    {
        public override string ToString() => Label;

    internal static void Bind(System.Windows.Controls.ComboBox box,DesktopServices services,long? pilot, bool keepSelection = false)
    {
        var options=List(services.Characters).Where(x=>x.OwnerId.HasValue).ToList();
        foreach(var t in services.Db.GetStats().Tokens)
            if(!options.Any(x=>x.Key==$"char:{t.CharacterId}"))
                options.Add(new($"char:{t.CharacterId}",$"角色：{t.CharacterName}",t.CharacterId,"character"));
        options.InsertRange(0,[new("all","全部归属",null,null),new("character","全部个人",null,"character"),
            new("corporation","全部军团",null,"corporation")]);
        var key = keepSelection ? (box.SelectedItem as ScopeOption)?.Key : null;
        if (box.ItemsSource is not List<ScopeOption> old || !old.SequenceEqual(options))
            box.ItemsSource = options;
        else
            options = old;
        box.SelectedItem = options.Find(x => x.Key == key) ?? options.Find(x => x.Key == $"char:{pilot}") ?? options[0];
    }

    internal static List<ScopeOption> List(CharacterStore store)
    {
            var options = new List<ScopeOption>
            {
                new("none", "不抵扣", null, null)
            };

            var chars = store.ListCharacters();
            var seenChar = new HashSet<long>();
            var seenCorp = new HashSet<long>();

            if (chars.Count > 0)
                options.Add(new("all", "全部已同步库存", null, "all"));

            foreach (var ch in chars)
            {
                if (seenChar.Add(ch.CharacterId))
                {
                    var name = string.IsNullOrWhiteSpace(ch.Name) ? ch.CharacterId.ToString(CultureInfo.InvariantCulture) : ch.Name;
                    options.Add(new($"char:{ch.CharacterId}", $"角色：{name}", ch.CharacterId, "character"));
                }
                if (ch.CorporationId > 0 && seenCorp.Add(ch.CorporationId))
                {
                    var corp = string.IsNullOrWhiteSpace(ch.CorporationName) ? ch.CorporationId.ToString(CultureInfo.InvariantCulture) : ch.CorporationName;
                    options.Add(new($"corp:{ch.CorporationId}", $"军团：{corp}", ch.CorporationId, "corporation"));
                }
            }


        return options;
    }

    internal static Dictionary<int, long> LoadStockMap(CharacterStore store, ScopeOption? scope, long? locationFilter)
    {
        var map = new Dictionary<int, long>();
        if (scope is null || scope.Key == "none") return map;

        IReadOnlyList<AssetRow> assets = scope.Key == "all"
            ? store.GetAssets()
            : store.GetAssets(scope.OwnerId, scope.OwnerType);

        foreach (var a in assets)
        {
            if (a.Quantity <= 0) continue;
            if (locationFilter.HasValue && a.LocationId != locationFilter.Value)
                continue;
            map[a.TypeId] = map.GetValueOrDefault(a.TypeId) + a.Quantity;
        }

        return map;
    }


}
