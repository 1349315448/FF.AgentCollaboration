using System.Text.Json;
using FF.AgentCollaboration.Protocols;

namespace FF.AgentCollaboration.Application;

// Only these typed counters and allowlisted codes may leave the negotiation.
internal sealed record PortalCounts(int Host=0,int Srflx=0,int Prflx=0,int Relay=0,int V4=0,int V6=0,bool MdnsSeen=false);

internal sealed record PortalDiagnostic(string TraceId,string Stage,string Reason,string Transport="encrypted-relay",
    long GatherMs=0,long AnswerMs=0,long ChannelMs=0,long TotalMs=0,PortalCounts? Counts=null,bool GatherTimedOut=false)
{
    internal PortalDiagnostic Answer(JsonElement answer,long elapsed) => this with
    {
        Stage="gather",
        Reason=answer.TryGetProperty("reason",out var r) && r.GetString()=="no_candidates"?"no_candidates":"worker_error",
        GatherMs=answer.TryGetProperty("gatherMs",out var ms)?ms.GetInt64():0,
        AnswerMs=elapsed,
        Counts=answer.TryGetProperty("counts",out var counts)?counts.Deserialize<PortalCounts>(RemoteFrames.Json):null,
        GatherTimedOut=answer.TryGetProperty("gatherTimedOut",out var timeout) && timeout.ValueKind==JsonValueKind.True
    };

    internal PortalDiagnostic Selected(JsonElement result) => this with
    {
        Transport=result.TryGetProperty("transport",out var path) && path.GetString() is "direct-lan" or "direct-wan" or "turn-relay"
            ? path.GetString()! : "unknown",
        Stage="ready",Reason="ok"
    };

    internal PortalDiagnostic Fallback(string? reason) => reason switch
    {
        "relay_only" or "unsupported_rtc" => this with {Stage="init",Reason=reason},
        "no_candidates" or "gather_timeout" => this with {Stage="gather",Reason=reason},
        "answer_timeout" => this with {Stage="answer",Reason=reason},
        "ice_failed" => this with {Stage="ice",Reason=reason},
        "dc_probe_timeout" or "dc_load_timeout" or "dc_send_error" => this with {Stage="channel",Reason=reason},
        "channel_timeout" => this with {Stage="channel",Reason="channel_timeout"},
        _ => this with {Stage="init",Reason="relay_only"}
    };
}
