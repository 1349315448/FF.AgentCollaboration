"""Only run with the voice_test_build.py host. All audio, identities and credentials are synthetic."""
import base64,json,os,sqlite3,ssl,subprocess,sys,tempfile,threading,time
from contextlib import closing
from pathlib import Path
from datetime import datetime,timedelta,timezone
from urllib.request import urlopen
from cryptography import x509
from cryptography.hazmat.primitives import hashes,serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from websockets.sync.server import serve
from websockets.sync.client import connect
from websockets.exceptions import ConnectionClosed
from check_group_chat import agent
from check_workbench import host,http,new_id

def tls(root):
    key=rsa.generate_private_key(public_exponent=65537,key_size=2048)
    name=x509.Name([x509.NameAttribute(x509.NameOID.COMMON_NAME,"localhost")])
    now=datetime.now(timezone.utc)
    cert=(x509.CertificateBuilder().subject_name(name).issuer_name(name).public_key(key.public_key())
          .serial_number(777).not_valid_before(now-timedelta(minutes=2)).not_valid_after(now+timedelta(hours=1)).sign(key,hashes.SHA256()))
    pem=serialization.Encoding.PEM
    (root/"cert.pem").write_bytes(cert.public_bytes(pem))
    (root/"key.pem").write_bytes(key.private_bytes(pem,serialization.PrivateFormat.PKCS8,serialization.NoEncryption()))
    os.environ["MOCK_CERT"]=cert.fingerprint(hashes.SHA256()).hex().upper()
    ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(root/"cert.pem",root/"key.pem")
    return ctx

def run(tmp,exe):
    secret="dummy-"+new_id()
    second_key="dummy-"+new_id()
    sample=base64.b64encode(bytes([11,12])*4000).decode()
    trace=[]
    errors=[]
    body="合成测试正文"
    scenario="idle"
    def provider(ws):
        def send(kind,**fields):ws.send(json.dumps(dict(type=kind,**fields)))
        def tool(name,args):
            send("response.function_call_arguments.done",name=name,call_id=new_id(),arguments=json.dumps(args))
        try:
            trace.append("connected")
            expected_key=second_key if scenario=="alternate" else secret
            assert ws.request.headers["Authorization"]=="Bearer "+expected_key
            assert "model=" in ws.request.path
            session=json.loads(ws.recv(timeout=8))["session"]
            assert {t["name"] for t in session["tools"]}=={"voice_status","voice_summary","voice_members","voice_prepare_message"}
            guide=session["instructions"]
            assert all(x in guide for x in ("同音错别字","先简短反问","严禁声称","WebRTC","灵动岛","研发组","小林","词表"))
            words=guide.split("指令：")[-1]
            assert len(words)<=600 and len(words.split("、"))<=40
            assert all(x not in guide for x in ("隔离组","外部测试员","<",">","\n","\r",secret))
            qwen="input_audio_format" in session
            print("PASS scoped instructions", "DashScope" if qwen else "OpenAI",len(words))
            output=session.get("audio",{}).get("output",{})
            if qwen:
                assert ws.request.headers["X-DashScope-WorkSpace"]=="example"
                if scenario=="voice-qwen":
                    assert session["voice"]=="Theo Calm" and "voice" not in output
                elif scenario=="voice-38":
                    assert output["voice"]=="Zane" and "voice" not in session
                else:
                    assert "voice" not in session and "voice" not in output
            else:
                assert "voice" not in session
                if scenario=="voice-openai":assert output["voice"]=="cedar"
                elif scenario=="voice-default":assert "voice" not in output
            vad=session["turn_detection"] if qwen else session["audio"]["input"]["turn_detection"]
            trace.append(("qwen" if qwen else "openai","vad" if vad else "ptt"))
            if scenario=="ui-feedback":time.sleep(.9)
            send("session.updated")
            if scenario in ("quota","billing"):send("error",error={"code":"insufficient_quota" if scenario=="quota" else "billing_not_active","message":secret})
            credit={"code":"credit_balance_exhausted"}
            if scenario=="credit":send("error",error=credit)
            if scenario=="credit_type":send("error",error=dict(credit,type="insufficient_quota"))
            if scenario=="credit_429":send("error",status=429,error=credit)
            if scenario=="credit_done":send("response.done",response=dict(status="failed",status_details=dict(error=credit)))
            if scenario=="named_limit":send("error",error={"code":"rate_limit_exceeded"})
            if scenario=="limit":send("error",error={"code":429,"message":secret})
            index=0
            for raw in ws:
                event=json.loads(raw)
                kind=event["type"]
                trace.append(kind)
                if kind=="input_audio_buffer.append":
                    assert base64.b64decode(event["audio"])
                    if scenario=="old-quota":
                        send("error",error={"code":"insufficient_quota"})
                        continue
                    if scenario=="ui-feedback":
                        if index==0 and any(base64.b64decode(event["audio"])):
                            index+=1
                            send("input_audio_buffer.speech_started")
                            time.sleep(1)
                            send("input_audio_buffer.speech_stopped")
                            time.sleep(1)
                            send("response.output_audio.delta",delta=base64.b64encode(bytes([11,12])*24000).decode())
                            send("response.done",response={"status":"completed"})
                        continue
                    if scenario=="ui-empty":
                        if index==0:
                            index+=1
                            send("input_audio_buffer.speech_stopped")
                            send("response.done",response={"status":"completed"})
                        continue
                    if scenario.startswith("ui-") and index==0:
                        index+=1
                        if scenario=="ui-echo":
                            send("response.audio.delta",delta=base64.b64encode(bytes([11,12])*36000).decode())
                        else:
                            message={"ui-long":"请核对研发排期，列出待讨论的事项。"*16,
                                     "ui-risk":"请删除项目并发布新版本"}.get(scenario,"确认研发安排")
                            tool("voice_prepare_message",dict(topicId=topic,recipientId=member,body=message))
                    if scenario=="echo" and index==0:
                        index+=1
                        send("response.audio.delta",delta=sample)
                if kind=="response.create":
                    if scenario=="query":
                        if index<3:
                            tool(["voice_status","voice_summary","voice_members"][index],{})
                            index+=1
                        else:send("response.output_audio.delta",delta=sample)
                        send("response.done")
                    elif scenario=="card":tool("voice_prepare_message",dict(topicId=topic,recipientId=member,body=body))
                if kind=="conversation.item.create":
                    assert body not in event["item"]["output"] and "pendingInbox" not in raw
        except ConnectionClosed:pass
        except Exception as e:
            errors.append(type(e).__name__)
            raise
        finally:trace.append("closed")

    folder=tmp/"Project"
    folder.mkdir()
    root=tmp/"data"
    def handshake(conn,req):
        if scenario=="http429":
            trace.append("HTTP429")
            return conn.respond(429,"busy")
    with serve(provider,"127.0.0.1",0,ssl=tls(tmp),compression=None,process_request=handshake) as server:
        threading.Thread(target=server.serve_forever,daemon=True).start()
        endpoint="wss://127.0.0.1:"+str(server.socket.getsockname()[1])+"/realtime"
        with host(exe,root,folder,startup_timeout=60) as base,closing(sqlite3.connect(root/"workbench.sqlite")) as db:
            topic=http(base,"/api/topics",dict(name="研发组",project=str(folder)))[1]["id"]
            member,_=agent(db,topic,folder,"小林")
            agent(db,topic,folder,"词表\n<样例>")
            db.commit()
            outside=http(base,"/api/topics",dict(name="隔离组",project=str(folder)))[1]["id"]
            agent(db,outside,folder,"外部测试员")
            db.commit()
            page=http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]
            headers={"X-FF-View":page}
            def config(provider="openai",**extra):
                data=dict(enabled=True,allowedTopicIds=[topic],apiKey=secret,endpoint=endpoint,workspaceId="example",
                          silenceHangupSeconds=15,maxCallSeconds=30,provider=provider)
                code,res=http(base,"/api/voice/settings",data|extra,"PUT",**headers)
                assert code==200,(code,res)
            def start(mode="ptt"):
                return connect("ws"+base[4:]+"/api/voice/session?page="+page+"&mode="+mode,origin=base,proxy=None)
            def read(ws):
                raw=ws.recv(timeout=35)
                assert secret not in raw
                return json.loads(raw)
            def ready(ws,rate=24000):
                data=read(ws)
                assert data==dict(type="ready",rate=rate),data
            def submit(ws):
                ws.send(json.dumps(dict(type="audio",data=sample)))
                ws.send('{"type":"commit"}')
            def check_closed():
                for _ in range(60):
                    if trace[-1]=="closed":break
                    time.sleep(.05)
                assert trace[-1]=="closed",trace[-3:]
                time.sleep(.15)
            with urlopen(base+"/api/events?page="+page,timeout=120) as stream:
                assert stream.readline()
                config()
                if "--voices" in sys.argv:
                    for scenario,provider_name,extra in [
                        ("voice-default","qwen",{}),
                        ("voice-qwen","qwen",dict(voice="Theo Calm")),
                        ("voice-default","qwen",dict(voice="")),
                        ("voice-38","qwen",dict(model="qwen3.8-omni-flash-realtime",voice="Zane")),
                        ("voice-openai","openai",dict(voice="cedar")),
                        ("voice-default","openai",dict(voice=""))]:
                        config(provider_name,**extra)
                        with start("continuous") as ws:
                            ready(ws,16000 if provider_name=="qwen" else 24000)
                            if scenario=="voice-openai":
                                config("openai",voice="")
                            ws.send('{"type":"cancel"}')
                            assert read(ws)["outcome"]=="cancelled"
                        check_closed()
                        assert not errors
                        print("PASS wire",provider_name,extra.get("voice") or "default")
                    assert trace.count("connected")==6
                    return
                if "--profiles" in sys.argv:
                    def switch(body):
                        status,res=http(base,"/api/voice/settings",body,"PUT",**headers)
                        assert status==200 and secret not in str(res) and second_key not in str(res)
                        return res
                    old=http(base,"/api/voice/settings",**headers)[1]
                    scenario="old-quota"
                    with start("continuous") as ws:
                        ready(ws)
                        new=switch(dict(old,profileId="new",profileName="备用服务",provider="qwen",
                            model="mock-alternate",apiKey=second_key))
                        ws.send(json.dumps(dict(type="audio",data=sample)))
                        event=read(ws)
                        assert event["outcome"]=="quota_exhausted" and "未停用" in event["message"]
                    check_closed()
                    assert http(base,"/api/voice/settings",**headers)[1]["enabled"]
                    scenario="alternate"
                    with start("continuous") as ws:
                        ready(ws,16000)
                        switch(dict(old,version=new["version"]))
                        ws.send('{"type":"cancel"}')
                        assert read(ws)["outcome"]=="cancelled"
                    check_closed()
                    scenario="echo"
                    with start("continuous") as ws:
                        ready(ws)
                        ws.send(json.dumps(dict(type="audio",data=sample)))
                        assert read(ws)["type"]=="audio"
                    check_closed()
                    assert not errors
                    print("PASS distinct provider credentials / active stream stays / late quota isolated / original restored")
                    return
                if "--ui" in sys.argv:
                    out=Path(sys.argv[sys.argv.index("--ui")+1]).resolve()
                    out.mkdir(exist_ok=True)
                    scenario="card"
                    proc=subprocess.Popen(["node",Path(__file__).with_suffix(".cjs"),base,out],stdout=subprocess.PIPE,text=True,stdin=subprocess.PIPE)
                    try:
                        for line in proc.stdout:
                            if line.startswith("mode "):
                                # The browser can stop its track before the host closes the previous provider.
                                if trace and trace[-1]!="closed":check_closed()
                                scenario=line.split()[1]
                                proc.stdin.write("ok\n");proc.stdin.flush()
                            else:print(line.strip())
                        assert proc.wait(timeout=10)==0 and not errors
                        assert db.execute("select count(*) from inbox where target=?",(member,)).fetchone()[0]==8
                        print("PASS 4 manual + 4 automatic -> exactly 8 inbox rows")
                    finally:
                        if proc.poll()==None:proc.kill()
                    return
                if "--http429" in sys.argv:
                    scenario="http429"
                    for _ in range(2):
                        with start() as ws:
                            assert read(ws)["outcome"]=="rate_limited"
                    assert trace==["HTTP429"]
                    print("PASS HTTP 429 handshake and local cooldown")
                    return
                scenario="query"
                with start() as ws:
                    ready(ws)
                    with start() as other:assert "已有" in read(other)["message"]
                    submit(ws)
                    pcm=read(ws)["data"]+read(ws)["data"]
                    assert pcm==sample
                    assert read(ws)["outcome"]=="executed"
                check_closed()
                assert trace.count("connected")==1 and trace.count("conversation.item.create")==3
                print("PASS OpenAI handshake / PTT / 3 query tools / playback / exclusive stream")
                scenario="card"
                config("qwen")
                with start() as ws:
                    ready(ws,16000);submit(ws)
                    card=read(ws)["card"]
                check_closed()
                assert not db.execute("select count(*) from inbox").fetchone()[0]
                for status in [200,409]:assert http(base,"/api/voice/confirm",card,**headers)[0]==status
                with start("continuous") as ws:
                    ready(ws,16000)
                    ws.send('{"type":"cancel"}')
                    read(ws)
                check_closed()
                assert ("qwen","vad") in trace and "input_audio_buffer.clear" in trace
                print("PASS Qwen / draft / once / server VAD / clear")
                scenario="idle"
                with start("continuous") as ws:
                    ready(ws,16000);config(enabled=False)
                    check_closed()
                print("PASS revoked -> upstream closed")
                config()
                if "--portal" in sys.argv:
                    from check_remote_portal import Device,signals
                    key=new_id()*2
                    config(allowRemoteVoice=True)
                    with signals(Path(sys.argv[sys.argv.index("--portal")+1]).resolve(),tmp,key) as (origin,pin):
                        assert http(base,"/api/peers/signaling/settings",dict(origin=origin,fingerprint=pin,signingKey=key),"PUT")[0]==200
                        assert http(base,"/api/access/privacy/code",dict(code="4411"),"PUT",**headers)[0]==204
                        code=http(base,"/api/access/devices/key",{},**headers)[1]["code"]
                        with closing(Device(origin,code,"Phone")) as enroll:cred=enroll.credential
                        http(base,"/api/access/privacy/unlock",dict(code="4411"),**headers)
                        with closing(start("continuous")) as local:
                            ready(local)
                            with closing(Device(origin,cred,"Phone")) as phone:
                                check_closed()
                                assert http(base,"/api/state")[0]==423
                                remote=json.loads(phone.request("/api/page","POST",headers={"X-FF-Page":"open"})[1])
                                assert phone.request("/api/events?page="+remote,stream=True)[0]==200
                                phone.send(dict(type="socket",id=900,path="/api/voice/session?page="+remote+"&mode=continuous"))
                                while True:
                                    frame=phone.receive()
                                    if frame.get("id")!=900 or frame["type"]=="open":continue
                                    assert frame["type"]=="socket-data" and json.loads(base64.b64decode(frame["data"]))["type"]=="ready"
                                    break
                                phone.send(dict(type="cancel",id=900))
                                check_closed()
                        assert http(base,"/api/access/privacy/unlock",dict(code="4411"),**headers)[0]==204
                    print("PASS lock stops local / encrypted Portal socket / remote cancellation")
                if "--timers" in sys.argv:
                    with start("continuous") as ws:
                        ready(ws)
                        for n in range(10,0,-1):assert read(ws)["seconds"]==n
                        assert "静音" in read(ws)["message"]
                    check_closed()
                    config(silenceHangupSeconds=60)
                    with start("continuous") as ws:
                        ready(ws)
                        assert "时长" in read(ws)["message"]
                    check_closed()
                    print("PASS 15s silence / 10s countdown / 30s hard stop")
                # Exercise each rate code in a fresh host because the first starts a cooldown.
                limit="named_limit" if "--named-limit" in sys.argv else "limit"
                for scenario in ("quota","billing","credit_type","credit","credit_429","credit_done",limit):
                    expected="rate_limited" if scenario==limit else "quota_exhausted"
                    config()
                    before=trace.count("connected")
                    with start() as ws:
                        ready(ws)
                        assert read(ws)["outcome"]==expected
                    check_closed()
                    if expected=="quota_exhausted":assert not http(base,"/api/voice/settings",**headers)[1]["enabled"]
                    if scenario==limit:
                        assert http(base,"/api/voice/settings",**headers)[1]["enabled"]
                        with start() as ws:assert read(ws)["outcome"]==expected
                    assert trace.count("connected")==before+1
                    print("PASS",scenario,expected)
                rows=str(db.execute("select * from voice_audit").fetchall())
                assert "小林" not in rows and "研发组" not in rows and "词表" not in rows
                assert "quota_exhausted" in rows and "rate_limited" in rows and all(x not in rows for x in (secret,body,sample))
                assert not errors
                print("PASS quota disables / rate cooldown / zero retries / audit redacted")

if __name__=="__main__":
    for name in list(os.environ):
        if name.startswith("FF_"):del os.environ[name]
    with tempfile.TemporaryDirectory() as tmp:
        os.environ["LOCALAPPDATA"]=str(Path(tmp)/"profile")
        run(Path(tmp),Path(sys.argv[1]).resolve())
