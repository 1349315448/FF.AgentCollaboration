using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal static class AgentOperations
{
    internal static IEnumerable<AgentWindow> TopicMembers(WorkbenchStore db,string topicId,bool all=false) =>
        db.Windows().Where(a=>all || a.TopicId==topicId);

    private static readonly JsonSerializerOptions KnowledgeJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions TeamInputJson = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private static readonly HttpClient Notifications = new(new SocketsHttpHandler { AllowAutoRedirect=false, UseProxy=false })
        { Timeout = TimeSpan.FromMilliseconds(500) };
    private static readonly HttpClient Updates = new(new SocketsHttpHandler { AllowAutoRedirect=false, UseProxy=false })
        { Timeout=TimeSpan.FromSeconds(12) };

    internal static AgentWindow Caller(WorkbenchStore state, string grant)
    {
        var window = state.Caller(grant);
        return window.IsLeader && state.DedicatedReader(window.Id) ? window with { IsLeader = false } : window;
    }

    internal static AgentReply Call(string root, string grant, string name, JsonNode input, int? port)
    {
        using var state = new WorkbenchStore(root);
        var caller = Caller(state, grant);
        string body=CallCore(state,caller,grant,name,input,port);
        return DeliveryInbox.Describe(state,caller.Id,body,DeliveryInbox.IsTextCommand(name));
    }

    private static string CallCore(WorkbenchStore state, AgentWindow caller, string grant, string name, JsonNode input, int? port)
    {
        if (name==CollaborationTools.FinishTopic || name==CollaborationTools.Send && (input["cancel"]!=null || input["resend"]!=null))
            if(state.DedicatedReader(caller.Id)) throw new WorkbenchError("专用审阅会话不支持该操作",WorkbenchFailure.Forbidden);
        switch (name)
        {
            case CollaborationTools.RequestUserConfirmation:
                var confirmation = input.Deserialize<UserConfirmationRequest>(KnowledgeJson)
                    ?? throw new WorkbenchError("缺少确认卡片参数");
                var requestId = CompliancePolicy.CheckCardRequestId(confirmation.RequestId);
                CompliancePolicy.RequireCardSecrets(confirmation);
                // Kind-specific builders reconstruct the card. Preserve the same validated warning for all of them.
                var riskNote = string.IsNullOrWhiteSpace(confirmation.RiskNote)
                    ? null : CompliancePolicy.CheckCardText("riskNote",confirmation.RiskNote,1000);
                string? requestHash = requestId == null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    JsonSerializer.SerializeToUtf8Bytes(new {
                        project = state.LogicalProject(caller.Project),
                        request = confirmation with { RequestId = null, RiskNote = riskNote }
                    }, KnowledgeJson)));
                var (cardId, cardStatus, reused) = state.RequestUserConfirmation(grant,requestId,requestHash,
                    (window,_) => {
                        if (confirmation.Kind == "secret_create" && confirmation.PluginId == null)
                            SecretVault.RequireAgent(state,window,manage:true);
                    },
                    (window,project,confirmationId)=>(confirmation.Kind switch {
                    "secret_create" => SecretVault.SecretCard(state,window,confirmation),
                    "schedule_create" => TaskSchedulerService.Card(state,window,confirmation),
                    "plugin_install" or "plugin_uninstall" or "plugin_grant" => PluginService.Card(state,window,confirmation,confirmationId),
                    _ => ConfirmationExecution.Validate(confirmation,project)
                }) with { RiskNote = riskNote });
                return reused
                    ? JsonSerializer.Serialize(new { id = cardId, status = cardStatus, reused = true })
                    : JsonSerializer.Serialize(new { id = cardId, status = cardStatus });
            case CollaborationTools.ListSecrets:
                return JsonSerializer.Serialize(SecretVault.AgentCatalog(state,caller),KnowledgeJson);
            case CollaborationTools.ListSchedules:
                return JsonSerializer.Serialize(TaskSchedulerService.AgentCatalog(state,caller),KnowledgeJson);
            case CollaborationTools.ListTopicChat:
                return JsonSerializer.Serialize(state.ListTopicChat(grant,input.Deserialize<TopicChatQuery>(KnowledgeJson)!),KnowledgeJson);
            case CollaborationTools.ListPlugins:
                return JsonSerializer.Serialize(PluginService.AgentCatalog(state,caller),KnowledgeJson);
            case CollaborationTools.WorkbenchUpdate:
                if(port==null || state.DedicatedReader(caller.Id))
                    throw new WorkbenchError("当前终端没有工作台更新通道",WorkbenchFailure.Forbidden);
                using(var request=new HttpRequestMessage(HttpMethod.Post,$"http://127.0.0.1:{port}/api/updates/agent"))
                {
                    request.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",grant);
                    request.Content=System.Net.Http.Json.JsonContent.Create(input);
                    using var response=Updates.Send(request);
                    string body=response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if(!response.IsSuccessStatusCode)
                    {
                        var failure=response.StatusCode switch {
                            HttpStatusCode.BadRequest => WorkbenchFailure.InvalidInput,
                            HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => WorkbenchFailure.Forbidden,
                            HttpStatusCode.NotFound => WorkbenchFailure.NotFound,
                            HttpStatusCode.Conflict => WorkbenchFailure.Conflict,
                            _ => WorkbenchFailure.Unavailable
                        };
                        throw new WorkbenchError(body.Length==0 ? "更新请求失败" : (string?)JsonNode.Parse(body)?["error"] ?? "更新请求失败",failure);
                    }
                    return body;
                }
            case CollaborationTools.ContinueSession:
                if (state.DedicatedReader(caller.Id))
                    throw new WorkbenchError("专用审阅会话不能自动接续",WorkbenchFailure.Forbidden);
                decimal? usage=(decimal?)input["usagePercent"];
                string? compaction=(string?)input["nativeCompaction"];
                if (usage is <0 or >100 || compaction is not (null or "untried" or "compacted" or "failed" or "unavailable" or "context_limit"))
                    throw new WorkbenchError("请填写当前 CLI 实际观察到的上下文用量");
                string? rawSummary=(string?)input["summary"];
                string? sessionTitle=string.IsNullOrWhiteSpace((string?)input["title"]) ? null : WorkbenchInput.Text((string?)input["title"],"新会话标题",120);
                string? knowledgePath=(string?)input["knowledgePath"];
                if (knowledgePath!=null)
                {
                    var checkpoint=WorkbenchKnowledgeService.Read(state,state.LogicalProject(caller.Project),knowledgePath,caller);
                    if (checkpoint.Frontmatter.Scope!="agent" || checkpoint.Frontmatter.AgentId!=caller.Id)
                        throw new WorkbenchError("请提供自己的知识库交接记录",WorkbenchFailure.Forbidden);
                    knowledgePath=checkpoint.Path;
                }
                var (contStatus, contId) = state.ScheduleSessionContinuation(grant,usage,compaction,rawSummary,knowledgePath,sessionTitle);
                return contId == null
                    ? JsonSerializer.Serialize(new { status = contStatus })
                    : JsonSerializer.Serialize(new { id = contId, status = contStatus });
            case CollaborationTools.ResumeAfterRestart:
                return JsonSerializer.Serialize(new { id=state.SaveRestartTask(grant,WorkbenchInput.Text((string?)input["message"],"恢复任务",4000)),
                    status="awaiting_restart" });
            case CollaborationTools.SendPeerFiles:
                if (input["files"] is not JsonArray attachments) throw new WorkbenchError("请选择要发送的项目附件");
                return JsonSerializer.Serialize(state.QueuePeerAttachments(grant, (string?)input["target"], (string?)input["message"],
                    (string?)input["attachTo"], attachments.Select(item => (string?)item ?? "").ToArray()));
            case CollaborationTools.ShowExternalApproval:
                state.ShowExternalApproval(grant, WorkbenchInput.Id((string?)input["applicationId"]));
                return """{"status":"awaiting_user"}""";
            case CollaborationTools.ReportTask:
                var status=state.ReportTask(grant,WorkbenchInput.Text((string?)input["messageId"],"MSG_ID",32),WorkbenchInput.Text((string?)input["status"],"协作状态",16));
                return JsonSerializer.Serialize(new {status});
            case CollaborationTools.ReadSkill:
                return CollaborationSkill.Read((string?)input["topic"]);
            case CollaborationTools.CreateTopicCache:
            case CollaborationTools.ReleaseTopicCache:
                return JsonSerializer.Serialize(TopicCache.Manage(state,caller,name,input),KnowledgeJson);
            case CollaborationTools.ReadProjectSkill:
                return ProjectSkills.Read(state,caller,WorkbenchInput.Text((string?)input["key"],"项目技能",160));
            case CollaborationTools.ReadTeamSkill:
                return CollaborationSkill.ReadTeam(caller.IsLeader);
            case CollaborationTools.ReadDevelopmentSkill:
                return CollaborationSkill.ReadDevelopment((string?)input["kind"],(string?)input["topic"]);
            case CollaborationTools.ReadKnowledgeSkill:
                return CollaborationSkill.ReadFile(PlatformSkill.Knowledge);
            case CollaborationTools.KnowledgeSearch:
                return JsonSerializer.Serialize(WorkbenchKnowledgeService.Search(state, state.LogicalProject(caller.Project),
                    input.Deserialize<KnowledgeQuery>(KnowledgeJson)!, caller), KnowledgeJson);
            case CollaborationTools.KnowledgeRead:
                return JsonSerializer.Serialize(WorkbenchKnowledgeService.Read(state, state.LogicalProject(caller.Project),
                    WorkbenchInput.Text((string?)input["path"], "知识库路径", 512), caller), KnowledgeJson);
            case CollaborationTools.KnowledgeCreate:
                var record = WorkbenchKnowledgeService.Write(state, state.LogicalProject(caller.Project),
                    input.Deserialize<KnowledgeWrite>(KnowledgeJson)!, caller, grant, createRecord: true);
                return JsonSerializer.Serialize(new { record.Path, record.Frontmatter.Id, record.Frontmatter.Created, record.Version }, KnowledgeJson);
            case CollaborationTools.KnowledgeWrite:
                return JsonSerializer.Serialize(WorkbenchKnowledgeService.Write(state, state.LogicalProject(caller.Project),
                    input.Deserialize<KnowledgeWrite>(KnowledgeJson)!, caller, grant), KnowledgeJson);
            case CollaborationTools.KnowledgeTeam:
                return JsonSerializer.Serialize(WorkbenchKnowledgeService.TeamContext(state, caller), KnowledgeJson);
            case CollaborationTools.AvailableEngines:
                if (state.DedicatedReader(caller.Id))
                    throw new WorkbenchError("专用审阅会话不可查询本机引擎账号与模型", WorkbenchFailure.Forbidden);
                return JsonSerializer.Serialize(AvailableEngines(caller.Project, grant, port), KnowledgeJson);
            case CollaborationTools.ProposeTeam:
                var proposal = state.ProposeTeam(grant, input.Deserialize<TeamProposalInput>(TeamInputJson)
                    ?? throw new WorkbenchError("请填写团队提案"));
                return JsonSerializer.Serialize(new { proposalId = proposal.Id, status = "awaiting_user_confirmation", count = proposal.Members.Length });
            case CollaborationTools.ListWindows:
                if(state.DedicatedReader(caller.Id))
                    return state.CurrentPeerRequest(caller.Id) is string route
                        ? JsonSerializer.Serialize(new[]{new {name="@reply-"+route,online=true}}) : "[]";
                bool all = (bool?)input["allTopics"] == true;
                var topics = state.Topics().ToDictionary(t => t.Id, t => t.Name);
                var peers = TopicMembers(state,caller.TopicId,all).Where(a=>state.CanContact(caller,a));
                return JsonSerializer.Serialize(peers.Select(a =>
                {
                    var item = new Dictionary<string, object>
                    {
                        ["name"] = "@" + (a.TopicId == caller.TopicId ? "" : topics[a.TopicId] + "/") + a.Name,
                        ["online"] = a.Online
                    };
                    if (a.Role != null) item["role"] = a.Role;
                    if (a.IsLeader) item["leader"] = true;
                    if (all) item["topic"] = topics[a.TopicId];
                    if ((bool?)input["detail"] == true)
                    {
                        item["id"] = a.Id;
                        item["engine"] = a.Engine;
                        item["project"] = a.Project;
                    }
                    return item;
                }).Concat((all && caller.IsLeader ? state.RemoteRecipients(caller.TopicId,caller.Id) : []).Select(r =>
                {
                    var item = new Dictionary<string,object> { ["name"]="@"+r.AgentName, ["online"]=r.Online, ["id"]=r.Id, ["target"]=r.Id, ["node"]=r.NodeName };
                    if ((bool?)input["detail"]==true) { item["remote"]=true; item["teamMember"]=r.TeamMember; }
                    return item;
                }).Concat((all && caller.IsLeader ? state.ReturnContacts(caller.Id) : []).Select(c=>new Dictionary<string,object> {
                    ["name"]="@"+c.Name, ["online"]=c.Online, ["id"]=c.Id, ["target"]=c.Id, ["node"]=c.NodeName, ["returnContact"]=true
                })).Concat((all ? state.GroupRecipients(caller.TopicId,caller.Id) : []).Select(member=>new Dictionary<string,object> {
                    ["name"]="@"+member.Name,["id"]=member.Key,["target"]="@"+member.Key,["topic"]=member.Topic,
                    ["node"]=member.User,["engine"]=member.Engine??"",["online"]=member.Online,["leader"]=member.Leader,
                    ["remote"]=true,["permanentGroup"]=true
                }))));
            case CollaborationTools.UpdateTeam:
                state.UpdateTeamContext(grant,input.AsObject().ContainsKey("goal"),(string?)input["goal"],
                    input["roles"]?.Deserialize<TeamRoleEdit[]>(KnowledgeJson) ?? []);
                return "{\"status\":\"updated\"}";
            case CollaborationTools.SendLocal:
                return Queued(HandoffService.SendLocal(state,grant,(string?)input["target"],(string?)input["message"],
                    (string?)input["replyTo"],(bool?)input["finalReply"],(string?)input["replyPolicy"]));
            case CollaborationTools.Send:
                if (input["targets"] is JsonArray)
                {
                    if (input["target"] != null || input["cancel"] != null || input["resend"] != null || input["replyTo"] != null ||
                        input["finalReply"] != null || input["broadcast"] != null || input["externalTargets"] != null)
                        throw new WorkbenchError("targets 用于向选定成员发送一条新消息");
                    return JsonSerializer.Serialize(HandoffService.SendGroup(state,grant,input["targets"]!.Deserialize<string[]>()!,
                        (string?)input["message"],(string?)input["document"],input["files"]?.Deserialize<string[]>() ?? [],
                        ReturnHint(input),(bool?)input["supersedePrevious"] ?? false, (string?)input["replyPolicy"]),KnowledgeJson);
                }
                if ((bool?)input["broadcast"] == true)
                {
                    if (((string?)input["target"])?.Trim() != HandoffService.AllMembers)
                        throw new WorkbenchError("群发请指定 target=@全部");
                    if (input["cancel"] != null || input["resend"] != null || input["replyTo"] != null || input["finalReply"] != null)
                        throw new WorkbenchError("@全部 只用于发送新消息，请按独立消息编号回信、撤回或重发");
                    return JsonSerializer.Serialize(HandoffService.Broadcast(state, grant, (string?)input["message"],
                        (string?)input["document"], input["files"]?.Deserialize<string[]>() ?? [], ReturnHint(input),
                        input["externalTargets"]?.Deserialize<string[]>() ?? [], (string?)input["replyPolicy"]), KnowledgeJson);
                }
                if (input["externalTargets"] != null) throw new WorkbenchError("仅 @全部 支持指定外部组员");
                if (input.AsObject().ContainsKey("cancel"))
                {
                    if (input.AsObject().Any(p => p.Key is not ("cancel" or "target")))
                        throw new WorkbenchError("撤回时请只传 cancel，按目标撤回时另传 target");
                    string cancelled;
                    if (input["cancel"] is JsonValue option && option.TryGetValue<bool>(out var byTarget) && byTarget)
                        cancelled = state.Cancel(grant, null, WorkbenchInput.Text((string?)input["target"], "收件 Agent", 160));
                    else if (input["cancel"] is JsonValue token && token.TryGetValue<string>(out var id) && input["target"] == null)
                        cancelled = state.Cancel(grant, id, null);
                    else throw new WorkbenchError("请用 cancel=消息 ID 或 cancel=true 加 target 撤回");
                    return JsonSerializer.Serialize(new { id = cancelled, status = "cancelled" });
                }
                return Queued(HandoffService.Send(state, grant, (string?)input["target"], (string?)input["message"],
                    (string?)input["document"], (string?)input["resend"], input["files"]?.Deserialize<string[]>() ?? [], ReturnHint(input),
                    (bool?)input["supersedePrevious"] ?? true,(string?)input["replyTo"],(bool?)input["finalReply"],(string?)input["replyPolicy"]));
            case CollaborationTools.ReadDocument:
                if(state.DedicatedReader(caller.Id))
                    return state.ReadCurrentPeerDocument(grant,WorkbenchInput.Text((string?)input["pathOrId"],"交接文档",4096));
                return state.ReadDocument(grant, WorkbenchInput.Text((string?)input["pathOrId"], "交接文档", 4096));
            default:
                throw new WorkbenchError("未知协作工具");
        }
    }

    private static TeamEngineAvailability[] AvailableEngines(string project, string grant, int? port)
    {
        if (port is int localPort)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{localPort}/api/agent/engine-catalog");
            request.Headers.Add("X-FF-Window-Grant", grant);
            try
            {
                using var response = Notifications.Send(request);
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    throw new WorkbenchError("Agent 连接已失效或无法查询本机引擎", WorkbenchFailure.Forbidden);
                if (response.IsSuccessStatusCode && JsonSerializer.Deserialize<TeamEngineAvailability[]>(response.Content.ReadAsStream(), KnowledgeJson) is { } installed)
                    return installed;
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
            { /* 宿主尚未提供缓存时仍可检查本机已安装的 CLI。 */ }
        }
        return SessionCatalog.TeamEngines(project);
    }

    private static string? ReturnHint(JsonNode input) =>
        input["autoReturnHint"] is JsonValue value && value.TryGetValue<bool>(out var reply)
            ? reply.ToString() : (string?)input["autoReturnHint"];

    private static string Queued(InboxItem delivery)
    {
        string status = delivery.State == "delivered" ? "delivered" : "queued";
        if (delivery.QueueHint == null && delivery.ComplianceWarning == null)
            return JsonSerializer.Serialize(new { id = delivery.Id, status, document = delivery.Document });
        if (delivery.ComplianceWarning == null)
            return JsonSerializer.Serialize(new { id = delivery.Id, status = "queued", document = delivery.Document, hint = delivery.QueueHint });
        if (delivery.QueueHint == null)
            return JsonSerializer.Serialize(new { id = delivery.Id, status, document = delivery.Document, warning = delivery.ComplianceWarning });
        return JsonSerializer.Serialize(new { id = delivery.Id, status = "queued", document = delivery.Document, hint = delivery.QueueHint, warning = delivery.ComplianceWarning });
    }
}
