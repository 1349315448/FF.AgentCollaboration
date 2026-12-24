"""Isolated topic scratch lifecycle. Never accepts an external project or a running host."""
from contextlib import closing, ExitStack
from concurrent.futures import ThreadPoolExecutor
import json, os, sqlite3, subprocess, sys, tempfile, time
from pathlib import Path
from urllib.request import urlopen
from check_workbench import host, http, mcp, new_id
from check_group_chat import agent


def check(exe, tmp, proof):
    project, root = tmp/"同项目", tmp/"state"
    project.mkdir()
    with host(exe,root,project,startup_timeout=45,initialize=False) as base, ExitStack() as stack:
        setup=http(base,"/api/initialize",timeout=30)[1]
        assert http(base,"/api/initialize",dict(setup,nodeName="Cache test"),timeout=60)[0]==204
        db=stack.enter_context(closing(sqlite3.connect(root/"workbench.sqlite")))
        def group(name):
            status, data = http(base,"/api/topics",{"project":str(project),"name":name})
            assert status==200, data
            return data["id"]
        a, b = group("研发组"), group("验证组")
        _, key = agent(db,a,project,"小林")
        _, key2 = agent(db,b,project,"小王")
        reader, read_key = agent(db,a,project,"只读")
        db.execute("INSERT INTO settings VALUES(?, '1')", ("peer_reader."+reader,))
        db.commit()
        def cmd(grant,op,**args):
            return http(base,"/api/agent/commands/"+op+"_topic_cache",args,**{"X-FF-Window-Grant":grant})
        def create(age, grant=key, release=True):
            status, data = cmd(grant,"create")
            assert status==200,data
            file = Path(data["path"])
            assert file==project/"output"/".ff-cache"/(a if grant==key else b)/(data["cacheId"]+".tmp")
            file.write_bytes(b"sample")
            date=time.time()-age*86400
            os.utime(file,(date,date))
            if release:
                result=cmd(grant,"release",cacheId=file.stem)
                assert result[0]==200,result
            return file
        route=lambda group: "/api/topics/"+group+"/output-cache/"
        page=http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]
        def run(group=a,days=30,token=None,view=page,**extra):
            args={"days":days,**extra}
            if token is not None: args["token"]=token
            return http(base,route(group)+("clean" if token is not None else "preview"),args,
                        **({"X-FF-View":view} if view else {}))
        def preview(count,days=30):
            status, data = run(days=days)
            assert status==200 and data["count"]==count, (status,data)
            return data["token"]

        with urlopen(base+"/api/events?page="+page,timeout=90) as stream:
            assert stream.readline()
            cli=mcp(exe,root,key,"create_topic_cache")
            assert not cli.get("isError"),cli
            file=Path(json.loads(cli["content"][0]["text"])["path"])
            assert file.is_file()
            assert not mcp(exe,root,key,"release_topic_cache",cacheId=file.stem).get("isError")
            first=create(31)
            test=preview(1)
            result=run(token=test)
            assert result==(200,{"count":1,"bytes":6,"failed":0}) and not first.exists(),result
            print("PASS CLI, release, preview and physical delete")
            assert run(view=None)[0]==403
            stale=run(view=new_id())
            assert stale[0] in (403,409),stale
            print("stale page",stale[0])
            assert run(days=1)[0]==400 and run(path="output")[0]==400
            assert http(base,route(a)+"preview?path=output",{"days":0},**{"X-FF-View":page})[0]==400
            assert http(base,route(a)+"preview",{"days":0},**{"X-FF-Window-Grant":key,"X-FF-View":page})[0]==403
            assert cmd(read_key,"create")[0]==403
            assert cmd(key,"create",path="custom")[0]==400
            other=create(45,key2)
            active=create(41,release=False)
            assert cmd(key2,"release",cacheId=active.stem)[0]==403
            assert cmd(key,"release",cacheId="../"+active.stem)[0]==400
            old,mid,recent,fresh=[create(n) for n in (31,16,8,6)]
            linked,used,changed=[create(40) for _ in range(3)]
            os.link(linked, project/"linked")
            db.execute("INSERT INTO chat_post(id,topic,source,sender,project,body,files) VALUES(?,?,?,?,?,?,?)",
                       (new_id(),b,"workbench-user","测试",str(project),"保留 "+str(used),"[]"))
            db.commit()
            changed.write_bytes(b"update")
            protected=[project/"output"/"archive"/"验收.md",project/"output"/"app.zip",
                       project/"output"/"node_modules"/"data.tmp",active.parent/(new_id()+".tmp"),
                       root/"chat-uploads"/"image",root/"handoffs"/"keep.md"]
            for path in protected:
                path.parent.mkdir(parents=True,exist_ok=True)
                path.write_bytes(b"control")
            if os.name=="nt":
                with old.open("rb") as handle: preview(0)
            for days, count in [(30,1),(15,2),(7,3),(0,5)]:
                preview(count,days)
            print("PASS scope, ownership, active page, injected paths, links, references, 30/15/7/all")
            token=preview(1)
            assert run(b,token=token)[0]==409
            assert run(days=7,token=token)[0]==409
            assert run(token=token,path=str(other))[0]==400
            old.write_bytes(b"new")
            assert run(token=token)[0]==409 and old.is_file()
            token=preview(1,15)
            db.execute("INSERT INTO fed_attachment VALUES(?,?,?,?)",(new_id(),new_id(),str(mid),"dest"))
            db.commit()
            assert run(days=15,token=token)[0]==409 and mid.is_file()
            token=preview(1,7)
            with ThreadPoolExecutor(2) as pool:
                results=list(pool.map(lambda _:run(days=7,token=token)[0],range(2)))
            assert sorted(results)==[200,409] and not recent.exists(),results
            assert run(days=7,token=token)[0]==409
            token=preview(2,0)
            assert run(days=0,token=token)[1]=={"count":2,"bytes":6,"failed":0}
            assert not fresh.exists() and not file.exists()
            preview(0,0)
            print("PASS stale files, new in-flight reference, concurrent confirm",results)
            all_kept=protected+[old,mid,linked,used,changed,active,other]
            before={p:p.read_bytes() for p in all_kept}
            assert run(b)[1]["count"]==1
            # Replace this group's directory with a link while the preview is outstanding.
            guard=create(46)
            token=preview(1)
            directory=guard.parent
            saved=directory.with_name("saved")
            directory.rename(saved)
            try:
                if os.name=="nt":
                    subprocess.run(["powershell.exe","-NoProfile","-Command",
                        "New-Item -ItemType Junction -Path $env:LINK_TEST -Target $env:LINK_DEST | Out-Null"],
                        check=True,env=dict(os.environ,LINK_TEST=str(directory),LINK_DEST=str(saved)))
                else: directory.symlink_to(saved,target_is_directory=True)
                assert guard.exists() and run(token=token)[0]==409 and guard.exists()
            finally:
                if os.name=="nt" and directory.exists(): directory.rmdir()
                elif directory.is_symlink(): directory.unlink()
                saved.rename(directory)
            assert guard.exists()
            print("PASS directory link rejected")
        if proof:
            proof.mkdir(parents=True,exist_ok=True)
            # One eligible file for the original two-tap probe, then a long list.
            if len(sys.argv)>3:
                subprocess.run(["node",sys.argv[3],base,str(proof),a,b],check=True,timeout=110)
            for width,theme in [(1440,"light"),(390,"dark"),(1440,"dark"),(390,"light")]:
                batch=[create(45) for _ in range(15)]
                subprocess.run(["node",Path(__file__).with_name("topic_cache.cjs"),base,str(proof),
                                str(width),theme,a,str(len(batch)+int(guard.exists()))],check=True,timeout=90)
                assert not guard.exists() and not any(p.exists() for p in batch)
        assert before=={p:p.read_bytes() for p in before}
        assert db.execute("SELECT count(*) FROM chat_post WHERE topic=? AND body LIKE '保留%'",(b,)).fetchone()==(1,)
        print("PASS unchanged chat, unknown, packages, dependencies, evidence, uploads, handoffs and other group")

if __name__=="__main__":
    with tempfile.TemporaryDirectory() as root:
        check(Path(sys.argv[1]).resolve(),Path(root),Path(sys.argv[2]).resolve() if len(sys.argv)>2 else None)
