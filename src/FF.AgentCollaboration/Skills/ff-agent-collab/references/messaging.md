# 消息与交付

给本组单个本机 Agent 发文字或回复本组用户时，优先使用 `send_local_message`。用户回信必须关联原 `replyTo`。普通新消息保留前面的未读任务。跨组、外协、多人及附件使用 `send_to_agent`。审批拒绝后停止，不改用另一个入口发送。

## 引用项目或平台技能

群聊或平台终端输入框输入 `/`，选择技能后再写要求。输入 `/ff-` 可找平台内置技能。收到 `【项目技能：platform/ff-code-review】` 后按原键读取。

```json
{"command":"read_project_skill","args":{"key":"platform/ff-code-review"}}
```

CLI 可用 `FF.AgentCollaboration agent read-project-skill --key .agents/review-ui`。每个引用读一次。按来源区分同名技能。项目技能受项目和引擎限制，平台技能只读公开清单中的条目。文件已删除、权限不符或无法读取时，请用户重选。不要回显技能全文或把它转发给外部成员。

## 找收件人

- 同组用 `@名称`。发件身份由当前窗口凭据决定。只在用户授权范围内操作。
- 跨本机小组，先请用户在「协作小组 → 本机小组」选双方可访问成员。获准后用 `list-windows --allTopics true --detail true` 查地址。可发给 `@小组/名称`。同名时用完整窗口或远程胶囊 ID。
- 跨设备小组可由用户在协作审批或连接管理开启「指挥授权」。对方可派单给本组全部可协作成员，包括后续新增成员，允许传附件且次数不限。发信仍用本次查询返回的 `target`。关闭后恢复原名单、配额和附件设置。
- 受限协助联系人带 `returnContact: true`。来信的 `RETURN_CONTACT` 是发件 Agent 的联系人 ID。
- 常驻协作对象带 `permanentGroup: true`。用返回的 `target` 精确寻址。双方已选成员都可主动发信。
- 跨机回原任务时沿用信封的 `@reply-…` 和 `replyTo`，可附获准的 Markdown。专用审阅窗只处理当前授权来信。遇到 `READ_ONLY`，只审阅和回信，禁止写文件、提交或推送。

## 读信封

| 字段 | 含义 |
| --- | --- |
| `MSG_ID`、`FROM_AGENT`、`MSG` | 消息编号、发件人、正文。有正文即可直接处理。 |
| `SUMMARY`、`HANDOFF_DOC`、`ATTACH_FILES` | 交接摘要、文档路径、附件路径。 |
| `RETURN_HINT`、`GROUP_REPLY` | 回复要求及原话题回信地址。本机用户用 `@工作台用户`。 |
| `PANE_INPUT` | 表示消息来自当前终端输入框，直接在本终端回复即可；普通交互无需发群聊，仅交付文件或网址时用 `send_to_agent` 发给 `@工作台用户`（不填 `replyTo`）。 |
| `REPLY_TO`、`REPLY_KIND` | 原任务编号、进展或最终结果。 |
| `REPLY_POLICY` | `none` 无需回复。 `result_only` 只回最终结果。 `required` 必须回复。 |

## 投递、领取和结案

- 发送成功返回 `queued`。收到短编号或原生通知时用 `receive_message`。省略编号领取最早可收的一封。返回 null 时结束。
- `MSG_BATCH` 通知传 `batch: true` 和提醒中的 `messageId`。返回的 `items` 各有编号和回复要求。先读完本批，再逐条处理。
- 平台登记送达。开始办某条任务用 `report_task_status` 上报 `working`。真缺信息才报 `need_info`。准备回复时可报 `replying`。
- 无需回信的任务结束时上报 `completed`。需回信的任务用原编号和 `finalReply: true` 结案。普通关联回信无需再回执。
- `required` 的用户任务可用 `finalReply: false` 确认下一步，完成后回最终结果。明确提问直接答复。
- `result_only` 任务接单上报 `working`。受阻无法继续时，用最终回信说清缺什么。普通 Agent 同步和关联回信默认 `none`，使用旧 `autoReturnHint` 派单默认 `result_only`。
- 短编号冲突时用完整编号。文档路径错误或超范围时先更正路径。

```sh
FF.AgentCollaboration agent receive-message --batch true --messageId 1258ab45
FF.AgentCollaboration agent report-task-status --messageId 1258ab45 --status working
FF.AgentCollaboration agent report-task-status --messageId 1258ab45 --status completed
```

最后一行只用于无需回信的任务。

## 派单与执行

- 写清项目、模块、入口、目标、约束和验收方式。长说明用 `document` 附原文，正文保留摘要。
- 询问或派单必须有 `target` 或 `targets`。群聊无 @ 的消息只留在本组。独立任务用 `supersedePrevious: false`。
- 负责人从接单做到验证和回报。遇到问题先排查，按授权直接推进。缺权限就在原话题发确认卡，写清目标和影响。用户确认后续办，拒绝时说明结果。登录或密钥解锁由用户操作。
- 已验证同一版本和条件时复用证据。内容变了或证据缺项时，只补相关验证。另派测试或复核由用户指定。发布由指定负责人执行打包、签署、上线和回报。
- 源码和知识库能解决的问题直接处理。确需澄清时，`required` 用关联回信，`result_only` 按最终结果回报阻塞。收到「待补充」后给出缺失位置和前提，随后继续上报状态。
- 群里只发待决定事项、影响交付的异常和最终结果。回报写明结果、验证和交付位置。已经登记的状态与同一授权请求只发一次。
- 「失败后自动续办一次」默认关闭。开启后，已开启自动接收的窗格可对关联原消息的本轮协议失败续办一次。看到「工作台自动续办」先核对已完成的步骤和外部操作结果。需要审批的操作发新确认卡，回信和结案沿用原 MSG_ID。
- 明确轮次失败或终端意外退出时，工作台在群聊发系统告警，并按配置发送离线邮件。终端待审批满 25 秒时可发离线提醒。普通待命时按原消息编号回复或结案。
- 发现可复用的新入口、规则和排查结论时，按 `read-knowledge-skill` 归档。已有准确记录直接引用。

## 交付文件或链接

- 先核对文件存在。把图片、视频、文档、发布包和校验清单用 `files` 发给 `@工作台用户`。正文写明用途。每条最多 20 个文件，超出时分批。
- 群聊交办带 `replyTo`。用户在 CLI 直接交办时省略。跨端按获准的回信和附件权限处理。
- 跨端协作可发 Word、Excel、PPT、WPS、PDF、CSV、图片、音视频和常见压缩包。双方都要支持相应格式。可执行文件、脚本及 docm、xlsm、pptm 等扩展名不支持。遇到 415 先确认格式，不要改后缀绕过，也不要重复投递。
- 用户发截图提问时直接回答。交付成果时再发送清单。可在 CLI 同时展示结果。
- 用户点击文件名可预览支持的格式。发布包等文件可定位到项目文件夹。
- 在线文档和下载地址用可访问的完整 HTTP 或 HTTPS 地址，每行一个。单独交付链接也发群聊。用户点开会进入浏览器新标签。

```sh
FF.AgentCollaboration agent send-to-agent --json '{"target":"@工作台用户","message":"操作视频、说明与安装包","files":["output/demo.mp4","docs/usage.md","output/workbench.zip"]}'
```

## 数据报表与图表展示

向用户汇报数据汇总、趋势对比或占比时，可在群聊消息正文或 Markdown 文档中直接使用标准 GFM 表格与 `chart` 代码块，工作台会自动渲染为可视化报表并支持一键复制：

- **数据表**：使用标准 Markdown 表格（`| 指标 | 数值 |`），数值列自动右对齐，窄屏自动横向滚动。
- **图表代码块**：使用 ```` ```chart ```` 包裹合法 JSON，支持 4 种 `type`：
  - `kpi`：指标汇总卡片（`items: [{ label, value, delta?, tone?: "up"|"down"|"neutral" }]`）
  - `line`：折线图（`x: string[]`, `series: [{ name, data: number[] }]`, `unit?`）
  - `bar`：柱状图（`x: string[]`, `series: [{ name, data: number[] }]`, `unit?`）
  - `pie`：占比环形图（`items: [{ name, value: number }]`, `unit?`）

````markdown
```chart
{"type":"line","title":"近5日任务完成趋势","unit":"单","x":["周一","周二","周三","周四","周五"],"series":[{"name":"已完成","data":[12,18,15,26,31]}]}
```
````

JSON 须严格合法（双引号、无注释、无尾逗号）；解析失败时工作台自动回退显示原代码块。

## 查本组群聊

本组红旗组长用 `collab_call` 查记录。组员和专用审阅窗不可查。查询不会领取消息或改变回执。

```json
{"command":"list_topic_chat","args":{"query":"验收","limit":10}}
```

用 `sender` 按发件人名或来源筛选。结果按时间倒序。需要旧消息时，把 `nextBefore` 原样传给 `before`。正文被截断时，单独传 `messageId` 读取原文。有独立交接文档时，仍按原信封用 `read-handoff-doc`。

## 撤回与重发

`delivery_uncertain` 表示终端可能已收到消息。先查原会话，确认未执行后再重发。重发会产生新编号。撤回和重发各自单独调用。撤回字段不能与正文或文档混传。覆盖只影响同一发件人与同一目标之间可撤回的消息，已开工的任务继续执行。示例见 `cli-reference`。
