"""Verify isolated text-secret storage, controls and managed stdio projection on Windows."""

from contextlib import closing
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
from unittest.mock import patch
from uuid import uuid4

from check_group_chat import agent, host, http


def verify(executable, artifacts):
    artifacts.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=artifacts, prefix="case-") as folder:
        case = Path(folder)
        hook = case / "hook"
        hook.mkdir()
        (hook / "hook.csproj").write_text('''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
          <TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
          </PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" />
          </ItemGroup></Project>''',encoding="utf-8")
        (hook / "SecretProjectionHook.cs").write_bytes(Path(__file__).with_name("SecretProjectionHook.cs").read_bytes())
        (hook / "NuGet.config").write_text("<configuration><packageSources><clear/></packageSources></configuration>", encoding="utf-8")
        with patch.dict(os.environ, NUGET_SCRATCH=str(case / "nuget-scratch")):
            subprocess.run(["dotnet", "build", str(hook / "hook.csproj"), "--configfile", str(hook / "NuGet.config"),
                            "-p:NuGetAudit=false"], check=True, timeout=45)
        project, other = case / "project", case / "other"
        project.mkdir()
        other.mkdir()
        state = case / "state"
        value, fallback, card = ["ff-test-" + uuid4().hex for _ in range(3)]
        value += '"\\密😀\n\t<>&'
        with patch.dict(os.environ, LOCALAPPDATA=str(case / "local-app"),FF_TEST_SECRET_PROJECTION=str(case),
                        DOTNET_STARTUP_HOOKS=str(hook / "bin/Debug/net10.0/hook.dll")), \
                host(executable, state, project, startup_timeout=35) as base, \
                closing(sqlite3.connect(state / "workbench.sqlite")) as db:
            code, topic = http(base, "/api/topics", {"project":str(project),"name":"密钥与回复验证"})
            assert code == 200, topic
            code, external = http(base, "/api/topics", {"project":str(other),"name":"第二项目"})
            assert code == 200, external
            first, grant = agent(db,topic["id"],project,"工具 Agent")
            second, second_grant = agent(db,external["id"],other,"第二项目 Agent")
            reader, reader_grant = agent(db,topic["id"],project,"只读 Agent")
            db.execute("INSERT INTO settings(key,value) VALUES(?, '1')", ("peer_reader." + reader,))
            db.commit()
            agent_call=lambda action, body, key: http(base,"/api/agent/commands/"+action, body,
                                                       **{"X-FF-Window-Grant":key})
            assert http(base,"/api/secrets")[0]==403
            assert agent_call("list_secrets",{},grant)[0]==403
            assert agent_call("request_user_confirmation",{"kind":"secret_create","secretName":"CARD_TEST",
                "title":"创建卡片测试密钥","summary":"测试用途"},grant)[0]==403
            assert agent_call("send_to_agent",{"target":"@只读 Agent","message":"需要回复的 Agent 消息"},grant)[0]==200
            (case/"fixture.cjs").write_text(r'''const {createHash}=require("node:crypto");
const readline=require("node:readline");
readline.createInterface({input:process.stdin}).on("line",line=>{
 const msg=JSON.parse(line), value=process.env.TEST_VAULT_TOKEN||"";
 const relaxed=JSON.stringify({sample:value,ok:"keep"});
 const escaped=relaxed.replace(/[\u0080-\uFFFF<>&]/g, char=>"\\u"+char.charCodeAt(0).toString(16).padStart(4,"0"));
 const defaults=escaped.replace(/\\(.)/g,(match,char)=>char==='"'?"\\u0022":match);
 console.error(value);
 console.log(JSON.stringify({jsonrpc:"2.0",id:msg.id,result:{hash:createHash("sha256").update(value).digest("hex"),text:value,
  relaxed,defaults,nested:JSON.stringify({outer:JSON.stringify({embedded:escaped})}),
  prose:"before "+escaped+" after", data:{[value]:value,number:42,ok:true,normal:"literal \\n and 汉字"},
  inheritedGrant:!!process.env.FF_P0_WINDOW_GRANT}}));
});
''',encoding="utf-8")
            subprocess.run(["node", str(Path(__file__).with_suffix(".cjs")), base, str(case), str(artifacts),
                            topic["id"],first,second,reader], check=True, timeout=135,
                           env={**os.environ,"FF_TEST_SECRET_VALUE":value,"FF_TEST_SECRET_FALLBACK":fallback,"FF_TEST_SECRET_CARD":card,
                                "FF_TEST_GRANT":grant,"FF_TEST_SECOND_GRANT":second_grant,"FF_TEST_READER_GRANT":reader_grant})
            rows = db.execute("SELECT typeof(ciphertext),name,length(ciphertext) FROM managed_secrets").fetchall()
            assert rows and all(kind=="blob" and length>32 for kind,_,length in rows), rows
            for file in state.rglob("*"):
                if file.is_file() and file != state / "workbench.lock":
                    data = file.read_bytes()
                    assert all(secret.encode() not in data and secret.encode("utf-16le") not in data for secret in (value,fallback,card)), file
            assert db.execute("SELECT COUNT(*) FROM user_confirmations WHERE status='completed'").fetchone()[0]==1
            assert hashlib.sha256(value.encode()).hexdigest().encode() not in (state/"workbench.sqlite").read_bytes()
            print("PASS ciphertext BLOBs, sanitized card and metadata; SQLite/WAL and managed artifacts contain no fixture plaintext")


if __name__ == "__main__":
    verify(str(Path(sys.argv[1]).resolve()),Path(sys.argv[2]).resolve())
