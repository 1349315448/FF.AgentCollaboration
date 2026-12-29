"""Local Codex app-server with a loopback Responses stub, temporary host and synthetic MCP.
Run python -B tests/check_codex_gateway.py path/to/FF.AgentCollaboration.dll
Set CODEX_TEST_EXE to an installed Codex binary. No user home or provider keys.
"""
from contextlib import closing
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlsplit
import json
import os
import queue
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time

from check_collab_launch import launches, verify
from check_operation_grants import basic
from check_plugins import PLUGIN, agent, host, http, make_zip, multipart, page, status


class Responses(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        probe = self.server
        outputs = [x for x in body['input'] if x.get('type') == 'function_call_output']
        for x in outputs:
            raw = x['output']
            probe.results[x['call_id']] = raw if isinstance(raw,str) else raw[-1]["text"]
        idx = probe.index
        probe.index += 1
        if idx == 0:
            print("ff_collab present", any(x.get("name")=="mcp__ff_collab" for x in body["tools"]),flush=True)
        if idx < len(probe.calls):
            name, args = probe.calls[idx]
            if args.get("planId")=="previous":
                args = dict(args,planId=json.loads(probe.results[f"call_{idx-1}"])["planId"])
            item = dict(type="function_call", call_id=f"call_{idx}", id=f"fc_{idx}",
                        namespace="mcp__ff_collab", name=name, arguments=json.dumps(args))
        else:
            item = dict(type="message", role="assistant", id="msg_end", status="completed",
                        content=[dict(type="output_text",text="Done",annotations=[])])
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        res = dict(id=f"resp_{idx}", object="response", model=body["model"], status="completed",output=[item])
        for event in [dict(type="response.created",response=dict(res, status="in_progress",output=[])),
                      dict(type="response.output_item.done",output_index=0,item=item),
                      dict(type="response.completed",response=res)]:
            self.wfile.write(("data: "+json.dumps(event)+"\n\n").encode())


def rpc_probe(project, root, dll, port, grant, args, calls, policy):
    exe = os.environ.get("CODEX_TEST_EXE","codex")
    home = Path(tempfile.mkdtemp(prefix="home-"+policy,dir=root.parent))
    env = {k:v for k,v in os.environ.items() if not k.startswith(("FF_", "OPENAI_", "CODEX_"))}
    env.update(CODEX_HOME=str(home),FF_P0_WINDOW_GRANT=grant,NO_PROXY="127.0.0.1,localhost",
               HTTPS_PROXY="http://127.0.0.1:1",HTTP_PROXY="http://127.0.0.1:1")
    mcp = next(x for x in args if x.startswith("mcp_servers.ff_collab="))
    # Keep the actual launch policy and grant forwarding. Substitute the isolated host and port only.
    entry = [str(dll), "workbench-mcp", str(root), "--notify-port", str(port)]
    cfg = 'mcp_servers.ff_collab={command="dotnet",args='+json.dumps(entry)+', env_vars = '+mcp.split("env_vars = ",1)[1]
    with ThreadingHTTPServer(("127.0.0.1",0),Responses) as server:
        server.calls, server.index, server.results = calls, 0, {}
        threading.Thread(target=server.serve_forever,daemon=True).start()
        url=f"http://127.0.0.1:{server.server_port}/v1"
        command=[exe,"app-server","--listen","stdio://","-c",cfg,"-c",'model_provider="fixture"',
                 "-c",'model_providers.fixture={name="fixture",base_url="'+url+'",wire_api="responses",requires_openai_auth=false}',
                 "-c","features.tool_search=false","-c","analytics.enabled=false","-c","check_for_update_on_startup=false",
                 "-c",next(x for x in args if x.startswith("approval_policy="))]
        with subprocess.Popen(command, cwd=project, env=env,stdin=subprocess.PIPE,stdout=subprocess.PIPE,
                              stderr=subprocess.DEVNULL,text=True,encoding="utf8") as child:
            lines=queue.Queue()
            def pump():
                for line in child.stdout:
                    lines.put(json.loads(line))
                lines.put(None)
            threading.Thread(target=pump,daemon=True).start()
            def send(**message):
                child.stdin.write(json.dumps(dict(jsonrpc="2.0",**message))+"\n")
                child.stdin.flush()
            ready=set()
            def wait(key):
                deadline=time.monotonic()+90
                while True:
                    x=lines.get(timeout=max(.1,deadline-time.monotonic()))
                    assert x, "unexpected app-server exit"
                    if x.get("method")=="mcpServer/startupStatus/updated" and x["params"]["name"]=="ff_collab":
                        if x["params"]["status"]=="ready":
                            ready.add(x["params"]["threadId"])
                        assert x["params"]["status"]!="failed"
                    if "id" in x and "method" in x:
                        raise AssertionError(("unexpected outer approval", x["method"]))
                    if x.get("id")==key or x.get("method")==key:
                        assert "error" not in x, str(x.get("error"))[:240]
                        return x.get("result",x.get("params"))
                    if x.get("method")=="error":
                        print("server error",str(x["params"]["error"].get("message"))[:200],flush=True)
            try:
                send(id=1,method="initialize",params=dict(clientInfo=dict(name="gateway_test",title="Gateway",version="1"),
                                                         capabilities=dict(experimentalApi=True)))
                print(wait(1)["userAgent"][:70], flush=True)
                send(method="initialized",params={})
                params=dict(model="gpt-5.4",modelProvider="fixture",cwd=str(project),sandbox="workspace-write",ephemeral=True)
                send(id=2,method="thread/start",params=dict(params,approvalsReviewer="auto_review"))
                review=wait(2)
                assert review["approvalsReviewer"]=="auto_review"
                print("thread/start reviewer",review.get("approvalsReviewer"),flush=True)
                send(id=3,method="thread/start",params=dict(params,approvalsReviewer="user"))
                thread=wait(3)
                print("policy",thread["approvalPolicy"],thread.get("approvalsReviewer"),flush=True)
                assert thread["approvalPolicy"]==policy and thread["approvalsReviewer"]=="user"
                while thread["thread"]["id"] not in ready:
                    wait("mcpServer/startupStatus/updated")
                send(id=4,method="turn/start",params=dict(threadId=thread["thread"]["id"],
                                                          input=[dict(type="text",text="Run local fixture",text_elements=[])]))
                wait(4)
                turn=wait("turn/completed")["turn"]
                print("turn",turn["status"],"requests",server.index,flush=True)
                assert turn["status"]=="completed"
                return [server.results.get(f"call_{i}","") for i in range(len(calls))]
            finally:
                child.stdin.close()
                try:
                    child.wait(8)
                except subprocess.TimeoutExpired:
                    child.terminate()
                server.shutdown()

def run(exe, tmp):
    fixture=tmp/"launch"
    fixture.mkdir()
    rows=launches(exe,fixture)
    verify(rows)
    project, state = tmp/"project",tmp/"state"
    project.mkdir()
    with host(exe,state,project,startup_timeout=60) as base, closing(sqlite3.connect(state/"workbench.sqlite")) as db:
        topic=status(http(base,"/api/topics",dict(name="Test",project=str(project))))["id"]
        first,key=agent(db,topic,project,"one")
        second,other=agent(db,topic,project,"two")
        db.commit()
        view,stream=page(base)
        def api(route, body=None, method=None, expected=200):
            return status(http(base,route,body,method,timeout=45,**view),expected)
        plugin="/api/plugins/"+PLUGIN
        ops=plugin+"/operations"
        target=dict(pluginId=PLUGIN,server="plugin-fixture-mcp",tool="inspect")
        def denied(token):
            for tool,data in [("list_plugin_tools",dict(pluginId=PLUGIN)),("call_plugin_tool",dict(target,arguments={}))]:
                status(http(base,"/api/agent/commands/"+tool,data,**{"X-FF-Window-Grant":token}),403)
        def policy(enabled):
            data=api(ops+"/discover",dict(project=str(project)))
            api(ops,dict(project=str(project),version=data["version"],enabled=enabled,
                         changes=[dict(server=target["server"],tool="inspect",allow=True)] if enabled else []),"PUT",204)
        with stream:
            preview=status(multipart(base,"/api/plugins/preview",view,{},make_zip(manifest_edit=basic),"legacy.zip",metadata_part=False))
            binding=dict(scope="global",projectPath=None,enabled=True,secrets={},environment={"TARGET_REPO":"sandbox"},allowedWindows=[first])
            api("/api/plugins/install",dict(previewId=preview["previewId"],binding=binding))
            denied(other)
            print("PASS ungranted window HTTP 403",flush=True)
            for index,mode in enumerate(["never","on-request"]):
                policy(False)
                row=next(r for r in rows if r["engineName"]=="codex" and r["explicitPolicy"]==("never" if not index else "auto"))
                calls=[("list_plugin_tools",dict(pluginId=PLUGIN)),
                       ("request_user_confirmation",dict(kind="approval",title="Fixture "+mode,summary="isolated test")),
                       ("action_plan",dict(requestId="test-plan-"+mode,steps=[dict(tool="list_windows"),dict(tool="list_schedules")])),
                       ("action_plan",dict(requestId="test-plan-"+mode,planId="previous")),
                       ("call_plugin_tool",dict(target,arguments=dict(index=index)))]
                if mode=="never":
                    calls.extend([("collab_call",dict(command=k,args={})) for k in ["finish_topic","kb_write"]])
                def check(actions,tag):
                    result=rpc_probe(project,state,exe,urlsplit(base).port,key,row["platformArgs"],actions,tag)
                    for (tool,inputs),response in zip(actions,result):
                        print(inputs.get("command",tool),response[:105].replace(key,"***"),flush=True)
                    return result
                result=check(calls,mode)
                tools, request, preview, plan, pending = map(json.loads,result[:5])
                assert any(t["name"]=="inspect" for t in tools["tools"])
                assert request["status"]=="pending" and preview["planId"]
                assert plan["status"]=="awaiting_user" and pending["status"]=="awaiting_user"
                cards={request["id"],plan["confirmationId"],pending["confirmationId"]}
                assert len(cards)==3
                for card in cards:
                    assert db.execute("select status from user_confirmations where id=?",(card,)).fetchone()==("pending",)
                print("PASS three separate pending cards",mode)
                for response in result[5:]:
                    assert "requires approval" in response and "never" in response
                policy(True)
                response=check([("call_plugin_tool",dict(target,arguments=dict(index=index+10)))],mode)[0]
                assert json.loads(response)["structuredContent"]["project"]=="sandbox"
                print("PASS saved tool grant",mode)
            revision=api("/api/plugins")["plugins"][0]["revision"]
            api(plugin+"/bindings",dict(revision=revision,binding=dict(binding,allowedWindows=[second])),"PUT")
            denied(key)
            print("PASS revoked window HTTP 403")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-codex-") as root:
        run(Path(sys.argv[1]).resolve(),Path(root))
