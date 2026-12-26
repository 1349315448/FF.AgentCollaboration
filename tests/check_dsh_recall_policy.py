"""No vendor process. Exercise the shipping policy against a synthetic project and two topics."""
from contextlib import closing
import hashlib, os, sqlite3, subprocess, sys, tempfile
from pathlib import Path
from uuid import uuid4
from check_workbench import host, http


def verify(exe, case):
    project, root = case/"project", case/"state"
    project.mkdir()
    (case/"policy.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup></Project>')
    (case/"Program.cs").write_text("""
using System.Reflection;
var a=Assembly.LoadFrom(args[0]);
Type Find(string name)=>a.GetType("FF.AgentCollaboration."+name,true);
var flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
using var db=(IDisposable)Activator.CreateInstance(Find("Infrastructure.Storage.WorkbenchStore"),flags,null,[args[1],false,null],null);
var win=db.GetType().GetMethod("Window",flags).Invoke(db,[args[2]]);
var recall=Find("Application.DshRecall");
var independent=recall.GetMethod("Independent",BindingFlags.Static|BindingFlags.NonPublic);
string[] follow=["为什么？","怎么处理？","怎么做","如何解决","什么意思","原因是什么？","需要怎么做？",
    "请解释一下","Why?","@助手 请问，具体应该如何解决呢？","请详细分析一下原因","How do I fix it?",
    "下一步怎么做？","请按门店汇总","请把以上代码转成 Python","请把第一个方案实现一下"];
string[] fresh=["查审核","查下审核情况","帮我写一段生日贺词","请解释一下 TCP 拥塞控制",
    "如何解决 Redis 连接超时？","审核失败的原因是什么？","怎么做红烧肉？","Why does DNS fail?"];
var errors=follow.Concat(fresh).Where(s=>(bool)independent.Invoke(null,[s])!=fresh.Contains(s)).ToArray();
if(errors.Length>0) throw new Exception("Wrong task boundary: "+string.Join(" / ",errors));
Console.WriteLine($"PASS preserve {follow.Length}, independent {fresh.Length}");
var hints=recall.GetMethod("Hints",BindingFlags.Static|BindingFlags.NonPublic);
foreach(var key in args.Skip(3)) {
    var result=(string)hints.Invoke(null,[db,win,"查"+key]);
    Console.WriteLine(key+":"+result.Length);
    if((key=="ValidDemo")!=result.Contains("ValidDemo") || (key!="ValidDemo" && result!="") || result.Contains("PRIVATE_BODY"))
        throw new Exception(key);
}
""",encoding="utf8")
    subprocess.run(["dotnet","build","-v:q"],cwd=case,check=True)
    with host(exe,root,project,startup_timeout=60) as url:
        def call(route,data,method="POST",**kw):
            status,result=http(url,"/api/"+route,data,method,**kw)
            assert 200<=status<300,(route,status,result)
            return result
        ids=[uuid4().hex for _ in range(2)]
        grants=[uuid4().hex for _ in ids]
        for i,wid in enumerate(ids):
            topic=call("topics",dict(name="Topic"+str(i),project=str(project)))["id"]
            with closing(sqlite3.connect(root/"workbench.sqlite")) as db:
                db.execute("INSERT INTO windows(id,name,engine,project,session,grant_hash,online,topic_id) VALUES(?,?,'dsh',?,?,?,1,?)",
                    (wid,"Agent"+str(i),str(project),uuid4().hex,hashlib.sha256(grants[i].encode()).hexdigest().upper(),topic))
                db.execute("UPDATE topics SET leader_window_id=? WHERE id=?",(wid,topic))
                db.commit()
        call("knowledge/project",dict(project=str(project),mode="shared"),"PUT")
        def write(name,extra="",other=False):
            result=call("agent/commands/kb_write",dict(scope="agent" if other else "project",path="tasks/notes.md" if other else name+".md",
                title=name+extra,content="PRIVATE_BODY",status="done"),**{"X-FF-Window-Grant":grants[int(other)]})
            return project/".ff-acp-knowledge"/result["path"]
        write("ValidDemo")
        call("agent/commands/kb_write",dict(scope="project",path="archives/PastDemo.md",title="PastDemo",
             content="PRIVATE_BODY",status="done"),**{"X-FF-Window-Grant":grants[0]})
        call("agent/commands/kb_write",dict(scope="project",path="history/ledger.md",title="LedgerDemo",
             content="PRIVATE_BODY",status="done"),**{"X-FF-Window-Grant":grants[0]})
        flagged=write("MarkedDemo")
        flagged.write_text(flagged.read_text(encoding="utf8").replace("---","---\narchived: true",1),encoding="utf8")
        write("OtherDemo",other=True)
        write("PrivateDemo"," 密钥")
        write("RetiredDemo"," 已过期")
        stale=write("StaleDemo")
        stale.write_text(stale.read_text(encoding="utf8").replace("StaleDemo","ChangedDemo"),encoding="utf8")
        subprocess.run(["dotnet",case/"bin/Debug/net10.0/policy.dll",exe,root,ids[0],"PastDemo","LedgerDemo","MarkedDemo","ValidDemo","OtherDemo","PrivateDemo","RetiredDemo","StaleDemo"],check=True)


if __name__=="__main__":
    for key in list(os.environ):
        if key.startswith(("FF_","DSH_","DEEPSEEK_")): del os.environ[key]
    with tempfile.TemporaryDirectory() as td:
        os.environ["LOCALAPPDATA"]=str(Path(td)/"local")
        verify(Path(sys.argv[1]).resolve(),Path(td))
