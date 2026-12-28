using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeChat()
    {
        InitializeChatTraces();
        Exec("""
        CREATE TABLE IF NOT EXISTS chat_post(
            id TEXT PRIMARY KEY, topic TEXT NOT NULL, source TEXT NOT NULL, sender TEXT NOT NULL,
            project TEXT NOT NULL, body TEXT NOT NULL, files TEXT NOT NULL, reply_to TEXT,
            created_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now'))
        );
        CREATE INDEX IF NOT EXISTS chat_post_topic ON chat_post(topic,created_at);
        CREATE INDEX IF NOT EXISTS chat_post_page ON chat_post(topic,created_at,id);
        CREATE TABLE IF NOT EXISTS chat_delivery(
            id TEXT PRIMARY KEY, post TEXT NOT NULL, topic TEXT NOT NULL,
            target TEXT NOT NULL, name TEXT NOT NULL, remote INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS chat_delivery_post ON chat_delivery(post);
        CREATE INDEX IF NOT EXISTS chat_delivery_topic ON chat_delivery(topic,post);
        CREATE TABLE IF NOT EXISTS chat_group_link(
            first TEXT NOT NULL,second TEXT NOT NULL,PRIMARY KEY(first,second),CHECK(first<second)
        );
        """);
        if (!Read("PRAGMA table_info(chat_post)",row=>row.GetString(1)).Contains("request_id"))
            Exec("ALTER TABLE chat_post ADD COLUMN request_id TEXT");
        if (!Read("PRAGMA table_info(chat_post)",row=>row.GetString(1)).Contains("forwarded_from"))
            Exec("ALTER TABLE chat_post ADD COLUMN forwarded_from TEXT");
        Exec("CREATE UNIQUE INDEX IF NOT EXISTS chat_post_request ON chat_post(topic,source,request_id) WHERE request_id IS NOT NULL");
        if (!Read("PRAGMA table_info(chat_post)",row=>row.GetString(1)).Contains("dispatch_request"))
            Exec("ALTER TABLE chat_post ADD COLUMN dispatch_request TEXT");
        InitializeAlerts();
        InitializeChatLinkMembers();
        InitializePeerChat();
    }

    internal ChatLink[] ChatLinks(string id) =>
        ReadSnapshot(() => new ChatRouteRepository(Db).ChatLinks(id));

    internal void SetChatLink(string from,string to,bool enabled) =>
        Atomic(() => new ChatRouteRepository(Db).SetChatLink(from, to, enabled));

    internal bool CanContact(AgentWindow source, AgentWindow target) =>
        ReadSnapshot(() => new ChatRouteRepository(Db).CanContact(source, target));

    private void RequireGroupRoute(AgentWindow source, AgentWindow target) =>
        ReadSnapshot(() => new ChatRouteRepository(Db).RequireGroupRoute(source, target));

    internal AgentWindow ExternalLeader(string topicId, string? expected = null) =>
        ReadSnapshot(() => new ChatRouteRepository(Db).ExternalLeader(topicId, expected));

    private void RequireExternalLeader(AgentWindow window) =>
        ReadSnapshot(() => new ChatRouteRepository(Db).RequireExternalLeader(window));

    internal AgentWindow ExternalSender(string remote, string? topicId, string? windowId = null) =>
        ReadSnapshot(() => new ChatRouteRepository(Db).ExternalSender(remote, topicId, windowId));

    internal void RequireUserRemote(string remote, string dispatch) =>
        ReadSnapshot(() => new ChatRouteRepository(Db).RequireUserRemote(remote, dispatch));

    internal void UpdateTeamContext(string grant, bool changeGoal, string? goal, TeamRoleEdit[] roles) =>
        Atomic(() => new ChatRouteRepository(Db).UpdateTeamContext(grant, changeGoal, goal, roles));

    private void SaveChat(string id, ChatPostRepository.ChatOrigin source, string body, string[] attachments, string? replyTo = null, string? requestId = null,
        string? forwardedFrom = null) =>
        Atomic(() => new ChatPostRepository(Db).SaveChat(id, source, body, attachments, replyTo, requestId, forwardedFrom));

    private void LinkChat(string id, string post, string topic, string target, string name, bool remote = false) =>
        Atomic(() => new ChatPostRepository(Db).LinkChat(id, post, topic, target, name, remote));

    internal const int ChatUploadLimit = 200 * 1024 * 1024;

    internal const int TemporaryChatLimit = 1024 * 1024 * 1024;

    internal string? UserChatRequest(string topic,string requestId) =>
        ReadSnapshot(() => new ChatPostRepository(Db).UserChatRequest(topic, requestId));

    private string DeliverLocalChat(string post,ChatPostRepository.ChatOrigin source,AgentWindow target,string text,IReadOnlyList<string> attachments,
        string? hint,List<string> created,IReadOnlyList<string>? uploaded=null,string? replyPolicy=null) =>
        Atomic(() => new ChatDispatchRepository(Db).DeliverLocalChat(post, source, target, text, attachments, hint, created, uploaded, replyPolicy));

    internal string PostUserChat(string topicId, ChatInput input, ChatUpload[] uploads,ChatForwardSource? forwarded=null,long? reusedExpiry=null,Action? validateDispatch=null)
    {
        string body = forwarded?.Text ?? (string.IsNullOrWhiteSpace(input.Text) && ((input.Files?.Length ?? 0) + uploads.Length > 0)
            ? "发送了附件" : WorkbenchInput.Text(input.Text,"消息",120_000));
        string[] targets = (input.Targets ?? []).Select(WorkbenchInput.Id).Distinct().ToArray();
        string[] files = input.Files ?? [];
        if (targets.Length > 50 || files.Length + uploads.Length > 20) throw new WorkbenchError("每条消息最多 50 位收件人及 20 个附件");
        long uploadedBytes=uploads.Sum(file=>file.Content.Length);
        if (uploadedBytes > (input.Temporary?TemporaryChatLimit:ChatUploadLimit))
            throw new WorkbenchError("普通附件上限 200 MiB。请确认使用临时传输，单条临时附件上限 1 GiB。");
        string? requestId=input.RequestId==null ? null : WorkbenchInput.Id(input.RequestId);
        string? AlreadySent() => requestId==null ? null : UserChatRequest(topicId,requestId);
        if (AlreadySent() is { } existing) return existing;
        string post = Guid.NewGuid().ToString("N");
        string? duplicate=null;
        var created = new List<string>();
        bool retained=false;
        using var uploadReservation = uploads.Length == 0 ? null : new CacheRepository.ChatUploadReservation(ChatUploadDirectory(post));
        try
        {
            if (Topic(topicId).Status != "active") throw new WorkbenchError("请先重新打开这个话题",WorkbenchFailure.Conflict);
            string[] uploaded = uploads.Select((file,index) => WriteChatUpload(post,file,index,created)).ToArray();
            Atomic(() =>
            {
                validateDispatch?.Invoke();
                duplicate=AlreadySent();
                if (duplicate!=null) return;
                var topic = Topic(topicId);
                if (topic.Status != "active") throw new WorkbenchError("请先重新打开这个话题",WorkbenchFailure.Conflict);
                var source = new ChatPostRepository.ChatOrigin(InboxItem.ChatUser,"工作台用户",topic.Id,RegisteredProject(topic.Project));
                string[] attachments = files.Select(file => ProjectFolders.Attachment(source.Project,file)).Distinct(ProjectFolders.Comparer).ToArray();
                if (reusedExpiry<=DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw ChatDispatchRepository.MissingChatFile();
                if (forwarded?.ExpiresAt<=DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    throw new WorkbenchError("原消息的临时附件已过期",WorkbenchFailure.Conflict);
                if (input.ReplyTo is string parent && !ChatRecords(topicId,null,parent,1).Any())
                    throw new WorkbenchError("原消息不在当前小组",WorkbenchFailure.Forbidden);
                SaveChat(post,source,body,[..attachments,..uploaded],replyTo:input.ReplyTo,requestId:requestId,forwardedFrom:forwarded?.Id);
                if (input.Temporary && uploads.Length>0)
                    SetSetting("chat_temp."+post,(forwarded?.ExpiresAt??reusedExpiry??DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds())
                        .ToString(System.Globalization.CultureInfo.InvariantCulture));
                var deliveryBody=input.AnswerChoice ? AnswerQuestion(topicId,input,targets,body) : body;
                DispatchRecipients(topic,post,source,input,targets,deliveryBody,attachments,uploaded,created);
            });
            retained=duplicate==null;
            return duplicate??post;
        }
        finally
        {
            if (!retained)
            {
                foreach (string path in created) File.Delete(path);
                string folder = ChatUploadDirectory(post);
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
        }
    }

    private string ChatUploadDirectory(string post) =>
        ReadSnapshot(() => new ChatUploadRepository(Db).ChatUploadDirectory(post));

    private bool ChatUploadPath(string post,string path) =>
        ReadSnapshot(() => new ChatUploadRepository(Db).ChatUploadPath(post, path));

    private string WriteChatUpload(string post,ChatUpload upload,int index,List<string> created) =>
        ReadSnapshot(() => new ChatUploadRepository(Db).WriteChatUpload(post, upload, index, created));

    internal InboxItem[] PostAgentChat(string grant, string[] targets, string body, string[] files, string? document,
        string? hint, bool allMembers, string[] external, bool supersede = false, string? replyPolicy = null)
    {
        if (targets.Length > 50 || external.Length > 50) throw new WorkbenchError("收件人超过 50 位");
        var created = new List<string>();
        var deliveries = new List<InboxItem>();
        string post = Guid.NewGuid().ToString("N");
        try
        {
            Atomic(() =>
            {
                var source = Caller(grant);
                if (DedicatedReader(source.Id)) throw new WorkbenchError("专用审阅 Agent 仅可回复当前来信",WorkbenchFailure.Forbidden);
                var topic = Topic(source.TopicId);
                if (topic.Status != "active") throw new WorkbenchError("请先重新打开这个话题");
                if (allMembers) RequireBroadcastLeader(source);
                var allowed = RemoteRecipients(topic.Id,source.Id).ToDictionary(r => r.Id);
                if (allMembers)
                    allowed = allowed.Where(r => r.Value.TeamMember).ToDictionary();
                var groups=GroupRecipients(topic.Id,source.Id).ToDictionary(member=>member.Key);
                var designatedGroups=targets.Select(GroupDispatchRepository.GroupAddress).Where(groups.ContainsKey).Distinct().ToArray();
                if (designatedGroups.Length>0 && files.Length>0 && !AttachmentPermission(source.Id))
                    throw new WorkbenchError("请由用户发送附件，或先为此 Agent 授权文件发送");
                var addresses = targets.Where(address=>!groups.ContainsKey(GroupDispatchRepository.GroupAddress(address)))
                    .Select(address => (Address:address, Remote:RemoteAddress(source,address))).ToArray();
                var requestedRemote = external.Concat(addresses.Where(item => item.Remote != null).Select(item => item.Remote!.Id)).Distinct().ToArray();
                if (requestedRemote.Any(id => !allowed.ContainsKey(id)))
                    throw new WorkbenchError("请选择当前话题已授权的外部 Agent",WorkbenchFailure.Forbidden);
                if (requestedRemote.Length != 0 && files.Length != 0)
                    throw new WorkbenchError("跨端附件请使用 document 或 send_peer_files");
                var local = allMembers ? Windows().Where(a => a.TopicId == topic.Id && a.Id != source.Id).ToArray()
                    : addresses.Where(item => item.Remote == null).Select(item => Recipient(source,item.Address)).DistinctBy(a => a.Id).ToArray();
                foreach (var agent in local) RequireGroupRoute(source,agent);
                if (local.Length + requestedRemote.Length + designatedGroups.Length == 0) throw new WorkbenchError("请选择收件 Agent");
                var origin = ChatPostRepository.ChatOrigin.From(source);
                string[] attachments = files.Select(file => ProjectFolders.Attachment(source.Project,file)).ToArray();
                string? path = document == null ? null : HandoffRepository.ProjectMarkdown(source.Project,topic.Folder,document);
                SaveChat(post,origin,body,path == null ? attachments : [path,..attachments]);
                foreach (var agent in local)
                {
                    var item = EnqueueLocal(origin,agent,body,attachments,hint,path,supersede,null,true,created,replyPolicy:replyPolicy);
                    LinkChat(item.Id,post,agent.TopicId,agent.Id,agent.Name);
                    deliveries.Add(item);
                }
                foreach (string id in requestedRemote)
                    deliveries.Add(QueueFederatedChat(source,allowed[id],body,path,hint,post,supersede,replyPolicy));
                foreach (string id in designatedGroups)
                    deliveries.Add(QueueGroupMessage(groups[id],origin,post,body,path==null?attachments:[path,..attachments],
                        expectsReply:(replyPolicy ?? (hint!=null?"result_only":"none"))!="none",supersede:supersede,replyPolicy:replyPolicy));
            });
            return deliveries.ToArray();
        }
        catch
        {
            foreach (string path in created) File.Delete(path);
            throw;
        }
    }

    internal InboxItem PostToUserChat(string grant, string? reference, string body, string[] files, string? document, bool final,
        bool sameTopicOnly = false) =>
        Atomic(() => new ChatDispatchRepository(Db).PostToUserChat(grant, reference, body, files, document, final, sameTopicOnly));
}
