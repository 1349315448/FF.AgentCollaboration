using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

// A native executable for the workbench black-box test. Never contacts a model.
class WorkbenchEngineFixture
{
    internal static int AppServer()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (!(Console.ReadLine() ?? "").Contains("\"initialize\"")) return 1;
        Console.WriteLine("{\"id\":1,\"result\":{}}");
        if (!(Console.ReadLine() ?? "").Contains("\"initialized\"")) return 1;
        string request = Console.ReadLine();
        if (request == null) return 0;
        if (request.Contains("\"thread/start\""))
        {
            Console.WriteLine("{\"id\":2,\"result\":{\"thread\":{\"id\":\"" + Guid.NewGuid() + "\"}}}");
            if (!(Console.ReadLine() ?? "").Contains("\"thread/name/set\"")) return 1;
            Console.WriteLine("{\"id\":3,\"result\":{}}");
            return 0;
        }
        if (request.Contains("\"thread/list\"") && File.Exists("codex-history.fixture"))
        {
            Console.WriteLine("{\"id\":2,\"result\":" + File.ReadAllText("codex-history.fixture") + "}");
            return 0;
        }
        if (File.Exists("continuation.fixture"))
        {
            if (request.Contains("\"thread/read\""))
            {
                Console.WriteLine("{\"id\":2,\"result\":{\"thread\":{\"turns\":[{\"id\":\"fixture turn\",\"items\":[]}]}}}");
                return 0;
            }
            if (request.Contains("\"thread/archive\""))
            {
                File.AppendAllText("session-archives.txt",request+Environment.NewLine);
                Console.WriteLine("{\"id\":2,\"result\":{}}");
                return 0;
            }
        }
        if (!request.Contains("\"account/rateLimits/read\"")) return 1;
        string path = Environment.GetEnvironmentVariable("FF_TEST_QUOTA");
        Console.WriteLine(File.Exists(path)
            ? "{\"id\":2,\"result\":{\"rateLimits\":" + File.ReadAllText(path) + "}}"
            : "{\"id\":2,\"error\":{\"code\":-32601,\"message\":\"Quota fixture unavailable\"}}");
        return 0;
    }

    internal static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "login" && args[1] == "status")
        {
            bool signedOut = File.Exists("signed-out.fixture");
            Console.WriteLine(signedOut ? "Not logged in" : "Logged in");
            return signedOut ? 1 : 0;
        }
        if (args.Length == 2 && args[0] == "auth" && args[1] == "status")
        {
            Console.WriteLine(File.Exists("signed-out.fixture") ? "{\"loggedIn\":false}" : "{\"loggedIn\":true}");
            return 0;
        }
        if (args.Length == 1 && args[0] == "login")
        {
            Console.WriteLine("Fixture login terminal");
            if (Console.ReadLine() == "login") File.Delete("signed-out.fixture");
            return 0;
        }
        if (args.Length == 3 && args[0] == "status" && args[1] == "--output" && args[2] == "json")
        {
            Console.WriteLine(File.Exists("signed-out.fixture") ? "{\"logged_in\":false}" : "{\"logged_in\":true}");
            return 0;
        }
        string versionFile = Environment.GetEnvironmentVariable("FF_TEST_ENGINE_VERSION_FILE");
        if (args.Length == 1 && args[0] == "--version")
        {
            bool node = Path.GetFileName(Process.GetCurrentProcess().MainModule.FileName).Equals("node.exe", StringComparison.OrdinalIgnoreCase);
            Console.WriteLine(versionFile == null ? "fixture 2.1" : File.ReadAllText(node ? versionFile + ".node" : versionFile));
            return 0;
        }
        if (versionFile != null && args.Length == 5 && args[0] == "install" && args[1] == "--global" && args[2] == "--prefix")
        {
            string prefix = Path.Combine(Path.GetDirectoryName(versionFile), "npm");
            if (Path.GetFullPath(args[3]) != prefix || !args[4].StartsWith("@qwen-code/qwen-code@")) return 19;
            File.Copy(versionFile + ".package", Path.Combine(prefix, "node_modules/@qwen-code/qwen-code/package.json"), true);
            File.WriteAllText(versionFile + ".npm-call", args[4]);
            return 0;
        }
        if (args.Length == 1 && args[0] == "update" && versionFile != null)
        {
            File.AppendAllText(versionFile + ".calls", "update\n");
            File.Copy(versionFile + ".next", versionFile, true);
            return 0;
        }
        if (versionFile != null && args.Length > 2 && args[0] == "upgrade")
        {
            File.WriteAllLines(versionFile + ".winget", args);
            File.Copy(versionFile + ".next", versionFile, true);
            return 0;
        }
        if (args.Length == 1 && args[0] == "--help")
        {
            Console.WriteLine(File.Exists("qwen-legacy.fixture") ? "--acp --session-id --resume" : "--mcp-config\n  qwen sessions list");
            return 0;
        }
        if (args.Length == 1 && args[0] == "--list-models")
        {
            Console.WriteLine("MODEL\nauto\nlite");
            return 0;
        }
        if (args.Length == 1 && args[0] == "--acp")
        {
            if (!Console.ReadLine().Contains("initialize")) return 1;
            Console.WriteLine("{\"id\":1,\"result\":{\"protocolVersion\":1}}");
            string query = Console.ReadLine();
            if (query.Contains("_codebuddy.ai/getUserInfo"))
            {
                Console.WriteLine(File.Exists("account-unavailable.fixture")
                    ? "{\"id\":2,\"error\":{\"code\":-32601,\"message\":\"Unavailable\"}}"
                    : "{\"id\":2,\"result\":{\"userInfo\":{\"userId\":\"fixture\"}}}");
                return 0;
            }
            if (query.Contains("workspace/preflight"))
            {
                Console.WriteLine(File.Exists("qwen-legacy.fixture") ? "{\"id\":2,\"error\":{\"code\":-32601,\"message\":\"Method not found\"}}" :
                    "{\"id\":2,\"result\":{\"cells\":[{\"kind\":\"auth\",\"status\":\"ok\",\"detail\":{\"hasToken\":true}}]}}");
                return 0;
            }
            if (!query.Contains("session/list")) return 1;
            var sessions = File.Exists("acp-sessions.json") ? File.ReadAllText("acp-sessions.json") : "[]";
            Console.WriteLine("{\"id\":2,\"result\":{\"sessions\":" + sessions + "}}");
            return 0;
        }
        if (File.Exists("qwen-legacy.fixture"))
        {
            if (Array.IndexOf(args, "--mcp-config") >= 0 || !String.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"))) return 1;
            File.WriteAllLines("qwen-launch.txt", args);
            Thread.Sleep(120000);
            return 0;
        }
        if (args.Length > 1 && args[0] == "app-server" && args[1] == "--stdio")
        {
            string create = Console.ReadLine();
            if (create.Contains("jsonrpc") || !create.Contains("createSession")) return 1;
            Console.WriteLine("{\"id\":1,\"result\":{\"status\":\"accepted\",\"result\":{\"sessionId\":\"sess_fixture1\"}}}");
            if (!Console.ReadLine().Contains("renameSession")) return 1;
            Console.WriteLine("{\"id\":2,\"result\":{\"status\":\"accepted\"}}");
            return 0;
        }
        if (args.Length > 1 && args[0] == "--cwd")
        {
            string config = Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE"), ".zcode", "cli", "config.json");
            if (!File.Exists(config) || !File.ReadAllText(config).Contains("ff_collab")) return 1;
            File.WriteAllLines("zcode-launch.txt", args);
            Thread.Sleep(120000);
            return 0;
        }
        if (Array.IndexOf(args, "--mcp-config") >= 0)
        {
            File.WriteAllLines("claude-args.txt", args);
            string grant = Environment.GetEnvironmentVariable("FF_P0_WINDOW_GRANT");
            if (!String.IsNullOrEmpty(grant) && grant == Environment.GetEnvironmentVariable("FF_P0_WINDOW_GRANT"))
                File.WriteAllText("grant-ready", "ok");
            Thread.Sleep(120000);
            return 0;
        }
        if (args.Length > 2 && args[0] == "install")
        {
            string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            File.AppendAllText(Path.Combine(local, "installs.txt"), string.Join(" ", args) + Environment.NewLine);
            bool npm = args[2] == "@anthropic-ai/claude-code";
            if (!npm && File.Exists(Path.Combine(local, "deny.fixture"))) return 23;
            string binary = args[2] == "GitHub.Copilot" ? Path.Combine(local, "GitHubCopilotCLI", "copilot.exe")
                : Path.Combine(local, "Microsoft", "WinGet", "Links", npm || args[2] == "Anthropic.ClaudeCode" ? "claude.exe" : "codex.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(binary));
            File.Copy(Process.GetCurrentProcess().MainModule.FileName, binary);
            return 0;
        }
        if (Array.IndexOf(args, "app-server") >= 0) return AppServer();
        if (Array.IndexOf(args, "--headless") >= 0)
        {
            string header = Console.ReadLine();
            string separator = Console.ReadLine();
            if (header == null || !header.StartsWith("Content-Length:") || separator != "") return 1;
            var request = new char[int.Parse(header.Substring(15))];
            if (Console.In.ReadBlock(request, 0, request.Length) != request.Length) return 1;
            string result;
            if (new string(request).Contains("\"auth.getStatus\""))
                result = "{\"isAuthenticated\":" + (File.Exists("signed-out.fixture") ? "false" : "true") + "}";
            else if (new string(request).Contains("\"account.getQuota\""))
            {
                string path = Environment.GetEnvironmentVariable("FF_TEST_QUOTA");
                result = "{\"quotaSnapshots\":" + (File.Exists(path) ? File.ReadAllText(path) : "[]") + "}";
            }
            else return 1;
            string reply = "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":" + result + "}";
            Console.Write("Content-Length: " + Encoding.UTF8.GetByteCount(reply) + "\r\n\r\n" + reply);
            return 0;
        }
        string resume = Array.Find(args, arg => arg.StartsWith("--resume=", StringComparison.Ordinal));
        if (resume != null && File.Exists("copilot-switch.fixture"))
            return TrackCopilotSwitch(resume.Substring("--resume=".Length));
        if (args.Length > 1 && args[0] == "resume" && File.Exists("codex-window-isolation.fixture"))
        {
            string directory = Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME"), "thread-writer-locks");
            Directory.CreateDirectory(directory);
            using (var writer = File.Open(Path.Combine(directory, args[1] + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete))
            {
                writer.Lock(0, 1);
                File.AppendAllText("started-" + args[1] + ".txt", args[1] + Environment.NewLine);
                if (File.Exists("agent-cli-probe.fixture"))
                {
                    var command = new ProcessStartInfo("FF.AgentCollaboration.exe", "agent list-windows");
                    command.UseShellExecute = false;
                    command.RedirectStandardOutput = true;
                    using (var cli = Process.Start(command))
                    {
                        string json = cli.StandardOutput.ReadToEnd();
                        cli.WaitForExit();
                        File.WriteAllText("agent-cli-probe.result", cli.ExitCode + "\n" + json);
                    }
                }
                Thread.Sleep(45000);
            }
            return 0;
        }

        if (Array.IndexOf(args, "hold-lock") >= 0)
        {
            using (File.Open("session.lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                File.WriteAllText("holder.ready", "ready");
                for (int i = 0; i < 600 && !File.Exists("finish.fixture"); i++)
                    Thread.Sleep(100);
            }
            return 0;
        }
        // The writer survives closure of the original console unless the host owns its tree.
        var child = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "hold-lock");
        child.UseShellExecute = false;
        child.CreateNoWindow = true;
        child.WorkingDirectory = Environment.CurrentDirectory;
        using (var writer = Process.Start(child))
        {
            if (File.Exists("capture-input.fixture"))
            {
                Console.InputEncoding = new UTF8Encoding(false);
                File.WriteAllText("received.fixture", Console.ReadLine());
            }
            writer.WaitForExit();
        }
        return 0;
    }

    private static int TrackCopilotSwitch(string session)
    {
        string state = Path.Combine(Environment.GetEnvironmentVariable("COPILOT_HOME"), "session-state");
        string marker = "inuse." + Process.GetCurrentProcess().Id + ".hold";
        string current = Path.Combine(state, session, marker);
        File.WriteAllText(current, "");
        for (int attempt = 0; attempt < 600; attempt++)
        {
            string target = File.ReadAllText("copilot-switch.fixture").Trim();
            Guid id;
            if (Guid.TryParseExact(target, "D", out id))
            {
                string next = Path.Combine(state, target, marker);
                if (next != current && Directory.Exists(Path.GetDirectoryName(next)))
                {
                    File.Move(current, next);
                    current = next;
                }
            }
            Thread.Sleep(75);
        }
        return 0;
    }
}
