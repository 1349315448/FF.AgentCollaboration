"""File secret migration, encryption, stdio leases and workbench browser paths in temporary data."""
from contextlib import closing
import argparse
from glob import escape
import hashlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import tempfile
import time
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from check_group_chat import agent, host, http, mcp


def build_hook(case):
    folder=case/"hook"
    folder.mkdir()
    (folder/"SecretProjectionHook.cs").write_bytes(Path(__file__).with_name("SecretProjectionHook.cs").read_bytes())
    (folder/"hook.csproj").write_text('''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
        <TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
        </PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/></ItemGroup></Project>''',encoding="utf8")
    config=folder/"NuGet.config"
    config.write_text("<configuration><packageSources><clear/></packageSources></configuration>",encoding="utf8")
    subprocess.run(["dotnet","build",folder/"hook.csproj","--configfile",config,"--disable-build-servers",
                    "-p:NuGetAudit=false","-v:q"],check=True,timeout=75)
    return folder/"bin/Debug/net10.0/hook.dll"


def page(base):
    status,view=http(base,"/api/page",{},**{"X-FF-Page":"open"})
    assert status==200
    return {"X-FF-View":view},urlopen(base+"/api/events?page="+view,timeout=7)


def multipart(base,route,view,metadata,data,name="fixture.pem",method="POST",metadata_part=True):
    boundary=uuid4().hex
    start=f'--{boundary}\r\nContent-Disposition: form-data; name="metadata"\r\n\r\n'.encode()
    file=f'\r\n--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="{name}"\r\nContent-Type: application/octet-stream\r\n\r\n'.encode()
    prefix=start+json.dumps(metadata).encode()+file if metadata_part else file[2:]
    body=prefix+data+f"\r\n--{boundary}--\r\n".encode()
    req=Request(base+route,body,dict(view,**{"Content-Type":"multipart/form-data; boundary="+boundary}),method=method)
    try:
        with urlopen(req,timeout=14) as response:
            return response.status,json.load(response)
    except HTTPError as error:
        return error.code,json.load(error)


def projected(case,grant,plugins=False):
    request=case/"projection-request.json"
    output=case/"projection-result.json"
    pending=case/"projection.tmp"
    pending.write_text(json.dumps({"grant":grant,"plugins":plugins}),encoding="utf8")
    pending.rename(request)
    for _ in range(100):
        if output.exists():
            result=json.loads(output.read_text(encoding="utf8"))
            output.unlink()
            assert isinstance(result,list),result
            return result
        time.sleep(.05)
    raise AssertionError("MCP projection timed out")


def start(server,expected):
    args=[server["command"],*server["args"]]
    assert not server.get("env") and "secret-file-leases" not in repr(server)
    launch=subprocess.Popen(args,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding="utf8")
    try:
        launch.stdin.write('{"jsonrpc":"2.0","id":1,"method":"check"}\n')
        launch.stdin.flush()
        result=launch.stdout.readline()
        if expected is None:
            assert not result
            launch.wait(timeout=8)
        else:
            response=json.loads(result)
            assert response["jsonrpc"]=="2.0" and response["id"]==1
            answer=response["result"]
            assert answer["hash"]==hashlib.sha256(expected).hexdigest()
            assert answer["file"]=="[已隐藏]" and json.loads(answer["pathInJson"])["file"]=="[已隐藏]"
            assert answer["slash"]==answer["url"]==answer["encodedUrl"]=="[已隐藏]"
            assert answer["ids"]==["[已隐藏]", "[已隐藏]", "[已隐藏]"]
            assert json.loads(json.loads(answer["nested"]))=={"url":"[已隐藏]","keep":"+ %2B"}
            assert answer["keys"]=={"[已隐藏]":"ok"}
            assert not answer["grant"]
        return launch
    except BaseException:
        launch.kill()
        launch.wait(timeout=8)
        raise


def await_clean(directory):
    for _ in range(80):
        if not directory.exists() or not any(directory.iterdir()):
            return
        time.sleep(.05)
    raise AssertionError("secret file lease was retained")


def check_acl(lease,file):
    if os.name=="nt":
        env=dict(os.environ,TEST_LEASE_PATH=str(lease),TEST_LEASE_FILE=str(file))
        subprocess.run([shutil.which("pwsh") or "powershell","-NoProfile","-Command",'''
        $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        foreach ($path in @((Split-Path $env:TEST_LEASE_PATH),$env:TEST_LEASE_PATH,(Split-Path $env:TEST_LEASE_FILE),$env:TEST_LEASE_FILE)) {
            $acl=Get-Acl -LiteralPath $path
            $rules=$acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])
            if (!$acl.AreAccessRulesProtected -or $rules.Count -ne 1 -or $rules[0].IdentityReference.Value -ne $sid -or $rules[0].IsInherited) {
                throw 'Lease ACL is not restricted to the current user'
            }
        }'''],env=env,check=True,timeout=15)
    else:
        assert lease.stat().st_mode & 0o777==0o700
        assert file.parent.stat().st_mode & 0o777==0o700
        assert file.stat().st_mode & 0o777==0o600


def verify(exe,out,legacy=None):
    out.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out,prefix="case-") as temporary, \
            patch.dict(os.environ,LOCALAPPDATA=str(Path(temporary)/"local"),NUGET_SCRATCH=str(Path(temporary)/"nuget")):
        case=Path(temporary)
        project,other,state=case/"project",case/"other",case/"state"
        project.mkdir()
        other.mkdir()
        hook=build_hook(case)
        worker=case/"tool.cjs"
        filename="证件 📎 [工作] + (1).pfx"
        worker.write_text(r'''const fs=require("fs");
const path=require("node:path");
const {pathToFileURL}=require("node:url");
const {createHash}=require("crypto");
require("readline").createInterface({input:process.stdin}).on("line", line=>{
 const message=JSON.parse(line);
 if(message.method==="exit") process.exit(0);
 const file=process.env.VAULT_FILE;
 const hash=createHash("sha256").update(fs.readFileSync(file)).digest("hex");
 const url=pathToFileURL(file).href;
 const fileDir=path.dirname(file);
 const leaseId=path.basename(path.dirname(fileDir)).toUpperCase();
 const fileId=Array.from(path.basename(fileDir), (ch,index)=>index%2===0?ch.toUpperCase():ch).join("");
 const encodedId=Array.from(fileId,ch=>"%"+ch.charCodeAt(0).toString(16)).join("");
 console.log(JSON.stringify({jsonrpc:"2.0",id:message.id,result:{hash,file,pathInJson:JSON.stringify({file}),
   slash:file.replaceAll("\\","/"),url,encodedUrl:encodeURIComponent(url), ids:[leaseId,fileId,encodedId],
   nested:JSON.stringify(JSON.stringify({url:url.replace(/%[\da-f]{2}/gi,escape=>escape.toLowerCase()),keep:"+ %2B"})),
   keys:{[encodedId]:"ok"},
   grant:!!process.env.FF_P0_WINDOW_GRANT}}));
});
''',encoding="utf8")
        old_cipher=None
        if legacy:
            with host(legacy,state,project,startup_timeout=40) as base:
                view,stream=page(base)
                with stream,closing(sqlite3.connect(state/"workbench.sqlite")) as db:
                    assert "file_name" not in [row[1] for row in db.execute("PRAGMA table_info(managed_secrets)")]
                    code,_=http(base,"/api/secrets",dict(name="LEGACY",scope="global",value="migration-test-value"),**view)
                    assert code==200
                    old_cipher=db.execute("SELECT ciphertext FROM managed_secrets WHERE name='LEGACY'").fetchone()[0]
        else:
            state.mkdir()
        leases=state/"secret-file-leases"
        orphan=leases/uuid4().hex
        orphan.mkdir(parents=True)
        (orphan/"fixture.pfx").write_bytes(b"stale-fixture")
        example=lambda: uuid4().hex.encode()+b"\x00\xff\x10\x04"
        shared,scoped=example(),example()
        tools=[]
        with patch.dict(os.environ,DOTNET_STARTUP_HOOKS=str(hook),FF_TEST_SECRET_PROJECTION=str(case)), \
                host(exe,state,project,startup_timeout=40) as base,closing(sqlite3.connect(state/"workbench.sqlite")) as db:
            first_topic=http(base,"/api/topics",dict(name="文件密钥验证",project=str(project)))[1]["id"]
            view,stream=page(base)
            try:
                with stream:
                    await_clean(leases)
                    file_meta=dict(name="CERT",scope="global",kind="file")
                    if old_cipher:
                        assert db.execute("SELECT ciphertext,kind,file_name,content_type,byte_size FROM managed_secrets WHERE name='LEGACY'").fetchone()==(old_cipher,"text",None,None,None)
                    assert multipart(base,"/api/secrets",view,file_meta,b"")[0]==400
                    assert multipart(base,"/api/secrets",view,file_meta,bytes(2097153))[0]==400
                    boundary_code,boundary_file=multipart(base,"/api/secrets",view,dict(file_meta,name="LIMIT"),bytes(2097152))
                    assert boundary_code==200 and boundary_file["byteSize"]==2097152
                    assert http(base,f"/api/secrets/{boundary_file['id']}?revision={boundary_file['revision']}",method="DELETE",**view)[0]==204
                    assert multipart(base,"/api/secrets",view,file_meta,b"x",name="../invalid.key")[0]==400
                    assert multipart(base,"/api/secrets",view,file_meta,b"x",name="CON.pem")[0]==400
                    assert multipart(base,"/api/secrets",view,file_meta,b"x",name="证"*90+".pem")[0]==400
                    assert multipart(base,"/api/secrets",{},file_meta,b"x")[0]==403
                    assert multipart(base,"/api/secrets",view,dict(file_meta,kind="text"),shared)[0]==400
                    global_status,global_file=multipart(base,"/api/secrets",view,file_meta,shared)
                    assert global_status==200,global_file
                    local_status,local_file=multipart(base,"/api/secrets",view,
                        dict(file_meta,scope="project",projectPath=str(project)),scoped,name=filename)
                    assert local_status==200,local_file
                    assert local_file["kind"]=="file" and local_file["fileName"]==filename and local_file["byteSize"]==len(scoped)
                    assert local_file["contentType"]=="application/octet-stream"
                    route="/api/secrets/"+local_file["id"]
                    cipher=lambda: db.execute("SELECT ciphertext FROM managed_secrets WHERE id=?",(local_file["id"],)).fetchone()[0]
                    original=cipher()
                    code,edited=http(base,route,dict(description="仅改用途",revision=local_file["revision"],kind="file"),"PUT",**view)
                    assert code==200 and cipher()==original
                    assert http(base,route,dict(revision=edited["revision"],kind="file",value="reject-text"),"PUT",**view)[0]==400
                    assert multipart(base,route,view,dict(kind="text",revision=edited["revision"]),shared,method="PUT")[0]==400

                    other_topic=http(base,"/api/topics",dict(name="第二项目",project=str(other)))[1]["id"]
                    first,grant=agent(db,first_topic,project,"本地文件测试")
                    second,second_grant=agent(db,other_topic,other,"全局文件测试")
                    reader,reader_grant=agent(db,first_topic,project,"专用阅览")
                    db.execute("INSERT INTO settings(key,value) VALUES(?,'1')",("peer_reader."+reader,))
                    db.commit()
                    def permit(window,access):
                        return http(base,f"/api/windows/{window}/secret-permissions",dict(allowSecretManage=True,allowSecretAccess=access),"PUT",**view)[0]
                    assert permit(first,True)==permit(second,True)==200 and permit(reader,True)==403
                    op=lambda grant,action,body: http(base,"/api/agent/commands/"+action,body,**{"X-FF-Window-Grant":grant})
                    assert op(reader_grant,"list_secrets",{})[0]==403
                    assert any(row["kind"]=="file" and row["fileName"]==filename for row in op(grant,"list_secrets",{})[1])
                    node=shutil.which("node")
                    assert http(base,"/api/secrets",dict(name="TEXT_ONLY",scope="global",value="text-kind-fixture"),**view)[0]==200
                    for name,reference in (("file-tool","${secretFile:CERT}"),("wrong-tool","${secret:CERT}"),
                                           ("wrong-file-tool","${secretFile:TEXT_ONLY}")):
                        code,reply=http(base,"/api/managed-mcps",dict(name=name,transport="stdio",command=node,
                            args=[str(worker)],env={"VAULT_FILE":reference}),**view)
                        assert code==200,reply
                    entries={item["name"]:item for item in projected(case,grant)}
                    tools.append(start(entries["wrong-tool"],None))
                    tools.append(start(entries["wrong-file-tool"],None))
                    tools.append(start(entries["file-tool"],scoped))
                    path=next(leases.glob(f"*/*/{escape(filename)}"))
                    check_acl(path.parent.parent,path)
                    assert path.read_bytes()==scoped
                    assert permit(first,False)==200
                    tools[-1].wait(timeout=8)
                    await_clean(leases)
                    tools.append(start(entries["file-tool"],None))
                    actual={item["name"]:item for item in projected(case,second_grant)}["file-tool"]
                    tools.append(start(actual,shared))
                    tools[-1].stdin.write('{"jsonrpc":"2.0","id":2,"method":"exit"}\n')
                    tools[-1].stdin.flush()
                    tools[-1].wait(timeout=8)
                    await_clean(leases)
                    assert permit(first,True)==200
                    current={item["name"]:item for item in projected(case,grant)}["file-tool"]
                    tools.append(start(current,scoped))
                    code,rotated=multipart(base,route,view,dict(kind="file",revision=edited["revision"]),shared,method="PUT")
                    assert code==200 and cipher()!=original
                    tools[-1].wait(timeout=8)
                    await_clean(leases)
                    tools.append(start(current,None))
                    replacement={item["name"]:item for item in projected(case,grant)}["file-tool"]
                    tools.append(start(replacement,shared))
                    assert http(base,route+"?revision="+rotated["revision"],method="DELETE",**view)[0]==204
                    tools[-1].wait(timeout=8)
                    await_clean(leases)
                    assert http(base,f"/api/topics/{other_topic}/finish",{})[0] in (200,204)
                    issue=mcp(exe,state,grant,"request_user_confirmation",kind="secret_create",secretKind="file",
                        secretName="LOCAL_FILE",title="创建文件密钥",summary="使用测试凭据")
                    assert not issue.get("isError"),issue
                    card=json.loads(issue["content"][0]["text"])
                    assert http(base,f"/api/topics/{first_topic}/confirmations/{card['id']}/secret",dict(decision="save",value="reject"),**view)[0]==400
                print("PASS legacy schema, strict limits and type, immutable metadata, priority, ACL, no stale ticket, startup and process cleanup")
                subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,out],check=True,timeout=75)
                rows=db.execute("SELECT kind,typeof(ciphertext) FROM managed_secrets").fetchall()
                assert all(cipher_kind=="blob" for _,cipher_kind in rows)
                card=db.execute("SELECT text,files FROM inbox WHERE source='workbench-confirmation'").fetchone()
                assert card and json.loads(card[0])["result"]["secret"]["kind"]=="file" and card[1]=="[]"
                for file in state.rglob("*"):
                    if file.is_file() and file.name!="workbench.lock":
                        content=file.read_bytes()
                        assert all(value not in content for value in (shared,scoped,b"example-file-secret-card-41")),file.name
                print("PASS actual file picker and card, SQLite/WAL and receipts contain no file bytes")
            finally:
                for tool in tools:
                    if tool.poll() is None: tool.kill()
                    tool.wait(timeout=6)


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("exe",type=Path)
    parser.add_argument("output",type=Path)
    parser.add_argument("--legacy",type=Path)
    args=parser.parse_args()
    verify(args.exe.resolve(),args.output.resolve(),args.legacy.resolve() if args.legacy else None)
