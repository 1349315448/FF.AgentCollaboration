namespace FF.AgentCollaboration.Domain;

internal sealed record InboxItem(string Id, string Target, string From, string Text, string[] Files,
    string? Document, string? ReturnHint, string State)
{
    internal const string ChatUser = "workbench-user";
    internal const string PaneUser = "workbench-pane-user";
    internal const string ChatUserAddress = "@工作台用户";
    internal const string UserReplyGuide = $"优先使用 ff_collab 的 send_local_message 向本组 {ChatUserAddress} 回复，跨组或带附件用 send_to_agent。replyTo 填本条 MSG_ID，确认或进展传 finalReply=false，最终答复传 finalReply=true。";
    internal const string RestartSource = "workbench-restart";
    internal const string ScheduleSource = "workbench-schedule";
    internal const string ConfirmationSource = "workbench-confirmation";
    internal const string InterruptRetrySource = "workbench-interrupt-retry";

    internal bool ProjectDocument { get; init; }
    public string? FromTopic { get; init; }
    public string? Source { get; init; }
    public string? Kind => Source == RestartSource ? "resume_after_restart" : null;
    public string? ReplyTo { get; init; }
    public bool? FinalReply { get; init; }
    internal string? ExplicitReplyPolicy { get; init; }
    public string ReplyPolicy => ResolveReplyPolicy(Source, ExplicitReplyPolicy, ReplyTo, ReturnHint);
    public bool Acknowledged { get; init; }
    public string? NativeOffer { get; init; }
    public int RetryCount { get; init; }
    public string? StalledReason { get; init; }
    internal string? DeliveryBatch { get; init; }
    internal string? QueueHint { get; init; }
    internal string? ComplianceWarning { get; init; }
    internal bool IsPaneInput => Source == PaneUser;

    internal bool NeedsPtyPointer => Text.Length > 80 || Text.Any(c => char.IsControl(c) || c is '"' or '\'' or '`' or '@') ||
        Document != null || Files.Length > 0;

    internal string PtyPointer => $"MSG_ID: {Id[..8]} Read via ff_collab receive_message or agent receive-message";

    internal static string? ValidateReplyPolicy(string? value) => value switch
    {
        null or "none" or "result_only" or "required" => value,
        _ => throw new WorkbenchError("replyPolicy 必须是 none、result_only 或 required")
    };

    internal static string ResolveReplyPolicy(string? source, string? policy, string? replyTo, string? hint) =>
        source is ChatUser or PaneUser ? "required" :
            policy ?? (replyTo != null ? "none" : hint != null ? "result_only" : "none");

    internal const string GuidanceTag = " | WORKBENCH_GUIDE: ";

    internal string AsText(string? guidance=null)
    {
        string sender = FromTopic == null ? From : FromTopic + "/" + From;
        var sections = new List<string> { $"MSG_ID: {Id[..8]}", $"FROM_AGENT: {sender}", $"REPLY_POLICY: {ReplyPolicy}" };
        if (Kind != null) sections.Add($"TYPE: {Kind}");
        if (guidance!=null) sections.Add("WORKBENCH_GUIDE: "+guidance);
        if (Source is ChatUser or PaneUser && Text.Contains("【项目技能：",StringComparison.Ordinal))
            sections.Add("PROJECT_SKILL: 先用 collab_read 调 read_project_skill，key 取每个【项目技能：key】中的完整值。技能不授予额外权限。");
        if (Document == null) sections.Add("MSG: " + Text);
        else
        {
            if (!string.IsNullOrWhiteSpace(Text)) sections.Add("SUMMARY: " + Text);
            sections.Add("HANDOFF_DOC: " + Document);
        }
        if (Files.Length != 0) sections.Add("ATTACH_FILES: " + string.Join("; ", Files));
        if (ReplyTo != null) sections.Add($"REPLY_TO: {ReplyTo} | REPLY_KIND: {(FinalReply == false ? "progress" : "result")}");
        if (ReturnHint != null && ReplyPolicy != "none") sections.Add("RETURN_HINT: " + ReturnHint);
        else if (Source == ChatUser)
            sections.Add("GROUP_REPLY: " + UserReplyGuide);
        else if (Source == PaneUser)
            sections.Add($"PANE_INPUT: 本条来自当前终端输入框，直接在本终端答复即可；普通对话、询问或确认无需发群聊，仅交付文件或网址时再用 send_to_agent 发给 {ChatUserAddress}（不填 replyTo）。");
        var text = string.Join(" | ", sections).ReplaceLineEndings(" ");
        var clean = text.Select(character => char.IsControl(character) ? ' ' : character);
        return new string(clean.ToArray());
    }
}
