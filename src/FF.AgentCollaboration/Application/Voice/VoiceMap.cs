using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record VoiceRequest(
    [property:JsonPropertyName("p")] string? ProjectRef=null,
    [property:JsonPropertyName("pn")] string? ProjectName=null,
    [property:JsonPropertyName("t")] string? TopicRef=null,
    [property:JsonPropertyName("tn")] string? TopicName=null,
    [property:JsonPropertyName("m")] string? AgentRef=null,
    [property:JsonPropertyName("mn")] string? AgentName=null,
    [property:JsonPropertyName("st")] string? State=null,
    [property:JsonPropertyName("c")] string? Cursor=null,
    [property:JsonPropertyName("b")] string? Body=null,
    [property:JsonPropertyName("k")] string? Kind=null,
    [property:JsonPropertyName("ref")] string? ItemRef=null,
    [property:JsonPropertyName("act")] string? Action=null,
    [property:JsonPropertyName("v")] string? View=null,
    [property:JsonPropertyName("op")] string? Operation=null,
    [property:JsonPropertyName("n")] string? Ordinal=null,
    [property:JsonPropertyName("fresh")] string? Fresh=null,
    [property:JsonPropertyName("old")] string? Original=null);
internal sealed record VoiceFailure([property:JsonPropertyName("er")] string Reason,
    [property:JsonPropertyName("i")] object[] Candidates)
{
    public bool Ok=>false;
    [JsonPropertyName("d")] public string Message=>Reason switch {
        "ambiguous_target"=>"请用项目、小组或成员名确认想选哪一个",
        "expired"=>"引用已过期，请重新查询",
        "external_denied"=>"外协未开放、已暂停或额度不足，无法派发",
        "switch_unconfirmed"=>"未确认切换成功，请勿自动重试",
        "unknown_target"=>"授权范围内未找到唯一目标",
        "too_many"=>"匹配人数过多，请指定项目或小组",
        _=>"不支持此操作"
    };
}

// 引用表仅存在于本轮请求。每次查询从当前授权重建可见集，不能凭旧引用扩大范围。
internal sealed class VoiceRefs
{
    private long? lookup;
    internal void ClearLookup(){Items.Clear();Manual.Clear();LastMember=null;lookup=null;}
    internal void ExpireLookup(TimeProvider time){
        if(lookup is {} at && time.GetElapsedTime(at)>=TimeSpan.FromSeconds(30))ClearLookup();
    }
    internal void NewLookup(){ClearLookup();lookup=TimeProvider.System.GetTimestamp();}
    internal (string Topic,string Member)? LastMember;
    internal readonly Dictionary<string,VoiceItem> Items=[];
    internal readonly HashSet<string> Manual=[];
    private readonly string nonce=Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(5));
    private readonly Dictionary<(char,string,string),string> values=[];
    internal string For(char kind,string key,string scope="")
    {
        if(kind is 'l' or 'f')return kind+Guid.NewGuid().ToString("N")[..14];
        if(values.Count>=8192)throw new WorkbenchError("本通引用已满，请重新开始");
        var index=(kind,key,scope);
        if(!values.TryGetValue(index,out var value))
            values[index]=value=$"{kind}{values.Count+1}-{nonce}";
        return value;
    }
}

internal sealed partial class VoiceMap
{
    private static readonly JsonSerializerOptions Wire=new(JsonSerializerDefaults.Web) {Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    internal static string Json(object value)=>JsonSerializer.Serialize(value,Wire);
    internal sealed record Project([property:JsonPropertyName("p")] string Ref,[property:JsonPropertyName("n")] string Name);
    internal sealed record Topic(string Ref,string Name,Project Project,WorkbenchTopic Source);
    internal sealed record Member(string Ref,string Name,Topic Topic,string Id,string? Node,bool Online,string State,bool CanSend)
    {
        internal bool External=>Node!=null;
    }
    private readonly List<Project> projects=[];
    private readonly List<Topic> topics=[];
    private readonly List<Member> members=[];
    private readonly VoiceRefs refs;
    private readonly long sampledAt;
    private const int Version=2;

    internal static string Label(string raw)
    {
        var s=DiagnosticText.EngineMessage(raw).Normalize(NormalizationForm.FormKC).Trim();
        if(s.Length==0 || s.IndexOfAny(['/', '\\',':','=','<','>','?','#'])>=0 || s.Any(char.IsControl) ||
            s.Contains("sk-",StringComparison.OrdinalIgnoreCase) || ContainsId(s) ||
            s.Contains("[已隐藏]",StringComparison.Ordinal))return "未命名";
        // Supplementary characters can expand to twelve JSON characters per rune.
        var name=string.Concat(s.EnumerateRunes().Take(20));
        return Json(name).Length<=62?name:string.Concat(name.EnumerateRunes().Take(5));
    }

    private static bool ContainsId(string value)
    {
        for(int i=0;i+32<=value.Length;i++)
            if(char.IsAsciiHexDigit(value[i]) && (Guid.TryParseExact(value.AsSpan(i,32),"N",out _) ||
                i+36<=value.Length && Guid.TryParseExact(value.AsSpan(i,36),"D",out _)))return true;
        return false;
    }

    internal static string State(WindowView w)=>w.Activity switch {
        "waking"=>"waking",
        _ when w.BackgroundWorking || w.Activity=="working"=>"working",
        "offline"=>w.IdleSleeping?"sleeping":"offline",
        "starting" or "waiting" or "reading"=>w.Activity,
        _=>"idle"
    };

    internal VoiceMap(WorkbenchStore db,WorkbenchTopic[] allowed,VoiceRefs refs,
        WorkbenchSnapshotQuery.WindowProjection project,TimeProvider clock)
    {
        this.refs=refs;
        sampledAt=clock.GetUtcNow().ToUnixTimeSeconds();
        var registered=db.ProjectList().Paths.ToHashSet(ProjectFolders.Comparer);
        foreach(var group in allowed.Where(t=>registered.Contains(t.Project)).GroupBy(t=>t.Project,ProjectFolders.Comparer)
            .OrderBy(g=>Path.GetFileName(g.Key),StringComparer.Ordinal))
        {
            var p=new Project(refs.For('p',group.Key),Label(Path.GetFileName(Path.TrimEndingDirectorySeparator(group.Key))));
            projects.Add(p);
            foreach(var t in group.OrderBy(t=>t.Name,StringComparer.Ordinal))
                topics.Add(new(refs.For('t',t.Id),Label(t.Name),p,t));
        }
        var byId=topics.ToDictionary(t=>t.Source.Id);
        var tasks=db.WorkingTaskActivity();
        foreach(var a in db.Windows().Where(a=>byId.ContainsKey(a.TopicId)))
        {
            if(!string.IsNullOrWhiteSpace(a.Role))roles[a.Id]=a.Role;
            var w=project(a,[],false,false,null,tasks.GetValueOrDefault(a.Id));
            members.Add(new(refs.For('m',a.Id,a.TopicId),Label(a.Name),byId[a.TopicId],a.Id,null,
                w.Agent.Online,State(w),!a.DedicatedReadOnly));
        }
        foreach(var peer in db.VoicePeers(byId.Keys.ToHashSet()))
            members.Add(new(refs.For('m',peer.Id,peer.Topic),Label(peer.Name),byId[peer.Topic],peer.Id,
                Label(peer.Node),peer.Online,peer.Online?peer.Activity??"idle":"offline",peer.CanSend));
    }

    internal string? Reference(string? topicId)=>topics.Find(t=>t.Source.Id==topicId)?.Ref;

    internal string Initial(string? topicId,string view)
    {
        var current=topics.Find(t=>t.Source.Id==topicId);
        var rows=projects.Take(3).Select(ProjectRow).ToList();
        while(true)
        {
            var json=Json(new {vw=view,vs=VoiceTools.Views,
                at=current==null?null:new {p=current.Project.Ref,pn=current.Project.Name,
                t=current.Ref,tn=current.Name},ct=new {pc=projects.Count,tc=topics.Count,
                mc=members.Count,w=members.Count(m=>m.State=="working")},i=rows,
                c=rows.Count<projects.Count?rows.Count.ToString():null,v=Version,ts=sampledAt});
            if(json.Length<=600 || rows.Count==0)return json;
            rows.RemoveAt(rows.Count-1);
        }
    }

    private static string Normalize(string text)=>string.Concat(text.Normalize(NormalizationForm.FormKC).Where(c=>!char.IsWhiteSpace(c)));
    internal static bool Same(string a,string b)=>string.Equals(Normalize(a),Normalize(b),StringComparison.OrdinalIgnoreCase);
    private static T[] Find<T>(IEnumerable<T> source,string? reference,string? name,
        Func<T,string> key,Func<T,string> label)
    {
        if(name==null)return source.Where(x=>reference==null || key(x)==reference).ToArray();
        var term=Normalize(name);
        if(term.Length==0)return [];
        var exact=source.Where(x=>Same(label(x),term)).ToArray();
        // A stale ref must neither narrow an ambiguous spoken name nor redirect a draft.
        var hits=exact.Length>0 || term.Length<2 ? exact :
            source.Where(x=>Normalize(label(x)).Contains(term,StringComparison.OrdinalIgnoreCase)).ToArray();
        return reference!=null && !hits.Any(x=>key(x)==reference)?[]:hits;
    }

    private static Topic[] Groups(IEnumerable<Topic> source,VoiceRequest q)=>
        Find(source,q.TopicRef,q.TopicName,t=>t.Ref,t=>t.Name);

    internal bool Unique(VoiceCard card,string topic,string recipient)
    {
        var matches=members.Where(m=>Same(m.Name,recipient)).ToArray();
        return !card.External && matches is [var m] && !m.External && m.CanSend && m.Id==card.RecipientId &&
            m.Topic.Source.Id==card.TopicId && m.Topic.Name==topic && m.Name==recipient && m.Name!="未命名" &&
            topics.Count(t=>Same(t.Name,topic))==1;
    }

    private static VoiceFailure Missing()=>new("unknown_target",[]);
    private static VoiceFailure Ambiguous(IEnumerable<object> options)
    {
        var result=new VoiceFailure("ambiguous_target",options.Take(5).ToArray());
        while(Json(result).Length>900) result=result with {Candidates=result.Candidates[..^1]};
        return result;
    }
    private object ProjectRow(Project p)=>new {p=p.Ref,n=p.Name,tc=topics.Count(t=>t.Project==p)};
    private static object Group(Topic t)=>new {t=t.Ref,n=t.Name,pn=t.Project.Name,p=t.Project.Ref};
    private static object Agent(Member m)=>new {m=m.Ref,n=m.Name,t=m.Topic.Ref,tn=m.Topic.Name,
        o=m.External?"ext":"own",nd=m.Node,on=m.Online,st=m.State,
        ac=m.CanSend?new[]{"prepare_message"}:[],tk=(string?)null};

    private object Page(IEnumerable<object> source,string? cursor,bool detail=false)=>Page(source,cursor,out _,detail);
    private object Page(IEnumerable<object> source,string? cursor,out Range page,bool detail=false)
    {
        page=0..0;
        var rows=source.ToArray();
        var offset=0;
        if(cursor!=null && (!int.TryParse(cursor,out offset)||offset<0||offset>=rows.Length))return Missing();
        var items=new List<object>();
        object Result()=>new {ok=true,i=items,ct=rows.Length,c=offset+items.Count<rows.Length?
            (offset+items.Count).ToString():null,ts=sampledAt,v=Version};
        foreach(var row in rows.Skip(offset).Take(detail?5:8))
        {
            items.Add(row);
            if(Json(Result()).Length>(detail?900:1200)){items.RemoveAt(items.Count-1);break;}
        }
        page=offset..(offset+items.Count);
        return Result();
    }

    internal object ChatItems(WorkbenchStore db,VoiceRequest q,bool local)
    {
        if(q.ItemRef!=null)
        {
            if(!refs.Items.TryGetValue(q.ItemRef,out var item))return Missing();
            var group=topics.Find(t=>t.Source.Id==item.TopicId);
            if(group==null)return Missing();
            if(!item.Supports(q.Action,local))return new VoiceFailure("unsupported_action",[]);
            if(!VoiceItem.Recent(db,item.TopicId).Contains(item))return new VoiceFailure("expired",[]);
            return (group,item);
        }
        var matches=Groups(topics,q);
        if(matches.Length>1)return Ambiguous(matches.Select(Group));
        if(matches.Length!=1 || (q.TopicRef!=null && q.TopicName!=null && !topics.Any(t=>t.Ref==q.TopicRef)))return Missing();
        var topic=matches[0];
        refs.NewLookup();
        var entries=VoiceItem.Recent(db,topic.Source.Id).ToArray();
        var rows=entries.Select(item=>{
            var id=refs.For(item.Link==null?'f':'l',item.Post,item.Key??item.Link!);
            return (id,item,row:item.Summary(id,local));
        }).ToArray();
        var page=Page(rows.Select(x=>x.row),q.Cursor,out var range);
        foreach(var (id,item,_) in rows[range])refs.Items[id]=item;
        return page;
    }

    internal object Resolve(WorkbenchStore db,string tool,VoiceRequest q)
    {
        // Names determine a new scope. Do not implicitly re-use a previous project or topic.
        // Bare parent refs may come from the page's at, not from the spoken request.
        // Only explicit parent names disambiguate a named child. Never discard a member ref.
        if(q.AgentName!=null || q.TopicName!=null || q.ProjectName!=null && q.AgentRef==null)
        {
            if(q.ProjectRef!=null && !projects.Any(p=>p.Ref==q.ProjectRef) ||
               q.TopicRef!=null && !topics.Any(t=>t.Ref==q.TopicRef))return Missing();
            q=q with {ProjectRef=null,TopicRef=null};
        }
        var ps=Find(projects,q.ProjectRef,q.ProjectName,p=>p.Ref,p=>p.Name);
        bool scoped=q.ProjectRef!=null||q.ProjectName!=null;
        if(scoped && ps.Length==0)return Missing();
        if(scoped && ps.Length>1)return Ambiguous(ps);
        bool group=q.TopicRef!=null||q.TopicName!=null;
        var ts=Groups(topics.Where(t=>ps.Contains(t.Project)),q);
        if(group && ts.Length==0)return Missing();
        if(group && ts.Length>1)return Ambiguous(ts.Select(Group));
        if(tool is "voice_switch_topic" or "voice_open_view")
        {
            if(!group && !scoped)return Missing();
            return ts.Length==1?ts[0]:Ambiguous(ts.Select(Group));
        }
        if(tool=="voice_map_overview")
        {
            if(!scoped && !group)return Page(ps.Select(ProjectRow),q.Cursor);
            var counts=members.ToLookup(m=>m.Topic);
            return Page(ts.Select(t=>new {t=t.Ref,n=t.Name,pn=t.Project.Name,p=t.Project.Ref,
                mc=counts[t].Count(),w=counts[t].Count(m=>m.State=="working"),
                sl=counts[t].Count(m=>m.State=="sleeping"),of=counts[t].Count(m=>m.State=="offline")}),q.Cursor);
        }
        if(tool=="voice_alerts")
        {
            var allowed=ts.ToDictionary(t=>t.Source.Id);
            return Page(db.VoiceAlerts(allowed.Keys.ToArray()).Select(a=>new {
                a=refs.For('a',a.Id),tn=allowed[a.Topic].Name,t=allowed[a.Topic].Ref,
                mn=Label(a.Sender),k=a.Kind,d=a.Kind=="approval"?"待审批":"异常停工"}),q.Cursor,true);
        }
        if(tool=="voice_map_agents")refs.NewLookup();
        var who=q.AgentName!=null||q.AgentRef!=null;
        var found=Named(members.Where(m=>ts.Contains(m.Topic)),q)
            .OrderBy(m=>m.Name,StringComparer.Ordinal).ToArray();
        if(who && found.Length==0)return Missing();
        if(who && found.Length>1)return Ambiguous(found.Select(m=>new {m=m.Ref,n=m.Name,tn=m.Topic.Name,t=m.Topic.Ref,
            pn=m.Topic.Project.Name,nd=m.Node}));
        if(q.AgentName!=null)
            foreach(var candidate in found.Where(m=>!Same(m.Name,q.AgentName)))refs.Manual.Add(candidate.Ref);
        if(tool=="voice_prepare_message")
        {
            if(!who || found.Length!=1)return Missing();
            var m=found[0];
            return m.CanSend?m:new VoiceFailure(m.External?"external_denied":"unsupported_action",[]);
        }
        if(found.Length==1 && found[0].CanSend && (q.State==null||found[0].State==q.State))
            refs.LastMember=(found[0].Topic.Source.Id,found[0].Id);
        return Page(found.Where(m=>q.State==null||m.State==q.State).Select(Agent),q.Cursor,who||q.State!=null);
    }
}
