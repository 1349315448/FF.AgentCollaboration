# 确认卡与流程

## 何时发卡

用户提出需求后，由 Agent 在原小组发确认卡。用户确认后生效。查看存量、启停与撤权用设置或群聊顶栏。

| `kind` | 用途和参数 |
| --- | --- |
| `approval` | 一般确认或选择。可用 `details` 补充说明。 |
| `local_command` | 用户授权本机执行。填 `command`。可用 `workingDirectory` 指定项目内目录，用 `riskNote` 说明影响。 |
| `release_sign` | 签署发布清单。填 `payloadPath` 和 `expectedSha256`。可指定 `version`、`keyName`、`publicKeyPath` 与 `trustAnchorSha256`。 |
| `secret_create` | 让用户填写文本密钥或上传 ≤ 2 MiB 文件。详见 `secrets`。 |
| `schedule_create` | 一次提醒或循环任务。详见 `schedules`。 |
| `plugin_install`、`plugin_grant`、`plugin_uninstall` | 安装、授权和卸载插件。详见 `plugins`。 |

`local_command` 和 `release_sign` 仅限本机用户确认。其余卡片可由本机或已绑定手机用户处理。卡片自动回传结果。请用户在卡片中操作。密值不进聊天框，本机命令交给卡片执行。

## 怎么发

独立的同类请求可在同一窗口分别发卡。用 riskNote 说明风险（最多 1000 字），带风险说明的卡单独分组，默认不选。用户可以在群聊或「抽屉复核」一次处理选中项。新到项默认不选。每项独立回执，失败即停。先核对剩余项，别重发成功项。后一步依赖前一步时，等上一步成功再申请。

不同插件、配置、操作和风险分组。每项默认每次询问，用户可选始终允许。只在返回 awaiting_user 时等待。密钥、选择题和待确认的脚本执行单独处理。插件工具同时待批上限为每窗口 16 项、工作台 32 项。达到上限等用户处理，别连续重试。

用 `request_user_confirmation`，CLI 用 `request-user-confirmation --stdin`。都填 `kind`、`title`、`summary`。完整字段可查 `collab_help` 或命令的 `--help`。

两种入口都在当前工作台创建待确认卡片。若引擎在发卡前因工具审批拦截 MCP，改用 CLI 发卡，再由用户在群聊处理。若已返回卡片 ID，沿用该卡片。

- 可传可选幂等键 `requestId`（1–64 位字母、数字、`-` 或 `_`）：同小组同窗口同键同载荷返回原卡状态（`reused: true`，不重复提醒）；同键异载荷报 `409 [CARD_REQUEST_ID_CONFLICT]`；不按标题合并。
- 校验失败返回 `[规则码] 字段：实长/上限。修复：…；未建卡。`（例如 `CARD_LABEL_LIMIT` 会精确指出 `choices[1].label`）。明文密钥会被 `[SECRET_DETECTED]` 阻断且不回显原文。
- `fields: [{label, value, code?}]` 可展示最多 12 项。`code: true` 用代码样式。
- `approval` 可传 2 至 6 个 `choices: [{id, label, style?}]`。ID 必须唯一。样式可用 `default`、`primary`、`secondary`、`danger`。
- 用户选择后返回 `result.choiceId`。省略 `choices` 时沿用确认与拒绝。按钮文案可通过 `confirmLabel`、`rejectLabel` 设置。
- 用户点「自定义回复」并发送后，你只会收到一条引用原问题的群聊消息。用户从群概览关闭问题时，你会收到 `status: "rejected"`、`result.resolution: "closed"` 的回执。两种情况均无 `choiceId`，不要当作授权或自动重发原卡。

```json
{"kind":"approval","title":"验证范围","summary":"请选择回归范围","choices":[{"id":"smoke","label":"基础"},{"id":"full","label":"完整"}]}
```

用 `read-team-skill` 查分工，用 `read-knowledge-skill` 查知识记录，用 `read-development-skill` 查开发流程。

## 离线邮件

先在原话题通知用户。只有以下情况可调用 `notify_user_email` 或 `notify-user-email`。

- 等用户决策 `decision_needed`
- 提醒处理确认卡 `confirmation_card`
- 向用户交付整项任务 `task_completed`
- 需要用户处理登录、授权或严重阻塞 `blocked`

内部派单、审核、测试往来和普通进度禁止发邮件。`task_completed` 可选传 `taskId`（用户原任务的 `MSG_ID`）；若 `taskId` 或 `dedupeKey` 指向内部 Agent 派单，会被 `[EMAIL_INTERNAL_PROGRESS_BLOCKED]` 阻断。标题与摘要中的明文密钥会被 `[SECRET_DETECTED]` 阻断且不回显原文。返回 `not_configured`、`ui_active` 或 `cooldown` 时结束本次发信。

## 更新后接续

先把进度和下一步写入原任务记录。调用 `resume-after-restart`，在正文写原任务 ID 或记录路径。

```json
{"message":"重启后继续验证 MSG_ID abcd1234，从任务记录第 3 步开始。"}
```

用 `workbench-update` 的 `{"action":"check"}` 查版本。接到群聊更新或重启任务时传原 `messageId`。更新时填查到的 `version`，默认等空闲执行。返回 `awaiting_user` 时由用户在原消息下批准。用同一编号查状态。新进程完成检查并启动原会话后，接续说明才会进入收件队列。

多步计划使用 `action_plan`，发布用 `release_plan`。先核对目标、步骤、影响，按原计划提交。仅等原卡结果，结束只读。只在用户要求时由原申请窗口重新预检剩余步骤，禁止自动再次申请。见 [插件操作](plugins.md)。
