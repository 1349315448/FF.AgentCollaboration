"""Browser exercises with the existing fake ASR and intent endpoints."""
import subprocess,sys
from pathlib import Path
from check_voice_live import tool

def verify(base,out,server,answers,db,requests):
    def edit(**kw):return tool("prepare_message",**kw)
    draft="之前的优化能解决这两个问题吗"
    add="先复查，不要发布"
    last="只做测试，别上线"
    widths=sys.argv[4:] or ["390-light","1440-dark","1040-light","390-dark","1440-light","1040-dark"]
    for size in widths:
        deep=size in ("390-light","1440-dark")
        answers.extend([edit(op="write",pn="公司项目",mn="CTO助理"),edit(op="write",b=draft),edit(op="append",b=add)])
        server.finals.extend(["问一下，"+draft,"再加一句，"+add])
        if deep:
            server.finals.extend(["他在线吗","补一句，"+last])
            answers.extend([tool("map_agents",mn="他"),dict(content="当前离线"),edit(op="remove_last"),edit(op="append",b=last)])
    subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,str(out),*widths],check=True,timeout=360)
    assert not answers and not server.finals,(len(answers),len(server.finals))
    assert db.execute("select count(*) from inbox").fetchone()[0]==0
    rows=str(db.execute("select * from voice_audit").fetchall())
    assert "voice_step" in rows and add not in rows and draft not in rows
    assert not any(add in r["messages"][0]["content"] for r in requests)
    print("PASS no posts, no draft in prompt or logs")
