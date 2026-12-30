# 跨内网信令服务

独立的 `FF.AgentCollaboration.Signaling` 服务签发配对邀请，并通过 WebSocket 转发 WebRTC 的 SDP 和 ICE 信令。工作台的 Agent 授权、收件箱与附件仍由联邦协作处理。

## 分享与加入

在 Agent 标题栏开启「外部协作」，点「分享」。公网或局域网可以直接到达提供方时，选「直接连接」。两端各自在内网时，选「跨内网连接」，把生成的链接交给对方。对方在「＋ Agent → 外部协作 Agent」粘贴链接、填写用途并提交。

两种连接方式并排显示。跨内网连接不可用时，按钮下会显示对应原因，例如缺少 WebRTC 组件或签发密钥。选择可用的连接方式后，工作台才会复制对应链接。

```text
ffcp://203.0.113.10:5190/signal/<roomId>?node=<nodeId>&window=<windowId>&pin=<workbenchFingerprint>&agent=<agent>#<joinCode>.<shareToken>
```

主机和端口指向两端预先配置的信令服务器。工作台先核对服务器地址和 TLS 证书，再提交一次性加入码。`#` 中的 Agent 分享口令由提供方工作台加到链接中，只经 WebRTC 通道交给对端联邦服务使用。两端完成连接后，联邦请求仍走工作台的 HTTPS 和原有授权。

收到申请时，协作信箱显示待审条目。被申请的 Agent 可收到系统通知、提醒用户并打开该申请的确认弹框。用户在弹框内选择同意或拒绝，并配置权限、配额和上传权限。

## 通信与文件

关闭网页后，工作台后台仍可收发。双方加入房间后，信令服务自动提供 STUN 地址和房间专属的临时 TURN 凭据。ICE 优先选择直连，直连受限时可通过内置 TURN 传输。两条路径都承载 WebRTC DataChannel 和两端之间的联邦 TLS。

`send_peer_files` 支持随新消息发送文件，或者凭自己已送达消息的完整 ID 追加附件。工作台弹出授权框，显示发起 Agent、接收者和文件清单。用户可单次授权、永久授权此 Agent，或拒绝。永久授权可在发件 Agent 的外部协作设置撤销，接收方仍需允许上传。

支持 Markdown、TXT、Excel、PowerPoint、常用图片和 ZIP。每批最多 20 个文件，合计最多 20 MiB。Markdown 单文件最多 1 MiB。ZIP 按原文件传输。接收方可在协作信箱下载。已有的任务回信 `replyTo` 仍支持通过 `document` 附上 Markdown。

## 部署

使用 .NET 10 发布 `src/FF.AgentCollaboration.Signaling/FF.AgentCollaboration.Signaling.csproj`。从发布目录启动程序，配置写入该目录的 `appsettings.json`。

```json
{
  "Urls": "https://0.0.0.0:5190",
  "Signaling": {
    "PublicOrigin": "https://203.0.113.10:5190",
    "CertificatePath": "data/signaling.pfx"
  },
  "InternalService": {
    "Key": "替换为部署专用的高熵密钥"
  }
}
```

替换示例公网 IP。用密码管理器生成至少 32 个随机字母和数字作为签发密钥，或在 Windows PowerShell 中生成。

```powershell
$signingBytes = New-Object byte[] 32
$signingRng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
try { $signingRng.GetBytes($signingBytes) } finally { $signingRng.Dispose() }
[BitConverter]::ToString($signingBytes).Replace('-', '')
```

直连 IP 部署使用带 IP SAN 的自签证书，有效期 90 天，剩余 30 天内自动续期并沿用同一密钥。证书文件包含私钥，需要存放在仅服务账户可访问的目录并保留备份。首次启动后，从服务器控制台复制 `FF_SIGNALING_SPKI_SHA256` 后的值，用可信渠道核对这一指纹。

在两端电脑的本机工作台打开「设置 → 协作连接 → 信令服务器」，输入可达的 HTTPS 域名或 IP 地址，可带自定义端口。使用系统信任的 HTTPS 域名时，公钥指纹可留空，工作台校验证书链、域名和有效期。使用 IP 地址或自签证书时填入公钥指纹，可粘贴带 `FF_SIGNALING_SPKI_SHA256` 的整行输出。由工作台签发链接时，再填写服务器的 `InternalService.Key`。只加入的工作台留空即可。点「保存信令设置」，再点「测试信令连接」。

系统 CA 模式下，同一域名的合规证书续期可继续使用既有配对。已通过指纹绑定的设备或协作应保留原指纹。切换地址、指纹或信任模式会改变信令身份，需要重新填写签发密钥并重新配对。

工作台按保存的 HTTPS 地址和端口连接信令，并据此生成邀请链接与远程配对二维码。部署时请选择各端都能访问的地址，并让服务器的 `Signaling:PublicOrigin` 与工作台填写的地址一致。

如果本机 VPN/TUN 返回虚拟 IP 或 DNS 路线不可用，可以在「直连 IP」填写信令服务器实际的 IPv4 或 IPv6 地址。HTTPS 与 WebSocket 使用该 IP 建立本机 TCP 连接，端口和 TLS 域名仍取自「服务地址」。二维码、协作链接和 STUN 地址也继续使用服务地址。若 TUN 仍接管该 IP，请在 VPN 客户端设置直连路由。留空时按系统 DNS 解析，优先尝试 IPv4。

「测试信令连接」会检查 HTTPS 健康接口和证书。设置好本机锁屏码后，在「远程与设备」点击「生成一次性钥匙」。工作台完成 WebSocket 注册后才显示二维码和 `.ffkey`。如果页面提示签发密钥或 WebSocket 转发问题，修正配置后在原处重试。

| 使用场景 | 地址与证书 |
| --- | --- |
| 公网手机扫码 | 建议填写 HTTPS 域名，使用手机系统信任的证书。可以使用自定义 HTTPS 端口。 |
| 内网或自建信令 | 可以填写可达的 HTTPS 域名或 IP，也可指定端口，例如 `https://192.168.1.20:5190`。工作台按配置核对公钥指纹。手机浏览器访问时，仍需要信任该地址的证书。 |

信令设置和 STUN/TURN 配置以加密数据存入 SQLite。Windows 用运行账号的 DPAPI 保护解密密钥，密钥环保存在 `%LOCALAPPDATA%\FF.AgentCollaboration\signaling-keys`。更换电脑或 Windows 账号后，可在新工作台重新填写信令配置。

Windows 工作台发布时自动构建并附带 `plugins/webrtc/FF.AgentCollaboration.WebRtc.exe`。发布机需要安装 Go 1.24 或更高版本，并可在 PATH 中运行 `go`。也可传 `-p:WebRtcBridgeFile=<组件绝对路径>` 使用已构建的组件。请完整解压发布目录。已单独部署组件时，可在 `appsettings.json` 的 `Signaling.BridgeExecutable` 指定路径。

从仓库根目录发布 Windows x64 工作台。

```powershell
dotnet publish src/FF.AgentCollaboration -c Release -r win-x64 --self-contained true
```

升级时请同时更新信令服务和两端工作台，完整复制发布目录（含 WebRTC 组件），再生成新的分享链接。两端只要能访问公网 HTTPS/WebSocket 端口，就可通过该端口建立内置 TURN 通道。UDP STUN 默认使用与公网 HTTPS 相同的端口号，可用 `Signaling:StunPort` 独立指定 UDP 端口。对外开放该 UDP 端口可帮助两端发现公网映射。UDP 受限时仍可走 HTTPS 中继。使用反向代理时需允许 WebSocket 长连接。

内置 TURN 只接收持有房间票据的两端。中继地址位于房间私有的虚拟网络中，文件流量经中继时占用服务器带宽。需要使用已有的其他 STUN/TURN 服务时，可在工作台设置的「其他 STUN / TURN 服务器（可选）」中添加。

使用已有反向代理时，可留空 `CertificatePath`，默认监听 `http://127.0.0.1:5190`，并由同机代理终止 TLS 和转发 WebSocket。工作台使用对外证书按系统 CA 或指纹校验。签发密钥仅配置在受信任的后端，加入方使用房间的一次性码。

### 手机扫码入口与证书续期

手机使用系统信任的公网 HTTPS 证书。将域名指向信令主机，然后按下面示例配置工作台使用的公网地址和独立 UDP 端口。其余信令配置沿用现有值。

```json
{
  "Urls": "http://127.0.0.1:5190",
  "Signaling": {
    "PublicOrigin": "https://ffacp.cn",
    "CertificatePath": "",
    "StunPort": 58231
  }
}
```

公网 TCP 443 可由已有反向代理接管。使用独立 Caddy 实例且 TCP 80 关闭时，可通过 TLS-ALPN-01 在 443 自动签发和续期。生产 `Caddyfile` 示例为：

```caddyfile
{
    auto_https disable_redirects
}

ffacp.cn {
    tls {
        reuse_private_keys
        issuer acme {
            disable_http_challenge
        }
    }
    reverse_proxy 127.0.0.1:5190
}
```

为 Caddy 持久化证书数据目录。示例通过续期复用公钥维持工作台已保存的指纹。计划轮换公钥时，通过可信渠道分发新的 SPKI SHA-256 指纹，再更新工作台的指纹。首次签发后可在信令服务器上读取当前公网证书的公钥指纹。

```bash
set -o pipefail
openssl s_client -connect ffacp.cn:443 -servername ffacp.cn -verify_hostname ffacp.cn -verify_return_error </dev/null |
  openssl x509 -pubkey -noout |
  openssl pkey -pubin -outform DER |
  openssl dgst -sha256
```

切换前通过公网核对 `/api/signaling/v1/status` 返回 204、`/portal` 返回 200、代理可以转发已授权的 WebSocket、UDP 58231 返回 STUN Binding 响应。新工作台使用域名及代理证书的指纹，已绑定设备在新域名下重新配对。并行验证阶段使用独立的监听端口和状态目录，正式切换时确保同一 UDP 端口由一个实例监听。

## 排查分享问题

| 提示 | 处理方式 |
| --- | --- |
| 未配置信令服务器 | 在「设置 → 协作连接 → 信令服务器」保存地址，按证书类型填写公钥指纹。 |
| 缺少 WebRTC 后台组件 | 解压完整工作台发布包，确认组件与工作台程序在同一目录。 |
| 重启工作台后生效 | 组件已就位，重启工作台进程以启用监听。 |
| 生成链接需要签发密钥 | 在发起方填入与信令服务相同的签发密钥。 |
| 信令设置无法解密 | 用当前运行工作台的 Windows 账号重新保存配置。 |
| 测试信令连接失败 | 核对公网 IP、端口、防火墙及 `FF_SIGNALING_SPKI_SHA256` 指纹。 |
| 信令测试通过，申请一直显示正在申请 | 确认双方在线、三端均已升级，信令发布目录含 WebRTC 组件，反向代理允许房间的 `/connect` 和 `/relay` 两个 WebSocket 路径。 |

## 协议

| 方法与路径 | 认证与行为 |
| --- | --- |
| `POST /api/signaling/v1/invitations` | `X-Lx-Service-Key`。发送 `nodeId`、`windowId`、`pin`，返回 `roomId`、`link`、`hostTicket` 和 `expiresAt` |
| `POST /api/signaling/v1/rooms/{roomId}/claim` | 在 `Authorization: Bearer <joinCode>` 中提交一次性加入码，返回来宾 `ticket` 和 `expiresAt` |
| `GET /api/signaling/v1/rooms/{roomId}/connect` | 持 `hostTicket` 或来宾 `ticket` 升级为 WebSocket |
| `GET /api/signaling/v1/rooms/{roomId}/relay` | 持同房间票据建立二进制 WebSocket，承载 TURN/TCP；每个角色同时一条连接 |

首次邀请自签发起有效 15 分钟。每个角色可建立一条连接。双方完成工作台授权后，信令服务保存配对，两端用各自的续接凭据换取短期票据。双方连接时收到 `{"type":"ready"}`，一方断线时另一方收到 `{"type":"peer-offline"}`。重新连齐时由发起方重新协商。

受管信令服务支持在工作台设置中验证维护密钥并应用签名更新。保留配对文件与原信令证书，服务短重启后已登记的两端自动重连。[更新部署](updates.md)

发起方发送 `{"type":"offer","sdp":"…"}`，加入方发送 `{"type":"answer","sdp":"…"}`。协议也支持 `{"type":"ice","candidate":{…}}` 与 `{"type":"ice-complete"}`。房间票据到期后，已经建立的直连和中继连接可继续传输。信令服务重启会断开内置中继，并清除内存中的房间。需要重新配对时，由提供方生成新分享链接。

运行 `tests/check_signaling.ps1 -Dll <信令 DLL>` 可验证邀请与信令。运行 `tests/check_signaling_tls.ps1 -Dll <信令 DLL> -WorkbenchDll <工作台 DLL>` 可验证 TLS 续期及工作台指纹校验。

### 远程工作台与系统浏览器

请使用支持 Service Worker 的系统浏览器。信令只提供门禁页面、Worker 和加密中继。反向代理保留 /portal、/portal/* 和既有 WSS 路径，使用受信任的 HTTPS，保留 WebSocket 升级、CSP 和不缓存策略。不得将工作台业务 API 反代到公网。

门禁页底部可查看备案号。连接时按实际握手、凭证验证和传输协商显示进度。加载工作台时显示实际通道与协商结果。双端 host/prflx 且均为私网、ULA 或链路本地地址显示「内网直连」。全球 IPv6 或 srflx 等非中继路径显示「WebRTC 公网直连」。任一端使用 relay 显示「TURN 中继」。未取得选中候选对显示「未知」。未切换到 RTC 时显示「加密信令通道」。数据通道建立后先做加密往返探测。探测 2.5 秒未通过、发送失败或首屏加载超时，会重新握手并改走加密中继。已绑定设备可点「使用加密中继连接」。

升级到 RTC 后，主电脑继续读取 WSS 以处理控制帧。信令每 10 秒保活，等待响应上限 20 秒。进入工作台后若信令断开，页面显示关闭代码，等待 1.2 秒后自动重连一次，保留草稿，不重发写请求。1006 表示异常关闭，单凭该代码无法确定断线发生在哪一端。

工作台应与同版 WebRTC 组件配套。门禁和宿主都支持分片时才升级到 RTC。每条有序分片最多 15,361 字节，完整密文重组并校验后再交付。升级时延续帧序号，回退重连时使用新密钥和新序号，不重放写请求。

Service Worker 将 /portal/app 及页面资源请求经加密隧道交给当前连接的工作台。共用信令的工作台各自提供前端，更新工作台无需同步更新信令前端包。没有 WebRTC 时使用加密 WSS 中继。若微信等内置浏览器缺少 Service Worker 或禁止注册，请在 Safari、Chrome 或 Edge 中打开并配对。

## 远程语音

门禁创建工作台 iframe 时显式授予 microphone 能力。更新信令静态资源后再重新进入 HTTPS 门禁。浏览器仍需用户同意，主电脑还须在「设置 → 语音助手」允许远程使用并选择小组。配对全控页沿用加密隧道转发语音 WebSocket。服务商密钥只在主电脑使用。信令不代理服务商授权，不新增公网端口。

按住麦克风说话，松手提交，拖出取消。切到连续后点按开始。空格避开输入框和终端，Alt+空格在页面内触发，Esc 挂断。进入后台、撤权或断网会结束通话，通话期间提示音静音。确认卡须本人点击，60 秒后失效。

## 门禁与加载

配对页和加载页底部展示备案号。进入工作台后隐藏备案号行，留出更多操作空间。连接详情在「设置 → 远程与设备」查看。WebRTC 协商宿主最多等 20 秒，页面留 2 秒传输余量。探活仍为 2.5 秒。下载百分比只对应总量已知的当前资源，命中浏览器缓存时可直接进入同步。工作台远程页取得页面编号后立即并行订阅事件与启动首屏。首条事件触发全量校准，之后按修订号同步。旧工作台仍等待首帧。

门禁按有效资源、快照与群聊数据进展续期。页面登记、事件订阅的请求、成功响应头及首块数据，以及 304 校验和页面同步阶段推进各计一次，持续心跳和失败重试不延长等待。连续 30 秒无进展或单次加载累计 180 秒未就绪时，直连回落加密中继。超时显示加载阶段和该阶段的 HTTP 状态，尚无响应时明确提示。宿主断开日志按关联号记录最后活动的 HTTP 请求类别、状态（0 表示无响应头）、已传正文的字节数和自请求开始的毫秒数，不记录路径、参数、凭证或正文。

首页、业务接口和普通路径禁止 HTTP 磁盘缓存（`no-store`）。仅带内容哈希的脚本、样式、WebP、SVG、woff/woff2 完整 GET 成功后按门禁页和标签隔离写入内存（最多 16 MiB / 128 项）并串行持久化至浏览器 `Cache Storage`（`ff-portal-static-v1`，上限 160 项，SW 重启可复用）。未带哈希的 `/vendor/*` 仅保留在内存缓存中，`reload` 强制刷新并覆盖旧条目。安全只读 API（`/api/state`、`/api/topics/{id}/chat`、`/api/engines` 等）通过弱 `ETag / If-None-Match` 在标签页内存中校验复用（按代次隔离，锁屏或页面退役立即清空且阻断晚到回包回填），未变化时返回 `304`（0 字节正文）。静态文件仍来自当前工作台。
