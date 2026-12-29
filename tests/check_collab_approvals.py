"""Run the real stdio bridge against an isolated, loopback-only host. No provider credentials."""
from contextlib import closing
from pathlib import Path
from urllib.parse import urlsplit
import json
import os
import sqlite3
import subprocess
import sys
import tempfile

from check_group_chat import agent
from check_workbench import host, http


def verify(exe, case):
    root, project = case / "state", case / "project"
    project.mkdir()
    with host(exe, root, project) as base, closing(sqlite3.connect(root / "workbench.sqlite")) as db:
        topic, other = [http(base, "/api/topics", {"name":name, "project":str(project)})[1]["id"]
                        for name in ("Local", "Other")]
        me, grant = agent(db, topic, project, "Sender")
        peer, _ = agent(db, topic, project, "Peer")
        remote, _ = agent(db, other, project, "OtherPeer")
        db.commit()
        chat = f"/api/topics/{topic}/chat"
        assert http(base, chat, {"text":"User task", "targets":[me], "requestReply":True})[0] == 200
        task = db.execute("SELECT id FROM inbox WHERE target=? AND source='workbench-user'", (me,)).fetchone()[0]
        db.execute("UPDATE inbox SET state='pending',native_offer='manual' WHERE id=?", (task,))
        db.commit()
        command = ["dotnet", exe] if exe.suffix == ".dll" else [exe]
        command += ["workbench-mcp", root, "--notify-port", str(urlsplit(base).port)]
        with subprocess.Popen(command, cwd=project, env=dict(os.environ, FF_P0_WINDOW_GRANT=grant),
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf8") as proc:
            def rpc(method, params):
                proc.stdin.write(json.dumps(dict(jsonrpc="2.0", id=1, method=method, params=params)) + "\n")
                proc.stdin.flush()
                return json.loads(proc.stdout.readline())["result"]

            def call(tool, error=False, **args):
                res = rpc("tools/call", {"name":tool, "arguments":args})
                assert bool(res.get("isError")) == error, (tool, list(args), str(res)[:140])
                return res["content"][0]["text"]

            try:
                intro = rpc("initialize", {})["instructions"]
                names = {item["name"] for item in rpc("tools/list", {})["tools"]}
                assert {"collab_read", "send_local_message", "collab_call", "send_to_agent"} <= names, names
                for tool in ("list_plugin_tools", "call_plugin_tool", "action_plan"):
                    assert tool in names
                    assert json.loads(call("collab_help", command=tool))["name"] == tool
                    call(tool, True, invalidParameter=True)
                assert "collab_read" in intro and "send_local_message" in intro
                claimed = json.loads(call("receive_message",messageId=task[:8]))
                assert claimed["text"] == "User task" and "send_local_message" in claimed["message"]
                assert json.loads(call("receive_message",messageId=task[:8])) is None
                assert json.loads(call("collab_help", command="send-local-message"))["name"] == "send_local_message"
                assert "ff-team-member" in call("collab_read", command="read_team_skill")
                assert "未启用知识库" in call("collab_read", True, command="kb_search", args={"query":"absent"})
                assert http(base, "/api/knowledge/project", {"project":str(project),"mode":"shared"}, "PUT")[0] == 200
                assert json.loads(call("collab_read", command="kb_search", args={"query":"absent"})) == []
                assert json.loads(call("collab_read", command="list_windows")) == json.loads(
                    call("collab_call", command="list-windows"))
                for forbidden in ("kb_write", "kb_create_record", "call_plugin_tool", "action_plan",
                                  "request_user_confirmation", "send_to_agent", "send_local_message",
                                  "workbench_update", "finish_topic", "unknown"):
                    call("collab_read", True, command=forbidden, args={})
                call("collab_read", True, command="list_windows", args={"allTopics":True})
                call("collab_read", True, command="kb_search", args={"query":"q","unexpected":True})
                call("collab_read", True, command="list_windows", args={"allTopics":"true"})
                call("collab_read", True, command="read_team_skill", extra=True)
                assert not json.loads(call("collab_read",command="list_windows",args={"allTopics":False}))[0].get("project")
                call("anything", True)
                print("PASS MCP discovery, read scope, schema, unknown command and legacy collab_call")

                def send(error=False, **fields):
                    return call("send_local_message", error, **({"target":"@Peer","message":"plain"} | fields))

                first = json.loads(send(replyPolicy="required"))["id"]
                second = json.loads(send(target=peer))["id"]
                assert db.execute("SELECT count(*) FROM inbox WHERE target=? AND state='pending' AND id IN (?,?)",
                                  (peer,first,second)).fetchone()[0] == 2
                for fields in (dict(target="@Other/OtherPeer"),dict(target=remote),dict(target="@全部"),
                               dict(target="@工作台用户"),dict(target="Sender"),dict(finalReply=False),
                               dict(files=["x"]),dict(document="x.md"),dict(targets=[peer]),dict(cancel=first),
                               dict(resend=second),dict(externalTargets=[remote]),dict(broadcast=True),
                               dict(supersedePrevious=True),dict(replyTo=task)):
                    send(True, **fields)
                db.execute("INSERT INTO settings VALUES(?, '1')", ("peer_reader." + peer,))
                db.commit()
                send(True, target=peer)
                assert db.execute("SELECT count(*) FROM inbox WHERE source=?", (me,)).fetchone()[0] == 2
                assert json.loads(call("report_task_status",messageId=task[:8],status="working"))["status"]=="working"
                for final in (False,True):
                    result=json.loads(send(target="@工作台用户",replyTo=task[:8],finalReply=final))
                    assert result["status"]=="delivered"
                assert db.execute("SELECT work_state FROM inbox WHERE id=?", (task,)).fetchone()[0]=="replied"
                print("PASS single local text, original user replies, no supersede, no files/broadcast/cross-topic")

                page = http(base, "/api/page", {}, "POST", **{"X-FF-Page":"open"})[1]
                view = {"X-FF-View":page if isinstance(page,str) else page["id"]}
                marker = project / "decisions.txt"
                action = "Add-Content -LiteralPath decisions.txt -Value once" if os.name=="nt" else "echo once >> decisions.txt"
                for decision in ("reject", "confirm"):
                    card = json.loads(call("request_user_confirmation", kind="local_command", title="Fixture",
                                           summary="Only write one local marker", command=action))
                    assert card["status"]=="pending" and not marker.exists()
                    route = f"/api/topics/{topic}/confirmations/{card['id']}/decide"
                    assert http(base, route, {"decision":"confirm"})[0]==403
                    assert not marker.exists()
                    code, value = http(base, route, {"decision":decision}, timeout=25, **view)
                    assert code==200 and value["status"]==("rejected" if decision=="reject" else "completed"), value
                    assert http(base, route, {"decision":"confirm"}, **view)[0]==409
                    if decision=="reject":
                        assert not marker.exists()
                assert marker.read_text(encoding="utf-8-sig").splitlines()==["once"]
                print("PASS pending, unauthenticated decision, refusal, one approved execution, replay blocked")
                db.execute("UPDATE windows SET online=0 WHERE id=?", (me,))
                db.commit()
                call("receive_message", True, messageId=task[:8])
                call("collab_help", True)
                call("collab_read", True, command="read_team_skill")
                send(True)
                call("report_task_status", True, messageId=task, status="working")
                call("request_user_confirmation", True, kind="approval", title="Fixture", summary="revoked")
                print("PASS window revocation on same MCP connection")
            finally:
                proc.stdin.close()


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-collab-approvals-") as tmp:
        verify(Path(sys.argv[1]).resolve(), Path(tmp))
