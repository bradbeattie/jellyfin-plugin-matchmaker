#!/bin/sh
# Build the plugin and package it the way Jellyfin installs it:
#   dist/matchmaker_<a.b.c.0>.zip       containing Matchmaker_<a.b.c.0>/ with both DLLs
#   dist/matchmaker_<a.b.c.0>.zip.md5   (Jellyfin repository manifests use MD5 checksums)
#
# Usage: scripts/package.sh [semver]
# Without a version, uses the latest v* tag (or 0.0.0 when there is none).
set -eu
cd "$(dirname "$0")/.."

semver="${1:-$(git describe --tags --abbrev=0 --match 'v[0-9]*' 2>/dev/null | sed 's/^v//' || true)}"
semver="${semver:-0.0.0}"
if ! echo "$semver" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+$'; then
  echo "Version must be a.b.c, got '$semver'" >&2
  exit 1
fi
# Jellyfin compares four-part versions; the fourth part is always 0.
v="$semver.0"

rm -rf out dist
dotnet publish src/Jellyfin.Plugin.Matchmaker -c Release -o out -p:Version="$semver"
mkdir -p "dist/Matchmaker_$v"
cp out/Jellyfin.Plugin.Matchmaker.dll out/YamlDotNet.dll "dist/Matchmaker_$v/"
cd dist
zip -qr "matchmaker_$v.zip" "Matchmaker_$v"
md5sum "matchmaker_$v.zip" > "matchmaker_$v.zip.md5"
echo "Packaged dist/matchmaker_$v.zip"
