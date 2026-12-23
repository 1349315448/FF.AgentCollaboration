"""Real loopback workbench and synthetic CLI. No user projects or accounts."""
from contextlib import closing
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
from unittest.mock import patch

from check_file_secrets import agent, host, http, page
from check_workbench import mcp


def verify(exe, root):
    state, project = root/"data", root/"demo"
    project.mkdir()
    compiler = Path(os.environ["WINDIR"])/"Microsoft.NET/Framework/v4.0.30319/csc.exe"
    fixture = root/"engine.exe"
    subprocess.run([compiler, "/nologo", "/out:"+str(fixture), Path(__file__).with_name("WorkbenchEngineFixture.cs")], check=True)
    with patch.dict(os.environ, FF_CODEBUDDY_EXE=str(fixture), CODEBUDDY_API_KEY="test"), host(exe,state,project,startup_timeout=60) as base, closing(sqlite3.connect(state/"workbench.sqlite")) as db:
        topic = http(base, "/api/topics", dict(name="研发组",project=str(project)))[1]["id"]
        sender, grant = agent(db,topic,project,"开发")
        db.execute("UPDATE windows SET engine='codex' WHERE id=?", (sender,))
        db.commit()
        view, events = page(base)
        with events:
            api="/api/managed-skills"
            def create(name,engines):
                status,r=http(base,api,dict(scope="project",enabled=True,projectPath=str(project),engines=engines,
                    content=f"---\nname: {name}\ndescription: Test\n---\nhello"),**view)
                assert status==200 and not r["issues"],r
                return r["skill"]["id"]
            create("plan",[])
            assert {p.parent.name for p in project.glob(".*/skills") }=={".codex"},list(project.iterdir())
            status,win=http(base,"/api/windows",dict(topic=topic,name="审核",engine="codebuddy",project=str(project),newSession=True),timeout=45,**view)
            assert status==200 and win["online"],win
            assert (project/".codebuddy/skills/plan/.ff-managed").is_file()
            print("PASS codex only, then new CodeBuddy window auto-published")
            create("explicit",["dsh"])
            old=create("legacy",["cursor","copilot","opencode","qwen","qoder"])
            db.execute("UPDATE managed_skills SET engines='[]' WHERE id=?",(old,))
            db.commit()
            native=project/".github/skills/local"
            native.mkdir()
            (native/"SKILL.md").write_text("user")
            config=project/".opencode/config.json"
            config.write_text("{}")
            (project/".qwen/skills/legacy/.ff-managed").unlink()
            modified=project/".qoder/skills/legacy/SKILL.md"
            modified.write_text("edit")
            assert http(base,api+"/"+old+"/sync",{},**view)[0]==200
            url=api+"/unused"
            from urllib.parse import urlencode
            get=url+"?"+urlencode(dict(project=str(project)))
            assert http(base,get)[0]==403
            status,plan=http(base,get,**view)
            assert status==200 and sorted(t["engine"] for t in plan["items"])==["copilot","cursor","opencode"],plan
            payload=dict(project=str(project),version=plan["version"])
            assert http(base,url,payload)[0]==403
            db.execute("UPDATE windows SET engine='cursor' WHERE id=?",(sender,))
            db.commit()
            assert http(base,url,payload,**view)[0]==409
            assert (project/".cursor/skills/legacy/.ff-managed").exists()
            db.execute("UPDATE windows SET engine='codex' WHERE id=?",(sender,))
            db.commit()
            print("PASS missing marker, modified, explicit, active and stale preview guards")
            if len(sys.argv)>2:
                response=mcp(exe,state,grant,"send_to_agent",target=win["id"],message="请核对本次变更的覆盖范围，完成后同步测试记录。")
                assert not response.get("isError"),response
                subprocess.run(["node",sys.argv[2],base],check=True)
            else:
                status,result=http(base,url,payload,**view)
                assert status==200 and result==dict(removed=3,issues=[]),result
                assert http(base,get,**view)[1]["items"]==[]
            assert not (project/".cursor").exists() and not (project/".opencode/skills").exists()
            assert config.read_text()=="{}" and (native/"SKILL.md").read_text()=="user"
            assert modified.read_text()=="edit" and (project/".qwen/skills/legacy/SKILL.md").exists()
            assert (project/".dsh/skills/explicit/.ff-managed").exists()
            assert not db.execute("SELECT engine FROM skill_targets WHERE skill=? AND engine IN ('cursor','copilot','opencode')",(old,)).fetchall()
            print("PASS cleanup receipts, empty parents, user data and configuration")


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as folder:
        verify(Path(sys.argv[1]).resolve(),Path(folder).resolve())
