#!/bin/sh
# Build the plugin and package it the way Jellyfin installs it:
#   dist/matchmaker_<a.b.c.0>.zip       with both DLLs at the top level (Jellyfin unzips it
#                                       into its own Matchmaker_<a.b.c.0> folder)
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
# The DLLs go at the top of the zip. A folder inside it would end up nested as
# plugins/Matchmaker_<v>/Matchmaker_<v>/ after Jellyfin installs it.
(cd "Matchmaker_$v" && zip -qj "../matchmaker_$v.zip" Jellyfin.Plugin.Matchmaker.dll YamlDotNet.dll)
md5sum "matchmaker_$v.zip" > "matchmaker_$v.zip.md5"
echo "Packaged dist/matchmaker_$v.zip"
