"""Test a native session across both terminal modes through the workbench HTTP entry points."""
from contextlib import closing
from pathlib import Path
import os
import socket
import base64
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
from check_workbench import host, http


def send_keys(base, route, data, delay=0):
    url = urlsplit(base)
    key = base64.b64encode(os.urandom(16)).decode()
    chunks = (data,) if isinstance(data,bytes) else data
    with socket.create_connection((url.hostname,url.port),timeout=5) as ws, ws.makefile("rb") as reader:
        ws.sendall((f"GET /api/{route}/terminal HTTP/1.1\r\nHost: {url.netloc}\r\nOrigin: {base}\r\n"
                    f"Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: {key}\r\n"
                    "Sec-WebSocket-Version: 13\r\n\r\n").encode())
        assert b"101" in reader.readline()
        while reader.readline().strip(): pass
        for chunk in chunks:
            mask = os.urandom(4)
            encoded = bytes(value ^ mask[i % 4] for i,value in enumerate(chunk))
            size = bytes([128 | len(chunk)]) if len(chunk) < 126 else b"\xfe" + struct.pack(">H",len(chunk))
            ws.sendall(b"\x82" + size + mask + encoded)
            if delay: time.sleep(delay)
        # A disconnect cancels the host's chunked input write. Drain the replay
        # and keep the socket open long enough for the private ConPTY write.
        deadline = time.monotonic() + max(1, sum(map(len,chunks))/400)
        output=bytearray()
        try:
            while (remaining := deadline - time.monotonic()) > 0:
                ws.settimeout(remaining)
                opcode, frame = read_frame(reader)
                if opcode == 8: break
                # TerminalSocket sends the revision header as the first fragment.
                if opcode == 0: output.extend(frame)
        except (socket.timeout, TimeoutError, EOFError):
            pass
        return output


def verify(exe, case):
    project, root = case / "project", case / "state"
    project.mkdir()
    agy = case / "agy.exe"
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework/v4.0.30319/csc.exe"
    subprocess.run([compiler, "/nologo", "/r:System.Web.Extensions.dll", "/out:" + str(agy),
                    Path(__file__).with_name("AntigravityEngineFixture.cs")], check=True)
    model_probe=subprocess.run([agy,"models"],cwd=project,capture_output=True,timeout=10)
    assert model_probe.returncode==0, ("fixture executable",model_probe.returncode)
    flag = project / "platform.fixture"
    flag.touch()
    with patch.dict(os.environ, FF_ANTIGRAVITY_EXE=str(agy), FF_TEST_AGY_QUOTA=str(case / "usage")), host(exe, root, project) as base:
        def api(path, payload=None, method=None):
            status, data = http(base, "/api/" + path, payload, method=method, timeout=60)
            assert status < 300, (path, status, data)
            return data
        caps = api("engines/capabilities")
        assert caps["dsh"]["defaultTerminalMode"] == "platform" and not caps["dsh"]["supportsNativeTerminal"]
        assert not caps["cursor"]["supportsPlatformTerminal"] and not caps["claude"]["supportsPlatformTerminal"]
        topic = api("topics", {"project":str(project), "name":"隔离终端"})["id"]
        create = {"topic":topic,"name":"ACP fixture","engine":"antigravity","newSession":True,"terminalMode":"platform"}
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
        api("windows/"+other+"/stop",{})
        post=api("topics/"+topic+"/chat",{"text":"platform smoke","targets":[wid]})
        with closing(sqlite3.connect(root/"workbench.sqlite")) as db:
            wait(lambda w:db.execute("SELECT COUNT(*) FROM inbox WHERE target=? AND state='delivered'",(wid,)).fetchone()[0]==1)
        smoke=(project/"turns.fixture").read_text(encoding="utf-8")
        assert smoke.count("platform smoke")==1
        first_prompt=json.loads(smoke.splitlines()[0])["prompt"][0]["text"]
        assert "ff_collab MCP 的 send_to_agent" in first_prompt and "MCP 不可用时" in first_prompt
        assert "GROUP_REPLY: 优先使用 ff_collab" in first_prompt
        turns = project/"turns.fixture"
        before = len(turns.read_text(encoding="utf-8").splitlines())
        multiline = "\n".join(f'第 {n:02d} 行 "quoted" \'value\' @tag /literal' for n in range(1,51))
        preview=send_keys(base,route,(b"\x1b",b"[",b"20",b"0~"+(multiline+"\x1b[201~").encode()),delay=.042)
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
        api(route+"/stop",{})
        print("PASS",base,"ACP bridge grant/port, inbox receipts, split 50-line paste, caret and approval editing, native switch and retry")


if __name__=="__main__":
    exe=Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(prefix="platform-test-") as tmp:
        verify(exe,Path(tmp))
