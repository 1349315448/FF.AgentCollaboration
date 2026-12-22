using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

var dll = Path.GetFullPath(args[0]);
var resolver = new AssemblyDependencyResolver(dll);
var loader = AssemblyLoadContext.Default;
loader.Resolving += (_, name) => resolver.ResolveAssemblyToPath(name) is { } path ? loader.LoadFromAssemblyPath(path) : null;
loader.ResolvingUnmanagedDll += (_, name) => resolver.ResolveUnmanagedDllToPath(name) is { } path
    ? System.Runtime.InteropServices.NativeLibrary.Load(path) : IntPtr.Zero;
var assembly = loader.LoadFromAssemblyPath(dll);
const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
Type Type(string name) => assembly.GetType("FF.AgentCollaboration." + name, true)!;
object New(string name, params object?[] values) => Activator.CreateInstance(Type(name), flags, null, values, null)!;
object? Call(object self, string name, params object?[] values) => self.GetType().GetMethod(name, flags)!.Invoke(self, values);
FieldInfo Field(object self, string name) => self.GetType().GetField(name, flags)!;
void Set(object self, string name, object? value) => Field(self, name).SetValue(self, value);
object? Property(object self, string name) => self.GetType().GetProperty(name, flags)!.GetValue(self);
object Log(string name) => typeof(NullLogger<>).MakeGenericType(Type(name)).GetField("Instance")!.GetValue(null)!;
void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

string root = args[1], topic = args[2], scenario = args[3];
var members = JsonSerializer.Deserialize<Dictionary<string, string[]>>(args[4])!;
var location = New("Infrastructure.Storage.WorkbenchLocation", root, true, null, null);
using var startup = (IDisposable)New("Application.WorkbenchStartup", location, root, null, null, null);
var events = New("Application.WorkbenchEvents");
var vault = New("Application.SecretVault", startup, events, new EphemeralDataProtectionProvider());
using var mcps = (IDisposable)New("Application.SecretMcpLaunches", vault, startup, Log("Application.SecretMcpLaunches"));
using var workbench = (IDisposable)New("Application.Workbench", startup, null, Log("Application.Workbench"), events, null, mcps, null);
using var store = (IDisposable)New("Infrastructure.Storage.WorkbenchStore", root, false, null);
var clock = new ManualClock();
Set(workbench, "idleSleep", New("Application.IdleSleepMonitor", clock));
var terminals = (IDictionary)Field(workbench, "terminals").GetValue(workbench)!;
var managed = new Dictionary<string, (object Terminal, SleepProcess Process)>();
foreach (var (name, binding) in members)
{
    var terminal = RuntimeHelpers.GetUninitializedObject(Type("Infrastructure.Terminal.TerminalSession"));
    foreach (string field in new[] { "outputLock", "consoleLock", "screens", "composingViewers", "mentionPickers" })
        Set(terminal, field, Activator.CreateInstance(Field(terminal, field).FieldType));
    var process = (SleepProcess)DispatchProxy.Create(Type("Infrastructure.Terminal.ITerminalProcess"), typeof(SleepProcess));
    Set(terminal, "process", process);
    Set(terminal, "drain", Task.CompletedTask);
    Set(terminal, "inputLock", new SemaphoreSlim(1));
    Set(terminal, "deliveryLock", new SemaphoreSlim(1));
    Set(terminal, "lastActivity", clock.GetTimestamp());
    Set(terminal, "<Transcript>k__BackingField", New("Domain.PlatformTranscriptLog"));
    Set(terminal, "<ControlName>k__BackingField", "isolated-control");
    Set(terminal, "<Generation>k__BackingField", Guid.NewGuid().ToString("N"));
    Set(terminal, "<GrantHash>k__BackingField", binding[1]);
    Set(terminal, "ProtocolActivity", "idle");
    terminals.Add(binding[0], terminal);
    managed.Add(name, (terminal, process));
}

Task Tick() => (Task)Call(workbench, "SleepIdleWindows", store, CancellationToken.None)!;
object Window(string name) => Call(store, "Window", members[name][0])!;
void CheckOnline(string name)
{
    Require(Property(Window(name), "Online") is true, $"{name}: window stopped unexpectedly");
    Require(managed[name].Process.StopCount == 0, $"{name}: process stopped unexpectedly");
}
void CheckSleeping(string name)
{
    var window = Window(name);
    Require(Property(window, "Online") is false && Property(window, "Session") as string == members[name][2],
        $"{name}: sleep did not preserve binding");
    var process = managed[name].Process;
    Require(process.StopCount == 1 && process.DisposeCount == 1 && !terminals.Contains(members[name][0]),
        $"{name}: graceful disposal did not complete");
}

if (scenario == "disabled")
{
    Require(Call(store, "IdleSleepMinutes") is 0, "disabled preference lost");
    await Tick();
    clock.Advance(3600);
    await Tick();
    CheckOnline("quiet");
}
else
{
    Require(Call(store, "IdleSleepMinutes") is 20, "missing setting must default to 20");
    var approval = New("Domain.PlatformApproval", Guid.NewGuid().ToString("N"), "write", "等待用户审批", false, false);
    Set(managed["approval"].Terminal, "PlatformStatus",
        New("Domain.PlatformTerminalStatus", null, null, 0, 0L, 0L, approval, false, false, false));
    var nativeScreens = (IDictionary)Field(managed["nativeApproval"].Terminal, "screens").GetValue(managed["nativeApproval"].Terminal)!;
    nativeScreens.Add(1, (0L, "blocked", (string?)null, false, (string?)null, false, (string?)null));
    Set(managed["nativeApproval"].Terminal, "<ControlName>k__BackingField", null);
    Set(managed["draft"].Terminal, "manualTextPending", true);
    Set(managed["active"].Terminal, "ProtocolActivity", "working");
    var runtime = Property(events, "WindowActivity")!;
    var plugin = (IDisposable)Call(runtime, "BeginPlugin", members["plugin"][0], members["plugin"][1])!;
    var transcript = Property(managed["transcript"].Terminal, "Transcript")!;
    Call(transcript, "Update", New("Domain.PlatformTranscriptEntry", 1L, "turn", null, null, null, null, 0L,
        null, null, null, true, null, null, null, false, 0, null, null));
    await Tick();
    clock.Advance(1195);
    await Tick();
    foreach (string name in members.Keys) CheckOnline(name);

    // Fresh output, a recent key event and a new terminal generation each start a new interval.
    Set(managed["output"].Terminal, "lastActivity", clock.GetTimestamp());
    Set(managed["keyboard"].Terminal, "lastKeyboardInput", Stopwatch.GetTimestamp());
    Set(managed["generation"].Terminal, "<Generation>k__BackingField", Guid.NewGuid().ToString("N"));
    clock.Advance(5);
    await Tick();
    CheckSleeping("quiet");
    foreach (string name in members.Keys.Where(name => name != "quiet")) CheckOnline(name);

    // The real group-chat handler uses this queue operation. Claim the wake, leaving the persisted session available to Start.
    string target = members["quiet"][0];
    Call(store, "PostUserChat", topic, New("Domain.ChatInput", "wake from group chat", new[] { target }, null, true, null, false, null, null, null, null, false),
        Array.CreateInstance(Type("Domain.ChatUpload"), 0), null, null);
    Require(((IList)Call(store, "WakeTargets")!).Contains(target), "incoming mention did not request wake");
    Require(Call(store, "TakeWake", target) is true && Call(store, "TakeWake", target) is false, "wake claim was not atomic");
    Require(Property(Window("quiet"), "Session") as string == members["quiet"][2], "wake lost original session");
    string[] schedules = JsonSerializer.Deserialize<string[]>(args[5])!;
    Func<string, bool> offline = _ => false;
    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    Require(Call(store, "RunSchedule", schedules[0], null, now, TimeZoneInfo.Utc, offline) as string == "queued",
        "the scheduler treated an auto-sleeping window as manually offline");
    Require(((IList)Call(store, "WakeTargets")!).Contains(target) && Call(store, "TakeWake", target) is true,
        "scheduled group message did not request the same wake");
    Call(store, "PostUserChat", args[6], New("Domain.ChatInput", "wake from a linked group", new[] { target }, null, true, null, false, null, null, null, null, false),
        Array.CreateInstance(Type("Domain.ChatUpload"), 0), null, null);
    Require(((IList)Call(store, "WakeTargets")!).Contains(target) && Call(store, "TakeWake", target) is true,
        "authorized linked group message did not request the same wake");
    Call(store, "StopWindow", target);
    Require(Call(store, "RunSchedule", schedules[1], null, now, TimeZoneInfo.Utc, offline) as string == "skipped_offline",
        "manual stop must restore the existing offline skip");

    plugin.Dispose();
    await Tick(); // A coincident event must not bypass the five-second check interval.
    CheckOnline("plugin");
    Set(managed["keyboard"].Terminal, "lastKeyboardInput", Stopwatch.GetTimestamp() - 6 * Stopwatch.Frequency);
    clock.Advance(5);
    await Tick();
    CheckOnline("plugin");
    clock.Advance(1200);
    await Tick();
    CheckSleeping("plugin");
    CheckSleeping("output");
    CheckSleeping("keyboard");
    CheckSleeping("generation");
    foreach (string name in new[] { "working", "pending", "writing", "confirmation", "approval", "nativeApproval", "draft", "active",
                 "continuation", "transcript" })
        CheckOnline(name);
}

Console.WriteLine("PASS " + scenario + " through real Workbench idle sleep, SQLite and process lifetime");

public class SleepProcess : DispatchProxy
{
    internal int StopCount, DisposeCount;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method?.Name)
        {
            case "get_ExitCode": return StopCount == 0 ? (uint?)null : 0U;
            case "Stop": StopCount++; return null;
            case "Dispose": DisposeCount++; return null;
            default: throw new NotSupportedException(method?.Name);
        }
    }
}

internal sealed class ManualClock : TimeProvider
{
    private long now = Stopwatch.GetTimestamp();
    public override long GetTimestamp() => now;
    public override long TimestampFrequency => Stopwatch.Frequency;
    internal void Advance(int seconds) => now += seconds * TimestampFrequency;
}
