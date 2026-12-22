"""Exercise offline release signing, physical page checks, managed boot and rollback.
Pass two isolated Windows build directories, the second with Version=1.1.1.
"""
import json, os, shutil, socket, subprocess, sys, tarfile, tempfile, time, zipfile
from pathlib import Path
from urllib.request import build_opener, ProxyHandler, Request
from urllib.error import HTTPError

script=Path("scripts/offline-update.mjs").resolve()
http=build_opener(ProxyHandler({}))
def run(*args):
    subprocess.run(args,check=True)

def packages(root,build,version,broken=False):
    folder=root/version
    folder.mkdir()
    win=folder/"FF.AgentCollaboration-win-x64.zip"
    with zipfile.ZipFile(win,"w",zipfile.ZIP_DEFLATED,compresslevel=1) as zipout:
        if broken:
            for name in ["FF.AgentCollaboration.exe","FF.AgentCollaboration.runtimeconfig.json","wwwroot/index.html"]:
                zipout.writestr(name,b"not executable")
        else:
            for f in build.rglob("*"):
                if f.is_file():zipout.write(f,f.relative_to(build))
    for rid in ["linux-x64","linux-arm64","osx-x64","osx-arm64"]:
        with tarfile.open(folder/f"FF.AgentCollaboration-{rid}.tar.gz","w:gz") as tar:
            tar.add(root/"public.pem",arcname="test")
    run("node",script,"prepare",version,folder)
    run("node","-e","""
const fs=require('fs'),crypto=require('crypto'),path=require('path');
const dir=process.argv[1],key=fs.readFileSync(process.argv[2]),p=fs.readFileSync(path.join(dir,'release-input.json'));
fs.writeFileSync(path.join(dir,'ff-acp-update.json'),JSON.stringify({payload:p.toString('base64'),signature:crypto.sign('sha256',p,key).toString('base64')}));
""",folder/".release-work"/"offline"/version,root/"private.pem")
    for op in ["embed","verify"]:run("node",script,op,version,folder,root/"public.pem")
    with zipfile.ZipFile(win) as z:assert not z.testzip()
    for f in folder.glob("*.tar.gz"):
        with tarfile.open(f) as t:assert t.extractfile("test").read()==(root/"public.pem").read_bytes()
    return win

def check(root,host,build):
    run("node","-e","""
const fs=require("fs"),crypto=require("crypto"),path=require("path");
const {privateKey,publicKey}=crypto.generateKeyPairSync("ec",{namedCurve:"prime256v1"});
for(const [name,key,type] of [["public",publicKey,"spki"],["private",privateKey,"pkcs8"]])
 fs.writeFileSync(path.join(process.argv[1],name+".pem"),key.export({format:"pem",type}));
""",root)
    valid=packages(root,build,"1.1.1")
    bad=packages(root,build,"1.1.2",True)
    old=packages(root,build,"1.0.0",True)
    home=root/"home"
    shutil.copytree(host,home)
    repo=root/"repo"
    (repo/".git"/"info").mkdir(parents=True)
    with socket.socket() as sock:
        sock.bind(("127.0.0.1",0))
        port=sock.getsockname()[1]
    base=f"http://127.0.0.1:{port}"
    env=dict(os.environ,Updates__PublicKeyFile=str(root/"public.pem"),Updates__ManifestUrl="https://127.0.0.1:1/unreachable",
             USERPROFILE=str(root/"profile"),FF_WORKBENCH_HOME=str(home))
    proc=subprocess.Popen([home/"FF.AgentCollaboration.exe","workbench-managed",root/"data","--project",repo,
        "--fixed-data-dir","--loopback-only","--port",str(port)],cwd=home,env=env,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    def api(path,body=None,expected=200,**headers):
        if isinstance(body,dict):
            body=json.dumps(body).encode()
            headers["Content-Type"]="application/json"
        elif body is not None:headers["Content-Type"]="application/octet-stream"
        try:res=http.open(Request(base+"/api/"+path,body,headers),timeout=25)
        except HTTPError as e:res=e
        with res:
            raw=res.read()
            assert res.status==expected,(path,res.status,raw[:200])
            return json.loads(raw) if raw else None
    def ready(last=None):
        for _ in range(180):
            assert proc.poll() is None,proc.returncode
            try:
                setup=api("initialize")
                if not setup["initialized"]:
                    api("initialize",dict(setup,nodeName="offline-test"),204)
                state=api("updates/progress")["release"]
                if last is None or (state["last"] or {}).get("id")==last:return state
            except OSError:pass
            time.sleep(.3)
        raise RuntimeError("managed startup timeout")
    def page():
        key=api("page",{},**{"X-FF-Page":"open"})
        stream=http.open(base+"/api/events?page="+key,timeout=10)
        stream.readline()
        return stream,{"X-FF-View":key}
    preview="updates/local/preview"
    apply="updates/local/apply"
    try:
        assert ready()["managed"]
        with http.open(base+"/") as res:assert res.headers.get("Cache-Control")=="no-store"
        if os.environ.get("FF_TEST_LOCAL_UI"):
            run("node",os.environ["FF_TEST_LOCAL_UI"],base,valid)
        api(preview,b"bad",403)
        unused=api("page",{},**{"X-FF-Page":"open"})
        api(preview,b"bad",403,**{"X-FF-View":unused})
        stream,headers=page()
        with stream:
            api(preview,b"bad",409,**headers)
            api(preview,old.read_bytes(),409,**headers)
            api(preview,next(valid.parent.glob("*.tar.gz")).read_bytes(),409,**headers)
            content=bytearray(valid.read_bytes())
            content[60]^=1
            assert "校验" in api(preview,content,409,**headers)["error"]
            content[60]^=1
            content[-15]^=1
            api(preview,content,409,**headers)
            print("PASS local page, unsigned, old, wrong platform, hash, signature")
            def select():
                item=api(preview,valid.read_bytes(),**headers)
                assert item["version"]=="1.1.1"
                return {"ticket":item["ticket"]}
            ticket=select()
            api("updates/local/discard",ticket,204,**headers)
            api(apply,ticket,409,**headers)
            ticket=select()
            other,view=page()
            with other:
                api(apply,ticket,409,**view)
                api(apply,ticket,409,**headers)
                item=api(preview,valid.read_bytes(),**view)
                op=api(apply,{"ticket":item["ticket"]},202,**view)["id"]
        state=ready(op)
        assert state["last"]["status"]=="applied" and state["current"]=="1.1.1",state
        print("PASS offline managed upgrade and one-time page binding")
        stream,headers=page()
        with stream:
            api(preview,valid.read_bytes(),409,**headers)
            item=api(preview,bad.read_bytes(),**headers)
            op=api(apply,{"ticket":item["ticket"]},202,**headers)["id"]
        state=ready(op)
        assert state["last"]["status"]=="failed" and state["current"]=="1.1.1",state
        assert not list((home/".ff-updates"/"workbench").glob("*.upload"))
        print("PASS same-version rejection, rollback, temporary cleanup")
    finally:
        if proc.poll() is None:subprocess.run(["taskkill","/pid",str(proc.pid),"/t","/f"],stdout=subprocess.DEVNULL)
        proc.wait(timeout=10)

if __name__=="__main__":
    from check_workbench import prepare_windows_test_process
    prepare_windows_test_process()
    assert os.name=="nt"
    with tempfile.TemporaryDirectory(prefix="ff-update-") as tmp:
        check(Path(tmp).resolve(),Path(sys.argv[1]).resolve(),Path(sys.argv[2]).resolve())
