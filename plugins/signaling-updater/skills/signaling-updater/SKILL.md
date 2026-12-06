---
name: ff-signaling-updater
description: 在授权后检查、更新或重启信令服务，复核 TLS、运行版本和操作结果。
---

# 信令服务器更新

在「设置 → 插件管理」导入，再为当前项目启用，仅向负责运维的 Agent 授权。按需为该窗口开启「允许使用密钥」。需要 Node.js 18 或更新版本。

1. 配置 `SIGNALING_BASE_URL` 为实际 HTTPS 源地址，域名和端口须与证书匹配。通过「发群聊创建卡片」补文本 `SIGNALING_ADMIN_KEY` 和文件 `SIGNALING_TLS_CA`。前者是受信运维方配置的 64 位十六进制原文，服务器的 `Updates:AdminKeyHash` 保存其 UTF-8 SHA-256。后者是 PEM 公共证书或签发 CA。运维密钥及文件仅通过密钥卡提交。
2. 调用 `check_signaling_update` 和 `get_update_progress`。确认目标地址、当前版本与可用版本。更新由信令服务读取并验签配置的发布清单，认证只使用该服务的维护密钥。
3. 调用 `apply_signaling_update` 预检，传 `action: "apply"` 和已验证的 `version`，或传 `action: "restart"`。发 `request_user_confirmation(kind: "approval")` 卡片，说明目标地址、操作、目标版本和预计短暂断线。收到用户批准后才传 `dryRun: false`。服务端校验维护密钥及受管启动状态。
4. 保存受理 ID。通过 `get_update_progress` 核对状态。重启期间连接中断时稍后重查。最后调用 `check_signaling_health`，传 `expectedVersion` 和 `operationId`。确认 `tlsVerified`、`healthy` 和对应的 `last.status` 为 `applied` 后回报。
