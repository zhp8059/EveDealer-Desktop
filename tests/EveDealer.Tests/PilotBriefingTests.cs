using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using System.Net;
using Xunit;

namespace EveDealer.Tests;

public class PilotBriefingTests
{
    sealed class Fake : IEsiClient
    {
        public List<string> Calls=[];
        public HttpClient RawHttpClient=>throw new NotSupportedException();
        public Task<EsiResponse> PostAsync(string path,object payload,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
            =>throw new NotSupportedException();
        public Task<EsiResponse> GetAsync(string path,Dictionary<string,string>? query=null,string? bearerToken=null,int maxRetries=2,CancellationToken ct=default)
        {
            Calls.Add($"{path}{query?.GetValueOrDefault("last_mail_id")} {bearerToken}");
            var json=path switch{
                "/characters/5/mail/"=>"""[{"from":1,"mail_id":42,"is_read":false,"subject":"hi","labels":[1],"timestamp":"2026-12-03T00:43:00Z"}]""",
                "/characters/5/mail/labels/"=>"""{"labels":[{"label_id":1,"name":"Inbox","unread_count":1}]}""",
                "/characters/5/mail/42/"=>"""{"body":"<font color='red'>hi</font><br/>a &amp; b"}""",
                "/characters/5/standings/"=>"""[{"from_id":500001,"from_type":"faction","standing":7},{"from_id":1000035,"from_type":"npc_corp","standing":5}]""",
                "/characters/7/standings/"=>throw new EsiHttpException(HttpStatusCode.Forbidden,"fixture"),
                "/characters/5/skills/"=>"""{"total_sp":900,"unallocated_sp":25}""",
                "/characters/5/skillqueue/"=>"""[{"skill_id":2,"finished_level":3,"queue_position":0}]""",
                _=>throw new HttpRequestException()
            };
            return Task.FromResult(new EsiResponse(HttpStatusCode.OK,json,null,null,null,null,null));
        }
        public void Dispose(){}
    }

    [Fact]
    public async Task NpcStandingsUseOnlyTheSelectedPilotAndNeverAssumeMissingIsZero()
    {
        using var api=new Fake();
        var denied=new PilotBriefing();
        await denied.Read(api,6,"",()=>throw new InvalidOperationException(),"NPC 声望",default);
        Assert.Null(denied.Standings);
        Assert.Contains("NPC 声望",denied.Missing);
        Assert.Empty(api.Calls);
        var data=new PilotBriefing();
        var scope=PilotReads.Required(PilotReads.Resource.Standings);
        await data.Read(api,5,scope,()=>Task.FromResult("sample"),"NPC 声望",default);
        Assert.Equal(["/characters/5/standings/ sample"],api.Calls);
        Assert.Equal(1.19m,PilotReads.JitaRate(data.Standings!,5));
        var failed=new PilotBriefing();
        await failed.Read(api,6,scope,()=>Task.FromResult("second"),"NPC 声望",default);
        Assert.Null(failed.Standings);
        Assert.Contains("NPC 声望",failed.Failed);
        var revoked=new PilotBriefing();
        await revoked.Read(api,7,scope,()=>Task.FromResult("fixture"),"NPC 声望",default);
        Assert.Null(revoked.Standings);
        Assert.Contains("NPC 声望",revoked.Missing);
        Assert.Empty(revoked.Failed);
    }

    [Fact]
    public async Task AllPagesShareSkillsAndClonesAndNeverReadMailBodies()
    {
        using var api=new Fake();
        var info=new PilotBriefing();
        var tokens=0;
        var scopes="esi-location.read_online.v1 esi-location.read_ship_type.v1 esi-skills.read_skills.v1 "+
            "esi-skills.read_skillqueue.v1 esi-characters.read_fatigue.v1 esi-clones.read_clones.v1 "+
            "esi-clones.read_implants.v1 esi-characters.read_loyalty.v1 "+PilotBriefing.MailScope+" "+
            PilotReads.Required(PilotReads.Resource.Standings)+" "+PilotReads.Required(PilotReads.Resource.PersonalContracts);
        await info.Read(api,5,scopes,()=>{tokens++;return Task.FromResult("fixture");},"全部",default);
        Assert.Equal(1,tokens);
        Assert.Empty(info.Missing);
        Assert.Contains("属性",info.Failed);
        Assert.Equal(900,info.Sp!.total_sp);
        Assert.Single(info.Mail!);
        Assert.NotNull(info.Standings);
        foreach(var path in new[]{"skills","skillqueue","attributes","online","ship","fatigue","clones","implants",
            "standings","loyalty/points","mail","mail/labels","contracts"})
            Assert.Single(api.Calls,c=>c.StartsWith("/characters/5/"+path+"/ "));
        Assert.DoesNotContain(api.Calls,c=>c.Contains("/mail/42"));
    }

    [Fact]
    public async Task NoMailWithoutExplicitScopeAndOnlyGetOnSelection()
    {
        using var api=new Fake();
        var data=new PilotBriefing();
        var requests=0;
        Task<string> Get(){requests++;return Task.FromResult("fake");}
        await data.Read(api,5,"esi-skills.read_skills.v1",Get,"邮件",default);
        Assert.Equal(0,requests);
        Assert.Empty(api.Calls);
        Assert.Contains("邮件",data.Missing);
        data=new();
        await data.Read(api,5,PilotBriefing.MailScope,Get,"邮件",default,77);
        Assert.Equal(1,requests);
        Assert.Equal(42,Assert.Single(data.Mail!).mail_id);
        Assert.Equal("Inbox",Assert.Single(data.Folders!.labels!).name);
        Assert.Equal(["/characters/5/mail/77 fake","/characters/5/mail/labels/ fake"],api.Calls);
        Assert.Equal("hi\na & b",await PilotBriefing.Body(api,5,42,"fake",default));
        Assert.Equal(3,api.Calls.Count);
        await Assert.ThrowsAsync<InvalidDataException>(()=>PilotBriefing.Body(api,5,-1,"fake",default));
    }

    [Fact]
    public async Task UnavailableAttributesDoNotHideSkillQueueAndPausedTrainingHasNoFinish()
    {
        var data=new PilotBriefing();
        using var api=new Fake();
        await data.Read(api,5,"esi-skills.read_skills.v1 esi-skills.read_skillqueue.v1",()=>Task.FromResult("fake"),"技能",default);
        Assert.Equal(25,data.Sp!.unallocated_sp);
        Assert.Null(Assert.Single(data.Queue!).finish_date);
        Assert.Equal(["属性"],data.Failed);
        Assert.Empty(data.Missing);
    }
}
