"""Loopback only. No installed engine may be launched."""
from contextlib import closing
from pathlib import Path
import os, sqlite3, subprocess, sys, tempfile
from check_agent_cli import run_cli
from check_group_chat import agent
from check_file_secrets import page
from check_workbench import host, http

exe=Path(sys.argv[1]).resolve()
for key in list(os.environ):
    if key.startswith("FF_"): del os.environ[key]
os.environ.update(FF_CODEX_EXE=sys.executable)
with tempfile.TemporaryDirectory() as root:
    project=Path(root)/"project"
    project.mkdir()
    state=Path(root)/"state"
    with host(exe,state,project,startup_timeout=150) as base, closing(sqlite3.connect(state/"workbench.sqlite")) as db:
        topic=http(base,"/api/topics",dict(name="test",project=str(project)))[1]["id"]
        leader,grant=agent(db,topic,project,"local")
        db.execute("UPDATE topics SET leader_window_id=? WHERE id=?",(leader,topic))
        windows=[agent(db,topic,project,name)[0] for name in ("first","second")]
        for wid in windows: db.execute("UPDATE windows SET engine='dsh',online=0 WHERE id=?",(wid,))
        db.commit()
        headers,stream=page(base)
        def options(wid):return "/api/windows/"+wid+"/dsh-controls"
        def read(wid):return http(base,options(wid).replace("controls","usage"),**headers)[1]["controls"]
        with stream:
            setting=dict(mode="custom",steps=17)
            assert http(base,options(leader),setting,"PUT",**headers)[0]==400
            assert http(base,options(windows[0]),setting,"PUT",**headers)==(200,dict(setting,recall=True))
            assert read(windows[0])==dict(setting,recall=True) and read(windows[1])["mode"]=="standard"
            print("PASS isolated windows and non-DSH refusal")
        for path in ("/api/engines","/api/engines/capabilities"):
            status,items=http(base,path,timeout=60)
            assert status==200 and "codex" in items and "claude" not in items
        items=run_cli(exe,base,grant,["list-available-engines"])
        assert "codex" in str(items) and "'claude'" not in str(items)
        assert http(base,"/api/agent/engine-catalog",{},**{"X-FF-Window-Grant":"bad"})[0]==403
        print("PASS catalog, valid leader CLI, invalid grant")
        for path,body in [("/api/windows",dict(name="bad",engine="claude",project=str(project),topic=topic,newSession=True)),
                          ("/api/engines/claude/install",{}),("/api/engines/claude/update",{})]:
            status,info=http(base,path,body)
            assert status==400 and "引擎" in info["error"],(status,info)
        assert subprocess.run(["dotnet",exe,"platform-terminal","claude","-"],timeout=30).returncode==64
        print("PASS unsupported engine, creation, install, update, CLI refusal")
    with host(exe,state,project,startup_timeout=150) as base:
        headers,stream=page(base)
        with stream:
            assert read(windows[0])==dict(setting,recall=True) and read(windows[1])["mode"]=="standard"
            assert http(base,options(windows[0]),dict(mode="standard",steps=17),"PUT",**headers)[1]["steps"]==0
            print("PASS per-window persistence across restart and disable")
