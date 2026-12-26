using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Updates;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeUpdateAuthorizations()
    {
        Exec("""
        CREATE TABLE IF NOT EXISTS update_authorization(id TEXT PRIMARY KEY,post TEXT NOT NULL,window TEXT NOT NULL,
            name TEXT NOT NULL,action TEXT NOT NULL,version TEXT NOT NULL,mode TEXT NOT NULL,status TEXT NOT NULL,
            operation TEXT,UNIQUE(post,window,action,version,mode));
        CREATE TABLE IF NOT EXISTS update_authorization_scope(window TEXT NOT NULL,action TEXT NOT NULL,mode TEXT NOT NULL,
            PRIMARY KEY(window,action,mode));
        """);
        Exec("UPDATE update_authorization SET status='interrupted' WHERE status='scheduling'");
    }

    internal UpdateAuthorization UpdateApproval(string id) =>
        ReadSnapshot(() => new UpdateAuthorizationRepository(Db).UpdateApproval(id));

    internal UpdateAuthorization RequestUpdateApproval(AgentWindow window,string message,string action,string version,string mode) =>
        Atomic(() => new UpdateAuthorizationRepository(Db).RequestUpdateApproval(window, message, action, version, mode));

    internal bool CanUpdate(UpdateAuthorization approval) =>
        ReadSnapshot(() => new UpdateAuthorizationRepository(Db).CanUpdate(approval));

    internal void RevokeUpdateScope(UpdateAuthorization approval) =>
        Atomic(() => new UpdateAuthorizationRepository(Db).RevokeUpdateScope(approval));

    internal bool ClaimUpdateApproval(string id,string status) =>
        Atomic(() => new UpdateAuthorizationRepository(Db).ClaimUpdateApproval(id, status));

    internal void SettleUpdateApproval(UpdateAuthorization approval,string status,string? operation,bool remember) =>
        Atomic(() => new UpdateAuthorizationRepository(Db).SettleUpdateApproval(approval, status, operation, remember));

    internal void FailUpdateApproval(string id,string operation,string status) =>
        Atomic(() => new UpdateAuthorizationRepository(Db).FailUpdateApproval(id, operation, status));
}
