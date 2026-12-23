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

| 层级 | 目录 | 职责与边界 |
| --- | --- | --- |
| **Transport / API** | `web/src/services/` | 统一 HTTP 请求封装（自动带 `X-FF-View`、统一处理 423 锁屏 / 409 顶号）、页面会话与跨端 WebSocket 代理、领域 API |
| **State / Store** | `web/src/store/` | 强类型领域状态唯一真相源；**禁止再新增 `ff:*` 全局 CustomEvent** |
| **UI 组件与基础控件** | `web/src/components/` | React + TypeScript 实现全部新功能，复用通用弹窗/表单/确认/Toast 控件；**禁止再往无类型 `web/src/runtime/*.js` 加新业务** |
| **Terminal Adapter** | `web/src/services/terminalRegistry.ts`（后续独立至 `terminal/`） | 隔离 xterm.js、ConPTY 字节流、重放与平台终端富视图适配，不直接操纵外部 DOM ID |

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

### 1.5 存量基础类渐进演进路线（不推倒重写）

- **约束新代码**：禁止继续向已偏重的核心基础类（`Workbench.cs`、`TerminalSession.cs`、`PlatformTerminalHost.cs`、`WorkbenchStore`、`web/src/runtime/*.js`）堆砌新的独立业务域。
- **Phase 1（后端底座收口）**：统一 HTTP 访问策略 Filter 与会话能力模型、统一配置与加密读写助手、拆解 `PlatformTerminalHost.RunPane` 与 `Workbench.cs` 平台终端协调部分、抽出离线通知通道接口。
- **Phase 2（存储与前端收敛）**：将 `WorkbenchStore` 按领域拆为独立小仓储与版本化迁移、集中化引擎注册表、分批将 `web/src/runtime/*.js` 迁入 TypeScript + Store。

---

### 1.6 连续语音指挥

主电脑全控页配置语音，配对全控页须另获远程授权。VoiceSessionService 独占一路上游，绑定设备和活跃页。浏览器与宿主交换 PCM、状态、导航回执和确认卡。麦克风选择与音频处理偏好仅存本设备，试音只测本地电平。声学实机验收、预算预扣和指定消息朗读仍为后续目标。

`VoiceGateway` 先按设备、页面和授权活跃组过滤，再计数、排序、分页。首次启用预选当前活跃组，保存明确名单，新组不继承。GET `/api/voice/tools` 列出八项定义，HTTP 只开放查询与拟稿。确认卡在宿主内存保留 60 秒，`/api/voice/eligible` 复查自动发送资格，确认或取消提交原卡。发送复用工作台用户的 PostUserChat 事务。

**连续通话与边界**

- **配置**。宿主沿用 `voice_settings` 的 DataProtection 保护和原有字段。旧单套作为默认配置，当前服务与备用服务在同一密文内原子保存。每套独立保存服务商、模型、地址、工作区、预算和密钥。仅主电脑全控页可看备用列表、保存选择或删除非当前配置，接口只返回密钥是否存在与尾号。按版本拒绝过期写入，密钥只按同一配置和服务目标保留。切换服务终止原通话，通话时限、远程和小组权限统一管理，撤权立即停流。
- **通话反馈**。浏览器只在本机计算当前音频块的均方根音量，聆听用输入电平、播放按队列时钟取分帧电平，静音显示静止低条。收到服务商 `session.updated` 且麦克风就绪后进入聆听。宿主透传说话起止状态，等待回复、播放和无音频返回分开提示。音量、音频和正文不写入审计。过期线路的额度错误不会停用新线路。
- **模型建议**。OpenAI Realtime（推荐 `gpt-realtime-2.1-mini` / 备选 `gpt-realtime-2.1`）与通义千问百炼 DashScope WebSocket（推荐 `qwen3.5-omni-flash-realtime` / 备选 `qwen3.5-omni-plus-realtime`，支持选填 Endpoint/Workspace ID）。
- **回复音色**。每套配置的 `voice` 随密文保存。设置页展示和保存校验共用宿主 `VoiceCatalog`，按服务商与模型精确匹配。空串表示模型默认，创建会话时省略音色字段。旧千问改用模型默认，已收录的旧 OpenAI 配置保留 Marin。显式选择时，千问 3/3.5 使用 `session.voice`，千问 3.8 和 OpenAI 使用 `session.audio.output.voice`。只改音色不打断已有通话。
- **连续通话**。点群聊工具栏声波钮，或在电脑空白处按 Space、使用 Alt+Space。点 30px 胶囊主体切换静音，右侧 × 挂断。Esc 挂断或取消拟稿。输入框与终端保留空格原用途。静音时关闭麦克风音轨，播报结束后仍尊重手动静音。
- **数据地图**。建连仅传 L0（≤600 字符），含发起页选中组、授权计数和最多三个项目。模型理解语义，优先用通话内短引用，名称仅规范化精确匹配。voice_map_overview 含空组，voice_map_agents 给出归属和状态，voice_alerts 只报组、人和提醒类别。L1 每页至多 8 项、1,200 字符，状态筛选、单人详情与提醒 L2 至多 5 项、900 字符。游标只用于相同查询。复用快照最终态，唤醒优先，后台工作只计一次，区分自动休眠与手动离线。无绑定本次运行的可靠任务说明时 `tk` 为 null。项目、小组、成员和提醒分别以 `p/t/m/a` 标识，`pn/tn/mn` 仅作精确名称兜底，`br` 指向刚汇报的小组。称呼、风格、口吻由各配置共用，只影响表达。
- **八项工具**。除概览、成员、提醒、切组、拟稿与挂断外，`voice_open_view` 仅打开枚举页面，复用页面权限并核对可见回执。`voice_map_overview(k=items)` 在授权组最近 40 条可转发聊天中查有效附件和网页，向模型只给短引用、名称或域名、类型、发送者和文件夹能力。`voice_open_item(ref,act)` 在本通话已返回的引用内重查原消息，仅允许预览、主电脑开所在文件夹或打开原 HTTP(S) 网页。弹窗拦截转为手动入口，未收到成功回执不报成功。
- **静默执行**。宿主发 `stage` 驱动短提示。切组、打开成功、生成确认条及挂断不追加 `response.create`。查询、阅读与失败澄清保留语音反馈。
- **主动汇报**。本机默认关闭。复用通知去重，前台交互解锁后只用离线中文语音合成固定句式，限完成、待审批和异常停工，15 秒冷却，通话静默。无离线音色沿用提示音。手动开启的免提在岗只保留撤权监听，汇报后为授权组开 12 秒本地检测窗。有声才建立一轮实时连接，噪声可能触发计费。切后台、锁屏或撤权立即退出。
- **声纹**。一期不采集声纹，避免伪造、误拒和额外合规成本。二期可自愿开启本地声纹过滤，不用声纹鉴权。
- **页面回执**。voice_switch_topic 只给发起页发请求号与登记目标。选中、快照与群聊就绪才回执，不改全局项目。超时 8 秒或抢切回报未确认，忽略迟到回执。音频在 response.done 前暂存，丢弃工具轮的抢答音频。voice_hangup 立即结束上游和本页通话。切换服务、撤权和断开使短引用失效。
- **工具隔离**。地图不含完整路径、真实 ID、角色长文、聊天正文、命令或密钥。voice_prepare_message 只拟稿，外协按开放方向、暂停和额度复验，必须手动发送。无窗口令牌、通用命令分派、领件或审批能力。
- **发送确认**。拟稿先断流。无框确认条左侧预览正文，右侧固定「取消」和「发送」。确认条随内容变宽，默认最多显示两行。超长时点箭头展开全文，可滚动查看，再点收起。Esc 取消。设备浏览器可单独开启「免点击自动发送（3 秒可撤回）」，默认关闭。仅自有成员且在白名单中的简短回执、进度或排期确认可自动发送。倒计时前后按授权成员复核唯一收件人。撤回、Esc、切后台、锁屏或撤权时中止。宿主仍核对原卡并原子消费。禁止语音直接审批、发布、删除文件、操作密钥或变更权限。
- **手机入口**。群聊工具栏保留单个 28px 声波钮。手机胶囊随可视视口移动，安全区下留 8px，两条间隔 6px。HTTPS 页面中的 iframe 须带 `allow="microphone"`。API Key 只留在主电脑宿主，绝不下发手机。
- **停流**。同账号仅一路通话。静音倒计时 60 秒或达到通话时长上限自动挂断。`visibilitychange` 转入后台、`pagehide`、锁屏、断网或撤权立即停麦断流。挂断清空音频和临时上下文，不建持久语音会话，只闪简短动作回执。
- **脱敏审计**。「设置 → 语音助手 → 操作记录」只读展示。失败原因只记枚举码 `reason`。记录 `traceId`、`deviceId`、`mode`（`ptt` / `continuous`）、`scope`（`global` / `topic:<id>`）、`toolName`、`targetTopicId`、`targetRecipientId`、`confirmCardId`、`outcome`（`executed` / `cancelled` / `expired` / `blocked` / `quota_exhausted` / `rate_limited` / `error`）、`durationMs`、`timestampUtc`。审计和诊断日志严禁落盘原始音频、声纹、完整转写正文或 API Key。
- **费用**。OpenAI 赠额可用于有 Realtime 权限且赠额适用的项目，用完会继续扣已购余额。建议选择无已购余额且关闭自动充值的预付组织。个人 Key 无公开赠额查询接口，显示「未知」并提供[账单入口](https://platform.openai.com/settings/organization/billing/overview)。本地预算先预扣，余额不足不发起。遇 429 立即断流，不自动重试，区分额度耗尽与限流。
- **一期验收**。在桌面 WebView2、iOS Safari / Chrome 和 Android Chrome 实机验证 HTTPS、iframe 授权、采集与停麦。桌面与 iOS 各测 100 条指令和 100 条干扰，覆盖噪音、同音词和旁人喊话。各端意图与对象同时正确率 ≥95%，干扰出卡率 ≤1%。未开麦上传、误播正文、未确认发送、越权、重复执行、已读变更和密钥泄露均须为 0。

## 二、运行机制概览

工作台是一个 .NET 10 控制台程序。浏览器连接本机 HTTP 和 WebSocket。每个窗格拥有一个 ConPTY 子进程，每个 CLI 通过独立的 stdio MCP 子进程收发交接。

显式指定 `--lan-http-port` 后，宿主在私网网卡开设独立的 HTTP 开发入口。仅环回端可签发配对码和撤销远程浏览器。配对会话绑定客户端地址，覆盖静态页面、API、SSE 与终端 WebSocket，撤销后宿主断开已建立的连接。联邦 HTTPS 仍独立校验分享凭据和节点证书指纹。

联邦在选定网卡上复用工作台端口并单独绑定 HTTPS。默认使用私网 IPv4。提供方可在本机配置对外 HTTPS 地址，分享链接使用该地址的主机与端口，支持直接监听和 TCP 端口映射。宿主按匹配的端点、实际监听地址和 Host 隔离控制面。分享链接携带节点、窗口和证书指纹。提供方用单窗授权控制收信，用 SQLite 短事务处理去重、配额和回执。请求方通过出站 HTTPS 提交任务，通过出站 SSE 接收回信，每次落库时一起提交游标。工作台数据库及其备份含节点私钥和对端凭据，应限本机用户访问。

跨内网连接使用独立的 `FF.AgentCollaboration.Signaling` 服务签发一次性邀请并交换协商信息。工作台用 `Application/RtcTransport.cs` 启动 `FF.AgentCollaboration.WebRtc` 后台进程。WebRTC DataChannel 承载联邦 HTTPS 流量，对端工作台只从专用环回端口接收联邦路由，并沿用节点指纹和授权校验。双方可直连时，任务正文和附件由两端传输。无法直连时可使用 TURN。工作台的信令配置以加密数据写入 SQLite，Windows 使用当前账号的 DPAPI 保护解密密钥。

跨端 MCP 通过 SQLite 发件箱持久化。请求方先上传已批准的附件，再用同一请求编号提交消息。追加附件采用原消息编号。提供方在事务中完成去重、扣额、附件绑定和收件。多文件授权可仅用于本次，也可长期授予发件 Agent。回信的 Markdown 附件引用与 SSE 游标同时落库，由独立的待下载记录补收。原发件窗口已关闭时，仍可从信箱取回回信文档。受管文件存放在数据目录的 `federation-inbox` 下。专用审阅窗口按已领取请求限制 MCP 可见范围，共享读写会话同时显示只读协议提示和 Git 审计结果。

`POST /api/federation/uploads` 的回执包含 `uploadId` 和 `pathHint`。后者展示相对于对端数据目录的受管位置。随后发送消息时用 `uploadId` 绑定文件，接收终端由本机解析实际路径。

### 原生会话的投递回执

引擎通过 `Engine.SubmissionReceipts` 为已绑定的会话提供可选回执。投递前，`ISubmissionReceiptSource.Begin` 记录该会话日志的读取起点。投递后只检查新增的原生用户消息，核对消息 ID 和完整正文。Codex 与 CodeBuddy 已接入。能够读取权威记录时，单纯的屏幕重绘不能确认送达。Codex 兼容投递中，原生队列显示消息编号后继续等待会话日志确认。

窗口的自动接收开关和收件方式独立保存。默认等待空闲。选「立即发送」时，Codex 工作中且原生编辑器确认可追加，工作台优先通过输入框提交；无法安全追加时使用可用的原生队列。兼容终端按可用输入画面投递。手工草稿和审批界面阻止自动写入编辑器。收件等待、原生提交与任务执行完成分别判断。

## 从功能定位代码

以下目录均位于 `src/FF.AgentCollaboration`。

| 改动内容 | 入口 | 职责 |
| --- | --- | --- |
| 命令与启动 | `Program.cs`、`Application/WorkbenchStartup.cs` | 选择运行模式、识别旧库、初始化并持有数据目录锁 |
| HTTP、SSE 与 WebSocket | `Presentation/Http/` | 注册路由、校验本机来源、推送页面状态变更、传递终端字节与尺寸 |
| MCP | `Presentation/Mcp/`、`Application/HandoffService.cs` | 解析 stdio 调用，按窗口授权发送、重发、读取交接文档 |
| 领域模型与规则 | `Domain/` | 话题、窗口、收件、快捷指令及消息文本格式。领域代码只依赖标准库 |
| 窗口与会话 | `Application/Workbench.cs`、`Application/SessionCatalog.cs` | 创建、恢复、切换、释放窗口，汇总状态，查询历史、模型和额度 |
| 原生引擎 | `Engines/` 下的各 CLI 适配器 | 将引擎统一接口转换为各自的启动参数、协议请求和历史操作 |
| SQLite | `Infrastructure/Storage/` | 模式升级、事务、投递认领、配置与一致性备份。按窗口、收件、偏好和话题分别维护 SQL |
| 终端与文件 | `Infrastructure/Terminal/`、`Infrastructure/Windows/`、`Infrastructure/Files/` | 管理 ConPTY 与进程树、回放终端输出、校验路径、读写归档 |
| 浏览器 | 仓库根目录的 `web/src/` | React 组件负责工作台界面。`store/workbenchStore.ts` 保存快照和话题布局，`services/terminalRegistry.ts` 按窗口 ID 管理 xterm 与 WebSocket。`runtime/terminal.js` 处理 ConPTY 字节流、提示符和提交确认 |
| 命令行协作验收 | `Coordination/` | 独立的双向交接与断线恢复场景，使用自己的运行目录和数据库 |

前端开发在 `web` 目录运行 `npm ci` 和 `npm run dev`，使用 `FF_WORKBENCH_URL` 指定本机后端。`npm run build` 执行类型检查、生成 `wwwroot`，并将静态资源同步至 Debug 与 Release。仓库随附构建产物，日常双击启动脚本只需要原有的 .NET 环境。

## 三条关键调用路径

工作台通过 `GET /api/engines/capabilities` 读取各引擎的模式、会话操作、模型与推理选项支持。适配器声明能力，建窗表单和会话抽屉使用同一份清单。动态模型、历史和额度仍通过各自接口读取。额度的 `status` 区分可用、无限额、不支持和暂时不可读。

**打开窗口。** HTTP 接收建窗请求，工作台服务验证项目、话题和历史绑定。对应引擎生成新会话或分支的原生参数并注入窗口 MCP 授权。终端层启动进程，浏览器通过 WebSocket 重连同一窗格。Codex 与 TRAE CLI 2 共用 app-server 协议。Copilot 使用 ACP，CodeBuddy 读取项目会话文件，千问使用 `qwen sessions`。ZCode 使用自己的 app-server 协议创建、命名和查询会话，再用 `--resume` 打开终端。

**平台终端错误。** 协议驱动通过 `EngineProtocolError` 保留引擎返回的错误文本和代码，失败请求由 `EngineRpcError` 带回，运行中的错误通知由 `EngineErrorNotice` 带回。宿主统一脱敏，按轮次或窗格沿用现有对话流和启动状态展示。只有引擎明确报告重试时才标记重试，最终失败保留已生成内容。协议接单回执与本轮结果各自记录。订阅额度、余额和其他错误使用同一套处理。

同一轮中，`noticesBeforeOutput` 记录已有后续输出的错误提示条数，旧数据默认 0。回答、思考、工具或审批有新进展时推进计数，提示队列淘汰旧项时同步扣减。页面把这些提示放在本轮过程与回答之前，仅当轮次仍在进行且最新提示仍待重试时显示重试状态。

**平台终端配置。** Codex 切换模型或推理档位时，按同一线程的读回结果确认后再更新配置。切换期间和未确认后收到的设置通知不能覆盖已确认配置。平台终端在上报和保存前校验模型、档位标识，错误说明和选项显示名经过脱敏。

MiniMax Code 使用同一个 ACP v1 驱动，保留厂商的 `mvs_` 会话标识和 `provider/model#variant` 模型标识。工作台将运行模式和 `permissionMode` 分别同步。MiniMax 执行 Auto 策略后仍发出的审批请求由现有确认卡处理。托管 MCP 使用会话级 ACP 配置，项目 Skill 挂载到 `.minimax/skills`。

ZCode 的窗口专属 MCP 配置位于工作台数据目录的 `engine-profiles/<window-id>/`。窗格沿用用户的模型凭据、会话库和项目配置，独立的用户级配置包含工作台 MCP 和会话库位置。窗口授权只通过进程环境传递。

**发送交接。** MCP 从进程环境取窗口授权，应用服务校验收件地址、正文、摘要和重发参数。存储层在同一事务中核对身份、解析目标、登记附件和消息。写终端前先把消息从 `pending` 认领为 `writing`，再根据原生输入状态记录结果。只有仍处于 `pending` 的消息可重新认领。若宿主在提交期间退出，下次启动将其标为待核对。首次看到新消息时，页面播放一次交接动画。信封从发件方指尖沿弧线旋转，水平滑入收件方邮箱。

**首次运行。** 工作台先检查已有数据库和可迁移的旧库。全新安装只开放初始化状态和目录浏览。用户确认三个目录后，服务在目标目录中准备临时 SQLite、保存目录设置、发布数据库，再开放工作台 API 并唤醒投递循环。普通启动直接打开已有数据库。引导配置记录下次启动要使用的位置。

**全局通知。** `web/src/store/notifications.ts` 统一管理通知。业务模块用 `pushNotice` 发布带全局唯一 ID 的条目，普通提示沿用 `toast()`。
用 `syncScopedNotices(source, items)` 替换本来源的快照，保留其他来源的通知。带操作或常驻的条目进入顶部胶囊。
`subscribeNotices` 订阅变化。`dismissNotice` 移除当前条目，`muteNotice` 在浏览器记住忽略的 ID，均不修改业务状态。

**知识建档。** `kb_create_record` 和 CLI `kb-create-record` 共用宿主建档入口。在项目互斥和窗口复验内生成本机时间文件名。新文档用 26 位 ULID，同一宿主毫秒内递增。UTC 时间写入 `created`、`updated`，更新保留编号和创建时间。可选 `task_id`、`reply_to` 只记录关联，不参与授权。成员任务记录默认按创建时间、编号倒序分页，界面保留成员分组。旧索引首次写入补列，下次同步从 Markdown 重建排序值。旧记录缺创建时间时依次使用更新时间和文件修改时间，读取不会改写原件。

**知识库索引。** Markdown 是原始数据，`knowledge.db` 可从文档重建。在 macOS 上，工作台完成数据库文件的路径校验后释放验证句柄，再由 SQLite 管理索引文件锁。索引所在的工作台数据目录在操作期间继续保有目录句柄。

**任务按需提示。** `TaskGuidance` 在领取事务提交后识别正文开头的任务标签，按固定映射提供内置技能入口。平台、CLI 和 MCP 复用 `DeliveryInbox`，原生终端对明确任务沿用短编号通知。`guidance_shown` 按原收件 ID 记录，批量合并同类入口，总提示最多 200 字并受原合并字节上限约束。排查、修复和修改只读当前已建的 FTS5 索引，每次领取最多查一次，最多返回三条标题、相对路径和状态。跨组批次、专用审阅窗和无资格目录无知识预览，索引不可用时继续投递。常规 `kb_search` 负责同步外部修改，`kb_write` 复用版本检查与角色权限。

**消息和状态更新。** MCP 提交 SQLite 事务后通过本机回环通知工作台。宿主用容量为 1 的 Channel 合并唤醒信号，读取各窗口最早的待投递消息。终端静默期到点时再检查能否写入。宿主启动时和每隔 5 秒也会核对 SQLite，以处理断线遗漏和旧版 MCP 的写入。每个浏览器页面共用一条 `/api/events` SSE 连接，按变更范围刷新。各窗格的输入、输出和尺寸继续走各自的 WebSocket。

**工作台快照。** `WorkbenchSnapshotQuery` 组装 `/api/state`，运行态由宿主投影。窗口、收件和手动合并预判使用一个只读事务。按 rowid 将未确认收件分到各窗，批查队首、续传限制、原生兼容及协作来源。顺序和容量仍由 `PendingBatch` 与 `InboxDelivery.Pack` 判断。真正认领时重新检查权限和队列。

**按范围同步。** 旧客户端仍接收 `state`，新客户端加 `scoped=1`，锁屏与页面替换信号不变。每个订阅只合并一份未读变更。`epoch` 标识宿主进程，`from` 和 `revision` 标出已覆盖的修订范围。终端活动只刷快照，`chat` 只刷匹配话题，`both` 同时更新快照及匹配群聊。跨组或范围不明时话题为空。SQLite 的 `chat_revision` 每个话题只留最新序号，随消息、回执和审批事务更新。宿主通过 `data_version` 核对其他连接的提交。该序号与 SSE 帧号分离。

普通授权卡的确认、拒绝或选择在一次事务内完成认领、结案和回执入箱。业务层和确认路由只唤醒监听器，由数据库变更跟踪统一通知页面。命令执行等慢操作分两次提交，页面可先显示处理中，再显示结果。读取途中收到新修订仍需补读。

首帧、重连、宿主换代或修订缺口触发完整快照和当前群聊同步。切回前台通过 `GET /api/events/revision` 核对，发现落后时重新订阅。旧服务端的 `state` 仍触发完整同步。隔离验证见 `tests/benchmark_state.py`、`tests/check_state_sync.py`、`tests/check_confirmations.py` 和 `tests/check_portal_initial_sync.cjs`。

**Portal 通道协商。** 浏览器收集最多 2 秒，宿主的 Portal 组件收集最多 5 秒，收齐提前发，有部分候选仍应答，无候选返回 no_candidates。浏览器等应答 8 秒、等数据通道 10 秒，宿主总限 20 秒、浏览器总限 22 秒。联邦收集仍为 12 秒。按选中的 ICE 候选对标识实际路径，每轮仅切换一次，未选中的进程释放。诊断按 8 位随机号关联，统计 offer 与 answer 的候选行，仅记录枚举、计数、mDNS 标志及耗时，不记录 SDP、地址、凭据和子进程原始输出。

**Portal 远程前端。** 配对前检查 HTTPS、Service Worker、WebCrypto、流式传输、WSS 和本地存储。Worker 按标签页绑定门禁，通过加密隧道向对应工作台请求 /portal/app 的首页、静态资源和业务数据。信令只内嵌门禁资源，不提供工作台前端。直接访问信令的 /portal/app 返回 401。浏览器不支持或无法注册 Worker 时提示使用系统浏览器。换设备销毁旧帧，同设备重连仅恢复订阅和读取，不重放写操作。

**远程首屏。** Portal 在当前小组快照和最近消息都同步后撤下连接遮罩。读取消息时已收到更新通知，先补读最新消息。重连复用原页面和草稿，在新连接上重新订阅状态并同步首屏。

**聊天模式与清理。** 聊天模式只切换浏览器布局，后台终端沿用原会话和收件流程。`StorageCleanupEndpoints` 将消息清理和缓存回收分成独立入口。消息清理只删除 SQLite 中的历史记录并保留在途投递。`WorkbenchStore.Cache` 在写事务内核对 `inbox` 和 `chat_post` 引用，保护尚未入库的上传，并通过目录句柄回收当前交接目录中的托管 Markdown 和数据目录内的群聊上传缓存。具有工作台控制权限的当前页面可操作缓存，归档、知识库、会话和项目产物保留。

**活跃窗口状态对账。** `WindowActivityReconciler` 复用宿主的唤醒与 5 秒心跳。终端状态、插件调用或任务上报有变化时登记对应窗口，后续只核对活跃窗口。平台协议仍在执行或宿主插件调用在途时，快照把误报空闲纠为工作中。终端已空闲且在等下游回信时，工位立即恢复待命。仅有后台任务标记时，连续静默两分钟后恢复待命。任务状态、消息回执和投递就绪仍按原有规则处理。

**跨端活动状态。** 已授权的协作名单和单 Agent 状态流携带来源工作台计算的活动状态。群聊与工位共用该状态。旧版对端只提供在线状态时显示在线，断联时清除工作动画。

**空闲自动休眠。** `IdleSleepMonitor` 在现有心跳中按终端代次和单调时钟累计连续空闲时间。工作台复用活动对账与终端草稿保护，在生命周期锁、插件启动锁和终端输入/投递锁内重新核对。存储事务按窗口授权和待处理记录更新在线状态，保留会话绑定及收件唤醒标记。宿主沿用主动关闭路径释放进程。定时任务通过持久化的休眠标记识别可自动唤醒的窗口，再由现有收件流程启动原会话。

**异常停工与审批提醒。** `AgentInterruptMonitor` 以明确的轮次错误和非预期进程退出触发群聊系统告警及按需离线邮件。终端转待命只更新显示。审批持续 25 秒时独立检查离线提醒。失败续办默认关闭，仅对当前代次且关联原消息的协议失败开放一次续办。预约、入队和领取时复核设置、原任务与窗口，平台终端提交前再次检查续办是否有效。关闭设置、重启或人工接管会撤销未执行的续办。人工停止在发送中断前登记，迟到错误按所属轮次处理。

**转发。** `ChatForwarding` 按话题和原消息编号解析正文及附件，经已有用户群聊发送流程检查收件范围、保存新消息及生成回执。

## 验证入口

- `tests/check_workbench.py` 覆盖首次建库、旧库迁移、窗口授权、消息重发、原生投递、进程释放和额度。
- `tests/check_recovery.py` 检查 CLI 协作丢失确认时的恢复。
- `tests/check_topics.py` 与 `--create` 分别验证工作台交互与建窗流程。在 Windows 安装 Python、Node.js、Playwright 和 Chromium 后运行。可用 `CHROME_PATH` 指定浏览器。
- `tests/check_session_history.py` 使用已安装的 CLI 和临时会话。
- `tests/check_signaling_tls.ps1` 检查信令证书续期和指纹校验。`tests/check_signaling_settings.py` 检查加密配置、邀请签发和可选的 Chromium 界面验证。`tests/check_webrtc_federation.py` 使用两套独立工作台验证 WebRTC 收发和跨端附件授权。

## 群聊驱动的申请与审批

### 定时任务

`ScheduledTask` 定义触发规则与时区计算，`WorkbenchStore.Schedules` 管理生命周期、上次派单与 SQLite 事务。独立的 `TaskSchedulerService` 扫描到期项，使用实际终端在线状态。对外通过 `ScheduleEndpoints` 管理，由 `schedule_create` 确认卡与 `list_schedules` 提供 Agent 入口。

确认卡状态和任务创建在同一个事务中提交。派单复用群聊本机收件、消息关联与唤醒标记，在同一事务推进触发时间和派单次数。到期项离线或上一轮未结案时记录跳过原因，重启后只处理当前到期项，不回放每一次错过的触发。归档在小组事务内暂停启用项。

### 轻量插件管理

`PluginService` 统一处理设置页和插件确认卡。群聊安装用 SQLite 保存用户看到的 ZIP 快照和摘要，确认事务内复验并提交插件、Skill 和卡片状态。授权在同一事务更新项目绑定和目标窗口权限。信任边界以当前活跃页面、原申请话题、窗口和插件版本为准。启停进程及同步磁盘 Skill 在提交后沿用现有插件服务入口。

定时任务和插件确认使用同一活跃页面校验。结构化确认回执写入申请窗口收件箱。群聊通过原卡片显示结果。

`PluginArchive` 限制 ZIP 字节、条目和可移植路径，解析清单并用既有规则检查 Skill。预览用页面与设备身份绑定暂存字节和旧记录版本。安装从同一个预览提交，SQLite 将插件记录、期望 Skill 与 MCP 配置代次放入同一事务。安装内容位于 `plugins/installed/<id>/` 内的独立包目录，升级提交后清理旧包，数据保留在 `plugins/data/<id>/`。导出复核原 ZIP 的 SHA-256。

`PluginService` 管理项目绑定和页面授权。`PluginToolGateway` 依窗口身份计算 `PluginProjection`，调用 `Protocols/StdioMcpClient`，通过 `SecretMcpLaunches` 注入密钥和清理进程。高风险调用复用群聊确认卡和一次性领取，执行快照只留在本次宿主内存。重启后原卡需重新发起。项目绑定变化只回收受影响项目的调用，升级或卸载回收该插件的全部调用。全局启用是项目默认值，项目可单独停用。插件 Skill 仍通过 `ManagedSkill` 发布到适用的已登记项目。

### 变量配置与受信 MCP

`managed_secrets.plain` 默认 0。既有文本密钥和群聊创建的文本密钥保持加密密钥类型。明文变量也加密落库，区别在于活跃全控页的 `GET /api/secrets` 用独立 `plainValues` 按 ID 返回明文变量值。元数据、卡片回执和 Agent 接口都不带值。

仅本机或已解锁全控远程页面能用 `POST /api/secrets/{id}/reveal` 临时查看加密文本。宿主核对活跃 `X-FF-View` 和设备，校验 `code`，再复核页面、类型及传入的 `revision`。复用 `PrivacyLock` 的锁屏码和限频。未设置时拒绝，连续 5 次错误后等待 30 秒。响应禁止缓存。弹窗在关闭、切页或 30 秒后清空，丢弃迟到的响应。MCP 和 CLI 不提供此操作。

`Domain/ManagedSecret.cs` 定义带类型的密钥元数据。`WorkbenchStore.Secrets.cs` 以可空列保存文件名、类型和字节数，旧文本记录直接兼容。`Application/SecretVault.cs` 使用分离的 Data Protection purpose。文件上传通过限长 multipart 请求流读入内存，应用在加密后擦除自己的明文缓冲，框架表单磁盘缓冲不参与。页面读写均校验当前页面和设备。Agent 按窗口权限查询元数据或发起卡片，卡片保存将申请者校验、密文和元数据回执放在同一事务。

`SecretMcpLaunches` 将含密钥引用的托管 stdio MCP 投影为工作台启动入口，票据绑定窗口代次和已保存的 MCP 配置。宿主在启动前复查权限及有效同名条目的类型。文本值或文件路径只注入工具环境。`SecretFileLease` 为进程创建私有目录和文件，Windows ACL 禁用继承并仅授权当前 SID，Unix 使用 0700/0600。退出、撤权或绑定变化回收进程租约，启动时在数据锁保护下清扫残留。工具回包脱敏租约路径。DPAPI 保护静态密文，同一 OS 用户下运行的受信工具属于同一个信任边界。

- 新增或分享入口放在对应的项目、小组或 Agent 上。需要另一方决定的操作，在所属小组的群聊写入一条持久的申请消息，展示申请人、目标、用途和可执行操作。Agent 发起的申请沿用同一方式，由具备权限的人从群聊处理。
- 审批沿用原权限和状态校验。需要设置限制时从申请消息打开表单，确认后生效。能以既定规则确认的流程可直接在消息上处理。
- 申请通过唯一编号与业务记录关联。审批结果更新原消息，并在申请方群聊记录结果。通知与状态变更一起保存，刷新页面、重复轮询和断线重连都复用同一记录。

### 开放与接入

本机小组关联不走联邦网络。外部成员沿用小组协议，旧单 Agent 和双向小组连接保留。新接入省略 selection 时使用 client 模式。它允许发起任务，只接受同一连接内与已发消息的收发双方对应的回信。对端不能借回信要求另行派单。接入方明确选择 open 才转换为主动开放，普通配置和恢复连接不会提升权限。

分享模板用稳定编号关联 fed_group_share 的子凭据摘要，保留用途、连接方式、参与范围和策略。RTC 邀请领取期限和协作截止时间分开。重新签发先确认组长、成员和权限，成功后在同一事务替换旧子邀请。并发停用或重发时核对原摘要，不覆盖别人的操作。停用邀请不会轮换父凭据或拆除已批准的连接。旧邀请未记录的用途和方式不推断。

### 群聊选择题

仅带 `choices` 的待确认 `approval` 支持自定义回复和关闭。自定义回复复用群聊发送接口，传 `answerChoice: true` 和完整 `replyTo`，仅投递给同话题的原提问人。宿主核对活跃全控页面，在发帖事务内认领问题、结案并投递一条带引用的用户消息。投递失败时整笔回滚。关闭复用决定接口的 `decision: "close"`，只发送一次关闭回执。两条路径与选择选项共用条件认领，只有一种决定能成功。为兼容旧客户端，状态沿用 `rejected`，用 `result.resolution` 区分 `replied` 和 `closed`，均不产生授权或 `choiceId`。

### 群聊批量确认

前端只合并已加载、可决定的 pending 卡。ConfirmationBatch 按话题、项目、发起窗口、类型和风险分组。插件调用由宿主下发 `operation.batchKey`，隔离包、服务、授权版本、配置、风险和长期授权资格。不同操作按工具名拆分。缺少分组键或要求独立确认时单卡处理。项目文件入口使用宿主校验的 `projectFile`，前端无需解析中文字段或推断文件类型。密钥与选择题不合并。

群聊与右侧复核抽屉共享同一份选择。按话题在当前标签页的 sessionStorage 仅记录确认 ID 与勾选状态，卡片结束后移除。首项办结、刷新或重新排序不改变余项选择。提交时固定 ID 顺序，复用单卡 decide 接口和逐项回执。宿主逐次校验页面权限、pending 状态和工具快照。失败即停，不对多项承诺原子回滚。插件网关每窗口最多 16 项，工作台合计 32 项。重复请求沿用原卡。

### 插件多套配置

`PluginProfileSchema` 校验插件清单中可选的 `profiles`。每个插件只绑定一个 stdio 服务。项目通过 `managed_plugins.bindings` 保存 `PluginBinding.profiles`，每套包含别名、字段值和授权窗口。密钥字段仅存 ID。导出 ZIP 不含配置。升级只沿用符合声明的通用配置。旧版数据库专用连接不迁移，升级后由用户重新配置并授权。

`PluginToolGateway` 先核对项目、窗口和插件权限。`PluginProfiles.List` 只返回该窗口获权的别名、可用性和公开枚举，不启动进程。工具发现不注入任何一套配置。实际调用在申请和启动时都验证别名、窗口授权交集、字段类型、密钥 ID 与版本。密钥被删除或被同名项目项遮蔽时，仅该项不可用。保存其他配置时允许原样保留失效项，禁止扩大其授权。

`PluginProfiles.Select` 只构造所选配置的环境，密钥仍交给 `SecretMcpLaunches` 在进程启动时解析。`FF_PROFILE_SCOPE` 绑定项目、窗口、授权代次、插件、配置与密钥版本，插件据此限制预览票据。改绑或撤权后旧卡与旧票据失效。操作授权按配置隔离。示例见 [插件手册](plugins.md#多套配置)。

### 插件工具长期授权

PluginToolGateway 统一处理群聊和终端调用。POST /api/plugins/{id}/operations/discover 仅由活跃全控页发起，复用授权窗口运行 tools/list。配置别名列表属于宿主元数据，不启动工具。PUT /api/plugins/{id}/operations 只接受十分钟内的一次性清单，事务中复核项目、配置、可用窗口和版本。新规则按窗口写入 plugin_operations，旧 plugin_tool_grants 仍按原窗口查询。plugin_operation_switch 只决定该项目此插件是否应用授权，默认启用但无匹配项仍询问。卡片 remember 仅在该窗口调用成功后保存。工具执行前重查授权、包文件、身份、绑定、变量版本与目标。风险提示与引擎审批不参与是否询问的判断。

ToolProgress 供群聊与平台终端复用。列表独立滚动，显示五行，用户上翻时保留位置。群聊只对可见轮次展示动态，失败定位使用已脱敏详情，待确认定位到本话题已加载卡片。

### 用户群聊补投与撤回

追加消息的 replyTo 使用当前小组可见的完整原消息 ID。POST /api/topics/{id}/chat/{postId}/dispatch 仅对自己在本组发出的无收件人普通消息生效。事务内检查原帖、写入补投请求号并复用正常投递。相同请求重试返回原帖 ID，不同请求竞争返回 409。没有新帖子，不改变原发送时间。

全员撤回后的重新编辑仍发送新帖。reuseFrom 和 attachmentKeys 只能引用本人已全撤原帖中的有效附件，服务端重新打开并复制，不延长临时文件期限。补投和附件复用均要求活跃的全控页面。没有收件人的旧请求仍可单独发群聊。

在活跃全控页面带 `X-FF-View` 调用 `POST /api/topics/{topicId}/chat/{postId}/cancel`。只接受原话题中由工作台用户发出的普通消息。按帖子和投递 ID 定位，兼容同机关联小组。

`WorkbenchStore.ChatCancellation` 在一个立即写事务内更新本机未认领的 pending 和跨端小组未取包的出站 pending（checked=0），移除已撤回的待发附件引用，复用群聊回执查询。跨端取包也必须成功更新仍为 pending 的行，已取包允许重试发送。不得按显示标签判断是否可撤。响应含本次撤回数、跳过原因和最新回执。部分成功及全撤后重试返回 200，没有可撤收件人返回 409。

### 群聊回执与平台终端

live 表示内存可读，running 表示仍在执行。活跃页面通过 X-FF-View 读取运行中回执的 latestLine 和 latestKind。工具只显示分类，不带参数或输出。文字先脱敏再取末行，最多 120 字符。终端结束、失效或混入私聊、其他话题后不提供动态。startedAtUtc、completedAtUtc 取自内存轮次，前端自行计时。

- 平台终端确认收件后，按完整回执 ID 关联窗口、终端代次与轮次。合批和追加共享一轮。历史回放不绑定，混入私聊、跨话题或归属不明时隐藏详情。
- 只有本机与全控 Portal 的群聊 HTTP 页面按页批查回执摘要。查看详情时另发 `GET /api/topics/{topicId}/chat/{postId}/receipts/{receiptId}/trace`，带当前活跃页面的 `X-FF-View`。联邦、转发、邮件和 Agent 历史不附加轨迹。
- `ChatTraceService` 仅在绑定变更与轮次结束时写库并通知话题。在线同代次的内存记录可展示脱敏过程和工具步骤。持久化仅保留耗时、分类统计、失败数和最多 64 KiB 的脱敏终稿。清理聊天记录时，最后一条回执引用消失才回收快照。

## 工作台本地更新

LocalUpdateEndpoints 只接受本机活跃页面，按页面绑定一次性预览，五分钟失效。OfflineArchive 从 ZIP 注释或 gzip 扩展字段还原原包，使用安装目录受信公钥校验 ff-offline-v1 清单，匹配产品、架构、版本与 SHA-256。预览持有排他临时文件，用户确认后交 ManagedUpdates 复核摘要并走既有安装、重启和 UpdateSupervisor 回滚流程。在线清单另签整包，两种签名不能混用。更新后的首页禁用缓存，避免引用旧脚本。

### DSH 平台终端用量

DeepSeekEngine 仅在工作台会话的 ACP 补丁中挂载内置 Cordis 插件 usage.mjs。它只观察当前会话。sessionProjections 的 tokenUsage 提供累计值，session/event 提供结算序号与缓存字段是否存在。requestContext() 提供跨步骤及恢复后的有效模型。首轮之前的历史仅参与会话累计，不回填今日。统计不发送模型请求，不干预压缩和投递。

工作台数据目录的 dsh-usage.sqlite 只记录用量元数据。按会话及序号去重，轮次、步骤与重试代次相同的修正覆盖旧值。Infrastructure 的 DshLedger 只读同一事务快照。Application 的 DshUsage 以窗口绑定会话为准汇总。GET /api/windows/{id}/dsh-usage 复用全控页面校验，不进入 /api/state 或联邦同步。状态栏与弹窗共用一个请求，后台暂停。费用按 2026 年 12 月的公开价估算，范围见使用指南。

DSH 的 PrepareTerminal 给 dsh-pane 传入窗口 ID，--patch 将其交给 usage.mjs。全控页通过 PUT /api/windows/{id}/dsh-controls 保存模式和步数。DshControls 原子替换 dsh-controls/<窗口编号>.json。无配置时使用标准模式。economy.mjs 用公开 systemPrompt.section 在组装时读取窗口设置，标准返回空文本，开启后加入短规则和固定阈值。状态栏按本轮已结算步骤提醒，无硬中断，不改变压缩、审批或投递。通用执行与停止条件只写在按需读取的 ff-agent-collab 手册。

contextBreakdown 投影只留最新的三项估算。tool/call 和 tool/result 按会话与事件序号去重，仅记录轮次、时间和内容序列化字节数。不记录参数、回包或提示正文。GET dsh-usage 单独返回本轮工具数、已结算步骤与当前估算。引擎目录使用仅回环 /api/agent/engine-catalog，复核窗口授权与专用审阅限制。
