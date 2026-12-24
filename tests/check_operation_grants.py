"""Legacy MCP archive, pre-upgrade single-window record and restart on temporary loopback hosts."""
from contextlib import closing
from pathlib import Path
import os
from hashlib import sha256
from uuid import uuid4
import sqlite3
import sys
import tempfile

from check_plugins import WORKER, PLUGIN, agent, host, http, make_zip, multipart, page, status


def basic(spec):
    spec.update(requiredSecrets=[], skills=[])
    for key in ["TOKEN", "CERT"]:
        del spec["mcps"][0]["env"][key]


def verify(exe, root):
    project, other = root/"work", root/"other"
    project.mkdir()
    other.mkdir()
    state = root/"state"
    dbfile = state/"workbench.sqlite"
    worker = WORKER.replace('[{name:"inspect",inputSchema:{type:"object"}}]', """[
        {name:"inspect",description:{invalid:true},inputSchema:{type:"object"}},
        {name:"inspect",description:"  核对运行状态。  ",inputSchema:{type:"object"}},
        {name:"inspect",description:"重复",inputSchema:{type:"object"}},
        {name:"short",description:"   ",inputSchema:{type:"object"}},
        {name:"long",description:"a".repeat(510)+"😀余",inputSchema:{type:"object"}}]""")
    archive = make_zip(manifest_edit=basic,worker=worker)
    ops = "/api/plugins/"+PLUGIN+"/operations"
    grants = "/api/plugins/tool-grants"

    def api(route, body=None, method=None, expected=200):
        return status(http(base, route, body, method, timeout=30, **view), expected)

    def run(key, n, expected=200):
        return status(http(base, "/api/agent/commands/call_plugin_tool",
            dict(pluginId=PLUGIN,server="plugin-fixture-mcp",tool="inspect",arguments=dict(index=n)),
            timeout=30, **{"X-FF-Window-Grant":key}),expected)

    def policy(on, choice=None):
        data=api(ops+"/discover",dict(project=str(project)))
        edits=[] if choice is None else [dict(server="plugin-fixture-mcp",tool="inspect",allow=choice)]
        api(ops,dict(project=str(project),version=data["version"],enabled=on,changes=edits),"PUT",204)
        return data

    with host(exe,state,project,startup_timeout=45) as base, closing(sqlite3.connect(dbfile)) as db:
        topic=status(http(base,"/api/topics",dict(name="A",project=str(project))))["id"]
        topic2=status(http(base,"/api/topics",dict(name="B",project=str(other))))["id"]
        first,key=agent(db,topic,project,"one")
        second,key2=agent(db,topic,project,"two")
        third,key3=agent(db,topic2,other,"three")
        db.commit()
        view,stream=page(base)
        with stream:
            preview=status(multipart(base,"/api/plugins/preview",view,{},archive,"legacy.zip",metadata_part=False))
            binding=dict(scope="global",projectPath=None,enabled=True,secrets={},environment={"TARGET_REPO":"sandbox"},allowedWindows=None)
            api("/api/plugins/install",dict(previewId=preview["previewId"],binding=binding))
            card=run(key,1)["confirmationId"]
            assert run(key,1)["confirmationId"]==card
            route=f"/api/topics/{topic}/confirmations/{card}/decide"
            assert api(route,dict(decision="confirm",remember=True))["status"]=="completed"
            api(route,dict(decision="confirm",remember=True),expected=409)
            assert len(api(grants))==1 and api(grants)[0].get("description") is None
            preview=api(ops+"/discover",dict(project=str(project)))
            assert {r["tool"]:r["description"] for r in preview["tools"]} == {
                "inspect":"核对运行状态。","short":"","long":"a"*510+"…"}
            assert api(grants)[0]["description"]=="核对运行状态。"
            assert len(api(grants))==1
            db.execute("INSERT INTO plugin_tool_grants SELECT id,project,window_id,plugin,server,tool,scope_hash FROM plugin_operations")
            db.execute("DELETE FROM plugin_operations")
            db.commit()
            assert policy(False)["tools"][0]["selected"]==[first]
            assert run(key,2)["status"]=="awaiting_user"
    with host(exe,state,project,startup_timeout=45) as base:
        key,key2,key3=[uuid4().hex for _ in range(3)]
        with closing(sqlite3.connect(dbfile)) as db:
            for window,token in zip([first,second,third],[key,key2,key3]):
                db.execute("UPDATE windows SET online=1,grant_hash=? WHERE id=?",(sha256(token.encode()).hexdigest().upper(),window))
            db.commit()
        view,stream=page(base)
        with stream:
            assert not api(grants)[0]["enabled"]
            assert not policy(True)["enabled"]
            assert "content" in run(key,3)
            assert run(key2,4)["status"]=="awaiting_user"
            assert run(key3,5)["status"]=="awaiting_user"
            policy(True, True)
            assert "content" in run(key2,6)
            assert run(key3,7)["status"]=="awaiting_user"
            assert len(api(grants))==2
            policy(True,False)
            assert not api(grants)
            assert run(key,8)["status"]=="awaiting_user"
            print("PASS old archive, single window upgrade, restart, grant isolation, batch, revoke, duplicate decision")


if __name__=="__main__":
    for key in list(os.environ):
        if key.startswith("FF_"):
            del os.environ[key]
    with tempfile.TemporaryDirectory() as tmp:
        os.environ["LOCALAPPDATA"]=str(Path(tmp)/"local")
        verify(Path(sys.argv[1]).resolve(),Path(tmp).resolve())
