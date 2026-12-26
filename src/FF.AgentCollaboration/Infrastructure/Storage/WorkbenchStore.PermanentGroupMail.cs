using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal GroupRouteMember? ResolveGroupRecipient(AgentWindow actor,string address) =>
        ReadSnapshot(() => new GroupDispatchRepository(Db).ResolveGroupRecipient(actor, address));

    private InboxItem QueueGroupMessage(GroupRouteMember target,ChatPostRepository.ChatOrigin actor,string post,string text,
        string[] paths,string? replyTo=null,bool expectsReply=false,bool? final=null,bool supersede=false,bool temporary=false,string? replyPolicy=null) =>
        Atomic(() => new GroupDispatchRepository(Db).QueueGroupMessage(target, actor, post, text, paths, replyTo, expectsReply, final, supersede, temporary, replyPolicy));

    internal InboxItem? SendGroupCollaboration(string caller,string address,string text,string[] files,string? document,
        string? hint,bool supersede,string? replyTo,bool? final,string? replyPolicy) =>
        Atomic(() => new GroupDispatchRepository(Db).SendGroupCollaboration(caller, address, text, files, document, hint, supersede, replyTo, final, replyPolicy));

    private GroupReceipt ReceiveGroupMessage(GroupRosterRepository.GroupLink link,GroupPacket packet) =>
        Atomic(() => new GroupMailRepository(Db).ReceiveGroupMessage(link, packet));

    private GroupReceipt[] GroupReceipts(string link,string[] ids) =>
        ReadSnapshot(() => new GroupReceiptRepository(Db).GroupReceipts(link, ids));

    private GroupPacket? GroupQueued(GroupRosterRepository.GroupLink link,GroupRoster local) =>
        Atomic(() => new GroupReceiptRepository(Db).GroupQueued(link, local));

    private string[] GroupTracking(string link) =>
        Atomic(() => new GroupReceiptRepository(Db).GroupTracking(link));

    private bool ApplyGroupReceipts(string link,GroupReceipt[] receipts) =>
        Atomic(() => new GroupReceiptRepository(Db).ApplyGroupReceipts(link, receipts));

    internal void CheckGroupUpload(string id,string token,string node,GroupFileRoute route) =>
        ReadSnapshot(() => new GroupFileRepository(Db).CheckGroupUpload(id, token, node, route));

    internal void StageGroupUpload(string id,GroupFileRoute route,string file) =>
        Atomic(() => new GroupFileRepository(Db).StageGroupUpload(id, route, file));

    internal Stream OpenGroupFile(string id,byte[]? legacyContent) =>
        ReadSnapshot(() => new GroupFileRepository(Db).OpenGroupFile(id, legacyContent));

    private void CleanGroupOutbox() =>
        ReadSnapshot(() => new GroupFileRepository(Db).CleanGroupOutbox());

    internal (string Name,Stream Content,bool Temporary) GroupOutboundFile(string id,string token,string node,string file) =>
        ReadSnapshot(() => new GroupFileRepository(Db).GroupOutboundFile(id, token, node, file));
}
