"""Run DSH against a synthetic API/MCP only. No account or production workbench."""
from contextlib import closing
from pathlib import Path
import json,os,shutil,sqlite3,subprocess,sys,tempfile
from uuid import uuid4
from check_dsh_engine import mock_model_and_mcp,new_native_session
from check_file_secrets import page
from check_workbench import host,http
from unittest.mock import patch
from functools import partial

def run(exe,root,url,shots):
    project=root/"work"
    project.mkdir()
    dsh=shutil.which("dsh.cmd" if os.name=="nt" else "dsh")
    os.environ.update(DSH_HOME=str(root/"home"),DSH_AGENTS_HOME=str(root/"agents"),DSH_TELEMETRY_MODE="DISABLED",
        DEEPSEEK_BASE_URL=url,DEEPSEEK_API_KEY="fixture",DSH_BUNDLED_SKILL_DIR="",LOCALAPPDATA=str(root/"local"))
    sid=new_native_session(dsh,project)
    state=root/"state"
    state.mkdir()
    overlay=root/"usage.yml"
    plugin=exe.parent/"plugins/dsh/usage.mjs"
    overlay.write_text(json.dumps([{"insert":[{"id":"ff-dsh-usage","name":str(plugin),"config":{"root":str(state),"session":sid}}]}]))
    def turn(switch=False):
        with subprocess.Popen([dsh,"--profile","acp","--patch",str(overlay)],cwd=project,stdin=subprocess.PIPE,
                              stdout=subprocess.PIPE,text=True,encoding="utf8") as proc:
            def rpc(i,m,**params):
                print(json.dumps(dict(jsonrpc="2.0",id=i,method=m,params=params)),file=proc.stdin,flush=True)
                for line in proc.stdout:
                    r=json.loads(line)
                    if r.get("id")==i:
                        assert "result" in r,r.get("error")
                        return r["result"]
                raise AssertionError(m)
            rpc(1,"initialize",protocolVersion=1,clientCapabilities={})
            info=rpc(2,"session/resume",sessionId=sid,cwd=str(project),mcpServers=[
                dict(type="http",name="fixture_http",url=url+"/mcp",headers=[dict(name="X-Test",value="http-value")])])
            if switch:
                options=next(x["options"] for x in info["configOptions"] if x["id"]=="model")
                names=[o for group in options for o in group.get("options",[group])]
                pro=next(o["value"] for o in names if "pro" in o["name"].lower())
                rpc(3,"session/set_config_option",sessionId=sid,configId="model",value=pro)
            rpc(4,"session/prompt",sessionId=sid,prompt=[dict(type="text",text="MSG_ID: 12345678 | MSG: usage-probe")])
            rpc(5,"session/close",sessionId=sid)
            proc.stdin.close()
            proc.wait(timeout=25)
    turn()
    ledger=state/"dsh-usage.sqlite"
    with closing(sqlite3.connect(ledger)) as db:
        def check(n):
            rows=db.execute("SELECT turn,step,model,uncached,hits,writes,output,known FROM samples ORDER BY seq").fetchall()
            print(rows,flush=True)
            assert len(rows)==n
            assert all(r[2] in ("deepseek-flash","deepseek-v4-flash") for r in rows[:3])
            assert all(r[2]=="deepseek-v4-pro" for r in rows[3:])
            assert all(r[3:]==(10,30,2,1,1) for r in rows)
        check(3)
        turn(True)
        check(6)
        db.execute("UPDATE samples SET at=0 WHERE turn=1")
        db.commit()
    assert b"usage-probe" not in ledger.read_bytes() and b"FF_DSH_RESPONSE" not in ledger.read_bytes()
    with patch("check_workbench.http",partial(http,timeout=60)), host(exe,state,project,startup_timeout=150) as base:
        topic=http(base,"/api/topics",dict(name="DSH",project=str(project)))[1]["id"]
        wid=uuid4().hex
        with closing(sqlite3.connect(state/"workbench.sqlite")) as db:
            db.execute("INSERT INTO windows(id,name,engine,project,session,topic_id) VALUES(?,?,'dsh',?,?,?)",
                (wid,"DSH test",str(project),sid,topic))
            db.commit()
        path="/api/windows/"+wid+"/dsh-usage"
        headers,events=page(base)
        with events:
            assert http(base,path)[0]==403
            status,data=http(base,path,**headers)
            print(status,data,flush=True)
            assert status==200 and data["session"]["calls"]==6 and data["today"]["calls"]==data["turn"]["calls"]==3
            assert data["turn"]["cost"]>0 and data["session"]["input"]==252
            with closing(sqlite3.connect(ledger)) as db:
                db.execute("UPDATE totals SET uncached=uncached+100000")
                db.commit()
                old=http(base,path,**headers)[1]
                assert old["session"]["partial"] and not old["session"]["known"] and old["turn"]["known"]
                db.execute("UPDATE totals SET uncached=uncached-100000")
                db.execute("UPDATE samples SET known=0 WHERE turn=2")
                db.commit()
                absent=http(base,path,**headers)[1]
                assert not absent["turn"]["known"] and absent["turn"].get("cost") is None
                db.execute("UPDATE samples SET known=1 WHERE turn=2")
                db.commit()
            if shots: subprocess.run(["node",str(Path(__file__).with_suffix(".cjs")),base,wid,shots],check=True,timeout=210)

if __name__=="__main__":
    for key in list(os.environ):
        if key.startswith(("FF_","DSH_","DEEPSEEK_")): del os.environ[key]
    with tempfile.TemporaryDirectory() as td,mock_model_and_mcp(usage_probe=True) as (url,*rest):
        run(Path(sys.argv[1]).resolve(),Path(td),url,sys.argv[2] if len(sys.argv)>2 else None)
        assert rest[-1].empty()
        print("PASS real DSH, reconnect, model switch, today, cost and full-page access")
