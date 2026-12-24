"""Single-item ASR fixture wired to the synthetic HTTPS server. No credentials or external calls."""
import base64,json
from websockets.server import ServerProtocol
from websockets.frames import Opcode
from websockets.http11 import Request

def asr(handler,key):
    assert handler.headers["Authorization"]=="Bearer "+key
    server=ServerProtocol()
    def flush():
        for chunk in server.data_to_send():
            if chunk:handler.wfile.write(chunk)
    def send(event,**data):
        server.send_text(json.dumps(dict(type=event,**data)).encode())
        flush()
    server.receive_data(handler.raw_requestline+handler.headers.as_bytes().replace(b"\n",b"\r\n"))
    request,=server.events_received()
    assert isinstance(request,Request)
    server.send_response(server.accept(request))
    flush()
    handler.close_connection=True
    qwen=handler.path=="/asr?model=qwen3-asr-flash-realtime"
    assert qwen or handler.path=="/asr?intent=transcription",handler.path
    prefix="conversation.item.input_audio_transcription."
    sent=False
    total=0
    while data:=handler.rfile.read1(65536):
        server.receive_data(data)
        for frame in server.events_received():
            if frame.opcode==Opcode.CLOSE:return
            event=json.loads(frame.data)
            kind=event["type"]
            if kind=="session.update":
                settings=event["session"]
                assert not settings.get("tools")
                if qwen:assert settings["sample_rate"]==16000 and settings["turn_detection"] is None
                else:assert settings["audio"]["input"]["format"]["rate"]==24000 and settings["type"]=="transcription"
                send("session.updated")
            elif kind=="input_audio_buffer.append":
                total+=len(base64.b64decode(event["audio"]))
                if sent:continue
                if qwen:
                    send(prefix+"text",item_id="one",text="让全栈",stash="改")
                    send(prefix+"text",item_id="one",text="让全栈",stash="修")
                else:
                    send(prefix+"delta",item_id="one",delta="让全栈")
                    send(prefix+"delta",item_id="one",delta="修")
                sent=True
            elif kind=="input_audio_buffer.commit":
                assert total>0
                send("input_audio_buffer.committed")
                if not qwen:break
            elif kind=="session.finish":
                assert qwen and total>0
                break
            else:raise AssertionError(kind)
        else:continue
        final=handler.server.finals.popleft() if handler.server.finals else "让全栈修登录，先别发布"
        for _ in range(2):send(prefix+"completed",item_id="one",transcript=final)
        if qwen:send("session.finished")
        return
