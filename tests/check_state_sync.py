"""Isolated snapshot, legacy SSE and topic-revision regression."""
from contextlib import closing
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
from urllib.request import urlopen
from check_group_chat import agent
from check_workbench import host, http, new_id


def frame(stream):
    for line in stream:
        if line.startswith(b"data:"):
            return line[5:].strip().decode()
    raise AssertionError("unexpected SSE EOF")


def run(exe, root):
    project = root / "project"
    project.mkdir()
    state = root / "state"
    with host(exe, state, project, startup_timeout=45) as base, closing(sqlite3.connect(state/"workbench.sqlite")) as db:
        topic = http(base, "/api/topics", dict(name="sync", project=str(project)))[1]["id"]
        with urlopen(base+"/api/events",timeout=12) as old, urlopen(base+"/api/events?scoped=1",timeout=12) as stream:
            assert frame(old) == "state"
            last = json.loads(frame(stream))
            assert last["from"] == -1 and last["scope"] == "both"

            def changed():
                nonlocal last
                for _ in range(15):
                    event = json.loads(frame(stream))
                    assert event["epoch"] == last["epoch"] and event["from"] == last["revision"] < event["revision"]
                    last = event
                    if event["topic"] == topic and event["scope"] == "both":
                        return
                raise AssertionError(last)

            assert http(base, f"/api/topics/{topic}/chat", {"text":"hello","targets":[]})[0] == 200
            changed()
            assert frame(old) == "state"
            first, second = [agent(db,topic,project,n)[0] for n in ("first","second")]
            db.execute("UPDATE windows SET auto_receive=1")
            for i in range(12):
                for w in (first,second):
                    db.execute("""INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id)
                        VALUES(?,?,?,?,?,'[]',0,'pending',?)""",
                        (new_id(),"local",w,"source",str(i),topic))
            db.commit()
            def snapshot():
                rows = http(base, "/api/state?topic="+topic)[1]["windows"]
                assert len(rows)==2
                return {row["agent"]["id"]:row for row in rows}
            rows = snapshot()
            for row in rows.values():
                assert row["canMergeBatch"] and [m["text"] for m in row["inbox"]]==list(map(str,range(12)))
            db.execute("UPDATE inbox SET native_offer='priority' WHERE target=? AND text='11'",(first,))
            db.commit()
            rows = snapshot()
            assert not rows[first]["canMergeBatch"] and rows[second]["canMergeBatch"]
            changed()
            db.execute("UPDATE inbox SET state='delivered' WHERE target=?",(second,))
            db.commit()
            changed()
            assert not snapshot()[second]["inbox"]
            card = new_id()
            db.execute("INSERT INTO user_confirmations VALUES(?,?,?,?,?,?,'pending',NULL)",
                       (card,topic,first,"first",str(project),"{}"))
            db.commit()
            changed()
            db.execute("UPDATE user_confirmations SET status='rejected' WHERE id=?",(card,))
            db.commit()
            changed()
            stamp = http(base,"/api/events/revision")[1]
            assert stamp["revision"] >= last["revision"] and stamp["epoch"] == last["epoch"]
            with urlopen(base+"/api/events?scoped=1",timeout=10) as reconnect:
                assert json.loads(frame(reconnect))["from"] == -1
    print("PASS ordered inbox, priority, legacy and scoped SSE, chat, receipt, approval and reconnect")


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as folder:
        run(Path(sys.argv[1]).resolve(),Path(folder).resolve())
