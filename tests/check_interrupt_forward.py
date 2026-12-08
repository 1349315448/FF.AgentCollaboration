"""Exercise the workbench forward endpoint and deterministic interrupt scenarios in an isolated database."""
from contextlib import closing
from pathlib import Path
from unittest.mock import patch
import base64
import json
import os
import sqlite3
import subprocess
import sys
import tempfile
from uuid import uuid4

from check_group_chat import agent, host, http


def build_probe(case):
    probe = case / "probe"
    probe.mkdir()
    (probe / "Program.cs").write_bytes(Path(__file__).with_name("AgentInterruptFixture.cs").read_bytes())
    (probe / "probe.csproj").write_text(
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
        '<TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>'
        '</PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/></ItemGroup></Project>',
        encoding="utf-8")
    config = probe / "NuGet.config"
    config.write_text("<configuration><packageSources><clear /></packageSources></configuration>", encoding="utf-8")
    subprocess.run(["dotnet","build",probe/"probe.csproj","--configfile",config,"--disable-build-servers",
                    "-p:NuGetAudit=false","-v:q"], check=True, timeout=75)
    return probe / "bin/Debug/net10.0/probe.dll"


def verify(exe, out):
    out.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out,prefix="case-") as folder:
        case=Path(folder)
        project,state=case/"project",case/"state"
        project.mkdir()
        data="转发文档原件\n用字节校验\n".encode()
        (project/"示例.md").write_bytes(data)
        with patch.dict(os.environ,LOCALAPPDATA=str(case/"local"),NUGET_SCRATCH=str(case/"nuget")), \
                host(exe,state,project,startup_timeout=40) as base, closing(sqlite3.connect(state/"workbench.sqlite")) as db:
            code,topic=http(base,"/api/topics",dict(name="转发验收",project=str(project)))
            assert code==200
            topic=topic["id"]
            first,leader_grant=agent(db,topic,project,"转发对象一")
            second,_=agent(db,topic,project,"转发对象二")
            author,grant=agent(db,topic,project,"消息作者")
            db.execute("INSERT INTO secret_permissions(window_id,manage,access) VALUES(?,1,0)",(author,))
            db.commit()
            route=f"/api/topics/{topic}/chat"
            command=lambda action,body: http(base,"/api/agent/commands/"+action,body,**{"X-FF-Window-Grant":grant})
            for text,targets in [("未指定收件人",[ ]),("已指定收件人",[author])]:
                assert http(base,route,dict(text=text,targets=targets))[0]==200
            assert command("send_to_agent",dict(target="@工作台用户",message="Agent 带文档消息",document="示例.md"))[0]==200
            code,card=command("request_user_confirmation",dict(kind="secret_create",secretName="FORWARD_CARD",
                              title="不可转发的卡片",summary="测试"))
            assert code==200,card
            card=card["id"]
            rows={row["text"]:row for row in http(base,route)[1]}
            messages=[rows[text] for text in ["未指定收件人","已指定收件人","Agent 带文档消息"]]
            assert all(row["canForward"] for row in messages)
            assert not rows["不可转发的卡片"]["canForward"]
            payload=json.dumps(dict(topic=topic,originals=messages,card=card,bytes=base64.b64encode(data).decode()),ensure_ascii=False)
            subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,out,payload],check=True,timeout=90)
            view={"X-FF-View":http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]}
            forwarded=lambda source,body,headers=view: http(base,f"{route}/{source}/forward",body,**headers)
            request=dict(requestId=uuid4().hex,targets=[first])
            assert forwarded(card,request)[0]==403
            assert forwarded(messages[0]["id"],request,{})[0]==403
            assert forwarded(messages[0]["id"],dict(request,targets=[]))[0]==400
            request["targets"]=[uuid4().hex]
            assert forwarded(messages[0]["id"],request)[0] in (403,404)
            request["targets"]=[first]
            assert forwarded(messages[0]["id"],request)==forwarded(messages[0]["id"],request)
            assert db.execute("SELECT count(*) FROM chat_post WHERE request_id=?",(request["requestId"],)).fetchone()==(1,)
            assert db.execute("SELECT count(*) FROM chat_post WHERE forwarded_from=?",(messages[2]["id"],)).fetchone()==(3,)
            print("PASS forwarding grants, confirmation exclusion, original history and retry idempotence")
            probe=build_probe(case)
            db.execute("UPDATE windows SET active_terminal_mode='platform' WHERE topic_id=?",(topic,))
            db.execute("UPDATE inbox SET acknowledged=1 WHERE state='pending'")
            db.commit()

            def probe_call(scenario, worker, leader="-", task="", fixed_clock=False, elapsed=0):
                worker_hash=db.execute("SELECT grant_hash FROM windows WHERE id=?",(worker,)).fetchone()[0]
                command_line=["dotnet",probe,exe,state,worker,leader,scenario,task,worker_hash]
                if fixed_clock:
                    command_line.append(str(4102444800000+elapsed*1000))
                return json.loads(subprocess.check_output(command_line,encoding="utf-8",timeout=20))

            def queue_task(window):
                code,post=http(base,route,dict(text="任务 "+uuid4().hex,targets=[window]))
                assert code==200,post
                return db.execute("SELECT id FROM chat_delivery WHERE post=?",(post["id"],)).fetchone()[0]

            def new_task(window=author, status="working"):
                task=queue_task(window)
                db.execute("""UPDATE inbox SET state='delivered',work_state=?,working_run=CASE WHEN ?='working'
                            THEN (SELECT grant_hash||':'||coalesce(session,'') FROM windows WHERE id=inbox.target) END,
                            delivered_run=CASE WHEN ?<>'working'
                            THEN (SELECT grant_hash||':'||coalesce(session,'') FROM windows WHERE id=inbox.target) END WHERE id=?""",
                           (status,status,status,task))
                db.commit()
                return task

            def check(scenario, expected, *, leader="-", worker=author, status="working", create=True, settle=True):
                count=lambda: db.execute("SELECT count(*) FROM chat_post WHERE source='workbench-system'").fetchone()[0]
                before=count()
                task=new_task(worker,status) if create else ""
                if scenario in ("platform-exit","platform-exit-old"):
                    run="current-grant:" if scenario=="platform-exit" else "old-grant:"
                    db.execute("UPDATE inbox SET working_run=? WHERE id=?",(run,task))
                    db.commit()
                result=probe_call(scenario,worker,leader,task)
                assert (count()-before)==int(expected is not None),(scenario,result)
                assert result["mail"]==(expected=="user"),(scenario,result)
                markers=("fixture-window-grant","fixture-other-grant","fixture token with spaces",
                         "fixture key with spaces","fixture issuer","quoted","fixture-issuer",
                         "fixture-nested-grant","fixture-nested-issuer")
                masks=('FF_P0_WINDOW_GRANT=[已隐藏]', 'FF_TEST_GRANT: [已隐藏]',
                       "FF_RPC_KEY='[已隐藏]'", '"X-Lx-Service-Key": "[已隐藏]"', 'x-lx-service-key=[已隐藏]', 'keep=ok')
                def check_nested(envelope, channel):
                    assert envelope["keep"]=="envelope ok",channel + " changed unrelated JSON fields"
                    fields=json.loads(envelope["message"])
                    assert fields=={"FF_P0_WINDOW_GRANT":"[已隐藏]","X-Lx-Service-Key":"[已隐藏]","keep":"inner ok"}, \
                        channel + " retained or damaged nested fields"
                def check_masks(text, channel):
                    assert not any(value in text for value in markers),channel + " retained a fixture credential"
                    assert all(mask in text for mask in masks),channel + " did not preserve masked fields"
                    _,separator,nested=text.partition("nested=")
                    assert separator,channel + " dropped the nested JSON diagnostic"
                    check_nested(json.JSONDecoder().raw_decode(nested)[0],channel)
                check_masks(result["diagnostics"],"shared diagnostics")
                assert 'FF_RPC_TOKEN = "[已隐藏]"' in result["diagnostics"]
                check_nested(json.loads(result["unicodeDiagnostics"]),"Unicode quote escapes")
                recursive=json.loads(result["recursiveDiagnostics"])
                assert recursive["keep"]=="outer ok"
                check_nested(json.loads(recursive["message"]),"three-layer JSON")
                if expected:
                    post=db.execute("SELECT id,body FROM chat_post WHERE source='workbench-system' ORDER BY rowid DESC LIMIT 1").fetchone()
                    if expected=="leader":
                        assert db.execute("SELECT count(*) FROM chat_delivery WHERE post=? AND target=?",(post[0],leader)).fetchone()==(1,)
                        assert "已通知组长" in post[1] and "quota reached" not in post[1]
                        detail=db.execute("SELECT text FROM inbox WHERE source='workbench-system' ORDER BY rowid DESC LIMIT 1").fetchone()[0]
                    else:
                        detail=post[1]
                    assert task[:8] in detail and "\x1b" not in detail
                    assert "fixture-sensitive-marker" not in detail and "sk-fixture-marker-1234" not in detail
                    check_masks(detail,"leader inbox" if expected=="leader" else "group alert")
                    if expected=="user":
                        check_masks(result["payload"],"email queue")
                    if scenario in ("platform","idle","exit"): assert "quota reached" in detail
                    if scenario=="exit": assert "退出码 9" in detail
                    if scenario=="platform-exit": assert "平台终端意外退出（退出码 9）" in detail
                    assert forwarded(post[0],dict(request,requestId=uuid4().hex))[0]==403
                if create and settle:
                    db.execute("UPDATE inbox SET work_state='completed' WHERE id=?",(task,))
                    db.commit()
                return task

            check("platform",None)
            db.execute("UPDATE user_confirmations SET status='rejected' WHERE id=?",(card,))
            db.execute("UPDATE topics SET leader_window_id=? WHERE id=?",(first,topic))
            db.commit()
            check("platform-retry",None,leader=first)
            check("platform-approval",None,leader=first)
            alerted=check("platform","leader",leader=first,settle=False)
            check("platform",None,leader=first,create=False)
            db.execute("UPDATE inbox SET work_state='completed' WHERE id=?",(alerted,))
            db.commit()
            check("exit","user")
            check("platform-exit-old",None)
            check("platform-exit","user")
            db.execute("UPDATE windows SET active_terminal_mode='native' WHERE id=?",(author,))
            db.commit()
            check("idle","user")
            for suppressed in ["resumed","unknown","progress"]:
                check(suppressed,None)
            db.execute("UPDATE windows SET active_terminal_mode='platform' WHERE id=?",(author,))
            db.commit()
            for status in ["need_info","completed"]:
                check("platform",None,status=status)
            check("platform","user",worker=first,leader=first)

            def interrupt(task):
                return db.execute("SELECT auto_retried,retry_due,retry_message,alerted FROM agent_interrupt WHERE task=?",(task,)).fetchone()

            def recovery(scenario, worker, task="", elapsed=0):
                return probe_call(scenario,worker,first,task,fixed_clock=True,elapsed=elapsed)

            count_alarm=lambda: db.execute("SELECT count(*) FROM chat_post WHERE source='workbench-system'").fetchone()[0]
            before=count_alarm()
            db.execute("UPDATE windows SET auto_receive=1 WHERE id IN (?,?)",(first,author))
            db.execute("UPDATE inbox SET acknowledged=1 WHERE state='pending'")
            db.commit()
            original=new_task(first,"queued")
            assert not recovery("platform-input",first,original)["messages"]
            assert interrupt(original)==(1,4102444805000,None,0) and count_alarm()==before
            assert db.execute("SELECT state,work_state,working_run FROM inbox WHERE id=?",(original,)).fetchone()==("delivered","queued",None)
            recovery("dispatch-early",first)
            recovery("dispatch-busy",first)
            assert interrupt(original)==(1,4102444805000,None,0)
            recovery("dispatch-idle",first)
            retried,due,child,alert_sent=interrupt(original)
            assert (retried,due,alert_sent)==(1,None,0) and child

            def take(window_grant, message, platform=True):
                headers={"X-FF-Window-Grant":window_grant}
                if platform:
                    headers["X-FF-Platform-Terminal"]="fixture-control"
                code,result=http(base,"/api/agent/commands/receive_message",{"messageId":message,"batch":True},**headers)
                assert code==200,result
                return result

            assert take(grant,child) is None and take(leader_grant,child,platform=False) is None
            resumed=take(leader_grant,child)
            assert resumed["id"]==child and original in resumed["message"] and "自动续办，仅此一次" in resumed["message"]
            assert resumed.get("items") is None and take(leader_grant,child) is None
            db.execute("UPDATE inbox SET state='delivered' WHERE id=?",(child,))
            db.commit()
            assert db.execute("SELECT state,work_state FROM inbox WHERE id=?",(original,)).fetchone()==("delivered","queued")
            second_failure=recovery("platform-input",first,child)
            assert len(second_failure["messages"])==1 and original[:8] in second_failure["payload"]
            assert count_alarm()==before+1 and interrupt(original)==(1,None,child,1)
            assert not recovery("platform-input",first,child)["messages"] and count_alarm()==before+1
            recovery("dispatch-idle",first)
            assert interrupt(original)==(1,None,child,1)
            db.execute("UPDATE inbox SET work_state='replied' WHERE id=?",(original,))
            db.commit()

            member_task=new_task(author,"queued")
            recovery("platform-input",author,member_task)
            recovery("dispatch-idle",author)
            member_retry=interrupt(member_task)[2]
            assert take(grant,member_retry)["id"]==member_retry
            db.execute("UPDATE inbox SET state='delivered' WHERE id=?",(member_retry,))
            db.commit()
            assert not recovery("platform-input",author,member_retry)["messages"]
            assert count_alarm()==before+2 and interrupt(member_task)[3]==1
            assert db.execute("SELECT target FROM chat_delivery WHERE post=(SELECT id FROM chat_post WHERE source='workbench-system' ORDER BY rowid DESC LIMIT 1)").fetchone()==(first,)

            for guard in ("completed","new-terminal","card","claimed-after-close","unsafe-source"):
                task=new_task(author,"queued")
                if guard=="unsafe-source":
                    db.execute("UPDATE inbox SET source='workbench-confirmation' WHERE id=?",(task,))
                    db.commit()
                recovery("platform-input",author,task)
                if guard=="unsafe-source":
                    assert interrupt(task) is None
                    continue
                assert interrupt(task)[:2]==(1,4102444805000)
                if guard=="completed":
                    db.execute("UPDATE inbox SET work_state='completed' WHERE id=?",(task,))
                elif guard=="card":
                    db.execute("UPDATE user_confirmations SET status='running' WHERE id=?",(card,))
                db.commit()
                recovery("dispatch-old" if guard=="new-terminal" else "dispatch-idle",author)
                retry_message=interrupt(task)[2]
                if guard=="claimed-after-close":
                    assert retry_message
                    db.execute("UPDATE inbox SET work_state='replied' WHERE id=?",(task,))
                    db.commit()
                    assert take(grant,retry_message) is None
                    assert db.execute("SELECT state FROM inbox WHERE id=?",(retry_message,)).fetchone()==("cancelled",)
                else:
                    assert retry_message is None
                if guard=="card":
                    db.execute("UPDATE user_confirmations SET status='rejected' WHERE id=?",(card,))
                db.execute("UPDATE inbox SET work_state='replied' WHERE id=?",(task,))
                db.commit()
            assert count_alarm()==before+2
            print("PASS delivered-before-working, five-second backoff, one native activation, leader escalation and approval, session, closure guards")

            def update(query, args=()):
                db.execute(query,args)
                db.commit()

            def settle(task):
                update("UPDATE inbox SET work_state='replied' WHERE id=?",(task,))

            update("UPDATE inbox SET acknowledged=1 WHERE state IN ('pending','writing','delivery_uncertain')")
            settle(member_task)
            current_run=db.execute("SELECT grant_hash||':'||coalesce(session,'') FROM windows WHERE id=?",(author,)).fetchone()[0]
            history={}
            for previous_run in (None,"retired-grant:",current_run.split(":")[0]+":retired-session"):
                old=new_task(author,"queued")
                update("UPDATE inbox SET delivered_run=?,native_offer='claimed' WHERE id=?",(previous_run,old))
                history[old]=previous_run

            def confirm_delivery(task):
                assert http(base,f"/api/agent/receipts/{task}",{},**{"X-FF-Window-Grant":grant})[0]==204

            for old,previous_run in history.items():
                confirm_delivery(old)
                assert db.execute("SELECT delivered_run FROM inbox WHERE id=?",(old,)).fetchone()==(previous_run,)
            recovery("silent-platform",author)
            assert all(interrupt(old) is None for old in history) and count_alarm()==before+2

            silent=queue_task(author)
            assert take(grant,silent,platform=False)["id"]==silent
            confirm_delivery(silent)
            assert db.execute("SELECT state,work_state,working_run,delivered_run FROM inbox WHERE id=?",(silent,)).fetchone()==(
                "delivered","queued",None,current_run)
            recovery("silent-early",author,silent)
            assert interrupt(silent) is None and count_alarm()==before+2
            recovery("silent-platform",author,silent)
            assert interrupt(silent)==(1,4102444830000,None,0)
            recovery("platform-input",author,silent)
            assert interrupt(silent)==(1,4102444830000,None,0)
            recovery("dispatch-early",author,elapsed=25)
            assert interrupt(silent)==(1,4102444830000,None,0)
            recovery("dispatch-idle",author,elapsed=25)
            silent_child=interrupt(silent)[2]
            assert silent_child and silent in take(grant,silent_child)["message"]
            recovery("silent-platform",author,silent,elapsed=30)
            assert interrupt(silent)==(1,None,silent_child,0) and count_alarm()==before+2
            update("UPDATE inbox SET state='delivered' WHERE id=?",(silent_child,))
            recovery("silent-platform",author,silent,elapsed=35)
            assert interrupt(silent)==(1,None,silent_child,1) and count_alarm()==before+3
            assert db.execute("SELECT target FROM chat_delivery WHERE post=(SELECT id FROM chat_post WHERE source='workbench-system' ORDER BY rowid DESC LIMIT 1)").fetchone()==(first,)
            recovery("silent-platform",author,silent,elapsed=60)
            assert count_alarm()==before+3
            assert all(interrupt(old) is None for old in history)
            print("PASS silent recovery skips unmarked, old generation and old session deliveries; current receipt retries once")
            settle(silent)

            update("UPDATE inbox SET acknowledged=1 WHERE state='pending'")
            failed=new_task(first,"queued")
            recovery("platform-input",first,failed)
            recovery("dispatch-idle",first)
            failed_child=interrupt(failed)[2]
            assert failed in take(leader_grant,failed_child)["message"]
            update("UPDATE inbox SET state='delivered' WHERE id=?",(failed_child,))
            result=recovery("silent-platform",first,failed)
            assert result["mail"] and failed[:8] in result["payload"] and count_alarm()==before+4
            assert interrupt(failed)==(1,None,failed_child,1)
            settle(failed)

            for guard in ("none","replied","acknowledged","need_info","downstream","pending-card","running-card",
                          "continuation","pending-inbox","writing-inbox","delivery_uncertain-inbox"):
                guarded=new_task(author,"queued")
                blocker=None
                if guard in ("none","replied","acknowledged","need_info"):
                    field,value={"none":("reply_policy","none"),"replied":("work_state","replied"),
                                 "acknowledged":("acknowledged",1),"need_info":("work_state","need_info")}[guard]
                    update(f"UPDATE inbox SET {field}=? WHERE id=?",(value,guarded))
                elif guard=="downstream" or guard.endswith("-inbox"):
                    blocker=new_task(second if guard=="downstream" else author,"queued")
                    if guard=="downstream":
                        update("UPDATE inbox SET source=?,reply_policy='required' WHERE id=?",(author,blocker))
                    else:
                        update("UPDATE inbox SET state=? WHERE id=?",(guard.removesuffix("-inbox"),blocker))
                elif guard.endswith("-card"):
                    update("UPDATE user_confirmations SET status=? WHERE id=?",(guard.removesuffix("-card"),card))
                elif guard=="continuation":
                    update("""INSERT INTO session_continuation(id,window_id,engine,old_session,title,summary,stage)
                               VALUES(?,?,'codex','previous','continuing','fixture','handoff')""",(guarded,author))
                recovery("silent-platform",author,guarded)
                assert interrupt(guarded) is None and count_alarm()==before+4,guard
                if guard=="downstream":
                    settle(blocker)
                    recovery("silent-platform",author,guarded)
                    assert interrupt(guarded)==(1,4102444830000,None,0)
                    # A new downstream task arriving during the backoff cancels the reservation.
                    update("UPDATE inbox SET work_state='queued' WHERE id=?",(blocker,))
                    recovery("dispatch-idle",author,elapsed=25)
                    assert interrupt(guarded)==(0,None,None,0)
                if blocker:
                    update("UPDATE inbox SET acknowledged=1 WHERE id=?",(blocker,))
                if guard.endswith("-card"):
                    update("UPDATE user_confirmations SET status='rejected' WHERE id=?",(card,))
                if guard=="continuation":
                    update("DELETE FROM session_continuation WHERE id=?",(guarded,))
                settle(guarded)

            unsettled=new_task(author,"queued")
            for busy_signal in ("phase","short-phase","approval","transcript","plugin","short-plugin"):
                recovery("silent-"+busy_signal,author,unsettled)
                assert interrupt(unsettled) is None and count_alarm()==before+4,busy_signal
            settle(unsettled)

            # Native PTY uses the existing short-pointer delivery and cannot pull the reminder early.
            native_window,native_grant=agent(db,topic,project,"原生终端验证")
            update("UPDATE windows SET active_terminal_mode='native',auto_receive=1 WHERE id=?",(native_window,))
            native_task=new_task(native_window,"queued")
            recovery("silent-native",native_window,native_task)
            assert interrupt(native_task)==(1,4102444830000,None,0)
            recovery("dispatch-native",native_window,elapsed=25)
            native_retry=interrupt(native_task)[2]
            assert native_retry and take(native_grant,native_retry,platform=False) is None
            recovery("claim-pty",native_window,native_retry)
            assert native_task in take(native_grant,native_retry,platform=False)["message"]
            assert take(native_grant,native_retry,platform=False) is None
            update("UPDATE inbox SET state='delivered' WHERE id=?",(native_retry,))
            settle(native_task)
            print("PASS 25-second quiet guard, shared retry and escalation, downstream and approval waits, plugin and native pointer delivery")

            for scenario in ("approval-platform","approval-native"):
                result=probe_call(scenario,author)
                assert len(result["messages"])==2
                assert all("工作台 Agent 待介入" in item for item in result["messages"])
            assert count_alarm()==before+4
            print("PASS 25-second native/platform approval grace, active-page suppression, one mail per approval and no chat spam")

            db.execute("UPDATE windows SET auto_receive=0 WHERE id IN (?,?)",(first,author))
            db.execute("UPDATE topics SET leader_window_id=NULL WHERE id=?",(topic,))
            db.commit()
            check("platform","user")
            new_task()
            db.execute("UPDATE topics SET status='finished' WHERE id=?",(topic,))
            db.commit()
            assert forwarded(messages[0]["id"],dict(request,requestId=uuid4().hex))[0]==409
            check("platform",None,create=False)
            print("PASS platform failure, current-generation exit, retry and approval guards, native exit and 25 s idle grace, reply suppression, leader routing and blocked mail queue")
            print("PASS plain and escaped credential fields redacted, nested JSON parseable in diagnostics, leader inbox, group alerts and queued mail")

            migration=case/"legacy"
            migration.mkdir()
            with closing(sqlite3.connect(migration/"workbench.sqlite")) as old:
                db.backup(old)
                old.executescript("""
                    DROP TABLE agent_interrupt;
                    ALTER TABLE inbox DROP COLUMN delivered_run;
                    CREATE TABLE agent_interrupt(task TEXT PRIMARY KEY REFERENCES inbox(id) ON DELETE CASCADE,
                                                 last_reply INTEGER, alerted INTEGER NOT NULL DEFAULT 0);
                    """)
                old.execute("INSERT INTO agent_interrupt VALUES(?,12345,1)",(alerted,))
                old.commit()
            with host(exe,migration,project), closing(sqlite3.connect(migration/"workbench.sqlite")) as upgraded:
                assert upgraded.execute("SELECT last_reply,alerted,auto_retried,retry_due,retry_message FROM agent_interrupt WHERE task=?",
                                      (alerted,)).fetchone()==(12345,1,0,None,None)
                assert upgraded.execute("SELECT state,delivered_run FROM inbox WHERE id=?",(silent,)).fetchone()==("delivered",None)
            print("PASS old SQLite interrupt schema migrates in place and preserves alerts and replies")


if __name__=="__main__":
    verify(Path(sys.argv[1]).resolve(),Path(sys.argv[2]).resolve())
