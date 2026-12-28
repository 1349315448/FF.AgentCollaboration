"""Synthetic, loopback-only release-plan approval tests. No real signing or external writes."""
from io import BytesIO
from pathlib import Path
from contextlib import closing
import os, sqlite3, sys, tempfile, zipfile
from check_plugins import agent, host, http, multipart, page, status

PLUGIN = "ff-workbench-release"
SERVER = "workbench-release"
ROOT = Path(__file__).resolve().parents[1]


def fixture():
    data = BytesIO()
    source = ROOT/"plugins"/SERVER
    with zipfile.ZipFile(data, "w") as z:
        for path in [source/"ff-plugin.json", *sorted((source/"mcp").glob("*.mjs")), source/"skills"/SERVER/"SKILL.md"]:
            z.write(path, path.relative_to(source).as_posix())
        z.write(ROOT/"plugins/shared/stdio.mjs", "mcp/stdio.mjs")
    return data.getvalue()


def check(exe, root):
    project = root/"repo"
    directory = project/"output/workbench-release/1.2.3"
    directory.mkdir(parents=True)
    sample = directory/"FF.AgentCollaboration-win-x64.zip"
    sample.write_bytes(b"not a release")
    with host(exe,root/"db",project,startup_timeout=60) as base, closing(sqlite3.connect(root/"db/workbench.sqlite")) as db:
        t = status(http(base,"/api/topics",dict(name="fixture", project=str(project))))["id"]
        first,x = agent(db,t,project,"甲")
        second,y = agent(db,t,project,"乙")
        db.commit()
        view, stream = page(base)
        with stream:
            def api(route,body=None,method=None,code=200):
                return status(http(base,route,body,method,timeout=40,**view),code)

            def run(args,who=x,code=200,tool="release_plan"):
                return status(http(base,"/api/agent/commands/call_plugin_tool",dict(pluginId=PLUGIN,
                    server=SERVER,tool=tool,arguments=args),timeout=40,**{"X-FF-Window-Grant":who}),code)

            route = "/api/plugins/"+PLUGIN
            for window in [first,second]:
                api("/api/windows/"+window+"/secret-permissions",dict(allowSecretAccess=True,allowSecretManage=False),"PUT")
            preview = status(multipart(base,"/api/plugins/preview",view,{},fixture(),"fixture.zip",metadata_part=False))
            binding = dict(scope="project",projectPath=str(project),enabled=True,secrets={},allowedWindows=[first,second],
                environment=dict(RELEASE_REPO="fixture/synthetic",PLATFORMS="win-x64"))
            api("/api/plugins/install",dict(previewId=preview["previewId"],binding=binding))
            rev = api("/api/plugins")["plugins"][0]["revision"]
            card = api(route+"/request-missing",dict(revision=rev,topic=t,projectPath=str(project),name="GITHUB_TOKEN"))["confirmationId"]
            prefix = f"/api/topics/{t}/confirmations/"
            api(prefix+card+"/secret",dict(decision="save",value="fixture_"+os.urandom(16).hex()))
            spec = dict(project=str(project))
            def choose(changes,enable=True):
                info = api(route+"/operations/discover",spec)
                assert "release_plan" not in [r["tool"] for r in info["tools"]]
                api(route+"/operations",dict(spec,version=info["version"],enabled=enable,
                    changes=[dict(server=SERVER,tool=s,allow=True,windows=[first]) for s in changes]),"PUT",204)

            args = dict(steps="sign_offline,sign_online,publish_github_release",product="workbench",
                        version="1.2.3",notes="隔离模拟",commit="a"*40)
            plan = run(args)
            assert plan["ask"] == args["steps"].split(",")
            submit = dict(args,planId=plan["planId"])
            run(submit,y,409)
            run(dict(submit,notes="改变"),code=409)
            run(dict(dryRun=False),tool="publish_github_release",code=400)
            item = run(submit)["confirmationId"]
            run(submit,code=409)
            assert run(dict(args,planId=run(args)["planId"]))["confirmationId"]==item
            result = api(prefix+item+"/decide",dict(decision="reject"))
            assert result["status"] == "rejected"
            assert not api("/api/plugins/tool-grants")
            choose(["sign_offline","sign_online"])
            assert run(args,y)["ask"] == plan["ask"]
            partial = run(args)
            assert partial["ask"] == ["publish_github_release"]
            card = run(dict(args,planId=partial["planId"]))["confirmationId"]
            sample.write_bytes(b"drift")
            stopped=api(prefix+card+"/decide",dict(decision="confirm"))
            assert stopped["status"]=="failed" and stopped["result"]["stepStatuses"]==["失败","未执行","未执行"]
            assert [f["label"] for f in stopped["request"]["fields"] if f.get("role")=="step"]==["1 · 已允许","2 · 已允许","3 · 待授权"]
            # A changed input is only eligible after new preflight and an independent decision.
            def remaining(key,**params):
                return status(http(base,"/api/agent/commands/action_plan",dict(requestId=key,**params),
                    **{"X-FF-Window-Grant":x}))
            api(prefix+card+"/flow",dict(action="retry"),code=400)
            new=remaining("new-release",resumeFrom=card)
            assert len(new["steps"])==3 and new["status"]=="preview"
            resubmitted=remaining("new-release",planId=new["planId"])
            assert resubmitted["status"]=="awaiting_user" and resubmitted["confirmationId"]!=card
            assert api(prefix+resubmitted["confirmationId"]+"/decide",dict(decision="reject"))["status"]=="rejected"
            assert not (directory/"offline").exists()
            before = run(args)
            choose([],False)
            run(dict(args,planId=before["planId"]),code=409)
            assert run(args)["ask"] == plan["ask"]
            assert len(api("/api/plugins/tool-grants")) == 2
            run(dict(args,steps="sign_online,sign_online"),code=409)
            run(dict(args,command="unused"),code=409)
            print("PASS preview, combined decision, reject, expiry by mutation, scope, pause, replay, invalid steps")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp).resolve()
        for name in ("HOME","USERPROFILE","LOCALAPPDATA","APPDATA"):
            (root/name).mkdir()
            os.environ[name] = str(root/name)
        check(Path(sys.argv[1]).resolve(),root)
