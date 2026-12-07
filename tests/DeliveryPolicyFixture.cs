using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

// 调用已构建工作台的真实策略与 SQLite 仓储。只替代在线窗格的就绪信号。
string dll = Path.GetFullPath(args[0]);
var resolver = new AssemblyDependencyResolver(dll);
var loader = AssemblyLoadContext.Default;
loader.Resolving += (_, name) => resolver.ResolveAssemblyToPath(name) is { } path ? loader.LoadFromAssemblyPath(path) : null;
loader.ResolvingUnmanagedDll += (_, name) => resolver.ResolveUnmanagedDllToPath(name) is { } path
    ? System.Runtime.InteropServices.NativeLibrary.Load(path) : IntPtr.Zero;
var workbench = loader.LoadFromAssemblyPath(dll);
const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
Type Type(string name) => workbench.GetType("FF.AgentCollaboration." + name, throwOnError:true)!;
object New(string name,params object?[] values) => Activator.CreateInstance(Type(name),flags,null,values,null)!;
object? Call(Type type,string name,object? instance,params object?[] values) =>
    type.GetMethod(name,flags)!.Invoke(instance,values);

using var state=(IDisposable)New("Infrastructure.Storage.WorkbenchStore",args[1],false,null);
if (args[2]=="steer-batch")
{
    var change=New("Engines.PlatformChange","steer",null,null,null,args[4],true);
    ((Task)Call(Type("Engines.PlatformTerminalControl"),"Send",null,args[3],change,CancellationToken.None)!).GetAwaiter().GetResult();
    return;
}
if (args[2]=="manual-batch")
{
    var location=New("Infrastructure.Storage.WorkbenchLocation",args[1],true,null,null);
    var startup=New("Application.WorkbenchStartup",location,args[1],null,null,null);
    var bench=New("Application.Workbench",startup,null,null,New("Application.WorkbenchEvents"),null,null,null);
    var terminalType=Type("Infrastructure.Terminal.TerminalSession");
    var terminal=RuntimeHelpers.GetUninitializedObject(terminalType);
    terminalType.GetField("ProtocolActivity",flags)!.SetValue(terminal,"idle");
    ((IDictionary)bench.GetType().GetField("terminals",flags)!.GetValue(bench)!).Add(args[3],terminal);
    try
    {
        await (Task)Call(bench.GetType(),"RequestDeliveryBatch",bench,args[3],CancellationToken.None)!;
        Console.WriteLine(JsonSerializer.Serialize(new {ok=true}));
    }
    catch (Exception error) when (error.GetBaseException().GetType()==Type("Domain.WorkbenchError"))
    {
        var cause=error.GetBaseException();
        var failure=cause.GetType().GetProperty("Failure",flags)!.GetValue(cause)!.ToString();
        Console.WriteLine(JsonSerializer.Serialize(new {ok=false,error=cause.Message,failure}));
    }
    return;
}
if (args[2]=="pty-batch")
{
    var window=Call(state.GetType(),"Window",state,args[3]);
    var item=Call(state.GetType(),"Preview",state,args[4]);
    var batch=Call(state.GetType(),"PreviewPtyBatch",state,window,item,false)!;
    if (!(bool)Call(state.GetType(),"ClaimPtyBatch",state,batch,false,false)!) throw new InvalidOperationException("Batch was not claimed");
    Call(state.GetType(),"MarkPointerSent",state,args[4]);
    Console.WriteLine(batch.GetType().GetProperty("Pointer",flags)!.GetValue(batch));
    return;
}
if (args[2]=="policy")
{
    var window=Call(state.GetType(),"Window",state,args[3]);
    var item=Call(state.GetType(),"Preview",state,args[4]);
    object? approval=args[5]=="approval" ? New("Domain.PlatformApproval",new string('a',32),"read","fixture",false,false) : null;
    var status=New("Domain.PlatformTerminalStatus","working",null,0,0L,0L,approval,args[5]!="queue",false,false);
    Console.WriteLine(Call(Type("Application.DeliveryPolicy"),"BusyAction",null,window,item,status) ?? "queue");
    return;
}

var readinessType=Type("Application.DeliveryReadiness");
var watchdog=New("Application.DeliveryWatchdog",New("Application.WorkbenchEvents"),NullLogger.Instance);
var tick=watchdog.GetType().GetMethod("Tick",flags)!;
object? readiness=args[2]=="busy" ? null : New("Application.DeliveryReadiness",true,args[2]!="idle-no-pointer");
var windowId=Expression.Parameter(typeof(string),"window");
Expression windowReadiness=Expression.Constant(readiness,readinessType);
if (args[2]=="idle-except")
    windowReadiness=Expression.Condition(Expression.Equal(windowId,Expression.Constant(args[3])),
        Expression.Constant(null,readinessType),windowReadiness);
var find=Expression.Lambda(tick.GetParameters()[1].ParameterType,windowReadiness,windowId).Compile();
tick.Invoke(watchdog,[state,find,new Dictionary<string,Task>()]);
