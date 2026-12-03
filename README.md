# FF.AgentCollaboration

当前工作台版本 **Base v1.0.17**。

[下载 Windows x64 和 macOS Intel x64 工作台](https://github.com/1349315448/FF.AgentCollaboration/releases/tag/v1.0.17) · [Linux x64 工作台 v1.0.10](https://github.com/1349315448/FF.AgentCollaboration/releases/tag/v1.0.10) · [Apple Silicon 和信令服务历史下载](https://github.com/1349315448/FF.AgentCollaboration/releases/tag/v1.0.3)

在一个浏览器窗口里，把多位原生 AI 终端（Codex、Claude Code、GitHub Copilot、DeepSeek 等）汇聚到同一间 **2D 办公室工位总览** 中协同工作：你可以让一个 Agent 写代码、另一个 Agent 审查，在同一页查看实时工位状态、群聊交接与文件差异。支持 **6 款可切换男女 Q 版角色形象**、人体工学椅背官方引擎 Logo、空闲看手机与工作中敲键盘帧动画、任务委派时的前台小秘书与成员走廊步行动画，以及不挤压主屏的 **右侧浮层覆盖文件预览抽屉**（支持 22%–90% 宽幅拖动）。工作台可部署到 Windows、Linux 或 macOS，各 CLI 沿用自己的账号、模型和审批方式。

[操作指南](docs/usage.md) · [Agent CLI 手册](docs/agent-cli.md) · [前端 UI 规范](docs/ui-design-system.md)

## 快速开始

| 你拿到的是 | 如何启动 |
| --- | --- |
| Windows 发布包 | 完整解压，双击 `启动工作台.bat`。 |
| Linux / macOS 发布包 | 完整解压，在发布目录运行 `./FF.AgentCollaboration workbench-managed`，浏览器打开控制台打印的地址。 |
| GitHub 源码 | 安装 .NET 10 SDK。Windows 双击 `start-workbench.bat`，Linux 和 macOS 安装 Go 后用下方发布命令。 |

浏览器默认打开 `http://127.0.0.1:5186`。使用期间保持控制台打开，按 `Ctrl+C` 停止。

1. **初始化。** 第一次启动时，选择缓存位置，默认是当前项目根目录。数据库和 `handoffs/` 位于所选目录，话题归档由各项目的知识库管理。
2. **打开项目。** 点左侧「＋ 项目」选择代码目录，再点项目行上的「＋」创建小组，例如「接口联调」。
3. **打开终端。** 在「Agent → 添加 Agent」中取名并选择一个 CLI。按提示登录后，选择新建或恢复会话。只需安装你要用的引擎。

独立部署包包含 .NET 运行时和 WebRTC 组件。Linux 和 macOS 包还包含 Unix PTY 程序，CLI 由你在运行工作台的机器上安装。跨内网协作可部署一套公网信令服务。两端填写服务地址和公钥指纹，分享方另填签发密钥。工作台会自动使用内置 STUN 和 TURN。[信令部署指南](docs/signaling.md#部署)

### 本地发布

发布机需要 .NET 10 SDK 和 Go 1.24 或更高版本。在仓库根目录运行以下命令，按目标电脑替换 `linux-x64`。同时支持 `win-x64`、`linux-arm64`、Apple Silicon 的 `osx-arm64` 和 Intel Mac 的 `osx-x64`。将完整输出目录复制到目标电脑。

```sh
dotnet publish src/FF.AgentCollaboration/FF.AgentCollaboration.csproj -c Release -r linux-x64 --self-contained true
```

工作台发布到固定的 `output/<运行时>/`，同时生成 `output/FF.AgentCollaboration-<运行时>.zip`。例如在上方命令中使用 `-r win-x64`，即可更新 `output/win-x64/` 和 `output/FF.AgentCollaboration-win-x64.zip`。重复发布覆盖同一位置。

从 Windows 复制 Linux 或 macOS 目录后，如文件没有执行权限，在目标电脑执行：

```sh
chmod +x FF.AgentCollaboration FF.AgentCollaboration.Pty plugins/webrtc/FF.AgentCollaboration.WebRtc
./FF.AgentCollaboration workbench
```

工作台按本机 PATH 检测 CLI，也会检查常见用户安装目录。自定义安装可用 `FF_CODEX_EXE`、`FF_CLAUDE_EXE` 等变量指定完整路径。各引擎可用的系统与功能以实际安装的 CLI 版本为准。

## 工作台里可以做什么

| 功能 | 实际用法 |
| --- | --- |
| 2D 办公室工位总览 | 无边界全景 2D 办公室场景，支持拖拽平移、滚轮缩放与「适应画面」。每席工位以 5 层立绘展示成员状态（敲键盘 / 看手机 / 离线空椅）、椅背官方引擎 Logo 和组长小旗子，派发任务与汇报时自动播放前台小秘书和成员的走廊步行动画。 |
| 角色形象与双主题 | 内置 6 款男女 Q 版角色（组长男/女、研发男/女、极客男、设计师女），可在新建 Agent、编辑配置或工位 `⋯` 菜单实时切换；支持跟随系统、暗色「星穹青墨」与浅色「晴空素瓷」主题（同步切换终端配色）。 |
| 多终端协作 | 小组群聊常驻，点击工位或 Agent 进入单窗专注或多窗并排监看原生 CLI，切换小组时后台终端继续运行。 |
| Agent 交接与 CLI | 在群聊输入 `@` 点名收件人、`#` 引用成员，消息下方显示接收、处理、回信与附件状态；内置 `FF.AgentCollaboration agent` 命令行接口供原生 CLI 收发消息与读写知识库。 |
| 浮层预览与 Git 审查 | 右侧文件预览采用浮层覆盖抽屉（不挤压主屏，内侧拖动手柄支持 22%–90% 自由拉宽与一键宽屏），支持图片、视频、Markdown、PDF、Excel、PowerPoint 与代码差异预览，并在「代码模式」直接完成暂存、提交与推送。 |
| 会话与身份 | 双击 Agent 名称或从工位 `⋯` 打开设置，可修改名称、职责、角色形象、启动模型、切换引擎或管理会话。启动模型在下次打开终端时生效。 |
| MCP 与 Skills | 从顶部菜单打开「MCP 管理」或「Skills 管理」，可查看各 CLI 原生配置，也可导入托管工具与技能并选择启用的引擎。 |
| 跨电脑协作 | 在「小组 → 小组合作」邀请整个小组或借调指定 Agent。获准的成员可跨端点名、回信和共享附件，支持直连与后台 WebRTC。 |
| 组队与知识库 | 组长在本话题用 `@全部` 通知成员。成员独立维护任务记录，组长从总计划查看，沉淀资产归档到项目知识库。 |

## 试一次代码审查

在同一小组创建「开发」和「审查」两个 Agent。在群聊输入 `@`，选中「审查」，写清楚要核对什么，再点「发给 1 位」。可粘贴截图或选择文件。

> 把这次接口改动和测试结果发给 @审查，请它检查错误处理，完成后把结论回给我。

选中的 `@Agent` 留在正文的光标位置。消息的「已接收」表示对应 Agent 已领取任务或终端已确认投递。Agent 根据正文判断是否回信，可以把答复发回原群聊。在「小组 → 小组合作」选择同项目的小组及参与成员，或者向外部工作台发出邀请。

## 支持的 CLI

| 引擎 | 命令 | 引擎 | 命令 |
| --- | --- | --- | --- |
| OpenAI Codex | `codex` | 腾讯 CodeBuddy Code | `codebuddy` |
| GitHub Copilot CLI | `copilot` | 千问 Qwen Code | `qwen` |
| Claude Code | `claude` | 智谱 ZCode | `zcode` |
| TRAE CLI 2 | `traecli` | Qoder CLI | `qodercli` |
| OpenCode | `opencode` / `opencode2` | Cursor CLI | `agent` / `cursor-agent` |
| Google Antigravity CLI | `agy` | DeepSeek CLI | `deepseek` |

在「工作台配置 → CLI 引擎」检测安装状态、查看版本和更新方式。会话分支、额度查询等选项按各引擎的支持情况显示。

[图文使用指南](docs/usage.md) · [开发与架构](docs/architecture.md) · [Agent CLI 手册](docs/agent-cli.md) · [前端 UI 规范](docs/ui-design-system.md) · [Agent 协作手册](src/FF.AgentCollaboration/Skills/ff-agent-collab/SKILL.md)

项目自有代码采用 [Apache License 2.0](LICENSE)，第三方组件保留各自许可。
