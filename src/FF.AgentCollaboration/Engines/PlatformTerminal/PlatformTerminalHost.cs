using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal static partial class PlatformTerminalHost
{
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
        var startup=new PaneStartup();
        try
        {
            var settings=PaneSettings.Read(engine,port,grant);
            using var channel=new PaneChannel(port,grant,settings.Control,stop.Token);
            try { return await new PaneRuntime(engine,adapter,session,settings,grant,stop,channel,startup).Run(fresh); }
            catch (EngineRpcError error)
            {
                string? secret=engine=="dsh" ? DeepSeekEngine.Credential(settings.Cwd).Key : null;
                string message=PlatformErrorText.Format(error.ProtocolError,secret);
                string detail=PlatformErrorText.Limit($"平台终端{startup.Stage}失败 · {message}");
                Console.Error.WriteLine(detail);
                await channel.ReportStartupError(detail);
                throw;
            }
            finally { await stop.CancelAsync(); }
        }
        catch (Exception error) when (error is IOException or WorkbenchError or EngineRpcError or HttpRequestException or OperationCanceledException or JsonException)
        {
            string stage=startup.Stage;
            string detail=error switch
            {
                EngineRpcError rpc => $"{nameof(EngineRpcError)} {rpc.Code}",
                HttpRequestException http => $"{nameof(HttpRequestException)} {http.HttpRequestError}{(http.StatusCode is { } status ? $" {(int)status}" : "")}",
                _ => error.GetType().Name
            };
            Console.Error.WriteLine($"{engine} 在「{stage}」阶段中断（{detail}），请核对引擎安装、凭据和会话来源。");
            if (stage=="设置运行模式") return 76;
            bool binding=stage=="创建会话" || stage.StartsWith("恢复会话",StringComparison.Ordinal);
            if (binding && engine!="dsh" && error is EngineRpcError {Code:-32000}) return 77;
            bool incompatible=stage=="连接 ACP" || binding && error is EngineRpcError {Code:-32601};
            return engine!="dsh" && incompatible ? 78 : 1;
        }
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
}
