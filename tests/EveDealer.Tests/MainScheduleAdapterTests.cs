using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EveDealer.Tests;

public sealed class MainScheduleAdapterTests
{
    static (string Folder,DealerDb Db) Database()
    {
        string folder=Directory.CreateTempSubdirectory("eve-main-schedule-").FullName;
        var db=new DealerDb(Path.Combine(folder,"dealer.db"));
        _=new CharacterStore(db);_=new IndustryStore(db);_=new ExtendedStore(db);
        using var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=db.DbPath,Pooling=false}.ToString());
        conn.Open();using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            INSERT INTO characters(character_id,name,corporation_id,corporation_name) VALUES(1,'主库角色甲',10,'合成军团'),(2,'主库角色乙',99,'其他军团');
            INSERT INTO character_skills VALUES(1,3387,1,1,0),(1,3380,2,2,0),(1,3388,1,1,0),(1,3389,3,3,0),(2,3389,1,1,0);
            INSERT INTO industry_jobs(owner_id,owner_type,job_id,installer_id,facility_id,station_id,activity_id,blueprint_id,blueprint_type_id,product_type_id,runs,cost,status,duration,start_date,end_date)
            VALUES(1,'character',77,1,0,0,1,999,999,NULL,1,0,'ready',10,'','');
            INSERT INTO sde_types(type_id,group_id,name_zh,name_en,volume,packaged_volume,published) VALUES(100,1,'中间件蓝图','Intermediate Blueprint',0,0,1),(101,1,'成品蓝图','Product Blueprint',0,0,1),(500,1,'中间件','Intermediate',1,1,1),(600,1,'成品','Product',1,1,1),(999,1,'原料','Raw',1,1,1),(1234,1,'容器','Container',1,1,1),(3389,1,'制造技能','Manufacturing Skill',0,0,1);
            INSERT INTO sde_blueprint_activities VALUES(100,'manufacturing',1000,0),(101,'manufacturing',1000,0);
            INSERT INTO sde_activity_products VALUES(100,'manufacturing',500,2,NULL),(101,'manufacturing',600,1,1.0);
            INSERT INTO sde_activity_materials VALUES(100,'manufacturing',999,5),(101,'manufacturing',500,3);
            INSERT INTO sde_activity_skills VALUES(100,'manufacturing',3389,3),(101,'manufacturing',3389,3);
            INSERT INTO blueprints(owner_id,owner_type,item_id,type_id,location_id,location_flag,quantity,time_efficiency,material_efficiency,runs)
            VALUES(1,'character',1,100,0,'',-1,10,8,-1),(1,'character',2,101,0,'',-1,10,8,-1);
            INSERT INTO assets(owner_id,owner_type,item_id,type_id,location_id,location_type,location_flag,quantity,is_singleton,is_blueprint_copy)
            VALUES(1,'character',900,500,0,'station','Hangar',10,0,0),(1,'character',950,1234,100,'station','Hangar',1,1,0),(1,'character',901,500,950,'other','Unlocked',4,0,0),(1,'character',902,500,950,'other','Cargo',100,0,0),(1,'character',903,500,950,'other','HiSlot0',100,0,0),(1,'character',904,500,950,'other','Locked',100,0,0);
            """;
        cmd.ExecuteNonQuery();return (folder,db);
    }

    static ScheduleOrder[] Orders()=>[new("成品蓝图","char:1",2,101,2),new("中间件蓝图","char:1",1,100,1)];

    [Fact]
    public void PhysicalRunsAndJobStatesStaySeparateFromAvailableStock()
    {
        var (folder,db)=Database();
        try
        {
            using var conn=new SqliteConnection($"Data Source={db.DbPath};Pooling=False");
            conn.Open();
            using var cmd=conn.CreateCommand();
            cmd.CommandText="""
                UPDATE blueprints SET quantity=-2,runs=3 WHERE item_id=1;
                UPDATE blueprints SET quantity=2,runs=-1 WHERE item_id=2;
                UPDATE industry_jobs SET blueprint_id=1,product_type_id=500,runs=7,status='cancelled';
                """;
            cmd.ExecuteNonQuery();
            var snapshot=MainScheduleSnapshotLoader.Load(db,Orders(),true);
            var copy=snapshot.Blueprints[new("char:1",100,1)];
            Assert.Equal(3,copy.RunsRemaining);
            Assert.Equal(-1,snapshot.Blueprints[new("char:1",101,2)].RunsRemaining);
            Assert.False(copy.HasUndeliveredJob);
            Assert.Equal(2,snapshot.Pilots[0].FreeSlots.Count);
            Assert.Equal(14,snapshot.StockByScope["char:1"][500]);
            Assert.Single(ManufacturingScheduler.Build(snapshot,[new("中间件","char:1",1,100,3)]));
            Assert.Throws<InvalidOperationException>(()=>ManufacturingScheduler.Build(snapshot,[new("超限","char:1",1,100,4)]));
            foreach(var state in new[]{"active","paused","ready","delivered","reverted"})
            {
                cmd.CommandText="UPDATE industry_jobs SET status=$status";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$status",state);
                cmd.ExecuteNonQuery();
                var current=MainScheduleSnapshotLoader.Load(db,Orders(),true);
                bool busy=state is "active" or "paused" or "ready";
                Assert.Equal(busy,current.Blueprints[new("char:1",100,1)].HasUndeliveredJob);
                Assert.Equal(busy?1:2,current.Pilots[0].FreeSlots.Count);
                Assert.Equal(14,current.StockByScope["char:1"][500]);
            }
        }
        finally{db.Dispose();Directory.Delete(folder,true);}
    }

    [Fact]
    public void Main_snapshot_maps_active_skills_slots_blueprints_recipes_and_all_or_site_stock()
    {
        var (folder,db)=Database();
        try
        {
            var all=MainScheduleSnapshotLoader.Load(db,Orders(),useStock:true);
            Assert.Equal(2,all.Pilots.Count);
            var first=all.Pilots.Single(p=>p.CharacterId==1);
            Assert.Single(first.FreeSlots);
            Assert.Equal(3,first.SkillLevels[3389]);
            var bp=all.Blueprints[new BlueprintKey("char:1",101,2)];
            Assert.Equal(8,bp.MaterialEfficiency);Assert.Equal(10,bp.TimeEfficiency);Assert.Equal(1000,bp.BaseTimeSeconds);Assert.False(bp.HasUndeliveredJob);
            var recipe=all.Recipes[101];
            Assert.Equal(new ScheduleMaterial(500,"中间件",3),Assert.Single(recipe.Materials));
            Assert.Equal(new ScheduleSkillRequirement(3389,3,"制造技能"),Assert.Single(recipe.RequiredSkills));
            Assert.Equal(14,all.StockByScope["char:1"][500]);
            var overridden=MainScheduleSnapshotLoader.Load(db,Orders(),manualSkills:new Dictionary<long,ManualSkillProfile>
            {
                [1]=new(false,new Dictionary<int,int>{{3389,3},{3380,1},{3388,0},{3387,2}})
            });
            var manualPilot=overridden.Pilots.Single(p=>p.CharacterId==1);
            Assert.False(manualPilot.SkillLevels.ContainsKey(24625));Assert.Equal(3,manualPilot.SkillLevels[3389]);Assert.Equal(1,manualPilot.SkillLevels[3380]);Assert.Equal(2,manualPilot.SkillLevels[3387]);Assert.Equal(2,manualPilot.FreeSlots.Count);
            Assert.Equal(3,all.Pilots.Single(p=>p.CharacterId==1).SkillLevels[3389]);
            Assert.Equal(1,all.Pilots.Single(p=>p.CharacterId==1).SkillLevels[3387]);

            var inventory=MainScheduleSnapshotLoader.Load(db,[],allBlueprints:true);
            Assert.Contains(new BlueprintKey("char:1",100,1),inventory.Blueprints.Keys);
            Assert.Contains(new BlueprintKey("char:1",101,2),inventory.Blueprints.Keys);
            Assert.True(inventory.Recipes.ContainsKey(100));Assert.True(inventory.Recipes.ContainsKey(101));

            var located=MainScheduleSnapshotLoader.LoadStockLocations(db,["char:1","corp:10"]);
            Assert.Equal(4,located.Single(x=>x.Scope=="char:1"&&x.TypeId==500&&x.SiteId==100).Quantity);
            Assert.Equal(10,located.Single(x=>x.Scope=="char:1"&&x.TypeId==500&&x.SiteId==0).Quantity);
            Assert.Equal(1,located.Single(x=>x.Scope=="char:1"&&x.TypeId==1234&&x.SiteId==100).Quantity);
            Assert.DoesNotContain(located,x=>x.Scope=="corp:10");

            using(var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=db.DbPath,Pooling=false}.ToString()))
            {conn.Open();using var cmd=conn.CreateCommand();cmd.CommandText="UPDATE sde_types SET volume=3,packaged_volume=7 WHERE type_id=500;UPDATE sde_types SET volume=2,packaged_volume=0 WHERE type_id=999;";cmd.ExecuteNonQuery();}
            var volumes=MainScheduleSnapshotLoader.LoadCargoVolumes(db,[500,999,500,-1]);
            Assert.Equal(7m,volumes[500]);Assert.Equal(2m,volumes[999]);Assert.False(volumes.ContainsKey(-1));
            using(var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=db.DbPath,Pooling=false}.ToString()))
            {
                conn.Open();using var cmd=conn.CreateCommand();
                cmd.CommandText="""
                    INSERT INTO universe_names(id,name,category) VALUES(100,'合成空间站','station'),(200,'   ','station');
                    INSERT INTO corp_structures(structure_id,corporation_id,type_id,system_id,name,state,fuel_expires) VALUES(5002,10,1,5001,'合成星城','online','');
                    INSERT INTO sde_solar_systems(system_id,region_id,name_zh,name_en,security) VALUES(5001,10,'合成星系','Synthetic System',0.9);
                    """;cmd.ExecuteNonQuery();
            }
            var labels=MainScheduleSnapshotLoader.LoadLocationLabels(db,[100,200,5001,5002,999999,-1]);
            Assert.Equal("合成空间站",labels[100]);Assert.Equal("合成星系",labels[5001]);Assert.Equal("合成星城",labels[5002]);
            Assert.False(labels.ContainsKey(200));Assert.False(labels.ContainsKey(999999));Assert.False(labels.ContainsKey(-1));

            var site=MainScheduleSnapshotLoader.Load(db,Orders(),useStock:true,site:100);
            Assert.Equal(4,site.StockByScope["char:1"][500]);
            var plan=ManufacturingScheduler.Build(site,Orders(),dependencies:true,useStock:true);
            Assert.Equal(["中间件蓝图","成品蓝图"],plan.Select(p=>p.BlueprintName));
            Assert.Equal("1",plan[1].Parents);
            Assert.Equal(TimeSpan.FromSeconds(803),plan[0].Finish);
            Assert.Equal(TimeSpan.FromSeconds(2409),plan[1].Finish);
            Assert.Equal("主库角色甲 #1",plan[0].Pilot);
        }
        finally{db.Dispose();Directory.Delete(folder,true);}
    }

    [Fact]
    public void Missing_required_skills_are_not_treated_as_zero_and_inventory_is_required_without_enough_stock()
    {
        var (folder,db)=Database();
        try
        {
            using(var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=db.DbPath,Pooling=false}.ToString()))
            {
                conn.Open();using var cmd=conn.CreateCommand();
                cmd.CommandText="INSERT INTO blueprints(owner_id,owner_type,item_id,type_id,location_id,location_flag,quantity,time_efficiency,material_efficiency,runs) VALUES(99,'corporation',3,100,0,'',-1,10,8,-1)";
                cmd.ExecuteNonQuery();
            }
            var orders=new[] { new ScheduleOrder("公司中间件","corp:99",3,100,1) };
            var choices=new List<SchedulePilotOption>();
            var snapshot=MainScheduleSnapshotLoader.Load(db,orders);
            var limited=ManufacturingScheduler.Build(snapshot,orders,options:choices);
            Assert.Empty(limited);
            var choice=Assert.Single(choices);
            Assert.Equal("主库角色乙 #2",choice.Pilot);
            Assert.Equal("受限",choice.Status);
            Assert.Contains("制造技能 #3389 1 → 3 级",choice.Reason);
            var noShortage=MainScheduleSnapshotLoader.Load(db,[..Orders(),new("公司中间件","corp:10",3,100,1)]);
            var error=Assert.Throws<InvalidOperationException>(()=>ManufacturingScheduler.Build(noShortage,
                [new("成品蓝图","char:1",2,101,2),new("中间件蓝图","char:1",1,100,1)],dependencies:true,useStock:false));
            Assert.Contains("前置产量不足：需求 6，产出 2，库存抵扣 0，缺少 4",error.Message);
        }
        finally{db.Dispose();Directory.Delete(folder,true);}
    }
}
