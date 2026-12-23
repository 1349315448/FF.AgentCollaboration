"""Run only against the isolated voice_test_build host. No real accounts, calls or projects."""
import json,os,sqlite3,sys,tempfile,threading,time,subprocess
from contextlib import closing
from pathlib import Path
from urllib.request import urlopen
from websockets.sync.server import serve
from websockets.sync.client import connect
from check_voice_live import tls
from check_group_chat import agent
from check_workbench import host,http,new_id

def run(tmp,exe):
    folder=tmp/"synthetic"
    root=tmp/"data"
    folder.mkdir()
    peers=[]
    failures=[]
    def provider(ws):
        try:
            session=json.loads(ws.recv(timeout=10))["session"]
            overview=session["instructions"].split("首屏：")[1]
            assert len(overview)<=600 and str(tmp) not in overview
            print("L0",len(overview))
            peers.append((ws,json.loads(overview)))
            ws.send('{"type":"session.updated"}')
            done.wait(100)
        except Exception as e:
            failures.append(e)
            raise
    done=threading.Event()
    with serve(provider,"127.0.0.1",0,ssl=tls(tmp),compression=None) as server:
        threading.Thread(target=server.serve_forever,daemon=True).start()
        endpoint="wss://127.0.0.1:"+str(server.socket.getsockname()[1])+"/realtime"
        with host(exe,root,folder,startup_timeout=65) as base,closing(sqlite3.connect(root/"workbench.sqlite")) as db:
            projects=[folder/str(i)/("Code" if i<2 else "项目"+str(i)) for i in range(10)]
            for p in projects:p.mkdir(parents=True)
            topics=[new_id() for i in range(31)]
            for i,t in enumerate(topics):
                name={0:"Code",3:"Ｃｏｄｅ",30:"未授权组"}.get(i,"组"+str(i))
                db.execute("INSERT INTO topics(id,name,project,goal) VALUES(?,?,?,?)",
                    (t,name,str(projects[i%30//3]),"原始目标禁止发送"))
            ids=[]
            for i in range(100):
                name={0:"小林",1:"长名字"*12,2:"sk-dummy-secret",3:"D:\\private\\file",4:"员工-"+new_id(),5:"🎧"*20}.get(i,"成员"+str(i))
                w,_=agent(db,topics[i%29],projects[i%29//3],name)
                ids.append(w)
            agent(db,topics[30],folder,"隔离用户")
            db.execute("update windows set online=0,idle_sleeping=(id=?)",(ids[0],))
            for i in range(37):
                post=new_id()
                db.execute("insert into chat_post(id,topic,source,sender,project,body,files) values(?,?,?,?,?,?,?)",
                    (post,topics[0 if i<7 else 30],ids[0],"小林",str(folder),"绝密正文","[]"))
                if i==0:
                    db.execute("insert into user_confirmations(id,topic,requester,name,project,request,status) values(?,?,?,?,?,?,'pending')",
                        (post,topics[0],ids[0],"小林",str(folder),json.dumps({"kind":"approval","title":"绝密正文"})))
                    continue
                db.execute("insert into workbench_alert(id,post,kind,sender) values(?,?,'interrupt','小林')",(post,post))
            db.commit()
            page=http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]
            headers={"X-FF-View":page}
            def save(groups):
                status,_=http(base,"/api/voice/settings",dict(enabled=True,provider="openai",allowedTopicIds=groups,
                    apiKey="dummy-"+new_id(),endpoint=endpoint,maxCallSeconds=180),"PUT",**headers)
                assert status==200,status
            def receive(client):
                while True:
                    msg=json.loads(client.recv(timeout=5))
                    if msg["type"]!="stage":return msg
            def open_call():
                client=connect("ws"+base[4:]+"/api/voice/session?page="+page+"&mode=continuous&view=chat&topic="+topics[3],origin=base,proxy=None)
                assert json.loads(client.recv(timeout=12))["type"]=="ready"
                return client
            sizes={}
            measurements=[]
            def call(tool,limit=1200,**args):
                ws=peers[-1][0]
                ws.send(json.dumps(dict(type="response.function_call_arguments.done",call_id=new_id(),name="voice_"+tool,arguments=json.dumps(args))))
                raw=json.loads(ws.recv(timeout=12))["item"]["output"]
                assert len(raw)<=limit and all(x not in raw for x in [*topics,*ids,"sk-dummy","private","绝密正文","未授权组","隔离用户","原始目标",str(tmp)]),raw
                measurements.append(len(raw))
                sizes[limit]=max(sizes.get(limit,0),len(raw))
                return json.loads(raw)
            def scan(tool,n,limit=1200,**args):
                first=len(measurements)
                result=[]
                while True:
                    data=call(tool,limit,**args)
                    assert data["ok"] and data["ct"]==n and data["ts"]>0
                    assert len(data["i"])<=(8 if limit==1200 else 5)
                    result.extend(data["i"])
                    if not data["c"]:break
                    assert data["i"]
                    args["c"]=data["c"]
                assert len(set(next(x[k] for k in ("m","a","t","p") if k in x) for x in result))==len(result)==n
                print("MAP",tool,n,len(measurements)-first,sum(measurements[first:]))
                return result
            with urlopen(base+"/api/events?page="+page,timeout=180) as stream:
                assert stream.readline()
                save(topics[:30])
                with open_call() as client:
                    l0=peers[-1][1]
                    assert l0["ct"]==dict(pc=10,tc=30,mc=100,w=0)
                    assert l0["at"]["tn"]=="Code" and l0["vw"]=="chat" and l0["c"]=="3"
                    ps=scan("map_overview",10)
                    assert ps[:3]==l0["i"]
                    groups=[g for p in ps for g in scan("map_overview",3,p=p["p"])]
                    assert sum(g["mc"] for g in groups)==100 and any(g["mc"]==0 for g in groups)
                    assert call("map_overview",pn="Code")["er"]=="ambiguous_target"
                    choices=call("switch_topic",tn="Code")
                    assert choices["er"]=="ambiguous_target" and len(choices["i"])==2
                    people=scan("map_agents",100)
                    assert all(m["tk"] is None for m in people)
                    sleeper=scan("map_agents",1,900,st="sleeping")[0]
                    assert sleeper["n"]=="小林"
                    assert sum(m["st"]=="offline" for m in people)==99
                    assert call("map_agents",900,st="offline")["ct"]==99
                    assert scan("map_agents",1,900,m=sleeper["m"])[0]["n"]=="小林"
                    assert call("map_agents",tn="未授权组")["er"]=="unknown_target"
                    assert call("delete")["er"]=="unsupported_action"
                    alerts=scan("alerts",7,900)
                    assert {a["d"] for a in alerts}=={"异常停工","待审批"}
                    assert all(a["tn"]=="Code" and a["mn"]=="小林" for a in alerts)
                    print("PASS 10 projects / 30 topics / 100 agents / empty topic / 2 Code / state / alerts / redaction / page maxima",sizes)
                    save(topics[1:30])
                    assert receive(client)["outcome"]=="blocked"
                time.sleep(.25)
                save(topics[:30])
                with open_call() as client:
                    assert call("map_agents",m=sleeper["m"])["er"]=="unknown_target"
                    client.send('{"type":"cancel"}')
                    assert receive(client)["outcome"]=="cancelled"
                print("PASS grant revocation stops session and old refs expire")
                remote=new_id()
                db.execute("insert into fed_remote(id,window_id,endpoint,pin,provider,claim,purpose,name,agent,status,online,connected) values(?,?,?,'',?,'','test','节点甲','外协甲','approved',1,1)",(remote,ids[0],"https://127.0.0.1:1",new_id()))
                db.execute("insert into fed_remote_topic(remote,topic) values(?,?)",(remote,topics[0]))
                db.commit()
                def api(path,obj,expected=200):
                    status,data=http(base,"/api/voice/"+path,obj,**headers)
                    assert status==expected,(status,data)
                    return data
                def draft():
                    return api("tools/voice_prepare_message",dict(mn="外协甲",b="收到"))
                def quota(paused,remaining):
                    db.execute("update fed_remote set quota_snapshot=? where id=?",(json.dumps(dict(Mode="total",Limit=3,Remaining=remaining,Paused=paused,ResetsAt=None)),remote))
                    db.commit()
                quota(False,2)
                card=draft()
                assert card["external"] and not api("eligible",card)
                quota(True,2)
                api("confirm",card,403)
                assert draft()["er"]=="external_denied"
                quota(False,0)
                assert draft()["er"]=="external_denied"
                quota(False,1)
                api("confirm",draft())
                assert db.execute("select count(*) from fed_outbox where remote=?",(remote,)).fetchone()[0]==1
                print("PASS external manual only / paused on confirm / zero quota / exactly one outbound")
                link,peer=new_id(),new_id()
                db.execute("UPDATE topics SET leader_window_id=? WHERE id=?",(ids[0],topics[0]))
                db.execute("""INSERT INTO fed_grant(id,window_id,node,name,ip,purpose,status,claim_hash,kind)
                    VALUES(?,?,?,'合成节点','','组合作','approved',?,'group')""",(link,ids[0],new_id(),new_id()))
                roster=dict(topic=new_id(),name="外部组",leader=peer,active=True,
                            members=[dict(id=peer,name="组成员乙",engine="codex",online=True)])
                db.execute("""INSERT INTO fed_group_link(id,topic,invited_window,peer_node,peer_user,roster,peer_status,members,member_mode)
                    VALUES(?,?,?,?,'合成节点',?,'approved',?,'client')""",
                    (link,topics[0],ids[0],new_id(),json.dumps(roster),json.dumps([ids[0]])))
                db.commit()
                def group_draft():
                    return api("tools/voice_prepare_message",dict(mn="组成员乙",b="收到"))
                card=group_draft()
                assert card.get("external") and not api("eligible",card),card
                api("confirm",card)
                assert db.execute("select count(*) from fed_group_mail").fetchone()[0]==1
                roster["repliesOnly"]=True
                db.execute("update fed_group_link set roster=? where id=?",(json.dumps(roster),link))
                db.commit()
                assert group_draft()["er"]=="unknown_target"
                print("PASS external group / manual confirm / replies-only excluded")
                assert not failures
            done.set()

if __name__=="__main__":
    for name in list(os.environ):
        if name.startswith("FF_"):del os.environ[name]
    with tempfile.TemporaryDirectory() as tmp:
        os.environ["LOCALAPPDATA"]=str(Path(tmp)/"profile")
        run(Path(tmp),Path(sys.argv[1]).resolve())
