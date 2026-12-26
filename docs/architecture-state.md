# 页面状态、知识与远程同步

[架构与模块索引](architecture.md)

**全局通知。** `web/src/store/notifications.ts` 统一管理通知。业务模块用 `pushNotice` 发布带全局唯一 ID 的条目，普通提示沿用 `toast()`。
用 `syncScopedNotices(source, items)` 替换本来源的快照，保留其他来源的通知。带操作或常驻的条目进入顶部胶囊。
`subscribeNotices` 订阅变化。`dismissNotice` 移除当前条目，`muteNotice` 在浏览器记住忽略的 ID，均不修改业务状态。
通知展开共用主题浮层，历史审批默认折叠。手机只给收起胶囊和语音预留位置，展开高度不参与群聊布局。首次外部点按只收起通知。

**知识建档。** `kb_create_record` 和 CLI `kb-create-record` 共用宿主建档入口。在项目互斥和窗口复验内生成本机时间文件名。新文档用 26 位 ULID，同一宿主毫秒内递增。UTC 时间写入 `created`、`updated`，更新保留编号和创建时间。可选 `task_id`、`reply_to` 只记录关联，不参与授权。成员任务记录默认按创建时间、编号倒序分页，界面保留成员分组。旧索引首次写入补列，下次同步从 Markdown 重建排序值。旧记录缺创建时间时依次使用更新时间和文件修改时间，读取不会改写原件。

**分类与归档。** `KnowledgeRecord` 按受限类别和模块短名生成相对文件名。普通记录在时间戳后追加可选分类与模块，项目常青记录按类别分目录，`chains` 优先用模块名，`decisions` 带年月。项目写入仍需当前组长，沿用 `ProjectScope.Identify` 和原版本校验。`KnowledgeIndex.Search` 在分页前过滤归档，`GET /api/knowledge/search` 和 `kb_search` 可显式查历史。首次同步重读旧缓存的状态，自动提示仅读索引并对照源文档元数据。默认检索排除完整目录段 `archive`、`archives`、`archived`、`归档`，以及项目旧稿目录 `project/history/`（忽略大小写）和标记 `status: archived` 或 `archived: true` 的文档，`archive-notes` 和 `history-notes` 仍可查。查历史传 `includeArchived=true`，仅包含原有权限内的结果。领单提示与 DSH 自动召回始终排除归档。

**知识库索引。** Markdown 是原始数据，`knowledge.db` 可从文档重建。在 macOS 上，工作台完成数据库文件的路径校验后释放验证句柄，再由 SQLite 管理索引文件锁。索引所在的工作台数据目录在操作期间继续保有目录句柄。

**任务按需提示。** `TaskGuidance` 在领取事务提交后识别正文开头的任务标签，按固定映射提供内置技能入口。平台、CLI 和 MCP 复用 `DeliveryInbox`，原生终端对明确任务沿用短编号通知。`guidance_shown` 按原收件 ID 记录，批量合并同类入口，总提示最多 200 字并受原合并字节上限约束。排查、修复和修改只读当前已建的 FTS5 索引，每次领取最多查一次，最多返回三条标题、相对路径和状态。跨组批次、专用审阅窗和无资格目录无知识预览，索引不可用时继续投递。常规 `kb_search` 负责同步外部修改，`kb_write` 复用版本检查与角色权限。

**消息和状态更新。** MCP 提交 SQLite 事务后通过本机回环通知工作台。宿主用容量为 1 的 Channel 合并唤醒信号，读取各窗口最早的待投递消息。终端静默期到点时再检查能否写入。宿主启动时和每隔 5 秒也会核对 SQLite，以处理断线遗漏和旧版 MCP 的写入。每个浏览器页面共用一条 `/api/events` SSE 连接，按变更范围刷新。各窗格的输入、输出和尺寸继续走各自的 WebSocket。

**工作台快照。** `WorkbenchSnapshotQuery` 组装 `/api/state`，运行态由宿主投影。窗口、收件和手动合并预判使用一个只读事务。按 rowid 将未确认收件分到各窗，批查队首、续传限制、原生兼容及协作来源。顺序和容量仍由 `PendingBatch` 与 `InboxDelivery.Pack` 判断。真正认领时重新检查权限和队列。

**按范围同步。** 旧客户端仍接收 `state`，新客户端加 `scoped=1`，锁屏与页面替换信号不变。每个订阅只合并一份未读变更。`epoch` 标识宿主进程，`from` 和 `revision` 标出已覆盖的修订范围。终端活动只刷快照，`chat` 只刷匹配话题，`both` 同时更新快照及匹配群聊。跨组或范围不明时话题为空。SQLite 的 `chat_revision` 每个话题只留最新序号，随消息、回执和审批事务更新。宿主通过 `data_version` 核对其他连接的提交。该序号与 SSE 帧号分离。

普通授权卡的确认、拒绝或选择在一次事务内完成认领、结案和回执入箱。业务层和确认路由只唤醒监听器，由数据库变更跟踪统一通知页面。命令执行等慢操作分两次提交，页面可先显示处理中，再显示结果。读取途中收到新修订仍需补读。

首帧、重连、宿主换代或修订缺口触发完整快照和当前群聊同步。切回前台通过 `GET /api/events/revision` 核对，发现落后时重新订阅。旧服务端的 `state` 仍触发完整同步。隔离验证见 `tests/benchmark_state.py`、`tests/check_state_sync.py`、`tests/check_confirmations.py` 和 `tests/check_portal_initial_sync.cjs`。

**Portal 通道协商。** 浏览器收集最多 2 秒，宿主的 Portal 组件收集最多 5 秒，收齐提前发，有部分候选仍应答，无候选返回 no_candidates。浏览器等应答 8 秒、等数据通道 10 秒，宿主总限 20 秒、浏览器总限 22 秒。联邦收集仍为 12 秒。按选中的 ICE 候选对标识实际路径，每轮仅切换一次，未选中的进程释放。诊断按 8 位随机号关联，统计 offer 与 answer 的候选行，仅记录枚举、计数、mDNS 标志及耗时，不记录 SDP、地址、凭据和子进程原始输出。

**Portal 远程前端。** 配对前检查 HTTPS、Service Worker、WebCrypto、流式传输、WSS 和本地存储。Worker 按标签页绑定门禁，通过加密隧道向对应工作台请求 /portal/app 的首页、静态资源和业务数据。信令只内嵌门禁资源，不提供工作台前端。直接访问信令的 /portal/app 返回 401。浏览器不支持或无法注册 Worker 时提示使用系统浏览器。换设备销毁旧帧，同设备重连仅恢复订阅和读取，不重放写操作；已有快照时保持页面可见并在后台静默校验刷新（先显缓存、退避重试）。安全只读 JSON 接口由 `ApiEtagMiddleware` 统一生成弱 `ETag`（保持 `Cache-Control: private, no-store`）并支持 `304 Not Modified`，前端仅在标签页内存中按路径暂存（锁屏/退役清空）。
门禁从本轮 Tunnel 的 GET 回包读取进度，不用可复用的 tab 归并字节。初载仅对已知 staticBytes 的当前文件报百分比。状态和群聊同步只报阶段，复用页面时只用相应成功响应的有效字节续期。加载期间仅在可切换时显示一个线路入口。按本轮数据通道的实际状态选择相反方向，沿用浏览器互斥锁，重新握手并隔离旧回调。30 秒无进展或 180 秒总上限沿用超时回落。页面以本轮快照、群聊和尾随刷新完成后的 data-starting 撤除为准。

**远程首屏。** Portal 在当前小组快照和最近消息都同步后撤下连接遮罩。读取消息时已收到更新通知，先补读最新消息。重连复用原页面和草稿，在新连接上重新订阅状态并同步首屏。

**聊天模式与清理。** 聊天模式只切换浏览器布局，后台终端沿用原会话和收件流程。`StorageCleanupEndpoints` 将消息清理和缓存回收分成独立入口。消息清理只删除 SQLite 中的历史记录并保留在途投递。`WorkbenchStore.Cache` 在写事务内核对 `inbox` 和 `chat_post` 引用，保护尚未入库的上传，并通过目录句柄回收当前交接目录中的托管 Markdown 和数据目录内的群聊上传缓存。具有工作台控制权限的当前页面可操作缓存，归档、知识库、会话和项目产物保留。

## 按组清理项目临时缓存

Agent 命令 `create_topic_cache` 和 `release_topic_cache` 仅创建和释放本窗口的独占临时文件。SQLite 的 `topic_scratch` 绑定项目、小组、窗口、文件身份与释放时的长度、修改和变更时间。只从登记项构造 `output/.ff-cache/<topicId>/<cacheId>.tmp`，不扫目录、不接收路径、不复用全局清理。
全控活跃页 POST `/api/topics/{topic}/output-cache/preview` 传 days（30/15/7/0），按单文件 UTC 最后修改时间严格早于截止点筛选。确认后 POST 同前缀 `/clean` 传 days 和一次性 token，绑定组、项目、设备和页面，有效五分钟。写事务内重新检查清单及跨组消息、附件、待办引用，变化拒绝。逐层拒绝链接，逐文件独占核验，失败项保留登记。Linux 文件锁为协作锁，调用方必须先停止所有读写再释放。

项目级输出清理由 OutputCleanupService 绑定已登记项目、全控设备活动页、天数和十分钟单次令牌。POST /api/projects/output-cleanup/preview 传 project、days，/clean 另传 token、paths，历史原件必须另传 confirmAttachments=true。OutputDirectoryScanner 按单文件和发布根独立限额枚举。OutputReleases 将本地各产品/平台版本按数值保留最近两个，然后才筛时间。只认同项目受管发布成功回执中的精确资产与 SHA-256，扫描不全或回执截断则保护。WorkbenchStore.OutputReferences 解析结构化附件，仅在途文本参与保护。删除前重新扫描 Git、身份、时间、版本及引用，写事务内复核引用，复用 TopicCacheFile 按句柄核验单链接文件，无递归删除。Linux 占用检查沿用协作锁。
文件抽屉共用 PreviewTitleBar。PreviewLink 只分派同源项目文件和当前群附件到现有读取接口。复核列表预览期间保持挂载。projectReference 按当前项目和小组绑定 ChatComposer，草稿引用只含相对路径，显式发送才合入正文，不经过附件上传或终端输入。
