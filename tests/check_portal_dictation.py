"""Run with the voice_test_build.py loopback DLL and a local signaling DLL only."""
from base64 import b64encode
from contextlib import closing, ExitStack
from pathlib import Path
from urllib.request import urlopen
from unittest.mock import patch
import json, os, sqlite3, subprocess, sys, tempfile
from check_remote_portal import forwarded_signals
from check_voice_live import mock_provider
from check_group_chat import agent
from check_workbench import host, http, new_id

def run(root, workbench, signaling, output):
    project=root/"project"
    project.mkdir()
    state=root/"state"
    secret=new_id()*2
    asr,requests,_,key=mock_provider(root)
    with asr, ExitStack() as cleanup, patch.dict(os.environ,{"LOCALAPPDATA":str(root/"local")}), \
            forwarded_signals(signaling,root,secret) as (origin,pin), \
            host(workbench,state,project,startup_timeout=60) as base,closing(sqlite3.connect(state/"workbench.sqlite")) as db:
        cleanup.callback(asr.shutdown)
        def api(path, data, method="POST", **headers):
            code,value=http(base,"/api/"+path,data,method,timeout=35,**headers)
            assert 200<=code<300,(path,code,value.get("error") if isinstance(value,dict) else None)
            return value
        api("peers/signaling/settings",dict(origin=origin,fingerprint=pin,signingKey=secret),"PUT")
        page=api("page",{},**{"X-FF-Page":"open"})
        view={"X-FF-View":page}
        api("access/privacy/code",{"code":"4411"},"PUT",**view)
        api("topics",dict(name="另一组",project=str(project)))
        topic=api("topics",dict(name="听写测试",project=str(project)))["id"]
        member,_=agent(db,topic,project,"小林")
        db.execute("UPDATE windows SET online=0 WHERE id=?",(member,))
        db.commit()
        api("topics/"+topic+"/chat",dict(text="需要回复的消息",targets=[]))
        db.execute("UPDATE chat_post SET source=?,sender='小林' WHERE topic=?",(member,topic))
        db.commit()
        stream=cleanup.enter_context(urlopen(base+"/api/events?page="+page,timeout=160))
        assert stream.readline()
        api("voice/settings",dict(enabled=True,dictationEnabled=True,allowRemoteVoice=True,allowedTopicIds=[topic],
            endpoint=f"https://127.0.0.1:{asr.server_port}/v1/chat/completions",
            asrEndpoint=f"wss://127.0.0.1:{asr.server_port}/asr",provider=os.environ.get("TEST_VOICE_PROVIDER","openai"),apiKey=key),"PUT",**view)
        code=api("access/devices/key",{},**view)["code"]
        data=dict(origin=origin,code=code,spki=b64encode(bytes.fromhex(pin)).decode("ascii"),output=str(output))
        subprocess.run(["node",Path(__file__).with_suffix(".cjs")],input=json.dumps(data).encode(),check=True,timeout=150)
        assert not requests and db.execute("SELECT COUNT(*) FROM chat_post").fetchone()==(1,)
        assert db.execute("SELECT COUNT(*) FROM inbox").fetchone()==(0,)
        print("PASS no chat, inbox, or model requests")

if __name__=="__main__":
    output=Path(sys.argv[3]).resolve()
    output.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory() as temp:
        run(Path(temp),str(Path(sys.argv[1]).resolve()),str(Path(sys.argv[2]).resolve()),output)
