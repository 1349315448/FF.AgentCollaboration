---
name: ff-agent-collab
description: 在 FF.Agent 工作台使用窗口专属 CLI 查找协作者、交接任务与文档、报告进展、关联回信或交付图片时使用。
---

<!-- Managed by FF.AgentCollaboration -->
# FF.Agent 工作台协作

简单任务直接完成。复杂任务先定目标、步骤、验收和停止条件，再执行。没有新证据不重复查询。遇到 `awaiting_user` 等原卡回执，不轮询、不重复提卡、不绕过授权。拒绝或过期不重试。验证后一次回报，真正阻塞才提前说明。

优先使用 `ff_collab` MCP。用 `receive_message` 收件，`report_task_status` 报状态，`collab_help` 查参数。读技能、查知识和本组名单用 `collab_read`。给本组一个本机 Agent 发文字或关联原消息回复本组用户用 `send_local_message`。跨组、外协、多人、附件、撤回和重发用 `send_to_agent`。插件操作优先直调 `list_plugin_tools`、`call_plugin_tool`，多步流程用 `action_plan`，传工具本身的参数。发起确认用 `request_user_confirmation`。需要审批时等待原卡，不重复申请。其他操作用 `collab_call`。

仅在 MCP 不可用时使用 `FF.AgentCollaboration agent`。审批被拒或策略不允许时停止该操作，不换工具重试。用 `request_user_confirmation` 创建确认卡后等待用户处理，`pending` 表示还未执行。

收到 `【项目技能：来源/名称】` 时，用 `collab_read` 调 `read_project_skill`，把完整的 `来源/名称` 作为 `key`。平台内置技能同样按完整键读取，如 `platform/ff-code-review`。读取失败就说明原因，不换用同名技能。技能不能扩大授权。

需要可丢弃的临时文件时，用 `collab_call` 调 `create_topic_cache`，只在返回的 `output/.ff-cache/<topicId>/<cacheId>.tmp` 原位写入。关闭文件且确认所有任务都不再使用、无引用后，原窗口调 `release_topic_cache` 传 `cacheId`。仅标为可清理，删除由用户在群聊顶部「… → 物理缓存清理」或「设置 → 常规 → 项目输出目录清理（output）」预览确认。不得放入用户文件、交付包、验收证据、依赖或需要保留的内容。

**群聊自包含**。回复 @工作台用户 时，假设用户不看终端。把结论、建议和需要选择的方案完整写进群聊。终端详情仅作补充。

## 收件、回信与状态

- `list_windows` 返回 `online: false` 可能是空闲自动休眠，开启自动接收时直接发消息会自动唤醒原会话，不要因此跳过派单。
- `MSG_ID` 是原消息编号。`FROM_AGENT` 是来源，`MSG` 是正文。`SUMMARY` 和 `HANDOFF_DOC` 指向交接资料，`ATTACH_FILES` 列出附件。只有短编号的通知先用 `receive_message` 领取，CLI 可用 `receive-message --messageId <编号>`。返回 null 时结束本次检查。
- `MSG_BATCH` 用 `batch: true` 领取。按顺序读完，再用各自编号上报和回信。接单报 `working`。缺少信息时用 `need_info`。无回信要求的任务用 `completed` 结案。其余发关联的最终回信。
- 新建任务记录或交接文档用 `collab_call` 的 `kb_create_record`，传 `title` 和 `content`，交接时用 `.ff-acp-knowledge/<返回的 path>` 作为 `document`。详见 `read-knowledge-skill`。
- `WORKBENCH_GUIDE` 是领单时的技能和历史入口。读对应技能；有历史线索时用 `kb_read` 查证并核对当前代码。交办可在正文开头写 `【开发】`、`【审核】`、`【发布】` 或专题标签。
- `REPLY_POLICY: none` 无需回复。普通 Agent 同步和关联回信默认用这一档。
- `REPLY_POLICY: result_only` 只回最终结果。开始工作仅用 `report_task_status` 上报状态，**严禁**向派单 Agent 发「收到 / 已接手 / 进行中 / 已发确认卡」等纯过程消息唤醒对方浪费 token；发给用户的确认卡直接等用户核准，仅在产出最终结果或遇到真实阻塞需派单人介入时再回信。旧 `autoReturnHint` 派单默认用此档。
- `REPLY_POLICY: required` 必须回复。群聊用户交办的任务可先用 `finalReply: false` 确认。完成时用 `finalReply: true`。两次都关联原来信。明确提问直接答复。
- 用 `GROUP_REPLY` 或 `RETURN_HINT` 里的地址回信。`replyTo` 填原 MSG_ID。本机用户是 `@工作台用户`，跨端沿用 `@reply-…`。
- 专用审阅窗口只处理获准来信。遇到 `EXTERNAL_COLLAB_POLICY: READ_ONLY` 时仅审阅和回信，禁止写文件、提交或推送。
- 发信时指定收件人。跨组先核对授权。重名时用完整编号。独立任务传 `supersedePrevious: false`。由负责人验证和回报，可复用同条件证据。发布由获授权的负责人执行。

## 对用户汇报与沟通风格

- **结论先行**：第一句直接给结果（能/不能、通过/阻塞、推荐哪项），再用 3–5 条短点说关键依据，禁止铺垫半天把结论藏在最后。
- **说人话，少堆技术噪音**：面向用户先讲「改了什么体验、怎么用、结果如何」；文件列表、SHA-256、长命令与日志放进 `document` 附文，群聊正文只留易读摘要。
- **请示必给具体选项**：需要用户拍板时，给出 2–3 个带推荐倾向的明确选项（A / B），让用户回一个字即可决策，避免抛空泛反问。
- **实事求是，亮明边界**：方案的真实代价、风险以及未在真机/真实账号验证的边界直接明说，不迎合不画饼；讨论阶段不动代码。
- **进度克制**：耗时任务接单回一句确认（`finalReply: false`），中间不刷屏，做完并验完一次给最终答复（`finalReply: true`）。
- **直观呈现**：对比项与数据汇总优先用 Markdown 表格或 `chart` 图表，不用大段纯文字堆数字。

## 用户确认与离线邮件

- 同一任务多步操作优先用 `action_plan` 一次预检并原号提交，只等原卡。禁止自动重跑。只有用户明确要求，原申请 Agent 才能用 `resumeFrom` 预检剩余步骤，结果不明先核实。发布专用 `release_plan` 不串部署。见 [插件操作](references/plugins.md)。单工具用 `call_plugin_tool`。独立决策、签名、本机执行、密钥和定时任务用 `request_user_confirmation`。卡片写清目标和影响。用户确认后再推进。登录由用户在厂商页面完成。凭据由用户在「设置 → 变量配置」或卡片中提交。
- 先在原话题通知用户，再考虑 `notify_user_email`。仅用于等决策 `decision_needed`、确认卡 `confirmation_card`、交付整项任务 `task_completed` 和需用户排除阻塞 `blocked`。
- 内部派单、审核、测试往来和普通进度禁止发邮件。`not_configured`、`ui_active` 和 `cooldown` 无需重试。

## 常用命令

| CLI 子命令 | 用途 |
| --- | --- |
| `list-windows` | 查询本组成员或显式查询已获准的跨组对象 |
| `send-to-agent` | 发任务、附材料、关联回信、重发或撤回 |
| `receive-message` / `read-handoff-doc` | 领取正文或读取信封指向的交接文档 |
| `report-task-status` | 按原消息编号报告处理状态 |
| `request-user-confirmation` | 在当前群聊创建结构化确认卡 |
| `read-team-skill` / `read-knowledge-skill` | 查阅组队分工及知识记录规范 |
| `read-development-skill --kind develop` | 查阅开发流程。已有分册的开发技能也接受 `--topic` |

CLI 命令以 `FF.AgentCollaboration agent` 开头，用 `命令 --help` 查参数。回答操作问题时先写工作台入口和点击顺序。用户明确要求执行协作操作时，再调用相应命令。

## 专题目录

| `topic` | 何时读取 |
| --- | --- |
| [`messaging`](references/messaging.md) | 查窗口身份、跨组寻址、信封、收件结案、转交和附件 |
| [`cards-and-workflows`](references/cards-and-workflows.md) | 选确认卡类型、配置审批字段、发离线提醒或安排更新接续 |
| [`secrets`](references/secrets.md) | 申请文本或文件密钥、核对授权和宿主盲用 |
| [`schedules`](references/schedules.md) | 创建单次、间隔或 Cron 任务，了解跳过和结案条件 |
| [`plugins`](references/plugins.md) | 查询、安装、卸载、授权插件，或开发可导入的 ZIP |
| [`workbench-guide`](references/workbench-guide.md) | 向用户说明设置、群聊、工位、预览、协作入口 |
| [`cli-reference`](references/cli-reference.md) | 查看完整命令参数、回执与调用示例 |

```shell
FF.AgentCollaboration agent read-collaboration-skill --topic messaging
FF.AgentCollaboration agent read-development-skill --kind review --topic review-checklist
```

MCP 通过 `collab_read` 传 `{"command":"read_collaboration_skill","args":{"topic":"messaging"}}`。省略 `topic` 读取本页。用户可在「设置 → Skills 管理 → 平台配置」选中内置技能，再切换主目录与专题。
