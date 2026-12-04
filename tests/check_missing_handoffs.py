"""Verify startup and data-directory changes with missing historical handoffs."""
from contextlib import closing
from pathlib import Path
from unittest.mock import patch
from urllib.request import urlopen
from uuid import uuid4
import json
import os
import sqlite3
import sys
import tempfile
import time

from check_workbench import host, http


def inbox(db, topic, reference=None):
    identifier = uuid4().hex
    db.execute("""INSERT INTO inbox(id,source,target,sender,text,files,document,state,document_ref,topic_id)
                  VALUES(?,'legacy-source','legacy-target','Legacy','Summary','[]',1,'delivered',?,?)""",
               (identifier, reference, topic))
    return identifier


def copy_history(exe, case):
    root, previous, target = case / "old", case / "legacy-documents", case / "new-cache"
    with host(exe, root, handoffs=previous) as base:
        status, topic = http(base, "/api/topics", {"name": "Legacy records", "project": str(case)})
        assert status == 200, topic
    with closing(sqlite3.connect(root / "workbench.sqlite")) as db:
        available = inbox(db, topic["id"])
        missing = inbox(db, topic["id"])
        (previous / (available + ".md")).write_text("Legacy document", encoding="utf-8")
        paths = {}
        for data in ("present", "missing"):
            relative = Path(uuid4().hex + ".md")
            source = root / "federation-inbox" / relative
            source.parent.mkdir(exist_ok=True)
            if data == "present":
                source.write_text("Federated document", encoding="utf-8")
            message = inbox(db, topic["id"], str(source))
            db.execute("""INSERT INTO fed_file(id,owner,node,retry,name,relative,size,digest,created,bound)
                          VALUES(?,'legacy','node',?,?,?,0,'',?,?)""",
                       (uuid4().hex, message, relative.name, str(relative), int(time.time()), message))
            paths[data] = (message, source)
        db.commit()

    pointer = case / "location.json"
    pointer.write_text(json.dumps({"data_dir": str(root)}), encoding="utf-8")
    with patch.dict(os.environ, LOCALAPPDATA=str(case / "local"), FF_WORKBENCH_HOME=str(case / "portable"),
                    FF_LOCATION_CONFIG=str(pointer)):
        with host(exe, root, fixed=False, use_defaults=True, initialize=False) as base:
            assert http(base, "/api/initialize")[1]["initialized"]
            assert http(base, "/api/state")[0] == 200
            with urlopen(base + "/", timeout=10) as page:
                assert page.status == 200 and b'type="module"' in page.read()
            assert (root / "handoffs" / (available + ".md")).read_text(encoding="utf-8") == "Legacy document"
            assert (previous / (available + ".md")).is_file()
            with closing(sqlite3.connect(root / "workbench.sqlite")) as db:
                assert db.execute("SELECT document_ref FROM inbox WHERE id=?", (missing,)).fetchone()[0] == str(previous / (missing + ".md"))
            print("PASS legacy database with missing handoff opens HTTP, state and the workbench page")
            status, settings = http(base, "/api/settings", {"data_dir": str(target)}, "PUT")
            assert status == 200 and settings["pending_restart"], (status, settings)
        with host(exe, root, fixed=False, use_defaults=True, initialize=False) as base:
            assert http(base, "/api/state")[0] == 200
            assert Path(http(base, "/api/settings")[1]["active_data_dir"]) == target
            with closing(sqlite3.connect(target / "workbench.sqlite")) as db:
                def reference(message):
                    return Path(db.execute("SELECT document_ref FROM inbox WHERE id=?", (message,)).fetchone()[0])
                existing, source = paths["present"]
                assert reference(existing) == target / "federation-inbox" / source.name, reference(existing)
                assert reference(existing).read_text(encoding="utf-8") == "Federated document"
                absent, source = paths["missing"]
                assert reference(absent) == source and not source.exists()
                assert reference(missing) == previous / (missing + ".md")
            print("PASS database migration copies existing federated documents and preserves missing references")


def manual_change(exe, case):
    root, previous, target = case / "manual-db", case / "manual-old", case / "manual-new"
    target.mkdir()
    with host(exe, root, handoffs=previous) as base:
        status, topic = http(base, "/api/topics", {"name": "Manual path", "project": str(case)})
        assert status == 200, topic
        with closing(sqlite3.connect(root / "workbench.sqlite")) as db:
            available, missing = inbox(db, topic["id"]), inbox(db, topic["id"])
            db.commit()
        (previous / (available + ".md")).write_text("Source", encoding="utf-8")
        conflict = target / (available + ".md")
        conflict.write_text("Different file", encoding="utf-8")
        assert http(base, "/api/settings", {"handoffs": str(target)}, "PUT")[0] == 409
        assert Path(http(base, "/api/settings")[1]["handoffs"]) == previous
        assert conflict.read_text(encoding="utf-8") == "Different file"
        conflict.unlink()
        assert http(base, "/api/settings", {"handoffs": str(target)}, "PUT")[0] == 200
        assert conflict.read_text(encoding="utf-8") == "Source"
        (previous / (missing + ".md")).write_text("Recovered later", encoding="utf-8")
        assert http(base, "/api/settings", {"handoffs": str(target)}, "PUT")[0] == 200
        assert (target / (missing + ".md")).read_text(encoding="utf-8") == "Recovered later"
        print("PASS manual path change rejects content collisions and can import restored historical documents")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-missing-handoffs-") as work:
        exe, case = Path(sys.argv[1]).resolve(), Path(work).resolve()
        copy_history(exe, case)
        manual_change(exe, case)
