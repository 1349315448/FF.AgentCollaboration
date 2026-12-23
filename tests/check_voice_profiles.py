"""Isolated voice upgrade, switch, redaction, clear and restart. No provider connection."""
import json
import os
import sqlite3
import sys
import tempfile
from contextlib import closing, contextmanager
from pathlib import Path
from urllib.request import urlopen
from check_workbench import host, http, new_id


@contextmanager
def workbench(exe, directory):
    with host(exe, directory/"data", directory/"project", startup_timeout=60) as base:
        page=http(base,"/api/page",{},**{"X-FF-Page":"open"})[1]
        with urlopen(base+"/api/events?page="+page,timeout=120) as events:
            assert events.readline()
            def settings(body=None, expected=200, delete=None, **headers):
                path="/api/voice/settings"+(("/profiles/"+delete) if delete else "")
                status,result=http(base,path,body,"DELETE" if delete else "PUT" if body else "GET",
                    **{"X-FF-View":page,**headers})
                assert status==expected,(status,expected)
                raw=json.dumps(result)
                assert not any(key in raw for key in keys) and '"apiKey"' not in raw
                return result
            yield base,settings


def run(folder,exe,old):
    legacy=folder/"qwen"
    (legacy/"project").mkdir(parents=True)
    with workbench(old,legacy) as (_,settings):
        settings(dict(provider="qwen",model="qwen3.5-omni-flash-realtime",workspaceId="example",apiKey=keys[0]))
    with workbench(exe,legacy) as (_,settings):
        cfg=settings()
        assert cfg["voice"]=="" and cfg["keySuffix"]==keys[0][-4:] and cfg["workspaceId"]=="example"
        for invalid in [dict(style="other"),dict(addressAs="x"*13),dict(tone="x"*81)]:
            settings(cfg|invalid,400)
        cfg=settings(dict(cfg,addressAs="Boss",style="warm",tone="保持\n简短\x00"))
        assert cfg["keySuffix"]==keys[0][-4:] and cfg["tone"]=="保持简短" and cfg["addressAs"]=="Boss"
        print("PASS persona shared preferences / length / key retained")
        custom=settings(dict(cfg,model="user-alias"))
        assert custom["voice"]=="" and custom["keySuffix"]==keys[0][-4:]
        print("PASS Qwen upgrade and custom model use the model default without re-entering a key")
    (folder/"project").mkdir()
    with workbench(old,folder) as (base,settings):
        topic=http(base,"/api/topics",dict(name="测试组",project=str(folder/"project")))[1]["id"]
        first=settings(dict(enabled=True,provider="openai",apiKey=keys[0],allowedTopicIds=[topic]))
        if old!=exe:assert "profiles" not in first
    with workbench(exe,folder) as (_,settings):
        cfg=settings()
        assert cfg["keySuffix"]==keys[0][-4:] and cfg["profileName"]=="默认配置"
        assert cfg["allowedTopicIds"]==[topic] and not cfg["allowRemoteVoice"] and cfg["enabled"]
        if old!=exe:assert cfg["voice"]=="marin"
        choices={(g["provider"],model):[v["id"] for v in g["choices"]] for g in cfg["voiceCatalog"] for model in g["models"]}
        assert len(set(choices["openai","gpt-realtime-2.1-mini"]))==10
        omni=choices["qwen","qwen3.5-omni-flash-realtime"]
        assert len(set(omni))==56 and "Cherry" not in omni and "Tina" in omni
        assert "Cherry" in choices["qwen","qwen3-omni-flash-realtime-2025-09-15"]
        cfg=settings(dict(cfg,profileName="日常",voice="cedar"))
        settings(dict(cfg,voice="Tina"),400)
        settings(dict(cfg,model="user-alias"),400)
        assert settings()==cfg
        assert cfg["keySuffix"]==keys[0][-4:]
        settings(dict(cfg,endpoint="wss://other.invalid/v1"),400)
        settings(dict(cfg,profileId="made-up"),409)
        settings(dict(cfg,profileId="new"),400)
        add=dict(cfg,profileId="new",profileName="备用",provider="qwen",workspaceId="example",
                 model="qwen3.5-omni-flash-realtime",voice="")
        for bad in ("Cherry","cedar","Zane","unknown","tina"):
            settings(dict(add,voice=bad),400)
        settings(add,403,**{"X-FF-Window-Grant":"not-a-page"})
        empty=settings(add)
        assert not empty["hasKey"] and len(empty["profiles"])==2
        settings(cfg,409)
        second=settings(dict(empty,apiKey=keys[1],voice="Theo Calm"))
        assert second["voice"]=="Theo Calm" and second["profiles"][1]["voice"]=="cedar"
        settings(dict(second,workspaceId="changed"),400)
        assert second["keySuffix"]==keys[1][-4:]
        print("PASS old configuration, local permissions, no implicit key reuse, edit, stale and duplicate rejection")
    with workbench(exe,folder) as (_,settings):
        after=settings()
        assert after==second
        original=after["profiles"][1]
        first=settings(dict(after,profileId=original["id"],profileName=original["name"],provider=original["provider"],
            model=original["model"],voice=original["voice"],endpoint=None,workspaceId=None))
        assert first["voice"]=="cedar" and first["profiles"][1]["voice"]=="Theo Calm"
        first=settings(dict(first,voice=""))
        assert first["voice"]=="" and first["profiles"][1]["voice"]=="Theo Calm"
        print("PASS official voice lists, mismatched voices rejected, independent choices and model default")
        assert first["keySuffix"]==keys[0][-4:] and first["allowedTopicIds"]==[topic] and not first["allowRemoteVoice"]
        fresh=settings(dict(first,clearKey=True))
        assert not fresh["hasKey"] and fresh["profiles"][1]["keySuffix"]==keys[1][-4:]
        suffix="?version="+fresh["version"]
        stale=second["profileId"]+"?version="+second["version"]
        settings(expected=409,delete=stale)
        settings(expected=409,delete=fresh["profileId"]+suffix)
        target=second["profileId"]+suffix
        settings(expected=403,delete=target,**{"X-FF-Window-Grant":"not-a-page"})
        final=settings(delete=target)
        assert len(final["profiles"])==1 and not final["hasKey"]
        with closing(sqlite3.connect(folder/"data"/"workbench.sqlite")) as db:
            raw=db.execute("SELECT value FROM settings WHERE key='voice_settings'").fetchone()[0]
            assert all(x not in raw for x in [*keys,"日常","备用","gpt-realtime"])
        print("PASS restart, switch back, clear only selected, guarded delete, encrypted settings")
    with workbench(exe,folder) as (_,settings):
        assert settings()["voice"]==""
        print("PASS explicit OpenAI model default stays selected after restart")


if __name__=="__main__":
    for name in list(os.environ):
        if name.startswith("FF_"):del os.environ[name]
    keys=["dummy-"+new_id()+suffix for suffix in ("AAA1","BBB2")]
    with tempfile.TemporaryDirectory() as tmp:
        os.environ["LOCALAPPDATA"]=str(Path(tmp)/"profile")
        run(Path(tmp),Path(sys.argv[1]).resolve(),Path(sys.argv[-1]).resolve())
