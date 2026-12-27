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

    public static (string Category,string Kind) Describe(string? reference)=>reference switch
    {
        "acceleration_gate_fee"=>("交通","加速轨道使用费"),
        "achievement_category_milestone_reward"=>("成就","分类里程碑奖励"),
        "achievement_milestone_reward"=>("成就","成就里程碑奖励"),
        "advertisement_listing_fee"=>("军团","招募广告费"),
        "agent_donation"=>("任务","代理人捐赠"),
        "agent_location_services"=>("任务","定位服务费"),
        "agent_miscellaneous"=>("任务","代理人杂费"),
        "agent_mission_collateral_paid"=>("任务","任务抵押金"),
        "agent_mission_collateral_refunded"=>("任务","退回任务抵押金"),
        "agent_mission_reward"=>("任务","任务奖励"),
        "agent_mission_reward_corporation_tax"=>("任务","任务奖励军团税"),
        "agent_mission_security_tax"=>("任务","任务安全税"),
        "agent_mission_time_bonus_reward"=>("任务","限时奖励"),
        "agent_mission_time_bonus_reward_corporation_tax"=>("任务","限时奖励军团税"),
        "agent_security_services"=>("任务","代理人安保服务"),
        "agent_services_rendered"=>("任务","代理人服务费"),
        "agents_preward"=>("任务","代理人预付奖励"),
        "air_career_program_reward"=>("成就","AIR职业计划奖励"),
        "alliance_maintainance_fee"=>("联盟","联盟维护费"),
        "alliance_registration_fee"=>("联盟","联盟注册费"),
        "allignment_based_gate_toll"=>("交通","阵营通行费"),
        "asset_safety_recovery_tax"=>("税费","资产安全回收税"),
        "bounty"=>("战斗","悬赏"),
        "bounty_prize"=>("刷怪","赏金"),
        "bounty_prize_corporation_tax"=>("刷怪","赏金军团税"),
        "bounty_prizes"=>("刷怪","赏金"),
        "bounty_reimbursement"=>("战斗","悬赏返还"),
        "bounty_surcharge"=>("战斗","悬赏附加费"),
        "brokers_fee"=>("税费","中介费"),
        "campaign_objective_isk_reward"=>("活动","战役目标奖励"),
        "campaign_objective_isk_reward_tax"=>("活动","战役目标奖励税"),
        "clone_activation"=>("克隆","克隆激活"),
        "clone_transfer"=>("克隆","克隆转移"),
        "contraband_fine"=>("税费","违禁品罚款"),
        "contract_auction_bid"=>("合同","拍卖出价"),
        "contract_auction_bid_corp"=>("合同","军团拍卖出价"),
        "contract_auction_bid_refund"=>("合同","拍卖出价退款"),
        "contract_auction_sold"=>("合同","拍卖成交"),
        "contract_brokers_fee"=>("合同","合同中介费"),
        "contract_brokers_fee_corp"=>("合同","军团合同中介费"),
        "contract_collateral"=>("合同","合同抵押金"),
        "contract_collateral_deposited_corp"=>("合同","军团缴存抵押金"),
        "contract_collateral_payout"=>("合同","抵押金赔付"),
        "contract_collateral_refund"=>("合同","抵押金退款"),
        "contract_deposit"=>("合同","合同保证金"),
        "contract_deposit_corp"=>("合同","军团合同保证金"),
        "contract_deposit_refund"=>("合同","保证金退款"),
        "contract_deposit_sales_tax"=>("合同","保证金销售税"),
        "contract_price"=>("合同","合同价款"),
        "contract_price_payment_corp"=>("合同","军团支付合同价款"),
        "contract_reversal"=>("合同","合同冲销"),
        "contract_reward"=>("合同","合同报酬"),
        "contract_reward_deposited"=>("合同","缴存合同报酬"),
        "contract_reward_deposited_corp"=>("合同","军团缴存合同报酬"),
        "contract_reward_refund"=>("合同","合同报酬退款"),
        "contract_sales_tax"=>("合同","合同销售税"),
        "copying"=>("工业","蓝图拷贝"),
        "corporate_reward_payout"=>("军团","军团奖励"),
        "corporate_reward_tax"=>("军团","军团奖励税"),
        "corporation_account_withdrawal"=>("转账","军团提款"),
        "corporation_bulk_payment"=>("转账","军团批量付款"),
        "corporation_dividend_payment"=>("军团","军团分红"),
        "corporation_liquidation"=>("军团","军团清算"),
        "corporation_logo_change_cost"=>("军团","军团标志变更费"),
        "corporation_payment"=>("转账","军团付款"),
        "corporation_registration_fee"=>("税费","军团注册费"),
        "cosmetic_market_component_item_purchase"=>("涂装","购买涂装组件"),
        "cosmetic_market_skin_purchase"=>("涂装","购买涂装"),
        "cosmetic_market_skin_sale"=>("涂装","出售涂装"),
        "cosmetic_market_skin_sale_broker_fee"=>("涂装","涂装销售中介费"),
        "cosmetic_market_skin_sale_tax"=>("涂装","涂装销售税"),
        "cosmetic_market_skin_transaction"=>("涂装","涂装交易"),
        "courier_mission_escrow"=>("任务","快递任务托管"),
        "cspa"=>("通讯","通讯费"),
        "cspaofflinerefund"=>("通讯","离线通讯费退款"),
        "daily_challenge_reward"=>("活动","每日挑战奖励"),
        "daily_goal_payouts"=>("活动","每日目标奖励"),
        "daily_goal_payouts_tax"=>("活动","每日目标奖励税"),
        "datacore_fee"=>("工业","数据核心费用"),
        "dna_modification_fee"=>("克隆","基因修改费"),
        "docking_fee"=>("交通","停靠费"),
        "duel_wager_escrow"=>("战斗","决斗赌注托管"),
        "duel_wager_payment"=>("战斗","决斗赌注支付"),
        "duel_wager_refund"=>("战斗","决斗赌注退款"),
        "ess_escrow_transfer"=>("刷怪","ESS 托管转账"),
        "external_trade_delivery"=>("市场","外部交易交割"),
        "external_trade_freeze"=>("市场","外部交易冻结"),
        "external_trade_thaw"=>("市场","外部交易解冻"),
        "factory_slot_rental_fee"=>("工业","工厂槽位租金"),
        "flux_payout"=>("超网","超网收益"),
        "flux_tax"=>("超网","超网税"),
        "flux_ticket_repayment"=>("超网","超网节点退款"),
        "flux_ticket_sale"=>("超网","超网节点销售"),
        "freelance_jobs_broadcasting_fee"=>("自由职业","自由职业广播费"),
        "freelance_jobs_duration_fee"=>("自由职业","自由职业时长费"),
        "freelance_jobs_escrow_refund"=>("自由职业","自由职业托管退款"),
        "freelance_jobs_reward"=>("自由职业","自由职业报酬"),
        "freelance_jobs_reward_corporation_tax"=>("自由职业","自由职业报酬军团税"),
        "freelance_jobs_reward_escrow"=>("自由职业","自由职业报酬托管"),
        "gm_cash_transfer"=>("转账","GM转账"),
        "gm_plex_fee_refund"=>("转账","GM伊甸币费用退款"),
        "industry_job_tax"=>("工业","工业任务税"),
        "industry_security_tax"=>("工业","工业安全税"),
        "infrastructure_hub_maintenance"=>("主权","基础设施中心维护"),
        "inheritance"=>("转账","遗产"),
        "insurance"=>("保险","舰船保险"),
        "insurgency_corruption_contribution_reward"=>("叛乱","腐蚀贡献奖励"),
        "insurgency_suppression_contribution_reward"=>("叛乱","镇压贡献奖励"),
        "item_trader_payment"=>("市场","物品交易商付款"),
        "jump_clone_activation_fee"=>("克隆","跳跃克隆激活费"),
        "jump_clone_installation_fee"=>("克隆","跳跃克隆安装费"),
        "kill_right_fee"=>("战斗","击杀权费用"),
        "lp_store"=>("忠诚点","忠诚点商店"),
        "manufacturing"=>("工业","制造"),
        "market_escrow"=>("市场","市场托管"),
        "market_fine_paid"=>("市场","市场罚款"),
        "market_provider_tax"=>("税费","市场服务税"),
        "market_security_tax"=>("税费","市场安全税"),
        "market_transaction"=>("市场","市场交易"),
        "medal_creation"=>("军团","创建勋章"),
        "medal_issued"=>("军团","颁发勋章"),
        "milestone_reward_payment"=>("成就","里程碑奖励"),
        "mission_completion"=>("任务","完成任务"),
        "mission_cost"=>("任务","任务费用"),
        "mission_expiration"=>("任务","任务过期"),
        "mission_reward"=>("任务","任务报酬"),
        "npc_bounty_security_tax"=>("刷怪","赏金安全税"),
        "office_rental_fee"=>("军团","办公室租金"),
        "operation_bonus"=>("活动","行动奖金"),
        "opportunity_reward"=>("活动","机会奖励"),
        "planetary_construction"=>("行星","行星建设"),
        "planetary_export_tax"=>("行星","行星出口税"),
        "planetary_import_tax"=>("行星","行星进口税"),
        "player_donation"=>("转账","玩家转账"),
        "player_trading"=>("市场","玩家交易"),
        "project_discovery_reward"=>("活动","探索计划奖励"),
        "project_discovery_tax"=>("活动","探索计划税"),
        "project_payouts"=>("军团","项目报酬"),
        "reaction"=>("工业","反应"),
        "redeemed_isk_token"=>("兑换","兑换星币凭证"),
        "release_of_impounded_property"=>("服务","取回扣押物品"),
        "repair_bill"=>("服务","维修费"),
        "reprocessing_tax"=>("工业","精炼税"),
        "researching_material_productivity"=>("工业","材料效率研究"),
        "researching_technology"=>("工业","技术研究"),
        "researching_time_productivity"=>("工业","时间效率研究"),
        "resource_wars_reward"=>("活动","资源战争奖励"),
        "reverse_engineering"=>("工业","逆向工程"),
        "season_challenge_reward"=>("活动","赛季挑战奖励"),
        "security_processing_fee"=>("税费","安全处理费"),
        "shares"=>("军团","股份"),
        "skill_purchase"=>("技能","购买技能"),
        "skyhook_claim_fee"=>("主权","天钩申领费"),
        "sovereignity_bill"=>("主权","主权账单"),
        "store_purchase"=>("商店","商店购买"),
        "store_purchase_refund"=>("商店","商店退款"),
        "structure_gate_jump"=>("交通","建筑跳跃星门"),
        "transaction_tax"=>("税费","交易税"),
        "under_construction"=>("工业","建造中"),
        "upkeep_adjustment_fee"=>("主权","维护调整费"),
        "war_ally_contract"=>("战争","战争盟友合同"),
        "war_fee"=>("战争","战争费用"),
        "war_fee_surrender"=>("战争","投降费用"),
        _=>("其他",string.IsNullOrWhiteSpace(reference)?"未知类型":reference)
    };

    public record Journal(long id, DateTimeOffset date, string ref_type, decimal? amount, decimal? balance,
        long? first_party_id, long? second_party_id, string description, string? reason, decimal? tax,
        long? context_id, string? context_id_type)
    {
        public bool IsBounty=>ref_type is "bounty_prize" or "bounty_prizes";
        public string Category=>Describe(ref_type).Category;
        public string Kind=>Describe(ref_type).Kind;

        // Only explicit type:count pairs give a count. ESI can also supply truncated or free-form reasons.
        public long? Kills()
        {
            if(!IsBounty || string.IsNullOrWhiteSpace(reason))return null;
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

    public Task<List<Journal>> Entries(long id,string token,CancellationToken ct)=>
        ReadJournalAsync(esi,$"/characters/{id}/wallet/journal/",token,ct);

    internal static async Task<List<Journal>> ReadJournalAsync(IEsiClient esi,string path,string token,CancellationToken ct)
    {
        var rows=await CharacterSyncService.ReadPagesAsync<Journal>(esi,path,token,ct,requirePages:true);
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

    public record Statement(DateTime StartUtc,DateTime EndUtc,decimal Opening,decimal Net,decimal Closing,bool Matches);

    // Anchor on a reported balance. The first entry is already included in that balance.
    public static Statement? Reconcile(Reading reading)
    {
        if(reading.Entries.Count<2)return null;
        var rows=reading.Entries.OrderBy(e=>e.date).ThenBy(e=>e.id).ToArray();
        if(rows[0].balance is not decimal opening || rows[^1].balance is not decimal closing)return null;
        decimal net=0;
        bool matches=true;
        foreach(var row in rows.Skip(1))
        {
            if(row.amount is not decimal amount)return null;
            net+=amount;
            if(row.balance is decimal balance && opening+net!=balance)matches=false;
        }
        return new(rows[0].date.UtcDateTime,rows[^1].date.UtcDateTime,opening,net,closing,matches);
    }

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
                catch(Exception ex) when(!cancel.IsCancellationRequested)
                {
                    if(ex is EsiHttpException { StatusCode:System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized })
                        label+="未授权";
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
