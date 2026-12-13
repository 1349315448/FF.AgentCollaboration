"""From repo root after dotnet restore. Only the isolated build emits X-Sql."""
from pathlib import Path
import subprocess,sqlite3,json,time,tempfile
from check_group_chat import host,http,agent
from urllib.request import urlopen
from uuid import uuid4
cache=tempfile.TemporaryDirectory(prefix='state-benchmark-')
root=Path(cache.name).resolve()
proj=Path("src/FF.AgentCollaboration").resolve()
out=root/'measure'
out.mkdir(exist_ok=True)
target=out/'measure.targets'
items=[]
for f in ['Infrastructure/Storage/LocalState.cs','Presentation/Http/WorkbenchEndpoints.cs']:
    s=(proj/f).read_text('utf8')
    if 'LocalState' in f:
        s=s.replace('private SqliteCommand Command','[ThreadStatic] internal static int Count;\n    private SqliteCommand Command').replace('var command = database.CreateCommand();','Count++; var command = database.CreateCommand();')
    else:
        s=s.replace('int? recent, Workbench workbench) =>','int? recent, Workbench workbench,HttpContext context) => { LocalState.Count=0; var value=').replace('Math.Clamp(recent ?? 6, 1, 30)));','Math.Clamp(recent ?? 6, 1, 30)); context.Response.Headers["X-Sql"]=LocalState.Count.ToString(); return value; });')
    path=out/Path(f).name
    path.write_text(s,'utf8')
    items.append(f'<Compile Remove="{f}"/><Compile Include="{path}"/>')
target.write_text('<Project><ItemGroup>'+''.join(items)+'</ItemGroup></Project>')
subprocess.run(['dotnet','build',proj,'--no-restore','-p:CustomAfterMicrosoftCommonTargets='+str(target),'-p:IntermediateOutputPath='+str(out/'obj')+'/', '-o',out/'bin','-v:q'],check=True)
exe=out/'bin/FF.AgentCollaboration.dll'
with tempfile.TemporaryDirectory(dir=root) as folder:
    project=root/'repo'
    project.mkdir(exist_ok=True)
    state=Path(folder)/'state'
    with host(exe,state,project,startup_timeout=40) as base:
        topic=http(base,'/api/topics',dict(name="perf",project=str(project)))[1]['id']
        db=sqlite3.connect(state/'workbench.sqlite')
        for i in range(1,51):
            w,_=agent(db,topic,project,f'bench{i:02}')
            db.execute("UPDATE windows SET auto_receive=1 WHERE id=?",(w,))
            for j in range(2):
                db.execute("INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id) VALUES(?,?,?,?,?,'[]',0,'pending',?)",(uuid4().hex,'local',w,'sender',str(j),topic))
            if i not in (1,10,50):continue
            db.commit()
            times=[]
            for k in range(45):
                start=time.perf_counter()
                with urlopen(base+'/api/state?topic='+topic) as res:
                    data=res.read()
                    count=res.headers['X-Sql']
                if k>=10:times.append((time.perf_counter()-start)*1000)
                windows=json.loads(data)['windows']
                assert len(windows)==i and all([m['text'] for m in x['inbox']]==['0','1'] for x in windows)
            assert all(x['canMergeBatch'] for x in windows)
            print(i,count,len(data),round(sorted(times)[33],2),sum(x['canMergeBatch'] for x in windows),flush=True)
        db.close()

cache.cleanup()
