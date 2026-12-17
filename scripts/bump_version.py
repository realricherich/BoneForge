#!/usr/bin/env python3
"""
BoneForge semantic versioner & release packer (4-part version: A.B.C.D).

Versioning rules (resetting all trailing segments to 0 whenever an earlier segment increments):
- 4th part (*.*.*.<value>): Minor fixes                                    (--bump minor-fix)
- 3rd part (*.*.<value>.*): Major fixes and/or minor additions/changes     (--bump major-fix | minor-change)
- 2nd part (*.<value>.*.*): Major updates and additions                    (--bump major-update)
- 1st part (<value>.*.*.*): Complete reworks for systems or functionality  (--bump rework)
"""

from __future__ import annotations

import argparse
import json
import re
import time
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CSPROJ_PATH = ROOT / "BoneForge" / "BoneForge.csproj"
PLUGIN_MANIFEST_PATH = ROOT / "BoneForge" / "BoneForge.json"
PUBLIC_PLUGIN_DIR = ROOT / "public" / "devPlugin" / "BoneForge"
PUBLIC_MANIFEST_PATH = PUBLIC_PLUGIN_DIR / "BoneForge.json"
REPO_JSON_PATH = ROOT / "public" / "repo.json"
LATEST_ZIP_PATH = PUBLIC_PLUGIN_DIR / "latest.zip"
DEVPLUGIN_ZIP_PATH = ROOT / "BoneForge" / "devPlugin" / "BoneForge.zip"

VERSION_RE = re.compile(r"^(\d+)\.(\d+)\.(\d+)\.(\d+)$")

BUMP_TIERS: dict[str, int] = {
    "rework": 0,
    "major-rework": 0,
    "major-update": 1,
    "major-addition": 1,
    "major-fix": 2,
    "minor-change": 2,
    "minor-addition": 2,
    "minor-fix": 3,
}


def read_current_version() -> tuple[int, int, int, int]:
    text = CSPROJ_PATH.read_text(encoding="utf-8")
    m = re.search(r"<Version>\s*([^<\s]+)\s*</Version>", text)
    if not m:
        return (1, 0, 0, 0)
    vm = VERSION_RE.match(m.group(1))
    if not vm:
        return (1, 0, 0, 0)
    return tuple(int(x) for x in vm.groups())  # type: ignore[return-value]


def compute_bumped_version(tier: str) -> str:
    key = tier.strip().lower()
    if key not in BUMP_TIERS:
        valid = ", ".join(sorted(BUMP_TIERS))
        raise ValueError(f"Unknown bump tier '{tier}'. Valid tiers: {valid}")

    parts = list(read_current_version())
    idx = BUMP_TIERS[key]
    parts[idx] += 1
    for i in range(idx + 1, 4):
        parts[i] = 0
    return f"{parts[0]}.{parts[1]}.{parts[2]}.{parts[3]}"


def apply_version(version: str, timestamp: int | None = None) -> None:
    if not VERSION_RE.match(version):
        raise ValueError(f"Invalid 4-part version: {version}")

    ts = timestamp if timestamp is not None else int(time.time())

    # 1. BoneForge/BoneForge.csproj
    csproj_text = CSPROJ_PATH.read_text(encoding="utf-8")
    new_csproj, count = re.subn(
        r"<Version>[^<]*</Version>",
        f"<Version>{version}</Version>",
        csproj_text,
        count=1,
    )
    if count == 0:
        raise RuntimeError("Could not locate <Version> tag in BoneForge.csproj")
    CSPROJ_PATH.write_text(new_csproj, encoding="utf-8")

    # 2. BoneForge/BoneForge.json
    plugin_manifest = json.loads(PLUGIN_MANIFEST_PATH.read_text(encoding="utf-8"))
    plugin_manifest["AssemblyVersion"] = version
    PLUGIN_MANIFEST_PATH.write_text(
        json.dumps(plugin_manifest, indent=2) + "\n", encoding="utf-8"
    )

    # 3. public/devPlugin/BoneForge/BoneForge.json
    public_manifest = json.loads(PUBLIC_MANIFEST_PATH.read_text(encoding="utf-8"))
    public_manifest["AssemblyVersion"] = version
    PUBLIC_MANIFEST_PATH.write_text(
        json.dumps(public_manifest, indent=2) + "\n", encoding="utf-8"
    )

    # 4. public/repo.json
    repo_list = json.loads(REPO_JSON_PATH.read_text(encoding="utf-8"))
    for entry in repo_list:
        if entry.get("InternalName") == "BoneForge":
            entry["AssemblyVersion"] = version
            entry["TestingAssemblyVersion"] = version
            entry["LastUpdate"] = ts
    REPO_JSON_PATH.write_text(json.dumps(repo_list, indent=2) + "\n", encoding="utf-8")


def repack_zips() -> None:
    files = [
        ("BoneForge.dll", zipfile.ZIP_DEFLATED),
        ("BoneForge.deps.json", zipfile.ZIP_DEFLATED),
        ("BoneForge.json", zipfile.ZIP_DEFLATED),
        ("images/icon.png", zipfile.ZIP_STORED),
    ]

    DEVPLUGIN_ZIP_PATH.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(DEVPLUGIN_ZIP_PATH, "w") as zf:
        for rel, comp in files:
            zf.write(
                PUBLIC_PLUGIN_DIR / rel,
                arcname=f"BoneForge/{rel}",
                compress_type=comp,
                compresslevel=9 if comp == zipfile.ZIP_DEFLATED else None,
            )

    with zipfile.ZipFile(LATEST_ZIP_PATH, "w") as zf:
        for rel, comp in files:
            zf.write(
                PUBLIC_PLUGIN_DIR / rel,
                arcname=rel,
                compress_type=comp,
                compresslevel=9 if comp == zipfile.ZIP_DEFLATED else None,
            )

    for zp in (DEVPLUGIN_ZIP_PATH, LATEST_ZIP_PATH):
        with zipfile.ZipFile(zp, "r") as zf:
            bad = zf.testzip()
            if bad is not None:
                raise RuntimeError(f"Zip verification failed for {zp}: {bad}")


def main() -> None:
    parser = argparse.ArgumentParser(description="BoneForge version & zip manager")
    parser.add_argument(
        "--bump",
        choices=sorted(BUMP_TIERS),
        help=(
            "Bump version tier and reset trailing segments to 0: "
            "minor-fix (*.*.*.X), major-fix/minor-change (*.*.X.0), "
            "major-update (*.X.0.0), rework (X.0.0.0)"
        ),
    )
    parser.add_argument("--apply-version", type=str, help="Explicitly apply a 4-part version")
    parser.add_argument("--repack-only", action="store_true", help="Only repack plugin zips")
    args = parser.parse_args()

    if args.repack_only:
        repack_zips()
        print("Repacked BoneForge.zip and latest.zip successfully.")
        return

    if args.apply_version:
        apply_version(args.apply_version)
        print(f"Applied version {args.apply_version}")
        return

    if args.bump:
        next_ver = compute_bumped_version(args.bump)
        apply_version(next_ver)
        print(f"Bumped version to {next_ver} ({args.bump})")
        return

    parser.print_help()


if __name__ == "__main__":
    main()
