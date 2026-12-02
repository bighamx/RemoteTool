"""Check or synchronize maintained phone clients/docs into explicit skill directories."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import tempfile
import uuid


SOURCE = Path(__file__).resolve().parent / "hermes_skill"


def synchronize(destination, codex=False, apply=False):
    destination = Path(destination)
    expected = "remotetool-phone-control" if codex else "android-phone-ui-automation"
    entry = destination / "SKILL.md"
    if not entry.is_file() or f"name: {expected}" not in entry.read_text(encoding="utf-8-sig"):
        raise ValueError("Destination must be the existing matching phone skill")
    mapping = {
        "scripts/phone_mcp.py": "scripts/phone_mcp.py",
        "scripts/phone_ui.py": "scripts/phone_ui.py",
        "references/protocol.md": "references/protocol.md",
        "SKILL.md": "references/ui-workflow.md" if codex else "SKILL.md",
    }
    changed = []
    manifest = []
    for relative, target in mapping.items():
        data = (SOURCE / relative).read_bytes()
        installed = destination / target
        if not installed.is_file() or installed.read_bytes() != data:
            changed.append((installed, data))
        manifest.append({"source": str(SOURCE / relative), "installed": target,
                         "sha256": hashlib.sha256(data).hexdigest()})
    backup = None
    if apply:
        manifest_file = destination / "references/source-manifest.json"
        replacements = changed + [(manifest_file, json.dumps(manifest, indent=2).encode("utf-8"))]
        staged = []
        committed = []
        try:
            # Only maintained files are backed up. Credentials and session caches stay put.
            backup = Path(tempfile.mkdtemp(prefix="remotetool-skill-backup-"))
            for installed, data in replacements:
                relative = installed.relative_to(destination)
                if installed.is_file():
                    saved = backup / relative
                    saved.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(installed, saved)
                installed.parent.mkdir(parents=True, exist_ok=True)
                temp = installed.with_name(installed.name + "." + uuid.uuid4().hex + ".tmp")
                staged.append((installed, temp))
                temp.write_bytes(data)
            for installed, temp in staged:
                os.replace(temp, installed)
                committed.append(installed)
        except OSError:
            for installed in reversed(committed):
                saved = backup / installed.relative_to(destination)
                if saved.is_file():
                    shutil.copy2(saved, installed)
                else:
                    installed.unlink(missing_ok=True)
            raise
        finally:
            for _, temp in staged:
                temp.unlink(missing_ok=True)
    return {"destination": str(destination), "changed": [str(p.relative_to(destination)) for p, _ in changed],
            "applied": apply, "backup": str(backup) if backup else None,
            "runtime_reload_verified": False}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    target = parser.add_mutually_exclusive_group(required=True)
    target.add_argument("--codex-skill", type=Path)
    target.add_argument("--hermes-skill", type=Path)
    parser.add_argument("--apply", action="store_true")
    args = parser.parse_args()
    result = synchronize(args.codex_skill or args.hermes_skill, bool(args.codex_skill), args.apply)
    print(json.dumps(result, ensure_ascii=False))
    return 0 if args.apply or not result["changed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
