using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Loader;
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
