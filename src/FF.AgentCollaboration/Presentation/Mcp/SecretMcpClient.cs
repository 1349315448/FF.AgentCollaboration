using System.IO.Pipes;
using System.Text;

namespace FF.AgentCollaboration.Presentation.McpServer;

internal static class SecretMcpClient
{
    internal static async Task<int> Run(string name,string ticket)
    {
        if(!name.StartsWith("ff-secret-mcp-",StringComparison.Ordinal) || ticket.Length!=64 || !ticket.All(char.IsAsciiHexDigit)) return 64;
        using var pipe=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(3000);
            await pipe.WriteAsync(Encoding.ASCII.GetBytes(ticket));
            var input=Task.Run(()=>Console.OpenStandardInput().CopyToAsync(pipe));
            var output=pipe.CopyToAsync(Console.OpenStandardOutput());
            await await Task.WhenAny(input,output);
            return 0;
        }
        catch(Exception error) when(error is IOException or TimeoutException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("工作台托管 MCP 授权不可用");
            return 1;
        }
    }
}
