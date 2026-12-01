using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed class DeepSeekEngine(string cwd) : Engine
{
    internal override EngineCapabilities Capabilities => new("审批权限", [], ["new","resume","archive","restore"], false, false, false);
    internal override bool SupportsDedicatedReader => false;
    internal override string ApprovalKeys => "";
    internal override string[] LoginArguments => [];
    internal override async Task<EngineAccount> Account(CancellationToken ct)
    {
        if (EngineExecutable.TryFindExecutable("dsh")==null)
            return new("unavailable") {Message="请安装 DeepSeek Harness CLI（dsh）"};
        using var rpc=await Connect(cwd,ct);
        return new("configured") {Message="已连接 dsh，模型和凭据由 DeepSeek Harness 配置管理"};
    }

    private static async Task<RpcPipe> Connect(string folder,CancellationToken ct)
    {
        var rpc=new RpcPipe(EngineExecutable.FindExecutable("dsh"),["--profile","acp"],folder,null);
        try
        {
            var info=await rpc.Request("initialize",new {protocolVersion=1,clientCapabilities=new {}},ct);
            if ((int?)info["protocolVersion"]!=1 ||
                info["agentCapabilities"]?["sessionCapabilities"]?["resume"]==null)
                throw new WorkbenchError("请安装支持 ACP v1 会话恢复的 DeepSeek Harness",WorkbenchFailure.Unavailable);
            return rpc;
        }
        catch { rpc.Dispose(); throw; }
    }

    internal override async Task<string> NewSession(string title,string? model,string? source,CancellationToken ct)
    {
        using var rpc=await Connect(cwd,ct);
        var created=await rpc.Request("session/new",new {cwd,mcpServers=Array.Empty<object>()},ct);
        var id=(string?)created["sessionId"];
        if (id==null || !ValidSessionId(id))
            throw new WorkbenchError("dsh 未返回可恢复的会话编号",WorkbenchFailure.Unavailable);
        await rpc.Request("session/close",new {sessionId=id},ct);
        return id;
    }

    internal override async Task<IReadOnlyList<HistorySession>> ListSessions(CancellationToken ct,bool archived)
    {
        using var rpc=await Connect(cwd,ct);
        var sessions=new List<HistorySession>();
        string? cursor=null;
        do
        {
            var page=await rpc.Request("session/list",new {cwd,cursor},ct);
            foreach (var entry in page["sessions"]?.AsArray() ?? new JsonArray())
                if ((string?)entry?["sessionId"] is { } id && ValidSessionId(id))
                    sessions.Add(new(id,(string?)entry?["title"]??id,cwd,(string?)entry?["updatedAt"]));
            cursor=(string?)page["nextCursor"];
        } while (cursor!=null && sessions.Count<500);
        return sessions;
    }

    internal override Task<EngineQuota> ReadQuota(CancellationToken ct) =>
        Task.FromResult(new EngineQuota(false,"DeepSeek 用量由模型供应方管理。"));
    internal override Task ChangeHistory(string id,string action,CancellationToken ct) =>
        throw new WorkbenchError("工作台支持本地归档和恢复 dsh 会话");

    internal override List<string> NativeArguments(AgentWindow window,EngineMcp mcp,string? newTitle,string? forkSource)
    {
        var id=window.Session ?? throw new WorkbenchError("缺少 dsh 会话编号");
        return string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath),"dotnet",StringComparison.OrdinalIgnoreCase)
            ? [Assembly.GetExecutingAssembly().Location,"dsh-pane",id] : ["dsh-pane",id];
    }

    internal override Task<TerminalLaunch> PrepareTerminal(AgentWindow window,EngineMcp mcp,string? newTitle,
        string? forkSource,bool reopening,CancellationToken ct) =>
        Task.FromResult(new TerminalLaunch(NativeArguments(window,mcp,newTitle,forkSource),null) {NativeInbox=true});

    // The pane uses stdio for ACP and the workbench's authenticated inbox for durable input.
    internal static async Task<int> RunPane(string session)
    {
        if (!Guid.TryParse(session,out _) || !int.TryParse(Environment.GetEnvironmentVariable("FF_AGENT_PORT"),out var port) ||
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
            string cwd=Directory.GetCurrentDirectory();
            using var boot=new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var rpc=await Connect(cwd,boot.Token);
            stage="恢复会话";
            await rpc.Request("session/resume",new {sessionId=session,cwd,mcpServers=Array.Empty<object>()},boot.Token);
            stage="收发消息";
            var inbox=Channel.CreateBounded<bool>(1);
            _=WatchInbox(client,inbox.Writer,stop.Token);
            Task<string?>? keyboard=null;
            Task<bool>? available=null;
            Task<string?> ReadKeyboard() => keyboard ??= Task.Run(Console.ReadLine);
            async Task<string?> TakeKeyboard()
            {
                var value=await ReadKeyboard();
                keyboard=null;
                return value;
            }
            rpc.Notice=(method,data)=>
            {
                var update=data?["update"];
                if (method=="session/update" && (string?)data?["sessionId"]==session &&
                    (string?)update?["sessionUpdate"]=="agent_message_chunk")
                    Console.Write(Printable((string?)update?["content"]?["text"]));
            };
            rpc.Permission=async (data,ct)=>
            {
                var option=data?["options"]?.AsArray().FirstOrDefault(item=>(string?)item?["kind"]=="allow_once");
                if ((string?)data?["sessionId"]==session && (string?)option?["optionId"] is { } optionId)
                {
                    string confirmation=Guid.NewGuid().ToString("N")[..8];
                    Console.WriteLine();
                    State("DeepSeek 等待审批 · "+Printable((string?)data?["toolCall"]?["title"]));
                    Console.WriteLine($"输入 {confirmation} 允许本次，直接回车拒绝。");
                    if (await TakeKeyboard().WaitAsync(ct)==confirmation)
                        return new {outcome=new {outcome="selected",optionId}};
                }
                return new {outcome=new {outcome="cancelled"}};
            };
            Console.WriteLine("DeepSeek Harness 已连接。可以从下方输入框发送消息。");
            while (!stop.IsCancellationRequested)
            {
                State("dsh >");
                available ??= inbox.Reader.ReadAsync(stop.Token).AsTask();
                string? text, id=null;
                if (await Task.WhenAny(ReadKeyboard(),available)==keyboard)
                {
                    text=await TakeKeyboard();
                    if (text==null) break;
                }
                else
                {
                    available=null;
                    using var response=await client.PostAsJsonAsync("commands/"+CollaborationTools.Receive,new {},stop.Token);
                    response.EnsureSuccessStatusCode();
                    var message=await response.Content.ReadFromJsonAsync<JsonObject>(stop.Token);
                    id=(string?)message?["id"];
                    text=(string?)message?["message"];
                }
                if (string.IsNullOrWhiteSpace(text)) continue;
                State("DeepSeek 正在处理…");
                try
                {
                    await rpc.Request("session/prompt",new {sessionId=session,prompt=new[]{new {type="text",text}}},stop.Token);
                    if (id!=null)
                    {
                        using var receipt=await client.PostAsync("receipts/"+id,null,stop.Token);
                        receipt.EnsureSuccessStatusCode();
                    }
                }
                catch (EngineRpcError error)
                {
                    Console.WriteLine(error.RemoteMessage.Contains("authentication",StringComparison.OrdinalIgnoreCase)
                        ? "\nDeepSeek 模型认证失败，请在 dsh 的凭据配置中核对 API Key。"
                        : "\nDeepSeek 请求未完成，请核对 dsh 模型和会话配置。");
                }
                Console.WriteLine();
                inbox.Writer.TryWrite(true);
            }
            using var close=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await rpc.Request("session/close",new {sessionId=session},close.Token);
            return 0;
        }
        catch (Exception error) when (error is IOException or WorkbenchError or EngineRpcError or HttpRequestException or OperationCanceledException)
        {
            Console.Error.WriteLine($"DeepSeek Harness 在「{stage}」阶段中断（{error.GetType().Name}），请核对 dsh 安装、凭据和会话来源。");
            return 1;
        }
        finally { await stop.CancelAsync(); }
    }

    private static string Printable(string? value) =>
        new((value??"").Where(c=>!char.IsControl(c) || c is '\n' or '\t').ToArray());

    private static void State(string label) => Console.WriteLine("\x1b[1m"+label+"\x1b[0m");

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
