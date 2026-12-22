"""Isolated HTTP cancellation, real SQLite state transitions and controlled federation rows."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from pathlib import Path
from threading import Barrier
from urllib.request import ProxyHandler, Request, build_opener
import sqlite3
import json
import sys
import tempfile
from check_group_chat import agent, host, http, new_id


def check(dll, case):
    root, repo = case/"state", case/"project"
    (repo/".git"/"info").mkdir(parents=True)
    path = root/"workbench.sqlite"
    with host(dll, root, repo, startup_timeout=60) as base, closing(sqlite3.connect(path)) as db:
        def api(route, data=None, expected=200, **headers):
            status, result = http(base, "/api/"+route, data, timeout=20, **headers)
            assert status == expected, (route, status, result)
            return result

        topic, other = [api("topics", dict(name=n, project=str(repo)))["id"] for n in ("first", "other")]
        route = f"topics/{topic}/chat"
        a, b = [agent(db, topic, repo, name)[0] for name in ("one", "two")]
        db.commit()
        page = api("page", {}, **{"X-FF-Page":"open"})
        view = {"X-FF-View":page if isinstance(page, str) else page["id"]}

        def send(*targets):
            post = api(route, dict(text="取消测试", targets=targets))["id"]
            return post, [v[0] for v in db.execute("SELECT id FROM chat_delivery WHERE post=? ORDER BY rowid", (post,))]

        def cancel(post, expected=200):
            return api(f"{route}/{post}/cancel", {}, expected, **view)

        post, (rid,) = send(a)
        api(f"{route}/{post}/cancel", {}, 403)
        cancel(post, 403)
        with build_opener(ProxyHandler({})).open(base+"/api/events?page="+view["X-FF-View"], timeout=15) as stream:
            stream.readline()
            api(f"topics/{other}/chat/{post}/cancel", {}, 404, **view)
            api(f"{route}/{post}/cancel", {}, 403, **view, **{"X-FF-Window-Grant":"test"})
            db.execute("UPDATE inbox SET native_offer='queued',wake_requested=1 WHERE id=?", (rid,))
            db.commit()
            result = cancel(post)
            assert result["cancelledCount"] == 1 and result["skipped"] == []
            assert result["receipts"][0]["delivery"] == "cancelled"
            assert db.execute("SELECT state,acknowledged,wake_requested FROM inbox WHERE id=?", (rid,)).fetchone() == ("cancelled",1,0)
            assert cancel(post)["cancelledCount"] == 0
            cancel(send()[0], 409)
            raw = b"saved-image-bytes"
            body = (b'--chat\r\nContent-Disposition: form-data; name="message"\r\n\r\n{"text":"original","targets":[]}\r\n'
                    b'--chat\r\nContent-Disposition: form-data; name="files"; filename="image.png"\r\n'
                    b'Content-Type: image/png\r\n\r\n'+raw+b'\r\n--chat--\r\n')
            with build_opener(ProxyHandler({})).open(Request(base+"/api/"+route,body,
                    {"Content-Type":"multipart/form-data; boundary=chat"})) as response:
                original=json.load(response)["id"]
            dispatch=f"{route}/{original}/dispatch"
            req=dict(requestId=new_id(),targets=[a,a])
            api(dispatch,req,403)
            api(dispatch,dict(req,targets=[]),400,**view)
            api(f"topics/{other}/chat/{original}/dispatch",req,404,**view)
            assert api(dispatch,req,**view)==api(dispatch,req,**view)=={"id":original}
            api(dispatch,dict(req,requestId=new_id()),409,**view)
            assert db.execute("SELECT count(*) FROM chat_post WHERE body='original'").fetchone()==(1,)
            files,=db.execute("SELECT files FROM inbox JOIN chat_delivery d ON d.id=inbox.id WHERE d.post=?",(original,)).fetchone()
            assert Path(json.loads(files)[0]).read_bytes()==raw
            edit=dict(reuseFrom=original,attachmentKeys=["0"],targets=[b],text="edited",requestId=new_id())
            api(route,edit,403,**view)
            assert cancel(original)["cancelledCount"]==1
            api(route,edit,403)
            assert "先移除" in api(route,dict(edit,attachmentKeys=["3"]),409,**view)["error"]
            edited=api(route,edit,**view)["id"]
            assert edited!=original and api(route,edit,**view)["id"]==edited
            edited_file=json.loads(db.execute("SELECT files FROM chat_post WHERE id=?",(edited,)).fetchone()[0])[0]
            assert Path(edited_file).read_bytes()==raw
            db.execute("INSERT INTO settings VALUES(?, '1')",("chat_temp."+original,))
            db.commit()
            assert "先移除" in api(route,dict(edit,requestId=new_id()),409,**view)["error"]
            follow=dict(replyTo=edited,text="more",targets=[a])
            api(f"topics/{other}/chat",follow,403)
            follow_id=api(route,follow)["id"]
            assert db.execute("SELECT reply_to FROM chat_post WHERE id=?",(follow_id,)).fetchone()==(edited,)
            race=send()[0]
            barrier=Barrier(2)
            def dispatch_once(target):
                barrier.wait()
                return http(base,f"/api/{route}/{race}/dispatch",dict(requestId=new_id(),targets=[target]),**view)[0]
            with ThreadPoolExecutor(2) as pool:
                assert sorted(pool.map(dispatch_once,[a,b]))==[200,409]
            assert db.execute("SELECT count(*) FROM chat_delivery WHERE post=?",(race,)).fetchone()==(1,)
            print("PASS dispatch identity, concurrent dispatch, full reply ID, attachment reuse and scope")
            post, _ = send(a)
            db.execute("UPDATE chat_post SET source=? WHERE id=?", (b,post))
            db.commit()
            cancel(post,403)
            card, (cid,) = send(a)
            approval, (aid,) = send(a)
            db.execute("""INSERT INTO user_confirmations(id,topic,requester,name,project,request,status)
                          VALUES(?,?,?,'one',?,'{}','pending')""", (card,topic,a,str(repo)))
            db.execute("""INSERT INTO update_authorization(id,post,window,name,action,version,mode,status)
                          VALUES(?,?,?,'one','update','1','test','pending')""", (new_id(),approval,a))
            db.commit()
            cancel(card,403)
            cancel(approval,403)
            assert db.execute("SELECT count(*) FROM inbox WHERE id IN (?,?) AND state='pending'", (cid,aid)).fetchone()[0]==2
            print("PASS full-control page, topic, sender, cards, no recipients, offered, idempotence")
            post, (first, second) = send(a,b)
            db.execute("UPDATE inbox SET state='delivered' WHERE id=?", (first,))
            db.commit()
            result = cancel(post)
            assert result["cancelledCount"] == 1 and result["skipped"][0]["id"] == first
            api(route,dict(edit,reuseFrom=post,requestId=new_id()),403,**view)
            print(json.dumps(result,ensure_ascii=False))
            assert [r["delivery"] for r in result["receipts"]] == ["delivered","cancelled"]
            assert cancel(post,409)["error"] == "对方已接收，无法撤回"
            for state, offer in [("writing","claimed"),("pending","claimed"),("delivery_uncertain","cli-queued"),
                                 ("delivery_uncertain","pty-pointer"),("delivery_uncertain",None),("delivered",None)]:
                post, (rid,) = send(a)
                db.execute("UPDATE inbox SET state=?,native_offer=? WHERE id=?", (state,offer,rid))
                db.commit()
                assert cancel(post,409)["cancelledCount"] == 0
                assert db.execute("SELECT state FROM inbox WHERE id=?", (rid,)).fetchone()[0] == state
            print("PASS partial withdrawal, claimed, writing, queued, pointer, uncertain and delivered")
            def remote(state, checked):
                post, _ = send()
                rid, target = new_id(), new_id()
                db.execute("INSERT INTO chat_delivery(id,post,topic,target,name,remote) VALUES(?,?,?,?,'peer',1)", (rid,post,topic,target))
                db.execute("""INSERT INTO fed_group_mail(id,link,post,incoming,packet,target,delivery,checked)
                              VALUES(?,?,?,0,'{}',?,?,?)""", (rid,new_id(),post,target,state,checked))
                db.execute("INSERT INTO fed_send_file(id,dispatch,name,content) VALUES(?,?,'test',X'01')", (new_id(),rid))
                db.commit()
                return post, rid

            for state, checked in [("pending",0),("pending",1),("accepted",1),("delivered",1)]:
                post, rid = remote(state,checked)
                result = cancel(post,409 if checked else 200)
                assert result["receipts"][0]["delivery"] == (state if checked else "cancelled")
                assert db.execute("SELECT count(*) FROM fed_send_file WHERE dispatch=?", (rid,)).fetchone()[0] == checked
            print("PASS remote pending, checked, accepted, delivered, attachment references")
            with ThreadPoolExecutor(1) as executor:
                for cross in [False, True]*6:
                    if cross:
                        post, rid = remote("pending",0)
                    else:
                        post, (rid,) = send(a)
                    gate = Barrier(2, timeout=10)
                    def claim():
                        with closing(sqlite3.connect(path)) as conn:
                            gate.wait()
                            sql = ("UPDATE fed_group_mail SET checked=CAST(strftime('%s','now') AS INTEGER) WHERE id=? AND incoming=0 AND delivery='pending'"
                                   if cross else "UPDATE inbox SET state='writing',native_offer='claimed' WHERE id=? AND state='pending' AND acknowledged=0")
                            n = conn.execute(sql, (rid,)).rowcount
                            conn.commit()
                            return n
                    pending = executor.submit(claim)
                    gate.wait()
                    code, result = http(base, f"/api/{route}/{post}/cancel", {}, **view)
                    claimed = pending.result()
                    assert (code, result["cancelledCount"]) == ((409,0) if claimed else (200,1))
                    if cross:
                        assert db.execute("SELECT count(*) FROM fed_send_file WHERE dispatch=?", (rid,)).fetchone()[0]==claimed
            print("PASS six local and six remote concurrent claim/cancel races")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-cancel-") as tmp:
        check(Path(sys.argv[1]).resolve(), Path(tmp).resolve())
