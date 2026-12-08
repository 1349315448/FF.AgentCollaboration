using System.Linq.Expressions;
using System.Collections;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

// Call the candidate's actual monitor and SQLite code. Only the terminal state, clock and mail output are controlled.
var resolver=new AssemblyDependencyResolver(Path.GetFullPath(args[0]));
var loader=AssemblyLoadContext.Default;
loader.Resolving+=(_,name)=>resolver.ResolveAssemblyToPath(name) is { } path ? loader.LoadFromAssemblyPath(path) : null;
loader.ResolvingUnmanagedDll+=(_,name)=>resolver.ResolveUnmanagedDllToPath(name) is { } path ?
    System.Runtime.InteropServices.NativeLibrary.Load(path) : IntPtr.Zero;
var assembly=loader.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
Type Type(string name)=>assembly.GetType("FF.AgentCollaboration."+name,true)!;
object New(string name,params object?[] values)=>Activator.CreateInstance(Type(name),flags,null,values,null)!;
object? Call(object self,string name,params object?[] values)=>self.GetType().GetMethod(name,flags)!.Invoke(self,values);
void Set(object self,string name,object? value)=>self.GetType().GetField(name,flags)!.SetValue(self,value);
object Logger(string name)=>typeof(NullLogger<>).MakeGenericType(Type(name))
    .GetField("Instance",BindingFlags.Public|BindingFlags.Static)!.GetValue(null)!;

string root=args[1],worker=args[2],scenario=args[4];
var location=New("Infrastructure.Storage.WorkbenchLocation",root,true,null,null);
using var startup=(IDisposable)New("Application.WorkbenchStartup",location,root,null,null,null);
var events=New("Application.WorkbenchEvents");
using var mail=(IDisposable)New("Application.NotificationService",startup,events,null,Logger("Application.NotificationService"));
var clock=new ManualClock(args.Length>7 ? DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(args[7])) : DateTimeOffset.UtcNow.AddMilliseconds(-50));
var monitor=New("Application.AgentInterruptMonitor",startup,events,mail,Logger("Application.AgentInterruptMonitor"),clock);
var json=new JsonSerializerOptions{Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
string fields=JsonSerializer.Serialize(new Dictionary<string,string>{
    ["FF_P0_WINDOW_GRANT"]="fixture-nested-grant\\",
    ["X-Lx-Service-Key"]="fixture-nested-issuer \"hidden\" tail",
    ["keep"]="inner ok"
},json);
string nested=JsonSerializer.Serialize(new {message=fields,keep="envelope ok"},json);
string recursive=JsonSerializer.Serialize(new {message=nested,keep="outer ok"},json);
string unicode=JsonSerializer.Serialize(new {message=fields,keep="envelope ok"});
string sample="\x1b[31merror: quota reached\x1b[0m FF_P0_WINDOW_GRANT=fixture-window-grant\r\n"+
    "error: Authorization: Bearer fixture-sensitive-marker; FF_RPC_TOKEN = \"fixture token with spaces\"\r\n"+
    "error: sk-fixture-marker-1234; FF_TEST_GRANT: fixture-other-grant; FF_RPC_KEY='fixture key with spaces'\r\n"+
    "error: \"X-Lx-Service-Key\": \"fixture issuer \\\"quoted\\\" tail\"; x-lx-service-key=fixture-issuer; keep=ok; nested="+nested;
var terminal=RuntimeHelpers.GetUninitializedObject(Type("Infrastructure.Terminal.TerminalSession"));
foreach (string field in new[]{"outputLock","screens","replay","viewers","mentionPickers","composingViewers","visibleDrafts","ready"})
    Set(terminal,field,Activator.CreateInstance(terminal.GetType().GetField(field,flags)!.FieldType));
Set(terminal,"<Generation>k__BackingField","fixture-generation");
Set(terminal,"<Transcript>k__BackingField",New("Domain.PlatformTranscriptLog"));
var process=(TerminalFixtureProcess)DispatchProxy.Create(Type("Infrastructure.Terminal.ITerminalProcess"),typeof(TerminalFixtureProcess));
Set(terminal,"process",process);
var messages=new List<string>();
var terminals=(IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string),terminal.GetType()))!;
terminals.Add(worker,terminal);

void Platform(string? phase=null,object? approval=null)
{
    Set(terminal,"<ControlName>k__BackingField","control");
    Set(terminal,"<GrantHash>k__BackingField",args[6]);
    Set(terminal,"ProtocolActivity","idle");
    Set(terminal,"PlatformStatus",New("Domain.PlatformTerminalStatus",phase,null,0,0L,0L,approval,false,false,false));
}

void Native(string screen)
{
    Set(terminal,"<GrantHash>k__BackingField",args[6]);
    var viewers=(IDictionary)terminal.GetType().GetField("viewers",flags)!.GetValue(terminal)!;
    var screens=(IDictionary)terminal.GetType().GetField("screens",flags)!.GetValue(terminal)!;
    viewers[1]=null;
    screens[1]=(0L,screen,(string?)null,screen=="clear",(string?)null,false,(string?)null);
}

void Observe()=>Call(monitor,"ObserveTerminals",terminals);

object Coordinator()
{
    var id=Expression.Parameter(typeof(string));
    var result=Expression.Condition(Expression.Equal(id,Expression.Constant(worker)),
        Expression.Constant(terminal,terminal.GetType()),Expression.Constant(null,terminal.GetType()));
    var find=Expression.Lambda(result,id).Compile();
    return New("Application.PlatformTerminalCoordinator",startup,events,find,find,null,monitor);
}

void Transcript(object coordinator,string control,bool active,string? error,string? shortId,DateTimeOffset started)
{
    var entries=Array.CreateInstance(Type("Domain.PlatformTranscriptEntry"),1);
    object? input=shortId==null ? null : New("Domain.PlatformTurnInput","fixture",null,shortId,0,false);
    entries.SetValue(New("Domain.PlatformTranscriptEntry",1L,"turn",null,input,null,null,0L,null,null,null,active,
        error,null,null,false,started,active?null:DateTimeOffset.UtcNow),0);
    var batch=New("Domain.PlatformTranscriptBatch",1L,1L,false,entries);
    Call(coordinator,"UpdateTranscript",worker,control,batch);
    Call(coordinator,"UpdateTranscript",worker,control,batch);
}

if (scenario.StartsWith("approval-",StringComparison.Ordinal))
{
    bool native=scenario=="approval-native";
    string? card=native ? null : new string('a',32);
    void ObserveApproval(bool waiting)=>Call(monitor,"ObserveApprovalState",worker,"current-generation",waiting ? card : null,native && waiting);
    void ExpectMail(bool expected)
    {
        if (HasMail()!=expected) throw new InvalidOperationException("unexpected approval mail count");
    }
    if (!native)
    {
        Call(events,"OpenPage","local");
        var windows=(IDictionary)events.GetType().GetField("owners",flags)!.GetValue(events)!;
        var page=windows["local"]!;
        page.GetType().GetProperty("Streams",flags)!.SetValue(page,1);
    }
    ObserveApproval(true);
    clock.Advance(24);
    ObserveApproval(true);
    ExpectMail(false);
    clock.Advance(1);
    ObserveApproval(true);
    if (!native)
    {
        ExpectMail(false);
        Call(events,"SetLocalLock",true);
        ObserveApproval(true);
    }
    ExpectMail(true);
    clock.Advance(65);
    ObserveApproval(true);
    ExpectMail(false);
    ObserveApproval(false);
    if (!native)
    {
        ObserveApproval(true);
        clock.Advance(25);
        ObserveApproval(true);
        card=new string('b',32);
        ObserveApproval(true);
    }
    else ObserveApproval(true);
    clock.Advance(25);
    ObserveApproval(true);
}
else if (scenario.StartsWith("dispatch-",StringComparison.Ordinal))
{
    Platform();
    if (scenario=="dispatch-old") Set(terminal,"<GrantHash>k__BackingField","retired-grant");
    if (scenario=="dispatch-busy") Set(terminal,"ProtocolActivity","working");
    clock.Advance(scenario=="dispatch-early" ? 4 : 5);
    Call(monitor,"DispatchRetries",terminals);
    Call(monitor,"DispatchRetries",terminals);
}
else if (scenario=="verify-claimed-retry")
{
    using var db=(IDisposable)New("Infrastructure.Storage.WorkbenchStore",root,false,null);
    if ((bool)Call(db,"KeepClaimedInterruptRetry",args[5])!) throw new InvalidOperationException("disabled retry can reach the protocol");
}
else if(scenario is "exit" or "platform-exit" or "platform-exit-old" or "exit-normal" or
    "platform-exit-received" or "platform-exit-received-normal")
{
    Set(terminal,"<GrantHash>k__BackingField",args[6]);
    if(scenario.StartsWith("platform",StringComparison.Ordinal))
    {
        Set(terminal,"<ControlName>k__BackingField","control");
        Set(terminal,"PlatformReady",true);
    }
    if (scenario is "platform-exit-received" or "platform-exit-received-normal")
        Transcript(Coordinator(),"control",true,null,args[5][..8],DateTimeOffset.UtcNow.AddSeconds(-1));
    process.Code=scenario.EndsWith("-normal",StringComparison.Ordinal) ? 0u : 9u;
    var replay=terminal.GetType().GetField("replay",flags)!.GetValue(terminal)!;
    Call(replay,"Enqueue",New("Infrastructure.Terminal.TerminalFrame",1L,Encoding.UTF8.GetBytes(sample),0));
    Call(monitor,"TerminalExited",worker,terminal,null);
}
else if (scenario is "user-stop" or "user-interrupt-send")
{
    Platform();
    string control="ff-interrupt-test-"+Guid.NewGuid().ToString("N");
    Set(terminal,"<ControlName>k__BackingField",control);
    Set(terminal,"PlatformReady",true);
    var coordinator=Coordinator();
    string action=scenario=="user-stop"?"interrupt":"interrupt-send";
    var started=DateTimeOffset.UtcNow.AddSeconds(-5);
    using var server=new NamedPipeServerStream(control,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(4));
    var responding=Respond();
    await (Task)Call(coordinator,"PlatformAction",worker,"fixture-generation",action,args[5],null,timeout.Token,null,null)!;
    await responding;
    Transcript(coordinator,control,false,sample,args[5][..8],started);
    process.Code=9;
    Call(monitor,"TerminalExited",worker,terminal,null);

    async Task Respond()
    {
        await server.WaitForConnectionAsync(timeout.Token);
        using var reader=new StreamReader(server,leaveOpen:true);
        using var writer=new StreamWriter(server,leaveOpen:true){AutoFlush=true};
        string? line=await reader.ReadLineAsync(timeout.Token);
        if (line==null || JsonDocument.Parse(line).RootElement.GetProperty("Action").GetString()!=action)
            throw new InvalidOperationException("unexpected terminal control");
        await writer.WriteLineAsync("{\"Ok\":true}");
    }
}
else if(scenario.StartsWith("platform",StringComparison.Ordinal))
{
    Set(terminal,"<ControlName>k__BackingField","control");
    Set(terminal,"<GrantHash>k__BackingField",args[6]);
    var approval=scenario=="platform-approval" ? New("Domain.PlatformApproval",new string('a',32),"read","fixture",false,false) : null;
    if(approval!=null) Set(terminal,"PlatformStatus",New("Domain.PlatformTerminalStatus","tool",null,0,0L,0L,approval,false,false,false));
    bool retry=scenario=="platform-retry";
    bool complete=scenario=="platform-completed";
    string? shortId=scenario is "platform-input" or "platform-late" or "platform-completed" ? args[5][..8] : null;
    var started=scenario=="platform-late" ? DateTimeOffset.UtcNow.AddSeconds(-10) : DateTimeOffset.UtcNow;
    Transcript(Coordinator(),"control",retry,retry||complete?null:sample,shortId,started);
    if (complete)
    {
        Platform();
        Observe();
        clock.Advance(60);
        Observe();
    }
}
else
{
    if (scenario=="idle-native") Native("clear");
    else Platform();
    Observe();
    clock.Advance(60);
    Observe();
}

while (HasMail()) { }
var engineMessage=Type("Shared.DiagnosticText").GetMethod("EngineMessage",BindingFlags.Static|BindingFlags.NonPublic)!;
var diagnostics=(string)engineMessage.Invoke(null,[sample.ReplaceLineEndings("\n")])!;
var recursiveDiagnostics=(string)engineMessage.Invoke(null,[recursive])!;
var unicodeDiagnostics=(string)engineMessage.Invoke(null,[unicode])!;
Console.WriteLine(JsonSerializer.Serialize(new {mail=messages.Count>0,payload=messages.FirstOrDefault(),messages,diagnostics,recursiveDiagnostics,unicodeDiagnostics}));

bool HasMail()
{
    var queue=mail.GetType().GetField("cards",flags)!.GetValue(mail)!;
    var reader=queue.GetType().GetProperty("Reader",flags)!.GetValue(queue)!;
    object?[] pending=[null];
    if (!(bool)Call(reader,"TryRead",pending)!) return false;
    messages.Add(pending[0]!.ToString()!);
    return true;
}

public class TerminalFixtureProcess : DispatchProxy
{
    internal uint? Code;
    protected override object? Invoke(MethodInfo? targetMethod,object?[]? args)=>
        targetMethod?.Name=="get_ExitCode" ? Code : throw new NotSupportedException(targetMethod?.Name);
}

internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private long ticks;
    public override DateTimeOffset GetUtcNow()=>start.AddTicks(ticks);
    public override long GetTimestamp()=>ticks;
    public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
    internal void Advance(int seconds)=>ticks+=TimeSpan.FromSeconds(seconds).Ticks;
}
