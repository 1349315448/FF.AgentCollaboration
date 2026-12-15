"""Run the WebView2 test against an isolated workbench; no shared data or user clipboard."""
from pathlib import Path
import ctypes, os, queue, shutil, subprocess, sys, tempfile, threading, re
sys.path.insert(0,str(Path(__file__).resolve().parents[3]/"tests"))
from check_workbench import http, prepare_windows_test_process

cleanup = {"ignore_cleanup_errors":True} if sys.version_info >= (3,10) else {}
with tempfile.TemporaryDirectory(prefix="ff-webview-", **cleanup) as tmp:
    case=Path(tmp).resolve()
    project=case/"repo"
    project.mkdir()
    prepare_windows_test_process()
    exe=Path(sys.argv[1]).resolve().with_suffix(".exe")
    home=case/"host"
    shutil.copytree(exe.parent,home,ignore=shutil.ignore_patterns(".ff-updates","workbench-data"))
    env=dict(os.environ,FF_WORKBENCH_HOME=str(home),USERPROFILE=str(case/"user"),
             FF_DESKTOP_MANAGED="1",FF_LOCATION_CONFIG=str(case/"desktop-location.json"))
    for name in ("FF_UPDATE_BOOT","FF_UPDATE_ROOT"): env.pop(name,None)
    with subprocess.Popen([home/exe.name,"workbench-managed",case/"data","--loopback-only",
                           "--port","0"],cwd=case,env=env,stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding="utf8",
                           creationflags=subprocess.CREATE_NO_WINDOW) as proc:
        kernel=ctypes.WinDLL("kernel32",use_last_error=True)
        kernel.CreateJobObjectW.restype=ctypes.c_void_p
        job=ctypes.c_void_p(kernel.CreateJobObjectW(None,None))
        if not kernel.AssignProcessToJobObject(job,ctypes.c_void_p(int(proc._handle))):
            proc.kill()
            raise ctypes.WinError(ctypes.get_last_error())
        ready=queue.Queue()
        def read():
            for line in proc.stdout:
                if re.fullmatch(r"FF_WORKBENCH http://127\.0\.0\.1:[0-9]+",line.strip()):
                    ready.put(line.strip().split()[1])
            ready.put(None)
        threading.Thread(target=read,daemon=True).start()
        try:
            url=ready.get(timeout=60)
            if not url: raise RuntimeError(f"managed exited 0x{proc.wait(timeout=5):08x}")
            assert not url.endswith(":5186"),url
            setup=http(url,"/api/initialize")[1]
            if not setup["initialized"]:
                assert http(url,"/api/initialize",dict(setup,nodeName="Desktop M1"))[0]==204
            assert http(url,"/api/state")[0]==200
            print("PASS workbench-managed",url,flush=True)
            subprocess.run([*sys.argv[2:],url,case/"profile",project],check=True,timeout=75)
            proc.stdin.write("FF_DESKTOP_STOP\n")
            proc.stdin.flush()
            assert proc.wait(timeout=8)==0
            print("PASS workbench-managed graceful exit")
        finally:
            kernel.TerminateJobObject(job,1)
            kernel.CloseHandle(job)
