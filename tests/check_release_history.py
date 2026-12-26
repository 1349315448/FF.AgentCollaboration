"""Disposable gateway, generated credential and synthetic releases. No network GitHub."""
from check_release_plan import PLUGIN, SERVER, fixture, host, http, agent, page, multipart, status
from contextlib import closing
from pathlib import Path
import json, os, shutil, sqlite3, subprocess, sys, tempfile

TOOL = "clean_github_releases"


def row(i, tag, **extra):
    return dict(dict(id=i, tag_name=tag, published_at="2026-12-01", prerelease=False, draft=False,
                assets=[dict(id=i*10, name="app-osx-arm64.tar.gz" if i==1 else "app.zip", size=1234, state="uploaded")]), **extra)


def check(dll, root):
    project = root/"repo"
    project.mkdir()
    hook = root/"fetch.cjs"
    shutil.copyfile(Path(__file__).with_name("release_history_fetch.cjs"),hook)
    os.environ["NODE_OPTIONS"] = f'--require="{hook.as_posix()}"'
    calls = root/"calls"
    def reset(fail="", **change):
        rows = [row(i,"desktop-v1.0."+str(i)) for i in range(100,200)]
        rows.extend([row(1,"v1.0.9",**change),row(2,"signaling-v1.1.2"),row(3,"v1.0.10"),row(4,"v1.0.12"),
                     row(5,"v1.0.11"),row(6,"signaling-v1.1.10"),row(7,"v1.0.1",draft=True),
                     row(8,"v1.0.2",prerelease=True),row(9,"v1.0.3-rc.1"),row(10,"v01.1.1"),row(11,"v1.0.4",immutable=True)])
        (root/"db.json").write_text(json.dumps(dict(rows=rows,latest=5,fail=fail)))
        calls.write_text("")
    def deletes():
        return [s for s in calls.read_text().splitlines() if s.startswith("DELETE")]
    reset()
    # Raw MCP with synthetic credentials still has no host-issued approval.
    source=Path(__file__).resolve().parents[1]/"plugins"
    server=root/"raw"
    shutil.copytree(source/"workbench-release/mcp",server)
    shutil.copyfile(source/"shared/stdio.mjs",server/"stdio.mjs")
    env=dict(os.environ,RELEASE_REPO="fixture/synthetic",GITHUB_TOKEN="fixture_mock")
    env.pop("FF_APPROVED_CLEANUP",None)
    raw=dict(jsonrpc="2.0",id=1,method="tools/call",params=dict(name=TOOL,arguments=dict(workbenchMin="2.0.0",planId="a"*32)))
    result=subprocess.run(["node",server/"server.mjs"],env=env,input=json.dumps(raw)+"\n",text=True,
                          encoding="utf8",capture_output=True,check=True,timeout=10)
    assert json.loads(result.stdout)["result"]["isError"] and not calls.read_text()
    with host(dll,root/"db",project,startup_timeout=60) as base, closing(sqlite3.connect(root/"db/workbench.sqlite")) as db:
        topic = status(http(base,"/api/topics",dict(name="fixture",project=str(project))))["id"]
        first,grant = agent(db,topic,project,"A")
        second,other = agent(db,topic,project,"B")
        db.commit()
        view, stream = page(base)
        with stream:
            def api(route, body=None, method=None, code=200):
                return status(http(base,route,body,method,timeout=40,**view),code)
            def run(args, who=grant, code=200):
                return status(http(base,"/api/agent/commands/call_plugin_tool",dict(pluginId=PLUGIN,server=SERVER,
                    tool=TOOL,arguments=args),timeout=40,**{"X-FF-Window-Grant":who}),code)
            route = "/api/plugins/"+PLUGIN
            for win in [first,second]:
                api("/api/windows/"+win+"/secret-permissions",dict(allowSecretAccess=True,allowSecretManage=False),"PUT")
            package = status(multipart(base,"/api/plugins/preview",view,{},fixture(),"fixture.zip",metadata_part=False))
            binding = dict(scope="project",projectPath=str(project),enabled=True,secrets={},allowedWindows=[first,second],
                environment=dict(RELEASE_REPO="fixture/synthetic",PLATFORMS="win-x64"))
            api("/api/plugins/install",dict(previewId=package["previewId"],binding=binding))
            rev = api("/api/plugins")["plugins"][0]["revision"]
            card = api(route+"/request-missing",dict(revision=rev,topic=topic,projectPath=str(project),name="GITHUB_TOKEN"))["confirmationId"]
            prefix = f"/api/topics/{topic}/confirmations/"
            api(prefix+card+"/secret",dict(decision="save",value="fixture_"+os.urandom(16).hex()))
            tools=api(route+"/operations/discover",dict(project=str(project)))["tools"]
            assert TOOL not in [r["tool"] for r in tools]
            floor = dict(workbenchMin="1.0.10",signalingMin="1.1.10")
            assert run(dict(workbenchMin="1.0.9"))["rows"]==[]
            assert run(dict(signalingMin="2.0.0"))["rows"]==[["signaling-v1.1.2",2,1,1234,0]]
            assert [r[1] for r in run(dict(workbenchMin="2.0.0"))["rows"]]==[1,3]
            run({},code=409)
            run(dict(workbenchMin="1.2"),code=409)
            run(dict(floor,repository="wrong/repo"),code=400)
            run(dict(floor,dryRun="false"),code=400)
            reset("page")
            run(floor,code=409)
            reset()
            def preview():
                p=run(floor)
                assert p["total"]==111 and p["latest"]==5 and p["rows"]==[["v1.0.9",1,1,1234,1],["signaling-v1.1.2",2,1,1234,0]],p
                return dict(floor,planId=p["planId"])
            args=preview()
            run(args,other,409)
            run(dict(args,workbenchMin="1.0.12"),code=409)
            cid=run(args)["confirmationId"]
            run(args,code=409)
            assert cid==run(preview())["confirmationId"] and not deletes()
            def decide(cid,choice="confirm"):
                return api(prefix+cid+"/decide",dict(decision=choice))
            rejected=decide(cid,"reject")
            card=rejected["request"]
            assert not card.get("canRemember") and "Mac" in card["riskNote"] and "fixture/synthetic" in card["summary"]
            assert "v1.0.9" in card["details"] and "signaling-v1.1.2" in card["details"] and not deletes()
            print("PASS 111 releases, independent and combined floors, Latest, maxima, protected records, scope, reject, duplicate, no permanent grant")
            for failure, expected in [("change",[]),("detail",[]),("newLatest",[1]),("timeout",[1,2]),("deny",[1,2]),("",[1,2])]:
                reset()
                cid=run(preview())["confirmationId"]
                reset(failure,**({"body":"changed"} if failure=="change" else {}))
                result=decide(cid)
                print(failure or "success",result["status"],result["result"]["summary"],deletes())
                assert deletes()==["DELETE /"+str(i) for i in expected]
                assert result["status"]==("failed" if failure else "completed")
                if failure=="timeout": assert "结果不明" in result["result"]["summary"]
                if failure=="deny": assert "请求被拒绝" in result["result"]["summary"]
                assert not api("/api/plugins/tool-grants")
            reset("timeout")
            larger=dict(floor,workbenchMin="2.0.0")
            plan=run(larger)
            assert plan["assets"]==3 and plan["bytes"]==3702 and plan["macAssets"]==1
            failure=decide(run(dict(larger,planId=plan["planId"]))["confirmationId"])["result"]
            assert "未执行 1 项" in failure["summary"] and "未执行 v1.0.10" in failure["output"]
            assert deletes()==["DELETE /1","DELETE /2"]
            reset()
            cid=run(preview())["confirmationId"]
            api("/api/windows/"+first+"/secret-permissions",dict(allowSecretAccess=False,allowSecretManage=False),"PUT")
            assert decide(cid)["status"]=="failed" and not deletes()
            print("PASS snapshot, ID, partial stop, timeout, no retries, only expected release endpoints, raw denial, revoked access")


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as temp:
        root=Path(temp)
        for name in ("HOME","USERPROFILE","LOCALAPPDATA","APPDATA"):
            (root/name).mkdir()
            os.environ[name]=str(root/name)
        check(Path(sys.argv[1]).resolve(),root)
