"""Voice phase one. Local synthetic data only, optional real loopback Portal and Edge."""
import json, os, sqlite3, subprocess, sys, tempfile, time
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from pathlib import Path
from urllib.request import urlopen
from check_group_chat import agent
from check_workbench import host, http, new_id


def run(exe,case):
    folder=case/"Sample"
    folder.mkdir()
    root=case/"state"
    with host(exe,root,folder,startup_timeout=70) as base, closing(sqlite3.connect(root/"workbench.sqlite")) as db:
        def topic(name): return http(base,"/api/topics",dict(name=name,project=str(folder)))[1]["id"]
        a,b=topic("设计组"),topic("其他组")
        member,grant=agent(db,a,folder,"小林")
        stranger,_=agent(db,b,folder,"小夏")
        db.commit()
        if "--ui" in sys.argv:
            subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,sys.argv[sys.argv.index("--ui")+1],"--first"],check=True)
        page=http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]
        view={"X-FF-View":page}
        def api(route,data=None,code=200):
            status,body=http(base,"/api/voice/"+route,data,"PUT" if route=="settings" and data!=None else None,**view)
            assert status==code,(route,status,code)
            return body
        assert http(base,"/api/voice/audit")[0]==403
        api("settings",code=403)
        with urlopen(base+"/api/events?page="+page,timeout=100) as stream:
            assert stream.readline()
            defaults=api("settings")
            assert not defaults["enabled"] and defaults["defaultMode"]=="ptt" and not defaults["hasKey"]
            assert not defaults["allowRemoteVoice"] and defaults["silenceHangupSeconds"]==60 and defaults["maxCallSeconds"]==120
            api("tools/voice_map_overview",{},403)
            secret="fake-only-"+new_id()
            conf=dict(enabled=True,allowedTopicIds=[a],provider="qwen")
            cfg=api("settings",dict(conf,apiKey=secret))
            assert cfg["model"]=="qwen3.8-omni-flash"
            assert cfg["hasKey"] and cfg["keySuffix"]==secret[-4:] and "apiKey" not in cfg and cfg==api("settings")
            encrypted=db.execute("select value from settings where key='voice_settings'").fetchone()[0]
            assert secret not in encrypted and len(encrypted)>50
            assert not db.execute("select count(*) from managed_secrets").fetchone()[0]
            for change in [dict(maxCallSeconds=601),dict(silenceHangupSeconds=14),dict(endpoint="http://localhost"),dict(provider="none")]:
                api("settings",conf|change,400)
            assert api("settings",dict(conf,clearKey=True))["hasKey"]==False
            api("settings",dict(conf,apiKey=secret))
            print("PASS settings guard / defaults / protected SQLite / key write, clear and bounds")
            assert {row["name"] for row in api("tools")}=={"voice_alerts","voice_map_overview","voice_map_agents","voice_prepare_message","voice_switch_topic","voice_hangup","voice_open_view","voice_open_item"}
            before=db.execute("select * from inbox").fetchall()
            for bad in ["collab_call","receive_message","pendingInbox","approve","delete","list_secrets","publish"]:
                api("tools/"+bad,{},403)
            assert api("tools/voice_map_overview",{})["ct"]==1
            assert api("tools/voice_alerts",{})["ct"]==0
            members=api("tools/voice_map_agents",{})
            assert [v["n"] for v in members["i"]]==["小林"]
            assert member not in str(members) and a not in str(members)
            assert api("tools/voice_map_agents",dict(tn="其他组"))["er"]=="unknown_target"
            assert db.execute("select * from inbox").fetchall()==before
            tool="tools/voice_prepare_message"
            text="确认后仅发一次-"+new_id()
            msg=dict(tn="设计组",mn="小林",b=text)
            assert api(tool,dict(msg,m=stranger))["er"]=="unknown_target"
            assert http(base,"/api/voice/tools/voice_alerts",{},**view,**{"X-FF-Window-Grant":grant})[0]==403
            print("PASS eight tools / no window token / topic isolation / read-only counters")
            def prepare():return api(tool,msg)
            card=prepare()
            api("confirm",dict(card,body="altered"),409)
            api("confirm",card,409)
            for field in ("version","recipientId","topicId"):
                api("confirm",prepare()|{field:new_id()},409)
            card=prepare()
            api("cancel",card)
            api("confirm",card,409)
            card=prepare()
            api("settings",dict(conf,allowedTopicIds=[]))
            api("confirm",card,409)
            api("settings",conf)
            assert not db.execute("select count(*) from inbox").fetchone()[0]
            card=prepare()
            with ThreadPoolExecutor(2) as threads:
                results=list(threads.map(lambda _:http(base,"/api/voice/confirm",card,**view)[0],range(2)))
            assert sorted(results)==[200,409],results
            assert db.execute("select count(*) from inbox where target=?",(member,)).fetchone()[0]==1
            assert db.execute("select count(*) from chat_post where topic=?",(a,)).fetchone()[0]==1
            rows=api("audit?limit=100")
            assert len(api("audit?limit=2"))==2 and all(x not in json.dumps(rows,ensure_ascii=False) for x in (secret,text,grant))
            assert all(set(r)==set("traceId deviceId mode scope toolName targetTopicId targetRecipientId confirmCardId outcome durationMs timestampUtc reason".split()) for r in rows)
            print("PASS cancel / tamper / revocation / double confirm 200+409 / single delivery / audit projection")
            if "--expiry" in sys.argv:
                card=prepare()
                time.sleep(61)
                api("confirm",card,409)
                assert api("audit")[0]["outcome"]=="expired"
                print("PASS 60s real expiration")
            if "--portal" in sys.argv:
                from check_remote_portal import Device, signals
                key=new_id()*2
                with signals(Path(sys.argv[sys.argv.index("--portal")+1]).resolve(),case,key) as (origin,pin):
                    assert http(base,"/api/peers/signaling/settings",dict(origin=origin,fingerprint=pin,signingKey=key),"PUT")[0]==200
                    assert http(base,"/api/access/privacy/code",dict(code="4411"),"PUT",**view)[0]==204
                    code=http(base,"/api/access/devices/key",{},**view)[1]["code"]
                    card=prepare()
                    with closing(Device(origin,code,"Phone")) as enroll: credential=enroll.credential
                    with closing(Device(origin,credential,"Phone")) as phone:
                        status,payload=phone.request("/api/page","POST",headers={"X-FF-Page":"open"})
                        assert status==200
                        remote=json.loads(payload)
                        headers={"X-FF-View":remote,"Content-Type":"application/json"}
                        assert phone.request("/api/events?page="+remote,stream=True)[0]==200
                        assert phone.request("/api/voice/settings","PUT",dict(conf,apiKey="fake-key",allowRemoteVoice=True),headers)[0]==403
                        assert phone.request("/api/voice/tools/voice_map_overview","POST",{},headers)[0]==403
                        status,payload=phone.request("/api/voice/settings",headers=headers)
                        assert status==200 and secret not in payload.decode() and not json.loads(payload)["allowRemoteVoice"]
                        api("confirm",card,403)
                        assert http(base,"/api/access/privacy/unlock",{"code":"4411"},**view)[0]==204
                        assert http(base,"/api/voice/confirm",card,**view)[0] in (403,409)
                        print("PASS paired Portal read-only / local privacy lock invalidates card")
        if "--chat" in sys.argv:
            subprocess.run(["node",Path(__file__).with_name("check_chat_ack.cjs"),base],check=True,timeout=80)
        if "--ui" in sys.argv:
            subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,sys.argv[sys.argv.index("--ui")+1]],check=True)

if __name__=="__main__":
    for name in list(os.environ):
        if name.startswith("FF_"): del os.environ[name]
    with tempfile.TemporaryDirectory() as tmp:
        os.environ["LOCALAPPDATA"]=str(Path(tmp)/"profile")
        run(Path(sys.argv[1]).resolve(),Path(tmp))
