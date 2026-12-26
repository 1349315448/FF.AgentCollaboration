"""Assemble the two importable operations plugins from an explicit source list."""
import hashlib
import json
import os
from pathlib import Path
import re
from uuid import uuid4
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parents[1]
PLUGINS = {
    "workbench-release": ["manifest.mjs", "github.mjs", "cache.mjs", "history.mjs"],
    "signaling-updater": [],
}


def package(name, modules, destination):
    source = ROOT / "plugins" / name
    files = {
        "ff-plugin.json": source / "ff-plugin.json",
        f"skills/{name}/SKILL.md": source / "skills" / name / "SKILL.md",
        "mcp/stdio.mjs": ROOT / "plugins" / "shared" / "stdio.mjs",
        **{f"mcp/{module}": source / "mcp" / module for module in ["server.mjs", *modules]},
    }
    manifest = json.loads(files["ff-plugin.json"].read_text(encoding="utf8"))
    version = manifest["version"]
    if manifest["id"] != f"ff-{name}" or not re.fullmatch(r"\d+\.\d+\.\d+", version):
        raise ValueError("Invalid operations plugin ID or version")
    output = destination / f"ff-{name}-{version}.zip"
    temporary = destination / (output.name + "." + uuid4().hex + ".tmp")
    try:
        with ZipFile(temporary, "x", ZIP_DEFLATED) as archive:
            for relative, original in sorted(files.items()):
                if original.is_symlink():
                    raise ValueError("Plugin source must be a normal file")
                entry = ZipInfo(relative)
                entry.create_system = 3
                entry.external_attr = 0o100644 << 16
                archive.writestr(entry, original.read_bytes(), compress_type=ZIP_DEFLATED, compresslevel=9)
        os.replace(temporary, output)
    finally:
        temporary.unlink(missing_ok=True)
    print(hashlib.sha256(output.read_bytes()).hexdigest(), output.relative_to(ROOT).as_posix())


if __name__ == "__main__":
    destination = ROOT / "output" / "plugins"
    destination.mkdir(parents=True, exist_ok=True)
    for name, modules in PLUGINS.items():
        package(name, modules, destination)
