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
                    commands = AgentOperations.Commands.Keys.Select(name => name.Replace('_','-')),
                    help = "COMMAND --help", exits = new { success=0, usage=64, missing=66, unavailable=69, conflict=75, forbidden=77 }
                }));
                return 0;
            }
            string name = args[0].Replace('-','_');
            if (!AgentOperations.Commands.TryGetValue(name,out var definition))
                return Error(64,"未知命令，使用 agent --help");
            if (args is [_, "--help"])
            {
                var help = definition.DeepClone();
                help["name"] = name.Replace('_','-');
                Console.WriteLine(help.ToJsonString());
                return 0;
            }
            var input = Arguments(args[1..],definition["inputSchema"]!);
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

    internal static JsonObject Arguments(string[] args,JsonNode schema)
    {
        JsonObject input;
        if (args is ["--json", _] or ["--stdin"])
            input=JsonNode.Parse(args.Length==1?Console.In.ReadToEnd():args[1]) as JsonObject ?? throw new ArgumentException("参数须为 JSON 对象");
        else
        {
            input=new JsonObject();
            for (int i=0;i<args.Length;i+=2)
            {
                if (!args[i].StartsWith("--") || i+1==args.Length) throw new ArgumentException("需要 --字段 值");
                string key=args[i][2..];
                var type=schema["properties"]?[key]?["type"] ?? throw new ArgumentException("未知参数 "+key);
                string value=args[i+1];
                input.Add(key,type.ToString()=="string" || type is JsonArray && value is not ("true" or "false")
                    ? JsonValue.Create(value) : JsonNode.Parse(value));
            }
        }
        AgentOperations.Validate(schema,input);
        return input;
    }

    private static int Error(int code,string message)
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(new {code,error=message}));
        return code;
    }
}
