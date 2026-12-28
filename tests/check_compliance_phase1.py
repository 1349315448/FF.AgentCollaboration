"""Regression and counter-example checks for Phase 1 compliance guards."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from hashlib import sha256
from pathlib import Path
import json
import os
import sqlite3
import subprocess
import sys
import tempfile

from check_workbench import host, http, new_id


def verify_manifest_notes(repo_root: Path):
    manifest = repo_root / "plugins" / "workbench-release" / "mcp" / "manifest.mjs"
    stdio = repo_root / "plugins" / "shared" / "stdio.mjs"
    script = f"""
import assert from 'node:assert/strict';
import {{ copyFileSync, mkdirSync, mkdtempSync, writeFileSync, rmSync }} from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {{ pathToFileURL }} from 'node:url';
const root = mkdtempSync(path.join(os.tmpdir(), 'ff-notes-'));
const modDir = path.join(root, 'mcp');
const out = path.join(root, 'output');
mkdirSync(modDir);
mkdirSync(out);
copyFileSync({json.dumps(str(manifest))}, path.join(modDir, 'manifest.mjs'));
copyFileSync({json.dumps(str(stdio))}, path.join(modDir, 'stdio.mjs'));
for (const rid of ['win-x64', 'linux-x64', 'linux-arm64']) {{
  const name = 'FF.AgentCollaboration-' + rid + (rid === 'win-x64' ? '.zip' : '.tar.gz');
  writeFileSync(path.join(out, name), 'dummy');
}}
process.chdir(root);
process.env.RELEASE_REPO = 'owner/repo';
process.env.PLATFORMS = 'win-x64,linux-x64,linux-arm64';
const {{ prepare }} = await import(pathToFileURL(path.join(modDir, 'manifest.mjs')).href);
try {{
  for (const [label, notes, ok] of [
    ['single han', '改', false],
    ['english only', 'fix timeout bug', false],
    ['leading space', ' 修复问题', false],
    ['control char', '修复\\n问题', false],
    ['1001 chars', '修'.repeat(1001), false],
    ['c1 control U+0081', '修复\u0081问题', false],
    ['leading BOM', '\ufeff修复问题', false],
    ['two ext-A han', '\u3400\u3401', true],
    ['two han with ascii', '修复 bug', true],
    ['exact 1000 chars', '修'.repeat(1000), true],
  ]) {{
    if (ok) {{
      const res = await prepare({{ directory: 'output', version: '1.2.3', notes }});
      assert.equal(res.version, '1.2.3', label);
    }} else {{
      await assert.rejects(() => prepare({{ directory: 'output', version: '1.2.3', notes }}), /RELEASE_NOTES_INVALID/, label);
    }}
  }}
  console.log('manifest-notes-ok');
}} finally {{
  process.chdir(os.tmpdir());
  rmSync(root, {{ recursive: true, force: true }});
}}
"""
    result = subprocess.run(["node", "--input-type=module", "-e", script], capture_output=True, encoding="utf-8", timeout=20)
    assert result.returncode == 0, (result.stdout, result.stderr)
    assert "manifest-notes-ok" in result.stdout


def verify(executable, case):
    repo_root = Path(__file__).resolve().parents[1]
    verify_manifest_notes(repo_root)

    project = case / "project"
    output = project / "output"
    output.mkdir(parents=True)
    root = case / "state"
    # Runtime-assembled synthetic tokens so the test file itself contains no literal secret pattern.
    fake_gh = "gh" + "p_" + "A" * 36
    fake_sk = "s" + "k-" + "B" * 32
    fake_pem = "-----BEGIN " + "RSA PRIVATE KEY-----"

    with host(executable, root, project) as base, closing(sqlite3.connect(root / "workbench.sqlite")) as db:
        def api(route, body=None, status=200, **headers):
            code, data = http(base, "/api/" + route, body, timeout=15, **headers)
            assert code == status, (route, code, data)
            return data

        topic = api("topics", {"name": "compliance", "project": str(project)})["id"]
        route = f"topics/{topic}"
        agents = {"sender": new_id(), "receiver": new_id()}
        for name, window in agents.items():
            db.execute(
                """INSERT INTO windows(id,name,engine,project,topic_id,grant_hash,online,active_terminal_mode)
                   VALUES(?,?,'codex',?,?,?,1,'platform')""",
                (window, name, str(project), topic, sha256(name.encode()).hexdigest().upper()),
            )
        db.commit()

        def cmd(name, command, body, status=200):
            return api("agent/commands/" + command, body, status, **{"X-FF-Window-Grant": name})

        # 1. Message hygiene warning vs real blocker vs normal prose mentioning token
        ack = cmd("sender", "send_to_agent", {"target": agents["receiver"], "message": "收到", "supersedePrevious": False})
        assert "warning" in ack and "MSG_NOISE_WARN" in ack["warning"], ack

        blocker = cmd("sender", "send_to_agent", {"target": agents["receiver"], "message": "缺签名", "supersedePrevious": False})
        assert "warning" not in blocker, blocker

        prose = cmd("sender", "send_to_agent", {"target": agents["receiver"], "message": "请检查 token 过期时间字段说明", "supersedePrevious": False})
        assert "warning" not in prose, prose

        # 1b. Plaintext secret blocked on send_to_agent (incl. CJK-adjacent & autoReturnHint & legacy resend) & never echoed
        for secret in (fake_gh, fake_sk, fake_pem):
            err = cmd("sender", "send_to_agent", {"target": agents["receiver"], "message": f"泄露{secret}测试", "supersedePrevious": False}, status=400)
            msg = err.get("error", "")
            assert "SECRET_DETECTED" in msg and secret not in msg, err

        hint_err = cmd("sender", "send_to_agent", {"target": agents["receiver"], "message": "普通正文", "autoReturnHint": f"请用{fake_gh}回传", "supersedePrevious": False}, status=400)
        assert "SECRET_DETECTED" in hint_err.get("error", "") and fake_gh not in hint_err.get("error", ""), hint_err

        legacy_id = new_id()
        db.execute(
            "INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,created_at,wake_requested) VALUES(?,?,?,'sender',?,'[]',0,'delivered',?,CURRENT_TIMESTAMP,0)",
            (legacy_id, agents["sender"], agents["receiver"], f"历史泄露{fake_sk}记录", topic),
        )
        db.commit()
        resend_err = cmd("sender", "send_to_agent", {"resend": legacy_id}, status=400)
        assert "SECRET_DETECTED" in resend_err.get("error", "") and fake_sk not in resend_err.get("error", ""), resend_err

        # Managed spilled long-message resend MUST inspect the full document body, not just the clean 220-char summary
        long_id = new_id()
        topic_folder = db.execute("SELECT folder FROM topics WHERE id=?", (topic,)).fetchone()[0]
        handoffs_dir = Path(topic_folder) / "handoffs"
        handoffs_dir.mkdir(parents=True, exist_ok=True)
        (handoffs_dir / f"{long_id}.md").write_text("无敏感前缀 " + "x" * 2200 + f"\n泄露{fake_gh}结尾", encoding="utf-8")
        db.execute(
            "INSERT INTO inbox(id,source,target,sender,text,files,document,document_ref,state,topic_id,created_at,wake_requested) VALUES(?,?,?,'sender',?,'[]',1,?,'delivered',?,CURRENT_TIMESTAMP,0)",
            (long_id, agents["sender"], agents["receiver"], "无敏感摘要", str(handoffs_dir / f"{long_id}.md"), topic),
        )
        db.commit()
        long_resend_err = cmd("sender", "send_to_agent", {"resend": long_id}, status=400)
        assert "SECRET_DETECTED" in long_resend_err.get("error", "") and fake_gh not in long_resend_err.get("error", ""), long_resend_err

        # Cross-end auto-spilled handoff.md resend MUST inspect full content and MUST NOT supersede pending items on rejection
        db.execute("UPDATE topics SET leader_window_id=? WHERE id=?", (agents["sender"], topic))
        remote_id, peer_old, peer_pending = new_id(), new_id(), new_id()
        db.execute("INSERT INTO fed_remote(id,window_id,endpoint,pin,provider,claim,purpose,name,agent,status) VALUES(?,?, 'https://127.0.0.1:9','pin','mock','claim','test','node','remote','approved')",
                   (remote_id, agents["sender"]))
        peer_full = ("正常前缀 " + "y" * 2200 + f"\n泄露{fake_sk}尾部").encode("utf-8")
        db.execute("INSERT INTO fed_outbox(id,remote,window_id,body,name,content,state,expects_reply,created) VALUES(?,?,?,?, 'handoff.md',?,'accepted',0,0)",
                   (peer_old, remote_id, agents["sender"], "无敏感摘要…", peer_full))
        db.execute("INSERT INTO fed_outbox(id,remote,window_id,body,state,expects_reply,created) VALUES(?,?,?,?, 'pending',0,0)",
                   (peer_pending, remote_id, agents["sender"], "正常待发"))
        db.commit()
        peer_err = cmd("sender", "send_to_agent", {"resend": peer_old, "supersedePrevious": True}, status=400)
        assert "SECRET_DETECTED" in peer_err.get("error", "") and fake_sk not in peer_err.get("error", ""), peer_err
        assert db.execute("SELECT state FROM fed_outbox WHERE id=?", (peer_pending,)).fetchone()[0] == "pending"
        assert db.execute("SELECT count(*) FROM fed_outbox WHERE remote=?", (remote_id,)).fetchone()[0] == 2

        # release_sign metadata (version, keyName) MUST reject plaintext secrets
        for field in ("version", "keyName"):
            sig_err = cmd("sender", "request_user_confirmation", {
                "kind": "release_sign", "title": "发布签名", "summary": "测试元数据密钥拦截",
                "payloadPath": "output/dummy.zip", "expectedSha256": "A" * 64,
                field: f"val_{fake_gh}",
            }, status=400)
            assert "SECRET_DETECTED" in sig_err.get("error", "") and fake_gh not in sig_err.get("error", ""), (field, sig_err)

        # Group/broadcast noise warning (non-blocking)
        grp_ack = cmd("sender", "send_to_agent", {"targets": [agents["receiver"]], "message": "收到"})
        assert "warning" in grp_ack and "MSG_NOISE_WARN" in grp_ack["warning"], grp_ack

        # 1c. Plaintext secret blocked on notify_user_email (incl. dedupeKey) & dual event binding check
        err = cmd("sender", "notify_user_email", {"kind": "blocked", "title": "测试", "summary": f"key={fake_gh}"}, status=400)
        assert "SECRET_DETECTED" in err.get("error", "") and fake_gh not in err.get("error", ""), err

        err = cmd("sender", "notify_user_email", {"kind": "blocked", "title": "测试", "summary": "无敏感正文", "dedupeKey": fake_sk}, status=400)
        assert "SECRET_DETECTED" in err.get("error", "") and fake_sk not in err.get("error", ""), err

        internal_id = ack["id"]
        err = cmd("sender", "notify_user_email", {"kind": "task_completed", "title": "完成", "summary": "测试", "taskId": internal_id[:8]}, status=403)
        assert "EMAIL_INTERNAL_PROGRESS_BLOCKED" in err.get("error", ""), err

        err = cmd("sender", "notify_user_email", {"kind": "task_completed", "title": "完成", "summary": "测试", "dedupeKey": internal_id}, status=403)
        assert "EMAIL_INTERNAL_PROGRESS_BLOCKED" in err.get("error", ""), err

        api(route + "/chat", {"text": "用户委托任务", "targets": [agents["receiver"]]})
        user_task_id = db.execute("SELECT id FROM inbox WHERE source='workbench-user'").fetchone()[0]
        # Valid user taskId + internal agent dedupeKey MUST still be blocked
        both_err = cmd("sender", "notify_user_email", {"kind": "task_completed", "title": "完成", "summary": "偷渡", "taskId": user_task_id[:8], "dedupeKey": internal_id}, status=403)
        assert "EMAIL_INTERNAL_PROGRESS_BLOCKED" in both_err.get("error", ""), both_err
        ok_mail = cmd("sender", "notify_user_email", {"kind": "task_completed", "title": "完成", "summary": "用户任务已交付", "taskId": user_task_id[:8]})
        assert ok_mail == {"sent": False, "reason": "not_configured"}, ok_mail

        # 2. Structured 4-element card errors (choices[1].label overlong)
        err = cmd("sender", "request_user_confirmation", {
            "kind": "approval",
            "title": "请选择方案",
            "summary": "测试超长选项报错",
            "choices": [
                {"id": "opt_a", "label": "短标签"},
                {"id": "opt_b", "label": "这是一个超过二十四个字符限制的非常非常非常长的选项标签"},
            ],
        }, status=400)
        text = err.get("error", "")
        assert "CARD_LABEL_LIMIT" in text and "choices[1].label" in text and "/24" in text and "未建卡" in text, text

        # 2b. Secret blocked inside ALL card fields (incl. duplicate choice ID no-echo, whitespace requestId)
        err = cmd("sender", "request_user_confirmation", {
            "kind": "approval",
            "title": "含密钥卡片",
            "summary": f"请核对 {fake_sk}",
        }, status=400)
        assert "SECRET_DETECTED" in err.get("error", "") and fake_sk not in err.get("error", ""), err

        dup_err = cmd("sender", "request_user_confirmation", {
            "kind": "approval", "title": "重复选项测试", "summary": "不应回显 ID",
            "choices": [{"id": "unique_marker_id", "label": "甲"}, {"id": "unique_marker_id", "label": "乙"}],
        }, status=400)
        assert "CARD_CHOICE_ID_DUPLICATE" in dup_err.get("error", "") and "unique_marker_id" not in dup_err.get("error", ""), dup_err

        ws_err = cmd("sender", "request_user_confirmation", {
            "kind": "approval", "title": "空白请求号", "summary": "应拒绝", "requestId": "   ",
        }, status=400)
        assert "CARD_REQUEST_ID_INVALID" in ws_err.get("error", ""), ws_err

        sched_err = cmd("sender", "request_user_confirmation", {
            "kind": "schedule_create", "title": "定时任务", "summary": "测试",
            "schedule": {"name": "提醒", "target": agents["receiver"], "kind": "once", "delaySeconds": 60, "message": f"带{fake_gh}派单"},
        }, status=400)
        assert "SECRET_DETECTED" in sched_err.get("error", "") and fake_gh not in sched_err.get("error", ""), sched_err

        sec_err = cmd("sender", "request_user_confirmation", {
            "kind": "secret_create", "title": "新建变量", "summary": f"误填{fake_sk}", "secretName": "DEMO_KEY", "secretScope": "project", "secretKind": "text",
        }, status=400)
        assert "SECRET_DETECTED" in sec_err.get("error", "") and fake_sk not in sec_err.get("error", ""), sec_err

        # 2c. Idempotency: same requestId + same payload returns original card; concurrent double-click creates 1 card; diff payload returns 409
        payload = {"kind": "approval", "title": "幂等测试", "summary": "同一请求", "requestId": "req_idem_01"}
        with ThreadPoolExecutor(max_workers=2) as pool:
            f1 = pool.submit(cmd, "sender", "request_user_confirmation", payload)
            f2 = pool.submit(cmd, "sender", "request_user_confirmation", payload)
            r1, r2 = f1.result(), f2.result()
        assert r1["id"] == r2["id"], (r1, r2)
        assert sorted([bool(r1.get("reused")), bool(r2.get("reused"))]) == [False, True], (r1, r2)

        count = db.execute("SELECT count(*) FROM user_confirmations WHERE topic=? AND request LIKE '%req_idem_01%'", (topic,)).fetchone()[0]
        assert count == 1, count

        conflict = cmd("sender", "request_user_confirmation", {**payload, "summary": "篡改后的内容"}, status=409)
        assert "CARD_REQUEST_ID_CONFLICT" in conflict.get("error", "") and "未建卡" in conflict.get("error", ""), conflict

        # 2d. Different requestId with SAME title MUST NOT merge by title
        other = cmd("sender", "request_user_confirmation", {**payload, "requestId": "req_idem_02"})
        assert other["id"] != r1["id"], (other, r1)

        # 2e. local_command allows bare PEM header reference (e.g. grep/redaction script) but blocks real PEM body
        bare = cmd("sender", "request_user_confirmation", {
            "kind": "local_command", "title": "日志检测命令", "summary": "检查是否存在私钥头",
            "command": f"Write-Output '{fake_pem}'",
        })
        assert bare["status"] == "pending", bare
        real_body = fake_pem + "\n" + "M" * 48
        blocked_body = cmd("sender", "request_user_confirmation", {
            "kind": "local_command", "title": "真实私钥命令", "summary": "应被拦截",
            "command": f"echo '{real_body}'",
        }, status=400)
        assert "SECRET_DETECTED" in blocked_body.get("error", "") and "M" * 48 not in blocked_body.get("error", ""), blocked_body


if __name__ == "__main__":
    exe = sys.argv[1]
    with tempfile.TemporaryDirectory(prefix="ff-compliance-p1-") as tmp:
        verify(exe, Path(tmp))
    print("compliance-phase1 PASS")
