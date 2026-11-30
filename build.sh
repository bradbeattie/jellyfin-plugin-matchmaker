#!/bin/sh
# Build and test the plugin inside the official .NET 10 SDK container, then assemble a
# ready-to-copy plugin folder in dist/.
set -e
cd "$(dirname "$0")"

# Named after the latest release tag, or 0.0.0 before the first release.
SEMVER="$(git describe --tags --abbrev=0 --match 'v[0-9]*' 2>/dev/null | sed 's/^v//' || true)"
SEMVER="${SEMVER:-0.0.0}"
VERSION="$SEMVER.0"
FOLDER="dist/Matchmaker_$VERSION"

docker run --rm \
  -v "$PWD":/src -w /src \
  --user "$(id -u):$(id -g)" -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  mcr.microsoft.com/dotnet/sdk:10.0 \
  sh -c 'dotnet test tests/Jellyfin.Plugin.Matchmaker.Tests -c Release && dotnet publish src/Jellyfin.Plugin.Matchmaker -c Release -o out -p:Version=$0' "$SEMVER"

rm -rf dist
mkdir -p "$FOLDER"
cp out/Jellyfin.Plugin.Matchmaker.dll out/YamlDotNet.dll "$FOLDER/"

echo
echo "Plugin folder ready: $PWD/$FOLDER"
echo "Copy that whole folder into your Jellyfin plugins directory (and remove any older Matchmaker folder)."
