---
name: ff-workbench-release
description: 按已有发布授权校验工作台产物、申请签署并上传和核验 GitHub Release。
---

# 工作台版本发布

在「设置 → 插件管理」导入，再为当前项目启用，仅向负责发布的运维 Agent 授权。为该窗口开启「允许使用密钥」。需要 Node.js 18 或更新版本。

工具统一走工作台网关。用 `collab_call(command="list_plugin_tools", args={"pluginId":"ff-workbench-release"})` 查看工具，再调用 `call_plugin_tool`。CLI 等价入口如下。

```powershell
FF.AgentCollaboration agent call-plugin-tool --pluginId ff-workbench-release --server workbench-release --tool verify_signed_manifest
```

## 一次准备

- 配置 `RELEASE_REPO`（`owner/repo`）和 `PUBLIC_KEY_PATH`（默认 `docs/update-public.pem`）。
- 缺 `GITHUB_TOKEN` 时，在插件配置页点「发群聊创建卡片」。新建 Fine-grained Token 时先选仓库所属账号，再选 **Only select repositories** 并勾选发布仓库。打开 **Repository permissions**（或点 **Add permissions**），将 **Contents** 设为 **Read and write**。生成的令牌只填密钥卡。[创建令牌](https://github.com/settings/personal-access-tokens/new)
- 发布认证只用密钥管理器注入的令牌，发布操作走 GitHub REST API。

## 每次发布

制作支持本地更新的工作台包时，在第 1 步后先按仓库 docs/updates.md 运行 scripts/offline-update.mjs，依次 prepare、离线清单签署、embed、verify。第 2 步必须对嵌入签名后的五包执行，在线清单单独签署。

1. 获得本次构建和发布授权后，将五平台包放进同一个固定发布目录，默认 `output/`。重复发布覆盖 `FF.AgentCollaboration-win-x64.zip` 和 `FF.AgentCollaboration-<rid>.tar.gz`。tar.gz 的运行时为 `linux-x64`、`linux-arm64`、`osx-x64`、`osx-arm64`。固定目录随版本复用，历史版本在 GitHub Releases 留档。
2. 调用 `prepare_release_manifest`，传 `version`、中文 `notes` 和可选的固定 `directory`。它计算五包 SHA-256 并覆盖同一份 `release-input.json`。可传 `cleanOldArchives: true` 清理该目录内名称明确、版本更旧的工作台压缩包。遇到载荷更新，旧签名清单会清理以便重新签署。相同输入的签名可复用。
3. 把工具返回的 `payloadPath`、`expectedSha256` 和版本填入 `request_user_confirmation(kind: "release_sign")`。等用户实际通过签署卡片，再调用 `verify_signed_manifest`。签署使用现有本机 CNG 卡片流程，私钥由用户环境保管。
4. 核对已经获准并推送的版本标签与提交。调用 `publish_github_release`，先传 `dryRun: true` 查看仓库、提交和资产，再传 `dryRun: false` 生成执行确认卡。用户批准后，工作台上传、验证并公开版本。收到 `awaiting_user` 就等原卡结果。结果待核对时先查看 GitHub 发布状态。提交和推送另行授权。发布说明使用中文。
5. 调用 `verify_release_urls`，报告五包 206 响应和公开清单验签结果，并附发布页链接。当前 5186 工作台的更新和重启另由用户决定。

## 清理历史缓存

使用 `clean_release_cache` 预览当前项目 `output/` 的历史发布目录和 `.build-cache`。把清单发到群聊，再用 `dryRun: false` 生成执行确认卡。固定发布产物与插件 ZIP 继续从原位置使用。
