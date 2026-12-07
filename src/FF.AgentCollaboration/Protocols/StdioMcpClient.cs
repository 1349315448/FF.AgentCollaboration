using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Protocols;

internal sealed class StdioMcpClient(Stream input,Stream output)
{
    internal const int FrameLimit=256*1024;
    internal const int JsonDepth=32;
    private readonly byte[] buffer=new byte[8192];
    private int offset,count,nextId;

    internal async Task Initialize(CancellationToken ct)
    {
        var result=await Request("initialize",new {protocolVersion="2025-11-25",capabilities=new {},
            clientInfo=new {name="ff-workbench",version="1"}},ct);
        if ((string?)result["protocolVersion"] is not ("2025-11-25" or "2025-06-18" or "2025-03-26" or "2024-11-05") ||
            result["capabilities"]?["tools"] is not JsonObject)
            throw new InvalidDataException("MCP 未协商到支持的工具协议");
        await Write(new {jsonrpc="2.0",method="notifications/initialized"},ct);
    }

    internal async Task<JsonArray> List(CancellationToken ct)
    {
        JsonArray tools=[];
        string? cursor=null;
        for(int page=0;page<8;page++)
        {
            var result=await Request("tools/list",cursor==null?new JsonObject():new JsonObject{["cursor"]=cursor},ct);
            if(result["tools"] is not JsonArray entries || tools.Count+entries.Count>128)
                throw new InvalidDataException("MCP 工具列表格式无效或超过上限");
            foreach(var entry in entries)
            {
                if(entry is not JsonObject tool || (string?)tool["name"] is not {Length:>0 and <=128} ||
                    tool["inputSchema"] is not JsonObject)
                    throw new InvalidDataException("MCP 工具声明格式无效");
                tools.Add(tool.DeepClone());
            }
            cursor=(string?)result["nextCursor"];
            if(cursor==null) return tools;
        }
        throw new InvalidDataException("MCP 工具列表分页超过上限");
    }

    internal Task<JsonObject> Call(string tool,JsonObject arguments,CancellationToken ct) =>
        Request("tools/call",new {name=tool,arguments},ct);

    private async Task<JsonObject> Request(string method,object parameters,CancellationToken ct)
    {
        int id=++nextId;
        await Write(new {jsonrpc="2.0",id,method,@params=parameters},ct);
        while(true)
        {
            var message=await Read(ct);
            if((string?)message["jsonrpc"]!="2.0") throw new InvalidDataException("MCP 帧版本无效");
            if(message["method"] is JsonValue request)
            {
                if(message["id"] is { } inbound)
                {
                    if((string?)request=="ping") await Write(new {jsonrpc="2.0",id=inbound,result=new {}},ct);
                    else await Write(new {jsonrpc="2.0",id=inbound,error=new {code=-32601,message="不支持此 MCP 客户端能力"}},ct);
                }
                continue;
            }
            if(message["id"] is not JsonValue value || !value.TryGetValue<int>(out int responseId) || responseId!=id)
                throw new InvalidDataException("MCP 回包编号不匹配");
            if(message["error"] is JsonObject error)
                return new JsonObject{["rpcError"]=error.DeepClone(),["isError"]=true};
            return message["result"] as JsonObject ?? throw new InvalidDataException("MCP 缺少结果对象");
        }
    }

    private async Task Write(object value,CancellationToken ct)
    {
        byte[] json=JsonSerializer.SerializeToUtf8Bytes(value);
        if(json.Length>FrameLimit) throw new InvalidDataException("MCP 请求超过 256 KiB");
        await input.WriteAsync(json,ct);
        await input.WriteAsync("\n"u8.ToArray(),ct);
        await input.FlushAsync(ct);
    }

    private async Task<JsonObject> Read(CancellationToken ct)
    {
        var line=new ArrayBufferWriter<byte>();
        while(true)
        {
            if(offset==count)
            {
                count=await output.ReadAsync(buffer,ct);
                offset=0;
                if(count==0) throw new EndOfStreamException("MCP 进程已退出");
            }
            int newline=Array.IndexOf(buffer,(byte)'\n',offset,count-offset);
            int length=(newline<0?count:newline)-offset;
            if(line.WrittenCount+length>FrameLimit) throw new InvalidDataException("MCP 响应超过 256 KiB");
            line.Write(buffer.AsSpan(offset,length));
            offset+=length;
            if(newline<0) continue;
            offset++;
            ct.ThrowIfCancellationRequested();
            return JsonNode.Parse(line.WrittenSpan,documentOptions:new JsonDocumentOptions{MaxDepth=JsonDepth}) as JsonObject ??
                throw new InvalidDataException("MCP 帧不是 JSON 对象");
        }
    }
}
