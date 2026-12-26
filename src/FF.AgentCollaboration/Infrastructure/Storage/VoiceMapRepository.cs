using System.Text.Json;
using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class VoiceMapRepository(StoreSession db)
{
    internal string? VoiceReplyAuthor(string topic,string post)=>db.Read(
        "SELECT source FROM chat_post WHERE topic=$p0 AND id=$p1",r=>r.GetString(0),topic,post).SingleOrDefault();

    // 不读取消息正文。先按授权话题过滤，再按时间排序，避免被其他项目的告警挤掉。
    internal List<(string Topic,string Kind,string Sender,string Id)> VoiceAlerts(string[] topics)=>db.Read("""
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

    // 与 DispatchRecipients 一样按工作台用户路由，只采纳对端授权的成员，不把对端用户当作 Agent。
    internal IEnumerable<WorkbenchStore.VoicePeer> VoicePeers(HashSet<string> topics)
    {
        static bool Available(PeerQuota? quota)=>quota is not {Paused:true} and not {Remaining:<=0};
        foreach(var remote in new RemoteDirectoryRepository(db).RemoteCapsules().Where(r=>topics.Contains(r.TopicId) && r.Status=="approved"))
            yield return new(remote.TopicId,remote.Id,remote.AgentName,remote.NodeName,
                remote.Connected && remote.Online,remote.Activity,Available(remote.Quota));

        foreach(var link in db.Read($"SELECT {GroupRosterRepository.GroupFields} FROM fed_group_link WHERE topic IN (SELECT value FROM json_each($p0)) AND peer_status='approved'",
            GroupRosterRepository.ReadGroup,JsonSerializer.Serialize(topics)))
        {
            var grant=new PeerAccessRepository(db).Grant(link.Id);
            if(grant.Status!="approved" || link.Remote.RepliesOnly) continue;
            var allowed=!grant.Paused && new GroupRosterRepository(db).LocalGroupRoster(link,grant).Active && link.Remote.Active && Available(link.RemoteQuota);
            foreach(var m in GroupRosterRepository.GroupMembers(link).Where(m=>m.Window!=InboxItem.ChatUser))
                yield return new(link.Topic,m.Key,m.Name,m.User,m.Online,m.Activity,allowed);
        }
    }
}
