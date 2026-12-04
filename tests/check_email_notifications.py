"""Exercise mail delivery through the actual CLI and workbench with a loopback SMTP server."""
from contextlib import closing
from email import policy
from email.parser import BytesParser
from hashlib import sha256
from pathlib import Path
from queue import Queue
from socketserver import StreamRequestHandler, ThreadingTCPServer
from unittest.mock import patch
from urllib.parse import urlsplit
from urllib.request import urlopen
import json
import os
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time

from check_workbench import host, http, new_id


class Mailbox(StreamRequestHandler):
    def handle(self):
        self.wfile.write(b"220 fixture\r\n")
        while line := self.rfile.readline():
            if line.startswith(b"EHLO "):
                self.wfile.write(b"250-fixture\r\n250 SIZE 1048576\r\n")
            elif line.startswith((b"MAIL FROM:<fixture@example.test>", b"RCPT TO:<fixture@example.test>")):
                self.wfile.write(b"250 OK\r\n")
            elif line == b"DATA\r\n":
                self.wfile.write(b"354 end with a dot\r\n")
                message = bytearray()
                while (line := self.rfile.readline()) and line != b".\r\n":
                    message.extend(line)
                if not line:
                    return
                self.server.messages.put(BytesParser(policy=policy.default).parsebytes(message))
                self.wfile.write(b"250 queued\r\n")
            elif line == b"QUIT\r\n":
                self.server.quits.put(line)
                self.wfile.write(self.server.quit_reply)
                return
            else:
                raise AssertionError(line)


def verify(executable, scratch):
    project = scratch / "project"
    project.mkdir()
    root = scratch / "state"
    with ThreadingTCPServer(("127.0.0.1", 0), Mailbox) as smtp, patch.dict(os.environ, LOCALAPPDATA=str(scratch / "local")):
        smtp.messages = Queue()
        smtp.quits = Queue()
        smtp.quit_reply = b"221 closing\r\n"
        threading.Thread(target=smtp.serve_forever, daemon=True).start()
        try:
            with host(executable, root, project) as base, closing(sqlite3.connect(root / "workbench.sqlite")) as db:
                run(executable, project, base, root, db, smtp)
        finally:
            smtp.shutdown()


def run(executable, project, base, root, db, smtp):
    topic = http(base, "/api/topics", {"name": "mail fixture", "project": str(project)})[1]["id"]
    grant = new_id()
    db.execute("INSERT INTO windows(id,name,engine,project,topic_id,grant_hash,online,active_terminal_mode) VALUES(?,?,'codex',?,?,?,1,'platform')",
               (new_id(), "sender", str(project), topic, sha256(grant.encode()).hexdigest().upper()))
    db.commit()
    env = dict(os.environ, FF_P0_WINDOW_GRANT=grant, FF_AGENT_PORT=str(urlsplit(base).port))
    entry=["dotnet",executable] if Path(executable).suffix==".dll" else [executable]

    def notify(kind, key=None):
        notice = {"kind": kind, "title": "离线中文提醒", "summary": "本地合成摘要\ntoken=synthetic-mail-token"}
        if key:
            notice["dedupeKey"] = key
        result = subprocess.run([*entry, "agent", "notify-user-email", "--stdin"],
                                input=json.dumps(notice), capture_output=True, encoding="utf-8", env=env, timeout=16)
        assert result.returncode == 0, result.stderr
        return json.loads(result.stdout)

    assert notify("blocked") == {"sent": False, "reason": "not_configured"}
    page = http(base, "/api/page", {}, **{"X-FF-Page": "open"})[1]
    view = {"X-FF-View": page}
    settings = {"enabled": True, "provider": "custom", "host": "127.0.0.1", "port": smtp.server_address[1],
                "security": "none", "address": "fixture@example.test"}
    assert http(base, "/api/email", settings, "PUT")[0] == 403
    status, configured = http(base, "/api/email", settings, "PUT", **view)
    assert status == 200 and configured["settings"]["password"] is None, configured
    assert "fixture@example.test" not in db.execute("SELECT value FROM settings WHERE key='email_notification_settings'").fetchone()[0]
    assert http(base, "/api/email/test", {}, **view)[1]["sent"]
    assert "成功" in smtp.messages.get(timeout=3).get_content()
    assert smtp.quits.get(timeout=3) == b"QUIT\r\n"
    smtp.quit_reply = b"500 temporary close error\r\n"
    assert http(base, "/api/email/test", {}, **view)[1]["sent"]
    smtp.messages.get(timeout=3)
    assert smtp.quits.get(timeout=3) == b"QUIT\r\n"
    smtp.quit_reply = b"221 closing\r\n"
    with urlopen(base + "/api/events?page=" + page, timeout=3) as stream:
        assert stream.readline().strip() == b"data: state"
        assert notify("blocked") == {"sent": False, "reason": "ui_active"}
        assert smtp.messages.empty()
    deadline = time.monotonic() + 8
    while True:
        outcome = notify("blocked", "fixture-id")
        if outcome["sent"]:
            break
        assert outcome["reason"] == "ui_active" and time.monotonic() < deadline, outcome
        time.sleep(.15)
    message = smtp.messages.get(timeout=3)
    assert str(message["Subject"]) == "离线中文提醒", message["Subject"]
    assert "本地合成摘要" in message.get_content() and "synthetic-mail-token" not in message.get_content()
    assert notify("blocked") == {"sent": False, "reason": "cooldown"}
    assert notify("task_completed", "fixture-id") == {"sent": False, "reason": "cooldown"}
    assert smtp.messages.empty()
    def mcp(command,args):
        call={"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":command,"arguments":args}}
        result=subprocess.run([*entry,"workbench-mcp",root,"--notify-port",str(urlsplit(base).port)],
                              input=json.dumps(call)+"\n",capture_output=True,encoding="utf-8",env=env,timeout=16)
        assert result.returncode==0,result.stderr
        response=json.loads(result.stdout)["result"]
        assert not response.get("isError"),response
        return json.loads(response["content"][0]["text"])
    notice={"kind":"decision_needed","title":"待定","summary":"测试 MCP 通知"}
    assert mcp("notify_user_email",notice)["sent"]
    assert "MCP" in smtp.messages.get(timeout=3).get_content()
    assert mcp("collab_call",{"command":"notify_user_email","args":notice})["reason"]=="cooldown"
    assert mcp("request_user_confirmation",{"kind":"approval","title":"离线确认","summary":"fixture"})["id"]
    assert "离线确认" in smtp.messages.get(timeout=3).get_content()
    assert (root / "workbench.sqlite").is_file()
    print("PASS SMTP QUIT and accepted DATA, MCP/CLI authorization, encrypted settings, open/closed SSE, UTF-8, redaction, deduplication and offline confirmation email")


if __name__ == "__main__":
    output = Path(__file__).resolve().parents[1] / "output"
    output.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="email-fixture-", dir=output) as directory:
        verify(str(Path(sys.argv[1]).resolve()), Path(directory))
