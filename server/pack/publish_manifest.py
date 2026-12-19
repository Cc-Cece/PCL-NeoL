#!/usr/bin/env python3
"""Generate 森域长物优化包 manifest.json from Modrinth API.

For each mod: query Modrinth versions filtered to game_versions containing
26.3 and loaders containing fabric, keep version_type=release only, take the
newest by date_published. Download the primary file from the official
Modrinth CDN to compute sha256 (launcher verifies sha256) and cross-check
sha512 against the hash Modrinth publishes. Mods with no matching release
are excluded and reported, never fabricated.

Usage: python3 publish_manifest.py [--pack-version 1.0.0] [--out manifest.json]
"""
import argparse
import hashlib
import json
import sys
import urllib.parse
import urllib.request
from datetime import datetime, timedelta, timezone
from pathlib import Path

GAME_VERSION = "26.3"
LOADER = "fabric"
UA = {"User-Agent": "neol-pack-publisher/1.0 (NeoL optimization pack manifest)"}

# (managed filename stem under mods/, Modrinth project slug)
MODS = [
    ("sodium", "sodium"),
    ("lithium", "lithium"),
    ("ferritecore", "ferrite-core"),
    ("krypton", "krypton"),
    ("entityculling", "entityculling"),
    ("immediatelyfast", "immediatelyfast"),
    ("imblocker", "imblocker-original"),
    ("fabric-api", "fabric-api"),
]


def get_json(url):
    req = urllib.request.Request(url, headers=UA)
    with urllib.request.urlopen(req, timeout=60) as r:
        return json.load(r)


def latest_stable_loader():
    versions = get_json("https://meta.fabricmc.net/v2/versions/loader")
    for v in versions:  # newest first
        if v.get("stable"):
            return v["version"]
    raise RuntimeError("no stable Fabric Loader found")


def pick_version(slug):
    qs = urllib.parse.urlencode({
        "game_versions": json.dumps([GAME_VERSION]),
        "loaders": json.dumps([LOADER]),
    })
    versions = get_json(f"https://api.modrinth.com/v2/project/{slug}/version?{qs}")
    cands = [
        v for v in versions
        if v.get("version_type") == "release"
        and GAME_VERSION in (v.get("game_versions") or [])
        and LOADER in (v.get("loaders") or [])
    ]
    if not cands:
        return None
    cands.sort(key=lambda v: v["date_published"], reverse=True)
    return cands[0]


def primary_file(version):
    files = version.get("files") or []
    for f in files:
        if f.get("primary"):
            return f
    jars = [f for f in files if f["filename"].lower().endswith(".jar")]
    return jars[0] if jars else (files[0] if files else None)


def download_hashes(url):
    req = urllib.request.Request(url, headers=UA)
    h256, h512, size = hashlib.sha256(), hashlib.sha512(), 0
    with urllib.request.urlopen(req, timeout=180) as r:
        while True:
            chunk = r.read(1 << 20)
            if not chunk:
                break
            h256.update(chunk)
            h512.update(chunk)
            size += len(chunk)
    return h256.hexdigest(), h512.hexdigest(), size


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pack-version", default="1.0.0")
    ap.add_argument("--out", default=str(Path(__file__).with_name("manifest.json")))
    args = ap.parse_args()

    loader_version = latest_stable_loader()
    print(f"Fabric Loader latest stable: {loader_version}")

    files, excluded = [], []
    for stem, slug in MODS:
        version = pick_version(slug)
        if version is None:
            excluded.append((stem, slug, f"no {GAME_VERSION} fabric release on Modrinth"))
            print(f"EXCLUDE {slug}: no {GAME_VERSION} fabric release")
            continue
        f = primary_file(version)
        if f is None:
            excluded.append((stem, slug, "release has no downloadable file"))
            print(f"EXCLUDE {slug}: no file in {version['version_number']}")
            continue
        sha256, sha512, size = download_hashes(f["url"])
        expected512 = (f.get("hashes") or {}).get("sha512")
        if expected512 and expected512.lower() != sha512:
            print(f"ERROR {slug}: sha512 mismatch vs Modrinth, aborting", file=sys.stderr)
            return 1
        print(f"OK {slug}: {version['version_number']} "
              f"({version['date_published']}, {f['filename']}, {size} bytes, sha512 verified)")
        files.append({
            "path": f"mods/{stem}.jar",
            "url": f["url"],
            "sha256": sha256,
            "sha512": sha512,
            "size": size,
            "category": "mod",
            "modrinth": {
                "project": slug,
                "version": version["version_number"],
                "versionId": version["id"],
                "filename": f["filename"],
            },
        })

    now = datetime.now(timezone(timedelta(hours=8)))
    manifest = {
        "packVersion": args.pack_version,
        "updatedAt": now.isoformat(timespec="seconds"),
        "changelog": (
            "首版：Minecraft 26.3 纯客户端优化包（Sodium/Lithium/FerriteCore/"
            "Krypton/EntityCulling/ImmediatelyFast/IMBlocker/Fabric API），"
            "模组直链 Modrinth 官方 CDN。注意：Krypton 为客户端单装、"
            "经 Velocity 进服兼容性待实测，异常则下版移除。"
        ),
        "minecraft": GAME_VERSION,
        "loader": {"type": "fabric", "version": loader_version},
        "server": {"name": "森域长物", "address": "play.akihito.dpdns.org"},
        "files": files,
        "configs": [],
    }
    out = Path(args.out)
    out.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"\nWrote {out}: {len(files)} files, {len(excluded)} excluded")
    for stem, slug, why in excluded:
        print(f"  excluded: {stem} ({slug}) — {why}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
