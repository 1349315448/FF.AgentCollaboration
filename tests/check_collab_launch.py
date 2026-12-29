"""Read generated CLI overrides without starting a real conversation. Python 3.11+ or tomli."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
try:
    import tomllib
except ImportError:
    import tomli as tomllib


def launches(dll, project):
    fixture = project / "launch.csproj"
    fixture.write_text("""<Project Sdk="Microsoft.NET.Sdk">
        <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType>
          <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
        <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>
        </Project>""")
    (project / "Program.cs").write_bytes(Path(__file__).with_name("CollabLaunchFixture.cs").read_bytes())
    (project / "NuGet.Config").write_text("<configuration><packageSources><clear/></packageSources></configuration>")
    env = {k:v for k,v in os.environ.items() if not k.startswith("FF_")}
    subprocess.run(["dotnet", "build", "-m:1", "-v:q", "--disable-build-servers", "-p:UseSharedCompilation=false",
                    "-p:NuGetAudit=false"], cwd=project, env=env, check=True)
    output = subprocess.check_output(["dotnet", project / "bin/Debug/net10.0/launch.dll", dll, project],
                                     cwd=project, env=env, text=True, encoding="utf8")
    return [json.loads(row) for row in output.splitlines()]


def config(args):
    return tomllib.loads("\n".join(args[i+1] for i, arg in enumerate(args) if arg == "-c"))


def verify(rows):
    allowed = {"collab_help", "collab_read", "receive_message", "report_task_status",
               "send_local_message", "request_user_confirmation", "list_plugin_tools", "call_plugin_tool", "action_plan"}
    assert len(rows) == 32
    assert len({(r["engineName"],r["mode"],r["fresh"],r["explicitPolicy"]) for r in rows}) == 32
    for row in rows:
        native, platform = config(row["argv"]), config(row["platformArgs"])
        assert native == platform, (row["engineName"], row["mode"], row["fresh"])
        policy = row["explicitPolicy"]
        assert native["approval_policy"] == (row["mode"] if not policy else "never" if policy == "never" else "on-request")
        assert row["startup"] == (policy or ("never" if row["mode"] == "never" else "ask"))
        bridge = native["mcp_servers"]["ff_collab"]
        assert bridge["default_tools_approval_mode"] == "prompt"
        assert bridge["tools"] == {tool:{"approval_mode":"approve"} for tool in allowed}
        assert bridge["env_vars"] == ["FF_P0_WINDOW_GRANT"] and "unused" not in json.dumps(bridge)
        assert "workbench-mcp" in bridge["args"]
        third = native["mcp_servers"]["third_party"]
        assert not {"tools","default_tools_approval_mode"}.intersection(third)
        assert third["env"]["FF_P0_WINDOW_GRANT"] == ""
    print("PASS 32 launch pairs, native/platform, fresh/resumed, explicit/inherited, never/on-request, managed MCP unchanged")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-launch-") as tmp:
        verify(launches(Path(sys.argv[1]).resolve(), Path(tmp)))
