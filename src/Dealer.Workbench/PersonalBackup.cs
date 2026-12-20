using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Dealer;

internal sealed record PersonalVaultInspection(long Records,long Pilots,string Detail);

// Validates the workbench's own four personal snapshot tables without writing the source.
internal static class PersonalBackup
{
    internal const string Kind="工作台个人快照库";
    static readonly Dictionary<string,string> Modules=new(StringComparer.Ordinal)
    {
        ["personal_assets"]="资产",["personal_blueprints"]="蓝图",["personal_jobs"]="工业任务",["personal_skills"]="技能"
    };
    static readonly (string Name,string Type,int Key,int Required)[] Columns=
    [
        ("pilot","INTEGER",1,0),("stamp","INTEGER",0,1),("payload","BLOB",0,1)
    ];

    internal static bool IsPersonalDatabase(IEnumerable<string> tables)
    {
        bool any=false;
        foreach(var table in tables)
        {
            if(table.StartsWith("sqlite_",StringComparison.Ordinal))continue;
            if(!Modules.ContainsKey(table))return false;
            any=true;
        }
        return any;
    }

    internal static PersonalVaultInspection Inspect(string file,IEnumerable<string> tables)
    {
        var present=tables.ToHashSet(StringComparer.Ordinal);
        using(var db=Data.Open(file))foreach(var table in Modules.Keys.Where(present.Contains))ValidateSchema(db,table,file);
        List<PersonalTableSummary> summaries=[];
        foreach(var (table,label) in Modules)
        {
            if(!present.Contains(table))continue;
            switch(table)
            {
                case "personal_assets":summaries.Add(Summarize(table,label,Read<AssetRow>(file,label)));break;
                case "personal_blueprints":summaries.Add(Summarize(table,label,Read<BlueprintRow>(file,label)));break;
                case "personal_jobs":summaries.Add(Summarize(table,label,Read<JobRow>(file,label)));break;
                default:summaries.Add(Summarize(table,label,Read<SkillRow>(file,label)));break;
            }
        }
        long records=summaries.Sum(x=>x.Records);
        long pilots=summaries.SelectMany(x=>x.PilotIds).Distinct().LongCount();
        string missing=string.Join("、",Modules.Where(x=>!present.Contains(x.Key)).Select(x=>x.Value));
        string detail=$"{Kind}（未加密）\n模块：{string.Join(" · ",summaries.Select(x=>$"{x.Label} {x.PilotIds.Count} 角色 / {x.Records} 条"))}"+
            (missing.Length>0?$"\n尚未同步的模块：{missing}（未创建的表不等于 0 条记录）":"")+
            "\n仅包含个人资产、蓝图、工业任务和技能快照；不含授权令牌、配置或公开行情。副本为未加密个人数据，请仅在私人目录保管。";
        return new(records,pilots,detail);
    }

    sealed record PersonalTableSummary(string Table,string Label,IReadOnlySet<long> PilotIds,long Records);

    static PersonalTableSummary Summarize<T>(string table,string label,List<PersonalSnapshot<T>> snapshots) where T:PersonalRow =>
        new(table,label,snapshots.Select(x=>x.character_id).ToHashSet(),snapshots.Sum(x=>(long)x.assets.Length));

    static List<PersonalSnapshot<T>> Read<T>(string file,string label) where T:PersonalRow
    {
        try{return PersonalSnapshot<T>.Read(file);}
        catch(Exception ex) when(ex is InvalidDataException or JsonException or SqliteException or FormatException or OverflowException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException($"工作台个人{label}快照未通过结构、归属、时间或字段校验，不能作为已验证个人库备份。原文件未被修改。{ex.Message}",ex);
        }
    }

    static void ValidateSchema(SqliteConnection db,string table,string file)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText=$"PRAGMA table_info(\"{table}\")";
        List<(string Name,string Type,int Key,int Required)> columns=[];
        using(var reader=cmd.ExecuteReader())
            while(reader.Read())columns.Add((reader.GetString(1),reader.IsDBNull(2)?"":reader.GetString(2).ToUpperInvariant(),reader.GetInt32(5),reader.GetInt32(3)));
        if(columns.Count!=Columns.Length)
            throw new InvalidDataException($"工作台个人快照库结构不兼容：{table} 有 {columns.Count} 列，应为 {Columns.Length} 列。原文件未被修改。");
        for(int i=0;i<Columns.Length;i++)
        {
            var expected=Columns[i]; var actual=columns[i];
            if(actual.Name!=expected.Name || actual.Type!=expected.Type || actual.Key!=expected.Key || actual.Required<expected.Required)
                throw new InvalidDataException($"工作台个人快照库结构不兼容：{table} 的 {expected.Name} 列不符合受验证快照格式。原文件未被修改。");
        }
    }
}
