from pathlib import Path
import sys
from check_workbench import host,http,new_id
import sqlite3,tempfile,os,subprocess
from check_group_chat import agent
from contextlib import closing
from urllib.request import urlopen
p=Path(__file__).parent
out=Path(sys.argv[2]).resolve()
out.mkdir(exist_ok=True)
with tempfile.TemporaryDirectory() as tmp:
 os.environ["LOCALAPPDATA"]=str(Path(tmp)/"profile")
 folder=Path(tmp)/"Project"
 folder.mkdir()
 root=folder.parent/"data"
 with host(Path(sys.argv[1]),root,folder,startup_timeout=65) as base,closing(sqlite3.connect(root/"workbench.sqlite")) as db:
  a,b=[http(base,"/api/topics",dict(name=n,project=str(folder)))[1]["id"] for n in ["设计组","交付组"]]
  agent(db,a,folder,"小林");agent(db,b,folder,"小张");db.commit()
  page=http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]
  with urlopen(base+"/api/events?page="+page,timeout=50) as s:
   assert s.readline()
   assert http(base,"/api/voice/settings",dict(enabled=True,allowedTopicIds=[a,b],apiKey="dummy-"+new_id(),endpoint="wss://127.0.0.1:1/mock",provider="openai"),"PUT",**{"X-FF-View":page})[0]==200
  subprocess.run(["node",p/"check_voice_briefing.cjs",base,out],check=True,timeout=240)
  assert db.execute("select count(*) from inbox").fetchone()[0]==0
