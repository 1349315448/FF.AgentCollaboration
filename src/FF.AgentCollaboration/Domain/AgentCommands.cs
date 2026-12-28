using System.Text.Json;
using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Domain;

internal static class AgentCommands
{
    private static readonly object[] Definitions =
    [
        new
        {
            name = CollaborationTools.ListWindows, description = "List peers in this topic. Set allTopics=true for reachable peers in other groups, including local projects, with @group/name addresses. detail adds ID, engine and project.",
            inputSchema = new { type = "object", properties = new { detail = new { type = "boolean" }, allTopics = new { type = "boolean" } }, additionalProperties = false }
        },
        new
        {
            name = CollaborationTools.SendLocal,
            description = "Preferred for plain text to one local Agent in this topic, or to reply to @工作台用户 in this topic with replyTo. Does not replace pending messages. No files or external recipients.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    target = new { type = "string", description = "@name, local window ID, or @工作台用户 with replyTo." },
                    message = new { type = "string" },
                    replyTo = new { type = "string", description = "Original MSG_ID for a reply." },
                    finalReply = new { type = "boolean", description = "With replyTo, false for progress, true for final results." },
                    replyPolicy = new { type = "string", @enum = new[] { "none", "result_only", "required" } }
                },
                required = new[] { "target", "message" }, additionalProperties = false
            }
        },
        new
        {
            name = CollaborationTools.Send,
            description = "Use send_local_message for local text. Use this full tool for attachments, cross-topic or external recipients, multiple targets, broadcasts, retraction and resending. For document, include a summary of up to 500 characters.",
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
                    dedupeKey = new { type = "string", maxLength = 120 },
                    taskId = new { type = "string", maxLength = 32, description = "Optional user task MSG_ID bound to task_completed notifications." }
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
                    requestId = new { type = "string", maxLength = 64, description = "Optional idempotency key (1-64 ASCII letters, digits, '-' or '_'). Same key + same payload returns the existing card status; different payload conflicts." },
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
        new { name=CollaborationTools.ReportTask, description="Report starting work, waiting for clarification, or completing a received task. For a requested reply, use replyTo with send_local_message for local text or send_to_agent for other deliveries.",
            inputSchema=new { type="object", properties=new { messageId=new {type="string"}, status=new {type="string", @enum=new[]{"working","replying","need_info","completed"}} },
                required=new[]{"messageId","status"}, additionalProperties=false } },
        new { name=CollaborationTools.ContinueSession, description="Check the current conversation's observed context usage or schedule a safe continuation of this Agent's own conversation. Prefer native compaction when self-initiated. When replying to a user-requested handoff, pass a concise title for the new session ending with -使用中 along with the handoff summary. Use the real context usage reported by this CLI, not subscription quota. Omit usagePercent only when the engine explicitly reports that context is exhausted or when fulfilling a user-requested handoff.",
            inputSchema=new {type="object",properties=new {
                usagePercent=new {type="number",minimum=0,maximum=100},
                nativeCompaction=new {type="string",@enum=new[]{"untried","compacted","failed","unavailable","context_limit"}},
                title=new {type="string",maxLength=120,description="Optional concise title for the new session ending with -使用中."},
                summary=new {type="string",maxLength=12000},knowledgePath=new {type="string",maxLength=512}},
                additionalProperties=false} },
        new { name=CollaborationTools.ResumeAfterRestart, description="Save a task for this Agent's current session. The user must select it for an update or restart. It is delivered only after the new host confirms that operation. Calling again replaces this Agent's unassigned draft.",
            inputSchema=new {type="object",properties=new {message=new {type="string",maxLength=4000}},
                required=new[]{"message"},additionalProperties=false} },
        new { name=CollaborationTools.WorkbenchUpdate,description="Check, apply, or restart the local workbench. Set messageId to the original workbench user's task to reuse the same authorization card and execution. When awaiting_user, the user can approve from the original group. Save continuation first with resume-after-restart.",
            inputSchema=new {type="object",properties=new {action=new {type="string",@enum=new[]{"check","apply","restart"}},
                version=new {type="string"},mode=new {type="string",@enum=new[]{"idle","now"}},messageId=new {type="string"}},required=new[]{"action"},additionalProperties=false} },
        ToolDefinition.WithStringFields(CollaborationTools.ShowExternalApproval, "Show the human approval dialog for an external collaboration application addressed to this Agent. Use only the application ID from the workbench notice. This tool cannot approve or reject.", "applicationId"),
        new { name=CollaborationTools.SendPeerFiles,
            description="Send files to an authorized external Agent. For a new message use target + message; use attachTo instead to supplement an original message sent by this Agent. Only relative project paths. The workbench asks the user unless this Agent already has permanent approval.",
            inputSchema=new { type="object", properties=new {target=new {type="string"}, message=new {type="string"},
                attachTo=new {type="string"}, files=new {type="array", items=new {type="string"}, minItems=1, maxItems=20}},
                required=new[]{"files"}, additionalProperties=false } },
        ToolDefinition.WithStringFields(CollaborationTools.ReadDocument, "Read a Markdown handoff you sent or received. Use its HANDOFF_DOC path, full message ID, or unique 8-hex MSG_ID. Plain MSG messages have no handoff document.", "pathOrId"),
        new
        {
            name = CollaborationTools.Receive,
            description = "Receive a released message by its 8-hex MSG_ID or full messageId. Omit the ID to start at the oldest available message. Set batch=true to receive up to 10 compatible messages with separate IDs. Null means nothing to process.",
            inputSchema = new { type = "object", properties = new { messageId = new {type="string",description="8-hex MSG_ID or full ID. Optional when receiving the oldest available message."},
                batch = new {type="boolean",description="Claim consecutive compatible messages together."} }, additionalProperties = false }
        },
        ToolDefinition.WithStringFields(CollaborationTools.FinishTopic, "Finish your current topic with a short completion summary.", "summary"),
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
                topic=new {type="string",@enum=SkillTopic.For(PlatformSkill.Collaboration).Select(item=>item.Id).ToArray()}
            },additionalProperties=false}
        },
        ToolDefinition.WithStringFields(CollaborationTools.CreateTopicCache, "在本组项目 output 创建空的可丢弃临时缓存。仅原位写入返回的 path，用完后 release_topic_cache。禁止存放交付物、依赖及证据。"),
        ToolDefinition.WithStringFields(CollaborationTools.ReleaseTopicCache, "仅本窗口停止使用且无引用后，按 cacheId 标记临时缓存可清理。不会删除文件。", "cacheId"),
        ToolDefinition.WithStringFields(CollaborationTools.ReadProjectSkill, "Read a project or built-in SKILL.md for this window. Pass the exact key from 【项目技能：key】, including its source prefix.", "key"),
        ToolDefinition.WithStringFields(CollaborationTools.ReadKnowledgeSkill, "Read the ff-acp-knowledge skill for finding and preserving knowledge and requesting clarification."),
        ToolDefinition.WithStringFields(CollaborationTools.ReadTeamSkill, "Read this window's current leader or member guide for team assignments, shared and personal records, and leadership handover."),
        new
        {
            name = CollaborationTools.ReadDevelopmentSkill,
            description = "Read a built-in development guide or a topic listed in that guide. Use develop for workflow routing or review for code review.",
            inputSchema = new { type = "object", properties = new {
                kind = new { type = "string", @enum = PlatformSkill.DevelopmentKinds },
                topic = new { type = "string", description = "Optional topic ID listed in this skill.",
                    @enum=PlatformSkill.All.Where(skill=>skill.Name!=PlatformSkill.Collaboration)
                        .SelectMany(skill=>SkillTopic.For(skill.Name)).Select(item=>item.Id).Distinct().ToArray() }
            }, required = new[] { "kind" }, additionalProperties = false }
        },
        ToolDefinition.WithStringFields(CollaborationTools.KnowledgeTeam, "Get this topic's leader, roster, shared plan, query for member task records, and your own memory summary."),
        ToolDefinition.WithStringFields(CollaborationTools.KnowledgeRead, "Read a knowledge Markdown document by its relative path from kb-search or kb-team-context.", "path"),
        ToolDefinition.WithStringFields(CollaborationTools.AvailableEngines, "List installed local engines and cached account, model and quota status for recommending team members."),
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
                includeArchived = new { type = "boolean", description = "Include archived results within the same authorized scopes. Default false." },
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
                kind = new { type = "string", @enum = KnowledgeRecord.Kinds, description = "rules, chains, pitfalls and decisions are project records for topic leaders only." },
                domain = new { type = "string", description = "Module slug, 1-32 letters, digits, hyphens or underscores, starting with a letter or digit. No paths." },
                scope = new { type = "string", @enum = new[] {"topic","agent","project"} },
                keywords = new { type = "array", items = new { type = "string" } },
                status = new { type = "string", @enum = new[] {"planned","working","done","blocked","archived"} },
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
                status = new { type = "string", @enum = new[] {"planned","working","done","blocked","archived"} },
                expectedVersion = new { type = "string", description = "Required for existing topic PLAN.md, TEAM.md and records/ documents. Use the version from kb-read." }
            }, required = new[] { "scope", "path", "content" }, additionalProperties = false }
        }
    ];

    internal static readonly IReadOnlyDictionary<string, JsonObject> All = Definitions
        .Select(def => JsonSerializer.SerializeToNode(def)!.AsObject())
        .ToDictionary(def => def["name"]!.GetValue<string>(), StringComparer.Ordinal);
}
