using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Presentation;

internal static class AgentCli
{
    internal static async Task<int> Run(string[] args)
    {
        try
        {
            if (args.Length == 0 || args is ["--help"] or ["help"])
            {
                Console.WriteLine(JsonSerializer.Serialize(new {
                    usage = "FF.AgentCollaboration agent COMMAND [--field value ... | --json OBJECT | --stdin]",
                    commands = AgentCommands.All.Keys.Select(name => name.Replace('_','-')),
                    help = "COMMAND --help", exits = new { success=0, usage=64, missing=66, unavailable=69, conflict=75, forbidden=77 }
                }));
                return 0;
            }
            string name = args[0].Replace('-','_');
            if (!AgentCommands.All.TryGetValue(name,out var definition))
                return Error(64,"未知命令，使用 agent --help");
            if (args is [_, "--help"])
            {
                var help = definition.DeepClone();
                help["name"] = name.Replace('_','-');
                Console.WriteLine(help.ToJsonString());
                return 0;
            }
            var arguments = args is [_, "--stdin"] ? ["--json", Console.In.ReadToEnd()] : args[1..];
            var input = AgentCommandInput.Parse(arguments,definition["inputSchema"]!);
            var grant = Environment.GetEnvironmentVariable("FF_P0_WINDOW_GRANT");
            if (string.IsNullOrEmpty(grant)) return Error(77,"缺少工作台窗口身份");
            if (!int.TryParse(Environment.GetEnvironmentVariable("FF_AGENT_PORT"),out int port) || port is < 1 or > 65535)
                return Error(69,"缺少本窗口工作台地址");
            using var client = new HttpClient(new SocketsHttpHandler {UseProxy=false,AllowAutoRedirect=false}) {
                BaseAddress=new Uri($"http://127.0.0.1:{port}/api/agent/"),Timeout=TimeSpan.FromMinutes(2)
            };
            client.DefaultRequestHeaders.Add("X-FF-Window-Grant",grant);
            using var response=await client.PostAsJsonAsync("commands/"+name,input);
            string body=await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                return Error((int)response.StatusCode switch { 400=>64,401 or 403=>77,404=>66,409=>75,_=>69 },
                    string.IsNullOrWhiteSpace(body) ? "工作台拒绝了请求" : JsonNode.Parse(body)?["error"]?.GetValue<string>() ?? "工作台拒绝了请求");
            Console.WriteLine(body);
            Console.Out.Flush();
            if (name==CollaborationTools.Receive && JsonNode.Parse(body)?["id"]?.GetValue<string>() is string id)
            {
                using var receipt=await client.PostAsync("receipts/"+id,null);
                if (!receipt.IsSuccessStatusCode) return Error(75,"消息已输出，送达回执待核对");
            }
            if (response.Headers.TryGetValues(DeliveryInbox.HintHeader,out var hints))
                Console.Error.WriteLine(DeliveryInbox.DecodeHint(hints.Single()));
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException or InvalidOperationException or WorkbenchError)
        { return Error(64,ex.Message); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        { return Error(69,ex.Message); }
    }

    private static int Error(int code,string message)
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(new {code,error=message}));
        return code;
    }
}
