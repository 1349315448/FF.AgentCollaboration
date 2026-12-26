"""Exercise group authorization and background-task views with isolated workbenches."""
from contextlib import closing
from hashlib import sha256
from pathlib import Path
from urllib.request import urlopen
from unittest.mock import patch
from uuid import uuid4
import json
import os
import sqlite3
import subprocess
import sys
import tempfile

from check_group_chat import agent
from check_workbench import host, http


def build(source, case, *dependencies):
    folder=case/source.stem
    folder.mkdir()
    (folder/"Program.cs").write_bytes(source.read_bytes())
    for dependency in dependencies:
        (folder/dependency.name).write_bytes(dependency.read_bytes())
    (folder/"Fixture.csproj").write_text("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
        <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>
        <Nullable>enable</Nullable><UseAppHost>false</UseAppHost></PropertyGroup>
        <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/></ItemGroup></Project>""",encoding="utf8")
    config=folder/"NuGet.Config"
    config.write_text("<configuration><packageSources><clear/></packageSources></configuration>",encoding="utf8")
    subprocess.run(["dotnet","build","/m:2",folder/"Fixture.csproj","--configfile",config,"--disable-build-servers","-v:q"],
                   check=True,timeout=75)
    return folder/"bin/Debug/net10.0/Fixture.dll"


def verify(exe, case, output, baseline):
    left_root,right_root,left_project,right_project=(case/name for name in ("left","right","project-a","project-b"))
    left_project.mkdir()
    right_project.mkdir()
    pair=build(Path(__file__).with_name("GroupShareFixture.cs"),case)
    workstation=build(Path(__file__).with_name("WorkstationTaskFixture.cs"),case)
    reconciler=Path(__file__).resolve().parents[1]/"src/FF.AgentCollaboration/Application/Workspace/WindowActivityReconciler.cs"
    activity_fixture=build(Path(__file__).with_name("WindowActivityFixture.cs"),case,reconciler)
    subprocess.run(["dotnet",activity_fixture],check=True,timeout=15)

    def call(fixture,*args,payload=None,denied=False):
        process=subprocess.run(["dotnet",fixture,exe,*args],input=json.dumps(payload) if payload is not None else None,
                               check=False,capture_output=True,text=True,encoding="utf8",timeout=15)
        if denied:
            assert process.returncode!=0 and "upload_disabled" in process.stderr
            return
        assert process.returncode==0,process.stderr
        return json.loads(process.stdout)

    # Start with an upgraded copy of the old schema when a baseline is supplied.
    legacy=uuid4().hex
    if baseline:
        with host(baseline,left_root,left_project) as old, closing(sqlite3.connect(left_root/"workbench.sqlite")) as db:
            topic=http(old,"/api/topics",{"name":"旧组"})[1]["id"]
            lead,_=agent(db,topic,left_project,"旧组长")
            db.execute("UPDATE topics SET leader_window_id=? WHERE id=?",(lead,topic))
            db.execute("""INSERT INTO fed_grant(id,window_id,node,name,ip,purpose,status,claim_hash,kind)
                VALUES(?,?,?,'旧端','','旧权限','approved',?,'group')""",(legacy,lead,uuid4().hex,uuid4().hex))
            db.execute("""INSERT INTO fed_group_link(id,topic,invited_window,peer_node,roster,peer_status,members)
                VALUES(?,?,?,?,?,'approved',?)""",(legacy,topic,lead,uuid4().hex,
                json.dumps(dict(topic=uuid4().hex,name="旧外组",leader=uuid4().hex,members=[],active=False)),json.dumps([lead])))
            db.commit()

    with host(exe,left_root,left_project) as left, host(exe,right_root,right_project) as right, \
         closing(sqlite3.connect(left_root/"workbench.sqlite")) as db, closing(sqlite3.connect(right_root/"workbench.sqlite")) as other:
        def api(base,route,body=None,method=None,code=200,**headers):
            status,result=http(base,"/api/"+route,body,method,**headers)
            assert status==code,(route,status,result)
            return result

        def group(base,store,project,name,names):
            ident=api(base,"topics",{"name":name,"project":str(project)})["id"]
            roster=[agent(store,ident,project,title) for title in names]
            store.execute("UPDATE topics SET leader_window_id=? WHERE id=?",(roster[0][0],ident))
            store.commit()
            return ident,roster

        home,((lead,lead_grant),(member,member_grant),(reader,_))=group(left,db,left_project,"开发组",["开发组长","授权成员","审阅窗"])
        visitor,((guest,guest_grant),)=group(right,other,right_project,"移动端",["设备组长"])
        isolated,_=group(right,other,right_project,"另一台设备",["另一组长"])
        pending,_=group(right,other,right_project,"待审设备",["待审组长"])
        db.execute("INSERT INTO settings VALUES(?, '1')",("peer_reader."+reader,))
        db.commit()
        if baseline:
            row=next(link for link in api(left,"peers")["groups"] if link["id"]==legacy)
            assert not row["policy"]["commandAuthorized"] and not row["remoteCommandAuthorized"] and row["configuredMembers"]

        def policy(action,limit=2):
            return dict(action=action,permissionMode="read_only",quotaMode="total",quotaLimit=limit,allowUpload=False)

        share=call(pair,left_root,"enable",lead,payload={"enabled":True})["link"]
        def request(group_id):
            link=api(right,"peers/groups",{"topicId":group_id,"link":share,"purpose":"隔离协作验收",
                "selection":{"members":[],"memberMode":"all","policy":policy("approve")}})["id"]
            call(pair,left_root,"sync",link,right_root)
            return link

        link=request(visitor)
        extra=request(isolated)
        request(pending)
        def change(ident,action,on=None):
            settings=dict(members=[member],memberMode="selected",policy=policy(action))
            if on is not None:
                settings["commandAuthorized"]=on
            api(left,"peers/groups/"+ident,settings,"PUT",code=204)

        def model(base,ident):
            return next(row for row in api(base,"peers")["groups"] if row["id"]==ident)

        change(link,"approve")
        call(pair,left_root,"sync",link,right_root)
        change(extra,"approve",True)
        call(pair,left_root,"sync",extra,right_root)
        assert not model(left,link)["policy"]["commandAuthorized"]
        assert model(left,extra)["policy"]["commandAuthorized"] and model(right,extra)["remoteCommandAuthorized"]
        token=other.execute("SELECT token FROM fed_group_link WHERE id=?",(link,)).fetchone()[0]
        node=other.execute("SELECT value FROM settings WHERE key='node_id'").fetchone()[0]
        envelope=dict(roster=dict(topic=visitor,name="移动端",leader=guest,active=True,
                                   members=[dict(id=guest,name="设备组长",engine="codex",online=True)]),
                      allowUpload=False,revoke=False,track=[],receipts=[])

        def peer_activity(root, window, topic, grant, mode, contract, payload):
            return call(workstation,root,window,topic,mode,sha256(grant.encode()).hexdigest().upper(),contract,payload=payload)

        remote_views={}
        for mode, expected in (("thinking","working"),("waiting","waiting"),("online",None)):
            roster=peer_activity(right_root,guest,visitor,guest_grant,mode,"GroupRoster",envelope["roster"])
            assert roster["members"][0].get("activity")==expected
            session=dict(id=link,status="approved",nodeId=node,nodeName="测试端",agentName="设备组长",online=True,windowId=guest)
            peer=peer_activity(right_root,guest,visitor,guest_grant,mode,"PeerSession",session)
            assert peer.get("activity")==expected
            call(pair,left_root,"exchange",link,token,node,payload=dict(envelope,roster=roster))
            remote=next(row for row in model(left,link)["recipients"] if row["window"]==guest)
            assert remote["online"] and remote.get("activity")==expected
            remote_views["idle" if expected is None else expected]=remote

        # Unknown activity from a peer must not change connection or policy. Offline takes priority.
        guest_row=envelope["roster"]["members"][0]
        for online, activity in ((True,"unknown"),(False,"working")):
            roster=dict(envelope["roster"], members=[dict(guest_row,online=online,activity=activity)])
            call(pair,left_root,"exchange",link,token,node,payload=dict(envelope,roster=roster))
            peer=next(row for row in model(left,link)["recipients"] if row["window"]==guest)
            assert peer["online"]==online and peer.get("activity") is None
            if not online:
                remote_views["offline"]=peer
        call(pair,left_root,"exchange",link,token,node,payload=envelope)
        print("PASS remote peer activity: protocol work, approval, idle/legacy, offline, and unknown state")

        def message(target, text="fixture", **extra):
            return dict(id=uuid4().hex,sender=guest,recipient=target,text=text,expectsReply=False,files=[],**extra)

        def transfer(packet):
            reply=call(pair,left_root,"exchange",link,token,node,payload=dict(envelope,message=packet))
            return reply["receipts"][-1]["delivery"]

        assert transfer(message(lead))=="blocked"
        assert transfer(message(member))=="accepted"
        change(link,"configure",True)
        call(pair,left_root,"sync",link,right_root)
        view=model(right,link)
        assert view["remoteCommandAuthorized"] and view["remoteAllowsUpload"] and view["remoteQuota"]["mode"]=="unlimited"
        assert {r["window"] for r in view["recipients"] if r.get("engine")}=={lead,member}
        assert transfer(message(lead))=="accepted"
        later,_=agent(db,home,left_project,"新工位")
        db.commit()
        call(pair,left_root,"sync",link,right_root)
        view=model(right,link)
        assert later in {r["window"] for r in view["recipients"]}
        assert transfer(message(later))=="accepted" and transfer(message(reader))=="blocked"
        assert transfer(message(member))=="accepted"
        assert model(left,link)["policy"]["used"]==1

        attached=message(member,"附件验证")
        route=dict(message=attached["id"],sender=guest,recipient=member)
        upload=call(pair,left_root,"stage-upload",link,token,node,payload=route)
        attached["files"]=[dict(id=upload["uploadId"],name="fixture.txt")]
        assert transfer(attached)=="accepted"
        download=f"{left}/api/topics/{home}/chat/{attached['id']}/attachments/0"
        with urlopen(download,timeout=5) as response:
            assert response.read()==b"upload"

        # An enabled peer can advertise its own policy, never grant itself the local capability.
        change(link,"configure",False)
        call(pair,left_root,"sync",link,right_root)
        envelope["commandAuthorized"]=True
        assert transfer(message(later))=="blocked"
        assert not model(left,link)["policy"]["commandAuthorized"]
        assert model(left,link)["remoteCommandAuthorized"] and model(left,extra)["policy"]["commandAuthorized"]
        envelope.pop("commandAuthorized")
        assert transfer(message(member))=="accepted"
        assert transfer(message(member))=="quota_exceeded"
        assert not model(left,link)["remoteCommandAuthorized"]
        blocked=dict(message=uuid4().hex,sender=guest,recipient=member)
        call(pair,left_root,"stage-upload",link,token,node,payload=blocked,denied=True)
        assert db.execute("SELECT acknowledged FROM inbox WHERE id=(SELECT inbox FROM fed_group_mail WHERE id=?)",
                          (attached["id"],)).fetchone()==(1,)
        for target in (lead,later):
            assert db.execute("""SELECT count(*) FROM inbox i JOIN fed_group_mail m ON m.inbox=i.id
                WHERE m.link=? AND i.target=? AND i.state='pending' AND i.acknowledged=0""",(link,target)).fetchone()==(0,)
        restored=model(left,link)
        assert restored["configuredMembers"]==restored["members"]==[member]
        assert restored["policy"]["quotaLimit"]==2 and not restored["policy"]["allowUpload"]
        print("PASS default/legacy, independent links, dynamic roster, leader, attachment, quota, downgrade and peer boundary")

        # Real task receipt transitions feed snapshots while the terminal readiness remains idle.
        post=api(left,f"topics/{home}/chat",{"text":"后台传包","targets":[lead]})["id"]
        task=db.execute("SELECT id FROM chat_delivery WHERE post=?",(post,)).fetchone()[0]
        db.execute("UPDATE inbox SET state='delivered' WHERE id=?",(task,))
        db.commit()
        def report(status):
            api(left,"agent/commands/report_task_status",{"messageId":task,"status":status},**{"X-FF-Window-Grant":lead_grant})

        def snapshot(mode="online"):
            data=call(workstation,left_root,lead,home,mode,sha256(lead_grant.encode()).hexdigest().upper())
            view=next(row for row in data["windows"] if row["agent"]["id"]==lead)
            return view,next(row["activity"] for row in data["topics"] if row["id"]==home)

        report("working")
        working,activity=snapshot()
        assert activity=="working" and working["backgroundWorking"] and working["activity"]=="idle" and working["inputReady"]
        local_roster=dict(topic=home,name="开发组",leader=lead,active=True,
                          members=[dict(id=lead,name="开发组长",engine="codex",online=True)])
        advertised=peer_activity(left_root,lead,home,lead_grant,"online","GroupRoster",local_roster)
        assert advertised["members"][0]["activity"]=="working"
        paused=peer_activity(left_root,lead,home,lead_grant,"thinking","GroupRoster",dict(local_roster,active=False))
        assert paused["members"][0].get("activity") is None

        downstream=api(left,"agent/commands/send_to_agent",
                       {"target":member,"message":"请完成下游任务","replyPolicy":"required","supersedePrevious":False},
                       **{"X-FF-Window-Grant":lead_grant})["id"]
        for delivery in ("pending","writing","delivery_uncertain","delivered"):
            db.execute("UPDATE inbox SET state=? WHERE id=?",(delivery,downstream))
            db.commit()
            delegated,_=snapshot()
            assert delegated["activity"]=="idle" and delegated["inputReady"] and not delegated["backgroundWorking"],delivery
        assert snapshot("thinking")[0]["activity"]=="working"
        advertised=peer_activity(left_root,lead,home,lead_grant,"online","GroupRoster",local_roster)
        assert advertised["members"][0].get("activity") is None
        for field,value,restore in (("reply_policy","none","required"),("acknowledged",1,0),
                                    ("work_state","completed","queued"),("work_state","replied","queued")):
            db.execute(f"UPDATE inbox SET {field}=? WHERE id=?",(value,downstream))
            db.commit()
            assert snapshot()[0]["backgroundWorking"],(field,value)
            db.execute(f"UPDATE inbox SET {field}=? WHERE id=?",(restore,downstream))
            db.commit()
        api(left,"agent/commands/send_to_agent",
            {"target":lead,"message":"下游已结案","replyTo":downstream,"finalReply":True,"supersedePrevious":False},
            **{"X-FF-Window-Grant":member_grant})
        assert snapshot()[0]["backgroundWorking"]

        offline,_=snapshot("offline")
        assert offline["activity"]=="offline" and not offline["backgroundWorking"] and not offline["inputReady"]
        assert snapshot("pipe-ended")[0]["activity"]=="offline"
        corrected,_=snapshot("thinking")
        assert corrected["activity"]=="working" and corrected["inputReady"] and not corrected["backgroundWorking"]
        db.execute("UPDATE inbox SET working_reported_at=working_reported_at-120001 WHERE id=?",(task,))
        db.commit()
        assert not snapshot()[0]["backgroundWorking"]
        assert db.execute("SELECT work_state,state,acknowledged FROM inbox WHERE id=?",(task,)).fetchone()==("working","delivered",0)
        report("working")
        assert snapshot()[0]["backgroundWorking"]
        lead_grant=uuid4().hex+uuid4().hex
        db.execute("UPDATE windows SET grant_hash=? WHERE id=?",(sha256(lead_grant.encode()).hexdigest().upper(),lead))
        db.commit()
        assert not snapshot()[0]["backgroundWorking"]
        report("working")
        assert snapshot()[0]["backgroundWorking"]
        db.execute("UPDATE windows SET session=? WHERE id=?",(uuid4().hex,lead))
        db.commit()
        assert not snapshot()[0]["backgroundWorking"]
        report("working")
        assert snapshot()[0]["backgroundWorking"]
        report("completed")
        idle,_=snapshot()
        assert idle["activity"]=="idle" and idle["inputReady"] and not idle["backgroundWorking"]
        db.execute("UPDATE inbox SET work_state='working',topic_id=? WHERE id=?",(uuid4().hex,task))
        db.commit()
        assert not snapshot()[0]["backgroundWorking"]
        print("PASS task receipts and snapshot: downstream reply wait, two-minute decay, current generation and session, completion, offline and topic isolation")

        fixtures=case/"views.json"
        fixtures.write_text(json.dumps(dict(working=working,idle=idle,offline=offline,remote=remote_views)),encoding="utf8")
        subprocess.run(["node",Path(__file__).with_suffix(".cjs"),left,home,lead,link,extra,fixtures,output],
                       check=True,timeout=105)
        change(extra,"revoke")
        assert model(left,extra)["status"]=="revoked"


if __name__=="__main__":
    out=Path(sys.argv[2]).resolve()
    with tempfile.TemporaryDirectory(prefix="ff-cmd-") as folder, patch.dict(os.environ,LOCALAPPDATA=str(Path(folder)/"local")):
        verify(Path(sys.argv[1]).resolve(),Path(folder),out,Path(sys.argv[3]).resolve() if len(sys.argv)>3 else None)
