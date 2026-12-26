using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal string? VoiceReplyAuthor(string topic,string post) =>
        ReadSnapshot(() => new VoiceMapRepository(Db).VoiceReplyAuthor(topic, post));

    internal List<(string Topic,string Kind,string Sender,string Id)> VoiceAlerts(string[] topics) =>
        ReadSnapshot(() => new VoiceMapRepository(Db).VoiceAlerts(topics));

    internal sealed record VoicePeer(string Topic,string Id,string Name,string Node,bool Online,string? Activity,bool CanSend);

    internal IEnumerable<VoicePeer> VoicePeers(HashSet<string> topics) =>
        ReadSnapshot(() => new VoiceMapRepository(Db).VoicePeers(topics).ToArray());
}
