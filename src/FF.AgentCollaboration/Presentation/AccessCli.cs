using System.Text.Json;
using System.Net.Http.Json;
using System.Text;

namespace FF.AgentCollaboration.Presentation;

internal static class AccessCli
{
    internal static async Task<int> Run(string[] args)
    {
        if (args is ["--help"] or [])
        {
            Console.WriteLine("FF.AgentCollaboration access unlock [--port <port>]");
            Console.WriteLine("FF.AgentCollaboration access issue-key [--out <path>] [--port <port>]");
            Console.WriteLine("FF.AgentCollaboration access set-code [--port <port>]");
            return 0;
        }
        if(args[0] is not ("unlock" or "issue-key" or "set-code")) return Error(64,"未知 access 子命令");
        string? value = Environment.GetEnvironmentVariable("FF_AGENT_PORT");
        string? output=null;
        for(int index=1;index<args.Length;index+=2)
        {
            if(index+1>=args.Length) return Error(64,"access 参数缺少值");
            if(args[index]=="--port") value=args[index+1];
            else if(args[index]=="--out" && args[0]=="issue-key") output=args[index+1];
            else return Error(64,"未知 access 参数");
        }
        if (!int.TryParse(value ?? "5186",out int port) || port is < 1 or > 65535)
            return Error(64,"工作台端口无效");
        bool issue=args[0]=="issue-key";
        using var client = new HttpClient(new SocketsHttpHandler {UseProxy=false,AllowAutoRedirect=false})
            { Timeout=TimeSpan.FromSeconds(issue ? 12 : 5) };
        bool setCode=args[0]=="set-code";
        string route=issue?"devices/cli-key":setCode?"privacy/cli-code":"privacy/cli-unlock";
        using var request = new HttpRequestMessage(setCode?HttpMethod.Put:HttpMethod.Post,$"http://127.0.0.1:{port}/api/access/{route}");
        request.Headers.Add("X-FF-Access",args[0]);
        if(setCode)request.Content=JsonContent.Create(new {code=ReadCode()});
        try
        {
            using var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                var error=await response.Content.ReadAsStringAsync();
                string? message=null;
                try {using var body=JsonDocument.Parse(error); message=body.RootElement.GetProperty("error").GetString();}
                catch(Exception failure) when(failure is JsonException or KeyNotFoundException or InvalidOperationException) { }
                return Error(69,message ?? (issue?"工作台未签发钥匙":"工作台未解除本机锁屏"));
            }
            if(issue)
            {
                var path=Path.GetFullPath(output ?? $"workbench-{Guid.NewGuid():N}.ffkey");
                byte[] key=await response.Content.ReadAsByteArrayAsync();
                var options=new FileStreamOptions {Access=FileAccess.Write,Mode=FileMode.CreateNew,Share=FileShare.None};
                if(!OperatingSystem.IsWindows()) options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
                await using var destination=new FileStream(path,options);
                await destination.WriteAsync(key);
                Console.WriteLine(JsonSerializer.Serialize(new {path}));
                return 0;
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        { return Error(69,"无法连接本机工作台"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { return Error(73,"无法创建钥匙文件。请选择可写的新路径"); }
        Console.WriteLine(setCode?"{\"configured\":true}":"{\"unlocked\":true}");
        return 0;
    }

    private static string? ReadCode()
    {
        if(Console.IsInputRedirected)return Console.ReadLine();
        Console.Error.Write("输入本机锁屏码：");
        var input=new StringBuilder();
        while(true)
        {
            var key=Console.ReadKey(intercept:true);
            if(key.Key==ConsoleKey.Enter)break;
            if(key.Key==ConsoleKey.Backspace && input.Length>0)input.Length--;
            else if(input.Length<32 && !char.IsControl(key.KeyChar))input.Append(key.KeyChar);
        }
        Console.Error.WriteLine();
        return input.ToString();
    }

    private static int Error(int code,string message)
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(new {code,error=message}));
        return code;
    }
}
