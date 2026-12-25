---
name: ff-signaling-updater
description: 在授权后检查、更新或重启信令服务，复核 TLS、运行版本和操作结果。
---

# 信令服务器更新

在「设置 → 插件管理」导入，再为当前项目启用，仅向负责运维的 Agent 授权。按需为该窗口开启「允许使用密钥」。需要 Node.js 18 或更新版本。

使用 `collab_call(command="list_plugin_tools", args={"pluginId":"ff-signaling-updater"})` 查看工具，再通过 `call_plugin_tool` 调用。CLI 等价入口如下。

```powershell
FF.AgentCollaboration agent call-plugin-tool --pluginId ff-signaling-updater --server signaling-updater --tool check_signaling_update
```

1. 填写 `SIGNALING_BASE_URL`。使用与证书匹配的 HTTPS 域名或 IP，并带上实际端口。只通过群聊密钥卡填写文本 `SIGNALING_ADMIN_KEY`。服务器的 `Updates:AdminKeyHash` 保存其 UTF-8 SHA-256。
2. 公网受信证书留空 `SIGNALING_TLS_SHA256`。自签证书从服务端核对 SHA-256 证书指纹后填入。接受 64 位十六进制及带冒号的写法。证书换发后，用新证书的指纹更新配置。历史独立部署可继续通过 `SIGNALING_TLS_CA` 环境变量指定 PEM 公共证书路径。
3. **优先用 `action_plan` 单卡步骤条编排**，避免连发多张确认卡：
   - 只读巡检/预检链：把 `check_signaling_update`、`apply_signaling_update(dryRun=true)`、`check_signaling_health` 编入同一 `action_plan` 一次预检确认。
   - 真实授权更新/重启：用 `apply_and_verify_update`（`{"action":"apply","version":"1.0.32"}` 或 `{"action":"restart"}`，可选 `timeoutSeconds` 30–105 默认 90，预留宿主 120 秒单步超时余量）在单一步骤内完成提交、轮询进度、TLS 与版本健康核验；可与前置 `check_signaling_update`、`apply_signaling_update(dryRun=true)` 编入同一 `action_plan` 形成单张步骤条确认卡。
4. 若需分步人工排查，也可继续单独调用 `apply_signaling_update`（先 `dryRun:true` 预检，再 `dryRun:false` 执行）、`get_update_progress`、`check_signaling_health`。出现 `setupHint` 时，按提示一次性补齐受管启动、维护密钥哈希、更新清单地址与验签公钥。
5. 超时、断线或失败时，先用返回的 `id` 调 `get_update_progress` 与 `check_signaling_health` 核对服务状态，严禁盲目换号重试。`tlsVerified`、`healthy` 均为 true 且 `last.status` 为 `applied` 后回报。
