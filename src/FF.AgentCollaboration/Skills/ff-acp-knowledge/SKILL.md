---
name: ff-acp-knowledge
description: 在 FF.Agent 工作台查找项目知识、读取话题计划及个人记忆、记录可复用经验，或为确实缺少前提的协作任务回信澄清。
---

# 工作台知识库

本页的平台操作均为本机 CLI 子命令。先运行 `FF.AgentCollaboration agent --help`；单个命令追加 `--help` 查看字段。

团队分工、接任和卸任步骤见 `read-team-skill` 返回的当前角色手册。

## 优先使用已有知识库

先查项目或 CLI 是否已有维护中的知识库或记忆系统。有就沿用原位置和使用方式。经本话题组长确认，可在 `project/INDEX.md` 简要登记名称、实际路径与查阅入口，方便其他成员找到原文。

项目和 CLI 缺少对应记录时，可在平台 `.ff-acp-knowledge` 保存有复用价值的知识。团队协作的 `TEAM.md`、`PLAN.md` 和个人任务经验也可以留在平台，既有资料以原系统为准。

能从当前对话、熟悉的模块或源码确定位置和方案时直接处理。需要补足项目背景时，先用 `kb-team-context` 了解当前话题的组长、成员、任务计划和个人记忆，再用短查询找相关条目。

只有当前上下文、源码和知识库仍不足以确定目标或前提时，才将原消息上报为 `need_info`，并用 `replyTo` 与 `finalReply: false` 回信，明确说出需要补充的位置、目标或约束。收到澄清后，对原消息重新上报 `working`。

## 查询与写入

| 工具 | 参数与结果 |
|---|---|
| `kb-team-context` | 参数为空。返回当前话题组长、成员和共享计划摘要。已有个人 `MEMORY.md` 时还会返回其摘要。按任务保存的个人记录用 `kb-search` 查询。 |
| `kb-search` | 可传 `query`、`scope`、`theme`、`keywords`、`topicId`、`limit` 和 `offset`。传 `recordsOnly=true` 浏览本话题的成员任务记录。`includeArchived` 默认关闭。结果含知识库相对路径、层级、标题、主题、关键词、状态、更新时间和摘要。 |
| `kb-read` | 传查询返回的相对 `path`。结果含 Markdown 原文、Frontmatter 和文档版本。 |
| `kb-create-record` | 新建任务、交接或经验。分类可传 `kind`、`domain`。只需 `title` 和 `content` 正文。可传 `scope`、`theme`、`keywords`、`status`、`taskId`、`replyTo`。返回相对 `path`、`id`、`created`、`version`。 |
| `kb-write` | 必填 `scope`、`path`、`content`。可传 `title`、`theme`、`keywords`、`status`。更新已有总计划、团队名册或话题任务记录时，必传 `kb-read` 返回的 `version` 到 `expectedVersion`。版本冲突时重读，并合并自己的修改。 |

`scope` 可取 `project`、`topic` 或 `agent`。项目知识以及当前话题的 `PLAN.md`、`TEAM.md`、`SUMMARY.md` 由人工指定的组长维护。成员在当前话题的 `records/` 记录供团队查阅的进度、证据和交付结果。用 `scope=agent` 在自己的 Agent 目录建档，保存个人排查过程与经验。组长自己的任务经验也按个人记录处理。文档的分享范围由该项目的知识库设置决定。调用窗口所能看到的内容以服务返回为准。

记录新发现的模块入口、经过验证的排查结论、关键决策和能复用的任务经验。给记录填写 `theme` 与少量 `keywords`，方便后续查找。状态可用 `planned`、`working`、`done`、`blocked`、`archived`。日常小改动沿用正常协作回执。

`kind` 可选 `record`（默认）、`task`、`handoff`、`experience`。仅组长可用 `rules`、`chains`、`pitfalls`、`decisions` 建立项目级记录，省略 `scope` 时这四类自动选 `project`。`domain` 是可选模块短名，限 1–32 个字母、汉字、数字、短横线或下划线，以文字或数字开头，禁用路径与设备保留名。

默认检索排除完整目录段 `archive`、`archives`、`archived`、`归档`，以及项目旧稿目录 `project/history/`（忽略大小写）和标记 `status: archived` 或 `archived: true` 的文档，`archive-notes` 和 `history-notes` 仍可查。查历史传 `includeArchived=true`，仅包含原有权限内的结果。领单提示与 DSH 自动召回始终排除归档。

新建默认写本话题自己的记录目录。不要传路径、时间或 YAML。宿主用本机时间生成 `YYYY-MM-DD-HHmmss-标题.md`，重名时追加 ULID 末四位。审码和验收可沿用同一 `taskId`，用 `replyTo` 指向上一环。`kb_read` 直接用返回的 `path`。交接时 `send_to_agent.document` 用项目相对路径 `.ff-acp-knowledge/<path>`。更新用 `kb-write`，保留原编号和创建时间。

## 命令示例

MCP 调用 `collab_call({"command":"kb_create_record","args":{"title":"交接","content":"已验证，待复审"}})`。


```shell
FF.AgentCollaboration agent kb-team-context
FF.AgentCollaboration agent kb-search --json '{"query":"终端投递","scope":"topic","theme":"消息投递","keywords":["确认回执"],"limit":8}'
FF.AgentCollaboration agent kb-read --json '{"path":"topics/原生终端-a1b2c3/PLAN.md"}'
FF.AgentCollaboration agent kb-create-record --json '{"scope":"agent","title":"终端回执排查","theme":"消息投递","keywords":["确认回执","终端"],"status":"done","content":"以接收端的投递确认区分排队和已接收。"}'
FF.AgentCollaboration agent report-task-status --json '{"messageId":"aabbccdd","status":"need_info"}'
FF.AgentCollaboration agent send-to-agent --json '{"target":"@发件人","replyTo":"aabbccdd","finalReply":false,"message":"请补充受影响的项目、页面入口和预期结果。"}'
FF.AgentCollaboration agent report-task-status --json '{"messageId":"aabbccdd","status":"working"}'
```

## 选择证据与沉淀位置

- 已知符号或源文档直接定位。做功能或行为决策时优先读项目正式规则和功能当前链，并用当前代码核对适用前提。历史检索用于解释决策、相似故障或证据冲突。记录检索缺口，沿用已定位源文档。
- 收尾先用 `kb_search` 查重。只归并已验证且可复用的约束、决定和故障。一次性进展留在任务回执。已有条目先 `kb_read`，带 `expectedVersion` 合并更新。成员写本组记录，正式项目规则由组长维护。
- 经验按四项写。**现象与范围**写版本和入口，**原因**写已确认的根因，**处理**写有效步骤，**验证证据**写命令、结果或记录链接。领取时附带的历史线索先查原文，再核对当前实现。
- 按已确认规则、已验证事实或待验证线索标注证据状态。变更影响功能当前链时，按 `read-development-skill` 的 `kind: "ff-logic-chain"` 更新已核验节点。只读取证时保留既有资料。
- 项目显式维护派生索引时，在本批源文档和任务状态写完后按既有机制同步。记录实际完成状态和失败影响。

## 会话接续检查点

上下文用量达到约 80% 时，可用 `kb-create-record`（`scope=agent`）把当前目标、已完成事项、未提交的改动、待办和待回复消息编号写成个人记忆。接续时把该记录的路径作为 `continue-session` 的 `knowledgePath`。

完整的原生会话记录由工作台保管。个人检查点写可执行的摘要，团队总计划只更新进度和需要共享的链接。优先沿用项目已有的知识库，保留它的入口供下一会话查阅。
