"""Verify window envelopes and local approval cards on a temporary workbench."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from hashlib import sha256
from http.cookiejar import CookieJar
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlencode, urlsplit
from urllib.request import HTTPCookieProcessor, ProxyHandler, Request, build_opener
from base64 import b64encode
import json
import os
import socket
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import time

from check_workbench import host, http, new_id


def verify(executable, case, check_lan=False):
    project = case / "project"
    output = project / "output"
    output.mkdir(parents=True)
    (project / "docs").mkdir()
    (project / "docs" / "update-public.pem").write_text("not read until digest checks pass")
    payload = output / "payload.json"
    payload.write_text('{"version":"1.0.21"}', encoding="utf-8")
    outside = project / "outside.json"
    outside.write_bytes(payload.read_bytes())
    root = case / "state"
    lan_port = None
    if check_lan:
        with socket.socket() as available:
            available.bind(("", 0))
            lan_port = available.getsockname()[1]
    with host(executable, root, project, lan_http_port=lan_port) as base, closing(sqlite3.connect(root / "workbench.sqlite")) as db:
        def api(route, body=None, status=200, **headers):
            code, data = http(base, "/api/" + route, body, timeout=15, **headers)
            assert code == status, (route, code, data)
            return data
        topic = api("topics", {"name":"确认卡片", "project":str(project)})["id"]
        route = f"topics/{topic}"
        agents = {"sender":new_id(), "receiver":new_id()}
        for name, window in agents.items():
            db.execute("""INSERT INTO windows(id,name,engine,project,topic_id,grant_hash,online,active_terminal_mode)
                VALUES(?,?,'codex',?,?,?,1,'platform')""",
                (window,name,str(project),topic,sha256(name.encode()).hexdigest().upper()))
        db.commit()
        def cmd(name, command, body, status=200):
            return api("agent/commands/"+command, body,status, **{"X-FF-Window-Grant":name})
        def send(name, target, **options):
            return cmd(name,"send_to_agent",{"target":agents[target],"message":"test","supersedePrevious":False,**options})["id"]
        def receive(name, ident, policy):
            db.execute("UPDATE inbox SET native_offer='manual' WHERE id=?", (ident,))
            db.commit()
            got=cmd(name,"receive_message",{"messageId":ident})
            assert got["replyPolicy"]==policy and f"REPLY_POLICY: {policy}" in got["message"], got
            api("agent/receipts/"+ident,{},204,**{"X-FF-Window-Grant":name})
            return got
        api(route+"/chat",{"text":"用户任务","targets":[agents["receiver"]]})
        user_id=db.execute("SELECT id FROM inbox WHERE source='workbench-user'").fetchone()[0]
        receive("receiver",user_id,"required")
        receive("receiver",send("sender","receiver"),"none")
        task=send("sender","receiver",autoReturnHint=True)
        receive("receiver",task,"result_only")
        receive("sender",send("receiver","sender",replyTo=task),"none")
        receive("receiver",send("sender","receiver",replyPolicy="required"),"required")
        cmd("sender","send_to_agent",{"target":agents["receiver"],"message":"x","replyPolicy":"unknown"},400)
        page=api("page",{},**{"X-FF-Page":"open"})
        view={"X-FF-View":page if isinstance(page,str) else page["id"]}
        def card(kind, **args):
            return cmd("sender","request_user_confirmation",{"kind":kind,"title":kind,"summary":"隔离验证",**args})["id"]
        def decide(ident, decision, status=200, headers=view):
            return api(f"{route}/confirmations/{ident}/decide",{"decision":decision},status,**headers)
        def notified(ident, status):
            notice=db.execute("SELECT id FROM inbox WHERE target=? AND source='workbench-confirmation' AND json_extract(text,'$.confirmationId')=?",
                              (agents["sender"], ident)).fetchall()
            assert len(notice)==1, notice
            message=json.loads(receive("sender",notice[0][0],"none")["text"])
            assert message["status"]==status, message
            return message["result"]

        def next_state(stream):
            while line:=stream.readline():
                if line.strip() == b"data: state":
                    return
            raise AssertionError("confirmation state stream closed")

        def expect_decision(ident, decision, expected):
            client=build_opener(ProxyHandler({}))
            with client.open(base+"/api/events?page="+view["X-FF-View"],timeout=3) as events:
                next_state(events)
                assert decide(ident,decision)["status"]==expected
                next_state(events)
                chat=api(route+"/chat")
                assert next(post for post in chat if post["id"]==ident)["confirmation"]["status"]==expected

        approve=card("approval",details="**待确认**",riskNote="须逐条复核")
        chat=api(route+"/chat")
        warning=next(post for post in chat if post["id"]==approve)["confirmation"]
        assert warning["status"]=="pending" and warning["request"]["riskNote"]=="须逐条复核"
        decide(approve,"confirm",403,headers={})
        decide(approve,"confirm",403,headers={**view,"X-FF-Window-Grant":"sender"})
        expect_decision(approve,"confirm","completed")
        decide(approve,"confirm",409)
        notified(approve,"completed")
        reject=card("approval")
        expect_decision(reject,"reject","rejected")
        notified(reject,"rejected")

        # Separate committed work from duplicate invalidations of the same decision.
        quick=card("approval")
        time.sleep(.6)
        with build_opener(ProxyHandler({})).open(base+"/api/events?scoped=1&page="+view["X-FF-View"],timeout=6) as stream:
            def change():
                return json.loads(next(line[5:] for line in stream if line.startswith(b"data:")))
            initial=change()
            assert decide(quick,"reject")["status"]=="rejected"
            one=change()
            assert one["from"]==initial["revision"] and one["revision"]==one["from"]+1,one
            assert one["topic"]==topic and one["scope"]=="both",one
            time.sleep(.7)
            assert api("events/revision")["revision"]==one["revision"],"duplicate decision notification"
        notified(quick,"rejected")
        print("PASS quick refusal emits exactly one snapshot + chat revision",flush=True)

        slow=card("local_command",command="Start-Sleep -Seconds 2" if os.name=="nt" else "sleep 2")
        time.sleep(.6)
        with build_opener(ProxyHandler({})).open(base+"/api/events?page="+view["X-FF-View"],timeout=8) as stream:
            next_state(stream)
            with ThreadPoolExecutor(max_workers=1) as pool:
                result=pool.submit(decide,slow,"confirm")
                next_state(stream)
                def slow_status():
                    return next(p["confirmation"]["status"] for p in api(route+"/chat") if p["id"]==slow)
                assert slow_status()=="running" and not result.done()
                assert result.result()["status"]=="completed"
                next_state(stream)
                assert slow_status()=="completed"
        notified(slow,"completed")
        print("PASS slow approval exposes running and completed separately",flush=True)

        fields=[{"label":"提交","value":"<tag>","code":True},{"label":"环境","value":"测试"}]
        choices=[{"id":"staging","label":"部署测试","style":"primary"},{"id":"skip","label":"本次跳过"}]
        decision_card=card("approval",fields=fields,choices=choices)
        choice_route=f"{route}/confirmations/{decision_card}/decide"
        api(choice_route,{"decision":"choose","choiceId":"staging"},403)
        decide(decision_card,"confirm",400)
        api(choice_route,{"decision":"choose","choiceId":"missing"},400,**view)
        assert db.execute("SELECT status FROM user_confirmations WHERE id=?",(decision_card,)).fetchone()==("pending",)
        with ThreadPoolExecutor(max_workers=2) as pool:
            decisions=list(pool.map(lambda choice: http(base,f"/api/{choice_route}",
                {"decision":"choose","choiceId":choice["id"]},**view),choices))
        assert sorted(code for code,_ in decisions)==[200,409],decisions
        result=next(response for code,response in decisions if code==200)
        assert result["request"]["fields"][0]==fields[0],result
        assert result["result"]["choiceId"] in ("staging","skip"),result
        assert notified(decision_card,"completed")["choiceId"]==result["result"]["choiceId"]
        for invalid in (
            {"kind":"approval","choices":[choices[0],choices[0]]},
            {"kind":"approval","riskNote":"超"*1001},
            {"kind":"approval","fields":[{"label":"bad","value":{}}]},
            {"kind":"local_command","command":"echo test","choices":choices},
        ):
            cmd("sender","request_user_confirmation",{"title":"invalid","summary":"test",**invalid},400)

        command=("Write-Output confirmed; Write-Output 'token=secret-test-value'" if os.name=="nt" else
                 "printf 'confirmed\ntoken=secret-test-value\n'")
        execution=card("local_command",command=command)
        with ThreadPoolExecutor(max_workers=2) as pool:
            decisions=list(pool.map(lambda _: http(base,f"/api/{route}/confirmations/{execution}/decide",
                  {"decision":"confirm"},timeout=15,**view),range(2)))
        assert sorted(code for code,_ in decisions)==[200,409], decisions
        result=notified(execution,"completed")
        assert result["exitCode"]==0 and "confirmed" in result["output"] and "secret-test-value" not in result["output"], result
        command=("cmd.exe /d /c exit 7; Write-Output 'after-native-failure'" if os.name=="nt" else
                 "printf 'after-native-failure\n'; exit 7")
        failure=card("local_command",command=command)
        expect_decision(failure,"confirm","failed")
        result=notified(failure,"failed")
        assert result["exitCode"]==7 and "after-native-failure" in result["output"], result

        labels=("PRIVATE KEY","ENCRYPTED PRIVATE KEY","EC PRIVATE KEY","RSA PRIVATE KEY",
                "OPENSSH PRIVATE KEY","PGP PRIVATE KEY BLOCK","ED25519 PRIVATE KEY","VENDOR_ED25519 PRIVATE KEY")
        markers=[f"SYNTHETIC_BODY_{index}" for index in range(len(labels))]
        lines=["before-private-blocks"]
        for label, marker in zip(labels,markers):
            lines.extend([f"-----BEGIN {label}-----",marker,marker+"_SECOND_LINE",f"-----END {label}-----"])
        truncated="SYNTHETIC_TRUNCATED_BODY"
        lines.extend(["after-complete-blocks","-----BEGIN PRIVATE KEY-----",truncated])
        if os.name=="nt":
            command="; ".join(f"Write-Output '{line}'" for line in lines)+"; Write-Output ('x' * 6200)"
        else:
            command="printf '%s\\n' "+" ".join(f"'{line}'" for line in lines)+"; printf '%6200s' x"
        keys=card("local_command",command=command)
        state=decide(keys,"confirm")
        assert state["status"]=="completed",state["result"]
        delivered=notified(keys,"completed")
        for result in (state["result"],delivered):
            summary_text=result["output"]
            assert all(marker not in summary_text for marker in [*markers,truncated]),summary_text
            assert summary_text.count("[私钥已隐藏]")==len(labels)+1,summary_text
            assert "before-private-blocks" in summary_text and "after-complete-blocks" in summary_text,summary_text

        # Pick a rendered label that cannot also appear verbatim in PowerShell's error source excerpt.
        command=("Write-Progress -Activity ('fixture-' + 'progress') -Status ignored -PercentComplete 25; "
                 "Write-Host '中文提示'; Write-Warning '中文警告'; Write-Output '中文标准输出'; Write-Error '中文错误输出'" if os.name=="nt" else
                 "printf '%s\\n' '中文标准输出'; printf '%s\\n' '中文错误输出' >&2; exit 1")
        localized=card("local_command",command=command)
        state=decide(localized,"confirm")
        assert state["status"]=="failed",state["result"]
        delivered=notified(localized,"failed")
        for result in (state["result"],delivered):
            summary_text=result["output"]
            assert result["exitCode"]==1 and "中文标准输出" in summary_text and "中文错误输出" in summary_text,result
            if os.name=="nt":
                assert "中文提示" in summary_text and "中文警告" in summary_text,result
            assert "CLIXML" not in summary_text and "fixture-progress" not in summary_text,result
        print("PASS all PEM / PGP private key bodies and truncated blocks are redacted, UTF-8 diagnostics stay readable")

        if os.name=="nt":
            python=sys.executable.replace("'","''")
            command=(f"$ErrorActionPreference='Stop'; & '{python}' -X utf8 -c "
                     "\"import sys; sys.stderr.write('原生中文提示\\n')\"; Write-Output '继续执行'")
            stderr_notice=card("local_command",command=command)
            state=decide(stderr_notice,"confirm")
            assert state["status"]=="completed",state["result"]
            delivered=notified(stderr_notice,"completed")
            for result in (state["result"],delivered):
                summary_text=result["output"]
                assert result["exitCode"]==0 and "原生中文提示" in summary_text and "继续执行" in summary_text,result
                assert "CLIXML" not in summary_text,result
            print("PASS PowerShell Stop keeps running when a zero-exit native program writes UTF-8 stderr")

        cmd("sender","request_user_confirmation",{"kind":"release_sign","title":"sign","summary":"test",
            "payloadPath":str(outside),"expectedSha256":"0"*64},403)
        signing=card("release_sign",payloadPath="output/payload.json",expectedSha256=sha256(payload.read_bytes()).hexdigest())
        frozen=json.loads(db.execute("SELECT request FROM user_confirmations WHERE id=?",(signing,)).fetchone()[0])
        assert "Fields" not in frozen and "Choices" not in frozen, frozen
        legacy=next(post for post in api(route+"/chat") if post["id"]==signing)["confirmation"]["request"]
        assert {field["label"]:field["value"] for field in legacy["fields"]}["文件 SHA-256"]==legacy["expectedSha256"]
        payload.write_text('{"version":"changed"}',encoding="utf-8")
        assert decide(signing,"confirm")["status"]=="failed"
        result=notified(signing,"failed")
        assert "SHA-256" in result["summary"], result
        assert not (output/"ff-acp-update.json").exists()
        if pwsh:=shutil.which("pwsh"):
            manifest=output/"ff-acp-update.json"
            script=r"""
$ErrorActionPreference='Stop'
$key=[System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
  $data=[IO.File]::ReadAllBytes($env:FF_TEST_PAYLOAD)
  $proof=$key.SignData($data,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence)
  [IO.File]::WriteAllText($env:FF_TEST_PUBLIC,$key.ExportSubjectPublicKeyInfoPem())
  $manifest=@{payload=[Convert]::ToBase64String($data);signature=[Convert]::ToBase64String($proof)} | ConvertTo-Json -Compress
  [IO.File]::WriteAllText($env:FF_TEST_MANIFEST,$manifest)
  [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($key.ExportSubjectPublicKeyInfo()))
} finally { $key.Dispose() }
"""
            artifact=subprocess.run([pwsh,"-NoProfile","-NonInteractive","-EncodedCommand",
                b64encode(script.encode("utf-16-le")).decode()],capture_output=True,encoding="utf-8",timeout=15,
                env=dict(os.environ,FF_TEST_PAYLOAD=str(payload),FF_TEST_MANIFEST=str(manifest),
                         FF_TEST_PUBLIC=str(project/"docs"/"update-public.pem")))
            assert artifact.returncode==0,artifact.stderr
            args={"payloadPath":"output/payload.json","expectedSha256":sha256(payload.read_bytes()).hexdigest(),"version":"changed"}
            wrong=card("release_sign",**args)
            assert "信任锚点" in decide(wrong,"confirm")["result"]["summary"]
            notified(wrong,"failed")
            valid=card("release_sign",**args,trustAnchorSha256=artifact.stdout.strip())
            assert decide(valid,"confirm")["status"]=="completed"
            assert notified(valid,"completed")["manifestSha256"].lower()==sha256(manifest.read_bytes()).hexdigest()
            print("PASS verifier rejects wrong trust anchor and verifies an ephemeral-key DER manifest")
        command_line = ["dotnet", executable] if executable.suffix==".dll" else [executable]
        cli = subprocess.run([*command_line,"agent","request-user-confirmation","--kind","approval",
              "--title","CLI fixture","--summary","test"],capture_output=True,encoding="utf-8",timeout=15,
              env=dict(os.environ,FF_AGENT_PORT=str(urlsplit(base).port),FF_P0_WINDOW_GRANT="sender"))
        assert cli.returncode==0, cli.stderr
        cli_id=json.loads(cli.stdout)["id"]
        cli_choice=subprocess.run([*command_line,"agent","request-user-confirmation","--stdin"],
            input=json.dumps({"kind":"approval","title":"CLI choices","summary":"test","fields":fields,"choices":choices}),
            capture_output=True,encoding="utf-8",timeout=15,
            env=dict(os.environ,FF_AGENT_PORT=str(urlsplit(base).port),FF_P0_WINDOW_GRANT="sender"))
        assert cli_choice.returncode==0,cli_choice.stderr
        choice_id=json.loads(cli_choice.stdout)["id"]
        assert api(f"{route}/confirmations/{choice_id}/decide",{"choiceId":"skip"},**view)["result"]["choiceId"]=="skip"
        notified(choice_id,"completed")
        if check_lan:
            pairing=api("lan-access/pairing",{})
            address=pairing["address"]
            client=build_opener(ProxyHandler({}),HTTPCookieProcessor(CookieJar()))
            with client.open(Request(address+"/lan-login",data=urlencode({"code":pairing["code"]}).encode(),
                    headers={"Origin":address,"Content-Type":"application/x-www-form-urlencoded"}),timeout=10) as login:
                assert login.status==200
            with client.open(address+f"/api/{route}/chat",timeout=10) as history:
                remote_card=next(post for post in json.load(history) if post["id"]==cli_id)["confirmation"]
            assert not remote_card["canDecide"]
            with client.open(Request(address+"/api/page",data=b"",headers={"X-FF-Page":"open","Origin":address}),timeout=10) as opened:
                lan_view=json.load(opened)
            assert lan_view!=view["X-FF-View"]
            try:
                client.open(Request(address+f"/api/{route}/confirmations/{cli_id}/decide",
                    data=b'{"decision":"confirm"}',headers={"X-FF-View":lan_view,"Origin":address,"Content-Type":"application/json"}),timeout=10)
                raise AssertionError("Paired LAN browser was allowed to approve")
            except HTTPError as error:
                assert error.code==403,error.code
            print("PASS paired LAN clients can read cards but cannot approve")
        assert decide(cli_id,"reject")["status"]=="rejected"
        notified(cli_id,"rejected")
        request={"jsonrpc":"2.0","id":1,"method":"tools/call","params":{
            "name":"request_user_confirmation","arguments":{"kind":"approval","title":"MCP fixture","summary":"test",
                "fields":fields,"choices":choices}
        }}
        def mcp_call(grant, *options):
            run=subprocess.run([*command_line,"workbench-mcp",root,*options],
                input=json.dumps(request)+"\n",capture_output=True,encoding="utf-8",timeout=15,
                env=dict(os.environ,FF_P0_WINDOW_GRANT=grant))
            assert run.returncode==0,run.stderr
            return json.loads(run.stdout)["result"]

        before=db.execute("SELECT count(*) FROM user_confirmations").fetchone()
        unbound=mcp_call("sender")
        assert unbound.get("isError") and "缺少工作台地址" in unbound["content"][0]["text"],unbound
        port_options=("--notify-port",str(urlsplit(base).port))
        assert mcp_call("invalid-grant",*port_options).get("isError")
        assert db.execute("SELECT count(*) FROM user_confirmations").fetchone()==before
        client=build_opener(ProxyHandler({}))
        with client.open(base+"/api/events?page="+view["X-FF-View"],timeout=5) as events:
            next_state(events)
            returned=mcp_call("sender",*port_options)
            assert not returned.get("isError"),returned
            mcp_id=json.loads(returned["content"][0]["text"])["id"]
            next_state(events)
            mcp_card=next(post["confirmation"] for post in api(route+"/chat") if post["id"]==mcp_id)
            assert mcp_card["request"]["fields"][0]==fields[0] and len(mcp_card["request"]["choices"])==2,mcp_card
        with build_opener(ProxyHandler({})).open(base+"/api/events?page="+view["X-FF-View"],timeout=10) as connected:
            next_state(connected)
            question=card("approval",choices=choices)
            payload=dict(text="@sender 请改用第三种方式",requestId=new_id(),targets=[agents["sender"]],
                         replyTo=question,answerChoice=True)
            api(route+"/chat",payload,403)
            api(route+"/chat",dict(payload,targets=[agents["receiver"]]),403,**view)
            api(route+"/chat",dict(payload,targets=list(agents.values())),400,**view)
            api(route+"/chat",dict(payload,text="@sender "),400,**view)
            simple=card("approval")
            decide(simple,"close",400)
            api(route+"/chat",dict(payload,replyTo=simple),400,**view)
            assert db.execute("select status from user_confirmations where id=?",(simple,)).fetchone()[0]=="pending"
            reply=api(route+"/chat",payload,**view)["id"]
            assert api(route+"/chat",payload,**view)["id"]==reply
            decide(question,"close",409)
            api(route+"/chat",dict(payload,requestId=new_id()),409,**view)
            post=db.execute("select id,body from chat_post where reply_to=?",(question,)).fetchall()
            assert post==[(reply,payload["text"])],post
            row=db.execute("select status,result from user_confirmations where id=?",(question,)).fetchone()
            assert row[0]=="rejected" and json.loads(row[1])["Resolution"]=="replied",row
            msgs=db.execute("select id,text from inbox where target=? and instr(text,?)>0",(agents["sender"],question)).fetchall()
            assert len(msgs)==1 and payload["text"] in msgs[0][1],msgs
            assert question in receive("sender",msgs[0][0],"required")["text"]
            dismissed=card("approval",choices=choices)
            decide(dismissed,"close",403,{})
            close=decide(dismissed,"close")
            assert close["status"]=="rejected" and close["result"]["resolution"]=="closed"
            assert notified(dismissed,"rejected")["resolution"]=="closed"
            decide(dismissed,"close",409)
            contested=card("approval",choices=choices)
            attempts=[(route+"/chat",dict(payload,requestId=new_id(),replyTo=contested)),
                (f"{route}/confirmations/{contested}/decide",{"decision":"choose","choiceId":"skip"}),
                (f"{route}/confirmations/{contested}/decide",{"decision":"close"})]
            with ThreadPoolExecutor(max_workers=3) as pool:
                outcomes=list(pool.map(lambda pair:http(base,"/api/"+pair[0],pair[1],**view)[0],attempts))
            assert sorted(outcomes)==[200,409,409],outcomes
            assert db.execute("select count(*) from inbox where target=? and instr(text,?)>0",(agents["sender"],contested)).fetchone()[0]==1
        print("PASS custom answer, exact quote, one delivery, idempotency, close, permission and three-way race")
        print("PASS generic fields, old signing details, MCP/CLI options, invalid decisions, atomic choice and native result")
        print("PASS MCP cards require a bound host and valid grant, SSE reflects commits, native exit status is preserved")
        print("PASS envelope policies, confirmation permissions, CAS, local execution/redaction, signing path/digest, and automatic result")


if __name__ == "__main__":
    staging=Path(__file__).resolve().parent.parent/"output"
    staging.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=staging,prefix="ff-confirmations-") as folder:
        verify(Path(sys.argv[1]).resolve(),Path(folder).resolve(),"--lan" in sys.argv)
