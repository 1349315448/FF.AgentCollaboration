using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal string? VoiceReplyAuthor(string topic,string post)=>Read(
        "SELECT source FROM chat_post WHERE topic=$p0 AND id=$p1",r=>r.GetString(0),topic,post).SingleOrDefault();

    // 不读取消息正文。先按授权话题过滤，再按时间排序，避免被其他项目的告警挤掉。
    internal List<(string Topic,string Kind,string Sender,string Id)> VoiceAlerts(string[] topics)=>Read("""
        WITH items AS (
            SELECT id,post,kind,sender,created_at FROM workbench_alert WHERE kind='interrupt'
            UNION ALL
            SELECT c.id,c.id,'approval',c.name,p.created_at FROM user_confirmations c
            JOIN chat_post p ON p.id=c.id WHERE c.status='pending'
        )
        SELECT p.topic,i.kind,i.sender,i.id FROM items i JOIN chat_post p ON p.id=i.post
        WHERE p.topic IN (SELECT value FROM json_each($p0))
        ORDER BY i.created_at DESC,i.id
        """,r=>(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3)),JsonSerializer.Serialize(topics));

    internal sealed record VoicePeer(string Topic,string Id,string Name,string Node,bool Online,string? Activity,bool CanSend);

    // 与 DispatchRecipients 一样按工作台用户路由，只采纳对端授权的成员，不把对端用户当作 Agent。
    internal IEnumerable<VoicePeer> VoicePeers(HashSet<string> topics)
    {
        static bool Available(PeerQuota? quota)=>quota is not {Paused:true} and not {Remaining:<=0};
        foreach(var remote in RemoteCapsules().Where(r=>topics.Contains(r.TopicId) && r.Status=="approved"))
            yield return new(remote.TopicId,remote.Id,remote.AgentName,remote.NodeName,
                remote.Connected && remote.Online,remote.Activity,Available(remote.Quota));

        foreach(var link in Read($"SELECT {GroupFields} FROM fed_group_link WHERE topic IN (SELECT value FROM json_each($p0)) AND peer_status='approved'",
            ReadGroup,JsonSerializer.Serialize(topics)))
        {
            var grant=Grant(link.Id);
            if(grant.Status!="approved" || link.Remote.RepliesOnly) continue;
            var allowed=!grant.Paused && LocalGroupRoster(link,grant).Active && link.Remote.Active && Available(link.RemoteQuota);
            foreach(var m in GroupMembers(link).Where(m=>m.Window!=InboxItem.ChatUser))
                yield return new(link.Topic,m.Key,m.Name,m.User,m.Online,m.Activity,allowed);
        }
    }
}
