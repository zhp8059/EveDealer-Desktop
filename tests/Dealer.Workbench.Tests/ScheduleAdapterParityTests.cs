using System.IO;
using Dealer;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Dealer.Workbench.Tests;

public sealed class ScheduleAdapterParityTests
{
    static string Database()
    {
        string folder=Directory.CreateTempSubdirectory("dealer-schedule-parity-").FullName;
        string file=Path.Combine(folder,"legacy.db");
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=file,Pooling=false}.ToString());
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            CREATE TABLE characters(character_id INTEGER,name TEXT,corporation_id INTEGER);
            CREATE TABLE character_profiles(character_id INTEGER,auto_skills INTEGER,skills TEXT);
            CREATE TABLE kv(k TEXT,v TEXT);
            CREATE TABLE industry_jobs(job_id INTEGER,installer_id INTEGER,status TEXT,activity_id INTEGER,scope TEXT,blueprint_id INTEGER,activity TEXT);
            CREATE TABLE blueprints(scope TEXT,item_id INTEGER,type_id INTEGER,quantity INTEGER,material_efficiency INTEGER,time_efficiency INTEGER,runs INTEGER,location_id INTEGER);
            CREATE TABLE blueprint_activities(blueprint_type_id INTEGER,activity TEXT,time INTEGER);
            CREATE TABLE activity_products(blueprint_type_id INTEGER,activity TEXT,product_type_id INTEGER,quantity INTEGER,probability REAL);
            CREATE TABLE activity_materials(blueprint_type_id INTEGER,activity TEXT,material_type_id INTEGER,quantity INTEGER);
            CREATE TABLE activity_skills(blueprint_type_id INTEGER,activity TEXT,skill_type_id INTEGER,level INTEGER);
            CREATE TABLE types(type_id INTEGER,name TEXT,name_en TEXT);
            CREATE TABLE assets(scope TEXT,type_id INTEGER,quantity INTEGER,location_id INTEGER,item_id INTEGER);
            INSERT INTO characters VALUES(1,'合成角色甲',10),(2,'合成角色乙',10);
            INSERT INTO character_profiles VALUES(1,1,'{}'),(2,1,'{"3389":1}');
            INSERT INTO kv VALUES('skills:1','{"levels":{"3387":1,"3380":2,"3388":1,"3389":3}}');
            INSERT INTO industry_jobs VALUES(77,1,'ready',1,'char:1',999,'manufacturing');
            INSERT INTO types VALUES(500,'中间件',NULL),(999,'原料',NULL),(3389,'制造技能',NULL);
            INSERT INTO blueprints VALUES('char:1',1,100,-1,8,10,NULL,0),('char:1',2,101,-1,8,10,NULL,0);
            INSERT INTO blueprint_activities VALUES(100,'manufacturing',1000),(101,'manufacturing',1000);
            INSERT INTO activity_products VALUES(100,'manufacturing',500,2,NULL),(101,'manufacturing',600,1,1.0);
            INSERT INTO activity_materials VALUES(100,'manufacturing',999,5),(101,'manufacturing',500,3);
            INSERT INTO activity_skills VALUES(100,'manufacturing',3389,3),(101,'manufacturing',3389,3);
            INSERT INTO assets VALUES('char:1',500,4,0,900);
            """;
        cmd.ExecuteNonQuery();
        return file;
    }

    static Work Job(long id,int type,string name,int runs,decimal factor=1m)=>
        new(new Holding("char:1",id,type,name,"合成角色甲","原图",1,null,null,null,"","",0),runs,factor);

    [Fact]
    public void Core_adapter_matches_preserved_legacy_reference_for_slots_skills_time_and_recommendations()
    {
        string file=Database();
        try
        {
            Work[] jobs=[Job(1,100,"中间件",2,1.0m),Job(2,101,"成品",1,0.98m)];
            var beforeLegacy=new List<PilotOption>();var beforeCore=new List<PilotOption>();
            var legacy=Schedule.BuildLegacyReference(file,[jobs[0]],options:beforeLegacy);
            var core=Schedule.Build(file,[jobs[0]],options:beforeCore);
            Assert.Equal(legacy.Count,core.Count);
            for(int i=0;i<legacy.Count;i++)
            {
                Assert.Equal(legacy[i].Pilot,core[i].Pilot);Assert.Equal(legacy[i].Slot,core[i].Slot);Assert.Equal(legacy[i].Name,core[i].Name);Assert.Equal(legacy[i].Id,core[i].Id);
                Assert.Equal(legacy[i].Runs,core[i].Runs);Assert.Equal(legacy[i].Start,core[i].Start);Assert.Equal(legacy[i].Finish,core[i].Finish);Assert.Equal(legacy[i].Parents,core[i].Parents);
            }
            Assert.Equal(beforeLegacy.Select(x=>(x.Pilot,x.Slots,x.Duration,x.Reason,x.Status)),beforeCore.Select(x=>(x.Pilot,x.Slots,x.Duration,x.Reason,x.Status)));
            Assert.Contains(core,x=>x.Pilot=="合成角色甲 #1"&&x.Finish==TimeSpan.FromSeconds(1606));
            var onlyOwner=Assert.Single(beforeCore);
            Assert.Equal("合成角色甲 #1",onlyOwner.Pilot);
            Assert.Equal("可排程",onlyOwner.Status);
            Assert.Equal(TimeSpan.FromSeconds(1606),onlyOwner.Duration);

            var legacyTwo=Schedule.BuildLegacyReference(file,jobs);
            var coreTwo=Schedule.Build(file,jobs);
            Assert.Equal(legacyTwo.Select(Describe),coreTwo.Select(Describe));
            Assert.Equal(legacyTwo.Max(x=>x.Finish),coreTwo.Max(x=>x.Finish));
        }
        finally{Directory.Delete(Path.GetDirectoryName(file)!,true);}
    }

    [Fact]
    public void Core_adapter_matches_preserved_reference_for_dependency_stock_and_parent_readiness()
    {
        string file=Database();
        try
        {
            Work[] jobs=[Job(2,101,"成品",2),Job(1,100,"中间件",1)];
            var legacy=Schedule.BuildLegacyReference(file,jobs,dependencies:true,useStock:true);
            var core=Schedule.Build(file,jobs,dependencies:true,useStock:true);
            Assert.Equal(["中间件","成品"],core.Select(x=>x.Name));
            Assert.Equal(legacy.Select(Describe),core.Select(Describe));
            Assert.Equal("1",core[1].Parents);
            Assert.True(core[1].Start>=core[0].Finish);
            Assert.Equal(TimeSpan.FromSeconds(803),core[0].Finish);
            Assert.Equal(TimeSpan.FromSeconds(2409),core[1].Finish);
        }
        finally{Directory.Delete(Path.GetDirectoryName(file)!,true);}
    }

    static string Describe(Planned p)=>$"{p.Pilot}|{p.Slot}|{p.Name}|{p.Id}|{p.Runs}|{p.Start.Ticks}|{p.Finish.Ticks}|{p.Parents}";
}
