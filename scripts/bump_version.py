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
import sys
import time
import urllib.request
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CSPROJ_PATH = ROOT / "BoneForge" / "BoneForge.csproj"
MODULE_PROPS_PATH = ROOT / "BoneForge" / "BoneForge.Module.props"
PLUGIN_MANIFEST_PATH = ROOT / "BoneForge" / "BoneForge.json"
PUBLIC_PLUGIN_DIR = ROOT / "public" / "devPlugin" / "BoneForge"
PUBLIC_MANIFEST_PATH = PUBLIC_PLUGIN_DIR / "BoneForge.json"
PUBLIC_DEPS_PATH = PUBLIC_PLUGIN_DIR / "BoneForge.deps.json"
REPO_JSON_PATH = ROOT / "public" / "repo.json"
LATEST_ZIP_PATH = PUBLIC_PLUGIN_DIR / "latest.zip"
DEVPLUGIN_ZIP_PATH = ROOT / "BoneForge" / "devPlugin" / "BoneForge.zip"
GITHUB_REPO_JSON_URL = "https://raw.githubusercontent.com/realricherich/BoneForge/main/public/repo.json"

MODULAR_DLLS = [
    "BoneForge.dll",
    "BoneForge.Models.dll",
    "BoneForge.Externals.dll",
    "BoneForge.GameData.dll",
    "BoneForge.Api.dll",
    "BoneForge.Runtime.dll",
    "BoneForge.Windows.dll",
]

VERSION_RE = re.compile(r"^(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?$")
STRICT_VERSION_RE = re.compile(r"^(\d+)\.(\d+)\.(\d+)\.(\d+)$")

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


def parse_version(raw: str | None) -> tuple[int, int, int, int] | None:
    if not raw:
        return None
    vm = VERSION_RE.match(raw.strip())
    if not vm:
        return None
    parts = [int(x) for x in vm.groups(default="0")]
    return (parts[0], parts[1], parts[2], parts[3])


def format_version(parts: tuple[int, int, int, int]) -> str:
    return f"{parts[0]}.{parts[1]}.{parts[2]}.{parts[3]}"


def read_current_version() -> tuple[int, int, int, int]:
    text = CSPROJ_PATH.read_text(encoding="utf-8")
    m = re.search(r"<Version>\s*([^<\s]+)\s*</Version>", text)
    parsed = parse_version(m.group(1)) if m else None
    return parsed if parsed is not None else (1, 0, 0, 0)


def read_github_version() -> tuple[int, int, int, int] | None:
    try:
        bust_url = f"{GITHUB_REPO_JSON_URL}?t={int(time.time())}"
        req = urllib.request.Request(
            bust_url,
            headers={
                "User-Agent": "BoneForge-Versioner/1.0",
                "Cache-Control": "no-cache, no-store, max-age=0",
                "Pragma": "no-cache",
            },
        )
        with urllib.request.urlopen(req, timeout=8) as resp:
            data = json.loads(resp.read().decode("utf-8"))
        if isinstance(data, list):
            for entry in data:
                if isinstance(entry, dict) and entry.get("InternalName") == "BoneForge":
                    return parse_version(str(entry.get("AssemblyVersion", "")))
    except Exception as exc:
        print(f"Warning: failed to read GitHub version from {GITHUB_REPO_JSON_URL}: {exc}", file=sys.stderr)
        return None
    return None


def collect_local_versions() -> dict[str, tuple[int, int, int, int] | None]:
    versions: dict[str, tuple[int, int, int, int] | None] = {}
    versions["BoneForge.csproj"] = read_current_version()

    try:
        props_text = MODULE_PROPS_PATH.read_text(encoding="utf-8")
        pm_ver = re.search(r"<Version>\s*([^<\s]+)\s*</Version>", props_text)
        versions["BoneForge.Module.props"] = parse_version(pm_ver.group(1)) if pm_ver else None
    except Exception:
        versions["BoneForge.Module.props"] = None

    try:
        pm = json.loads(PLUGIN_MANIFEST_PATH.read_text(encoding="utf-8"))
        versions["BoneForge/BoneForge.json"] = parse_version(str(pm.get("AssemblyVersion", "")))
    except Exception:
        versions["BoneForge/BoneForge.json"] = None

    try:
        pubm = json.loads(PUBLIC_MANIFEST_PATH.read_text(encoding="utf-8"))
        versions["public/devPlugin/BoneForge/BoneForge.json"] = parse_version(str(pubm.get("AssemblyVersion", "")))
    except Exception:
        versions["public/devPlugin/BoneForge/BoneForge.json"] = None

    try:
        deps_text = PUBLIC_DEPS_PATH.read_text(encoding="utf-8")
        dm = re.search(r'"BoneForge/([^"]+)"', deps_text)
        versions["public/devPlugin/BoneForge/BoneForge.deps.json"] = parse_version(dm.group(1)) if dm else None
    except Exception:
        versions["public/devPlugin/BoneForge/BoneForge.deps.json"] = None

    try:
        repo_list = json.loads(REPO_JSON_PATH.read_text(encoding="utf-8"))
        entry = next((e for e in repo_list if isinstance(e, dict) and e.get("InternalName") == "BoneForge"), None)
        versions["public/repo.json (AssemblyVersion)"] = (
            parse_version(str(entry.get("AssemblyVersion", ""))) if entry else None
        )
        versions["public/repo.json (TestingAssemblyVersion)"] = (
            parse_version(str(entry.get("TestingAssemblyVersion", ""))) if entry else None
        )
    except Exception:
        versions["public/repo.json (AssemblyVersion)"] = None
        versions["public/repo.json (TestingAssemblyVersion)"] = None

    try:
        with zipfile.ZipFile(LATEST_ZIP_PATH, "r") as zf:
            zm = json.loads(zf.read("BoneForge.json").decode("utf-8"))
            versions["latest.zip (BoneForge.json)"] = parse_version(str(zm.get("AssemblyVersion", "")))
    except Exception:
        versions["latest.zip (BoneForge.json)"] = None

    try:
        with zipfile.ZipFile(DEVPLUGIN_ZIP_PATH, "r") as zf:
            zm = json.loads(zf.read("BoneForge/BoneForge.json").decode("utf-8"))
            versions["BoneForge.zip (BoneForge.json)"] = parse_version(str(zm.get("AssemblyVersion", "")))
    except Exception:
        versions["BoneForge.zip (BoneForge.json)"] = None

    return versions


def check_versions() -> bool:
    local_map = collect_local_versions()
    gh_ver = read_github_version()

    for label, ver in local_map.items():
        print(f"  {label}: {format_version(ver) if ver else 'MISSING/INVALID'}")
    print(f"  GitHub repo.json: {format_version(gh_ver) if gh_ver else 'UNAVAILABLE'}")

    missing_dlls = [d for d in MODULAR_DLLS if not (PUBLIC_PLUGIN_DIR / d).is_file()]
    if missing_dlls:
        print(f"Version check FAILED: missing compiled module DLLs in {PUBLIC_PLUGIN_DIR}: {missing_dlls}", file=sys.stderr)
        return False

    unique = {v for v in local_map.values() if v is not None}
    has_missing = any(v is None for v in local_map.values())
    if has_missing or len(unique) != 1:
        print("Version check FAILED: local versions are missing or out of sync.", file=sys.stderr)
        return False

    local_ver = next(iter(unique))
    if gh_ver is not None:
        if local_ver == gh_ver:
            print(f"Version check OK: local and GitHub both at {format_version(local_ver)}.")
        elif local_ver > gh_ver:
            print(
                f"Version check OK: local {format_version(local_ver)} is ahead of GitHub {format_version(gh_ver)}."
            )
        else:
            print(
                f"Version check WARNING: local {format_version(local_ver)} is behind GitHub {format_version(gh_ver)}.",
                file=sys.stderr,
            )
            return False
    else:
        print(f"Version check OK (offline): all local artifacts at {format_version(local_ver)}.")
    return True


def compute_bumped_version(tier: str, base_version: tuple[int, int, int, int] | None = None) -> str:
    key = tier.strip().lower()
    if key not in BUMP_TIERS:
        valid = ", ".join(sorted(BUMP_TIERS))
        raise ValueError(f"Unknown bump tier '{tier}'. Valid tiers: {valid}")

    parts = list(base_version if base_version is not None else read_current_version())
    idx = BUMP_TIERS[key]
    parts[idx] += 1
    for i in range(idx + 1, 4):
        parts[i] = 0
    return f"{parts[0]}.{parts[1]}.{parts[2]}.{parts[3]}"


def apply_version(version: str, timestamp: int | None = None) -> None:
    if not STRICT_VERSION_RE.match(version):
        raise ValueError(f"Invalid 4-part version: {version}")

    ts = timestamp if timestamp is not None else int(time.time())

    # 1. BoneForge/BoneForge.csproj & BoneForge/BoneForge.Module.props
    for proj_path in (CSPROJ_PATH, MODULE_PROPS_PATH):
        csproj_text = proj_path.read_text(encoding="utf-8")
        new_csproj, count = re.subn(
            r"<Version>[^<]*</Version>",
            f"<Version>{version}</Version>",
            csproj_text,
            count=1,
        )
        if count == 0:
            raise RuntimeError(f"Could not locate <Version> tag in {proj_path.name}")
        proj_path.write_text(new_csproj, encoding="utf-8")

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
    files = [(dll, zipfile.ZIP_DEFLATED) for dll in MODULAR_DLLS] + [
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
            "Bump version tier only if local version matches/is behind GitHub "
            "(else stay at the current unpushed version): "
            "minor-fix (*.*.*.X), major-fix/minor-change (*.*.X.0), "
            "major-update (*.X.0.0), rework (X.0.0.0)"
        ),
    )
    parser.add_argument("--force", action="store_true", help="Force bump even if local version is ahead of GitHub")
    parser.add_argument("--apply-version", type=str, help="Explicitly apply a 4-part version")
    parser.add_argument("--repack-only", action="store_true", help="Only repack plugin zips")
    parser.add_argument("--check", action="store_true", help="Verify local & GitHub versions match and exit")
    args = parser.parse_args()

    if args.check:
        ok = check_versions()
        sys.exit(0 if ok else 1)

    if args.repack_only:
        repack_zips()
        print("Repacked BoneForge.zip and latest.zip successfully.")
        return

    if args.apply_version:
        apply_version(args.apply_version)
        print(f"Applied version {args.apply_version}")
        return

    if args.bump:
        local_ver = read_current_version()
        gh_ver = None if args.force else read_github_version()
        if gh_ver is not None and local_ver > gh_ver:
            print(
                f"Skipped bump: local version {format_version(local_ver)} is already ahead of "
                f"GitHub ({format_version(gh_ver)}); staying at {format_version(local_ver)}."
            )
            return

        base_ver = max(local_ver, gh_ver) if gh_ver is not None else local_ver
        next_ver = compute_bumped_version(args.bump, base_ver)
        apply_version(next_ver)
        print(f"Bumped version to {next_ver} ({args.bump}; GitHub was {format_version(gh_ver) if gh_ver else 'unknown'})")
        return

    parser.print_help()


if __name__ == "__main__":
    main()
