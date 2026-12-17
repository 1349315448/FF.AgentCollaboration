# 变量配置

## 申请密钥

- 用 `request_user_confirmation` 发 `secret_create`。填 `secretName`、`title` 和 `summary`。
- `secretKind` 默认 `text`。上传证书或其他凭证文件时用 `file`。
- `secretScope` 默认 `project`。确需跨项目使用时明确申请 `global`。
- 用户在本机或已绑定的远程工作台填文本或选文件。文件须非空，最大 2 MiB。
- 用 `list_secrets` 核对元数据。操作和访问权限默认关闭，专用审阅窗格禁止使用。

## 工具使用密钥

用户把 `${secret:密钥名}` 或 `${secretFile:密钥名}` 写入受信托管 stdio MCP 的环境配置。启动工具时，宿主注入文本值或临时文件路径。项目同名项优先。类型不符时拒绝启动。

Agent 通过工具盲用。用户只在「设置 → 变量配置」或卡片提交凭据。明文变量仅用于非敏感值。旧文本项和卡片新建项均为加密密钥。用户可在活跃全控页用锁屏码临时查看加密文本 30 秒。Agent、MCP 和 CLI 没有查看入口。不要索要锁屏码或凭据。进程退出、撤回密钥或取消授权时清理临时文件，启动时清扫残留。

### 文本与文件申请示例

用 `request_user_confirmation` 或 `request-user-confirmation --stdin` 提交以下一个请求对象。将名称换成本项目实际的绑定名称。请用户在卡片填值或选文件。

```jsonl
{"kind":"secret_create","title":"补充凭据","summary":"项目 MCP 使用","secretName":"TOOL_TOKEN"}
{"kind":"secret_create","title":"补充证书","summary":"项目 MCP 使用","secretKind":"file","secretName":"TOOL_CERT"}
```

插件回执有缺项时可按 `plugins` 专题中的项目授权流程补齐。
