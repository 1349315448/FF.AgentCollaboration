"""Leader chat query through the real workbench, CLI and MCP."""
from contextlib import closing
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
from urllib.parse import urlsplit
from urllib.request import Request, urlopen
from unittest.mock import patch
from uuid import uuid4

from check_collaboration import entry
from check_file_secrets import page
from check_group_chat import agent
from check_workbench import host, http


def verify(exe, case):
    project, other, root = (case / name for name in ("project", "other", "state"))
    project.mkdir()
    other.mkdir()
    (project / "notes.md").write_text("fixture", encoding="utf8")
    with patch.dict(os.environ, LOCALAPPDATA=str(case / "local-app")), host(exe, root, project) as base, \
         closing(sqlite3.connect(root / "workbench.sqlite")) as db:
        assert http(base, "/api/project", {"path": str(other)}, "PUT")[0] == 200

        def topic(name, folder):
            status, result = http(base, "/api/topics", {"name": name, "project": str(folder)})
            assert status == 200, result
            return result["id"]

        home, foreign = topic("开发", project), topic("另组", other)
        leader, grant = agent(db, home, project, "组长")
        member, member_grant = agent(db, home, project, "Echo")
        reader, reader_grant = agent(db, home, project, "审阅")
        foreign_leader, foreign_grant = agent(db, foreign, other, "另组组长")
        db.execute("INSERT INTO settings VALUES(?, '1')", ("peer_reader." + reader,))
        db.executemany("UPDATE topics SET leader_window_id=? WHERE id=?", [(leader, home), (foreign_leader, foreign)])
        # Equal timestamps exercise the stable secondary cursor across page boundaries.
        numbered = [uuid4().hex for _ in range(55)]
        db.executemany("""INSERT INTO chat_post(id,topic,source,sender,project,body,created_at,files)
            VALUES(?,?,?,?,?,?,'2000-01-01T00:00:00.000Z','[]')""",
            [(ident, home, member, "Echo", str(project), "literal %_needle" if index == 0 else "fixture")
             for index, ident in enumerate(numbered)])
        db.commit()
        port = str(urlsplit(base).port)

        def command(name, payload=None, who=grant):
            return http(base, "/api/agent/commands/" + name, payload or {}, **{"X-FF-Window-Grant": who})

        def list_chat(who=grant, **args):
            code, result = command("list_topic_chat", args, who)
            assert code == 200, result
            return result

        def send(group, text, **extra):
            status, result = http(base, f"/api/topics/{group}/chat", {"text": text, **extra})
            assert status == 200, result
            return result["id"]

        long_text = "甲" * 1199 + "😀" + "后续正文" * 30
        long_id = send(home, long_text, targets=[member], files=["notes.md"])
        def receipt():
            return db.execute("""SELECT i.state,i.acknowledged FROM inbox i
                JOIN chat_delivery d ON d.id=i.id WHERE d.post=? AND d.target=?""", (long_id,member)).fetchone()
        assert receipt() == ("pending",0)
        foreign_id = send(foreign, "外组受保护正文", targets=[leader])
        assert foreign_id in {item["id"] for item in http(base, f"/api/topics/{home}/chat")[1]}
        assert command("list_topic_chat", {"topicId": foreign})[0] == 403
        assert command("list_topic_chat", {"messageId": foreign_id})[0] == 403
        assert command("list_topic_chat", who=member_grant)[0] == 403
        assert command("list_topic_chat", who=reader_grant)[0] == 403
        db.execute("UPDATE topics SET leader_window_id=? WHERE id=?", (reader, home))
        db.commit()
        assert command("list_topic_chat", who=reader_grant)[0] == 403
        assert command("list_topic_chat")[0] == 403
        db.execute("UPDATE topics SET leader_window_id=? WHERE id=?", (leader, home))
        db.commit()
        assert not list_chat(foreign_grant, query="fixture")["messages"]
        assert [item["id"] for item in list_chat(foreign_grant)["messages"]] == [foreign_id]
        assert not list_chat(query="外组受保护")["messages"]
        print("PASS current topic only, member, review-pane leader and previous leader are denied")

        assert len(list_chat()["messages"]) == 20
        assert len(list_chat(topicId=home.upper())["messages"]) == 20
        assert len(list_chat(limit=50)["messages"]) == 50
        assert command("list_topic_chat", {"limit": 51})[0] == 400
        assert command("list_topic_chat", {"limit": 0})[0] == 400
        ids, before = [], None
        while True:
            batch = list_chat(sender="echo", query="ECHO", limit=7, **({"before": before} if before else {}))
            ids.extend(item["id"] for item in batch["messages"])
            before = batch["nextBefore"]
            if not batch["hasMore"]:
                assert before is None
                break
            assert before == "2000-01-01T00:00:00.000Z/" + ids[-1]
        assert ids == sorted(numbered, reverse=True)
        assert [item["id"] for item in list_chat(sender=member, query="%_needle")["messages"]] == numbered[:1]
        assert len(list_chat(sender="workbench-user")["messages"]) == 1
        preview, = list_chat(query="后续正文")["messages"]
        assert preview["truncated"] and preview["text"] == "甲" * 1199
        assert preview["recipients"] == ["Echo"] and preview["sender"] == "工作台用户"
        assert preview["attachments"] == [{"name": "notes.md", "path": "notes.md", "expired": False}]
        full, = list_chat(messageId=long_id)["messages"]
        assert full["text"] == long_text and not full["truncated"]
        print("PASS default and max pages, ties, sender/source, search before paging, Unicode and full message by ID")

        boundary = uuid4().hex
        payload = (f"--{boundary}\r\nContent-Disposition: form-data; name=\"message\"\r\n\r\n"
                   '{"text":"upload","temporary":true}\r\n'
                   f"--{boundary}\r\nContent-Disposition: form-data; name=\"files\"; filename=\"fixture.txt\"\r\n"
                   f"Content-Type: text/plain\r\n\r\nfixture bytes\r\n--{boundary}--\r\n").encode()
        with urlopen(Request(f"{base}/api/topics/{home}/chat", payload,
                             {"Content-Type": f"multipart/form-data; boundary={boundary}"}), timeout=6) as response:
            upload_id = json.load(response)["id"]
        usable, = list_chat(messageId=upload_id)["messages"][0]["attachments"]
        assert not usable["expired"] and usable["path"].startswith(f"/api/topics/{home}/chat/{upload_id}/attachments/")
        with urlopen(base + usable["path"], timeout=6) as response:
            assert response.read() == b"fixture bytes"
        db.execute("UPDATE settings SET value='0' WHERE key=?", ("chat_temp." + upload_id,))
        db.commit()
        expired, = list_chat(messageId=upload_id)["messages"][0]["attachments"]
        assert expired == {"name": "fixture.txt", "path": None, "expired": True}

        view, events = page(base)
        with events:
            assert http(base, f"/api/windows/{leader}/secret-permissions",
                        {"allowSecretManage": True, "allowSecretAccess": False}, "PUT", **view)[0] == 200
            status, result = command("request_user_confirmation", {
                "kind": "secret_create", "title": "创建测试密钥", "summary": "只显示标题",
                "secretName": "FIXTURE_CHAT_KEY", "secretScope": "project", "secretKind": "text",
            })
            assert status == 200, result
            card_id = result["id"]
            value = "fixture-secret-" + uuid4().hex
            saved = http(base, f"/api/topics/{home}/confirmations/{card_id}/secret",
                         {"decision": "save", "value": value}, **view)
            assert saved[0] == 200, saved
        card, = list_chat(messageId=card_id)["messages"]
        assert card["confirmation"] == {"title": "创建测试密钥", "kind": "secret_create",
                                       "status": "completed", "resultSummary": "密钥已保存"}
        assert value not in json.dumps(card) and "FIXTURE_CHAT_KEY" not in json.dumps(card)
        print("PASS project and uploaded attachments, expiration, secret card allowlisted metadata")

        env = dict(os.environ, FF_AGENT_PORT=port, FF_P0_WINDOW_GRANT=grant)
        cli = subprocess.run([*entry(exe), "agent", "list-topic-chat", "--limit", "1"], env=env,
                             capture_output=True, text=True, encoding="utf8", timeout=10, check=True)
        assert json.loads(cli.stdout) == list_chat(limit=1)
        denied = subprocess.run([*entry(exe), "agent", "list-topic-chat"], env=dict(env, FF_P0_WINDOW_GRANT=member_grant),
                                capture_output=True, text=True, encoding="utf8", timeout=10)
        assert denied.returncode == 77, denied.stderr

        def mcp(who):
            frames = [{"jsonrpc":"2.0", "id": index, "method": method, "params": params}
                      for index, (method, params) in enumerate([
                          ("initialize", {"protocolVersion":"2024-11-05", "capabilities":{}}),
                          ("tools/call", {"name":"collab_help", "arguments":{"command":"list_topic_chat"}}),
                          ("tools/call", {"name":"collab_call", "arguments":{"command":"list_topic_chat", "args":{"limit":1}}}),
                      ], 1)]
            process = subprocess.run([*entry(exe), "workbench-mcp", root], env=dict(env, FF_P0_WINDOW_GRANT=who),
                                     input="".join(json.dumps(frame) + "\n" for frame in frames), capture_output=True,
                                     text=True, encoding="utf8", timeout=12, check=True)
            return [json.loads(line)["result"] for line in process.stdout.splitlines()][1:]

        schema, result = mcp(grant)
        assert json.loads(schema["content"][0]["text"])["inputSchema"]["properties"]["limit"]["maximum"] == 50
        assert json.loads(result["content"][0]["text"]) == list_chat(limit=1)
        assert mcp(reader_grant)[1]["isError"]
        assert receipt() == ("pending",0)
        print("PASS actual CLI and MCP help/call use the same settings and permission gate")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-chat-") as folder:
        verify(Path(sys.argv[1]).resolve(), Path(folder))
