"""Run with the pinned loopback host from voice_test_build.py. No real credentials."""
import base64,json,os,sqlite3,subprocess,sys,tempfile,time
from pathlib import Path
from contextlib import closing
from urllib.request import urlopen
from websockets.sync.client import connect
from check_voice_live import mock_provider,tool
from check_workbench import host,http
from check_group_chat import agent

def run(tmp,exe,out):
    server,requests,answers,key=mock_provider(tmp)
    root,folder=tmp/"data",tmp/"原项目"
    folder.mkdir()
    with server,host(exe,root,folder,startup_timeout=75) as base,closing(sqlite3.connect(root/"workbench.sqlite")) as db:
        def group(path,name):
            path.mkdir(exist_ok=True)
            t=http(base,"/api/topics",dict(name=name,project=str(path)))[1]["id"]
            agent(db,t,path,"CTO助理")
            db.commit()
            return t
        a=group(folder,"当前组")
        b=group(tmp/"公司项目","质量保障组")
        page=http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]
        use_asr=False
        def save(asr,grants=None):
            nonlocal use_asr
            use_asr=bool(asr)
            settings=dict(provider="openai",enabled=True,allowedTopicIds=grants or [a,b],apiKey=key,
                endpoint="https://127.0.0.1:%d/v1/chat/completions"%server.server_port)
            if asr:settings["asrEndpoint"]="wss://127.0.0.1:%d/asr"%server.server_port
            assert http(base,"/api/voice/settings",settings,"PUT",**{"X-FF-View":page})[0]==200
        def start(mode="continuous"):
            ws=connect("ws"+base[4:]+"/api/voice/session?page="+page+"&mode="+mode+"&view=chat&topic="+a,origin=base,proxy=None)
            assert json.loads(ws.recv(15))["type"]=="ready"
            return ws
        deltas=[]
        def turn(*replies):
            deltas.clear()
            assert not answers
            if replies and not server.finals:
                fn=replies[0].get("tool_calls",[{}])[0].get("function",{})
                b0=json.loads(fn.get("arguments","{}")).get("b")
                if b0 and use_asr:server.finals.append(b0)
            answers.extend(replies)
            ws.send(json.dumps(dict(type="audio",data=base64.b64encode(bytes([11,12])*4000).decode())))
            ws.send('{"type":"commit"}')
            while True:
                r=json.loads(ws.recv(16))
                if r["type"] in ("stage","silence","forgotten"):continue
                if r["type"]=="delta":
                    deltas.append(r["text"])
                    continue
                assert not answers and r["type"] in ("turn","compose","end"),r
                return r
        def end():
            assert turn(tool("hangup"))["type"]=="end"
        def prepare(**args):return tool("prepare_message",**args)
        def check(edit,body):
            assert edit["body"]==body and len(edit["choices"])==1,edit
            to,=edit["choices"]
            assert to["topicId"]==b and to["name"]=="CTO助理" and to["node"] is None
        body="问一下之前的优化是否能解决这两个问题"
        with urlopen(base+"/api/events?page="+page,timeout=130) as stream:
            assert stream.readline()
            if "assistant" in sys.argv:
                save(True)
                from voice_assistant import verify
                verify(base,out,server,answers,db,requests)
                server.shutdown()
                return
            if "context" in sys.argv:
                save(True)
                with start() as ws:
                    server.finals.append("让公司项目的CTO助理先核实")
                    draft=turn(prepare(pn="公司项目",mn="CTO助理",b="先核实"))
                    check(draft["edit"],"先核实")
                    ws.send(json.dumps(dict(type="composed",seq=1,data=b,filled=True,ticket=draft["ticket"])))
                    server.finals.append("改发给原项目的CTO助理")
                    replace=turn(prepare(op="replace",pn="原项目",mn="CTO助理"))
                    assert replace["edit"]["choices"][0]["topicId"]==a
                    ws.send(json.dumps(dict(type="composed",seq=2,data=a,filled=True)))
                    ws.send(json.dumps(dict(type="undo",seq=3)))
                    assert json.loads(ws.recv(12))["edit"]["operation"]=="undo"
                    ws.send(json.dumps(dict(type="composed",seq=3,data=a,filled=False)))
                    ws.send(json.dumps(dict(type="changed",topic=a,empty=True)))
                    result=turn(dict(content="本通没有发送"))
                    facts=requests[-1]["messages"][0]["content"]
                    assert "撤销" in facts and "replace" in facts and "手改已空" in facts and "已落稿" in facts and draft["ticket"] not in facts
                    assert result["type"]=="turn" and "没有发送" in result["text"]
                    ws.send(json.dumps(dict(type="display",data=result["display"])))
                    turn(dict(content="没有其他操作"))
                    assert "展示" in requests[-1]["messages"][0]["content"]
                    ws.send('{"type":"forget"}')
                    assert json.loads(ws.recv(5))["history"]==[]
                    turn(dict(content="已清空"))
                    assert "先核实" not in requests[-1]["messages"][0]["content"]
                    end()
                assert not db.execute("select count(*) from inbox").fetchone()[0]
                with start() as ws:
                    server.finals.append("让公司项目的CTO助理先看一下")
                    draft=turn(prepare(pn="公司项目",mn="CTO助理",b="先看一下"))
                    ws.send(json.dumps(dict(type="composed",data=b,filled=True,ticket=draft["ticket"])))
                    server.finals.append("确认发送")
                    # A browser's claim alone must never be promoted to enqueued.
                    ws.send(json.dumps(dict(type="audio",data=base64.b64encode(bytes([11,12])*4000).decode())))
                    ws.send('{"type":"commit"}')
                    r=json.loads(ws.recv(10))
                    while r["type"]=="stage":r=json.loads(ws.recv(10))
                    assert r["type"]=="confirmed",r
                    ws.send(json.dumps(dict(type="submitted",data=r["opId"])))
                    turn(dict(content="请核对群聊"))
                    facts=requests[-1]["messages"][0]["content"]
                    assert "结果未知" in facts and r["opId"] not in facts
                    answer=turn(dict(fragments=["消息已","入","列"]))
                    assert deltas and not any("已入列" in s for s in deltas)
                    assert "结果未知" in answer["text"] and "勿重发" in answer["text"]
                    ws.send(json.dumps(dict(type="display",data=answer["display"])))
                    turn(dict(content="请核对"))
                    assert "消息已入列" not in requests[-1]["messages"][0]["content"]
                    end()
                with start() as ws:
                    server.finals.append("让公司项目的CTO助理检查进度")
                    draft=turn(prepare(pn="公司项目",mn="CTO助理",b="检查进度"))
                    ws.send(json.dumps(dict(type="composed",data=b,filled=True,ticket=draft["ticket"])))
                    server.finals.append("确认发送")
                    ws.send(json.dumps(dict(type="audio",data=base64.b64encode(bytes([11,12])*4000).decode())))
                    ws.send('{"type":"commit"}')
                    r=json.loads(ws.recv(10))
                    while r["type"]=="stage":r=json.loads(ws.recv(10))
                    assert r["type"]=="confirmed",r
                    dest=draft["edit"]["choices"][0]
                    status,_=http(base,"/api/topics/"+b+"/chat",dict(text="@CTO助理 检查进度",
                        targets=[dest["id"]],requestId=r["opId"],voiceTarget=dest),**{"X-FF-View":page})
                    assert status==200,status
                    post,=db.execute("select id from chat_post where request_id=?",(r["opId"],)).fetchone()
                    for _ in range(2):ws.send(json.dumps(dict(type="submitted",data=r["opId"])))
                    turn(dict(content="已入列"))
                    facts=requests[-1]["messages"][0]["content"]
                    assert facts.count(post)==1 and "已入列" in facts and r["opId"] not in facts
                    answer=turn(dict(fragments=["消息","未发","送"]))
                    assert deltas and not any("未发送" in s for s in deltas)
                    assert "已入列" in answer["text"] and "已读" not in answer["text"]
                    ws.send(json.dumps(dict(type="display",data=answer["display"])))
                    turn(prepare(b=body))
                    ws.send('{"type":"dismissPreview","data":"discard"}')
                    ack=json.loads(ws.recv(5))
                    assert ack["reset"] and "丢弃" in ack["text"]
                    answer=turn(dict(content="已发送且已读"))
                    assert "已入列" in answer["text"] and "已读" not in answer["text"]
                    facts=requests[-1]["messages"][0]["content"]
                    assert facts.count(post)==1 and "待补已丢弃" in facts and "消息未发送" not in facts
                    assert "已发送且已读" not in facts and "检查进度" in facts
                    end()
                    print("PASS real chat enqueue, message ID and duplicate acknowledgement")
                with start() as ws:
                    before=db.execute("select count(*) from chat_post").fetchone()[0]
                    server.finals.append("让公司项目的CTO助理核对")
                    old=turn(prepare(pn="公司项目",mn="CTO助理",b="核对"))
                    assert old["ticket"]
                    ws.send('{"type":"dismissPreview","data":"discard"}')
                    assert json.loads(ws.recv(5))["reset"]
                    ws.send(json.dumps(dict(type="composed",seq=1,data=b,filled=True,ticket=old["ticket"])))
                    server.finals.append("确认发送")
                    assert "勿重发" in turn(dict(content="已发送"))["text"]
                    assert before==db.execute("select count(*) from chat_post").fetchone()[0]
                    end()
                    print("PASS obsolete composed receipt cannot arm a dismissed ticket")
                with start() as ws:
                    turn(prepare(b=body))
                    assert json.loads(ws.recv(38))["type"]=="forgotten"
                    later=turn(prepare(op="refine",mn="CTO助理",pn="公司项目"))
                    check(later["edit"],body)
                    assert later["manualOnly"] and not later.get("ticket")
                    save(False)
                    assert json.loads(ws.recv(10))["outcome"]=="blocked"
                print("PASS streamed receipt corrections, pending dismissal retained verified history")
                print("PASS manual change, read-only question, display, forget, unverified receipt, timeout, revoke")
                server.shutdown()
                return
            save(False)
            if "six" in sys.argv:
                with start() as ws:
                    selected=turn(prepare(op="write",pn="公司项目",mn="CTO助理"))
                    check(selected["edit"],"")
                    ws.send(json.dumps(dict(type="composed",data=b)))
                    for i in range(8):
                        q=turn(tool("map_agents",mn="他"),dict(content="查询完成"))
                        assert len(q["history"])==min(i+1,6)
                        assert "CTO助理" in requests[-1]["messages"][-1]["content"]
                    draft=turn(prepare(op="write",b=body))
                    check(draft["edit"],body)
                    assert len(draft["history"])==6 and draft["manualOnly"]
                    assert all("body" not in h for h in draft["history"])
                    ws.send('{"type":"forget"}')
                    assert json.loads(ws.recv(5))["history"]==[]
                    assert "edit" not in turn(prepare(op="recent"))
                    end()
                print("PASS 8 completed queries, six history slots, separate active draft, forget, no ASR manual")
                server.shutdown()
                return
            for label in ("我是 CTO 助理","我是说 CTO 助理"):
                with start() as ws:
                    assert "收件人" in turn(prepare(op="write",pn="公司项目",mn="未知",b=body))["text"]
                    assert "收件人" in turn(tool("switch_topic",pn="公司项目"))["text"]
                    check(turn(prepare(op="refine",mn=label))["edit"],body)
                    state=requests[-1]["messages"][0]["content"].split("live=")[1]
                    assert body not in state and "history[" in state and state.count("pending_recipient")==2
                    end()
            logs=db.execute("select * from voice_audit").fetchall()
            assert body not in str(logs) and "CTO" not in str(logs)
            assert "voice_switch_topic" not in str(logs) and str(logs).count("pending_recipient")==4
            print("PASS both 3090dd54 sequences, two identical names, zero navigation, bounded context, redacted audit")
            with start() as ws:
                assert "重说" in turn(dict(content="要发给谁？"))["text"]
                q=turn(dict(content="要发给谁"))
                assert q["text"].startswith("要发给谁") and "未保存正文" in q["text"] and "完整正文" in q["text"]
                assert turn(dict(content="未识别"))["text"]=="未识别"
                assert "edit" not in turn(prepare(op="refine",mn="CTO助理"))
                print("PASS punctuationless text discloses unsaved draft, silence unchanged")
                assert "分段" in turn(prepare(b="文"*4001))["text"]
                assert "收件人" in turn(prepare(b="文"*4000))["text"]
                assert "分段" in turn(prepare(op="append",b="文"))["text"]
                assert "收件人" in turn(prepare(op="revise",b=body))["text"]
                assert "收件人" in turn(tool("switch_topic",pn="公司项目"))["text"]
                assert "查询" in turn(tool("map_overview"),dict(content="临时查询"))["text"]
                check(turn(prepare(op="refine",mn="CTO助理"))["edit"],body)
                ws.send(json.dumps(dict(type="composed",data=b)))
                check(turn(prepare(op="revise",b="新内容"))["edit"],"新内容")
                end()
            with start() as ws:
                assert len(turn(prepare(mn="CTO助理",b="旧正文"))["edit"]["choices"])==2
                assert "取消" in turn(prepare(op="cancel"))["text"]
                assert "edit" not in turn(prepare(op="choose",n="2"))
                turn(prepare(b="不再续办"))
                turn(tool("map_agents",fresh="yes"),dict(content="改查成员"))
                assert "edit" not in turn(prepare(op="refine",mn="CTO助理"))
                check(turn(prepare(fresh="yes",pn="公司项目",mn="CTO助理",b="新任务"))["edit"],"新任务")
                end()
            print("PASS explicit cancel, stale ordinal, replace, revise, temporary query, 4000 boundary, no ASR")
            for action in [prepare(op="refine",tn="公司项目"),tool("switch_topic",tn="公司项目")]:
                with start() as ws:
                    assert len(turn(prepare(mn="CTO助理",b=body))["edit"]["choices"])==2
                    check(turn(action)["edit"],body)
                    assert "edit" not in turn(prepare(op="choose",n="2"))
                    end()
            with start() as ws:
                assert "项目名" in turn(prepare(tn="不存在",b=body))["text"]
                check(turn(prepare(op="refine",tn="公司项目",mn="CTO助理"))["edit"],body)
                end()
            print("PASS unique project in tn via refine and switch, invalid scope retry, stale ordinal and widening denied")
            with start("ptt") as ws:
                assert turn(prepare(b="单轮"))["type"]=="turn"
                assert json.loads(ws.recv(10))["type"]=="end"
            save(True)
            with start() as ws:
                server.finals.append("给公司项目发消息"+body)
                count=len(requests)
                assert "收件人" in turn(dict(content="谁来收？"),prepare(pn="公司项目",b=body))["text"]
                assert len(requests)==count+2 and not server.finals
                later=turn(prepare(op="refine",mn="CTO助理"))
                check(later["edit"],body)
                assert later["manualOnly"] and not later.get("ticket")
                end()
            with start() as ws:
                for verb,line in [("让","查登录，先别发布"),("问","修好没"),("告诉","删掉旧文件")]:
                    server.finals.append(verb+"公司项目的CTO助理"+line)
                    check(turn(prepare(pn="公司项目",mn="CTO助理",b=line))["edit"],line)
                for text,cut in [("先别发布","发布"),("查10条","0条"),("等审批后再执行","执行")]:
                    raw="让公司项目的CTO助理"+text
                    server.finals.append(raw)
                    draft=turn(prepare(pn="公司项目",mn="CTO助理",b=cut))
                    check(draft["edit"],cut)
                    assert draft["manualOnly"] and not draft.get("ticket"),draft
                filler="嗯，给那个那个那个，哎呀，CTO发消息，就是说你看一下你截图，现在双工流模式容易偏题，嗯，还继续弄吗？还是说是就放弃，还是继续优化？"
                cleaned="你看一下你截图，现在双工模式容易偏题，还继续弄吗？还是放弃，还是继续优化？"
                server.finals.append(filler)
                cto=turn(prepare(pn="公司项目",mn="CTO助理",op="write",b=cleaned))
                check(cto["edit"],cleaned)
                assert cto["manualOnly"] and not cto.get("ticket"),cto
                ws.send(json.dumps(dict(type="composed",data=b)))
                revised=turn(prepare(op="revise",b="你看一下昨晚那张截图，双工先暂停"))
                check(revised["edit"],"你看一下昨晚那张截图，双工先暂停")
                assert revised["manualOnly"] and not revised.get("ticket"),revised
                cleared=turn(prepare(op="clear"))
                assert cleared["edit"]["operation"]=="clear" and cleared["manualOnly"] and not cleared.get("ticket")
                end()
            print("PASS direct address + verbatim, filler cleanup fills straight in manual-only, revise/clear direct")
            address="请给公司项目的CTO助理发消息，"
            full="先复查，不要发布"
            with start() as ws:
                server.finals.append(address+full)
                recovered=turn(dict(content="要发给谁？"),prepare(pn="公司项目",mn="CTO助理",op="write",b="发布"))
                check(recovered["edit"],"发布")
                assert recovered["manualOnly"] and not recovered.get("ticket"),recovered
                ws.send(json.dumps(dict(type="composed",data=b)))
                server.finals.append("明天反馈")
                edit=turn(prepare(op="append",b="明天反馈"))
                assert edit["manualOnly"] and not edit.get("ticket")
                end()
            print("PASS recovered drafts fill manual-only with no voice send ticket")
            with start() as ws:
                server.finals.append("请再说一遍")
                again=turn(dict(content="发给谁？"),prepare(mn="CTO助理",b="清理后正文"))
                assert len(again["edit"]["choices"])==2 and again["manualOnly"] and not again.get("ticket")
                end()
            print("PASS PTT single turn and once-only ASR recovery fills manual-only")
            if "quick" not in sys.argv:
                with start() as ws:
                    assert len(turn(prepare(mn="CTO助理",b=body))["edit"]["choices"])==2
                    t=time.monotonic()
                    time.sleep(17)
                    turn(dict(content="未识别"))
                    frame=json.loads(ws.recv(20))
                    assert frame["type"]=="forgotten" and 29<time.monotonic()-t<35,frame
                    assert "edit" not in turn(prepare(op="choose",n="2"))
                    end()
                print("PASS 30 seconds real timeout despite noise, no stale selection")
                with start() as ws:
                    draft=turn(prepare(pn="公司项目",mn="CTO助理",b=body))
                    ws.send(json.dumps(dict(type="composed",data=b,ticket=draft["ticket"])))
                    time.sleep(16)
                    server.finals.append("确认发送")
                    count=len(requests)
                    assert turn()["outcome"]=="blocked" and len(requests)==count
                with start() as ws:
                    turn(prepare(b=body))
                    save(False)
                    assert json.loads(ws.recv(12))["outcome"]=="blocked"
                save(True)
                print("PASS real 15s threshold and revoked pending call")
            assert db.execute("select count(*) from inbox").fetchone()[0]==0
            if out:
                for _ in range(2):
                    answers.extend([prepare(pn="公司项目",mn="未知",b=body),tool("switch_topic",pn="公司项目"),
                        prepare(op="refine",mn="我是说 CTO 助理")])
                server.finals.extend([body,body,address+full])
                answers.extend([dict(content="要发给谁？"),prepare(pn="公司项目",mn="CTO助理",op="write",b=full)])
                def late(_):
                    time.sleep(1.3)
                    return prepare(pn="公司项目",mn="CTO助理",b="迟到结果")
                answers.append(late)
                subprocess.run(["node",Path(__file__).with_name("check_voice_memory.cjs"),base,str(out),body],check=True,timeout=220)
                assert not answers and db.execute("select count(*) from inbox").fetchone()[0]==0
            if out:
                server.shutdown()
                return
            # Exact group beats an identically named project. Two equally named
            # projects, however, cannot be resolved by choosing the first directory.
            c=group(folder,"公司项目")
            save(False,[a,b,c])
            with start() as ws:
                turn(prepare(b=body))
                turn(prepare(op="refine",tn="公司项目"))
                match=turn(prepare(op="refine",mn="CTO助理"))
                assert [t["topicId"] for t in match["edit"]["choices"]]==[c]
                end()
            (tmp/"nested").mkdir()
            d=group(tmp/"nested"/"公司项目","第二组")
            save(False,[a,b,d])
            with start() as ws:
                turn(prepare(b=body))
                q=turn(prepare(op="refine",tn="公司项目",mn="CTO助理"))
                assert "项目名" in q["text"] and "edit" not in q
                check(turn(prepare(op="refine",tn="质量保障组",mn="CTO助理"))["edit"],body)
                end()
            print("PASS exact group priority, duplicate project denied, explicit group retry")
        server.shutdown()

if __name__=="__main__":
    for k in list(os.environ):
        if k.startswith("FF_"):del os.environ[k]
    with tempfile.TemporaryDirectory() as tmp:
        os.environ["LOCALAPPDATA"]=str(Path(tmp)/"profile")
        run(Path(tmp),Path(sys.argv[1]).resolve(),Path(sys.argv[2]).resolve() if len(sys.argv)>2 and sys.argv[2]!="quick" else None)
