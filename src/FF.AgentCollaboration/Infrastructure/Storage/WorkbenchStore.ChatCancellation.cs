using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal ChatCancelResult CancelUserChat(string topic,string post)
    {
        ChatCancelResult result=null!;
        Atomic(() =>
        {
            var message=Read("""
                SELECT source,EXISTS(SELECT 1 FROM user_confirmations WHERE id=$p0)
                    OR EXISTS(SELECT 1 FROM update_authorization WHERE post=$p0)
                FROM chat_post WHERE id=$p0 AND topic=$p1
                AND NOT EXISTS(SELECT 1 FROM fed_group_mail WHERE id=$p0 AND incoming=1)
                """,r=>new {Source=r.GetString(0),Card=r.GetBoolean(1)},post,topic).SingleOrDefault();
            if (message==null) throw new WorkbenchError("当前小组没有这条消息",WorkbenchFailure.NotFound);
            if (message.Source!=InboxItem.ChatUser || message.Card)
                throw new WorkbenchError("只能撤回自己发送的普通群聊消息",WorkbenchFailure.Forbidden);

            // A group post may also address a linked local topic. Bind by receipt and target.
            int count=Exec("""
                UPDATE inbox SET state='cancelled',acknowledged=1,wake_requested=0,stalled_reason=NULL
                FROM chat_delivery d
                WHERE d.post=$p0 AND d.remote=0 AND inbox.id=d.id AND inbox.target=d.target
                  AND source=$p1 AND state='pending' AND acknowledged=0
                  AND coalesce(native_offer,'') NOT IN ('claimed','cli-queued','pty-pointer')
                """,post,InboxItem.ChatUser);
            var remote=Read("""
                UPDATE fed_group_mail SET delivery='cancelled'
                WHERE post=$p0 AND incoming=0 AND sender IS NULL AND delivery='pending' AND checked=0
                  AND id IN (SELECT id FROM chat_delivery WHERE post=$p0 AND topic=$p1 AND remote=1)
                RETURNING id
                """,r=>r.GetString(0),post,topic);
            foreach (var id in remote) Exec("DELETE FROM fed_send_file WHERE dispatch=$p0",id);
            count+=remote.Count;

            var receipts=Receipts(post,topic,topic);
            var skipped=receipts.Where(r=>r.Delivery!="cancelled").Select(r=>new ChatCancelSkip(r.Id,r.Target,
                r.Delivery switch {
                    "delivered" or "accepted" => "对方已接收",
                    "writing" => "正在投递",
                    "cli_queued" => "已进入 CLI 队列",
                    "pointer_sent" or "delivery_uncertain" => "已发出，尚未确认接收",
                    "pending" or "offered" => "投递已启动或当前通道不支持撤回",
                    _ => "当前状态不支持撤回"
                })).ToArray();
            string? error=receipts.Length==0 ? "这条消息没有可撤回的收件人" :
                count>0 || skipped.Length==0 ? null :
                skipped.Length==1 ? skipped[0].Reason+"，无法撤回" : "收件人均已接收或已开始投递，无法撤回";
            result=new(count,skipped,receipts,error);
        });
        return result;
    }
}
