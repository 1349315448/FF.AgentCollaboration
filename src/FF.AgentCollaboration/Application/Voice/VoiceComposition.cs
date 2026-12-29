using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed record VoiceEdit(string Operation,string Body,VoiceRecipient[] Choices,string? Original=null);

// Lives only for one open microphone. Ordinals are resolved against the displayed order,
// never against a newly sorted roster. Neither the transcript nor a role is logged.
internal sealed class VoiceComposition(bool continuous)
{
    // Store stable authorized topic IDs, never reuse a model-facing ref across turns.
    private sealed record PendingTask(string Operation,string Body,VoiceDraftScope? Scope,
        VoiceRecipient[] Choices,long UpdatedAt)
    {
        internal string Missing=>Choices.Length>1?"ordinal":"recipient";
    }
    private PendingTask? pendingTask;
    private VoiceRecipient? chosen;
    private long updatedAt;
    internal string? ReplyPost {get;set;}
    internal VoiceComposition Snapshot()=>(VoiceComposition)MemberwiseClone();
    internal bool Waiting=>pendingTask!=null;
    internal VoiceRecipient? Target=>chosen;
    internal string? Preview=>pendingTask?.Body;
    internal int Count=>pendingTask?.Choices.Length??0;
    internal bool Filled {get;set;}
    internal void Reselect(){
        if(chosen!=null)pendingTask=new("replace","",null,[],TimeProvider.System.GetTimestamp());
        chosen=null;
        updatedAt=pendingTask?.UpdatedAt??0;
    }
    internal string Context=>pendingTask is {} task
        ?VoiceMap.Json(new {kind="draft",scope=task.Scope?.Label,missing=task.Missing,
            count=task.Choices.Length,hasBody=task.Body.Length>0})
        :chosen!=null?VoiceMap.Json(new {kind="draft",to=chosen.Name,group=chosen.Topic,missing=Filled?"none":"body"}):"尚未选人。";

    internal void Clear()
    {
        pendingTask=null;
        Filled=false;
        chosen=null;
        updatedAt=0;
    }
    internal static bool Resumes(VoiceRequest args)=>
        args.Operation is "refine" or "revise" or "append" or "talk" or "replace" ||
        args.Operation is null or "write" && string.IsNullOrWhiteSpace(args.Body) && (args.AgentName!=null||args.AgentRef!=null);

    internal void RestorePreview(string body){
        Clear();
        updatedAt=TimeProvider.System.GetTimestamp();
        pendingTask=new("write",body,null,[],updatedAt);
    }
    internal bool Expire()
    {
        if(chosen!=null && Filled || updatedAt==0 || TimeProvider.System.GetElapsedTime(updatedAt)<TimeSpan.FromSeconds(30))return false;
        Clear();
        return true;
    }

    private static VoiceFailure Missing()=>new("unknown_target",[]);
    internal object Prepare(VoiceMap map,WorkbenchStore db,VoiceRequest input,string? current,string version)
    {
        if(Expire())return new VoicePrompt("expired","已超时，请重新指定");
        var op=input.Operation??"write";
        var body=input.Body??"";
        var prior=pendingTask;
        var addressed=input.AgentName!=null || input.AgentRef!=null;
        if(op=="write" && !addressed && prior==null && chosen!=null && input.Fresh==null &&
            input.ProjectName==null && input.TopicName==null && input.ProjectRef==null && input.TopicRef==null)op="append";
        if(op=="write" && addressed && body.Length==0)op="talk";
        if(op=="talk" && body.Length>0)op="write";
        if(prior==null && op is "remove_last" or "remove_selection" or "edit" or "undo" or "clear" or "review"){
            if(chosen==null || chosen.TopicId!=current || !map.Recipients(version).Contains(chosen))return Missing();
            if(body.Length>4000)return TooLong();
            return new VoiceEdit(op,body,[chosen],input.Original);
        }
        if(prior!=null && op is "remove_last" or "remove_selection" or "edit" or "undo" or "clear" or "review")
            return new VoicePrompt("pending_recipient","请先选人");
        if(op=="reselect"){
            Reselect();
            return new VoicePrompt("pending_recipient","请重新选人");
        }
        if(op=="cancel"){
            Clear();
            return new VoicePrompt("cancelled","已取消");
        }
        if(op=="choose"){
            if(prior==null || !int.TryParse(input.Ordinal,out var n)||n<1||n>prior.Choices.Length)return Missing();
            return Resolve(map,version,prior.Operation,Join(prior.Body,body),[prior.Choices[n-1]]);
        }
        if(prior==null && op is "append" or "revise"){
            if(chosen==null||chosen.TopicId!=current)return Missing();
            return Resolve(map,version,op,body,[chosen]);
        }
        if(op=="reply" || input.AgentName is "他" or "她" or "它" or "对方")
        {
            if(input.AgentRef!=null || input.TopicName!=null || input.ProjectName!=null || input.TopicRef!=null || input.ProjectRef!=null ||
                ReplyPost==null || current==null || db.VoiceReplyAuthor(current,ReplyPost) is not {} author)return Missing();
            var authors=map.Recipients(version).Where(x=>x.TopicId==current && x.Id==author).ToArray();
            if(authors.Length!=1)return Missing();
            return Resolve(map,version,op,body,authors);
        }
        if(prior!=null)
        {
            // A clarification cannot rewrite the original message. Only explicit edits can.
            body=op switch {"append"=>Join(prior.Body,body),"revise"=>body,"write" when prior.Body.Length==0=>body,_=>prior.Body};
            op=prior.Operation=="talk" && body.Length>0?"write":prior.Operation;
            if(input.AgentName is {} name)
                input=input with {AgentName=RecipientLabel(name)};
        }
        else if(op=="refine")return Missing();
        if(body.Length>4000)return TooLong();
        if(continuous && (body.Length>0 || prior!=null || op is "talk" or "replace"))
        {
            // Lock the draft BEFORE any lookup, including unsuccessful resolution.
            var task=prior??new PendingTask(op,body,null,[],TimeProvider.System.GetTimestamp());
            chosen=null;
            pendingTask=task;
            updatedAt=task.UpdatedAt;
            var scope=map.Narrow(task.Scope,input,out var scoped);
            input=scoped;
            if(scope is {Topics.Length:0}){
                pendingTask=task with {Choices=[]};
                return new VoicePrompt("pending_recipient","未能确定范围，请补充项目名或小组全名");
            }
            var narrowed=scope!=task.Scope;
            if(narrowed || body!=task.Body)updatedAt=TimeProvider.System.GetTimestamp();
            pendingTask=task with {Body=body,Scope=scope,UpdatedAt=updatedAt};
            if(input.AgentName==null && input.AgentRef==null)
            {
                var remaining=task.Choices.Where(x=>scope==null||scope.Topics.Contains(x.TopicId)).ToArray();
                if(remaining.Length>1 || remaining.Length==1 && narrowed)return Resolve(map,version,op,body,remaining);
                pendingTask=pendingTask with {Choices=[]};
                return new VoicePrompt(narrowed && prior!=null?"scope_narrowed":"pending_recipient","请补充收件人");
            }
        }
        var matches=map.Match(input,version,pendingTask?.Scope);
        if(matches is VoiceFailure failure)
        {
            if(pendingTask is {} task)pendingTask=task with {Choices=[]};
            return Waiting && failure.Reason=="unknown_target"
                ?new VoicePrompt("pending_recipient","请补充收件人"):failure;
        }
        return Resolve(map,version,op,body,(VoiceRecipient[])matches);
    }

    private static string RecipientLabel(string value)
    {
        var name=value.Trim();
        foreach(var prefix in new[]{"我是说","我是"})
            if(name.StartsWith(prefix,StringComparison.Ordinal))return name[prefix.Length..].Trim();
        return name;
    }

    private object Resolve(VoiceMap map,string version,string op,string body,VoiceRecipient[] found)
    {
        if(body.Length>4000)return TooLong();
        if(found.Length==0)return Missing();
        if(found.Length>20){
            if(pendingTask is {} prior)pendingTask=prior with {Choices=[]};
            return new VoiceFailure("too_many",[]);
        }
        var live=map.Recipients(version).ToHashSet();
        if(found.Any(x=>!live.Contains(x))){Clear();return new VoiceFailure("expired",[]);}
        if(found.Length==1)
        {
            if(chosen!=found[0] && op!="replace")Filled=false;
            if(body.Length>0)Filled=true;
            pendingTask=null;
            chosen=found[0];
            updatedAt=TimeProvider.System.GetTimestamp();
        }
        else if(pendingTask is {} task)
        {
            if(!task.Choices.SequenceEqual(found))updatedAt=TimeProvider.System.GetTimestamp();
            pendingTask=task with {Choices=found,UpdatedAt=updatedAt};
        }
        return new VoiceEdit(op,body,found);
    }
    internal object Suggest(VoiceRecipient[] choices)
    {
        if(choices.Length==0)return Missing();
        var when=TimeProvider.System.GetTimestamp();
        pendingTask=new("replace",Preview??"",null,choices,when);
        updatedAt=when;
        var edit=new VoiceEdit("replace",pendingTask.Body,choices);
        if(choices.Length==1){chosen=choices[0];pendingTask=null;}
        return edit;
    }
    private static VoicePrompt TooLong()=>new("too_long","正文超过4000字，请分段口述");
    private static string Join(string a,string b)=>a.Length==0?b:b.Length==0?a:a+"\n"+b;
}

internal sealed record VoicePrompt(string Code,string Message);
internal sealed record VoiceDraftScope(string[] Topics,string Label);

internal sealed partial class VoiceMap
{
    private readonly Dictionary<string,string> roles=[];
    private static VoiceRecipient Recipient(Member m,string version)=>new(m.Id,m.Name,m.Topic.Source.Id,
        m.Topic.Name,m.Topic.Project.Name,m.Node,version);
    internal IEnumerable<VoiceRecipient> Recipients(string version)=>
        members.Where(m=>m.CanSend).Select(m=>Recipient(m,version));

    // This is a fidelity check for direct and recovered drafts, not intent routing.
    // Accept the whole utterance or strip only a verifiable address + message marker.
    // Starting at the first marker keeps every clause, including qualifiers and negation.
    internal bool CompleteRecovery(string transcript,VoiceRequest q,string? earlier=null)
    {
        static string TrimEnd(string value)
        {
            int n=value.Length;
            while(n>0 && (char.IsWhiteSpace(value[n-1]) || "。！？.!?".Contains(value[n-1])))n--;
            return value[..n];
        }
        var line=TrimEnd(transcript);
        var body=TrimEnd(q.Body??"");
        // Only the exact, previously finalized prefix of an interrupted utterance
        // is a trusted boundary. Never scan arbitrary quoted text for a new address.
        if(earlier!=null && body.Length>0 && q.Operation is null or "write"){
            var first=TrimEnd(earlier);
            if(first.Length>0 && line.StartsWith(first,StringComparison.Ordinal)){
                var rest=line[first.Length..].TrimStart('。','，',',',' ','.','！','!');
                if(rest.StartsWith("不对，",StringComparison.Ordinal))rest=rest[3..];
                if(q.AgentName is {} to && members.Any(m=>Same(m.Name,to)) &&
                    q.TopicName==null && q.ProjectName==null && q.AgentRef==null &&
                    rest=="改发给"+to+"，"+body)return true;
                const string add="补一句，";
                if(rest.StartsWith(add,StringComparison.Ordinal) && rest.Length>add.Length){
                    var suffix=rest[add.Length..];
                    if(body.EndsWith("，"+suffix,StringComparison.Ordinal))
                        return CompleteRecovery(first,q with {Body=body[..^(suffix.Length+1)]});
                }
            }
        }
        if(body.Length==0 || !line.EndsWith(body,StringComparison.Ordinal))return false;
        if(line==body)return true;
        foreach(var lead in new[]{"补一句","再加一句","加一句","问一下","追加"})
            if(line.StartsWith(lead,StringComparison.Ordinal) &&
                line[lead.Length..].TrimStart('，',',','：',':',' ')==body)return true;
        // Validate the entire leftover prefix, never search for a plausible cut
        // inside the message. For example 让小林先别发布 cannot validate 发布.
        var route=line[..^body.Length].TrimEnd('，',',','：',':',' ');
        var address=new List<string>();
        if(q.ProjectName is {} project && projects.Any(p=>Same(p.Name,project)))address.Add(project);
        if(q.TopicName is {} topic && topics.Any(t=>Same(t.Name,topic)))address.Add(topic);
        var member=q.AgentName is {} agent && members.Any(m=>Same(m.Name,agent));
        if(member)address.Add(q.AgentName!);
        if(route is "发消息" or "发个消息")return address.Count==0;
        if(address.Count==0 || q.AgentName!=null&&!member)return false;
        if(route.StartsWith('请'))route=route[1..];
        foreach(var literal in new[]{string.Join("的",address),string.Concat(address)}){
            if(Same(route,"给"+literal+"发消息") || Same(route,"给"+literal+"发个消息"))return true;
            if(member && (Same(route,"让"+literal) || Same(route,"问"+literal) || Same(route,"告诉"+literal)))return true;
        }
        return false;
    }

    internal VoiceDraftScope? Narrow(VoiceDraftScope? prior,VoiceRequest q,out VoiceRequest scoped)
    {
        scoped=q;
        if(q.ProjectName==null && q.TopicName==null &&
            (q.AgentName!=null || q.ProjectRef==null && q.TopicRef==null))return prior;
        var allowed=topics.Where(t=>prior==null || prior.Topics.Contains(t.Source.Id)).ToArray();
        var projectsInScope=allowed.Select(t=>t.Project).Distinct().ToArray();
        // A spoken project sometimes arrives in tn. Never reinterpret an exact group,
        // a conflicting parent, a reference or a merely similar project name.
        if(q.TopicName is {} name && q.TopicRef==null && q.ProjectRef==null && q.ProjectName==null &&
           !allowed.Any(t=>Same(t.Name,name)))
        {
            var exact=projectsInScope.Where(p=>Same(p.Name,name)).ToArray();
            if(exact.Length>1)return new([],"");
            if(exact.Length==1)scoped=q=q with {ProjectName=name,TopicName=null};
        }
        var ps=Find(projectsInScope,q.AgentName!=null||q.TopicName!=null?null:q.ProjectRef,
            q.ProjectName,p=>p.Ref,p=>p.Name);
        var hits=Groups(allowed.Where(t=>ps.Contains(t.Project)),q.AgentName==null?q:q with {TopicRef=null});
        if(hits.Select(t=>t.Project).Distinct().Skip(1).Any() && q.TopicName!=null)return new([],"");
        var ids=hits.Select(t=>t.Source.Id).ToArray();
        if(prior!=null && prior.Topics.SequenceEqual(ids))return prior;
        return new(ids,hits.Length==1?hits[0].Project.Name+"·"+hits[0].Name:
            ps.Length==1?ps[0].Name:$"{ids.Length}个组");
    }

    internal object Match(VoiceRequest q,string version,VoiceDraftScope? limit)
    {
        if(q.AgentName==null && q.AgentRef==null)return Missing();
        if(q.TopicRef!=null && topics.All(t=>t.Ref!=q.TopicRef) ||
           q.ProjectRef!=null && projects.All(p=>p.Ref!=q.ProjectRef))return Missing();
        var ps=Find(projects,q.AgentName!=null||q.TopicName!=null?null:q.ProjectRef,q.ProjectName,p=>p.Ref,p=>p.Name);
        var ts=Groups(topics.Where(t=>ps.Contains(t.Project)),q.AgentName==null?q:q with {TopicRef=null});
        var scope=members.Where(m=>ts.Contains(m.Topic) && (limit==null || limit.Topics.Contains(m.Topic.Source.Id))).ToArray();
        var hits=Named(scope,q);
        if(hits.Length==0)return Missing();
        if(hits.Any(m=>!m.CanSend))return new VoiceFailure("external_denied",[]);
        return hits.Select(m=>Recipient(m,version)).Distinct().ToArray();
    }

    private Member[] Named(IEnumerable<Member> scope,VoiceRequest q)
    {
        var hits=Find(scope,q.AgentRef,q.AgentName,m=>m.Ref,m=>m.Name);
        if(hits.Length!=0 || q.AgentRef!=null || q.AgentName==null)return hits;
        // Only match a literal alias/responsibility recorded by the user. Never expose role prompts.
        var term=Normalize(q.AgentName);
        return term.Length<2?[]:scope.Where(m=>roles.TryGetValue(m.Id,out var role) &&
            Normalize(role).Contains(term,StringComparison.OrdinalIgnoreCase)).ToArray();
    }
}

internal sealed partial class VoiceGateway
{
    internal object Recall(VoiceScope owner,(string Topic,string Member)[] targets,VoiceComposition task,CancellationToken ct)
    {
        lock(gate){
            ct.ThrowIfCancellationRequested();
            using var db=new WorkbenchStore(startup.Root);
            var config=Authorize(db,owner);
            var people=Map(db,config,new()).Recipients(config.Version??"initial");
            return task.Suggest(people.Where(p=>targets.Contains((p.TopicId,p.Id))).ToArray());
        }
    }
    internal object Compose(VoiceScope owner,VoiceRequest input,VoiceRefs refs,VoiceComposition draft,
        string? current,CancellationToken revoked)=>
        Compose(owner,input,refs,draft,current,revoked,null,null,out _);

    internal object Compose(VoiceScope owner,VoiceRequest input,VoiceRefs refs,VoiceComposition draft,
        string? current,CancellationToken revoked,string? recovery,string? earlier,out bool verified)
    {
        lock(gate)
        {
            revoked.ThrowIfCancellationRequested();
            using var db=new WorkbenchStore(startup.Root);
            var config=Authorize(db,owner);
            var start=clock.GetTimestamp();
            var map=Map(db,config,refs);
            // Natural phrasing and filler words are expected to be cleaned up by the model.
            // Never reject a draft here; only gate automatic voice-send confirmation tickets.
            verified=recovery!=null && map.CompleteRecovery(recovery,input,earlier);
            var result=draft.Prepare(map,db,input,current,config.Version??"initial");
            if(draft.Waiting && result is VoiceEdit or VoicePrompt {Code:"pending_recipient" or "scope_narrowed"})
                Log(db,owner,"continuous","voice_prepare_message",null,null,null,"blocked",start,"pending_recipient");
            return result;
        }
    }

    internal bool CheckRecipient(VoiceScope owner,VoiceRecipient target,WorkbenchStore? existing=null)
    {
        using var local=existing==null?new WorkbenchStore(startup.Root):null;
        var db=existing??local!;
        var config=Authorize(db,owner);
        if(!Map(db,config,new()).Recipients(config.Version??"initial").Contains(target))
            throw new WorkbenchError("语音收件人或授权已变更，请重新选择",WorkbenchFailure.Forbidden);
        return true;
    }
}
