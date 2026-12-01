"""Exercise the workbench UI in an isolated browser and instance."""
from contextlib import closing
from pathlib import Path
import json
import os
import sqlite3
import subprocess
import sys
import tempfile

from check_group_chat import agent, host, http, new_id


def check(exe, case):
    project = case / "fixture-project"
    (project / "docs").mkdir(parents=True)
    (project / "docs" / "plan.md").write_text("# Local file tree fixture\n", encoding="utf-8")
    subprocess.run(["git", "init", "--quiet", str(project)], check=True)

    root = case / "state"
    with host(exe, root, project) as base, closing(sqlite3.connect(root / "workbench.sqlite")) as db:
        groups = []
        for name in ["产品联调", "协作方", "借调方"]:
            status, group = http(base, "/api/topics", {"name": name, "project": str(project)})
            assert status == 200, group
            groups.append(group["id"])
        topic, partner, loan = groups
        grants = dict(agent(db, topic, project, name) for name in
                      ("协调 Agent", "实现 Agent", "备用 Agent", "权限 Agent", "审核 Agent", "交付 Agent"))
        members = list(grants)
        collaborator, _ = agent(db, partner, project, "协作组成员")
        borrowed, _ = agent(db, loan, project, "借调 Agent")
        for group, owner in [(topic, members[0]), (partner, collaborator), (loan, borrowed)]:
            db.execute("UPDATE topics SET leader_window_id=? WHERE id=?", (owner, group))
        db.execute("""INSERT INTO team_proposals(id,topic_id,leader_window_id,leader_name,summary,members,status)
                      VALUES(?,?,?,'协作组成员','其他小组的待审提案',?,'pending')""",
                   (new_id(), partner, collaborator, json.dumps([{"Name":"规划 Agent","Role":"规划","TaskSummary":"验证待审入口"}])))

        def link(other, local, peer, mode):
            pairs = sorted([(topic, local), (other, peer)])
            db.execute("""INSERT INTO chat_group_link(first,second,first_members,second_members,first_mode,second_mode)
                          VALUES(?,?,?,?,?,?)""", (pairs[0][0], pairs[1][0], json.dumps(pairs[0][1]), json.dumps(pairs[1][1]), mode, mode))

        link(partner, members, [collaborator], "all")
        link(loan, [members[0]], [borrowed], "selected")
        remote, node, grant, contact = (new_id() for _ in range(4))
        db.execute("INSERT INTO fed_share VALUES(?,?,'read_only')", (members[0], new_id()))
        db.execute("""INSERT INTO fed_grant(id,window_id,node,name,ip,purpose,status,claim_hash)
                      VALUES(?,?,?,'远程节点','127.0.0.1','fixture','approved',?)""", (grant, members[0], node, new_id()))
        db.execute("""INSERT INTO fed_return_contact(id,grant_id,key,name,online,sender)
                      VALUES(?,?,?,'协作联系人',0,?)""", (contact, grant, new_id(), new_id()))
        db.execute("""INSERT INTO fed_remote(id,window_id,endpoint,pin,provider,claim,purpose,name,agent,status)
                      VALUES(?,?,'https://127.0.0.1:1',?,?,?,'fixture','远程节点','外部 Agent','approved')""",
                   (remote, new_id(), "a"*64, node, new_id()))
        db.execute("INSERT INTO fed_remote_topic VALUES(?,?)", (remote, topic))
        db.commit()
        for text in ("请实现工位总览和终端聚焦，保留正在运行的会话。",
                     "分别核对暗色与浅色主题。权限待处理的工位可以直接打开。",
                     "验证完毕后，把双主题截图和运行结果发到这里。"):
            status, post = http(base, f"/api/topics/{topic}/chat", {"text":text, "targets":[]})
            assert status == 200, post
        subprocess.run(["node", Path(__file__).with_suffix(".cjs"), base, topic, *members], check=True, timeout=115,
                       env={**os.environ, "FF_PRODUCTIZATION_FIXTURE": str(project),
                            "FF_PRODUCTIZATION_HOST": str(exe), "FF_PRODUCTIZATION_GRANTS": json.dumps(grants),
                            "FF_PRODUCTIZATION_STATE": str(root / "workbench.sqlite"), "FF_PRODUCTIZATION_PYTHON": sys.executable})


if __name__ == "__main__":
    exe = Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(dir=exe.parent, prefix="p21-productization-") as case:
        check(exe, Path(case))
