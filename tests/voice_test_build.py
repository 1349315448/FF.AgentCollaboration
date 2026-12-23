"""Test-only MSBuild overlay. No trust-store, release source or global config changes."""
from pathlib import Path
import subprocess,sys

target=Path(sys.argv[1]).resolve()
target.mkdir(exist_ok=True,parents=True)
project=Path(__file__).resolve().parents[1]/"src"/"FF.AgentCollaboration"
text=(project/"Application/VoiceProvider.cs").read_text("utf8")
source=target.parent/"VoiceProvider.test.cs"
source.write_text(text.replace("return url.Uri;", """if(url.Host!="127.0.0.1")throw new InvalidOperationException();
        socket.Options.RemoteCertificateValidationCallback=(_,cert,_,_)=>cert!=null &&
            cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256)==Environment.GetEnvironmentVariable("MOCK_CERT");
        return url.Uri;"""),encoding="utf8")
subprocess.run(["dotnet","build",project,"--no-restore","-c","Debug","-o",target,
    "-p:CustomAfterMicrosoftCommonTargets="+str(Path(__file__).resolve().with_name("voice-loopback.targets")),
    "-p:VoiceTestSource="+str(source)],check=True)
