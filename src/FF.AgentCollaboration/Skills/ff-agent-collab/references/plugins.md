# 插件管理

## 查状态和发卡

先用 `list_plugins` 查插件 ID、项目启用状态、窗口权限和缺项。管理操作走 `request_user_confirmation`。每张卡填 `title` 与 `summary`。用户在本机或已绑定远程工作台的活跃页处理。

| 卡片 | 参数与结果 |
| --- | --- |
| `plugin_install` | `pluginPath` 选当前项目、本组归档或附件的 ZIP。卡片展示 SHA-256、Skills 和 MCP 命令参数。按卡片对应的 ZIP 字节安装到平台。升级保留数据和仍适用的配置。 |
| `plugin_grant` | 填 `pluginId`。可用 `targetWindowId` 指定本组可写窗口，省略时授权自己。确认后启用当前项目并授权窗口。若 MCP 用密钥，卡片会说明同时授予盲用权限。 |
| `plugin_uninstall` | 填 `pluginId`。`deleteData` 默认 `false`。用户在卡片核对数据去留。 |

授权完成后看 `missingSecrets` 和 `missingEnv`。缺密钥时，为已授权窗口发 `secret_create`。填同一 `pluginId`、`targetWindowId`、缺少的 `secretName` 与 `secretKind`。请用户补齐本项目密钥。环境值在「设置 → 插件管理」的项目配置填写。

以下对象每次选一个。替换包路径、插件 ID 与窗口 ID。CLI 用 `request-user-confirmation --stdin` 提交。

```jsonl
{"kind":"plugin_install","title":"安装插件","summary":"核对包内容","pluginPath":"output/ff-tool.zip"}
{"kind":"plugin_grant","title":"授权插件","summary":"在当前项目使用","pluginId":"ff-tool"}
{"kind":"secret_create","title":"补齐密钥","summary":"供已授权插件使用","pluginId":"ff-tool","targetWindowId":"<本组窗口完整ID>","secretName":"TOOL_TOKEN","secretKind":"text"}
{"kind":"plugin_uninstall","title":"卸载插件","summary":"保留插件数据","pluginId":"ff-tool"}
```

## 调用工具

授权和缺项补齐后即时生效。用 `list_plugin_tools` 查当前插件的服务名、工具名和参数。

```powershell
FF.AgentCollaboration agent list-plugin-tools --pluginId ff-workbench-release
FF.AgentCollaboration agent call-plugin-tool --pluginId ff-workbench-release --server workbench-release --tool verify_signed_manifest
```

MCP 直接用 `list_plugin_tools` 查工具，`call_plugin_tool` 调用工具并传入 `arguments` 对象。旧入口 `collab_call` 仍兼容，受引擎额外审批。返回 `awaiting_user` 时等原确认卡回执。工作台在批准后执行一次。执行中断要先核对实际结果。旧版 CNG 签署仍需逐次确认。

所有操作默认每次询问。用户可在「设置 → 插件管理 → 已安装 → 操作授权」按配置选择「始终允许」，参数可变。总开关覆盖本项目此插件全部配置。卡片授权只限当前窗口及配置。撤销入口在「设置 → 插件管理 → 已授权」。不能代用户授权。只有返回 awaiting_user 才等原卡，禁止重复调用。预览和执行可能共用工具名，仍要执行插件预检、签署与业务确认。

## 制作插件 ZIP

- 根目录放 `ff-plugin.json`，填写 `id`、`name`、`version`、`requiredSecrets`、`requiredEnv`、`skills` 与 `mcps`。密钥类型是文本或文件。推荐零外部依赖的 stdio MCP 和中文 Skill。
- 包内路径用 `${pluginDir}`。持久数据用 `${pluginDataDir}`，升级保留，导出时不包含。
- 环境变量使用 `${env:NAME}`。`${secret:NAME}` 和 `${secretFile:NAME}` 用于托管 MCP 的环境变量，严禁硬编码密值和本机绝对路径。
- ZIP 最大 16 MiB，解压最大 32 MiB，最多 500 条目。路径须在包内。禁止符号链接和 Windows 保留设备名。

## 多套配置

先用 `list_plugin_tools` 查工具定义。列表工具仅返回当前项目、当前窗口获权的别名、是否可用和公开枚举。只用用户指定的别名，按该配置的操作授权执行。换绑或撤权后重新申请。

双服务器示例用 `call_plugin_tool` 提交以下对象。

```jsonl
{"pluginId":"ff-profiles-demo","server":"servers","tool":"list_servers","arguments":{}}
{"pluginId":"ff-profiles-demo","server":"servers","tool":"describe_server","arguments":{"profile":"北站"}}
```

## DatabaseTools

1.2.0 使用多套配置。升级后请用户重新绑定连接并授权窗口。先用 `call_plugin_tool` 传 `{"pluginId":"ff-database-tools","server":"database-tools","tool":"list_connections","arguments":{}}`。仅列当前项目和窗口授权的连接，不探库。按用户指定的 alias 调用。configured=false 时请用户到「设置 → 插件管理 → DatabaseTools → 配置」重新绑定文本密钥。新增连接无需重装。不要按密钥名猜驱动，不索要连接串。换绑、撤权、修改配置或密钥后须重新预览脚本。

查目录和列结构时，分页结果取 items，再传 offset=nextOffset 续查。单列长文本用 limit=1 和 textOffset=textPage.nextOffset 续读。到末页停止。只查获准的非敏感列。查询和预览分开勾选，执行脚本始终独立确认。

只对用户指定的非生产连接使用 ff-database-tools。通过 list_plugin_tools 读取当前工具定义。用 test_connection 核对实际服务器和库，拒绝接收明文连接串。脚本须在项目 .project-knowledge/db-scripts 下。先 preview_script，提示用户用卡片「查看文件」核对文件，再原样传 execution 给 execute_script。确认只对该次请求有效。禁止代批、自动重试或把生产库绑定到插件。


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
- 单独确认的脚本、发布插件及任意本机命令不可嵌套。发布用原 `release_plan`，信令维护另立任务。下例只检查、演练重启并查健康，不实际重启。真实变更须另获明确授权，重新预检。

```json
{"requestId":"signal-check-001","steps":[{"pluginId":"ff-signaling-updater","server":"signaling-updater","tool":"check_signaling_update","arguments":{}},{"pluginId":"ff-signaling-updater","server":"signaling-updater","tool":"apply_signaling_update","arguments":{"action":"restart","dryRun":true}},{"pluginId":"ff-signaling-updater","server":"signaling-updater","tool":"check_signaling_health","arguments":{}}]}
```
