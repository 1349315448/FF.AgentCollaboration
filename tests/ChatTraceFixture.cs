using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;

var resolver=new AssemblyDependencyResolver(args[0]);
var loader=AssemblyLoadContext.Default;
loader.Resolving+=(_,name)=>resolver.ResolveAssemblyToPath(name) is { } path ? loader.LoadFromAssemblyPath(path) : null;
loader.ResolvingUnmanagedDll+=(_,name)=>resolver.ResolveUnmanagedDllToPath(name) is { } path ?
    System.Runtime.InteropServices.NativeLibrary.Load(path) : IntPtr.Zero;
var assembly=loader.LoadFromAssemblyPath(args[0]);
const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
Type T(string name)=>assembly.GetType("FF.AgentCollaboration."+name,true)!;
object New(string name,params object?[] values)=>Activator.CreateInstance(T(name),flags,null,values,null)!;
object? Call(object self,string name,params object?[] values)=>self.GetType().GetMethod(name,flags)!.Invoke(self,values);
void Set(object self,string name,object? value)=>self.GetType().GetField(name,flags)!.SetValue(self,value);
void Check(bool ok,string test) { if(!ok) throw new Exception(test); }
string root=args[1],window=args[2],topic=args[3],post=args[4];
var ids=args.Skip(6).ToArray();
var writer=New("Engines.PlatformTranscriptWriter");
Call(writer,"Begin",false);
Call(writer,"Input",New("Domain.PlatformTurnInput","test","sender",ids[0],0,false));
Call(writer,"Origin",1L,new[]{ids[0],ids[1]},false,false,true);
Call(writer,"Answer","answer");
Call(writer,"Finish",(object?)null);
var capture=new Capture();
using var client=new HttpClient(capture){BaseAddress=new Uri("http://localhost/")};
using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
await (Task)Call(writer,"Publish",client,timeout.Token)!;
var wire=capture.Body!;
Check(wire["origins"]!["1"]!["ids"]![1]!.ToString()==ids[1] &&
    wire["entries"]![0]!["input"]!["shortId"]!.ToString()==ids[0][..8] &&
    !wire["entries"]!.ToString().Contains(ids[0]),"writer identity separation");
Console.WriteLine("PASS writer full receipt IDs and separate short display ID");
var location=New("Infrastructure.Storage.WorkbenchLocation",root,true,null,null);
using var startup=(IDisposable)New("Application.WorkbenchStartup",location,root,null,null,null);
var terminal=RuntimeHelpers.GetUninitializedObject(T("Infrastructure.Terminal.TerminalSession"));
Set(terminal,"outputLock",new object());
Set(terminal,"<Generation>k__BackingField","fixture");
Set(terminal,"<GrantHash>k__BackingField",args[5]);
Set(terminal,"<ControlName>k__BackingField","fixture");
Set(terminal,"<Transcript>k__BackingField",New("Domain.PlatformTranscriptLog"));
Set(terminal,"process",DispatchProxy.Create(T("Infrastructure.Terminal.ITerminalProcess"),typeof(Online)));
var lookup=Expression.Lambda(Expression.Constant(terminal,terminal.GetType()),Expression.Parameter(typeof(string))).Compile();
var traces=New("Application.ChatTraceService",startup,New("Application.WorkbenchEvents"),lookup);
using var db=(IDisposable)New("Infrastructure.Storage.WorkbenchStore",root,false,null);
long rev=0;
var json=JsonSerializerOptions.Web;
void Push(int turn,string[] receipts,bool done=false,bool hide=false,bool replay=false,string answer="normal",string status="failed")
{
    var data=new { revision=++rev,firstId=1,reset=false,entries=new[]{new {id=turn,kind="turn",inProgress=!done,
        startedAtUtc=replay?(DateTimeOffset?)null:DateTimeOffset.UtcNow,thought="live thought token=hidden123",thoughtMs=50,answer,
        tools=new[]{new {id="1",name="read",category="read",status,input="INPUT_PRIVATE",output="OUTPUT_PRIVATE"}}}},
        origins=new Dictionary<int,object>{{turn,new {ids=receipts,@private=hide}}}};
    var batch=JsonSerializer.Deserialize(JsonSerializer.Serialize(data,json),T("Domain.PlatformTranscriptBatch"),json);
    Check((bool)Call(traces,"Apply",window,terminal,batch)!,"apply");
}
JsonNode Detail()=>JsonSerializer.SerializeToNode(Call(traces,"Detail",db,topic,post,ids[0]),json)!;
Push(1,[ids[0]]);
var live=Detail();
JsonNode ListTrace(bool preview)
{
    var history=Call(db,"ChatHistory",topic,null,null,true)!;
    Call(traces,"Enrich",db,topic,history,preview);
    return JsonSerializer.SerializeToNode(history,json)!.AsArray().Single(p=>p!["id"]!.ToString()==post)!["receipts"]![0]!["trace"]!;
}
bool Omitted(JsonNode summary)=>!summary.AsObject().ContainsKey("latestLine") && !summary.AsObject().ContainsKey("latestKind");
Check(Omitted(ListTrace(false)) && (string?)ListTrace(true)["latestLine"]=="normal","list preview guard");
Check((bool)live["summary"]!["running"]! && live["summary"]!["startedAtUtc"]!=null &&
    (string?)live["summary"]!["latestKind"]=="answer" && (string?)live["summary"]!["latestLine"]=="normal","answer preview");
Check((bool)live["summary"]!["live"]! && (int)live["summary"]!["failedTools"]! ==1 &&
    live["thought"]!.ToString().Contains("live thought") && !live.ToString().Contains("hidden123") &&
    !live.ToString().Contains("PRIVATE"),"safe live projection");
Push(1,[ids[0]],answer:"");
Check((string?)Detail()["summary"]!["latestKind"]=="thought" && !Detail().ToString().Contains("hidden123"),"masked preview");
Push(1,[ids[0]],answer:"first\n"+new string('中',118)+"😀 trailing");
Check(Detail()["summary"]!["latestLine"]!.ToString()==new string('中',118)+"…","single line and surrogate boundary");
Push(1,[ids[0]],status:"running");
Check((string?)Detail()["summary"]!["latestLine"]=="正在读取文件" && !Detail().ToString().Contains("PRIVATE"),"tool preview");
Push(1,[ids[0],ids[1]],true,answer:"token=hidden123\n"+new string('中',24000));
Check(!(bool)Detail()["summary"]!["running"]! && Omitted(Detail()["summary"]!),"completed omits preview keys");
Check((bool)Detail()["summary"]!["sharedTurn"]!,"shared turn");
Push(2,[ids[2]]);
Push(2,[ids[2]],true,true,answer:"PRIVATE_ANSWER");
Push(3,[ids[3]],true,replay:true);
Push(4,[ids[4]]);
Push(5,[ids[5]]);
var before=(System.Collections.IList)Call(db,"ChatTraces",topic,new[]{ids[5]},false)!;
Check(Call(traces,"Live",before[0])!=null,"public before mixed steer");
Push(5,[ids[5],ids[6]],true,answer:"CROSS_TOPIC");
Check(Call(traces,"Live",before[0])==null,"stale public row cannot expose mixed steer");
Push(6,[ids[7],ids[8]],true,answer:"batch answer");
Set(terminal,"<Generation>k__BackingField","different");
Check(Detail()["thought"]==null && (bool)Detail()["truncated"]!,"generation fallback");
Console.WriteLine("PASS live, shared, private, replay, cross-topic, snapshot, generation");

public class Online:DispatchProxy
{
    protected override object? Invoke(MethodInfo? method,object?[]? args)=>method?.Name=="get_ExitCode"?null:throw new NotSupportedException();
}

sealed class Capture:HttpMessageHandler
{
    public JsonNode? Body;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        Body=JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
        return new(System.Net.HttpStatusCode.Forbidden);
    }
}
