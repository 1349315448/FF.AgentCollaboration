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

MCP 用 `collab_call` 执行同名下划线命令。传入 `arguments` 对象。返回 `awaiting_user` 时等原确认卡回执。工作台在批准后执行一次。执行中断要先核对实际结果。CNG 签署继续使用 `release_sign`。

所有操作默认每次询问。用户可在「设置 → 插件管理 → 操作授权」按配置选择「始终允许」，参数可变。总开关覆盖本项目此插件全部配置。卡片授权只限当前窗口及配置。撤销入口在「设置 → 插件管理 → 长期工具授权」。不能代用户授权。只有返回 awaiting_user 才等原卡，禁止重复调用。预览和执行可能共用工具名，仍要执行插件预检、签署与业务确认。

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
