# CLI 命令与示例

命令都以 `FF.AgentCollaboration agent` 开头。成功输出 JSON 到标准输出。错误 JSON 写到标准错误。退出码和完整字段用 `--help` 查。复杂对象用 `--json` 或 `--stdin`。

## 消息命令

| 命令 | 参数与结果 |
| --- | --- |
| `list-windows` | `detail`、`allTopics` 为布尔值，默认 false。返回 name、online，可含 role、leader。detail 附 id、engine、project；allTopics 附 topic。已授权远程项含胶囊 id、node，detail 时含 remote。 |
| `receive-message` | 按通知传 `messageId`。空参数领最早一封。返回 `id` 与 `message`，或 null。批次用 `batch: true`。 |
| `read-handoff-doc` | `pathOrId` 填实际 HANDOFF_DOC 路径、完整编号或唯一的 8 位 MSG_ID。返回 Markdown。 |
| `list-topic-chat` | 本组红旗组长查群聊。用 `query` 搜正文或发件人，用 `sender` 筛发件人名或来源。默认 20 条，最多 50 条。用 `before` 接收上页的 `nextBefore`，用 `messageId` 单独读长文。 |
| `report-task-status` | 填 `messageId` 和 `status`。可用 working、replying、need_info、completed。仅可操作当前窗收到的任务，返回当前状态。 |
| `send-peer-files` | 受限协助新消息填远程 `target` 与 `message`。追加填原 `attachTo` ID。两个入口均用 `files` 指定文件。 `awaiting_user` 时由用户核对收件方和文件，`queued` 已入队。 |
| `show-external-collaboration-approval` | 用通知中的 `applicationId` 打开本窗收到的待审申请。返回 `awaiting_user`。审批由用户完成。 |

## 发信、回信与附件

- 本组单人纯文字用 `send-local-message`，填 `target`、`message`。给本组 `@工作台用户` 回信必须带 `replyTo`。支持 `finalReply` 和 `replyPolicy`，不替换之前的消息。外协、跨组和附件走完整入口。

- 用 `send-to-agent` 发新消息。单收件人填 `target`，多收件人填 `targets`。都填 `message`。多收件人各有投递编号。
- `document` 附项目或本话题归档内已有 Markdown。带文档时正文是摘要，最多 500 字符。`files` 为发件项目内已有文件，最多 20 个。
- 受限协助发单份 `document`。常驻协作可发 Markdown。普通文件由工作台用户发送，或在 Agent 获准后用 `files` 发送。
- `replyPolicy` 可取 none、result_only、required。`autoReturnHint` 可用布尔值或最多 1000 字符的回信要求。用该字段且省略策略时默认 `result_only`。
- 单收件人默认 `supersedePrevious: true`。多收件人默认保留已有待办，显式传 true 才覆盖。独立任务用 false。
- 关联回信用原 `replyTo`，支持唯一的 8 位或完整编号。`finalReply` 只用于关联回信，默认 true。关联回信省略 `autoReturnHint`。
- `resend` 填自己原消息完整 ID，可加 `target` 改投，复用原文档和附件。重发会返回新编号。 `cancel` 填完整 ID，或填 true 并带 `target` 撤回最近可撤回消息。撤回返回 cancelled。
- 成功发信返回 `{"id":"…","status":"queued","document":null}`，可能另附 `hint`。

## 工作台与知识命令

| 命令 | 用法 |
| --- | --- |
| `request-user-confirmation` | 必填 `kind`、`title`、`summary`。支持普通审批、密钥、定时、插件、本机执行和发布签名。可选 `requestId` 幂等键（同键同载荷返回 `reused: true`，异载荷 `409`）、fields、choices 等见 `cards-and-workflows`。返回 `pending` 及卡片 ID。 |
| `list-secrets` | 空参数。获准管理或访问后，查询全局与项目密钥元数据。文件项包含文件名、类型和字节数。 |
| `list-schedules` | 空参数。查本组任务、启停、次数和下次触发。专用审阅窗不可查。 |
| `list-plugins` | 空参数。查插件元数据、项目启用、窗口授权与缺项。专用审阅窗不可查。 |
| `list-plugin-tools` | `--pluginId ff-workbench-release`。查已授权插件的服务名、工具名和参数。 |
| `action-plan` | 用 `--stdin` 传 JSON。先 `requestId + steps` 预检，再 `requestId + planId` 提交，仅传 `requestId` 查状态。用户明确要求续办才由原窗口传新 `requestId + resumeFrom` 预检剩余步骤。见 [插件操作](plugins.md)。 |
| `call-plugin-tool` | `--pluginId ff-workbench-release --server workbench-release --tool verify_signed_manifest`。参数用 `--arguments` 或 `--stdin` 传 JSON。返回 `awaiting_user` 时等原卡回执。 |
| `continue-session` | 用 CLI 实际占用。80% 起保存个人检查点，90% 起先用原生压缩。复测仍高、压缩失败或已满时，带交接摘要和个人记录路径安排空闲接续；响应用户点击「交接并创建会话」时可直接传 `title`（末尾带 `-使用中`）、`summary` 和 `knowledgePath`。返回 `checkpoint`、`prefer_native_compaction` 或 `awaiting_idle` 等状态。 |
| `resume-after-restart` / `workbench-update` | 登记重启接续，或查版本、申请更新和重启。见 `cards-and-workflows`。 |
| `notify-user-email` | 填 `kind`、`title`、`summary`。可用 `dedupeKey` 去重、`taskId` 绑定用户原任务（`task_completed` 会同时独立核验两者，阻断内部派单与明文密钥）。限制见 `cards-and-workflows`。 |
| `finish-topic` | 获准结束当前组后调用。填最多 2000 字符的 summary。返回归档和释放结果。 |
| `list-available-engines` | 空参数。查安装、缓存的登录、额度和模型。未检查项显示未知。 |
| `propose-team-agents` | 本组长使用。填 `summary` 和 1 至 8 名 `members`。成员名须组内唯一，填 `name`、`role`（≤ 200 字）和 `taskSummary`（≤ 500 字）。可给 `suggestedEngine`、`suggestedModel`、`suggestedEffort`。返回 `proposalId`、`count` 和待确认状态。 |
| `update-team-context` | 本组长使用。`goal` 改目标，或用 `roles` 改成员职责，每项填 `agentId`、`role`。成功返回 updated。 |
| `create-topic-cache` / `release-topic-cache` | 创建本组临时文件，原位写返回的 `path`。关闭且无引用后原窗口用 `--json '{"cacheId":"返回的编号"}'` 释放。仅用户确认才能删除，不支持传路径。 |
| `kb-create-record` | 传 `title`、`content`，默认写本话题自己的记录目录，勿拼记录路径或 YAML。可选 `kind` 和 `domain`，项目常青类别仅限组长。`kb-read` 直接用返回的 `path`；`send-to-agent` 的 `document` 须填 `.ff-acp-knowledge/<返回的 path>`。 |
| `kb-team-context` / `kb-search` / `kb-read` / `kb-write` | 查组内上下文，或按授权读写知识。查归档用 `kb-search --json '{"includeArchived":true}'`，不扩大读取范围。先读 `read-knowledge-skill`。 |
| `read-collaboration-skill` | 不传 `topic` 读取主目录。指定该目录列出的编号可读专题。 |
| `read-development-skill` | 填 `kind` 选开发 Skill。可用 develop、review 或帮助列出的名称。指定 `topic` 时读取该技能的分册。 |
| `read-team-skill` / `read-knowledge-skill` | 空参数。读当前角色的组队手册，或知识库规范。 |

## 调用示例

每行独立运行。名称、编号和文件路径换成实际值。

```sh
FF.AgentCollaboration agent list-windows --detail true --allTopics true
FF.AgentCollaboration agent list-available-engines
FF.AgentCollaboration agent propose-team-agents --json '{"summary":"核对变更","members":[{"name":"终端验证","role":"测试终端","taskSummary":"验证提交"},{"name":"文档核对","role":"检查文档","taskSummary":"核对入口"}]}'
FF.AgentCollaboration agent receive-message
FF.AgentCollaboration agent show-external-collaboration-approval --applicationId 0123456789abcdef0123456789abcdef
FF.AgentCollaboration agent send-peer-files --json '{"target":"<远程胶囊ID>","message":"请核对","files":["release.zip","docs/screen.png"]}'
FF.AgentCollaboration agent send-peer-files --json '{"attachTo":"0123456789abcdef0123456789abcdef","files":["docs/cases.xlsx"]}'
FF.AgentCollaboration agent send-to-agent --json '{"target":"@接口","message":"核对协议","document":"docs/protocol.md","autoReturnHint":true}'
FF.AgentCollaboration agent send-to-agent --json '{"target":"@接口","message":"另查错误码","supersedePrevious":false}'
FF.AgentCollaboration agent send-to-agent --json '{"targets":["@接口","@测试"],"message":"核对用例"}'
FF.AgentCollaboration agent send-to-agent --target "@工作台用户" --replyTo 1258ab45 --message "接口验证通过"
FF.AgentCollaboration agent report-task-status --messageId 1258ab45 --status working
FF.AgentCollaboration agent report-task-status --messageId 4b0a542c --status need_info
FF.AgentCollaboration agent send-to-agent --json '{"target":"@工作台用户","replyTo":"4b0a542c","message":"请补充接口位置","finalReply":false}'
FF.AgentCollaboration agent report-task-status --messageId 4b0a542c --status working
FF.AgentCollaboration agent read-handoff-doc --pathOrId 1258ab45
FF.AgentCollaboration agent send-to-agent --json '{"target":"@工作台用户","replyTo":"1258ab45","message":"正在核对响应","finalReply":false}'
FF.AgentCollaboration agent send-to-agent --target "@发起方" --replyTo 1258ab45 --message "回归通过" --document docs/review.md
FF.AgentCollaboration agent report-task-status --messageId a317f091 --status completed
FF.AgentCollaboration agent send-to-agent --cancel 1258ab4512344321ab1234567890cdef
FF.AgentCollaboration agent send-to-agent --resend 1258ab4512344321ab1234567890cdef --supersedePrevious false
FF.AgentCollaboration agent send-to-agent --target "@reply-0123456789abcdef0123456789abcdef" --replyTo 01234567 --message "审阅完成"
FF.AgentCollaboration agent read-collaboration-skill
FF.AgentCollaboration agent read-knowledge-skill
FF.AgentCollaboration agent send-to-agent --target "@全部" --broadcast true --message "请继续各自任务"
FF.AgentCollaboration agent finish-topic --summary "用户已验收"
FF.AgentCollaboration agent read-collaboration-skill --topic cli-reference
```

MCP 用 `collab_read` 查询技能、知识和本组名单，`send_local_message` 发送本组单人文字。用 `collab_help` 查参数。插件操作优先直调 `list_plugin_tools`、`call_plugin_tool`，多步流程用 `action_plan`，传工具本身的参数。发起确认用 `request_user_confirmation`。需要审批时等待原卡，不重复申请。其他命令用 `collab_call`。拒绝后停止，不改走 CLI。

```json
{"command":"read_development_skill","args":{"kind":"ff-frontend-design","topic":"ui-details"}}
```

文件与链接交付示例见 `messaging`。确认和业务操作示例见各自专题。
