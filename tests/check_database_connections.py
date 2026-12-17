"""DatabaseTools gateway regression. Uses temporary workbench, synthetic SQLite only.
Optional --bench uses psutil to sample only the disposable host and its children."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, contextmanager
import json
import os
from pathlib import Path
import sqlite3
import subprocess
from tempfile import TemporaryDirectory
import threading
import time
from check_file_secrets import host, http, page, agent, multipart

PLUGIN = "ff-database-tools"
SERVER = "database-tools"
LEGACY = "DB_SQLITE_TEST"


@contextmanager
def fixture(dll, package, count, legacy=False):
    with TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        os.environ["LOCALAPPDATA"] = str(root/"local")
        project, state = root/"project", root/"state"
        scripts = project/".project-knowledge/db-scripts"
        scripts.mkdir(parents=True)
        (scripts/"write.sql").write_text("INSERT INTO demo VALUES (2,'confirmed');", encoding="utf8")
        with host(dll, state, project, startup_timeout=45) as base, closing(sqlite3.connect(state/"workbench.sqlite")) as store:
            f = Fixture()
            f.base, f.store, f.project = base, store, project
            f.topic = http(base, "/api/topics", dict(name="合成项目", project=str(project)))[1]["id"]
            f.window, f.grant = agent(store, f.topic, project, "数据库测试")
            f.peer, f.second = agent(store, f.topic, project, "窗口二")
            store.commit()
            f.view, events = page(base)
            with events:
                status, preview = multipart(base, "/api/plugins/preview", f.view, {}, package.read_bytes(),
                                            package.name, metadata_part=False)
                assert status == 200, status
                f.plugin = f.api("/api/plugins/install", {"previewId": preview["previewId"]})["plugin"]
                f.access(True)
                f.access(True, f.peer)
                f.rows, f.files = [], []
                for i in range(count):
                    f.add(i, legacy)
                f.configure(legacy)
                yield f


class Fixture:
    def api(self, route, body=None, method=None, code=200, **headers):
        status, value = http(self.base, route, body, method, timeout=45, **self.view, **headers)
        assert "Mode=ReadWrite" not in str(value)
        assert status == code, (route, status, code, str(value)[:180])
        return value

    def access(self, enabled, window=None):
        self.api(f"/api/windows/{window or self.window}/secret-permissions",
                 dict(allowSecretAccess=enabled, allowSecretManage=False), "PUT")

    def add(self, i, legacy=False):
        file = self.project.parent/f"fixture-{i}.sqlite"
        with closing(sqlite3.connect(file)) as db:
            db.executescript(f"CREATE TABLE demo(id INTEGER PRIMARY KEY,label TEXT);INSERT INTO demo VALUES(1,'row-{i}');")
        name = LEGACY if i == 0 else f"CUSTOM_{i}"
        self.api("/api/secrets", dict(name=name, scope="project", projectPath=str(self.project),
                                       value=f"Data Source={file};Mode=ReadWrite"))
        secret = next(x for x in self.api("/api/secrets")["secrets"] if x["name"] == name)
        self.files.append(file)
        self.rows.append(dict(alias=LEGACY if legacy else f"库_{i}", driver="SQLITE", secretId=secret["id"],
                              allowedWindows=[self.window]))

    def configure(self, legacy=False, code=200, **changes):
        binding = dict(scope="project", projectPath=str(self.project), enabled=True,
                       secrets={}, environment={}, allowedWindows=[self.window, self.peer])
        if not legacy:
            binding.update(databaseConnections=self.rows)
        binding.update(changes)
        reply = self.api(f"/api/plugins/{PLUGIN}/bindings", dict(revision=self.plugin["revision"], binding=binding), "PUT", code)
        if code == 200:
            self.plugin = reply["plugin"]

    def request(self, tool, args=None, who=None, code=200):
        return self.api("/api/agent/commands/call_plugin_tool",
                        dict(pluginId=PLUGIN, server=SERVER, tool=tool, arguments=args or {}),
                        code=code, **{"X-FF-Window-Grant": who or self.grant})

    def decide(self, request, reject=False):
        return self.api(f"/api/topics/{self.topic}/confirmations/{request['confirmationId']}/decide",
                        dict(decision="reject" if reject else "confirm"))

    def call(self, tool, args=None, who=None, error=False):
        result = self.request(tool, args, who)
        if result.get("status") == "awaiting_user":
            result = json.loads(self.decide(result)["result"]["output"])
        else:
            assert tool == "list_connections"
        text = result["content"][0]["text"]
        assert result["isError"] == error, (tool, text[:140])
        return text if error else json.loads(text)

    def query(self, index, who=None):
        data = self.call("query", dict(alias=self.rows[index]["alias"], table="demo", columns="label", limit=1), who)
        assert data["rows"] == [[f"row-{index}"]], data
        return data["rows"][0][0]


def bench(f):
    import psutil
    parent = next(p for p in psutil.Process().children() if p.name().lower().startswith("dotnet"))
    def measure(name, action, repeats=1):
        done = threading.Event()
        workers, peaks = set(), [0, 0]
        def sample():
            while not done.is_set():
                peaks[0] = max(peaks[0], parent.memory_info().rss)
                for child in parent.children():
                    try:
                        if not child.name().lower().startswith("dotnet"):
                            continue
                        workers.add(child.pid)
                        peaks[1] = max(peaks[1], child.memory_info().rss)
                    except psutil.NoSuchProcess:
                        pass
                done.wait(.012)
        thread = threading.Thread(target=sample)
        thread.start()
        elapsed = []
        try:
            for n in range(repeats):
                started = time.perf_counter()
                action(n)
                elapsed.append(round((time.perf_counter()-started)*1000, 1))
        finally:
            done.set()
            thread.join()
        time.sleep(.08)
        assert not any(psutil.pid_exists(pid) for pid in workers)
        print(name, "ms", elapsed, "mean", round(sum(elapsed)/len(elapsed), 1),
              "workers", len(workers), "peak MiB host/child", [round(n/1048576, 1) for n in peaks], flush=True)
    def listing(n):
        assert len(f.call("list_connections")) == len(f.rows)
    measure("list", listing, 3)
    measure("first", lambda _: f.query(0))
    measure("repeat", lambda _: f.query(0), 5)
    if len(f.rows) > 1:
        measure("switch-alias", lambda n: f.query(len(f.rows)-1 if n % 2 == 0 else 0), 4)
    else:
        # Single configured slot cannot switch by alias. Model editing it using two pre-saved keys.
        f.add(1)
        def rebind(n):
            i = 1 - n % 2
            slot = f.rows[0]
            if slot["alias"] == LEGACY:
                f.configure(legacy=True, secrets={LEGACY: "CUSTOM_1" if i else LEGACY})
            else:
                f.configure(databaseConnections=[dict(slot, secretId=f.rows[i]["secretId"])])
            assert f.call("query", dict(alias=slot["alias"], table="demo", columns="label",
                                        limit=1))["rows"] == [[f"row-{i}"]]
        measure("switch-rebind", rebind, 4)


def verify(f):
    def aliases(grant=None):
        rows = f.call("list_connections", who=grant)
        assert all(set(r) == {"alias", "driver", "configured"} for r in rows)
        return {r["alias"]: r["configured"] for r in rows}

    def preview():
        return f.call("preview_script", dict(alias="库_0", file="write.sql"))["execution"]

    def stale(plan):
        assert "重新预览" in f.call("execute_script", plan, error=True)

    assert aliases() == {"库_0": True, "库_1": True} and not aliases(f.second)
    # Dummy PostgreSQL metadata only. No network provider is invoked.
    sample = []
    for alias, key in (("拨打", "PGSQL_DIAL_LAN"), ("采集", "PGSQL_COLLECT_LAN")):
        meta = f.api("/api/secrets", dict(name=key, scope="project", projectPath=str(f.project),
                     value="Host=127.0.0.1;Port=1;Database=fixture;Timeout=1"))
        sample.append(dict(alias=alias, driver="PGSQL", secretId=meta["id"], allowedWindows=[f.window]))
    f.configure(databaseConnections=sample)
    assert aliases() == {"拨打": True, "采集": True}
    f.configure(databaseConnections=[*sample, f.rows[0]])
    assert [r["driver"] for r in f.call("list_connections")] == ["PGSQL", "PGSQL", "SQLITE"]
    f.query(0)
    f.configure()
    print("PASS two PG metadata entries plus live third SQLite, no provider calls to PG")
    assert len(f.api("/api/agent/commands/list_plugin_tools", dict(pluginId=PLUGIN),
                     **{"X-FF-Window-Grant": f.grant})["tools"]) == 8
    f.request("list_connections", {"alias": "库_0"}, code=400)
    f.request("test_connection", {"alias": "库_0"}, who=f.second, code=403)
    f.store.execute("INSERT INTO settings(key,value) VALUES(?, '1')", ("peer_reader."+f.window,))
    f.store.commit()
    f.request("list_connections", code=403)
    f.store.execute("DELETE FROM settings WHERE key=?", ("peer_reader."+f.window,))
    f.store.commit()
    f.configure(code=400, databaseConnections=[*f.rows, f.rows[0]])
    f.configure(code=400, databaseConnections=[dict(f.rows[0], driver="guess")])
    f.configure(code=400, scope="global", projectPath=None)
    other = f.project.parent/"other"
    other.mkdir()
    topic = f.api("/api/topics", dict(name="独立项目", project=str(other)))["id"]
    outside, foreign = agent(f.store, topic, other, "外部窗口")
    f.store.commit()
    f.access(True, outside)
    f.request("list_connections", who=foreign, code=403)
    f.configure(code=403, databaseConnections=[dict(f.rows[0], allowedWindows=[outside])])
    f.configure(code=403, projectPath=str(other), allowedWindows=[outside],
                databaseConnections=[dict(f.rows[0], allowedWindows=[outside])])
    print("PASS metadata, window/project ACL, driver and duplicate checks")

    before = f.plugin["sha256"]
    f.add(2)
    f.rows[1]["allowedWindows"].append(f.peer)
    f.configure()
    assert f.plugin["sha256"] == before and aliases(f.second) == {"库_1": True}
    assert len(aliases()) == 3
    with ThreadPoolExecutor(3) as pool:
        for order in ([0, 2, 1], [1, 0, 2]):
            assert list(pool.map(f.query, order)) == [f"row-{i}" for i in order]
    assert f.query(1, f.second) == "row-1"
    f.request("query", dict(alias="库_2"), who=f.second, code=403)
    print("PASS third added in place, six concurrent same-table reads, switched windows")

    plan = preview()
    request = f.request("execute_script", plan)
    f.access(False)
    f.request("list_connections", code=403)
    f.access(True)
    assert f.decide(request)["status"] == "failed"
    stale(plan)
    plan = preview()
    old = f.rows[0]["secretId"]
    f.rows[0]["secretId"] = f.rows[2]["secretId"]
    f.configure()
    assert f.call("query", dict(alias="库_0", table="demo", columns="label"))["rows"] == [["row-2"]]
    f.rows[0]["secretId"] = old
    f.configure()
    stale(plan)
    plan = preview()
    f.rows[0]["allowedWindows"] = []
    f.configure()
    f.request("execute_script", plan, code=403)
    f.rows[0]["allowedWindows"] = [f.window]
    f.configure()
    stale(plan)
    plan = preview()
    f.configure(allowedWindows=[f.peer])
    f.request("list_connections", code=403)
    f.configure()
    stale(plan)
    plan = preview()
    secret = next(s for s in f.api("/api/secrets")["secrets"] if s["id"] == old)
    f.api("/api/secrets/"+old, dict(name=secret["name"], scope="project", projectPath=str(f.project),
          revision=secret["revision"], value=f"Data Source={f.files[0]};Mode=ReadWrite"), "PUT")
    stale(plan)
    plan = preview()
    assert f.decide(f.request("execute_script", plan), reject=True)["status"] == "rejected"
    for path in f.files:
        with closing(sqlite3.connect(path)) as db:
            assert db.execute("SELECT count(*) FROM demo").fetchone() == (1,)
    final = preview()
    f.call("execute_script", final)
    stale(final)
    with closing(sqlite3.connect(f.files[0])) as db:
        assert db.execute("SELECT label FROM demo WHERE id=2").fetchone() == ("confirmed",)
    print("PASS stale approvals, revoke/restore, rebind/back, rotation, reject and confirm")

    secret = next(s for s in f.api("/api/secrets")["secrets"] if s["id"] == f.rows[1]["secretId"])
    f.api(f"/api/secrets/{secret['id']}?revision={secret['revision']}", method="DELETE", code=204)
    f.api("/api/secrets", dict(name=secret["name"], scope="project", projectPath=str(f.project),
                                value=f"Data Source={f.files[0]};Mode=ReadWrite"))
    assert aliases() == {"库_0": True, "库_1": False, "库_2": True}
    f.request("query", dict(alias="库_1"), code=409)
    f.query(2)
    f.rows.pop(1)
    f.configure()
    assert not aliases(f.second) and len(aliases()) == 2
    print("PASS missing key isolated, same-name replacement blocked, removal")


def shadowed_key(f):
    name = "SQLITE_DIAL_LAN"
    original = f.api("/api/secrets", dict(name=name, scope="global",
                                           value=f"Data Source={f.files[0]};Mode=ReadWrite"))
    f.rows[0].update(alias="A", secretId=original["id"])
    f.rows[1].update(alias="B")
    f.configure()
    f.query(0)
    override = f.api("/api/secrets", dict(name=name, scope="project", projectPath=str(f.project),
                                          value=f"Data Source={f.files[1]};Mode=ReadWrite"))

    def check_a():
        stored = f.plugin["bindings"][0]["binding"]["databaseConnections"]
        assert stored[0] == f.rows[0] and stored[0]["secretId"] == original["id"]
        assert {r["alias"]: r["configured"] for r in f.call("list_connections")} == {
            row["alias"]: index != 0 for index, row in enumerate(f.rows)}
        f.request("query", dict(alias="A", table="demo", columns="label"), code=409)

    check_a()
    f.query(1)
    print("A shadowed: configured=false, query 409; B query OK; adding C via PUT bindings", flush=True)
    f.add(2)
    f.rows[2].update(alias="C")
    f.configure()
    check_a()
    f.query(2)
    f.rows[1].update(alias="B2")
    f.configure()
    check_a()
    f.query(1)
    f.rows.pop()
    f.configure()
    check_a()
    print("PASS added C, edited B, removed C; A retains original ID and remains unavailable")

    a, b = f.rows
    f.configure(code=403, databaseConnections=[a, b, dict(a, alias="copy")])
    f.configure(code=403, databaseConnections=[a, dict(b, secretId=original["id"])])
    f.configure(code=403, databaseConnections=[dict(a, driver="PGSQL"), b])
    f.configure(code=403, databaseConnections=[dict(a, allowedWindows=[f.window, f.peer]), b])
    other = f.project.parent/"other"
    other.mkdir()
    f.api("/api/topics", dict(name="独立项目", project=str(other)))
    foreign = f.api("/api/secrets", dict(name="FOREIGN", scope="project", projectPath=str(other),
                                          value="synthetic"))
    code, file_key = multipart(f.base, "/api/secrets", f.view, dict(name="FILE_KEY", scope="global", kind="file"),
                               b"synthetic")
    assert code == 200
    for key in (foreign["id"], file_key["id"], "0"*32):
        f.configure(code=403, databaseConnections=[dict(a, secretId=key), b])
    check_a()
    f.api(f"/api/secrets/{original['id']}?revision={original['revision']}", method="DELETE", code=204)
    f.configure()
    check_a()
    f.configure(code=403, projectPath=str(other), allowedWindows=[],
                databaseConnections=[dict(a, allowedWindows=[])])
    print("PASS deleted original stays unavailable; another project cannot inherit its exception")
    f.rows[0] = dict(a, secretId=override["id"])
    f.configure()
    assert f.call("query", dict(alias="A", table="demo", columns="label"))["rows"] == [["row-1"]]
    print("PASS denied new/rebound shadowed key, driver/window change, foreign/file/missing keys; explicit selection OK")


def upgrade(f, package):
    assert f.call("list_connections") == [{"alias": LEGACY, "configured": True}]
    f.query(0)
    f.configure(legacy=True, allowedWindows=[f.window])
    status, preview = multipart(f.base, "/api/plugins/preview", f.view, {}, package.read_bytes(),
                                package.name, metadata_part=False)
    assert status == 200 and preview["upgrade"]
    result = f.api("/api/plugins/install", {"previewId": preview["previewId"]})["plugin"]
    assert result["bindings"][0]["binding"]["databaseConnections"] == f.rows
    f.request("list_connections", who=f.second, code=403)
    assert f.call("list_connections") == [{"alias": LEGACY, "configured": True, "driver": "SQLITE"}]
    f.query(0)
    print("PASS upgrade, original alias, exact key, driver and window retained")


def inspect_worker(f):
    import psutil
    parent = next(p for p in psutil.Process().children() if p.name().lower().startswith("dotnet"))
    # Only inspect this disposable host's synthetic child. Do not log environment values.
    with ThreadPoolExecutor(1) as pool:
        for index in (0, 9):
            seen = False
            result = pool.submit(f.query, index)
            while not result.done():
                for process in parent.children():
                    try:
                        if not any(arg.endswith("DatabaseTools.dll") for arg in process.cmdline()):
                            continue
                        env = process.environ()
                        if "DATABASE_TOOLS_CONNECTION" not in env:
                            continue
                        assert env["DATABASE_TOOLS_ALIAS"] == f.rows[index]["alias"]
                        assert env["DATABASE_TOOLS_DRIVER"] == "SQLITE"
                        assert [k for k,v in env.items() if "Mode=ReadWrite" in v] == ["DATABASE_TOOLS_CONNECTION"]
                        assert env["DATABASE_TOOLS_CONNECTION"] == f"Data Source={f.files[index]};Mode=ReadWrite"
                        assert not any(k.startswith(("FF_", "CUSTOM_", "DB_")) for k in env)
                        seen = True
                    except psutil.NoSuchProcess:
                        pass
                time.sleep(.015)
            result.result()
            assert seen
    print("PASS isolated workers 1/10 and 10/10 contain only selected fixture key, no window grant")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("dll", type=Path)
    parser.add_argument("package", type=Path)
    parser.add_argument("--legacy", action="store_true")
    parser.add_argument("--bench", action="store_true")
    parser.add_argument("--screens", type=Path)
    parser.add_argument("--upgrade", type=Path)
    parser.add_argument("--inspect-worker", action="store_true")
    parser.add_argument("--shadowed-key", action="store_true")
    opts = parser.parse_args()
    for key in list(os.environ):
        if key.startswith("FF_"):
            del os.environ[key]
    if opts.bench:
        for size in ([1] if opts.legacy else [1, 10]):
            print("legacy" if opts.legacy else "dynamic", size, flush=True)
            with fixture(opts.dll.resolve(), opts.package.resolve(), size, opts.legacy) as f:
                bench(f)
    elif opts.shadowed_key:
        with fixture(opts.dll.resolve(), opts.package.resolve(), 2) as f:
            shadowed_key(f)
    elif opts.upgrade:
        with fixture(opts.dll.resolve(), opts.upgrade.resolve(), 1, legacy=True) as f:
            upgrade(f, opts.package.resolve())
    elif opts.inspect_worker:
        with fixture(opts.dll.resolve(), opts.package.resolve(), 10) as f:
            inspect_worker(f)
    elif opts.screens:
        with fixture(opts.dll.resolve(), opts.package.resolve(), 2) as f:
            f.add(2)
            subprocess.run(["node", Path(__file__).with_suffix(".cjs"), f.base, opts.screens.resolve()],
                           check=True, timeout=95)
            f.view, new_page = page(f.base)
            with new_page:
                assert f.query(2) == "row-2"
                print("PASS third connection saved by Edge and queried through original window")
    else:
        with fixture(opts.dll.resolve(), opts.package.resolve(), 2) as f:
            verify(f)
