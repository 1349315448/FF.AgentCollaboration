using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private const string InboxColumns = """
        id,target,sender,text,files,document,return_hint,state,document_ref,
        (SELECT t.name FROM windows s JOIN topics t ON t.id=s.topic_id
         WHERE s.id=inbox.source AND s.topic_id<>inbox.topic_id),source,acknowledged,reply_to,final_reply,native_offer,reply_policy,
        retry_count,stalled_reason,delivery_batch
        """;

    private Func<SqliteDataReader, InboxItem> ReadInboxItem()
    {
        string directory = Handoffs;
        return row =>
        {
            string? reference = Optional(row, 8);
            bool managed = row.GetBoolean(5);
            string? path = managed ? DocumentPath(directory, reference ?? row.GetString(0)) : reference;
            return new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
                JsonSerializer.Deserialize<string[]>(row.GetString(4))!, path, Optional(row, 6), row.GetString(7))
            { ProjectDocument = !managed && reference != null, FromTopic = Optional(row, 9), Source = row.GetString(10), Acknowledged = row.GetBoolean(11), ReplyTo = Optional(row, 12), FinalReply = row.IsDBNull(13) ? null : row.GetBoolean(13), NativeOffer = Optional(row,14), ExplicitReplyPolicy = Optional(row,15),
                RetryCount=row.GetInt32(16),StalledReason=Optional(row,17),DeliveryBatch=Optional(row,18) };
        };
    }

    private AgentWindow Recipient(AgentWindow source, string targetAddress)
    {
        string address = targetAddress.Trim();
        address = address.TrimStart('@');
        AgentWindow target;
        if (Guid.TryParseExact(address,"N",out var windowId)) target = Window(windowId.ToString("N"));
        else
        {
            int slash=address.IndexOf('/');
            string topicId=source.TopicId;
            if (slash>=0)
            {
                topicId=Read("SELECT id FROM topics WHERE name=$p0 AND status='active' AND deleted_at IS NULL",
                    row=>row.GetString(0),address[..slash]).SingleOrDefault()
                    ?? throw new WorkbenchError("指定小组不存在或已归档",WorkbenchFailure.NotFound);
                address=address[(slash+1)..];
            }
            if (Read("SELECT 1 FROM windows WHERE topic_id=$p0 AND name=$p1 AND closed=1 LIMIT 1",
                _=>true,topicId,address).Count!=0)
                throw new WorkbenchError("该名称曾属于已释放的 Agent；请选择当前窗口的准确 ID",WorkbenchFailure.Conflict);
            target=Read($"SELECT {AgentColumns} FROM windows WHERE closed=0 AND name=$p0 AND topic_id=$p1",
                Agent,address,topicId).SingleOrDefault() ?? throw new WorkbenchError("指定小组中找不到收件 Agent",WorkbenchFailure.NotFound);
        }
        if (source.Id == target.Id) throw new WorkbenchError("请选择另一个 Agent");
        return target;
    }

    internal InboxItem Send(string grant, string targetAddress, string message, IReadOnlyList<string> files,
        string? returnHint, string? document, bool supersedePrevious, string? replyTo = null, bool finalReply = true, string? replyPolicy = null)
    {
        InboxItem? record = null;
        var createdDocuments = new List<string>();
        try
        {
            Atomic(() =>
            {
                var source = Caller(grant);
                var target = Recipient(source, targetAddress);
                RequireGroupRoute(source,target);
                string? parent = null;
                if (replyTo != null)
                {
                    var task = ReceivedTaskFor(source.Id,replyTo);
                    if (task.Source!=target.Id) throw new WorkbenchError("回信目标应为原发件窗口",WorkbenchFailure.Forbidden);
                    RecordTaskReply(task, finalReply);
                    parent = task.Id;
                }
                record = EnqueueLocal(ChatOrigin.From(source), target, message, files, returnHint, document, supersedePrevious, parent, finalReply, createdDocuments, replyPolicy: replyPolicy);
            });
            return record!;
        }
        catch
        {
            foreach (string path in createdDocuments) File.Delete(path);
            throw;
        }
    }

    internal void RequireBroadcastLeader(AgentWindow source)
    {
        var topic = Topic(source.TopicId);
        if (topic.LeaderWindowId != source.Id || topic.Status != "active" || DedicatedReader(source.Id))
            throw new WorkbenchError("只有进行中话题的组长可以 @全部", WorkbenchFailure.Forbidden);
    }

    private InboxItem EnqueueLocal(ChatOrigin source, AgentWindow target, string message, IReadOnlyList<string> files,
        string? returnHint, string? document, bool supersedePrevious, string? parent, bool finalReply, List<string> createdDocuments,
        IReadOnlyList<string>? uploaded = null, string? messageId = null, string? replyPolicy = null)
    {
        string? reference = document == null ? null : ProjectMarkdown(source.Project, Topic(source.Topic).Folder, document);
        string[] attachments = files.Select(file => ProjectFolders.Attachment(source.Project,file)).Concat(uploaded ?? []).ToArray();
        string id = messageId ?? Guid.NewGuid().ToString("N");
        string summary = message;
        bool longMessage = reference == null && Encoding.UTF8.GetByteCount(message) > 2048;
        string? managedReference = null;
        if (longMessage)
        {
            string folder = Topic(target.TopicId).Folder!;
            bool global = CustomPaths || Read("SELECT value FROM settings WHERE key='standalone_handoffs'", r => r.GetString(0)).SingleOrDefault() == "1";
            string path = DocumentPath(global ? Handoffs : Path.Combine(folder, "handoffs"), id);
            managedReference = global ? id : path;
            TopicArchive.CheckPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            {
                createdDocuments.Add(path);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.Write(message);
            }
            summary = string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            summary = summary.Length > 220 ? summary[..220] + "…" : summary;
        }
        if (supersedePrevious && parent == null) Supersede(source.Id, target.Id);
        Exec("""
            INSERT INTO inbox(id,source,target,sender,text,files,document,return_hint,state,document_ref,topic_id,created_at,wake_requested,work_state,reply_to,final_reply,reply_policy)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,'pending',$p8,$p9,CURRENT_TIMESTAMP,$p10,$p11,$p12,$p13,$p14)
            """, id, source.Id, target.Id, source.Name, summary, JsonSerializer.Serialize(attachments), longMessage, returnHint,
            managedReference ?? reference, target.TopicId, source.Id != InboxItem.PaneUser && target.AutoReceive && Topic(target.TopicId).Status == "active", parent == null ? "queued" : null, parent, parent == null ? null : (bool?)finalReply, replyPolicy);
        return new(id, target.Id, source.Name, summary, attachments, longMessage ? createdDocuments[^1] : reference, returnHint, "pending")
        { ProjectDocument = reference != null, Source = source.Id, QueueHint = QueueHint(target), ReplyTo = parent, FinalReply = parent == null ? null : finalReply, ExplicitReplyPolicy = replyPolicy };
    }

    private static string DocumentPath(string directory, string reference) =>
        Path.IsPathFullyQualified(reference) ? reference : Path.Combine(directory, reference + ".md");

    private static string ProjectMarkdown(string project, string? archive, string path)
    {
        string file = Path.GetFullPath(path, project);
        if (archive != null)
        {
            string archived = Path.GetFullPath(path, archive);
            if (Path.IsPathFullyQualified(path) || !File.Exists(file))
            {
                string relative = Path.GetRelativePath(archive, archived);
                if (!Path.IsPathRooted(relative) && relative.Split(Path.DirectorySeparatorChar)[0] != "..")
                {
                    TopicArchive.CheckPath(archive);
                    project = archive;
                    file = archived;
                }
            }
        }
        file = ProjectFolders.Attachment(project, file);
        if (!Path.GetExtension(file).Equals(".md", StringComparison.OrdinalIgnoreCase)
            || Path.GetRelativePath(project, file).Contains(':') || File.GetAttributes(project).HasFlag(FileAttributes.ReparsePoint))
            throw new WorkbenchError("交接文档必须是发件项目或所属话题目录内的 Markdown 文件");
        return file;
    }

    // [T05] 重发只产生新的待投递记录。权限、目标及原始内容在同一事务中确定。
    internal InboxItem Resend(string grant, string originalId, string? target, bool supersedePrevious)
        => ResendFrom(()=>Caller(grant),originalId,target,supersedePrevious);

    internal InboxItem ResendLocal(string originalId) =>
        ResendFrom(()=>Window(Preview(originalId).Source ?? ""), originalId, null, false);

    private InboxItem ResendFrom(Func<AgentWindow> sender, string originalId, string? target, bool supersedePrevious)
    {
        InboxItem? record = null;
        Atomic(() =>
        {
            var source = sender();
            var original = Read($"SELECT {InboxColumns} FROM inbox WHERE id=$p0 AND source=$p1",
                ReadInboxItem(), originalId, source.Id).SingleOrDefault() ?? throw new WorkbenchError("只能重发自己发出的消息", WorkbenchFailure.Forbidden);
            var recipient = target == null ? Window(original.Target) : Recipient(source, target);
            RequireGroupRoute(source,recipient);
            if (original.ProjectDocument) ProjectMarkdown(source.Project, Topic(source.TopicId).Folder, original.Document!);
            if (supersedePrevious && original.ReplyTo == null) Supersede(source.Id, recipient.Id);
            string id = Guid.NewGuid().ToString("N");
            Exec("""
                INSERT INTO inbox(id,source,target,sender,text,files,document,return_hint,state,document_ref,topic_id,created_at,wake_requested,work_state,reply_to,final_reply,reply_policy)
                SELECT $p1,source,$p2,sender,text,files,document,return_hint,'pending',
                       CASE WHEN document=1 THEN coalesce(document_ref,id) ELSE document_ref END,$p3,CURRENT_TIMESTAMP,$p4,
                       CASE WHEN work_state IS NOT NULL THEN 'queued' END,reply_to,final_reply,reply_policy
                FROM inbox WHERE id=$p0
                """, originalId, id, recipient.Id, recipient.TopicId, recipient.AutoReceive && Topic(recipient.TopicId).Status == "active");
            record = original with { Id = id, Target = recipient.Id, State = "pending", Acknowledged = false, QueueHint = QueueHint(recipient) };
        });
        return record!;
    }

    private const string Revocable = "acknowledged=0 AND state IN ('pending','delivery_uncertain')";

    private void Supersede(string source, string target) =>
        Exec($"""
            UPDATE inbox SET acknowledged=1,wake_requested=0,
                state=CASE WHEN stalled_reason IS NOT NULL THEN 'cancelled' ELSE state END
            WHERE source=$p0 AND target=$p1 AND {Revocable}
            """, source, target);

    internal string Cancel(string grant, string? id, string? target)
    {
        string? cancelled = null;
        Atomic(() =>
        {
            var source = Caller(grant);
            if (id is { Length: 8 } && id.All(char.IsAsciiHexDigit))
            {
                var matches = Read($"""
                    SELECT id FROM inbox WHERE source=$p0 AND id GLOB $p1 AND {Revocable}
                    UNION ALL
                    SELECT id FROM fed_outbox WHERE window_id=$p0 AND id GLOB $p1 AND state='pending' AND started=0
                    LIMIT 2
                    """,row=>row.GetString(0),source.Id,id.ToLowerInvariant()+"*");
                if (matches.Count>1) throw new WorkbenchError("短编号重复，请使用完整消息编号",WorkbenchFailure.Conflict);
                id=matches.SingleOrDefault();
            }
            else if (id!=null) id=WorkbenchInput.Id(id);
            cancelled=CancelPeer(grant,id,target);
            if (cancelled!=null) return;
            if (target != null)
            {
                var recipient = Recipient(source, target);
                id = Read($"SELECT id FROM inbox WHERE source=$p0 AND target=$p1 AND {Revocable} ORDER BY rowid DESC LIMIT 1",
                    row => row.GetString(0), source.Id, recipient.Id).SingleOrDefault();
            }
            if (id == null || Exec($"UPDATE inbox SET state='cancelled',acknowledged=1,wake_requested=0 WHERE source=$p0 AND id=$p1 AND {Revocable}", source.Id, id) != 1)
                throw new WorkbenchError("没有可撤回的本人待收或待核对消息", WorkbenchFailure.Conflict);
            cancelled = id;
        });
        return cancelled!;
    }

    internal string ReadDocument(string grant, string pathOrId)
    {
        var caller = Caller(grant);
        bool byPath = Path.IsPathFullyQualified(pathOrId);
        string? path = byPath ? Path.GetFullPath(pathOrId) : null;
        bool shortId = !byPath && pathOrId.Length == 8 && pathOrId.All(char.IsAsciiHexDigit);
        string? idPattern = byPath ? null : shortId ? pathOrId.ToLowerInvariant() + "*" : WorkbenchInput.Id(pathOrId);
        string? managedId = null;
        if (path != null)
        {
            string stem = Path.GetFileNameWithoutExtension(path);
            if (Guid.TryParseExact(stem, "N", out _) && Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase) &&
                (ProjectFolders.Same(path, DocumentPath(Handoffs, stem)) || ProjectFolders.Same(path, DocumentPath(LegacyHandoffs, stem)) ||
                 Read("SELECT 1 FROM settings WHERE key LIKE 'handoffs.previous.%' AND value=$p0 COLLATE NOCASE",
                     r => r.GetInt32(0), Path.GetDirectoryName(path)).Count != 0))
                managedId = stem;
        }
        var matches = Read("""
            SELECT i.document,coalesce(i.document_ref,i.id),w.project,t.folder,i.document_ref IS NOT NULL FROM inbox i
            LEFT JOIN windows w ON w.id=i.source LEFT JOIN topics t ON t.id=w.topic_id
            WHERE (i.source=$p0 OR i.target=$p0)
              AND (i.id GLOB $p1 OR i.document_ref=$p2 COLLATE NOCASE
                   OR (i.document=1 AND coalesce(i.document_ref,i.id)=$p3 COLLATE NOCASE))
            LIMIT 2
            """, row => new { Managed = row.GetBoolean(0), Reference = row.GetString(1), Project = Optional(row, 2), Folder = Optional(row, 3), HasReference = row.GetBoolean(4) },
            caller.Id, idPattern, path, managedId);
        if (shortId && matches.Count > 1) throw new WorkbenchError("短编号对应多条收发消息，请使用 HANDOFF_DOC 路径或完整消息编号", WorkbenchFailure.Conflict);
        var entry = matches.FirstOrDefault() ?? throw new WorkbenchError("不能读取该交接文档", WorkbenchFailure.Forbidden);
        if (!entry.Managed && !entry.HasReference) throw new WorkbenchError("这条消息没有交接文档，请直接查看终端中的 MSG 正文");
        // 项目文档可能在发出后被替换，读取时重新检查文件和目录。
        if (!entry.Managed)
            return File.ReadAllText(ProjectMarkdown(entry.Project ?? throw new WorkbenchError("找不到文档来源项目", WorkbenchFailure.NotFound), entry.Folder, entry.Reference));
        string managedPath = DocumentPath(Handoffs, entry.Reference);
        TopicArchive.CheckPath(managedPath);
        return File.ReadAllText(managedPath);
    }

    internal object? LatestDelivery(string target) => Read("""
        SELECT id,state,native_offer,acknowledged,retry_count,stalled_reason,delivered_by FROM inbox WHERE target=$p0 ORDER BY rowid DESC LIMIT 1
    """,row=>(object)new {id=row.GetString(0),state=row.GetString(1),channel=Optional(row,2),ignored=row.GetBoolean(3)&&row.GetString(1)!="cancelled",
        retryCount=row.GetInt32(4),stalledReason=Optional(row,5),deliveredBy=Optional(row,6)},target).SingleOrDefault();

    internal List<InboxItem> Inbox(string target) => Read($"""
        SELECT {InboxColumns} FROM inbox
        WHERE target=$p0 AND state IN ('pending','writing','delivery_uncertain') AND acknowledged=0 ORDER BY rowid
        """, ReadInboxItem(), target);
    // 忽略保留原投递状态和文档，同时阻止尚未认领的消息写入终端。
    internal void Acknowledge(string target, string id)
    {
        if (Exec("UPDATE inbox SET acknowledged=1 WHERE target=$p0 AND id=$p1 AND state IN ('pending','delivery_uncertain')", target, id) == 0)
            throw new WorkbenchError("这条消息当前无法忽略", WorkbenchFailure.Conflict);
    }

    internal int AcknowledgeAll(string target) =>
        Exec("UPDATE inbox SET acknowledged=1 WHERE target=$p0 AND acknowledged=0 AND state IN ('pending','delivery_uncertain')", target);

    internal InboxItem Preview(string id) => Read($"SELECT {InboxColumns} FROM inbox WHERE id=$p0",
        ReadInboxItem(), id).SingleOrDefault() ?? throw new WorkbenchError("消息不存在", WorkbenchFailure.NotFound);

    // 后台话题的消息可能在相邻两次快照之间送达。动画仅需要最近的收发端和状态。
    internal List<HandoffRoute> RecentHandoffs() => Read("""
        SELECT i.id,i.source,i.target,i.state,i.acknowledged,coalesce(p.topic,w.topic_id),i.topic_id,p.id
        FROM (SELECT * FROM inbox ORDER BY rowid DESC LIMIT 30) i
        LEFT JOIN windows w ON w.id=i.source
        LEFT JOIN chat_delivery d ON d.id=i.id AND d.remote=0 LEFT JOIN chat_post p ON p.id=d.post
        UNION ALL
        SELECT p.id,p.source,$p0,'delivered',0,p.topic,original.topic,p.id
        FROM (SELECT id,source,topic,reply_to FROM chat_post ORDER BY rowid DESC LIMIT 30) p
        JOIN chat_post original ON original.id=p.reply_to WHERE p.topic<>original.topic
        """, row => new HandoffRoute(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
            row.GetBoolean(4),Optional(row,5),Optional(row,6),Optional(row,7)),InboxItem.ChatUser);

    // 当前话题的收件及各发件窗口各取指定条数，合并后按插入顺序展示。
    internal List<TimelineEntry> Timeline(string topic, int recent) => Read("""
        WITH recent(seq) AS (
            SELECT seq FROM (SELECT rowid AS seq FROM inbox WHERE topic_id=$p0 ORDER BY rowid DESC LIMIT $p1)
            UNION
            SELECT i.rowid FROM windows w JOIN inbox i ON i.rowid IN
                (SELECT rowid FROM inbox WHERE source=w.id ORDER BY rowid DESC LIMIT $p1) WHERE w.topic_id=$p0
        )
        SELECT i.id,i.source,i.target,CASE WHEN s.topic_id<>$p0 THEN st.name||'/'||i.sender ELSE i.sender END,
               CASE WHEN i.topic_id<>$p0 THEN tt.name||'/'||t.name ELSE t.name END,substr(i.text,1,96),i.state,strftime('%Y-%m-%dT%H:%M:%SZ',i.created_at),i.acknowledged,
               i.document=1 OR i.document_ref IS NOT NULL,
               CASE WHEN i.acknowledged=0 THEN
                   CASE WHEN i.state='delivered' AND i.work_state='queued' THEN 'received' ELSE i.work_state END
               END
        FROM recent r JOIN inbox i ON i.rowid=r.seq JOIN windows t ON t.id=i.target JOIN topics tt ON tt.id=i.topic_id
        LEFT JOIN windows s ON s.id=i.source LEFT JOIN topics st ON st.id=s.topic_id ORDER BY r.seq DESC LIMIT $p1
        """, row => new TimelineEntry(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
            row.GetString(4), row.GetString(5), row.GetString(6), Optional(row, 7), row.GetBoolean(8), row.GetBoolean(9),Optional(row,10)), topic, recent);

    internal InboxItem Pending(string target, string id) => Read($"""
        SELECT {InboxColumns} FROM inbox WHERE id=$p0 AND target=$p1 AND state='pending' AND acknowledged=0
        """, ReadInboxItem(), id, target).SingleOrDefault() ?? throw new WorkbenchError("这条消息已处理或不存在", WorkbenchFailure.Conflict);
    internal List<string> WakeTargets() => Read("""
        SELECT DISTINCT i.target FROM inbox i JOIN windows w ON w.id=i.target JOIN topics t ON t.id=w.topic_id
        WHERE i.wake_requested=1 AND i.state='pending' AND i.acknowledged=0
          AND w.closed=0 AND w.online=0 AND w.auto_receive=1 AND t.status='active'
        """, row => row.GetString(0));

    internal bool TakeWake(string target) => Exec("""
        UPDATE inbox SET wake_requested=0 WHERE target=$p0 AND wake_requested=1 AND state='pending' AND acknowledged=0
          AND EXISTS (SELECT 1 FROM windows w JOIN topics t ON t.id=w.topic_id WHERE w.id=$p0 AND w.closed=0
                      AND w.online=0 AND w.auto_receive=1 AND t.status='active')
        """, target) > 0;

    internal void ClearWake(string target) => Exec("UPDATE inbox SET wake_requested=0 WHERE target=$p0 AND wake_requested=1", target);

    internal List<InboxItem> Automatic(string? target=null) => Read($"""
        SELECT {InboxColumns} FROM inbox WHERE rowid IN (
            SELECT seq FROM (
            SELECT i.rowid AS seq,row_number() OVER (PARTITION BY i.target
                ORDER BY CASE WHEN i.native_offer='priority' THEN 0 WHEN i.source=$p0 THEN 1 ELSE 2 END,i.rowid) AS position
            FROM inbox AS i JOIN windows AS w ON w.id=i.target JOIN topics t ON t.id=i.topic_id AND t.status='active'
            WHERE i.state='pending' AND i.acknowledged=0 AND i.stalled_reason IS NULL AND w.closed=0 AND w.online=1
            AND ($p1 IS NULL OR i.target=$p1)
            AND (w.auto_receive=1 OR i.source=$p0 OR i.native_offer='manual' OR EXISTS(SELECT 1 FROM session_continuation j WHERE j.id=i.id AND j.stage='handoff'))
            AND NOT EXISTS(SELECT 1 FROM session_continuation j WHERE j.window_id=w.id AND j.id!=i.id
                AND (j.stage='starting' OR j.stage='handoff' AND NOT EXISTS(
                    SELECT 1 FROM inbox handoff WHERE handoff.id=j.id AND handoff.state='delivered')))
            ) WHERE position=1
        ) ORDER BY rowid
        """, ReadInboxItem(), InboxItem.PaneUser,target);
    // 授权领取与送达分开。发给 CLI 的通知只包含编号，已撤回、停用或跨窗的消息始终不可领取。
    internal bool OfferNativeMessage(InboxItem item, string mode) => Exec("""
        UPDATE inbox SET native_offer=$p2,native_offered_at=unixepoch() WHERE id=$p0 AND target=$p1 AND state='pending' AND acknowledged=0
        AND native_offer IS NOT $p2 AND native_offer IS NOT 'priority' AND (native_offer IS NOT 'manual' OR $p2='manual')
        AND EXISTS(SELECT 1 FROM windows w JOIN topics t ON t.id=w.topic_id WHERE w.id=inbox.target
            AND w.online=1 AND w.closed=0 AND ($p2='manual' OR (w.auto_receive=1 AND t.status='active' AND w.receive_mode=$p2)))
        """,item.Id,item.Target,mode)>0;

    private string? NativeOffer(string window, string? messageId, bool includePtyPointer = false, bool activePull = false)
    {
        string? active=DedicatedReader(window) ? CurrentPeerRequest(window) : null;
        return Read($"""
        SELECT i.id FROM inbox i JOIN windows w ON w.id=i.target JOIN topics t ON w.topic_id=t.id
        WHERE i.target=$p0 AND ($p1 IS NULL OR i.id=$p1) AND i.acknowledged=0 AND w.online=1 AND w.closed=0
        AND ($p4=0 OR i.source<>'{InboxItem.InterruptRetrySource}' OR
             coalesce(w.active_terminal_mode,'native')<>'platform' AND w.engine<>'dsh'
             AND (i.native_offer='pty-pointer' OR i.native_offer=w.receive_mode))
        AND (i.stalled_reason IS NULL OR $p4=1 AND i.native_offer='pty-pointer')
        AND (($p2=1 AND i.native_offer='pty-pointer' AND i.state IN ('writing','delivery_uncertain') AND ($p3 IS NULL OR i.id=$p3))
            OR ($p3 IS NULL AND i.state='pending' AND (i.native_offer IN ('manual','deferred','priority','batch-manual') OR
                ((i.native_offer=w.receive_mode OR i.native_offer='deferred-automatic' OR $p4=1 AND i.native_offer IS NULL)
                 AND w.auto_receive=1 AND t.status='active'))))
        ORDER BY CASE WHEN i.native_offer='priority' THEN 0 WHEN i.source=$p5 THEN 1 ELSE 2 END,i.rowid LIMIT 1
        """,row=>row.GetString(0),window,messageId,includePtyPointer,active,activePull,InboxItem.PaneUser).SingleOrDefault();
    }

    internal string? NextNativeOffer(string grant) => NativeOffer(Caller(grant).Id,null);

    internal InboxDelivery? TakeNativeMessage(string grant, string? messageId, bool fromChannel, bool activePull = false, bool batch=false)
    {
        InboxDelivery? delivery = null;
        Atomic(() =>
        {
            var window = Caller(grant);
            if (messageId != null)
            {
                string reference = messageId.Length == 8 && messageId.All(Uri.IsHexDigit)
                    ? messageId.ToLowerInvariant() + "*" : WorkbenchInput.Id(messageId);
                var matches = Read("""
                    SELECT id FROM inbox WHERE target=$p0 AND id GLOB $p1 AND acknowledged=0
                    AND (state='pending' OR native_offer='pty-pointer' AND state IN ('writing','delivery_uncertain'))
                    LIMIT 2
                    """,r=>r.GetString(0),window.Id,reference);
                if (matches.Count > 1) throw new WorkbenchError("短编号重复，请使用完整消息编号",WorkbenchFailure.Conflict);
                messageId=matches.SingleOrDefault();
                if (messageId==null) return;
            }
            while (NativeOffer(window.Id,messageId,includePtyPointer:true,activePull) is string id)
            {
                var offered=Preview(id);
                bool pointer=offered.NativeOffer=="pty-pointer";
                if (pointer && CancelUnavailableInterruptRetry(offered)) continue;
                if (pointer && offered.Source=="peer-mailbox" && !GroupTerminalAllowed(offered))
                {
                    Exec("UPDATE inbox SET acknowledged=1 WHERE id=$p0",id);
                    continue;
                }
                var combined=TakeOfferedBatch(window,offered,batch && (activePull || window.AutoBatch));
                if (combined.Items.Count==0) return;
                if (combined.IsBatch || offered.DeliveryBatch!=null)
                {
                    foreach(var item in combined.Items) SaveBatchClaim(item,combined.Id,pointer:false);
                    if (fromChannel && !pointer) Exec("UPDATE windows SET channel_confirmed=1 WHERE id=$p0",window.Id);
                    delivery=combined;
                    return;
                }
                if (!pointer && !ClaimPending(offered)) return;
                Exec("UPDATE inbox SET state='writing',native_offer='claimed',native_offered_at=unixepoch(),stalled_reason=NULL WHERE id=$p0",id);
                if (fromChannel && !pointer) Exec("UPDATE windows SET channel_confirmed=1 WHERE id=$p0",window.Id);
                delivery=new([offered]);
                return;
            }
        });
        return delivery;
    }

    // CodeBuddy 改走兼容投递，升级前留下的频道 offer 仍可认领。
    internal bool AwaitingCompatibility(string id) => Read("""
        SELECT 1 FROM inbox i JOIN windows w ON w.id=i.target WHERE i.id=$p0 AND i.state='pending'
        AND i.acknowledged=0 AND w.engine<>'dsh' AND COALESCE(w.active_terminal_mode,'native')<>'platform'
        AND (w.engine='codebuddy' OR (w.channel_confirmed=0 AND i.native_offered_at<=unixepoch()-15))
        """, r=>r.GetInt32(0),id).Count != 0;

    internal bool ClaimMessage(string id, bool automatic, bool immediate = false, bool pointer = false)
    {
        bool claimed = false;
        Atomic(() =>
        {
            var pending = Read($"""
                SELECT {InboxColumns} FROM inbox WHERE id=$p0 AND state='pending' AND acknowledged=0 AND stalled_reason IS NULL
                AND EXISTS(SELECT 1 FROM windows w JOIN topics t ON t.id=w.topic_id
                    WHERE w.id=inbox.target AND w.online=1 AND w.closed=0
                    AND ($p1=0 OR (w.auto_receive=1 AND t.status='active' AND ($p2=0 OR w.receive_mode='immediate'))))
                """,ReadInboxItem(),id,automatic,immediate).SingleOrDefault();
            if (pending != null && (pending.NativeOffer is null or "batch-manual" || !automatic && pending.NativeOffer=="manual" || AwaitingCompatibility(id)))
            {
                claimed = ClaimPending(pending);
                if (claimed) Exec("UPDATE inbox SET delivery_batch=NULL,native_offer=CASE WHEN $p1 THEN 'pty-pointer' ELSE native_offer END WHERE id=$p0",id,pointer);
            }
        });
        return claimed;
    }

    private bool ContinuationBlocks(InboxItem item) =>
        Read("""
            SELECT 1 FROM session_continuation WHERE window_id=$p0 AND
                (stage='starting' OR stage='handoff' AND id!=$p1 AND NOT EXISTS(
                    SELECT 1 FROM inbox handoff WHERE handoff.id=session_continuation.id AND handoff.state='delivered'))
            """,_=>true,item.Target,item.Id).Any();

    private bool ClaimPending(InboxItem item)
    {
        if (ContinuationBlocks(item)) return false;
        if (CancelUnavailableInterruptRetry(item)) return false;
        if (item.Source=="peer-mailbox" && !GroupTerminalAllowed(item))
        {
            Exec("UPDATE inbox SET acknowledged=1,wake_requested=0 WHERE id=$p0 AND state='pending'",item.Id);
            return false;
        }
        bool reader = item.Source == "peer-mailbox" && DedicatedReader(item.Target);
        if (reader && CurrentPeerRequest(item.Target) != null) return false;
        Exec("UPDATE inbox SET state='writing',wake_requested=0,last_attempt_at=unixepoch() WHERE id=$p0",item.Id);
        if (reader) Exec("UPDATE fed_incoming SET active=1 WHERE local=$p0",item.Id);
        return true;
    }

    internal int ReconcileNativeClaims() => Exec("""
        UPDATE inbox SET state='delivery_uncertain' WHERE native_offer='claimed' AND state='writing'
          AND native_offered_at<=unixepoch()-30
        """);

    internal InboxItem WithdrawPaneMessage(string window,string id,bool edit)
    {
        InboxItem? item=null;
        Atomic(() =>
        {
            if (Exec("""
                UPDATE inbox SET state='cancelled',acknowledged=1,wake_requested=0 WHERE id=$p0 AND target=$p1
                AND acknowledged=0 AND (state='pending' OR state='delivery_uncertain' AND stalled_reason IS NOT NULL)
                AND ($p2=0 OR source=$p3 AND state='pending')
                """,id,window,edit,InboxItem.PaneUser)!=1)
                throw new WorkbenchError("消息已领取、已撤回或不属于当前窗格",WorkbenchFailure.Conflict);
            item=Preview(id);
        });
        return item!;
    }

    internal void PrioritizeNativeMessage(string grant,string id,bool automatic=false) => Atomic(() =>
    {
        var window=Caller(grant);
        if (!window.PlatformInbox || automatic && (!window.SupportsImmediateReceive || window.ReceiveMode!="immediate") || Exec("""
            UPDATE inbox SET native_offer='priority',native_offered_at=unixepoch()
            WHERE id=$p0 AND target=$p1 AND state='pending' AND acknowledged=0 AND stalled_reason IS NULL
              AND ($p2=0 OR $p3=1 OR source=$p4)
            """,id,window.Id,automatic,window.AutoReceive,InboxItem.PaneUser)!=1)
            throw new WorkbenchError("消息已领取、已撤回或不属于当前窗格",WorkbenchFailure.Conflict);
        Exec("UPDATE inbox SET native_offer='manual' WHERE target=$p0 AND id<>$p1 AND native_offer='priority'",window.Id,id);
    });

    internal void ReturnSteerClaim(string grant,string id,bool manuallyOffered)
    {
        var window=Caller(grant);
        Exec($"""
            UPDATE inbox SET state='pending',native_offer=$p2,native_offered_at=unixepoch()
            WHERE {DeliveryCohort} AND target=$p1 AND state='writing' AND native_offer='claimed'
            """,id,window.Id,manuallyOffered?"deferred":"deferred-automatic");
    }

    internal void UpdateDshClaim(string grant,string id,bool failed) => Atomic(() =>
    {
        var caller=Caller(grant);
        if (!caller.PlatformInbox) throw new WorkbenchError("此窗口未启用平台终端收件",WorkbenchFailure.Forbidden);
        if (failed)
            Exec($"""
                UPDATE inbox SET state='delivery_uncertain' WHERE {DeliveryCohort} AND target=$p1
                  AND native_offer='claimed' AND state='writing'
                """,id,caller.Id);
        else
            Exec($"""
                UPDATE inbox SET native_offered_at=unixepoch() WHERE {DeliveryCohort} AND target=$p1
                  AND native_offer='claimed' AND state='writing'
                """,id,caller.Id);
    });

    private const string InboxTargetRun = "(SELECT grant_hash||':'||coalesce(session,'') FROM windows WHERE id=inbox.target)";

    internal void FinishNativeMessage(string id, bool written) => Exec($"""
        UPDATE inbox SET state=$p1,stalled_reason=CASE WHEN $p1='delivered' THEN NULL ELSE stalled_reason END,
            delivered_run=CASE WHEN $p1='delivered' THEN {InboxTargetRun} ELSE delivered_run END,
            delivered_by=CASE WHEN $p1='delivered' AND delivery_batch IS NOT NULL THEN 'batch' ELSE delivered_by END
        WHERE {DeliveryCohort} AND native_offer='claimed' AND state IN ('writing','delivery_uncertain')
        """,id,written ? "delivered" : "delivery_uncertain");
    internal void ConfirmNativeRead(string grant,string id,bool steered=false) => Atomic(() =>
    {
        var caller=Caller(grant);
        if (Exec($"""
            UPDATE inbox SET state='delivered',
                delivered_run=CASE WHEN state='delivered' THEN delivered_run ELSE {InboxTargetRun} END,
                delivered_by=CASE
                WHEN delivery_batch IS NOT NULL THEN CASE WHEN $p2=1 THEN 'batch-steer' ELSE 'batch' END
                WHEN $p2=1 THEN 'steer' ELSE delivered_by END,stalled_reason=NULL
            WHERE {DeliveryCohort} AND target=$p1 AND native_offer='claimed'
            AND state IN ('writing','delivery_uncertain','delivered')
            """,id,caller.Id,steered)==0) throw new WorkbenchError("没有本窗口已领取的消息",WorkbenchFailure.Conflict);
    });
    internal void FinishMessage(string id, string state) =>
        Exec($"""
            UPDATE inbox SET state=$p1,delivered_run=CASE WHEN $p1='delivered' THEN {InboxTargetRun} ELSE delivered_run END
            WHERE id=$p0 AND state='writing'
            """, id, state);

    internal void MarkPointerSent(string id) =>
        Exec($"UPDATE inbox SET state='delivery_uncertain' WHERE {DeliveryCohort} AND state='writing' AND native_offer='pty-pointer'",id);

    internal void MarkNativeQueued(string id) =>
        Exec("UPDATE inbox SET state='delivery_uncertain',native_offer='cli-queued' WHERE id=$p0 AND state='writing'", id);

    internal bool ConfirmLateReceipt(string id) =>
        Exec($"""
            UPDATE inbox SET state='delivered',delivered_run={InboxTargetRun},stalled_reason=NULL
            WHERE id=$p0 AND state='delivery_uncertain' AND acknowledged=0 AND native_offer IS NOT 'pty-pointer' AND native_offer IS NOT 'claimed'
            """, id) == 1;

    internal bool NeedsDeliveryReview(string id) =>
        Read("SELECT 1 FROM inbox WHERE id=$p0 AND state='delivery_uncertain' AND acknowledged=0", _=>true,id).Any();
}
