---
name: ff-workbench-release
description: 按已有发布授权校验工作台产物、申请签署、上传和核验 GitHub Release，按最低保留版本预览并确认历史发布清理。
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

## 发布计划与操作授权

在「设置 → 插件管理 → 已安装」打开当前项目的「操作授权」，选定配置和窗口，分别核对每个操作。未勾选的操作每次询问。授权参数可变，涉及签名、推送和发布时只选受信任的运维窗口。在「已授权」中按配置、窗口和用途搜索，暂停保留选择，撤销删除选择。一次批准计划不会新增长期授权。升级插件后重新核对。

工作台发布插件 1.2.0、1.3.0 和 1.3.1 使用工作台网关 `call_plugin_tool`，传 `pluginId=ff-workbench-release`、`server=workbench-release`、`tool=release_plan`。参数示例仅供预检。`notes` 须为 1–1000 字符、无首尾空白与控制字符（含 U+0080–U+009F 与 BOM），且至少含 2 个汉字（BMP 基本区或扩展 A 区）。

```json
{"product":"workbench","version":"1.2.3","notes":"修复问题","steps":"package_local,sign_offline,sign_online"}
```

1. 先取得发布授权。绑定仓库 `RELEASE_REPO`、凭据 `GITHUB_TOKEN` 和公钥 `docs/update-public.pem`。工作台默认 `PLATFORMS=win-x64,linux-x64,linux-arm64`，仅可从中选取。按顺序列出需要的操作原名，逗号分隔，不重复。工作台使用 `output/workbench-release/<版本>/`，信令使用 `output/signal-release/<版本>/`，不同输入使用空目录，禁止覆盖已签结果。
2. 首次不传 `planId`。核对返回的仓库、步骤、待批项和摘要，再以相同参数附加一次性 `planId` 交执行。预检凭据有效期 10 分钟。需要询问的步骤合为一张卡，等原卡回执。拒绝、超时、权限或内容变化即停。已执行的操作不会自动回滚，部分完成先核实结果，禁止盲目重试。计划本身不可整体设为始终允许。
3. `package_local` 只归档项目 `output/<rid>/` 中已构建且已检查的工作台程序，不运行脚本。已有固定名称包可省略此步。`sign_offline` 仅适用于未嵌签的工作台包，签署并嵌入离线凭证。`sign_online` 签署最终包摘要，输出 `ff-acp-update.json`。签名限本机 Windows CNG 和固定信任锚点，勿传任意载荷、路径或私钥。
4. `git_commit_push` 使用上述产品目录的 `git-input.json`，含 `base`（main 的 40 位提交号）与 `files`（每项有项目相对 `path`、`sha256`）。白名单限 src、web、docs、tests、plugins 内的常规源码和文档。最多 256 个文件，每个 2 MiB，总计含清单 16 MiB。通过 GitHub 数据接口创建提交并快进 main，不改本地 Git，不支持删除、强推、执行脚本或任意分支。先取得并核实新提交号，再预检公开步骤。
5. 公开步骤须附加 `commit`（40 位小写十六进制），可与归档签名合为同一计划。工作台用 `publish_github_release`，信令用 `product=signaling` 和 `publish_signaling_release`，信令包名 `FF.AgentCollaboration.Signaling-linux-x64.tar.gz`。仅在对应 v版本或 signaling-v版本标签确实不存在且 main 与授权提交完全一致时补建，错标即停。信令不抢 Latest。发布后核对清单与下载。
6. 服务器升级另属 `ff-signaling-updater` 的 `apply_signaling_update`，单独授权。只对绑定的 HTTPS 服务器先预检，再带同一版本执行，核验操作号与健康状态。发布不包含部署。旧版独立签名卡仍每次询问，不得用通用命令绕过计划。

## 清理 GitHub 历史发布

清理 GitHub 历史发布须使用配套宿主和发布插件 1.3.0 或 1.3.1。通过 `call_plugin_tool` 调 `ff-workbench-release` 的 `workbench-release` 服务、`clean_github_releases` 工具。`workbenchMin`、`signalingMin` 分别指定工作台、信令最低保留版本，至少填一项，含本版，未填的产品全部保留。先预览，再经用户明确要求以原参数附加 `planId` 申请一张汇总卡。逐次确认，不走长期授权。拒绝、变化或失败即停，结果不明先核实，禁止自动重试。只删所列 Release 及附件，不删标签、源码或本地文件。

例如合并预览传 `{"workbenchMin":"1.3.10","signalingMin":"1.0.20"}`。只清工作台则仅传 `{"workbenchMin":"1.3.10"}`。复用当前项目和窗口的 `RELEASE_REPO` 与托管 `GITHUB_TOKEN`，不传仓库、URL、发布 ID 或凭据。插件自动分页，按数字段比较 `v` 和 `signaling-v` 正式版本。始终保留 GitHub Latest、每个产品的最高正式版、草稿、预发布、桌面壳、其他标签、不可变及附件上传未完成的发布。

预览 `rows` 按删除顺序列出版本、Release ID、附件数、字节数、旧 Mac 包数。核对仓库和下载失效范围。无候选不生成计划。有候选则在 10 分钟内用原窗口和相同门槛附加一次性 `planId`，返回 `awaiting_user` 后只等原卡。不能编入 `release_plan` 或 `action_plan`。旧版 1.2.0 仍可按原计划发布，没有此清理入口。

批准后逐项复核剩余清单、Latest、对应 ID、版本和附件快照。变更即停，已删除项不回滚。断链或超时后按原卡逐项核实，重新清理须重新预览并等待新卡。此操作与本地 `clean_release_cache` 相互独立。
