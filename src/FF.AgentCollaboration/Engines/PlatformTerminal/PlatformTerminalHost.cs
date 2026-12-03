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
    private const string CollaborationIntroduction =
        "这是工作台绑定的会话。优先使用 ff_collab MCP 的 send_to_agent、report_task_status 和 receive_message。" +
        "用 collab_call 调用其他协作命令，用 collab_help 查询参数。MCP 不可用时使用 FF.AgentCollaboration agent CLI。" +
        "收到仅含 MSG_ID 的提醒时先领取正文，回信使用信封指定的对象和 replyTo。";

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
            async Task<JsonNode?> ConfigureMode(IPlatformTerminalDriver driver, string id, JsonNode loaded, CancellationToken ct)
            {
                if (copilotAutopilot) return await CopilotAcpMode.ApplyAutopilot(driver, id, loaded, ct);
                if (PlatformAcpMode.CanNegotiate(engine, requestedMode))
                    return await PlatformAcpMode.Apply(driver, id, loaded, requestedMode!, ct);
                return loaded["configOptions"];
            }
            CodexRpcDriver.TakeLaunchOptions();
            var root=Environment.GetEnvironmentVariable("FF_DSH_WORKBENCH_ROOT");
            string? control=Environment.GetEnvironmentVariable(PlatformTerminalControl.Variable);
            Environment.SetEnvironmentVariable(PlatformTerminalControl.Variable,null);
            if (control!=null) client.DefaultRequestHeaders.Add("X-FF-Platform-Terminal",control);
            PlatformTerminalTui? displayTui=null;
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
            using var tui=new PlatformTerminalTui(engine,cwd,autoApprove,stop.Token,engine=="dsh" ? new DeepSeekTerminalExtension() : null) { OptionsChanged=(model,effort,display,approval)=>{
                if (!Path.IsPathFullyQualified(root ?? "")) return;
                try
                {
                    using var db=Database();
                    db.PlatformOptions(grant,session,model,effort,string.IsNullOrEmpty(display)?null:display,approval);
                }
                catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or WorkbenchError) { }
            }};
            displayTui=tui;
            Console.WriteLine(engine=="dsh" ? "正在连接 DeepSeek Harness…" : $"正在连接 {engine} 平台终端…");
            using var boot=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var rpc=new PlatformConnection(await ConnectDriver(engine,cwd,session,boot.Token));
            stage=mcpServers.Count==0 ? "恢复会话" : "恢复会话并连接托管 MCP";
            boot.CancelAfter(TimeSpan.FromSeconds(60));
            JsonNode resumed;
            if (fresh)
            {
                stage="创建会话";
                object create=new {cwd,mcpServers};
                if (engine is "codex" or "traecli")
                {
                    using var state=Database();
                    var window=state.Caller(grant);
                    create=new {cwd,mcpServers,title=window.SessionTitle ?? window.Name};
                }
                resumed=await rpc.Request("session/new",create,boot.Token);
                string? id=(string?)resumed["sessionId"];
                if (id==null || !adapter.ValidSessionId(id)) throw new WorkbenchError("引擎返回了无效会话编号");
                using var db=Database();
                var initial=db.Caller(grant);
                db.PlatformSession(grant,null,id,initial.SessionTitle);
                session=id;
            }
            else resumed=await rpc.Request("session/resume",new {sessionId=session,cwd,mcpServers},boot.Token);
            string? secret=engine=="dsh" ? DeepSeekEngine.Credential(cwd).Key : null;
            string label=engine=="dsh" ? "DeepSeek" : engine;
            string Safe(string text)=>string.IsNullOrEmpty(secret) ? text : text.Replace(secret,"[已隐藏]",StringComparison.Ordinal);
            stage="设置运行模式";
            tui.Config(await ConfigureMode(rpc,session,resumed,boot.Token));
            stage="应用启动模型设置";
            foreach (var (key,variable) in new[]{("model","FF_DSH_MODEL"),("reasoning_effort","FF_DSH_EFFORT")})
                if (Environment.GetEnvironmentVariable(variable) is {Length:>0} option)
                    await tui.Select(rpc,session,key,option,boot.Token);
            using var interrupt=new PlatformInterrupt(rpc,()=>session,stop);
            interrupt.Listen();
            CancellationToken turn=default;
            stage="收发消息";
            var inbox=Channel.CreateBounded<bool>(1);
            void UpdatePending()
            {
                if (control==null || root==null) return;
                try
                {
                    using var db=Database();
                    tui.Pending=db.PlatformPendingCount(grant);
                }
                catch (Exception e) when (e is WorkbenchError or IOException or Microsoft.Data.Sqlite.SqliteException) { }
            }
            _=WatchInbox(client,inbox.Writer,UpdatePending,stop.Token);
            Task<string?>? keyboard=null;
            Task<bool>? available=null;
            TaskCompletionSource<bool>? receipt=null;
            bool introduced=false;
            using var editor=new PlatformKeyboard(()=>tui.MenuSize,interrupt.Escape,stop.Token);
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
                if (method!="session/update" || (string?)data?["sessionId"]!=session) return;
                var update=data?["update"];
                switch ((string?)update?["sessionUpdate"])
                {
                    case "agent_thought_chunk":
                        receipt?.TrySetResult(true);
                        tui.Thought(Safe(Printable((string?)update?["content"]?["text"])));
                        break;
                    case "agent_message_chunk":
                        receipt?.TrySetResult(true);
                        tui.EndThought();
                        Console.Write(Safe(Printable((string?)update?["content"]?["text"])));
                        break;
                    case "tool_call":
                        receipt?.TrySetResult(true);
                        tui.EndThought();
                        Console.WriteLine();
                        tui.ToolStarted((string?)update?["toolCallId"]);
                        State(label+" 工具 · "+Safe(DescribeToolCall(update)));
                        break;
                    case "tool_call_update":
                        receipt?.TrySetResult(true);
                        string? status=(string?)update?["status"];
                        if (status is "completed" or "failed")
                        {
                            tui.EndThought();
                            tui.ToolEnded((string?)update?["toolCallId"],status,Safe(DescribeToolUpdate(update)));
                        }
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
                if ((string?)data?["sessionId"]==session) receipt?.TrySetResult(true);
                if ((string?)data?["sessionId"]==session)
                {
                    tui.EndThought();
                    string detail=Safe(DescribeToolCall(data?["toolCall"]));
                    bool workbenchCommand=IsTrustedCollaborationCommand(data?["toolCall"]);
                    if ((tui.AutoApprove || workbenchCommand) && (bool?)data?["requiresExplicitConsent"]!=true && (string?)(allowOnce?["optionId"] ?? allowAlways?["optionId"]) is { } autoOptionId)
                    {
                        Console.WriteLine();
                        Console.WriteLine($"\x1b[90m  ✓ [自动审批] {detail}\x1b[0m");
                        return new {outcome=new {outcome="selected",optionId=autoOptionId}};
                    }
                    if ((string?)allowOnce?["optionId"] is { } optionId)
                    {
                        Console.WriteLine();
                        Console.WriteLine("\x1b[90m╭─ 工具审批 ─────────────╮\x1b[0m");
                        await Activity("waiting");
                        State(label+" 等待审批 · "+detail);
                        Console.WriteLine(allowAlways!=null
                            ? "│ [y] 允许本次   [a] 始终允许   [Enter/n] 拒绝"
                            : "│ [y] 允许本次   [Enter/n] 拒绝");
                        Console.WriteLine("\x1b[90m╰──────────────────────╯\x1b[0m");
                        using var permission=CancellationTokenSource.CreateLinkedTokenSource(ct,turn);
                        string? reply;
                        try { reply=(await (Console.IsInputRedirected ? TakeKeyboard(permission.Token) : editor.Approval(permission.Token)))?.Trim(); }
                        catch (OperationCanceledException) when (turn.IsCancellationRequested)
                        { return new {outcome=new {outcome="cancelled"}}; }
                        await Activity("working");
                        State(label+" 正在处理…");
                        if (string.Equals(reply,"a",StringComparison.OrdinalIgnoreCase) && (string?)allowAlways?["optionId"] is { } alwaysId)
                            return new {outcome=new {outcome="selected",optionId=alwaysId}};
                        if (string.Equals(reply,"y",StringComparison.OrdinalIgnoreCase) || string.Equals(reply,"yes",StringComparison.OrdinalIgnoreCase))
                            return new {outcome=new {outcome="selected",optionId}};
                    }
                }
                return new {outcome=new {outcome="cancelled"}};
            };
            bool nativeRequested=false;
            var interaction=new SemaphoreSlim(1);
            async Task Apply(PlatformChange change)
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var ct=timeout.Token;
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
                JsonNode loaded;
                JsonNode? nextOptions;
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
                    nextOptions=await ConfigureMode(next,target,loaded,ct);
                    db.PlatformSession(grant,session,target,nextTitle);
                }
                catch { next.Dispose(); throw; }
                rpc.Replace(next);
                session=target;
                introduced=false;
                tui.ResetSession(nextOptions);
                Console.WriteLine("已切换会话 "+Printable(nextTitle ?? session));
            }
            async Task Control(PlatformChange change)
            {
                if (!interaction.Wait(0)) throw new WorkbenchError("请等待当前轮次或审批结束后再切换");
                try { await Apply(change); await Activity("idle"); }
                finally { interaction.Release(); }
            }
            tui.SessionCommand=async (action,value)=>{
                try { await Apply(new(action,value)); }
                catch (Exception e) when (e is WorkbenchError or EngineRpcError or IOException or OperationCanceledException or Microsoft.Data.Sqlite.SqliteException)
                { Console.WriteLine(e is WorkbenchError ? e.Message : "引擎未确认操作，请核对当前会话"); }
            };
            if (control!=null) _=PlatformTerminalControl.Listen(control,Control,stop.Token);
            tui.Welcome();
            bool showPrompt=true;
            while (!stop.IsCancellationRequested)
            {
                if (showPrompt && tui.Menu==null)
                {
                    if (control!=null && root!=null)
                    {
                        using var db=Database();
                        var current=db.Caller(grant);
                        tui.Identity=current.Name+(current.Role==null?"":" · "+Printable(current.Role));
                        tui.Pending=db.PlatformPendingCount(grant);
                    }
                    await Activity("idle");
                    await tui.AllowQuickRefresh(ReadKeyboard());
                    tui.Idle();
                }
                showPrompt=false;
                available ??= inbox.Reader.ReadAsync(stop.Token).AsTask();
                string? text, id=null;
                if (tui.Menu!=null || await Task.WhenAny(ReadKeyboard(),available)==keyboard)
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
                    using var response=await client.PostAsJsonAsync("commands/"+CollaborationTools.Receive,new {},stop.Token);
                    response.EnsureSuccessStatusCode();
                    var message=await response.Content.ReadFromJsonAsync<JsonObject>(stop.Token);
                    id=(string?)message?["id"];
                    if (id!=null)
                    {
                        await Activity("reading");
                        Console.WriteLine("\x1b[36m✉ 来自 @"+Printable((string?)message?["from"]??"工作台")+
                            " · MSG_ID "+Printable(id)+" · 附件 "+((int?)message?["attachments"]??0)+
                            ((bool?)message?["document"]==true ? " · 交接文档" : "")+"\x1b[0m");
                    }
                    text=(string?)message?["message"];
                }
                if (string.IsNullOrWhiteSpace(text)) continue;
                showPrompt=true;
                Console.WriteLine();
                await interaction.WaitAsync(stop.Token);
                await Activity("working");
                State(label+" 正在处理…");
                turn=interrupt.Begin();
                if (id!=null) receipt=new(TaskCreationOptions.RunContinuationsAsynchronously);
                var reporting=id==null ? Task.CompletedTask : ReportClaim(client,id,receipt!.Task,stop.Token);
                try
                {
                    string prompt=introduced ? text : CollaborationIntroduction+
                        (engine=="dsh" ? "也可用 ff_agent_command 调用当前窗口的 CLI。处理任务前加载 ff-agent-collab Skill。" : "")+"\n"+text;
                    var outcome=await rpc.Request("session/prompt",new {sessionId=session,prompt=new[]{new {type="text",text=prompt}}},stop.Token);
                    bool completed=(string?)outcome["stopReason"] is "end_turn" or "max_tokens" or "max_turn_requests" or "refusal";
                    receipt?.TrySetResult(completed);
                    introduced |= completed || receipt?.Task is {IsCompletedSuccessfully:true,Result:true};
                }
                catch (EngineRpcError error)
                {
                    Console.WriteLine(engine!="dsh" ? $"\n{engine} 请求失败，请核对引擎登录和会话状态。" : error.RemoteMessage.Contains("authentication",StringComparison.OrdinalIgnoreCase)
                        ? "\nDeepSeek 模型认证失败，请在 dsh 的凭据配置中核对 API Key。"
                        : "\nDeepSeek 请求未完成，请核对 dsh 模型和会话配置。");
                }
                finally
                {
                    await interrupt.Finish();
                    tui.Finished();
                    receipt?.TrySetResult(false);
                    await reporting;
                    receipt=null;
                    interaction.Release();
                }
                Console.WriteLine();
                inbox.Writer.TryWrite(true);
            }
            using var close=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (nativeRequested) return 79;
            try { await rpc.Request("session/close",new {sessionId=session},close.Token); }
            catch (EngineRpcError error) when (error.Code == -32601) { }
            return 0;
        }
        catch (Exception error) when (error is IOException or WorkbenchError or EngineRpcError or HttpRequestException or OperationCanceledException or JsonException)
        {
            Console.Error.WriteLine($"{engine} 在「{stage}」阶段中断（{error.GetType().Name}），请核对引擎安装、凭据和会话来源。");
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
        string? title=(string?)toolCall?["title"];
        string? name=(string?)toolCall?["name"];
        string? kind=(string?)toolCall?["kind"];
        string head=!string.IsNullOrWhiteSpace(title) ? title!
            : !string.IsNullOrWhiteSpace(name) ? name!
            : !string.IsNullOrWhiteSpace(kind) ? kind!
            : "工具调用";
        string? raw=toolCall?["rawInput"]?.ToJsonString();
        if (!string.IsNullOrWhiteSpace(raw) && raw!="{}" && raw!="null")
        {
            raw=Printable(raw).Replace('\n',' ');
            if (raw.Length>200) raw=raw[..200]+"…";
            return $"{Printable(head)}（{raw}）";
        }
        return Printable(head);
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

    private static async Task WatchInbox(HttpClient client,ChannelWriter<bool> writer,Action updatePending,CancellationToken ct)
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
                    if (line.StartsWith("data:",StringComparison.Ordinal))
                    {
                        updatePending();
                        if (Guid.TryParseExact(line[5..].Trim(),"N",out _)) writer.TryWrite(true);
                    }
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or HttpRequestException) { }
            if (!ct.IsCancellationRequested) await Task.Delay(1000,ct);
        }
    }
}
