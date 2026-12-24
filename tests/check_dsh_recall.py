"""Real dsh-pane + installed ACP, private workbench, loopback synthetic provider only."""
import json, os, shutil, sqlite3, sys, tempfile, time
from contextlib import closing
from pathlib import Path
from check_dsh_engine import verify


def scenario(db,request,root,project,original,wid,topic,grant,captured,enter,output,wait_output,errors):
    idle="\x1b[1mdsh >"
    def sid():
        return db.execute("SELECT session FROM windows WHERE id=?",(wid,)).fetchone()[0]
    assert not captured
    print("PASS boot 0 model requests",flush=True)
    db.execute("UPDATE topics SET leader_window_id=? WHERE id=?",(wid,topic))
    db.commit()
    request("knowledge/project",dict(project=str(project),mode="shared"),"PUT")
    for n in range(4):
        request("agent/commands/kb_write",dict(scope="project",path=f"hint{n}.md",title=f"OrbitDemo 方案{n}",content="BODY_NOT_FOR_PROMPT",status="done"),**{"X-FF-Window-Grant":grant})
    request("agent/commands/kb_write",dict(scope="project",path="hintAudit.md",title="LX 审核统计默认口径",keywords=["审核","审核情况"],content="BODY_NOT_FOR_PROMPT",status="done"),**{"X-FF-Window-Grant":grant})
    def send(text,split=False,hints=0,reply=None):
        before=sid()
        start=len(captured)
        offset=len(output())
        post=request("topics/"+topic+"/chat",dict(text=text,targets=[wid],replyTo=reply))
        mid=db.execute("SELECT id FROM chat_delivery WHERE post=?",(post["id"],)).fetchone()[0]
        db.execute("UPDATE inbox SET native_offer='queued',native_offered_at=? WHERE id=?",(int(time.time()),mid))
        db.commit()
        wait_output("FF_DSH_RESPONSE",offset,170)
        wait_output(idle,offset,35)
        assert errors.empty(),errors.get_nowait()
        assert len(captured)==start+1,(start,len(captured))
        msg,history,model,size=captured[-1]
        assert mid[:8] in msg and text in msg
        row=db.execute("SELECT state,work_state FROM inbox WHERE id=?",(mid,)).fetchone()
        print(text,"changed",before!=sid(),"calls",len(captured),"history",history,"message_bytes",size,"hints",msg.count("hint"),"receipt",row,"model",model,flush=True)
        assert (before!=sid())==split and row[0]=="delivered",output()[-1100:]
        assert msg.count("hint")==hints and "BODY_NOT_FOR_PROMPT" not in msg,msg[-600:]
        if split: assert history==1,history
        db.execute("UPDATE inbox SET work_state='replied' WHERE id=?",(mid,))
        db.commit()
        with closing(sqlite3.connect(root/"dsh-usage.sqlite")) as ledger:
            row=ledger.execute("SELECT turn,uncached,hits,output FROM totals WHERE session=?",(sid(),)).fetchone()
            assert row
            print("usage",row,flush=True)
            ledger.execute("INSERT OR REPLACE INTO breakdown VALUES(?,0,0,0,23389)",(sid(),))
            ledger.commit()
        return mid
    first=send("请解释 OrbitDemo 原理",hints=3)
    post=db.execute("SELECT post FROM chat_delivery WHERE id=?",(first,)).fetchone()[0]
    for text in ["继续解释之前的 OrbitDemo 方案","下一步怎么做？","请按门店汇总","请把以上代码转成 Python","请把第一个方案实现一下"]:
        send(text)
    send("请解释 OrbitDemo 原理",reply=post)
    db.execute("INSERT INTO user_confirmations(id,topic,requester,name,project,request,status) VALUES('fixture',?,?,'fixture',?,?,'pending')",(topic,wid,str(project),json.dumps(dict(kind="approval",title="fixture"))))
    db.commit()
    send("请解释 OrbitDemo 原理")
    db.execute("UPDATE user_confirmations SET status='rejected' WHERE id='fixture'")
    db.execute("UPDATE inbox SET work_state='working' WHERE id=?",(first,))
    db.commit()
    send("请解释 OrbitDemo 原理")
    db.execute("UPDATE inbox SET work_state='replied' WHERE id=?",(first,))
    db.commit()
    control=root/"dsh-controls"/(wid+".json")
    control.parent.mkdir(exist_ok=True)
    control.write_text('{"mode":"standard","recall":false}')
    send("请解释 OrbitDemo 原理")
    control.write_text('{"mode":"standard","steps":0}')
    send("查下审核情况",True,1)
    for text in ["查审核","请查一下审核情况"]:
        with closing(sqlite3.connect(root/"dsh-usage.sqlite")) as ledger:
            ledger.execute("UPDATE breakdown SET messages=42 WHERE session=?",(sid(),))
            ledger.commit()
        send(text,hints=1)
    send("帮我写一段生日贺词",True)
    send("请分析 OrbitDemo 设计",True,3)
    request("knowledge/project",dict(project=str(project),mode="local_only"),"PUT")
    send("请介绍 OrbitDemo 数据",True)
    offset=len(output())
    calls=len(captured)
    enter("/resume "+original)
    wait_output("已切换会话",offset,160)
    assert sid()==original and len(captured)==calls
    print("PASS manual resume, no extra requests",flush=True)
    send("请解释 OrbitDemo 原理")
    assert sid()==original and captured[-1][1]>1
    print("PASS selected history retained",flush=True)


if __name__=="__main__":
    for key in list(os.environ):
        if key.startswith(("FF_","DSH_","DEEPSEEK_")): del os.environ[key]
    exe=Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory() as td:
        os.environ["LOCALAPPDATA"]=str(Path(td)/"local")
        verify(exe,Path(td),shutil.which("dsh.cmd" if os.name=="nt" else "dsh"),True,True)
