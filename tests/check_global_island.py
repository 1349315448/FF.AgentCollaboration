"""Synthetic projects only. Pass a candidate DLL and evidence directory."""
from check_group_chat import agent,host,http,mcp,new_id
from pathlib import Path
from contextlib import closing
import os,sqlite3,sys,tempfile,subprocess,time,json

dll,out=map(lambda x:Path(x).resolve(),sys.argv[1:3])
out.mkdir(exist_ok=True,parents=True)
for width in map(int,sys.argv[3:] or [1440,1040,390]):
 with tempfile.TemporaryDirectory() as tmp:
    folder=Path(tmp)
    os.environ['LOCALAPPDATA']=str(folder/'profile')
    a,b,root=folder/'ProjectA',folder/'ProjectB',folder/'data'
    a.mkdir(); b.mkdir()
    with host(dll,root,a,startup_timeout=45) as base,closing(sqlite3.connect(root/'workbench.sqlite')) as db:
        def group(name,path):
            return http(base,'/api/topics',dict(name=name,project=str(path)))[1]['id']
        first=group("开发组",a)
        win,grant=agent(db,first,a,"开发")
        other,_=agent(db,first,a,"测试")
        db.execute("update topics set leader_window_id=? where id=?",(win,first))
        db.commit()
        def call(tool,**args):
            result=mcp(dll,root,grant,tool,**args)
            assert not result.get('isError'),result
        def chat(text,targets):
            assert http(base,f'/api/topics/{first}/chat',dict(text=text,targets=targets))[0]==200
        chat("我的原始问题",[])
        call('send_to_agent',target=other,message="请核对内部接口返回内容与跨项目权限")
        chat("普通讨论",[win])
        delivery=http(base,f'/api/topics/{first}/chat')[1][0]['receipts'][0]['id']
        db.execute("update inbox set native_offer='manual' where id=?",(delivery,));db.commit()
        call('receive_message',messageId=delivery)
        assert http(base,'/api/project',dict(path=str(b)),'PUT')[0]==200
        second=group("验收组",b)
        def wait(flag):
            for _ in range(400):
                if (folder/flag).exists():return
                assert proc.poll() is None
                time.sleep(.1)
            raise TimeoutError(flag)
        proc=subprocess.Popen(['node',str(Path(__file__).with_suffix('.cjs')),base,str(out),str(width),str(folder),first])
        try:
            wait("ready")
            call("request_user_confirmation",kind="approval",title="申请变更",summary="仅供测试，摘要不应外传")
            call("send_to_agent",target="@工作台用户",message="这里是回给用户的结果",replyTo=delivery,finalReply=False)
            call("report_task_status",messageId=delivery,status="completed")
            post=new_id()
            db.execute("insert into chat_post(id,topic,source,sender,project,body,files) values(?,?,'workbench-system','工作台',?,'异常停工测试','[]')",(post,first,str(a)))
            db.execute("insert into workbench_alert(id,post,kind,sender) values(?,?,'interrupt','开发')",(post,post))
            db.commit()
            chat('提醒刷新',[])
            assert 'alerts' not in http(base,'/api/state')[1]
            wait("expand")
            chat("刷新后仍保持展开",[])
            assert proc.wait(timeout=125)==0
        finally:
            if proc.poll() is None:proc.terminate();proc.wait()
