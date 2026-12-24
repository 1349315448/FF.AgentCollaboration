"""Exercise the installed dsh ACP process against an isolated workbench and model."""
from contextlib import closing, contextmanager, ExitStack
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import queue
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from unittest.mock import patch
from urllib.parse import urlencode
from urllib.parse import urlsplit
from uuid import uuid4

from check_workbench import host, http


def mcp_response(request, transport):
    method = request["method"]
    response = {"jsonrpc": "2.0", "id": request["id"]}
    if method == "initialize":
        response["result"] = {"protocolVersion": request["params"]["protocolVersion"], "capabilities": {"tools": {}},
                              "serverInfo": {"name": "dsh fixture", "version": "1"}}
    elif method == "tools/list":
        response["result"] = {"tools": [{"name": "check", "description": "Read the fixture marker",
                                         "inputSchema": {"type": "object", "properties": {}}}]}
    elif method == "tools/call":
        response["result"] = {"content": [{"type": "text", "text": f"FF_DSH_{transport}_OK"}]}
    else:
        response["error"] = {"code": -32601, "message": "Method not found"}
    return response


def stdio():
    for line in sys.stdin:
        request = json.loads(line)
        if "id" not in request:
            continue
        if request["method"] == "tools/call":
            assert not os.environ.get("FF_P0_WINDOW_GRANT")
            assert os.environ["FF_DSH_MCP_TEST"] == "stdio-value"
        print(json.dumps(mcp_response(request, "STDIO")), flush=True)


@contextmanager
def mock_model_and_mcp(usage_probe=False, economy_probe=None, capture=None):
    first, proceed, finish = threading.Event(), threading.Event(), threading.Event()
    calls, errors = queue.Queue(), queue.Queue()

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def send_body(self, status, body=None, mime="application/json"):
            self.send_response(status)
            self.send_header("Content-Type", mime)
            self.send_header("Content-Length", str(len(body or b"")))
            self.end_headers()
            if body:
                self.wfile.write(body)

        def do_GET(self):
            self.send_body(405)

        def do_POST(self):
            req = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            try:
                if self.path == "/mcp":
                    assert self.headers["X-Test"] == "http-value"
                    if "id" not in req:
                        self.send_body(202)
                        return
                    self.send_body(200, json.dumps(mcp_response(req, "HTTP")).encode())
                else:
                    self.model(req)
            except Exception as error:
                errors.put(str(error))
                self.send_body(400, b'{"error":{"type":"invalid_request_error","message":"fixture failure"}}')

        def model(self, req):
            assert self.path.endswith("/messages"), self.path
            blocks = [block for message in req["messages"] for block in message["content"]
                      if isinstance(block, dict)]
            index = max(i for i, block in enumerate(blocks) if block["type"] == "text" and "MSG_ID:" in block["text"])
            envelope = blocks[index]["text"]
            if capture is not None:
                capture.append((envelope,len(req["messages"]),req["model"],len(json.dumps(req["messages"],ensure_ascii=False).encode())))
            tools = [tool["name"] for tool in req["tools"]]
            tool_results = [block for block in blocks[index+1:] if block["type"] == "tool_result"]
            since_message = json.dumps(tool_results, ensure_ascii=False)
            status, tool = "end_turn", None
            if economy_probe is not None and "usage-probe" in envelope:
                # Same synthetic lookup, deterministic model chooses whether to repeat it.
                prompt=json.dumps(req.get("system"),ensure_ascii=False)
                saving="DSH 节流已开启" in prompt
                economy_probe.append((saving,"达到 1 步" in prompt))
                if len(tool_results)<(1 if saving else 2):
                    tool=("mcp__lx-tools__check",{})
            elif usage_probe and "usage-probe" in envelope and len(tool_results)<2:
                tool=("mcp__fixture_http__check",{})
            elif "dsh-regression-first" in envelope:
                if os.environ.get("TEST_DSH_CONTROLS"):
                    assert "DSH 节流已开启" in json.dumps(req.get("system"),ensure_ascii=False), "missing economy rule"
                assert "ff_collab" in envelope and "collab_call" in envelope and "ff_agent_command" in envelope
                assert "mcp__fixture_stdio__check" in tools and "mcp__fixture_http__check" in tools, tools
                assert "ff_agent_command" in tools, tools
                assert "mcp__ff_collab__collab_call" in tools, tools
                if not tool_results:
                    first.set()
                    assert proceed.wait(80)
                    tool = ("skill", {"name": "ff-agent-collab"})
                elif len(tool_results) == 1:
                    assert "references/workbench-guide.md" in since_message and "collab_help" in since_message, since_message[:180]
                    tool = ("skill", {"name": "ff-dsh-probe"})
                elif len(tool_results) == 2:
                    assert "DSH_PROJECT_SKILL_OK" in since_message, since_message[-300:]
                    tool = ("mcp__ff_collab__collab_call", {"command": "list-windows", "args": {"detail": True}})
                elif len(tool_results) == 3:
                    result = tool_results[-1]
                    # The workbench may append an inbox reminder after the JSON array.
                    peers, _ = json.JSONDecoder().raw_decode(result["content"][0]["text"])
                    assert not result.get("is_error") and [peer["name"] for peer in peers] == ["@Same topic"], result
                    tool = ("mcp__fixture_stdio__check", {})
                elif len(tool_results) == 4:
                    assert "FF_DSH_STDIO_OK" in since_message, since_message[-350:]
                    tool = ("mcp__fixture_http__check", {})
                elif len(tool_results) == 5:
                    assert "FF_DSH_HTTP_OK" in since_message, since_message[-350:]
                    original = re.search(r"MSG_ID: ([a-f0-9]+)", envelope)[1]
                    tool = ("ff_agent_command", {"command": "send-to-agent",
                            "input": {"target": "@工作台用户", "replyTo": original, "message": "FF_DSH_WORKBENCH_REPLY"}})
                else:
                    reply = json.dumps(tool_results[-1], ensure_ascii=False)
                    assert "delivered" in reply, reply
                    calls.put("working")
                    assert finish.wait(40)
            elif "dsh-regression-failure" in envelope:
                self.send_body(401, b'{"type":"error","error":{"type":"authentication_error","message":"fixture rejected"}}')
                return
            calls.put("tool" if tool else envelope.split("MSG: ")[-1].split(" |")[0])
            chunks = []
            def event(kind, **fields):
                chunks.append(f"event: {kind}\ndata: {json.dumps(dict(type=kind, **fields))}\n\n")
            usage = {"input_tokens": 10, "output_tokens": 1}
            if usage_probe:
                usage.update(cache_read_input_tokens=30,cache_creation_input_tokens=2)
            event("message_start", message={"id": f"msg_{time.time_ns()}", "type": "message", "role": "assistant",
                  "model": req["model"], "content": [], "stop_reason": None, "stop_sequence": None, "usage": usage})
            if tool:
                name, arguments = tool
                assert name in tools, (name, tools)
                status = "tool_use"
                event("content_block_start", index=0, content_block={"type": "tool_use", "id": f"toolu_{time.time_ns()}",
                      "name": name, "input": {}})
                event("content_block_delta", index=0, delta={"type": "input_json_delta",
                      "partial_json": json.dumps(arguments)})
            else:
                event("content_block_start", index=0, content_block={"type": "text", "text": ""})
                event("content_block_delta", index=0, delta={"type": "text_delta", "text": "FF_DSH_RESPONSE"})
            event("content_block_stop", index=0)
            event("message_delta", delta={"stop_reason": status, "stop_sequence": None}, usage=usage)
            event("message_stop")
            self.send_body(200, "".join(chunks).encode(), "text/event-stream")

    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        runner = threading.Thread(target=server.serve_forever, daemon=True)
        runner.start()
        try:
            yield f"http://127.0.0.1:{server.server_port}", first, proceed, finish, calls, errors
        finally:
            proceed.set()
            finish.set()
            server.shutdown()
            runner.join()


def new_native_session(dsh, project):
    with subprocess.Popen([dsh, "--profile", "acp"], cwd=project, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8") as child:
        def rpc(id, method, params):
            child.stdin.write(json.dumps({"jsonrpc": "2.0", "id": id, "method": method, "params": params}) + "\n")
            child.stdin.flush()
            for line in child.stdout:
                packet = json.loads(line)
                if packet.get("id") == id:
                    assert "error" not in packet, packet
                    return packet["result"]
            raise AssertionError(f"dsh exited during {method}")
        rpc(1, "initialize", {"protocolVersion": 1, "clientCapabilities": {}})
        session = rpc(2, "session/new", {"cwd": str(project), "mcpServers": []})["sessionId"]
        rpc(3, "session/close", {"sessionId": session})
        child.stdin.close()
        child.wait(timeout=15)
        return session


def verify(exe, case, dsh, pipes=False, recall=False):
    captured=[] if recall else None
    project = case / "project"
    project.mkdir()
    root = case / "state"
    with patch.dict(os.environ, TEST_DSH_CONTROLS="yes" if pipes else ""), mock_model_and_mcp(capture=captured) as (model, first, proceed, finish, calls, errors), patch.dict(os.environ, {
            "FF_DSH_EXE": dsh, "DSH_HOME": str(case / "dsh"), "DSH_AGENTS_HOME": str(case / "agents"),
            "DSH_BUNDLED_SKILL_DIR": "", "DEEPSEEK_BASE_URL": model, "DEEPSEEK_API_KEY": "dsh-test-key",
            "DSH_TELEMETRY_MODE": "DISABLED", "TEMP": str(case), "TMP": str(case)}), host(exe, root, project, startup_timeout=60) as url, ExitStack() as cleanup:
        def request(route, body=None, method=None, **options):
            status, data = http(url, "/api/" + route, body, method, **options)
            assert 200 <= status < 300, (route, status, data)
            return data

        topic = request("topics", {"name": "dsh regression", "project": str(project)})["id"]
        catalog = request("models/dsh?" + urlencode({"project":str(project)}))
        assert any(model["id"] == "deepseek-flash" and "max" in model["efforts"] for model in catalog), catalog
        quota = request("quota/dsh?" + urlencode({"project":str(project)}))
        assert not quota["supported"] and quota.get("credits") is None, quota
        other_topic = request("topics", {"name": "other topic", "project": str(project)})["id"]
        db = cleanup.enter_context(closing(sqlite3.connect(root / "workbench.sqlite", timeout=8)))
        for name, topic_id in (("Same topic", topic), ("Other topic", other_topic)):
            db.execute("INSERT INTO windows(id,name,engine,project,topic_id) VALUES(?,?,'codex',?,?)",
                       (uuid4().hex,name,str(project),topic_id))
        db.commit()
        config = request("managed-mcps")
        assert config["compatibility"]["dsh"] == ["stdio", "http"], config["compatibility"]["dsh"]
        request("managed-mcps", {"name": "fixture_stdio", "command": sys.executable, "engines": ["dsh"],
                                "args": [str(Path(__file__).resolve()), "--stdio"],
                                "env": {"FF_DSH_MCP_TEST": "stdio-value"}})
        request("managed-mcps", {"name": "fixture_http", "transport": "http", "url": model + "/mcp",
                                "engines": ["dsh"], "headers": {"X-Test": "http-value"}})
        request("managed-skills", {"content": "---\nname: ff-dsh-probe\ndescription: dsh test skill\n---\nDSH_PROJECT_SKILL_OK",
                                  "scope": "project", "projectPath": str(project), "engines": ["dsh"], "enabled": True})
        assert (project / ".dsh/skills/ff-dsh-probe/SKILL.md").is_file()
        skills = request("managed-skills?" + urlencode({"project": str(project)}))
        assert "dsh" in skills["engines"] and any(item["name"] == "ff-dsh-probe" for item in skills["managed"])
        if pipes:
            # Some Windows agents cannot create a usable ConPTY. Keep the
            # actual workbench API, ACP process and model, and offer by DB.
            id, grant = uuid4().hex, uuid4().hex
            session = new_native_session(dsh, project)
            db.execute("""INSERT INTO windows(id,name,engine,project,session,grant_hash,online,topic_id,auto_receive,receive_mode)
                         VALUES(?,?,?,?,?,?,1,?,1,'queued')""",
                       (id,"dsh fixture","dsh",str(project),session,hashlib.sha256(grant.encode()).hexdigest().upper(),topic))
            db.commit()
            fixture=case/"launch"
            fixture.mkdir()
            shutil.copyfile(Path(__file__).with_name("DshLaunchFixture.cs"),fixture/"Program.cs")
            (fixture/"launch.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup></Project>')
            subprocess.run(["dotnet","build","-m:1","-v:q","-p:NuGetAudit=false"],cwd=fixture,check=True)
            launch=json.loads(subprocess.check_output(["dotnet",fixture/"bin/Debug/net10.0/launch.dll",exe.with_suffix(".dll"),
                id,project,session,topic,root],text=True,encoding="utf8"))
            (root/"dsh-controls").mkdir(exist_ok=True)
            (root/"dsh-controls"/(id+".json")).write_text('{"mode":"economy","steps":8}')
            print("PASS DeepSeekEngine.PrepareTerminal → dsh-pane environment",flush=True)
            env = dict(os.environ, FF_AGENT_PORT=str(urlsplit(url).port), FF_P0_WINDOW_GRANT=grant,
                       DSH_BUNDLED_SKILL_DIR=str(exe.parent / "plugins/skills"), **launch["env"],
                       PATH=str(exe.parent) + os.pathsep + os.environ["PATH"],
                       FF_DSH_MCP_SERVERS=json.dumps([
                           {"name":"ff_collab","command":shutil.which("dotnet") if exe.suffix==".dll" else str(exe),
                            "args":([str(exe)] if exe.suffix==".dll" else [])+
                                ["workbench-mcp",str(root),"--notify-port",str(urlsplit(url).port)],"env":[]},
                           {"name": "fixture_stdio", "command": sys.executable,
                            "args": [str(Path(__file__).resolve()), "--stdio"],
                            "env": [{"name": "FF_DSH_MCP_TEST", "value": "stdio-value"},
                                    {"name": "FF_P0_WINDOW_GRANT", "value": ""}]},
                           {"name": "fixture_http", "type": "http", "url": model + "/mcp",
                            "headers": [{"name": "X-Test", "value": "http-value"}]}]))
            entry = ["dotnet", exe] if exe.suffix == ".dll" else [exe]
            def pane():
                log = cleanup.enter_context((case / "pane.log").open("ab"))
                child = cleanup.enter_context(subprocess.Popen([*entry,*launch["command"]], cwd=project, env=env,
                                               stdin=subprocess.PIPE, stdout=log, stderr=log))
                def stop():
                    proceed.set()
                    finish.set()
                    if child.poll() is None:
                        child.stdin.close()
                        try:
                            child.wait(timeout=10)
                        except subprocess.TimeoutExpired:
                            if os.name == "nt":
                                subprocess.run(["taskkill","/pid",str(child.pid),"/t","/f"], capture_output=True, timeout=10)
                            else:
                                child.kill()
                            child.wait(timeout=10)
                cleanup.callback(stop)
                return child
            child = pane()
            def output():
                return (case / "pane.log").read_text(encoding="utf-8", errors="replace")
            def wait_output(marker, offset=0, timeout=20):
                deadline = time.monotonic() + timeout
                while time.monotonic() < deadline:
                    if marker in output()[offset:]:
                        return
                    assert child.poll() is None, output()[-1800:]
                    time.sleep(.05)
                raise AssertionError((marker, output()[offset:][-1800:]))
            def enter(line):
                child.stdin.write((line + "\n").encode())
                child.stdin.flush()
            wait_output("\x1b[1mdsh >", timeout=155)
            if recall:
                from check_dsh_recall import scenario
                scenario(db,request,root,project,session,id,topic,grant,captured,enter,output,wait_output,errors)
                return
            for command, marker in [("/help", "/reasoning"), ("/model", "输入编号"), ("deepseek-v4-pro", "V4-Pro"),
                                    ("/effort low", "Low"), ("/approval ask", "审批 询问"), ("/thought compact", "思考显示 compact"),
                                    ("/usage", "按账户同期余额变化统计"), ("/clear", "\x1b[2J\x1b[H"), ("/model", "输入编号")]:
                offset = len(output())
                enter(command)
                wait_output(marker, offset)
                if command=="deepseek-v4-pro":
                    assert "V4-Pro" in db.execute("SELECT session_model FROM windows WHERE id=?", (id,)).fetchone()[0]
            window = {"id":id, "session":session}
        else:
            window = request("windows", {"name": "dsh fixture", "engine": "dsh", "topic": topic, "newSession": True}, timeout=85)
        route, chat = "windows/" + window["id"], "topics/" + topic + "/chat"

        def send(text):
            posted = request(chat, {"text": text, "targets": [window["id"]]})
            if pipes:
                row = next(p for p in request(chat) if p["id"] == posted["id"])
                db.execute("UPDATE inbox SET native_offer='queued', native_offered_at=? WHERE id=?",
                           (int(time.time()), row["receipts"][0]["id"]))
                db.commit()
            return posted["id"]

        def state(post):
            row = next(p for p in request(chat) if p["id"] == post)
            return row["receipts"][0]["delivery"]

        def until_state(post, expected, timeout=15):
            deadline = time.monotonic() + timeout
            while time.monotonic() < deadline:
                assert errors.empty(), errors.get_nowait()
                if state(post) == expected:
                    return
                time.sleep(0.2)
            assert state(post) == expected, (expected, state(post))

        post = send("dsh-regression-first")
        if pipes:
            assert not first.wait(.45) and state(post) == "offered", state(post)
            enter("")
        assert first.wait(40), (state(post), list(errors.queue),
                                (case/"pane.log").read_text(encoding="utf-8") if pipes else request("state")["windows"][0])
        time.sleep(36)
        assert state(post) == "writing", state(post)
        proceed.set()
        until_state(post, "delivered")
        second = send("dsh-regression-second")
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            if not errors.empty():
                raise AssertionError(errors.get_nowait())
            if calls.get(timeout=30) == "working":
                break
        else:
            raise AssertionError("native tools did not complete")
        assert state(second) in (("offered",) if pipes else ("pending","offered")), state(second)
        assert any(p["text"] == "FF_DSH_WORKBENCH_REPLY" and p["replyTo"] == post for p in request(chat))
        finish.set()
        until_state(second, "delivered", 25)
        failure = send("dsh-regression-failure")
        until_state(failure, "delivery_uncertain", 20)
        if pipes:
            child.stdin.close()
            assert child.wait(timeout=15)==0
            restart_offset = len(output())
            child = pane()
            wait_output("\x1b[1mdsh >", restart_offset, timeout=155)
        else:
            request(route + "/stop", {})
            request(route + "/start", {}, timeout=85)
            assert next(view["agent"] for view in request("state")["windows"] if view["agent"]["id"]==window["id"])["session"] == window["session"]
        until_state(send("dsh-regression-resume"), "delivered", 30)
        print("PASS dsh ACP: slow claim, early receipt, queued follow-up, Skills, native CLI list and reply, stdio/HTTP MCP, failure and resume")


if __name__ == "__main__":
    if sys.argv[1:] == ["--stdio"]:
        stdio()
    else:
        args = [arg for arg in sys.argv[1:] if arg != "--pipes"]
        executable = Path(args[0]).resolve()
        installed = args[1] if len(args) > 1 else shutil.which("dsh.cmd" if os.name == "nt" else "dsh")
        assert installed, "Install dsh or supply its executable path"
        with tempfile.TemporaryDirectory(prefix="dsh-check-", dir=executable.parent) as tmp:
            verify(executable, Path(tmp), installed, pipes="--pipes" in sys.argv)
