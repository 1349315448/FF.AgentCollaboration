using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeTaskGuidance()
    {
        if (!Read("PRAGMA table_info(inbox)",row=>row.GetString(1)).Contains("guidance_shown"))
            Exec("ALTER TABLE inbox ADD COLUMN guidance_shown INTEGER NOT NULL DEFAULT 0");
    }

    internal bool MarkTaskGuidance(string grant,AgentWindow window,string id) =>
        Atomic(() => new InboxRepository(Db).MarkTaskGuidance(grant, window, id));
}
