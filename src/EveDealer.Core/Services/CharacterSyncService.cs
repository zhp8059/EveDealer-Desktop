using System.Text.Json;
using System.Text.Json.Serialization;
using EveDealer.Core.Auth;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Core.Storage;

namespace EveDealer.Core.Services;

/// <summary>
/// 阶段 2 私有 ESI 角色数据同步服务（资产、蓝图、工业任务、个人挂单、技能、职位、位置与财富快照）。
/// </summary>
public sealed class CharacterSyncService
{
    private readonly IEsiClient _esi;
    private readonly SsoAuthService _sso;
    private readonly DealerDb _db;
    private readonly CharacterStore _chars;

    public CharacterSyncService(IEsiClient esi, SsoAuthService sso, DealerDb db, CharacterStore chars)
    {
        _esi = esi;
        _sso = sso;
        _db = db;
        _chars = chars;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long,SemaphoreSlim> _pilotLocks = new();

    public async Task<(int Done,int Total)> SyncPilotsAsync(List<string> notes,
        IProgress<(string Message,double Percent)> progress,CancellationToken ct,MarketSyncService? market=null)
    {
        ct.ThrowIfCancellationRequested();
        var pilots=_db.ListPilots();
        if(market==null)return await SyncGroupAsync(pilots,notes,progress,null,ct);

        async Task<string?> Quote(Func<Task> fetch,string failure)
        {
            try {await fetch();return null;}
            catch(Exception) when(!ct.IsCancellationRequested){return failure;}
        }
        progress.Report(("正在刷新全服均价、伊甸币与角色…",1));
        var quotes=Task.WhenAll(
            Quote(()=>market.SyncGlobalPricesAsync(ct),"全服均价未更新"),
            Quote(()=>market.SyncPlexAsync(ct),"伊甸币报价未更新"));
        var sync=SyncGroupAsync(pilots,notes,progress,quotes,ct);
        await Task.WhenAll(quotes,sync);
        ct.ThrowIfCancellationRequested();
        notes.InsertRange(0,(await quotes).OfType<string>());
        return await sync;
    }

    public async Task<string> SyncSignedInAsync(ExtendedServices extended, long? login, Task pricesReady,
        IProgress<(string Message,double Percent)> progress, CancellationToken ct, CorporationSession? corporations=null)
    {
        ct.ThrowIfCancellationRequested();
        var pilots = _db.ListPilots(signedInOnly:true).Where(p => login == null || p.CharacterId == login).ToList();
        if (pilots.Count == 0) return "";
        var notes = new List<string>();
        var (done,total) = await SyncGroupAsync(pilots, notes, progress, pricesReady, ct);
        var jobs = login==null && corporations!=null
            ? await corporations.RefreshAllAsync(progress,ct)
            : await SyncIndustryAsync(extended,login,ct,corporateOnly:true);
        var message = $"角色同步 {done}/{total} · 今日净值" + (notes.Count == 0 ? "已更新" : $" · {notes.Count} 项提示 · {notes[0]}");
        return jobs.Length == 0 ? message : message + " · " + jobs;
    }

    async Task<(int Done,int Total)> SyncGroupAsync(List<(long CharacterId,string CharacterName,string Scopes)> pilots,
        List<string> notes, IProgress<(string Message,double Percent)> progress, Task? pricesReady, CancellationToken ct)
    {
        int done=0, started=0;
        // Only public corporation names are shared, and only within this refresh.
        var corporations=new Dictionary<long,Task<string>>();
        Task<string> Name(long corp,CancellationToken token)
        {
            lock(corporations)
            {
                if(!corporations.TryGetValue(corp,out var task))
                    corporations[corp]=task=ReadCorpNameAsync(corp,token);
                return task;
            }
        }
        var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct };
        await Parallel.ForEachAsync(pilots,options,async (pilot,token) =>
        {
            int i=Interlocked.Increment(ref started);
            progress.Report(($"{i}/{pilots.Count} · {pilot.CharacterName}",10+90d*(i-1)/pilots.Count));
            try
            {
                var summary=await SyncPilotAsync(pilot.CharacterId,null,token,pricesReady,Name);
                Interlocked.Increment(ref done);
                var notice=summary.SnapshotNotice??summary.Warnings.FirstOrDefault();
                if(notice!=null)lock(notes) notes.Add($"{pilot.CharacterName} · {notice}");
            }
            catch(Exception ex) when(!token.IsCancellationRequested)
            {
                lock(notes) notes.Add($"{pilot.CharacterName} · 刷新失败（{ex.GetType().Name}）");
            }
        });
        ct.ThrowIfCancellationRequested();
        return (done,pilots.Count);
    }

    public Task<CharacterSyncSummary> SyncCharacterAsync(
        long characterId,
        IProgress<(string Message, double Percent)>? progress = null,
        CancellationToken ct = default, Task? pricesReady = null)
        => SyncPilotAsync(characterId,progress,ct,pricesReady,ReadCorpNameAsync);

    public Task<CharacterSyncSummary> SyncModuleAsync(long characterId,string module,CancellationToken ct)
    {
        if(module is not ("profile" or "assets" or "blueprints" or "jobs" or "orders"))
            throw new ArgumentOutOfRangeException(nameof(module));
        return SyncPilotAsync(characterId,null,ct,null,ReadCorpNameAsync,module);
    }

    private async Task<string> ReadCorpNameAsync(long id,CancellationToken ct)
    {
        var response=await _esi.GetAsync($"/corporations/{id}/",ct:ct);
        return EsiClient.Deserialize<CorpPublicDto>(response.Body).Name??"";
    }

    private async Task<CharacterSyncSummary> SyncPilotAsync(long characterId,
        IProgress<(string Message,double Percent)>? progress, CancellationToken ct, Task? pricesReady,
        Func<long,CancellationToken,Task<string>> readName,string? module=null)
    {
        var gate = _pilotLocks.GetOrAdd(characterId, _ => new SemaphoreSlim(1,1));
        await gate.WaitAsync(ct);
        try { return await SyncOneAsync(characterId, progress, ct, pricesReady, readName,module); }
        finally { gate.Release(); }
    }

    private async Task<CharacterSyncSummary> SyncOneAsync(long characterId,
        IProgress<(string Message,double Percent)>? progress, CancellationToken ct, Task? pricesReady,
        Func<long,CancellationToken,Task<string>> readName,string? module=null)
    {
        AuthTokenRecord tokenRec;
        string accessToken;
        try
        {
            (accessToken,tokenRec) = await _sso.GetSessionAsync(characterId,ct);
        }
        catch
        {
            if(module is null or "assets")_chars.MarkAssetFailure(characterId, ct.IsCancellationRequested);
            throw;
        }
        // Cancellation before or during pagination must not promote an old balance.
        bool assetsFinished=false;
        using var read=CancellationTokenSource.CreateLinkedTokenSource(ct);
        void Changed(long id)
        {
            if(id!=characterId)return;
            try { read.Cancel(); }
            catch(ObjectDisposedException) { } // The last request already completed.
        }
        _db.AuthorizationChanged+=Changed;
        try
        {
            if(tokenRec.NeedsRelogin || _db.GetToken(characterId)!=tokenRec)
                throw new InvalidDataException("角色授权已变更，请重新同步。");
            return await SyncWithTokenAsync(characterId, tokenRec, accessToken, progress, read.Token, ()=>assetsFinished=true, pricesReady, readName,module);
        }
        catch (Exception) when(ct.IsCancellationRequested && !assetsFinished && module is null or "assets")
        {
            _chars.MarkAssetFailure(characterId,true);
            throw;
        }
        finally { _db.AuthorizationChanged-=Changed; }
    }

    sealed record Affiliation(long character_id,long corporation_id);

    public async Task<string> SyncIndustryAsync(ExtendedServices extended, long? login, CancellationToken ct, bool corporateOnly=false)
    {
        ct.ThrowIfCancellationRequested();
        var pilots = _db.ListPilots(signedInOnly:true).Where(p => login == null || login == p.CharacterId).ToArray();
        var stamps = _chars.SnapshotTimes();
        bool Cached(long id,string module) => login == null && StartupMarketSync.Fresh(stamps.GetValueOrDefault((id,module)));
        long[] WithScope(string scope) => pilots.Where(p => p.Scopes.Split(' ').Contains(scope)).Select(p => p.CharacterId).ToArray();
        var personal = corporateOnly ? [] : WithScope("esi-industry.read_character_jobs.v1");
        var corporate = WithScope("esi-industry.read_corporation_jobs.v1");
        if (personal.Length + corporate.Length == 0) return "";
        int updated = 0, companies = 0, failures = 0, cached = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct };
        await Parallel.ForEachAsync(personal, options, async (id, token) =>
        {
            if (Cached(id,"jobs")) { Interlocked.Increment(ref cached); return; }
            try
            {
                await SyncJobsAsync(id, await _sso.GetValidAccessTokenAsync(id,token), token);
                Interlocked.Increment(ref updated);
            }
            catch (Exception) when (!token.IsCancellationRequested) { Interlocked.Increment(ref failures); }
        });

        // Resolve current memberships in bulk. Only try pilots in that corporation, one at a time.
        var members = new Dictionary<long,long>();
        foreach (var batch in corporate.Chunk(1000))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var response = await _esi.PostAsync("/characters/affiliation/",batch,ct:ct);
                var rows = EsiClient.Deserialize<Affiliation[]>(response.Body).ToDictionary(a => a.character_id);
                foreach (long id in batch)
                {
                    if (rows.TryGetValue(id,out var a) && a.corporation_id > 0) members.Add(id,a.corporation_id);
                    else failures++;
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { failures += batch.Length; }
        }
        await Parallel.ForEachAsync(members.GroupBy(m => m.Value), options, async (group, token) =>
        {
            if (Cached(group.Key,"corp.jobs")) { Interlocked.Increment(ref cached); return; }
            foreach (var member in group)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var access = await _sso.GetValidAccessTokenAsync(member.Key,token);
                    await extended.SyncJobsAsync(group.Key,access,token);
                    Interlocked.Increment(ref companies);
                    return;
                }
                catch (EsiHttpException e) when ((int)e.StatusCode is 420 or 429) { break; }
                catch (Exception) when (!token.IsCancellationRequested) { /* Try another authorized pilot. */ }
            }
            Interlocked.Increment(ref failures);
        });
        ct.ThrowIfCancellationRequested();
        return (corporateOnly ? $"军团任务更新 {companies} 个" : $"工业任务已更新 {updated} 个角色、{companies} 个军团") +
            (cached > 0 ? $" · 复用 {cached} 项缓存" : "") +
            (failures > 0 ? $" · {failures} 项未更新，保留历史，请核对军职与授权或稍后重试" : "");
    }

    public Task<int> SyncJobsAsync(long characterId,string accessToken,CancellationToken ct)=>
        _chars.RefreshAsync(characterId,"jobs",()=>LoadJobsAsync(characterId,accessToken,ct),ct);

    private async Task<int> LoadJobsAsync(long characterId,string accessToken,CancellationToken ct)
    {
        var response=await _esi.GetAsync($"/characters/{characterId}/industry/jobs/",
            new Dictionary<string,string>{["include_completed"]="true"},accessToken,ct:ct);
        var dtos=EsiClient.Deserialize<List<EsiJobDto>>(response.Body);
        if(dtos.Any(j=>j.JobId<=0 || j.ActivityId<=0 || string.IsNullOrWhiteSpace(j.Status)) ||
           dtos.DistinctBy(j=>j.JobId).Count()!=dtos.Count)
            throw new InvalidDataException("工业任务记录不完整");
        var jobs=dtos.Select(j=>new IndustryJobRow(characterId,"character",j.JobId,j.InstallerId,j.FacilityId,j.StationId,
            j.ActivityId,j.BlueprintId,j.BlueprintTypeId,j.ProductTypeId,j.Runs,j.Cost??0,j.Status!,j.Duration,
            j.StartDate??"",j.EndDate??""){CostKnown=j.Cost.HasValue,LicensedRuns=j.LicensedRuns,SuccessfulRuns=j.SuccessfulRuns}).ToList();
        ct.ThrowIfCancellationRequested();
        _chars.ReplaceIndustryJobs(characterId,"character",jobs,merge:true);
        return jobs.Count;
    }

    private async Task<CharacterSyncSummary> SyncWithTokenAsync(long characterId, AuthTokenRecord tokenRec,
        string accessToken, IProgress<(string Message,double Percent)>? progress, CancellationToken ct, Action assetsDone, Task? pricesReady,
        Func<long,CancellationToken,Task<string>> readName,string? module=null)
    {
        var scopes = tokenRec.Scopes.Split(' ').ToHashSet(StringComparer.Ordinal);
        var warnings = new List<string>();
        // 1. 角色公开信息与军团名
        progress?.Report(($"正在同步角色资料 ({tokenRec.CharacterName})...", 10));
        var prior=_chars.ListCharacters(characterId).SingleOrDefault();
        long corpId = prior?.CorporationId??0, allyId = prior?.AllianceId??0;
        var corpName = prior?.CorporationName??"";
        // Location and roles do not depend on public affiliation. Join both branches before saving.
        long sysId = prior?.SolarSystemId??0, staId = prior?.StationId??0;
        string? newRoles = null, profileWarning = null;
        void Warn(string message){lock(warnings)warnings.Add(message);}
        if(module is null or "profile")await Task.WhenAll(ProfileAsync(),LocationAsync(),RolesAsync());
        if (profileWarning != null) warnings.Add(profileWarning);
        var rolesJson = newRoles ?? (prior?.CorporationId==corpId ? prior.RolesJson : "[]");

        async Task ProfileAsync()
        {
            try
            {
                var resp = await _esi.GetAsync($"/characters/{characterId}/", ct: ct);
                var info = EsiClient.Deserialize<CharPublicDto>(resp.Body);
                if(info.CorporationId<=0)throw new InvalidDataException("角色资料缺少军团 ID");
                if(corpId!=info.CorporationId)corpName="";
                corpId = info.CorporationId;
                allyId = info.AllianceId ?? 0;
                try { corpName=await readName(corpId,ct); }
                catch (Exception) when (!ct.IsCancellationRequested) { }
            }
            catch (Exception ex) when(!ct.IsCancellationRequested) { profileWarning=$"公开资料：{ex.Message}"; }
        }

        // 2. 位置与职位
        async Task LocationAsync()
        {
            if (scopes.Contains("esi-location.read_location.v1"))
            try
            {
                var locResp = await _esi.GetAsync($"/characters/{characterId}/location/", bearerToken: accessToken, ct: ct);
                var loc = EsiClient.Deserialize<CharLocationDto>(locResp.Body);
                sysId = loc.SolarSystemId;
                staId = loc.StationId ?? loc.StructureId ?? 0;
            }
            catch (Exception ex) when(!ct.IsCancellationRequested) { Warn($"位置：{ex.Message}"); }
        }

        async Task RolesAsync()
        {
            if (scopes.Contains("esi-characters.read_corporation_roles.v1"))
            try
            {
                var rResp = await _esi.GetAsync($"/characters/{characterId}/roles/", bearerToken: accessToken, ct: ct);
                newRoles = rResp.Body;
            }
            catch (Exception ex) when(!ct.IsCancellationRequested) { Warn($"职位：{ex.Message}"); }
        }

        var skills = new List<CharacterSkillRow>();
        var assets = new List<AssetRow>();
        var blueprints = new List<BlueprintInstanceRow>();
        var activeOrders = new List<CharacterOrderRow>();
        int jobs=0;
        double wallet=prior?.WalletBalance??0;
        bool assetsSynced=false,blueprintsSynced=false,ordersSynced=false,walletSynced=false;
        bool walletGranted=scopes.Contains("esi-wallet.read_character_wallet.v1");

        if(module==null)
        {
            progress?.Report(("正在同步角色技能、工业任务与订单...",25));
            await Task.WhenAll(SkillsAsync(),JobsAsync(),OrdersAsync());
            ct.ThrowIfCancellationRequested();
            progress?.Report(("正在同步个人资产、蓝图与钱包...",60));
            await Task.WhenAll(AssetsAsync(),BlueprintsAsync(),WalletAsync());
        }
        else
        {
            await (module switch
            {
                "profile"=>WalletAsync(),
                "jobs"=>JobsAsync(),
                "orders"=>OrdersAsync(),
                "assets"=>AssetsAsync(),
                "blueprints"=>BlueprintsAsync(),
                _=>throw new ArgumentOutOfRangeException(nameof(module))
            });
        }
        ct.ThrowIfCancellationRequested();

        async Task SkillsAsync()
        {
            if (scopes.Contains("esi-skills.read_skills.v1"))
            try
            {
                var sResp = await _esi.GetAsync($"/characters/{characterId}/skills/", bearerToken: accessToken, ct: ct);
                var sDto = EsiClient.Deserialize<CharSkillsRespDto>(sResp.Body);
                foreach (var sk in sDto.Skills ?? throw new InvalidDataException("缺少技能列表"))
                    skills.Add(new CharacterSkillRow(characterId, sk.SkillId, sk.ActiveSkillLevel, sk.TrainedSkillLevel, sk.SkillpointsInSkill));
                ct.ThrowIfCancellationRequested();
                _chars.ReplaceSkills(characterId, skills);
            }
            catch (Exception ex) when(!ct.IsCancellationRequested) { Warn($"技能：{ex.Message}"); }
        }

        async Task JobsAsync()
        {
            if (scopes.Contains("esi-industry.read_character_jobs.v1"))
            try { jobs=await SyncJobsAsync(characterId,accessToken,ct); }
            catch (Exception ex) when(!ct.IsCancellationRequested) { Warn($"工业任务：{ex.Message}"); }
        }

        async Task AssetsAsync()
        {
            if (scopes.Contains("esi-assets.read_assets.v1"))
            try
            {
                assets = await ReadAssetsAsync(_esi,_chars,characterId,false,accessToken,ct);
                assetsSynced = true;
            }
            catch (Exception ex) when(!ct.IsCancellationRequested) { _chars.MarkAssetFailure(characterId); Warn($"资产：{ex.Message}"); }

            assetsDone();
        }

        async Task BlueprintsAsync()
        {
            if (scopes.Contains("esi-characters.read_blueprints.v1"))
            try
            {
                blueprints = await ReadBlueprintsAsync(_esi,characterId,false,accessToken,ct);
                ct.ThrowIfCancellationRequested();
                _chars.ReplaceBlueprints(characterId, "character", blueprints);
                blueprintsSynced=true;
            }
            catch (Exception ex) when(!ct.IsCancellationRequested) { _chars.MarkModuleFailure(characterId,"blueprints"); Warn($"蓝图：{ex.Message}"); }
        }

        async Task OrdersAsync()
        {
            if (scopes.Contains("esi-markets.read_character_orders.v1"))
            try
            {
                var path = $"/characters/{characterId}/orders/";
                var oResp = await _esi.GetAsync(path, bearerToken: accessToken, ct: ct);
                var times=new PageTimes();
                foreach (var o in await ReadPagesAsync<EsiOrderDto>(_esi,path,accessToken,ct,times:times,firstPage:oResp))
                    activeOrders.Add(NormalizeOrder(characterId, o, true));
                if(activeOrders.Any(o=>o.OrderId<=0 || o.TypeId<=0 || o.VolumeRemain<0 || o.Price<=0 || !double.IsFinite(o.Price)) ||
                   activeOrders.DistinctBy(o=>o.OrderId).Count()!=activeOrders.Count)
                    throw new InvalidDataException("当前订单存在无效或重复记录");
                ct.ThrowIfCancellationRequested();
                _chars.ReplaceCharacterOrders(characterId, true, activeOrders, times.Latest);
                ordersSynced = true;

                var history = await ReadPagesAsync<EsiOrderDto>(_esi,path+"history/",accessToken,ct,requirePages:true);
                if(history.Any(o=>o.OrderId<=0 || o.TypeId<=0 || o.State=="active") ||
                   history.DistinctBy(o=>o.OrderId).Count()!=history.Count)
                    throw new InvalidDataException("订单历史存在无效或重复记录，保留上次历史");
                var histOrders = history.Select(o => NormalizeOrder(characterId, o, false)).ToList();
                ct.ThrowIfCancellationRequested();
                _chars.ReplaceCharacterOrders(characterId, false, histOrders);
            }
            catch (Exception ex) when(!ct.IsCancellationRequested) {
                if(!ordersSynced) _chars.MarkModuleFailure(characterId,"orders");
                Warn($"个人挂单：{ex.Message}");
            }
        }

        async Task WalletAsync()
        {
            if (walletGranted)
            {
                try
                {
                    var wResp = await _esi.GetAsync($"/characters/{characterId}/wallet/", bearerToken: accessToken, ct: ct);
                    wallet = (double)EsiClient.Deserialize<decimal>(wResp.Body);
                    walletSynced = true;
                }
                catch(Exception ex) when(!ct.IsCancellationRequested){Warn($"钱包：{ex.Message}");}
            }
        }

        // 9. 保存角色资料与当日财富快照
        if(module is null or "profile")
            _chars.UpsertCharacter(new CharacterProfileRecord(
                characterId, tokenRec.CharacterName, corpId, corpName, allyId,
                wallet, rolesJson, sysId, staId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()), walletSynced, walletGranted && !walletSynced);

        if(module!=null)
        {
            if((assetsSynced || blueprintsSynced) && !await ResolvePlacesAsync(_esi,_chars,characterId,false,accessToken,ct,
                assets,blueprints,scopes.Contains("esi-universe.read_structures.v1"),includeJobs:false))
                warnings.Add("ESI 限流，部分位置名称未更新。");
            return Summary(null);
        }

        string? snapshotNotice = null;
        var missing = new List<string>();
        if (walletGranted && !walletSynced) missing.Add("钱包");
        if (!ordersSynced) missing.Add("当前订单");
        if (!assetsSynced) missing.Add("资产");
        if (!blueprintsSynced) missing.Add("蓝图");
        if (missing.Count == 0)
        {
            // Quotes may still be downloading on first launch. Never wait for all Jita pages or the SDE import.
            if (pricesReady != null) await pricesReady.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            var (_,_,value,gaps,_) = _chars.InventoryValues(characterId).SingleOrDefault();
            if (gaps > 0 && value == 0 && _db.GetGlobalPricesUpdatedAt()==null) missing.Add("全部资产物价");
            else
            {
                var personal = activeOrders.Where(o=>o.IsPersonalWealthOrder);
                var sell = personal.Where(o=>!o.IsBuyOrder).Sum(o=>o.Price*o.VolumeRemain);
                var escrow = personal.Where(o=>o.IsBuyOrder).Sum(o=>o.Price*o.VolumeRemain);
                var cash = walletSynced ? wallet : 0;
                var snap = new WealthSnapshotRow(characterId,DateTime.UtcNow.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture),
                    cash,value,escrow,sell,cash+value+sell,gaps,walletSynced);
                ct.ThrowIfCancellationRequested();
                if (!_chars.UpsertWealthSnapshot(snap,automatic:true))
                    snapshotNotice = $"保留今日覆盖更全的快照，本次{snap.Coverage}";
                else if (snap.Partial) snapshotNotice = $"已更新今日已知净值 · {snap.Coverage}";
            }
        }
        if (missing.Count > 0) snapshotNotice = $"未更新今日净值快照，缺少{string.Join("、",missing)}。";
        if (assetsSynced && !await ResolvePlacesAsync(_esi,_chars,characterId,false,accessToken,ct,assets,
                blueprintsSynced ? blueprints : null, scopes.Contains("esi-universe.read_structures.v1")))
            warnings.Add("ESI 限流，部分位置名称未更新。");

        progress?.Report(($"角色 {tokenRec.CharacterName} 同步完成", 100));
        return Summary(snapshotNotice);

        CharacterSyncSummary Summary(string? notice)=>new(
            characterId, tokenRec.CharacterName,
            assets.Count(a=>a.TypeId!=29668), blueprints.Count, jobs, activeOrders.Count(o=>!o.IsCorporation), skills.Count, wallet, warnings, notice);
    }

    internal sealed class PageTimes
    {
        public long Earliest=long.MaxValue;
        public DateTimeOffset? Latest;
    }

    internal static async Task<List<T>> ReadPagesAsync<T>(IEsiClient esi,string path,string? token,CancellationToken ct,bool completed=false,bool requirePages=false,PageTimes? times=null,int? marketType=null,EsiResponse? firstPage=null)
    {
        async Task<(List<T> Rows,int Pages)> Page(int page,int? expected)
        {
            ct.ThrowIfCancellationRequested();
            var query=new Dictionary<string,string>{{"page",page.ToString()}};
            if(completed)query["include_completed"]="true";
            if(marketType is int type)
            {
                query["order_type"]="all";
                if(type>0)query["type_id"]=type.ToString();
            }
            var response=page==1 && firstPage!=null ? firstPage : await esi.GetAsync(path,query,token,ct:ct);
            if(response.StatusCode!=System.Net.HttpStatusCode.OK)
                throw new InvalidDataException("分页响应不完整，保留上次快照");
            if (response.XPages is null && (requirePages || typeof(T)==typeof(EsiAssetDto) || typeof(T)==typeof(EsiBlueprintDto)))
                throw new InvalidDataException("分页数缺失，保留上次快照");
            var total=response.XPages??1;
            if(total<1 || total>10000 || (expected.HasValue && total!=expected))
                throw new InvalidDataException("分页总数异常或发生变化，保留上次快照");
            var rows=EsiClient.Deserialize<List<T>>(response.Body);
            if(total>1 && rows.Count==0)throw new InvalidDataException("分页内容为空，保留上次快照");
            if (times != null)
            {
                lock (times)
                {
                    // Stock deductions need every page fresh. Orders may lag until the last page expires.
                    times.Earliest=Math.Min(times.Earliest,response.Expires?.ToUnixTimeSeconds()??0);
                    if(times.Latest==null || response.Expires>times.Latest)times.Latest=response.Expires;
                }
            }
            return (rows,total);
        }

        var (result,pages)=await Page(1,null);
        if(typeof(T)==typeof(RegionalOrder) && pages>3)
        {
            var parts=new List<T>[pages-1];
            await Parallel.ForEachAsync(Enumerable.Range(2,pages-1),new ParallelOptions{MaxDegreeOfParallelism=6,CancellationToken=ct},
                async (page,_)=>parts[page-2]=(await Page(page,pages)).Rows);
            foreach(var part in parts)result.AddRange(part);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        for(int page=2;page<=pages;page+=2)
        {
            if(page==pages)result.AddRange((await Page(page,pages)).Rows);
            else
                foreach(var part in await Task.WhenAll(Page(page,pages),Page(page+1,pages)))
                    result.AddRange(part.Rows);
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    public Task<PilotReads.Divisions> ReadDivisionsAsync(long corp,long viewer,string token,CancellationToken ct)=>
        _chars.RefreshAsync(corp,"corp.divisions",()=>LoadDivisionsAsync(corp,viewer,token,ct),ct);

    private async Task<PilotReads.Divisions> LoadDivisionsAsync(long corp,long viewer,string token,CancellationToken ct)
    {
        try
        {
            var divisions=await new PilotReads(_esi).Departments(corp,token,ct);
            ct.ThrowIfCancellationRequested();
            _chars.ReplaceHangars(corp,viewer,divisions);
            return divisions;
        }
        catch(EsiHttpException ex) when(ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
        {
            _chars.ReplaceHangars(corp,viewer,null);
            throw;
        }
    }

    internal static Task<List<AssetRow>> SyncCorpAssetsAsync(IEsiClient esi,CharacterStore chars,long corp,string token,CancellationToken ct,long viewer)=>
        chars.RefreshAsync(corp,"corp.assets",async ()=>
        {
            try { return await ReadAssetsAsync(esi,chars,corp,true,token,ct,viewer); }
            catch { chars.MarkModuleFailure(corp,"corp.assets"); throw; }
        },ct);

    public async Task<string> SyncCorporationAssetsAsync(long? corporationId, CancellationToken ct)
    {
        var pilots = _db.ListPilots(signedInOnly:true).ToDictionary(p=>p.CharacterId,p=>p.Scopes.Split(' '));
        var divisionScope=PilotReads.Required(PilotReads.Resource.Divisions);
        var groups = _chars.ListCharacters().Where(c=>c.CorporationId>0 &&
            (!corporationId.HasValue || c.CorporationId==corporationId)).GroupBy(c=>c.CorporationId);
        int updated=0, skipped=0, unauthorized=0, count=0, missingNames=0;
        string? failure=null;
        string? paused=null;
        var options=new ParallelOptions {MaxDegreeOfParallelism=2,CancellationToken=ct};
        await Parallel.ForEachAsync(groups,options,async (group,ct)=>
        {
            if(Volatile.Read(ref paused)!=null)return;
            ct.ThrowIfCancellationRequested();
            var readers=group.Where(c=>pilots.TryGetValue(c.CharacterId,out var scopes) && scopes.Contains(CorporationRead.Assets.Scope)).ToArray();
            if(readers.Length==0) { Interlocked.Increment(ref unauthorized); return; }
            var done=false;
            foreach (var pilot in readers)
            {
                try
                {
                    var token=await _sso.GetValidAccessTokenAsync(pilot.CharacterId,ct);
                    var assets=await SyncCorpAssetsAsync(_esi,_chars,group.Key,token,ct,pilot.CharacterId);
                    Interlocked.Add(ref count,assets.Count);
                    Interlocked.Increment(ref updated);
                    done=true;
                    if (!await ResolvePlacesAsync(_esi,_chars,group.Key,true,token,ct,assets,
                        readStructures:pilots[pilot.CharacterId].Contains("esi-universe.read_structures.v1")))
                    {
                        Interlocked.Exchange(ref paused,"位置名称和后续读取");
                        return;
                    }
                    break;
                }
                catch (EsiHttpException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
                {
                    Interlocked.CompareExchange(ref failure,CorporationRead.Assets.Failure(ex),null);
                }
                catch (EsiHttpException ex) when ((int)ex.StatusCode is 420 or 429) { throw; }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Interlocked.CompareExchange(ref failure,ex.Message,null);
                    break;
                }
            }
            if (!done) { _chars.MarkModuleFailure(group.Key,"corp.assets"); Interlocked.Increment(ref skipped); return; }
            if(Volatile.Read(ref paused)!=null)return;
            // Inventory and division access can belong to different members of the same corporation.
            foreach(var reader in group.Where(c=>pilots.TryGetValue(c.CharacterId,out var scopes) && scopes.Contains(divisionScope)))
            {
                try
                {
                    var token=await _sso.GetValidAccessTokenAsync(reader.CharacterId,ct);
                    await ReadDivisionsAsync(group.Key,reader.CharacterId,token,ct);
                    break;
                }
                catch(EsiHttpException ex) when(ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized) { }
                catch(EsiHttpException ex) when((int)ex.StatusCode is 420 or 429)
                { Interlocked.Exchange(ref paused,"分区名称和后续读取"); return; }
                catch(Exception) when(!ct.IsCancellationRequested) { Interlocked.Increment(ref missingNames); break; }
            }
        });
        ct.ThrowIfCancellationRequested();
        if(paused!=null)return $"已刷新 {updated} 个军团 · ESI 限流，{paused}已暂停。";
        if (updated==0) throw new InvalidOperationException(failure ?? "该范围没有已授权军团资产的角色，请检查角色授权及军团归属。");
        return $"已刷新 {updated} 个军团 · 库存 {count} 条" +
            (unauthorized>0 ? $" · 未授权跳过 {unauthorized} 个军团" : "") +
            (missingNames>0 ? $" · {missingNames} 个军团分区名未更新" : "") +
            (skipped>0 ? $" · {skipped} 个未刷新，{failure ?? "缺少军团资产授权"}" : "");
    }

    static async Task<List<AssetRow>> ReadAssetsAsync(IEsiClient esi,CharacterStore chars,long id,bool corp,string token,CancellationToken ct,long? viewer=null)
    {
        var owner=corp?"corporation":"character";
        var times=new PageTimes();
        var rows=await ReadPagesAsync<EsiAssetDto>(esi,$"/{owner}s/{id}/assets/",token,ct,times:times);
        var seen = new HashSet<long>(rows.Count);
        foreach (var a in rows)
            if(a.ItemId<=0 || a.TypeId<=0 || a.Quantity<=0 || a.LocationId<=0 || !seen.Add(a.ItemId))
                throw new InvalidDataException("资产记录不完整");
        var result=rows.Select(a=>new AssetRow(id,owner,a.ItemId,a.TypeId,a.LocationId,a.LocationType??"",
            a.LocationFlag??"",a.Quantity,a.IsSingleton,a.IsBlueprintCopy??false)).ToList();
        ct.ThrowIfCancellationRequested();
        chars.ReplaceAssets(id,owner,result,times.Earliest,viewer:viewer);
        return result;
    }

    internal static async Task<List<BlueprintInstanceRow>> ReadBlueprintsAsync(IEsiClient esi,long id,bool corp,string token,CancellationToken ct)
    {
        var owner=corp?"corporation":"character";
        var rows=await ReadPagesAsync<EsiBlueprintDto>(esi,$"/{owner}s/{id}/blueprints/",token,ct);
        if(rows.Any(b=>b.ItemId<=0 || b.TypeId<=0 || b.LocationId<=0 || b.Quantity==0) ||
           rows.DistinctBy(b=>b.ItemId).Count()!=rows.Count)
            throw new InvalidDataException("蓝图记录不完整或分页重复");
        return rows.Select(b=>new BlueprintInstanceRow(id,owner,b.ItemId,b.TypeId,b.LocationId,
            b.LocationFlag??"",b.Quantity,b.TimeEfficiency,b.MaterialEfficiency,b.Runs)).ToList();
    }
    private static CharacterOrderRow NormalizeOrder(long characterId, EsiOrderDto o, bool active) =>
        new(characterId, o.OrderId, o.TypeId, o.RegionId, o.LocationId, o.IsBuyOrder, o.IsCorporation,
            o.Price, o.VolumeTotal, o.VolumeRemain, Math.Max(1, o.MinVolume), o.Issued ?? "", o.Duration,
            active ? "active" : (o.State ?? "unknown")) { Range=o.Range??"" };

    private sealed class CharPublicDto
    {
        [JsonPropertyName("corporation_id")] public long CorporationId { get; set; }
        [JsonPropertyName("alliance_id")] public long? AllianceId { get; set; }
    }
    private sealed class CorpPublicDto { [JsonPropertyName("name")] public string? Name { get; set; } }
    private sealed class CharLocationDto
    {
        [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
        [JsonPropertyName("station_id")] public long? StationId { get; set; }
        [JsonPropertyName("structure_id")] public long? StructureId { get; set; }
    }
    private sealed class CharSkillsRespDto { [JsonPropertyName("skills")] public List<EsiSkillDto>? Skills { get; set; } }
    private sealed class EsiSkillDto
    {
        [JsonPropertyName("skill_id")] public int SkillId { get; set; }
        [JsonPropertyName("active_skill_level")] public int ActiveSkillLevel { get; set; }
        [JsonPropertyName("trained_skill_level")] public int TrainedSkillLevel { get; set; }
        [JsonPropertyName("skillpoints_in_skill")] public long SkillpointsInSkill { get; set; }
    }
    // Share only common ESI tags, never intern arbitrary server strings.
    private sealed class AssetTagConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options) =>
            reader.ValueTextEquals("station"u8) ? "station" :
            reader.ValueTextEquals("Hangar"u8) ? "Hangar" :
            reader.ValueTextEquals("item"u8) ? "item" :
            reader.ValueTextEquals("Cargo"u8) ? "Cargo" : reader.GetString();

        public override void Write(Utf8JsonWriter writer,string value,JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    private sealed class EsiAssetDto
    {
        [JsonPropertyName("item_id")] public long ItemId { get; set; }
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("location_id")] public long LocationId { get; set; }
        [JsonPropertyName("location_type"), JsonConverter(typeof(AssetTagConverter))] public string? LocationType { get; set; }
        [JsonPropertyName("location_flag"), JsonConverter(typeof(AssetTagConverter))] public string? LocationFlag { get; set; }
        [JsonPropertyName("quantity")] public long Quantity { get; set; }
        [JsonPropertyName("is_singleton")] public bool IsSingleton { get; set; }
        [JsonPropertyName("is_blueprint_copy")] public bool? IsBlueprintCopy { get; set; }
    }
    private sealed class EsiBlueprintDto
    {
        [JsonPropertyName("item_id")] public long ItemId { get; set; }
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("location_id")] public long LocationId { get; set; }
        [JsonPropertyName("location_flag")] public string? LocationFlag { get; set; }
        [JsonPropertyName("quantity")] public int Quantity { get; set; }
        [JsonPropertyName("time_efficiency")] public int TimeEfficiency { get; set; }
        [JsonPropertyName("material_efficiency")] public int MaterialEfficiency { get; set; }
        [JsonPropertyName("runs")] public int Runs { get; set; }
    }
    private sealed class EsiJobDto
    {
        [JsonPropertyName("job_id")] public long JobId { get; set; }
        [JsonPropertyName("installer_id")] public long InstallerId { get; set; }
        [JsonPropertyName("facility_id")] public long FacilityId { get; set; }
        [JsonPropertyName("station_id")] public long StationId { get; set; }
        [JsonPropertyName("activity_id")] public int ActivityId { get; set; }
        [JsonPropertyName("blueprint_id")] public long BlueprintId { get; set; }
        [JsonPropertyName("blueprint_type_id")] public int BlueprintTypeId { get; set; }
        [JsonPropertyName("product_type_id")] public int? ProductTypeId { get; set; }
        [JsonPropertyName("runs")] public int Runs { get; set; }
        [JsonPropertyName("licensed_runs")] public int? LicensedRuns {get;set;}
        [JsonPropertyName("successful_runs")] public int? SuccessfulRuns {get;set;}
        [JsonPropertyName("cost")] public double? Cost { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("duration")] public int Duration { get; set; }
        [JsonPropertyName("start_date")] public string? StartDate { get; set; }
        [JsonPropertyName("end_date")] public string? EndDate { get; set; }
    }
    private sealed class EsiOrderDto
    {
        [JsonPropertyName("order_id")] public long OrderId { get; set; }
        [JsonPropertyName("type_id")] public int TypeId { get; set; }
        [JsonPropertyName("region_id")] public int RegionId { get; set; }
        [JsonPropertyName("location_id")] public long LocationId { get; set; }
        [JsonPropertyName("is_buy_order")] public bool IsBuyOrder { get; set; }
        [JsonPropertyName("is_corporation")] public bool IsCorporation { get; set; }
        [JsonPropertyName("price")] public double Price { get; set; }
        [JsonPropertyName("volume_total")] public long VolumeTotal { get; set; }
        [JsonPropertyName("volume_remain")] public long VolumeRemain { get; set; }
        [JsonPropertyName("min_volume")] public long MinVolume { get; set; }
        [JsonPropertyName("range")] public string? Range { get; set; }
        [JsonPropertyName("issued")] public string? Issued { get; set; }
        [JsonPropertyName("duration")] public int Duration { get; set; }
        [JsonPropertyName("state")] public string? State { get; set; }
    }
    internal static async Task<bool> ResolvePlacesAsync(IEsiClient esi, CharacterStore store,long owner,bool corp,string token,CancellationToken ct,
        IReadOnlyList<AssetRow>? assets=null, IReadOnlyList<BlueprintInstanceRow>? blueprints=null, bool readStructures=true,bool includeJobs=true)
    {
        var kind = corp ? "corporation" : "character";
        assets ??= store.GetAssets(owner,kind);
        blueprints ??= store.GetBlueprints(owner,kind);
        var jobs = includeJobs ? store.GetIndustryJobs(owner,kind) : [];
        var ids = assets.Select(a=>a.LocationId).Concat(blueprints.Select(b=>b.LocationId))
            .Concat(jobs.Select(j=>j.FacilityId)).Concat(jobs.Select(j=>j.StationId)).Where(id=>id>0).ToHashSet();
        var parents = assets.Where(a=>ids.Contains(a.ItemId)).Select(a=>a.ItemId).ToHashSet();
        var existing = store.GetUniverseNames(ids);
        var found = new List<(long,string,string)>();
        foreach (var batch in ids.Where(parents.Contains).Chunk(1000))
        {
            try
            {
                var res = await esi.PostAsync($"/{kind}s/{owner}/assets/names/",batch,bearerToken:token,ct:ct);
                foreach (var entry in EsiClient.Deserialize<List<AssetName>>(res.Body))
                    if (parents.Contains(entry.item_id) && !string.IsNullOrWhiteSpace(entry.name) && entry.name!="None")
                        found.Add((entry.item_id,entry.name,"container"));
            }
            catch (EsiHttpException ex) when ((int)ex.StatusCode is 420 or 429) { return false; }
            catch (Exception) when (!ct.IsCancellationRequested) { break; }
        }
        var roots = ids.Where(id=>!parents.Contains(id) && !existing.ContainsKey(id)).ToArray();
        foreach (var batch in roots.Where(id=>id is >=30000000 and <40000000 or >=60000000 and <70000000).Chunk(500))
        {
            try
            {
                var res = await esi.PostAsync("/universe/names/",batch,ct:ct);
                foreach (var entry in EsiClient.Deserialize<List<UniverseNameDto>>(res.Body))
                    if (!string.IsNullOrWhiteSpace(entry.Name)) found.Add((entry.Id,entry.Name,entry.Category??""));
            }
            catch (EsiHttpException ex) when ((int)ex.StatusCode is 420 or 429) { return false; }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        var complete=!readStructures || await ResolveStructuresAsync(esi,store,roots,token,found,ct);
        ct.ThrowIfCancellationRequested();
        if (found.Count>0) store.UpsertUniverseNames(found);
        return complete;
    }

    internal static async Task<bool> ResolveStructuresAsync(IEsiClient esi,CharacterStore store,IEnumerable<long> roots,
        string token,List<(long,string,string)> found,CancellationToken ct)
    {
        foreach (var id in roots.Where(id=>id>=1_000_000_000_000))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var res = await esi.GetAsync($"/universe/structures/{id}/",bearerToken:token,maxRetries:0,ct:ct);
                var place = EsiClient.Deserialize<Structure>(res.Body);
                if (string.IsNullOrWhiteSpace(place.name)) continue;
                var system = store.GetSystemName(place.solar_system_id);
                found.Add((id,CharacterStore.StructureName(system,place.name),"structure"));
            }
            catch (EsiHttpException ex) when ((int)ex.StatusCode is 420 or 429) { return false; }
            catch (EsiHttpException) when (!ct.IsCancellationRequested) { }
            catch (Exception) when (!ct.IsCancellationRequested) { break; }
        }
        ct.ThrowIfCancellationRequested();
        return true;
    }

    private sealed record AssetName(long item_id,string name);
    private sealed record Structure(string name,int solar_system_id);

    private sealed class UniverseNameDto
    {
        [JsonPropertyName("id")] public long Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("category")] public string? Category { get; set; }
    }
}
