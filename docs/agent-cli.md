# 工作台 Agent CLI

在工作台管理的终端环境运行。工作台注入本地地址和窗口身份。成功时标准输出为 JSON，错误 JSON 写入标准错误。用 --help 列出命令，子命令后加 --help 查看字段和必填项。复杂参数使用 --json 后跟一个 JSON 对象，或用 --stdin 从标准输入读取 UTF-8 对象。退出码 0 成功，64 参数错误，66 找不到，69 服务不可用，75 状态冲突，77 权限不足。

~~~shell
FF.AgentCollaboration agent list-windows --detail true
FF.AgentCollaboration agent send-to-agent --target "@测试" --message "请核对此次变更"
FF.AgentCollaboration agent report-task-status --messageId 1258ab45 --status working
FF.AgentCollaboration agent send-to-agent --target "@发件人" --replyTo 1258ab45 --message "核对完成"
~~~

## MCP 和 CLI 操作对照

在工作台绑定的 Agent 内优先使用 `ff_collab`。用 `receive_message` 收件，`report_task_status` 报告状态，`collab_help` 查询参数。MCP 的 `collab_read` 接收 `command` 和可选 `args`，仅支持 `list_windows`（本组）、`kb_search`、`kb_read`、`kb_team_context` 及读取协作、知识、团队、开发和项目技能。命令名使用下划线。其他操作保留 `collab_call`。CLI 直接使用对应子命令。审批被拒后停止，不改走 CLI。

原生终端若只收到 `MSG_ID`，把这个编号作为 `messageId` 领取完整正文。返回的 `text` 保留原始换行，`message` 包含发件人、文档和附件等信封字段。工作台在工具返回正文后登记接收。

命令前加 FF.AgentCollaboration agent。手册和交接文档返回 text 字段，收件返回 id 和 message，空收件返回 null。

| 操作名 | CLI 子命令 | 用途 |
|---|---|---|
| `list_windows` | `list-windows` | 查本组成员，获授权后可加 --allTopics true |
| `list_topic_chat` | `list-topic-chat` | 当前小组的红旗组长分页查询本组群聊 |
| `send_local_message` | `send-local-message` | 本组普通窗口间的单人文字消息，或带 `replyTo` 回复本组用户。不替换旧消息 |
| `send_to_agent` | `send-to-agent` | 完整发信操作，支持跨组、外协、多人、撤回、重发、附件或交接 |
| `receive_message` | `receive-message` | 领取原生通知中的消息并登记送达 |
| `resume_after_restart` | `resume-after-restart` | 保存重启任务 |
| `continue_session` | `continue-session` | 检查用量或接续本窗口 |
| `workbench_update` | `workbench-update` | 按工作台用户授予的权限检查、更新或重启 |
| `report_task_status` | `report-task-status` | 报告任务状态 |
| `show_external_collaboration_approval` | `show-external-collaboration-approval` | 展示用户审批单 |
| `request_user_confirmation` | `request-user-confirmation` | 在当前小组创建待确认卡。MCP 被引擎拦截时可用 CLI 提交，同样由用户在卡片上确认 |
| `send_peer_files` | `send-peer-files` | 向授权跨端成员发送文件 |
| `read_handoff_doc` | `read-handoff-doc` | 读取已收发的交接文档 |
| `finish_topic` | `finish-topic` | 归档并释放本组成员 |
| `read_collaboration_skill` | `read-collaboration-skill` | 读取协作主目录，可加 `--topic` 读取其中一份专题 |
| `read_team_skill` | `read-team-skill` | 读取组长或组员手册 |
| `read_development_skill` | `read-development-skill` | 用 `--kind` 指定开发技能，可加 `--topic` 读取该技能列出的专题 |
| `kb_search` | `kb-search` | 搜索授权知识范围 |
| `kb_read` | `kb-read` | 读取知识和版本 |
| `kb_create_record` | `kb-create-record` | 按 `title`、`content` 新建记录，可用 `taskId`、`replyTo` 关联上下游，返回 path、id、created、version |
| `kb_write` | `kb-write` | 按权限和版本写知识 |
| `kb_team_context` | `kb-team-context` | 读取团队上下文 |
| `read_knowledge_skill` | `read-knowledge-skill` | 读取知识库手册 |
| `list_available_engines` | `list-available-engines` | 查看可用引擎 |
| `propose_team_agents` | `propose-team-agents` | 提出待确认的组队提案 |
| `update_team_context` | `update-team-context` | 由组长更新团队职责 |

### 查询本组群聊

```shell
FF.AgentCollaboration agent list-topic-chat --query "验收" --limit 10
```

用 `--sender` 按发件人名或来源精确筛选。每页默认 20 条，最多 50 条。返回 `messages`、`hasMore` 和 `nextBefore`。翻页时保留筛选条件，把 `nextBefore` 原样传给 `--before`。

列表正文最多 1,200 字符。看到 `truncated: true` 时，单独传 `--messageId` 及返回的完整 `id` 读取原文。附件路径是项目相对路径或工作台下载路径，过期项标记 `expired`。确认卡只返回标题、类型、状态和结果摘要。组员、专用审阅窗和指定其他小组的请求返回权限错误。

### 按需读取内置手册

~~~shell
FF.AgentCollaboration agent read-collaboration-skill
FF.AgentCollaboration agent read-collaboration-skill --topic messaging
FF.AgentCollaboration agent read-development-skill --kind review --topic review-checklist
~~~

MCP 调用示例为 `collab_read` 的 `{"command":"read_collaboration_skill","args":{"topic":"messaging"}}`。用 `collab_help` 查看命令的可选参数。专题编号见各技能主目录。也可在「设置 → Skills 管理 → 平台配置」中切换正文与专题。

## 隔离试用

本次 Windows 试用可双击 `scripts/start-agent-cli-trial.cmd`。试用宿主、数据库、测试项目和 CLI 配置在仓库的 `bin/agent-cli-build/` 下。脚本用本机 Git 初始化独立的测试项目，每次启动分配一个空闲的本机端口。首次使用真实厂商引擎时，按该引擎提示完成登录。

1. 运行 FF.AgentCollaboration workbench <独立数据目录> --fixed-data-dir --project <测试项目目录> --port 0 --loopback-only，打开控制台输出的本机地址。
2. 新建两个小组并添加 Agent，设置组长。先在窗口中执行 list-windows。用户进入「协作小组 → 本机小组」保存双方成员名单，再用 list-windows --allTopics true --detail true 确认可见范围。跨端使用已批准的胶囊或联系人 ID。撤销关联后重新发送应返回权限错误。
3. 用 send-to-agent 发信。收到短编号通知时，按通知的 messageId 执行 receive-message；已收到完整信封的引擎直接处理。按原编号回信，群聊可查看收件和工作状态。后台负责唤醒和排队。
4. 归档小组，等「Agent 已释放」。群聊和归档文件可继续查看。在进行中的小组点「＋Agent → 用旧会话创建 Agent」，选择来源小组、引擎、工作目录和标题。原生记录已移走或正在使用时会提示重新选择。

在本组终端内执行 `finish-topic` 会关闭该终端。可在工作台核对归档状态及已释放的来源。Copilot 专用只读审阅窗格通过随包的原生扩展 `ff_agent_command` 运行同一个 CLI。按 Copilot 提示确认扩展启用和首次运行，窗口仅开放读取和该命令。一般 Copilot 窗口使用常规 CLI。[GitHub Copilot CLI 扩展说明](https://docs.github.com/en/copilot/tutorials/create-an-extension)
