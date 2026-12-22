"""Real dual stores and local HTTP. The fixture replaces only the peer transport and invitation endpoint."""
from contextlib import closing
from pathlib import Path
import json
import sqlite3
import subprocess
import sys
import tempfile
from check_command_authorization import build
from check_group_chat import host, http, agent, new_id


def verify(dll, root):
    fixture=build(Path(__file__).with_name("GroupShareFixture.cs"),root)
    left,right=root/"left",root/"right"
    a,b=root/"provider",root/"client"
    for repo in (a,b):
        (repo/".git"/"info").mkdir(parents=True)

    def call(store, op, ident, *args, data=None):
        p=subprocess.run(["dotnet",fixture,dll,store,op,ident,*args],input=json.dumps(data),text=True,
                         encoding="utf-8",capture_output=True, timeout=45)
        assert not p.returncode,p.stderr
        return json.loads(p.stdout)

    def api(base, route, data=None, method=None, code=200, **headers):
        status,r=http(base,"/api/"+route,data,method,timeout=25,**headers)
        assert status==code,(route,status,r)
        return r

    def create(base,db,repo):
        topic=api(base,"topics",dict(name=repo.name,project=str(repo)))["id"]
        leader,grant=agent(db,topic,repo,"leader")
        member=agent(db,topic,repo,"member")[0]
        db.execute("UPDATE topics SET leader_window_id=? WHERE id=?",(leader,topic))
        db.commit()
        return topic,leader,member,grant

    def view(base):
        page=api(base,"page",{},**{"X-FF-Page":"open"})
        return {"X-FF-View":page if isinstance(page,str) else page["id"]}

    with host(dll,left,a,startup_timeout=60) as sender, host(dll,right,b,startup_timeout=60) as receiver, \
         closing(sqlite3.connect(left/"workbench.sqlite")) as db, closing(sqlite3.connect(right/"workbench.sqlite")) as guest:
        home,lead,member,_=create(sender,db,a)
        topic,client,hidden,grant=create(receiver,guest,b)
        sv,rv=view(sender),view(receiver)
        call(left,"enable",lead,data={"enabled":True})
        policy=dict(action="approve",permissionMode="read_only",quotaMode="daily",quotaLimit=5,allowUpload=False)
        selected=dict(memberMode="selected",members=[member],policy=policy)
        template=dict(id=new_id(),windowId=lead,topicId=home,connection="direct",selection=selected,purpose="协作测试")
        first=call(left,"issue",lead,data=template)["link"]
        invitations="peers/shares?topicId="+home
        api(sender,invitations,code=403)
        record,=api(sender,invitations,**sv)
        assert record["purpose"]==template["purpose"] and record["selection"]["members"]==[member]
        assert "token" not in str(record).lower()
        old=db.execute("SELECT token_hash FROM fed_group_invite").fetchone()[0]
        link=call(left,"issue",lead,old,data=template)["link"]
        assert link!=first and not db.execute("SELECT 1 FROM fed_group_share WHERE token_hash=?",(old,)).fetchone()
        route="peers/shares/"+record["id"]
        api(sender,route+"/reissue",{},code=400,**sv)
        assert api(sender,invitations,**sv)==[record]
        print("PASS scoped reissue, redacted list, failed direct reissue preserves old record")
        ident=api(receiver,"peers/groups",dict(topicId=topic,link=link))["id"]
        group="peers/groups/"+ident
        def sync():
            call(left,"sync",ident,right)
        def model(base):
            return next(v for v in api(base,"peers")["groups"] if v["id"]==ident)
        sync()
        api(sender,group,dict(selected,commandAuthorized=True),"PUT",403)
        api(sender,group,selected,"PUT",204)
        sync()
        sync()
        assert model(receiver)["memberMode"]=="client"
        assert model(sender)["remote"]["repliesOnly"] and not model(sender)["recipients"]
        assert hidden not in str(model(sender)["remote"])
        recipient=next(x["key"] for x in model(receiver)["recipients"] if x["window"]==member)
        api(receiver,group,dict(selected,policy=dict(policy,action="configure")),"PUT",403)
        post=api(receiver,f"topics/{topic}/chat",dict(targets=[recipient],text="检查计划"))["id"]
        sync()
        sent=guest.execute("SELECT id FROM fed_group_mail WHERE post=? AND checked>0",(post,)).fetchone()[0]
        assert db.execute("SELECT inbox FROM fed_group_mail WHERE id=?",(sent,)).fetchone()[0]
        def pull(reply=None, target=None, author=member):
            data=dict(id=new_id(),sender=author,recipient=target,replyTo=reply,text="回信",files=[],expectsReply=False,finalReply=True,replyPolicy="required")
            return call(right,"pull",ident,data=data)["delivery"]
        assert pull()=="blocked" and pull(sent,client)=="blocked" and pull(new_id())=="blocked"
        assert pull(sent)=="delivered"
        api(receiver,"agent/commands/send_to_agent",dict(target=recipient,message="核对数据",replyPolicy="required"),
            **{"X-FF-Window-Grant":grant})
        sync()
        original=guest.execute("SELECT id FROM fed_group_mail WHERE sender=? AND checked>0 AND incoming=0",(client,)).fetchone()[0]
        assert pull(original,client)=="accepted"
        assert guest.execute("SELECT reply_policy FROM inbox WHERE target=? AND source='peer-mailbox'",(client,)).fetchone()==("none",)
        print("PASS client can dispatch, matching reply accepted, reverse dispatch and wrong reply refused")
        restore=group+"/restore"
        api(receiver,restore,dict(link=link.replace(lead,new_id())),code=409,**rv)
        api(receiver,restore,dict(link=link.replace("a"*64,"b"*64)),code=409,**rv)
        assert api(receiver,restore,dict(link=link),**rv)["id"]==ident
        assert model(receiver)["memberMode"]=="client"
        api(sender,route,method="DELETE",code=204,**sv)
        assert not api(sender,invitations,**sv)
        sync()
        assert model(receiver)["status"]=="approved"
        api(receiver,group,dict(memberMode="selected",members=[client],policy=dict(policy,action="open")),"PUT",204)
        sync()
        assert not model(sender)["remote"]["repliesOnly"]
        assert model(sender)["remote"]["members"][0]["id"]==client
        print("PASS restore identity checks, invitation removal keeps pair, explicit reverse grant")


if __name__=="__main__":
    with tempfile.TemporaryDirectory(prefix="ff-access-") as folder:
        verify(Path(sys.argv[1]).resolve(),Path(folder).resolve())
