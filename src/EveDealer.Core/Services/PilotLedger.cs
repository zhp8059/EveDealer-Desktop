using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveDealer.Core.Networking;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

public sealed class PilotLedger(IEsiClient esi)
{
    public const string WalletScope="esi-wallet.read_character_wallet.v1";
    public const string MiningScope="esi-industry.read_character_mining.v1";

    public record Journal(long id, DateTimeOffset date, string ref_type, decimal? amount, decimal? balance,
        long? first_party_id, long? second_party_id, string description, string? reason, decimal? tax,
        long? context_id, string? context_id_type)
    {
        public string Category=>ref_type switch
        {
            "bounty_prize" or "bounty_prizes" or "ess_escrow_transfer" or "bounty_prize_corporation_tax" or "npc_bounty_security_tax"=>"刷怪",
            "player_donation" or "corporation_account_withdrawal" or "corporation_payment" or "corporation_bulk_payment"=>"转账",
            "market_transaction" or "market_escrow" or "player_trading"=>"市场",
            _ when ref_type.StartsWith("contract_",StringComparison.Ordinal)=>"合同",
            _ when ref_type.EndsWith("_fee",StringComparison.Ordinal) || ref_type.EndsWith("_tax",StringComparison.Ordinal)=>"税费",
            "manufacturing" or "copying" or "reaction" or "reverse_engineering"=>"工业",
            _ when ref_type.StartsWith("agent_",StringComparison.Ordinal)=>"任务",
            _=>"其他"
        };

        public string Kind=>ref_type switch
        {
            "bounty_prize" or "bounty_prizes"=>"赏金",
            "ess_escrow_transfer"=>"ESS",
            "bounty_prize_corporation_tax"=>"赏金军团税",
            "npc_bounty_security_tax"=>"赏金安全税",
            "market_transaction"=>"市场交易", "market_escrow"=>"市场托管",
            "brokers_fee"=>"中介费","transaction_tax"=>"交易税",
            "player_donation"=>"玩家转账","corporation_registration_fee"=>"军团注册费",
            "corporation_account_withdrawal"=>"军团提款","skill_purchase"=>"购买技能",
            "agent_mission_reward"=>"任务奖励","agent_mission_time_bonus_reward"=>"限时奖励",
            _=>ref_type
        };

        // Only explicit type:count pairs give a count. ESI can also supply truncated or free-form reasons.
        public long? Kills()
        {
            if(Kind!="赏金" || string.IsNullOrWhiteSpace(reason))return null;
            long n=0;
            foreach(var pair in reason.Split(',',StringSplitOptions.TrimEntries))
            {
                var parts=pair.Split(':');
                if(parts.Length!=2 || !int.TryParse(parts[0],out var type) || type<=0 ||
                    !int.TryParse(parts[1],out var qty) || qty<=0)return null;
                n+=qty;
            }
            return n;
        }
    }

    public record Trade(long transaction_id,DateTimeOffset date,long location_id,int type_id,decimal unit_price,
        long quantity,long client_id,[property:JsonRequired] bool is_buy,[property:JsonRequired] bool is_personal);
    public record Ore(DateOnly date,int solar_system_id,int type_id,long quantity);

    public async Task<decimal> Balance(long id,string token,CancellationToken ct) =>
        EsiClient.Deserialize<decimal>((await esi.GetAsync($"/characters/{id}/wallet/",bearerToken:token,ct:ct)).Body);

    public async Task<List<Journal>> Entries(long id,string token,CancellationToken ct)
    {
        var rows=await CharacterSyncService.ReadPagesAsync<Journal>(esi,$"/characters/{id}/wallet/journal/",token,ct,requirePages:true);
        var seen=new HashSet<long>(rows.Count);
        if(rows.Any(r=>r==null || r.id<=0 || r.date==default || string.IsNullOrWhiteSpace(r.ref_type) || !seen.Add(r.id)))
            throw new InvalidDataException("钱包流水缺少必要字段或分页重复");
        return rows;
    }

    public async Task<List<Ore>> Mining(long id,string token,CancellationToken ct)
    {
        var rows=await CharacterSyncService.ReadPagesAsync<Ore>(esi,$"/characters/{id}/mining/",token,ct,requirePages:true);
        var seen=new HashSet<(DateOnly,int,int)>();
        if(rows.Any(r=>r==null || r.date==default || r.solar_system_id<=0 || r.type_id<=0 || r.quantity<=0 ||
            !seen.Add((r.date,r.solar_system_id,r.type_id))))
            throw new InvalidDataException("采矿记录不完整或分页重复");
        return rows;
    }

    public async Task<List<Trade>> Transactions(long id,string token,CancellationToken ct)
    {
        var result=await ReadTransactionsAsync<Trade>(esi,$"/characters/{id}/wallet/transactions/",token,ct,
            t=>t.date!=default && t.type_id>0 && t.quantity>0 && t.location_id>0 && t.unit_price>0 && t.client_id>0 ? t.transaction_id : 0);
        result.RemoveAll(t=>!t.is_personal);
        return result;
    }

    internal static async Task<List<T>> ReadTransactionsAsync<T>(IEsiClient esi,string path,string token,CancellationToken ct,Func<T,long> validatedId)
    {
        var result=new List<T>();
        var seen=new HashSet<long>();
        long before=long.MaxValue;
        for(int page=0;page<10000;page++)
        {
            ct.ThrowIfCancellationRequested();
            Dictionary<string,string>? query=page==0?null:new(){{"from_id",before.ToString(CultureInfo.InvariantCulture)}};
            var res=await esi.GetAsync(path,query,token,ct:ct);
            var rows=EsiClient.Deserialize<T[]>(res.Body);
            if(rows.Length==0)return result;
            long next=before;
            foreach(var t in rows)
            {
                var id=t==null?0:validatedId(t);
                if(id<=0 || id>=before || !seen.Add(id))
                    throw new InvalidDataException("交易记录不完整或游标重复");
                next=Math.Min(next,id);
            }
            result.AddRange(rows);
            before=next;
        }
        throw new InvalidDataException("交易记录页数异常");
    }

    public record Source(long Id,string Name,string Scopes);
    public record Reading(Source Pilot, decimal? Current, List<Journal> Entries, List<Trade> Trades,
        List<Ore> Ore, string[] Missing);
    public enum Report { Wallet,Bills,Bounties,Mining }

    public async Task<Reading[]> Read(IReadOnlyList<Source> pilots,Report report,
        Func<long,CancellationToken,Task<string>> getToken,CancellationToken ct)
    {
        var result=new Reading[pilots.Count];
        var scope=report==Report.Mining?MiningScope:WalletScope;
        var options=new ParallelOptions {MaxDegreeOfParallelism=2,CancellationToken=ct};
        await Parallel.ForEachAsync(Enumerable.Range(0,pilots.Count),options,async (i,cancel)=>
        {
            var p=pilots[i];
            if(!p.Scopes.Split(' ').Contains(scope))
            {
                result[i]=new(p,null,[],[],[],["缺少"+(report==Report.Mining?"采矿":"钱包")+"只读授权"]);
                return;
            }
            string token;
            try { token=await getToken(p.Id,cancel); }
            catch(Exception) when(!cancel.IsCancellationRequested)
            {
                result[i]=new(p,null,[],[],[],["登录状态不可用"]);
                return;
            }
            var missing=new List<string>();
            async Task<T> Part<T>(string label,Task<T> task,T fallback)
            {
                try { return await task; }
                catch(Exception) when(!cancel.IsCancellationRequested)
                {
                    lock(missing)missing.Add(label);
                    return fallback;
                }
            }
            async Task<decimal?> Current()=>await Balance(p.Id,token,cancel);
            var balance=report==Report.Wallet?Part<decimal?>("余额",Current(),null):Task.FromResult<decimal?>(null);
            var trades=report==Report.Wallet?Part("交易",Transactions(p.Id,token,cancel),[]):Task.FromResult(new List<Trade>());
            var journal=report!=Report.Mining?Part("流水",Entries(p.Id,token,cancel),[]):Task.FromResult(new List<Journal>());
            var ore=report==Report.Mining?Part("采矿",Mining(p.Id,token,cancel),[]):Task.FromResult(new List<Ore>());
            await Task.WhenAll(balance,trades,journal,ore);
            result[i]=new(p,await balance,await journal,await trades,await ore,missing.ToArray());
        });
        ct.ThrowIfCancellationRequested();
        return result;
    }

    public record Item(string Name,string Category,decimal? Volume,decimal? Price);

    public static Dictionary<int,Item> Catalogue(DealerDb db,IEnumerable<int> types)
    {
        var map=new Dictionary<int,Item>();
        var ids=types.Distinct().ToArray();
        if(ids.Length==0)return map;
        using var conn=db.OpenConnection();
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT t.type_id,coalesce(nullif(t.name_zh,''),nullif(t.name_en,''),'#'||t.type_id),t.group_id,g.category_id,t.volume,
                CASE WHEN m.average_price>0 THEN m.average_price ELSE m.adjusted_price END
            FROM sde_types t LEFT JOIN sde_groups g USING(group_id) LEFT JOIN market_prices m USING(type_id)
            WHERE t.type_id IN (SELECT value FROM json_each($ids))
            """;
        cmd.Parameters.AddWithValue("$ids",JsonSerializer.Serialize(ids));
        using var reader=cmd.ExecuteReader();
        while(reader.Read())
        {
            var category=reader.GetInt32(2) switch
            {
                465 or 903=>"冰矿",1884 or >=1920 and <=1923=>"卫星矿",
                _ when !reader.IsDBNull(3) && reader.GetInt32(3)==25=>"矿石",_=>"其他"
            };
            decimal? Positive(int i)=>!reader.IsDBNull(i) && reader.GetDouble(i) is >0 and <=7.9e28?reader.GetDecimal(i):null;
            map[reader.GetInt32(0)]=new(reader.GetString(1),category,Positive(4),Positive(5));
        }
        return map;
    }

    public static decimal? Value(Ore ore, IReadOnlyDictionary<int,Item> items, IndustryStore.RefiningRecipe? recipe=null, RefiningRates? rates=null)
    {
        decimal? Price(int id,long n)=>n==0?0:items.GetValueOrDefault(id)?.Price*n;
        if(rates==null)return Price(ore.type_id,ore.quantity);
        if(recipe==null || recipe.Portion<=0 || recipe.Materials.Count==0)return null;
        var (oreRate,scrap,gas)=rates.Value;
        var rate=recipe.Gas?gas:recipe.IsOre?oreRate:scrap;
        var total=Price(ore.type_id,ore.quantity%recipe.Portion);
        foreach(var (mat,units) in recipe.Materials)
            total+=Price(mat,RefiningRates.Output(units,ore.quantity/recipe.Portion,rate));
        return total;
    }
}
