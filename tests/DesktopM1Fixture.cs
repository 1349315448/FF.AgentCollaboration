using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.Loader;

var assembly=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
const BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static;
Type TypeOf(string name)=>assembly.GetType("FF.AgentCollaboration."+name,true)!;
object New(string name,params object?[] values)=>Activator.CreateInstance(TypeOf(name),flags,null,values,null)!;
void Check(bool passed,string label) { if (!passed) throw new Exception(label); }
var driver=New("Engines.CodexRpcDriver",null,".","codex");
var type=driver.GetType();
type.GetField("session",flags)!.SetValue(driver,"session");
type.GetField("turn",flags)!.SetValue(driver,"turn");
int prompts=0;
bool allow=true;
type.GetProperty("Permission",flags)!.SetValue(driver,(Func<JsonNode?,CancellationToken,Task<object>>)((data,ct)=>{
    Check((bool?)data?["requiresExplicitConsent"]==true,"MCP approval must be explicit");
    prompts++;
    return Task.FromResult<object>(new {outcome=new {optionId=allow?"once":"no"}});
}));
async Task<string?> Decide(string turn,string mode,string fields)
{
    var input=new JsonObject {["threadId"]="session",["turnId"]=turn,["mode"]=mode,["serverName"]="external",
        ["message"]="Confirm tool",["requestedSchema"]=new JsonObject {["type"]="object",["properties"]=JsonNode.Parse(fields)}};
    var result=await (Task<object?>)type.GetMethod("OnApproval",flags)!.Invoke(driver,
        ["mcpServer/elicitation/request",input,CancellationToken.None])!;
    return (string?)JsonSerializer.SerializeToNode(result)?["action"];
}
Check(await Decide("turn","form","{}")=="accept","accept");
allow=false;
Check(await Decide("turn","form","{}")=="decline","decline");
Check(await Decide("other","form","{}")=="decline" && await Decide("turn","url","{}")=="decline" &&
    await Decide("turn","form","{\"input\":{}}")=="decline" && prompts==2,"foreign or unsupported form");
var launch=new List<string>();
TypeOf("Engines.McpConfig").GetMethod("AppendCodex",flags)!.Invoke(null,
    [launch,New("Engines.EngineMcp",".","workbench-mcp","test",Array.Empty<string>(),null),true]);
Check(launch[1].Contains("receive_message = { approval_mode = \"approve\" }") &&
    launch[1].Contains("request_user_confirmation = { approval_mode = \"approve\" }") &&
    !launch[1].Contains("default_tools_approval_mode") && !launch[1].Contains("send_to_agent"),"ff_collab scope");
Console.WriteLine("PASS Codex receive grant, consent, decline and invalid correlation");

var writer=New("Engines.PlatformTranscriptWriter");
void Call(string name,params object?[] values)=>writer.GetType().GetMethod(name,flags)!.Invoke(writer,values);
string? Answer(){
    var entry=writer.GetType().GetField("current",flags)!.GetValue(writer)!;
    return (string?)entry.GetType().GetProperty("Answer",flags)!.GetValue(entry);
}
Call("Begin",false);
Call("Answer","one");Call("Answer","!");
Call("Thought","think");Call("Answer","\ntwo\n\n");
Call("Approval","ask");Call("Answer","three");
Call("Tool","t","read","completed",null,null,null,null,null,(Func<string,string>)(s=>s));
Call("Answer","four");
Call("Steer",1L,New("Domain.PlatformTurnInput","follow-up",null,null,0,false));
Call("Thought","think");Call("Answer","");Call("Answer","five");
Check(Answer()=="one!\n\ntwo\n\nthree\n\nfour\n\n---\n\nfive","paragraphs: "+Answer());
Call("Approval","pending");Call("Begin",false);Call("Answer","new");
Check(Answer()=="new","new turn");
Console.WriteLine("PASS streaming, thought, approval, tool, steer and reset");
