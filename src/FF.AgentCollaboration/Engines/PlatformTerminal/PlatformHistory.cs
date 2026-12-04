using System.Text.Json.Nodes;
using System.Text;
using System.Text.RegularExpressions;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed class PlatformHistory(string? expectedSession)
{
    private const int Limit=10;
    private sealed record Turn(string? Session,List<JsonNode> Updates);
    private readonly Queue<Turn> turns=new();
    private bool omitted, previousUser;

    internal void Notice(string method,JsonNode? data)
    {
        if (method!="session/update" || data?["update"] is not JsonObject update) return;
        string? session=(string?)data["sessionId"];
        if (expectedSession!=null && session!=expectedSession) return;
        string? kind=(string?)update["sessionUpdate"];
        if (kind is not ("user_message_chunk" or "agent_message_chunk" or "agent_thought_chunk" or "tool_call" or "tool_call_update")) return;
        bool user=kind=="user_message_chunk";
        if (turns.Count==0 || user && !previousUser)
        {
            turns.Enqueue(new(session,[]));
            if (turns.Count>Limit) { turns.Dequeue(); omitted=true; }
        }
        turns.Last().Updates.Add(update);
        previousUser=user;
    }

    internal void Render(string session,PlatformTurnDisplay display,Action<JsonNode> render)
    {
        var recent=turns.Where(turn=>turn.Session==session).ToArray();
        if (recent.Length==0) return;
        if (omitted)
        {
            Console.WriteLine("\x1b[2m── 已折叠更早历史 ──\x1b[0m");
            display.Marker("divider","已折叠更早历史");
        }
        foreach (var turn in recent)
        {
            display.Begin(replay:true);
            var user=new StringBuilder();
            foreach (var update in turn.Updates)
            {
                if ((string?)update["sessionUpdate"]=="user_message_chunk")
                {
                    user.Append((string?)update["content"]?["text"]);
                    continue;
                }
                RenderUser(user,display);
                render(update);
            }
            RenderUser(user,display);
            display.Finish();
        }
        Console.WriteLine("\x1b[2m── 以上为历史对话 ──\x1b[0m");
        display.Marker("divider","以上为历史对话");
    }

    private const string LegacyIntroduction =
        "这是工作台绑定的会话。优先使用 ff_collab MCP 的 send_to_agent、report_task_status 和 receive_message。" +
        "用 collab_call 调用其他协作命令，用 collab_help 查询参数。MCP 不可用时使用 FF.AgentCollaboration agent CLI。" +
        "收到仅含 MSG_ID 的提醒时先领取正文，回信使用信封指定的对象和 replyTo。";
    private static readonly Regex Envelope=new(
        @"\AMSG_ID: (?<id>[a-fA-F0-9]{8}(?:[a-fA-F0-9]{24})?) \| FROM_AGENT: (?<sender>[^|\r\n]+) \| " +
        @"(?:REPLY_POLICY: (?:none|result_only|required) \| )?(?:TYPE: [^|\r\n]+ \| )?(?<content>(?:MSG: |SUMMARY: |HANDOFF_DOC: )[\s\S]*)",
        RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    private static readonly string[] Metadata=[" | HANDOFF_DOC: "," | ATTACH_FILES: "," | REPLY_TO: "," | RETURN_HINT: "," | GROUP_REPLY: "];

    private static string WithoutIntroduction(string text)
    {
        var introduction=text.StartsWith(PlatformTerminalHost.CollaborationIntroduction,StringComparison.Ordinal)
            ? PlatformTerminalHost.CollaborationIntroduction : LegacyIntroduction;
        if (!text.StartsWith(introduction,StringComparison.Ordinal)) return text;
        var remainder=text.AsSpan(introduction.Length);
        if (remainder.StartsWith(PlatformTerminalHost.DshIntroduction,StringComparison.Ordinal))
            remainder=remainder[PlatformTerminalHost.DshIntroduction.Length..];
        if (remainder.StartsWith("\r\n",StringComparison.Ordinal)) return remainder[2..].ToString();
        return remainder.StartsWith("\n",StringComparison.Ordinal) ? remainder[1..].ToString() : text;
    }

    private static void RenderUser(StringBuilder buffer,PlatformTurnDisplay display)
    {
        if (buffer.Length==0) return;
        string text=WithoutIntroduction(buffer.ToString());
        buffer.Clear();
        var match=Envelope.Match(text);
        if (!match.Success)
        {
            PlatformTerminalHost.ShowInput(null,null,text,0,false);
            display.Input(new(text));
            return;
        }
        string content=match.Groups["content"].Value;
        int end=Metadata.Select(key=>content.IndexOf(key,StringComparison.Ordinal)).Where(index=>index>=0)
            .DefaultIfEmpty(content.Length).Min();
        string body=content[..end];
        body=body.StartsWith("MSG: ",StringComparison.Ordinal) ? body[5..] :
            body.StartsWith("SUMMARY: ",StringComparison.Ordinal) ? body[9..] : "";
        int attachments=0;
        const string attachmentsTag=" | ATTACH_FILES: ";
        int files=content.IndexOf(attachmentsTag,StringComparison.Ordinal);
        if (files>=0)
            attachments=content[(files+attachmentsTag.Length)..].Split(" | ",2)[0].Split("; ",StringSplitOptions.RemoveEmptyEntries).Length;
        var input=new PlatformTurnInput(body,match.Groups["sender"].Value.TrimStart('@'),match.Groups["id"].Value,attachments,
            content.StartsWith("HANDOFF_DOC: ",StringComparison.Ordinal) || content.Contains(" | HANDOFF_DOC: ",StringComparison.Ordinal));
        PlatformTerminalHost.ShowInput(input.ShortId,input.Sender,input.Text,input.Attachments,input.HasDocument);
        display.Input(input);
    }
}
