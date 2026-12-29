# 插件开发、管理与平台工作流设计指南

本指南面向平台使用者、插件开发者与平台内所有 Agent：帮助 Agent 在与用户共同设计业务、运维或自动化流程时，准确推荐平台已具备的**群聊交互卡片、密钥盲用、定时任务与轻量插件**能力，并提供可直接落地的插件开发与管理规范。

---

## 一、平台现有交互与流程底座（给用户设计流程时的速查表）

平台遵循统一交互原则：**「用户提需求 → Agent 发起结构化群聊卡片 → 用户一键确认生效」**；固定设置页仅用于存量查看、开关启停、手动撤权与删除。

### 1.1 已支持的群聊交互卡片（`request_user_confirmation`）

所有卡片均支持本机桌面与已绑定手机远程页面确认（`local_command` / `release_sign` 仅限本机），并在用户离线时按规则配合 `notify_user_email` 提醒：

| 卡片 `kind` | 适用场景 | 核心能力与交互形态 |
| --- | --- | --- |
| `approval` | 方案拍板、高危操作审批、多选决策 | 支持 `choices`（2–6 个自定义选项）或默认确认/拒绝，支持 `fields` 结构化详情 |
| `secret_create` | 录入 API Token、密码、证书/私钥文件 | 支持 `secretKind: "text"`（密码输入框）与 `"file"`（≤ 2 MiB 文件上传）；加密入库，群聊/回执/日志**零明文、零原文件** |
| `schedule_create` | 定时巡检、延后提醒、周期汇报 | 支持 `once`（倒计时/绝对时间）、`interval`（≥ 60 秒 + 生效时间区间 `activeWindow`，支持跨午夜 + `maxRuns`）、`cron`（5 位标准表达式）；到点直接在群聊发可见消息并自动唤醒目标 Agent |
| `plugin_install` | 对话内安装或覆盖升级 `.zip` 插件 | 展示版本、SHA-256、Skills、**声明的 MCP 命令与完整参数**、所需密钥/环境；锁定原包字节防止确认后被篡改 |
| `plugin_grant` | 对话内启用插件并授权给指定 Agent | 在当前项目启用插件并授权同组可写窗口；若插件 MCP 依赖密钥，**同一张卡一步合并授予该窗口的密钥盲用权**；回执直接列出 `missingSecrets`/`missingEnv` 便于衔接 `secret_create` |
| `plugin_call` | 确认本次插件工具执行 | 由工具网关生成。卡片展示目标、参数和到期时间。批准后执行一次，断线后按实际结果核对 |
| `plugin_uninstall` | 对话内卸载插件 | 停止运行中 MCP 进程并移除安装文件与已发布 Skill；明示保留或删除 `plugins/data/<id>/` |
| `local_command` | 执行需人工把关的本机命令 | 展示工作目录、命令与风险说明，执行结果自动脱敏（仅本机确认） |
| `release_sign` | 本机 CNG 私钥签署发布更新清单 | 校验载荷 SHA-256 后调用本机受保护密钥签署（仅本机确认） |

### 1.2 Skill、MCP、插件与卡片怎么搭配？

| 需求类型 | 推荐组合 | 原因 |
| --- | --- | --- |
| 纯规范/流程说明书（无外部工具、无密钥） | 单独建 **Skill** | 轻量直接，按项目/用户目录挂载 |
| 单一通用外部工具服务 | 单独配 **托管 MCP** + 密钥库 `${secret:*}` | 跨全引擎复用 |
| 某业务/运维的完整能力包（SOP + 专用工具 + 凭据声明，需发给同事或跨项目复用） | 打包成 **插件（`.zip`）** | 一键预览安装、零密钥导出、按项目启用、按 Agent 窗口授权 |
| 一次性收集参数、录入密钥、审批确认、创建定时任务 | **群聊确认卡片** | 不跳页面、手机友好、确认后 Agent 立刻续办 |
| 长期存量查看、批量停用、改绑密钥、删旧项 | **固定管理界面**（设置 / 群聊头部「定时任务」） | 不被群消息刷走，随时可控 |

---

## 二、插件开发指南

### 2.1 标准 `.zip` 插件包结构

推荐零外部 npm 依赖的纯 Node.js（或自带可执行脚本）stdio MCP + 中文 Skill SOP。参考本仓库两个官方样板：`plugins/workbench-release/`、`plugins/signaling-updater/` 及打包脚本 `scripts/package_ops_plugins.py`。

```text
my-plugin.zip
├── ff-plugin.json                # 必需，位于根目录（≤ 256 KiB）
├── skills/
│   └── my-skill/
│       └── SKILL.md              # 可选，标准 frontmatter Markdown
└── mcp/
    └── server.mjs                # 可选，stdio JSON-RPC 2.0 MCP 服务
```

### 2.2 清单规范（`ff-plugin.json`）

```json
{
  "id": "ff-example-tool",
  "name": "示例业务工具",
  "version": "1.0.0",
  "description": "一句话说明插件用途",
  "requiredSecrets": [
    {
      "name": "API_TOKEN",
      "kind": "text",
      "description": "引导用户如何获取该令牌（可附官方创建页直达链接与步骤）"
    },
    {
      "name": "CLIENT_CERT",
      "kind": "file",
      "description": "PEM/PFX 证书文件说明"
    }
  ],
  "requiredEnv": [
    {
      "name": "TARGET_ENDPOINT",
      "description": "非敏感环境配置说明",
      "defaultValue": ""
    }
  ],
  "skills": [
    { "path": "skills/my-skill/SKILL.md" }
  ],
  "mcps": [
    {
      "name": "example-mcp",
      "transport": "stdio",
      "command": "node",
      "args": ["${pluginDir}/mcp/server.mjs"],
      "env": {
        "API_TOKEN": "${secret:API_TOKEN}",
        "CERT_PATH": "${secretFile:CLIENT_CERT}",
        "TARGET_ENDPOINT": "${env:TARGET_ENDPOINT}",
        "DATA_DIR": "${pluginDataDir}"
      }
    }
  ]
}
```

### 2.3 运行时占位符契约

在 `requiredEnv` 中给环境项加 `"optional": true`，该项留空时仍可启用插件。未配置且无默认值时，`${env:NAME}` 展开为空值。省略 `optional` 的环境项继续按必填处理。

宿主在投影和启动插件 stdio MCP 时自动解析以下占位符，插件代码**严禁硬编码绝对路径或真实密钥**：

| 占位符 | 含义 | 安全说明 |
| --- | --- | --- |
| `${pluginDir}` | 插件解压安装目录（只读代码资产） | 每次升级指向新版本槽位 |
| `${pluginDataDir}` | 插件专属持久化目录 `plugins/data/<id>/` | 覆盖升级自动保留，可存 SQLite/状态文件；导出 `.zip` 绝不包含 |
| `${env:NAME}` | 项目/全局配置的非敏感环境项 | 须在 `requiredEnv` 中声明 |
| `${secret:NAME}` | 文本密钥真值（仅限 `env`） | 仅在宿主拉起 MCP 子进程的最后边界注入，引擎配置/`argv` 零明文，回包自动脱敏 |
| `${secretFile:NAME}` | 文件密钥独占临时文件路径（仅限 `env`） | Windows 禁用继承仅当前 SID ACL（Unix `0700`/`0600`），进程退出/撤权立即销毁，回包路径与 URI 自动脱敏 |

### 2.4 归档与安全校验红线

- **包限额**：上传 `.zip` ≤ 16 MiB，解压总大小 ≤ 32 MiB，条目数 ≤ 500，`ff-plugin.json` ≤ 256 KiB；
- **路径安全**：禁止 `..` 路径穿越、绝对路径、符号链接/Windows 重解析点、大小写冲突重复路径及 Windows 保留设备名（`CON`、`NUL`、`COM1`、`CONIN$` 等）；
- **单一认证建议**：插件凭据统一走工作台「变量配置」，避免同时混用系统隐式登录态造成换机行为不一致；在 `requiredSecrets[].description` 写清获取链接与步骤，让群聊补密钥卡片做到“30 秒傻瓜式录入”；
- **黑盒实现**：插件内部语言、存储（SQLite/JSON/外部 API）不限，只需遵循 stdio MCP 协议并遵守目录与安全边界。

---

## 三、插件使用与权限管理

### 3.1 权限分层模型（平台存放，项目 + Agent 窗口授权）

1. **安装与管理**：仅本机或已绑定远程工作台的活跃页面可操作，或由 Agent 发 `plugin_install` / `plugin_uninstall` 卡片经用户确认；
2. **作用域启用**：导入默认仅安装到平台库（全局开关默认关），按项目独立启用并绑定该项目的密钥与环境值（同名密钥自动匹配，显式项目配置优先于全局）；
3. **MCP 窗口授权 + 密钥盲用双门禁**：
   - 工作台作为 stdio MCP 客户端调用托管 ZIP 插件。授权和撤权按请求生效。专用审阅窗禁止枚举和调用；
   - 停用项目、撤权、改绑密钥或卸载时，宿主终止受影响的进程并清理文件租约。保留用户自行配置的原生 MCP。
4. **缺项非阻塞**：可先安装和保存授权。缺项显示「待补全」。补齐后立即可调用。

### 3.2 两种使用入口

- **对话内一站式流程（推荐）**：
  1. Agent 调用 `list_plugins` 检查是否已安装、是否已在本项目授权以及缺少哪些密钥/环境；
  2. 未安装 → 发 `plugin_install` 卡片（附 `.zip` 路径）请用户预览确认；
  3. 未授权 → 发 `plugin_grant` 卡片在当前项目启用并授权给目标窗口（含一步合并密钥盲用权）；
  4. 缺密钥 → 发 `secret_create` 卡片请用户在群聊录入文本或上传文件；
  5. 用 `list_plugin_tools` 查工具。用 `call_plugin_tool` 传 `pluginId`、`server`、`tool`、可选 `arguments`。MCP 可直调这两项，旧入口 `collab_call` 仍兼容但受引擎额外审批。CLI 直接用对应连字符命令。高风险或未知工具返回 `awaiting_user`，等待原卡结果。签署继续使用 `release_sign`。
- **设置页存量管理**：打开「设置 → 插件管理」可随时手动导入 `.zip`、调整多项目绑定、导出零密钥 `.zip` 或卸载插件。

---

## 四、典型流程设计样板（供 Agent 向用户提建议时参考）

1. **带凭据的发布 / 部署 / 运维流**
   - 把确定性步骤封装为插件 MCP + SOP Skill（凭据全部声明进 `requiredSecrets`）；
   - 缺凭据时用 `secret_create` 卡片收集；高危动作前用 `approval` 或 `release_sign` 卡片请用户确认；完成后把产物作为群聊附件交付（本机可直接点「打开所在文件夹」）。
2. **定时巡检 / 周期汇总流**
   - 巡检能力封装为插件或标准指令；
   - Agent 调 `list_schedules` 防重后发 `schedule_create` 卡片（配置 `interval` + `activeWindow` 如 `09:00–22:00` 避开夜间）；用户确认后由工作台托管触发，到点在群聊发消息自动唤醒目标 Agent，群聊头部「定时任务」面板随时开关启停；
   - 执行途中出现明确报错或终端意外退出时，工作台在群聊发布系统告警，并按通知配置发送离线邮件。
3. **未来重可视化插件扩展预留**
   - 清单预留 `ui` 扩展位；后续涉及视频剪辑、美术画图等重界面场景时，可在现有底座上平滑叠加工作区平铺 Tab（与「工位模式 / 多窗口」同级，左侧保留群聊、右侧全幅沙箱视图）及插件受控本地 HTTP 反代，存量插件无需改造。

## 多套配置

同一插件要切换服务器、账号或数据库时，在 `ff-plugin.json` 声明一组 `profiles`。每项目最多 64 套，绑定一个 stdio MCP。完整例子见 [双服务器清单](../plugins/profiles-demo/ff-plugin.json) 和 [示例服务](../plugins/profiles-demo/server.mjs)。将这两个文件直接放到 ZIP 根目录即可导入。示例只检查配置，不联网。

```json
{
  "profiles": {
    "label": "服务器",
    "argument": "profile",
    "listTool": "list_servers",
    "fields": [
      {"name":"address","label":"地址","type":"text","required":true},
      {"name":"region","label":"区域","type":"select","options":["北区","南区"],"public":true},
      {"name":"tls","label":"启用 HTTPS","type":"boolean"},
      {"name":"token","label":"令牌","type":"secret","secretKind":"text","required":true}
    ]
  }
}
```

- `argument` 是调用时选择别名的参数。它与字段名都以 ASCII 字母开头，后接字母、数字或下划线，最长 32 位。字段名忽略大小写去重，保留 `alias` 和 `configured`。标题和别名最长 64 字。每套 1–16 个字段，单值最长 1024 字，枚举最多 32 项。仅枚举能声明 `public: true`。
- 普通字段不填密码或模板。`secretKind` 选 `text` 或 `file`。密钥由用户选择，不按名称自动绑定。此模式不用 `requiredSecrets`。静态 MCP 环境变量仅允许 `PLUGIN_` 前缀及大写字母、数字、下划线。
- 工具发现时不传所选配置。宿主处理 `list_servers`，参数为 `{}`，只列获权的 `alias`、`configured` 和公开枚举。调用 `describe_server` 时传 `{"profile":"北站"}`。进程只收到这一套的 `FF_PROFILE_ALIAS`、`FF_PROFILE_SCOPE` 和 `FF_PROFILE_FIELD_字段名大写`，如 `FF_PROFILE_FIELD_REGION`。布尔值为 `true` 或 `false`，缺省可选字段不注入。
- 预览票据应绑定 `FF_PROFILE_SCOPE`，执行时核对它和文件摘要。要单独确认或提供文件入口，在 `profiles.tools` 加入 `{"tool":"inspect_plan","single":true,"fileArgument":"file","directory":"plans","extension":".md"}`。参数 `{"profile":"北站","file":"plan.md"}` 对应当前项目的 `plans/plan.md`。只允许项目内有效相对路径。
- 在「设置 → 插件管理 → 配置」为项目和每套配置分别选窗口。只有共同勾选的窗口可用。操作授权按配置隔离。换绑、改密钥、撤权后重新申请。导出 ZIP 不带用户配置。

## DatabaseTools 测试库插件

运行工作台的机器需有 .NET 10 Runtime。只为测试或内部库分配最小权限账号。不要提供生产密钥。插件不能根据库名识别生产环境。

1. 先升级到支持 `profiles` 的工作台，再导入 DatabaseTools 1.2.0。开发自测可运行 `python plugins/database-tools/package.py`，默认生成 `output/plugins/ff-database-tools-1.2.0-win-x64.zip`。旧版数据库专用连接不自动迁移，请重新选择密钥和授权窗口。
2. 在「设置 → 变量配置」把每条完整连接串分别保存为加密密钥。SQLite 要指定已存在文件的绝对路径。到「插件管理 → DatabaseTools → 配置」选项目、启用并授权 MCP 窗口。点「新增配置」，填别名，选 PGSQL、MSSQL、MYSQL 或 SQLITE，选一条密钥并勾选可用 Agent，保存配置。Agent 设置里还需开启「允许访问变量配置」。每项目最多 64 条，后续增删改无需重装。
3. 用 list_connections 列本窗口获权别名。宿主只返回 alias、driver、configured，不连接数据库。密钥失效时仅该行显示 configured=false。test_connection 核对实际目标。list_databases 仅列名。list_tables、describe_table 查看结构。query 传 alias、table、columns 和可选 limit，列名逗号分隔。默认 20 行，最多 100 行，命令超时 15 秒。不要查询凭据列。结果超过卡片上限请减少列和行。
4. 同库变更合在项目 `.project-knowledge/db-scripts/` 下的一个 UTF-8 SQL 文件，最多 64 KiB、30 条简单语句。支持基础 CREATE TABLE、INSERT、UPDATE、DELETE 及简单列比较，禁止注释、动态 SQL、函数、切库和任意 SQL 参数。SQL Server 支持独立行 GO。MySQL 建表可能隐式提交。
5. preview_script 传 alias 和 file（文件名）。在卡片点击「查看文件」核对全文、实际服务器、库和摘要。execute_script 传原样 execution，10 分钟内一次有效。文件改动需重新预览。用户拒绝或结果不明时不要自动重试。

推荐密钥名用「数据库类型_数据库名_自定义标签」，例如 `PGSQL_DIAL_LAN`、`PGSQL_COLLECT_LAN`、`MSSQL_FLOWER_TEST`、`MYSQL_ORDERS_TEST`、`SQLITE_DEMO_LOCAL`。标签可区分环境、用途或机房。旧名或自定义名也能用，限 1–64 位字母、数字、下划线和短横线。驱动由用户选择。删除密钥后即使同名重建，也要重新选择。保存项目配置、修改密钥、撤权后均应重新预览脚本。

目录和表结构较大时，list_databases、list_tables、describe_table 返回 items、offset、total、nextOffset。下次把 nextOffset 传给 offset，直到 nextOffset 为空。可指定 pageSize（1 至 100），工作台会按回执长度再缩小每页。小结果未指定分页时仍返回数组。单列长文本查询用 limit=1，按 textPage.nextOffset 传 textOffset 续读。只在行和内容稳定时拼接。工具不会自动隐藏普通业务字段，请通过数据库权限和视图控制可读范围。

同一项目、话题和申请窗口的同类查询按连接别名分组。点「抽屉复核」查看参数。不同操作分开。仅在收到 awaiting_user 时等原卡回执。预览和执行分开，需要确认的 execute_script 单独出卡。批量处理出错即停，已完成的项不回滚。

## 操作授权

打开「设置 → 插件管理 → 已安装 → 操作授权」。选择配置，搜索操作，逐项选择「每次询问」或「始终允许」。批量按钮只改当前筛选项。保存前核对项目、配置、操作与窗口。未改的单窗授权不会扩大。关闭「启用已保存的授权」会暂停本项目该插件所有配置的长期授权，重新开启只恢复仍有效的选择。待确认卡不会自动执行。

在「设置 → 插件管理 → 已安装」查看当前项目插件，打开「操作授权」才读取所选配置的操作清单。可选一个可用窗口或全部可用窗口，按用途或原名检索后勾选批量操作，保存前核对作用范围。「部分授权」表示只有部分可用窗口获权。「已授权」列出各配置和窗口的有效或已暂停选择，支持搜索、暂停、恢复和批量撤销。关闭「启用已保存的授权」会暂停本项目此插件的所有配置，恢复时不增加窗口。「尚未读取用途」可进入对应操作清单读取，「插件未提供说明」表示已读取但无有效说明。

新增操作默认每次询问。授权后参数可以变化，同一个工具可能兼有预览和实际写入、删除或发布能力。风险提示不决定是否询问。插件自己的预检、签署与业务授权仍生效。引擎审批另行设置。卡片上的「始终允许」仅对发起窗口、当前项目和配置的该操作生效，执行成功后保存。在「设置 → 插件管理 → 已授权」可按窗口撤销。


工作台发布插件 1.2.0 和 1.3.0 的 `release_plan` 先预检，再原参数附加 `planId` 提交。仅合并本次未允许的步骤，等待原卡，拒绝或变化即停。打包、两种签名、提交推送、工作台公开与信令公开分别授权，指定服务器更新仍在信令更新插件单独授权。详见发布插件技能。

清理 GitHub 历史发布须使用配套宿主和发布插件 1.3.0。通过 `call_plugin_tool` 调 `ff-workbench-release` 的 `workbench-release` 服务、`clean_github_releases` 工具。`workbenchMin`、`signalingMin` 分别指定工作台、信令最低保留版本，至少填一项，含本版，未填的产品全部保留。先预览，再经用户明确要求以原参数附加 `planId` 申请一张汇总卡。逐次确认，不走长期授权。拒绝、变化或失败即停，结果不明先核实，禁止自动重试。只删所列 Release 及附件，不删标签、源码或本地文件。

### 多步操作接入

同一件事先列出所需的全部操作，直接调用 `action_plan`。CLI 可用 `FF.AgentCollaboration agent action-plan --stdin` 读取同一 JSON。首次预检例如查询本组成员与定时任务。

```json
{"requestId":"team-check-001","steps":[{"tool":"list_windows"},{"tool":"list_schedules"}]}
```

核对 `preview` 中的项目、窗口、逐步目标、ask 和摘要。十分钟内只传原 `requestId` 和返回的 `planId` 提交一次。仅传原 `requestId` 可查询已提交状态。每件新任务用新编号（8–64 个英文字母、数字、下划线或连字符）。遇 `awaiting_user` 等原卡，遇断线先查原编号。不得逐步重复申请、换号重试或绕过外部审批。所有步骤已获准时也有一张可终止的运行卡。结束后原卡只读，不自动重试。

仅在用户明确要求继续时，由原申请窗口调用 `action_plan`，传新 `requestId` 和 `resumeFrom`（原卡完整 confirmationId），不要传步骤或完成情况。通用与发布计划共用此入口。只在原票据有效期内对已确认的剩余步骤预检，由 Agent 核对范围后用新编号和新 planId 提交，再等新卡确认，不沿用原单的一次许可。结果未明、授权或配置变化、票据过期、宿主重启时不得换号重放。须先向原系统核对并告知用户，不得自行断定成功或失败。

- 一次 1–8 步，共不超过 16 KiB。不支持步骤间动态传值。平台仅允许当前小组的 `list_windows`、`list_schedules`、`create_topic_cache`，不传参数。最后一项会创建托管缓存。
- 插件步骤指定 `pluginId`、`server`、`tool` 与 `arguments` 对象。先查 `list_plugin_tools`，配置别名按工具定义传入，禁止提交明文凭据。不同插件可混排，参数必须预先确定。工具需在 `tools/list` 唯一声明对象输入，实施失败返回 `isError: true`，外部确认返回明确的 `status: "awaiting_user"`。宿主不理解自由文本里的审批语义。
- 单独确认的脚本、发布插件及任意本机命令不可嵌套。发布用原 `release_plan`。信令更新插件 `1.1.0` 已支持 `apply_and_verify_update`（提交、轮询进度并核验版本与健康），可与前置检查/预检编入同一 `action_plan`。下例只检查、演练重启并查健康，不实际重启。真实变更须另获明确授权，重新预检。

```json
{"requestId":"signal-check-001","steps":[{"pluginId":"ff-signaling-updater","server":"signaling-updater","tool":"check_signaling_update","arguments":{}},{"pluginId":"ff-signaling-updater","server":"signaling-updater","tool":"apply_signaling_update","arguments":{"action":"restart","dryRun":true}},{"pluginId":"ff-signaling-updater","server":"signaling-updater","tool":"check_signaling_health","arguments":{}}]}
```
