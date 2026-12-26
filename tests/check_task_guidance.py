"""Exercise bounded task guidance over the real platform, CLI and stdio MCP inbox."""
from contextlib import closing
import sqlite3
import sys
import tempfile
from pathlib import Path

from check_group_chat import agent, host, http
from check_knowledge import git, index_path, verify_index
from check_unattended_delivery import command


TAG = " | WORKBENCH_GUIDE: "


def verify(exe, case):
    project, other, runtime = (case / name for name in ("project", "other", "state"))
    for folder in (project, other):
        folder.mkdir()
        git(folder, "init", "-q")
    with host(exe, runtime, project, startup_timeout=40) as base, closing(sqlite3.connect(runtime / "workbench.sqlite")) as db:
        def api(route, body=None, method=None, expected=200, **headers):
            code, result = http(base, route, body, method, **headers)
            assert code == expected, (route, code, result)
            return result

        api("/api/knowledge/project", {"project": str(project), "mode": "local_only"}, "PUT")
        api("/api/project", {"path": str(other), "knowledgeMode": "local_only"}, "PUT")
        topics = [api("/api/topics", {"name": name, "project": str(path)})["id"]
                  for name, path in (("main", project), ("foreign", project), ("other", other))]
        platform, platform_grant = agent(db, topics[0], project, "platform")
        native, native_grant = agent(db, topics[0], project, "native")
        reader, reader_grant = agent(db, topics[0], project, "reader")
        foreign, foreign_grant = agent(db, topics[1], project, "foreign")
        _, other_grant = agent(db, topics[2], other, "other")
        db.execute("UPDATE windows SET active_terminal_mode='platform',auto_receive=1 WHERE id=?", (platform,))
        db.execute("UPDATE topics SET leader_window_id=? WHERE id=?", (platform, topics[0]))
        db.commit()

        def invoke(grant, name, args, expected=200):
            return api("/api/agent/commands/" + name, args, expected=expected, **{"X-FF-Window-Grant": grant})

        def note(grant, scope, path, title, content, **fields):
            return invoke(grant, "kb_write", dict(scope=scope, path=path, title=title, content=content, status="done", **fields))

        keyword = "guidefixture"
        indexed_paths = {note(platform_grant, "project", f"{index}.md", f"线索{index}", f"{keyword} evidence")['path']
                         for index in range(1, 5)}
        expected_paths = {hit['path'] for hit in invoke(platform_grant, "kb_search", {"query": keyword, "limit": 3})}
        hidden_topic = note(foreign_grant, "topic", "records/hidden.md", "topic-secret", f"{keyword} crossscope")
        hidden_project = note(other_grant, "topic", "records/hidden.md", "project-secret", f"{keyword} crossscope")
        hidden_agent = note(native_grant, "agent", "tasks/hidden.md", "personal-secret", "crossscope evidence")
        verify_index(index_path(project, runtime))

        def send(window, text, offer=None, source=None):
            post = api(f"/api/topics/{topics[0]}/chat", {"text": text, "targets": [window]})
            item = db.execute("SELECT id FROM chat_delivery WHERE post=?", (post['id'],)).fetchone()[0]
            db.execute("UPDATE inbox SET native_offer=?,native_offered_at=strftime('%s','now') WHERE id=?", (offer, item))
            if source:
                db.execute("UPDATE inbox SET source=? WHERE id=?", (source, item))
            db.commit()
            return item

        def receive(grant, **args):
            return api("/api/agent/commands/receive_message", args,
                       **{"X-FF-Window-Grant": grant, "X-FF-Platform-Terminal": "fixture-control"})

        def guidance(received):
            wire = received["message"]
            assert wire.count(TAG) == 1, wire
            guide = wire.split(TAG, 1)[1].split(" | ", 1)[0]
            assert len(TAG + guide) <= 200, guide
            return guide

        note(platform_grant,"project","archive/old.md","OldHidden","archiveguard")
        note(platform_grant,"project","history/ledger.md","OldLedger","archiveguard")
        marked=note(platform_grant,"project","stale-status.md","OldFlag","archiveguard")
        path=project/".ff-acp-knowledge"/marked["path"]
        path.write_text(path.read_text(encoding="utf8").replace("---","---\narchived: true",1),encoding="utf8")
        check=send(platform,"【排查】 archiveguard","manual")
        assert "历史线索" not in guidance(receive(platform_grant,messageId=check))
        print("PASS task guidance excludes archived and stale index entries")
        task = f"【排查】 {keyword}"
        msg = send(platform, task, "manual")
        assert receive(foreign_grant, messageId=msg) is None
        first = receive(platform_grant, messageId=msg)
        detail = guidance(first)
        assert first["text"] == task and "kind=ff-systematic-debugging,topic=root-cause-tracing" in detail
        assert all(path in detail for path in expected_paths) and detail.count("[done]") == 3, detail
        assert not any(path in detail for path in indexed_paths - expected_paths)
        assert hidden_topic['path'] not in detail and hidden_project['path'] not in detail
        db.execute("UPDATE inbox SET state='pending',native_offer='manual' WHERE id=?", (msg,))
        db.commit()
        assert TAG not in receive(platform_grant, messageId=msg)["message"]

        batch = [send(platform, "【审核】 变更 " + str(index), "batch-manual" if index == 0 else None) for index in range(3)]
        folded = receive(platform_grant, messageId=batch[0], batch=True)
        assert [item["id"] for item in folded["items"]] == batch, folded
        assert guidance(folded).count("topic=review-checklist") == 1
        assert all(TAG not in item["message"] for item in folded["items"])
        for label, hint in [("【评审】 登录改动", "topic=review-checklist"), ("请开发 页面", "kind=develop"), ("#插件 导入", "topic=plugins"),
                            ("发布：候选包", "topic=cards-and-workflows"), ("普通聊聊 【发布】", "kb_search"),
                            ("【未知专题】", "kb_search"), ("【密钥】 元数据", "topic=secrets")]:
            item = send(platform, label, "manual")
            assert hint in guidance(receive(platform_grant, messageId=item))

        # The native terminal receives the existing short pointer. Test its authorized claim via real stdio MCP.
        item = send(native, task, "pty-pointer")
        db.execute("UPDATE inbox SET state='delivery_uncertain' WHERE id=?", (item,))
        db.commit()
        claimed, _ = command(exe, runtime, base, native_grant, "receive_message", mcp=True, messageId=item)
        assert claimed["text"] == task and all(path in guidance(claimed) for path in expected_paths)
        db.execute("UPDATE inbox SET state='delivery_uncertain',native_offer='pty-pointer' WHERE id=?", (item,))
        db.commit()
        assert TAG not in command(exe, runtime, base, native_grant, "receive_message", messageId=item)[0]["message"]

        native_batch = [send(native, "【开发】 任务", "pty-pointer") for _ in range(2)]
        db.executemany("UPDATE inbox SET state='writing',delivery_batch=? WHERE id=?",
                       [(native_batch[0], item) for item in native_batch])
        db.commit()
        combined, _ = command(exe, runtime, base, native_grant, "receive_message", mcp=True, messageId=native_batch[0], batch=True)
        assert guidance(combined) == "read_development_skill(kind=develop)"
        assert [item['id'] for item in combined['items']] == native_batch

        for label in ("【修复】 crossscope", f"【修改】 {keyword}"):
            item = send(platform, label, "manual", source=foreign)
            guide = guidance(receive(platform_grant, messageId=item))
            assert "read_development_skill" in guide and "历史线索" not in guide
        item = send(platform, "【排查】 crossscope", "manual")
        guide = guidance(receive(platform_grant, messageId=item))
        assert "历史线索" not in guide and hidden_agent['path'] not in guide
        item = send(reader, task, "manual")
        db.execute("INSERT INTO settings(key,value) VALUES(?,'1')", ("peer_reader." + reader,))
        db.commit()
        assert TAG not in receive(reader_grant, messageId=item)["message"]
        invoke(reader_grant, "kb_search", {"query": keyword}, expected=403)

        record = note(platform_grant, "topic", "records/experience.md", "已验证小结", "现象与范围：夹具")
        request = dict(scope="topic", path=record['path'], content="现象与范围：夹具\n原因、处理、验证证据")
        invoke(platform_grant, "kb_write", request, expected=409)
        merged = invoke(platform_grant, "kb_write", dict(request, expectedVersion=record['version']))
        assert "验证证据" in merged['body'] and merged['version'] != record['version']
        invoke(platform_grant, "kb_write", dict(request, expectedVersion=record['version']), expected=409)

        # Corrupt only the disposable derived index. Automatic receipt should not rebuild or fail.
        index = index_path(project, runtime)
        index.write_bytes(b"broken disposable fixture index")
        item = send(platform, task, "manual")
        receipt = receive(platform_grant, messageId=item)
        assert receipt['text'] == task and "root-cause-tracing" in guidance(receipt) and "历史线索" not in guidance(receipt)
        assert index.read_bytes() == b"broken disposable fixture index"
        print("PASS platform/CLI/MCP guidance, batching and retry dedupe, FTS5 and fallback, permissions and version-checked merge")


if __name__ == "__main__":
    candidate, scratch = (Path(arg).resolve() for arg in sys.argv[1:3])
    with tempfile.TemporaryDirectory(prefix="ff-guidance-", dir=scratch) as location:
        verify(candidate, Path(location))
