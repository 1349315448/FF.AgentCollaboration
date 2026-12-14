# FF 工作台桌面预览 M0

本阶段验证三端打包、本机托管和浏览器内核。入口是 `src-tauri/src/main.rs`。仅允许引导页和本次子进程上报的回环地址，不向工作台开放原生命令或弹窗。

首次启动将安装资源 `host/` 复制到应用本地数据目录 `cn.ffacp.workbench.preview/host`，工作数据放在同级 `data/`。已有宿主目录不会被覆盖。更换种子包验证时请用新的测试账户。请勿复制生产库或同时启动多个预览实例。

壳调用 `workbench-managed <data> --fixed-data-dir --loopback-only --port 0`。只认子进程 stdout 的 `FF_WORKBENCH http://127.0.0.1:<port>`，首次等待 60 秒，收到新地址后重新导航。退出时清理本次 Windows Job 或 Unix 进程组。动态端口会改变浏览器存储来源。单实例、托盘、优雅退出、端口持久化和远程接入留待后续。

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

工作流 Desktop M0 仅手动运行。三个作业独立构建，产物保留 7 天，不创建 Release。首次成功解析依赖后应审查并保留 Cargo.lock。

## Windows 运行检查

在仓库根使用上述隔离发布目录和 Python 3。

```sh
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
