"""Run check_workstation_resume.cjs against two temporary projects, without starting any CLI."""
from contextlib import closing
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile

from check_group_chat import agent, host, http


def check(exe):
    with tempfile.TemporaryDirectory(prefix="ff-desk-") as temp:
        root = Path(temp).resolve()
        state, first, second = root / "state", root / "DeskA", root / "DeskB"
        first.mkdir()
        second.mkdir()
        os.environ["LOCALAPPDATA"] = str(root / "local")
        with host(exe, state, first, startup_timeout=45) as base, closing(sqlite3.connect(state / "workbench.sqlite")) as db:
            ids = []
            for project in (first, second):
                assert http(base, "/api/project", {"path": str(project)}, "PUT")[0] == 200
                tid = http(base, "/api/topics", {"name": project.name, "project": str(project)})[1]["id"]
                window, _ = agent(db, tid, project, project.name)
                db.execute("UPDATE windows SET online=0 WHERE id=?", (window,))
                db.commit()
                ids.extend([tid, window])
            assert http(base, "/api/project", {"path": str(first)}, "PUT")[0] == 200
            subprocess.run(["node", Path(__file__).with_suffix(".cjs"), base, *ids], check=True, timeout=95)


if __name__ == "__main__":
    for key in list(os.environ):
        if key.startswith("FF_"):
            del os.environ[key]
    check(Path(sys.argv[1]).resolve())
