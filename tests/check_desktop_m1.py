"""Check actual backend methods and a private loopback host, without invoking a vendor."""
from pathlib import Path
import os, sys, subprocess, tempfile, queue, threading, sqlite3
from contextlib import closing
from check_group_chat import agent
from check_workbench import http, prepare_windows_test_process
prepare_windows_test_process()

dll=Path(sys.argv[1]).resolve()
with tempfile.TemporaryDirectory(prefix="desktop-m1-") as tmp:
    root=Path(tmp).resolve()
    (root/"Program.cs").write_bytes(Path(__file__).with_name("DesktopM1Fixture.cs").read_bytes())
    (root/"check.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
        '<TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>'
        '</PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/></ItemGroup></Project>')
    (root/"NuGet.config").write_text("<configuration><packageSources><clear /></packageSources></configuration>")
    subprocess.run(["dotnet","build","--configfile","NuGet.config","-v:q","--disable-build-servers"],cwd=root,check=True,timeout=120)
    subprocess.run(["dotnet",root/"bin/Debug/net10.0/check.dll",dll],cwd=root,check=True,timeout=30)
    env=dict(os.environ,FF_DESKTOP_MANAGED="1",FF_LOCATION_CONFIG=str(root/"desktop-location.json"),
             FF_WORKBENCH_HOME=str(root/"managed-host"),USERPROFILE=str(root/"user"),HOME=str(root/"user"))
    for key in ("FF_UPDATE_ROOT","FF_UPDATE_BOOT"):env.pop(key,None)
    for attempt in range(2):
        with subprocess.Popen(["dotnet",dll,"workbench",root/"data","--loopback-only","--port","0"],
                cwd=root,stdin=subprocess.PIPE,stdout=subprocess.PIPE,encoding="utf-8",env=env) as proc:
            try:
                ready,notices=queue.Queue(),queue.Queue()
                def drain():
                    for line in proc.stdout:
                        if line.startswith("FF_WORKBENCH "):ready.put(line.split()[1])
                        if line.startswith("FF_DESKTOP "):notices.put(line.strip())
                    ready.put(None)
                threading.Thread(target=drain,daemon=True).start()
                url=ready.get(timeout=40)
                assert url and not url.endswith(":5186")
                state=http(url,"/api/initialize")[1]
                if attempt==0:
                    assert not state["initialized"] and not state["fixed_data_dir"]
                    assert http(url,"/api/initialize",dict(state,nodeName="M1",data_dir=str(root/"chosen")))[0]==204
                else:
                    assert state["initialized"] and Path(state["data_dir"])==root/"chosen"
                    project=root/"repo"
                    project.mkdir()
                    (project/".git"/"info").mkdir(parents=True)
                    code,item=http(url,"/api/topics",{"name":"desktop", "project":str(project)})
                    assert code==200,(code,item)
                    topic=item["id"]
                    with closing(sqlite3.connect(root/"chosen/workbench.sqlite")) as db:
                        _,grant=agent(db,topic,project,"member")
                        db.commit()
                    for command,kind,expected in [("request_user_confirmation","approval","Approval"),
                                                  ("notify_user_email","task_completed","Completed")]:
                        code,body=http(url,"/api/agent/commands/"+command,dict(kind=kind,title="private",summary="private"),
                                       **{"X-FF-Window-Grant":grant})
                        assert code==200,(code,body)
                        assert notices.get(timeout=5)=="FF_DESKTOP "+expected
                    print("PASS approval and completion signals without private content")
                if not attempt:
                    proc.stdin.write("FF_DESKTOP_STOP\n")
                    proc.stdin.flush()
                else:proc.stdin.close()
                assert proc.wait(timeout=15)==0
            finally:
                if proc.poll() is None:proc.kill()
    print("PASS cache selection, reopen, graceful stop and parent EOF")
