"""Test a native session across both terminal modes through the workbench HTTP entry points."""
from contextlib import closing
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import os
import re
import socket
import base64
import hashlib
import json
import struct
from urllib.parse import urlsplit
from check_unix_pty import read_frame
import sqlite3
import subprocess
import sys
import tempfile
import time
from unittest.mock import patch
from uuid import uuid4
from check_workbench import host, http, prepare_windows_test_process


def send_keys(base, route, data, delay=0, cols=None, dwell=1, through=None):
    url = urlsplit(base)
    key = base64.b64encode(os.urandom(16)).decode()
    chunks = (data,) if isinstance(data,bytes) else data
    with socket.create_connection((url.hostname,url.port),timeout=5) as ws, ws.makefile("rb") as reader:
        ws.sendall((f"GET /api/{route}/terminal HTTP/1.1\r\nHost: {url.netloc}\r\nOrigin: {base}\r\n"
                    f"Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: {key}\r\n"
                    "Sec-WebSocket-Version: 13\r\n\r\n").encode())
        assert b"101" in reader.readline()
        while reader.readline().strip(): pass
        def send_frame(opcode,chunk):
            mask = os.urandom(4)
            encoded = bytes(value ^ mask[i % 4] for i,value in enumerate(chunk))
            size = bytes([128 | len(chunk)]) if len(chunk) < 126 else b"\xfe" + struct.pack(">H",len(chunk))
            ws.sendall(bytes([0x80|opcode]) + size + mask + encoded)
        if cols:
            send_frame(1,json.dumps({"type":"resize","cols":cols,"rows":30}).encode())
            time.sleep(.1)
        for chunk in chunks:
            send_frame(2,chunk)
            if delay: time.sleep(delay)
        # A disconnect cancels the host's chunked input write. Drain the replay
        # and keep the socket open long enough for the private ConPTY write.
        deadline = time.monotonic() + max(dwell, sum(map(len,chunks))/400)
        output=bytearray()
        try:
            while (remaining := deadline - time.monotonic()) > 0:
                ws.settimeout(remaining)
                opcode, frame = read_frame(reader)
                if opcode == 8: break
                # TerminalSocket sends the revision header as the first fragment.
                if opcode == 0:
                    output.extend(frame)
                    if through and through in output: break
        except (socket.timeout, TimeoutError, EOFError):
            pass
        return output


def verify(exe, case, fixture_dir=None):
    prepare_windows_test_process()
    project, root = case / "project", case / "state"
    project.mkdir()
    fixture_dir=fixture_dir or case
    agy = fixture_dir / "agy.exe"
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework/v4.0.30319/csc.exe"
    subprocess.run([compiler, "/nologo", "/r:System.Web.Extensions.dll", "/out:" + str(agy),
                    Path(__file__).with_name("AntigravityEngineFixture.cs")], check=True)
    model_probe=subprocess.run([agy,"models"],cwd=project,capture_output=True,timeout=10)
    assert model_probe.returncode==0, ("fixture executable",model_probe.returncode)
    screenshots=os.environ.get("FF_PHASE2_SHOTS")
    phase2="--phase2" in sys.argv
    phase3="--phase3" in sys.argv
    fixture=fixture_dir / "FF.TopicTerminalFixture.exe"
    codex_home=case/"codex-profile"
    if screenshots:
        codex_home.mkdir()
        subprocess.run([compiler,"/nologo","/main:TopicTerminalFixture","/out:"+str(fixture),
                        Path(__file__).with_name("TopicTerminalFixture.cs"),Path(__file__).with_name("WorkbenchEngineFixture.cs")],check=True)
    flag = project / "platform.fixture"
    flag.touch()
    with patch.dict(os.environ, FF_ANTIGRAVITY_EXE=str(agy), FF_TEST_AGY_QUOTA=str(case / "usage"),
                    **({"FF_CODEX_EXE":str(fixture),"CODEX_HOME":str(codex_home)} if screenshots else {}),
                    **({"FF_PLATFORM_FIRST_BYTE_TIMEOUT_MS":"700","FF_PLATFORM_IDLE_TIMEOUT_MS":"1550"} if phase2 else {})), host(exe, root, project) as base:
        def api(path, payload=None, method=None):
            status, data = http(base, "/api/" + path, payload, method=method, timeout=60)
            assert status < 300, (path, status, data)
            return data
        caps = api("engines/capabilities")
        assert caps["dsh"]["defaultTerminalMode"] == "platform" and not caps["dsh"]["supportsNativeTerminal"]
        assert not caps["cursor"]["supportsPlatformTerminal"] and caps["codebuddy"]["supportsPlatformTerminal"]
        assert all(profile["defaultTerminalMode"]=="platform" for engine,profile in caps.items() if engine!="cursor")
        topic = api("topics", {"project":str(project), "name":"隔离终端"})["id"]
        create = {"topic":topic,"name":"ACP fixture","engine":"antigravity","newSession":True}
        window = api("windows", create)
        wid = window["id"]
        route = "windows/" + wid
        def view():
            return next(w for w in api("state")["windows"] if w["agent"]["id"] == wid)
        def wait(check, allow_fallback=False):
            deadline=time.monotonic()+18
            while time.monotonic()<deadline:
                snapshot=view()
                if check(snapshot): return snapshot
                if not allow_fallback and snapshot.get("exitCode") is not None: break
                time.sleep(.15)
            url=urlsplit(base)
            key=base64.b64encode(os.urandom(16)).decode()
            output=bytearray()
            with socket.create_connection((url.hostname,url.port),timeout=2) as ws, ws.makefile("rb") as reader:
                ws.sendall((f"GET /api/{route}/terminal HTTP/1.1\r\nHost: {url.netloc}\r\nOrigin: {base}\r\n"
                            f"Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: {key}\r\n"
                            "Sec-WebSocket-Version: 13\r\n\r\n").encode())
                if b"101" in reader.readline():
                    while reader.readline().strip(): pass
                    try:
                        end=time.monotonic()+4
                        while len(output)<45000 and (remaining:=end-time.monotonic())>0:
                            ws.settimeout(remaining)
                            op,frame=read_frame(reader)
                            if op==8: break
                            output.extend(frame)
                    except (socket.timeout,TimeoutError,EOFError,ConnectionResetError): pass
            raise AssertionError((snapshot.get("activity"),snapshot.get("exitCode"),snapshot.get("wakeError"),list(p.name for p in project.glob("*.fixture")),output.decode(errors="replace")[-1200:]))
        first=wait(lambda w:w["activity"]=="idle")
        session=first["agent"]["session"]
        assert session
        generation=first["terminal"]
        assert first["effectiveTerminalMode"]=="platform"
        assert "以上为历史对话".encode() not in send_keys(base,route,())
        bridge = json.loads((project/"acp-servers.fixture").read_text(encoding="utf-8"))
        assert bridge["name"]=="ff_collab" and "workbench-mcp" in bridge["args"]
        assert bridge["env"]=={"FF_P0_WINDOW_GRANT":True,"FF_AGENT_PORT":True} and bridge["launchEnvironmentCleared"]
        config={"name":"ACP fixture","terminalMode":"platform"}
        api(route+"/config",{**config,"updateModel":True,"model":"fixture-large","effort":"high"},"PUT")
        updated=view()
        assert updated["terminal"]==generation and updated["agent"]["model"]=="fixture-large" and updated["agent"]["effort"]=="high", updated
        api(route+"/config",{**config,"sessionMode":"new"},"PUT")
        second=view()["agent"]["session"]
        assert second!=session and view()["terminal"]==generation
        from urllib.parse import urlencode
        history=api("sessions/antigravity?"+urlencode({"project":str(project),"includeBound":"true"}))
        assert any(s["id"]==session and not s["mayBeInUse"] for s in history), (history, list(project.glob("*.agy-history")))
        api(route+"/config",{**config,"sessionMode":"resume","sessionId":session},"PUT")
        assert view()["agent"]["session"]==session and view()["terminal"]==generation
        replay=send_keys(base,route,()).decode(errors="replace")
        assert all(word in replay for word in ("REPLAY_QUESTION_04","REPLAY_ANSWER_12","REPLAY_BODY","REPLAY_CURRENT_BODY",
            "PRESERVED_PLAIN_TEXT","已折叠更早历史","以上为历史对话")), replay[-1400:]
        assert all(word not in replay for word in ("这是工作台绑定的会话","HIDDEN_HINT","HIDDEN_DOCUMENT","HIDDEN_ATTACHMENT","FROM_AGENT","REPLY_POLICY")), replay[-1400:]
        def replay_inputs():
            entries=api(route+"/platform-transcript")["entries"]
            return {item["text"]:item for row in entries if (item:=row.get("input"))}
        wait(lambda _: "REPLAY_BODY" in replay_inputs())
        recorded=replay_inputs()
        assert recorded["REPLAY_BODY"]["sender"]=="Fixture Sender", recorded
        current=recorded["REPLAY_CURRENT_BODY"]
        assert current["sender"]=="Fixture Sender" and current["shortId"]=="1234abcd", current
        assert current["attachments"]==1 and current["hasDocument"], current
        assert "REPLAY_QUESTION_11 | RETURN_HINT: PRESERVED_PLAIN_TEXT" in recorded, recorded
        assert "REPLAY_QUESTION_02" not in replay and view()["workingSince"] is None and not view()["inbox"]
        assert "已折叠思考 · 调用 1 次工具" in replay and "HISTORY_TRACE_THOUGHT" not in replay and "HISTORY_TRACE_TOOL" not in replay
        send_keys(base,route,("/session "+second+"\r").encode())
        assert wait(lambda w:w["agent"]["session"]==second)["terminal"]==generation
        api(route+"/config",{**config,"sessionMode":"resume","sessionId":session},"PUT")
        handshakes=project/"acp-handshakes.fixture"
        prior=len(handshakes.read_text().splitlines())
        other=api("windows",{**create,"name":"第二个同引擎窗口"})["id"]
        def peer():
            return next(w for w in api("state")["windows"] if w["agent"]["id"]==other)
        wait(lambda _:peer()["activity"]=="idle")
        assert len(handshakes.read_text().splitlines())==prior+1, "successful cached probe must skip the extra handshake"
        occupied=peer()["agent"]["session"]
        assert occupied and occupied!=session
        status,_=http(base,"/api/"+route+"/config",{**config,"sessionMode":"resume","sessionId":occupied},method="PUT")
        assert status==409 and peer()["agent"]["session"]==occupied and view()["agent"]["session"]==session
        send_keys(base,route,b"/model fixture-large\r")
        updated=wait(lambda w:w["agent"]["model"]=="fixture-large")
        assert updated["agent"]["sessionModel"]=="Large" and updated["terminal"]==generation
        send_keys(base,route,b"/effort high\r")
        assert wait(lambda w:w["agent"]["effort"]=="high")["terminal"]==generation
        assert peer()["agent"]["model"]=="fixture-small"
        assert peer()["agent"]["effort"]=="low"
        api("windows/"+other+"/stop",{})
        post=api("topics/"+topic+"/chat",{"text":"platform smoke","targets":[wid]})
        with closing(sqlite3.connect(root/"workbench.sqlite")) as db:
            wait(lambda w:db.execute("SELECT COUNT(*) FROM inbox WHERE target=? AND state='delivered'",(wid,)).fetchone()[0]==1)
        smoke=(project/"turns.fixture").read_text(encoding="utf-8")
        assert smoke.count("platform smoke")==1
        first_prompt=json.loads(smoke.splitlines()[0])["prompt"][0]["text"]
        assert "collab_read" in first_prompt and "send_local_message" in first_prompt
        assert "send_to_agent" in first_prompt and "MCP 不可用时" in first_prompt
        assert "GROUP_REPLY: 优先使用 ff_collab" in first_prompt
        turns = project/"turns.fixture"
        before = len(turns.read_text(encoding="utf-8").splitlines())
        multiline = "\n".join(f'第 {n:02d} 行 "quoted" \'value\' @tag /literal' for n in range(1,51))
        preview=send_keys(base,route,(b"\x1b",b"[",b"20",b"0~"+(multiline+"\x1b[201~").encode()),delay=.012)
        label=f"[50行·{len(multiline.replace(chr(10),''))}字]".encode()
        assert label in preview, preview[-800:].decode(errors="replace")
        assert len(turns.read_text(encoding="utf-8").splitlines())==before, "paste submitted before Enter"
        send_keys(base,route,b"\x1b[D!\r")
        wait(lambda _:len(turns.read_text(encoding="utf-8").splitlines())>before)
        lines = turns.read_text(encoding="utf-8").splitlines()
        assert len(lines)==before+1 and json.loads(lines[-1])["prompt"][0]["text"]==multiline[:-1]+"!"+multiline[-1], lines[-1][-220:]
        assert view()["terminal"]==generation
        send_keys(base,route,b"keyboard-approval-fixture\r")
        wait(lambda w:w["activity"]=="waiting")
        approval=send_keys(base,route,b"ny\x7f\x7fy\r")
        response=project/"approval-response.fixture"
        wait(lambda _:response.exists() and response.stat().st_size>0)
        assert json.loads(response.read_text(encoding="utf-8"))["result"]["outcome"]=={"outcome":"selected","optionId":"once"}
        # Windows VT may encode the cursor motion instead of repeating the literal backspace.
        assert b"ny" in approval and (b"\b" in approval or b"\x1b[" in approval), repr(approval[-1000:])
        with ThreadPoolExecutor(max_workers=1) as runner:
            capture=runner.submit(send_keys,base,route,b"trace-display-fixture\r",cols=60,dwell=15,through=b"TRACE_FIXTURE_ANSWER")
            thought=wait(lambda w:(w.get("platformStatus") or {}).get("phase")=="thinking")
            assert thought["platformStatus"]["used"]==164800 and "核对终端" in thought["platformStatus"]["detail"]
            tool=wait(lambda w:(w.get("platformStatus") or {}).get("phase")=="tool")
            assert tool["platformStatus"]["toolCount"]>=1
            trace=capture.result().decode(errors="replace")
        chunk=trace[trace.index("trace-display-fixture"):]
        assert "TRACE_FIXTURE_ANSWER" in chunk and "项失败 · 检查返回值 · 权限不足" in chunk, chunk[-1600:]
        assert "\x1b[31m" in chunk and "返回内容-1" not in chunk
        assert "思考中" not in chunk and "工具调用中" not in chunk, chunk[-1500:]
        assert not re.search(r"\x1b\[\d+;\d+r",trace) and "ACP fixture · antigravity" not in trace
        expanded=send_keys(base,route,b"\x0f").decode(errors="replace")
        assert all(word in expanded for word in ("执行详情","第一句话","fixture-1","返回内容-1","权限不足")), expanded[-1400:]
        command_trace=send_keys(base,route,b"/trace\r").decode(errors="replace")
        assert command_trace.count("执行详情")>expanded.count("执行详情"), command_trace[-1400:]
        api(route+"/stop",{})
        assert view()["agent"]["model"]=="fixture-large"
        api(route+"/start",{})
        restarted=wait(lambda w:w["activity"]=="idle")
        assert restarted["agent"]["session"]==session and restarted["agent"]["model"]=="fixture-large"
        assert restarted["agent"]["sessionModel"]=="Large"
        assert restarted["agent"]["effort"]=="high"
        api(route+"/config",{**config,"terminalMode":"native"},"PUT")
        assert view()["effectiveTerminalMode"]=="native" and view()["agent"]["session"]==session
        flag.unlink()
        api(route+"/config",config,"PUT")
        downgraded=wait(lambda w:w["effectiveTerminalMode"]=="native" and w["terminalFallbackReason"],allow_fallback=True)
        assert downgraded["effectiveTerminalMode"]=="native" and downgraded["terminalFallbackReason"]
        api(route+"/config",{**config,"retryPlatform":True},"PUT")
        assert "协议握手" in view()["terminalFallbackReason"]
        flag.touch()
        api(route+"/config",{**config,"retryPlatform":True},"PUT")
        assert wait(lambda w:w["activity"]=="idle")["effectiveTerminalMode"]=="platform"
        assert view()["agent"]["session"]==session
        print("PASS",base,"ACP grants and history, one-window model sync across restart, 60-column display, Ctrl+O, /trace and approval editing")
        if screenshots:
            codex=api("windows",{"topic":topic,"name":"协作设置测试","engine":"codex","newSession":True,"terminalMode":"native"})
            with closing(sqlite3.connect(codex_home/"state_5.sqlite")) as index:
                index.execute("CREATE TABLE threads (id TEXT PRIMARY KEY, model TEXT, rollout_path TEXT)")
                index.execute("INSERT INTO threads VALUES (?, 'fixture-observed', NULL)",(codex["session"],))
                index.commit()
            def native():
                return next(w["agent"] for w in api("state")["windows"] if w["agent"]["id"]==codex["id"])
            wait(lambda _:native()["model"]=="fixture-observed")
            assert native()["sessionModel"]=="fixture-observed" and view()["agent"]["model"]=="fixture-large"
            api("topics/"+topic+"/leader",{"windowId":codex["id"]},"PUT")
            script="check_platform_rich_ui.cjs" if phase3 else "check_platform_phase2_ui.cjs" if phase2 else "check_platform_terminal_ui.cjs"
            browser_env=None
            if phase2:
                grant=uuid4().hex+uuid4().hex
                with closing(sqlite3.connect(root/"workbench.sqlite")) as db:
                    db.execute("UPDATE windows SET grant_hash=? WHERE id=?",(hashlib.sha256(grant.encode()).hexdigest().upper(),codex["id"]))
                    db.execute("UPDATE windows SET auto_receive=0 WHERE id=?",(wid,))
                    db.commit()
                    def command(*args,check=True):
                        entry = ["dotnet", exe] if exe.suffix==".dll" else [exe]
                        return subprocess.run([*entry,"agent","send-to-agent",*args], text=True,encoding="utf-8",capture_output=True,
                            env=dict(os.environ,FF_P0_WINDOW_GRANT=grant,FF_AGENT_PORT=str(urlsplit(base).port)),check=check,timeout=20)
                    for prefix in (8,32):
                        pending=json.loads(command("--target",wid,"--message",f"cancel fixture {prefix}").stdout)["id"]
                        assert json.loads(command("--cancel",pending[:prefix].upper()).stdout)=={"id":pending,"status":"cancelled"}
                        assert db.execute("SELECT state,acknowledged FROM inbox WHERE id=?",(pending,)).fetchone()==("cancelled",1)
                        assert command("--cancel",pending[:prefix],check=False).returncode!=0
                    db.execute("UPDATE windows SET auto_receive=1 WHERE id=?",(wid,))
                    db.commit()
                print("PASS shipped CLI retracts own pending messages using short and complete IDs")
                browser_env=dict(os.environ,FF_PHASE2_PEER_GRANT=grant)
            subprocess.run(["node",Path(__file__).with_name(script),base,wid,codex["id"],
                            screenshots,root/"workbench.sqlite"],
                           check=True,timeout=150,env=browser_env)
            if phase3:
                for i in range(42):
                    api("topics/"+topic+"/chat",{"text":f"transcript ring {i:02}","targets":[wid]})
                def tail_received(_):
                    entries=api(route+"/platform-transcript")["entries"]
                    return any((entry.get("input") or {}).get("text")=="transcript ring 41" and not entry["inProgress"] for entry in entries)
                wait(tail_received)
                turns=[entry for entry in api(route+"/platform-transcript")["entries"] if entry["kind"]=="turn"]
                assert len(turns)==40 and turns[0]["input"]["text"]=="transcript ring 02", turns[:2]
                print("PASS pane transcript ring keeps the latest 40 turns")
            api("windows/"+codex["id"]+"/stop",{})
            assert native()["model"]=="fixture-observed"
        api(route+"/stop",{})


if __name__=="__main__":
    exe=Path(sys.argv[1]).resolve()
    # The browser's draft attachment is stored inside the writable project under the Windows sandbox.
    fixtures=Path(__file__).resolve().parents[1]/"bin" if any(mode in sys.argv for mode in ("--phase2","--phase3")) else None
    if fixtures is not None: fixtures.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=fixtures,prefix="platform-test-") as tmp, \
         tempfile.TemporaryDirectory(prefix="ff-terminal-fixtures-") as programs:
        verify(exe,Path(tmp),Path(programs))
