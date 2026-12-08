"""Exercise batched CLI/MCP claims, platform inbox receipts and native pointer recovery without ConPTY."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
from urllib.parse import urlsplit
from uuid import uuid4

from check_group_chat import agent
from check_platform_drivers import FIXTURE
from check_unattended_delivery import build_policy_fixture, command, until
from check_workbench import host, http


def verify(exe, case, *, ui=False):
    root=case/"state"
    runner=build_policy_fixture(case/"fixture")
    with host(exe,root,case) as base, closing(sqlite3.connect(root/"workbench.sqlite")) as db:
        topic=http(base,"/api/topics",{"name":"合并投递","project":str(case)})[1]["id"]
        target,grant=agent(db,topic,case,"Receiver")
        first,first_grant=agent(db,topic,case,"Alpha")
        second,second_grant=agent(db,topic,case,"Beta")
        db.execute("UPDATE windows SET auto_receive=1 WHERE id=?",(target,))
        db.commit()

        def seed(text,count=1,source=None,offer=None,document=None,files=()):
            ids=[uuid4().hex for _ in range(count)]
            db.executemany("""INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,native_offer,document_ref,work_state)
                VALUES(?,?,?,?,?,?,0,'pending',?,?,?,'queued')""",[
                (id,source or [first,second][i%2],target,["Alpha","Beta"][i%2],text,json.dumps(files),topic,offer,document)
                for i,id in enumerate(ids)])
            db.commit()
            return ids

        def take(mcp=False,**kwargs):
            return command(exe,root,base,grant,"receive_message",mcp=mcp,**kwargs)[0]

        def row(id):
            return db.execute("SELECT state,delivered_by,retry_count,delivery_batch FROM inbox WHERE id=?",(id,)).fetchone()

        for n in range(1,12):
            ids=seed("积压 "+str(n),n)
            response=take(mcp=n in (1,11),batch=True)
            if n==1:
                assert response["id"]==ids[0] and "items" not in response and "合并收件" not in response["message"],response
                assert row(ids[0])[:2]==("delivered",None)
            else:
                assert [item["id"] for item in response["items"]]==ids[:10],response
                assert "FROM_AGENT: Alpha" in response["message"] and "FROM_AGENT: Beta" in response["message"]
                assert all(row(id)[:2]==("delivered","batch") for id in ids[:10])
                if n==11:
                    assert row(ids[10])[0]=="pending"
                    assert take(batch=True)["id"]==ids[10] and row(ids[10])[:2]==("delivered",None)

        ids=seed("逐条",2)
        assert take()["id"]==ids[0] and row(ids[1])[0]=="pending"
        assert take(batch=False)["id"]==ids[1]
        print("PASS CLI and stdio MCP keep single responses and original IDs across 2–10 items and 11 split 10+1")

        big=seed("界"*4500)[0]
        ids=seed("界"*1700,3)
        assert take(batch=True)["id"]==big and row(big)[1] is None
        response=take(batch=True)
        assert [item["id"] for item in response["items"]]==ids[:2]
        assert len(response["message"].encode("utf8"))<=12*1024 and row(ids[2])[0]=="pending"
        assert take(batch=True)["id"]==ids[2]

        before=seed("头")[0]
        restart=seed("重启恢复",source="workbench-restart")[0]
        after=seed("尾",2)
        assert take(batch=True)["id"]==before and row(restart)[0]=="pending"
        assert "TYPE: resume_after_restart" in take(batch=True)["message"] and row(after[0])[0]=="pending"
        assert [item["id"] for item in take(batch=True)["items"]]==after
        pane=seed("窗格",source="workbench-pane-user")[0]
        ordinary=seed("另一来源",2)
        assert take(batch=True)["id"]==pane and row(ordinary[0])[0]=="pending"
        assert [item["id"] for item in take(batch=True)["items"]]==ordinary
        handoff=seed("续传交接")[0]
        following=seed("接续之后",2)
        db.execute("""INSERT INTO session_continuation(id,window_id,engine,old_session,title,summary,stage)
                      VALUES(?,?,'codex','old','continuation','handoff','handoff')""",(handoff,target))
        db.commit()
        assert take(batch=True)["id"]==handoff and row(following[0])[0]=="pending"
        assert [item["id"] for item in take(batch=True)["items"]]==following
        db.execute("DELETE FROM session_continuation WHERE id=?",(handoff,))
        db.execute("INSERT INTO settings(key,value) VALUES(?,'1')",("peer_reader."+target,))
        db.commit()
        dedicated=seed("专用审阅",2)
        assert take(batch=True)["id"]==dedicated[0] and row(dedicated[1])[0]=="pending"
        assert take(batch=True)["id"]==dedicated[1]
        db.execute("DELETE FROM settings WHERE key=?",("peer_reader."+target,))
        db.commit()
        print("PASS UTF-8 byte limit, long single, continuation, restart, dedicated reader and pane/user separation")

        ids=seed("合并并发",20)
        with ThreadPoolExecutor(max_workers=4) as workers:
            results=list(workers.map(lambda _: take(batch=True),range(4)))
        claimed=[item["id"] for result in results if result for item in result["items"]]
        assert len(claimed)==len(set(claimed))==20 and set(claimed)==set(ids)
        assert all(row(id)[:2]==("delivered","batch") for id in ids)
        assert take(batch=True) is None

        replies=seed("分别回信",2)
        assert [item["id"] for item in take(batch=True)["items"]]==replies
        for index,(recipient,original) in enumerate(zip((first,second),replies)):
            body=f"独立回信 {index}"
            command(exe,root,base,grant,"send_to_agent",target=recipient,message=body,replyTo=original[:8])
            assert db.execute("SELECT source,target,reply_to FROM inbox WHERE text=?",(body,)).fetchone()==(target,recipient,original)

        db.execute("UPDATE windows SET active_terminal_mode='platform' WHERE id=?",(target,))
        db.commit()
        ids=seed("平台批次",3,offer="queued")
        headers={"X-FF-Window-Grant":grant,"X-FF-Platform-Terminal":"fixture"}
        code,result=http(base,"/api/agent/commands/receive_message",{"batch":True},**headers)
        assert code==200 and [item["id"] for item in result["items"]]==ids,result
        assert all(row(id)[:2]==("writing",None) for id in ids)
        bad_headers={"X-FF-Window-Grant":first_grant}
        assert http(base,f"/api/agent/receipts/{ids[0]}",{},**bad_headers)[0]==409
        command(exe,root,base,grant,"report_task_status",messageId=ids[1],status="working")
        assert all(row(id)[:2]==("delivered","batch") for id in ids)
        for _ in range(2):
            assert http(base,f"/api/agent/receipts/{ids[0]}",{},**headers)[0]==204
        assert all(row(id)[:2]==("delivered","batch") for id in ids)
        assert db.execute("SELECT work_state FROM inbox WHERE id=?",(ids[1],)).fetchone()==("working",)
        assert db.execute("SELECT work_state FROM inbox WHERE id=?",(ids[0],)).fetchone()!=("working",)
        failed=seed("未确认回执",2,offer="queued")
        assert http(base,"/api/agent/commands/receive_message",{"batch":True},**headers)[1]["id"]==failed[0]
        result=http(base,f"/api/agent/native-inbox/{failed[0]}/processing?failed=true",{},**headers)
        assert result[0]==204,result
        assert all(row(id)[:2]==("delivery_uncertain",None) for id in failed)
        assert http(base,f"/api/agent/receipts/{failed[0]}",{},**headers)[0]==204
        assert all(row(id)[:2]==("delivered","batch") for id in failed)
        assert http(base,f"/api/windows/{target}/auto-receive",{"batch":False},"PUT")[0]==204
        ids=seed("关闭自动合并",2,offer="queued")
        result=http(base,"/api/agent/commands/receive_message",{"batch":True},**headers)[1]
        assert result["id"]==ids[0] and "items" not in result and row(ids[1])[0]=="pending"
        assert http(base,f"/api/agent/receipts/{ids[0]}",{},**headers)[0]==204
        assert take()["id"]==ids[1]

        def manual_offer():
            return json.loads(subprocess.check_output(["dotnet",runner,exe,root,"manual-batch",target],
                                                      text=True,encoding="utf8",timeout=15))

        def verify_availability(expected,count):
            view=next(window for window in http(base,"/api/state")[1]["windows"] if window["agent"]["id"]==target)
            assert view["canMergeBatch"] is expected,view
            if ui:
                subprocess.run(["node",Path(__file__).with_name("check_delivery_batch_ui.cjs"),
                                base,target,str(expected).lower(),str(count)],check=True,timeout=45)

        files=[f"fixture/{'界'*56}/{'件'*56}/{index:02d}.txt" for index in range(20)]
        oversized=seed("附件超出合并容量",2,offer="queued",files=files)
        verify_availability(False,2)
        response=manual_offer()
        assert not response["ok"] and response["failure"]=="Conflict",response
        assert all(part in response["error"] for part in ("12 KiB","可逐条发送")),response
        for index,id in enumerate(oversized):
            assert row(id)==("pending",None,0,None)
            assert db.execute("SELECT native_offer FROM inbox WHERE id=?",(id,)).fetchone()==("queued",)
            if index:
                unavailable=manual_offer()
                assert unavailable["failure"]=="Conflict" and "没有两条" in unavailable["error"],unavailable
            assert take()["id"]==id and row(id)[:2]==("delivered",None)

        fits=seed("前两条附件可合并",3,offer="queued",files=files[:12])
        verify_availability(True,3)
        assert manual_offer()=={"ok":True}
        result=http(base,"/api/agent/commands/receive_message",{"batch":True},**headers)[1]
        assert [item["id"] for item in result["items"]]==fits[:2]
        assert http(base,f"/api/agent/receipts/{fits[0]}",{},**headers)[0]==204
        assert all(row(id)[:2]==("delivered","batch") for id in fits[:2])
        assert row(fits[2])[0]=="pending" and take()["id"]==fits[2]
        print("PASS oversized manual batch leaves original rows pending; smaller batch works with auto-batch off")

        assert http(base,f"/api/windows/{target}/auto-receive",{"batch":True},"PUT")[0]==204
        db.execute("UPDATE windows SET active_terminal_mode=NULL WHERE id=?",(target,))
        db.commit()
        print("PASS concurrent exactly-once claims, independent replies, atomic platform receipts, grant scope and opt-out")

        ids=seed("PTY 指针",3,document="fixture.md",files=["fixture.png"])
        pointer=subprocess.check_output(["dotnet",runner,exe,root,"pty-batch",target,ids[0]],
                                        text=True,encoding="utf8",timeout=15)
        assert f"MSG_ID: {ids[0][:8]} | MSG_BATCH: 3" in pointer and "batch=true" in pointer
        assert all(row(id)[0]=="delivery_uncertain" and row(id)[3]==ids[0] for id in ids)
        db.execute("""UPDATE inbox SET native_offered_at=strftime('%s','now')-100,last_attempt_at=strftime('%s','now')-100
                      WHERE delivery_batch=?""",(ids[0],))
        db.commit()
        subprocess.run(["dotnet",runner,exe,root,"idle"],check=True,timeout=15)
        assert all(row(id)==("pending",None,1,ids[0]) for id in ids)
        resent=subprocess.check_output(["dotnet",runner,exe,root,"pty-batch",target,ids[0]],
                                       text=True,encoding="utf8",timeout=15)
        assert resent==pointer
        result=take(mcp=True,messageId=ids[0][:8],batch=True)
        assert [item["id"] for item in result["items"]]==ids
        assert "HANDOFF_DOC: fixture.md" in result["message"] and "ATTACH_FILES: fixture.png" in result["message"]
        assert all(row(id)[:2]==("delivered","batch") for id in ids)
        assert take(messageId=ids[0][:8],batch=True) is None
        print("PASS native single pointer preserves document and attachment metadata and cannot be consumed twice")

        verify_platform(exe,case,root,base,db,runner,target,grant,seed,row)


def verify_platform(exe,case,root,base,db,runner,target,grant,seed,row):
    session=str(uuid4())
    proof=case/"platform-steer"
    log=case/"batch-wire.jsonl"
    control="ff-platform-batch-"+uuid4().hex
    launcher=case/"fixture.mjs"
    launcher.write_text(FIXTURE,encoding="utf8")
    if os.name=="nt":
        launcher=case/"fixture.cmd"
        launcher.write_text('@echo off\nnode "%~dp0fixture.mjs" %*\n')
    else:
        launcher.chmod(0o700)
    env=dict(os.environ,TEST_DRIVER="codex",TEST_SESSION=session,TEST_PLATFORM_STEER=str(proof),TEST_BATCH_PROOF=str(log),
             TEST_LATE_CODEX_STEER="1",FF_P0_WINDOW_GRANT=grant,FF_AGENT_PORT=str(urlsplit(base).port),
             FF_DSH_WORKBENCH_ROOT=str(root),FF_DSH_MCP_SERVERS="[]",FF_PLATFORM_RPC_ARGS="[]",
             FF_DSH_MODEL="",FF_DSH_EFFORT="",FF_CODEX_EXE=str(launcher),FF_PLATFORM_CONTROL=control)
    db.execute("UPDATE windows SET session=?,active_terminal_mode='platform',receive_mode='queued' WHERE id=?",(session,target))
    db.commit()
    started=seed("【开发】 平台空闲第一批",2,offer="queued")
    with (case/"platform.log").open("wb") as output, subprocess.Popen(
        ["dotnet",exe,"platform-terminal","codex",session],cwd=case,env=env,
        stdin=subprocess.PIPE,stdout=output,stderr=output,
    ) as child:
        try:
            until(proof.with_suffix(".starting").is_file)
            assert all(row(id)[0]=="writing" for id in started)
            proof.with_suffix(".release").touch()
            until(lambda:all(row(id)[:2]==("delivered","batch") for id in started))
            steer=seed("【审核】 steer-follow-up",2,offer="queued")
            subprocess.run(["dotnet",runner,exe,root,"steer-batch",control,steer[0]],check=True,timeout=15)
            until(lambda:all(row(id)[:2]==("delivered","batch-steer") for id in steer))
            calls=[json.loads(line) for line in log.read_text(encoding="utf8").splitlines()]
            assert [method for method,_ in calls]==["turn/start","turn/steer"],calls
            for (_,prompt),ids in zip(calls,[started,steer]):
                assert all(f"MSG_ID: {id[:8]}" in prompt for id in ids) and "合并收件" in prompt,prompt
                assert prompt.count("WORKBENCH_GUIDE:")==1,prompt
            assert calls[0][1].count("这是工作台绑定的会话")==1 and "kind=develop" in calls[0][1]
            assert "这是工作台绑定的会话" not in calls[1][1] and "topic=review-checklist" in calls[1][1]
        finally:
            if child.poll() is None:
                child.kill()
                child.wait(timeout=10)
    print("PASS real platform terminal transport and named pipe: one Codex RPC for idle and one for steering, with all receipts")


if __name__=="__main__":
    exe=Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(prefix="ff-delivery-batches-") as directory:
        verify(exe,Path(directory),ui="--ui" in sys.argv)
