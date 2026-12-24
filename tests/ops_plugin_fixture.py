"""Local GitHub stand-in and production signaling behind fixture TLS."""
from contextlib import contextmanager
from hashlib import sha256
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import socket
import ssl
import subprocess
from threading import Thread
import time
from urllib.error import HTTPError, URLError
from urllib.parse import parse_qs, urlsplit
from urllib.request import Request, urlopen


COMMIT = "a" * 40
REPO = "fixture/FF.AgentCollaboration"


def openssl(*args):
    executable = shutil.which("openssl")
    if not executable and os.name == "nt":
        git = shutil.which("git")
        if git:
            candidate = Path(git).parent.parent / "usr/bin/openssl.exe"
            if candidate.is_file():
                executable = str(candidate)
    if not executable:
        raise RuntimeError("安装 OpenSSL 后复跑隔离签名夹具")
    return subprocess.run([executable, *map(str, args)], stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE, check=True, timeout=30).stdout


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def respond(self, status, body=b"", headers=None):
        self.send_response(status)
        self.send_header("Content-Length", str(len(body)))
        for key, value in (headers or {}).items():
            self.send_header(key, value)
        self.end_headers()
        if body:
            self.wfile.write(body)

    def json(self, status, data):
        self.respond(status, json.dumps(data).encode(), {"Content-Type": "application/json"})

    def body(self):
        return self.rfile.read(int(self.headers.get("Content-Length", 0)))


@contextmanager
def running(handler, tls=None):
    with ThreadingHTTPServer(("127.0.0.1", 0), handler) as server:
        if tls:
            server.socket = tls.wrap_socket(server.socket, server_side=True)
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        origin = "{}://127.0.0.1:{}".format("https" if tls else "http", server.server_port)
        try:
            yield origin
        finally:
            server.shutdown()
            thread.join(timeout=5)


@contextmanager
def github(token):
    release = {}
    assets = {}
    calls = []
    faults = {"upload": 0, "public": False}

    class GitHub(Handler):
        def dispatch(self):
            route = urlsplit(self.path)
            calls.append((self.command, route.path))
            if route.path.startswith("/github.com/"):
                assert not self.headers.get("Authorization"), "A public request included the token"
                prefix = "/github.com/" + REPO + "/releases/download/" + release.get("tag_name", "") + "/"
                if not release or release["draft"] or not route.path.startswith(prefix):
                    return self.json(404, {})
                name = route.path[len(prefix):]
                item = assets.get(name)
                if not item:
                    return self.json(404, {})
                _, data = item
                if name == "ff-acp-update.json":
                    return self.respond(200, data + (b"\n" if faults["public"] else b""))
                assert self.headers.get("Range") == "bytes=0-0"
                return self.respond(206, data[:1], {"Content-Range": "bytes 0-0/" + str(len(data))})

            if self.headers.get("Authorization") != "Bearer " + token:
                return self.json(401, {})
            base = "/api.github.com/repos/" + REPO
            upload = "/uploads.github.com/repos/" + REPO + "/releases/7/assets"
            if route.path == upload and self.command == "POST":
                name, = parse_qs(route.query)["name"]
                data = self.body()
                assert release["draft"] and name not in assets
                if faults["upload"] and len(assets) == faults["upload"]:
                    faults["upload"] = 0
                    return self.json(502, {"message": "fixture echo " + token})
                record = dict(name=name, size=len(data), state="uploaded", digest="sha256:" + sha256(data).hexdigest())
                assets[name] = (record, data)
                return self.json(201, record)
            if route.path == base and self.command == "GET":
                return self.json(200, {"permissions": {"push": True}})
            if route.path.startswith(base + "/git/ref/tags/") and self.command == "GET":
                tag = route.path.rsplit("/", 1)[1]
                return self.json(200, {"ref": "refs/tags/" + tag, "object": {"type": "commit", "sha": COMMIT}})
            if route.path == base + "/releases":
                if self.command == "GET":
                    return self.json(200, [release] if release else [])
                if self.command == "POST":
                    body = json.loads(self.body())
                    assert not release and body["draft"] and body["target_commitish"] == COMMIT
                    assert body["name"].startswith("工作台 ") and "发布" in body["body"]
                    release.update(body, id=7)
                    return self.json(201, release)
            if route.path == base + "/releases/7/assets" and self.command == "GET":
                return self.json(200, [item for item, _ in assets.values()])
            if route.path == base + "/releases/7" and self.command == "PATCH":
                body = json.loads(self.body())
                assert body["draft"] is False and body["make_latest"] == "true"
                assert set(assets) == {
                    "FF.AgentCollaboration-win-x64.zip",
                    "FF.AgentCollaboration-linux-x64.tar.gz",
                    "FF.AgentCollaboration-linux-arm64.tar.gz",
                    "ff-acp-update.json",
                }
                assert body["target_commitish"] == COMMIT and body["tag_name"] == release["tag_name"]
                release.update(body)
                return self.json(200, release)
            self.json(404, {})

        do_GET = do_POST = do_PATCH = dispatch

    with running(GitHub) as origin:
        yield origin, calls, release, assets, faults


def unused_port():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return listener.getsockname()[1]


def wait_for(read, condition, timeout=35):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            value = read()
            if condition(value):
                return value
        except (OSError, URLError):
            pass
        time.sleep(0.2)
    raise AssertionError("预期隔离服务状态未出现")


@contextmanager
def signaling(source, case, key, managed=True):
    install = case / "signal"
    shutil.copytree(source, install)
    private, pem = case / "tls-key.pem", case / "信令 [测试] + CA.pem"
    openssl("req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", 1,
            "-keyout", private, "-out", pem, "-subj", "/CN=127.0.0.1",
            "-addext", "subjectAltName=IP:127.0.0.1")
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(str(pem), str(private))
    port = unused_port()
    backend = f"http://127.0.0.1:{port}"
    hits = []

    class TlsProxy(Handler):
        def dispatch(self):
            assert self.path.startswith("/api/signaling/v1/")
            headers = {"Content-Type": "application/json"} if self.command == "POST" else {}
            if self.headers.get("Authorization"):
                headers["Authorization"] = self.headers["Authorization"]
            req = Request(backend + self.path, data=self.body() if self.command == "POST" else None,
                          method=self.command, headers=headers)
            try:
                with urlopen(req, timeout=5) as response:
                    status, data = response.status, response.read()
            except HTTPError as error:
                status, data = error.code, error.read()
            except URLError:
                status, data = 503, b""
            hits.append((self.command, self.path, status))
            self.respond(status, data, {"Content-Type": "application/json"})

        do_GET = do_POST = dispatch

    with running(TlsProxy, context) as network:
        update_root = install / ".ff-updates" / "signaling"
        update_root.mkdir(parents=True)
        env = dict(os.environ, InternalService__Key=os.urandom(32).hex(), Signaling__PublicOrigin=network,
                   Signaling__StunPort=str(port), Signaling__CertificatePath="",
                   Updates__AdminKeyHash=sha256(key.encode()).hexdigest(), Updates__PublicKeyFile="",
                   Updates__ManifestUrl=network + "/no-feed")
        if managed:
            env["FF_UPDATE_ROOT"] = str(update_root)
        else:
            env.pop("FF_UPDATE_ROOT", None)
        env.pop("FF_UPDATE_BOOT", None)
        entry = ["dotnet", install / "FF.AgentCollaboration.Signaling.dll", "--urls", backend,
                 "--Logging:EventLog:LogLevel:Default", "None"]
        log = case / "signal.log"
        with log.open("wb") as console:
            def start(extra):
                return subprocess.Popen(entry, cwd=install, env=dict(env, **extra), stdout=console, stderr=subprocess.STDOUT)

            process = start({})

            def online():
                if process.poll() is not None:
                    raise AssertionError("Signal host exited with " + str(process.returncode))
                with urlopen(backend + "/api/signaling/v1/status", timeout=2) as reply:
                    return reply.status

            def restart(ident, version):
                # The AppHost child cannot initialize in this Windows sandbox. Use the real signal
                # DLL and perform only the supervisor's process handoff after its ready receipt.
                nonlocal process
                assert process.wait(timeout=12) == 0
                pending = update_root / "pending.json"
                assert json.loads(pending.read_text(encoding="utf8")) == {"id": ident, "candidate": None, "version": version}
                process = start({"FF_UPDATE_BOOT": ident})
                wait_for(online, lambda value: value == 204)
                ready = update_root / (ident + ".ready")
                wait_for(lambda: ready.read_text(encoding="utf8"), lambda contents: json.loads(contents) == ident)
                (update_root / "result.json").write_text(json.dumps(dict(id=ident, status="applied", version=version)))
                pending.unlink()
                ready.unlink()

            try:
                wait_for(online, lambda value: value == 204)
                yield network, pem, hits, restart
            except AssertionError:
                print(log.read_text(encoding="utf8", errors="replace")[-4096:])
                raise
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait(timeout=12)
