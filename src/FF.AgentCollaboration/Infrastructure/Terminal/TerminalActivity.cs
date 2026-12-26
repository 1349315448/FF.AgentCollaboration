namespace FF.AgentCollaboration.Infrastructure.Terminal;

// 显示优先级只依赖本次观察值。时钟、输入保护与实际可投递判定仍归会话管理。
internal static class TerminalActivity
{
    internal static bool IsReadyScreen(string? screen) =>
        screen is "blocked" or "running" or "active" or "draft" or "idle" or "clear";

    internal static string Classify(string? screen, bool idle, bool inputReady, bool observed,
        bool startupConfirmed, bool workingWithoutPrompt) => screen switch
    {
        "blocked" => "waiting",
        _ when observed && !startupConfirmed => "starting",
        "running" or "active" => "working",
        "draft" or "idle" => "idle",
        _ => idle || inputReady || !workingWithoutPrompt ? "idle" : "working"
    };

    internal static string WaitReason(bool picker, bool composing, bool draft, bool keyboardWait, bool observed)
    {
        if (picker) return "成员选择器已打开";
        if (composing) return "输入法正在组字";
        if (draft) return "终端有待发送草稿";
        if (keyboardWait) return "刚有键盘输入";
        return observed ? "等待可写输入提示" : "原生终端需展开窗格";
    }
}
