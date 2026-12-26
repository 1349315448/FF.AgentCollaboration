using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Shared;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ChatHistoryRepository(StoreSession db)
{
    private static string ChatRows(bool byId) => $"""
        SELECT p.id,p.topic,p.source,p.sender,p.project,p.body,p.created_at,p.reply_to,p.files,
               'post' AS kind,NULL AS peer,NULL AS application,NULL AS target,NULL AS recipient,NULL AS state,NULL AS work,
               0 AS acknowledged,original.topic AS reply_topic,group_mail.id IS NOT NULL AS group_incoming,
               0 AS retry_count,NULL AS stalled_reason,NULL AS delivered_by,p.forwarded_from
        FROM chat_post p LEFT JOIN chat_post original ON original.id=p.reply_to AND original.topic<>p.topic
        LEFT JOIN fed_group_mail group_mail ON group_mail.id=p.id AND group_mail.incoming=1
        WHERE {(byId ? "p.id IN (SELECT value FROM json_each($p4)) AND" : "")}
            (p.topic=$p0 OR EXISTS(SELECT 1 FROM chat_delivery WHERE topic=$p0 AND post=p.id))
        UNION ALL
        SELECT i.id,coalesce(s.topic_id,i.topic_id),i.source,i.sender,s.project,i.text,
               coalesce(strftime('%Y-%m-%dT%H:%M:%fZ',i.created_at),'1970-01-01T00:00:00.000Z'),
               i.reply_to,i.files,'local',NULL,NULL,i.target,t.name,
               CASE WHEN i.native_offer='cli-queued' AND i.state='delivery_uncertain' THEN 'cli_queued'
               WHEN i.native_offer='pty-pointer' AND i.state='delivery_uncertain' THEN 'pointer_sent'
                    WHEN i.native_offer IN ('queued','immediate','manual') AND i.state='pending' THEN 'offered' ELSE i.state END,
               i.work_state,i.acknowledged,NULL,0,i.retry_count,i.stalled_reason,i.delivered_by,NULL
        FROM inbox i JOIN windows t ON t.id=i.target LEFT JOIN windows s ON s.id=i.source
        WHERE {(byId ? "i.id IN (SELECT value FROM json_each($p4)) AND" : "")}
          (i.topic_id=$p0 OR i.source IN (SELECT id FROM windows WHERE topic_id=$p0)) AND i.source NOT IN ('peer-mailbox',$p5,$p6)
          AND NOT EXISTS(SELECT 1 FROM chat_delivery d WHERE d.id=i.id)
          AND NOT EXISTS(SELECT 1 FROM fed_mail f WHERE f.task_id=i.id AND f.topic=$p0)
        UNION ALL
        SELECT 'peer:'||m.seq,m.topic,m.source,coalesce(sender.name,m.label),NULL,m.body,strftime('%Y-%m-%dT%H:%M:%fZ',m.created),
               m.reply_to,'[]',m.kind,m.seq,CASE WHEN m.kind IN ('application','group-application','agent-application-outgoing') THEN m.source END,m.target,
               CASE WHEN m.kind IN ('outgoing','reply-out') THEN m.label
                    WHEN m.kind='human-in' OR (m.kind='reply-in' AND m.target='peer-mailbox') THEN '工作台用户'
                    ELSE recipient.name END,NULL,NULL,0,NULL,0,0,NULL,NULL,NULL
        FROM fed_mail m LEFT JOIN windows sender ON m.kind IN ('reply-out','outgoing') AND sender.id=m.source
        LEFT JOIN windows recipient ON recipient.id=m.target
        WHERE {(byId ? "m.seq IN (SELECT CAST(substr(value,6) AS INTEGER) FROM json_each($p4) WHERE value LIKE 'peer:%') AND" : "")}
          m.topic=$p0 AND NOT EXISTS(SELECT 1 FROM chat_delivery d WHERE d.id=m.task_id AND d.remote=1)
        """;

    internal sealed record ChatRow(string Id, string Topic, string Source, string Sender, string? Project, string Body,
        string At, string? Reply, string[] Files, string Kind, long? Peer, string? Application, ChatReceipt? Receipt, string? ReplyTopic,
        bool GroupIncoming, string? Recipient,string? ForwardedFrom)
    {
        internal bool IsOrdinary => Application==null && Kind is "post" or "local" or "incoming" or "outgoing" or "reply-in" or "reply-out" or "human-in" &&
            (Source==InboxItem.ChatUser || !Source.StartsWith("workbench-",StringComparison.Ordinal));
    }

    internal List<ChatRow> ChatRecords(string topic, string? before, string? exact, int limit, string[]? changes = null,
        bool ownTopicOnly = false, string? query = null, string? sender = null)
    {
        new ProjectPreferenceRepository(db).RegisteredProject(new TopicRepository(db).Topic(topic).Project);
        if (before?.Length > 90 || exact?.Length > 64) throw new WorkbenchError("消息编号无效");
        if(changes==null && exact==null && !ownTopicOnly && query==null && sender==null)
        {
            // Rank keys only. Recheck visibility in ChatRows before projecting bodies or attachments.
            changes=db.Read("""
                WITH visible(id,position) AS (
                    SELECT * FROM (
                        SELECT p.id,p.created_at||'/'||p.id FROM chat_post p
                        WHERE p.topic=$p0 AND ($p1 IS NULL OR p.created_at||'/'||p.id<$p1)
                        ORDER BY p.created_at DESC,p.id DESC LIMIT $p2
                    )
                    UNION ALL
                    SELECT p.id,p.created_at||'/'||p.id FROM chat_post p
                    WHERE p.topic<>$p0 AND p.id IN (SELECT post FROM chat_delivery WHERE topic=$p0)
                    UNION ALL
                    SELECT i.id,coalesce(strftime('%Y-%m-%dT%H:%M:%fZ',i.created_at),'1970-01-01T00:00:00.000Z')||'/'||i.id
                    FROM inbox i JOIN windows t ON t.id=i.target
                    WHERE (i.topic_id=$p0 OR i.source IN (SELECT id FROM windows WHERE topic_id=$p0))
                      AND i.source NOT IN ('peer-mailbox',$p3,$p4)
                      AND NOT EXISTS(SELECT 1 FROM chat_delivery d WHERE d.id=i.id)
                      AND NOT EXISTS(SELECT 1 FROM fed_mail f WHERE f.task_id=i.id AND f.topic=$p0)
                    UNION ALL
                    SELECT 'peer:'||m.seq,strftime('%Y-%m-%dT%H:%M:%fZ',m.created)||'/peer:'||m.seq
                    FROM fed_mail m WHERE m.topic=$p0
                      AND NOT EXISTS(SELECT 1 FROM chat_delivery d WHERE d.id=m.task_id AND d.remote=1)
                ) SELECT id FROM visible WHERE $p1 IS NULL OR position<$p1 ORDER BY position DESC LIMIT $p2
                """,r=>r.GetString(0),topic,before,limit,InboxItem.PaneUser,InboxItem.ConfirmationSource).ToArray();
            if(changes.Length==0)return [];
        }
        return db.Read($"""
            WITH rows AS ({ChatRows(changes!=null || exact!=null)}), marked AS (SELECT *, created_at||'/'||id AS position FROM rows)
            SELECT * FROM marked WHERE ($p1 IS NULL OR position<$p1) AND ($p2 IS NULL OR id=$p2)
            AND ($p4 IS NULL OR id IN (SELECT value FROM json_each($p4)))
            AND (NOT $p7 OR topic=$p0)
            AND ($p8 IS NULL OR instr(lower(body),lower($p8))>0 OR instr(lower(sender),lower($p8))>0)
            AND ($p9 IS NULL OR lower(sender)=lower($p9) OR lower(source)=lower($p9))
            ORDER BY position DESC LIMIT $p3
            """, r => new ChatRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),Optional(r,4),
                r.GetString(5),r.GetString(6),Optional(r,7),JsonSerializer.Deserialize<string[]>(r.GetString(8))!,
                r.GetString(9),r.IsDBNull(10) ? null : r.GetInt64(10),Optional(r,11),
                r.IsDBNull(14) ? null : new(r.GetString(0),r.GetString(12),r.GetString(13),r.GetString(14),
                    Optional(r,15),r.GetBoolean(16),r.GetInt32(19),Optional(r,20),Optional(r,21)), Optional(r,17),r.GetBoolean(18),Optional(r,13),Optional(r,22)),
                topic,before,exact,limit,exact!=null ? JsonSerializer.Serialize(new[]{exact}) : changes == null ? null : JsonSerializer.Serialize(changes),InboxItem.PaneUser,InboxItem.ConfirmationSource,
                ownTopicOnly,query,sender);
    }

    internal TopicChatPage ListTopicChat(string grant,TopicChatQuery input)
    {
        var caller=new WindowRepository(db).Caller(grant);
        if (!caller.IsLeader || new PeerAccessRepository(db).DedicatedReader(caller.Id) ||
            input.TopicId!=null && !input.TopicId.Equals(caller.TopicId,StringComparison.OrdinalIgnoreCase))
            throw new WorkbenchError("仅当前小组组长可查询本组群聊记录",WorkbenchFailure.Forbidden);
        int limit=input.Limit??20;
        if (limit is <1 or >50) throw new WorkbenchError("每页条数须为 1 至 50");
        string? OptionalText(string? value,string label,int max) =>
            string.IsNullOrWhiteSpace(value) ? null : WorkbenchInput.Text(value,label,max);
        string? query=OptionalText(input.Query,"搜索关键词",200), sender=OptionalText(input.Sender,"发件人",200),
            before=OptionalText(input.Before,"翻页游标",90);
        string? message=input.MessageId==null ? null : WorkbenchInput.Text(input.MessageId,"消息编号",64);
        if (message!=null && (query!=null || sender!=null || before!=null))
            throw new WorkbenchError("按消息编号读取时，请省略搜索条件和游标");
        var rows=ChatRecords(caller.TopicId,before,message,message==null ? limit+1 : 1,ownTopicOnly:true,query:query,sender:sender);
        if (message!=null && rows.Count==0)
            throw new WorkbenchError("消息不在当前小组",WorkbenchFailure.Forbidden);
        bool more=rows.Count>limit;
        if (more) rows.RemoveAt(limit);
        var ids=rows.Where(row=>row.Kind=="post").Select(row=>row.Id).ToArray();
        var confirmations=new ConfirmationRepository(db).Confirmations(caller.TopicId,ids);
        var addresses=ChatAddresses(caller.TopicId,ids);
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var entries=rows.Select(row=>
        {
            var card=confirmations.GetValueOrDefault(row.Id);
            var summary=card==null ? null : new TopicChatConfirmation(DiagnosticText.EngineMessage(card.Request.Title ?? ""),
                card.Request.Kind,card.Status,card.Result==null ? null : DiagnosticText.EngineMessage(card.Result.Summary));
            string body=summary?.Title ?? row.Body;
            const int previewLimit=1200;
            bool truncated=message==null && body.Length>previewLimit;
            if (truncated) body=body[..(char.IsHighSurrogate(body[previewLimit-1]) ? previewLimit-1 : previewLimit)];
            var attachments=ChatFiles(row,caller.TopicId).Select(file=>
            {
                bool expired=file.ExpiresAt<=now;
                string? path=expired || file.FullPath==null ? null : Attachment(file,row.GroupIncoming?null:row.Project).Path
                    ?? $"/api/topics/{caller.TopicId}/chat/{Uri.EscapeDataString(row.Id)}/attachments/{Uri.EscapeDataString(file.Key)}";
                return new TopicChatAttachment(file.Name,path,expired);
            }).ToArray();
            return new TopicChatRecord(row.Id,row.At,row.Sender,row.Source,ChatRecipients(row,addresses),body,truncated,attachments,summary);
        }).ToArray();
        return new TopicChatPage(entries,more,more ? rows[^1].At+"/"+rows[^1].Id : null);
    }

    internal ChatPost[] ChatHistory(string topic, string? before = null, string[]? changes = null, bool canDecide = false)
    {
        if (changes is { Length: > 40 } || changes?.Any(id => id.Length > 64) == true)
            throw new WorkbenchError("最多刷新 40 条消息");
        var rows = ChatRecords(topic,before,null,40,changes);
        var postIds = rows.Where(row=>row.Kind=="post").Select(row=>row.Id).ToArray();
        var deliveries=PageReceipts(postIds,topic);
        var approvals=new UpdateAuthorizationRepository(db).UpdateApprovals(postIds);
        var confirmations = new ConfirmationRepository(db).Confirmations(topic, postIds);
        var addresses = ChatAddresses(topic,postIds);
        long[] peerRows = rows.Where(row => row.Peer.HasValue).Select(row => row.Peer!.Value).ToArray();
        Dictionary<long,PeerMail> peerReceipts = peerRows.Length == 0 ? [] : new PeerMailRepository(db).RecentPeerMail(topic,peerRows).ToDictionary(mail => mail.Seq);
        return rows.Select(row =>
        {
            ChatReceipt[] receipts = row.Kind == "post" ? deliveries[row.Id].ToArray()
                : row.Receipt != null ? [row.Receipt]
                : row.Peer is long seq && peerReceipts.TryGetValue(seq,out var mail) && mail.DeliveryState is string state &&
                    mail.Kind is not ("reply-in" or "human-in")
                    ? [new(row.Id,mail.Target,mail.Label,state,mail.WorkState,false)] : [];
            var files = ChatFiles(row,topic);
            string sender = row.Source == InboxItem.ChatUser && row.Kind != "human-in" ? "我" : row.Source=="peer-mailbox" && row.Kind == "outgoing" ? "本机组长" : row.Sender;
            return new ChatPost(row.Id,row.Topic,row.Source,sender,row.Body,row.At,row.Reply,
                files.Select(file => Attachment(file,row.GroupIncoming?null:row.Project)).ToArray(),receipts,row.Peer,row.Kind,row.Application,row.ReplyTopic,ChatRecipients(row,addresses),
                approvals[row.Id].Any()?approvals[row.Id].ToArray():null,
                confirmations.TryGetValue(row.Id, out var confirmation) ? confirmation with { CanDecide = canDecide } : null,
                row.IsOrdinary && confirmation==null && !approvals[row.Id].Any(),row.ForwardedFrom);
        }).ToArray();
    }

    private ILookup<string,string> ChatAddresses(string topic,string[] postIds) => db.Read("""
        SELECT d.post,CASE WHEN d.target=$p2 THEN '工作台用户' ELSE d.name END
        FROM chat_delivery d JOIN chat_post p ON p.id=d.post
        WHERE d.post IN (SELECT value FROM json_each($p0)) AND (d.topic=$p1 OR p.topic=$p1)
        ORDER BY d.rowid
        """,r=>(Post:r.GetString(0),Name:r.GetString(1)),JsonSerializer.Serialize(postIds),topic,InboxItem.ChatUser)
        .ToLookup(address=>address.Post,address=>address.Name);

    private static string[] ChatRecipients(ChatRow row,ILookup<string,string> addresses)
    {
        if (row.Kind!="post") return row.Recipient is string recipient ? [recipient] : [];
        var recipients=addresses[row.Id].ToArray();
        // Agent 直接给用户的消息没有终端投递记录。
        return recipients.Length==0 && row.Source!=InboxItem.ChatUser ? ["工作台用户"] : recipients;
    }

    internal ChatReceipt[] Receipts(string message,string topic,string origin) => PageReceipts([message],topic)[message].ToArray();

    private ILookup<string,ChatReceipt> PageReceipts(string[] messages,string topic) => db.Read("""
        SELECT d.id,d.target,coalesce(w.name,d.name),
            CASE WHEN g.id IS NOT NULL THEN g.delivery WHEN d.remote=1 THEN coalesce((
                SELECT substr(e.body,10) FROM fed_received e
                WHERE e.remote=d.target AND e.request_id=d.id AND e.kind='receipt' AND e.body LIKE 'delivery:%'
                ORDER BY e.seq DESC LIMIT 1),o.state,h.state,'pending')
                WHEN i.native_offer='cli-queued' AND i.state='delivery_uncertain' THEN 'cli_queued'
               WHEN i.native_offer='pty-pointer' AND i.state='delivery_uncertain' THEN 'pointer_sent'
                WHEN i.native_offer IN ('queued','immediate','manual') AND i.state='pending' THEN 'offered' ELSE i.state END,
            CASE WHEN g.id IS NOT NULL THEN g.work WHEN d.remote=1 THEN (
                SELECT substr(e.body,6) FROM fed_received e WHERE e.remote=d.target AND e.request_id=d.id
                AND e.kind='receipt' AND e.body LIKE 'work:%' ORDER BY e.seq DESC LIMIT 1)
                ELSE i.work_state END,coalesce(i.acknowledged,0),coalesce(i.retry_count,0),i.stalled_reason,i.delivered_by,d.post
        FROM chat_delivery d JOIN chat_post p ON p.id=d.post LEFT JOIN inbox i ON i.id=d.id AND d.remote=0 LEFT JOIN windows w ON w.id=d.target
        LEFT JOIN fed_group_mail g ON g.id=d.id AND g.incoming=0
        LEFT JOIN fed_outbox o ON o.id=d.id AND d.remote=1
        LEFT JOIN fed_chat_outbox h ON h.id=d.id AND d.remote=1
        WHERE d.post IN (SELECT value FROM json_each($p0)) AND (d.topic=$p1 OR p.topic=$p1) AND (i.id IS NOT NULL OR d.remote=1)
        ORDER BY d.rowid
        """,r=>(Post:r.GetString(9),Receipt:new ChatReceipt(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),Optional(r,4),r.GetBoolean(5),
            r.GetInt32(6),Optional(r,7),Optional(r,8))),
        JsonSerializer.Serialize(messages),topic).ToLookup(x=>x.Post,x=>x.Receipt);

    internal sealed record ChatFileEntry(string Key,string Name,string? FullPath,long? ExpiresAt=null);

    internal ChatFileEntry[] ChatFiles(ChatRow row,string topic)
    {
        if (row.Peer is long seq) return PeerChatFiles(seq,topic);
        if (row.GroupIncoming) return db.Read("""
            SELECT part.key,coalesce(f.name,json_extract(part.value,'$.name')),f.relative,f.expires_at,
                   coalesce(json_extract(part.value,'$.temporary'),0)
            FROM fed_group_mail m JOIN json_each(m.packet,'$.files') part
            LEFT JOIN fed_file f ON f.id=json_extract(part.value,'$.id') AND f.owner=m.link AND f.bound=m.id
            WHERE m.id=$p0 AND m.incoming=1 ORDER BY part.key
            """,r=>new ChatFileEntry(r.GetInt64(0).ToString(System.Globalization.CultureInfo.InvariantCulture),r.GetString(1),
                r.IsDBNull(2)?null:new PeerFileRepository(db).PeerPath(r.GetString(2)),r.IsDBNull(3)?(r.GetBoolean(4)?0:null):r.GetInt64(3)),row.Id)
            .Where(file=>file.FullPath!=null || file.ExpiresAt!=null).ToArray();
        long? expires=long.TryParse(new SettingRepository(db).Setting("chat_temp."+row.Id),out long until)?until:null;
        string[] files = row.Files;
        if (row.Kind != "post")
        {
            var item = new InboxRepository(db).Preview(row.Id);
            if (item.Document is string document) files = [document,..item.Files];
        }
        return files.Select((path,index) =>
        {
            string name = Path.GetFileName(path);
            return new ChatFileEntry(index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                new ChatUploadRepository(db).ChatUploadPath(row.Id,path) ? name[3..] : name,path,new ChatUploadRepository(db).ChatUploadPath(row.Id,path)?expires:null);
        }).ToArray();
    }

    private ChatFileEntry[] PeerChatFiles(long seq,string topic) => db.Read("""
        SELECT f.id,f.name,f.relative,f.expires_at FROM fed_mail m JOIN fed_mail_file l ON l.seq=m.seq JOIN fed_file f ON f.id=l.file_id
        WHERE m.seq=$p0 AND m.topic=$p1
        UNION ALL
        SELECT f.id,f.name,f.relative,f.expires_at FROM fed_mail m JOIN fed_attachment a ON a.local=m.task_id JOIN fed_file f ON f.id=a.file
        WHERE m.seq=$p0 AND m.topic=$p1 AND m.kind='incoming'
        """,r=>new ChatFileEntry(r.GetString(0),r.GetString(1),new PeerFileRepository(db).PeerPath(r.GetString(2)),r.IsDBNull(3)?null:r.GetInt64(3)),seq,topic).ToArray();

    private static ChatAttachment Attachment(ChatFileEntry file,string? project)
    {
        string? relative = project == null || file.FullPath==null ? null : Path.GetRelativePath(project,file.FullPath);
        if (relative == ".." || relative?.StartsWith(".." + Path.DirectorySeparatorChar,StringComparison.Ordinal) == true ||
            relative != null && Path.IsPathRooted(relative)) relative = null;
        return new(file.Name,file.Key,relative == null ? null : project,relative?.Replace(Path.DirectorySeparatorChar,'/'),file.ExpiresAt);
    }

    internal (string Path,string Name) ChatFile(string topic,string message,string key)
    {
        var row = ChatRecords(topic,null,message,1).SingleOrDefault()
            ?? throw new WorkbenchError("消息不在这个小组",WorkbenchFailure.Forbidden);
        var file = ChatFiles(row,topic).FirstOrDefault(file => file.Key == key)
            ?? throw new WorkbenchError("附件已不可用",WorkbenchFailure.NotFound);
        if (file.ExpiresAt<=DateTimeOffset.UtcNow.ToUnixTimeSeconds() || file.FullPath==null)
            throw new WorkbenchError("临时附件已过期",WorkbenchFailure.NotFound);
        string path = file.FullPath;
        if (row.Peer != null || row.GroupIncoming || new ChatUploadRepository(db).ChatUploadPath(row.Id,path)) { TopicArchive.CheckPath(path); return (path,file.Name); }
        if (row.Kind != "post" && new InboxRepository(db).Preview(row.Id).Document is string doc && ProjectFolders.Same(path,doc))
            return (new WorkspaceDocumentRepository(db).WorkspaceDocument(topic,row.Id),file.Name);
        string project = row.Project ?? throw new WorkbenchError("找不到附件来源",WorkbenchFailure.Forbidden);
        if (Path.GetExtension(path).Equals(".md",StringComparison.OrdinalIgnoreCase))
            return (HandoffRepository.ProjectMarkdown(project,new TopicRepository(db).Topic(row.Topic).Folder,path),file.Name);
        return (ProjectFolders.Attachment(project,path),file.Name);
    }

    internal ChatForwardSource ForwardSource(string topic,string message)
    {
        var row=ChatRecords(topic,null,message,1).SingleOrDefault()
            ?? throw new WorkbenchError("消息不在这个小组",WorkbenchFailure.Forbidden);
        if (!row.IsOrdinary || new ConfirmationRepository(db).Confirmations(row.Topic,[row.Id]).ContainsKey(row.Id) || new UpdateAuthorizationRepository(db).UpdateApprovals([row.Id])[row.Id].Any())
            throw new WorkbenchError("此消息不能转发",WorkbenchFailure.Forbidden);
        var files=ChatFiles(row,topic);
        return new(row.Id,row.Body,files.Select(file=>file.Key).ToArray(),files.Min(file=>file.ExpiresAt));
    }
}
