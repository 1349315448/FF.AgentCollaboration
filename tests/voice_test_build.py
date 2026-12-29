"""Test-only MSBuild overlay. No trust-store, release source or global config changes."""
from pathlib import Path
import subprocess,sys

target=Path(sys.argv[1]).resolve()
target.mkdir(exist_ok=True,parents=True)
project=Path(__file__).resolve().parents[1]/"src"/"FF.AgentCollaboration"
text=(project/"Application/Voice/VoiceProvider.cs").read_text("utf8")
source=target.parent/"VoiceProvider.test.cs"
pin="""AllowAutoRedirect=false,UseCookies=false,UseProxy=false,
        ServerCertificateCustomValidationCallback=(req,cert,_,_)=>req.RequestUri?.Host=="127.0.0.1" && cert!=null &&
            cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256)==Environment.GetEnvironmentVariable("MOCK_CERT")"""
assert text.count("AllowAutoRedirect=false,UseCookies=false")==1
source.write_text(text.replace("AllowAutoRedirect=false,UseCookies=false",pin),encoding="utf8")
asr=target.parent/"VoiceTranscriber.test.cs"
tls="""AllowAutoRedirect=false,UseCookies=false,UseProxy=false,
        SslOptions=new() {RemoteCertificateValidationCallback=(_,cert,_,_)=>cert!=null &&
            cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256)==Environment.GetEnvironmentVariable("MOCK_CERT")}"""
asr.write_text((project/"Application/Voice/VoiceTranscriber.cs").read_text("utf8")
    .replace("AllowAutoRedirect=false,UseCookies=false",tls)
    .replace("await ws.ConnectAsync(Address(),", 'if(Address().Host!="127.0.0.1")throw new InvalidOperationException();await ws.ConnectAsync(Address(),'),encoding="utf8")
rtc=target.parent/"VoiceRealtime.test.cs"
rtc.write_text((project/"Application/Voice/VoiceRealtime.cs").read_text("utf8")
    .replace("AllowAutoRedirect=false,UseCookies=false",tls)
    .replace("await ws.ConnectAsync(Address(),", 'if(Address().Host!="127.0.0.1")throw new InvalidOperationException();await ws.ConnectAsync(Address(),'),encoding="utf8")
subprocess.run(["dotnet","build","/m:1","-p:UseSharedCompilation=false","-p:RealtimeTestSource="+str(rtc),project,"--no-restore","-c","Debug","-o",target,
    "-p:CustomAfterMicrosoftCommonTargets="+str(Path(__file__).resolve().with_name("voice-loopback.targets")),
    "-p:VoiceTestSource="+str(source),"-p:AsrTestSource="+str(asr)],check=True)
