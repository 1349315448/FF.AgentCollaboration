using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Engines;

internal static partial class PlatformTerminalHost
{
    private sealed class PaneStartup
    {
        internal string Stage { get; set; } = "连接 ACP";
    }

    private sealed record PaneSettings(string Cwd, string? Root, string? Control, JsonArray McpServers,
        bool AutoApprove, bool CopilotAutopilot, string? RequestedMode)
    {
        internal static PaneSettings Read(string engine,int port,string grant)
        {
            string? mcpConfiguration=Environment.GetEnvironmentVariable(DeepSeekEngine.McpLaunchEnvironment);
            Environment.SetEnvironmentVariable(DeepSeekEngine.McpLaunchEnvironment,null);
            bool autoApprove=string.Equals(Environment.GetEnvironmentVariable(DeepSeekEngine.ApprovalEnvironment),"auto",StringComparison.OrdinalIgnoreCase);
            Environment.SetEnvironmentVariable(DeepSeekEngine.ApprovalEnvironment,null);
            var mcpServers=JsonSerializer.Deserialize<JsonArray>(mcpConfiguration??"[]") ?? new JsonArray();
            // ACP launchers can build an isolated child environment. Pass credentials only
            // in the built-in bridge's session payload, never in the serialized launch environment.
            if (mcpServers.OfType<JsonObject>().FirstOrDefault(server=>(string?)server["name"]=="ff_collab") is { } bridge)
            {
                bridge["env"]=JsonSerializer.SerializeToNode(new[]
                {
                    new {name="FF_P0_WINDOW_GRANT",value=grant},
                    new {name="FF_AGENT_PORT",value=port.ToString(System.Globalization.CultureInfo.InvariantCulture)}
                });
                if (Environment.GetEnvironmentVariable("FF_DESKTOP_NOTICES")=="1")
                    bridge["env"]!.AsArray().Add(new JsonObject { ["name"]="FF_DESKTOP_NOTICES",["value"]="1" });
            }
            bool copilotAutopilot=engine=="copilot" && Environment.GetEnvironmentVariable(CopilotAcpMode.LaunchVariable)=="autopilot";
            Environment.SetEnvironmentVariable(CopilotAcpMode.LaunchVariable,null);
            string? requestedMode=Environment.GetEnvironmentVariable(PlatformAcpMode.LaunchVariable);
            Environment.SetEnvironmentVariable(PlatformAcpMode.LaunchVariable,null);
            CodexRpcDriver.TakeLaunchOptions();
            var root=Environment.GetEnvironmentVariable("FF_DSH_WORKBENCH_ROOT");
            string? control=Environment.GetEnvironmentVariable(PlatformTerminalControl.Variable);
            Environment.SetEnvironmentVariable(PlatformTerminalControl.Variable,null);
            return new(Directory.GetCurrentDirectory(),root,control,mcpServers,autoApprove,copilotAutopilot,requestedMode);
        }
    }

    private sealed class PaneSessions(string engine,Engine adapter,string initialSession,
        PaneSettings settings,string grant,PlatformTerminalTui tui,PaneStartup startup)
    {
        internal string Session { get; private set; } = initialSession;
        private readonly string cwd=settings.Cwd;
        private readonly JsonArray mcpServers=settings.McpServers;
        private string? requestedMode=settings.RequestedMode;
        internal WorkbenchStore Database() => new(settings.Root!);

        internal void SaveOptions(string? model,string? effort,string? display,string? approval)
        {
            if (approval!=null && engine!=MiniMaxEngine.Id) requestedMode=null;
            if (!Path.IsPathFullyQualified(settings.Root ?? "")) return;
            try
            {
                using var db=Database();
                db.PlatformOptions(grant,Session,model,effort,string.IsNullOrEmpty(display)?null:display,approval,updateEffort:approval==null);
            }
            catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or WorkbenchError) { }
        }

        private async Task<(JsonNode? Config, JsonObject? LegacyModes)> ConfigureMode(IPlatformTerminalDriver driver, string id, JsonNode loaded, CancellationToken ct)
        {
            var modes=loaded["modes"] as JsonObject;
            if (settings.CopilotAutopilot) return (await CopilotAcpMode.ApplyAutopilot(driver, id, loaded, ct), modes);
            if (engine == MiniMaxEngine.Id)
            {
                var config = await PlatformAcpMode.SyncMiniMaxApproval(driver, id, loaded["configOptions"], tui.AutoApprove, ct);
                if (requestedMode is not null)
                    await PlatformAcpMode.Apply(driver, id, loaded, requestedMode, ct);
                return (config, modes);
            }
            if (PlatformAcpMode.CanNegotiate(engine, requestedMode))
                return (await PlatformAcpMode.Apply(driver, id, loaded, requestedMode!, ct), modes);
            if (engine=="qwen")
                return await PlatformAcpMode.SyncQwenApproval(driver, id, loaded["configOptions"], modes, tui.AutoApprove, ct);
            return (loaded["configOptions"], modes);
        }

        private bool CanRecoverQwen()
        {
            using var db=Database();
            var window=db.Caller(grant);
            return window.Session==Session && !db.ArchivedSessions("qwen").Contains(Session) &&
                QwenEngine.IsConfirmedEmptySession(cwd,Session,db.IsUnusedQwenSession(window.Id,Session));
        }
        private async Task<JsonNode?> ApplyOptions(IPlatformTerminalDriver driver,string id,JsonNode loaded,JsonNode? config,
            string? model,string? effort,CancellationToken ct)
        {
            var models=engine=="qwen" ? loaded["models"]?["availableModels"] as JsonArray : null;
            foreach (var (key,value,label) in new[] { ("model",model,"模型"), ("reasoning_effort",effort,"推理档位") })
            {
                if (string.IsNullOrEmpty(value)) continue;
                var (selected,updated)=await tui.TrySelectOption(driver,id,config,key,value,ct,models);
                if (selected) config=updated;
                else Console.WriteLine($"引擎未确认保存的{label}，继续使用引擎当前设置。");
            }
            return config;
        }

        private async Task<(string Id, JsonNode Loaded)> StartNewSession(IPlatformTerminalDriver driver, CancellationToken ct)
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
        private void CommitSessionBinding(string? expectedSession, string nextId)
        {
            using var db=Database();
            var current=db.Caller(grant);
            db.PlatformSession(grant,expectedSession,nextId,current.SessionTitle,newQwenSession:engine=="qwen");
            Session=nextId;
        }

        internal async Task<PlatformConnection> Open(bool fresh, PlatformHistory history)
        {
            Console.WriteLine(engine=="dsh" ? "正在连接 DeepSeek Harness…" : $"正在连接 {engine} 平台终端…");
            using var boot=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var rpc=new PlatformConnection(await ConnectDriver(engine,cwd,Session,boot.Token));
            try
            {
                tui.CanSteer=()=>rpc.CanSteer;
                rpc.Notice=history.Notice;
                await ResumeOnBoot(rpc,fresh,boot);
                return rpc;
            }
            catch
            {
                rpc.Dispose();
                throw;
            }
        }

        private async Task ResumeOnBoot(PlatformConnection rpc,bool fresh,CancellationTokenSource boot)
        {
            startup.Stage=mcpServers.Count==0 ? "恢复会话" : "恢复会话并连接托管 MCP";
            boot.CancelAfter(TimeSpan.FromSeconds(60));
            JsonNode resumed;
            string boundSession=Session;
            bool createdOnBoot=false;
            bool recoveredEmptyQwen=false;
            if (fresh)
            {
                startup.Stage="创建会话";
                (boundSession, resumed)=await StartNewSession(rpc,boot.Token);
                createdOnBoot=true;
            }
            else
            {
                try { resumed=await rpc.Request("session/resume",new {sessionId=Session,cwd,mcpServers},boot.Token); }
                catch (EngineRpcError error) when (engine=="qwen" && error.Code==-32002 && CanRecoverQwen())
                {
                    // 初始化完成后再写回绑定。
                    startup.Stage="创建会话";
                    (boundSession, resumed)=await StartNewSession(rpc,boot.Token);
                    recoveredEmptyQwen=true;
                }
            }
            startup.Stage="设置运行模式";
            var configured=await ConfigureMode(rpc,boundSession,resumed,boot.Token);
            startup.Stage="应用启动模型设置";
            var bootConfig=await ApplyOptions(rpc,boundSession,resumed,configured.Config,
                Environment.GetEnvironmentVariable("FF_DSH_MODEL"),Environment.GetEnvironmentVariable("FF_DSH_EFFORT"),boot.Token);
            if (createdOnBoot) CommitSessionBinding(null,boundSession);
            else if (recoveredEmptyQwen)
            {
                CommitSessionBinding(Session,boundSession);
                Console.WriteLine("原千问会话尚未产生对话记录，已新建会话继续。");
            }
            tui.Config(bootConfig,configured.LegacyModes);
        }

        internal async Task<bool> Reopen(PlatformConnection rpc,CancellationToken ct)
        {
            IPlatformTerminalDriver? next=null;
            try
            {
                string? model=tui.Current("model"), effort=tui.Current("reasoning_effort");
                next=await ConnectDriver(engine,cwd,Session,ct);
                JsonNode loaded;
                string targetSession=Session;
                bool createdFresh=false;
                try { loaded=await next.Request("session/resume",new {sessionId=Session,cwd,mcpServers},ct); }
                catch (EngineRpcError error) when (engine=="qwen" && error.Code==-32002 && CanRecoverQwen())
                {
                    (targetSession, loaded)=await StartNewSession(next,ct);
                    createdFresh=true;
                }
                var nextConfigured=await ConfigureMode(next,targetSession,loaded,ct);
                var candidateConfig=await ApplyOptions(next,targetSession,loaded,nextConfigured.Config,model,effort,ct);
                if (engine is "codex" or "traecli")
                    await next.Request("session/set_approval",new {sessionId=targetSession,policy=tui.AutoApprove?"never":"on-request"},ct);
                if (createdFresh) CommitSessionBinding(Session,targetSession);
                tui.Config(candidateConfig,nextConfigured.LegacyModes);
                rpc.Replace(next);
                next=null;
                return createdFresh;
            }
            finally { next?.Dispose(); }
        }

        internal async Task Switch(PlatformChange change,PlatformConnection rpc,WorkbenchStore db,
            AgentWindow window,Action onSwitch,Action<JsonNode> renderUpdate,CancellationToken ct, Func<bool>? stillIndependent=null)
        {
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
                if (target==Session) return;
                if (adapter.HasNativeWriter(target)) throw new WorkbenchError("会话正在另一个终端中使用");
            }
            else
            {
                bool fork=change.Action=="fork";
                if (!adapter.Capabilities.Allows(fork?"fork":"new")) throw new WorkbenchError("引擎不支持该会话操作");
                nextTitle=window.Name;
                target=(fork && !acpFork || engine=="dsh") ? await adapter.NewSession(nextTitle,null,fork?Session:null,ct) : null;
            }
            if (target!=null && (target==Session || !adapter.ValidSessionId(target))) throw new WorkbenchError("没有取得独立会话 ID");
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
                        ? await next.Request("session/fork",new {sessionId=Session,cwd,mcpServers},ct)
                        : await next.Request("session/new",engine is "codex" or "traecli" ? (object)new {cwd,mcpServers,title=nextTitle} : new {cwd,mcpServers},ct);
                    target=(string?)loaded["sessionId"];
                    if (target==null || !adapter.ValidSessionId(target) || target==Session) throw new WorkbenchError("引擎未返回独立会话编号");
                }
                else loaded=await next.Request("session/resume",new {sessionId=target,cwd,mcpServers},ct);
                nextConfigured=await ConfigureMode(next,target,loaded,ct);
                if(stillIndependent!=null)
                {
                    var config=await ApplyOptions(next,target,loaded,nextConfigured.Config,tui.Current("model"),tui.Current("reasoning_effort"),ct);
                    nextConfigured=(config,nextConfigured.LegacyModes);
                    ct.ThrowIfCancellationRequested();
                    if(!stillIndependent()) throw new WorkbenchError("任务状态已变化，继续原会话");
                }
                db.PlatformSession(grant,Session,target,nextTitle,newQwenSession:engine=="qwen" && change.Action=="new");
            }
            catch { next.Dispose(); throw; }
            rpc.Replace(next);
            Session=target;
            onSwitch();
            tui.ResetSession(nextConfigured.Config,nextConfigured.LegacyModes);
            Console.WriteLine("已切换会话 "+Printable(nextTitle ?? Session));
            historyReplay.Render(Session,tui.Turn,renderUpdate);
        }
    }
}
