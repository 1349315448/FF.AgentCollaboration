"""Use only voice_test_build.py output, synthetic realtime events and an ephemeral loopback certificate."""
import json,os,sys,sqlite3,tempfile,time,threading,queue
from contextlib import closing
from pathlib import Path
from urllib.request import urlopen
from websockets.sync.server import serve
from websockets.exceptions import ConnectionClosed
from websockets.sync.client import connect
from check_voice_live import tls
from check_group_chat import agent
from check_workbench import host,http,new_id

def check(tmp,exe):
    sessions=queue.Queue()
    def provider(peer):
        frames=queue.Queue()
        sessions.put((peer,frames))
        while True:
            try:msg=json.loads(peer.recv())
            except ConnectionClosed:return  # caller disposed the rotated upstream
            if msg["type"]=="session.update":
                peer.send('{"type":"session.updated"}')
                frames.put(msg["session"]["instructions"])
    folder=tmp/"project"
    folder.mkdir()
    with serve(provider,"127.0.0.1",0,ssl=tls(tmp)) as server:
        threading.Thread(target=server.serve_forever,daemon=True).start()
        root=tmp/"temp"
        with host(exe,root,folder,startup_timeout=75) as base,closing(sqlite3.connect(root/"workbench.sqlite")) as db:
            t=http(base,"/api/topics",dict(name="研发",project=str(folder)))[1]["id"]
            agent(db,t,folder,"小林")
            db.commit()
            page=http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]
            settings=dict(provider="openai",enabled=True,duplexMode="realtime",allowedTopicIds=[t],apiKey="dummy-"+new_id(),
                          endpoint="https://127.0.0.1:%d/realtime"%server.socket.getsockname()[1])
            with urlopen(base+"/api/events?page="+page,timeout=75) as stream:
                assert stream.readline()
                res=http(base,"/api/voice/settings",settings,"PUT",**{"X-FF-View":page})
                assert res[0]==200,res
                with connect("ws"+base[4:]+"/api/voice/session?page="+page+"&mode=continuous&view=chat&topic="+t,origin=base,proxy=None) as ws:
                    deltas=[]
                    def receive(kind):
                        deltas.clear()
                        msg=json.loads(ws.recv(18))
                        while msg["type"] in ("stage","delta","silence"):
                            if msg["type"]=="delta":deltas.append(msg["text"])
                            msg=json.loads(ws.recv(16))
                        assert msg["type"]==kind,msg
                        return msg
                    def send(kind,**kw):ws.send(json.dumps(dict(type=kind,**kw)))
                    def emit(kind,**kw):peer.send(json.dumps(dict(type=kind,**kw)))
                    def response(rid,body=None):
                        emit("response.created",response={"id":rid})
                        if body:
                            emit("response.text.delta",response_id=rid,delta=body)
                        else:
                            emit("response.function_call_arguments.done",response_id=rid,call_id=new_id(),
                                 name="voice_prepare_message",arguments=json.dumps(dict(op="write",mn="小林",b="检查回执")))
                        emit("response.done",response={"id":rid})
                    receive("ready")
                    peer,frames=sessions.get(timeout=5)
                    frames.get(timeout=5)
                    send("listen")
                    send("commit",seq=1,scene=dict(focus=True))
                    frames.get(timeout=5)
                    emit("input_audio_buffer.committed",item_id="a1")
                    emit("conversation.item.input_audio_transcription.completed",item_id="a1",transcript="本轮待补")
                    emit("response.created",response={"id":"r4"})
                    emit("response.function_call_arguments.done",response_id="r4",call_id=new_id(),
                         name="voice_prepare_message",arguments=json.dumps(dict(op="write",fresh="yes",b="请统计数据")))
                    emit("response.done",response={"id":"r4"})
                    assert receive("turn")["preview"]=="请统计数据"
                    send("dismissPreview",data="insert")
                    ack=receive("turn")
                    assert ack["reset"] and "已填入" in ack["text"] and not ack.get("preview")
                    send("listen")
                    send("commit",seq=2)
                    facts=frames.get(timeout=5)
                    assert sessions.empty() and "本轮待补" in facts and "待补已填入" in facts
                    emit("response.created",response={"id":"bad"})
                    for chunk in ["消息已","入","列，已发送"]:
                        emit("response.text.delta",response_id="bad",delta=chunk)
                        time.sleep(.15)
                    emit("response.done",response={"id":"bad"})
                    answer=receive("turn")
                    assert deltas and not any("已入列" in s or "已发送" in s for s in deltas)
                    assert "勿重发" in answer["text"] and "没有发送记录" in answer["text"]
                    send("display",data=answer["display"])
                    send("listen")
                    send("commit",seq=3)
                    facts=frames.get(timeout=5)
                    assert "消息已入列" not in facts and "勿重发" in facts and sessions.empty()
                    print("PASS realtime dismiss without restart, streamed claims corrected in display and history")
                    send("forget")
                    assert receive("turn")["reset"]
                    peer,frames=sessions.get(timeout=10)
                    assert "本轮待补" not in frames.get(timeout=5)
                    send("listen")
                    send("commit",seq=4,scene=dict(focus=True))
                    frames.get(timeout=5)
                    response("r1")
                    assert receive("compose")["manualOnly"]
                    send("composed",seq=4,data=t,filled=True)
                    send("undo",seq=5)
                    assert receive("compose")["edit"]["operation"]=="undo"
                    send("composed",seq=5,data=t,filled=False)
                    send("listen")
                    send("commit",seq=6)
                    assert "撤销" in frames.get(timeout=5)
                    response("r3","内容"*160+"隐藏尾段")
                    assert len(receive("turn")["text"])==80
                    send("listen")
                    send("commit",seq=7)
                    assert "隐藏尾段" in frames.get(timeout=5)
                    send("forget")
                    assert receive("turn")["reset"]
                    peer,frames=sessions.get(timeout=10)
                    assert "隐藏尾段" not in frames.get(timeout=5)
                    send("listen")
                    time.sleep(.35)
                    response("old","早到旧话")
                    time.sleep(7.3)
                    send("commit",seq=8)
                    assert "未确认" in receive("turn")["text"]
                    send("listen")
                    send("commit",seq=9)
                    frames.get(timeout=5)
                    frames.get(timeout=5)
                    emit("response.text.delta",response_id="old",delta="迟到旧话")
                    response("fresh","本轮成功")
                    assert receive("turn")["text"]=="本轮成功"
                    send("cancel")
                    receive("end")
                    print("PASS realtime compose, undo, full transcript vs 80 display, forget/rotate, early expiry and late isolation")
        server.shutdown()
if __name__=="__main__":
    with tempfile.TemporaryDirectory() as temp:
        os.environ["LOCALAPPDATA"]=str(Path(temp)/"profile")
        check(Path(temp),Path(sys.argv[1]).resolve())
