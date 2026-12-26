using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializePluginConfirmations() => Exec("""
        CREATE TABLE IF NOT EXISTS plugin_confirmation_archives(
            confirmation_id TEXT PRIMARY KEY, archive BLOB NOT NULL
        );
        """);

    internal void StagePluginConfirmation(string id,byte[] archive) =>
        Atomic(() => new PluginConfirmationRepository(Db).StagePluginConfirmation(id, archive));

    internal byte[] PluginConfirmationArchive(string id) =>
        ReadSnapshot(() => new PluginConfirmationRepository(Db).PluginConfirmationArchive(id));

    internal UserConfirmation CompletePluginCard(string topic,string id,UserConfirmationDecision decision,
        Func<UserConfirmation,UserConfirmationResult> confirm,Action requirePage)
    {
        UserConfirmation finished=default!;
        Atomic(()=>{
            requirePage();
            var card=ClaimConfirmationCore(topic,id);
            if(!PluginConfirmation.Handles(card.Request.Kind)) throw new WorkbenchError("此卡片不能管理插件");
            decision.Resolve(card.Request);
            finished=decision.Decision=="reject"
                ? FinishConfirmationCore(card,"rejected",new("用户已拒绝"))
                : FinishConfirmationCore(card,"completed",confirm(card));
            Exec("DELETE FROM plugin_confirmation_archives WHERE confirmation_id=$p0",id);
        });
        return finished;
    }

    internal bool IsPluginAttachment(AgentWindow caller,string path) =>
        ReadSnapshot(() => new PluginConfirmationRepository(Db).IsPluginAttachment(caller, path));
}
