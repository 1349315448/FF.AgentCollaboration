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
3. 调用 `check_signaling_update` 查询当前与可用版本。出现 `setupHint` 时，按提示一次性升级或补齐受管启动、维护密钥哈希、更新清单地址和验签公钥。
4. 调用 `apply_signaling_update` 预检。更新传 `{"action":"apply","version":"1.0.32"}`，版本取已验签的可用版本。重启传 `{"action":"restart"}`。加 `"dryRun":false` 生成执行确认卡，等用户批准和原卡回执。调用中断时先查服务状态。
5. 保存受理 ID，用 `get_update_progress` 查进度。最后用 `check_signaling_health` 核对 `expectedVersion` 和 `operationId`。`tlsVerified`、`healthy` 均为 true 且 `last.status` 为 `applied` 后回报。
