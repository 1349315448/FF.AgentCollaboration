"""python -B tests/check_sqlite_migrations.py [--temp-parent DIR]

Requires .NET 10+, Node with node:sqlite and Python 3.10+ with SQLite FTS5.
Builds a temporary probe with internal visibility. No server, real project data or live engine required.
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, contextmanager
import hashlib
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
from tempfile import TemporaryDirectory
from xml.sax.saxutils import quoteattr

TESTS = Path(__file__).resolve().parent
APP = TESTS.parent / "src/FF.AgentCollaboration/FF.AgentCollaboration.csproj"
WB = "workbench.sqlite"
P0 = "state.sqlite"
DSH = "dsh-usage.sqlite"


def build(temp):
    packages = os.environ.get("NUGET_PACKAGES", str(Path.home() / ".nuget/packages"))
    for key in list(os.environ):
        if key.upper().startswith("FF_"):
            del os.environ[key]
    os.environ.update(DOTNET_CLI_HOME=str(temp / "cli"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
                      DOTNET_GENERATE_ASPNET_CERTIFICATE="false", DOTNET_PROCESSOR_COUNT="1",
                      DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1", DOTNET_NOLOGO="1",
                      NUGET_PACKAGES=packages, NUGET_SCRATCH=str(temp / "scratch"),
                      TMP=str(temp), TEMP=str(temp), TMPDIR=str(temp))
    project = temp / "Probe.csproj"
    project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
      <PropertyGroup>
        <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
        <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
      </PropertyGroup>
      <ItemGroup><ProjectReference Include={quoteattr(str(APP))}/></ItemGroup>
    </Project>""", encoding="utf8")
    for name in ("Probe.cs", "StoreTransactions.cs"):
        shutil.copyfile(TESTS / "sqlite_migrations" / name, temp / name)
    visibility = temp / "Visibility.targets"
    visibility.write_text("""<Project>
      <ItemGroup Condition="'$(MSBuildProjectName)' == 'FF.AgentCollaboration'">
        <InternalsVisibleTo Include="Probe" />
      </ItemGroup>
    </Project>""", encoding="utf8")
    artifacts = temp / "build"
    subprocess.run(["dotnet", "build", project, "/m:1", "--artifacts-path", artifacts,
                    "-p:CustomBeforeMicrosoftCommonTargets=" + str(visibility),
                    "-p:UseSharedCompilation=false", "-p:NuGetAudit=false",
                    "-p:RestoreSources=" + packages], check=True)
    return artifacts / "bin/Probe/debug/Probe.dll"


def run(op, root, *args, error=None):
    if op == "dsh":
        subprocess.run(["node", TESTS / "sqlite_migrations/ledger.mjs", root, "reject" if error else "ok"],
                       check=True, timeout=30)
        return
    result = subprocess.run(["dotnet", probe, op, root, *args], encoding="utf8", errors="replace",
                            capture_output=True, timeout=40)
    if error:
        assert result.returncode == 1 and error in result.stderr, (op, root, result)
    else:
        assert result.returncode == 0, (op, root, result)
        if op == "storage":
            print(result.stdout, end="", flush=True)


def make_root(base, name):
    root = base / name
    (root / "project").mkdir(parents=True)
    return root


def index(root):
    project = root / "project"
    directory = (project / ".ff-acp-knowledge/.index" if os.name == "nt" else
                 root / "knowledge-index" / hashlib.sha256(str(project).encode()).hexdigest())
    directory.mkdir(parents=True, exist_ok=True)
    return directory / "knowledge.db"


@contextmanager
def database(path):
    with closing(sqlite3.connect(path)) as db, db:
        yield db


def value(db, sql):
    return db.execute(sql).fetchone()[0]


def version(db, expected):
    assert value(db, "PRAGMA user_version") == expected
    assert value(db, "PRAGMA integrity_check") == "ok"


def concurrent(op, root):
    with ThreadPoolExecutor(max_workers=2) as pool:
        list(pool.map(lambda _: run(op, root), range(3)))


def legacy_workbench(db, project):
    db.executescript("""
        CREATE TABLE windows(id TEXT PRIMARY KEY,name TEXT,engine TEXT,project TEXT,model TEXT,session TEXT NOT NULL,grant_hash TEXT);
        CREATE TABLE tasks(id TEXT);
        INSERT INTO tasks VALUES('original');
        CREATE TABLE inbox(id TEXT PRIMARY KEY,source TEXT,target TEXT,sender TEXT,text TEXT,files TEXT,
                           document INTEGER,return_hint TEXT,state TEXT);
        INSERT INTO inbox VALUES('msg','sender','w','sender','original','[]',0,NULL,'writing');
    """)
    db.execute("INSERT INTO windows VALUES('w','legacy','codebuddy',?,'model','sid',NULL)", (str(project),))


def workbench(base):
    root = make_root(base, "legacy")
    path = root / WB
    source = make_root(base, "source")
    with database(source / WB) as db:
        assert value(db, "PRAGMA journal_mode=WAL") == "wal"
        db.execute("PRAGMA wal_autocheckpoint=0")
        legacy_workbench(db, root / "project")
        db.commit()
        assert (source / (WB + "-wal")).stat().st_size
        run("backup", source, root)
        version(db, 0)
    with database(path) as db:
        # Break the last schema step, after the rename, delivery repair and update authorization tables.
        db.execute("CREATE TABLE chat_revision(topic TEXT PRIMARY KEY, old INTEGER)")
        before = list(db.iterdump())
    run("workbench", root, error="no such column: revision")
    with database(path) as db:
        version(db, 0)
        assert list(db.iterdump()) == before
        db.execute("DROP TABLE chat_revision")
    run("workbench", root)
    with database(path) as db:
        version(db, 1)
        assert value(db, "PRAGMA journal_mode") == "wal"
        assert value(db, "SELECT id FROM tasks") == "original"
        assert value(db, "SELECT session FROM chat_windows") == "sid"
        assert value(db, "SELECT count(*) FROM settings WHERE key='backup_source'") == 0
        topic, = db.execute("SELECT id FROM topics").fetchone()
        assert db.execute("SELECT topic_id,state,text FROM inbox").fetchone() == (topic, "delivery_uncertain", "original")
        assert db.execute("SELECT id,topic_id,session,auto_receive FROM windows").fetchone() == ("w", topic, "sid", 1)
        node = value(db, "SELECT value FROM settings WHERE key='node_id'")
        db.executescript("""
            UPDATE windows SET auto_receive=0, grant_hash='fixture', online=1, receive_mode='immediate';
            UPDATE inbox SET state='writing';
            INSERT INTO inbox(id,source,target,sender,text,files,document,state,native_offer)
                VALUES('new','a','w','a','keep','[]',0,'pending','queued');
            INSERT INTO agent_interrupt(task,retry_due) VALUES('msg',2);
            INSERT INTO update_authorization VALUES('u','p','w','n','a','v','m','scheduling',NULL);
            INSERT INTO team_proposals(id,topic_id,leader_window_id,leader_name,summary,members,status)
                VALUES('p','t','w','n','s','[]','creating');
            INSERT INTO fed_outbox(id,remote,window_id,body,state,created) VALUES('o','r','w','b','sending',1);
            ALTER TABLE windows DROP COLUMN role;
            ALTER TABLE windows DROP COLUMN idle_sleeping;
            ALTER TABLE managed_secrets DROP COLUMN plain;
            DROP INDEX terminal_open_history;
            DROP INDEX terminal_waiting_inbox;
        """)
    for _ in range(2):
        run("workbench", root)
        with database(path) as db:
            version(db, 1)
            assert value(db, "SELECT value FROM settings WHERE key='node_id'") == node
            assert value(db, "SELECT id FROM topics") == topic
            assert db.execute("SELECT auto_receive,grant_hash,online,receive_mode,role,idle_sleeping FROM windows").fetchall() == [
                (0, None, 0, "queued", None, 0)]
            assert value(db, "SELECT count(*) FROM pragma_table_info('managed_secrets') WHERE name='plain'") == 1
            assert value(db, """SELECT count(*) FROM sqlite_master WHERE type='index'
                              AND name IN ('terminal_open_history','terminal_waiting_inbox')""") == 2
            assert value(db, "SELECT state FROM inbox WHERE id='msg'") == "delivery_uncertain"
            assert value(db, "SELECT native_offer FROM inbox WHERE id='new'") is None
            assert value(db, "SELECT retry_due FROM agent_interrupt") is None
            assert value(db, "SELECT status FROM update_authorization") == "interrupted"
            assert value(db, "SELECT status FROM team_proposals") == "interrupted"
            assert db.execute("SELECT state,started FROM fed_outbox").fetchone() == ("pending", 2)
    old = make_root(base, "topics")
    with database(old / WB) as db:
        db.execute("""CREATE TABLE topics(id TEXT PRIMARY KEY,name TEXT UNIQUE,project TEXT,goal TEXT,
                       status TEXT,folder TEXT,created_at TEXT DEFAULT CURRENT_TIMESTAMP,finished_at TEXT)""")
        db.execute("INSERT INTO topics(id,name,project,goal,status) VALUES('t','topic',?,'goal','active')",
                   (str(old / "project"),))
    run("workbench", old)
    with database(old / WB) as db:
        version(db, 1)
        assert db.execute("SELECT id,goal,leader_window_id FROM topics").fetchone() == ("t", "goal", None)
    fresh = make_root(base, "fresh")
    run("workbench", fresh)
    with database(fresh / WB) as db:
        db.execute("PRAGMA user_version=0")
    concurrent("workbench", fresh)
    with database(fresh / WB) as db:
        version(db, 1)
        assert value(db, "SELECT count(*) FROM topics") == 0
        db.execute("INSERT INTO settings VALUES('backup_source','keep')")
    run("upgraded-by-peer", fresh, error="93")
    with database(fresh / WB) as db:
        version(db, 93)
        assert value(db, "SELECT value FROM settings WHERE key='backup_source'") == "keep"
    run("commit-failure", fresh, error="FOREIGN KEY constraint failed")
    with database(fresh / "failure.sqlite") as db:
        version(db, 0)
        assert value(db, "SELECT count(*) FROM sqlite_master") == 0
    print("PASS peer version change and deferred COMMIT failure roll back both schema and version")
    print("PASS Workbench WAL import, late DDL rollback, chat/topics/full v0, restart repairs, concurrency")


def p0(base):
    root = make_root(base, "p0")
    run("create", root)
    with database(root / P0) as db:
        version(db, 1)
        db.executescript("""
            UPDATE windows SET session='sid',grant_hash='fixture' WHERE name='codex';
            UPDATE events SET state='delivery_uncertain',attempts=1,turn='turn' WHERE target='codex';
            PRAGMA user_version=0;
        """)
        before = list(db.iterdump())
        concurrent("p0", root)
    run("p0", root)
    with database(root / P0) as db:
        version(db, 1)
        assert list(db.iterdump()) == before
    print("PASS P0 concurrent v0 resume preserves identities, credentials, challenges and uncertain deliveries")


def knowledge(base):
    root = make_root(base, "knowledge")
    path = index(root)
    with database(path) as db:
        db.executescript("""
            CREATE TABLE documents(path TEXT NOT NULL UNIQUE,modified INTEGER,size INTEGER,scope TEXT,
                topic_id TEXT,agent_id TEXT,title TEXT,theme TEXT,keywords TEXT,owner TEXT,status TEXT,updated_at TEXT);
            INSERT INTO documents VALUES('project/doc.md',123,1,'project',NULL,NULL,'legacy',NULL,'[]',NULL,NULL,'2025');
            CREATE TRIGGER fault BEFORE UPDATE ON documents BEGIN SELECT RAISE(ABORT,'inject'); END;
        """)
        before = list(db.iterdump())
    run("knowledge", root, error="inject")
    with database(path) as db:
        version(db, 0)
        assert list(db.iterdump()) == before
        db.execute("DROP TRIGGER fault")
    concurrent("knowledge", root)
    with database(path) as db:
        version(db, 2)
        assert db.execute("SELECT modified,created_at,document_id FROM documents").fetchone() == (-1, None, None)
        db.execute("UPDATE documents SET modified=42")
        db.execute("PRAGMA user_version=1")
    run("knowledge", root)
    with database(path) as db:
        version(db, 2)
        assert value(db, "SELECT modified FROM documents") == 42
    for old, columns in ((0, ()), (1, ("document_id",)), (2, ("created_at", "document_id"))):
        with database(path) as db:
            db.execute(f"PRAGMA user_version={old}")
            for column in columns:
                db.execute("ALTER TABLE documents DROP COLUMN " + column)
            db.execute("UPDATE documents SET modified=42")
        run("knowledge", root)
        with database(path) as db:
            version(db, 2)
            assert value(db, "SELECT modified FROM documents") == -1
    folder = root / "project/.ff-acp-knowledge"
    for name in ("project", "topics", "agents"):
        (folder / name).mkdir(parents=True)
    doc = folder / "project/doc.md"
    doc.write_bytes(b"# synthetic fixture")
    run("sync", root)
    with database(path) as db:
        db.execute("PRAGMA user_version=0")
    run("indexed", root)
    with database(path) as db:
        version(db, 0)
        assert value(db, "SELECT modified FROM documents") > 0
    run("sync", root)
    with database(path) as db:
        db.execute("DROP TABLE knowledge_fts")
    run("sync", root)
    assert doc.read_bytes() == b"# synthetic fixture"
    broken = make_root(base, "damaged")
    index(broken).write_bytes(b"not a sqlite file" * 10)
    run("knowledge", broken)
    with database(index(broken)) as db:
        version(db, 2)
    damaged = make_root(base, "damaged-future")
    path = index(damaged)
    with database(path) as db:
        db.executescript("CREATE TABLE marker(id); PRAGMA user_version=99;")
    truncated = path.read_bytes()[:100]
    path.write_bytes(truncated)
    run("knowledge", damaged, error="99")
    assert path.read_bytes() == truncated
    print("PASS Knowledge v0/v1, partial columns, rollback, concurrency, FTS sync/read-only, damaged cache and truncated v99")


def dsh(base):
    fresh = make_root(base, "dsh-events")
    subprocess.run(["node", TESTS / "dsh_usage_events.mjs", fresh, "fixture"], check=True)
    run("ledger", fresh)
    root = make_root(base, "dsh-old")
    path = root / DSH
    with database(path) as db:
        db.executescript("""
            CREATE TABLE totals(session TEXT PRIMARY KEY,seq INTEGER,turn INTEGER,uncached INTEGER,hits INTEGER,
                                writes INTEGER,output INTEGER);
            INSERT INTO totals VALUES('keep',2,1,12,2,3,5);
            CREATE TABLE samples_time(dummy INTEGER);
        """)
        before = list(db.iterdump())
    run("dsh", root, error="unavailable")
    with database(path) as db:
        version(db, 0)
        assert list(db.iterdump()) == before
        db.execute("DROP TABLE samples_time")
    concurrent("dsh", root)
    run("dsh", root)
    with database(path) as db:
        version(db, 1)
        assert db.execute("SELECT session,uncached FROM totals").fetchall() == [("keep", 12)]
        assert value(db, "SELECT count(*) FROM tool_events") == 0
    print("PASS DSH SQLite fault rollback with warning, concurrent migration and host readback")


def persisted(path):
    # The shared memory file is SQLite's transient locking/index structure, not a persisted page store.
    return {suffix: hashlib.sha256(file.read_bytes()).hexdigest()
            for suffix in ("", "-wal", "-journal") if (file := Path(str(path) + suffix)).exists()}


def protection(base):
    for op, db_path in (("workbench", lambda r: r / WB), ("p0", lambda r: r / P0),
                        ("knowledge", index), ("dsh", lambda r: r / DSH)):
        wrong = make_root(base, op + "-wrong")
        path = db_path(wrong)
        with database(path) as db:
            db.execute("CREATE TABLE unrelated(id PRIMARY KEY)")
        before = persisted(path)
        run(op, wrong, error="无法识别")
        assert persisted(path) == before
        high = make_root(base, op + "-high")
        path = db_path(high)
        with database(path) as db:
            db.executescript("""
                CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT);
                INSERT INTO settings VALUES('marker','keep');
                PRAGMA user_version=90;
            """)
            if op == "knowledge":
                # A newer schema unreadable by this SQLite must not fall through to the 11/26 repair path.
                db.executescript("""
                    PRAGMA writable_schema=ON;
                    UPDATE sqlite_master SET sql='CREATE TABLE settings(newer ???)' WHERE name='settings';
                    PRAGMA writable_schema=OFF;
                """)
        before = persisted(path)
        run(op, high, error="90")
        if op == "workbench":
            run("open", high, error="90")
            target = make_root(base, "destination")
            run("backup", high, target, error="90")
            assert not (target / WB).exists() and not list(target.glob(".workbench-*"))
            run("workbench", target)
            run("backup", target, high, error="90")
        elif op == "knowledge":
            run("indexed", high, error="90")
        elif op == "p0":
            run("create", high, error="90")
        assert persisted(path) == before, op

        # Simulate a cold WAL copy. Only the WAL contains the committed future version.
        original = make_root(base, op + "-original")
        copy = make_root(base, op + "-wal")
        source, snapshot = db_path(original), db_path(copy)
        with database(source) as db:
            assert value(db, "PRAGMA journal_mode=WAL") == "wal"
            db.execute("PRAGMA wal_autocheckpoint=0")
            db.executescript("CREATE TABLE marker(id); PRAGMA user_version=91; INSERT INTO marker VALUES(9);")
            for suffix in ("", "-wal"):
                shutil.copyfile(str(source) + suffix, str(snapshot) + suffix)
        assert int.from_bytes(snapshot.read_bytes()[60:64], "big") == 0
        before = persisted(snapshot)
        run(op, copy, error="91")
        assert persisted(snapshot) == before, (op, before, persisted(snapshot))
        with database(snapshot) as db:
            version(db, 91)
            assert value(db, "SELECT id FROM marker") == 9
        print("PASS", op, "rejects unrelated schema, future main and WAL-only versions without changing persisted bytes")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--temp-parent", type=Path)
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError("Tests require Python assertions")
    with TemporaryDirectory(prefix="ff-sqlite-", dir=args.temp_parent) as folder:
        base = Path(folder).resolve()
        probe = build(base)
        print("Python SQLite", sqlite3.sqlite_version, flush=True)
        run("storage", base / "transaction-fixture")
        workbench(base)
        p0(base)
        knowledge(base)
        dsh(base)
        protection(base)
