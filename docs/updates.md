# 工作台和信令服务更新

工作台用 `FF.AgentCollaboration workbench-managed`，信令服务用 `FF.AgentCollaboration.Signaling signaling-managed`。仍可在命令后追加原启动参数。Windows 工作台的发布版启动脚本已使用受管命令。

启动器留在首次解包的安装目录。它把新程序解包在安装目录的 `.ff-updates` 下，启动检查通过后切换活动版本。失败时回到上次通过检查的版本。继续用原安装目录的启动器启动。数据库、工作台配置、信令证书和配对数据仍由原安装目录或之前设置的数据路径管理。升级包中的数据库变更须允许上一个软件版本继续打开。

## 本地更新

从能访问 GitHub 的电脑下载目标系统和架构的官方工作台原包。拷到目标电脑，无需解压或另下清单。本机点版本号 →「本地更新 · 选择安装包」。核对版本，保存工作后点「更新并重启」。取消、页面失效或预览超过 5 分钟后需重新选包。

仅适用于已带本地更新入口的受管工作台。旧版本首次升级仍需在线更新或按原安装方式手动部署。不要覆盖缓存或数据库。旧包没有离线签名，重新压缩也会使验证失败。桌面壳和信令程序不在此入口更新。

## 部署配置

从 Base v1.0.3 起，GitHub 官方发布包随附 `update-public.pem`，包内配置已指向该文件。首次部署或从旧版手动迁移时，请核对发布页的校验清单。保留原配置升级时，可将 `Updates:PublicKeyFile` 设置为 `update-public.pem`。[官方验签公钥](update-public.pem)

用户在本机工作台直接操作更新和重启，在每个 Agent 的设置里单独授予或撤销 MCP 更新权限。本机控制界面信任操作系统账户；此开关约束平台提供的 MCP 工具。

以下字段位于原安装目录的 `appsettings.json`。远程维护信令服务时，单独生成 64 位高熵十六进制密钥，将原文安全交给操作人，在信令服务器配置中保存原文 UTF-8 编码的 SHA-256 摘要。

| 配置 | 值 |
|---|---|
| `Updates:PublicKeyFile` | 发布签名的 ECDSA PEM 公钥文件。 |
| `Updates:ManifestUrl` | 受信任的 HTTPS 发布清单地址。省略时使用本项目 GitHub Releases 的 `ff-acp-update.json`。 |
| `Updates:AdminKeyHash` | 信令服务器验证远程维护操作时使用的密钥摘要。 |
| `Signaling:PairingsPath` | 信令持久化配对文件，默认 `data/signaling-pairings.json`。单个信令宿主使用一份文件，服务账号需要写权限。 |
| `Signaling:FileRelayPath` | 临时附件存储，默认 `data/file-relay`。服务账号需要写权限。上传中和已完成分别放在 `uploading` 和 `ready/日期`。 |
| `Signaling:FileRelayMaxMiB` / `Signaling:FileRelayQuotaMiB` | 中转单文件上限和全局磁盘配额，默认分别为 1024 MiB 和 2048 MiB。文件上传成功后 24 小时到期。 |

信令服务升级会短暂重启，客户端使用现有配对重连。保留原信令配置、证书、公钥指纹和配对文件。首次启用自动续票需要更新两端工作台及信令服务。已经过期且从未完成续接登记的旧关系仍需用新邀请迁移一次。

将工作台安装和数据目录放在受信任的本机位置，保持签名公钥与维护配置的写权限由管理人员控制。

## 本地发布目录

发布时复用 `output/.release-work/`。正式安装目录使用 `output/<运行时>/`，压缩包使用固定文件名。Windows 使用 ZIP，Linux 使用 tar.gz。每次核验后覆盖上一份。待签清单保留到发布完成。公开下载和验签通过后，清理本批构建中间件和临时备份。本地发布记录只保留提交、校验摘要及 GitHub Release 链接。共享缓存和发布凭据独立保管。

## 工作台离线签名

在 Windows x64、Linux x64 和 Linux ARM64 三个原包上先制作离线签名。以下以 1.1.1 为例。脚本默认使用仓库根的 output 和 docs/update-public.pem，可用第三、第四参数指定。

- 执行 `node scripts/offline-update.mjs prepare 1.1.1`。使用返回的 payloadPath、expectedSha256 和版本发起一次 release_sign 卡，说明用途为离线包。结果位于 `output/.release-work/offline/1.1.1/ff-acp-update.json`。
- 签署后执行 `node scripts/offline-update.mjs embed 1.1.1`，再执行 `node scripts/offline-update.mjs verify 1.1.1`。确认三包均通过。勿重新压缩。重建原包须重新签署。
- 继续以下在线签署流程。在线签名覆盖嵌入离线签名后的完整文件，仅列出这三个下载地址。

## 生成发布清单

发布机为每个目标系统和架构打好自包含包。Windows 使用 ZIP，Linux 使用带执行权限的 tar.gz。清单版本需要和包内应用版本一致。清单中的 `notes` 字段会直接展示在工作台更新弹窗内，须与 GitHub Release 更新说明一并使用简洁、用户可读的**中文**撰写。发布可共用一份清单，`assets` 逐项填写程序和架构。

```json
{
  "version": "1.0.3",
  "notes": "本次发布说明",
  "assets": [
    {
      "product": "workbench",
      "rid": "win-x64",
      "file": "FF.AgentCollaboration-v1.0.3-windows-x64.zip",
      "url": "https://example.org/releases/FF.AgentCollaboration-v1.0.3-windows-x64.zip"
    }
  ]
}
```

信令包的 `product` 为 `signaling`。工作台的 `rid` 仅为 `win-x64`、`linux-x64`、`linux-arm64`。将 `file` 路径相对于清单输入文件存放。

```sh
python scripts/sign_update.py release-input.json /secure/path/release-private.pem ff-acp-update.json
```

上传清单和它列出的发布包。签名私钥存放于发布环境。客户端通过配置的公钥验证清单，并校验下载包的 SHA-256。内部开发可使用独立 HTTPS 发布渠道和独立签名密钥。

## 运维插件

使用「设置 → 插件管理」分别导入 `ff-workbench-release-1.3.1.zip`（兼容已安装的 `1.2.0` / `1.3.0`）和 `ff-signaling-updater-1.0.1.zip`，在协作平台项目启用并只授权负责运维的窗口。窗口需要开启「允许使用密钥」，同时安装 Node.js 18 或更新版本。源码构建入口是 `python scripts/package_ops_plugins.py`，输出位于 `output/plugins/`。

- **工作台版本发布**使用下方的发布计划。旧版卡片不继承为新增操作的授权。
- **信令服务器更新**设置 HTTPS 源地址，从密钥卡填维护密钥。公网受信证书留空 `SIGNALING_TLS_SHA256`，自签证书填写经核对的 SHA-256 证书指纹。自签证书更换后更新指纹。指纹选填需要支持可选环境项的工作台版本。使用实际信令服务的 `/api/signaling/v1/updates` 检查受管版本，经用户批准后提交更新或重启，再按受理 ID 核对启动结果。

## Agent 更新闭环

```json
{"message":"重启后继续跑接口回归，结果写进原任务记录。"}
```

将上述参数发给 `resume_after_restart`。随后调用 `workbench_update` 检查版本，获准的 Agent 可提交以下更新请求。

```json
{"action":"apply","version":"1.0.3","mode":"idle"}
```

`action=restart` 用于原版本重启。MCP 请求默认等待已知安全的终端状态，并关联当前 Agent 的待恢复说明。版本弹窗提供用户主动检查和立即更新。

### 发布计划与操作授权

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

所有发布步骤共用一张进度卡，全准直接执行并允许终止。终止只拦后续步骤，无法撤回已完成的签署、推送或公开。原卡结束后只读。用户要求续办时，原申请 Agent 须先核实包、签名、分支及发布实况，再通过 `action_plan` 的 `resumeFrom` 预检剩余步骤并等新卡确认。服务器维护独立授权，参见 [多步操作接入](plugins.md#多步操作接入)。

## 清理 GitHub 历史发布

清理 GitHub 历史发布须使用配套宿主和发布插件 1.3.0 或 1.3.1。通过 `call_plugin_tool` 调 `ff-workbench-release` 的 `workbench-release` 服务、`clean_github_releases` 工具。`workbenchMin`、`signalingMin` 分别指定工作台、信令最低保留版本，至少填一项，含本版，未填的产品全部保留。先预览，再经用户明确要求以原参数附加 `planId` 申请一张汇总卡。逐次确认，不走长期授权。拒绝、变化或失败即停，结果不明先核实，禁止自动重试。只删所列 Release 及附件，不删标签、源码或本地文件。

例如合并预览传 `{"workbenchMin":"1.3.10","signalingMin":"1.0.20"}`。只清工作台则仅传 `{"workbenchMin":"1.3.10"}`。复用当前项目和窗口的 `RELEASE_REPO` 与托管 `GITHUB_TOKEN`，不传仓库、URL、发布 ID 或凭据。插件自动分页，按数字段比较 `v` 和 `signaling-v` 正式版本。始终保留 GitHub Latest、每个产品的最高正式版、草稿、预发布、桌面壳、其他标签、不可变及附件上传未完成的发布。

预览 `rows` 按删除顺序列出版本、Release ID、附件数、字节数、旧 Mac 包数。核对仓库和下载失效范围。无候选不生成计划。有候选则在 10 分钟内用原窗口和相同门槛附加一次性 `planId`，返回 `awaiting_user` 后只等原卡。不能编入 `release_plan` 或 `action_plan`。旧版 1.2.0 仍可按原计划发布，没有此清理入口。

批准后逐项复核剩余清单、Latest、对应 ID、版本和附件快照。变更即停，已删除项不回滚。断链或超时后按原卡逐项核实，重新清理须重新预览并等待新卡。此操作与本地 `clean_release_cache` 相互独立。
