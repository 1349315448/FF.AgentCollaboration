# 架构设计与代码结构

本文档是 `FF.AgentCollaboration` 的架构蓝图与分层规范。所有新增功能、引擎适配、跨端能力、插件扩展与代码审核均以本文档为落位依据；存量稳定代码不搞推倒重写，按“新代码严格守规 + 触及即局部收敛 + 专期渐进拆解”演进。

## 一、系统分层与依赖铁律

### 1.1 后端六层架构（`src/FF.AgentCollaboration`）

依赖严格保持单向：`Presentation → Application → Domain`；`Protocols` / `Storage` / `Engines` / `Platform` / `Plugins` 仅依赖 `Domain` 与 `Shared`，禁止反向依赖 `Application` 或 `Presentation`。

| 层级 | 目录 | 唯一职责归属 | 禁止事项 |
| --- | --- | --- | --- |
| **Domain（领域核心）** | `Domain/` | 实体、值对象、输入校验（`WorkbenchInput`）、错误语义（`WorkbenchError`）、纯状态与业务规则 | SQL、HTTP、`Process`、文件系统、框架依赖 |
| **Protocols（底层协议）** | 协议模块（独立于业务，后续逐步收口至 `Protocols/`） | 纯协议编解码与通道：ACP/JSON-RPC（`RpcPipe`）、远程 E2EE 帧与隧道代理（`RemoteFrames`/`RemoteWorkbenchProxy`）、`SmtpMail`、`RtcWorker` 边车协议 | SQLite 查询、业务权限判断、话题/窗格规则 |
| **Storage（存储与文件）** | `Infrastructure/Storage/`、`Infrastructure/Files/` | SQLite 领域仓储、统一键值配置与泛型加密读写（取代把非联邦配置塞进 `FedSetting`）、版本化 Schema 迁移、安全文件访问与知识库索引 | 业务编排、HTTP 状态码、直接启停引擎或推 SSE |
| **Engines（AI 引擎适配）** | `Engines/` | 引擎能力声明、统一注册与协议驱动（`IPlatformTerminalDriver`：ACP / Codex-RPC / ZCode-RPC）、平台终端运行器（拆分为连接恢复、TUI 交互、宿主上报） | 猜测第三方 CLI 私有 `.env`/多层内部配置；多处复制参数表 |
| **Application（业务应用）** | `Application/` | 按业务子域组织的用例服务：窗口生命周期、投递与回执、跨 Agent 协作与确认、联邦协作、访问控制/锁屏/远程设备、离线通知编排 | 底层帧编解码、原生 SQL、Win32/POSIX 细节、HTTP Header 拼装 |
| **Presentation（接入层）** | `Presentation/{Http,Mcp,Cli}/` | 薄路由、参数反序列化、声明式访问权限 Filter、MCP stdio 与 CLI 参数解析，调用 `Application` 返回结果 | 写跨表 SQL、手写分散权限 `if`、吞异常 |

**项目与平台技能引用。** 全控页面按需请求 `GET /api/topics/{id}/project-skills`。宿主用小组确定项目，复用 `EngineSkillRoots` 的项目目录扫描并合并已启用的项目托管技能。平台内置项复用设置页的 `PlatformSkill.All`，只返回名称、标题等元数据。群聊与平台窗格共享选择器。信封只携带引用及读取提示。Agent 从 `collab_call` 或 CLI 调用 `read_project_skill` 时，`ProjectSkills` 以窗口凭据重新限定项目与引擎，按目录键精确匹配。原生文件走受保护读取，托管项从技能包取主文档。`platform/<名称>` 仅精确匹配公开清单，复用 `CollaborationSkill.ReadPlatform`。同名项目技能不会覆盖平台项，身份专用规则不进入清单。输入键不拼入磁盘路径。

### 1.2 前端四层架构（`web/src/`）

单接收者操作使用对应模块的类型化命令。设置入口由 `store/settingsActivity.ts` 提供 `openSettings()` 和 `openSettings("devices")`，接收与视图可见分开核验。现存全局派发与迁移记录见[事件表](events.md)。旧布局兼容逻辑在 `runtime/workspaceModes.js` 逐文件启用 `@ts-check`，由前端类型检查覆盖。

聊天操作按小组调用 `services/chatCommands.ts`，同步接收与投递成功分开判定。`useComposerInput` 在中文组词期间由输入框暂存中间字串，结束或失焦时提交完整编辑，切组卸载只保存原组未被替换的草稿。`useComposerCommands` 校验当前接收者和目标，`useChatDelivery` 保持原请求号与异步回执，语音写入仍由 `voiceEditor` 核验实际内容和焦点。

布局、成员、窗格、语音、页面生命周期按域提供类型化命令或事实，见[迁移表](events.md)。工作台不派发 `ff:*`。独立门禁复用 iframe 时仅由 `workbenchPage.ts` 单向接入重同步。锁屏先停麦清缓存再卸载，退役先回收草稿再释放资源。`terminalRegistry.ts` 管 xterm 生命周期，`terminalReplay.ts` 仅在相同连接和终端代次的 xterm 写回调推进水位。仅平台终端隐藏窗格或收起表面时暂存 VT 字节，展开按历史边界分段补写。每窗格上限 512 KiB，超限释放缓冲，展开一次重新订阅宿主的模式与最近回放。原生 PTY 在未挂载渲染器时也按宿主行列立即解码并上报提示符，首次可测量才打开 xterm 视图。收起时保留原缓冲；若隐藏期间建立新流，已挂载的终端在重放边界重建解码器并重绑键入，避免隐藏测字。自动投递与平台草稿独立。六份 `*Prompt.js` 启用 `@ts-check`，共用 `promptScreen.ts` 屏幕类型，保留各引擎判定。麦克风采集和音频流仍由 `voiceMicrophone.ts` 与 `voiceSession.ts` 管理，高频数据不进入 React 状态。

| 层级 | 目录 | 职责与边界 |
| --- | --- | --- |
| **Transport / API** | `web/src/services/` | 统一 HTTP 请求封装（自动带 `X-FF-View`、统一处理 423 锁屏 / 409 顶号）、页面会话与跨端 WebSocket 代理、领域 API |
| **State / Store** | `web/src/store/` | 强类型领域状态唯一真相源；**禁止再新增 `ff:*` 全局 CustomEvent** |
| **UI 组件与基础控件** | `web/src/components/` | React + TypeScript 实现全部新功能，复用通用弹窗/表单/确认/Toast 控件；**禁止再往无类型 `web/src/runtime/*.js` 加新业务** |
| **Terminal Adapter** | `web/src/services/terminalRegistry.ts` | 隔离 xterm.js、ConPTY 字节流、重放与平台终端富视图适配，不直接操纵外部 DOM ID |

群聊历史由 `GroupChat` 保留已加载的数据。`chatHistory.ts` 按消息 ID 和完整返回内容复用未变项，`ChatWindow` 只挂载阅读窗口、回执和必要交互行。按 ID 记录可见消息的纵向偏移，补页前后校正距离。仅在滚动条直接落到整屏占位区时按缓存行高或 105 px 估算定位。引用、群概览、提醒及回执通过 `findMessage` 先挂载再定位，批量审批子项按确认 ID 定位，选择状态由父级持有。
成员计时不单独驱动消息列表。`frameClock.ts` 只在后台状态增量的其他字段完全一致、秒表已覆盖计时变化时复用已发布画面，继续同步终端与草稿。权限、投递、终端代际及未识别字段变化均走完整刷新。隐藏终端跳过视图测量，保留连接、原生提示符处理与回放水位，退役时释放资源。

通知音频由真实点击或按键触发预热。等待输入、组词、指针与滚轮活动停稳 400 毫秒后再尝试空闲初始化，临时监听随结束、隐藏、关闭提示音或通话释放。等待期间新到的可响通知可提前初始化，旧通知不补播。浏览器挂起音频时，下次手势可再次解锁。

### 1.3 跨平台与跨端边界

- Unix 的环境检查与引擎探测复用 UnixCommandPath。按继承顺序查找绝对路径，再检查常用安装位置。每次重新探测，不执行用户 shell 启动脚本。HostCommand.Resolve 和 Unix PTY 都给子进程补齐搜索路径，不修改宿主全局环境。
- **跨 OS（Windows / macOS / Linux）**：伪终端通过 `ITerminalProcess` 隔离（Windows ConPTY + JobObject，macOS/Linux Go `FF.AgentCollaboration.Pty` 边车）；命令/路径解析统一走 `HostCommand` / `ProjectFolders`；本地凭据加密统一走 `IDataProtectionProvider`；发布布局统一走 `Shared/PluginLayout.cs`。
- **跨终端（本机浏览器 / 远程电脑 / 远程手机 PWA / 局域网端）**：后端中间件与前端页面上下文统一派生会话能力（本机独占、全权工作台、配对受限端），业务路由与 UI **只检查能力语义，不散写 `location.hostname === "127.0.0.1"` 或拼装多个 Header 判断**。

### 1.4 五大可扩展插槽

新增同类能力时遵循“新增实现 + 集中注册，不改核心流程”：
1. **新 AI 引擎**：实现引擎适配器并集中声明能力、协议类型、默认模式与 MCP 兼容矩阵。
2. **新终端协议驱动**：实现 `IPlatformTerminalDriver`，平台终端宿主主循环零改动。
3. **托管插件（Skill / MCP）**：遵循 `plugins/{skills,mcp,webrtc,copilot}/` 目录布局与 `global/project + engines[]` 作用域规范，复用前端 `ResourceCatalog`。
4. **离线通知通道**：抽象统一通知事件与通道接口（邮箱及未来企微/飞书/钉钉/Webhook 共享在线抑制、60 秒冷却、脱敏与 MCP 入口）。
5. **远程传输通道**：加密信令 WebSocket、WebRTC DataChannel 与内网直连统一向上层代理提供加密帧流。

### 1.5 用例与持久化

Codex 原生终端和平台终端共用 `McpConfig.AppendCodex` 生成进程级配置。内置 `ff_collab` 默认询问，只对限定工具设置免提示。只读入口 `collab_read` 在 MCP 层按枚举和原命令契约校验，再交给原用例检查窗口身份与知识权限。单人纯文字入口 `send_local_message` 不进入外协路由，存储事务核对实际收件人或原用户消息所在小组。发起确认卡不授予执行权。插件发现、工具调用和操作计划使用独立 MCP 入口，和兼容入口 `collab_call` 共用参数校验与宿主网关。只对三个专用入口追加引擎免提示，保留插件授权、计划复核和执行守卫。Codex / TraeCLI 自动审批使用 `on-request`，平台终端不代答引擎发出的命令、文件或 MCP 确认。反重力原生端由 AGY 处理审批，平台端通过 ACP 应答，显式确认请求不能由自动模式代答。

新增用例先按职责选择 `Application/` 子目录。复用权限守卫和配置读写，保持领域逻辑与外部 IO 分离。

| 目录 | 负责内容 |
| --- | --- |
| `Workspace` | 启动与窗口生命周期。运行态投影在 `WindowRuntimeQuery`，写入前的配置准备在 `WindowConfiguration` |
| `Terminal` | 终端协调、中断与会话接续。纯画面分类在 `Infrastructure/Terminal/TerminalActivity.cs` |
| `Delivery` | 收件认领、任务提示、回执和重投判断 |
| `Chat` | 群聊、转发、轨迹与确认卡 |
| `Collaboration` | Agent 操作、组队、定时任务与离线通知 |
| `Knowledge` | 知识写入授权和 DSH 召回 |
| `Plugins` | 插件、技能、密钥与发布输入 |
| `Remote` | 配对设备、联邦、信令与 WebRTC |
| `Voice` | 听写、助手、选人与草稿回执 |

`Domain/AgentCommands.cs` 提供 CLI 与 MCP 共用的命令定义。窗格复用领域层参数解析和基础设施层记录路径校验，基础设施与引擎层不得反向调用应用服务。

`WorkbenchStore` 是存储入口。一次写用例由最外层 `Atomic` 取得立即写事务并提交，任何未处理异常都回滚。子仓储只借当前线程、当前事务的 `StoreSession`。跨仓读用 `ReadSnapshot`，禁止读快照升级写、缓存会话或在仓储自行提交。新增事务、投递或权限变更应覆盖第二条写失败、并发同号、撤权和重开后的迟到回执。

工作台、P0、知识索引与 DSH 用量库各自管理 `user_version`。先识别旧结构，拿到写锁后再核版本，结构与版本一起提交。高版本拒写，保留主库和 WAL。索引版本不等于真实知识文件迁移授权。更换宿主前核验旧版本可读性，保留配套一致备份，放写后不得用旧备份覆盖新增数据。

## 按需查阅

- [语音助手与听写](architecture-voice.md)
- [终端与消息投递](architecture-sessions.md)
- [页面状态、知识与远程同步](architecture-state.md)
- [授权、扩展与运维](architecture-operations.md)
- [前端命令与订阅](events.md)
- [架构检查与例外边界](architecture-gate.md)

## 二、运行机制概览

工作台是一个 .NET 10 控制台程序。浏览器连接本机 HTTP 和 WebSocket。每个窗格拥有一个 ConPTY 子进程，每个 CLI 通过独立的 stdio MCP 子进程收发交接。

显式指定 `--lan-http-port` 后，宿主在私网网卡开设独立的 HTTP 开发入口。仅环回端可签发配对码和撤销远程浏览器。配对会话绑定客户端地址，覆盖静态页面、API、SSE 与终端 WebSocket，撤销后宿主断开已建立的连接。联邦 HTTPS 仍独立校验分享凭据和节点证书指纹。

联邦在选定网卡上复用工作台端口并单独绑定 HTTPS。默认使用私网 IPv4。提供方可在本机配置对外 HTTPS 地址，分享链接使用该地址的主机与端口，支持直接监听和 TCP 端口映射。宿主按匹配的端点、实际监听地址和 Host 隔离控制面。分享链接携带节点、窗口和证书指纹。提供方用单窗授权控制收信，用 SQLite 短事务处理去重、配额和回执。请求方通过出站 HTTPS 提交任务，通过出站 SSE 接收回信，每次落库时一起提交游标。工作台数据库及其备份含节点私钥和对端凭据，应限本机用户访问。

跨内网连接使用独立的 `FF.AgentCollaboration.Signaling` 服务签发一次性邀请并交换协商信息。工作台用 `Application/Remote/RtcTransport.cs` 启动 `FF.AgentCollaboration.WebRtc` 后台进程。WebRTC DataChannel 承载联邦 HTTPS 流量，对端工作台只从专用环回端口接收联邦路由，并沿用节点指纹和授权校验。双方可直连时，任务正文和附件由两端传输。无法直连时可使用 TURN。工作台的信令配置以加密数据写入 SQLite，Windows 使用当前账号的 DPAPI 保护解密密钥。

跨端 MCP 通过 SQLite 发件箱持久化。请求方先上传已批准的附件，再用同一请求编号提交消息。追加附件采用原消息编号。提供方在事务中完成去重、扣额、附件绑定和收件。多文件授权可仅用于本次，也可长期授予发件 Agent。回信的 Markdown 附件引用与 SSE 游标同时落库，由独立的待下载记录补收。原发件窗口已关闭时，仍可从信箱取回回信文档。受管文件存放在数据目录的 `federation-inbox` 下。专用审阅窗口按已领取请求限制 MCP 可见范围，共享读写会话同时显示只读协议提示和 Git 审计结果。

`POST /api/federation/uploads` 的回执包含 `uploadId` 和 `pathHint`。后者展示相对于对端数据目录的受管位置。随后发送消息时用 `uploadId` 绑定文件，接收终端由本机解析实际路径。

### 原生会话的投递回执

引擎通过 `Engine.SubmissionReceipts` 为已绑定的会话提供可选回执。投递前，`ISubmissionReceiptSource.Begin` 记录该会话日志的读取起点。投递后只检查新增的原生用户消息，核对消息 ID 和完整正文。Codex 与 CodeBuddy 已接入。能够读取权威记录时，单纯的屏幕重绘不能确认送达。Codex 兼容投递中，原生队列显示消息编号后继续等待会话日志确认。

窗口的自动接收开关和收件方式独立保存。默认等待空闲。选「立即发送」时，Codex 工作中且原生编辑器确认可追加，工作台优先通过输入框提交；无法安全追加时使用可用的原生队列。兼容终端按可用输入画面投递。手工草稿和审批界面阻止自动写入编辑器。收件等待、原生提交与任务执行完成分别判断。

## 从功能定位代码

以下目录均位于 `src/FF.AgentCollaboration`。

| 改动内容 | 入口 | 职责 |
| --- | --- | --- |
| 命令与启动 | `Program.cs`、`Application/Workspace/WorkbenchStartup.cs` | 选择运行模式、识别旧库、初始化并持有数据目录锁 |
| HTTP、SSE 与 WebSocket | `Presentation/Http/` | 注册路由、校验本机来源、推送页面状态变更、传递终端字节与尺寸 |
| MCP | `Presentation/Mcp/`、`Application/Delivery/HandoffService.cs` | 解析 stdio 调用，按窗口授权发送、重发、读取交接文档 |
| 领域模型与规则 | `Domain/` | 话题、窗口、收件、快捷指令及消息文本格式。领域代码只依赖标准库 |
| 窗口与会话 | `Application/Workspace/Workbench.cs`、`Application/Terminal/SessionCatalog.cs` | 创建、恢复、切换、释放窗口，汇总状态，查询历史、模型和额度 |
| 原生引擎 | `Engines/` 下的各 CLI 适配器 | 将引擎统一接口转换为各自的启动参数、协议请求和历史操作 |
| SQLite | `Infrastructure/Storage/` | 模式升级、事务、投递认领、配置与一致性备份。按窗口、收件、偏好和话题分别维护 SQL |
| 终端与文件 | `Infrastructure/Terminal/`、`Infrastructure/Windows/`、`Infrastructure/Files/` | 管理 ConPTY 与进程树、回放终端输出、校验路径、读写归档 |
| 浏览器 | 仓库根目录的 `web/src/` | React 组件负责工作台界面。`store/workbenchStore.ts` 保存快照和话题布局，`services/terminalRegistry.ts` 按窗口 ID 管理 xterm 与 WebSocket。`runtime/terminal.js` 处理 ConPTY 字节流、提示符和提交确认 |
| 命令行协作验收 | `Coordination/` | 独立的双向交接与断线恢复场景，使用自己的运行目录和数据库 |

前端开发在 `web` 目录运行 `npm ci` 和 `npm run dev`，使用 `FF_WORKBENCH_URL` 指定本机后端。`npm run build` 执行类型检查、生成 `wwwroot`，并将静态资源同步至 Debug 与 Release。仓库随附构建产物，日常双击启动脚本只需要原有的 .NET 环境。

**首次运行。** 工作台先检查已有数据库和可迁移的旧库。全新安装只开放初始化状态和目录浏览。用户确认三个目录后，服务在目标目录中准备临时 SQLite、保存目录设置、发布数据库，再开放工作台 API 并唤醒投递循环。普通启动直接打开已有数据库。引导配置记录下次启动要使用的位置。

## 验证入口

- `tests/check_workbench.py` 覆盖首次建库、旧库迁移、窗口授权、消息重发、原生投递、进程释放和额度。
- `tests/check_recovery.py` 检查 CLI 协作丢失确认时的恢复。
- `tests/check_topics.py` 与 `--create` 分别验证工作台交互与建窗流程。在 Windows 安装 Python、Node.js、Playwright 和 Chromium 后运行。可用 `CHROME_PATH` 指定浏览器。
- `tests/check_session_history.py` 使用已安装的 CLI 和临时会话。
- `tests/check_signaling_tls.ps1` 检查信令证书续期和指纹校验。`tests/check_signaling_settings.py` 检查加密配置、邀请签发和可选的 Chromium 界面验证。`tests/check_webrtc_federation.py` 使用两套独立工作台验证 WebRTC 收发和跨端附件授权。
- 隔离副本运行 `python -B scripts/architecture_gate.py --base <基线树>` 与 `python -B tests/check_architecture_gate.py`。门禁通过后仍需验证权限和运行行为。
- `python -B tests/check_sqlite_migrations.py` 使用临时库检查事务边界、迁移回滚、并发及 WAL 中的高版本保护。
- 对照 `tests/check_platform_drivers.py`、`tests/check_cursor_engine.py`、`tests/check_dsh_engine.py` 和 `tests/check_minimax_engine.py` 验证协议。外部引擎仅接入隔离配置和回环模拟服务。
