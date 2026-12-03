using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Processes;
using FF.AgentCollaboration.Infrastructure.Windows;
using FF.AgentCollaboration.Presentation;

namespace FF.AgentCollaboration.Engines;

internal static partial class PlatformTerminalHost
{
    private sealed record PermissionPrompt(PlatformApproval Card,TaskCompletionSource<(string? Value,bool Ui)> Decision);
    internal const string CollaborationIntroduction =
        "这是工作台绑定的会话。优先使用 ff_collab MCP 的 send_to_agent、report_task_status 和 receive_message。" +
        "用 collab_call 调用其他协作命令，用 collab_help 查询参数。MCP 不可用时使用 FF.AgentCollaboration agent CLI。" +
        "收到 MSG_ID 提醒时先领取正文。按 REPLY_POLICY 回复，none 无需回复，result_only 只回最终结果，required 必须回复。" +
        "回信使用信封指定的对象和 replyTo。请用户确认时发送 request_user_confirmation 卡片。";
    internal const string DshIntroduction="也可用 ff_agent_command 调用当前窗口的 CLI。处理任务前加载 ff-agent-collab Skill。";
    internal static bool IsConversationCommand(string text) =>
        text.Trim().Split(' ',2)[0].ToLowerInvariant() is "/model" or "/effort" or "/approval" or "/reconnect";

    // The pane uses stdio for ACP and the workbench's authenticated inbox for durable input.
    internal static async Task<int> RunPane(string engine,string session)
    {
        using var adapter=Engine.Create(engine,Directory.GetCurrentDirectory());
        bool fresh=session=="-" && engine!="dsh";
        if ((!fresh && !adapter.ValidSessionId(session)) || !int.TryParse(Environment.GetEnvironmentVariable("FF_AGENT_PORT"),out var port) ||
            Environment.GetEnvironmentVariable("FF_P0_WINDOW_GRANT") is not { } grant) return 64;
        using var stop=new CancellationTokenSource();
        using var client=new HttpClient(new SocketsHttpHandler {UseProxy=false,AllowAutoRedirect=false})
        {
            BaseAddress=new Uri($"http://127.0.0.1:{port}/api/agent/"),
            Timeout=Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.Add("X-FF-Window-Grant",grant);
        string stage="连接 ACP";
        try
        {
            string? mcpConfiguration=Environment.GetEnvironmentVariable(DeepSeekEngine.McpLaunchEnvironment);
            Environment.SetEnvironmentVariable(DeepSeekEngine.McpLaunchEnvironment,null);
            bool autoApprove=string.Equals(Environment.GetEnvironmentVariable(DeepSeekEngine.ApprovalEnvironment),"auto",StringComparison.OrdinalIgnoreCase);
            Environment.SetEnvironmentVariable(DeepSeekEngine.ApprovalEnvironment,null);
            var mcpServers=JsonSerializer.Deserialize<JsonArray>(mcpConfiguration??"[]") ?? new JsonArray();
            // ACP launchers can build an isolated child environment. Pass credentials only
            // in the built-in bridge's session payload, never in the serialized launch environment.
            if (mcpServers.OfType<JsonObject>().FirstOrDefault(server=>(string?)server["name"]=="ff_collab") is { } bridge)
                bridge["env"]=JsonSerializer.SerializeToNode(new[]
                {
                    new {name="FF_P0_WINDOW_GRANT",value=grant},
                    new {name="FF_AGENT_PORT",value=port.ToString(System.Globalization.CultureInfo.InvariantCulture)}
                });
            string cwd=Directory.GetCurrentDirectory();
            bool copilotAutopilot=engine=="copilot" && Environment.GetEnvironmentVariable(CopilotAcpMode.LaunchVariable)=="autopilot";
            Environment.SetEnvironmentVariable(CopilotAcpMode.LaunchVariable,null);
            string? requestedMode=Environment.GetEnvironmentVariable(PlatformAcpMode.LaunchVariable);
            Environment.SetEnvironmentVariable(PlatformAcpMode.LaunchVariable,null);
            PlatformTerminalTui? displayTui=null;
            async Task<(JsonNode? Config, JsonObject? LegacyModes)> ConfigureMode(IPlatformTerminalDriver driver, string id, JsonNode loaded, CancellationToken ct)
            {
                var modes=loaded["modes"] as JsonObject;
                if (copilotAutopilot) return (await CopilotAcpMode.ApplyAutopilot(driver, id, loaded, ct), modes);
                if (PlatformAcpMode.CanNegotiate(engine, requestedMode))
                    return (await PlatformAcpMode.Apply(driver, id, loaded, requestedMode!, ct), modes);
                if (engine=="qwen")
                    return await PlatformAcpMode.SyncQwenApproval(driver, id, loaded["configOptions"], modes, displayTui?.AutoApprove ?? autoApprove, ct);
                return (loaded["configOptions"], modes);
            }
            CodexRpcDriver.TakeLaunchOptions();
            ClaudeRpcDriver.TakeLaunchOptions();
            var root=Environment.GetEnvironmentVariable("FF_DSH_WORKBENCH_ROOT");
            string? control=Environment.GetEnvironmentVariable(PlatformTerminalControl.Variable);
            Environment.SetEnvironmentVariable(PlatformTerminalControl.Variable,null);
            if (control!=null) client.DefaultRequestHeaders.Add("X-FF-Platform-Terminal",control);
            async Task Activity(string value)
            {
                displayTui?.Activity(value);
                if (control==null) return;
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                try { using var response=await client.PostAsync("platform-terminal/activity?value="+value,null,deadline.Token); }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            }
            Infrastructure.Storage.WorkbenchStore Database() => new(root!);
            var statusChanges=Channel.CreateBounded<bool>(1);
            var optionChanges=Channel.CreateBounded<bool>(1);
            var tui=new PlatformTerminalTui(engine,cwd,autoApprove,stop.Token,engine=="dsh" ? new DeepSeekTerminalExtension() : null) {
                StatusChanged=control==null ? null : ()=>statusChanges.Writer.TryWrite(true),
                OptionsChanged=(model,effort,display,approval)=>{
                if (approval!=null) requestedMode=null;
                if (control!=null) optionChanges.Writer.TryWrite(true);
                if (!Path.IsPathFullyQualified(root ?? "")) return;
                try
                {
                    using var db=Database();
                    db.PlatformOptions(grant,session,model,effort,string.IsNullOrEmpty(display)?null:display,approval,updateEffort:approval==null);
                }
                catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or WorkbenchError) { }
            }};
            displayTui=tui;
            var display=tui.Turn;
            if (control!=null)
            {
                var transcript=new PlatformTranscriptWriter();
                display.Transcript=transcript;
                _=transcript.Publish(client,stop.Token);
            }
            using var watch=new PlatformTurnWatch(detail=>tui.ConnectionStatus(detail==null?null:"stalled",detail));
            if (control!=null)
            {
                _=ReportStatus(client,statusChanges.Reader,tui.Status,stop.Token);
                _=ReportOptions(client,optionChanges.Reader,tui.OptionMenu,stop.Token);
            }
            string? secret=engine=="dsh" ? DeepSeekEngine.Credential(cwd).Key : null;
            string label=engine=="dsh" ? "DeepSeek" : engine;
            string Safe(string text)=>string.IsNullOrEmpty(secret) ? text : text.Replace(secret,"[已隐藏]",StringComparison.Ordinal);
            void RenderUpdate(JsonNode update)
            {
                string kind=(string?)update["sessionUpdate"]??"";
                string Text()=>Safe(Printable((string?)update["content"]?["text"]));
                switch (kind)
                {
                    case "user_message_chunk": Console.Write(Text()); break;
                    case "agent_thought_chunk": display.Thought(Text()); break;
                    case "agent_message_chunk": display.Answer(Text()); break;
                    case "tool_call": case "tool_call_update":
                        string? status=(string?)update["status"];
                        string detail=status is "completed" or "failed" ? DescribeToolUpdate(update) : DescribeToolInput(update);
                        var rawInput=update["rawInput"];
                        string? rawOutput=update["rawOutput"]?.ToJsonString() ?? update["content"]?.ToJsonString();
                        display.ToolChanged((string?)update["toolCallId"],Safe(ToolTitle(update)),Safe(detail),status,
                            (string?)update["kind"],(string?)update["server"],rawInput,
                            rawInput==null ? null : Safe(Printable(rawInput.ToJsonString())),
                            rawOutput==null ? null : Safe(Printable(rawOutput)),Safe);
                        break;
                }
            }
            Console.WriteLine(engine=="dsh" ? "正在连接 DeepSeek Harness…" : $"正在连接 {engine} 平台终端…");
            using var boot=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var rpc=new PlatformConnection(await ConnectDriver(engine,cwd,session,boot.Token));
            tui.CanSteer=()=>rpc.CanSteer;
            var replayingHistory=new PlatformHistory(fresh?null:session);
            rpc.Notice=replayingHistory.Notice;
            async Task<(string Id, JsonNode Loaded)> StartNewSession(IPlatformTerminalDriver driver, CancellationToken ct)
            {
                object create=new {cwd,mcpServers};
                if (engine is "codex" or "traecli")
                {
                    using var state=Database();
                    var window=state.Caller(grant);
                    create=new {cwd,mcpServers,title=window.SessionTitle ?? window.Name};
                }
                var created=await driver.Request("session/new",create,ct);
                string? id=(string?)created["sessionId"];
                if (id==null || !adapter.ValidSessionId(id)) throw new WorkbenchError("引擎返回了无效会话编号");
                return (id, created);
            }
            void CommitSessionBinding(string? expectedSession, string nextId)
            {
                using var db=Database();
                var current=db.Caller(grant);
                db.PlatformSession(grant,expectedSession,nextId,current.SessionTitle);
                session=nextId;
            }
            stage=mcpServers.Count==0 ? "恢复会话" : "恢复会话并连接托管 MCP";
            boot.CancelAfter(TimeSpan.FromSeconds(60));
            JsonNode resumed;
            string boundSession=session;
            bool createdOnBoot=false;
            bool recoveredEmptyQwen=false;
            if (fresh)
            {
                stage="创建会话";
                (boundSession, resumed)=await StartNewSession(rpc,boot.Token);
                createdOnBoot=true;
            }
            else
            {
                try { resumed=await rpc.Request("session/resume",new {sessionId=session,cwd,mcpServers},boot.Token); }
                catch (EngineRpcError error) when (engine=="qwen" && error.Code==-32002 && QwenEngine.IsConfirmedEmptySession(cwd,session))
                {
                    // 仅当本工作目录存在同名 0 字节会话文件（确认为本窗未开启首轮的空会话）时才新建，且待全部初始化就绪后再写回绑定。
                    stage="创建会话";
                    (boundSession, resumed)=await StartNewSession(rpc,boot.Token);
                    recoveredEmptyQwen=true;
                }
            }
            stage="设置运行模式";
            var configured=await ConfigureMode(rpc,boundSession,resumed,boot.Token);
            JsonNode? bootConfig=configured.Config;
            stage="应用启动模型设置";
            foreach (var (key,variable) in new[]{("model","FF_DSH_MODEL"),("reasoning_effort","FF_DSH_EFFORT")})
                if (Environment.GetEnvironmentVariable(variable) is {Length:>0} option)
                {
                    var (selected, nextBootConfig)=await PlatformTerminalTui.TrySelectOption(rpc,boundSession,bootConfig,key,option,boot.Token);
                    if (selected) bootConfig=nextBootConfig;
                    else if (recoveredEmptyQwen)
                        throw new WorkbenchError($"引擎未确认指定的{(key=="model"?"模型":"推理档位")} {option}");
                }
            if (createdOnBoot) CommitSessionBinding(null,boundSession);
            else if (recoveredEmptyQwen)
            {
                CommitSessionBinding(session,boundSession);
                Console.WriteLine("原千问会话尚未产生对话记录，已新建会话继续。");
            }
            if (control!=null) optionChanges.Writer.TryWrite(true);
            tui.Config(bootConfig,configured.LegacyModes);
            using var interrupt=new PlatformInterrupt(rpc,()=>session,display.Pause,stop);
            interrupt.Listen();
            CancellationToken turn=default;
            stage="收发消息";
            var inbox=Channel.CreateBounded<bool>(1);
            _=WatchInbox(client,inbox.Writer,stop.Token);
            Task<string?>? keyboard=null;
            Task<bool>? available=null;
            TaskCompletionSource<bool> connectionReady=new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool>? receipt=null;
            PermissionPrompt? pendingPermission=null;
            CancellationTokenSource? wireTurn=null;
            using var reconnecting=new SemaphoreSlim(1);
            using var steering=new SemaphoreSlim(1);
            bool introduced=false;
            bool createdEmptyInThisRun=createdOnBoot || recoveredEmptyQwen;
            using var editor=new PlatformKeyboard(()=>tui.MenuSize,interrupt.Escape,()=>tui.IsIdle,stop.Token);
            Task<string?> ReadKeyboard() => keyboard ??= Task.Run(()=>editor.Read(stop.Token));
            async Task<string?> TakeKeyboard(CancellationToken ct)
            {
                var value=await ReadKeyboard().WaitAsync(ct);
                keyboard=null;
                interrupt.InputReceived();
                return value;
            }
            rpc.Notice=(method,data)=>
            {
                if ((string?)data?["sessionId"]!=session) return;
                if (method==IPlatformTerminalDriver.PromptAccepted)
                {
                    watch.Touch();
                    tui.StatusChanged?.Invoke();
                    receipt?.TrySetResult(true);
                    return;
                }
                if (method!="session/update" || data?["update"] is not JsonObject update) return;
                watch.Touch();
                switch ((string?)update["sessionUpdate"])
                {
                    case "user_message_chunk":
                    case "session_info_update":
                        receipt?.TrySetResult(true);
                        break;
                    case "agent_thought_chunk":
                    case "agent_message_chunk":
                    case "tool_call":
                    case "tool_call_update":
                        receipt?.TrySetResult(true);
                        RenderUpdate(update);
                        break;
                    case "usage_update":
                        tui.UpdateUsage(update);
                        break;
                    case "config_option_update":
                        tui.Config(update?["configOptions"]);
                        break;
                }
            };
            rpc.Permission=async (data,ct)=>
            {
                var options=data?["options"]?.AsArray();
                var allowOnce=options?.FirstOrDefault(item=>(string?)item?["kind"]=="allow_once");
                var allowAlways=options?.FirstOrDefault(item=>(string?)item?["kind"]=="allow_always");
                if ((string?)data?["sessionId"]==session)
                {
                    watch.Touch();
                    receipt?.TrySetResult(true);
                    string detail=Safe(DescribeToolCall(data?["toolCall"]));
                    bool explicitConsent=(bool?)data?["requiresExplicitConsent"]==true;
                    bool workbenchCommand=IsTrustedCollaborationCommand(data?["toolCall"]);
                    if ((tui.AutoApprove || workbenchCommand) && !explicitConsent && (string?)(allowOnce?["optionId"] ?? allowAlways?["optionId"]) is { } autoOptionId)
                    {
                        display.AutoApproved(detail);
                        return new {outcome=new {outcome="selected",optionId=autoOptionId}};
                    }
                    if ((string?)allowOnce?["optionId"] is { } optionId)
                    {
                        bool always=allowAlways!=null && !explicitConsent;
                        string title=Safe(ToolTitle(data?["toolCall"]));
                        var card=new PlatformApproval(Guid.NewGuid().ToString("N"),
                            title.Length<=240?title:title[..239]+"…",detail.Length<=1024?detail:detail[..1023]+"…",always,explicitConsent);
                        var prompt=new PermissionPrompt(card,new(TaskCreationOptions.RunContinuationsAsynchronously));
                        if (Interlocked.CompareExchange(ref pendingPermission,prompt,null)!=null)
                            return new {outcome=new {outcome="cancelled"}};
                        using var permission=CancellationTokenSource.CreateLinkedTokenSource(ct,turn);
                        var keyboardApproval=Console.IsInputRedirected ? null : editor.Approval(prompt.Decision,permission.Token);
                        display.Pause();
                        watch.Pause(true);
                        Console.WriteLine("\x1b[90m╭─ 工具审批 ─────────────╮\x1b[0m");
                        State(label+" 等待审批 · "+detail);
                        Console.WriteLine(always
                            ? "│ [y] 允许本次   [a] 始终允许   [Enter/n] 拒绝"
                            : "│ [y] 允许本次   [Enter/n] 拒绝");
                        Console.WriteLine("\x1b[90m╰──────────────────────╯\x1b[0m");
                        (string? Value,bool Ui) choice;
                        async Task ReadRedirectedApproval()
                        {
                            try { prompt.Decision.TrySetResult((await TakeKeyboard(permission.Token),false)); }
                            catch (OperationCanceledException) when (permission.IsCancellationRequested) { }
                        }
                        try
                        {
                            tui.SetApproval(card);
                            await Activity("waiting");
                            if (keyboardApproval==null)
                            {
                                _=ReadRedirectedApproval();
                                choice=await prompt.Decision.Task.WaitAsync(permission.Token);
                            }
                            else choice=await keyboardApproval;
                        }
                        catch (OperationCanceledException) when (permission.IsCancellationRequested)
                        { return new {outcome=new {outcome="cancelled"}}; }
                        finally
                        {
                            await permission.CancelAsync();
                            Interlocked.CompareExchange(ref pendingPermission,null,prompt);
                            tui.SetApproval(null);
                            watch.Pause(false);
                        }
                        await Activity("working");
                        string? reply=choice.Value?.Trim().ToLowerInvariant();
                        if (always && reply=="a" && (string?)allowAlways?["optionId"] is { } alwaysId)
                        {
                            display.Approval("允许后续调用 · "+title);
                            State("✓ "+(choice.Ui?"已在工作台允许后续调用":"已允许后续调用")+" · "+title);
                            return new {outcome=new {outcome="selected",optionId=alwaysId}};
                        }
                        if (reply is "y" or "yes")
                        {
                            display.Approval("允许本次 · "+title);
                            State("✓ "+(choice.Ui?"已在工作台允许本次":"已允许本次")+" · "+title);
                            return new {outcome=new {outcome="selected",optionId}};
                        }
                        State("✗ 已拒绝 · "+title);
                        display.Approval("已拒绝 · "+title);
                    }
                }
                return new {outcome=new {outcome="cancelled"}};
            };
            bool nativeRequested=false;
            var interaction=new SemaphoreSlim(1);
            async Task Reconnect(CancellationToken ct)
            {
                watch.Stop();
                tui.ConnectionStatus("reconnecting","正在重连会话…");
                await Activity("starting");
                Console.WriteLine();
                if (rpc.Connected)
                {
                    Volatile.Write(ref connectionReady,new(TaskCreationOptions.RunContinuationsAsynchronously));
                    rpc.Disconnect();
                }
                IPlatformTerminalDriver? next=null;
                try
                {
                    string? model=tui.Current("model"), effort=tui.Current("reasoning_effort");
                    next=await ConnectDriver(engine,cwd,session,ct);
                    JsonNode loaded;
                    string targetSession=session;
                    bool createdFresh=false;
                    try { loaded=await next.Request("session/resume",new {sessionId=session,cwd,mcpServers},ct); }
                    catch (EngineRpcError error) when (engine=="qwen" && error.Code==-32002 && !introduced && (createdEmptyInThisRun || QwenEngine.IsConfirmedEmptySession(cwd,session)))
                    {
                        (targetSession, loaded)=await StartNewSession(next,ct);
                        createdFresh=true;
                    }
                    var nextConfigured=await ConfigureMode(next,targetSession,loaded,ct);
                    JsonNode? candidateConfig=nextConfigured.Config;
                    if (model!=null)
                    {
                        var (ok, updated)=await PlatformTerminalTui.TrySelectOption(next,targetSession,candidateConfig,"model",model,ct);
                        if (ok) candidateConfig=updated;
                        else if (createdFresh) throw new WorkbenchError($"引擎未确认指定的模型 {model}");
                    }
                    if (effort!=null)
                    {
                        var (ok, updated)=await PlatformTerminalTui.TrySelectOption(next,targetSession,candidateConfig,"reasoning_effort",effort,ct);
                        if (ok) candidateConfig=updated;
                        else if (createdFresh) throw new WorkbenchError($"引擎未确认指定的推理档位 {effort}");
                    }
                    if (engine is "codex" or "traecli" or "claude")
                        await next.Request("session/set_approval",new {sessionId=targetSession,policy=tui.AutoApprove?"never":"on-request"},ct);
                    if (createdFresh) CommitSessionBinding(session,targetSession);
                    tui.Config(candidateConfig,nextConfigured.LegacyModes);
                    rpc.Replace(next);
                    next=null;
                    tui.ConnectionStatus(null);
                    introduced=false;
                    createdEmptyInThisRun=createdFresh;
                    string markerText=createdFresh ? "已新建会话" : "已原位重连会话";
                    Console.WriteLine($"\x1b[2m── {markerText} ──\x1b[0m");
                    display.Marker("divider",markerText);
                }
                catch (Exception error) when (error is EngineRpcError or WorkbenchError or IOException or OperationCanceledException or JsonException)
                {
                    tui.ConnectionStatus("disconnected","会话重连失败，可重试或重启终端");
                    Console.WriteLine("会话重连失败，可重试或重启终端。");
                    display.Marker("notice","会话重连失败，可重试或重启终端。");
                    throw new WorkbenchError("会话重连失败，可重试或重启终端",WorkbenchFailure.Conflict);
                }
                finally
                {
                    next?.Dispose();
                    await Activity("idle");
                    if (rpc.Connected)
                    {
                        tui.Idle(showStandaloneDetails:control==null);
                        editor.ShowDraft();
                        connectionReady.TrySetResult(true);
                        inbox.Writer.TryWrite(true);
                    }
                }
            }

            async Task Steer(string? id)
            {
                if (id==null || !steering.Wait(0))
                    throw new WorkbenchError("当前有追加正在确认",WorkbenchFailure.Conflict);
                try
                {
                    if (!rpc.CanSteer || !tui.IsWorking || reconnecting.CurrentCount==0)
                        throw new WorkbenchError("当前轮次不可追加",WorkbenchFailure.Conflict);
                    using var db=Database();
                    var item=db.TakeNativeMessage(grant,id,fromChannel:false)
                        ?? throw new WorkbenchError("消息已处理或已撤回",WorkbenchFailure.Conflict);
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    long activeTurn=display.TranscriptTurn;
                    try
                    {
                        await rpc.Request("session/steer",new {sessionId=session,prompt=new[]{new {type="text",text=item.AsText()}}},deadline.Token);
                        db.ConfirmNativeRead(grant,item.Id);
                        display.Pause(()=>ShowInput(item.Id,item.From,item.Text,item.Files.Length,item.Document!=null));
                        display.InputDuringTurn(activeTurn,new(Safe(Printable(item.Text)),item.From,item.Id,item.Files.Length,item.Document!=null));
                        watch.Touch();
                    }
                    catch (EngineRpcError)
                    {
                        db.ReturnSteerClaim(grant,item.Id,item.NativeOffer is "manual" or "priority");
                        inbox.Writer.TryWrite(true);
                        throw new WorkbenchError("引擎未接受追加，消息仍在排队",WorkbenchFailure.Conflict);
                    }
                    catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
                    {
                        db.UpdateDshClaim(grant,item.Id,failed:true);
                        throw new WorkbenchError("追加回执未确认，请核对消息状态",WorkbenchFailure.Conflict);
                    }
                    finally { tui.StatusChanged?.Invoke(); }
                }
                finally { steering.Release(); }
            }

            async Task Apply(PlatformChange change)
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var ct=timeout.Token;
                if (change.Action=="reconnect") { await Reconnect(ct); return; }
                if (change.Action=="command" && change.Value is { } command && IsConversationCommand(command))
                {
                    Console.WriteLine();
                    await tui.Command(command,rpc,session,ct);
                    if (tui.Menu==null)
                    {
                        display.Marker("notice","终端指令 · "+Safe(Printable(command)));
                        tui.Idle(showStandaloneDetails:false);
                        editor.ShowDraft();
                    }
                    return;
                }
                using var db=Database();
                var window=db.Caller(grant);
                if (window.Session!=session || window.Engine!=engine || !window.PlatformInbox)
                    throw new WorkbenchError("当前绑定已经改变");
                if (change.Action=="approval" && change.Value is "ask" or "auto")
                {
                    await tui.Command("/approval "+change.Value,rpc,session,ct);
                    if (tui.AutoApprove!=(change.Value=="auto")) throw new WorkbenchError("引擎未确认审批策略");
                    return;
                }
                if (change.Action=="options")
                {
                    foreach (var (key,value) in new[]{("model",change.Model),("reasoning_effort",change.Effort)})
                    {
                        if (value==null) continue;
                        await tui.Select(rpc,session,key,value,ct);
                        if (!tui.Matches(key,value)) throw new WorkbenchError("引擎未确认该模型或推理档位");
                    }
                    return;
                }
                if (change.Action=="inbox")
                {
                    foreach (var item in db.Inbox(window.Id)) Console.WriteLine(Printable(item.State+" · "+item.Id));
                    return;
                }
                if (change.Action=="native")
                {
                    if (engine=="dsh") throw new WorkbenchError("dsh 仅支持平台终端");
                    db.RequestNative(grant,session);
                    nativeRequested=true;
                    await stop.CancelAsync();
                    return;
                }
                if (change.Action=="rename")
                {
                    string title=WorkbenchInput.Text(change.Value,"会话标题",120);
                    await rpc.Request("session/set_info",new {sessionId=session,title},ct);
                    db.PlatformSession(grant,session,session,title);
                    return;
                }
                if (change.Action is not ("resume" or "session" or "new" or "fork")) throw new WorkbenchError("不支持的操作");
                bool acpFork=change.Action=="fork" && engine is "qoder" or "codebuddy";
                string? target=change.Value;
                string? nextTitle=null;
                if (change.Action is "resume" or "session")
                {
                    var bound=db.Windows().Where(w=>w.Id!=window.Id && w.Engine==engine && w.Session!=null)
                        .Select(w=>w.Session!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var archived=db.ArchivedSessions(engine);
                    var history=(await adapter.ListSessions(ct,false)).Where(h=>ProjectFolders.Same(ProjectFolders.NativeSpelling(h.Project),ProjectFolders.NativeSpelling(window.Project))
                        && !h.MayBeInUse && !bound.Contains(h.Id) && !archived.Contains(h.Id)).ToArray();
                    if (string.IsNullOrEmpty(target))
                    {
                        for (int i=0;i<history.Length;i++) Console.WriteLine($"{i+1}  {Printable(history[i].Name)}  {history[i].Id}");
                        tui.ChooseSession(history.Select(h=>h.Id).ToArray());
                        return;
                    }
                    var chosen=history.FirstOrDefault(h=>h.Id==target);
                    if (chosen==null && int.TryParse(target,out int index) && index>0 && index<=history.Length) chosen=history[index-1];
                    if (chosen==null) throw new WorkbenchError("会话不可用、已归档或已被绑定");
                    target=chosen.Id; nextTitle=chosen.Name;
                    if (target==session) return;
                    if (adapter.HasNativeWriter(target)) throw new WorkbenchError("会话正在另一个终端中使用");
                }
                else
                {
                    bool fork=change.Action=="fork";
                    if (!adapter.Capabilities.Allows(fork?"fork":"new")) throw new WorkbenchError("引擎不支持该会话操作");
                    nextTitle=window.Name;
                    target=(fork && !acpFork || engine=="dsh") ? await adapter.NewSession(nextTitle,null,fork?session:null,ct) : null;
                }
                if (target!=null && (target==session || !adapter.ValidSessionId(target))) throw new WorkbenchError("没有取得独立会话 ID");
                var next=await ConnectDriver(engine,cwd,target,ct);
                var historyReplay=new PlatformHistory(target);
                next.Notice=historyReplay.Notice;
                JsonNode loaded;
                (JsonNode? Config, JsonObject? LegacyModes) nextConfigured;
                try
                {
                    if (target==null)
                    {
                        loaded=acpFork
                            ? await next.Request("session/fork",new {sessionId=session,cwd,mcpServers},ct)
                            : await next.Request("session/new",engine is "codex" or "traecli" ? (object)new {cwd,mcpServers,title=nextTitle} : new {cwd,mcpServers},ct);
                        target=(string?)loaded["sessionId"];
                        if (target==null || !adapter.ValidSessionId(target) || target==session) throw new WorkbenchError("引擎未返回独立会话编号");
                    }
                    else loaded=await next.Request("session/resume",new {sessionId=target,cwd,mcpServers},ct);
                    nextConfigured=await ConfigureMode(next,target,loaded,ct);
                    db.PlatformSession(grant,session,target,nextTitle);
                }
                catch { next.Dispose(); throw; }
                rpc.Replace(next);
                session=target;
                introduced=false;
                createdEmptyInThisRun=change.Action=="new";
                tui.ResetSession(nextConfigured.Config,nextConfigured.LegacyModes);
                Console.WriteLine("已切换会话 "+Printable(nextTitle ?? session));
                historyReplay.Render(session,display,RenderUpdate);
            }
            async Task Control(PlatformChange change)
            {
                if (change.Action=="permission")
                {
                    var prompt=Volatile.Read(ref pendingPermission);
                    if (prompt==null || prompt.Card.Id!=change.Id || change.Value is not ("y" or "n" or "a") ||
                        change.Value=="a" && !prompt.Card.CanAllowAlways || !prompt.Decision.TrySetResult((change.Value,true)))
                        throw new WorkbenchError("审批已处理或选项已变更",WorkbenchFailure.Conflict);
                    return;
                }
                if (change.Action=="steer") { await Steer(change.Id); return; }
                if (change.Action=="interrupt") { interrupt.Escape(); return; }
                if (change.Action=="interrupt-send")
                {
                    if (change.Id==null || !rpc.Connected || reconnecting.CurrentCount==0)
                        throw new WorkbenchError("当前会话不可投递",WorkbenchFailure.Conflict);
                    using var db=Database();
                    interrupt.Prioritize(()=>db.PrioritizeNativeMessage(grant,change.Id));
                    inbox.Writer.TryWrite(true);
                    return;
                }
                if (change.Action=="reconnect")
                {
                    if (!reconnecting.Wait(0)) throw new WorkbenchError("会话正在重连",WorkbenchFailure.Conflict);
                    try
                    {
                        var active=Volatile.Read(ref wireTurn);
                        if (active!=null)
                        {
                            try { await active.CancelAsync(); }
                            catch (ObjectDisposedException) { }
                        }
                        await interaction.WaitAsync(stop.Token);
                        try { await Apply(change); }
                        finally { interaction.Release(); }
                    }
                    finally { reconnecting.Release(); }
                    return;
                }
                if (!interaction.Wait(0)) throw new WorkbenchError("请等待当前轮次或审批结束后再切换");
                try { await Apply(change); await Activity("idle"); }
                finally { interaction.Release(); }
            }
            tui.SessionCommand=async (action,value)=>{
                try { await Apply(new(action,value)); }
                catch (Exception e) when (e is WorkbenchError or EngineRpcError or IOException or OperationCanceledException or Microsoft.Data.Sqlite.SqliteException)
                { Console.WriteLine(e is WorkbenchError ? e.Message : "引擎未确认操作，请核对当前会话"); }
            };
            async Task ReconnectFromKeyboard()
            {
                try { await Control(new("reconnect")); }
                catch (Exception error) when (error is WorkbenchError or OperationCanceledException)
                { Console.WriteLine(error.Message); }
            }
            editor.Reconnect=()=>_=ReconnectFromKeyboard();
            editor.BusySubmit=(text,enqueue)=>{
                if (control==null || string.IsNullOrEmpty(grant) || !Path.IsPathFullyQualified(root ?? "") ||
                    Volatile.Read(ref pendingPermission)!=null || !rpc.Connected || reconnecting.CurrentCount==0) return false;
                try
                {
                    using var db=Database();
                    var window=db.Caller(grant);
                    if (!window.AutoReceive || window.ReceiveMode!="immediate") return false;
                }
                catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException or WorkbenchError) { return false; }
                if (rpc.CanSteer)
                {
                    _=Task.Run(async ()=>{
                        if (!steering.Wait(0)) { enqueue(); return; }
                        try
                        {
                            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                            deadline.CancelAfter(TimeSpan.FromSeconds(4));
                            long activeTurn=display.TranscriptTurn;
                            await rpc.Request("session/steer",new {sessionId=session,prompt=new[]{new {type="text",text}}},deadline.Token);
                            display.Pause(()=>ShowInput(null,null,text,0,false));
                            display.InputDuringTurn(activeTurn,new(Safe(Printable(text))));
                            watch.Touch();
                        }
                        catch (Exception error) when (error is EngineRpcError or IOException or OperationCanceledException or ObjectDisposedException)
                        { enqueue(); }
                        finally { steering.Release(); tui.StatusChanged?.Invoke(); }
                    },stop.Token);
                    return true;
                }
                enqueue();
                interrupt.Escape();
                return true;
            };
            if (control!=null) _=PlatformTerminalControl.Listen(control,Control,stop.Token);
            tui.Welcome();
            replayingHistory.Render(session,display,RenderUpdate);
            bool showPrompt=true;
            while (!stop.IsCancellationRequested)
            {
                if (showPrompt && tui.Menu==null && reconnecting.CurrentCount!=0)
                {
                    await interaction.WaitAsync(stop.Token);
                    try
                    {
                        if (reconnecting.CurrentCount!=0)
                        {
                            await Activity("idle");
                            if (control==null) await tui.AllowQuickRefresh(ReadKeyboard());
                            tui.Idle(showStandaloneDetails:control==null);
                            editor.ShowDraft();
                        }
                    }
                    finally { interaction.Release(); }
                }
                showPrompt=false;
                available ??= inbox.Reader.ReadAsync(stop.Token).AsTask();
                string? text, id=null;
                PlatformTurnInput? turnInput=null;
                bool manuallyOffered=false;
                var gate=Volatile.Read(ref connectionReady);
                if (!rpc.Connected && await Task.WhenAny(ReadKeyboard(),gate.Task)==gate.Task) continue;
                if (!rpc.Connected || tui.Menu!=null || await Task.WhenAny(ReadKeyboard(),available)==keyboard)
                {
                    try { text=await TakeKeyboard(stop.Token); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                    if (text==null) break;
                    showPrompt=true;
                    if (tui.Menu!=null || text.TrimStart().StartsWith('/'))
                    {
                        await interaction.WaitAsync(stop.Token);
                        try { if (!await tui.Command(text,rpc,session,stop.Token)) break; }
                        finally { interaction.Release(); }
                        continue;
                    }
                }
                else
                {
                    if (stop.IsCancellationRequested) break;
                    available=null;
                    if (reconnecting.CurrentCount==0 || !rpc.Connected) continue;
                    using var response=await client.PostAsJsonAsync("commands/"+CollaborationTools.Receive,new {},stop.Token);
                    response.EnsureSuccessStatusCode();
                    var message=await response.Content.ReadFromJsonAsync<JsonObject>(stop.Token);
                    id=(string?)message?["id"];
                    manuallyOffered=(bool?)message?["manual"]==true;
                    if (id!=null && reconnecting.CurrentCount==0)
                    {
                        using var db=Database();
                        db.ReturnSteerClaim(grant,id,manuallyOffered);
                        continue;
                    }
                    if (id!=null)
                    {
                        turnInput=new(Safe(Printable((string?)message?["text"])),(string?)message?["from"]??"工作台",
                            id,(int?)message?["attachments"]??0,(bool?)message?["document"]==true);
                        ShowInput(id,turnInput.Sender,turnInput.Text,turnInput.Attachments,turnInput.HasDocument);
                    }
                    text=(string?)message?["message"];
                }
                if (string.IsNullOrWhiteSpace(text)) continue;
                showPrompt=true;
                await interaction.WaitAsync(stop.Token);
                using var request=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                Volatile.Write(ref wireTurn,request);
                if (!rpc.Connected || reconnecting.CurrentCount==0 || request.IsCancellationRequested)
                {
                    Volatile.Write(ref wireTurn,null);
                    if (id!=null)
                    {
                        using var db=Database();
                        db.ReturnSteerClaim(grant,id,manuallyOffered);
                    }
                    else Console.WriteLine("会话暂不可用，输入 /reconnect 可重连。");
                    interaction.Release();
                    continue;
                }
                if (id==null) ShowInput(null,null,text,0,false);
                await Activity("working");
                display.Begin();
                display.Input(turnInput??new(Safe(Printable(text))));
                turn=interrupt.Begin();
                if (id!=null) receipt=new(TaskCreationOptions.RunContinuationsAsynchronously);
                var reporting=id==null ? Task.CompletedTask : ReportClaim(client,id,receipt!.Task,stop.Token);
                string? failure=null;
                try
                {
                    string prompt=introduced ? text : CollaborationIntroduction+
                        (engine=="dsh" ? DshIntroduction : "")+"\n"+text;
                    watch.Start();
                    var outcome=await rpc.Request("session/prompt",new {sessionId=session,prompt=new[]{new {type="text",text=prompt}}},request.Token);
                    string? stopReason=(string?)outcome["stopReason"];
                    bool completed=stopReason is "end_turn" or "max_tokens" or "max_turn_requests" or "refusal"
                        || turn.IsCancellationRequested && stopReason is "cancelled" or "interrupted";
                    receipt?.TrySetResult(completed);
                    introduced |= completed || receipt?.Task is {IsCompletedSuccessfully:true,Result:true};
                }
                catch (EngineRpcError error)
                {
                    display.Pause();
                    failure=engine!="dsh" ? $"{engine} 请求失败，请核对引擎登录和会话状态。" : error.RemoteMessage.Contains("authentication",StringComparison.OrdinalIgnoreCase)
                        ? "DeepSeek 模型认证失败，请在 dsh 的凭据配置中核对 API Key。"
                        : "DeepSeek 请求未完成，请核对 dsh 模型和会话配置。";
                    Console.WriteLine("\n"+failure);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested && request.IsCancellationRequested) { }
                catch (Exception error) when (!stop.IsCancellationRequested && error is IOException or JsonException)
                {
                    Volatile.Write(ref connectionReady,new(TaskCreationOptions.RunContinuationsAsynchronously));
                    rpc.Disconnect();
                    tui.ConnectionStatus("disconnected","引擎连接已断开，可重连会话");
                    failure="引擎连接已断开，可重连会话。";
                    Console.WriteLine(failure);
                }
                finally
                {
                    Volatile.Write(ref wireTurn,null);
                    watch.Stop();
                    await interrupt.Finish();
                    tui.Finished(failure);
                    receipt?.TrySetResult(false);
                    await reporting;
                    receipt=null;
                    Console.WriteLine();
                    interaction.Release();
                }
                inbox.Writer.TryWrite(true);
            }
            using var close=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (nativeRequested) return 79;
            try { if (rpc.Connected) await rpc.Request("session/close",new {sessionId=session},close.Token); }
            catch (Exception error) when (error is EngineRpcError or IOException or JsonException or OperationCanceledException) { }
            return 0;
        }
        catch (Exception error) when (error is IOException or WorkbenchError or EngineRpcError or HttpRequestException or OperationCanceledException or JsonException)
        {
            string detail=error is EngineRpcError rpcError ? $"{error.GetType().Name} {rpcError.Code}" : error.GetType().Name;
            Console.Error.WriteLine($"{engine} 在「{stage}」阶段中断（{detail}），请核对引擎安装、凭据和会话来源。");
            if (stage=="设置运行模式") return 76;
            bool binding=stage=="创建会话" || stage.StartsWith("恢复会话",StringComparison.Ordinal);
            if (binding && engine!="dsh" && error is EngineRpcError {Code:-32000}) return 77;
            bool incompatible=stage=="连接 ACP" || binding && error is EngineRpcError {Code:-32601};
            return engine!="dsh" && incompatible ? 78 : 1;
        }
        finally { await stop.CancelAsync(); }
    }

    private static bool IsTrustedCollaborationCommand(JsonNode? tool)
    {
        // Only a single structured exec of the installed host can bypass the TUI prompt.
        // Shell snippets and arbitrary CLI arguments still go through the engine's approval.
        if (tool?["rawInput"] is not JsonObject input || input["command"] is not JsonArray args ||
            args.Count < 3 || args.Any(arg => arg is not JsonValue v || !v.TryGetValue<string>(out _)))
            return false;
        var argv=args.Select(arg=>arg!.GetValue<string>()).ToArray();
        if (argv[1]!="agent" || !IsInstalledWorkbench(argv[0])) return false;
        if (argv is [_,_, "--help"]) return true;
        string command=argv[2].Replace('-','_');
        if (!AgentOperations.Commands.TryGetValue(command,out var definition)) return false;
        if (argv is [_,_,_, "--help"]) return true;
        if (command is not (CollaborationTools.Receive or CollaborationTools.ReportTask or CollaborationTools.ListWindows
            or CollaborationTools.KnowledgeTeam or CollaborationTools.KnowledgeSearch or CollaborationTools.KnowledgeRead
            or CollaborationTools.ReadSkill or CollaborationTools.ReadKnowledgeSkill or CollaborationTools.ReadDevelopmentSkill
            or CollaborationTools.ReadTeamSkill)) return false;
        if (argv is [_,_,_, "--stdin"]) return true; // The CLI validates the child process's own stdin.
        try { AgentCli.Arguments(argv[3..],definition["inputSchema"]!); return true; }
        catch (Exception error) when (error is ArgumentException or JsonException or FormatException or InvalidOperationException or WorkbenchError)
        { return false; }
    }

    private static bool IsInstalledWorkbench(string command)
    {
        const string name="FF.AgentCollaboration";
        bool windows=OperatingSystem.IsWindows();
        string executable=windows ? name+".exe" : name;
        var comparison=windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string host=Path.Combine(AppContext.BaseDirectory,executable);
        if (!File.Exists(host)) return false;
        if (command.Equals(host,comparison)) return true;
        if (!command.Equals(name,comparison) && !command.Equals(executable,comparison)) return false;

        if (!windows) return string.Equals(HostCommand.OnUnixPath(name),host,comparison);
        string[] names=command.Equals(name,comparison) ? [name,name+".com",executable,name+".bat",name+".cmd"] : [executable];
        // Windows may search the working directory first. Reject a project-local shadow.
        if (names.Any(candidate=>File.Exists(Path.Combine(Directory.GetCurrentDirectory(),candidate)) &&
            !Path.Combine(Directory.GetCurrentDirectory(),candidate).Equals(host,comparison))) return false;
        return string.Equals(WindowsCommand.OnPath(names),host,comparison);
    }

    private static string DescribeToolCall(JsonNode? toolCall)
    {
        string head=ToolTitle(toolCall);
        string input=DescribeToolInput(toolCall);
        return input.Length>0?$"{head}（{input}）":head;
    }

    private static string ToolTitle(JsonNode? toolCall)
    {
        string? title=(string?)toolCall?["title"];
        string? name=(string?)toolCall?["name"];
        string? kind=(string?)toolCall?["kind"];
        string head=!string.IsNullOrWhiteSpace(title) ? title!
            : !string.IsNullOrWhiteSpace(name) ? name!
            : !string.IsNullOrWhiteSpace(kind) ? kind!
            : "工具调用";
        return Printable(head).ReplaceLineEndings(" ");
    }

    private static string DescribeToolInput(JsonNode? toolCall)
    {
        string? raw=toolCall?["rawInput"]?.ToJsonString();
        if (!string.IsNullOrWhiteSpace(raw) && raw!="{}" && raw!="null")
        {
            raw=Printable(raw).Replace('\n',' ');
            if (raw.Length>200) raw=raw[..200]+"…";
            return raw;
        }
        return "";
    }

    private static string DescribeToolUpdate(JsonNode? update)
    {
        string? title=(string?)update?["title"];
        string? kind=(string?)update?["kind"];
        string head=!string.IsNullOrWhiteSpace(title) ? Printable(title!)
            : !string.IsNullOrWhiteSpace(kind) ? Printable(kind!)
            : "";
        var first=(update?["content"] as JsonArray)?.FirstOrDefault();
        string? text=(string?)first?["content"]?["text"]
            ?? (string?)first?["text"]
            ?? (string?)update?["rawOutput"]?.ToJsonString();
        if (!string.IsNullOrWhiteSpace(text) && text!="{}" && text!="null")
        {
            text=Printable(text).Replace('\n',' ').Trim();
            if (text.Length>160) text=text[..160]+"…";
            return head.Length>0 ? $"{head}：{text}" : text;
        }
        return head;
    }

    internal static void ShowInput(string? id,string? from,string? text,int attachments,bool document)
    {
        if (id!=null)
        {
            Console.WriteLine();
            string shortId=id[..Math.Min(8,id.Length)];
            Console.WriteLine("\x1b[36m✉ 来自 @"+Printable(from).Replace('\n',' ')+" · "+Printable(shortId)+
                (attachments>0 ? $" · 附件 {attachments}" : "")+(document ? " · 交接文档" : "")+"\x1b[0m");
        }
        var body=Printable(text?.ReplaceLineEndings("\n"));
        if (body.Length==0) body=document ? "请查看交接文档" : attachments>0 ? "请查看附件" : "";
        if (body.Length>0) Console.WriteLine("\x1b[1;36m› \x1b[0m"+body.Replace("\n","\n  "));
    }

    private static string Printable(string? value) =>
        new((value??"").Where(c=>!char.IsControl(c) || c is '\n' or '\t').ToArray());

    private static void State(string label) => Console.WriteLine("\x1b[1m"+label+"\x1b[0m");

    private static async Task ReportClaim(HttpClient client,string id,Task<bool> received,CancellationToken ct)
    {
        string processing="native-inbox/"+id+"/processing";
        async Task<bool> Post(string path)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                using var response=await client.PostAsync(path,null,timeout.Token);
                return response.IsSuccessStatusCode;
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { return false; }
        }
        while (!received.IsCompleted && !ct.IsCancellationRequested)
        {
            try { await received.WaitAsync(TimeSpan.FromSeconds(8),ct); }
            catch (TimeoutException)
            {
                if (!received.IsCompleted) await Post(processing);
            }
            catch (OperationCanceledException) { return; }
        }
        if (ct.IsCancellationRequested) return;
        string result=await received ? "receipts/"+id : processing+"?failed=true";
        for (int attempt=0;attempt<3 && !ct.IsCancellationRequested;attempt++)
            if (await Post(result)) return;
        Console.WriteLine("\n平台终端收件回执未确认，请在工作台核对消息状态。");
    }

    private static async Task ReportStatus(HttpClient client,ChannelReader<bool> changes,Func<PlatformTerminalStatus> snapshot,CancellationToken ct)
    {
        PlatformTerminalStatus? published=null;
        try
        {
            await foreach (var _ in changes.ReadAllAsync(ct))
            {
                var status=snapshot();
                if (status==published) continue;
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    using var response=await client.PostAsJsonAsync("platform-terminal/status",status,deadline.Token);
                    if (response.StatusCode==System.Net.HttpStatusCode.Forbidden) return;
                    if (response.IsSuccessStatusCode) published=status;
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                await Task.Delay(160,ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task ReportOptions(HttpClient client,ChannelReader<bool> changes,Func<PlatformTerminalOptions> snapshot,CancellationToken ct)
    {
        string? published=null;
        try
        {
            await foreach (var _ in changes.ReadAllAsync(ct))
            {
                var options=snapshot();
                string encoded=JsonSerializer.Serialize(options);
                if (encoded==published) continue;
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    using var response=await client.PostAsJsonAsync("platform-terminal/options",options,deadline.Token);
                    if (response.StatusCode==System.Net.HttpStatusCode.Forbidden) return;
                    if (response.IsSuccessStatusCode) published=encoded;
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                await Task.Delay(120,ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task WatchInbox(HttpClient client,ChannelWriter<bool> writer,CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var response=await client.GetAsync("native-inbox",HttpCompletionOption.ResponseHeadersRead,ct);
                if (response.StatusCode==System.Net.HttpStatusCode.Forbidden) return;
                response.EnsureSuccessStatusCode();
                using var stream=new StreamReader(await response.Content.ReadAsStreamAsync(ct));
                while (await stream.ReadLineAsync(ct) is { } line)
                    if (line.StartsWith("data:",StringComparison.Ordinal) && Guid.TryParseExact(line[5..].Trim(),"N",out _))
                        writer.TryWrite(true);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or HttpRequestException) { }
            if (!ct.IsCancellationRequested) await Task.Delay(1000,ct);
        }
    }
}
