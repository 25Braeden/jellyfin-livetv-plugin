#!/bin/sh
# Build the 12.2 plugin and package it for a MANUAL deploy; never connects to a server.
# Output: dist/LiveTvAccess_0.1.3.0/ plus a .tar.gz and a flat .zip of it. Touches nothing outside this project.
set -eu
cd "$(dirname "$0")/.."

VERSION=0.1.3.0
NAME=LiveTvAccess
DIR="${NAME}_${VERSION}"
OUT=src/Jellyfin.Plugin.LiveTvAccess/bin/Release/net10.0

export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

dotnet build src/Jellyfin.Plugin.LiveTvAccess -c Release

rm -rf "dist/$DIR" "dist/$DIR.tar.gz"
mkdir -p "dist/$DIR"
cp "$OUT/Jellyfin.Plugin.LiveTvAccess.dll" "$OUT/LiveTvAccess.Core.dll" "dist/$DIR/"
cp assets/livetvaccess.png "dist/$DIR/"

# Manifest schema: MediaBrowser.Common/Plugins/PluginManifest.cs. "assemblies" whitelists the DLLs to load.
cat > "dist/$DIR/meta.json" <<EOF
{
  "category": "Live TV",
  "changelog": "Several tuners per user; optional limit of one live stream per user (on by default).",
  "description": "Assign one or more M3U Live TV tuners to each Jellyfin user. Each non-administrator can browse and play only the channels and guide programs belonging to their assigned tuners. Unassigned users receive no Live TV access, while administrators remain unrestricted. Includes a tuner assignment page, an optional limit of one live stream per user, and compatibility health checks. Requires separate playlists with no shared stream URLs.",
  "guid": "4d5aa36c-9164-4f4d-ba7f-0fa6c25bfd28",
  "name": "${NAME}",
  "overview": "Per-user M3U tuner access with channel and playback restrictions.",
  "owner": "25Braeden",
  "targetAbi": "12.2.0.0",
  "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "version": "${VERSION}",
  "status": "Active",
  "autoUpdate": false,
  "imagePath": "livetvaccess.png",
  "assemblies": ["Jellyfin.Plugin.LiveTvAccess.dll", "LiveTvAccess.Core.dll"]
}
EOF

# No macOS metadata / xattrs in the archive (avoids warnings and ._ files when unpacked with GNU tar).
COPYFILE_DISABLE=1 tar --no-mac-metadata --no-xattrs -C dist -czf "dist/$DIR.tar.gz" "$DIR"
# Flat ZIP (files at the top level), the layout Jellyfin's plugin catalog installs.
ZIP="${DIR}_jellyfin-12.2.zip"
rm -f "dist/$ZIP"
( cd "dist/$DIR" && zip -qX "../$ZIP" ./* )
( cd dist && shasum -a 256 "$ZIP" )
( cd dist && shasum -a 256 "$DIR.tar.gz" "$DIR"/* )
echo "Packaged dist/$DIR.tar.gz"
