# 工作台命令与事实

工作台内部 `ff:*` 派发点为零。操作由所属模块提供一个接收者，`request` 同步返回是否接收。未挂载、目标不匹配或业务拒绝时返回 `false`，不回退到 DOM 再发一次。`true` 只表示接收，实际视图、语音落稿、服务端投递仍各自等回执。事实可以有多个订阅者，无业务返回。`store/channel.ts` 仅提供独立的命令和订阅构件，没有字符串路由表。

## 外部输入

|事件|发送方|接收方|作用域与语义|同步返回|释放时机|
|---|---|---|---|---|---|
|ff:portal-resync|src/FF.AgentCollaboration.Signaling/PortalAssets/client.js|workbenchPage.ts|仅远程复用 iframe，原页号重接 SSE 一次，再通知 workbench.js 重同步|无|页面退役或销毁|

这条由独立部署的门禁发送。工作台只监听，不转发 DOM 事件。新连接先关闭旧流，旧流回调不得生效。重连保留草稿。事件登记不能为前端新增派发放行。

## 已迁移的 25 项

下列为原事件短名，统一省略 `ff:`。除页面常驻订阅外，组件在卸载或依赖变化时释放。命令旧实例解绑不影响新实例。

|原名|发起方|接收方与作用域|现在的行为|
|---|---|---|---|
|layout-changed|layout.js|没有订阅者|移除五处空派发，保留原布局、滚动与动画|
|mobile-surface|topics.js、voiceViews|App|mobileSurfaceCommand，只接收四种合法页面|
|inspector-section、locate-file、open-document、open-chat-files|MailDetail、预览链接、附件、Markdown、确认卡、voiceViews|InspectorShell 当前视图|openInspectorView 接受后才通知 useConfirmationBatches，文档需同组，知识库保留本地限制|
|task-workspaces-changed|create.js|gitWorkspace 当前组|任务目录变化事实，释放时中止请求|
|agent-config、new-agent|session-history.js、create.js|AgentConfigDialog、NewAgentDialog|按窗口 ID 或表单实例接收|
|agent-focused|layout.js|gitWorkspace|仅跟随相同小组的工作目录|
|confirm-topic-leader、group-collaboration、team-proposal|TopicLeaderButton、permanentGroups、TopicActions|对应对话框|分别确认组长、定位协作、展示待处理提案。沿用原权限和提交入口|
|pane-insert、pane-open-files|files.js、mentions.js、shortcuts.js、PaneComposer|所属窗格的编辑区和 pane.js|按元素隔离，拒绝失联窗格，不回退向终端写入|
|terminal-view|AgentPane|pane.js 当前窗格|下一帧适配、按原条件滚底、聚焦，销毁窗格时释放|
|voice-layout、voice-settings、voice-stop|ChatComposer、VoiceSettings|VoiceControl、voiceSession|布局变化与配置已保存为事实，停止只针对当前通话，结束解绑|
|state-changed|workbenchPage|workbench.js、GroupChat、RemoteDeviceSettings、RemoteAccessStatus|连续修订按范围与小组更新，缺口或旧格式回全量|
|recover-drafts、page-retired|workbenchPage|workspaceFiles、manualDraft，再到 API、工作台、话题、语音、工位动画|一次性退役。先把未保存文字写入本页临时文档，再释放资源。动画按 AbortSignal 解绑|
|privacy-locked、privacy-unlocked|workbenchPage|API、GroupChat、VoiceControl、main|锁屏先清缓存、标记群聊并停麦，再同步卸载。解锁沿用原刷新规则|
|portal-resync|独立门禁|workbenchPage、workbench.js|见外部输入，页内仅用类型化事实|

## 已迁移的单接收者命令

原 `ff:open-settings` 移至 `web/src/store/settingsActivity.ts`，不再监听或派发 DOM 事件。`TopBar.tsx` 和 `voiceViews.ts` 调用 `openSettings()`，`RemoteAccessStatus.tsx` 调用 `openSettings("devices")` 直达远程与设备。`SettingsDrawer.tsx` 在当前页面挂载时注册唯一接收者，布局切换时重绑，卸载释放。普通打开保留当前已打开的分类。未挂载或目标无效返回 `false`，`true` 仅表示接收，语音仍需核实视图可见。

聊天命令由 `services/chatCommands.ts` 交给当前小组唯一的 `ChatComposer`，挂载时绑定，换组或卸载时释放。旧接收者的清理不会解绑新实例。下列旧派发点均已移除，无双发或旧事件回退。

- `navigation.openChatRecipient` 等切组后调用 `recipient`（原 `ff:chat-recipient`）。`ChatThread` 调用 `reply`、`followup`、`dispatch`、`reedit`（原 `ff:chat-reply`、`ff:chat-followup`、`ff:chat-dispatch-compose`、`ff:chat-reedit-ready`）。`ChatForwardDialog` 与 `ChatThread` 调用 `forward`（原 `ff:chat-forward-compose`）。
- 同步布尔值只表示接收或拒绝。话题不符、不可写或接收者已释放时拒绝。组词或投递时不覆盖草稿，重编仅登记入口。语音仍等实际落稿与焦点回执，发送仍等原请求的服务端入列回执。
- `GroupChat` 经 `navigation.playChatFlight` 单向调用页面启动时绑定的 `activity.flyMessage`（原 `ff:chat-flight`）。仅触发本页动画，无返回值或全局事件监听。
