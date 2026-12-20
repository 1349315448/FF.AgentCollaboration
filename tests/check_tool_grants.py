"""Run the reviewed lx-tools ZIP against loopback only. No production service or credentials."""
from contextlib import closing, ExitStack
from hashlib import sha256
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from threading import Thread
import json
import os
import subprocess
import sqlite3
import sys
import tempfile

from check_plugins import agent, host, http, multipart, page, status


class Mock(BaseHTTPRequestHandler):
    def send(self, data):
        self.send_response(200)
        self.send_header("Content-Type","application/json")
        self.end_headers()
        self.wfile.write(json.dumps(data).encode())

    def do_POST(self):
        assert self.path=="/Public/Quick"
        self.send(dict(success=True,data="fixture-login"))

    def do_GET(self):
        assert self.path.startswith("/Agent/categories?")
        self.send(dict(items=["测试"*2300]))

    def log_message(self,*args):
        pass


def verify(dll,archive,root):
    assert sha256(archive).hexdigest()=="ae4f139168f4bfa2d07f084929bea6de8dd213d8bae22eca41199811abf21c6e"
    repo=root/"project"
    repo.mkdir()
    state=root/"state"
    with ThreadingHTTPServer(("127.0.0.1",0),Mock) as svc, host(dll,state,repo,startup_timeout=60) as base, closing(sqlite3.connect(state/"workbench.sqlite")) as db, ExitStack() as stack:
        Thread(target=svc.serve_forever,daemon=True).start()
        stack.callback(svc.shutdown)
        topic=status(http(base,"/api/topics",dict(name="测试",project=str(repo))))["id"]
        first,grant=agent(db,topic,repo,"first")
        second,other=agent(db,topic,repo,"other")
        db.commit()
        view,stream=page(base)
        with stream:
            def api(route,body=None,method=None,code=200):
                return status(http(base,"/api/"+route,body,method,timeout=25,**view),code)
            def call(keyword="first",key=grant,tool="categories"):
                return status(http(base,"/api/agent/commands/call_plugin_tool",
                    dict(pluginId="lx-tools",server="lx-tools",tool=tool,arguments={"keyword":keyword}),
                    timeout=25,**{"X-FF-Window-Grant":key}))
            def confirm(card,remember=True,code=200):
                return api(f"topics/{topic}/confirmations/{card}/decide",dict(decision="confirm",remember=remember),code=code)
            def permission(window,access=True):
                api(f"windows/{window}/secret-permissions",dict(allowSecretManage=False,allowSecretAccess=access),"PUT")
            for window in [first,second]:
                permission(window)
            for name,value in [("LX_TOOLS_URL",f"http://127.0.0.1:{svc.server_port}"),("LX_QUICK_CODE","test-only")]:
                api("secrets",dict(scope="project",projectPath=str(repo),name=name,value=value))
            preview=status(multipart(base,"/api/plugins/preview",view,{},archive,"plugin.zip",metadata_part=False))
            binding=dict(scope="project",projectPath=str(repo),enabled=True,secrets={},environment={},allowedWindows=[first,second])
            plugin=api("plugins/install",dict(previewId=preview["previewId"],binding=binding))["plugin"]
            grants="plugins/tool-grants"
            status(http(base,"/api/"+grants),403)
            if "--ui" in sys.argv:
                reads=[call(k)["confirmationId"] for k in ["a","b"]]
                writes=[call(k,tool="category_create")["confirmationId"] for k in ["x","y"]]
                subprocess.run(["node",Path(__file__).with_name("check_confirmation_batches.cjs"),base,topic,"grants"],
                               check=True,timeout=120)
                view,refreshed=page(base)
                stack.enter_context(refreshed)
                states=[db.execute("select status from user_confirmations where id=?",(c,)).fetchone()[0] for c in reads+writes]
                assert states==["completed","completed","rejected","rejected"],states
                record,=api(grants)
                assert record["tool"]=="categories" and record["windowId"]==first
                assert "confirmationId" not in call("new-keyword")
                api(grants+"/"+record["id"],method="DELETE",code=204)
                print("PASS persistent read grant from drawer, write requests rejected, no auto-grant on writes")
            write=call(tool="category_create")["confirmationId"]
            assert api(f"topics/{topic}/confirmations/{write}/decide",dict(decision="reject"))["status"]=="rejected"
            assert api(grants)==[]
            once=confirm(call()["confirmationId"],False)
            assert once["request"]["canRemember"] and once["status"]=="completed",once.get("result",{}).get("summary")
            assert "超过群聊回执上限" in once["result"]["output"] and not api(grants)
            card=call()["confirmationId"]
            assert confirm(card)["status"]=="completed"
            confirm(card,code=409)
            record,=api(grants)
            assert record["windowId"]==first and record["tool"]=="categories" and "scopeHash" not in record
            assert not call("another").get("isError",False) and "confirmationId" not in call("changed")
            assert call(key=other)["confirmationId"] and call(tool="category")["confirmationId"]
            api(grants+"/"+record["id"],method="DELETE",code=204)
            assert not api(grants)
            assert confirm(call()["confirmationId"])["status"]=="completed"
            secret=next(row for row in api("secrets")["secrets"] if row["name"]=="LX_QUICK_CODE")
            api("secrets/"+secret["id"],dict(name=secret["name"],scope="project",projectPath=str(repo),
                revision=secret["revision"],value="fixture-rotated"),"PUT")
            assert not api(grants)
            assert confirm(call()["confirmationId"])["status"]=="completed"
            permission(first,False)
            permission(first)
            assert not api(grants)
            assert confirm(call()["confirmationId"])["status"]=="completed"
            api("plugins/lx-tools/bindings",dict(revision=plugin["revision"],binding=dict(binding,allowedWindows=[second])),"PUT")
            assert not api(grants)
            print("PASS scope, one-shot, repeated read, write rejection, Chinese notice, revoke, secret rotation and permission reset")


if __name__=="__main__":
    with tempfile.TemporaryDirectory(prefix="ff-grants-") as tmp:
        for key in list(os.environ):
            if key.startswith("FF_"): del os.environ[key]
        os.environ["LOCALAPPDATA"]=str(Path(tmp)/"local")
        verify(Path(sys.argv[1]).resolve(),Path(sys.argv[2]).read_bytes(),Path(tmp).resolve())
