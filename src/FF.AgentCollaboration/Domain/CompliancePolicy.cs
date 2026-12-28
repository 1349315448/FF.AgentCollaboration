using System.Text.RegularExpressions;

namespace FF.AgentCollaboration.Domain;

// 进程内轻量合规纯规则：只守高确定性硬边界（密钥、幂等、契约、精确报错），不做重型流程审批。
internal static class CompliancePolicy
{
    internal const int ReleaseNotesMaxLength = 1000;
    internal const int ReleaseNotesMinHan = 2;

    // 与 plugins/workbench-release/mcp/manifest.mjs 保持逐字一致（BMP 基本区 + 扩展 A 区）。
    private static readonly Regex HanChar = new(@"[\u3400-\u4dbf\u4e00-\u9fff]", RegexOptions.CultureInvariant);

    private static readonly Regex PrivateKeyHeader = new(
        @"-----BEGIN (?:[A-Z0-9_-]+ )*PRIVATE KEY(?: BLOCK)?-----",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PrivateKeyWithBody = new(
        @"-----BEGIN (?:[A-Z0-9_-]+ )*PRIVATE KEY(?: BLOCK)?-----\s+[A-Za-z0-9+/=]{40,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 使用 ASCII 字母数字边界而非 \b（防中文紧邻漏检）或 _（防 val_ghp_ 前缀漏检）。
    private static readonly (string Kind, Regex Pattern)[] SecretPatterns =
    [
        ("私钥块", PrivateKeyHeader),
        ("GitHub 访问令牌", new(@"(?<![A-Za-z0-9])(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{30,}(?![A-Za-z0-9])|(?<![A-Za-z0-9])github_pat_[A-Za-z0-9_]{30,}(?![A-Za-z0-9])", RegexOptions.CultureInvariant)),
        ("API 密钥", new(@"(?<![A-Za-z0-9-])sk-(?:proj-|ant-api\d+-)?[A-Za-z0-9_-]{24,}(?![A-Za-z0-9-])", RegexOptions.CultureInvariant)),
        ("AWS 访问密钥", new(@"(?<![A-Za-z0-9])AKIA[0-9A-Z]{16}(?![A-Za-z0-9])", RegexOptions.CultureInvariant)),
        ("Slack 令牌", new(@"(?<![A-Za-z0-9-])xox[baprs]-[A-Za-z0-9-]{20,}(?![A-Za-z0-9-])", RegexOptions.CultureInvariant)),
        ("JWT/Bearer 令牌", new(@"(?<![A-Za-z0-9])Bearer[ \t]+(?:eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}|[A-Za-z0-9._~+/=-]{32,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("工作台凭证", new(@"(?<![A-Za-z0-9])ff_grant_[A-Za-z0-9_-]{20,}(?![A-Za-z0-9])", RegexOptions.CultureInvariant))
    ];

    private static readonly Regex PureAckNoise = new(
        @"\A(?:收到|已收到|收到啦|已接手|已领取|了解|知道了|好的|好哒|正在处理|正在构建|正在跑|处理中|执行中|ok|okay|ack|got it)(?:[。！!.,，~～\s]|请稍等|稍后回报|马上开始|这就处理)*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RealBlockerHint = new(
        @"缺|阻|错|失败|异常|超时|权限|拒绝|无法|冲突|无效|崩|停|未|40[1349]|50\d",
        RegexOptions.CultureInvariant);

    private static readonly Regex RequestIdPattern = new(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);

    private static bool IsTrimChar(char c) => char.IsWhiteSpace(c) || c == '\ufeff';

    internal static void CheckReleaseNotes(string? notes, WorkbenchFailure failure = WorkbenchFailure.Conflict)
    {
        if (notes is null || notes.Length == 0 || IsTrimChar(notes[0]) || IsTrimChar(notes[^1]) || notes.Any(char.IsControl))
            throw new WorkbenchError(
                $"[RELEASE_NOTES_INVALID] notes：发布说明为空、含首尾空白或控制字符。修复：填写不含控制字符与首尾空白的中文发布说明（1–{ReleaseNotesMaxLength} 字符，至少 {ReleaseNotesMinHan} 个汉字）；未生成清单。",
                failure);
        if (notes.Length > ReleaseNotesMaxLength)
            throw new WorkbenchError(
                $"[RELEASE_NOTES_INVALID] notes：当前 {notes.Length}/{ReleaseNotesMaxLength} 字符。修复：精简至 {ReleaseNotesMaxLength} 字符以内且保留至少 {ReleaseNotesMinHan} 个汉字；未生成清单。",
                failure);
        int hanCount = HanChar.Count(notes);
        if (hanCount < ReleaseNotesMinHan)
            throw new WorkbenchError(
                $"[RELEASE_NOTES_INVALID] notes：当前仅含 {hanCount}/{ReleaseNotesMinHan} 个汉字。修复：补充简洁可读的中文发布说明（至少 {ReleaseNotesMinHan} 个汉字）；未生成清单。",
                failure);
    }

    internal static string? FindSecretKind(string? text, bool allowBareKeyHeader = false)
    {
        if (string.IsNullOrEmpty(text)) return null;
        foreach (var (kind, pattern) in SecretPatterns)
        {
            var effective = allowBareKeyHeader && pattern == PrivateKeyHeader ? PrivateKeyWithBody : pattern;
            if (effective.IsMatch(text)) return kind;
        }
        return null;
    }

    // 仅返回密钥类别，严禁把匹配到的明文写入错误消息或日志。
    internal static void RequireNoPlaintextSecret(string? text, string field, string outcome, bool allowBareKeyHeader = false)
    {
        if (FindSecretKind(text, allowBareKeyHeader) is { } kind)
            throw new WorkbenchError($"[SECRET_DETECTED] {field}：检测到明文{kind}。修复：移除明文或改用工作台密钥托管后重试；{outcome}。");
    }

    internal static void RequireCardSecrets(UserConfirmationRequest request)
    {
        RequireNoPlaintextSecret(request.RequestId, "requestId", "未建卡");
        RequireNoPlaintextSecret(request.Title, "title", "未建卡");
        RequireNoPlaintextSecret(request.Summary, "summary", "未建卡");
        RequireNoPlaintextSecret(request.Details, "details", "未建卡");
        RequireNoPlaintextSecret(request.RiskNote, "riskNote", "未建卡");
        RequireNoPlaintextSecret(request.ConfirmLabel, "confirmLabel", "未建卡");
        RequireNoPlaintextSecret(request.RejectLabel, "rejectLabel", "未建卡");
        RequireNoPlaintextSecret(request.Command, "command", "未建卡", allowBareKeyHeader: true);
        RequireNoPlaintextSecret(request.Version, "version", "未建卡");
        RequireNoPlaintextSecret(request.KeyName, "keyName", "未建卡");
        RequireNoPlaintextSecret(request.PayloadPath, "payloadPath", "未建卡");
        RequireNoPlaintextSecret(request.PublicKeyPath, "publicKeyPath", "未建卡");
        RequireNoPlaintextSecret(request.SecretName, "secretName", "未建卡");
        RequireNoPlaintextSecret(request.PluginId, "pluginId", "未建卡");
        RequireNoPlaintextSecret(request.PluginPath, "pluginPath", "未建卡");
        if (request.Schedule is { } schedule)
        {
            RequireNoPlaintextSecret(schedule.Name, "schedule.name", "未建卡");
            RequireNoPlaintextSecret(schedule.Message, "schedule.message", "未建卡");
        }
        if (request.Fields is { } fields)
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i] is not { } field) continue;
                RequireNoPlaintextSecret(field.Label, $"fields[{i}].label", "未建卡");
                RequireNoPlaintextSecret(field.Value, $"fields[{i}].value", "未建卡");
            }
        if (request.Choices is { } choices)
            for (int i = 0; i < choices.Length; i++)
            {
                if (choices[i] is not { } choice) continue;
                RequireNoPlaintextSecret(choice.Id, $"choices[{i}].id", "未建卡");
                RequireNoPlaintextSecret(choice.Label, $"choices[{i}].label", "未建卡");
            }
    }

    internal static WorkbenchError CardError(string code, string field, string detail, string fix,
        WorkbenchFailure failure = WorkbenchFailure.InvalidInput) =>
        new($"[{code}] {field}：{detail}。修复：{fix}；未建卡。", failure);

    internal static string CheckCardText(string fieldPath, string? value, int limit, string? fix = null, string code = "CARD_LABEL_LIMIT")
    {
        if (string.IsNullOrWhiteSpace(value))
            throw CardError("CARD_FIELD_REQUIRED", fieldPath, "不能为空", $"补充 {fieldPath} 内容");
        string trimmed = value.Trim();
        if (trimmed.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw CardError("CARD_FIELD_CONTROL", fieldPath, "包含非法控制字符", $"移除 {fieldPath} 中的控制字符");
        if (trimmed.Length > limit)
            throw CardError(code, fieldPath, $"当前 {trimmed.Length}/{limit} 字符", fix ?? $"缩短至 {limit} 字符以内");
        return trimmed;
    }

    internal static string? CheckCardRequestId(string? value)
    {
        if (value is null) return null;
        if (value.Length == 0 || !RequestIdPattern.IsMatch(value))
            throw CardError("CARD_REQUEST_ID_INVALID", "requestId",
                $"长度 {value.Length}/64 或含非法字符", "省略此字段，或仅使用 1–64 位字母、数字、短横线或下划线");
        return value;
    }

    internal static string? MessageNoiseWarning(string? text, bool toUser)
    {
        if (toUser || string.IsNullOrWhiteSpace(text)) return null;
        string trimmed = text.Trim();
        if (trimmed.Length > 24 || RealBlockerHint.IsMatch(trimmed)) return null;
        return PureAckNoise.IsMatch(trimmed)
            ? "[MSG_NOISE_WARN] 本条疑似纯过程确认消息。建议改用 report_task_status(working) 静默更新状态，仅在产出结论或遇到真实阻塞时回信。"
            : null;
    }
}
