using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

// Exercise the actual snapshot and readiness calculation with a controlled idle platform process.
string dll=Path.GetFullPath(args[0]);
var resolver=new AssemblyDependencyResolver(dll);
var loader=AssemblyLoadContext.Default;
loader.Resolving+=(_,name)=>resolver.ResolveAssemblyToPath(name) is { } path ? loader.LoadFromAssemblyPath(path) : null;
loader.ResolvingUnmanagedDll+=(_,name)=>resolver.ResolveUnmanagedDllToPath(name) is { } path
    ? System.Runtime.InteropServices.NativeLibrary.Load(path) : IntPtr.Zero;
var assembly=loader.LoadFromAssemblyPath(dll);
const BindingFlags flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
Type Type(string name)=>assembly.GetType("FF.AgentCollaboration."+name,true)!;
object New(string name,params object?[] values)=>Activator.CreateInstance(Type(name),flags,null,values,null)!;
void Set(object self,string name,object? value)=>self.GetType().GetField(name,flags)!.SetValue(self,value);
object? Call(object self,string name,params object?[] values)=>self.GetType().GetMethod(name,flags)!.Invoke(self,values);

string root=args[1], window=args[2], topic=args[3];
var location=New("Infrastructure.Storage.WorkbenchLocation",root,true,null,null);
using var startup=(IDisposable)New("Application.WorkbenchStartup",location,root,null,null,null);
var rtc=RuntimeHelpers.GetUninitializedObject(Type("Application.RtcTransport"));
Set(rtc,"sessions",Activator.CreateInstance(rtc.GetType().GetField("sessions",flags)!.FieldType));
var bench=New("Application.Workbench",startup,null,null,New("Application.WorkbenchEvents"),rtc,null,null);
var terminal=RuntimeHelpers.GetUninitializedObject(Type("Infrastructure.Terminal.TerminalSession"));
Set(terminal,"outputLock",new object());
Set(terminal,"<Generation>k__BackingField","controlled-generation");
Set(terminal,"<ControlName>k__BackingField","controlled-platform");
Set(terminal,"<Transcript>k__BackingField",New("Domain.PlatformTranscriptLog"));
Set(terminal,"<GrantHash>k__BackingField",args[5]);
Set(terminal,"<NativeInbox>k__BackingField",true);
Set(terminal,"ProtocolActivity","idle");
if(args[4]=="thinking") Set(terminal,"PlatformStatus",New("Domain.PlatformTerminalStatus","thinking",null,0,0L,0L,null,false,false,false));
if(args[4]=="waiting") Set(terminal,"ProtocolActivity","waiting");
if(args[4]=="pipe-ended") Set(terminal,"ended",true);
var process=(IdlePlatformProcess)DispatchProxy.Create(Type("Infrastructure.Terminal.ITerminalProcess"),typeof(IdlePlatformProcess));
process.ExitCode=args[4]=="offline" ? 0u : null;
Set(terminal,"process",process);
var terminals=(IDictionary)bench.GetType().GetField("terminals",flags)!.GetValue(bench)!;
terminals.Add(window,terminal);
var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
if (args.Length > 6)
{
    var contract=Type("Domain."+args[6]);
    using var state=(IDisposable)New("Infrastructure.Storage.WorkbenchStore",root,false,null);
    var payload=JsonSerializer.Deserialize(Console.In.ReadToEnd(),contract,json);
    var method=bench.GetType().GetMethod("WithPeerActivity",flags,[state.GetType(),contract])!;
    Console.WriteLine(JsonSerializer.Serialize(method.Invoke(bench,[state,payload]),json));
}
else Console.WriteLine(JsonSerializer.Serialize(Call(bench,"Snapshot",topic,6,false),json));

public class IdlePlatformProcess : DispatchProxy
{
    internal uint? ExitCode;
    protected override object? Invoke(MethodInfo? target,object?[]? values)=>
        target?.Name=="get_ExitCode" ? ExitCode : throw new InvalidOperationException(target?.Name);
}
