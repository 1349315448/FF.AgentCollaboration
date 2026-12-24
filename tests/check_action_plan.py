"""Loopback host, two synthetic local MCPs and platform actions. No external network."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from pathlib import Path
import json, os, sqlite3, subprocess, sys, tempfile, time
from check_plugins import WORKER, PLUGIN, agent, host, http, make_zip, multipart, page, status
from check_operation_grants import basic


def check(exe, root):
    project=root/"project"
    project.mkdir()
    log=root/"calls"
    worker=WORKER[:WORKER.index(' if(method!=="tools/call"')]+r'''
 if(method!=="tools/call" || params.name!=="inspect") throw Error("unknown");
 fs.appendFileSync(LOG,process.env.TARGET_REPO+" "+params.arguments.mode+"\n");
 const answer=()=>reply({content:[{type:"text",text:params.arguments.mode==="external"?JSON.stringify({status:"awaiting_user"}):params.arguments.mode}],isError:params.arguments.mode==="fail"});
 if(params.arguments.mode==="slow")setTimeout(answer,3300);else answer();
});
'''.replace("LOG",json.dumps(str(log)))
    def calls():
        return log.read_text().splitlines() if log.exists() else []

    with host(exe,root/"state",project,startup_timeout=60) as base, closing(sqlite3.connect(root/"state/workbench.sqlite")) as db:
        t=status(http(base,"/api/topics",dict(name="plan",project=str(project))))["id"]
        first,x=agent(db,t,project,"甲")
        second,y=agent(db,t,project,"乙")
        db.commit()
        view,stream=page(base)
        prefix=f"/api/topics/{t}/confirmations/"
        def api(path,body=None,expected=200,method=None):
            return status(http(base,path,body,method,timeout=40,**view),expected)
        def request(id,who=x,expected=200,**data):
            return status(http(base,"/api/agent/commands/action_plan",dict(requestId=id,**data),timeout=40,
                **{"X-FF-Window-Grant":who}),expected)
        def submit(id,steps,who=x):
            p=request(id,who,steps=steps)
            return request(id,who,planId=p["planId"])
        def decide(card,remember=False):
            return api(prefix+card+"/decide",dict(decision="confirm",remember=remember))
        def read(id):
            return db.execute("select status,request,result from user_confirmations where id=?",(id,)).fetchone()
        def plugin(name,mode):
            return dict(pluginId=name,server=name+"-mcp",tool="inspect",arguments=dict(mode=mode))
        def wait(text):
            until=time.monotonic()+10
            while len(calls())<text:
                assert time.monotonic()<until,calls()
                time.sleep(.03)

        with stream:
            for name in [PLUGIN,"ff-other-fixture"]:
                def edit(spec):
                    basic(spec)
                    spec.update(id=name)
                    spec["mcps"][0]["name"]=name+"-mcp"
                package=make_zip(manifest_edit=edit,worker=worker)
                pre=status(multipart(base,"/api/plugins/preview",view,{},package,"mock.zip",metadata_part=False))
                binding=dict(scope="global",projectPath=None,enabled=True,secrets={},environment={"TARGET_REPO":name},allowedWindows=None)
                api("/api/plugins/install",dict(previewId=pre["previewId"],binding=binding))
            a,b=plugin(PLUGIN,"slow"),plugin("ff-other-fixture","next")
            if "--ui" in sys.argv:
                steps=[dict(tool="list_schedules"),dict(tool="list_windows"),a,b,plugin(PLUGIN,"end")]
                submit("ui-check",steps)
                subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,sys.argv[3]],check=True,timeout=100)
                assert calls()==[PLUGIN+" slow"],calls()
                return
            steps=[a,dict(tool="list_windows"),b]
            request("bad-tool",expected=400,steps=[a,dict(b,tool="missing")])
            request("bad-host",expected=403,steps=[dict(tool="local_command")])
            p=request("request1",steps=steps)
            assert all(s["ask"] for s in p["steps"]) and not calls()
            request("request1",y,409,planId=p["planId"])
            card=request("request1",planId=p["planId"])["confirmationId"]
            assert request("request1",planId=p["planId"])["confirmationId"]==card
            assert not calls() and len([r for r in json.loads(read(card)[1])["Fields"] if r.get("Role")=="step"])==3
            status(http(base,prefix+card+"/flow",dict(action="terminate")),403)
            result=decide(card,True)
            assert result["status"]=="completed",result
            assert calls()==[PLUGIN+" slow","ff-other-fixture next"]
            assert request("request1")["status"]=="completed"
            print("PASS mixed scopes, zero early calls, one decision, final receipt, idempotent request")
            assert len(api("/api/plugins/tool-grants"))==3
            assert all(s["ask"] for s in request("request2",y,steps=steps)["steps"])
            partial=request("request3",steps=[a,plugin(PLUGIN,"new")])
            assert [s["ask"] for s in partial["steps"]]==[False,True]
            with ThreadPoolExecutor() as pool:
                job=pool.submit(submit,"request4",steps)
                wait(3)
                running=request("request4")
                assert running["status"]=="running",running
                current=running["confirmationId"]
                assert json.loads(read(current)[2])["StepStatuses"]==["进行中","未执行","未执行"]
                route=prefix+current+"/flow"
                api(route,dict(action="terminate"))
                assert job.result()["status"]=="failed"
                assert len(calls())==3
                assert json.loads(read(current)[2])["Resolution"]=="terminated"
                api(route,dict(action="retry"),400)
                request("other-req",y,409,resumeFrom=current)
                request("override",expected=400,resumeFrom=current,steps=[a])
                suffix=request("continue1",resumeFrom=current)
                another=request("continue2",resumeFrom=current)
                assert suffix["status"]=="preview" and len(suffix["steps"])==2
                resumed=request("continue1",planId=suffix["planId"])
                assert resumed["status"]=="awaiting_user"
                new=resumed["confirmationId"]
                request("continue2",expected=409,planId=another["planId"])
                assert request("continue1",planId=suffix["planId"])["confirmationId"]==new
                assert len(calls())==3
                assert decide(new)["status"]=="completed"
                assert calls()[3:]==["ff-other-fixture next"]
            print("PASS automatic run, visible progress, termination, reviewed suffix only, duplicate retry denied")
            bad=submit("request5",[plugin(PLUGIN,"fail"),b])["confirmationId"]
            assert decide(bad)["status"]=="failed"
            api(prefix+bad+"/flow",dict(action="retry"),400)
            assert len(calls())==5
            external=submit("external",[plugin(PLUGIN,"external"),b])["confirmationId"]
            assert decide(external)["status"]=="failed" and len(calls())==6
            assert json.loads(read(external)[2])["StepStatuses"]==["待核实","未执行"]
            print("PASS external approval not bypassed")
            request("uncertain",expected=409,resumeFrom=bad)
            request("external2",expected=409,resumeFrom=external)
            request("untrusted",expected=400,resumeFrom=external,resolution="applied")
            assert len(calls())==6
            grant=next(r for r in api("/api/plugins/tool-grants") if r["pluginId"]==PLUGIN)
            with ThreadPoolExecutor() as pool:
                revoking=pool.submit(submit,"revoking",steps)
                wait(7)
                api("/api/plugins/tool-grants/"+grant["id"],None,204,"DELETE")
                assert revoking.result()["status"]=="failed"
            request("request3",expected=409,planId=partial["planId"])
            assert len(calls())==7
            print("PASS target drift, window isolation, failure stops, uncertain replay denied, revocation")


if __name__=="__main__":
    for key in list(os.environ):
        if key.startswith("FF_"): del os.environ[key]
    with tempfile.TemporaryDirectory() as temp:
        os.environ["LOCALAPPDATA"]=str(Path(temp)/"local")
        check(Path(sys.argv[1]).resolve(),Path(temp))
