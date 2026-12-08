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
from urllib.parse import urlencode
from urllib.request import Request, urlopen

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
                if scenario=="platform-exit-old":
                    db.execute("UPDATE inbox SET working_run='old-grant:' WHERE id=?",(task,))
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
                    assert db.execute("SELECT count(*) FROM chat_delivery WHERE post=?",(post[0],)).fetchone()==(0,)
                    detail=post[1]
                    assert task[:8] in detail and "\x1b" not in detail
                    assert "fixture-sensitive-marker" not in detail and "sk-fixture-marker-1234" not in detail
                    check_masks(detail,"group alert")
                    if expected=="user":
                        check_masks(result["payload"],"email queue")
                    if scenario in ("platform","exit"): assert "quota reached" in detail
                    if scenario=="exit": assert "退出码 9" in detail
                    if scenario.startswith("platform-exit"): assert "平台终端意外退出（退出码 9）" in detail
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
            alerted=check("platform","user",leader=first,settle=False)
            check("platform",None,leader=first,create=False)
            db.execute("UPDATE inbox SET work_state='completed' WHERE id=?",(alerted,))
            db.commit()
            check("exit","user")
            check("platform-exit-old",None)
            check("platform-exit","user")
            db.execute("UPDATE windows SET active_terminal_mode='native' WHERE id=?",(author,))
            db.commit()
            check("idle-native",None)
            check("exit-normal",None)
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
            settings_retry="/api/settings/failed-turn-retry"
            assert http(base,settings_retry)[0]==403
            assert http(base,settings_retry,{"enabled":True},"PUT")[0]==403
            assert http(base,settings_retry,**view)==(200,{"enabled":False})
            assert http(base,settings_retry,{},"PUT",**view)[0]==400

            def set_retry(enabled):
                assert http(base,settings_retry,{"enabled":enabled},"PUT",**view)==(200,{"enabled":enabled})

            for enabled in (False,True):
                set_retry(enabled)
                before=db.execute("SELECT count(*) FROM inbox").fetchone()[0]
                received=check("platform-exit-received","user",status="queued")
                assert interrupt(received)==(0,None,None,1)
                assert db.execute("SELECT count(*) FROM inbox").fetchone()[0]==before+1
            set_retry(False)
            normal=check("platform-exit-received-normal",None,status="queued")
            assert interrupt(normal) is None

            disabled=new_task(author,"queued")
            result=recovery("platform-input",author,disabled)
            assert result["mail"] and interrupt(disabled)==(0,None,None,1)
            db.execute("UPDATE inbox SET work_state='replied' WHERE id=?",(disabled,))
            db.commit()
            set_retry(True)
            before=count_alarm()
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
            assert recovery("platform-input",author,member_retry)["mail"]
            assert count_alarm()==before+2 and interrupt(member_task)[3]==1
            assert db.execute("SELECT target FROM chat_delivery WHERE post=(SELECT id FROM chat_post WHERE source='workbench-system' ORDER BY rowid DESC LIMIT 1)").fetchone() is None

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
            print("PASS default off, exact failure, one platform retry, group system notice, approval, generation and closure guards")

            def update(query, args=()):
                db.execute(query,args)
                db.commit()

            def settle(task):
                update("UPDATE inbox SET work_state='replied' WHERE id=?",(task,))

            update("UPDATE inbox SET acknowledged=1 WHERE state IN ('pending','writing','delivery_uncertain')")
            settle(member_task)
            current_run=db.execute("SELECT grant_hash||':'||coalesce(session,'') FROM windows WHERE id=?",(author,)).fetchone()[0]

            # Normal completion and historical unclosed tasks have no alarm path with the switch on.
            old=new_task(author,"queued")
            update("UPDATE inbox SET delivered_run=NULL WHERE id=?",(old,))
            current=new_task(author,"queued")
            before=count_alarm()
            for scenario in ("platform-completed","idle-native"):
                recovery(scenario,author,current)
            assert interrupt(old) is None and interrupt(current) is None and count_alarm()==before
            recovery("platform-input",author,old)
            assert interrupt(old) is None and count_alarm()==before
            print("PASS normal completion and idle preserve unfinished tasks without retries or alerts")

            # Turn the switch off with both a reservation and a claimed retry. Existing work is kept.
            reserved=new_task(author,"queued")
            recovery("platform-input",author,reserved)
            issued=new_task(first,"queued")
            recovery("platform-input",first,issued)
            recovery("dispatch-idle",first)
            claimed=interrupt(issued)[2]
            assert claimed and take(leader_grant,claimed)["interruptRetry"]
            ordinary=queue_task(first)
            set_retry(False)
            assert interrupt(reserved)==(1,None,None,0)
            assert db.execute("SELECT state,acknowledged FROM inbox WHERE id=?",(claimed,)).fetchone()==("cancelled",1)
            assert db.execute("SELECT state,acknowledged FROM inbox WHERE id=?",(ordinary,)).fetchone()==("pending",0)
            assert db.execute("SELECT state,work_state FROM inbox WHERE id=?",(issued,)).fetchone()==("delivered","queued")
            recovery("verify-claimed-retry",first,claimed)
            set_retry(True)
            recovery("dispatch-idle",author)
            assert interrupt(reserved)==(1,None,None,0)
            update("UPDATE inbox SET acknowledged=1 WHERE id=?",(ordinary,))
            settle(issued)
            settle(reserved)

            # Also exercise the claim boundary with a legacy retry left in queue while off.
            waiting=new_task(author,"queued")
            recovery("platform-input",author,waiting)
            recovery("dispatch-idle",author)
            waiting_child=interrupt(waiting)[2]
            update("UPDATE settings SET value='0' WHERE key='auto_retry_failed_turn'")
            assert take(grant,waiting_child) is None
            assert db.execute("SELECT state FROM inbox WHERE id=?",(waiting_child,)).fetchone()==("cancelled",)
            set_retry(True)
            settle(waiting)

            # Successful manual pane submission cancels a retry and a late error from that turn.
            manual=new_task(author,"queued")
            recovery("platform-input",author,manual)
            recovery("dispatch-idle",author)
            manual_child=interrupt(manual)[2]
            manual_id=uuid4().hex
            form=urlencode({"id":manual_id,"text":"先暂停"}).encode()
            with urlopen(Request(f"{base}/api/windows/{author}/messages",data=form,
                         headers={"Content-Type":"application/x-www-form-urlencoded",**view}),timeout=5) as response:
                assert response.status==200
            assert db.execute("SELECT state FROM inbox WHERE id=?",(manual_child,)).fetchone()==("cancelled",)
            assert db.execute("SELECT state FROM inbox WHERE id=?",(manual_id,)).fetchone()==("pending",)
            recovery("platform-late",author,manual)
            assert count_alarm()==before
            update("UPDATE inbox SET acknowledged=1 WHERE id=?",(manual_id,))
            settle(manual)

            for action in ("user-stop","user-interrupt-send"):
                stopped=new_task(author,"queued")
                recovery("platform-input",author,stopped)
                recovery("dispatch-idle",author)
                stopped_child=interrupt(stopped)[2]
                assert stopped_child
                recovery(action,author,stopped)
                assert db.execute("SELECT state FROM inbox WHERE id=?",(stopped_child,)).fetchone()==("cancelled",)
                assert count_alarm()==before
                assert db.execute("SELECT state,work_state FROM inbox WHERE id=?",(stopped,)).fetchone()==("delivered","queued")
                settle(stopped)
            print("PASS toggle, claim, manual message, stop and interrupt-send cancel pending retries and late alerts")

            for scenario in ("approval-platform","approval-native"):
                result=probe_call(scenario,author)
                assert len(result["messages"])==2
                assert all("工作台 Agent 待介入" in item for item in result["messages"])
            assert count_alarm()==before
            print("PASS 25-second native/platform approval grace, active-page suppression, one mail per approval and no chat spam")

            db.execute("UPDATE windows SET auto_receive=0 WHERE id IN (?,?)",(first,author))
            db.execute("UPDATE topics SET leader_window_id=NULL WHERE id=?",(topic,))
            db.commit()
            check("platform","user")
            legacy_original=new_task(author,"queued")
            legacy_child=queue_task(author)
            db.execute("UPDATE inbox SET source='workbench-interrupt-retry' WHERE id=?",(legacy_child,))
            db.execute("INSERT INTO agent_interrupt(task,auto_retried,retry_due,retry_message) VALUES(?,1,4102444805000,?)",
                       (legacy_original,legacy_child))
            db.execute("UPDATE topics SET status='finished' WHERE id=?",(topic,))
            db.commit()
            assert forwarded(messages[0]["id"],dict(request,requestId=uuid4().hex))[0]==409
            check("platform",None,create=False)
            print("PASS platform failure, current-generation exit, retry and approval guards, ordinary idle, and offline blocked mail")
            print("PASS plain and escaped credential fields redacted, nested JSON parseable in diagnostics, group alerts and queued mail")

            migration=case/"legacy"
            migration.mkdir()
            with closing(sqlite3.connect(migration/"workbench.sqlite")) as old:
                db.backup(old)
                old.executescript("""
                    ALTER TABLE agent_interrupt RENAME TO prior_interrupt;
                    ALTER TABLE inbox DROP COLUMN delivered_run;
                    ALTER TABLE windows DROP COLUMN interrupt_takeover_at;
                    CREATE TABLE agent_interrupt(task TEXT PRIMARY KEY REFERENCES inbox(id) ON DELETE CASCADE,
                                                 last_reply INTEGER, alerted INTEGER NOT NULL DEFAULT 0,
                                                 auto_retried INTEGER NOT NULL DEFAULT 0,retry_due INTEGER,retry_message TEXT);
                    INSERT INTO agent_interrupt(task,auto_retried,retry_due,retry_message)
                    SELECT task,auto_retried,retry_due,retry_message FROM prior_interrupt WHERE retry_due IS NOT NULL;
                    DROP TABLE prior_interrupt;
                    """)
                old.execute("INSERT INTO agent_interrupt(task,last_reply,alerted) VALUES(?,12345,1)",(alerted,))
                old.commit()
            with host(exe,migration,project), closing(sqlite3.connect(migration/"workbench.sqlite")) as upgraded:
                assert upgraded.execute("SELECT last_reply,alerted,auto_retried,retry_due,retry_message FROM agent_interrupt WHERE task=?",
                                      (alerted,)).fetchone()==(12345,1,0,None,None)
                assert upgraded.execute("SELECT state,delivered_run FROM inbox WHERE id=?",(legacy_original,)).fetchone()==("delivered",None)
                assert upgraded.execute("SELECT retry_due FROM agent_interrupt WHERE task=?",(legacy_original,)).fetchone()==(None,)
                assert upgraded.execute("SELECT state,acknowledged FROM inbox WHERE id=?",(legacy_child,)).fetchone()==("cancelled",1)
            print("PASS old SQLite interrupt schema migrates in place and preserves alerts and replies")


if __name__=="__main__":
    verify(Path(sys.argv[1]).resolve(),Path(sys.argv[2]).resolve())
