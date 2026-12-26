using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Terminal;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal sealed class ChatTraceService(WorkbenchStartup startup,WorkbenchEvents events,Func<string,TerminalSession?> find)
{
    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : PlatformOptionText.Redact(text);

    internal static TraceSnapshot Snapshot(PlatformTranscriptEntry entry)
    {
        const int limit=64*1024;
        var tools=entry.Tools??[];
        string? answer=Clean(entry.Answer);
        bool truncated=answer!=null && Encoding.UTF8.GetByteCount(answer)>limit;
        if (truncated)
        {
            int bytes=0,chars=0;
            foreach (var rune in answer!.EnumerateRunes())
            {
                bytes+=rune.Utf8SequenceLength;
                if (bytes>limit) break;
                chars+=rune.Utf16SequenceLength;
            }
            answer=answer[..chars];
        }
        return new(Math.Max(0,entry.ThoughtMs),tools.GroupBy(t=>t.Category).ToDictionary(g=>g.Key,g=>g.Count()),
            tools.Count(t=>t.Status=="failed"),answer,truncated);
    }

    internal bool Apply(string window,TerminalSession terminal,PlatformTranscriptBatch batch)
    {
        var log=terminal.Transcript;
        lock(log)
        {
            if (batch.Revision<=log.Revision) return false;
            var changed=new HashSet<string>();
            if (batch.Origins is { } origins)
            {
                if (origins.Count>batch.Entries.Length || origins.Values.Any(o=>o?.Ids is not { Length:<=256 } ||
                    o.Ids.Any(id=>!Guid.TryParseExact(id,"N",out _)) || o.Ids.Distinct().Count()!=o.Ids.Length))
                    throw new WorkbenchError("终端收件关联无效");
                foreach (var entry in batch.Entries)
                {
                    if (entry.Kind!="turn" || entry.StartedAtUtc==null || !origins.TryGetValue(entry.Id,out var source)) continue;
                    entry.Origin=source;
                    if (source.Ids.Length==0 || source.Pending || source.AwaitingReceipt) continue;
                    var prior=log.Find(entry.Id);
                    if (prior?.Origin is {Pending:false,AwaitingReceipt:false} old &&
                        old.Private==source.Private && old.Ids.SequenceEqual(source.Ids) && prior.InProgress==entry.InProgress)
                    {
                        entry.ChatVisible=prior.ChatVisible;
                        continue;
                    }
                    using var db=new WorkbenchStore(startup.Root);
                    var snapshot=entry.InProgress || source.Private ? null : Snapshot(entry);
                    if (terminal.GrantHash is { } grant && db.SaveChatTrace(window,grant,terminal.Generation,entry.Id,source,snapshot) is { } binding)
                    {
                        entry.ChatVisible=binding.Visible;
                        changed.Add(binding.Topic);
                    }
                }
            }
            if (!log.Apply(batch)) return false;
            foreach (var topic in changed) events.TopicChanged(topic,snapshot:false);
            return true;
        }
    }

    private PlatformTranscriptEntry? Live(TraceRow row)
    {
        if (row.Hidden || find(row.Window) is not {Online:true,ControlName:not null} terminal ||
            terminal.Generation!=row.Generation) return null;
        var turn=terminal.Transcript.Find(row.Turn);
        return turn is {ChatVisible:true,Origin:{Private:false,Pending:false,AwaitingReceipt:false} origin} &&
            origin.Ids.Contains(row.Receipt) ? turn : null;
    }

    private static ChatTraceSummary Summary(TraceRow row,PlatformTranscriptEntry? turn,bool preview=true)
    {
        if (row.Hidden || turn==null && !row.Complete) return new(false,false,row.Shared,0,0,0,false);
        // 同一轮的多条回执共用展示标识，不暴露终端代次。
        string? key=row.Shared ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(FormattableString.Invariant($"{row.Window}:{row.Generation}:{row.Turn}"))).AsSpan(0,16)) : null;
        if (turn==null) return new(true,false,row.Shared,row.Snapshot.ThoughtMs,row.Snapshot.Counts.Values.Sum(),
            row.Snapshot.Failed,row.HasAnswer,TurnKey:key);
        var (line,kind)=preview?Latest(turn):(null,null);
        return new(true,true,row.Shared,Math.Max(0,turn.ThoughtMs),turn.Tools?.Length??0,
            turn.Tools?.Count(t=>t.Status=="failed")??0,!string.IsNullOrWhiteSpace(turn.Answer),
            turn.InProgress,turn.StartedAtUtc?.ToUniversalTime(),line,kind,turn.CompletedAtUtc?.ToUniversalTime(),key);
    }

    private static (string? Line,string? Kind) Latest(PlatformTranscriptEntry turn)
    {
        if (!turn.InProgress) return (null,null);
        if (turn.Tools?.LastOrDefault(t=>t.Status=="running") is { } tool)
            return (tool.Category switch {
                "read"=>"正在读取文件","write"=>"正在修改文件","command"=>"正在执行命令",
                "collab"=>"正在协作",_=>"正在调用工具"
            },"tool");
        bool thinking=turn.ThoughtAfterAnswer || string.IsNullOrWhiteSpace(turn.Answer);
        // Mask before splitting: multiline credentials must never be truncated into an unrecognizable fragment.
        var text=Clean(thinking?turn.Thought:turn.Answer);
        if (string.IsNullOrWhiteSpace(text)) return (null,null);
        var last=text.TrimEnd();
        var line=last[(last.LastIndexOfAny(['\n','\u2028','\u2029'])+1)..].Trim().Replace('\t',' ');
        if (line.Length>120) line=line[..(char.IsHighSurrogate(line[118])?118:119)]+"…";
        return (line,thinking?"thought":"answer");
    }

    internal void Enrich(WorkbenchStore db,string topic,ChatPost[] posts,bool preview)
    {
        var ids=posts.SelectMany(p=>p.Receipts).Select(r=>r.Id).Distinct().ToArray();
        if (ids.Length==0) return;
        var rows=db.ChatTraces(topic,ids).ToDictionary(t=>t.Receipt);
        foreach (var post in posts)
            for (int i=0;i<post.Receipts.Length;i++)
            {
                var r=post.Receipts[i];
                if (rows.TryGetValue(r.Id,out var row) && row.Post==post.Id && row.Window==r.Target)
                    post.Receipts[i]=r with {Trace=Summary(row,Live(row),preview)};
            }
    }

    internal ChatTraceDetail Detail(WorkbenchStore db,string topic,string post,string receipt)
    {
        var row=db.ChatTraces(topic,[receipt],detail:true).SingleOrDefault();
        if (row==null || row.Post!=post) throw new WorkbenchError("未找到本消息的终端记录",WorkbenchFailure.NotFound);
        var turn=Live(row);
        var summary=Summary(row,turn);
        if (!summary.Available) return new(summary,row.Hidden?"mixed_scope":"expired",null,[],null,false,[]);
        var data=turn==null?row.Snapshot:Snapshot(turn);
        var tools=turn?.Tools?.Select(t=>new ChatTraceTool(Clean(t.Name)??t.Category,t.Category,t.Status,t.ElapsedMs)).ToArray();
        return new(summary,null,Clean(turn?.Thought),tools??[],data.Answer,data.Truncated,data.Counts);
    }
}
