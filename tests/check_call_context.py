"""Run against isolated Release output. No browser, API key, host startup or network."""
from pathlib import Path
import tempfile,subprocess,sys
from xml.sax.saxutils import escape
dll=Path(sys.argv[1]).resolve()
assert dll.is_file()
with tempfile.TemporaryDirectory() as tmp:
    p=Path(tmp)
    (p/"Probe.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
<ImplicitUsings>enable</ImplicitUsings><NuGetAudit>false</NuGetAudit></PropertyGroup>
<ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/><Reference Include="Host"><HintPath>{escape(str(dll))}</HintPath></Reference></ItemGroup></Project>""",encoding="utf8")
    (p/"Program.cs").write_text(r'''
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
var a=Assembly.Load("FF.AgentCollaboration");
Type T(string n)=>a.GetType("FF.AgentCollaboration.Application."+n,true);
var time=new Clock();
var ctx=Activator.CreateInstance(T("CallContext"),time);
object Run(string name,params object[] args)=>T("CallContext").GetMethod(name,BindingFlags.Instance|BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public).Invoke(ctx,args);
string Prompt(int n=15360)=>(string)Run("Prompt","{}","无",null,n);
void Check(bool ok){if(!ok)throw new Exception("Unexpected result");}
void Refused(string name,params object[] args){
    try{Run(name,args);throw new Exception("not refused: "+name);}
    catch(TargetInvocationException ex)when(ex.InnerException.GetType().Name=="WorkbenchError"){}
}
for(int i=1;i<=50;i++){
    Run("Begin",i,"g");Run("User",i==1?"请找甲核对全部记录":"核对记录"+i,null);
    Run("Generated","已列出"+i+"项",null);
}
var wire=Encoding.UTF8.GetByteCount(Prompt());
Check(wire<9000);
Console.WriteLine($"50 turns {wire} bytes");
var request=JsonSerializer.Deserialize("{\"tn\":\"研发组\"}",T("VoiceRequest"));
var rows=Enumerable.Repeat(new {n=new string('z',50)},200).ToArray();
for(int i=51;i<=150;i++){
    time.Now+=18;
    Run("Begin",i,"g");Run("Tool","voice_map_agents",request,new {i=rows});
    Run("User","查第"+i+"页",null);
}
Run("Begin",151,"g");Run("User","改乙，不要发送",null);Run("Draft","手改已空",null);
Run("Action","失败","未确认");
Run("Generated","屏幕以外的尾段",null);
var id=Run("Offer","可见部分");Run("Display",id);Run("Display",id);
var prompt=Prompt(8000);
Check(prompt.Contains("请找甲")&&prompt.Contains("不要发送")&&prompt.Contains("手改已空")&&prompt.Contains("失败"));
Check(!prompt.Contains("zzzz")&&prompt.Split("可见部分").Length==2);
Check(Encoding.UTF8.GetByteCount(prompt)<8600);
Run("Budget",1500000,1450000);Refused("Budget",80000,0);Refused("Budget",2200000,2190000);
Run("Begin",152,"g");Refused("User",string.Concat("密码","是","fakeCredential"),null);
Refused("Generated",string.Concat("-----BEGIN ","PRIVATE KEY-----"),null);
Check(!Prompt().Contains("fakeCredential"));
Run("Retain","不要删除");Check(Prompt().Contains("不要删除"));
Check((string)Run("TakePreview")=="不要删除"&&Run("TakePreview")==null);
Run("Dispose");Check(!Prompt().Contains("请找甲"));
Console.WriteLine("PASS 30min 100 lists, first/final, changed, displayed once, budgets, secret fragments, timeout, forget");
// Check cumulative input at the host boundary, including ordinary read verbs.
var misses=new List<string>();
foreach(var prefix in new[]{"已成功","已经成功","未能","没有","尚未","未能成功","还没有","已顺利"})
foreach(var verb in new[]{"发送","发出","入列","入队","投递","送达"}){
    var claim="消息"+prefix+verb;
    if(Run("ReceiptReply",claim)==null)misses.Add(claim);
}
foreach(var label in new[]{"项目概览已加载","已读取项目概览","已读出标题","已读完手册","已读到结尾","已读入文件","请发送日报"})
    if(Run("ReceiptReply",label)!=null)misses.Add(label);
foreach(var claim in new[]{"已读","已发送","消息已，成\u200b功 发送","投递成功","未发出","message sent"})
    if(Run("ReceiptReply",claim)==null)misses.Add(claim);
if(misses.Count!=0)throw new Exception("Receipt mismatch: "+string.Join(" / ",misses));
Run("Submitted","甲");
Check(((string)Run("ReceiptReply","消息已成功发送")).Contains("结果未知"));
Run("Receipt","甲","test-message-id");
Check(((string)Run("ReceiptReply","消息未能发送")).Contains("已入列"));
Run("Dispose");
Check(((string)Run("ReceiptReply","消息已成功发送")).Contains("没有发送记录"));
Console.WriteLine("PASS delivery predicates, ordinary reads, formatting, trusted status and reset");
class Clock:TimeProvider{public int Now;public override DateTimeOffset GetUtcNow()=>DateTimeOffset.FromUnixTimeSeconds(1800000000+Now);}
''',encoding='utf8')
    subprocess.run(["dotnet","run","--project",str(p/"Probe.csproj"),"-p:UseSharedCompilation=false"],check=True)
