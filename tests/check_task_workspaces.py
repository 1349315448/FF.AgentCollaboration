"""Exercise task checkouts and original-chat update approvals in a private workbench."""
import hashlib
import sqlite3
import subprocess
import sys
import tempfile
from contextlib import closing
from pathlib import Path
from urllib.parse import urlencode
from uuid import uuid4

from check_workbench import host, http


def verify(exe, root):
    project = root / "repo"
    project.mkdir()
    state = root / "state"

    def git(path, *args):
        return subprocess.run(["git", "-C", str(path), *args], capture_output=True, text=True, check=True).stdout.strip()

    git(project, "init", "-q")
    (project / "sample.txt").write_bytes(b"base\n")
    git(project, "add", "sample.txt")
    git(project, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test", "commit", "-qm", "base")

    with host(exe, state, project) as base:
        status, topic = http(base, "/api/topics", {"name": "workspace test", "project": str(project)})
        assert status == 200, topic
        view = {"X-FF-View": http(base, "/api/page", {}, **{"X-FF-Page": "open"})[1]}

        def workspace(name):
            result = http(base, "/api/workspace/tasks", {"topic": topic["id"], "name": name}, **view)
            assert result[0] == 200, result
            return Path(result[1]["path"])

        one, two = workspace("One"), workspace("Two")
        assert git(one, "branch", "--show-current") != git(two, "branch", "--show-current")
        (one / "sample.txt").write_bytes(b"one\n")
        (two / "sample.txt").write_bytes(b"two\n")
        assert (project / "sample.txt").read_bytes() == b"base\n"
        status, changes = http(base, "/api/git/status?" + urlencode({"project": str(one)}))
        assert status == 200 and changes["branch"] == git(one, "branch", "--show-current"), changes
        assert [change["path"] for change in changes["changes"]] == ["sample.txt"]
        status, file = http(base, "/api/workspace/file?" + urlencode({"project": str(two), "path": "sample.txt"}))
        assert status == 200 and file["content"] == "two\n", file

        account, grant = uuid4().hex, uuid4().hex * 2
        with closing(sqlite3.connect(state / "workbench.sqlite")) as db:
            db.execute("""INSERT INTO windows(id,name,engine,topic_id,project,grant_hash,online)
                       VALUES(?,'Work','codex',?,?,?,1)""",
                       (account, topic["id"], str(one), hashlib.sha256(grant.encode()).hexdigest().upper()))
            db.commit()
        assert str(one) not in http(base, "/api/state")[1]["projects"]
        route = "/api/topics/" + topic["id"] + "/chat"
        result = http(base, route, {"text": "Please restart the workbench", "targets": [account]}, **view)
        assert result[0] == 200, result
        post = next(item for item in http(base, route)[1] if item["id"] == result[1]["id"])
        request = {"action": "restart", "messageId": post["receipts"][0]["id"]}
        headers = {"Authorization": "Bearer " + grant}
        first = http(base, "/api/updates/agent", request, **headers)
        assert first[0] == 200 and first[1]["status"] == "awaiting_user", first
        assert http(base, "/api/updates/agent", request, **headers) == first
        card = next(item for item in http(base, route)[1] if item["id"] == post["id"])["authorizations"][0]
        assert card["id"] == first[1]["id"]
        endpoint = "/api/updates/authorizations/" + card["id"]
        assert http(base, endpoint, {"decision": "once"})[0] == 403
        assert http(base, endpoint, {"decision": "reject"}, **view)[1]["status"] == "rejected"
        assert http(base, endpoint, {"decision": "once"}, **view)[1]["status"] == "rejected"
    print("PASS worktree isolation, file and Git endpoints, original-chat approval, deduplication and rejection")


if __name__ == "__main__":
    executable = Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(dir=Path.cwd() / "bin", prefix="ff-workspace-check-") as case:
        verify(executable, Path(case))
