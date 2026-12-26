"""Exercise the live host through both stdio MCP and the agent CLI, using only temporary files."""
from contextlib import closing
from datetime import datetime
import json
import os
from pathlib import Path
import re
import sqlite3
import subprocess
from urllib.parse import urlsplit


def verify_records(exe, root, url, directory, index, member, leader, outsider, cli, selector):
    args = dict(title="库表 / 核对:交接?", content="隔离建档验证", keywords=["交接"], theme="建档",
                taskId="5b4b2345", replyTo="b623cd1f", status="done")
    with subprocess.Popen([*(["dotnet",exe] if exe.suffix==".dll" else [exe]), "workbench-mcp", root, "--notify-port", str(urlsplit(url).port)],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf8",
                          env=dict(os.environ, FF_P0_WINDOW_GRANT=member)) as process:
        def rpc(name, **fields):
            request = dict(jsonrpc="2.0", id=1, method="tools/call", params=dict(name=name, arguments=fields))
            process.stdin.write(json.dumps(request)+"\n")
            process.stdin.flush()
            return json.loads(process.stdout.readline())["result"]

        def tool(command, **fields):
            result = rpc("collab_call", command=command, args=fields)
            assert not result.get("isError"), result
            return json.loads(result["content"][0]["text"])

        help_text = rpc("collab_help", command="kb-create-record")["content"][0]["text"]
        assert json.loads(help_text)["inputSchema"]["required"] == ["title", "content"]
        fields=json.loads(help_text)["inputSchema"]["properties"]
        assert "rules" in fields["kind"]["enum"] and "domain" in fields
        assert "includeArchived" in json.loads(rpc("collab_help",command="kb-search")["content"][0]["text"])["inputSchema"]["properties"]
        for extra in [dict(kind="rules"),dict(kind="rules",scope="agent"),dict(kind="chains",scope="topic"),
                      dict(domain="../bad"),dict(domain="abc/xyz"),dict(domain="a"*33),dict(domain="CON"),dict(kind="unknown"),
                      dict(path="../escape.md"), dict(created="today"), dict(scope="project"),
                      dict(topicId="other"), dict(agentId=leader), dict(content="---\nid: bad\n---\nx")]:
            assert rpc("collab_call", command="kb_create_record", args=args | extra)["isError"]
        created = [tool("kb_create_record", **args) for _ in range(5)]
        for item in created:
            assert set(item)=={"id","path","version","created"}, item
            assert re.fullmatch("[0-7][0-9A-HJKMNP-TV-Z]{25}",item["id"])
            assert re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z",item["created"])
            prefix = datetime.fromisoformat(item["created"].replace("Z","+00:00")).astimezone().strftime("%Y-%m-%d-%H%M%S")
            assert re.fullmatch(r"topics/[^/]+/records/成员-"+member[:6]+"/"+prefix+"-库表-核对-交接(-"+item["id"][-4:]+")?.md",item["path"]), item
        assert len(set(r["path"] for r in created))==5
        assert any(r["path"].endswith("-"+r["id"][-4:]+".md") for r in created)
        assert [r["id"] for r in created]==sorted(set(r["id"] for r in created))
        recent = tool("kb_search", **selector, theme="建档")
        assert [r["path"] for r in recent]==[r["path"] for r in reversed(created)]
        process.stdin.close()
        assert process.wait(timeout=8)==0

    first=created[0]
    path=first["path"]
    sent=cli(member,"send_to_agent",target=leader,message="请复核",document=".ff-acp-knowledge/"+path)
    assert sent["id"]
    doc=cli(member,"kb_read",path=path)
    meta=doc["frontmatter"]
    assert meta["created"]==meta["updated"]==first["created"]
    assert meta["scope"]=="topic" and meta["owner"]=="@成员" and meta["id"]==first["id"]
    assert all(key+":" in doc["content"] for key in ["task_id","reply_to","created","updated","id","scope","owner"])
    updated=cli(member,"kb_write",scope="topic",path=path,expectedVersion=first["version"],
                content="---\nid: wrong\ncreated: 1999-01-01\n---\n第二次")
    now=updated["frontmatter"]
    assert now["updated"]>meta["updated"] and updated["version"]!=first["version"]
    assert all(meta[key]==now[key] for key in ("created","id","taskId","replyTo"))
    assert cli(member,"kb_search",**selector,theme="建档")[-1]["path"]==path
    cli(outsider,"kb_read",True,path=path)
    cli(member,"kb_create_record",True,**args,path="../../outside.md")
    cli(member,"kb_create_record",True,**args,scope="project")
    for who,scope,start in [(leader,"project","project/"),(member,"agent","agents/成员-"+member[:6]+"/"),
                            (leader,"topic","topics/")]:
        row=cli(who,"kb_create_record",scope=scope,**args)
        assert row["path"].startswith(start)
        if scope=="topic":
            assert "/records/组长-"+leader[:6]+"/" in row["path"]
            cli(member,"kb_write",True,scope="topic",path=row["path"],content="不能代写",expectedVersion=row["version"])
        assert any(hit["path"]==row["path"] for hit in cli(who,"kb_search",scope=scope,query="隔离建档验证"))

    for kind in ["rules","chains","pitfalls","decisions"]:
        item=cli(leader,"kb_create_record",kind=kind,domain="知识库",title="验收",content="scope fixture")
        assert item["path"].startswith("project/"+kind+"/") and "知识库" in item["path"]
        assert cli(member,"kb_read",path=item["path"])["version"]==item["version"]
    item=cli(member,"kb_create_record",kind="handoff",domain="Portal_2",title="交接",content="archivefixture")
    assert "/records/成员-"+member[:6]+"/" in item["path"] and "-handoff-Portal_2-交接.md" in item["path"]
    history=cli(member,"kb_create_record",title="已结",content="archivefixture",status="archived")
    assert [x["path"] for x in cli(member,"kb_search",**selector,query="archivefixture",limit=1)]==[item["path"]]
    assert len(cli(member,"kb_search",**selector,query="archivefixture",includeArchived=True))==2
    assert not cli(outsider,"kb_search",query="archivefixture",includeArchived=True)
    cli(outsider,"kb_search",True,**selector,includeArchived=True)
    assert cli(member,"kb_read",path=history["path"])["version"]==history["version"]
    print("PASS kind and domain validation, project leader, archived records and outsider isolation")
    legacy=Path(path).with_name("old.md").as_posix()
    original=b"---\nid: old-id\nupdated: 2020-12-01\n---\nhistorical"
    (directory/legacy).write_bytes(original)
    plain=Path(legacy).with_name("without-meta.md").as_posix()
    (directory/plain).write_text("plain",encoding="utf8")
    bare=cli(member,"kb_read",path=plain)["frontmatter"]
    assert bare["created"]==bare["updated"] and bare["created"].endswith("Z")
    assert (directory/plain).read_bytes()==b"plain"
    old=cli(member,"kb_read",path=legacy)["frontmatter"]
    assert old["id"]=="old-id" and old["created"]==old["updated"]=="2020-12-01T00:00:00.000Z"
    with closing(sqlite3.connect(index)) as db:
        for col in ["created_at","document_id"]:
            db.execute("ALTER TABLE documents DROP COLUMN "+col)
        db.commit()
    assert cli(member,"kb_search",**selector)[-1]["path"]==legacy
    assert (directory/legacy).read_bytes()==original
    print("PASS real MCP help/create/search, CLI create/update, same-second suffix, legacy index, scope checks")
