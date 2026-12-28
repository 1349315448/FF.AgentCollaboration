using System.Text.Json;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class HandoffRepository(StoreSession db)
{
    internal AgentWindow Recipient(AgentWindow source, string targetAddress)
    {
        string address = targetAddress.Trim();
        address = address.TrimStart('@');
        AgentWindow target;
        if (Guid.TryParseExact(address,"N",out var windowId)) target = new WindowRepository(db).Window(windowId.ToString("N"));
        else
        {
            int slash=address.IndexOf('/');
            string topicId=source.TopicId;
            if (slash>=0)
            {
                topicId=db.Read("SELECT id FROM topics WHERE name=$p0 AND status='active' AND deleted_at IS NULL",
                    row=>row.GetString(0),address[..slash]).SingleOrDefault()
                    ?? throw new WorkbenchError("指定小组不存在或已归档",WorkbenchFailure.NotFound);
                address=address[(slash+1)..];
            }
            if (db.Read("SELECT 1 FROM windows WHERE topic_id=$p0 AND name=$p1 AND closed=1 LIMIT 1",
                _=>true,topicId,address).Count!=0)
                throw new WorkbenchError("该名称曾属于已释放的 Agent；请选择当前窗口的准确 ID",WorkbenchFailure.Conflict);
            target=db.Read($"SELECT {WindowRepository.AgentColumns} FROM windows WHERE closed=0 AND name=$p0 AND topic_id=$p1",
                WindowRepository.Agent,address,topicId).SingleOrDefault() ?? throw new WorkbenchError("指定小组中找不到收件 Agent",WorkbenchFailure.NotFound);
        }
        if (source.Id == target.Id) throw new WorkbenchError("请选择另一个 Agent");
        return target;
    }

    internal InboxItem EnqueueLocal(ChatPostRepository.ChatOrigin source, AgentWindow target, string message, IReadOnlyList<string> files,
        string? returnHint, string? document, bool supersedePrevious, string? parent, bool finalReply, List<string> createdDocuments,
        IReadOnlyList<string>? uploaded = null, string? messageId = null, string? replyPolicy = null)
    {
        string? reference = document == null ? null : ProjectMarkdown(source.Project, new TopicRepository(db).Topic(source.Topic).Folder, document);
        string[] attachments = files.Select(file => ProjectFolders.Attachment(source.Project,file)).Concat(uploaded ?? []).ToArray();
        string id = messageId ?? Guid.NewGuid().ToString("N");
        string summary = message;
        bool longMessage = reference == null && Encoding.UTF8.GetByteCount(message) > 2048;
        string? managedReference = null;
        if (longMessage)
        {
            string folder = new TopicRepository(db).Topic(target.TopicId).Folder!;
            bool global = new StorageDirectoryRepository(db).CustomPaths || db.Read("SELECT value FROM settings WHERE key='standalone_handoffs'", r => r.GetString(0)).SingleOrDefault() == "1";
            string path = StorageDirectoryRepository.DocumentPath(global ? new StorageDirectoryRepository(db).Handoffs : Path.Combine(folder, "handoffs"), id);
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
        db.Exec("""
            INSERT INTO inbox(id,source,target,sender,text,files,document,return_hint,state,document_ref,topic_id,created_at,wake_requested,work_state,reply_to,final_reply,reply_policy)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,'pending',$p8,$p9,CURRENT_TIMESTAMP,$p10,$p11,$p12,$p13,$p14)
            """, id, source.Id, target.Id, source.Name, summary, JsonSerializer.Serialize(attachments), longMessage, returnHint,
            managedReference ?? reference, target.TopicId, source.Id != InboxItem.PaneUser && target.AutoReceive && new TopicRepository(db).Topic(target.TopicId).Status == "active", parent == null ? "queued" : null, parent, parent == null ? null : (bool?)finalReply, replyPolicy);
        return new(id, target.Id, source.Name, summary, attachments, longMessage ? createdDocuments[^1] : reference, returnHint, "pending")
        { ProjectDocument = reference != null, Source = source.Id, QueueHint = new TopicRepository(db).QueueHint(target), ReplyTo = parent, FinalReply = parent == null ? null : finalReply, ExplicitReplyPolicy = replyPolicy };
    }

    internal static string ProjectMarkdown(string project, string? archive, string path)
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

    internal InboxItem ResendFrom(Func<AgentWindow> sender, string originalId, string? target, bool supersedePrevious)
    {
        InboxItem? record = null;
        var source = sender();
        var original = db.Read($"SELECT {InboxRepository.InboxColumns} FROM inbox WHERE id=$p0 AND source=$p1",
            new InboxRepository(db).ReadInboxItem(), originalId, source.Id).SingleOrDefault() ?? throw new WorkbenchError("只能重发自己发出的消息", WorkbenchFailure.Forbidden);
        CompliancePolicy.RequireNoPlaintextSecret(original.Text, "message", "消息未重发");
        CompliancePolicy.RequireNoPlaintextSecret(original.ReturnHint, "autoReturnHint", "消息未重发");
        if (!original.ProjectDocument && original.Document != null)
        {
            string? docRef = db.Read("SELECT coalesce(document_ref,id) FROM inbox WHERE id=$p0 AND document=1",
                r => Optional(r, 0), originalId).SingleOrDefault();
            if (docRef != null)
            {
                string managedPath = StorageDirectoryRepository.DocumentPath(new StorageDirectoryRepository(db).Handoffs, docRef);
                TopicArchive.CheckPath(managedPath);
                if (File.Exists(managedPath))
                    CompliancePolicy.RequireNoPlaintextSecret(File.ReadAllText(managedPath), "message", "消息未重发");
            }
        }
        var recipient = target == null ? new WindowRepository(db).Window(original.Target) : Recipient(source, target);
        new ChatRouteRepository(db).RequireGroupRoute(source,recipient);
        if (original.ProjectDocument) ProjectMarkdown(source.Project, new TopicRepository(db).Topic(source.TopicId).Folder, original.Document!);
        if (supersedePrevious && original.ReplyTo == null) Supersede(source.Id, recipient.Id);
        string id = Guid.NewGuid().ToString("N");
        db.Exec("""
            INSERT INTO inbox(id,source,target,sender,text,files,document,return_hint,state,document_ref,topic_id,created_at,wake_requested,work_state,reply_to,final_reply,reply_policy)
            SELECT $p1,source,$p2,sender,text,files,document,return_hint,'pending',
                   CASE WHEN document=1 THEN coalesce(document_ref,id) ELSE document_ref END,$p3,CURRENT_TIMESTAMP,$p4,
                   CASE WHEN work_state IS NOT NULL THEN 'queued' END,reply_to,final_reply,reply_policy
            FROM inbox WHERE id=$p0
            """, originalId, id, recipient.Id, recipient.TopicId, recipient.AutoReceive && new TopicRepository(db).Topic(recipient.TopicId).Status == "active");
        record = original with { Id = id, Target = recipient.Id, State = "pending", Acknowledged = false, QueueHint = new TopicRepository(db).QueueHint(recipient) };
        return record!;
    }

    private const string Revocable = "acknowledged=0 AND state IN ('pending','delivery_uncertain')";

    private void Supersede(string source, string target) =>
        db.Exec($"""
            UPDATE inbox SET acknowledged=1,wake_requested=0,
                state=CASE WHEN stalled_reason IS NOT NULL THEN 'cancelled' ELSE state END
            WHERE source=$p0 AND target=$p1 AND {Revocable}
            """, source, target);

    internal string Cancel(string grant, string? id, string? target)
    {
        string? cancelled = null;
        var source = new WindowRepository(db).Caller(grant);
        if (id is { Length: 8 } && id.All(char.IsAsciiHexDigit))
        {
            var matches = db.Read($"""
                SELECT id FROM inbox WHERE source=$p0 AND id GLOB $p1 AND {Revocable}
                UNION ALL
                SELECT id FROM fed_outbox WHERE window_id=$p0 AND id GLOB $p1 AND state='pending' AND started=0
                LIMIT 2
                """,row=>row.GetString(0),source.Id,id.ToLowerInvariant()+"*");
            if (matches.Count>1) throw new WorkbenchError("短编号重复，请使用完整消息编号",WorkbenchFailure.Conflict);
            id=matches.SingleOrDefault();
        }
        else if (id!=null) id=WorkbenchInput.Id(id);
        cancelled=new PeerDeliveryRepository(db).CancelPeer(grant,id,target);
        if (cancelled!=null) return cancelled!;
        if (target != null)
        {
            var recipient = Recipient(source, target);
            id = db.Read($"SELECT id FROM inbox WHERE source=$p0 AND target=$p1 AND {Revocable} ORDER BY rowid DESC LIMIT 1",
                row => row.GetString(0), source.Id, recipient.Id).SingleOrDefault();
        }
        if (id == null || db.Exec($"UPDATE inbox SET state='cancelled',acknowledged=1,wake_requested=0 WHERE source=$p0 AND id=$p1 AND {Revocable}", source.Id, id) != 1)
            throw new WorkbenchError("没有可撤回的本人待收或待核对消息", WorkbenchFailure.Conflict);
        cancelled = id;
        return cancelled!;
    }

    internal string ReadDocument(string grant, string pathOrId)
    {
        var caller = new WindowRepository(db).Caller(grant);
        bool byPath = Path.IsPathFullyQualified(pathOrId);
        string? path = byPath ? Path.GetFullPath(pathOrId) : null;
        bool shortId = !byPath && pathOrId.Length == 8 && pathOrId.All(char.IsAsciiHexDigit);
        string? idPattern = byPath ? null : shortId ? pathOrId.ToLowerInvariant() + "*" : WorkbenchInput.Id(pathOrId);
        string? managedId = null;
        if (path != null)
        {
            string stem = Path.GetFileNameWithoutExtension(path);
            if (Guid.TryParseExact(stem, "N", out _) && Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase) &&
                (ProjectFolders.Same(path, StorageDirectoryRepository.DocumentPath(new StorageDirectoryRepository(db).Handoffs, stem)) || ProjectFolders.Same(path, StorageDirectoryRepository.DocumentPath(new StorageDirectoryRepository(db).LegacyHandoffs, stem)) ||
                 db.Read("SELECT 1 FROM settings WHERE key LIKE 'handoffs.previous.%' AND value=$p0 COLLATE NOCASE",
                     r => r.GetInt32(0), Path.GetDirectoryName(path)).Count != 0))
                managedId = stem;
        }
        var matches = db.Read("""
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
        string managedPath = StorageDirectoryRepository.DocumentPath(new StorageDirectoryRepository(db).Handoffs, entry.Reference);
        TopicArchive.CheckPath(managedPath);
        return File.ReadAllText(managedPath);
    }
}
