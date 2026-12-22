"""Project skill references via real workbench, CLI and stdio. Only synthetic projects and grants."""
from contextlib import closing
from pathlib import Path
import json
import os
import sqlite3
import subprocess
import sys
import tempfile
from urllib.parse import urlsplit

from check_file_secrets import agent, host, http, mcp, page


def check(exe, shots):
    with tempfile.TemporaryDirectory(prefix="ff-project-skills-") as td:
        root = Path(td).resolve()
        state, project, other = root / "state", root / "repo/sub", root / "second"
        os.environ["LOCALAPPDATA"] = str(root / "local")
        other.mkdir()
        (root / "repo/.git").mkdir(parents=True)

        def skill(folder, value):
            folder.mkdir(parents=True)
            p = folder / "SKILL.md"
            p.write_text(f"---\nname: {folder.name}\ndescription: example\n---\n{value}", encoding="utf8")
            return p

        native = skill(project / ".agents/skills/shared", "native-A")
        skill(project / ".codex/skills/shared", "codex-A")
        skill(project / ".codebuddy/skills/restricted", "codebuddy only")
        skill(root / "repo/.agents/skills/ancestor", "parent only")
        skill(root / "cli-user/.codex/skills/personal", "user only")
        skill(other / ".agents/skills/foreign", "not A")
        with host(exe, state, project, startup_timeout=50) as base, closing(sqlite3.connect(state / "workbench.sqlite")) as db:
            topic = http(base, "/api/topics", dict(name="技能",project=str(project)))[1]["id"]
            win, grant = agent(db, topic, project, "演示")
            second, _ = agent(db, topic, project, "乙方")
            db.execute("UPDATE windows SET engine='codebuddy' WHERE id=?", (second,))
            db.commit()
            assert http(base, "/api/project", dict(path=str(other)), "PUT")[0] == 200
            other_topic = http(base, "/api/topics", dict(name="外部",project=str(other)))[1]["id"]
            foreign_win, foreign = agent(db, other_topic, other, "其他")
            db.commit()
            assert http(base, "/api/project", dict(path=str(project)), "PUT")[0] == 200
            view, events = page(base)
            route = f"/api/topics/{topic}/project-skills"
            with events:
                assert http(base, route)[0] == 403
                for name, scope, enabled in (("managed", "project", True), ("hidden", "project", False), ("global-only", "global", True)):
                    code, result = http(base, "/api/managed-skills", dict(name=name,scope=scope,enabled=enabled,
                        projectPath=str(project),engines=["codex"],description="test",content=f"---\nname: {name}\ndescription: test\n---\nmanaged-body"), **view)
                    assert code == 200, (code,result)
                code, rows = http(base, route, **view)
                assert code == 200, (code,rows)
                platform = http(base, "/api/managed-skills", **view)[1]["platform"]
                builtins = [row for row in rows if row["key"].startswith("platform/")]
                assert {r["name"]:r["title"] for r in builtins} == {r["name"]:r["title"] for r in platform}, builtins
                assert len(builtins)==len(platform) and any(r["name"]=="ff-code-review" for r in builtins)
                assert all(r["key"]=="platform/"+r["name"] and r["origin"]=="平台内置" and r["engines"]==[]
                           and set(r)=={"key","name","origin","engines","title"} for r in builtins)
                rows=[r for r in rows if r not in builtins]
                assert {r["key"] for r in rows} == {".agents/shared",".codex/shared",".codebuddy/restricted","project/managed"}, rows
                assert all(set(r) == {"key","name","origin","engines"} for r in rows)
                print("PASS scoped catalog, same names, no global, parent, disabled, full path or body", flush=True)

                def read(key, auth=grant):
                    return mcp(exe, state, auth, "read_project_skill", key=key)
                for key, body in ((".agents/shared","native-A"),(".codex/shared","codex-A"),("project/managed","managed-body")):
                    answer = read(key)
                    assert body in answer["content"][0]["text"], answer
                builtin="platform/ff-code-review"
                body=http(base,"/api/managed-skills/platform/ff-code-review",**view)[1]["content"]
                assert "最小改动" in body and "反例" in body
                assert read(builtin)["content"][0]["text"]==body
                assert "ff-agent-collab" in read("platform/ff-agent-collab")["content"][0]["text"]
                native_review=skill(project / ".agents/skills/ff-code-review","same-name-local")
                assert "same-name-local" in read(".agents/ff-code-review")["content"][0]["text"]
                assert read(builtin)["content"][0]["text"]==body
                native_review.unlink()
                print(f"PASS {len(builtins)} built-ins, exact read, same-name project isolation",flush=True)
                for key in ("platform/../ff-code-review","platform/ff-team-leader","platform/missing","platform/FF-CODE-REVIEW","../shared",".agents/../foreign",".codebuddy/restricted","project/hidden",str(native)):
                    assert read(key).get("isError"), key
                assert read(".agents/shared",foreign).get("isError")
                db.execute("INSERT OR REPLACE INTO settings(key,value) VALUES(?, '1')", ("peer_reader."+foreign_win,))
                db.commit()
                assert read(builtin,foreign).get("isError")
                request={"jsonrpc":"2.0","id":17,"method":"tools/call","params":{
                  "name":"collab_call","arguments":{"command":"read_project_skill","args":{"key":builtin}}}}
                entry = ["dotnet",exe] if exe.suffix==".dll" else [exe]
                call=subprocess.run([*entry,"workbench-mcp",state,"--notify-port",str(urlsplit(base).port)],
                  input=json.dumps(request)+"\n",capture_output=True,encoding="utf8",env=dict(os.environ,FF_P0_WINDOW_GRANT=grant),
                  timeout=45,check=True)
                result=json.loads(call.stdout)
                assert result["id"]==17 and result["result"]["content"][0]["text"]==body, result
                print("PASS CLI + MCP exact source, engine, project and traversal checks", flush=True)
            if shots:
                shots.mkdir(exist_ok=True, parents=True)
                subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,topic,win,second,shots],check=True,timeout=135)
            native.unlink()
            assert read(".agents/shared").get("isError")
            print("PASS deleted skill is unreadable", flush=True)


if __name__ == "__main__":
    for key in list(os.environ):
        if key.startswith("FF_"):
            del os.environ[key]
    check(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve() if len(sys.argv)>2 else None)
