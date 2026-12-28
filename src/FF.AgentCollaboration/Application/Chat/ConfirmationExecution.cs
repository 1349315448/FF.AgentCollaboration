using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal static class ConfirmationExecution
{
    private const string ReleaseKey = "FF.AgentCollaboration.GitHub.Release.ECDSA.P256";
    private const string ReleaseAnchor = "6D7F4B75A6763E59C59C2C249E0F6C5CF2EBA27847FDCFA2C0AABE73D56DD345";
    private const int OutputLimit = 6000;
    private const DSASignatureFormat SignatureFormat = DSASignatureFormat.Rfc3279DerSequence;
    private const string WindowsPowerShellPrelude = """
        $ProgressPreference = 'SilentlyContinue'
        [Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $commandText = $env:FF_CONFIRMATION_COMMAND + "`n" + '$ffConfirmationSucceeded = $?'
        [Environment]::SetEnvironmentVariable('FF_CONFIRMATION_COMMAND', $null, 'Process')
        try {
            . ([ScriptBlock]::Create($commandText))
        } catch {
            [Console]::Error.WriteLine($_.ToString())
            $ffConfirmationSucceeded = $false
        }
        if ($LASTEXITCODE) { exit $LASTEXITCODE }
        if (-not $ffConfirmationSucceeded) { exit 1 }
        exit 0
        """;

    internal static UserConfirmationRequest Validate(UserConfirmationRequest input, string project)
    {
        if (input.Kind is not ("approval" or "local_command" or "release_sign"))
            throw CompliancePolicy.CardError("CARD_KIND_INVALID", "kind", "确认类型无效", "改为 release_sign、local_command 或 approval");
        string title = CompliancePolicy.CheckCardText("title", input.Title, 120);
        string summary = CompliancePolicy.CheckCardText("summary", input.Summary, 2000);
        CompliancePolicy.RequireNoPlaintextSecret(title, "title", "未建卡");
        CompliancePolicy.RequireNoPlaintextSecret(summary, "summary", "未建卡");
        string confirm = OptionalCardText("confirmLabel", input.ConfirmLabel, 24) ?? (input.Kind switch
        {
            "release_sign" => "确认并签名",
            "local_command" => "确认并执行",
            _ => "确认"
        });
        string reject = OptionalCardText("rejectLabel", input.RejectLabel, 24) ?? "拒绝";
        var request = new UserConfirmationRequest(input.Kind, title, summary, ConfirmLabel: confirm, RejectLabel: reject,
            Fields: ValidateFields(input.Fields), Choices: ValidateChoices(input.Kind,input.Choices));
        return input.Kind switch
        {
            "approval" => request with { Details = CheckedOptionalSecret("details", input.Details, 6000) },
            "local_command" => request with
            {
                Command = CheckedRequiredSecret("command", input.Command, 12000, allowBareKeyHeader: true),
                WorkingDirectory = ProjectPath(project, project, input.WorkingDirectory ?? project, directory: true)
            },
            "release_sign" => request with
            {
                PayloadPath = ProjectPath(project, Path.Combine(project, "output"), CompliancePolicy.CheckCardText("payloadPath", input.PayloadPath, 4096)),
                ExpectedSha256 = Digest(input.ExpectedSha256),
                Version = OptionalCardText("version", input.Version, 80),
                KeyName = OptionalCardText("keyName", input.KeyName, 200) ?? ReleaseKey,
                PublicKeyPath = ProjectPath(project, project, input.PublicKeyPath ?? "docs/update-public.pem"),
                TrustAnchorSha256 = Digest(input.TrustAnchorSha256 ?? ReleaseAnchor)
            },
            _ => throw CompliancePolicy.CardError("CARD_KIND_INVALID", "kind", "确认类型无效", "改为 release_sign、local_command 或 approval")
        };
    }

    private static string CheckedRequiredSecret(string field, string? value, int limit, bool allowBareKeyHeader = false)
    {
        string text = CompliancePolicy.CheckCardText(field, value, limit);
        CompliancePolicy.RequireNoPlaintextSecret(text, field, "未建卡", allowBareKeyHeader);
        return text;
    }

    private static string? CheckedOptionalSecret(string field, string? value, int limit)
    {
        string? text = OptionalCardText(field, value, limit);
        CompliancePolicy.RequireNoPlaintextSecret(text, field, "未建卡");
        return text;
    }

    private static string? OptionalCardText(string field, string? value, int limit) =>
        string.IsNullOrWhiteSpace(value) ? null : CompliancePolicy.CheckCardText(field, value, limit);

    private static ConfirmationField[]? ValidateFields(ConfirmationField[]? fields)
    {
        if (fields is null or {Length:0}) return null;
        if (fields.Length > 12)
            throw CompliancePolicy.CardError("CARD_FIELDS_LIMIT", "fields", $"当前 {fields.Length}/12 项", "精简至 12 个详情字段以内");
        var result = new ConfirmationField[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            var field = fields[i] ?? throw CompliancePolicy.CardError("CARD_FIELD_REQUIRED", $"fields[{i}]", "字段为空", "移除空字段对象");
            string label = CompliancePolicy.CheckCardText($"fields[{i}].label", field.Label, 40);
            string value = CompliancePolicy.CheckCardText($"fields[{i}].value", field.Value, 2000);
            CompliancePolicy.RequireNoPlaintextSecret(label, $"fields[{i}].label", "未建卡");
            CompliancePolicy.RequireNoPlaintextSecret(value, $"fields[{i}].value", "未建卡");
            result[i] = new ConfirmationField(label, value, field.Code);
        }
        return result;
    }

    private static ConfirmationChoice[]? ValidateChoices(string? kind, ConfirmationChoice[]? choices)
    {
        if (choices is null or {Length:0}) return null;
        if (kind != "approval")
            throw CompliancePolicy.CardError("CARD_CHOICES_NOT_ALLOWED", "choices", "多选项仅用于 approval 授权决策卡", "移除 choices 或改用 kind=approval");
        if (choices.Length is <2 or >6)
            throw CompliancePolicy.CardError("CARD_CHOICES_COUNT", "choices", $"当前 {choices.Length}/2–6 项", "提供 2 至 6 个决策选项");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new ConfirmationChoice[choices.Length];
        for (int i = 0; i < choices.Length; i++)
        {
            var choice = choices[i] ?? throw CompliancePolicy.CardError("CARD_FIELD_REQUIRED", $"choices[{i}]", "选项为空", "移除空选项对象");
            if (choice.Id is not {Length:>0 and <=40} || choice.Id.Any(ch=>!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')))
                throw CompliancePolicy.CardError("CARD_CHOICE_ID_INVALID", $"choices[{i}].id", $"长度 {choice.Id?.Length ?? 0}/40 或含非法字符", "仅使用 1–40 位字母、数字、短横线或下划线");
            if (!seen.Add(choice.Id))
                throw CompliancePolicy.CardError("CARD_CHOICE_ID_DUPLICATE", $"choices[{i}].id", "与前项选项 id 重复", "为每个选项分配唯一 id");
            if (choice.Style is not (null or "default" or "primary" or "secondary" or "danger"))
                throw CompliancePolicy.CardError("CARD_CHOICE_STYLE_INVALID", $"choices[{i}].style", $"取值 {choice.Style} 不受支持", "改为 default、primary、secondary 或 danger");
            string label = CompliancePolicy.CheckCardText($"choices[{i}].label", choice.Label, 24, "缩短标签文字并保留原 id");
            CompliancePolicy.RequireNoPlaintextSecret(label, $"choices[{i}].label", "未建卡");
            result[i] = choice with { Label = label };
        }
        return result;
    }

    private static string Digest(string? digest)
    {
        if (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigit))
            throw new WorkbenchError("SHA-256 必须是 64 位十六进制");
        return digest.ToUpperInvariant();
    }

    private static string ProjectPath(string project, string root, string value, bool directory = false)
    {
        string full;
        try { full = Path.GetFullPath(value, project); }
        catch (ArgumentException) { throw new WorkbenchError("确认卡片路径无效"); }
        string relative = Path.GetRelativePath(root, full);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new WorkbenchError("确认卡片路径超出授权目录", WorkbenchFailure.Forbidden);
        TopicArchive.CheckPath(full);
        if (directory ? !Directory.Exists(full) : !File.Exists(full))
            throw new WorkbenchError("确认卡片路径不存在", WorkbenchFailure.NotFound);
        return full;
    }

    internal static async Task<UserConfirmationResult> Execute(UserConfirmation card)
    {
        return card.Request.Kind switch
        {
            "approval" => new("用户已确认"),
            "release_sign" => SignRelease(card),
            "local_command" => await RunCommand(card),
            _ => throw new WorkbenchError("确认类型无效")
        };
    }

    private static UserConfirmationResult SignRelease(UserConfirmation card)
    {
        var request = card.Request;
        string path = ProjectPath(card.Project, Path.Combine(card.Project, "output"), request.PayloadPath!);
        byte[] payload = ReadFile(path, 1024 * 1024);
        if (Hash(payload) != request.ExpectedSha256) throw new WorkbenchError("待签文件 SHA-256 与用户确认值不符");
        using var payloadJson = JsonDocument.Parse(payload);
        if (payloadJson.RootElement.ValueKind != JsonValueKind.Object)
            throw new WorkbenchError("发布载荷必须是 JSON 对象");
        if (request.Version is string version &&
            (!payloadJson.RootElement.TryGetProperty("version", out var payloadVersion) ||
             payloadVersion.ValueKind != JsonValueKind.String ||
             !string.Equals(payloadVersion.GetString()?.TrimStart('v', 'V'), version.TrimStart('v', 'V'), StringComparison.Ordinal)))
            throw new WorkbenchError("待签文件的版本与卡片确认的版本不符");
        string publicKey = ProjectPath(card.Project, card.Project, request.PublicKeyPath!);
        using var verifier = ECDsa.Create();
        verifier.ImportFromPem(Encoding.UTF8.GetString(ReadFile(publicKey, 32 * 1024)));
        if (verifier.KeySize != 256 || Hash(verifier.ExportSubjectPublicKeyInfo()) != request.TrustAnchorSha256)
            throw new WorkbenchError("发布公钥不匹配确认的信任锚点");
        string target = Path.Combine(Path.GetDirectoryName(path)!, "ff-acp-update.json");
        using var directory = WorkspaceDirectoryGuard.Open(Path.GetDirectoryName(target)!);
        TopicArchive.CheckPath(target);
        string encoded = Convert.ToBase64String(payload);
        if (File.Exists(target))
        {
            byte[] existing = ReadFile(target, 2 * 1024 * 1024);
            using var json = JsonDocument.Parse(existing);
            var envelope = json.RootElement;
            if (!envelope.TryGetProperty("payload", out var actual) || actual.GetString() != encoded ||
                !envelope.TryGetProperty("signature", out var signed) ||
                !verifier.VerifyData(payload, signed.GetBytesFromBase64(), HashAlgorithmName.SHA256, SignatureFormat))
                throw new WorkbenchError("已有更新清单与本次待签内容不符");
            return new("已签名，现有清单验签通过", ManifestPath: target, ManifestSha256: Hash(existing));
        }
        if (!OperatingSystem.IsWindows()) throw new WorkbenchError("CNG 发布签名需要 Windows");
        using var key = CngKey.Open(request.KeyName!, CngProvider.MicrosoftSoftwareKeyStorageProvider);
        using var signer = new ECDsaCng(key);
        if (Hash(signer.ExportSubjectPublicKeyInfo()) != request.TrustAnchorSha256)
            throw new WorkbenchError("CNG 密钥不匹配确认的信任锚点");
        byte[] signature = signer.SignData(payload, HashAlgorithmName.SHA256, SignatureFormat);
        if (!verifier.VerifyData(payload, signature, HashAlgorithmName.SHA256, SignatureFormat))
            throw new WorkbenchError("更新清单验签失败");
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new { payload = encoded, signature = Convert.ToBase64String(signature) });
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        TopicArchive.CheckPath(target);
        try
        {
            using (var file = directory.Create(temp)) file.Write(manifest);
            directory.Publish(temp, target, replace:false);
        }
        finally { directory.Delete(temp); }
        return new("已签名并验签", ManifestPath: target, ManifestSha256: Hash(manifest));
    }

    private static byte[] ReadFile(string path, int limit)
    {
        TopicArchive.CheckPath(path);
        using var input = ProjectFileBrowser.OpenVerified(path);
        if (input.Length > limit) throw new WorkbenchError("确认文件超过大小限制");
        byte[] bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new WorkbenchError("确认文件在读取时发生变化");
        return bytes;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static async Task<UserConfirmationResult> RunCommand(UserConfirmation card)
    {
        string cwd = ProjectPath(card.Project, card.Project, card.Request.WorkingDirectory!, directory: true);
        var start = new ProcessStartInfo
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (OperatingSystem.IsWindows())
        {
            start.FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            // 固定引导脚本走 -Command 的文本流，已确认的命令仍通过环境变量传递。
            start.Environment["FF_CONFIRMATION_COMMAND"] = card.Request.Command!;
            foreach (string arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", WindowsPowerShellPrelude })
                start.ArgumentList.Add(arg);
        }
        else
        {
            start.FileName = "/bin/sh";
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(card.Request.Command!);
        }
        using var process = Process.Start(start) ?? throw new WorkbenchError("无法启动确认的命令");
        process.StandardInput.Close();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var output = ReadOutput(process.StandardOutput, deadline.Token);
        var errors = ReadOutput(process.StandardError, deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            var combined = string.Join("\n", await Task.WhenAll(output, errors)).Trim();
            return new(process.ExitCode == 0 ? "命令执行完成" : "命令执行失败", process.ExitCode, Redact(combined));
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            try { await Task.WhenAll(output, errors); } catch (OperationCanceledException) { }
            return new("命令超过 120 秒，执行已中止", -1);
        }
    }

    private static async Task<string> ReadOutput(StreamReader reader, CancellationToken ct)
    {
        var result = new StringBuilder();
        var buffer = new char[2048];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
            result.Append(buffer, 0, Math.Min(count, OutputLimit - result.Length));
        return result.ToString();
    }

    internal static string Redact(string text)
    {
        text = DiagnosticText.HideKnownSecrets(text);
        text = Regex.Replace(text, @"(?im)^.*(?:password|secret|credential|api[_ -]?key|access[_ -]?token|private key|authorization|bearer|token\s*[=:]).*$",
            "[敏感输出已隐藏]");
        var clean = new string(text.Where(c => !char.IsControl(c) || c is '\r' or '\n' or '\t').ToArray());
        return clean.Length <= OutputLimit ? clean : clean[..OutputLimit] + "\n[输出已截断]";
    }
}
