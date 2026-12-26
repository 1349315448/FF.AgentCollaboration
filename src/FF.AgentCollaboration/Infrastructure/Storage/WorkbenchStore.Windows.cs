using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal HashSet<string> ArchivedSessions(string engine) =>
        ReadSnapshot(() => new WindowRepository(Db).ArchivedSessions(engine));

    internal void SetArchive(string engine, string id, bool archived) =>
        Atomic(() => new WindowRepository(Db).SetArchive(engine, id, archived));

    internal List<AgentWindow> Windows() =>
        ReadSnapshot(() => new WindowRepository(Db).Windows());

    internal AgentWindow Window(string id) =>
        ReadSnapshot(() => new WindowRepository(Db).Window(id));

    internal static string NewGrant() =>
        WindowRepository.NewGrant();

    internal static string Hash(string value) =>
        WindowRepository.Hash(value);

    internal void AddWindow(AgentWindow agent) =>
        Atomic(() => new WindowRepository(Db).AddWindow(agent));

    internal void RenameWindow(string id, string name) =>
        Atomic(() => new WindowRepository(Db).RenameWindow(id, name));

    internal void RemoveUnstartedWindow(string id) =>
        Atomic(() => new WindowRepository(Db).RemoveUnstartedWindow(id));

    internal void SaveConfiguration(AgentWindow w) =>
        Atomic(() => new WindowRepository(Db).SaveConfiguration(w));

    internal void RequestNative(string grant,string session) =>
        Atomic(() => new WindowRepository(Db).RequestNative(grant, session));

    internal void SavePlatformMetadata(AgentWindow w) =>
        Atomic(() => new WindowRepository(Db).SavePlatformMetadata(w));

    internal void StartConfigured(AgentWindow w, string grant) => Atomic(() => { SaveConfiguration(w); Start(w, grant); });

    internal void Start(AgentWindow window, string grant) =>
        Atomic(() => new WindowRepository(Db).Start(window, grant));

    internal void RestoreSession(AgentWindow previous) =>
        Atomic(() => new WindowRepository(Db).RestoreSession(previous));

    internal bool TrackCopilotSession(AgentWindow window, string session, string title) =>
        Atomic(() => new WindowRepository(Db).TrackCopilotSession(window, session, title));

    internal bool IsUnusedQwenSession(string window,string session) =>
        ReadSnapshot(() => new WindowRepository(Db).IsUnusedQwenSession(window, session));

    internal void SetUnusedQwenSession(string window,string? session) =>
        Atomic(() => new WindowRepository(Db).SetUnusedQwenSession(window, session));

    internal void PlatformSession(string grant,string? expected,string session,string? title,bool newQwenSession=false) =>
        Atomic(() => new WindowRepository(Db).PlatformSession(grant, expected, session, title, newQwenSession));

    internal void PlatformOptions(string grant,string session,string? model,string? effort,string? display,string? approval,bool updateEffort=false) =>
        Atomic(() => new WindowRepository(Db).PlatformOptions(grant, session, model, effort, display, approval, updateEffort));

    internal void Offline(string id) =>
        Atomic(() => new WindowRepository(Db).Offline(id));

    internal bool BindAntigravitySession(string grant, string session) =>
        Atomic(() => new WindowRepository(Db).BindAntigravitySession(grant, session));

    internal bool ObserveModel(AgentWindow window, string? model) =>
        Atomic(() => new WindowRepository(Db).ObserveModel(window, model));

    internal void StopWindow(string id) => Atomic(() => { ClearWake(id); Offline(id); });

    internal void Close(string id) =>
        Atomic(() => new WindowRepository(Db).Close(id));

    internal void AutoReceive(string id, bool? enabled, string? mode, bool? batch = null) =>
        Atomic(() => new WindowRepository(Db).AutoReceive(id, enabled, mode, batch));

    internal AgentWindow Caller(string grant) =>
        ReadSnapshot(() => new WindowRepository(Db).Caller(grant));
}
