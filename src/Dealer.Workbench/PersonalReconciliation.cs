using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace Dealer;

internal enum SnapshotCoverage { NotSynced, ExplicitEmpty, HasRecords }
internal enum ReconciliationChange { Same, SameWithLimitations, OnlyMain, OnlyWorkbench, Different }

internal sealed record ReconciliationCoverage(string Module,long Pilot,SnapshotCoverage Main,long? MainStamp,SnapshotCoverage Workbench,long? WorkbenchStamp,int MainRecords,int WorkbenchRecords);
internal sealed record ReconciliationRow(string Module,long Pilot,long RecordId,ReconciliationChange Change,string MainValue,string WorkbenchValue,string Detail);
internal sealed record ReconciliationSummary(string Module,int Same,int SameWithLimitations,int Different,int OnlyMain,int OnlyWorkbench);
internal sealed record ReconciliationReport(string MainPath,string WorkbenchPath,IReadOnlyList<ReconciliationCoverage> Coverage,IReadOnlyList<ReconciliationRow> Rows,IReadOnlyList<ReconciliationSummary> Summaries,IReadOnlyList<string> Notes)
{
    internal static string ChangeLabel(ReconciliationChange change)=>change switch
    {
        ReconciliationChange.Same=>"一致",
        ReconciliationChange.SameWithLimitations=>"共同字段一致（有不可比字段）",
        ReconciliationChange.OnlyMain=>"仅主库",
        ReconciliationChange.OnlyWorkbench=>"仅工作台",
        _=>"有差异"
    };
    internal static string CoverageLabel(SnapshotCoverage coverage)=>coverage switch
    {
        SnapshotCoverage.NotSynced=>"未同步",
        SnapshotCoverage.ExplicitEmpty=>"已同步·空",
        _=>"有记录"
    };
}

// Read-only preview of main character data versus workbench personal snapshots. Neither database is migrated or written.
internal static class PersonalReconciliation
{
    static readonly (string Key,string Module,string Stamp)[] Modules=[("assets","资产","assets"),("blueprints","蓝图","blueprints"),("jobs","工业任务","jobs"),("skills","技能","skills")];
    static readonly string[] RequiredMain=["characters","character_skills","assets","blueprints","industry_jobs","snapshot_times"];

    sealed record MainAsset(long Pilot,long Item,int Type,long Location,string LocationType,string Flag,long Quantity,bool Singleton,bool BlueprintCopy);
    sealed record MainBlueprint(long Pilot,long Item,int Type,long Location,string Flag,int Quantity,int Me,int Te,int Runs);
    sealed record MainJob(long Pilot,long Job,long Installer,int Activity,long Blueprint,long BlueprintType,int Runs,string Status,string End);
    sealed record MainSkill(long Pilot,int Skill,int Active,int Trained,long Points);
    sealed class MainData
    {
        internal Dictionary<(long Pilot,string Module),long> Stamps=new();
        internal HashSet<long> Pilots=[];
        internal Dictionary<long,MainAsset> Assets=new();
        internal Dictionary<long,MainBlueprint> Blueprints=new();
        internal Dictionary<long,MainJob> Jobs=new();
        internal Dictionary<(long Pilot,int Skill),MainSkill> Skills=new();
    }
    sealed class WorkbenchData
    {
        internal HashSet<string> Tables=new(StringComparer.Ordinal);
        internal Dictionary<long,PersonalSnapshot<AssetRow>> Assets=new();
        internal Dictionary<long,PersonalSnapshot<BlueprintRow>> Blueprints=new();
        internal Dictionary<long,PersonalSnapshot<JobRow>> Jobs=new();
        internal Dictionary<long,PersonalSnapshot<SkillRow>> Skills=new();
        internal IEnumerable<long> SnapshotsPilots()=>Assets.Keys.Concat(Blueprints.Keys).Concat(Jobs.Keys).Concat(Skills.Keys).Distinct();
    }

    internal static ReconciliationReport Compare(string mainPath,string workbenchPath,CancellationToken stop=default)
    {
        mainPath=Path.GetFullPath(mainPath); workbenchPath=Path.GetFullPath(workbenchPath);
        if(!File.Exists(mainPath))throw new FileNotFoundException("找不到主库，未创建或修改任何文件。",mainPath);
        if(!File.Exists(workbenchPath))throw new FileNotFoundException("找不到工作台个人库，未创建或修改任何文件。",workbenchPath);
        stop.ThrowIfCancellationRequested();
        var main=ReadMain(mainPath,stop);
        var workbench=ReadWorkbench(workbenchPath,stop);
        var pilots=main.Pilots.Concat(workbench.SnapshotsPilots()).Distinct().Order().ToList();
        List<ReconciliationCoverage> coverage=[]; List<ReconciliationRow> rows=[]; List<string> notes=[];
        foreach(var pilot in pilots)
            foreach(var (key,module,stampName) in Modules)
            {
                stop.ThrowIfCancellationRequested();
                int mainCount=key switch{"assets"=>main.Assets.Values.Count(x=>x.Pilot==pilot),"blueprints"=>main.Blueprints.Values.Count(x=>x.Pilot==pilot),"jobs"=>main.Jobs.Values.Count(x=>x.Pilot==pilot),_=>main.Skills.Values.Count(x=>x.Pilot==pilot)};
                long? mainStamp=main.Stamps.TryGetValue((pilot,stampName),out var ms)?ms:null;
                var mainState=mainStamp==null&&mainCount==0?SnapshotCoverage.NotSynced:mainCount==0?SnapshotCoverage.ExplicitEmpty:SnapshotCoverage.HasRecords;
                bool wbPresent=workbench.Tables.Contains(key switch{"assets"=>"personal_assets","blueprints"=>"personal_blueprints","jobs"=>"personal_jobs",_=>"personal_skills"});
                int wbCount=0;
                long? wbStamp=null;
                if(wbPresent)
                {
                    switch(key)
                    {
                        case "assets": if(workbench.Assets.TryGetValue(pilot,out var assetSnapshot)){wbCount=assetSnapshot.assets.Length;wbStamp=assetSnapshot.fetched_at;} break;
                        case "blueprints": if(workbench.Blueprints.TryGetValue(pilot,out var blueprintSnapshot)){wbCount=blueprintSnapshot.assets.Length;wbStamp=blueprintSnapshot.fetched_at;} break;
                        case "jobs": if(workbench.Jobs.TryGetValue(pilot,out var jobSnapshot)){wbCount=jobSnapshot.assets.Length;wbStamp=jobSnapshot.fetched_at;} break;
                        default: if(workbench.Skills.TryGetValue(pilot,out var skillSnapshot)){wbCount=skillSnapshot.assets.Length;wbStamp=skillSnapshot.fetched_at;} break;
                    }
                }
                var wbState=wbStamp==null?SnapshotCoverage.NotSynced:wbCount==0?SnapshotCoverage.ExplicitEmpty:SnapshotCoverage.HasRecords;
                coverage.Add(new(module,pilot,mainState,mainStamp,wbState,wbStamp,mainCount,wbCount));
                if(mainCount>0&&mainStamp==null)notes.Add($"角色 #{pilot} 的主库{module}有记录但无 snapshot_times 采集时间；仍列出记录，不推断新鲜度。");
            }
        rows.AddRange(CompareAssets(main.Assets,workbench.Assets));
        rows.AddRange(CompareBlueprints(main.Blueprints,workbench.Blueprints));
        rows.AddRange(CompareJobs(main.Jobs,workbench.Jobs));
        rows.AddRange(CompareSkills(main.Skills,workbench.Skills));
        var wbMissing=Modules.Where(x=>!workbench.Tables.Contains(x.Key switch{"assets"=>"personal_assets","blueprints"=>"personal_blueprints","jobs"=>"personal_jobs",_=>"personal_skills"})).Select(x=>x.Module).ToArray();
        if(wbMissing.Length>0)notes.Add("工作台尚未创建快照表："+string.Join("、",wbMissing)+"；这些模块按未同步显示，不等同于 0 条记录。");
        notes.Add("仅比较角色个人资产、蓝图、工业任务与技能；主库军团记录、钱包、订单、交易数据不参与，也未被读取为比较项。");
        notes.Add("两边采集时间来源不同（主库成功写入时间；工作台资产/蓝图/任务来自响应修改时间，技能为下载开始时间），不按时间戳先后判冲突或排名新鲜度。");
        notes.Add("主库只读比较共同字段；工作台缺少的字段列为不可比，不判相同或差异。只读预览，未迁移、未写入任一数据库，也不是跨文件原子快照。");
        var summaries=Modules.Select(m=>{
            var own=rows.Where(x=>x.Module==m.Module).ToList();
            return new ReconciliationSummary(m.Module,own.Count(x=>x.Change==ReconciliationChange.Same),own.Count(x=>x.Change==ReconciliationChange.SameWithLimitations),own.Count(x=>x.Change==ReconciliationChange.Different),own.Count(x=>x.Change==ReconciliationChange.OnlyMain),own.Count(x=>x.Change==ReconciliationChange.OnlyWorkbench));
        }).ToArray();
        return new(mainPath,workbenchPath,coverage,rows,summaries,notes);
    }

    static MainData ReadMain(string path,CancellationToken stop)
    {
        var data=new MainData();
        try
        {
            using var db=OpenReadOnly(path);
            using var tx=db.BeginTransaction(deferred:true);
            HashSet<string> tables=[];
            using(var list=db.CreateCommand()){list.Transaction=tx;list.CommandText="SELECT name FROM sqlite_master WHERE type='table'";using var r=list.ExecuteReader();while(r.Read())tables.Add(r.GetString(0));}
            var missing=RequiredMain.Where(t=>!tables.Contains(t)).ToArray();
            if(missing.Length>0)throw new InvalidDataException("所选主库缺少只读对账所需表："+string.Join("、",missing)+"。未修改该文件，请选择主程序自己的 dealer.db。");
            using(var cmd=db.CreateCommand())
            {
                cmd.Transaction=tx;
                cmd.CommandText="SELECT character_id FROM characters";
                using(var r=cmd.ExecuteReader())while(r.Read()){long id=r.GetInt64(0);data.Pilots.Add(id);}
                cmd.CommandText="SELECT pilot,module,stamp FROM snapshot_times";
                using(var r=cmd.ExecuteReader())while(r.Read()){long pilot=r.GetInt64(0);string name=r.GetString(1);if(!Modules.Any(x=>x.Stamp==name))continue;data.Pilots.Add(pilot);data.Stamps[(pilot,name)]=r.GetInt64(2);}
                cmd.CommandText="SELECT owner_id,item_id,type_id,location_id,location_type,location_flag,quantity,is_singleton,is_blueprint_copy FROM assets WHERE owner_type='character' ORDER BY owner_id,item_id";
                using(var r=cmd.ExecuteReader())
                    while(r.Read()){stop.ThrowIfCancellationRequested();var row=new MainAsset(r.GetInt64(0),r.GetInt64(1),r.GetInt32(2),r.GetInt64(3),r.GetString(4),r.GetString(5),r.GetInt64(6),r.GetInt32(7)!=0,r.GetInt32(8)!=0);data.Pilots.Add(row.Pilot);data.Assets[row.Item]=row;}
                cmd.CommandText="SELECT owner_id,item_id,type_id,location_id,location_flag,quantity,time_efficiency,material_efficiency,runs FROM blueprints WHERE owner_type='character' ORDER BY owner_id,item_id";
                using(var r=cmd.ExecuteReader())
                    while(r.Read()){stop.ThrowIfCancellationRequested();var row=new MainBlueprint(r.GetInt64(0),r.GetInt64(1),r.GetInt32(2),r.GetInt64(3),r.GetString(4),r.GetInt32(5),r.GetInt32(7),r.GetInt32(6),r.GetInt32(8));data.Pilots.Add(row.Pilot);data.Blueprints[row.Item]=row;}
                cmd.CommandText="SELECT owner_id,job_id,installer_id,activity_id,blueprint_id,blueprint_type_id,runs,status,end_date FROM industry_jobs WHERE owner_type='character' ORDER BY owner_id,job_id";
                using(var r=cmd.ExecuteReader())
                    while(r.Read()){stop.ThrowIfCancellationRequested();var row=new MainJob(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),r.GetInt64(4),r.GetInt64(5),r.GetInt32(6),r.GetString(7),r.GetString(8));data.Pilots.Add(row.Pilot);data.Jobs[row.Job]=row;}
                cmd.CommandText="SELECT character_id,skill_id,active_skill_level,trained_skill_level,skillpoints FROM character_skills ORDER BY character_id,skill_id";
                using(var r=cmd.ExecuteReader())
                    while(r.Read()){stop.ThrowIfCancellationRequested();var row=new MainSkill(r.GetInt64(0),r.GetInt32(1),r.GetInt32(2),r.GetInt32(3),r.GetInt64(4));data.Pilots.Add(row.Pilot);data.Skills[(row.Pilot,row.Skill)]=row;}
            }
            tx.Commit();
        }
        catch(SqliteException ex){throw new InvalidDataException("主库无法按只读快照格式读取，原文件未被修改。"+ex.Message,ex);}
        return data;
    }

    static WorkbenchData ReadWorkbench(string path,CancellationToken stop)
    {
        DatabaseInfo info;
        try{info=Backup.Inspect(path);}
        catch(InvalidDataException ex){throw new InvalidDataException("所选文件不是受验证的工作台个人快照库，或其 SQLite 完整性/快照校验未通过；未修改任一文件。"+ex.Message,ex);}
        if(info.Kind!=PersonalBackup.Kind)throw new InvalidDataException($"所选文件类型为“{info.Kind}”，不是受验证的工作台个人快照库；未修改任一文件。");
        var data=new WorkbenchData();
        using(var db=OpenReadOnly(path))
        using(var cmd=db.CreateCommand())
        {
            cmd.CommandText="SELECT name FROM sqlite_master WHERE type='table'";
            using var r=cmd.ExecuteReader();while(r.Read())data.Tables.Add(r.GetString(0));
        }
        stop.ThrowIfCancellationRequested();
        foreach(var s in PersonalSnapshot<AssetRow>.Read(path))data.Assets[s.character_id]=s;
        foreach(var s in PersonalSnapshot<BlueprintRow>.Read(path))data.Blueprints[s.character_id]=s;
        foreach(var s in PersonalSnapshot<JobRow>.Read(path))data.Jobs[s.character_id]=s;
        foreach(var s in PersonalSnapshot<SkillRow>.Read(path))data.Skills[s.character_id]=s;
        return data;
    }

    static SqliteConnection OpenReadOnly(string path)
    {
        var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=3}.ToString());
        db.Open();
        using var guard=db.CreateCommand();guard.CommandText="PRAGMA query_only=ON";guard.ExecuteNonQuery();
        return db;
    }

    static IEnumerable<ReconciliationRow> CompareAssets(Dictionary<long,MainAsset> main,Dictionary<long,PersonalSnapshot<AssetRow>> workbench)
    {
        var wb=workbench.Values.SelectMany(s=>s.assets.Select(x=>(key:x.item_id,owner:s.character_id,data:x))).ToDictionary(x=>x.key,x=>x);
        foreach(var id in main.Keys.Union(wb.Keys).Order())
        {
            main.TryGetValue(id,out var m);wb.TryGetValue(id,out var wbItem);var w=wbItem.data;
            long pilot=m?.Pilot??wbItem.owner;
            string mv=m==null?"—":$"type={m.Type} qty={m.Quantity} loc={m.Location} flag={m.Flag} location_type={m.LocationType} singleton={m.Singleton} blueprint_copy={m.BlueprintCopy}";
            string wv=w==null?"—":$"type={w.type_id} qty={w.quantity} loc={w.location_id} flag={w.location_flag}";
            if(m==null){yield return new("资产",pilot,id,ReconciliationChange.OnlyWorkbench,mv,wv,"仅工作台个人快照含此实例。");continue;}
            if(w==null){yield return new("资产",pilot,id,ReconciliationChange.OnlyMain,mv,wv,"仅主库角色资产含此实例。");continue;}
            List<string> diff=[];
            Add(diff,"type_id",m.Type,w.type_id);Add(diff,"quantity",m.Quantity,w.quantity);Add(diff,"location_id",m.Location,w.location_id);Add(diff,"location_flag",m.Flag,w.location_flag);
            yield return diff.Count>0?new("资产",pilot,id,ReconciliationChange.Different,mv,wv,string.Join("；",diff)):new("资产",pilot,id,ReconciliationChange.SameWithLimitations,mv,wv,"共同字段一致；工作台快照不提供 location_type、is_singleton、is_blueprint_copy，未判为差异。");
        }
    }

    static IEnumerable<ReconciliationRow> CompareBlueprints(Dictionary<long,MainBlueprint> main,Dictionary<long,PersonalSnapshot<BlueprintRow>> workbench)
    {
        var wb=workbench.Values.SelectMany(s=>s.assets.Select(x=>(key:x.item_id,owner:s.character_id,data:x))).ToDictionary(x=>x.key,x=>x);
        foreach(var id in main.Keys.Union(wb.Keys).Order())
        {
            main.TryGetValue(id,out var m);wb.TryGetValue(id,out var wbItem);var w=wbItem.data;
            long pilot=m?.Pilot??wbItem.owner;
            string mv=m==null?"—":$"type={m.Type} qty={m.Quantity} loc={m.Location} flag={m.Flag} me={m.Me} te={m.Te} runs={m.Runs}";
            string wv=w==null?"—":$"type={w.type_id} qty={w.quantity} loc={w.location_id} flag={w.location_flag} me={w.material_efficiency} te={w.time_efficiency} runs={w.runs}";
            if(m==null){yield return new("蓝图",pilot,id,ReconciliationChange.OnlyWorkbench,mv,wv,"仅工作台个人蓝图快照含此实例。");continue;}
            if(w==null){yield return new("蓝图",pilot,id,ReconciliationChange.OnlyMain,mv,wv,"仅主库角色蓝图含此实例。");continue;}
            List<string> diff=[];
            Add(diff,"type_id",m.Type,w.type_id);Add(diff,"quantity",m.Quantity,w.quantity);Add(diff,"location_id",m.Location,w.location_id);Add(diff,"location_flag",m.Flag,w.location_flag);
            Add(diff,"material_efficiency",m.Me,w.material_efficiency);Add(diff,"time_efficiency",m.Te,w.time_efficiency);Add(diff,"runs",m.Runs,w.runs);
            yield return new("蓝图",pilot,id,diff.Count>0?ReconciliationChange.Different:ReconciliationChange.Same,mv,wv,diff.Count>0?string.Join("；",diff):"实例类型、位置、数量、效率及剩余流程一致（按字段名对应 ME/TE）。");
        }
    }

    static IEnumerable<ReconciliationRow> CompareJobs(Dictionary<long,MainJob> main,Dictionary<long,PersonalSnapshot<JobRow>> workbench)
    {
        var wb=workbench.Values.SelectMany(s=>s.assets.Select(x=>(key:x.job_id,owner:s.character_id,data:x))).ToDictionary(x=>x.key,x=>x);
        foreach(var id in main.Keys.Union(wb.Keys).Order())
        {
            main.TryGetValue(id,out var m);wb.TryGetValue(id,out var wbItem);var w=wbItem.data;
            long pilot=m?.Pilot??wbItem.owner;
            static string Normalize(string raw)=>Instant(raw)?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffff'Z'",CultureInfo.InvariantCulture)??raw.Trim();
            string mainEnd=m==null?"":Normalize(m.End);
            string wbEnd=w==null?"":Normalize(w.end_date.ToString("O",CultureInfo.InvariantCulture));
            string mv=m==null?"—":$"installer={m.Installer} activity={m.Activity} blueprint={m.Blueprint} blueprint_type={m.BlueprintType} runs={m.Runs} status={m.Status} end={mainEnd}";
            string wv=w==null?"—":$"installer={w.installer_id} activity={w.activity_id} blueprint={w.blueprint_id} blueprint_type={w.blueprint_type_id} runs={w.runs} status={w.status} end={wbEnd}";
            if(m==null){yield return new("工业任务",pilot,id,ReconciliationChange.OnlyWorkbench,mv,wv,"仅工作台个人任务快照含此编号。");continue;}
            if(w==null){yield return new("工业任务",pilot,id,ReconciliationChange.OnlyMain,mv,wv,"仅主库角色工业任务含此编号。");continue;}
            List<string> diff=[];
            Add(diff,"installer_id",m.Installer,w.installer_id);Add(diff,"activity_id",m.Activity,w.activity_id);Add(diff,"blueprint_id",m.Blueprint,w.blueprint_id);Add(diff,"blueprint_type_id",m.BlueprintType,w.blueprint_type_id);
            Add(diff,"runs",m.Runs,w.runs);Add(diff,"status",m.Status,w.status);Add(diff,"end_date (UTC instant)",mainEnd,wbEnd);
            yield return new("工业任务",pilot,id,diff.Count>0?ReconciliationChange.Different:ReconciliationChange.SameWithLimitations,mv,wv,
                diff.Count>0?string.Join("；",diff):"共同字段一致（结束时间按UTC时刻比较）；工作台快照不提供 facility_id、station_id、product_type_id、cost、duration、start_date，未判为差异。");
        }
    }

    static IEnumerable<ReconciliationRow> CompareSkills(Dictionary<(long Pilot,int Skill),MainSkill> main,Dictionary<long,PersonalSnapshot<SkillRow>> workbench)
    {
        var wb=workbench.Values.SelectMany(s=>s.assets.Select(x=>(key:(pilot:s.character_id,skill:(int)x.skill_id),owner:s.character_id,data:x))).ToDictionary(x=>x.key,x=>x);
        foreach(var key in main.Keys.Union(wb.Keys).OrderBy(x=>x.Item1).ThenBy(x=>x.Item2))
        {
            main.TryGetValue(key,out var m);wb.TryGetValue(key,out var wbItem);var w=wbItem.data;
            long pilot=key.Item1;int id=key.Item2;
            string mv=m==null?"—":$"active={m.Active} trained={m.Trained} skillpoints={m.Points}";
            string wv=w==null?"—":$"active={w.active_skill_level} trained={w.trained_skill_level} skillpoints={w.skillpoints_in_skill}";
            if(m==null){yield return new("技能",pilot,id,ReconciliationChange.OnlyWorkbench,mv,wv,"仅工作台个人技能快照含此技能。");continue;}
            if(w==null){yield return new("技能",pilot,id,ReconciliationChange.OnlyMain,mv,wv,"仅主库角色技能快照含此技能。");continue;}
            List<string> diff=[];
            Add(diff,"active_skill_level",m.Active,w.active_skill_level);Add(diff,"trained_skill_level",m.Trained,w.trained_skill_level);Add(diff,"skillpoints",m.Points,w.skillpoints_in_skill);
            yield return new("技能",pilot,id,diff.Count>0?ReconciliationChange.Different:ReconciliationChange.Same,mv,wv,diff.Count>0?string.Join("；",diff):"生效等级、已训练等级与技能点一致。");
        }
    }

    static DateTimeOffset? Instant(string raw)=>DateTimeOffset.TryParse(raw,CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces|DateTimeStyles.AssumeUniversal,out var value)?value.ToUniversalTime():null;
    static void Add<T>(List<string> diff,string field,T left,T right){if(!EqualityComparer<T>.Default.Equals(left,right))diff.Add($"{field}: 主库={left} / 工作台={right}");}
}
