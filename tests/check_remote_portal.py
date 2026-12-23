"""Verify the encrypted pairing and workbench UI through an isolated HTTPS signal host."""
from base64 import b64decode, b64encode
from contextlib import closing, contextmanager, nullcontext
from datetime import datetime, timedelta, timezone
from hashlib import sha256
from ipaddress import ip_address
from pathlib import Path
from socketserver import BaseRequestHandler, ThreadingTCPServer
from urllib.parse import urlsplit
from unittest.mock import patch
from xml.sax.saxutils import quoteattr
import json
from hmac import digest
import os
import socket
import ssl
import sqlite3
import subprocess
import sys
import tempfile
import threading

from check_webrtc_federation import signals
from check_workbench import host, http, new_id


@contextmanager
def forwarded_signals(dll, root, key, hostname="127.0.0.1", stun_port=None, server_names=None):
    # For restricted Windows environments that cannot import a Schannel key container.
    from cryptography import x509
    from cryptography.hazmat.primitives import hashes, serialization
    from cryptography.hazmat.primitives.asymmetric import rsa
    from cryptography.x509.oid import NameOID
    private = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME,hostname)])
    san = x509.IPAddress(ip_address(hostname)) if hostname=="127.0.0.1" else x509.DNSName(hostname)
    now = datetime.now(timezone.utc)
    cert = x509.CertificateBuilder().subject_name(name).issuer_name(name).public_key(private.public_key()).serial_number(
        x509.random_serial_number()).not_valid_before(now-timedelta(minutes=1)).not_valid_after(now+timedelta(days=1)).add_extension(
        x509.SubjectAlternativeName([san]),critical=False).sign(private,hashes.SHA256())
    pem, secret = root / "portal-cert.pem", root / "portal-key.pem"
    pem.write_bytes(cert.public_bytes(serialization.Encoding.PEM))
    secret.write_bytes(private.private_bytes(serialization.Encoding.PEM,serialization.PrivateFormat.PKCS8,serialization.NoEncryption()))
    pin = sha256(private.public_key().public_bytes(serialization.Encoding.DER,serialization.PublicFormat.SubjectPublicKeyInfo)).hexdigest()
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls.load_cert_chain(pem,secret)
    if server_names is not None:
        def record_name(_, server_name, __):
            server_names.append(server_name)
        tls.set_servername_callback(record_name)

    class Proxy(BaseRequestHandler):
        def handle(self):
            try:
                with tls.wrap_socket(self.request,server_side=True) as client, socket.create_connection(backend) as direct:
                    forward = threading.Thread(target=copy,args=(client,direct),daemon=True)
                    forward.start()
                    copy(direct,client)
                    forward.join(timeout=2)
            except OSError:
                pass

    def copy(source,target):
        try:
            while data := source.recv(65536):
                target.sendall(data)
        except OSError:
            pass
        finally:
            try:
                target.shutdown(socket.SHUT_WR)
            except OSError:
                pass

    with ThreadingTCPServer(("127.0.0.1",0),Proxy) as proxy:
        proxy.daemon_threads=True
        public=f"https://{hostname}:{proxy.server_address[1]}"
        env=dict(os.environ,InternalService__Key=key,Signaling__CertificatePath="",Signaling__PublicOrigin=public,
                 Signaling__PairingsPath=str(root / "signaling-pairings.json"))
        env.pop("FF_UPDATE_ROOT",None)
        env.pop("FF_UPDATE_BOOT",None)
        if stun_port is not None:
            env["Signaling__StunPort"]=str(stun_port)
        with subprocess.Popen(["dotnet",dll,"--urls","http://127.0.0.1:0","--Logging:EventLog:LogLevel:Default","None"],cwd=root,env=env,
                              stdout=subprocess.PIPE,text=True,encoding="utf-8") as process:
            try:
                for line in process.stdout:
                    if line.startswith("FF_SIGNALING "):
                        parsed=urlsplit(line.split()[1])
                        backend=(parsed.hostname,parsed.port)
                        break
                else:
                    raise AssertionError("signal process failed")
                threading.Thread(target=proxy.serve_forever,daemon=True).start()
                try:
                    yield public,pin
                finally:
                    proxy.shutdown()
            finally:
                process.kill()
                process.wait(timeout=10)


class Device:
    def __init__(self, origin, credential, name, attempts=9, *, stall=False):
        from cryptography.hazmat.primitives.ciphers.aead import AESGCM
        from cryptography.hazmat.primitives.hashes import SHA256
        from cryptography.hazmat.primitives.kdf.hkdf import HKDF
        from websocket import WebSocketBadStatusException, create_connection
        import time

        if "." in credential:
            room, secret = credential.split(".")
            secret=bytes.fromhex(secret)
        else:
            plain=credential.replace("-","").encode()
            room=sha256(b"ff-portal-room-v1/"+plain).hexdigest()[:32]
            secret=sha256(b"ff-portal-bind-v1/"+plain).digest()
        mac=digest(secret,b"ff-portal-guest-v1","sha256").hex().upper()
        for attempt in range(attempts):
            try:
                self.socket=create_connection(origin.replace("https:","wss:")+f"/api/portal/{room}/guest",timeout=7,
                    sslopt={"cert_reqs":ssl.CERT_NONE},subprotocols=["ff-portal-v1",mac],origin=origin)
                break
            except WebSocketBadStatusException:
                if attempt == attempts - 1:
                    raise
                time.sleep(.4)
        peer=os.urandom(32)
        self.socket.send_binary(peer)
        salt=peer+self.socket.recv()
        def key(side):
            return AESGCM(HKDF(SHA256(),32,salt,f"ff-portal-v1/{room}/{side}".encode()).derive(secret))
        self.encrypt,self.decrypt=key("guest"),key("host")
        self.sent=self.read=self.request_id=0
        self.send({"type":"connect","name":name,"kind":"phone"})
        hello=self.receive()
        assert hello["type"]=="connected",hello
        self.credential=hello.get("credential")
        self.ice_servers=[] if self.credential else hello["iceServers"]
        if stall:
            assert hello.get("rtc") and not self.credential
            self.socket.settimeout(24)
            started=time.monotonic()
            if "--stall-offer" not in sys.argv:
                self.send({"type":"transport","offer":"invalid-test-offer"})
                assert self.receive()["type"]=="transport-answer"
            # Withhold the selection until the host's real negotiation deadline.
            selected=self.receive()
            assert selected["type"]=="transport-ready" and selected["rtc"] is False
            diag=selected["diagnostic"]
            assert diag["reason"]==("offer_timeout" if "--stall-offer" in sys.argv else "channel_timeout")
            assert diag["transport"]=="encrypted-relay"
            print("timeout reason",diag["reason"])
            assert 19 <= time.monotonic()-started < 24
            self.send({"type":"transport","switch":True})
        elif not self.credential and hello.get("rtc"):
            self.send({"type":"transport","reason":"relay_only"})
            selected=self.receive()
            assert selected["type"]=="transport-ready" and selected["rtc"] is False
            assert selected["diagnostic"]["reason"]=="relay_only"

    def close(self):
        self.socket.close(timeout=.2)

    def send(self, data):
        self.sent+=1
        self.socket.send_binary(self.encrypt.encrypt(self.sent.to_bytes(12,"big"),json.dumps(data).encode(),None))

    def receive(self):
        self.read+=1
        return json.loads(self.decrypt.decrypt(self.read.to_bytes(12,"big"),self.socket.recv(),None))

    def request(self, path, method="GET", body=None, headers=None, stream=False):
        self.request_id+=1
        request_id=self.request_id
        self.send({"type":"request","id":request_id,"path":path,"method":method,"headers":headers,"body":body is not None})
        if body is not None:
            self.send({"type":"data","id":request_id,"data":b64encode(json.dumps(body).encode()).decode()})
            self.send({"type":"end","id":request_id})
        output=bytearray()
        status=None
        while True:
            message=self.receive()
            if message.get("id")!=request_id:
                continue
            if message["type"]=="response":
                status=message["status"]
            elif message["type"]=="data":
                output.extend(b64decode(message["data"]))
                if stream and b"data:" in output:
                    return status,output.decode()
            elif message["type"]=="end":
                assert status is not None,message
                return status,bytes(output)
            else:
                raise AssertionError(message)


def protocol(config, view):
    from urllib.error import HTTPError
    from urllib.request import urlopen
    from websocket import WebSocketBadStatusException, WebSocketConnectionClosedException, create_connection
    origin,base=config["origin"],config["base"]
    insecure=ssl._create_unverified_context()
    with urlopen(origin+"/portal",context=insecure,timeout=3) as response:
        assert b'input id="code"' in response.read()
    try:
        urlopen(origin+"/portal/app",context=insecure,timeout=3)
        raise AssertionError("anonymous app access")
    except HTTPError as error:
        assert error.code==401,error
    with closing(Device(origin,config["first"]["code"],"Phone")) as enrollment:
        phone_key=enrollment.credential
    second=json.loads(Path(config["second"]).read_text(encoding="utf-8"))
    with closing(Device(origin,second["code"],"Computer")) as enrollment:
        computer_key=enrollment.credential
    terminal = config.get("terminal")
    local_socket = closing(create_connection(terminal,timeout=5)) if terminal else nullcontext()
    with local_socket as existing, closing(Device(origin,phone_key,"Phone")) as phone, closing(Device(origin,computer_key,"Computer")) as computer:
        assert b"platform-mark.svg" in phone.request("/")[1]
        def open_page(device):
            status,payload=device.request("/api/page","POST",headers={"X-FF-Page":"open"})
            assert status==200,(status,payload)
            page=json.loads(payload)
            status,stream=device.request("/api/events?page="+page,stream=True)
            assert status==200 and "data: state" in stream,(status,stream)
            return {"X-FF-View":page,"Content-Type":"application/json"}
        phone_view=open_page(phone)
        computer_view=open_page(computer)
        assert http(base,"/api/state")[0]==423
        assert http(base,"/ws/terminal")[0]==423
        if existing:
            try:
                while existing.recv() != "":
                    pass
            except (WebSocketConnectionClosedException,ConnectionResetError):
                pass
            try:
                with closing(create_connection(terminal,timeout=5)):
                    raise AssertionError("local terminal reconnected while locked")
            except WebSocketBadStatusException as error:
                assert error.status_code==423,error
        assert phone.request("/api/state")[0]==200 and computer.request("/api/state")[0]==200
        assert phone.request("/api/agent/commands/list_windows","POST",{},phone_view)[0]==403
        assert phone.request("/api/access/privacy/remote-unlock","POST",headers=phone_view)[0]==204
        assert http(base,"/api/state")[0]==200
        if terminal:
            with closing(create_connection(terminal,timeout=5)) as reopened:
                assert "replayThrough" in json.loads(reopened.recv())
            print("PASS privacy lock aborts an open local terminal socket, blocks new sockets and allows reconnect after unlock")

        assert computer.request("/api/access/privacy/code","PUT",{"code":"1188"},computer_view)[0]==403
        assert computer.request("/api/access/devices/key","POST")[0]==403
        status,payload=computer.request("/api/access/devices/key","POST",headers=computer_view)
        assert status==200,(status,payload)
        invitation=json.loads(payload)
        assert invitation["portal"]==origin+"/portal" and invitation["format"]=="ffkey-v1"
        with closing(Device(origin,invitation["code"],"Second phone")) as enrollment:
            assert enrollment.credential
        devices=json.loads(computer.request("/api/access/devices")[1])["devices"]
        enrolled=next(device["id"] for device in devices if device["name"]=="Second phone")
        assert computer.request(f"/api/access/devices/{enrolled}?revoke=true","DELETE",headers=computer_view)[0]==204
        print("PASS active remote computer issues a usable device key while PIN changes remain local")
        def route(card):
            return f"/api/topics/{config['topic']}/confirmations/{card}/decide"
        decision=route(config["card"])
        assert computer.request(decision,"POST",{"decision":"confirm"},{"Content-Type":"application/json"})[0]==403
        assert computer.request(decision,"POST",{"decision":"confirm"},{**computer_view,"X-FF-Window-Grant":"synthetic grant"})[0]==403
        assert computer.request(decision,"POST",{"decision":"confirm"},phone_view)[0]==409
        status,response=computer.request(decision,"POST",{"decision":"confirm"},computer_view)
        assert status==200 and json.loads(response)["status"]=="completed",(status,response)
        status,response=computer.request(route(config["command"]),"POST",{"decision":"confirm"},computer_view)
        assert status==200 and "remote-fixture" in json.loads(response)["result"]["output"],(status,response)
        status,response=computer.request(route(config["signing"]),"POST",{"decision":"confirm"},computer_view)
        assert status==200 and json.loads(response)["status"]=="failed" and "SHA-256" in json.loads(response)["result"]["summary"],(status,response)
        open_page(computer)
        assert computer.request(decision,"POST",{"decision":"confirm"},computer_view)[0]==409
        assert http(base,"/api/access/privacy/unlock",{"code":"wrong"},**view)[0]==403
        assert http(base,"/api/access/privacy/unlock",{"code":"4411"},**view)[0]==204
        open_page(computer)
        subprocess.run(config["unlock"],check=True,capture_output=True,timeout=12)
        assert http(base,"/api/state")[0]==200
        devices=json.loads(phone.request("/api/access/devices")[1])["devices"]
        assert len(devices)==2 and all(device["online"] for device in devices),devices
        remove=next(device["id"] for device in devices if device["name"]=="Computer")
        assert phone.request(f"/api/access/devices/{remove}?revoke=true","DELETE",headers=phone_view)[0]==204
        assert len(json.loads(phone.request("/api/access/devices")[1])["devices"])==1
        try:
            Device(origin,config["first"]["code"],"Used")
            raise AssertionError("consumed key reused")
        except WebSocketBadStatusException as error:
            assert error.status_code==403,error
    print("PASS HTTPS portal, E2EE relay, two bound devices, active-view authorization, Agent isolation, 3 unlock paths, revocation and single-use binding")


def verify_duplicate_guest(signaling, root):
    from websocket import WebSocketBadStatusException, create_connection

    issuer, guest, room=new_id()*2,new_id()*2,new_id()
    with forwarded_signals(signaling,root,issuer) as (origin,_):
        address=origin.replace("https:", "wss:")+f"/api/portal/{room}"
        sslopt={"cert_reqs":ssl.CERT_NONE}
        headers={"X-Lx-Service-Key":issuer,"X-FF-Guest-Hash":sha256(guest.encode()).hexdigest()}
        with closing(create_connection(address+"/host",timeout=5,sslopt=sslopt,header=headers,suppress_origin=True)) as host_socket:
            options={"timeout":5,"sslopt":sslopt,"origin":origin,"subprotocols":["ff-portal-v1",guest]}
            with closing(create_connection(address+"/guest",**options)) as established:
                established.send_binary(b"before")
                assert host_socket.recv()==b"before"
                try:
                    with closing(create_connection(address+"/guest",**options)):
                        raise AssertionError("second guest connected with the same credential")
                except WebSocketBadStatusException as error:
                    assert error.status_code==409,error
                established.send_binary(b"after")
                assert host_socket.recv()==b"after"
                host_socket.send_binary(b"reply")
                assert established.recv()==b"reply"
    print("PASS duplicate Portal guest rejected while both directions of the established relay remain connected")


def verify(workbench, signaling, root, forwarded, check_protocol):
    project = root / "project"
    project.mkdir()
    state = root / "state"
    key = new_id() * 2
    signal_host=forwarded_signals if forwarded else signals
    env={"LOCALAPPDATA":str(root / "local")}
    native_fixture=(check_protocol or "--terminal" in sys.argv) and os.name=="nt"
    if native_fixture:
        fixture_root=root / "terminal-fixture"
        fixture_root.mkdir()
        fixture_project=fixture_root / "TerminalFixture.csproj"
        includes="".join(f"<Compile Include={quoteattr(str(Path(__file__).with_name(name).resolve()))} />"
                         for name in ("TopicTerminalFixture.cs","WorkbenchEngineFixture.cs"))
        fixture_project.write_text(f'''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
            <OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><StartupObject>TopicTerminalFixture</StartupObject>
            <UseAppHost>false</UseAppHost>
            <EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup>{includes}</ItemGroup></Project>''',encoding="utf-8")
        nuget_config=fixture_root / "NuGet.Config"
        nuget_config.write_text("<configuration><packageSources><clear/></packageSources></configuration>",encoding="utf-8")
        fixture_bin=fixture_root / "build"
        fixture_env=dict(os.environ,NUGET_SCRATCH=str(fixture_root / "scratch"),NUGET_PACKAGES=str(fixture_root / "packages"))
        subprocess.run(["dotnet","build",fixture_project,"--nologo","-v:q","-o",fixture_bin,f"-p:RestoreConfigFile={nuget_config}"],
                       env=fixture_env,check=True,timeout=60)
        fixture=fixture_bin / "terminal.cmd"
        fixture.write_text('@dotnet "%~dp0TerminalFixture.dll" %*\n',encoding="ascii")
        env.update(FF_CODEX_EXE=str(fixture),OPENAI_API_KEY="test")
    from functools import partial
    with patch("check_workbench.http",partial(http,timeout=45)), patch.dict(os.environ, env), signal_host(signaling, root, key) as (origin, pin), \
            host(workbench, state, project, startup_timeout=45) as base:
        from urllib.request import urlopen
        from urllib.error import HTTPError
        for path, expected in (("/portal/bridge",404),("/portal/bridge.js",404),("/portal/app",401)):
            try:
                with urlopen(origin+path,context=ssl._create_unverified_context(),timeout=7):
                    raise AssertionError(path)
            except HTTPError as error:
                assert error.code==expected,(path,error.code)
        print("PASS removed routes 404, direct app 401")
        with urlopen(origin+"/api/signaling/v1/status",context=ssl._create_unverified_context(),timeout=7) as server:
            assert server.status==204,server.status
        assert http(base,"/api/peers/signaling/settings",{"origin":origin,"fingerprint":pin,"signingKey":key},"PUT")[0] == 200
        status,signal = http(base,"/api/peers/signaling")
        assert status==200 and signal["connected"],(status,signal)
        page = http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]
        view = {"X-FF-View": page}
        assert http(base,"/api/access/privacy/code",{"code":"4411"},"PUT",**view)[0] == 204
        topic = http(base,"/api/topics",{"name":"Portal fixture", "project":str(project)})[1]["id"]
        window = new_id()
        with closing(sqlite3.connect(state / "workbench.sqlite")) as db:
            db.execute("INSERT INTO windows(id,name,engine,project,topic_id,grant_hash,online,active_terminal_mode) VALUES(?,?,'codex',?,?,?,1,'platform')",
                       (window, "approval agent", str(project), topic, sha256(b"synthetic grant").hexdigest().upper()))
            db.commit()
        def confirmation(kind,**options):
            status,card=http(base,"/api/agent/commands/request_user_confirmation",
                    {"kind":kind,"title":"远程测试","summary":"fixture",**options},**{"X-FF-Window-Grant":"synthetic grant"})
            assert status==200,card
            return card["id"]
        card=confirmation("approval")
        command=confirmation("local_command",command="Write-Output remote-fixture" if os.name=="nt" else "echo remote-fixture")
        (project / "output").mkdir()
        (project / "output/payload.json").write_text("{}",encoding="utf-8")
        (project / "docs").mkdir()
        (project / "docs/update-public.pem").write_text("fixture checks the digest before loading the key",encoding="utf-8")
        signing=confirmation("release_sign",payloadPath="output/payload.json",expectedSha256="0"*64)
        first = http(base,"/api/access/devices/key",{},**view)[1]
        second = http(base,"/api/access/devices/key",{},**view)[1]
        (root / "second.ffkey").write_text(json.dumps(second),encoding="utf-8")
        script = Path(__file__).with_name("check_remote_portal.cjs")
        entry=["dotnet",workbench] if Path(workbench).suffix==".dll" else [workbench]
        config={"base":base,"origin":origin,"spki":b64encode(bytes.fromhex(pin)).decode("ascii"),
                "first":first,"second":str(root / "second.ffkey"),"topic":topic,"window":window,
                "card":card,"command":command,"signing":signing}
        config["unlock"]=[*entry,"access","unlock","--port",str(urlsplit(base).port)]
        if native_fixture:
            status,terminal=http(base,"/api/windows",{"engine":"codex","name":"local terminal","topic":topic,
                                "terminalMode":"native","newSession":True})
            assert status==200,terminal
            config["terminalId"]=terminal["id"]
            config["terminal"]=base.replace("http:","ws:")+f"/api/windows/{terminal['id']}/terminal?page={page}"
        if os.getenv("FF_RTC_PROBE"):
            config["bundle"]=str(next((Path(workbench).parent/"wwwroot/assets").glob("index-*.js")))
        if "--negotiation-timeout" in sys.argv:
            with closing(Device(origin,first["code"],"Timeout")) as enrollment:
                key=enrollment.credential
            with closing(Device(origin,key,"Timeout",stall=True)) as device:
                assert b"platform-mark.svg" in device.request("/")[1]
                assert device.request("/api/page","POST",headers={"X-FF-Page":"open"})[0]==200
            print("PASS 20s transport-ready rtc=false, late switch ignored, same WSS GET and POST")
        elif check_protocol:
            protocol(config,view)
        else:
            subprocess.run(["node",str(script)],input=json.dumps(config),text=True,encoding="utf-8",check=True,timeout=210)


def verify_domain(signaling, workbench, root):
    key=new_id()*2
    server_names=[]
    with socket.socket(socket.AF_INET,socket.SOCK_DGRAM) as udp:
        udp.bind(("127.0.0.1",0))
        stun_port=udp.getsockname()[1]
    with forwarded_signals(signaling,root,key,"localhost",stun_port,server_names) as (origin,pin), \
            patch.dict(os.environ,Signaling__BridgeExecutable=sys.executable,LOCALAPPDATA=str(root/"local")), \
            host(workbench,root/"state",root,startup_timeout=45) as base:
        settings="/api/peers/signaling/settings"
        status_path="/api/peers/signaling"
        for address in (origin+"/portal",origin.replace("https:","http:"),origin.replace("//","//user@")):
            assert http(base,settings,{"origin":address,"fingerprint":pin},"PUT")[0]==400
        view={"X-FF-View":http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]}
        assert http(base,"/api/access/privacy/code",{"code":"4411"},"PUT",**view)[0]==204
        key_path="/api/access/devices/key"
        with closing(sqlite3.connect(root / "state" / "workbench.sqlite")) as db:
            for address,fingerprint,expected in ((origin.replace("localhost","127.0.0.1"),pin,"证书与服务地址不匹配"),
                                                 (origin,"0"*64,"公钥指纹不匹配")):
                assert http(base,settings,{"origin":address,"fingerprint":fingerprint,"signingKey":key},"PUT")[0]==200
                code,status=http(base,status_path)
                assert code==200 and not status["connected"] and expected in status["error"],status
                code,result=http(base,key_path,{},**view)
                assert code==503 and expected in result["error"] and "code" not in result,result
            ca={"origin":origin,"fingerprint":None,"connectAddress":"127.0.0.1","signingKey":key}
            assert http(base,settings,ca,"PUT")[0]==200
            code,status=http(base,status_path)
            assert code==200 and not status["connected"] and status["verifiedBy"]=="ca" and "不受本机系统信任" in status["error"],status
            assert http(base,settings,dict(ca,fingerprint=pin,signingKey="wrong-key"),"PUT")[0]==200
            code,status=http(base,status_path)
            assert code==200 and status["connected"] and status["verifiedBy"]=="pin" and not status["error"],status
            code,result=http(base,key_path,{},**view)
            assert code==503 and "签发密钥" in result["error"] and "code" not in result,result
            assert db.execute("SELECT COUNT(*) FROM remote_devices").fetchone() == (0,)

        assert http(base,settings,dict(ca,fingerprint=pin),"PUT")[0]==200
        server_names.clear()
        assert http(base,status_path)[1]["connected"]
        code,pair=http(base,key_path,{},**view)
        assert code==200 and pair["portal"]==origin+"/portal",pair
        assert server_names==["localhost","localhost"],server_names
        with closing(Device(origin,pair["code"],"Domain fixture",attempts=1)) as enrollment:
            credential=enrollment.credential
            assert credential
        with closing(Device(origin,credential,"Domain fixture")) as device:
            assert device.ice_servers==[{"urls":[f"stun:localhost:{stun_port}"]}],device.ice_servers
            assert device.request("/api/state")[0]==200
        print("PASS domain and pin errors, refused issuer without stored key, immediate Portal pairing and independent STUN port")


if __name__ == "__main__":
    output = Path(__file__).resolve().parents[1] / "output"
    with tempfile.TemporaryDirectory(prefix="portal-fixture-",dir=output) as directory:
        if sys.argv[1]=="--duplicate-guest":
            verify_duplicate_guest(str(Path(sys.argv[2]).resolve()),Path(directory))
        elif "--domain" in sys.argv[3:]:
            verify_domain(*(str(Path(value).resolve()) for value in sys.argv[1:3]),Path(directory))
        else:
            verify(*(str(Path(value).resolve()) for value in sys.argv[1:3]),Path(directory),
               "--proxy-tls" in sys.argv[3:],"--protocol" in sys.argv[3:])
