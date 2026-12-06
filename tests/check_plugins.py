"""Exercise the plugin library with an isolated database and real supervised stdio."""
from contextlib import closing, contextmanager
from hashlib import sha256
from io import BytesIO
import json
import os
from pathlib import Path
from queue import Queue
import sqlite3
import stat
import subprocess
import sys
import tempfile
from threading import Thread
from unittest.mock import patch
from urllib.request import Request, urlopen
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo

from check_file_secrets import agent, build_hook, host, http, multipart, page, projected

PLUGIN="ff-plugin-fixture"
SKILL="ff-fixture-skill"
WORKER=r'''
const fs=require("node:fs");
const path=require("node:path");
const {createHash}=require("node:crypto");
const digest=bytes=>createHash("sha256").update(bytes).digest("hex");
require("node:readline").createInterface({input:process.stdin}).on("line",line=>{
 const request=JSON.parse(line);
 const file=process.env.CERT, data=process.env.DATA_DIR;
 fs.writeFileSync(path.join(data,"session.txt"),"preserve this data");
 const result={tokenHash:digest(process.env.TOKEN),certificateHash:digest(fs.readFileSync(file)),file,
   data,project:process.env.TARGET_REPO,arg:process.argv[2],script:__filename};
 console.log(JSON.stringify({jsonrpc:"2.0",id:request.id,result}));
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


@contextmanager
def tool(entry, expected=True):
    assert not entry["env"]
    with subprocess.Popen([entry["command"],*entry["args"]],stdin=subprocess.PIPE,stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE,text=True,encoding="utf8") as process:
        try:
            process.stdin.write('{"jsonrpc":"2.0","id":"probe","method":"tools/test"}\n')
            process.stdin.flush()
            output=Queue(maxsize=1)
            Thread(target=lambda:output.put(process.stdout.readline()),daemon=True).start()
            line=output.get(timeout=12)
            if expected:
                response=json.loads(line)
                assert response["id"]=="probe" and response["jsonrpc"]=="2.0"
                yield process,response["result"]
            else:
                assert not line
                process.wait(timeout=8)
                yield process,None
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=8)


def verify(exe,case,out):
    project,other,state=[case/name for name in ("project","other","state")]
    project.mkdir()
    other.mkdir()
    with patch.dict(os.environ,NUGET_SCRATCH=str(case/"nuget")):
        hook=build_hook(case)
    profile=case/"cli-user"
    variables=dict(DOTNET_STARTUP_HOOKS=str(hook),FF_TEST_SECRET_PROJECTION=str(case),LOCALAPPDATA=str(case/"local"),
        NUGET_SCRATCH=str(case/"nuget"),XDG_CONFIG_HOME=str(profile/".config"))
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
            assert projected(case,grant,plugins=True)==[]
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
            assert projected(case,grant,plugins=True)==[]
            ask=dict(topic=topic,projectPath=str(project),name="SIGN_CERT",revision=plugin["revision"])
            card=api(f"/api/plugins/{PLUGIN}/request-missing",ask)["confirmationId"]
            assert api(f"/api/plugins/{PLUGIN}/request-missing",ask)["confirmationId"]==card
            api(f"/api/plugins/{PLUGIN}/request-missing",dict(ask,topic=peer),expected=403)
            status(multipart(base,f"/api/topics/{topic}/confirmations/{card}/secret",view,dict(decision="save"),cert,"签名文件.pem"))
            assert catalog()["bindings"][0]["status"]["ready"]
            assert db.execute("SELECT status FROM user_confirmations WHERE id=?",(card,)).fetchone()[0]=="completed"
            assert catalog()["bindings"][0]["binding"]["secrets"]=={}
            print("PASS missing values, project card completion, effective same-name file and text secrets")

            assert projected(case,denied_grant,plugins=True)==[] and projected(case,peer_grant,plugins=True)==[]
            assert projected(case,reader_grant,plugins=True)==[]
            set_binding(plugin,dict(binding,allowedWindows=[reader]),403)
            entry,=projected(case,grant,plugins=True)
            with tool(entry) as (process,result):
                assert result["tokenHash"]==sha256(token.encode()).hexdigest()
                assert result["certificateHash"]==sha256(cert).hexdigest() and result["file"]=="[已隐藏]"
                assert result["arg"]==result["project"]=="fixture/repo" and Path(result["data"])==data
                assert Path(result["script"]).is_relative_to(state/"plugins"/"installed"/PLUGIN)
                assert process.poll() is None
                plugin=set_binding(plugin,dict(binding,allowedWindows=[denied]))["plugin"]
                process.wait(timeout=8)
            with tool(entry,False):
                pass

            api("/api/secrets",dict(name="OTHER_TOKEN",scope="project",projectPath=str(project),value=token+"-rebound"))
            binding["secrets"]={"API_TOKEN":"OTHER_TOKEN"}
            plugin=set_binding(plugin,binding)["plugin"]
            entry,=projected(case,grant,plugins=True)
            with tool(entry) as (process,result):
                assert result["tokenHash"]==sha256((token+"-rebound").encode()).hexdigest()
                plugin=set_binding(plugin,dict(binding,enabled=False))["plugin"]
                process.wait(timeout=8)
            assert not skill.exists() and projected(case,grant,plugins=True)==[]
            print("PASS window isolation, dedicated reader, revocation, stale ticket, rebind and disabled processes")

            global_binding=dict(scope="global",projectPath=None,enabled=True,secrets={},environment={"TARGET_REPO":"global"},allowedWindows=None)
            plugin=set_binding(plugin,global_binding)["plugin"]
            assert not skill.exists() and peer_skill.exists()
            assert projected(case,grant,plugins=True)==[] and projected(case,reader_grant,plugins=True)==[]
            plugin=set_binding(plugin,binding)["plugin"]
            assert skill.exists() and peer_skill.exists()
            entry,=projected(case,grant,plugins=True)
            zip2=make_zip("2.0.0")
            upgrade=stage(zip2)
            assert upgrade["upgrade"]
            with tool(entry) as (process,_):
                plugin=api("/api/plugins/install",dict(previewId=upgrade["previewId"]))["plugin"]
                process.wait(timeout=8)
            assert plugin["manifest"]["version"]=="2.0.0" and "2.0.0" in skill.read_text(encoding="utf8")
            assert (data/"session.txt").read_text()=="preserve this data"
            with urlopen(Request(base+f"/api/plugins/{PLUGIN}/export",headers=view),timeout=10) as response:
                assert response.read()==zip2
            entry,=projected(case,grant,plugins=True)
            with tool(entry) as (process,_):
                api(f"/api/plugins/{PLUGIN}?revision={plugin['revision']}",method="DELETE")
                process.wait(timeout=8)
            assert not skill.exists() and not peer_skill.exists() and not (state/"plugins"/"installed"/PLUGIN).exists()
            assert (data/"session.txt").exists()
            plugin=api("/api/plugins/install",dict(previewId=stage(zip1)["previewId"]))["plugin"]
            api(f"/api/plugins/{PLUGIN}?revision={plugin['revision']}&deleteData=true",method="DELETE")
            assert not data.exists()
            print("PASS global default with explicit project disable, data-preserving upgrade, exact export and both uninstall modes")

            def no_secrets(manifest):
                manifest["requiredSecrets"]=[]
                manifest["mcps"][0]["env"].pop("TOKEN")
                manifest["mcps"][0]["env"].pop("CERT")

            public_zip=make_zip(manifest_edit=no_secrets,worker=r'''
require("node:readline").createInterface({input:process.stdin}).on("line",line=>{
 const {id}=JSON.parse(line);
 console.log(JSON.stringify({jsonrpc:"2.0",id,result:"public tool"}));
});
''')
            permission(first,False)
            public_binding=dict(binding,secrets={})
            preview=stage(public_zip)
            plugin=api("/api/plugins/install",dict(previewId=preview["previewId"],binding=public_binding))["plugin"]
            entry,=projected(case,grant,plugins=True)
            with tool(entry) as (process,result):
                assert result=="public tool"
                permission(first)
                api("/api/secrets",dict(name="UNRELATED_FIXTURE",scope="global",value="unrelated"))
                permission(first,False)
                process.stdin.write('{"jsonrpc":"2.0","id":"after-change","method":"tools/test"}\n')
                process.stdin.flush()
                assert json.loads(process.stdout.readline())["id"]=="after-change"

            plugin=set_binding(plugin,global_binding)["plugin"]
            # A library created by the previous candidate has no binding-level generation.
            stored=db.execute("SELECT bindings FROM managed_plugins WHERE id=?",(PLUGIN,)).fetchone()[0]
            legacy_bindings=json.loads(stored)
            for item in legacy_bindings: item.pop("McpRevision")
            db.execute("UPDATE managed_plugins SET bindings=? WHERE id=?",(json.dumps(legacy_bindings),PLUGIN))
            db.commit()

            def reload_revision(window):
                return db.execute("SELECT revision FROM mcp_restart WHERE window_id=?",(window,)).fetchone()[0]

            project_entry,=projected(case,grant,plugins=True)
            project_spare,=projected(case,grant,plugins=True)
            inherited_entry,=projected(case,peer_grant,plugins=True)
            inherited_spare,=projected(case,peer_grant,plugins=True)
            project_revision,peer_revision=reload_revision(first),reload_revision(peer_window)
            with tool(project_entry) as (project_process,_),tool(inherited_entry) as (inherited_process,_):
                plugin=set_binding(plugin,dict(global_binding,environment={"TARGET_REPO":"changed-global"}))["plugin"]
                inherited_process.wait(timeout=8)
                assert reload_revision(first)==project_revision
                assert reload_revision(peer_window)==peer_revision+1
                project_process.stdin.write('{"jsonrpc":"2.0","id":"still-active","method":"tools/test"}\n')
                project_process.stdin.flush()
                assert json.loads(project_process.stdout.readline())["id"]=="still-active"
                with tool(project_spare) as (_,result):
                    assert result=="public tool"
                with tool(inherited_spare,False):
                    pass
                api(f"/api/plugins/{PLUGIN}?revision={plugin['revision']}&deleteData=true",method="DELETE")
                project_process.wait(timeout=8)
            print("PASS global edit preserves explicit legacy project process, tickets and reload counter; inherited tools are revoked")

        subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,archive_path,out],check=True,timeout=100)


if __name__=="__main__":
    output=Path(sys.argv[2]).resolve()
    output.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output,prefix="case-") as directory:
        verify(Path(sys.argv[1]).resolve(),Path(directory),output)
