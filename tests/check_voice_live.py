"""Only run with the voice_test_build.py host. All audio, identities and credentials are synthetic."""
import base64,json,os,sqlite3,ssl,subprocess,sys,tempfile,threading,time
from contextlib import closing
from pathlib import Path
from datetime import datetime,timedelta,timezone
from urllib.request import urlopen
from cryptography import x509
from cryptography.hazmat.primitives import hashes,serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from http.server import BaseHTTPRequestHandler,ThreadingHTTPServer
from collections import deque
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

def tool(name,**args):
    return dict(tool_calls=[dict(id=new_id(),type="function",function=dict(name="voice_"+name,arguments=json.dumps(args)))])

def mock_provider(tmp):
    requests=[]
    answers=deque()
    key="dummy-"+new_id()
    class Handler(BaseHTTPRequestHandler):
        def log_message(self,*args):pass
        def do_GET(self):
            from voice_asr_mock import asr
            try:asr(self,key)
            except (ConnectionResetError,ssl.SSLEOFError):pass
        def do_POST(self):
            assert self.path=="/v1/chat/completions" and self.headers.get("Authorization")=="Bearer "+key
            if self.headers.get("Transfer-Encoding")=="chunked":
                data=bytearray()
                while (n:=int(self.rfile.readline(),16)):
                    data.extend(self.rfile.read(n))
                    assert self.rfile.readline()==b"\r\n"
                self.rfile.readline()
            else:data=self.rfile.read(int(self.headers["Content-Length"]))
            requests.append(json.loads(data))
            item=answers.popleft()
            dynamic=callable(item)
            if dynamic:item=item(requests[-1])
            if isinstance(item,dict) and "fragments" in item:
                self.send_response(200)
                self.send_header("Content-Type","text/event-stream")
                self.end_headers()
                for part in item["fragments"]:
                    chunk=json.dumps(dict(choices=[dict(delta=dict(content=part))]))
                    self.wfile.write(("data: "+chunk+"\n\n").encode())
                    self.wfile.flush()
                    time.sleep(.15)
                self.wfile.write(b"data: [DONE]\n\n")
                return
            if isinstance(item,tuple):code,body=item
            else:code,body=200,dict(choices=[dict(message=item)])
            self.send_response(code)
            self.send_header("Content-Type","application/json")
            self.end_headers()
            try:self.wfile.write(json.dumps(body).encode())
            except (ConnectionAbortedError,ConnectionResetError,BrokenPipeError):
                # The delayed selection fixture deliberately cancels an in-flight turn.
                if not dynamic:raise

    server=ThreadingHTTPServer(("127.0.0.1",0),Handler)
    server.finals=deque()
    server.socket=tls(tmp).wrap_socket(server.socket,server_side=True)
    threading.Thread(target=server.serve_forever,daemon=True).start()
    return server,requests,answers,key

def run(tmp,exe):
    server,requests,answers,key=mock_provider(tmp)
    pcm=bytes([11,12])*4000
    root=tmp/"data"
    folder=tmp/"业务后台"
    folder.mkdir()
    with server,host(exe,root,folder,startup_timeout=75) as base,closing(sqlite3.connect(root/"workbench.sqlite")) as db:
        def group(project,name,member):
            path=tmp/project
            path.mkdir(exist_ok=True)
            t=http(base,"/api/topics",dict(name=name,project=str(path)))[1]["id"]
            agent(db,t,path,member)
            db.commit()
            return t
        a=group("总部","当前组","小林")
        b=group("业务后台","销售管理","报表分析小王")
        c=group("总部","门店组","小林经理")
        d=group("总部","库存组","小张")
        group("业务秘密","销售","小王")
        e=group("零售处","销售门店","订单专员")
        page=http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]
        headers={"X-FF-View":page}
        def api(route,data=None,method=None,status=200):
            code,result=http(base,"/api/voice/"+route,data,method,**headers)
            assert code==status,(code,result)
            return result
        def save(provider):
            api("settings",dict(provider=provider,enabled=True,apiKey=key,allowedTopicIds=[a,b,c,d],
                endpoint="https://127.0.0.1:%d/v1/chat/completions"%server.server_port),"PUT")
        def start():
            ws=connect("ws"+base[4:]+"/api/voice/session?page="+page+"&mode=continuous&view=chat&topic="+a,origin=base,proxy=None)
            ready=json.loads(ws.recv(10))
            assert ready.get("rate")==16000,ready
            return ws
        def turn(*items,dest=None,accept=True):
            assert not answers
            answers.extend(items)
            ws.send(json.dumps(dict(type="audio",data=base64.b64encode(pcm).decode())))
            ws.send('{"type":"commit"}')
            nav=False
            while True:
                r=json.loads(ws.recv(12))
                k=r["type"]
                if k in ("stage","silence"):continue
                if k=="navigate":
                    assert r["topicId"]==dest and not nav,r
                    nav=True
                    ws.send(json.dumps(dict(type="navigated",topicId=dest,requestId=r["requestId"],view=r.get("view"),ready=accept)))
                    continue
                assert nav==(dest!=None) and k in ("turn","compose","end") and not answers,r
                return r
        with urlopen(base+"/api/events?page="+page,timeout=60) as stream:
            assert stream.readline()
            for provider in ["openai","qwen"]:
                save(provider)
                with start() as ws:
                    assert turn(tool("map_agents",mn="小王"),dict(content="一人"))["text"]=="一人"
                    req=requests[-1]
                    assert "报表分析小王" in req["messages"][-1]["content"] and "业务秘密" not in str(req)
                    raw=req["messages"][1]["content"][0]["input_audio"]
                    assert raw["format"]=="wav" and not req["stream"] and len(req["tools"])==8
                    wav=base64.b64decode(raw["data"].split(",")[-1])
                    assert wav[:4]==b"RIFF" and wav[44:]==pcm and "audio" not in req
                    if provider=="qwen":assert not req["enable_thinking"] and raw["data"].startswith("data:;base64,")
                    else:assert req["modalities"]==["text"] and "," not in raw["data"]
                    for args in [dict(pn="业务"),dict(tn="销售")]:
                        assert not turn(tool("switch_topic",**args),dest=b).get("text")
                    assert "未确认" in turn(tool("open_view",v="kb",tn="销售"),dest=b,accept=False)["text"]
                    assert "重名" in turn(tool("switch_topic",pn="总部"))["text"]
                    assert turn(tool("map_agents",mn="小林"),dict(content="全名优先"))["text"]=="全名优先"
                    assert "小林经理" not in requests[-1]["messages"][-1]["content"]
                    assert turn(tool("prepare_message",m="expired",mn="小王",b="确认"))["type"]=="turn"
                    assert turn(tool("switch_topic",tn="未授权"))["type"]=="turn"
                    assert turn(tool("hangup"))["outcome"]=="cancelled"
                print("PASS",provider,"WAV, tools, cross-group scope, exact and unique names, ambiguity, stale ref, navigation and hangup")
            with start() as ws:
                result=turn(tool("prepare_message",mn="小王",b="收到"))
                assert result["type"]=="compose",result
                target,=result["edit"]["choices"]
                assert target["topicId"]==b and api("target",target)
                api("target",dict(target,topicId=a),status=403)
                ws.send(json.dumps(dict(type="composed",data=b)))
                assert turn(tool("prepare_message",op="append",b="先别发布"))["edit"]["choices"]==[target]
                assert turn(tool("prepare_message",mn="他",b="好"))["type"]=="turn"
                assert turn(tool("hangup"))["type"]=="end"
            origin=db.execute("select id from windows where topic_id=?",(a,)).fetchone()[0]
            db.execute("update windows set role=? where id=?",("别名小树，负责支付对账",origin))
            ref=new_id()
            db.execute("insert into chat_post(id,topic,source,sender,project,body,files) values(?,?,?,?,?,?,?)",
                (ref,a,origin,"小林",str(tmp/"总部"),"测试","[]"))
            db.commit()
            with start() as ws:
                for phrase in ["小树","支付对账"]:
                    edit=turn(tool("prepare_message",op="talk",mn=phrase))["edit"]
                    assert not edit["body"] and edit["choices"][0]["id"]==origin
                assert turn(tool("prepare_message",op="reply",b="无引用"))["type"]=="turn"
                ws.send(json.dumps(dict(type="reply",data=ref)))
                assert turn(tool("prepare_message",op="reply",b="收到"))["edit"]["choices"][0]["id"]==origin
                assert turn(tool("prepare_message",op="replace",mn="小王"))["edit"]["choices"]==[target]
                assert turn(tool("prepare_message",mn="未授权成员",b="停"))["type"]=="turn"
                assert turn(tool("hangup"))["type"]=="end"
            print("PASS literal alias, role, explicit reply, missing reply, replace, unknown member")
            assert not db.execute("select count(*) from inbox").fetchone()[0]
            agent(db,d,tmp/"总部","外勤小王")
            db.commit()
            with start() as ws:
                choices=turn(tool("prepare_message",mn="小王",b="收到"))["edit"]["choices"]
                assert len(choices)==2
                chosen=turn(tool("prepare_message",op="choose",n="2"))["edit"]
                assert chosen["choices"]==choices[1:] and chosen["body"]=="收到"
                assert turn(tool("hangup"))["type"]=="end"
            api("settings",dict(provider="qwen",enabled=True,apiKey=key,allowedTopicIds=[a,b,c,d,e],
                endpoint="https://127.0.0.1:%d/v1/chat/completions"%server.server_port),"PUT")
            def old(name,**args):
                def reply(req):
                    screen,_=json.JSONDecoder().raw_decode(req["messages"][0]["content"].split("首屏：")[-1])
                    return tool(name,p=screen["at"]["p"],t=screen["at"]["t"],**args)
                return reply
            with start() as ws:
                assert "重名" in turn(old("switch_topic",tn="销售"))["text"]
                assert len(turn(old("prepare_message",mn="小王",b="确认"))["edit"]["choices"])==2
                assert "重名" in turn(old("switch_topic",pn="总部",fresh="yes"))["text"]
                assert not turn(old("open_view",v="collab",pn="业务",tn="销售"),dest=b).get("text")
                assert not turn(old("switch_topic",tn="销售管理"),dest=b).get("text")
                assert not turn(tool("switch_topic",pn="零售处",tn="销售"),dest=e).get("text")
                assert "重名" in turn(tool("map_agents",mn="小王"))["text"]
                assert turn(tool("map_agents",tn="库存",mn="小王"),dict(content="已找到"))["text"]=="已找到"
                assert turn(tool("hangup"))["type"]=="end"
            print("PASS explicit scope overrides old parent refs and preserves ambiguity")
            print("PASS abbreviated draft manual only, no auto delivery, duplicate names ask")
            endpoint="https://127.0.0.1:%d/v1/chat/completions"%server.server_port
            settings=dict(enabled=True,apiKey=key,allowedTopicIds=[a,b,c,d],endpoint=endpoint,
                asrEndpoint="wss://127.0.0.1:%d/asr"%server.server_port)
            def dictate():
                return connect("ws"+base[4:]+"/api/voice/session?page="+page+"&mode=dictation&topic="+a,origin=base,proxy=None)
            with dictate() as ws:
                assert "WSS" in json.loads(ws.recv(12))["message"]
            assert api("availability")["dictationEnabled"]
            for assistant,typing in [(False,True),(True,False),(False,False)]:
                api("settings",dict(settings,provider="openai",enabled=assistant,dictationEnabled=typing),"PUT")
                view=api("availability")
                assert (view["enabled"],view["dictationEnabled"])==(assistant,typing)
                for mode,ok in [("dictation",typing),("continuous",assistant)]:
                    with connect("ws"+base[4:]+"/api/voice/session?page="+page+"&mode="+mode+"&topic="+a,origin=base,proxy=None) as ws:
                        first=json.loads(ws.recv(12))
                        assert first["type"]==("ready" if ok else "end"),first
                        if ok:
                            ws.send('{"type":"cancel"}')
                            assert json.loads(ws.recv(12))["type"]=="end"
            print("PASS independent assistant and dictation gates, inherited legacy settings")
            settings.update(dictationEnabled=True)
            for provider,rate in [("openai",24000),("qwen",16000)]:
                api("settings",dict(settings,provider=provider),"PUT")
                api("settings",dict(settings,provider=provider,asrEndpoint="wss://example.org/asr"),"PUT",400)
                count=len(requests)
                with dictate() as ws:
                    assert json.loads(ws.recv(12))["rate"]==rate
                    ws.send(json.dumps(dict(type="audio",data=base64.b64encode(pcm).decode())))
                    assert json.loads(ws.recv(10))["type"]=="partial"
                    assert json.loads(ws.recv(10))["text"]=="让全栈修"
                    ws.send('{"type":"commit"}')
                    assert json.loads(ws.recv(10))==dict(type="transcript",text="让全栈修登录，先别发布")
                    assert json.loads(ws.recv(10))["type"]=="end"
                assert len(requests)==count and not db.execute("select count(*) from inbox").fetchone()[0]
                print("PASS",provider,"WSS, two previews, duplicate final once, dictation cannot execute")
            api("settings",dict(settings,provider="qwen",model="qwen3.8-flash"),"PUT")
            api("target",target,status=403)
            posted=http(base,"/api/topics/"+b+"/chat",dict(text="失效不得投递",targets=[target["id"]],
                voiceTarget=target,requestId=new_id()),**headers)
            assert posted[0]==403,posted
            assert not db.execute("select count(*) from inbox").fetchone()[0]
            with start() as ws:
                server.finals.append("给小林发消息，修登录，先别发布")
                edit=turn(tool("prepare_message",mn="小林",b="修登录，先别发布"))["edit"]
                assert edit["body"]=="修登录，先别发布"
                assert requests[-1]["messages"][1]["content"]=="给小林发消息，修登录，先别发布"
                assert requests[-1]["model"]=="qwen3.8-flash" and len(requests)==count+1
                assert turn(tool("hangup"))["type"]=="end"
            print("PASS text-only intent, no per-frame inference")
            for provider in ("qwen","openai"):
                api("settings",dict(settings,provider=provider,model="qwen3.8-flash" if provider=="qwen" else "gpt-audio-mini"),"PUT")
                with start() as ws:
                    for phrase in ("不确认发送","他说确认发送","确认发送吗？","加一句，确认发送","确认发送后删除","确认发送"):
                        server.finals.append("派单")
                        draft=turn(tool("prepare_message",mn="小林",b="派单"))
                        assert draft["ticket"]
                        ws.send(json.dumps(dict(type="composed",data=a,ticket=draft["ticket"])))
                        server.finals.append(phrase if phrase!="确认发送" else " 确 认发送。 ")
                        old=len(requests)
                        if phrase!="确认发送":
                            assert turn(dict(content="确认发送"))["type"]=="turn"
                            assert len(requests)==old+1
                        else:
                            ws.send(json.dumps(dict(type="audio",data=base64.b64encode(pcm).decode())))
                            ws.send('{"type":"commit"}')
                            frames=[json.loads(ws.recv(12)) for _ in range(2)]
                            assert [f["type"] for f in frames]==["stage","confirmed"],frames
                            assert frames[1]["ticket"]==draft["ticket"] and len(requests)==old
                        assert not server.finals
                    if provider=="qwen":server.finals.append("确认发送")
                    assert turn(dict(content="没有待确认的草稿"))["type"]=="turn"
                    assert len(requests)==old+1
                assert not db.execute("select count(*) from inbox").fetchone()[0]
                print("PASS",provider,"5 non-confirmations, untrusted generated text, standalone final bypasses model, no direct post")
            api("settings",dict(settings,provider="qwen",model="qwen3.8-flash"),"PUT")
            save("qwen")
            for status,code,outcome in [(400,"invalid_api_key","error"),(400,"unknown-"+key,"error"),(429,"credit_balance_exhausted","quota_exhausted")]:
                with start() as ws:
                    assert turn((status,dict(error=dict(code=code,message="private"+key))))["outcome"]==outcome
            log=json.dumps(api("audit"))
            assert key not in log and "private" not in log and "stage=response http=400" in log and "code=credit_balance_exhausted" in log,log[-240:]
            assert http(base,"/api/voice/audit",None,"DELETE")[0]==403
            api("audit",None,"DELETE",204)
            assert not api("audit")
            print("PASS sanitized failures, quota precedence, local audit delete")
        server.shutdown()

if __name__=="__main__":
    for name in list(os.environ):
        if name.startswith("FF_"):del os.environ[name]
    with tempfile.TemporaryDirectory() as tmp:
        os.environ["LOCALAPPDATA"]=str(Path(tmp)/"profile")
        run(Path(tmp),Path(sys.argv[1]).resolve())
