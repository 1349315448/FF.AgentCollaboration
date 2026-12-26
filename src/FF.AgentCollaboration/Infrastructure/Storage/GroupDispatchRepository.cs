using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class GroupDispatchRepository(StoreSession db)
{
    internal static string GroupAddress(string address) => address.TrimStart('@');

    internal GroupRouteMember? ResolveGroupRecipient(AgentWindow actor,string address)
    {
        string target=GroupAddress(address);
        return new GroupRosterRepository(db).GroupRecipients(actor.TopicId,actor.Id)
            .SingleOrDefault(member=>member.Key==target);
    }

    internal InboxItem QueueGroupMessage(GroupRouteMember target,ChatPostRepository.ChatOrigin actor,string post,string text,
        string[] paths,string? replyTo=null,bool expectsReply=false,bool? final=null,bool supersede=false,bool temporary=false,string? replyPolicy=null)
    {
        var link=new GroupRosterRepository(db).Group(target.Link);
        var grant=new PeerAccessRepository(db).Grant(link.Id);
        var roster=new GroupRosterRepository(db).LocalGroupRoster(link,grant);
        if (link.Remote.RepliesOnly && replyTo==null)
            throw new WorkbenchError("对方尚未开放成员，仅可回复原消息",WorkbenchFailure.Forbidden);
        if (!roster.Active || link.RemoteStatus!="approved" || !link.Remote.Active ||
            (actor.Id!=InboxItem.ChatUser && !roster.Members.Any(member=>member.Id==actor.Id)))
            throw new WorkbenchError("当前成员没有此小组的协作权限",WorkbenchFailure.Forbidden);
        string? recipient=target.Window==InboxItem.ChatUser?null:target.Window;
        if (recipient!=null && !link.Remote.Members.Any(member=>member.Id==recipient))
            throw new WorkbenchError("此成员已不参与常驻协作",WorkbenchFailure.Forbidden);
        if (paths.Length>0 && !link.RemoteUpload) throw new WorkbenchError("对端未开放附件接收",WorkbenchFailure.Forbidden);
        text=WorkbenchInput.Text(text,"跨端消息",8000);
        string id=Guid.NewGuid().ToString("N");
        if (supersede)
        {
            db.Exec("""
                UPDATE fed_group_mail SET delivery='superseded'
                WHERE link=$p0 AND incoming=0 AND sender IS $p1 AND target IS $p2 AND delivery='pending'
                  AND checked=0 AND json_extract(packet,'$.replyTo') IS NULL
                """,link.Id,actor.Id==InboxItem.ChatUser?null:actor.Id,recipient);
            db.Exec("""
                DELETE FROM fed_send_file WHERE dispatch IN (
                    SELECT id FROM fed_group_mail WHERE link=$p0 AND delivery='superseded'
                )
                """,link.Id);
        }
        var files=new GroupFileRepository(db).QueueGroupFiles(id,post,paths,temporary);
        var packet=new GroupPacket(id,actor.Id==InboxItem.ChatUser?null:actor.Id,recipient,text,replyTo,expectsReply,final,files,replyPolicy);
        db.Exec("""
            INSERT INTO fed_group_mail(id,link,post,incoming,packet,target,sender,delivery)
            VALUES($p0,$p1,$p2,0,$p3,$p4,$p5,'pending')
            """,id,link.Id,post,GroupRosterRepository.GroupEncode(packet),packet.Recipient,packet.Sender);
        new ChatPostRepository(db).LinkChat(id,post,link.Topic,target.Key,target.Name,true);
        return new(id,target.Key,actor.Name,text,paths,null,null,"queued");
    }

    internal InboxItem? SendGroupCollaboration(string caller,string address,string text,string[] files,string? document,
        string? hint,bool supersede,string? replyTo,bool? final,string? replyPolicy)
    {
        var actor=new WindowRepository(db).Caller(caller);
        string key=GroupAddress(address);
        var target=ResolveGroupRecipient(actor,address);
        bool replyAddress=key.StartsWith("reply-",StringComparison.Ordinal);
        string? reference=replyTo ?? (replyAddress?key[6..]:null);
        if (reference!=null && (reference.Length is not (8 or 32) || !reference.All(char.IsAsciiHexDigit)))
            throw new WorkbenchError("请提供原消息的 8 位或完整编号");
        var original=reference==null?default:db.Read("""
            SELECT mail.id,mail.link,mail.post,mail.sender,mail.inbox FROM fed_group_mail mail
            JOIN inbox i ON i.id=mail.inbox WHERE mail.incoming=1 AND i.target=$p0 AND mail.inbox GLOB $p1 LIMIT 2
            """,r=>(Id:r.GetString(0),Link:r.GetString(1),Post:r.GetString(2),Sender:Optional(r,3),Inbox:r.GetString(4)),
            actor.Id,WorkbenchInput.Text(reference,"原消息编号",32).ToLowerInvariant()+(reference.Length==8?"*":"")).SingleOrDefault();
        if (original.Id==null && target==null) return null;
        if (original.Id==null && reference!=null) throw new WorkbenchError("找不到对应的跨端来信",WorkbenchFailure.Forbidden);
        if (new PeerAccessRepository(db).DedicatedReader(actor.Id)) throw new WorkbenchError("专用审阅终端仅可回复原审阅任务",WorkbenchFailure.Forbidden);
        if (files.Length!=0 && !new PeerAttachmentRepository(db).AttachmentPermission(actor.Id))
            throw new WorkbenchError("请由用户发送附件，或先为此 Agent 授权文件发送");
        var topic=new TopicRepository(db).Topic(actor.TopicId);
        string[] paths=files.Select(path=>ProjectFolders.Attachment(actor.Project,path)).ToArray();
        if (document!=null) paths=[HandoffRepository.ProjectMarkdown(actor.Project,topic.Folder,document),..paths];
        var origin=ChatPostRepository.ChatOrigin.From(actor);
        string post=Guid.NewGuid().ToString("N");
        InboxItem? result=null;
        if (original.Id!=null)
        {
            var task=new TaskReceiptRepository(db).ReceivedTaskFor(actor.Id,original.Inbox);
            var link=new GroupRosterRepository(db).Group(original.Link);
            var replyTarget=GroupRosterRepository.GroupMemberTarget(link,original.Sender);
            if ((!replyAddress && target?.Key!=replyTarget.Key) || (replyAddress && key[6..]!=original.Inbox))
                throw new WorkbenchError("回信目标须对应原来信",WorkbenchFailure.Forbidden);
            new ChatPostRepository(db).SaveChat(post,origin,text,paths,original.Post);
            if (task.ExpectsReply) new TaskReceiptRepository(db).RecordTaskReply(task,final??true);
            result=QueueGroupMessage(replyTarget,origin,post,text,paths,original.Id,final:final??true,replyPolicy:replyPolicy);
        }
        else
        {
            new ChatPostRepository(db).SaveChat(post,origin,text,paths);
            result=QueueGroupMessage(target!,origin,post,text,paths,expectsReply:(replyPolicy ?? (hint!=null?"result_only":"none"))!="none",supersede:supersede,replyPolicy:replyPolicy);
        }
        return result;
    }
}
