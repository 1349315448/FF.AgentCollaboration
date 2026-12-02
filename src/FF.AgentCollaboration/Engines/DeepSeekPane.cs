using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed partial class DeepSeekEngine
{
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
            string? mcpConfiguration=Environment.GetEnvironmentVariable(McpLaunchEnvironment);
            Environment.SetEnvironmentVariable(McpLaunchEnvironment,null);
            bool autoApprove=string.Equals(Environment.GetEnvironmentVariable(ApprovalEnvironment),"auto",StringComparison.OrdinalIgnoreCase);
            Environment.SetEnvironmentVariable(ApprovalEnvironment,null);
            var mcpServers=JsonSerializer.Deserialize<JsonArray>(mcpConfiguration??"[]") ?? new JsonArray();
            string cwd=Directory.GetCurrentDirectory();
            var tui=new DeepSeekPaneTui(cwd,autoApprove,stop.Token);
            Console.WriteLine("正在连接 DeepSeek Harness…");
            using var boot=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var rpc=await Connect(cwd,boot.Token,session);
            stage=mcpServers.Count==0 ? "恢复会话" : "恢复会话并连接托管 MCP";
            boot.CancelAfter(TimeSpan.FromSeconds(60));
            var resumed=await rpc.Request("session/resume",new {sessionId=session,cwd,mcpServers},boot.Token);
            var (secret,_)=Credential(cwd);
            string Safe(string text)=>string.IsNullOrEmpty(secret) ? text : text.Replace(secret,"[已隐藏]",StringComparison.Ordinal);
            tui.Config(resumed["configOptions"]);
            foreach (var (key,variable) in new[]{("model","FF_DSH_MODEL"),("reasoning_effort","FF_DSH_EFFORT")})
                if (Environment.GetEnvironmentVariable(variable) is {Length:>0} option)
                    await tui.Select(rpc,session,key,option,boot.Token);
            using var interrupt=new DeepSeekInterrupt(rpc,session,stop);
            interrupt.Listen();
            CancellationToken turn=default;
            stage="收发消息";
            var inbox=Channel.CreateBounded<bool>(1);
            _=WatchInbox(client,inbox.Writer,stop.Token);
            Task<string?>? keyboard=null;
            Task<bool>? available=null;
            TaskCompletionSource<bool>? receipt=null;
            bool introduced=false;
            Task<string?> ReadKeyboard() => keyboard ??= Task.Run(Console.ReadLine);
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
                        State("DeepSeek 工具 · "+Safe(DescribeToolCall(update)));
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
                    if (tui.AutoApprove && (string?)(allowOnce?["optionId"] ?? allowAlways?["optionId"]) is { } autoOptionId)
                    {
                        Console.WriteLine();
                        Console.WriteLine($"\x1b[90m  ✓ [自动审批] {detail}\x1b[0m");
                        return new {outcome=new {outcome="selected",optionId=autoOptionId}};
                    }
                    if ((string?)allowOnce?["optionId"] is { } optionId)
                    {
                        Console.WriteLine();
                        Console.WriteLine("\x1b[90m╭─ 工具审批 ─────────────╮\x1b[0m");
                        State("DeepSeek 等待审批 · "+detail);
                        Console.WriteLine(allowAlways!=null
                            ? "│ [y] 允许本次   [a] 始终允许   [Enter/n] 拒绝"
                            : "│ [y] 允许本次   [Enter/n] 拒绝");
                        Console.WriteLine("\x1b[90m╰──────────────────────╯\x1b[0m");
                        using var permission=CancellationTokenSource.CreateLinkedTokenSource(ct,turn);
                        string? reply;
                        try { reply=(await TakeKeyboard(permission.Token))?.Trim(); }
                        catch (OperationCanceledException) when (turn.IsCancellationRequested)
                        { return new {outcome=new {outcome="cancelled"}}; }
                        State("DeepSeek 正在处理…");
                        if (string.Equals(reply,"a",StringComparison.OrdinalIgnoreCase) && (string?)allowAlways?["optionId"] is { } alwaysId)
                            return new {outcome=new {outcome="selected",optionId=alwaysId}};
                        if (string.Equals(reply,"y",StringComparison.OrdinalIgnoreCase) || string.Equals(reply,"yes",StringComparison.OrdinalIgnoreCase))
                            return new {outcome=new {outcome="selected",optionId}};
                    }
                }
                return new {outcome=new {outcome="cancelled"}};
            };
            tui.Welcome();
            bool showPrompt=true;
            while (!stop.IsCancellationRequested)
            {
                if (showPrompt && tui.Menu==null)
                {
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
                        if (!await tui.Command(text,rpc,session,stop.Token)) break;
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
                    text=(string?)message?["message"];
                }
                if (string.IsNullOrWhiteSpace(text)) continue;
                showPrompt=true;
                Console.WriteLine();
                State("DeepSeek 正在处理…");
                turn=interrupt.Begin();
                if (id!=null) receipt=new(TaskCreationOptions.RunContinuationsAsynchronously);
                var reporting=id==null ? Task.CompletedTask : ReportClaim(client,id,receipt!.Task,stop.Token);
                try
                {
                    string prompt=introduced ? text : CollaborationIntroduction+text;
                    var outcome=await rpc.Request("session/prompt",new {sessionId=session,prompt=new[]{new {type="text",text=prompt}}},stop.Token);
                    bool completed=(string?)outcome["stopReason"] is "end_turn" or "max_tokens" or "max_turn_requests" or "refusal";
                    receipt?.TrySetResult(completed);
                    introduced |= completed || receipt?.Task is {IsCompletedSuccessfully:true,Result:true};
                }
                catch (EngineRpcError error)
                {
                    Console.WriteLine(error.RemoteMessage.Contains("authentication",StringComparison.OrdinalIgnoreCase)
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
                }
                Console.WriteLine();
                inbox.Writer.TryWrite(true);
            }
            using var close=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await rpc.Request("session/close",new {sessionId=session},close.Token);
            return 0;
        }
        catch (Exception error) when (error is IOException or WorkbenchError or EngineRpcError or HttpRequestException or OperationCanceledException or JsonException)
        {
            Console.Error.WriteLine($"DeepSeek Harness 在「{stage}」阶段中断（{error.GetType().Name}），请核对 dsh 安装、凭据和会话来源。");
            return 1;
        }
        finally { await stop.CancelAsync(); }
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
        Console.WriteLine("\nDeepSeek 收件回执未确认，请在工作台核对消息状态。");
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
