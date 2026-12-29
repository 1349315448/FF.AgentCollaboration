using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal readonly record struct VoiceScope(Guid Page,string Device)
{
    internal bool Local=>Device==WorkbenchEvents.LocalDevice;
}
internal sealed record VoiceCard(string ConfirmCardId,string TopicId,string RecipientId,string Body,
    string Version,DateTimeOffset ExpiresAt,bool External=false);
internal sealed record VoiceDraft(VoiceCard Card,string Topic,string Recipient,string? Node);
internal sealed record VoiceNavigation(string Id,string Project,string Ref,long Start,string Label,string? View,VoiceItem? Item=null);

internal sealed partial class VoiceGateway(WorkbenchStartup startup,WorkbenchEvents events,VoiceSettings settings,
    TimeProvider clock,Microsoft.Extensions.Logging.ILogger<VoiceGateway> logger,WorkbenchSnapshotQuery.WindowProjection project) : IDisposable
{
    private sealed record Pending(VoiceScope Owner,VoiceCard Card,string Project,string Mode,
        CancellationToken PageClosed,CancellationToken Locked,long Started,string TopicName,string RecipientName,bool Manual);
    private readonly Lock gate=new();
    private readonly Dictionary<string,Pending> pending=[];
    private ITimer? timer;
    private CancellationTokenSource revision=new();

    internal object Availability(VoiceScope owner)
    {
        Active(owner);
        using var db=new WorkbenchStore(startup.Root);
        var opt=settings.Read(db);
        var allowed=owner.Local || opt.AllowRemoteVoice;
        return new {enabled=opt.Enabled && allowed,dictationEnabled=opt.InputEnabled && allowed,opt.DefaultMode,opt.AddressAs};
    }

    internal (VoiceOptions Options,CancellationToken Revoked) Start(VoiceScope owner,string? requiredTopic=null)
    {
        lock(gate)
        {
            using var db=new WorkbenchStore(startup.Root);
            var config=Authorize(db,owner,requiredTopic!=null);
            Allowed(db,config,requiredTopic);
            return (config,revision.Token);
        }
    }

    internal bool End(VoiceScope owner,string mode,string outcome,long start,CancellationToken revisionAtStart,string? profileId,string? reason=null)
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
            Log(db,owner,mode=="dictation"?"ptt":mode,mode=="dictation"?"voice_dictation":"voice_session",null,null,null,outcome,start,reason);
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
            VoiceStore saved;
            try {saved=settings.Save(db,old,change);}
            catch(WorkbenchError e) when(e.Message==VoiceSettings.KeyMismatch)
            {
                Log(db,owner,old.DefaultMode,"voice_settings",null,null,null,"blocked",clock.GetTimestamp(),"key_mismatch");
                throw;
            }
            // 切换服务时旧引用和确认卡一起作废。
            if(old.Selected.Id!=saved.Selected.Id || old.Selected!=saved.Selected ||
                old.Enabled!=saved.Enabled || old.InputEnabled!=saved.InputEnabled ||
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

    internal void ClearHistory(VoiceScope owner)
    {
        Active(owner);
        if(!owner.Local)throw Denied();
        lock(gate)
        {
            using var db=new WorkbenchStore(startup.Root);
            db.ClearVoiceHistory();
        }
    }

    internal List<VoiceAudit> History(VoiceScope owner,int limit)
    {
        Active(owner);
        using var db=new WorkbenchStore(startup.Root);
        return db.VoiceHistory(limit);
    }

    private VoiceOptions Authorize(WorkbenchStore db,VoiceScope owner,bool dictation=false)
    {
        Active(owner);
        var value=settings.Read(db);
        if(!(dictation?value.InputEnabled:value.Enabled) || (!owner.Local && !value.AllowRemoteVoice)) throw Denied();
        return value;
    }

    private static WorkbenchTopic[] Allowed(WorkbenchStore db,VoiceOptions config,string? topic)
    {
        var ids=config.AllowedTopicIds??[];
        var groups=db.Topics().Where(t=>t.Status=="active" && ids.Contains(t.Id) && (topic==null || t.Id==topic)).ToArray();
        if(groups.Length==0) throw Denied();
        return groups;
    }

    internal string? Enqueued(VoiceScope owner,VoiceRecipient target,string requestId)
    {
        using var db=new WorkbenchStore(startup.Root);
        CheckRecipient(owner,target,db);
        return db.UserChatReceipt(target.TopicId,requestId,target.Id);
    }

    internal object Discover(VoiceScope owner)
    {
        using var db=new WorkbenchStore(startup.Root);
        Allowed(db,Authorize(db,owner),null);
        return VoiceTools.Definitions();
    }

    private VoiceMap Map(WorkbenchStore db,VoiceOptions config,VoiceRefs refs)=>
        new(db,Allowed(db,config,null),refs,project,clock);

    internal string Initial(VoiceScope owner,VoiceRefs refs,string? topicId,string view,CancellationToken revoked)
    {
        lock(gate)
        {
            revoked.ThrowIfCancellationRequested();
            using var db=new WorkbenchStore(startup.Root);
            return Map(db,Authorize(db,owner),refs).Initial(topicId,view);
        }
    }

    internal object Call(VoiceScope owner,string tool,VoiceRequest input,VoiceRefs? session=null,
        string? callMode=null,CancellationToken revoked=default,string? current=null)
    {
        lock(gate)
        {
            revoked.ThrowIfCancellationRequested();
            using var db=new WorkbenchStore(startup.Root);
            var config=Authorize(db,owner);
            var mode=callMode??config.DefaultMode;
            var start=clock.GetTimestamp();
            var needsSession=input.Kind!=null || tool is "voice_switch_topic" or "voice_open_view" or "voice_open_item" or "voice_hangup";
            if(input.Operation!=null || input.Ordinal!=null || !VoiceTools.Supports(tool) || (session==null && needsSession))
            {
                Log(db,owner,mode,"voice_tool",null,null,null,"blocked",start,"unsupported_action");
                if(session==null)throw Denied();
                return new VoiceFailure("unsupported_action",[]);
            }
            if(tool=="voice_hangup")
            {
                Log(db,owner,mode,tool,null,null,null,"executed",start);
                return new {ok=true};
            }
            var map=Map(db,config,session??new());
            if((tool=="voice_open_view" || input.Kind=="items") && input.TopicRef==null && input.TopicName==null && input.ProjectName==null && input.ProjectRef==null)
                input=input with {TopicRef=map.Reference(current)};
            var result=tool=="voice_open_item" || input.Kind=="items"
                ?map.ChatItems(db,input,owner.Local):map.Resolve(db,tool,input);
            if(result is ValueTuple<VoiceMap.Topic,VoiceItem> pair)
                return new VoiceNavigation(pair.Item1.Source.Id,pair.Item1.Source.Project,pair.Item1.Ref,start,
                    pair.Item1.Name,input.Action,pair.Item2);
            if(result is VoiceMap.Topic target)
                return new VoiceNavigation(target.Source.Id,target.Source.Project,target.Ref,start,target.Name,tool=="voice_open_view"?input.View:null);
            if(result is VoiceMap.Member member)
            {
                var topic=member.Topic.Source;
                var body=WorkbenchInput.Text(input.Body,"消息",4000);
                if(pending.Count>=64) throw new WorkbenchError("请先处理待确认消息",WorkbenchFailure.Conflict);
                var card=new VoiceCard(Guid.NewGuid().ToString("N"),topic.Id,member.Id,body,
                    Guid.NewGuid().ToString("N"),clock.GetUtcNow().AddSeconds(60),member.External);
                var item=new Pending(owner,card,topic.Project,mode,events.PageClosed(owner.Page,owner.Device),
                    owner.Local?events.LocalExposure:default,start,member.Topic.Name,member.Name,
                    session?.Manual.Contains(member.Ref)==true ||
                    input.AgentName!=null && !VoiceMap.Same(input.AgentName,member.Name) ||
                    input.TopicName!=null && !VoiceMap.Same(input.TopicName,member.Topic.Name) ||
                    input.ProjectName!=null && !VoiceMap.Same(input.ProjectName,member.Topic.Project.Name));
                Validate(db,item);
                pending.Add(card.ConfirmCardId,item);
                timer??=clock.CreateTimer(_=>Sweep(),null,TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(1));
                return session==null?card:new VoiceDraft(card,member.Topic.Name,member.Name,member.Node);
            }
            var failure=result as VoiceFailure;
            Log(db,owner,mode,tool,null,null,null,failure==null?"executed":"blocked",start,failure?.Reason);
            return result;
        }
    }

    internal object Switched(VoiceScope owner,VoiceNavigation target,bool ready,string mode,CancellationToken revoked)
    {
        lock(gate)
        {
            revoked.ThrowIfCancellationRequested();
            using var db=new WorkbenchStore(startup.Root);
            var topic=Allowed(db,Authorize(db,owner),target.Id).Single();
            ready=ready && topic.Project==target.Project && db.RegisteredProject(topic.Project)==target.Project;
            Log(db,owner,mode,target.Item!=null?"voice_open_item":target.View==null?"voice_switch_topic":"voice_open_view",target.Id,null,null,ready?"executed":"blocked",target.Start,
                ready?null:"switch_unconfirmed");
            return ready?new {ok=true,t=target.Ref,v=target.View}:new VoiceFailure("switch_unconfirmed",[]);
        }
    }

    internal bool Eligible(VoiceScope owner,VoiceCard card)
    {
        lock(gate)
        {
            Active(owner);
            if(card.External || card.ConfirmCardId==null || !pending.TryGetValue(card.ConfirmCardId,out var item) ||
                item.Owner!=owner || item.Card!=card)return false;
            using var db=new WorkbenchStore(startup.Root);
            Validate(db,item);
            return !item.Manual && Map(db,Authorize(db,owner),new()).Unique(card,item.TopicName,item.RecipientName);
        }
    }

    private void Validate(WorkbenchStore db,Pending item)
    {
        if(item.Locked.IsCancellationRequested || item.PageClosed.IsCancellationRequested) throw Denied();
        var groups=Allowed(db,Authorize(db,item.Owner),item.Card.TopicId);
        if(groups.Single().Project!=item.Project) throw Denied();
        if(item.Card.External)
        {
            if(!db.VoicePeers([item.Card.TopicId]).Any(p=>p.Id==item.Card.RecipientId && p.CanSend))
                throw new WorkbenchError("外协权限已变更、已暂停或额度不足",WorkbenchFailure.Forbidden);
        }
        else if(!AgentOperations.TopicMembers(db,item.Card.TopicId).Any(a=>a.Id==item.Card.RecipientId && !a.DedicatedReadOnly))
            throw Denied();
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
        string? card,string outcome,long start,string? reason=null)=>db.RecordVoice(new(Guid.NewGuid().ToString("N"),owner.Device,
            mode,topic==null?"global":"topic:"+topic,tool,topic,recipient,card,outcome,
            (long)clock.GetElapsedTime(start).TotalMilliseconds,clock.GetUtcNow().ToString("O"),reason));

    internal void Step(VoiceScope owner,long started,string metadata)
    {
        lock(gate){
            using var db=new WorkbenchStore(startup.Root);
            Authorize(db,owner);
            Log(db,owner,"continuous","voice_step",null,null,null,"executed",started,metadata);
        }
    }
    private void LogCard(WorkbenchStore db,Pending item,string outcome)=>Log(db,item.Owner,item.Mode,
        "voice_prepare_message",item.Card.TopicId,item.Card.RecipientId,item.Card.ConfirmCardId,outcome,item.Started,
        item.Card.External && outcome=="blocked"?"external_denied":null);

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
