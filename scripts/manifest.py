#!/usr/bin/env python3
"""Write a Jellyfin plugin repository manifest covering every published GitHub release.

Usage: manifest.py BUILD_JSON RELEASES_JSON [REQUIRED_VERSION] > manifest.json
       manifest.py --preview BUILD_JSON VERSION ZIP_URL MD5 CHANGELOG > manifest.json

BUILD_JSON is build.yaml converted to JSON (plugin name, guid, targetAbi, ...).
RELEASES_JSON is the output of `gh api repos/OWNER/REPO/releases --paginate --slurp`.
Each release needs a matchmaker_<a.b.c.0>.zip asset and its .md5 asset.
If REQUIRED_VERSION (a.b.c.0) is given and the releases don't include it yet, the script
writes nothing and exits with status 2, so the caller can wait and try again.

Releases marked as prereleases are left out, so the preview build never reaches this manifest.
With --preview, the script instead writes a manifest that lists one preview build. Only
servers that add the preview repository see it.
"""
import datetime
import json
import re
import sys
import urllib.request

ZIP = re.compile(r"^matchmaker_(\d+\.\d+\.\d+\.\d+)\.zip$")


def flatten(pages):
    # --slurp wraps each page in an outer list; accept a flat list too.
    if pages and isinstance(pages[0], list):
        return [r for page in pages for r in page]
    return pages


def main(build_path, releases_path, required=None):
    with open(build_path) as f:
        meta = json.load(f)
    with open(releases_path) as f:
        releases = flatten(json.load(f))

    versions = []
    for release in releases:
        if release.get("draft") or release.get("prerelease"):
            continue
        assets = {a["name"]: a["browser_download_url"] for a in release.get("assets", [])}
        for name, url in assets.items():
            match = ZIP.match(name)
            if not match or name + ".md5" not in assets:
                continue
            with urllib.request.urlopen(assets[name + ".md5"]) as resp:
                checksum = resp.read().decode().split()[0]
            versions.append({
                "version": match.group(1),
                "changelog": (release.get("body") or "").strip(),
                "targetAbi": meta["targetAbi"],
                "sourceUrl": url,
                "checksum": checksum,
                "timestamp": release["published_at"],
            })

    if required and required not in (v["version"] for v in versions):
        sys.stderr.write(f"Release {required} isn't in the release list yet.\n")
        sys.exit(2)

    versions.sort(key=lambda v: tuple(int(p) for p in v["version"].split(".")), reverse=True)
    write(meta, versions)


def preview(build_path, version, url, checksum, changelog):
    with open(build_path) as f:
        meta = json.load(f)
    write(meta, [{
        "version": version,
        "changelog": changelog,
        "targetAbi": meta["targetAbi"],
        "sourceUrl": url,
        "checksum": checksum,
        "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }])


def write(meta, versions):
    manifest = [{
        "guid": meta["guid"],
        "name": meta["name"],
        "overview": meta["overview"],
        "description": meta["description"].strip(),
        "owner": meta["owner"],
        "category": meta["category"],
        "versions": versions,
    }]
    if meta.get("imageUrl"):
        manifest[0]["imageUrl"] = meta["imageUrl"]
    json.dump(manifest, sys.stdout, indent=2)
    sys.stdout.write("\n")


if __name__ == "__main__":
    if sys.argv[1:2] == ["--preview"]:
        preview(*sys.argv[2:7])
    else:
        main(*sys.argv[1:4])
