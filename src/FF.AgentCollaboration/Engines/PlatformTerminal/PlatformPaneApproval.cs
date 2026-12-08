using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Processes;
using FF.AgentCollaboration.Infrastructure.Windows;
using FF.AgentCollaboration.Presentation;

namespace FF.AgentCollaboration.Engines;

internal static partial class PlatformTerminalHost
{
    private sealed partial class PaneRuntime
    {
        private void ReceiveNotice(string method,JsonNode? data)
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
        }

        private sealed class PanePermissions(PaneRuntime pane)
        {
            private sealed record PermissionPrompt(PlatformApproval Card,TaskCompletionSource<(string? Value,bool Ui)> Decision);

            private PermissionPrompt? pendingPermission;
            internal bool Pending => Volatile.Read(ref pendingPermission)!=null;

            internal void Decide(PlatformChange change)
            {
                var prompt=Volatile.Read(ref pendingPermission);
                if (prompt==null || prompt.Card.Id!=change.Id || change.Value is not ("y" or "n" or "a") ||
                    change.Value=="a" && !prompt.Card.CanAllowAlways || !prompt.Decision.TrySetResult((change.Value,true)))
                    throw new WorkbenchError("审批已处理或选项已变更",WorkbenchFailure.Conflict);
            }

            private async Task<(string? Value,bool Ui)?> ReadDecision(string title,string detail,bool always,bool explicitConsent,CancellationToken ct)
            {
                var card=new PlatformApproval(Guid.NewGuid().ToString("N"),
                    title.Length<=240?title:title[..239]+"…",detail.Length<=1024?detail:detail[..1023]+"…",always,explicitConsent);
                var prompt=new PermissionPrompt(card,new(TaskCreationOptions.RunContinuationsAsynchronously));
                if (Interlocked.CompareExchange(ref pendingPermission,prompt,null)!=null)
                    return null;
                using var permission=CancellationTokenSource.CreateLinkedTokenSource(ct,pane.turn);
                var keyboardApproval=Console.IsInputRedirected ? null : pane.editor.Approval(prompt.Decision,permission.Token);
                pane.display.Pause();
                pane.watch.Pause(true);
                Console.WriteLine("\x1b[90m╭─ 工具审批 ─────────────╮\x1b[0m");
                State(pane.label+" 等待审批 · "+detail);
                Console.WriteLine(always
                    ? "│ [y] 允许本次   [a] 始终允许   [Enter/n] 拒绝"
                    : "│ [y] 允许本次   [Enter/n] 拒绝");
                Console.WriteLine("\x1b[90m╰──────────────────────╯\x1b[0m");
                (string? Value,bool Ui) choice;
                async Task ReadRedirectedApproval()
                {
                    try { prompt.Decision.TrySetResult((await pane.TakeKeyboard(permission.Token),false)); }
                    catch (OperationCanceledException) when (permission.IsCancellationRequested) { }
                }
                try
                {
                    pane.tui.SetApproval(card);
                    await pane.Activity("waiting");
                    if (keyboardApproval==null)
                    {
                        _=ReadRedirectedApproval();
                        choice=await prompt.Decision.Task.WaitAsync(permission.Token);
                    }
                    else choice=await keyboardApproval;
                }
                catch (OperationCanceledException) when (permission.IsCancellationRequested)
                { return null; }
                finally
                {
                    await permission.CancelAsync();
                    Interlocked.CompareExchange(ref pendingPermission,null,prompt);
                    pane.tui.SetApproval(null);
                    pane.watch.Pause(false);
                }
                return choice;
            }

            internal async Task<object> AskPermission(JsonNode? data,CancellationToken ct)
            {
                var options=data?["options"]?.AsArray();
                var allowOnce=options?.FirstOrDefault(item=>(string?)item?["kind"]=="allow_once");
                var allowAlways=options?.FirstOrDefault(item=>(string?)item?["kind"]=="allow_always");
                if ((string?)data?["sessionId"]==pane.session)
                {
                    pane.watch.Touch();
                    pane.receipt?.TrySetResult(true);
                    string detail=pane.Safe(DescribeToolCall(data?["toolCall"]));
                    bool explicitConsent=(bool?)data?["requiresExplicitConsent"]==true;
                    bool workbenchCommand=IsTrustedCollaborationCommand(data?["toolCall"]);
                    // MiniMax already ran its Auto policy before presenting a request to the client.
                    bool approveInHost = pane.engine != MiniMaxEngine.Id && pane.tui.AutoApprove;
                    if ((approveInHost || workbenchCommand) && !explicitConsent && (string?)(allowOnce?["optionId"] ?? allowAlways?["optionId"]) is { } autoOptionId)
                    {
                        pane.display.AutoApproved(detail);
                        return new {outcome=new {outcome="selected",optionId=autoOptionId}};
                    }
                    if ((string?)allowOnce?["optionId"] is { } optionId)
                    {
                        bool always=allowAlways!=null && !explicitConsent;
                        string title=pane.Safe(ToolTitle(data?["toolCall"]));
                        var selected=await ReadDecision(title,detail,always,explicitConsent,ct);
                        if (selected is not { } choice) return new {outcome=new {outcome="cancelled"}};
                        await pane.Activity("working");
                        string? reply=choice.Value?.Trim().ToLowerInvariant();
                        if (always && reply=="a" && (string?)allowAlways?["optionId"] is { } alwaysId)
                        {
                            pane.display.Approval("允许后续调用 · "+title);
                            State("✓ "+(choice.Ui?"已在工作台允许后续调用":"已允许后续调用")+" · "+title);
                            return new {outcome=new {outcome="selected",optionId=alwaysId}};
                        }
                        if (reply is "y" or "yes")
                        {
                            pane.display.Approval("允许本次 · "+title);
                            State("✓ "+(choice.Ui?"已在工作台允许本次":"已允许本次")+" · "+title);
                            return new {outcome=new {outcome="selected",optionId}};
                        }
                        State("✗ 已拒绝 · "+title);
                        pane.display.Approval("已拒绝 · "+title);
                    }
                }
                return new {outcome=new {outcome="cancelled"}};
            }
        }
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
}
