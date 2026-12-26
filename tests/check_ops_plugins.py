"""End-to-end operations plugin smoke test. The only network endpoints are fixtures."""
from base64 import b64encode
from contextlib import closing, contextmanager
from hashlib import sha256
from io import BytesIO
import json
import os
from pathlib import Path
from queue import Queue
import sqlite3
import ssl
import subprocess
import sys
import tempfile
from threading import Thread
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from zipfile import ZipFile

from check_file_secrets import agent, await_clean, host, http, multipart, page
from ops_plugin_fixture import REPO, github, openssl, signaling, wait_for


ROOT = Path(__file__).resolve().parents[1]
RELEASE, SIGNAL = "ff-workbench-release", "ff-signaling-updater"
PLUGIN_VERSION = {SIGNAL:"1.0.1",RELEASE:"1.3.0"}
VERSION = "1.0.50"
PACKAGE_NAMES = ["FF.AgentCollaboration-win-x64.zip", *(
    f"FF.AgentCollaboration-{rid}.tar.gz" for rid in ("linux-x64", "linux-arm64"))]


def accepted(reply, code=200):
    assert reply[0] == code, (reply, code)
    return reply[1]


@contextmanager
def operator(entry, prohibited, environment=None):
    assert not entry["env"]
    assert all(value not in json.dumps(entry,ensure_ascii=False) for value in prohibited)
    commands = [entry["command"], *entry["args"]]
    with subprocess.Popen(commands, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                          text=True, encoding="utf8", env=environment) as process:
        index = 0

        def request(method, params=None, notice=False):
            nonlocal index
            index += 1
            frame = dict(jsonrpc="2.0", id=index, method=method, params=params)
            if notice:
                del frame["id"]
            process.stdin.write(json.dumps(frame,ensure_ascii=False) + "\n")
            process.stdin.flush()
            if notice:
                return None
            output = Queue(maxsize=1)
            Thread(target=lambda:output.put(process.stdout.readline()),daemon=True).start()
            line = output.get(timeout=35)
            assert line, "MCP exited before responding"
            assert all(value not in line for value in prohibited)
            response = json.loads(line)
            assert response["id"] == index and response["jsonrpc"] == "2.0" and "error" not in response
            result = response["result"]
            assert all(value not in str(result) for value in prohibited)
            return result

        def call(name, args=None, error=False):
            result = request("tools/call", dict(name=name, arguments=args or {}))
            text = result["content"][0]["text"]
            assert all(value not in text for value in prohibited)
            assert result.get("isError", False) == error, (name, text)
            return text if error else json.loads(text)

        try:
            session = request("initialize", {"protocolVersion":"2024-11-05","capabilities":{}})
            assert session["protocolVersion"] == "2024-11-05"
            assert session["serverInfo"]["version"] == PLUGIN_VERSION["ff-"+session["serverInfo"]["name"]]
            request("notifications/initialized", notice=True)
            yield call, {row["name"] for row in request("tools/list")["tools"]}
        finally:
            process.stdin.close()
            if process.poll() is None:
                try: process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=5)


def signed_payload(directory, private):
    payload = directory / "release-input.json"
    signature = openssl("dgst", "-sha256", "-sign", private, payload)
    manifest = directory / "ff-acp-update.json"
    manifest.write_text(json.dumps(dict(payload=b64encode(payload.read_bytes()).decode(),
                                       signature=b64encode(signature).decode())), encoding="utf8")
    return manifest


def verify_release(call, tools, project, private, approve, github_state):
    assert tools == {"prepare_release_manifest","verify_signed_manifest","publish_github_release","verify_release_urls",
                     "clean_release_cache","clean_github_releases","release_plan","package_local","git_commit_push","sign_offline",
                     "sign_online","publish_signaling_release"}
    calls, release, assets, faults = github_state
    directory = project / "output"
    args = {"version": VERSION}
    oldest = directory / "FF.AgentCollaboration-v1.0.4-win-x64.zip"
    oldest.write_bytes(b"old")
    protected = [project/"FF.AgentCollaboration-v1.0.2-win-x64.zip",
                 directory/"FF.AgentCollaboration-v2.0.0-linux-x64.tar.gz", directory/"unrelated.zip"]
    for file in protected:
        file.write_bytes(b"stay")
    call("prepare_release_manifest", dict(args,notes="English only"),error=True)
    call("prepare_release_manifest", dict(args,notes="发布说明",directory=".."),error=True)
    assert oldest.exists()
    call("prepare_release_manifest", dict(version="1.0.49",notes="上次发布"))
    signed_payload(directory,private)
    prior = (directory/"release-input.json").read_bytes()

    prepared = call("prepare_release_manifest", dict(args,notes="本次发布用于隔离验收",cleanOldArchives=True))
    assert prepared["removedArchives"] == [oldest.name] and prepared["removedStaleManifest"] and not oldest.exists()
    assert all(file.read_bytes() == b"stay" for file in protected)
    assert not (directory/"ff-acp-update.json").exists()
    payload = (directory/"release-input.json").read_bytes()
    assert payload != prior and prepared["expectedSha256"] == sha256(payload).hexdigest()
    assert prepared["payloadPath"] == "output/release-input.json"
    assert len(prepared["assets"]) == 3
    call("verify_signed_manifest",args,error=True)
    manifest = signed_payload(directory,private)
    assert not call("prepare_release_manifest",dict(args,notes="本次发布用于隔离验收"))["removedStaleManifest"]
    approve(prepared,manifest)
    verified = call("verify_signed_manifest",args)
    assert verified["manifestSha256"] == sha256(manifest.read_bytes()).hexdigest()
    tampered = directory / PACKAGE_NAMES[0]
    data = tampered.read_bytes()
    tampered.write_bytes(data + b"drift")
    call("publish_github_release",dict(args,dryRun=False),error=True)
    assert not calls
    tampered.write_bytes(data)

    test = call("publish_github_release",args)
    assert test["dryRun"] and len(test["pendingAssets"]) == 4 and all(method=="GET" for method,_ in calls)
    faults["upload"] = 1
    err = call("publish_github_release",dict(args,dryRun=False),error=True)
    assert "502" in err and "fixture echo" not in err
    assert release["draft"] and len(assets) == 1
    published = call("publish_github_release",dict(args,dryRun=False))
    assert published["published"] and not release["draft"] and len(assets) == 4
    writes = sum(method!="GET" for method,_ in calls)
    assert call("publish_github_release",dict(args,dryRun=False))["reused"]
    assert sum(method!="GET" for method,_ in calls) == writes
    public = call("verify_release_urls",args)
    assert public["manifestVerified"] and [item["status"] for item in public["ranges"]] == [206]*3
    faults["public"] = True
    call("verify_release_urls",args,error=True)
    print("PASS release tools, fixed directory overwrite, synthetic signed manifest, dry run, approved writes, draft retry and public ranges")
    verify_cache(call, project)


def verify_cache(call, project):
    output = project / "output"
    remove = [output/"2026-12-02-v1.0.18-发布", output/"2026-12-02-信令-v1.0.9-发布", output/".build-cache"]
    foreign = project.parent/"outside"/"2026-12-02-v1.0.18-发布"
    manual = output/"2026-12-03-v1.0.19-发布"
    keep = [output/"2026-12-03-宣传素材-v1.0.19-发布", output/"test-tools", output/"plugins", foreign, manual/"test-tools"]
    for folder in remove + keep:
        folder.mkdir(parents=True)
        (folder/"marker").write_bytes(b"fixture")
    link = output/"2026-12-02-v1.0.17-发布"
    subprocess.run(["node","-e","require('node:fs').symlinkSync(process.argv[1],process.argv[2]," +
                    ("'junction'" if os.name=="nt" else "'dir'") + ")",foreign,link],check=True,timeout=10)
    call("clean_release_cache",{"repositoryPath":str(foreign.parent),"dryRun":False},error=True)
    preview = call("clean_release_cache")
    names = {item["name"] for item in preview["candidates"]}
    assert preview["dryRun"] and names=={folder.name for folder in remove} and preview["totalBytes"]==21
    assert all(folder.exists() for folder in remove + keep + [link])
    result = call("clean_release_cache",{"repositoryPath":str(project),"dryRun":False})
    assert {item["name"] for item in result["removed"]}==names
    assert {item["name"] for item in result["skipped"]}=={link.name,manual.name}
    assert not any(folder.exists() for folder in remove)
    assert all((folder/"marker").read_bytes()==b"fixture" for folder in keep)
    assert (link/"marker").read_bytes()==b"fixture" and (output/"release-input.json").exists()
    print("PASS cache dry-run sizes, allowlisted deletion, outside repository and junction protection, test tools, marketing and fixed outputs retained")


def verify_signaling(call, tools, origin, cert, hits, approve, restart):
    assert tools == {"check_signaling_update","get_update_progress","apply_signaling_update","check_signaling_health"}
    update = call("check_signaling_update")
    assert update["managed"] and not update["configured"]
    assert "尚未配置更新" in update["setupHint"] and "Updates:AdminKeyHash" in update["setupHint"]
    version = update["current"]
    progress = call("get_update_progress")
    assert progress["progress"]["phase"] == "idle"
    health = call("check_signaling_health",{"expectedVersion":version})
    assert health["healthy"] and health["tlsVerified"] and health["setupHint"] == update["setupHint"]
    assert not call("check_signaling_health",{"expectedVersion":"9.99.1"})["healthy"]
    restart_preview = call("apply_signaling_update",{"action":"restart"})
    assert restart_preview["dryRun"] and restart_preview["setupHint"] == update["setupHint"]
    assert call("apply_signaling_update",{"action":"apply","version":"9.99.1","dryRun":False},
                error=True) == update["setupHint"]
    assert all(method!="POST" for method,_,_ in hits)

    request = Request(origin+"/api/signaling/v1/updates",b'{"action":"restart"}',
                      headers={"Authorization":"Bearer "+"f"*64,"Content-Type":"application/json"},method="POST")
    try:
        with urlopen(request,context=ssl.create_default_context(cafile=str(cert)),timeout=8):
            raise AssertionError("Invalid signal administrator key was accepted")
    except HTTPError as error:
        assert error.code==401

    approve()
    operation = call("apply_signaling_update",{"action":"restart","dryRun":False})
    assert operation["target"]==version and operation["id"]
    restart(operation["id"], version)
    def probe():
        try:
            return call("check_signaling_health",dict(expectedVersion=version,operationId=operation["id"]))
        except AssertionError:
            return {}
    ready = wait_for(probe,lambda status:status.get("healthy") is True)
    assert ready["tlsVerified"] and ready["last"]["status"]=="applied"
    assert any(method=="POST" and status==202 for method,_,status in hits)
    print("PASS signaling 4 tools, pinned self-signed TLS, configured=false guidance, AdminKeyHash denial and isolated restart")


def verify_trust_and_unmanaged(package, signal_folder, case, admin, prohibited):
    unpacked = case/"direct-plugin"
    with ZipFile(package) as archive:
        archive.extractall(unpacked)
    entry = {"command":"node","args":[str(unpacked/"mcp/server.mjs")],"env":{}}
    unmanaged = case/"unmanaged"
    unmanaged.mkdir()
    with signaling(signal_folder,unmanaged,admin,managed=False) as (origin,cert,hits,_):
        environment = dict(os.environ,SIGNALING_BASE_URL=origin,SIGNALING_ADMIN_KEY=admin,
                           SIGNALING_TLS_CA="",SIGNALING_TLS_SHA256="",NODE_EXTRA_CA_CERTS="")
        with operator(entry,prohibited,environment) as (call,_):
            assert "TLS 校验失败" in call("check_signaling_update",error=True)
        assert not hits

        trusted = dict(environment,NODE_EXTRA_CA_CERTS=str(cert))
        with operator(entry,prohibited,trusted) as (call,_):
            update = call("check_signaling_update")
            hint = update["setupHint"]
            assert not update["managed"] and "受管启动器" in hint and "Updates:AdminKeyHash" in hint
            health = call("check_signaling_health")
            assert health["tlsVerified"] and health["healthy"] and health["setupHint"] == hint
            assert call("apply_signaling_update",{"action":"restart","dryRun":False},error=True) == hint
        assert all(method!="POST" for method,_,_ in hits)

        before = len(hits)
        for config,reason in (("0"*64,"指纹不匹配"),("0"*63,"64 位十六进制"),(" : : ","64 位十六进制")):
            with operator(entry,prohibited,dict(trusted,SIGNALING_TLS_SHA256=config)) as (call,_):
                assert reason in call("check_signaling_update",error=True)
        assert len(hits)==before, "A rejected connection carried an HTTP request"

        pin = sha256(openssl("x509","-in",cert,"-outform","DER")).hexdigest()
        different_host = dict(environment,SIGNALING_BASE_URL=origin.replace("127.0.0.1","localhost"),
                              SIGNALING_TLS_SHA256=pin)
        with operator(entry,prohibited,different_host) as (call,_):
            assert "证书名称或有效期不匹配" in call("check_signaling_update",error=True)
        assert len(hits)==before

        with operator(entry,prohibited,dict(environment,SIGNALING_TLS_CA=str(cert))) as (call,_):
            assert call("check_signaling_health")["tlsVerified"]
    print("PASS default trust, wrong/malformed pins before HTTP even with a trusted CA, host mismatch, legacy explicit CA and managed=false guidance")


def mock_node(case, origin):
    original=Path(__file__).with_name("ops_plugin_fetch.cjs").read_text(encoding="utf8")
    hook=case/"ops-loopback.cjs"
    hook.write_text(original.replace("process.env.FF_OPS_TEST_GITHUB",json.dumps(origin)),encoding="utf8")
    return f'--require="{hook.as_posix()}"'


def check(workbench, signal_folder, case):
    project, state = case/"repo", case/"state"
    output = project/"output"
    output.mkdir(parents=True)
    (project/"docs").mkdir()
    private = case/"release-private.pem"
    public = project/"docs"/"update-public.pem"
    openssl("ecparam","-name","prime256v1","-genkey","-noout","-out",private)
    openssl("pkey","-in",private,"-pubout","-out",public)
    for name in PACKAGE_NAMES:
        (output/name).write_bytes(os.urandom(90) + name.encode())
    zips = {name:ROOT/"output"/"plugins"/f"{name}-{PLUGIN_VERSION[name]}.zip" for name in (RELEASE,SIGNAL)}
    token, admin = "fixture_GitHub_" + os.urandom(20).hex(), os.urandom(32).hex()
    with github(token) as (mock,calls,release,assets,faults), signaling(signal_folder,case,admin) as (origin,pem,hits,restart):
        env = dict(NODE_OPTIONS=mock_node(case,mock),LOCALAPPDATA=str(case/"local"))
        with patch.dict(os.environ,env), host(workbench,state,project,startup_timeout=45) as base, \
                closing(sqlite3.connect(state/"workbench.sqlite")) as db:
            topic = accepted(http(base,"/api/topics",dict(name="插件验收",project=str(project))))["id"]
            ops, grant = agent(db,topic,project,"运维GPT")
            other, other_grant = agent(db,topic,project,"非运维")
            db.execute("UPDATE windows SET approval='ask' WHERE id=?",(ops,))
            db.commit()
            if "--ui" in sys.argv:
                subprocess.run(["node",Path(__file__).with_name("check_ops_plugins_ui.cjs"),base,
                                zips[RELEASE],zips[SIGNAL]],check=True,timeout=65)
            view, events = page(base)
            with events:
                def api(route, body=None, method=None, code=200, **headers):
                    return accepted(http(base,route,body,method,**view,**headers),code)
                def plugin(name):
                    return next(p for p in api("/api/plugins")["plugins"] if p["manifest"]["id"]==name)
                def bind(name,environment,aliases=None):
                    return api(f"/api/plugins/{name}/bindings",dict(revision=plugin(name)["revision"],
                        binding=dict(scope="project",projectPath=str(project),enabled=True,secrets=aliases or {},
                                     environment=environment,allowedWindows=[ops])),"PUT")["plugin"]
                def missing(name, alias):
                    return api(f"/api/plugins/{name}/request-missing",dict(topic=topic,projectPath=str(project),name=alias,
                        revision=plugin(name)["revision"]))["confirmationId"]
                def approve_sign(prepared,manifest):
                    assert prepared["expectedSha256"]==sha256((output/"release-input.json").read_bytes()).hexdigest()
                    assert manifest.is_file()
                def command(name, body, who=grant, code=200):
                    return api("/api/agent/commands/"+name,body,code=code,**{"X-FF-Window-Grant":who})
                def gateway(plugin_id,server):
                    names={row["name"] for row in command("list_plugin_tools",{"pluginId":plugin_id})["tools"]}
                    def call(name,args=None,error=False):
                        payload=dict(pluginId=plugin_id,server=server,tool=name,arguments=args or {})
                        planned = name=="publish_github_release" and (args or {}).get("dryRun") is False
                        if planned:
                            import shutil
                            folder = output/"workbench-release"/VERSION
                            folder.mkdir(parents=True,exist_ok=True)
                            for file in [*PACKAGE_NAMES,"ff-acp-update.json","release-input.json"]:
                                shutil.copyfile(output/file,folder/file)
                            payload.update(tool="release_plan",arguments=dict(steps=name,product="workbench",version=VERSION,
                                notes="本次发布用于隔离验收",commit="a"*40))
                            payload["arguments"]["planId"]=command("call_plugin_tool",payload)["planId"]
                        requests=(len(calls),len(hits))
                        response=command("call_plugin_tool",payload)
                        if response.get("status")=="awaiting_user":
                            assert requests==(len(calls),len(hits))
                            ident=response["confirmationId"]
                            if planned:
                                command("call_plugin_tool",payload,code=409)
                            else:
                                assert command("call_plugin_tool",payload)["confirmationId"]==ident
                            route=f"/api/topics/{topic}/confirmations/{ident}/decide"
                            result=api(route,{"decision":"confirm"})
                            assert result["request"]["kind"]=="plugin_call"
                            api(route,{"decision":"confirm"},code=409)
                            if planned:
                                assert result["result"]["stepStatuses"]==["待核实" if error else "已完成"],result["status"]
                            response=json.loads(result["result"]["output"])
                        if planned and "results" in response:
                            response=dict(content=response["results"][name],isError=False)
                        text=response["content"][0]["text"]
                        assert all(value not in text for value in prohibited)
                        assert response["isError"]==error,(name,text)
                        return text if error else json.loads(text)
                    return call,names

                if "--ui" not in sys.argv:
                    for original in zips.values():
                        preview=accepted(multipart(base,"/api/plugins/preview",view,{},original.read_bytes(),
                                                   original.name,metadata_part=False))
                        api("/api/plugins/install",{"previewId":preview["previewId"]})
                assert not plugin(RELEASE)["bindings"] and not plugin(SIGNAL)["bindings"]
                rel_bind = {"RELEASE_REPO":REPO}
                sig_bind = {"SIGNALING_BASE_URL":origin}
                assert bind(RELEASE,rel_bind)["bindings"][0]["status"]["missingSecrets"]==["GITHUB_TOKEN"]
                blank = bind(SIGNAL,{})["bindings"][0]["status"]
                assert blank["missingSecrets"]==["SIGNALING_ADMIN_KEY"] and blank["missingEnv"]==["SIGNALING_BASE_URL"]
                assert bind(SIGNAL,sig_bind)["bindings"][0]["status"]["missingEnv"]==[]
                command("list_plugin_tools",{"pluginId":RELEASE},code=403)
                for window in (ops,other):
                    api(f"/api/windows/{window}/secret-permissions",
                        {"allowSecretAccess":True,"allowSecretManage":False},"PUT")
                github_card=missing(RELEASE,"GITHUB_TOKEN")
                metadata=db.execute("SELECT request FROM user_confirmations WHERE id=?",(github_card,)).fetchone()[0]
                assert "https://github.com/settings/personal-access-tokens/new" in metadata
                assert all(step in metadata for step in ("Only select repositories","Repository permissions",
                                                        "Add permissions","Contents","Read and write"))
                api(f"/api/topics/{topic}/confirmations/{github_card}/secret",dict(decision="save",value=token))
                admin_card=missing(SIGNAL,"SIGNALING_ADMIN_KEY")
                api(f"/api/topics/{topic}/confirmations/{admin_card}/secret",dict(decision="save",value=admin))
                assert all(plugin(name)["bindings"][0]["status"]["ready"] for name in zips)
                command("list_plugin_tools",{"pluginId":RELEASE},who=other_grant,code=403)
                print("PASS plugin cards, required HTTPS origin and optional pin, no TLS file secret, window authorization")

                prohibited = [token,admin,pem.name,"secret-file-leases","-----BEGIN CERTIFICATE-----"]
                call,tools=gateway(RELEASE,"workbench-release")
                verify_release(call,tools,project,private,approve_sign,(calls,release,assets,faults))
                pin = sha256(openssl("x509","-in",pem,"-outform","DER")).hexdigest().upper()
                bind(SIGNAL,dict(sig_bind,SIGNALING_TLS_SHA256=" : ".join(pin[index:index+2] for index in range(0,64,2))))
                call,tools=gateway(SIGNAL,"signaling-updater")
                verify_signaling(call,tools,origin,pem,hits,lambda:None,restart)
                # One workflow against the TLS loopback only. Preview and health checks do not restart anything.
                steps=[dict(pluginId=SIGNAL,server="signaling-updater",tool=name,arguments=args) for name,args in [
                    ("check_signaling_update",{}),("apply_signaling_update",dict(action="restart",dryRun=True)),
                    ("check_signaling_health",{})]]
                before=len(hits)
                ticket=command("action_plan",dict(requestId="signal-test",steps=steps))
                plan=command("action_plan",dict(requestId="signal-test",planId=ticket["planId"]))
                assert plan["status"]=="awaiting_user" and len(hits)==before
                result=api(f"/api/topics/{topic}/confirmations/{plan['confirmationId']}/decide",dict(decision="confirm"))
                assert result["status"]=="completed" and result["result"]["stepStatuses"]==["已完成"]*3,result
                assert len(hits)>before and all(method=="GET" for method,_,_ in hits[before:])
                print("PASS TLS check, maintenance dry run and health as one action_plan without writes")
                bind(SIGNAL,dict(sig_bind,SIGNALING_TLS_SHA256="0"*64))
                before = len(hits)
                assert "指纹不匹配" in call("check_signaling_update",error=True)
                assert len(hits)==before
                print("PASS incorrect pinned certificate rejected before any signaling API request")
                await_clean(state/"secret-file-leases")
                for name, original in zips.items():
                    data=state/"plugins"/"data"/name/"fixture-runtime-auth.txt"
                    data.write_text(token,encoding="utf8")
                    headers={"X-FF-View":view["X-FF-View"]}
                    with urlopen(Request(base+f"/api/plugins/{name}/export",headers=headers),timeout=10) as res:
                        raw=res.read()
                    assert raw==original.read_bytes()
                    with ZipFile(BytesIO(raw)) as archive:
                        contents=b"".join(archive.read(file) for file in archive.namelist())
                        assert not any(value.encode() in contents for value in prohibited[:-1])
                        assert pem.read_bytes() not in contents
                        assert str(project).encode() not in contents
                print("PASS credential-free stdio/HTTP responses, lease cleanup and exact zero-runtime-data ZIP exports")
    verify_trust_and_unmanaged(zips[SIGNAL],signal_folder,case,admin,prohibited)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-ops-") as folder:
        check(Path(sys.argv[1]).resolve(),Path(sys.argv[2]).resolve(),Path(folder))
