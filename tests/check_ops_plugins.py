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

from check_file_secrets import agent, await_clean, build_hook, host, http, multipart, page, projected
from ops_plugin_fixture import REPO, github, openssl, signaling, wait_for


ROOT = Path(__file__).resolve().parents[1]
RELEASE, SIGNAL = "ff-workbench-release", "ff-signaling-updater"
VERSION = "1.0.50"
PACKAGE_NAMES = ["FF.AgentCollaboration-win-x64.zip", *(
    f"FF.AgentCollaboration-{rid}.tar.gz" for rid in ("linux-x64", "linux-arm64", "osx-x64", "osx-arm64"))]


def accepted(reply, code=200):
    assert reply[0] == code, (reply[0], code)
    return reply[1]


@contextmanager
def operator(entry, prohibited):
    assert not entry["env"]
    assert all(value not in json.dumps(entry,ensure_ascii=False) for value in prohibited)
    commands = [entry["command"], *entry["args"]]
    with subprocess.Popen(commands, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                          text=True, encoding="utf8") as process:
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
                     "clean_release_cache"}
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
    assert len(prepared["assets"]) == 5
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
    assert test["dryRun"] and len(test["pendingAssets"]) == 6 and all(method=="GET" for method,_ in calls)
    faults["upload"] = 1
    err = call("publish_github_release",dict(args,dryRun=False),error=True)
    assert "502" in err and "fixture echo" not in err
    assert release["draft"] and len(assets) == 1
    published = call("publish_github_release",dict(args,dryRun=False))
    assert published["published"] and not release["draft"] and len(assets) == 6
    writes = sum(method!="GET" for method,_ in calls)
    assert call("publish_github_release",dict(args,dryRun=False))["reused"]
    assert sum(method!="GET" for method,_ in calls) == writes
    public = call("verify_release_urls",args)
    assert public["manifestVerified"] and [item["status"] for item in public["ranges"]] == [206]*5
    faults["public"] = True
    call("verify_release_urls",args,error=True)
    print("PASS release 4 tools, Chinese notes, fixed directory overwrite and bounded cleanup, sign card, dry run, draft retry, public range and manifest")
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
    assert update["managed"]
    version = update["current"]
    progress = call("get_update_progress")
    assert progress["progress"]["phase"] == "idle"
    assert call("check_signaling_health",{"expectedVersion":version})["healthy"]
    assert not call("check_signaling_health",{"expectedVersion":"9.99.1"})["healthy"]
    assert call("apply_signaling_update",{"action":"restart"})["dryRun"]
    call("apply_signaling_update",{"action":"apply","version":"9.99.1","dryRun":False},error=True)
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
    print("PASS signaling 4 tools, CA-validated TLS, AdminKeyHash denial, dry run and real server restart with fixture supervision")


def check(workbench, signal_folder, case):
    project, state = case/"repo", case/"state"
    output = project/"output"
    output.mkdir(parents=True)
    (project/"docs").mkdir()
    private = case/"release-private.pem"
    public = project/"docs"/"update-public.pem"
    openssl("ecparam","-name","prime256v1","-genkey","-noout","-out",private)
    openssl("pkey","-in",private,"-pubout","-out",public)
    anchor = sha256(openssl("pkey","-pubin","-in",public,"-outform","DER")).hexdigest()
    for name in PACKAGE_NAMES:
        (output/name).write_bytes(os.urandom(90) + name.encode())
    zips = {name:ROOT/"output"/"plugins"/f"{name}-1.0.0.zip" for name in (RELEASE,SIGNAL)}
    token, admin = "fixture_GitHub_" + os.urandom(20).hex(), os.urandom(32).hex()
    with patch.dict(os.environ,NUGET_SCRATCH=str(case/"nuget")):
        hook = build_hook(case)
    with github(token) as (mock,calls,release,assets,faults), signaling(signal_folder,case,admin) as (origin,pem,hits,restart):
        node_hook = Path(__file__).with_name("ops_plugin_fetch.cjs").resolve()
        env = dict(DOTNET_STARTUP_HOOKS=str(hook),FF_TEST_SECRET_PROJECTION=str(case),
                   FF_OPS_TEST_GITHUB=mock,NODE_OPTIONS=f'--require="{node_hook.as_posix()}"',
                   LOCALAPPDATA=str(case/"local"))
        with patch.dict(os.environ,env), host(workbench,state,project,startup_timeout=45) as base, \
                closing(sqlite3.connect(state/"workbench.sqlite")) as db:
            topic = accepted(http(base,"/api/topics",dict(name="插件验收",project=str(project))))["id"]
            ops, grant = agent(db,topic,project,"运维GPT")
            other, other_grant = agent(db,topic,project,"非运维")
            db.commit()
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
                def confirmation(kind, **args):
                    ident = api("/api/agent/commands/request_user_confirmation",
                                dict(kind=kind,title="隔离确认",summary="仅在本地夹具执行",**args),
                                **{"X-FF-Window-Grant":grant})["id"]
                    result = api(f"/api/topics/{topic}/confirmations/{ident}/decide",{"decision":"confirm"})
                    assert result["status"]=="completed"
                    return result["result"]
                def approve_sign(prepared,manifest):
                    confirmed=confirmation("release_sign",payloadPath=prepared["payloadPath"],version=VERSION,
                        expectedSha256=prepared["expectedSha256"],publicKeyPath="docs/update-public.pem",
                        trustAnchorSha256=anchor)
                    assert confirmed["manifestSha256"].lower()==sha256(manifest.read_bytes()).hexdigest()

                assert not plugin(RELEASE)["bindings"] and not plugin(SIGNAL)["bindings"]
                rel_bind = {"RELEASE_REPO":REPO}
                sig_bind = {"SIGNALING_BASE_URL":origin}
                assert bind(RELEASE,rel_bind)["bindings"][0]["status"]["missingSecrets"]==["GITHUB_TOKEN"]
                assert set(bind(SIGNAL,sig_bind)["bindings"][0]["status"]["missingSecrets"])=={
                    "SIGNALING_ADMIN_KEY","SIGNALING_TLS_CA"}
                assert projected(case,grant,plugins=True)==[]
                for window in (ops,other):
                    api(f"/api/windows/{window}/secret-permissions",
                        {"allowSecretAccess":True,"allowSecretManage":False},"PUT")
                github_card=missing(RELEASE,"GITHUB_TOKEN")
                metadata=db.execute("SELECT request FROM user_confirmations WHERE id=?",(github_card,)).fetchone()[0]
                assert "https://github.com/settings/personal-access-tokens/new" in metadata
                api(f"/api/topics/{topic}/confirmations/{github_card}/secret",dict(decision="save",value=token))
                admin_card=missing(SIGNAL,"SIGNALING_ADMIN_KEY")
                api(f"/api/topics/{topic}/confirmations/{admin_card}/secret",dict(decision="save",value=admin))
                file_card=missing(SIGNAL,"SIGNALING_TLS_CA")
                accepted(multipart(base,f"/api/topics/{topic}/confirmations/{file_card}/secret",view,
                                   dict(decision="save"),pem.read_bytes(),name=pem.name))
                assert all(plugin(name)["bindings"][0]["status"]["ready"] for name in zips)
                assert projected(case,other_grant,plugins=True)==[]
                entries={entry["name"]:entry for entry in projected(case,grant,plugins=True)}
                assert set(entries)=={"workbench-release","signaling-updater"}
                print("PASS real plugin cards, project enable and only the operations window receives both tools")

                prohibited = [token,admin,pem.name,"secret-file-leases","-----BEGIN CERTIFICATE-----"]
                with operator(entries["workbench-release"],prohibited) as (call,tools):
                    verify_release(call,tools,project,private,approve_sign,(calls,release,assets,faults))
                with operator(entries["signaling-updater"],prohibited) as (call,tools):
                    verify_signaling(call,tools,origin,pem,hits,lambda:confirmation("approval"),restart)
                wrong_pem = case/"wrong-ca.pem"
                openssl("req","-x509","-new","-key",private,"-days",1,"-out",wrong_pem,
                        "-subj","/CN=Different Fixture CA")
                accepted(multipart(base,"/api/secrets",view,dict(name="OTHER_CA",scope="project",
                    projectPath=str(project),kind="file"),wrong_pem.read_bytes(),name=wrong_pem.name))
                bind(SIGNAL,sig_bind,{"SIGNALING_TLS_CA":"OTHER_CA"})
                rejected = next(entry for entry in projected(case,grant,plugins=True) if entry["name"]=="signaling-updater")
                before = len(hits)
                with operator(rejected,prohibited+[wrong_pem.name]) as (call,_):
                    assert "TLS 校验失败" in call("check_signaling_health",error=True)
                assert len(hits)==before
                print("PASS a different CA is rejected before any signaling API request")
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
                        assert pem.read_bytes() not in contents and wrong_pem.read_bytes() not in contents
                        assert str(project).encode() not in contents
                print("PASS credential-free stdio/HTTP responses, lease cleanup and exact zero-runtime-data ZIP exports")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-ops-") as folder:
        check(Path(sys.argv[1]).resolve(),Path(sys.argv[2]).resolve(),Path(folder))
