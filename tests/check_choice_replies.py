"""Real isolated choice approvals and group replies. No vendor CLI or workbench state required."""
from contextlib import closing
from pathlib import Path
import os
import sqlite3
import subprocess
import sys
import tempfile
from check_group_chat import agent, host, http


def verify(exe, shots):
    with tempfile.TemporaryDirectory(prefix="ff-choice-") as td:
        root = Path(td).resolve()
        project, state = root/"demo", root/"state"
        project.mkdir()
        os.environ["LOCALAPPDATA"] = str(root/"local")
        with host(exe,state,project,startup_timeout=50) as base, closing(sqlite3.connect(state/"workbench.sqlite")) as db:
            topic = http(base,"/api/topics",{"name":"产品开发","project":str(project)})[1]["id"]
            sender, grant = agent(db,topic,project,"方案助手")
            db.commit()

            def card(title,choice=True):
                request = dict(kind="approval",title=title,summary="请确认本次数据核对范围")
                if choice:
                    request["choices"] = [{"id":"first","label":"只看本周"},{"id":"second","label":"核对本月"}]
                code, result = http(base,"/api/agent/commands/request_user_confirmation",request,
                                    **{"X-FF-Window-Grant":grant})
                assert code==200,result
                return result["id"]

            ids=[card("核对范围"),card("已取消的需求"),card("普通确认",False)]
            shots.mkdir(exist_ok=True,parents=True)
            for width in [1440,390]:
                subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,topic,*ids,str(width),shots],check=True,timeout=160)
                for ident in ids:
                    if width==390 and ident!=ids[2]:
                        continue
                    assert db.execute("SELECT status FROM user_confirmations WHERE id=?",(ident,)).fetchone()[0]=="pending"
            posts=db.execute("SELECT id,body FROM chat_post WHERE reply_to=?",(ids[0],)).fetchall()
            assert len(posts)==1 and "保留草稿" in posts[0][1], posts
            assert db.execute("SELECT target FROM chat_delivery WHERE post=?",(posts[0][0],)).fetchall()==[(sender,)]
            assert db.execute("SELECT count(*) FROM inbox WHERE target=?",(sender,)).fetchone()[0]==2
            print("PASS one quoted custom reply, one close receipt, no other action")


if __name__=="__main__":
    for name in list(os.environ):
        if name.startswith("FF_"):
            del os.environ[name]
    verify(Path(sys.argv[1]).resolve(),Path(sys.argv[2]).resolve())
