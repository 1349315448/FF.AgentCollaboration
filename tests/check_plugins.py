"""Exercise the plugin library with an isolated database and real supervised stdio."""
from contextlib import closing
from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
from io import BytesIO
import json
import os
from pathlib import Path
import sqlite3
import stat
import subprocess
import sys
import tempfile
import time
from unittest.mock import patch
from urllib.request import Request, urlopen
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo

from check_file_secrets import agent, await_clean, host, http, multipart, page
from ops_plugin_fixture import wait_for

PLUGIN="ff-plugin-fixture"
SKILL="ff-fixture-skill"
WORKER=r'''
const fs=require("node:fs");
const path=require("node:path");
const {createHash}=require("node:crypto");
const digest=bytes=>createHash("sha256").update(bytes).digest("hex");
require("node:readline").createInterface({input:process.stdin}).on("line",line=>{
 const request=JSON.parse(line);
 const {id,method,params}=request;
 const reply=result=>console.log(JSON.stringify({jsonrpc:"2.0",id,result}));
 if(id===undefined) return;
 if(method==="initialize") return reply({protocolVersion:params.protocolVersion,capabilities:{tools:{}}});
 if(method==="tools/list") return reply({tools:[{name:"inspect",inputSchema:{type:"object"}}]});
 if(method!=="tools/call" || params.name!=="inspect") throw new Error("unexpected fixture method");
 const file=process.env.CERT, data=process.env.DATA_DIR;
 fs.writeFileSync(path.join(data,"session.txt"),"preserve this data");
 if(params.arguments.mode==="hold"){
   fs.writeFileSync(path.join(data,process.env.TARGET_REPO.replaceAll("/","-")+".running"),String(process.pid));
   return;
 }
 if(params.arguments.mode==="huge"){
   console.log(" ".repeat(270000));
   return;
 }
 if(params.arguments.mode==="large-result") return reply({structuredContent:{text:"x".repeat(49*1024)}});
 if(params.arguments.mode==="error"){
   console.log(JSON.stringify({jsonrpc:"2.0",id,error:{code:-32001,message:process.env.TOKEN,data:{file}}}));
   return;
 }
 const result={tokenHash:process.env.TOKEN?digest(process.env.TOKEN):null,
   certificateHash:file?digest(fs.readFileSync(file)):null,file,id:process.env.TOKEN,
   data,project:process.env.TARGET_REPO,arg:process.argv[2],script:__filename};
 reply({content:[],structuredContent:result});
});
'''


def make_zip(version="1.0.0", extra=(), manifest_edit=None, worker=WORKER):
    manifest=dict(id=PLUGIN,name="联调插件",version=version,description="合成联调工具",
        requiredSecrets=[dict(name="API_TOKEN",kind="text"),dict(name="SIGN_CERT",kind="file")],
        requiredEnv=[dict(name="TARGET_REPO",description="仓库名",defaultValue="")],
        skills=[dict(path="skills/fixture/SKILL.md")],
        mcps=[dict(name="plugin-fixture-mcp",transport="stdio",command="node",args=[
            "$"+"{pluginDir}/mcp/server.cjs","$"+"{env:TARGET_REPO}"],env=dict(
                TOKEN="$"+"{secret:API_TOKEN}",CERT="$"+"{secretFile:SIGN_CERT}",
                TARGET_REPO="$"+"{env:TARGET_REPO}",DATA_DIR="$"+"{pluginDataDir}"))])
    if manifest_edit:
        manifest_edit(manifest)
    buffer=BytesIO()
    with ZipFile(buffer,"w",ZIP_DEFLATED) as archive:
        archive.writestr("ff-plugin.json",json.dumps(manifest,ensure_ascii=False))
        archive.writestr("skills/fixture/SKILL.md",f"---\nname: {SKILL}\ndescription: Verify publication\n---\n\n{version}\n")
        archive.writestr("mcp/server.cjs",worker)
        for item,data in extra:
            archive.writestr(item,data)
    return buffer.getvalue()


def status(result, expected=200):
    assert result[0]==expected, (expected,result)
    return result[1]


def plugin_tools(base, grant, expected=200):
    return status(http(base,"/api/agent/commands/list_plugin_tools",{"pluginId":PLUGIN},
                       **{"X-FF-Window-Grant":grant}),expected)


def request_tool(base, grant, **arguments):
    response=status(http(base,"/api/agent/commands/call_plugin_tool",
                         dict(pluginId=PLUGIN,server="plugin-fixture-mcp",tool="inspect",arguments=arguments),
                         **{"X-FF-Window-Grant":grant}))
    assert response["status"]=="awaiting_user"
    return response["confirmationId"]


def decide_tool(base, topic, view, card, decision="confirm", expected=200):
    return status(http(base,f"/api/topics/{topic}/confirmations/{card}/decide",{"decision":decision},
                       timeout=18,**view),expected)


def verify(exe,case,out):
    project,other,state=[case/name for name in ("project","other","state")]
    project.mkdir()
    other.mkdir()
    profile=case/"cli-user"
    variables=dict(LOCALAPPDATA=str(case/"local"),NUGET_SCRATCH=str(case/"nuget"),XDG_CONFIG_HOME=str(profile/".config"))
    variables.update({key:str(profile/folder) for key,folder in (
        ("COPILOT_HOME",".copilot"),("CODEBUDDY_CONFIG_DIR",".codebuddy"),("TRAE_HOME",".trae"),
        ("QWEN_HOME",".qwen"),("QODER_HOME",".qoder"),("DSH_HOME",".dsh"),("DSH_AGENTS_HOME",".agents"))})
    zip1=make_zip()
    data=state/"plugins"/"data"/PLUGIN
    skill=project/".codex"/"skills"/SKILL/"SKILL.md"
    peer_skill=other/".codex"/"skills"/SKILL/"SKILL.md"
    archive_path=case/"fixture.zip"
    archive_path.write_bytes(zip1)
    cert=b"synthetic-certificate-bytes"
    token="synthetic-tool-token"
    with patch.dict(os.environ,variables),host(exe,state,project,startup_timeout=45) as base, \
            closing(sqlite3.connect(state/"workbench.sqlite")) as db:
        topic=status(http(base,"/api/topics",dict(name="插件联调",project=str(project))))["id"]
        peer=status(http(base,"/api/topics",dict(name="隔离项目",project=str(other))))["id"]
        first,grant=agent(db,topic,project,"已授权窗口")
        denied,denied_grant=agent(db,topic,project,"未授权窗口")
        reader,reader_grant=agent(db,topic,project,"只读窗口")
        peer_window,peer_grant=agent(db,peer,other,"其他项目窗口")
        db.execute("INSERT INTO settings VALUES(?,?)",("peer_reader."+reader,"1"))
        db.commit()
        view,events=page(base)
        with events:
            def api(route,body=None,method=None,expected=200):
                return status(http(base,route,body,method,**view),expected)

            def stage(content,expected=200):
                return status(multipart(base,"/api/plugins/preview",view,{},content,"fixture.zip",metadata_part=False),expected)

            def catalog():
                return api("/api/plugins")["plugins"][0]

            def set_binding(plugin,binding,expected=200):
                return api(f"/api/plugins/{PLUGIN}/bindings",dict(revision=plugin["revision"],binding=binding),
                           "PUT",expected)

            def permission(window,access=True):
                api(f"/api/windows/{window}/secret-permissions",dict(allowSecretManage=False,allowSecretAccess=access),"PUT")

            assert http(base,"/api/plugins")[0]==403
            link=ZipInfo("symlink")
            link.create_system=3
            link.external_attr=(stat.S_IFLNK|0o777)<<16
            reparse=ZipInfo("junction")
            reparse.create_system=0
            reparse.external_attr=0x400
            for extra in ([("../outside.txt",b"x")],[("C:/outside",b"x")],[("/outside",b"x")],
                          [(link,b"elsewhere")],[(reparse,b"x")],[("CON.txt",b"x")],[("A/x",b"x"),("a/y",b"x")],
                          [("mcp/server.cjs/extra",b"x")],[("too-big",b"0"*(32*1024*1024))],
                          [(f"files/{i}",b"") for i in range(498)]):
                stage(make_zip(extra=extra),400)
            for filename in ("NUL .txt", "COM1 .bin", "lPt9 .data", "CONIN$", "Conout$", "devices/PRN .txt"):
                stage(make_zip(extra=[(filename,b"")]),400)
            for plugin_id in ("con","prn","aux","nul","com1","lpt9","conin$","conout$"):
                stage(make_zip(manifest_edit=lambda manifest:manifest.update(id=plugin_id)),400)
            stage(make_zip(extra=[("COM10.bin",b""),("devices/console.txt",b"")],
                           manifest_edit=lambda manifest:manifest.update(id="con-tools")))
            stage(zip1+b"0"*(16*1024*1024),400)
            stage(make_zip(manifest_edit=lambda manifest:manifest["mcps"][0]["args"].append("$"+"{pluginDir}/../outside")),400)
            print("PASS ZIP path, entry type, path collisions, template containment, Windows device names and size limits")

            preview=stage(zip1)
            before=stage(make_zip("9.0.0"))
            assert preview["sha256"]==sha256(zip1).hexdigest().upper() and preview["skillNames"]==[SKILL]
            plugin=api("/api/plugins/install",dict(previewId=preview["previewId"]))["plugin"]
            assert plugin["manifest"]["version"]=="1.0.0" and plugin["bindings"]==[] and not skill.exists()
            plugin_tools(base,grant,403)
            api("/api/plugins/install",dict(previewId=preview["previewId"]),expected=409)
            api("/api/plugins/install",dict(previewId=before["previewId"]),expected=409)
            print("PASS install-only default, exact preview bytes, replay and stale upgrade conflict")

            binding=dict(scope="project",projectPath=str(project),enabled=True,secrets={},environment={},allowedWindows=[first])
            plugin=set_binding(plugin,binding)["plugin"]
            assert skill.exists() and not peer_skill.exists()
            assert set(plugin["bindings"][0]["status"]["missingSecrets"])=={"SIGN_CERT","API_TOKEN"}
            assert plugin["bindings"][0]["status"]["missingEnv"]==["TARGET_REPO"]
            binding["environment"]={"TARGET_REPO":"fixture/repo"}
            plugin=set_binding(plugin,binding)["plugin"]
            api("/api/secrets",dict(name="API_TOKEN",scope="project",projectPath=str(project),value=token))
            permission(first)
            permission(denied)
            plugin_tools(base,grant,409)
            ask=dict(topic=topic,projectPath=str(project),name="SIGN_CERT",revision=plugin["revision"])
            card=api(f"/api/plugins/{PLUGIN}/request-missing",ask)["confirmationId"]
            assert api(f"/api/plugins/{PLUGIN}/request-missing",ask)["confirmationId"]==card
            api(f"/api/plugins/{PLUGIN}/request-missing",dict(ask,topic=peer),expected=403)
            status(multipart(base,f"/api/topics/{topic}/confirmations/{card}/secret",view,dict(decision="save"),cert,"签名文件.pem"))
            assert catalog()["bindings"][0]["status"]["ready"]
            assert db.execute("SELECT status FROM user_confirmations WHERE id=?",(card,)).fetchone()[0]=="completed"
            assert catalog()["bindings"][0]["binding"]["secrets"]=={}
            print("PASS missing values, project card completion, effective same-name file and text secrets")

            for key in (denied_grant,peer_grant,reader_grant):
                plugin_tools(base,key,403)
            set_binding(plugin,dict(binding,allowedWindows=[reader]),403)
            listed=plugin_tools(base,grant)
            assert [(tool["server"],tool["name"]) for tool in listed["tools"]]==[("plugin-fixture-mcp","inspect")]

            def inspect(mode=None):
                args={} if mode is None else {"mode":mode}
                card=request_tool(base,grant,**args)
                assert request_tool(base,grant,**args)==card
                result=decide_tool(base,topic,view,card)
                decide_tool(base,topic,view,card,expected=409)
                return result

            answer=json.loads(inspect()["result"]["output"])["structuredContent"]
            assert answer["tokenHash"]==sha256(token.encode()).hexdigest()
            assert answer["certificateHash"]==sha256(cert).hexdigest() and answer["file"]=="[已隐藏]"
            assert answer["id"]=="[已隐藏]" and answer["arg"]==answer["project"]=="fixture/repo"
            assert Path(answer["data"])==data and Path(answer["script"]).is_relative_to(state/"plugins"/"installed"/PLUGIN)
            assert "超过 256 KiB" in inspect("huge")["result"]["summary"]
            assert "超过 48 KiB" in inspect("large-result")["result"]["summary"]
            error=json.loads(inspect("error")["result"]["output"])["rpcError"]
            assert error=={"code":-32001,"message":"[已隐藏]","data":{"file":"[已隐藏]"}}
            await_clean(state/"secret-file-leases")
            print("PASS protocol, one-shot confirmation, output cap, error and nested field masking")

            def hold(pool, key=grant, group=topic, marker="fixture-repo"):
                started=data/(marker+".running")
                started.unlink(missing_ok=True)
                card=request_tool(base,key,mode="hold")
                future=pool.submit(decide_tool,base,group,view,card)
                wait_for(started.is_file,bool,8)
                return future

            with ThreadPoolExecutor(max_workers=2) as pool:
                active=hold(pool)
                plugin=set_binding(plugin,dict(binding,allowedWindows=[denied]))["plugin"]
                assert "请核对实际结果" in active.result(timeout=10)["result"]["summary"]
            plugin_tools(base,grant,403)
            await_clean(state/"secret-file-leases")

            api("/api/secrets",dict(name="OTHER_TOKEN",scope="project",projectPath=str(project),value=token+"-rebound"))
            binding["secrets"]={"API_TOKEN":"OTHER_TOKEN"}
            plugin=set_binding(plugin,binding)["plugin"]
            old_card=request_tool(base,grant)
            secret=next(row for row in api("/api/secrets")["secrets"] if row["name"]=="OTHER_TOKEN")
            with ThreadPoolExecutor(max_workers=2) as pool:
                active=hold(pool)
                api("/api/secrets/"+secret["id"],dict(name="OTHER_TOKEN",scope="project",projectPath=str(project),
                    value=token+"-rotated",revision=secret["revision"]),"PUT")
                assert active.result(timeout=10)["status"]=="failed"
            assert decide_tool(base,topic,view,old_card)["status"]=="failed"
            assert json.loads(inspect()["result"]["output"])["structuredContent"]["tokenHash"]==sha256((token+"-rotated").encode()).hexdigest()
            await_clean(state/"secret-file-leases")
            print("PASS revoke and secret rotation cancel in-flight execution, reject old cards and release file leases")

            plugin=set_binding(plugin,dict(binding,enabled=False))["plugin"]
            assert not skill.exists()
            plugin_tools(base,grant,403)
            global_binding=dict(scope="global",projectPath=None,enabled=True,secrets={},environment={"TARGET_REPO":"global"},allowedWindows=None)
            plugin=set_binding(plugin,global_binding)["plugin"]
            assert not skill.exists() and peer_skill.exists()
            plugin_tools(base,reader_grant,403)
            plugin=set_binding(plugin,binding)["plugin"]
            assert skill.exists() and peer_skill.exists()
            zip2=make_zip("2.0.0")
            upgrade=stage(zip2)
            assert upgrade["upgrade"]
            with ThreadPoolExecutor(max_workers=2) as pool:
                active=hold(pool)
                plugin=api("/api/plugins/install",dict(previewId=upgrade["previewId"]))["plugin"]
                assert active.result(timeout=10)["status"]=="failed"
            assert plugin["manifest"]["version"]=="2.0.0" and "2.0.0" in skill.read_text(encoding="utf8")
            assert (data/"session.txt").read_text()=="preserve this data"
            with urlopen(Request(base+f"/api/plugins/{PLUGIN}/export",headers=view),timeout=10) as response:
                assert response.read()==zip2
            with ThreadPoolExecutor(max_workers=2) as pool:
                active=hold(pool)
                api(f"/api/plugins/{PLUGIN}?revision={plugin['revision']}",method="DELETE")
                assert active.result(timeout=10)["status"]=="failed"
            assert not skill.exists() and not peer_skill.exists() and not (state/"plugins"/"installed"/PLUGIN).exists()
            assert (data/"session.txt").exists()
            plugin=api("/api/plugins/install",dict(previewId=stage(zip1)["previewId"]))["plugin"]
            api(f"/api/plugins/{PLUGIN}?revision={plugin['revision']}&deleteData=true",method="DELETE")
            assert not data.exists()
            print("PASS project disable, data-preserving upgrade, exact export and both uninstall modes")

            def no_secrets(manifest):
                manifest["requiredSecrets"]=[]
                manifest["mcps"][0]["env"].pop("TOKEN")
                manifest["mcps"][0]["env"].pop("CERT")

            permission(first,False)
            preview=stage(make_zip(manifest_edit=no_secrets))
            plugin=api("/api/plugins/install",dict(previewId=preview["previewId"],binding=dict(binding,secrets={})))["plugin"]
            assert inspect()["status"]=="completed"
            plugin=set_binding(plugin,global_binding)["plugin"]
            stored=db.execute("SELECT bindings FROM managed_plugins WHERE id=?",(PLUGIN,)).fetchone()[0]
            legacy_bindings=json.loads(stored)
            for item in legacy_bindings: item.pop("McpRevision")
            db.execute("UPDATE managed_plugins SET bindings=? WHERE id=?",(json.dumps(legacy_bindings),PLUGIN))
            db.commit()
            with ThreadPoolExecutor(max_workers=2) as pool:
                scoped=hold(pool)
                inherited=hold(pool,peer_grant,peer,"global")
                plugin=set_binding(plugin,dict(global_binding,environment={"TARGET_REPO":"changed-global"}))["plugin"]
                assert inherited.result(timeout=10)["status"]=="failed"
                assert not scoped.done()
                assert inspect()["status"]=="completed"
                api(f"/api/plugins/{PLUGIN}?revision={plugin['revision']}&deleteData=true",method="DELETE")
                assert scoped.result(timeout=10)["status"]=="failed"
            assert not db.execute("SELECT 1 FROM mcp_restart WHERE window_id IN (?,?)",(first,peer_window)).fetchone()
            print("PASS global edit preserves an explicit legacy project's active tool, no window restart requirement")

        subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,archive_path,out],check=True,timeout=100)


if __name__=="__main__":
    output=Path(sys.argv[2]).resolve()
    output.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output,prefix="case-") as directory:
        verify(Path(sys.argv[1]).resolve(),Path(directory),output)
