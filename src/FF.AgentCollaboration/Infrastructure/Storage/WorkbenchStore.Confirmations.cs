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
        CREATE TABLE IF NOT EXISTS confirmation_requests(
            topic TEXT NOT NULL, requester TEXT NOT NULL, request_id TEXT NOT NULL,
            payload_hash TEXT NOT NULL, confirmation_id TEXT NOT NULL,
            PRIMARY KEY(topic, requester, request_id)
        );
        """);

    internal (string Id, string Status, bool Reused) RequestUserConfirmation(string grant, string? requestId, string? inputHash,
        Action<AgentWindow,string>? authorize, Func<AgentWindow,string,string,UserConfirmationRequest> freeze) =>
        Atomic(() => new ConfirmationRepository(Db).RequestUserConfirmation(grant, requestId, inputHash, authorize, freeze));

    internal string RequestPluginSecret(string topicId,UserConfirmationRequest request) =>
        Atomic(() => new ConfirmationRepository(Db).RequestPluginSecret(topicId, request));

    internal string? ConfirmationKind(string topic,string id) =>
        ReadSnapshot(() => new ConfirmationRepository(Db).ConfirmationKind(topic, id));

    private UserConfirmation ClaimQuestion(string topic,string id) =>
        Atomic(() => new ConfirmationRepository(Db).ClaimQuestion(topic, id));

    internal UserConfirmation CloseQuestion(string topic,string id)
    {
        UserConfirmation closed=default!;
        Atomic(()=>closed=FinishConfirmationCore(ClaimQuestion(topic,id),"rejected",
            new("用户已关闭问题，未选择任何选项",Resolution:"closed")));
        return closed;
    }

    private string AnswerQuestion(string topic,ChatInput input,string[] targets,string body) =>
        Atomic(() => new ConfirmationRepository(Db).AnswerQuestion(topic, input, targets, body));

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

    private UserConfirmation ClaimConfirmationCore(string topic,string id) =>
        Atomic(() => new ConfirmationRepository(Db).ClaimConfirmationCore(topic, id));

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

    private UserConfirmation FinishConfirmationCore(UserConfirmation card,string status,UserConfirmationResult result) =>
        Atomic(() => new ConfirmationRepository(Db).FinishConfirmationCore(card, status, result));

    // 进程中断后执行结果可能未知，原卡片保持不可重放。
    internal void RecoverConfirmations()
    {
        foreach (var card in Read($"SELECT {ConfirmationRepository.ConfirmationColumns} FROM user_confirmations WHERE status='running'", ConfirmationRepository.ReadConfirmation))
            FinishConfirmation(card, "failed", new("工作台在执行期间中断，请核对实际结果"));
    }
}
