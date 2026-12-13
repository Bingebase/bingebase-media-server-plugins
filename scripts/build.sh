#!/usr/bin/env bash
# Builds both plugins in Release and lays them out as each server expects:
#   artifacts/jellyfin/Bingebase_<version>/Bingebase.Jellyfin.dll + meta.json (Jellyfin's plugins folder)
#   plus a zip of that folder (what a plugin repository serves) and its MD5 (the manifest checksum);
#   artifacts/emby/Bingebase.Emby.dll (Emby: the one DLL goes straight into its plugins folder).
set -euo pipefail
cd "$(dirname "$0")/.."
DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

VERSION=$(sed -n 's:.*<BingebasePluginVersion>\(.*\)</BingebasePluginVersion>.*:\1:p' Directory.Build.props)
TARGET_ABI=$(sed -n 's/^targetAbi: "\(.*\)"/\1/p' src/Jellyfin/build.yaml)
GUID=$(sed -n 's/^guid: "\(.*\)"/\1/p' src/Jellyfin/build.yaml)
CHANGELOG=$(sed -n 's/^changelog: "\(.*\)"/\1/p' src/Jellyfin/build.yaml)
OUT="artifacts/jellyfin/Bingebase_${VERSION}"

"$DOTNET" build src/Jellyfin/Bingebase.Jellyfin.csproj -c Release -nologo -v quiet
rm -rf "$OUT" && mkdir -p "$OUT"
cp src/Jellyfin/bin/Release/net10.0/Bingebase.Jellyfin.dll "$OUT/"
# autoUpdate: Jellyfin keeps this flag from the installed version's meta.json, and its "Update
# Plugins" task installs a newer version from the repository only when the flag is true.
cat > "$OUT/meta.json" <<JSON
{
  "category": "General",
  "changelog": "${CHANGELOG}",
  "description": "Links each server user to their own Bingebase account and sends their plays.",
  "guid": "${GUID}",
  "name": "Bingebase",
  "overview": "Adds your plays to your Bingebase account",
  "owner": "Bingebase",
  "targetAbi": "${TARGET_ABI}",
  "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%S.000Z)",
  "version": "${VERSION}",
  "status": "Active",
  "autoUpdate": true,
  "imagePath": "",
  "assemblies": ["Bingebase.Jellyfin.dll"]
}
JSON
(cd "artifacts/jellyfin" && rm -f "bingebase_${VERSION}.zip" && cd "Bingebase_${VERSION}" && zip -q -X "../bingebase_${VERSION}.zip" Bingebase.Jellyfin.dll meta.json)
echo "Built $OUT"
echo "Zip artifacts/jellyfin/bingebase_${VERSION}.zip md5 $(md5 -q "artifacts/jellyfin/bingebase_${VERSION}.zip" 2>/dev/null || md5sum "artifacts/jellyfin/bingebase_${VERSION}.zip" | cut -d' ' -f1)"

"$DOTNET" build src/Emby/Bingebase.Emby.csproj -c Release -nologo -v quiet
rm -rf artifacts/emby && mkdir -p artifacts/emby
cp src/Emby/bin/Release/netstandard2.0/Bingebase.Emby.dll artifacts/emby/
echo "Built artifacts/emby/Bingebase.Emby.dll ($(wc -c < artifacts/emby/Bingebase.Emby.dll | tr -d ' ') bytes)"
