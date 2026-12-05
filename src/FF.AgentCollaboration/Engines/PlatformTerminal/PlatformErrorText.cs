using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Engines;

internal static class PlatformErrorText
{
    internal static string Format(EngineProtocolError error,string? secret=null)
    {
        string message=error.Text??"";
        if (!string.IsNullOrEmpty(secret)) message=message.Replace(secret,"[已隐藏]",StringComparison.Ordinal);
        message=DiagnosticText.EngineMessage(message.ReplaceLineEndings("\n")).Trim();
        string code=error.Code??"";
        if (!string.IsNullOrEmpty(secret)) code=code.Replace(secret,"[已隐藏]",StringComparison.Ordinal);
        code=DiagnosticText.EngineMessage(code.ReplaceLineEndings(" ")).Trim();
        if (string.IsNullOrWhiteSpace(message)) message="引擎未提供错误详情。";
        return Limit(code.Length==0 ? message : $"[{Limit(code,80)}] {message}");
    }

    internal static string Limit(string text,int limit=PlatformTranscriptEntry.ErrorLimit)
    {
        if (text.Length<=limit) return text;
        int end=limit-1;
        if (char.IsHighSurrogate(text[end-1])) end--;
        return text[..end]+"…";
    }
}
