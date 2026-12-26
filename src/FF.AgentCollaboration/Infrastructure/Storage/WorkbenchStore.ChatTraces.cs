using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeChatTraces() => Exec("""
        CREATE TABLE IF NOT EXISTS chat_trace(
            id INTEGER PRIMARY KEY, window_id TEXT NOT NULL,generation TEXT NOT NULL,turn INTEGER NOT NULL,
            shared INTEGER NOT NULL,hidden INTEGER NOT NULL,complete INTEGER NOT NULL,
            thought_ms INTEGER NOT NULL,counts TEXT NOT NULL,failed INTEGER NOT NULL,
            answer TEXT,truncated INTEGER NOT NULL,UNIQUE(window_id,generation,turn));
        CREATE TABLE IF NOT EXISTS chat_trace_link(
            receipt TEXT NOT NULL,trace INTEGER NOT NULL,PRIMARY KEY(receipt,trace));
        CREATE INDEX IF NOT EXISTS chat_trace_reverse ON chat_trace_link(trace);
        """);

    internal (string Topic,bool Visible)? SaveChatTrace(string window,string grant,string generation,long turn,TurnOrigin origin,TraceSnapshot? snapshot) =>
        Atomic(() => new ChatTraceRepository(Db).SaveChatTrace(window, grant, generation, turn, origin, snapshot));

    internal List<TraceRow> ChatTraces(string topic,string[] ids,bool detail=false) =>
        ReadSnapshot(() => new ChatTraceRepository(Db).ChatTraces(topic, ids, detail));
}
