"""Exercise plugin confirmation cards against an isolated workbench and supervised MCP process."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, closing
from hashlib import sha256
import json
import os
from pathlib import Path
import sqlite3
import ssl
import subprocess
import tempfile
import time
from urllib.request import Request, urlopen
from urllib.parse import urlsplit
from uuid import uuid4
from unittest.mock import patch

from check_file_secrets import agent, host, http, multipart, page
from check_plugins import PLUGIN, SKILL, make_zip, status, plugin_tools, request_tool, decide_tool
from check_workbench import mcp


def upload(base, topic, view, content):
    boundary=uuid4().hex
    body=(f"--{boundary}\r\nContent-Disposition: form-data; name=\"message\"\r\n\r\n"
          f"{{\"text\":\"ZIP fixture\"}}\r\n--{boundary}\r\n"
          f"Content-Disposition: form-data; name=\"file\"; filename=\"fixture.zip\"\r\n"
          f"Content-Type: application/zip\r\n\r\n").encode()+content+f"\r\n--{boundary}--\r\n".encode()
    headers=dict(view,**{"Content-Type":f"multipart/form-data; boundary={boundary}"})
    with urlopen(Request(base+f"/api/topics/{topic}/chat",body,headers),timeout=8) as result:
        return json.load(result)["id"]


def verify(exe,case,screenshots):
    project,other,root=[case/name for name in ("project","other","state")]
    project.mkdir()
    other.mkdir()
    with patch.dict(os.environ,LOCALAPPDATA=str(case/"local")),host(exe,root,project) as base, \
            closing(sqlite3.connect(root/"workbench.sqlite",timeout=10)) as db:
        topic=status(http(base,"/api/topics",{"name":"插件卡片验收","project":str(project)}))["id"]
        peer=status(http(base,"/api/topics",{"name":"隔离项目","project":str(other)}))["id"]
        caller,grant=agent(db,topic,project,"申请 Agent")
        recipient,target_key=agent(db,topic,project,"目标 Agent")
        reader,read_key=agent(db,topic,project,"专用审阅")
        foreign,foreign_key=agent(db,peer,other,"其他项目")
        db.execute("INSERT INTO settings VALUES(?, '1')",("peer_reader."+reader,))
        db.commit()
        route=f"/api/topics/{topic}"
        zip1=make_zip()
        zip2=make_zip("2.0.0")
        source=project/"release.zip"
        source.write_bytes(zip1)
        outside=other/"outside.zip"
        outside.write_bytes(zip1)

        def command(name,args=None,key=grant,expected=200):
            return status(http(base,"/api/agent/commands/"+name,args or {},**{"X-FF-Window-Grant":key}),expected)

        def card(kind,expected=200,key=grant,**args):
            data=command("request_user_confirmation",dict(kind=kind,title="插件",summary="验证插件卡片",**args),key,expected)
            return data["id"] if expected==200 else None

        def decide(ident,expected=200,decision="confirm",headers=None):
            return status(http(base,f"{route}/confirmations/{ident}/decide",{"decision":decision},
                               **(headers if headers is not None else view)),expected)

        def inbox(ident):
            rows=db.execute("""SELECT text FROM inbox WHERE source='workbench-confirmation'
                AND json_extract(text,'$.confirmationId')=?""",(ident,)).fetchall()
            assert len(rows)==1,rows
            return json.loads(rows[0][0])

        def no_hidden_receipts():
            posts=status(http(base,route+"/chat"))
            assert not any(post["source"]=="workbench-confirmation" for post in posts)
            return posts

        card("plugin_install",403,pluginPath=str(outside))
        card("plugin_install",403,key=read_key,pluginPath=str(source))
        command("list_plugins",key=read_key,expected=403)
        original=card("plugin_install",pluginPath="release.zip")
        no_stream={"X-FF-View":status(http(base,"/api/page",{},**{"X-FF-Page":"open"}))}
        decide(original,403,headers=no_stream)
        decide(original,403,"reject",no_stream)
        assert db.execute("SELECT COUNT(*) FROM managed_plugins").fetchone()==(0,)
        preview=next(post["confirmation"] for post in no_hidden_receipts() if post["id"]==original)
        fields={field["label"]:field["value"] for field in preview["request"]["fields"]}
        assert fields["SHA-256"]==sha256(zip1).hexdigest().upper() and fields["Skills"]==SKILL
        assert preview["request"]["plugin"]["commands"][0]["args"]==["${pluginDir}/mcp/server.cjs","${env:TARGET_REPO}"]
        source.write_bytes(zip2)
        view,events=page(base)
        with events:
            with ThreadPoolExecutor(2) as pool:
                results=list(pool.map(lambda _: http(base,f"{route}/confirmations/{original}/decide",
                                      {"decision":"confirm"},**view)[0],range(2)))
            assert sorted(results)==[200,409],results
            assert inbox(original)["result"]["plugin"]["version"]=="1.0.0"
            assert db.execute("SELECT COUNT(*) FROM plugin_confirmation_archives").fetchone()==(0,)
            with urlopen(Request(base+f"/api/plugins/{PLUGIN}/export",headers=view),timeout=7) as exported:
                assert exported.read()==zip1
            paused,=command("list_plugins")
            assert not paused["projectEnabled"] and not paused["windowAuthorized"] and not paused["ready"]
            assert paused["missingEnv"]==["TARGET_REPO"]
            cli=mcp(exe,root,grant,"list_plugins")
            assert json.loads(cli["content"][0]["text"])[0]["id"]==PLUGIN
            rpc={"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"list_plugins","arguments":{}}}
            mcp_result=subprocess.check_output(["dotnet",exe,"workbench-mcp",root],
                input=json.dumps(rpc)+"\n",encoding="utf8",env=dict(os.environ,FF_P0_WINDOW_GRANT=grant),timeout=15)
            assert json.loads(json.loads(mcp_result)["result"]["content"][0]["text"])[0]["id"]==PLUGIN
            print("PASS local scope, no SSE guard, immutable approval bytes, CAS, CLI and direct MCP metadata")

            def configure(binding):
                entry,=status(http(base,"/api/plugins",**view))["plugins"]
                return status(http(base,f"/api/plugins/{PLUGIN}/bindings",{"revision":entry["revision"],"binding":binding},
                                   "PUT",**view))

            binding=dict(scope="project",projectPath=str(project),enabled=False,
                         secrets={"API_TOKEN":"LOCAL_ALIAS"},environment={"TARGET_REPO":"fixture/project"},allowedWindows=[caller])
            configure(binding)
            configure(dict(binding,projectPath=str(other),enabled=True,allowedWindows=[foreign],
                           environment={"TARGET_REPO":"fixture/other"}))
            card("plugin_grant",403,pluginId=PLUGIN,targetWindowId=reader)
            card("plugin_grant",403,pluginId=PLUGIN,targetWindowId=foreign)
            assignment=card("plugin_grant",pluginId=PLUGIN,targetWindowId=recipient)
            authorisation=decide(assignment)["result"]["plugin"]
            assert not authorisation["ready"] and set(authorisation["missingSecrets"])=={"LOCAL_ALIAS","SIGN_CERT"}
            assert inbox(assignment)["result"]["plugin"]==authorisation
            assert db.execute("SELECT manage,access FROM secret_permissions WHERE window_id=?",(recipient,)).fetchone()==(0,1)
            entry,=status(http(base,"/api/plugins",**view))["plugins"]
            bindings={item["binding"]["projectPath"]:item["binding"] for item in entry["bindings"]}
            assert set(bindings[str(project)]["allowedWindows"])=={caller,recipient}
            assert bindings[str(other)]["allowedWindows"]==[foreign]
            assert "fixture/project" not in json.dumps(command("list_plugins",key=target_key))
            assert "fixture/other" not in json.dumps(command("list_plugins",key=foreign_key))

            secret_request=dict(pluginId=PLUGIN,targetWindowId=recipient,secretName="LOCAL_ALIAS")
            card("secret_create",403,secretName="LOCAL_ALIAS")
            card("secret_create",403,**dict(secret_request,secretScope="global"))
            card("secret_create",403,**dict(secret_request,secretName="UNDECLARED"))
            text_card=card("secret_create",**secret_request)
            token="isolated-plugin-secret"
            status(http(base,f"{route}/confirmations/{text_card}/secret",
                        {"decision":"save","value":token},**view))
            file_card=card("secret_create",**dict(secret_request,secretName="SIGN_CERT",secretKind="file"))
            status(multipart(base,f"{route}/confirmations/{file_card}/secret",view,{"decision":"save"},b"fixture cert","fixture.pem"))
            ready,=command("list_plugins",key=target_key)
            assert ready["ready"] and token not in json.dumps(ready)
            plugin_tools(base,grant,403)
            plugin_tools(base,target_key)
            cli=mcp(exe,root,target_key,"list_plugin_tools",pluginId=PLUGIN)
            assert json.loads(cli["content"][0]["text"])["tools"][0]["name"]=="inspect"
            rpc["params"]={"name":"collab_call","arguments":{"command":"list_plugin_tools","args":{"pluginId":PLUGIN}}}
            bridged=subprocess.check_output(["dotnet",exe,"workbench-mcp",root,"--notify-port",str(urlsplit(base).port)],
                input=json.dumps(rpc)+"\n",encoding="utf8",env=dict(os.environ,FF_P0_WINDOW_GRANT=target_key),timeout=15)
            assert json.loads(json.loads(bridged)["result"]["content"][0]["text"])["tools"][0]["name"]=="inspect"
            invocation=request_tool(base,target_key)
            decide_tool(base,topic,no_stream,invocation,expected=409)
            assert decide_tool(base,topic,view,invocation)["status"]=="completed"
            print("PASS scoped authorization, no extra management permission, missing-key card chain and zero secret values")

            shared_id=upload(base,topic,view,zip2)
            shared_path,=json.loads(db.execute("SELECT files FROM chat_post WHERE id=?",(shared_id,)).fetchone()[0])
            card("plugin_install",403,key=foreign_key,pluginPath=shared_path)
            upgrade=card("plugin_install",pluginPath=shared_path)
            assert decide(upgrade)["result"]["plugin"]["version"]=="2.0.0"
            data=root/"plugins"/"data"/PLUGIN
            assert (data/"session.txt").exists()
            uninstall=card("plugin_uninstall",pluginId=PLUGIN)
        # A view that still owns its ID after the SSE stream closes cannot approve a card.
        deadline=time.monotonic()+8
        while http(base,"/api/plugins",**view)[0]==200 and time.monotonic()<deadline:
            time.sleep(.05)
        decide(uninstall,403)
        view,events=page(base)
        with events:
            assert not decide(uninstall)["result"]["plugin"]["deleteData"]
            plugin_tools(base,target_key,404)
            assert (data/"session.txt").exists() and not (root/"plugins"/"installed"/PLUGIN).exists()
            project_preview=card("plugin_install",pluginPath=str(source))
            decide(project_preview)
            cleanup=card("plugin_uninstall",pluginId=PLUGIN,deleteData=True)
            decide(cleanup)
            assert not data.exists() and command("list_plugins")==[]
            if screenshots:
                screenshots.mkdir(parents=True,exist_ok=True)
                keys=[card("plugin_install",pluginPath=str(source)),assignment,cleanup]
                subprocess.run(["node",Path(__file__).with_name("check_plugin_cards.cjs"),base,topic,project,screenshots,*keys],
                               check=True,timeout=55)
            no_hidden_receipts()
            print("PASS attachment provenance, retained upgrade data, disconnected SSE, hot ungrant and both data modes")


def verify_remote(exe,signaling,case,transport=None):
    from check_remote_portal import Device, forwarded_signals

    project,root=case/"project",case/"state"
    project.mkdir(parents=True)
    issuer=uuid4().hex*2
    with ExitStack() as stack:
        stack.enter_context(patch.dict(os.environ,LOCALAPPDATA=str(case/"local")))
        origin,pin=stack.enter_context(forwarded_signals(signaling,case,issuer))
        if transport:
            tls=ssl.create_default_context(cafile=str(case/"portal-cert.pem"))
            stack.enter_context(transport(case,origin,tls,pin))
        base=stack.enter_context(host(exe,root,project))
        status(http(base,"/api/peers/signaling/settings",dict(origin=origin,fingerprint=pin,signingKey=issuer),"PUT"))
        topic=status(http(base,"/api/topics",dict(name="手机插件确认",project=str(project))))["id"]
        route=f"/api/topics/{topic}/confirmations"
        with closing(sqlite3.connect(root/"workbench.sqlite")) as db:
            _,grant=agent(db,topic,project,"申请人")
            db.commit()
        view,stream=page(base)
        stack.enter_context(closing(stream))

        def draft(kind,**payload):
            request=dict(kind=kind,title="手机插件卡片",summary="隔离验收",**payload)
            return status(http(base,"/api/agent/commands/request_user_confirmation",request,
                               **{"X-FF-Window-Grant":grant}))["id"]

        ids=[]
        for action in ("install","grant","uninstall"):
            plugin_id="phone-"+action
            file=project/(plugin_id+".zip")
            file.write_bytes(make_zip(manifest_edit=lambda manifest:manifest.update(
                id=plugin_id,skills=[],mcps=[],requiredSecrets=[],requiredEnv=[])))
            install=draft("plugin_install",pluginPath=str(file))
            if action!="install":
                status(http(base,f"{route}/{install}/decide",{"decision":"confirm"},**view))
                install=draft("plugin_"+action,pluginId=plugin_id)
            ids.append((install,plugin_id))
        status(http(base,"/api/access/privacy/code",{"code":"3168"},"PUT",**view),204)
        key=status(http(base,"/api/access/devices/key",{},**view))
        with closing(Device(origin,key["code"],"Plugin phone",attempts=1)) as first:
            credential=first.credential
        with closing(Device(origin,credential,"Plugin phone")) as phone:
            owner=json.loads(status(phone.request("/api/page","POST",headers={"X-FF-Page":"open"})))
            headers={"X-FF-View":owner,"Content-Type":"application/json"}
            status(phone.request(f"{route}/{ids[0][0]}/decide","POST",{"decision":"confirm"},headers),403)
            status(phone.request("/api/events?page="+owner,stream=True))
            visible=json.loads(status(phone.request(f"/api/topics/{topic}/chat",headers=headers)))
            assert all(next(post for post in visible if post["id"]==key)["confirmation"]["canDecide"] for key,_ in ids)
            for key,plugin_id in ids:
                result=json.loads(status(phone.request(f"{route}/{key}/decide","POST",{"decision":"confirm"},headers)))
                assert result["status"]=="completed" and result["result"]["plugin"]["id"]==plugin_id
        print("PASS all three plugin card kinds on a paired live Portal page; unconnected decision denied")


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("candidate",type=Path)
    parser.add_argument("--screenshots",type=Path)
    parser.add_argument("--signaling",type=Path)
    args=parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="ff-plugin-cards-") as folder:
        verify(args.candidate.resolve(),Path(folder).resolve(),args.screenshots)
        if args.signaling:
            verify_remote(args.candidate.resolve(),args.signaling.resolve(),Path(folder).resolve()/"remote")
