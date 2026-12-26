using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal bool BeginDshTurn(AgentWindow window) =>
        Atomic(() => new DshTurnRepository(Db).BeginDshTurn(window));

    internal void EndDshTurn(string grant,string session) =>
        Atomic(() => new DshTurnRepository(Db).EndDshTurn(grant, session));

    internal bool CanSeparateDshTask(AgentWindow w,string? id) =>
        ReadSnapshot(() => new DshTurnRepository(Db).CanSeparateDshTask(w, id));
}
