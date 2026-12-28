using System.Text.Json;
using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ConfirmationRepository(StoreSession db)
{
    internal (string Id, string Status, bool Reused) RequestUserConfirmation(string grant, string? requestId, string? inputHash,
        Action<AgentWindow,string>? authorize, Func<AgentWindow,string,string,UserConfirmationRequest> freeze)
    {
        string id = Guid.NewGuid().ToString("N");
        var caller = new WindowRepository(db).Caller(grant);
        if (new PeerAccessRepository(db).DedicatedReader(caller.Id))
            throw new WorkbenchError("专用审阅终端不能申请本机确认", WorkbenchFailure.Forbidden);
        var topic = new TopicRepository(db).Topic(caller.TopicId);
        authorize?.Invoke(caller, topic.Project);
        // 在冻结/暂存（例如插件安装占用 8 张容量上限）前先查幂等记录，避免重试产生孤立快照或误报容量已满。
        if (requestId != null && inputHash != null)
        {
            var existing = db.Read("""
                SELECT r.payload_hash, r.confirmation_id, c.status
                FROM confirmation_requests r LEFT JOIN user_confirmations c ON c.id=r.confirmation_id
                WHERE r.topic=$p0 AND r.requester=$p1 AND r.request_id=$p2
                """, row => (Hash: row.GetString(0), Id: row.GetString(1), Status: Optional(row, 2) ?? "unknown"),
                caller.TopicId, caller.Id, requestId).SingleOrDefault();
            if (existing.Id != null)
            {
                if (!string.Equals(existing.Hash, inputHash, StringComparison.Ordinal))
                    throw CompliancePolicy.CardError("CARD_REQUEST_ID_CONFLICT", "requestId",
                        "该请求号已用于不同内容的确认卡片", "更换新的 requestId 或保持原请求参数不变",
                        WorkbenchFailure.Conflict);
                return (existing.Id, existing.Status, true);
            }
        }
        var frozen = freeze(caller,topic.Project,id) with { RequestId = requestId };
        WriteConfirmation(id,ChatPostRepository.ChatOrigin.From(caller),topic.Project,frozen);
        if (requestId != null && inputHash != null)
            db.Exec("""
                INSERT INTO confirmation_requests(topic,requester,request_id,payload_hash,confirmation_id)
                VALUES($p0,$p1,$p2,$p3,$p4)
                """, caller.TopicId, caller.Id, requestId, inputHash, id);
        return (id, "pending", false);
    }

    internal string RequestPluginSecret(string topicId,UserConfirmationRequest request)
    {
        string id=Guid.NewGuid().ToString("N");
        var topic=new TopicRepository(db).Topic(topicId);
        if(topic.Status!="active") throw new WorkbenchError("请在活动小组发起密钥卡片",WorkbenchFailure.Conflict);
        string project=new ProjectPreferenceRepository(db).RegisteredProject(topic.Project);
        var existing=db.Read("SELECT id,request FROM user_confirmations WHERE topic=$p0 AND requester=$p1 AND status='pending'",
            row=>(Id:row.GetString(0),Request:JsonSerializer.Deserialize<UserConfirmationRequest>(row.GetString(1))!),
            topicId,UserConfirmation.PluginRequester).FirstOrDefault(row=>row.Request.SecretName==request.SecretName &&
                row.Request.SecretScope==request.SecretScope && row.Request.SecretKind==request.SecretKind);
        if(existing.Id!=null) { id=existing.Id; return id; }
        WriteConfirmation(id,new(UserConfirmation.PluginRequester,"工作台",topicId,project),project,request);
        return id;
    }

    internal void WriteConfirmation(string id,ChatPostRepository.ChatOrigin origin,string project,UserConfirmationRequest request)
    {
        new ChatPostRepository(db).SaveChat(id,origin,request.Title!,[]);
        db.Exec("""
            INSERT INTO user_confirmations(id,topic,requester,name,project,request,status)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,'pending')
            """,id,origin.Topic,origin.Id,origin.Name,project,JsonSerializer.Serialize(request));
    }

    internal const string ConfirmationColumns = "id,topic,requester,name,project,request,status,result";

    internal static UserConfirmation ReadConfirmation(Microsoft.Data.Sqlite.SqliteDataReader row) => new(
        row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4),
        JsonSerializer.Deserialize<UserConfirmationRequest>(row.GetString(5))!.WithDisplayFields(), row.GetString(6),
        row.IsDBNull(7) ? null : JsonSerializer.Deserialize<UserConfirmationResult>(row.GetString(7)));

    internal UserConfirmation Confirmation(string topic, string id) =>
        db.Read($"SELECT {ConfirmationColumns} FROM user_confirmations WHERE topic=$p0 AND id=$p1",
            ReadConfirmation, topic, id).SingleOrDefault()
        ?? throw new WorkbenchError("找不到确认卡片", WorkbenchFailure.NotFound);

    internal string? ConfirmationKind(string topic,string id) => Confirmation(topic,id).Request.Kind;

    internal Dictionary<string, UserConfirmation> Confirmations(string topic, string[] posts) =>
        db.Read($"SELECT {ConfirmationColumns} FROM user_confirmations WHERE topic=$p0 AND id IN (SELECT value FROM json_each($p1))",
            ReadConfirmation, topic, JsonSerializer.Serialize(posts)).ToDictionary(card => card.Id);

    internal UserConfirmation ClaimQuestion(string topic,string id)
    {
        var card=ClaimConfirmationCore(topic,id);
        if (card.Request.Kind!="approval" || card.Request.Choices is not {Length:>0})
            throw new WorkbenchError("仅带选项的提问支持自定义回复或关闭");
        return card;
    }

    // Called inside PostUserChat's transaction. The linked chat message is the only delivery.
    internal string AnswerQuestion(string topic,ChatInput input,string[] targets,string body)
    {
        if (input.ReplyTo==null || targets.Length!=1 || input.HumanPeer!=null)
            throw new WorkbenchError("请引用原问题且仅回复提问人");
        var card=ClaimQuestion(topic,WorkbenchInput.Id(input.ReplyTo));
        if (targets[0]!=card.Requester || new WindowRepository(db).Window(card.Requester).TopicId!=topic)
            throw new WorkbenchError("自定义回复仅限原提问人",WorkbenchFailure.Forbidden);
        if (string.IsNullOrWhiteSpace(input.Text) || body.Trim()=="@"+card.Name)
            throw new WorkbenchError("请填写自定义回复内容");
        // Keep older readers fail-closed: a free-form reply never grants approval.
        FinishConfirmationCore(card,"rejected",new("用户已自定义回复，未选择任何选项",Resolution:"replied"));
        return $"【自定义回复 · 原问题 {card.Id} · {card.Request.Title}】\n{body}";
    }

    internal UserConfirmation ClaimConfirmationCore(string topic,string id)
    {
        if (db.Exec("""
            UPDATE user_confirmations SET status='running' WHERE id=$p0 AND topic=$p1 AND status='pending'
              AND EXISTS(SELECT 1 FROM topics WHERE id=$p1 AND status='active' AND deleted_at IS NULL)
            """, id, topic) != 1)
            throw new WorkbenchError("确认卡片已处理或小组已归档", WorkbenchFailure.Conflict);
        return Confirmation(topic,id);
    }

    internal UserConfirmation FinishConfirmationCore(UserConfirmation card,string status,UserConfirmationResult result)
    {
            if (db.Exec("UPDATE user_confirmations SET status=$p1,result=$p2 WHERE id=$p0 AND status='running'",
                card.Id, status, JsonSerializer.Serialize(result)) != 1)
                throw new WorkbenchError("确认卡片已处理", WorkbenchFailure.Conflict);
            if (result.Resolution=="replied") return card with {Status=status,Result=result};
            var summary = JsonSerializer.Serialize(new { confirmationId = card.Id, kind = card.Request.Kind, status, result },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            db.Exec("""
                INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,created_at,wake_requested,reply_policy)
                SELECT $p0,$p3,w.id,'工作台', $p1,'[]',0,'pending',w.topic_id,CURRENT_TIMESTAMP,
                       w.auto_receive AND w.closed=0 AND t.status='active','none'
                FROM windows w LEFT JOIN topics t ON t.id=w.topic_id WHERE w.id=$p2
                """, Guid.NewGuid().ToString("N"), summary, card.Requester, InboxItem.ConfirmationSource);
        return card with { Status = status, Result = result };
    }
}
