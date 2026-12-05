using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Engines;

internal static partial class PlatformTerminalHost
{
    private sealed partial class PaneRuntime
    {
        private readonly string engine;
        private readonly PaneSettings settings;
        private readonly string grant;
        private readonly CancellationTokenSource stop;
        private readonly PaneChannel channel;
        private readonly PaneSessions sessions;
        private readonly PaneStartup startup;
        private readonly PlatformTerminalTui tui;
        private readonly PlatformTurnDisplay display;
        private readonly string? secret;
        private readonly string label;
        private readonly Channel<bool> inbox=Channel.CreateBounded<bool>(1);
        private readonly SemaphoreSlim reconnecting=new(1);
        private readonly SemaphoreSlim steering=new(1);
        private readonly SemaphoreSlim interaction=new(1);
        private PlatformConnection rpc=null!;
        private PlatformTurnWatch watch=null!;
        private PlatformInterrupt interrupt=null!;
        private PlatformKeyboard editor=null!;
        private PaneControls controls=null!;
        private Task<string?>? keyboard;
        private TaskCompletionSource<bool> connectionReady=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<bool>? receipt;
        private PanePermissions permissions=null!;
        private CancellationTokenSource? wireTurn;
        private CancellationToken turn;
        private bool introduced;
        private bool nativeRequested;
        private string session => sessions.Session;
        private string? control => settings.Control;
        private string? root => settings.Root;
        private WorkbenchStore Database() => sessions.Database();
        private async Task Activity(string value)
        {
            tui.Activity(value);
            await channel.Activity(value);
        }

        internal PaneRuntime(string engine,Engine adapter,string session,PaneSettings settings,string grant,
            CancellationTokenSource stop,PaneChannel channel,PaneStartup startup)
        {
            this.engine=engine;
            this.settings=settings;
            this.grant=grant;
            this.stop=stop;
            this.channel=channel;
            this.startup=startup;
            tui=new(engine,settings.Cwd,settings.AutoApprove,stop.Token,engine=="dsh" ? new DeepSeekTerminalExtension() : null)
            {
                StatusChanged=channel.StatusChanged,
                OptionsChanged=SaveOptions
            };
            sessions=new(engine,adapter,session,settings,grant,tui,startup);
            display=tui.Turn;
            secret=engine=="dsh" ? DeepSeekEngine.Credential(settings.Cwd).Key : null;
            tui.EngineError=error=>display.ErrorNotice(FormatError(error));
            label=engine=="dsh" ? "DeepSeek" : engine;
        }

        private void SaveOptions(string? model,string? effort,string? name,string? approval)
        {
            channel.OptionsChanged();
            sessions.SaveOptions(model,effort,name,approval);
        }

        internal async Task<int> Run(bool fresh)
        {
            using var reconnectGate=reconnecting;
            using var steerGate=steering;
            channel.Attach(tui,display);
            using var turnWatch=new PlatformTurnWatch(detail=>tui.ConnectionStatus(detail==null?null:"stalled",detail));
            watch=turnWatch;
            var history=new PlatformHistory(fresh?null:session);
            using var connection=await sessions.Open(fresh,history);
            rpc=connection;
            channel.OptionsChanged();
            using var paneInterrupt=new PlatformInterrupt(rpc,()=>session,display.Pause,stop);
            interrupt=paneInterrupt;
            interrupt.Listen();
            startup.Stage="收发消息";
            channel.Listen(inbox.Writer);
            using var paneEditor=new PlatformKeyboard(()=>tui.MenuSize,interrupt.Escape,()=>tui.IsIdle,stop.Token);
            editor=paneEditor;
            rpc.Notice=ReceiveNotice;
            rpc.ErrorNotice=notice=>{
                if (notice.TurnScoped) watch.Touch();
                display.ErrorNotice(FormatError(notice.Error),notice.TurnScoped,notice.WillRetry);
            };
            permissions=new PanePermissions(this);
            rpc.Permission=permissions.AskPermission;
            controls=new PaneControls(this);
            controls.Bind();
            tui.Welcome();
            history.Render(session,display,RenderUpdate);
            await RunInput();
            using var close=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (nativeRequested) return 79;
            try { if (rpc.Connected) await rpc.Request("session/close",new {sessionId=session},close.Token); }
            catch (Exception error) when (error is EngineRpcError or IOException or JsonException or OperationCanceledException) { }
            return 0;
        }

        private string Safe(string text)=>string.IsNullOrEmpty(secret) ? text : text.Replace(secret,"[已隐藏]",StringComparison.Ordinal);
        private string FormatError(EngineProtocolError error)=>PlatformErrorText.Format(error,secret);
        private void RenderUpdate(JsonNode update)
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
    }
}
