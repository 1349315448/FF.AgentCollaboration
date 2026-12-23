using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal readonly record struct VoiceScope(Guid Page,string Device)
{
    internal bool Local=>Device==WorkbenchEvents.LocalDevice;
}
internal sealed record VoiceRequest(string? TopicId=null,string? RecipientId=null,string? Body=null);
internal sealed record VoiceCard(string ConfirmCardId,string TopicId,string RecipientId,string Body,
    string Version,DateTimeOffset ExpiresAt);

internal sealed class VoiceGateway(WorkbenchStartup startup,WorkbenchEvents events,VoiceSettings settings,
    TimeProvider clock,Microsoft.Extensions.Logging.ILogger<VoiceGateway> logger) : IDisposable
{
    private static readonly string[] Tools=["voice_status","voice_summary","voice_members","voice_prepare_message"];
    private sealed record Pending(VoiceScope Owner,VoiceCard Card,string Project,string Mode,
        CancellationToken PageClosed,CancellationToken Locked,long Started);
    private readonly Lock gate=new();
    private readonly Dictionary<string,Pending> pending=[];
    private ITimer? timer;
    private CancellationTokenSource revision=new();

    internal object Availability(VoiceScope owner)
    {
        Active(owner);
        using var db=new WorkbenchStore(startup.Root);
        var opt=settings.Read(db);
        return new {enabled=opt.Enabled && (owner.Local || opt.AllowRemoteVoice),opt.DefaultMode};
    }

    internal (VoiceOptions Options,CancellationToken Revoked) Start(VoiceScope owner)
    {
        lock(gate)
        {
            using var db=new WorkbenchStore(startup.Root);
            var config=Authorize(db,owner);
            Allowed(db,config,null);
            return (config,revision.Token);
        }
    }

    internal bool End(VoiceScope owner,string mode,string outcome,long start,CancellationToken revisionAtStart,string? profileId)
    {
        lock(gate)
        {
            using var db=new WorkbenchStore(startup.Root);
            bool disabled=false;
            if(outcome=="quota_exhausted" && !revisionAtStart.IsCancellationRequested)
            {
                var current=settings.Read(db);
                if(current.Selected.Id==(profileId??"default"))
                {
                    settings.Disable(db,current);
                    Invalidate(db);
                    disabled=true;
                }
            }
            Log(db,owner,mode,"voice_session",null,null,null,outcome,start);
            return disabled;
        }
    }

    private void Invalidate(WorkbenchStore db)
    {
        var old=revision;
        revision=new();
        old.Cancel();
        old.Dispose();
        foreach(var item in pending.Values.ToArray()) Discard(db,item,"blocked");
    }

    private static WorkbenchError Denied()=>new("语音操作未获授权或页面已失效",WorkbenchFailure.Forbidden);
    private static WorkbenchError Stale()=>new("确认卡已失效，请重新生成",WorkbenchFailure.Conflict);

    private void Active(VoiceScope owner)
    {
        if(!events.ActivePage(owner.Page,owner.Device)) throw Denied();
    }

    internal object Configuration(VoiceScope owner,VoiceOptions? change=null)
    {
        lock(gate)
        {
            Active(owner);
            using var db=new WorkbenchStore(startup.Root);
            var old=settings.Read(db);
            if(change==null) return VoiceSettings.View(old,owner.Local);
            if(!owner.Local) throw Denied();
            var saved=settings.Save(db,old,change);
            // 切换配置或仅换音色时，现有连接沿用原会话。服务和权限变更仍立即停流。
            var prior=old.Selected.Id==saved.Selected.Id?old.Selected:
                old.Alternatives.FirstOrDefault(p=>p.Id==saved.Selected.Id);
            if((prior!=null && (prior with {Voice=saved.Voice})!=saved.Selected) ||
                old.Enabled!=saved.Enabled ||
                old.AllowRemoteVoice!=saved.AllowRemoteVoice || old.DefaultMode!=saved.DefaultMode ||
                old.SilenceHangupSeconds!=saved.SilenceHangupSeconds || old.MaxCallSeconds!=saved.MaxCallSeconds ||
                !(old.AllowedTopicIds??[]).ToHashSet().SetEquals(saved.AllowedTopicIds??[]))
                Invalidate(db);
            return VoiceSettings.View(saved,true);
        }
    }

    internal object RemoveProfile(VoiceScope owner,string id,string version)
    {
        lock(gate)
        {
            Active(owner);
            if(!owner.Local) throw Denied();
            using var db=new WorkbenchStore(startup.Root);
            var saved=settings.Remove(db,id,version);
            Invalidate(db);
            return VoiceSettings.View(saved,true);
        }
    }

    internal List<VoiceAudit> History(VoiceScope owner,int limit)
    {
        Active(owner);
        using var db=new WorkbenchStore(startup.Root);
        return db.VoiceHistory(limit);
    }

    private VoiceOptions Authorize(WorkbenchStore db,VoiceScope owner)
    {
        Active(owner);
        var value=settings.Read(db);
        if(!value.Enabled || (!owner.Local && !value.AllowRemoteVoice)) throw Denied();
        return value;
    }

    private static WorkbenchTopic[] Allowed(WorkbenchStore db,VoiceOptions config,string? topic)
    {
        var ids=config.AllowedTopicIds??[];
        var groups=db.Topics().Where(t=>t.Status=="active" && ids.Contains(t.Id) && (topic==null || t.Id==topic)).ToArray();
        if(groups.Length==0) throw Denied();
        return groups;
    }

    private static AgentWindow Recipient(WorkbenchStore db,string topic,string? id) =>
        AgentOperations.TopicMembers(db,topic).FirstOrDefault(a=>a.Id==id && !a.DedicatedReadOnly)??throw Denied();

    internal object Discover(VoiceScope owner)
    {
        using var db=new WorkbenchStore(startup.Root);
        Allowed(db,Authorize(db,owner),null);
        return Tools.Select(name=>{
            bool draft=name=="voice_prepare_message";
            var fields=draft?new[]{"topicId","recipientId","body"}:["topicId"];
            return new {name,description=name switch {
                "voice_status"=>"在线、待审批、异常数量",
                "voice_summary"=>"小组与消息数量",
                "voice_members"=>"列出授权小组成员",
                _=>"拟定消息，由工作台处理发送"
            },inputSchema=new {type="object",properties=fields.ToDictionary(k=>k,_=>new {type="string"}),
                required=draft?fields:[],additionalProperties=false}};
        }).ToArray();
    }

    internal object Call(VoiceScope owner,string tool,VoiceRequest input,string? callMode=null,CancellationToken revoked=default,bool vocabularyOnly=false)
    {
        lock(gate)
        {
            revoked.ThrowIfCancellationRequested();
            if(!Tools.Contains(tool)||(vocabularyOnly && tool!="voice_members")) throw Denied();
            using var db=new WorkbenchStore(startup.Root);
            var config=Authorize(db,owner);
            if(callMode!=null) config=config with {DefaultMode=callMode};
            var start=clock.GetTimestamp();
            var topic=Id(input.TopicId);
            var recipient=Id(input.RecipientId);
            try
            {
                if(input.TopicId!=null && topic==null) throw Denied();
                var groups=Allowed(db,config,topic);
                if(tool=="voice_prepare_message")
                {
                    if(topic==null || recipient==null) throw Denied();
                    Recipient(db,topic,recipient);
                    var body=WorkbenchInput.Text(input.Body,"消息",4000);
                    if(pending.Count>=64) throw new WorkbenchError("请先处理待确认消息",WorkbenchFailure.Conflict);
                    var card=new VoiceCard(Guid.NewGuid().ToString("N"),topic,recipient,body,
                        Guid.NewGuid().ToString("N"),clock.GetUtcNow().AddSeconds(60));
                    var item=new Pending(owner,card,groups.Single().Project,config.DefaultMode,
                        events.PageClosed(owner.Page,owner.Device),owner.Local?events.LocalExposure:default,start);
                    Validate(db,item);
                    pending.Add(card.ConfirmCardId,item);
                    timer??=clock.CreateTimer(_=>Sweep(),null,TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(1));
                    return card;
                }
                var allowed=groups.Select(t=>t.Id).ToHashSet();
                object result;
                if(tool=="voice_summary")
                    result=new {topics=groups.Length,messages=groups.Sum(t=>db.VoiceMessageCount(t.Id))};
                else if(tool=="voice_members")
                    result=groups.SelectMany(t=>AgentOperations.TopicMembers(db,t.Id).Select(a=>new {
                        topicId=t.Id,topicName=DiagnosticText.EngineMessage(t.Name),recipientId=a.Id,
                        name=DiagnosticText.EngineMessage(a.Name),online=a.Online})).ToArray();
                else
                {
                    var alerts=db.WorkbenchAlerts().Where(a=>allowed.Contains(a.TopicId)).ToArray();
                    result=new { online=db.Windows().Count(a=>allowed.Contains(a.TopicId)&&a.Online),
                        approvals=alerts.Count(a=>a.Kind=="approval"),interrupts=alerts.Count(a=>a.Kind=="interrupt") };
                }
                if(!vocabularyOnly) Log(db,owner,config.DefaultMode,tool,topic,null,null,"executed",start);
                return result;
            }
            catch(WorkbenchError e)
            {
                if(!vocabularyOnly) Log(db,owner,config.DefaultMode,tool,topic,recipient,null,
                    e.Failure==WorkbenchFailure.Forbidden?"blocked":"error",start);
                throw;
            }
        }
    }

    private static string? Id(string? raw)=>Guid.TryParseExact(raw,"N",out var id)?id.ToString("N"):null;

    private void Validate(WorkbenchStore db,Pending item)
    {
        if(item.Locked.IsCancellationRequested || item.PageClosed.IsCancellationRequested) throw Denied();
        var groups=Allowed(db,Authorize(db,item.Owner),item.Card.TopicId);
        if(groups.Single().Project!=item.Project) throw Denied();
        Recipient(db,item.Card.TopicId,item.Card.RecipientId);
        if(clock.GetUtcNow()>=item.Card.ExpiresAt) throw Stale();
    }

    internal object Decide(VoiceScope owner,VoiceCard input,bool confirm)
    {
        lock(gate)
        {
            Active(owner);
            if(input.ConfirmCardId==null || !pending.TryGetValue(input.ConfirmCardId,out var item)) throw Stale();
            if(item.Owner!=owner) throw Denied();
            using var db=new WorkbenchStore(startup.Root);
            var card=item.Card;
            pending.Remove(card.ConfirmCardId);
            try
            {
                Validate(db,item);
                if(input!=card) throw Stale();
                if(!confirm)
                {
                    LogCard(db,item,"cancelled");
                    return new {cancelled=true};
                }
                var post=db.PostUserChat(card.TopicId,new(card.Body,[card.RecipientId],null,RequestId:card.ConfirmCardId),[],
                    validateDispatch:()=>{
                        Validate(db,item);
                        LogCard(db,item,"executed");
                    });
                return new {postId=post};
            }
            catch(WorkbenchError e)
            {
                LogCard(db,item,clock.GetUtcNow()>=card.ExpiresAt?"expired":
                    e.Failure is WorkbenchFailure.Forbidden or WorkbenchFailure.Conflict?"blocked":"error");
                throw;
            }
        }
    }

    private void Log(WorkbenchStore db,VoiceScope owner,string mode,string tool,string? topic,string? recipient,
        string? card,string outcome,long start)=>db.RecordVoice(new(Guid.NewGuid().ToString("N"),owner.Device,
            mode,topic==null?"global":"topic:"+topic,tool,topic,recipient,card,outcome,
            (long)clock.GetElapsedTime(start).TotalMilliseconds,clock.GetUtcNow().ToString("O")));

    private void LogCard(WorkbenchStore db,Pending item,string outcome)=>Log(db,item.Owner,item.Mode,
        "voice_prepare_message",item.Card.TopicId,item.Card.RecipientId,item.Card.ConfirmCardId,outcome,item.Started);

    private void Discard(WorkbenchStore db,Pending item,string outcome)
    {
        pending.Remove(item.Card.ConfirmCardId);
        LogCard(db,item,outcome);
    }

    private void Sweep()
    {
        lock(gate)
        {
            try
            {
                foreach(var item in pending.Values.ToArray())
                {
                    bool expired=clock.GetUtcNow()>=item.Card.ExpiresAt;
                    if(!expired && !item.PageClosed.IsCancellationRequested && !item.Locked.IsCancellationRequested) continue;
                    using var db=new WorkbenchStore(startup.Root);
                    Discard(db,item,expired?"expired":"blocked");
                }
            }
            catch(Microsoft.Data.Sqlite.SqliteException e)
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger,"语音审计写入失败 {Code}",e.SqliteErrorCode);
            }
            if(pending.Count==0) Dispose();
        }
    }

    public void Dispose()
    {
        lock(gate) {timer?.Dispose();timer=null;pending.Clear();}
    }
}
