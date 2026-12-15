"""Exercise the real trace service and chat HTTP API with isolated storage and a controlled terminal."""
from contextlib import closing
from pathlib import Path
from urllib.request import build_opener,ProxyHandler
import json,sqlite3,subprocess,sys,tempfile
from check_group_chat import agent,host,http

dll=Path(sys.argv[1]).resolve()
with tempfile.TemporaryDirectory(prefix="ff-trace-") as tmp:
    case=Path(tmp).resolve()
    root,repo=case/"state",case/"project"
    (repo/".git"/"info").mkdir(parents=True)
    (case/"Program.cs").write_bytes(Path(__file__).with_name("ChatTraceFixture.cs").read_bytes())
    (case/"trace.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
        '<TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>'
        '</PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/></ItemGroup></Project>')
    (case/"NuGet.config").write_text("<configuration><packageSources><clear /></packageSources></configuration>")
    subprocess.run(["dotnet","build","--configfile","NuGet.config","-v:q","--disable-build-servers"],cwd=case,timeout=120,check=True)
    with host(dll,root,repo,startup_timeout=45) as base,closing(sqlite3.connect(root/"workbench.sqlite")) as db:
        def api(route,data=None,expected=200,**headers):
            code,result=http(base,"/api/"+route,data,**headers)
            assert code==expected,(route,code,str(result)[:160])
            return result
        topic,other=[api("topics",dict(name=n,project=str(repo)))["id"] for n in ("group","other")]
        path=f"topics/{topic}/chat"
        w,_=agent(db,topic,repo,"worker")
        db.execute("UPDATE windows SET active_terminal_mode='platform' WHERE id=?",(w,))
        db.commit()
        for i in range(9):api(path,dict(text=f"message {i}",targets=[w]))
        pairs=db.execute("SELECT id,post FROM chat_delivery WHERE target=? ORDER BY rowid",(w,)).fetchall()
        ids=[r for r,p in pairs]
        db.execute("UPDATE inbox SET state='delivered',native_offer='claimed',delivered_run=(SELECT grant_hash||':'||coalesce(session,'') FROM windows WHERE id=?) WHERE target=?",(w,w))
        db.execute("UPDATE chat_post SET topic=? WHERE id=?",(other,pairs[6][1]))
        db.execute("UPDATE inbox SET delivery_batch=? WHERE id IN (?,?)",(ids[7],ids[7],ids[8]))
        db.commit()
        grant=db.execute("SELECT grant_hash FROM windows WHERE id=?",(w,)).fetchone()[0]
        subprocess.run(["dotnet",case/"bin/Debug/net10.0/trace.dll",dll,root,w,topic,pairs[0][1],grant,*ids],check=True,timeout=40)
        rows=api(path)
        summaries={r["id"]:r.get("trace") for msg in rows for r in msg["receipts"]}
        assert all(not {"latestLine","latestKind"}.intersection(s) for s in summaries.values() if s)
        assert summaries[ids[0]]["sharedTurn"] and summaries[ids[1]]["hasAnswer"] and not summaries[ids[3]]
        assert summaries[ids[0]]["turnKey"] == summaries[ids[1]]["turnKey"]
        assert "live thought" not in str(rows) and "batch answer" not in str(rows)
        def trace(i):return path+"/"+pairs[i][1]+"/receipts/"+ids[i]+"/trace"
        api(trace(0),expected=403)
        page=api("page",{},**{"X-FF-Page":"open"})
        view={"X-FF-View":page if isinstance(page,str) else page["id"]}
        api(trace(0),expected=403,**view)
        with build_opener(ProxyHandler({})).open(base+"/api/events?page="+view["X-FF-View"],timeout=8) as stream:
            stream.readline()
            item=api(trace(0),**view)
            assert item["summary"]["turnKey"] == summaries[ids[0]]["turnKey"]
            assert "latestLine" not in item["summary"] and "latestKind" not in item["summary"]
            assert not item["summary"]["live"] and item["truncated"] and len(item["answer"].encode())<=65536
            assert not item.get("thought") and not item["tools"] and item["toolCounts"]=={"read":1}
            assert api(trace(2),**view)["reason"]=="mixed_scope"
            for index in (2,4,5):
                summary=api(trace(index),**view)["summary"]
                assert not summary.get("running") and not summary.get("startedAtUtc")
                assert "latestLine" not in summary and "latestKind" not in summary
                assert "turnKey" not in summary
            assert api(trace(4),**view)["reason"]=="expired"
            assert api(trace(5),**view)["reason"]=="mixed_scope"
            assert api(trace(7),**view)["answer"]==api(trace(8),**view)["answer"]=="batch answer"
            assert summaries[ids[7]]["sharedTurn"] and summaries[ids[8]]["sharedTurn"]
            api(trace(0).replace(topic,other),expected=404,**view)
            api(trace(0).replace(ids[0],ids[1]),expected=404,**view)
            api(trace(0),expected=403,**view,**{"X-FF-Window-Grant":"test"})
        saved=str(db.execute("SELECT * FROM chat_trace").fetchall())
        for marker in ("PRIVATE","CROSS_TOPIC","hidden123","live thought"):assert marker not in saved
        db.execute("UPDATE chat_post SET created_at='2000-01-01' WHERE id=?",(pairs[0][1],))
        db.execute("UPDATE inbox SET created_at='2000-01-01' WHERE id=?",(ids[0],))
        db.commit()
        api("settings/logs/cleanup",{"days":7},**view)
        assert db.execute("SELECT receipt FROM chat_trace_link l JOIN chat_trace t ON t.id=l.trace WHERE t.turn=1").fetchall()==[(ids[1],)]
        api("settings/logs/cleanup",{"days":0},**view)
        for table in ("chat_trace","chat_trace_link"):
            assert db.execute("SELECT count(*) FROM "+table).fetchone()[0]==0
        print("PASS HTTP summaries, view scope, route binding, replay, UTF8 limit, redaction, mixed input, batch, expiry, cleanup")
