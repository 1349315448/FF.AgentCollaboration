"""Exercise the Windows AGY engine contract without requiring a Google account."""

import hashlib
import json
import os
from pathlib import Path
import subprocess
import sqlite3
import sys
import tempfile
import time
import uuid
from unittest.mock import patch
from urllib.parse import urlencode

from check_workbench import host, http


def verify(executable, case):
    project, state = case / "project files", case / "state"
    project.mkdir()
    candidate = case / "local-app/agy/bin/agy.exe"
    candidate.parent.mkdir(parents=True)
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework/v4.0.30319/csc.exe"
    subprocess.run([compiler, "/nologo", "/r:System.Web.Extensions.dll", "/out:" + str(candidate),
                    Path(__file__).with_name("AntigravityEngineFixture.cs")], check=True)
    original = project / ".agents/mcp_config.json"
    original.parent.mkdir()
    configured = '{"mcpServers":{"original":{"command":"test-original"}}}'
    original.write_text(configured, encoding="utf-8")
    sample = case / "usage.json"
    credits = Path(str(sample) + ".credits")
    sample.write_text(json.dumps({"command":{"data":{"groups":[
        {"name":"Gemini","buckets":[{"name":"5h","remaining_fraction":0.875,"reset_time":"2030-01-01T00:00:00Z"}]},
        {"name":"Other","buckets":[{"name":"Weekly","remaining_fraction":0},{"name":"Fixed","remaining_amount":15},
                                  {"name":"Unknown"},{"name":"Bad","remaining_fraction":2},
                                  {"name":"Disabled","disabled":True,"remaining_fraction":1}]}]}}}), encoding="utf-8")
    credits.write_text('{"command":{"data":{"remaining_credits":0}}}', encoding="utf-8")
    with patch.dict(os.environ, LOCALAPPDATA=str(case / "local-app"), FF_ANTIGRAVITY_EXE="",
                    FF_TEST_AGY_QUOTA=str(sample), FF_QODER_EXE=str(candidate), COPILOT_HOME=str((case/"copilot").resolve())), host(executable, state) as base:
        engines = http(base, "/api/engines?detail=true", timeout=30)[1]
        installed = next(item for item in engines if item["engine"] == "antigravity")
        assert installed["installed"] and Path(installed["path"]) == candidate and installed["version"] == "1.5.18", installed
        capabilities = http(base, "/api/engines/capabilities")[1]["antigravity"]
        assert capabilities["sessionActions"] == ["new","resume"] and {mode["id"] for mode in capabilities["modes"]} == {"auto", "accept-edits", "plan", "skip-permissions"}
        assert capabilities["startupApproval"]["ask"] == "strict" and capabilities["startupApproval"]["auto"] == "auto"
        def quota():
            return http(base, "/api/quota/antigravity?refresh=1")[1]
        result = quota()
        qoder=http(base,"/api/quota/qoder?refresh=1")[1]
        assert [(b["name"],b["remainingAmount"]) for b in qoder["buckets"]]==[("套餐积分",0),("加购积分",12.75)],qoder
        assert result["supported"] and result["credits"]["balance"] == "0" and result["primary"]["remainingPercent"] == 87.5, result
        assert [(r["group"], r["remainingPercent"]) for r in result["buckets"]] == [("Gemini",87.5),("Other",0),("Other",None)], result
        assert result["buckets"][0]["resetsAt"] == 1893456000 and result["buckets"][2]["remainingAmount"] == 15
        credits.write_text("unavailable", encoding="utf-8")
        assert quota()["supported"] and quota().get("credits") is None
        sample.write_text("invalid", encoding="utf-8")
        assert not quota()["supported"]
        credits.write_text('{"remaining_credits":450}', encoding="utf-8")
        credit_only = quota()
        assert credit_only["supported"] and credit_only["credits"]["balance"] == "450" and not credit_only["buckets"]
        credits.write_text("unavailable", encoding="utf-8")
        Path(str(sample) + ".signedout").touch()
        assert quota()["status"] == "signed-out"
        old = Path(str(sample) + ".old")
        old.touch()
        credits.write_text('{"remaining_credits":450}', encoding="utf-8")
        assert quota()["credits"]["balance"] == "450"
        Path(str(sample) + ".signedout").unlink()
        sample.write_text('{"groups":[{"name":"Legacy","buckets":[{"remaining_fraction":0.25}]}]}', encoding="utf-8")
        legacy = quota()
        assert legacy["primary"]["remainingPercent"] == 25 and legacy["credits"]["balance"] == "450", legacy
        Path(str(sample) + ".no-print").touch()
        assert quota()["status"] == "unsupported"
        old.unlink()
        usage_only = quota()
        assert usage_only["primary"]["remainingPercent"] == 25 and usage_only.get("credits") is None, usage_only
        query = "?" + urlencode({"project": str(project)})
        account = "/api/engines/antigravity/account" + query
        topic = http(base, "/api/topics", {"name": "AGY test", "project": str(project)})[1]
        session = str(uuid.uuid4())
        grant = uuid.uuid4().hex
        with sqlite3.connect(state / "workbench.sqlite") as db:
            db.execute("INSERT INTO windows(id,name,topic_id,project,engine,session,grant_hash,online) VALUES(?,?,?,?,?,?,?,1)",
                       (uuid.uuid4().hex, "Claude report", topic["id"], str(project), "claude", session,
                        hashlib.sha256(grant.encode()).hexdigest().upper()))
        db.close()
        def report(session_id):
            data = {"session_id": session_id, "model": {"id": "claude-current"}, "rate_limits": {
                "five_hour": {"used_percentage": 30, "resets_at": int(time.time()) + 600},
                "seven_day": {"used_percentage": 100, "resets_at": int(time.time()) + 1200}}}
            entry = ["dotnet", executable] if Path(executable).suffix == ".dll" else [executable]
            return subprocess.run([*entry, "claude-quota-status"], input=json.dumps(data), text=True,
                                  capture_output=True, env={**os.environ, "FF_CLAUDE_WORKBENCH_ROOT": str(state),
                                                            "FF_P0_WINDOW_GRANT": grant}).returncode
        assert report(str(uuid.uuid4())) != 0
        assert report(session) == 0
        with sqlite3.connect(state / "workbench.sqlite") as observed:
            assert observed.execute("SELECT session_model,model FROM windows WHERE session=?", (session,)).fetchone() == ("claude-current",None)
        observed.close()
        captured = http(base, "/api/quota/claude" + query + "&refresh=1")[1]
        assert [(b["window"], b["remainingPercent"]) for b in captured["buckets"]] == [("5 小时", 70), ("每周", 0)], captured
        create = {"topic": topic["id"], "name": "Antigravity", "engine": "antigravity", "newSession": True,
                  "model": "gemini-3.8-flash", "mode": "plan"}
        flag = project / "signed-out.fixture"
        flag.touch()
        assert http(base, account)[1]["status"] == "signed-out"
        assert http(base, "/api/windows", create)[0] == 401
        flag.unlink()
        assert http(base, account)[1]["status"] == "authenticated"
        models = http(base, "/api/models/antigravity" + query)[1]
        assert [(m["id"], m["name"]) for m in models] == [
            ("gemini-3.8-flash", "Gemini 3.8 Flash"), ("example-model", "example-model")], models
        inventory = http(base, "/api/managed-mcps" + query)[1]
        assert any(row["engine"] == "antigravity" and row["name"] == "original" for row in inventory["native"]), inventory
        assert inventory["compatibility"]["antigravity"] == []

        original.write_text(configured.replace('"original"', '"ff_collab"'), encoding="utf-8")
        status, response = http(base, "/api/windows", create)
        assert status == 400 and "ff_collab" in response["error"], (status, response)
        original.write_text(configured, encoding="utf-8")
        status, window = http(base, "/api/windows", create)
        assert status == 200 and window["online"], (status, window)
        marker = project / "agy-launch.txt"
        for _ in range(100):
            if marker.exists() and marker.stat().st_size:
                break
            time.sleep(.05)
        args = marker.read_text(encoding="utf-8").splitlines()
        assert args[:5] == ["--model", "gemini-3.8-flash", "--mode", "plan", "--add-dir"], args
        overlay = Path(args[5])
        assert len(args) == 6 and overlay.parent.resolve() == (state / "engine-profiles" / window["id"]).resolve(), args
        bridge = json.loads((overlay / ".agents/mcp_config.json").read_text(encoding="utf-8"))["mcpServers"]["ff_collab"]
        assert set(bridge) == {"command", "args"} and "workbench-mcp" in bridge["args"], bridge
        assert original.read_text(encoding="utf-8") == configured
        route = "/api/windows/" + window["id"]
        # Online preference changes must not restart an unbound native conversation.
        def view():
            return next(v for v in http(base, "/api/state?topic=" + topic["id"])[1]["windows"] if v["agent"]["id"] == window["id"])
        bound = view()["agent"]["session"]
        assert bound and (project / (bound+".agy-history")).exists()
        copilot_session = str(uuid.uuid4())
        native_events = case / "copilot" / "session-state" / copilot_session / "events.jsonl"
        native_events.parent.mkdir(parents=True)
        native_events.write_text(json.dumps({"type":"session.start","data":{"sessionId":copilot_session,"selectedModel":"original-model"}})+"\n", encoding="utf-8")
        with sqlite3.connect(state/"workbench.sqlite") as db:
            db.execute("INSERT INTO windows(id,name,topic_id,project,engine,session,online) VALUES(?,?,?,?,?,?,1)",
                       (uuid.uuid4().hex,"Copilot events",topic["id"],str(project),"copilot",copilot_session))
        db.close()
        def wait_copilot(expected):
            for _ in range(80):
                agents = [v["agent"] for v in http(base,"/api/state?topic="+topic["id"])[1]["windows"]]
                if any(a["session"]==copilot_session and a.get("sessionModel")==expected for a in agents):
                    return
                time.sleep(.1)
            raise AssertionError("Missing Copilot session model "+expected)
        wait_copilot("original-model")
        with native_events.open("a",encoding="utf-8") as stream:
            stream.write(json.dumps({"type":"session.model_change","data":{"newModel":"switched-model"}})+"\n")
        wait_copilot("switched-model")
        marker.unlink()
        second = http(base,"/api/windows",{**create,"name":"AGY second"})[1]
        for _ in range(100):
            if marker.exists() and marker.stat().st_size:
                break
            time.sleep(.05)
        second_view=next(v["agent"] for v in http(base,"/api/state?topic="+topic["id"])[1]["windows"] if v["agent"]["id"]==second["id"])
        assert second_view["session"] and bound!=second_view["session"]
        assert (project/(second_view["session"]+".agy-history")).exists()
        assert http(base,"/api/windows/"+second["id"]+"/stop",method="POST")[0]==204
        last_launch=marker.read_text(encoding="utf-8")
        generation = view()["terminal"]
        assert http(base, route + "/approval", {"terminal":"stale","approval":"auto"}, "PUT")[0] == 409
        assert http(base, route + "/approval", {"terminal":generation,"approval":"auto"}, "PUT")[0] == 204
        assert view()["terminal"] == generation and view()["agent"]["approval"] == "auto"
        assert marker.read_text(encoding="utf-8") == last_launch
        for policy, expected in [("auto", ["--mode","auto"]), ("skip-permissions", ["--dangerously-skip-permissions"]),
                                 ("ask", ["--settings",'{"toolPermission":"strict"}'])]:
            marker.unlink()
            generation=view()["terminal"]
            status, detail=http(base, route + "/approval", {"terminal":generation, "approval":policy, "restart":True}, "PUT")
            assert status == 204, detail
            for _ in range(240):
                if marker.exists() and marker.stat().st_size:
                    break
                time.sleep(.05)
            assert marker.exists(), (policy, view()["agent"]["online"], view()["agent"]["session"], bound)
            started = marker.read_text(encoding="utf-8").splitlines()
            assert started[started.index("--conversation")+1]==bound and "--continue" not in started,started
            assert expected == started[started.index(expected[0]):][:len(expected)], started
            assert ("--dangerously-skip-permissions" in started) == (policy=="skip-permissions")
            current=view()
            assert current["terminal"]!=generation and current["agent"]["session"]==bound
            assert (current["agent"].get("mode")=="skip-permissions") == (policy=="skip-permissions")
        assert http(base, route + "/stop", method="POST")[0] == 204
        history = str(uuid.uuid4())
        (project / (history + ".agy-history")).touch()
        (project / "agy-catalog.fixture").write_text("\n".join([
            history + "|" + str(project.resolve()), bound + "|" + str(project),
            second_view["session"] + "|" + str(project), str(uuid.uuid4()) + "|" + str(case)
        ]), encoding="utf-8")
        choices = http(base, "/api/sessions/antigravity" + query)[1]
        assert {s["id"] for s in choices} == {history}, choices
        assert http(base, route + "/session", {"newSession": False, "session": history})[0] == 204
        assert view()["agent"]["session"] == history
        assert http(base, route + "/stop", method="POST")[0] == 204
        print("PASS Antigravity isolated resume, history, approval and dual quota; Qoder credits; scoped Claude and Copilot model observations")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-antigravity-") as folder:
        verify(sys.argv[1], Path(folder))
