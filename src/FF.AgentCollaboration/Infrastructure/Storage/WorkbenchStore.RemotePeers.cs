using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal string AddRemote(string topic, string endpoint, string pin, string provider, string window, string agent, string token, string purpose, ContactBinding? binding,
        string? resumeRemoteId = null) =>
        Atomic(() => new RemotePeerRepository(Db).AddRemote(topic, endpoint, pin, provider, window, agent, token, purpose, binding, resumeRemoteId));

    internal void RequireRemoteResume(string id, string topic, string provider, string window, string pin) =>
        ReadSnapshot(() => new RemoteDirectoryRepository(Db).RequireRemoteResume(id, topic, provider, window, pin));

    internal List<string> ActiveRemotes() =>
        ReadSnapshot(() => new RemoteDirectoryRepository(Db).ActiveRemotes());

    internal RemoteConnection? Remote(string id,bool includeWithdrawal=false) =>
        ReadSnapshot(() => new RemoteDirectoryRepository(Db).Remote(id, includeWithdrawal));

    internal string? ManualContactAgent(string remote, string? topic) =>
        ReadSnapshot(() => new RemoteDirectoryRepository(Db).ManualContactAgent(remote, topic));

    internal bool RemoteStatus(string id, PeerSession peer, bool connected) =>
        Atomic(() => new RemotePeerRepository(Db).RemoteStatus(id, peer, connected));

    internal bool RemoteFailure(string id, string reason, string? status = null) =>
        Atomic(() => new RemotePeerRepository(Db).RemoteFailure(id, reason, status));

    internal bool RemoteApplicationRejected(string id) =>
        Atomic(() => new RemotePeerRepository(Db).RemoteApplicationRejected(id));

    internal bool RemoveRemote(string id, string topic) =>
        Atomic(() => new RemotePeerRepository(Db).RemoveRemote(id, topic));

    internal void TrackManual(string remote, PeerMessage input) =>
        Atomic(() => new RemotePeerRepository(Db).TrackManual(remote, input));

    internal void ManualSent(string remote, PeerMessage msg) =>
        Atomic(() => new RemotePeerRepository(Db).ManualSent(remote, msg));

    internal void ReceivePeerEvent(string remote, PeerEvent item) =>
        Atomic(() => new RemotePeerRepository(Db).ReceivePeerEvent(remote, item));

    internal List<(string Remote, PeerEvent Item)> Downloads() =>
        ReadSnapshot(() => new RemotePeerRepository(Db).Downloads());

    internal void RetryDownload(string remote, long seq) =>
        Atomic(() => new RemotePeerRepository(Db).RetryDownload(remote, seq));

    internal void FinishDownload(string remote, PeerEvent item, string? upload) =>
        Atomic(() => new RemotePeerRepository(Db).FinishDownload(remote, item, upload));
}
