"""Exercise scheduling and confirmation on an isolated workbench with controlled terminal presence."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, ExitStack
import json
import os
from pathlib import Path
import shutil
import sqlite3
import ssl
import subprocess
import tempfile
import time
from unittest.mock import patch

from check_file_secrets import page
from check_group_chat import agent
from check_workbench import host, http, mcp, new_id


def build_fixture(case):
    folder = case / "probe"
    folder.mkdir()
    shutil.copyfile(Path(__file__).with_name("ScheduleFixture.cs"), folder / "Program.cs")
    (folder / "probe.csproj").write_text(
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
        '<TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>'
        '<Nullable>enable</Nullable></PropertyGroup></Project>', encoding="utf8")
    config=folder / "NuGet.config"
    config.write_text("<configuration><packageSources><clear/></packageSources></configuration>",encoding="utf8")
    subprocess.run(["dotnet", "build", folder / "probe.csproj", "--configfile", config, "--disable-build-servers", "-v:q"],
                   check=True, timeout=75)
    return folder / "bin/Debug/net10.0/probe.dll"


def verify(executable, directory, screenshots):
    project, root = directory / "repo", directory / "state"
    project.mkdir()
    command = ["dotnet", "exec", "--runtimeconfig", executable.with_suffix(".runtimeconfig.json"),
               "--depsfile", executable.with_suffix(".deps.json"), build_fixture(directory), executable]
    subprocess.run([*command, "rules"], check=True, timeout=15)
    database = root / "workbench.sqlite"

    def fire(task, now, topic="auto", parallel=False):
        args = [*command, root, task, topic, str(now)]
        if parallel:
            args.append("race")
        result = subprocess.check_output(args, encoding="utf8", timeout=20)
        return json.loads(result)

    with host(executable, root, project) as base, closing(sqlite3.connect(database, timeout=10)) as db:
        view, stream = page(base)
        with closing(stream):
            def api(path, body=None, status=200, method=None, headers=view):
                code, data = http(base, "/api/" + path, body, method, **headers)
                assert code == status, (path, code, data)
                return data

            topic = api("topics", {"name":"定时任务验收", "project":str(project)})["id"]
            other = api("topics", {"name":"其他小组", "project":str(project)})["id"]
            route = f"topics/{topic}"
            tasks = f"{route}/schedules"
            caller, grant = agent(db, topic, project, "产品助手")
            target, target_grant = agent(db, topic, project, "值班工程师")
            reader, reader_grant = agent(db, topic, project, "只读审阅")
            foreign, foreign_grant = agent(db, other, project, "值班工程师")
            db.execute("UPDATE windows SET auto_receive=1 WHERE id=?", (target,))
            db.execute("INSERT INTO settings VALUES(?, '1')", ("peer_reader." + reader,))
            db.commit()

            def agent_api(key, cmd, body=None, status=200):
                return api("agent/commands/" + cmd, body or {}, status, headers={"X-FF-Window-Grant":key})

            def card(key=grant, status=200, **options):
                schedule = {"target":target, "name":"夜间健康检查", "kind":"interval",
                            "intervalSeconds":60, "message":"记录服务状态，并更新本组工作记录。", **options}
                schedule = {key:value for key,value in schedule.items() if value is not None}
                return agent_api(key, "request_user_confirmation",
                                 {"kind":"schedule_create", "title":"调度", "summary":"测试", "schedule":schedule},status)

            def decide(ident, choice="confirm", status=200, headers=view):
                return api(f"{route}/confirmations/{ident}/decide", {"decision":choice}, status, headers=headers)

            def row(task):
                return db.execute("""SELECT status,next_run_utc,run_count,last_message,last_outcome
                    FROM scheduled_tasks WHERE id=?""", (task,)).fetchone()

            card(intervalSeconds=59, status=400)
            card(activeWindow={"start":"01:00","end":"01:00"}, status=400)
            card(kind="cron", intervalSeconds=None, cron="* * * * * *", status=400)
            card(kind="cron", intervalSeconds=None, cron="0 9 31 FEB *", status=400)
            card(status=403, target=foreign)
            card(status=403, target=reader)
            card(key=reader_grant, status=403)
            agent_api(reader_grant, "list_schedules", status=403)
            api(tasks, status=403, headers={})
            api(tasks, status=403, headers={"X-FF-View":new_id()})

            rejected = card(name="拒绝后不创建")["id"]
            decide(rejected, "reject")
            assert row(rejected) is None
            task = card(maxRuns=2)["id"]
            decide(task, status=403, headers={})
            assert row(task) is None
            with ThreadPoolExecutor(2) as pool:
                statuses = list(pool.map(lambda _: http(base, f"/api/{route}/confirmations/{task}/decide",
                                   {"decision":"confirm"}, **view)[0],range(2)))
            assert sorted(statuses) == [200,409], statuses
            due = row(task)[1]
            assert abs(due-int(time.time())-60) <= 2
            notice = db.execute("""SELECT text FROM inbox WHERE source='workbench-confirmation'
                AND json_extract(text,'$.confirmationId')=?""",(task,)).fetchall()
            assert len(notice)==1 and json.loads(notice[0][0])["result"]["schedule"]["nextRunUtc"]==due
            listed = mcp(executable,root,grant,"list_schedules")
            assert json.loads(listed["content"][0]["text"])[0]["id"]==task
            assert agent_api(foreign_grant,"list_schedules")==[]
            api(f"topics/{other}/schedules/{task}", {"enabled":False},404,"PUT")
            assert api(f"{tasks}/{task}/trigger",{},200)["outcome"]=="skipped_offline"
            assert row(task)[1]==due and row(task)[2]==0

            assert sorted(fire(task,due,parallel=True),key=str)==[None,"queued"]
            first = row(task)
            inbox = db.execute("SELECT target,reply_policy,wake_requested,text FROM inbox WHERE id=?", (first[3],)).fetchone()
            assert inbox[:3]==(target,"none",1) and "report_task_status" in inbox[3], inbox
            history = api(route+"/chat")
            assert not any(post["source"]=="workbench-confirmation" for post in history)
            post = next(post for post in history if post["text"].startswith("@值班工程师 记录服务状态"))
            assert [(receipt["id"],receipt["target"]) for receipt in post["receipts"]]==[(first[3],target)]
            assert fire(task,first[1])[0]=="skipped_busy"
            assert row(task)[2]==1
            db.execute("UPDATE inbox SET native_offer='manual' WHERE id=?", (first[3],))
            db.commit()
            delivery=agent_api(target_grant,"receive_message",{"messageId":first[3]})
            assert delivery["id"]==first[3] and delivery["replyPolicy"]=="none"
            api("agent/receipts/"+first[3],{},204,headers={"X-FF-Window-Grant":target_grant})
            agent_api(target_grant,"report_task_status",{"messageId":first[3],"status":"working"})
            assert fire(task,row(task)[1])[0]=="skipped_busy"
            agent_api(target_grant,"report_task_status",{"messageId":first[3],"status":"completed"})
            assert fire(task,row(task)[1])[0]=="queued"
            assert row(task)[:3]==("completed",None,2)
            last = row(task)[3]
            db.execute("UPDATE inbox SET native_offer='manual' WHERE id=?", (last,))
            db.commit()
            assert agent_api(target_grant,"receive_message",{"messageId":last})["id"]==last
            agent_api(target_grant,"send_to_agent",{"target":"@工作台用户","replyTo":last,"message":"巡检完成。"})
            assert db.execute("SELECT work_state FROM inbox WHERE id=?",(last,)).fetchone()==("completed",)
            print("PASS atomic confirmation and firing, visible mention, receipt, wake flag, backlog guard and maxRuns")

            once = card(kind="once", intervalSeconds=None, delaySeconds=1, name="离线单次")["id"]
            decide(once)
            until = time.monotonic()+8
            while row(once)[0]=="enabled" and time.monotonic()<until:
                time.sleep(.1)
            assert row(once)==("completed",None,0,None,"skipped_offline"),row(once)
            repeat = card(kind="cron", intervalSeconds=None, cron="0 9 * * MON", name="每周巡检")["id"]
            decide(repeat)
            api(f"{tasks}/{repeat}", {"enabled":False},204,"PUT")
            assert row(repeat)[0]=="paused"
            assert fire(repeat,row(repeat)[1])[0] is None
            now=int(time.time())
            assert fire(repeat,now,topic)[0]=="queued" and row(repeat)[0]=="paused"
            assert fire(repeat,now+59,topic)[0]=="skipped_interval"
            api(f"{tasks}/{repeat}", {"enabled":True},204,"PUT")
            assert row(repeat)[0]=="enabled"
            doomed = card(name="归档即停")["id"]
            decide(doomed)
            pending = card(name="验收确认卡")["id"]

            if screenshots:
                screenshots.mkdir(parents=True, exist_ok=True)
                subprocess.run(["node",Path(__file__).with_name("check_schedules.cjs"),base,topic,str(project),
                                str(screenshots),pending],check=True,timeout=65)
                view, reopened = page(base)
            else:
                reopened = None
            try:
                api(f"{route}/finish",{},headers=view)
                assert row(doomed)[0]=="paused" and row(doomed)[4]=="stopped_archived",row(doomed)
                api(f"{tasks}/{doomed}",{"enabled":True},409,"PUT",headers=view)
                api(f"{tasks}/{doomed}",status=204,method="DELETE",headers=view)
            finally:
                if reopened:
                    reopened.close()
            assert row(doomed) is None and row(task)[2]==2
            print("PASS real scheduler offline skip, toggles, archive, delete and project isolation")

    with host(executable,root,project) as base:
        assert http(base,f"/api/topics/{topic}/chat")[0]==200
        assert http(base,"/api/agent/commands/list_schedules",{},**{"X-FF-Window-Grant":grant})[0] in (200,403)
        with closing(sqlite3.connect(database)) as db:
            assert db.execute("SELECT status,run_count FROM scheduled_tasks WHERE id=?",(task,)).fetchone()==("completed",2)
    print("PASS schedules and prior receipts persist across restart")


def verify_remote(executable, signaling, directory, transport=None):
    from check_remote_portal import Device, forwarded_signals

    directory.mkdir()
    project, root = directory / "repo", directory / "state"
    project.mkdir()
    issuer = new_id()*2
    with ExitStack() as run:
        run.enter_context(patch.dict(os.environ,LOCALAPPDATA=str(directory/"local")))
        origin,pin=run.enter_context(forwarded_signals(signaling,directory,issuer))
        if transport:
            context=ssl.create_default_context(cafile=str(directory/"portal-cert.pem"))
            run.enter_context(transport(directory,origin,context,pin))
        base=run.enter_context(host(executable,root,project))
        status,saved=http(base,"/api/peers/signaling/settings",{"origin":origin,"fingerprint":pin,"signingKey":issuer},"PUT")
        assert status==200,(status,saved)
        topic=http(base,"/api/topics",{"name":"手机定时任务","project":str(project)})[1]["id"]
        with closing(sqlite3.connect(root/"workbench.sqlite")) as db:
            target,grant=agent(db,topic,project,"值班")
            db.commit()
        body={"kind":"schedule_create","title":"定时","summary":"手机验收","schedule":{
            "name":"手机确认","target":target,"kind":"once","delaySeconds":300,"message":"检查待办。"}}
        card=http(base,"/api/agent/commands/request_user_confirmation",body,**{"X-FF-Window-Grant":grant})[1]["id"]
        view, stream=page(base)
        with closing(stream):
            assert http(base,"/api/access/privacy/code",{"code":"4411"},"PUT",**view)[0]==204
            status,key=http(base,"/api/access/devices/key",{},**view)
            assert status==200,key
            with closing(Device(origin,key["code"],"Schedule phone",attempts=1)) as enrollment:
                pin=enrollment.credential
            with closing(Device(origin,pin,"Schedule phone")) as phone:
                status,payload=phone.request("/api/page","POST",headers={"X-FF-Page":"open"})
                assert status==200,payload
                owner=json.loads(payload)
                assert phone.request("/api/events?page="+owner,stream=True)[0]==200
                headers={"X-FF-View":owner,"Content-Type":"application/json"}
                decide=f"/api/topics/{topic}/confirmations/{card}/decide"
                assert phone.request(decide,"POST",{"decision":"confirm"})[0]==403
                status,data=phone.request(decide,"POST",{"decision":"confirm"},headers)
                assert status==200 and json.loads(data)["result"]["schedule"]["id"]==card,(status,data)
                assert phone.request(f"/api/topics/{topic}/schedules",headers=headers)[0]==200
        print("PASS paired phone confirmation through real encrypted Portal relay")


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("candidate",type=Path)
    parser.add_argument("--screenshots",type=Path)
    parser.add_argument("--signaling",type=Path)
    args=parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="ff-schedules-") as folder:
        verify(args.candidate.resolve(),Path(folder).resolve(),args.screenshots)
        if args.signaling:
            verify_remote(args.candidate.resolve(),args.signaling.resolve(),Path(folder)/"remote")
