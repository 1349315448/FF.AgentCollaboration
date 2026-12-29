using System.Reflection;
using System.Text.Json;

// Collect launch arguments only. Neither an account nor a provider process is needed.
var assembly = Assembly.LoadFrom(Path.GetFullPath(args[0]));
Type TypeOf(string name) => assembly.GetType("FF.AgentCollaboration." + name, true)!;
object Make(string name, params object?[] values) => Activator.CreateInstance(TypeOf(name),
    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, values, null)!;
var mcp = Make("Engines.EngineMcp", args[1], "workbench-mcp", "unused", Array.Empty<string>(), 12345);
var managed = Make("Domain.ManagedMcp");
managed.GetType().GetProperty("Name")!.SetValue(managed, "third_party");
managed.GetType().GetProperty("Command")!.SetValue(managed, "fixture");
var list = Array.CreateInstance(managed.GetType(), 1);
list.SetValue(managed, 0);
mcp.GetType().GetProperty("Managed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mcp, list);
var launch = TypeOf("Engines.PlatformTerminalHost").GetMethod("Launch", BindingFlags.NonPublic | BindingFlags.Static)!;
foreach (string engineName in new[] { "codex", "traecli" })
{
    using var engine = (IDisposable)Make("Engines.CodexEngine", args[1], engineName);
    var native = engine.GetType().GetMethod("NativeArguments", BindingFlags.NonPublic | BindingFlags.Instance)!;
    foreach (var mode in new[] { "never", "on-request" })
    foreach (bool fresh in new[] { true, false })
    foreach (string? explicitPolicy in new string?[] { null, "auto", "ask", "never" })
    {
        // Native sessions have a preallocated ID, including the first launch.
        var session = Guid.NewGuid().ToString();
        var window = Make("Domain.AgentWindow", "fixture", "Agent", engineName, args[1], null, session, null,
            mode, true, true, "topic");
        if (explicitPolicy != null)
            window.GetType().GetProperty("Approval")!.SetValue(window, explicitPolicy);
        var argv = (List<string>)native.Invoke(engine, [window, mcp, null, null])!;
        if (argv[0] != "resume" || argv[1] != session) throw new Exception("Native session mismatch");
        if (fresh) window.GetType().GetProperty("Session")!.SetValue(window, null);
        var platform = launch.Invoke(null, [window, mcp, engine])!;
        var env = (IReadOnlyDictionary<string,string>)platform.GetType().GetProperty("Environment")!.GetValue(platform)!;
        var platformArgs = JsonSerializer.Deserialize<string[]>(env["FF_PLATFORM_RPC_ARGS"]);
        Console.WriteLine(JsonSerializer.Serialize(new { engineName, mode, fresh, explicitPolicy, argv, platformArgs, startup = env["FF_DSH_APPROVAL"] }));
    }
}
