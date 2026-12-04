"""Exercise the responsive workbench in Chromium against an isolated HTTP host."""
from contextlib import closing
from pathlib import Path
import json
import sqlite3
import subprocess
import sys
import tempfile

from check_group_chat import agent
from check_workbench import host, http


def check(executable, screenshots, case):
    project = case / "协作工作台手机端回归与较长项目名验证自动化环境与测试数据验收样例"
    project.mkdir()
    root = case / "state"
    with host(executable, root, project) as base, closing(sqlite3.connect(root / "workbench.sqlite")) as db:
        def topic(name):
            status, data = http(base, "/api/topics", {"name":name, "project":str(project)})
            assert status == 200, data
            return data["id"]

        active = topic("手机端 UI 验收")
        other = topic("视觉验收与发布准备")
        archived = topic("已归档的交接记录")
        db.execute("UPDATE topics SET status='finished' WHERE id=?", (archived,))
        window, grant = agent(db, active, project, "负责平台适配的全栈开发 Agent")
        leader, _ = agent(db, active, project, "离线组长")
        recipient, _ = agent(db, other, project, "视觉验收 Agent")
        db.execute("UPDATE topics SET leader_window_id=? WHERE id=?", (leader, active))
        db.execute("""INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id)
                      VALUES('aabbccdd000000000000000000000000',?,?, 'Fixture','待处理消息','[]',0,'pending',?)""",
                   (window,recipient,other))
        db.execute("UPDATE windows SET model=? WHERE id=?", ("gpt-6.2-astra-long-model-with-sustained-reasoning",window))
        db.commit()
        for text in ("用手机检查群聊、小组列表与设置页面。",
                     "这条消息来自工作台用户。复制操作应和发送者及时间排在同一行。"):
            assert http(base, f"/api/topics/{active}/chat", {"text":text,"targets":[]})[0] == 200
        status, decision = http(base, "/api/agent/commands/request_user_confirmation", {
            "kind":"approval","title":"确认试用范围","summary":"请选择此次试用的范围。",
            "fields":[{"label":"构建","value":"stage-two","code":True}],
            "choices":[{"id":"local","label":"本机试用","style":"primary"},{"id":"skip","label":"稍后决定"}]
        }, **{"X-FF-Window-Grant":grant})
        assert status == 200, decision
        screenshots.mkdir(parents=True,exist_ok=True)
        subprocess.run(["node", Path(__file__).with_suffix(".cjs")],
                       input=json.dumps(dict(base=base, topic=active, window=window, decision=decision["id"], screenshots=str(screenshots))),
                       encoding="utf-8", check=True, timeout=200)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-mobile-workbench-") as directory:
        check(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve(), Path(directory).resolve())
