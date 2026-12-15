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

发布时复用 `output/.release-work/`。正式安装目录使用 `output/<运行时>/`，压缩包使用固定文件名。Windows 使用 ZIP，macOS 和 Linux 使用 tar.gz。每次核验后覆盖上一份。待签清单保留到发布完成。公开下载和验签通过后，清理本批构建中间件和临时备份。本地发布记录只保留提交、校验摘要及 GitHub Release 链接。共享缓存和发布凭据独立保管。

## 工作台离线签名

在五个原包上先制作离线签名。以下以 1.1.1 为例。脚本默认使用仓库根的 output 和 docs/update-public.pem，可用第三、第四参数指定。

- 执行 `node scripts/offline-update.mjs prepare 1.1.1`。使用返回的 payloadPath、expectedSha256 和版本发起一次 release_sign 卡，说明用途为离线包。结果位于 `output/.release-work/offline/1.1.1/ff-acp-update.json`。
- 签署后执行 `node scripts/offline-update.mjs embed 1.1.1`，再执行 `node scripts/offline-update.mjs verify 1.1.1`。确认五包均通过。勿重新压缩。重建原包须重新签署。
- 继续以下在线签署流程。在线签名覆盖嵌入离线签名后的完整文件，沿用原五个下载地址。

## 生成发布清单

发布机为每个目标系统和架构打好自包含包。Windows 使用 ZIP，Linux 和 macOS 使用带执行权限的 tar.gz。清单版本需要和包内应用版本一致。清单中的 `notes` 字段会直接展示在工作台更新弹窗内，须与 GitHub Release 更新说明一并使用简洁、用户可读的**中文**撰写。发布可共用一份清单，`assets` 逐项填写程序和架构。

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

信令包的 `product` 为 `signaling`。常用 `rid` 为 `win-x64`、`linux-x64`、`linux-arm64`、`osx-x64`、`osx-arm64`。将 `file` 路径相对于清单输入文件存放。

```sh
python scripts/sign_update.py release-input.json /secure/path/release-private.pem ff-acp-update.json
```

上传清单和它列出的发布包。签名私钥存放于发布环境。客户端通过配置的公钥验证清单，并校验下载包的 SHA-256。内部开发可使用独立 HTTPS 发布渠道和独立签名密钥。

## 运维插件

使用「设置 → 插件管理」分别导入 `ff-workbench-release-1.0.1.zip` 和 `ff-signaling-updater-1.0.1.zip`，在协作平台项目启用并只授权负责运维的窗口。窗口需要开启「允许使用密钥」，同时安装 Node.js 18 或更新版本。源码构建入口是 `python scripts/package_ops_plugins.py`，输出位于 `output/plugins/`。

- **工作台版本发布**设置发布仓库与验签公钥，从群聊密钥卡填 GitHub Fine-grained Token。发布目录固定复用，五平台包沿用原文件名，`release-input.json` 原地更新。中文说明随载荷签署。运维 Agent 收到用户签署和发布授权后上传草稿，核对服务器摘要后公开，再实测下载和验签。历史发布目录与构建缓存可通过 `clean_release_cache` 预览和清理。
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
