#!/usr/bin/env python3
"""
BoneForge automatic semantic-commit versioner & release packer.

Format: MAJOR.PART2.PART3.PART4 (starting at 1.0.0.0)
- 4th part (back): +1 per non-release commit since the last release/reset.
- 2nd part: +1 for medium changes taking 10-15 minutes (resets 3rd & 4th parts to 0).
- 3rd part: +1 for larger changes taking 15-20+ minutes (resets 4th part to 0).
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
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

RELEASE_PREFIX = "chore(release):"
VERSION_RE = re.compile(r"^(\d+)\.(\d+)\.(\d+)\.(\d+)$")


def run_git(args: list[str]) -> str:
    res = subprocess.run(
        ["git", *args],
        cwd=ROOT,
        capture_output=True,
        text=True,
        check=True,
    )
    return res.stdout.strip()


def read_current_version() -> tuple[int, int, int, int]:
    text = CSPROJ_PATH.read_text(encoding="utf-8")
    m = re.search(r"<Version>\s*([^<\s]+)\s*</Version>", text)
    if not m:
        return (1, 0, 0, 0)
    vm = VERSION_RE.match(m.group(1))
    if not vm:
        return (1, 0, 0, 0)
    return tuple(int(x) for x in vm.groups())  # type: ignore[return-value]


def detect_effort_bump() -> tuple[int, int]:
    """
    Returns (add_part2, add_part3) for the latest non-release commit.
    - Explicit commit tags:
        [15-20m] / [20m] / [3rd] / [patch] -> +1 to 3rd part
        [10-15m] / [10m] / [2nd] / [minor] -> +1 to 2nd part
    - Otherwise uses elapsed time since previous user commit + diff line count
      in BoneForge/ and src/ so breaks/overnight gaps don't falsely inflate small edits.
    """
    commits_raw = run_git(
        [
            "log",
            "--grep=^chore(release):",
            "--invert-grep",
            "-n",
            "2",
            "--format=%H%x1f%ct%x1f%B%x1e",
        ]
    )
    records = [r.strip() for r in commits_raw.split("\x1e") if r.strip()]
    if not records:
        return (0, 0)

    latest_parts = records[0].split("\x1f", 2)
    latest_sha = latest_parts[0]
    latest_ts = int(latest_parts[1])
    latest_msg = latest_parts[2] if len(latest_parts) > 2 else ""

    if re.search(r"\[(15-20m|15m|20m\+?|3rd|patch)\]", latest_msg, re.IGNORECASE):
        return (0, 1)
    if re.search(r"\[(10-15m|10m|2nd|minor)\]", latest_msg, re.IGNORECASE):
        return (1, 0)

    prev_ts = int(records[1].split("\x1f", 2)[1]) if len(records) > 1 else latest_ts
    delta_min = max(0.0, (latest_ts - prev_ts) / 60.0)

    diff_stat = run_git(
        ["show", "--numstat", "--format=", latest_sha, "--", "BoneForge/", "src/"]
    )
    changed_lines = 0
    changed_code_files = 0
    for line in diff_stat.splitlines():
        cols = line.split("\t")
        if len(cols) >= 3 and cols[0].isdigit() and cols[1].isdigit():
            changed_lines += int(cols[0]) + int(cols[1])
            if cols[2].endswith((".cs", ".ts", ".tsx")):
                changed_code_files += 1

    # Reasonable continuous work window: 10-15m vs 15-20m+
    if 15.0 <= delta_min <= 180.0 and (changed_lines >= 60 or changed_code_files >= 2 and changed_lines >= 40):
        return (0, 1)
    if 10.0 <= delta_min < 15.0 and (changed_lines >= 20 or changed_code_files >= 1 and changed_lines >= 15):
        return (1, 0)

    # Overnight / multi-hour gap: classify by actual code change scope
    if delta_min > 180.0:
        if changed_lines >= 120:
            return (0, 1)
        if changed_lines >= 45:
            return (1, 0)

    return (0, 0)


def compute_next_version() -> tuple[str, bool]:
    major, part2, part3, current_rev = read_current_version()

    try:
        last_rel_sha = run_git(["log", "--grep=^chore(release):", "-n", "1", "--format=%H"])
    except subprocess.CalledProcessError:
        last_rel_sha = ""

    rev_range = f"{last_rel_sha}..HEAD" if last_rel_sha else "HEAD"
    commit_count_str = run_git(
        ["rev-list", "--count", "--grep=^chore(release):", "--invert-grep", rev_range]
    )
    new_commits = int(commit_count_str)

    if new_commits <= 0:
        return (f"{major}.{part2}.{part3}.{current_rev}", False)

    add2, add3 = detect_effort_bump()
    if add2 > 0:
        new_ver = f"{major}.{part2 + add2}.0.0"
    elif add3 > 0:
        new_ver = f"{major}.{part2}.{part3 + add3}.0"
    else:
        new_ver = f"{major}.{part2}.{part3}.{current_rev + new_commits}"
    return (new_ver, True)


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
    parser.add_argument("--auto", action="store_true", help="Compute version from git history")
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

    if args.auto:
        version, bumped = compute_next_version()
        if bumped:
            apply_version(version)
        gh_output = os.environ.get("GITHUB_OUTPUT")
        if gh_output:
            with open(gh_output, "a", encoding="utf-8") as fh:
                fh.write(f"version={version}\n")
                fh.write(f"bumped={'true' if bumped else 'false'}\n")
        print(f"version={version} bumped={bumped}")
        return

    parser.print_help()


if __name__ == "__main__":
    main()
