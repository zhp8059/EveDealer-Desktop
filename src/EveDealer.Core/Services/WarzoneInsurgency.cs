using System.Text.Json;
using EveDealer.Core.Storage;
using MaoshaPort.FactionWarfare;
using MaoshaPort.Starmap;

namespace EveDealer.Core.Services;

public static class WarzoneInsurgency
{
    sealed record Star(long Id, string Name, double Security, string SecurityBand,
        long? OwnerFactionId = null, long? OccupierFactionId = null);
    sealed record Site(Star SolarSystem, double CorruptionPercentage, int CorruptionState,
        double SuppressionPercentage, int SuppressionState, DateTimeOffset? CorruptionDate = null,
        DateTimeOffset? SuppressionDate = null);
    sealed record Campaign(long CampaignId, long PirateFactionId, string State, DateTimeOffset StartDateTime,
        int CorruptionThresHold, int SuppressionThresHold, Star OriginSolarSystem, Site[] Insurgencies,
        DateTimeOffset? EndDateTime = null);

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    static Campaign[] Parse(string raw)
    {
        var campaigns = JsonSerializer.Deserialize<Campaign[]>(raw, Options) ?? throw new JsonException();
        static bool Valid(Star s) => s.Id > 0 && !string.IsNullOrWhiteSpace(s.Name) && double.IsFinite(s.Security);
        var ids = new HashSet<long>();
        foreach (var c in campaigns)
        {
            if (c == null || c.CampaignId <= 0 || !ids.Add(c.CampaignId) || c.PirateFactionId <= 0 ||
                !Valid(c.OriginSolarSystem) || string.IsNullOrWhiteSpace(c.State) ||
                c.CorruptionThresHold < 0 || c.SuppressionThresHold < 0) throw new JsonException();
            var systems = new HashSet<long>();
            foreach (var site in c.Insurgencies)
                if (site == null || !Valid(site.SolarSystem) || !systems.Add(site.SolarSystem.Id) ||
                    site.CorruptionPercentage is < 0 or > 100 || site.SuppressionPercentage is < 0 or > 100 ||
                    site.CorruptionState < 0 || site.SuppressionState < 0) throw new JsonException();
        }
        return campaigns;
    }

    public static FwInsurgencyResponse Observe(IntelHistory history, string raw, DateTimeOffset fetched,
        StarmapResponse? map)
    {
        var current = Parse(raw);
        var index = map == null ? null : new StarmapIndex(map);
        var baseline = new Dictionary<(long, long), Site>();
        foreach (var previous in history.ObserveCampaigns(fetched, raw))
        {
            Campaign[] old;
            try { old = Parse(previous); }
            catch (JsonException) { continue; }
            foreach (var campaign in old)
                foreach (var site in campaign.Insurgencies)
                    baseline.TryAdd((campaign.CampaignId, site.SolarSystem.Id), site);
        }

        FwSystemInfo Describe(Star star)
        {
            var info = new FwSystemInfo { Id = star.Id, Name = new() { En = star.Name }, Security = star.Security };
            if (index != null && index.SystemsById.TryGetValue(star.Id, out var s))
            {
                info.Name.Zh = s.Name.Zh;
                info.ConstellationId = s.ConstellationId;
                info.RegionId = s.RegionId;
                info.Constellation = index.ConstellationsById.GetValueOrDefault(s.ConstellationId)?.Name ?? new();
                info.Region = index.RegionsById.GetValueOrDefault(s.RegionId)?.Name ?? new();
            }
            return info;
        }

        var data = new FwInsurgencyResponse { UpdatedAt = fetched.ToUniversalTime() };
        foreach (var c in current)
        {
            var campaign = new FwCampaign
            {
                CampaignId = c.CampaignId, PirateFactionId = c.PirateFactionId, State = c.State,
                StartAt = c.StartDateTime, EndAt = c.EndDateTime?.ToString("O"), Origin = Describe(c.OriginSolarSystem),
                CorruptionThreshold = c.CorruptionThresHold, SuppressionThreshold = c.SuppressionThresHold,
                Corrupted = c.Insurgencies.Count(x => x.CorruptionState == 5),
                Suppressed = c.Insurgencies.Count(x => x.SuppressionState == 5)
            };
            foreach (var site in c.Insurgencies)
            {
                var star = site.SolarSystem;
                baseline.TryGetValue((c.CampaignId, star.Id), out var old);
                campaign.Systems.Add(new FwCampaignSystem
                {
                    System = Describe(star), OwnerFactionId = star.OwnerFactionId ?? 0,
                    OccupierFactionId = star.OccupierFactionId ?? 0,
                    CorruptionDate = site.CorruptionDate, SuppressionDate = site.SuppressionDate,
                    CorruptionState = site.CorruptionState, SuppressionState = site.SuppressionState,
                    CorruptionPct = site.CorruptionPercentage, SuppressionPct = site.SuppressionPercentage,
                    HasBaseline = old != null,
                    Corruption24h = old == null ? 0 : Math.Round(site.CorruptionPercentage - old.CorruptionPercentage, 2),
                    Suppression24h = old == null ? 0 : Math.Round(site.SuppressionPercentage - old.SuppressionPercentage, 2)
                });
            }
            data.Campaigns.Add(campaign);
        }
        return data;
    }
}
