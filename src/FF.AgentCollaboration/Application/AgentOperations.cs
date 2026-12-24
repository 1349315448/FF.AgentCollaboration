using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

using FF.AgentCollaboration.Presentation.McpServer;

namespace FF.AgentCollaboration.Application;

internal static class AgentOperations
{
    internal static IEnumerable<AgentWindow> TopicMembers(WorkbenchStore db,string topicId,bool all=false) =>
        db.Windows().Where(a=>all || a.TopicId==topicId);

    private static readonly object[] Definitions =
    [
        new
        {
            name = CollaborationTools.ListWindows, description = "List peers in this topic. Set allTopics=true for reachable peers in other groups, including local projects, with @group/name addresses. detail adds ID, engine and project.",
            inputSchema = new { type = "object", properties = new { detail = new { type = "boolean" }, allTopics = new { type = "boolean" } }, additionalProperties = false }
        },
        new
        {
            name = CollaborationTools.Send,
            description = "Send target + message. Share Markdown from your project or topic archive with document + a summary (up to 500 characters). To resend your own message unchanged, pass resend and optionally a new target.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    target = new { type = "string", description = "@name, @topic/name, window ID, or @全部 with broadcast=true for the current topic leader." },
                    targets = new { type = "array", items = new { type = "string" }, minItems = 1, maxItems = 50,
                        description = "Send one group message to selected recipients with independent receipts. Use this in place of target." },
                    broadcast = new { type = "boolean", description = "Set true only when the user explicitly requests notifying the whole current topic. Use target=@全部." },
                    externalTargets = new { type = "array", items = new { type = "string" }, description = "With @全部 only. Include the specified authorized external team members only when the user explicitly chooses them. Use IDs from kb-team-context." },
                    message = new { type = "string" },
                    document = new { type = "string", description = "Existing .md path in your project or your topic archive, shared in place." },
                    replyTo = new { type = "string", description = "Original MSG_ID when replying to a task. A linked reply is final unless finalReply is false." },
                    finalReply = new { type = "boolean", description = "With replyTo, set false for an interim acknowledgment and true for final results." },
                    resend = new { type = "string", description = "Original message ID. Omit message and document." },
                    supersedePrevious = new { type = "boolean", @default = true, description = "Replace your earlier pending or uncertain messages to this recipient. Set false for independent tasks." },
                    cancel = new { type = new[] { "string", "boolean" }, description = "Retract your own pending or uncertain message by its 8-hex MSG_ID or 32-hex message ID, or pass true with target to retract the latest eligible message." },
                    files = new { type = "array", items = new { type = "string" }, description = "Existing project files, up to 20 per message. Deliver user-facing artifacts to @工作台用户. Include replyTo for a group chat request; omit it for an original CLI request." },
                    replyPolicy = new { type = "string", @enum = new[] { "none", "result_only", "required" } },
                    autoReturnHint = new { type = new[] { "string", "boolean" }, description = "Optional instruction to return results. True asks the recipient to reply using send-to-agent." }
                },
                additionalProperties = false
            }
        },
        new
        {
            name = CollaborationTools.NotifyUserEmail, description = "Notify the user only when email is configured and no unlocked workbench page is online.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    kind = new { type = "string", @enum = new[] { "decision_needed", "confirmation_card", "task_completed", "blocked" } },
                    title = new { type = "string", maxLength = 120 }, summary = new { type = "string", maxLength = 1000 },
                    dedupeKey = new { type = "string", maxLength = 120 }
                },
                required = new[] { "kind", "title", "summary" }, additionalProperties = false
            }
        },
        new
        {
            name = CollaborationTools.RequestUserConfirmation, description = "Ask the workbench user to confirm one action in the current group chat. Approval cards can offer choices and return the selected choiceId.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    kind = new { type = "string", @enum = new[] { "approval", "local_command", "release_sign", "secret_create", "schedule_create",
                        "plugin_install", "plugin_uninstall", "plugin_grant" } },
                    title = new { type = "string", maxLength = 120 }, summary = new { type = "string", maxLength = 2000 },
                    details = new { type = "string", maxLength = 6000 }, command = new { type = "string", maxLength = 12000 },
                    workingDirectory = new { type = "string", maxLength = 4096 }, riskNote = new { type = "string", maxLength = 1000 },
                    confirmLabel = new { type = "string", maxLength = 24 }, rejectLabel = new { type = "string", maxLength = 24 },
                    payloadPath = new { type = "string", maxLength = 4096 }, expectedSha256 = new { type = "string", maxLength = 64 },
                    version = new { type = "string", maxLength = 80 }, keyName = new { type = "string", maxLength = 200 },
                    publicKeyPath = new { type = "string", maxLength = 4096 }, trustAnchorSha256 = new { type = "string", maxLength = 64 },
                    secretName = new { type = "string", maxLength = 64 }, secretScope = new { type = "string", @enum = new[] { "project", "global" } },
                    secretKind = new { type = "string", @enum = new[] { "text", "file" } },
                    pluginPath = new { type = "string", maxLength = 4096, description = "Existing plugin ZIP in this project, group archive or attachment." },
                    pluginId = new { type = "string", maxLength = 64 },
                    deleteData = new { type = "boolean", description = "Delete plugin data when uninstalling. Defaults to false." },
                    targetWindowId = new { type = "string", description = "Full ID of a writable local window in the current group. Defaults to yourself." },
                    schedule = new { type="object", properties=new {
                        name=new {type="string",maxLength=120}, target=new {type="string",description="Exact local Agent window ID in the current group."},
                        kind=new {type="string",@enum=new[] {"once","interval","cron"}}, message=new {type="string",maxLength=6000},
                        delaySeconds=new {type="integer",minimum=1}, runAt=new {type="string",description="ISO 8601 with explicit UTC offset."},
                        intervalSeconds=new {type="integer",minimum=ScheduleRule.MinimumInterval},
                        activeWindow=new {type="object",properties=new {start=new {type="string"},end=new {type="string"}},
                            required=new[] {"start","end"},additionalProperties=false},
                        cron=new {type="string",maxLength=120}, maxRuns=new {type="integer",minimum=1}
                    },required=new[] {"name","target","kind","message"},additionalProperties=false},
                    fields = new { type = "array", maxItems = 12, items = new {
                        type = "object", properties = new {
                            label = new { type = "string", maxLength = 40 }, value = new { type = "string", maxLength = 2000 },
                            code = new { type = "boolean" }
                        }, required = new[] { "label", "value" }, additionalProperties = false
                    } },
                    choices = new { type = "array", minItems = 2, maxItems = 6, items = new {
                        type = "object", properties = new {
                            id = new { type = "string", maxLength = 40 }, label = new { type = "string", maxLength = 24 },
                            style = new { type = "string", @enum = new[] { "default", "primary", "secondary", "danger" } }
                        }, required = new[] { "id", "label" }, additionalProperties = false
                    } }
                },
                required = new[] { "kind", "title", "summary" }, additionalProperties = false
            }
        },
        new { name=CollaborationTools.ListSecrets, description="List text secret metadata available to this window. Values are never returned.",
            inputSchema=new { type="object", additionalProperties=false } },
        new { name=CollaborationTools.ListTopicChat, description="Read chat records in your own topic. Current topic leader only.",
            inputSchema=new { type="object", properties=new {
                query=new {type="string",maxLength=200,description="Literal keyword in message text or sender name."},
                sender=new {type="string",maxLength=200,description="Exact sender name or source."},
                before=new {type="string",maxLength=90,description="Pass nextBefore from the previous page."},
                limit=new {type="integer",minimum=1,maximum=50,@default=20},
                topicId=new {type="string",description="Optional scope check. Must be your current topic."},
                messageId=new {type="string",maxLength=64,description="Use the record's exact id to read its full text without filters."}
            }, additionalProperties=false } },
        new { name=CollaborationTools.ListSchedules, description="List scheduled task metadata in the current group.",
            inputSchema=new { type="object", additionalProperties=false } },
        new { name=CollaborationTools.ListPlugins, description="List installed plugin metadata and readiness for this project and window. Values are never returned.",
            inputSchema=new { type="object", additionalProperties=false } },
        new { name=CollaborationTools.ListPluginTools, description="Discover tools of an authorized workbench plugin. Use list_plugins to find the plugin ID.",
            inputSchema=new { type="object", properties=new { pluginId=new {type="string",maxLength=64} },
                required=new[]{"pluginId"}, additionalProperties=false } },
        new { name=CollaborationTools.ActionPlan, description="同一件事先传 requestId 和 steps 预检，再只传原 requestId 与 planId 提交。只传 requestId 查询。已有卡等原回执，仅在用户明确要求续办时，由原申请窗口用新 requestId 和 resumeFrom 原卡 ID 重新预检未完成步骤，不得自动重试。平台步骤省略 pluginId 和 server，仅 list_windows、list_schedules、create_topic_cache。",
            inputSchema=new { type="object", properties=new {
                requestId=new {type="string",description="本任务稳定唯一编号，8–64 位英文、数字、下划线或短横线"},
                planId=new {type="string"},resumeFrom=new {type="string"},steps=new {type="array",minItems=1,maxItems=8,items=new {
                    type="object",properties=new {pluginId=new {type="string"},server=new {type="string"},
                        tool=new {type="string"},arguments=new {type="object",additionalProperties=true}},
                    required=new[]{"tool"},additionalProperties=false}}
            },required=new[]{"requestId"},additionalProperties=false } },
        new { name=CollaborationTools.CallPluginTool, description="Call a workbench plugin tool. An awaiting_user result means one confirmation card was created. Wait for its receipt.",
            inputSchema=new { type="object", properties=new { pluginId=new { type="string",maxLength=64 },
                server=new {type="string",maxLength=100}, tool=new {type="string",maxLength=128},
                arguments=new {type="object",additionalProperties=true} },
                required=new[]{"pluginId","server","tool"}, additionalProperties=false } },
        new { name=CollaborationTools.ReportTask, description="Report starting work, waiting for clarification, or completing a received task. If a reply was requested send the final result with send-to-agent and replyTo instead of completed.",
            inputSchema=new { type="object", properties=new { messageId=new {type="string"}, status=new {type="string", @enum=new[]{"working","replying","need_info","completed"}} },
                required=new[]{"messageId","status"}, additionalProperties=false } },
        new { name=CollaborationTools.ContinueSession, description="Check the current conversation's observed context usage or schedule a safe continuation of this Agent's own conversation. Prefer native compaction. Use the real context usage reported by this CLI, not subscription quota. Omit usagePercent only when the engine explicitly reports that context is exhausted. Include a handoff summary only when scheduling.",
            inputSchema=new {type="object",properties=new {
                usagePercent=new {type="number",minimum=0,maximum=100},
                nativeCompaction=new {type="string",@enum=new[]{"untried","compacted","failed","unavailable","context_limit"}},
                summary=new {type="string",maxLength=12000},knowledgePath=new {type="string",maxLength=512}},
                additionalProperties=false} },
        new { name=CollaborationTools.ResumeAfterRestart, description="Save a task for this Agent's current session. The user must select it for an update or restart. It is delivered only after the new host confirms that operation. Calling again replaces this Agent's unassigned draft.",
            inputSchema=new {type="object",properties=new {message=new {type="string",maxLength=4000}},
                required=new[]{"message"},additionalProperties=false} },
        new { name=CollaborationTools.WorkbenchUpdate,description="Check, apply, or restart the local workbench. Set messageId to the original workbench user's task to reuse the same authorization card and execution. When awaiting_user, the user can approve from the original group. Save continuation first with resume-after-restart.",
            inputSchema=new {type="object",properties=new {action=new {type="string",@enum=new[]{"check","apply","restart"}},
                version=new {type="string"},mode=new {type="string",@enum=new[]{"idle","now"}},messageId=new {type="string"}},required=new[]{"action"},additionalProperties=false} },
        Mcp.Tool(CollaborationTools.ShowExternalApproval, "Show the human approval dialog for an external collaboration application addressed to this Agent. Use only the application ID from the workbench notice. This tool cannot approve or reject.", "applicationId"),
        new { name=CollaborationTools.SendPeerFiles,
            description="Send files to an authorized external Agent. For a new message use target + message; use attachTo instead to supplement an original message sent by this Agent. Only relative project paths. The workbench asks the user unless this Agent already has permanent approval.",
            inputSchema=new { type="object", properties=new {target=new {type="string"}, message=new {type="string"},
                attachTo=new {type="string"}, files=new {type="array", items=new {type="string"}, minItems=1, maxItems=20}},
                required=new[]{"files"}, additionalProperties=false } },
        Mcp.Tool(CollaborationTools.ReadDocument, "Read a Markdown handoff you sent or received. Use its HANDOFF_DOC path, full message ID, or unique 8-hex MSG_ID. Plain MSG messages have no handoff document.", "pathOrId"),
        new
        {
            name = CollaborationTools.Receive,
            description = "Receive a released message by its 8-hex MSG_ID or full messageId. Omit the ID to start at the oldest available message. Set batch=true to receive up to 10 compatible messages with separate IDs. Null means nothing to process.",
            inputSchema = new { type = "object", properties = new { messageId = new {type="string",description="8-hex MSG_ID or full ID. Optional when receiving the oldest available message."},
                batch = new {type="boolean",description="Claim consecutive compatible messages together."} }, additionalProperties = false }
        },
        Mcp.Tool(CollaborationTools.FinishTopic, "Finish your current topic with a short completion summary.", "summary"),
        new { name = CollaborationTools.UpdateTeam,
            description = "Current leader only. Update this topic's existing goal and optional role prompts of members. Does not restart terminals.",
            inputSchema = new { type = "object", properties = new {
                goal = new { type = new[] { "string", "null" }, maxLength = 2000 },
                roles = new { type = "array", maxItems = 50, items = new { type = "object", properties = new {
                    agentId = new { type = "string" }, role = new { type = new[] { "string", "null" }, maxLength = 200 }
                }, required = new[] { "agentId", "role" }, additionalProperties = false } }
            }, additionalProperties = false } },
        new
        {
            name=CollaborationTools.ReadSkill,
            description="Read the workbench collaboration index or a single topic guide.",
            inputSchema=new {type="object",properties=new {
                topic=new {type="string",@enum=CollaborationSkill.Topics(PlatformSkill.Collaboration).Select(item=>item.Id).ToArray()}
            },additionalProperties=false}
        },
        Mcp.Tool(CollaborationTools.CreateTopicCache, "在本组项目 output 创建空的可丢弃临时缓存。仅原位写入返回的 path，用完后 release_topic_cache。禁止存放交付物、依赖及证据。"),
        Mcp.Tool(CollaborationTools.ReleaseTopicCache, "仅本窗口停止使用且无引用后，按 cacheId 标记临时缓存可清理。不会删除文件。", "cacheId"),
        Mcp.Tool(CollaborationTools.ReadProjectSkill, "Read a project or built-in SKILL.md for this window. Pass the exact key from 【项目技能：key】, including its source prefix.", "key"),
        Mcp.Tool(CollaborationTools.ReadKnowledgeSkill, "Read the ff-acp-knowledge skill for finding and preserving knowledge and requesting clarification."),
        Mcp.Tool(CollaborationTools.ReadTeamSkill, "Read this window's current leader or member guide for team assignments, shared and personal records, and leadership handover."),
        new
        {
            name = CollaborationTools.ReadDevelopmentSkill,
            description = "Read a built-in development guide or a topic listed in that guide. Use develop for workflow routing or review for code review.",
            inputSchema = new { type = "object", properties = new {
                kind = new { type = "string", @enum = PlatformSkill.DevelopmentKinds },
                topic = new { type = "string", description = "Optional topic ID listed in this skill.",
                    @enum=PlatformSkill.All.Where(skill=>skill.Name!=PlatformSkill.Collaboration)
                        .SelectMany(skill=>CollaborationSkill.Topics(skill.Name)).Select(item=>item.Id).Distinct().ToArray() }
            }, required = new[] { "kind" }, additionalProperties = false }
        },
        Mcp.Tool(CollaborationTools.KnowledgeTeam, "Get this topic's leader, roster, shared plan, query for member task records, and your own memory summary."),
        Mcp.Tool(CollaborationTools.KnowledgeRead, "Read a knowledge Markdown document by its relative path from kb-search or kb-team-context.", "path"),
        Mcp.Tool(CollaborationTools.AvailableEngines, "List installed local engines and cached account, model and quota status for recommending team members."),
        new
        {
            name = CollaborationTools.ProposeTeam,
            description = "For the current topic leader only. Discuss roles and suggested identity prompts with the user first, then submit 1 to 8 suggested members for their confirmation. This tool creates a proposal only.",
            inputSchema = new { type = "object", properties = new {
                summary = new { type = "string", maxLength = 2000 },
                members = new { type = "array", minItems = 1, maxItems = 8, items = new {
                    type = "object", properties = new {
                        name = new { type = "string", maxLength = 40 }, role = new { type = "string", maxLength = 200 },
                        taskSummary = new { type = "string", maxLength = 500 },
                        remoteId = new { type = "string", description = "Invite an existing authorized remote capsule in this topic. Use its exact id from list-windows --allTopics true --detail true." },
                        suggestedEngine = new { type = "string", @enum = EngineNames.All }, suggestedModel = new { type = "string", maxLength = 200 },
                        suggestedEffort = new { type = "string", maxLength = 200 }
                    }, required = new[] { "name", "role", "taskSummary" }, additionalProperties = false
                } }
            }, required = new[] { "summary", "members" }, additionalProperties = false }
        },
        new
        {
            name = CollaborationTools.KnowledgeSearch,
            description = "Search the knowledge library for your project, current topic, and your own Agent memory.",
            inputSchema = new { type = "object", properties = new {
                query = new { type = "string" }, scope = new { type = "string", @enum = new[] {"project", "topic", "agent"} },
                theme = new { type = "string" }, keywords = new { type = "array", items = new { type = "string" } },
                topicId = new { type = "string" }, limit = new { type = "integer", minimum = 1, maximum = 100 },
                recordsOnly = new { type = "boolean", description = "List shared task records within the current topic." },
                offset = new { type = "integer", minimum = 0 }
            }, additionalProperties = false }
        },
        new
        {
            name = CollaborationTools.KnowledgeCreate,
            description = "Create an ordered Markdown record. The host chooses path and timestamps. Defaults to your own topic records.",
            inputSchema = new { type = "object", properties = new {
                title = new { type = "string" }, content = new { type = "string" },
                scope = new { type = "string", @enum = new[] {"topic","agent","project"} },
                keywords = new { type = "array", items = new { type = "string" } },
                status = new { type = "string", @enum = new[] {"planned","working","done","blocked"} },
                theme = new { type = "string" }, taskId = new { type = "string" }, replyTo = new { type = "string" }
            }, required = new[] { "title", "content" }, additionalProperties = false }
        },
        new {
            name = CollaborationTools.KnowledgeWrite,
            description = "Write Markdown in an authorized knowledge scope. Use a path relative to the selected scope or a knowledge-relative path returned by a tool.",
            inputSchema = new { type = "object", properties = new {
                scope = new { type = "string", @enum = new[] {"project", "topic", "agent"} }, path = new { type = "string" },
                content = new { type = "string" }, title = new { type = "string" }, theme = new { type = "string" },
                keywords = new { type = "array", items = new { type = "string" } },
                status = new { type = "string", @enum = new[] {"planned","working","done","blocked"} },
                expectedVersion = new { type = "string", description = "Required for existing topic PLAN.md, TEAM.md and records/ documents. Use the version from kb-read." }
            }, required = new[] { "scope", "path", "content" }, additionalProperties = false }
        }
    ];

    internal static readonly IReadOnlyDictionary<string, JsonObject> Commands = Definitions
        .Select(def => JsonSerializer.SerializeToNode(def)!.AsObject())
        .ToDictionary(def => def["name"]!.GetValue<string>(), StringComparer.Ordinal);

    internal static void Validate(JsonNode schema, JsonNode? value, string field = "参数")
    {
        string kind = value?.GetValueKind() switch {
            JsonValueKind.True or JsonValueKind.False => "boolean", JsonValueKind.Object => "object",
            JsonValueKind.Array => "array", JsonValueKind.String => "string", JsonValueKind.Number => "number", _ => "null"
        };
        bool matches(string type) => type == kind || type == "integer" && kind == "number" && int.TryParse(value!.ToJsonString(), out _);
        var type = schema["type"]!;
        if (!(type is JsonArray types ? types.Any(t => matches(t!.GetValue<string>())) : matches(type.GetValue<string>()))
            || schema["enum"] is JsonArray options && !options.Any(o => JsonNode.DeepEquals(o,value)))
            throw new WorkbenchError($"字段 {field} 的类型或取值无效");
        if (value is JsonObject obj)
        {
            if (schema["required"] is JsonArray required)
                foreach (var key in required)
                    if (!obj.ContainsKey((string)key!)) throw new WorkbenchError($"缺少字段 {key}");
            foreach (var entry in obj)
            {
                var rule = schema["properties"]?[entry.Key];
                if(rule==null)
                {
                    if((bool?)schema["additionalProperties"]==true) continue;
                    throw new WorkbenchError($"未知字段 {entry.Key}");
                }
                Validate(rule,entry.Value,entry.Key);
            }
        }
        if (value is JsonArray items && schema["items"] is JsonNode itemRule)
            foreach (var item in items) Validate(itemRule,item,field);
    }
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
                // Kind-specific builders reconstruct the card. Preserve the same validated warning for all of them.
                var riskNote = string.IsNullOrWhiteSpace(confirmation.RiskNote)
                    ? null : WorkbenchInput.Text(confirmation.RiskNote,"风险说明",1000);
                return JsonSerializer.Serialize(new
                {
                    id = state.RequestUserConfirmation(grant,(window,project,confirmationId)=>(confirmation.Kind switch {
                        "secret_create" => SecretVault.SecretCard(state,window,confirmation),
                        "schedule_create" => TaskSchedulerService.Card(state,window,confirmation),
                        "plugin_install" or "plugin_uninstall" or "plugin_grant" => PluginService.Card(state,window,confirmation,confirmationId),
                        _ => ConfirmationExecution.Validate(confirmation,project)
                    }) with { RiskNote = riskNote }),
                    status = "pending"
                });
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
                if (usage==null && compaction!="context_limit") return """{"status":"usage_unknown"}""";
                if (usage<80) return """{"status":"continue_current"}""";
                if (usage<90) return """{"status":"checkpoint"}""";
                if (compaction is null or "untried") return """{"status":"prefer_native_compaction"}""";
                string summary=WorkbenchInput.Text((string?)input["summary"],"新会话交接摘要",12000);
                string? knowledgePath=(string?)input["knowledgePath"];
                if (knowledgePath!=null)
                {
                    var checkpoint=WorkbenchKnowledge.Read(state,state.LogicalProject(caller.Project),knowledgePath,caller);
                    if (checkpoint.Frontmatter.Scope!="agent" || checkpoint.Frontmatter.AgentId!=caller.Id)
                        throw new WorkbenchError("请提供自己的知识库交接记录",WorkbenchFailure.Forbidden);
                    knowledgePath=checkpoint.Path;
                }
                return JsonSerializer.Serialize(new {id=state.ScheduleSessionContinuation(grant,summary,knowledgePath),status="awaiting_idle"});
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
                return JsonSerializer.Serialize(WorkbenchKnowledge.Search(state, state.LogicalProject(caller.Project),
                    input.Deserialize<KnowledgeQuery>(KnowledgeJson)!, caller), KnowledgeJson);
            case CollaborationTools.KnowledgeRead:
                return JsonSerializer.Serialize(WorkbenchKnowledge.Read(state, state.LogicalProject(caller.Project),
                    WorkbenchInput.Text((string?)input["path"], "知识库路径", 512), caller), KnowledgeJson);
            case CollaborationTools.KnowledgeCreate:
                var record = WorkbenchKnowledge.Write(state, state.LogicalProject(caller.Project),
                    input.Deserialize<KnowledgeWrite>(KnowledgeJson)!, caller, grant, createRecord: true);
                return JsonSerializer.Serialize(new { record.Path, record.Frontmatter.Id, record.Frontmatter.Created, record.Version }, KnowledgeJson);
            case CollaborationTools.KnowledgeWrite:
                return JsonSerializer.Serialize(WorkbenchKnowledge.Write(state, state.LogicalProject(caller.Project),
                    input.Deserialize<KnowledgeWrite>(KnowledgeJson)!, caller, grant), KnowledgeJson);
            case CollaborationTools.KnowledgeTeam:
                return JsonSerializer.Serialize(WorkbenchKnowledge.TeamContext(state, caller), KnowledgeJson);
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

    private static string Queued(InboxItem delivery) =>
        delivery.QueueHint == null ? JsonSerializer.Serialize(new { id = delivery.Id, status = delivery.State == "delivered" ? "delivered" : "queued", document = delivery.Document })
        : JsonSerializer.Serialize(new { id = delivery.Id, status = "queued", document = delivery.Document, hint = delivery.QueueHint });
}
