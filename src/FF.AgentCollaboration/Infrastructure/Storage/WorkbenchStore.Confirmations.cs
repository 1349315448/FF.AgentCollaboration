using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeConfirmations() => Exec("""
        CREATE TABLE IF NOT EXISTS user_confirmations(
            id TEXT PRIMARY KEY, topic TEXT NOT NULL, requester TEXT NOT NULL, name TEXT NOT NULL, project TEXT NOT NULL,
            request TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('pending','running','completed','failed','rejected')),
            result TEXT
        );
        CREATE INDEX IF NOT EXISTS pending_confirmation_alerts ON user_confirmations(id) WHERE status='pending';
        """);

    internal string RequestUserConfirmation(string grant, Func<AgentWindow,string,string,UserConfirmationRequest> freeze)
    {
        string id = Guid.NewGuid().ToString("N");
        Atomic(() =>
        {
            var caller = Caller(grant);
            if (DedicatedReader(caller.Id))
                throw new WorkbenchError("专用审阅终端不能申请本机确认", WorkbenchFailure.Forbidden);
            var topic = Topic(caller.TopicId);
            var frozen = freeze(caller,topic.Project,id);
            WriteConfirmation(id,ChatOrigin.From(caller),topic.Project,frozen);
        });
        return id;
    }

    internal string RequestPluginSecret(string topicId,UserConfirmationRequest request)
    {
        string id=Guid.NewGuid().ToString("N");
        Atomic(()=>{
            var topic=Topic(topicId);
            if(topic.Status!="active") throw new WorkbenchError("请在活动小组发起密钥卡片",WorkbenchFailure.Conflict);
            string project=RegisteredProject(topic.Project);
            var existing=Read("SELECT id,request FROM user_confirmations WHERE topic=$p0 AND requester=$p1 AND status='pending'",
                row=>(Id:row.GetString(0),Request:JsonSerializer.Deserialize<UserConfirmationRequest>(row.GetString(1))!),
                topicId,UserConfirmation.PluginRequester).FirstOrDefault(row=>row.Request.SecretName==request.SecretName &&
                    row.Request.SecretScope==request.SecretScope && row.Request.SecretKind==request.SecretKind);
            if(existing.Id!=null) { id=existing.Id; return; }
            WriteConfirmation(id,new(UserConfirmation.PluginRequester,"工作台",topicId,project),project,request);
        });
        return id;
    }

    private void WriteConfirmation(string id,ChatOrigin origin,string project,UserConfirmationRequest request)
    {
        SaveChat(id,origin,request.Title!,[]);
        Exec("""
            INSERT INTO user_confirmations(id,topic,requester,name,project,request,status)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,'pending')
            """,id,origin.Topic,origin.Id,origin.Name,project,JsonSerializer.Serialize(request));
    }

    private const string ConfirmationColumns = "id,topic,requester,name,project,request,status,result";

    private static UserConfirmation ReadConfirmation(Microsoft.Data.Sqlite.SqliteDataReader row) => new(
        row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4),
        JsonSerializer.Deserialize<UserConfirmationRequest>(row.GetString(5))!.WithDisplayFields(), row.GetString(6),
        row.IsDBNull(7) ? null : JsonSerializer.Deserialize<UserConfirmationResult>(row.GetString(7)));

    private UserConfirmation Confirmation(string topic, string id) =>
        Read($"SELECT {ConfirmationColumns} FROM user_confirmations WHERE topic=$p0 AND id=$p1",
            ReadConfirmation, topic, id).SingleOrDefault()
        ?? throw new WorkbenchError("找不到确认卡片", WorkbenchFailure.NotFound);

    internal string? ConfirmationKind(string topic,string id) => Confirmation(topic,id).Request.Kind;

    private Dictionary<string, UserConfirmation> Confirmations(string topic, string[] posts) =>
        Read($"SELECT {ConfirmationColumns} FROM user_confirmations WHERE topic=$p0 AND id IN (SELECT value FROM json_each($p1))",
            ReadConfirmation, topic, JsonSerializer.Serialize(posts)).ToDictionary(card => card.Id);

    private UserConfirmation ClaimQuestion(string topic,string id)
    {
        var card=ClaimConfirmationCore(topic,id);
        if (card.Request.Kind!="approval" || card.Request.Choices is not {Length:>0})
            throw new WorkbenchError("仅带选项的提问支持自定义回复或关闭");
        return card;
    }

    internal UserConfirmation CloseQuestion(string topic,string id)
    {
        UserConfirmation closed=default!;
        Atomic(()=>closed=FinishConfirmationCore(ClaimQuestion(topic,id),"rejected",
            new("用户已关闭问题，未选择任何选项",Resolution:"closed")));
        return closed;
    }

    // Called inside PostUserChat's transaction. The linked chat message is the only delivery.
    private string AnswerQuestion(string topic,ChatInput input,string[] targets,string body)
    {
        if (input.ReplyTo==null || targets.Length!=1 || input.HumanPeer!=null)
            throw new WorkbenchError("请引用原问题且仅回复提问人");
        var card=ClaimQuestion(topic,WorkbenchInput.Id(input.ReplyTo));
        if (targets[0]!=card.Requester || Window(card.Requester).TopicId!=topic)
            throw new WorkbenchError("自定义回复仅限原提问人",WorkbenchFailure.Forbidden);
        if (string.IsNullOrWhiteSpace(input.Text) || body.Trim()=="@"+card.Name)
            throw new WorkbenchError("请填写自定义回复内容");
        // Keep older readers fail-closed: a free-form reply never grants approval.
        FinishConfirmationCore(card,"rejected",new("用户已自定义回复，未选择任何选项",Resolution:"replied"));
        return $"【自定义回复 · 原问题 {card.Id} · {card.Request.Title}】\n{body}";
    }

    internal UserConfirmation ClaimConfirmation(string topic, string id,UserConfirmationDecision decision)
    {
        UserConfirmation claimed=default!;
        Atomic(() =>
        {
            var card=ClaimConfirmationCore(topic,id);
            if (decision.Remember && (card.Request.Kind!="plugin_call" || !card.Request.CanRemember || decision.Decision!="confirm"))
                throw new WorkbenchError("当前操作不支持长期授权",WorkbenchFailure.Forbidden);
            if (card.Request.Kind=="secret_create")
                throw new WorkbenchError("请在创建密钥卡片中填写密钥");
            if (card.Request.Kind=="schedule_create")
                throw new WorkbenchError("请在定时任务卡片中确认创建");
            if (PluginConfirmation.Handles(card.Request.Kind))
                throw new WorkbenchError("请在插件卡片中确认");
            var choice=decision.Resolve(card.Request);
            // A plain decision has no external work. Publish only the committed result and its receipt.
            claimed=card.Request.Kind!="approval" ? card :
                choice!=null ? FinishConfirmationCore(card,"completed",new("用户已选择："+choice.Label,ChoiceId:choice.Id)) :
                decision.Decision=="reject" ? FinishConfirmationCore(card,"rejected",new("用户已拒绝")) :
                FinishConfirmationCore(card,"completed",new("用户已确认"));
        });
        return claimed;
    }

    private UserConfirmation ClaimConfirmationCore(string topic,string id)
    {
        if (Exec("""
            UPDATE user_confirmations SET status='running' WHERE id=$p0 AND topic=$p1 AND status='pending'
              AND EXISTS(SELECT 1 FROM topics WHERE id=$p1 AND status='active' AND deleted_at IS NULL)
            """, id, topic) != 1)
            throw new WorkbenchError("确认卡片已处理或小组已归档", WorkbenchFailure.Conflict);
        return Confirmation(topic,id);
    }

    internal UserConfirmation CompleteSecretCard(string topic,string id,Func<UserConfirmation,SecretMetadata>? create)
    {
        UserConfirmation result = default!;
        Atomic(() =>
        {
            var card = ClaimConfirmationCore(topic,id);
            if (card.Request.Kind != "secret_create") throw new WorkbenchError("此卡片不能保存密钥");
            result = create is null ? FinishConfirmationCore(card,"rejected",new("用户已拒绝")) :
                FinishConfirmationCore(card,"completed",new("密钥已保存",Secret:create(card)));
        });
        return result;
    }

    internal UserConfirmation FinishConfirmation(UserConfirmation card, string status, UserConfirmationResult result)
    {
        UserConfirmation finished = default!;
        Atomic(() => finished = FinishConfirmationCore(card,status,result));
        return finished;
    }

    private UserConfirmation FinishConfirmationCore(UserConfirmation card,string status,UserConfirmationResult result)
    {
            if (Exec("UPDATE user_confirmations SET status=$p1,result=$p2 WHERE id=$p0 AND status='running'",
                card.Id, status, JsonSerializer.Serialize(result)) != 1)
                throw new WorkbenchError("确认卡片已处理", WorkbenchFailure.Conflict);
            if (result.Resolution=="replied") return card with {Status=status,Result=result};
            var summary = JsonSerializer.Serialize(new { confirmationId = card.Id, kind = card.Request.Kind, status, result },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Exec("""
                INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,created_at,wake_requested,reply_policy)
                SELECT $p0,$p3,w.id,'工作台', $p1,'[]',0,'pending',w.topic_id,CURRENT_TIMESTAMP,
                       w.auto_receive AND w.closed=0 AND t.status='active','none'
                FROM windows w LEFT JOIN topics t ON t.id=w.topic_id WHERE w.id=$p2
                """, Guid.NewGuid().ToString("N"), summary, card.Requester, InboxItem.ConfirmationSource);
        return card with { Status = status, Result = result };
    }

    // 进程中断后执行结果可能未知，原卡片保持不可重放。
    internal void RecoverConfirmations()
    {
        foreach (var card in Read($"SELECT {ConfirmationColumns} FROM user_confirmations WHERE status='running'", ReadConfirmation))
            FinishConfirmation(card, "failed", new("工作台在执行期间中断，请核对实际结果"));
    }
}
