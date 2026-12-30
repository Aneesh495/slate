#!/usr/bin/env python3
"""Build a deterministic framework-dependent CLI evidence ZIP."""
import argparse
import hashlib
import re
import stat
import zipfile
from pathlib import Path


def package(publish, root, output, head, tree):
    for value in (head, tree):
        if re.fullmatch(r"[0-9a-f]{40}", value) is None:
            raise ValueError("expected exact Git object SHA")
    entries = {}
    for path in sorted(publish.rglob("*")):
        if path.is_symlink():
            raise ValueError(f"unexpected symbolic link: {path.name}")
        if path.is_file() and path.suffix != ".pdb":
            name = "bin/" + path.relative_to(publish).as_posix()
            entries[name] = path.read_bytes()
    required = {"bin/Slate.Cli.dll", "bin/Slate.Cli.runtimeconfig.json",
                "bin/Slate.Cli.deps.json", "bin/Slate.Core.dll", "bin/Slate.Engine.dll"}
    if not required <= entries.keys():
        raise ValueError("published CLI is incomplete")
    entries.update({
        "LICENSE": (root / "LICENSE").read_bytes(),
        "README.md": (root / "docs/grouped-batch.md").read_bytes(),
        "verify_batch_cli.py": (root / "tools/verify_batch_cli.py").read_bytes(),
        "source-head.txt": (head + "\n").encode(),
        "source-tree.txt": (tree + "\n").encode(),
    })
    entries["SHA256SUMS"] = "".join(
        f"{hashlib.sha256(data).hexdigest()}  {name}\n"
        for name, data in sorted(entries.items())
    ).encode()
    with zipfile.ZipFile(output, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for name, data in sorted(entries.items()):
            entry = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
            entry.create_system = 3
            mode = 0o755 if name == "bin/Slate.Cli" else 0o644
            entry.external_attr = (stat.S_IFREG | mode) << 16
            archive.writestr(entry, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
    print(f"Slate CLI kit: {len(entries)} entries, {output.stat().st_size} bytes")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--publish", type=Path, required=True)
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--head", required=True)
    parser.add_argument("--tree", required=True)
    args = parser.parse_args()
    package(args.publish, args.root, args.output, args.head, args.tree)
