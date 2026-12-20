"""Regression for project profiles and variable visibility. Uses only temporary loopback hosts."""
from contextlib import closing
from copy import deepcopy
from io import BytesIO
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
from uuid import uuid4
from zipfile import ZipFile

from check_file_secrets import agent, host, http, multipart, page

demo = Path(__file__).resolve().parents[1] / "plugins/profiles-demo"
manifest = json.loads((demo / "ff-plugin.json").read_text(encoding="utf8"))


def archive(spec, instrument=False):
    content = BytesIO()
    source = (demo / "server.mjs").read_text(encoding="utf8")
    if instrument:
        # The fixture asserts the process environment locally. Never print its contents.
        source = '''import fs from "node:fs";
const env=process.env;
fs.appendFileSync("launch-count","1");
const fields=Object.keys(env).filter(k=>k.startsWith("FF_PROFILE_"));
if(!env.FF_PROFILE_ALIAS && fields.length) throw Error("credentials during discovery");
if(env.FF_PROFILE_ALIAS && (fields.length!==6 || env.FF_PROFILE_FIELD_TOKEN!=="synthetic-"+env.FF_PROFILE_ALIAS ||
  env.FF_P0_WINDOW_GRANT)) throw Error("profile boundary");
''' + source
    with ZipFile(content, "w") as z:
        z.writestr("ff-plugin.json", json.dumps(spec, ensure_ascii=False))
        z.writestr("server.mjs", source)
    return content.getvalue()


def run(exe, root, shots):
    project, state = root / "project", root / "state"
    project.mkdir()
    os.environ["LOCALAPPDATA"] = str(root / "local")
    code = uuid4().hex[:10]
    marker = "synthetic-" + uuid4().hex
    with host(exe, state, project, startup_timeout=40) as base:
        view, events = page(base)
        with events:
            status, old = http(base, "/api/secrets", dict(name="HIDDEN", scope="global", value=marker), **view)
            assert status == 200
    database = state / "workbench.sqlite"
    with closing(sqlite3.connect(database)) as db:
        db.execute("ALTER TABLE managed_secrets DROP COLUMN plain")
        db.commit()
    with host(exe, state, project, startup_timeout=40) as base, closing(sqlite3.connect(database)) as db:
        topic = http(base, "/api/topics", dict(name="配置验证", project=str(project)))[1]["id"]
        win, grant = agent(db, topic, project, "配置测试")
        peer, other = agent(db, topic, project, "第二窗口")
        db.commit()
        view, events = page(base)

        def api(path, body=None, method=None, expected=200, headers=None):
            status, result = http(base, path, body, method, timeout=35, **(headers if headers is not None else view))
            assert status == expected, (path, status, expected)
            return result

        def command(name, args, who=grant, expected=200):
            return api("/api/agent/commands/"+name, args, expected=expected, headers={"X-FF-Window-Grant": who})

        def reveal(password, status, **kw):
            return api("/api/secrets/"+old["id"]+"/reveal", dict(code=password), expected=status, **kw)

        with events:
            for window in [win, peer]:
                api(f"/api/windows/{window}/secret-permissions", dict(allowSecretAccess=True, allowSecretManage=True), "PUT")
            catalog = api("/api/secrets")
            assert not catalog["secrets"][0].get("plain") and marker not in str(catalog)
            assert "先" in reveal(code, 409)["error"]
            api("/api/access/privacy/code", {"code":code}, "PUT", 204)
            reveal(code, 403, headers={})
            reveal(code, 403, headers={**view, "X-FF-Window-Grant":grant})
            reveal(code, 403, headers={**view, "X-FF-Access":"unlock"})
            assert reveal(code, 200)["value"] == marker
            api("/api/secrets/"+old["id"], dict(plain=True, revision=old["revision"]), "PUT", 400)
            plain = api("/api/secrets", dict(name="VISIBLE", scope="global", plain=True, value="plain-example"))
            changed = api("/api/secrets/"+plain["id"], dict(revision=plain["revision"], value="edited-value"), "PUT")
            assert api("/api/secrets")["plainValues"] == {changed["id"]:"edited-value"}
            api("/api/secrets/"+plain["id"]+"/reveal", dict(code=code), expected=400)
            assert "edited-value" not in str(command("list_secrets", {}))
            assert marker not in str(command("list_secrets", {}))
            for _ in range(5):
                reveal("incorrect", 403)
            assert "频繁" in reveal(code, 403)["error"]
            print("PASS legacy ciphertext, plain edit, no downgrade, no Agent value, live page, lock code required and throttled")

            def stage(spec, success=False):
                status, result = multipart(base, "/api/plugins/preview", view, {}, archive(spec, True),
                                           "servers.zip", metadata_part=False)
                assert status == (200 if success else 400), (status, str(result)[:90])
                return result

            for mutate in [
                lambda spec: spec["mcps"][0]["env"].update(PATH="bad"),
                lambda spec: spec["mcps"][0]["env"].update(FF_PROFILE_FIELD_ADDRESS="bad"),
                lambda spec: spec["profiles"]["fields"][0].update(envVar="LD_PRELOAD"),
                lambda spec: spec["profiles"]["fields"][3].update(public=True),
                lambda spec: spec["profiles"]["fields"][0].update(name="REGION"),
                lambda spec: spec["profiles"]["fields"][0].update(name="a"*33),
                lambda spec: spec["profiles"]["fields"][0].update(label="b"*65),
                lambda spec: spec["profiles"]["fields"][1].update(options=list(map(str,range(33)))),
                lambda spec: spec["profiles"].update(fields=[dict(name="f"+str(i),label="x",type="text") for i in range(17)]),
                lambda spec: spec["profiles"]["tools"][0].update(directory="../tmp"),
            ]:
                spec = deepcopy(manifest)
                mutate(spec)
                stage(spec)
            print("PASS rejected invalid manifest fields, static environment collisions and preview traversal")
            plugin = api("/api/plugins/install", {"previewId":stage(manifest, True)["previewId"]})["plugin"]
            rows = []
            for i, alias in enumerate(["Alpha","Beta"]):
                key = api("/api/secrets", dict(name="S"+alias, scope="project", projectPath=str(project), value="synthetic-"+alias))
                rows.append(dict(alias=alias, values=dict(token=key["id"],address=alias+".example.test",
                    tls=not i,region=["北区","南区"][i]), allowedWindows=[win,peer] if i else [win]))
            ident = manifest["id"]

            def save(entries, status=200):
                nonlocal plugin
                binding = dict(scope="project",projectPath=str(project),enabled=True,allowedWindows=[win,peer],
                               secrets={},environment={},profiles=entries)
                result = api("/api/plugins/"+ident+"/bindings", dict(revision=plugin["revision"],binding=binding),"PUT",status)
                if status == 200:
                    plugin = result["plugin"]

            for patch in [dict(address="${secret:HIDDEN}"), dict(address="t"*1025), dict(tls="false"), dict(token=""),dict(extra="unknown")]:
                save([dict(rows[0], values={**rows[0]["values"],**patch})],400)
            save(rows*33,400)
            save(rows)

            def call(tool, args, who=grant, expected=200):
                return command("call_plugin_tool", dict(pluginId=ident,server="servers",tool=tool,arguments=args),who,expected)

            def decide(card):
                return api(f"/api/topics/{topic}/confirmations/{card['confirmationId']}/decide",dict(decision="confirm"))

            def operation(card):
                posts=api(f"/api/topics/{topic}/chat")
                return next(p["confirmation"]["request"]["operation"] for p in posts if p["id"]==card["confirmationId"])

            tools = command("list_plugin_tools", dict(pluginId=ident))["tools"]
            assert sorted(t["name"] for t in tools)==["describe_server","inspect_plan","list_servers"]
            ledger = project/"launch-count"
            assert ledger.read_text()=="1"
            listing = json.loads(call("list_servers",{},other)["content"][0]["text"])
            assert listing==[{"alias":"Beta","configured":True,"region":"南区"}] and ledger.read_text()=="1"
            call("describe_server",dict(profile="Alpha"),other,403)
            assert ledger.read_text()=="1"
            requests=[call("describe_server",dict(profile=r["alias"])) for r in rows]
            assert operation(requests[0])["batchKey"]!=operation(requests[1])["batchKey"]
            assert operation(requests[0])["review"] is False
            for i in [1,0]:
                card=decide(requests[i])
                assert card["status"]=="completed" and card["request"].get("canRemember")
                result=json.loads(json.loads(card["result"]["output"])["content"][0]["text"])
                assert result["alias"]==rows[i]["alias"] and result["https"]==(not i)
            assert ledger.read_text()=="111"
            (project/"plans").mkdir()
            (project/"plans/demo.md").write_text("preview")
            call("inspect_plan",dict(profile="Alpha",file="../demo.md"),expected=400)
            review=call("inspect_plan",dict(profile="Alpha",file="demo.md"))
            op=operation(review)
            assert not op.get("batchKey") and op["projectFile"]=="plans/demo.md"
            save(rows[1:])
            assert decide(review)["status"]=="failed" and ledger.read_text()=="111"
            save(rows)
            print("PASS two servers, 0 launches listing, discovery without variables, 1 selected secret, isolated approvals, revoked preview")
            private = deepcopy(manifest)
            private["version"]="1.0.1"
            private["profiles"]["fields"][1]["public"]=False
            def upgrade(spec):
                return api("/api/plugins/install", {"previewId":stage(spec,True)["previewId"]})["plugin"]
            plugin = upgrade(private)
            assert plugin["bindings"][0]["binding"]["profiles"] == rows
            assert json.loads(call("list_servers", {},other)["content"][0]["text"]) == [{"alias":"Beta","configured":True}]
            # A new manifest cannot publish a previously private field of any saved profile.
            for _ in range(8):
                stage(dict(manifest,version="1.0.2"))
            # Rejected upgrades must not exhaust the preview cache.
            plugin = upgrade(dict(private, version="1.0.3"))
            assert plugin["bindings"][0]["binding"]["profiles"] == rows
            assert ledger.read_text()=="111"
            print("PASS compatible upgrade retains IDs and windows, 8 rejected upgrades leave preview capacity available")
            ops="/api/plugins/"+ident+"/operations"
            def discover(profile="Beta"):
                return api(ops+"/discover",dict(project=str(project),profile=profile))
            def update(data,enabled,allow=None,profile="Beta",expected=204):
                changes=[] if allow is None else [dict(server="servers",tool="describe_server",allow=allow)]
                api(ops,dict(project=str(project),profile=profile,enabled=enabled,version=data["version"],changes=changes),"PUT",expected)
            first=discover()
            assert len(first["windows"])==2 and len(first["tools"])==2 and not any(t["selected"] for t in first["tools"])
            queued=call("describe_server",dict(profile="Beta"))
            update(first,True,True)
            update(first,True,True,expected=409)
            assert call("describe_server",dict(profile="Beta"))==queued
            assert decide(queued)["status"]=="completed"
            assert "content" in call("describe_server",dict(profile="Beta"),other)
            assert "content" in call("describe_server",dict(profile="Beta"))
            alpha=call("describe_server",dict(profile="Alpha"))
            assert alpha["status"]=="awaiting_user"
            assert api(f"/api/topics/{topic}/confirmations/{alpha['confirmationId']}/decide",
                dict(decision="confirm",remember=True))["status"]=="completed"
            assert len(api("/api/plugins/tool-grants"))==3
            update(discover(),False)
            for alias in ["Alpha","Beta"]:
                card=call("describe_server",dict(profile=alias))
                assert card["status"]=="awaiting_user" and not decide(card)["request"].get("canRemember")
            assert all(not g["enabled"] for g in api("/api/plugins/tool-grants"))
            update(discover("Alpha"),True,profile="Alpha")
            assert "content" in call("describe_server",dict(profile="Beta"))
            assert "content" in call("describe_server",dict(profile="Alpha"))
            update(discover(),True,False)
            assert len(api("/api/plugins/tool-grants"))==1
            stale=discover()
            save(rows)
            update(stale,True,True,expected=409)
            assert not api("/api/plugins/tool-grants")
            print("PASS project policies, independent profiles, master pause/restore, stale edit, pending dedup and revoke")
            if shots:
                api("/api/access/privacy/code", {"code":"24681357"}, "PUT", 204)
                subprocess.run(["node",str(Path(__file__).with_suffix(".cjs")),base,str(shots)],check=True,timeout=190)
        inactive = api("/api/page", {},headers={"X-FF-Page":"open"})
        reveal(code,403,headers={"X-FF-View":inactive})
        assert marker.encode() not in database.read_bytes()
        print("PASS inactive page denied and secret absent in SQLite")


if __name__=="__main__":
    for key in list(os.environ):
        if key.startswith("FF_"):
            del os.environ[key]
    with tempfile.TemporaryDirectory() as tmp:
        run(Path(sys.argv[1]).resolve(), Path(tmp).resolve(), Path(sys.argv[2]).resolve() if len(sys.argv)>2 else None)
