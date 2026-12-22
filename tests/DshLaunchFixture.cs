using System.Reflection;
using System.Text.Json;

var assembly=Assembly.LoadFrom(Path.GetFullPath(args[0]));
Type TypeOf(string name)=>assembly.GetType("FF.AgentCollaboration."+name,true)!;
object Make(string name,params object?[] values)=>Activator.CreateInstance(TypeOf(name),
    BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance,null,values,null)!;
var window=Make("Domain.AgentWindow",args[1],"fixture","dsh",args[2],null,args[3],null,null,true,true,args[4]);
var mcp=Make("Engines.EngineMcp",args[5],"workbench-mcp","fixture",Array.Empty<string>(),null);
using var engine=(IDisposable)Make("Engines.DeepSeekEngine",args[2]);
var prepare=engine.GetType().GetMethod("PrepareTerminal",BindingFlags.NonPublic|BindingFlags.Instance)!;
var pending=(Task)prepare.Invoke(engine,[window,mcp,null,null,false,CancellationToken.None])!;
await pending;
var launch=pending.GetType().GetProperty("Result")!.GetValue(pending)!;
var env=(IReadOnlyDictionary<string,string>)launch.GetType().GetProperty("Environment")!.GetValue(launch)!;
var command=(List<string>)launch.GetType().GetProperty("Arguments")!.GetValue(launch)!;
if(command[^2]!="dsh-pane" || command[^1]!=args[3] || env["FF_DSH_WINDOW_ID"]!=args[1]
    || env["FF_DSH_WORKBENCH_ROOT"]!=args[5]) throw new Exception("Unexpected DSH launch");
Console.WriteLine(JsonSerializer.Serialize(new {env=env.Where(p=>p.Key is "FF_DSH_WINDOW_ID" or "FF_DSH_WORKBENCH_ROOT")
    .ToDictionary(),command=command.TakeLast(2)}));
