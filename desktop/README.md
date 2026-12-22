# FF 工作台桌面预览 M1

从系统菜单启动。再次打开会显示并聚焦已有窗口。点关闭隐藏到托盘，Agent 继续运行。托盘菜单提供「显示窗口」和「彻底退出」。托盘初始化失败时保留原生窗口关闭行为。Windows 通过 DWM 跟随系统深浅色，旧系统不支持时保留系统标题栏。其他平台使用原生标题栏。

首次启动可选择新建，或选择包含 workbench.sqlite 的旧缓存目录。先退出使用旧目录的工作台，数据按原目录使用，不复制。若检测到 M0 默认 data 库则直接复用。宿主获取数据库独占锁后保存独立 desktop-location.json，后续由工作台设置管理目录。

首次将 host/ 资源复制到应用本地数据目录 cn.ffacp.workbench.preview/managed-host。保留 M0 的 host 作为独立预览目录，不搬运旧二进制。后续重开沿用 managed-host 和其 .ff-updates，继续由 workbench-managed 验签、切换与回滚。不要将运行过的目录打回安装包。

优先监听 127.0.0.1 的 15186，端口占用时由系统分配。仅导航至当前子进程 FF_WORKBENCH 就绪行指定的回环地址，不复用其他服务。启动时等待地址最多 60 秒。对话和命令不会作为通知内容传递。宿主仅向桌面管道发送审批、异常停工、完成三类标记，连续同类通知抑制 2 秒。系统是否显示横幅取决于桌面通知设置。

群聊、平台终端对话和安装指南打开网页时（同窗或新窗），桌面端将 HTTP(S) 外链交给系统默认浏览器。主窗口留在工作台，不创建额外 WebView。启动页、工作台自身地址、带用户名或密码的网址及其他协议均不外发。旧桌面壳需要单独更新，仅更新受管宿主无法替换桌面端的打开逻辑。

桌面端下载附件、导出 workbench.ffkey 时，系统会提示选择保存位置。取消不保存。只接受当前受管工作台和它生成的 Blob，拒绝可执行文件等危险类型。请在一分钟内选好钥匙保存位置，超时后可重新导出。另存为只授权这次下载，不向网页开放文件写入接口。

更新桌面壳前，从托盘选择「彻底退出」，等待窗口和托盘图标消失再覆盖安装。保留原用户数据目录、desktop-location.json、workbench.sqlite 和 managed-host。沿用应用标识 cn.ffacp.workbench.preview。

彻底退出时窗口显示关闭进度，退出菜单禁用，后台线程通过子进程标准输入请求停止，父端关闭也触发停机。等待最多 8 秒后清理本次 Windows Job 或 Unix 私有进程组。未开放 HTTP 退出接口。安装包验收时还需检查重复打开、托盘关闭后任务不中断、退出无残留、三类系统通知、旧库占用、端口占用、热更新与失败回滚。Linux 需验证目标桌面环境支持托盘指示器。

## 构建

使用干净检出目录。安装 [Tauri 平台依赖](https://v2.tauri.app/start/prerequisites/)、rustup、Node 22、.NET 10、Go（版本见 WebRtc/go.mod）。从仓库根执行 Windows 示例。

```sh
npm ci --prefix web
npm --prefix web run build
dotnet publish src/FF.AgentCollaboration/FF.AgentCollaboration.csproj -c Release -r win-x64 --self-contained true -o desktop/src-tauri/host
cd desktop
npm ci
npm run icons
cargo test --release --manifest-path src-tauri/Cargo.toml
npm run build -- --bundles nsis
```

在 macOS ARM64 用 osx-arm64 和 dmg，在 Linux x64 用 linux-x64 和 deb。安装包位于 `desktop/src-tauri/target/release/bundle/`。只把干净的发布输出放入 host，目录会完整进入安装包。

工作流 Desktop M1 仅手动运行。三个作业独立构建，产物保留 7 天，不创建 Release。首次成功解析依赖后应审查并保留 Cargo.lock。

## Windows 运行检查

在仓库根使用上述隔离发布目录和 Python 3。

```sh
python tests/check_desktop_m1.py desktop/src-tauri/host/FF.AgentCollaboration.dll
python tests/check_platform_drivers.py desktop/src-tauri/host/FF.AgentCollaboration.dll --mcp-ask
dotnet build desktop/checks/windows/Probe.csproj -c Release
python desktop/checks/windows/run.py desktop/src-tauri/host/FF.AgentCollaboration.exe dotnet desktop/checks/windows/bin/Release/net10.0-windows/Probe.dll
```

脚本复制宿主到临时目录，用独立用户数据和随机端口启动。WebView2 检查 xterm 中文缓冲区、CDP 中文组合输入、SSE 修订递增、模拟粘贴和剪贴板 API、中文附件上传回读、CSP 拦截内联脚本。六项均为 true 才通过。进程失败时保留退出码。

## 安装包验收

在 Windows WebView2、macOS WKWebView、Linux WebKitGTK 各检查一次，记录系统、内核版本和失败日志。

1. 首次启动和重开均能加载本机工作台。核对宿主与数据目录、随机端口、关闭后进程残留。
2. 真终端刷新和缩放无错位。中文输入法选词后只上屏一次，回车不误发。
3. 另一页面发消息后当前页经 SSE 更新。断线恢复后不丢消息。
4. 手动复制粘贴多行中文，验证系统权限。通过文件选择器和拖放各上传一次，下载比对字节。
5. 核查工作台 CSP 生效、正常资源加载、外站无法接管主窗口。单独的内核探针不能代替安装包实测。
6. 点击群聊中的命名链接、终端对话中的网址和安装指南，核对默认浏览器各打开一次准确地址，工作台不跳转。附件仍可下载，项目文件仍在工作台定位。
