"""Exercise unclaimed offers, durable receipts and collaboration replies through the normal entry points."""
from contextlib import closing
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlsplit
from unittest.mock import patch
from uuid import uuid4

from check_group_chat import agent
from check_platform_drivers import FIXTURE
from check_workbench import host, http, new_id


def command(exe, root, base, grant, name, *, mcp=False, **arguments):
    entry = ["dotnet", exe] if exe.suffix == ".dll" else [exe]
    env = dict(os.environ, FF_P0_WINDOW_GRANT=grant, FF_AGENT_PORT=str(urlsplit(base).port))
    if mcp:
        args = ["workbench-mcp", root]
        body = {"id": 1, "jsonrpc": "2.0", "method": "tools/call",
                "params": {"name": name, "arguments": arguments}}
    else:
        args = ["agent", name.replace("_", "-"), "--stdin"]
        body = arguments
    run = subprocess.run([*entry, *args], input=json.dumps(body)+"\n",
                         env=env, capture_output=True, text=True, encoding="utf-8", timeout=20)
    assert run.returncode == 0, (run.stdout, run.stderr)
    if mcp:
        reply = json.loads(run.stdout.splitlines()[0])["result"]
        assert not reply.get("isError"), reply
        content = reply["content"]
        return json.loads(content[0]["text"]), [part["text"] for part in content[1:]]
    return json.loads(run.stdout), run.stderr


def until(check, timeout=25):
    deadline = time.monotonic()+timeout
    while time.monotonic()<deadline:
        if result := check():
            return result
        time.sleep(.15)
    raise AssertionError("Expected delivery state did not arrive")


def verify_commands(exe, case):
    case.mkdir()
    root = case/"state"
    with host(exe, root, case) as base, closing(sqlite3.connect(root/"workbench.sqlite")) as db:
        topic = http(base, "/api/topics", {"name":"收件提醒", "project":str(case)})[1]["id"]
        sender, sender_grant = agent(db, topic, case, "Sender")
        receiver, receiver_grant = agent(db, topic, case, "Receiver")
        db.execute("UPDATE windows SET auto_receive=1 WHERE id=?", (receiver,))
        db.commit()

        def send(text):
            reply, _ = command(exe,root,base,sender_grant,"send_to_agent",mcp=True,target=receiver,
                               message=text,supersedePrevious=False,replyPolicy="required")
            assert "pendingInbox" not in reply, reply
            return reply["id"]

        first, second = send("first"), send("second")
        result, _ = command(exe,root,base,receiver_grant,"send_to_agent",mcp=True,
                            target=sender,message="ack unrelated",supersedePrevious=False)
        summary = result["pendingInbox"]
        assert (summary["count"],summary["oldestId"],summary["claimableId"],summary["oldestSender"]) == (2,first[:8],first[:8],"Sender"), summary
        listed, cli_hint = command(exe,root,base,receiver_grant,"list_windows")
        assert isinstance(listed,list) and first[:8] in cli_hint
        taken, _ = command(exe,root,base,receiver_grant,"receive_message",messageId=first[:8])
        assert taken["id"]==first and taken["pendingInbox"]["oldestId"]==second[:8],taken
        progress, _ = command(exe,root,base,receiver_grant,"report_task_status",mcp=True,
                              messageId=first[:8],status="working")
        assert progress["pendingInbox"]["count"]==1,progress
        db.execute("UPDATE inbox SET state='delivery_uncertain',native_offer='cli-queued' WHERE id=?", (second,))
        db.commit()
        empty, mcp_hint = command(exe,root,base,receiver_grant,"receive_message",mcp=True,messageId=second[:8])
        assert empty is None and len(mcp_hint)==1 and "暂无可领取" in mcp_hint[0],mcp_hint
        assert db.execute("SELECT state FROM inbox WHERE id=?", (first,)).fetchone()==("delivered",)
        print("PASS collaboration CLI + actual stdio MCP: summaries, JSON shape, claimability and acknowledged exclusion")


def verify_conpty(exe, case):
    case.mkdir()
    root, project = case/"state", case/"project"
    project.mkdir()
    fixture=case/"fixture.mjs"
    fixture.write_text(FIXTURE,encoding="utf-8")
    launcher=fixture
    if os.name=="nt":
        launcher=case/"fixture.cmd"
        launcher.write_text('@echo off\nnode "%~dp0fixture.mjs" %*\n',encoding="ascii")
    else:
        launcher.chmod(0o700)
    session=str(uuid4())
    with patch.dict(os.environ,FF_ANTIGRAVITY_EXE=str(launcher),FF_DELIVERY_RETRY_SECONDS="1",
                    TEST_DRIVER="antigravity",TEST_SESSION=session,TEST_RPC_RECEIPTS=str(project)), \
         host(exe,root,project) as base, closing(sqlite3.connect(root/"workbench.sqlite")) as db:
        topic = http(base,"/api/topics",{"name":"无人监管投递","project":str(project)})[1]["id"]
        target=new_id()
        db.execute("""INSERT INTO windows(id,name,engine,project,session,session_title,topic_id,receive_mode,auto_receive)
                      VALUES(?,'ACP','antigravity',?,?,'Test',?,'queued',1)""",(target,str(project),session,topic))
        db.commit()
        status,window=http(base,f"/api/windows/{target}/start",{})
        assert status<300,window

        def view():
            return next(w for w in http(base,"/api/state")[1]["windows"] if w["agent"]["id"]==target)

        def send(text):
            status, post=http(base,f"/api/topics/{topic}/chat",{"text":text,"targets":[target]})
            assert status==200,post
            return db.execute("SELECT id FROM inbox WHERE target=? AND text=?", (target,text)).fetchone()[0]

        def state(id):
            return db.execute("SELECT state,retry_count,stalled_reason FROM inbox WHERE id=?", (id,)).fetchone()

        def inject(text,offer,attempts):
            id=new_id()
            db.execute("""INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,native_offer,
                          retry_count,created_at,last_attempt_at) VALUES(?, 'workbench-chat-user',?,'WorkBench',?,'[]',0,
                          'delivery_uncertain',?,?,?,datetime('now','-1 hour'),strftime('%s','now')-3600)""",
                       (id,target,text,topic,offer,attempts))
            db.commit()
            return id

        until(lambda:view()["activity"]=="idle")
        assert view()["agent"]["receiveMode"]=="queued" and view()["effectiveTerminalMode"]=="platform"
        holding=send("hold this plain ACP turn")
        until(lambda:view()["activity"]=="working")
        queued=send("queue while plain ACP is busy")
        time.sleep(1)
        assert state(queued)[0]=="pending" and view()["activity"]=="working",view()
        (project/"user_message_chunk.release").touch()
        until(lambda:state(holding)[0]==state(queued)[0]=="delivered")
        until(lambda:view()["activity"]=="idle")
        pointer=inject("one safe pointer retry","pty-pointer",0)
        until(lambda:state(pointer)==("delivered",1,None))
        exhausted=inject("exhausted pointer must stay out of the queue","pty-pointer",3)
        uncertain=inject("claimed body must never be replayed","claimed",0)
        following=send("later message clears the queue")
        until(lambda:state(exhausted)==("delivery_uncertain",3,"retry-limit") and
              state(uncertain)==("delivery_uncertain",0,"receipt-unconfirmed"))
        until(lambda:state(following)[0]=="delivered")
        turns=(project/"received-prompt.log").read_text(encoding="utf-8")
        assert turns.count("one safe pointer retry")==1 and "claimed body must never" not in turns
        assert "exhausted pointer must stay" not in turns and turns.count("later message clears")==1
        assert db.execute("SELECT count(*) FROM chat_post WHERE source='workbench-system' AND body LIKE ?",
                          ("%"+exhausted[:8]+"%",)).fetchone()==(1,)
        assert http(base,f"/api/windows/{target}/inbox/{exhausted}/retry",{},method="POST")[0]==204
        until(lambda:state(exhausted)==("delivered",0,None))
        assert db.execute("SELECT count(*) FROM chat_post WHERE source='workbench-system' AND body LIKE ?",
                          ("%"+exhausted[:8]+"%",)).fetchone()==(1,)
        print("PASS plain ACP queues while busy, same-ID pointer recovery, capped retry, one notice, no claimed replay, explicit retry")


def build_policy_fixture(case):
    case.mkdir()
    (case/"Fixture.csproj").write_text("""<Project Sdk="Microsoft.NET.Sdk">
      <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
      <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><UseAppHost>false</UseAppHost></PropertyGroup>
      <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/></ItemGroup>
    </Project>""",encoding="utf-8")
    (case/"Program.cs").write_bytes(Path(__file__).with_name("DeliveryPolicyFixture.cs").read_bytes())
    nuget=case/"NuGet.Config"
    nuget.write_text("<configuration><packageSources><clear/></packageSources></configuration>",encoding="utf-8")
    build_env=dict(os.environ,NUGET_SCRATCH=str(case/"nuget-scratch"),NUGET_PACKAGES=str(case/"nuget-packages"))
    subprocess.run(["dotnet","build",case/"Fixture.csproj",f"-p:RestoreConfigFile={nuget}","-p:NuGetAudit=false"],
                   env=build_env,check=True,timeout=45)
    return case/"bin/Debug/net10.0/Fixture.dll"


def verify_watchdog(exe, case):
    runner=build_policy_fixture(case)
    root=case/"state"

    def fixture(*args):
        return subprocess.check_output(["dotnet",runner,exe,root,*args],text=True,encoding="utf-8",timeout=15).strip()

    with patch.dict(os.environ,FF_DELIVERY_RETRY_SECONDS="1"), host(exe,root,case) as base, \
         closing(sqlite3.connect(root/"workbench.sqlite")) as db:
        topic=http(base,"/api/topics",{"name":"重试事务","project":str(case)})[1]["id"]
        target,grant=agent(db,topic,case,"ACP")
        sender,sender_grant=agent(db,topic,case,"Sender")
        db.execute("UPDATE windows SET engine='antigravity',receive_mode='queued',auto_receive=1 WHERE id=?",(target,))
        db.commit()

        def inject(offer,state="delivery_uncertain"):
            id=new_id()
            db.execute("""INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,native_offer,created_at)
                          VALUES(?,?,?,'Sender','fixture message','[]',0,?,?,?,datetime('now','-1 hour'))""",
                       (id,sender,target,state,topic,offer))
            db.commit()
            return id

        def read(id):
            return db.execute("SELECT state,retry_count,stalled_reason FROM inbox WHERE id=?",(id,)).fetchone()

        pointer=inject("pty-pointer")
        assert fixture("policy",target,pointer,"steer")=="steer"
        assert fixture("policy",target,pointer,"queue")=="queue"
        assert fixture("policy",target,pointer,"approval")=="queue"
        db.execute("UPDATE windows SET receive_mode='immediate' WHERE id=?",(target,))
        db.commit()
        assert fixture("policy",target,pointer,"queue")=="interrupt-send"
        db.execute("UPDATE windows SET engine='codebuddy' WHERE id=?",(target,))
        db.commit()
        assert fixture("policy",target,pointer,"queue")=="queue"
        db.execute("UPDATE windows SET engine='antigravity',receive_mode='queued' WHERE id=?",(target,))
        db.commit()
        fixture("busy")
        assert read(pointer)==("delivery_uncertain",0,None)

        for attempt in range(1,4):
            fixture("idle")
            assert read(pointer)==("pending",attempt,None),read(pointer)
            db.execute("""UPDATE inbox SET state='delivery_uncertain',native_offer='pty-pointer',
                          last_attempt_at=strftime('%s','now') WHERE id=?""",(pointer,))
            db.commit()
            if attempt>1:
                fixture("idle")
                assert read(pointer)==("delivery_uncertain",attempt,None)
            db.execute("UPDATE inbox SET last_attempt_at=strftime('%s','now')-10 WHERE id=?",(pointer,))
            db.commit()

        claimed,companion=(inject("claimed") for _ in range(2))
        db.execute("UPDATE inbox SET delivery_batch=? WHERE id IN (?,?)",(claimed,claimed,companion))
        db.commit()
        next_message=inject(None,"pending")
        fixture("idle")
        fixture("idle")
        assert read(pointer)==("delivery_uncertain",3,"retry-limit")
        assert all(read(id)==("delivery_uncertain",0,"receipt-unconfirmed") for id in (claimed,companion))
        assert db.execute("SELECT stall_notified FROM inbox WHERE id IN (?,?)",(claimed,companion)).fetchall()==[(0,),(0,)]
        taken,_=command(exe,root,base,grant,"receive_message",messageId=next_message)
        assert taken["id"]==next_message and read(next_message)[0]=="delivered"
        notes=lambda:db.execute("SELECT count(*) FROM chat_post WHERE source='workbench-system' AND body LIKE ?",
                                ("%"+pointer[:8]+"%",)).fetchone()[0]
        assert notes()==1
        assert db.execute("SELECT stall_notified FROM inbox WHERE id=?",(pointer,)).fetchone()==(1,)
        assert db.execute("SELECT count(*) FROM chat_post WHERE source='workbench-system' AND (body LIKE ? OR body LIKE ?)",
                          ("%"+claimed[:8]+"%","%"+companion[:8]+"%")).fetchone()==(0,)

        assert http(base,f"/api/windows/{target}/inbox/{pointer}/retry",{},method="POST")[0]==204
        taken,_=command(exe,root,base,grant,"receive_message",messageId=pointer[:8])
        assert taken["id"]==pointer and read(pointer)==("delivered",0,None)
        assert notes()==1
        sent,_=command(exe,root,base,sender_grant,"send_to_agent",target=target,message="replaces stale task")
        assert read(claimed)[0]=="cancelled" and read(sent["id"])[0]=="pending"
        print("PASS delivery policy, bounded same-ID retries, one retry-limit notice and no receipt-unconfirmed batch notices, manual retry and supersede")

        busy,_=agent(db,topic,case,"Busy")
        db.execute("UPDATE windows SET auto_receive=1 WHERE id=?",(busy,))
        db.executemany("""INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,native_offer,created_at)
                          VALUES(?,?,?,'Sender','busy backlog','[]',0,'delivery_uncertain',?,
                                 'pty-pointer',datetime('now','-2 hours'))""",
                       ((new_id(),sender,busy,topic) for _ in range(128)))
        waiting=inject("pty-pointer")
        fixture("idle-except",busy)
        assert read(waiting)==("pending",1,None),read(waiting)
        untouched=db.execute("""SELECT count(*) FROM inbox WHERE target=? AND state='delivery_uncertain'
                                AND native_offer='pty-pointer' AND retry_count=0 AND stalled_reason IS NULL""",
                             (busy,)).fetchone()[0]
        assert untouched==128,untouched
        print("PASS 128 expired rows in a busy window cannot delay another window's first retry")

        retry_blocked=inject("pty-pointer")
        receipt_uncertain=inject("claimed")
        fixture("idle-no-pointer")
        assert read(retry_blocked)==("delivery_uncertain",0,None),read(retry_blocked)
        assert read(receipt_uncertain)==("delivery_uncertain",0,"receipt-unconfirmed"),read(receipt_uncertain)
        print("PASS an unavailable pointer does not mask a later due receipt in the same window")


def verify_migration(exe, old, case):
    case.mkdir()
    original, copy = case/"old", case/"copy"
    with host(old,original,case) as base, closing(sqlite3.connect(original/"workbench.sqlite")) as source:
        topic=http(base,"/api/topics",{"name":"已发布版本的历史","project":str(case)})[1]["id"]
        target,_=agent(source,topic,case,"Historical")
        record=new_id()
        source.execute("""INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id)
                          VALUES(?,'workbench-chat-user',?,'Old','historical body','[]',0,'delivered',?)""",
                       (record,target,topic))
        source.commit()
        columns={row[1] for row in source.execute("PRAGMA table_info(inbox)")}
        assert "retry_count" not in columns
        copy.mkdir()
        with closing(sqlite3.connect(copy/"workbench.sqlite")) as backup:
            source.backup(backup)
    with host(exe,copy,case) as base:
        _,loaded=http(base,"/api/messages/"+record)
        assert (loaded["id"],loaded["text"],loaded["state"],loaded["retryCount"],loaded["stalledReason"])==(
            record,"historical body","delivered",0,None),loaded
    print("PASS published workbench SQLite snapshot upgraded in place and historical ID/body preserved")


if __name__=="__main__":
    executable=Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(prefix="ff-unattended-delivery-") as tmp:
        root=Path(tmp)
        verify_commands(executable,root/"commands")
        verify_watchdog(executable,root/"watchdog")
        old=next((argument for argument in sys.argv[2:] if not argument.startswith("--")),None)
        if old:
            verify_migration(executable,Path(old).resolve(),root/"migration")
        if "--with-conpty" in sys.argv:
            verify_conpty(executable,root/"conpty")
