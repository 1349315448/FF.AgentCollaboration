
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed record DshCredentialStatus(bool Configured, string Source, string? MaskedKey, string CredentialsPath);

internal sealed partial class DeepSeekEngine(string cwd) : Engine
{
    private const string ApiKeyRef = "DEEPSEEK_API_KEY";
    internal const string McpLaunchEnvironment = "FF_DSH_MCP_SERVERS";
    private static readonly Regex YamlKeyLine = new(@"^(?<indent>[ \t]*)(?<key>[A-Za-z_][A-Za-z0-9_]*)[ \t]*:[ \t]*(?<val>.*)$", RegexOptions.Compiled);
    private static readonly Regex DotEnvLine = new(@"^\s*(?:export\s+)?(?<key>DEEPSEEK_API_KEY|DEEPSEEK_BASE_URL)\s*=\s*(?<val>.*)$", RegexOptions.Compiled);

    internal override EngineCapabilities Capabilities => new("审批权限", [], ["new","resume","archive","restore"], false, true, true);
    internal override bool SupportsDedicatedReader => false;
    internal override string ApprovalKeys => "";
    internal override string[] LoginArguments => [];
    internal override async Task<EngineAccount> Account(CancellationToken ct)
    {
        if (EngineExecutable.TryFindExecutable("dsh")==null)
            return new("unavailable") {Message="请安装 DeepSeek Harness CLI（dsh）"};
        var cred = InspectCredentials(cwd);
        if (!cred.Configured)
            return new("signed-out") {Message="DeepSeek Harness 尚未配置 API Key，请先配置 DEEPSEEK_API_KEY"};
        using var rpc=await Connect(cwd,ct);
        return new("configured") {Message=$"已连接 dsh，已检测到 API Key（{cred.MaskedKey ?? cred.Source}）"};
    }

    internal static string ResolveDshHome()
    {
        string? envHome = Environment.GetEnvironmentVariable("DSH_HOME");
        if (!string.IsNullOrWhiteSpace(envHome)) return Path.GetFullPath(envHome.Trim());
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
    }

    internal static string CredentialsFilePath() => Path.Combine(ResolveDshHome(), ".credentials.yaml");

    internal static DshCredentialStatus InspectCredentials(string? projectFolder)
    {
        var (key,source)=Credential(projectFolder);
        return new(key!=null,source,key==null ? null : MaskKey(key),CredentialsFilePath());
    }

    internal static (string? Key,string Source) Credential(string? projectFolder)
    {
        string? key=ReadYamlRef(CredentialsFilePath(),ApiKeyRef);
        if (!string.IsNullOrWhiteSpace(key)) return (key,"credentials");
        key=Environment.GetEnvironmentVariable(ApiKeyRef)?.Trim();
        if (!string.IsNullOrWhiteSpace(key)) return (key,"env");
        if (projectFolder!=null && ReadDotEnvKey(Path.Combine(projectFolder,".env")) is { } projectKey)
            return (projectKey,"project-dotenv");
        key=ReadDotEnvKey(Path.Combine(ResolveDshHome(),".env"));
        return (key,key==null ? "none" : "home-dotenv");
    }

    internal static DshCredentialStatus SaveApiKey(string? rawKey)
    {
        string key = (rawKey ?? "").Trim();
        if (string.IsNullOrEmpty(key))
            throw new WorkbenchError("请输入有效的 DeepSeek API Key");
        if (key.Any(c => char.IsControl(c)))
            throw new WorkbenchError("API Key 不能包含换行或控制字符");

        string dshHome = ResolveDshHome();
        Directory.CreateDirectory(dshHome);
        string credPath = Path.Combine(dshHome, ".credentials.yaml");
        string existing = File.Exists(credPath) ? File.ReadAllText(credPath, Encoding.UTF8) : "";
        string updated = UpsertYamlRef(existing, ApiKeyRef, key);

        string tempPath = Path.Combine(dshHome, $".credentials.yaml.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tempPath, credPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) try { File.Delete(tempPath); } catch { }
        }
        return new(true, "credentials", MaskKey(key), credPath);
    }

    private static string? ReadYamlRef(string path, string keyName)
    {
        if (!File.Exists(path)) return null;
        string[] lines;
        try { lines = File.ReadAllLines(path, Encoding.UTF8); } catch { return null; }
        bool hasVersion = lines.Any(l => Regex.IsMatch(l, @"^version\s*:"));
        bool inRefs = false;
        int refsIndent = -1;
        foreach (string raw in lines)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            int indent = raw.Length - raw.TrimStart(' ', '\t').Length;
            if (!hasVersion && indent == 0)
            {
                var flatMatch = YamlKeyLine.Match(raw);
                if (flatMatch.Success && flatMatch.Groups["key"].Value == keyName)
                    return UnquoteYamlScalar(flatMatch.Groups["val"].Value);
                continue;
            }
            if (indent == 0)
            {
                inRefs = Regex.IsMatch(trimmed, @"^refs\s*:(?:\s*#.*)?$");
                refsIndent = -1;
                continue;
            }
            if (!inRefs) continue;
            if (refsIndent < 0) refsIndent = indent;
            if (indent != refsIndent) continue;
            var match = YamlKeyLine.Match(raw);
            if (match.Success && match.Groups["key"].Value == keyName)
                return UnquoteYamlScalar(match.Groups["val"].Value);
        }
        return null;
    }

    private static string UpsertYamlRef(string existing, string keyName, string value)
    {
        string escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string entryLine = $"  {keyName}: \"{escaped}\"";
        if (string.IsNullOrWhiteSpace(existing))
            return $"version: 1\nrefs:\n{entryLine}\n";

        var lines = existing.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);

        bool hasVersion = lines.Any(l => Regex.IsMatch(l, @"^version\s*:"));
        if (!hasVersion)
        {
            var migrated = new List<string> { "version: 1", "refs:" };
            bool replaced = false;
            foreach (string line in lines)
            {
                var m = YamlKeyLine.Match(line);
                if (m.Success && m.Groups["indent"].Length == 0 && m.Groups["key"].Value == keyName)
                {
                    migrated.Add(entryLine);
                    replaced = true;
                }
                else
                {
                    migrated.Add(line.Length == 0 ? "" : "  " + line);
                }
            }
            if (!replaced) migrated.Add(entryLine);
            return string.Join('\n', migrated) + "\n";
        }

        int refsHeaderIndex = -1;
        int refsEndIndex = lines.Count;
        int existingKeyIndex = -1;
        int entryIndent = 2;

        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            int indent = line.Length - line.TrimStart(' ', '\t').Length;
            if (indent == 0)
            {
                if (refsHeaderIndex >= 0) { refsEndIndex = i; break; }
                if (Regex.IsMatch(trimmed, @"^refs\s*:(?:\s*\{\s*\})?(?:\s*#.*)?$"))
                {
                    refsHeaderIndex = i;
                    lines[i] = "refs:";
                }
            }
            else if (refsHeaderIndex >= 0)
            {
                var m = YamlKeyLine.Match(line);
                if (m.Success)
                {
                    entryIndent = m.Groups["indent"].Length;
                    if (m.Groups["key"].Value == keyName) existingKeyIndex = i;
                }
            }
        }

        string formatted = $"{new string(' ', entryIndent)}{keyName}: \"{escaped}\"";
        if (existingKeyIndex >= 0)
        {
            lines[existingKeyIndex] = formatted;
        }
        else if (refsHeaderIndex >= 0)
        {
            lines.Insert(refsEndIndex, formatted);
        }
        else
        {
            lines.Add("refs:");
            lines.Add(entryLine);
        }
        return string.Join('\n', lines) + "\n";
    }

    internal static string? ReadDotEnvKey(string path,string key=ApiKeyRef)
    {
        if (!File.Exists(path)) return null;
        try
        {
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string trimmed = raw.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                var m = DotEnvLine.Match(raw);
                if (m.Success && m.Groups["key"].Value==key)
                {
                    string? val = UnquoteYamlScalar(m.Groups["val"].Value);
                    if (!string.IsNullOrWhiteSpace(val)) return val;
                }
            }
        }
        catch { }
        return null;
    }

    private static string? UnquoteYamlScalar(string raw)
    {
        string val = raw.Trim();
        if (val.Length == 0) return null;
        if (val.StartsWith('"') && val.Length >= 2)
        {
            int end = val.IndexOf('"', 1);
            if (end > 0) val = val[1..end].Replace("\\\"", "\"").Replace("\\\\", "\\");
        }
        else if (val.StartsWith('\'') && val.Length >= 2)
        {
            int end = val.IndexOf('\'', 1);
            if (end > 0) val = val[1..end].Replace("''", "'");
        }
        else
        {
            int hash = val.IndexOf(" #", StringComparison.Ordinal);
            if (hash >= 0) val = val[..hash].Trim();
        }
        return val.Length == 0 ? null : val;
    }

    private static string MaskKey(string key)
    {
        if (key.Length <= 8) return new string('*', key.Length);
        return $"{key[..3]}****{key[^4..]}";
    }

    internal static async Task<RpcPipe> Connect(string folder,CancellationToken ct,string? workbenchSession=null)
    {
        List<string> args=["--profile","acp"];
        string? overlay=null;
        try
        {
            if (workbenchSession!=null)
            {
                Environment.SetEnvironmentVariable("FF_DSH_CLI_EXE",Environment.ProcessPath);
                Environment.SetEnvironmentVariable("FF_DSH_CLI_DLL",RunningUnderDotnet ? Assembly.GetExecutingAssembly().Location : null);
                Environment.SetEnvironmentVariable("FF_DSH_CLI_SESSION",workbenchSession);
                List<object> providers=[new {id="ff-workbench-cli",
                    name=Path.Combine(Plugins.PluginLayout.Under(AppContext.BaseDirectory,"dsh"),"workbench-cli.mjs")}];
                if (Environment.GetEnvironmentVariable("FF_DSH_WORKBENCH_ROOT") is {Length:>0} root)
                    providers.Add(new {id="ff-dsh-usage",
                        name=Path.Combine(Plugins.PluginLayout.Under(AppContext.BaseDirectory,"dsh"),"usage.mjs"),
                        config=new {root,session=workbenchSession,windowId=Environment.GetEnvironmentVariable("FF_DSH_WINDOW_ID")}});
                // Native discovery uses the nearest Git root. Keep nested registered projects visible too.
                if (!Path.Exists(Path.Combine(folder,".git")) && AncestorHasGit(new DirectoryInfo(folder).Parent))
                    providers.Add(new {id="ff-workbench-project-skills",name="@deepseek-ai/dsh-skill-filesystem",config=new {
                        providerName="ff-workbench-project",includeDefaultRoots=false,
                        customSkillDirs=new[] {Path.Combine(folder,".dsh","skills"),Path.Combine(folder,".agents","skills")}
                    }});
                overlay=Path.Combine(Path.GetTempPath(),"ff-dsh-"+Guid.NewGuid().ToString("N")+".yml");
                File.WriteAllText(overlay,JsonSerializer.Serialize(new[] {new {insert=providers}}));
                args.AddRange(["--patch",overlay]);
            }
            string executable=EngineExecutable.FindExecutable("dsh");
            if (workbenchSession!=null && !OperatingSystem.IsWindows() && !Console.IsInputRedirected)
            {
                args.InsertRange(0,["--rpc-child",executable]);
                executable=Infrastructure.Terminal.UnixTerminalProcess.Helper;
            }
            var rpc=new RpcPipe(executable,args,folder,null);
            try
            {
                var info=await rpc.Request("initialize",new {protocolVersion=1,
                    clientCapabilities=workbenchSession==null ? new object() : StandardAcpDriver.ClientCapabilities},ct);
                if ((int?)info["protocolVersion"]!=1 ||
                    info["agentCapabilities"]?["sessionCapabilities"]?["resume"]==null)
                    throw new WorkbenchError("请安装支持 ACP v1 会话恢复的 DeepSeek Harness",WorkbenchFailure.Unavailable);
                return rpc;
            }
            catch { rpc.Dispose(); throw; }
        }
        finally
        {
            if (overlay!=null)
                try { File.Delete(overlay); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool AncestorHasGit(DirectoryInfo? folder)
    {
        for (;folder!=null;folder=folder.Parent)
            if (Path.Exists(Path.Combine(folder.FullName,".git"))) return true;
        return false;
    }

    internal override async Task<string> NewSession(string title,string? model,string? source,CancellationToken ct)
    {
        using var rpc=await Connect(cwd,ct);
        var created=await rpc.Request("session/new",new {cwd,mcpServers=Array.Empty<object>()},ct);
        var id=(string?)created["sessionId"];
        if (id==null || !ValidSessionId(id))
            throw new WorkbenchError("dsh 未返回可恢复的会话编号",WorkbenchFailure.Unavailable);
        await rpc.Request("session/close",new {sessionId=id},ct);
        return id;
    }

    internal override async Task<IReadOnlyList<HistorySession>> ListSessions(CancellationToken ct,bool archived)
    {
        using var rpc=await Connect(cwd,ct);
        var sessions=new List<HistorySession>();
        string? cursor=null;
        do
        {
            var page=await rpc.Request("session/list",new {cwd,cursor},ct);
            foreach (var entry in page["sessions"]?.AsArray() ?? new JsonArray())
                if ((string?)entry?["sessionId"] is { } id && ValidSessionId(id))
                    sessions.Add(new(id,(string?)entry?["title"]??id,cwd,(string?)entry?["updatedAt"]));
            cursor=(string?)page["nextCursor"];
        } while (cursor!=null && sessions.Count<500);
        return sessions;
    }

    internal override IReadOnlyList<ModelChoice> KnownModels { get; } = [
        new("deepseek-flash","DeepSeek-V4.1-Flash",true,["off","low","high","max"]),
        new("deepseek-v4-flash","deepseek-v4-flash",false,["off","low","high","max"]),
        new("deepseek-v4-pro","DeepSeek-V4-Pro",false,["off","low","high","max"])
    ];

    internal override async Task<EngineQuota> ReadQuota(CancellationToken ct) =>
        (await DeepSeekBalance.Fetch(cwd,ct))?.Quota() ?? new(false,"DeepSeek 余额暂不可用",CheckedAt:DateTimeOffset.UtcNow);

    internal override Task ChangeHistory(string id,string action,CancellationToken ct) =>
        throw new WorkbenchError("工作台支持本地归档和恢复 dsh 会话");

    internal override List<string> NativeArguments(AgentWindow window,EngineMcp mcp,string? newTitle,string? forkSource)
    {
        var id=window.Session ?? throw new WorkbenchError("缺少 dsh 会话编号");
        return RunningUnderDotnet
            ? [Assembly.GetExecutingAssembly().Location,"dsh-pane",id] : ["dsh-pane",id];
    }

    private static bool RunningUnderDotnet =>
        string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath),"dotnet",StringComparison.OrdinalIgnoreCase);

    internal const string ApprovalEnvironment="FF_DSH_APPROVAL";

    internal override Task<TerminalLaunch> PrepareTerminal(AgentWindow window,EngineMcp mcp,string? newTitle,
        string? forkSource,bool reopening,CancellationToken ct)
    {
        var environment=new Dictionary<string,string>();
        var config=JsonSerializer.Serialize(McpConfig.AcpServers(mcp,cwd));
        if (OperatingSystem.IsWindows() && config.Length>=32_767)
            throw new WorkbenchError("dsh MCP 配置超过 Windows 环境变量长度限制，请缩短或停用部分配置");
        environment[McpLaunchEnvironment]=config;
        bool autoApprove=string.Equals(window.Approval,"auto",StringComparison.OrdinalIgnoreCase) ||
            string.Equals(window.Mode,"auto",StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(window.Model)) environment["FF_DSH_MODEL"]=window.Model;
        if (!string.IsNullOrEmpty(window.Effort)) environment["FF_DSH_EFFORT"]=window.Effort;
        environment[ApprovalEnvironment]=autoApprove ? "auto" : "ask";
        environment["FF_DSH_WORKBENCH_ROOT"]=mcp.Root;
        environment["FF_DSH_WINDOW_ID"]=window.Id;
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DSH_BUNDLED_SKILL_DIR")))
            environment["DSH_BUNDLED_SKILL_DIR"]=Plugins.PluginLayout.Under(AppContext.BaseDirectory,"skills");
        return Task.FromResult(new TerminalLaunch(NativeArguments(window,mcp,newTitle,forkSource),environment) {NativeInbox=true});
    }
}
